using Avalonia.Controls;
using Avalonia.Data;

namespace FirebirdStudio.Desktop.Views;

internal sealed record ResultTableRow(string[] Values, IReadOnlyList<IComparable?>? SortValues)
{
    public IComparable? GetSortValue(int columnIndex) =>
        SortValues is { } values ? values[columnIndex] : Values[columnIndex];
}

internal static class ResultTable
{
    public static string FormatClipboardRow(IReadOnlyList<string> values) =>
        string.Join('\t', values.Select(EscapeClipboardValue));

    private static string EscapeClipboardValue(string value)
    {
        if (value.AsSpan().IndexOfAny('\t', '\r', '\n') < 0 && !value.Contains('"'))
            return value;
        return $"\"{value.Replace("\"", "\"\"")}\"";
    }

    public static ResultTableRow[] Populate(
        TableView grid,
        IReadOnlyList<string> columns,
        IReadOnlyList<IReadOnlyList<string>> rows,
        IReadOnlyList<IReadOnlyList<IComparable?>>? sortValues = null,
        bool reuseColumns = false)
    {
        if (!reuseColumns || !grid.Columns.Select(column => column.Header as string).SequenceEqual(columns))
        {
            grid.Columns.Clear();
            for (var index = 0; index < columns.Count; index++)
            {
                grid.Columns.Add(new TableViewColumn
                {
                    Header = columns[index],
                    Binding = new Binding($"Values[{index}]"),
                    Width = new GridLength(160)
                });
            }
        }

        return ReplaceRows(grid, rows, sortValues);
    }

    public static ResultTableRow[] ReplaceRows(TableView grid, IReadOnlyList<IReadOnlyList<string>> rows,
        IReadOnlyList<IReadOnlyList<IComparable?>>? sortValues)
    {
        var items = rows.Select((row, index) => new ResultTableRow(row.ToArray(), sortValues?[index])).ToArray();
        grid.ItemsSource = items;
        return items;
    }
}
