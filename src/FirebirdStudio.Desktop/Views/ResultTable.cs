using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Controls.Templates;
using FirebirdStudio.Application.Connections;

namespace FirebirdStudio.Desktop.Views;

internal sealed record ResultTableRow(string[] Values, IReadOnlyList<IComparable?>? SortValues,
    int SourceIndex = 0)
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
        bool reuseColumns = false,
        IReadOnlyDictionary<(int Row, int Column), BlobCell>? blobs = null)
    {
        if (!reuseColumns || blobs is not null || grid.Columns.Any(column => column.CellTemplate is not null) ||
            !grid.Columns.Select(column => column.Header as string).SequenceEqual(columns))
        {
            grid.Columns.Clear();
            for (var index = 0; index < columns.Count; index++)
            {
                var column = index;
                grid.Columns.Add(new TableViewColumn
                {
                    Header = columns[index],
                    Binding = new Binding($"Values[{index}]"),
                    CellTemplate = blobs is not null && blobs.Keys.Any(key => key.Column == column)
                        ? new FuncDataTemplate<ResultTableRow>((row, _) =>
                            row is not null && blobs.TryGetValue((row.SourceIndex, column), out var blob)
                                ? BlobViewer.Cell(blob)
                                : new TextBlock { Text = row?.Values[column] })
                        : null,
                    Width = new GridLength(160)
                });
            }
        }

        return ReplaceRows(grid, rows, sortValues);
    }

    public static ResultTableRow[] ReplaceRows(TableView grid, IReadOnlyList<IReadOnlyList<string>> rows,
        IReadOnlyList<IReadOnlyList<IComparable?>>? sortValues)
    {
        var items = rows.Select((row, index) => new ResultTableRow(row.ToArray(), sortValues?[index], index)).ToArray();
        grid.ItemsSource = items;
        return items;
    }
}
