using System.Text;
using NPOI.HSSF.UserModel;
using NPOI.SS.UserModel;
using NPOI.XSSF.UserModel;

namespace FirebirdStudio.Application.Sql;

public enum SqlResultExportFormat { Csv, Xlsx, Xls, Text }

public static class SqlResultExport
{
    public static void Write(Stream output, SqlResultExportFormat format, IReadOnlyList<string> columns,
        IReadOnlyList<IReadOnlyList<string>> rows)
    {
        switch (format)
        {
            case SqlResultExportFormat.Csv:
            case SqlResultExportFormat.Text:
                using (var writer = new StreamWriter(output, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), leaveOpen: true))
                {
                    var delimiter = format == SqlResultExportFormat.Csv ? ',' : '\t';
                    writer.NewLine = "\r\n";
                    WriteDelimitedRow(writer, columns, delimiter);
                    foreach (var row in rows)
                        WriteDelimitedRow(writer, row, delimiter);
                }
                break;
            case SqlResultExportFormat.Xls:
            case SqlResultExportFormat.Xlsx:
                WriteWorkbook(output, format, columns, rows);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(format));
        }
    }

    private static void WriteDelimitedRow(TextWriter writer, IReadOnlyList<string> row, char delimiter)
    {
        for (var i = 0; i < row.Count; i++)
        {
            if (i > 0)
                writer.Write(delimiter);
            var value = row[i];
            if (value.Contains(delimiter) || value.AsSpan().IndexOfAny('"', '\r', '\n') >= 0)
            {
                writer.Write('"');
                writer.Write(value.Replace("\"", "\"\"", StringComparison.Ordinal));
                writer.Write('"');
            }
            else
                writer.Write(value);
        }
        writer.WriteLine();
    }

    private static void WriteWorkbook(Stream output, SqlResultExportFormat format, IReadOnlyList<string> columns,
        IReadOnlyList<IReadOnlyList<string>> rows)
    {
        var legacy = format == SqlResultExportFormat.Xls;
        using IWorkbook workbook = legacy ? new HSSFWorkbook() : new XSSFWorkbook();
        var maxColumns = legacy ? 256 : 16_384;
        if (columns.Count > maxColumns)
            throw new InvalidOperationException($"The selected format supports up to {maxColumns} columns.");

        var sheet = workbook.CreateSheet("Results");
        WriteWorkbookRow(sheet.CreateRow(0), columns);
        for (var i = 0; i < rows.Count; i++)
            WriteWorkbookRow(sheet.CreateRow(i + 1), rows[i]);
        workbook.Write(output, leaveOpen: true);
    }

    private static void WriteWorkbookRow(IRow row, IReadOnlyList<string> values)
    {
        for (var i = 0; i < values.Count; i++)
        {
            if (values[i].Length > 32_767)
                throw new InvalidOperationException("Excel cells support up to 32,767 characters. Choose CSV or text for this result.");
            row.CreateCell(i, CellType.String).SetCellValue(values[i]);
        }
    }
}
