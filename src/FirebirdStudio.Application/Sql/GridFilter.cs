using System.Globalization;
using FirebirdStudio.Application.Connections;

namespace FirebirdStudio.Application.Sql;

public enum GridFilterOperator
{
    Contains, StartsWith, Equal, NotEqual, Greater, GreaterOrEqual, Less, LessOrEqual, IsNull, IsNotNull
}

public sealed record GridFilterRule(int ColumnIndex, string Column, GridFilterOperator Operator, string Value)
{
    public bool NeedsValue => Operator is not (GridFilterOperator.IsNull or GridFilterOperator.IsNotNull);
}

public sealed record GridFilter(string Search, IReadOnlyList<GridFilterRule> Rules, bool MatchAny = false)
{
    public static GridFilter Empty { get; } = new(string.Empty, []);
    public bool IsActive => Search.Length > 0 || Rules.Count > 0;

    public SqlExecutionResult ApplyToPage(SqlExecutionResult source)
    {
        if (!IsActive)
            return source;

        var rows = new List<IReadOnlyList<string>>();
        List<TableRecordKey?>? recordKeys = source.RecordKeys is null ? null : [];
        List<IReadOnlyList<IComparable?>>? sortValues = source.SortValues is null ? null : [];
        Dictionary<(int Row, int Column), BlobCell>? blobs = source.Blobs is null ? null : [];
        var rowMap = blobs is null ? null : new Dictionary<int, int>();
        for (var rowIndex = 0; rowIndex < source.Rows.Count; rowIndex++)
        {
            var row = source.Rows[rowIndex];
            var comparable = source.SortValues?[rowIndex];
            if (Search.Length > 0 && !row.Any(value => value.Contains(Search, StringComparison.OrdinalIgnoreCase)))
                continue;

            if (Rules.Count > 0 && !(MatchAny ? Rules.Any(Matches) : Rules.All(Matches)))
                continue;

            rowMap?.Add(rowIndex, rows.Count);
            rows.Add(row);
            if (source.RecordKeys is not null)
                recordKeys!.Add(source.RecordKeys[rowIndex]);
            if (comparable is not null)
                sortValues!.Add(comparable);

            bool Matches(GridFilterRule rule)
            {
                var index = rule.ColumnIndex;
                if ((uint)index >= (uint)row.Count)
                    return false;

                var isNull = comparable is not null && comparable[index] is null;
                return rule.Operator switch
                {
                    GridFilterOperator.IsNull => isNull,
                    GridFilterOperator.IsNotNull => !isNull,
                    _ when isNull => false,
                    GridFilterOperator.Contains => row[index].Contains(rule.Value, StringComparison.OrdinalIgnoreCase),
                    GridFilterOperator.StartsWith => row[index].StartsWith(rule.Value, StringComparison.OrdinalIgnoreCase),
                    _ => Compare(rule, row[index], comparable?[index])
                };
            }
        }

        if (source.Blobs is not null)
            foreach (var cell in source.Blobs)
                if (rowMap!.TryGetValue(cell.Key.Row, out var newIndex))
                    blobs![(newIndex, cell.Key.Column)] = cell.Value;

        return source with { Rows = rows, SortValues = sortValues, Blobs = blobs, RecordKeys = recordKeys };
    }

    private static bool Compare(GridFilterRule rule, string display, IComparable? value)
    {
        int order;
        if (value is null or string)
            order = StringComparer.OrdinalIgnoreCase.Compare(display, rule.Value);
        else
        {
            try
            {
                var expected = value switch
                {
                    DateOnly => DateOnly.Parse(rule.Value, CultureInfo.InvariantCulture),
                    TimeOnly => TimeOnly.Parse(rule.Value, CultureInfo.InvariantCulture),
                    TimeSpan => TimeSpan.Parse(rule.Value, CultureInfo.InvariantCulture),
                    DateTimeOffset => DateTimeOffset.Parse(rule.Value, CultureInfo.InvariantCulture),
                    _ => Convert.ChangeType(rule.Value, value.GetType(), CultureInfo.InvariantCulture)
                };
                order = value.CompareTo(expected);
            }
            catch (Exception error) when (error is FormatException or OverflowException or InvalidCastException or ArgumentException)
            {
                return false;
            }
        }

        return rule.Operator switch
        {
            GridFilterOperator.Equal => order == 0,
            GridFilterOperator.NotEqual => order != 0,
            GridFilterOperator.Greater => order > 0,
            GridFilterOperator.GreaterOrEqual => order >= 0,
            GridFilterOperator.Less => order < 0,
            GridFilterOperator.LessOrEqual => order <= 0,
            _ => false
        };
    }
}
