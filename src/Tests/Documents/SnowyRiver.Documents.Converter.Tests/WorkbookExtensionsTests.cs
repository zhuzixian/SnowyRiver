using ClosedXML.Excel;
using SnowyRiver.Documents.ClosedXML.Extensions;

namespace SnowyRiver.Documents.Converter.Tests;

public sealed class WorkbookExtensionsTests
{
    [Theory]
    [InlineData("\r")]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void CsvKeepsLineBreaksInsideTheField(string lineBreak)
    {
        using var workbook = new XLWorkbook();
        var sheet = workbook.AddWorksheet("Data");
        sheet.Cell("A1").Value = "label";
        sheet.Cell("B1").Value = "id";
        sheet.Cell("A2").Value = $"left{lineBreak}right";
        sheet.Cell("B2").Value = "id; with \"quote\"";

        Assert.Equal($"label;id\r\n\"left{lineBreak}right\";\"id; with \"\"quote\"\"\"\r\n",
            sheet.ExportToCsv(";"));
    }

    [Fact]
    public void RangeArrayRoundTripPreservesCellValuesAndTypes()
    {
        using var workbook = new XLWorkbook();
        var sheet = workbook.AddWorksheet("Data");
        sheet.Cell("A1").Value = 42;
        sheet.Cell("B1").Value = true;
        sheet.Cell("C1").Value = new DateTime(2025, 1, 20);
        sheet.Cell("D1").Value = TimeSpan.FromMinutes(20);
        sheet.Cell("E1").Value = XLError.DivisionByZero;
        sheet.Cell("F2").Value = "replaced by blank";

        var values = sheet.Range("A1:F1").ToArray();
        sheet.Range("A2:F2").FromArray(values);

        for (var column = 1; column <= 6; column++)
        {
            Assert.Equal(sheet.Cell(1, column).Value, sheet.Cell(2, column).Value);
            Assert.Equal(sheet.Cell(1, column).DataType, sheet.Cell(2, column).DataType);
        }
    }

    [Fact]
    public void RangeArrayRejectsAnOversizedInputBeforeChangingAnyCell()
    {
        using var workbook = new XLWorkbook();
        var sheet = workbook.AddWorksheet("Data");
        sheet.Cell("E7").Value = "target";
        sheet.Cell("F7").Value = "neighbor";

        Assert.Throws<ArgumentException>("data", () =>
            sheet.Range("E7").FromArray(new object[,] { { 1, 2 }, { 3, 4 } }));

        Assert.Equal("target", sheet.Cell("E7").GetString());
        Assert.Equal("neighbor", sheet.Cell("F7").GetString());
        Assert.True(sheet.Cell("E8").IsEmpty());
    }
}
