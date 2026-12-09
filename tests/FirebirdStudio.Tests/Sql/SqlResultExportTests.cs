using System.Text;
using FirebirdStudio.Application.Sql;
using NPOI.SS.UserModel;

namespace FirebirdStudio.Tests.Sql;

public sealed class SqlResultExportTests
{
    [Theory]
    [InlineData(SqlResultExportFormat.Xls)]
    [InlineData(SqlResultExportFormat.Xlsx)]
    public void WritesReadableExcelWorkbooks(SqlResultExportFormat format)
    {
        using var output = new MemoryStream();
        SqlResultExport.Write(output, format, ["Código", "Valor"], [["000123", "=texto"]]);
        output.Position = 0;

        using var workbook = WorkbookFactory.Create(output);
        var sheet = workbook.GetSheetAt(0);
        Assert.Equal("Código", sheet.GetRow(0).GetCell(0).StringCellValue);
        Assert.Equal("000123", sheet.GetRow(1).GetCell(0).StringCellValue);
        Assert.Equal(CellType.String, sheet.GetRow(1).GetCell(1).CellType);
        Assert.Equal("=texto", sheet.GetRow(1).GetCell(1).StringCellValue);
    }

    [Theory]
    [InlineData(SqlResultExportFormat.Csv, ",")]
    [InlineData(SqlResultExportFormat.Text, "\t")]
    public void EscapesDelimitedResults(SqlResultExportFormat format, string separator)
    {
        using var output = new MemoryStream();
        SqlResultExport.Write(output, format, ["Nome", "Descrição"], [["Café", "a\"b\nc"]]);
        output.Position = 0;
        using var reader = new StreamReader(output, Encoding.UTF8);
        Assert.Equal($"Nome{separator}Descrição\r\nCafé{separator}\"a\"\"b\nc\"\r\n", reader.ReadToEnd());
    }
}
