using System.Globalization;
using System.IO;
using ClosedXML.Excel;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using A = DocumentFormat.OpenXml.Drawing;
using C = DocumentFormat.OpenXml.Drawing.Charts;
using Xdr = DocumentFormat.OpenXml.Drawing.Spreadsheet;

namespace SnowyRiver.Documents.Converter.Tests;

internal static class ExcelChartWorkbook
{
    public static byte[] Create(int visibleCharts, int outsideCharts, int hiddenCharts, bool setPrintArea = true)
    {
        using var stream = new MemoryStream();
        using (var workbook = new XLWorkbook())
        {
            var printed = workbook.AddWorksheet("Printed");
            printed.Cell("A1").Value = "Printed summary";
            printed.Cell("A2").Value = 42;
            printed.Column(1).Width = 24;
            if (setPrintArea) printed.PageSetup.PrintAreas.Add("A1:A2");
            var hidden = workbook.AddWorksheet("Hidden");
            hidden.Cell("A1").Value = "Hidden worksheet";
            hidden.Visibility = XLWorksheetVisibility.Hidden;
            workbook.SaveAs(stream);
        }
        stream.Position = 0;
        using (var package = SpreadsheetDocument.Open(stream, true))
        {
            var workbook = package.WorkbookPart!;
            var sheets = workbook.Workbook!.Sheets!.Elements<Sheet>().ToArray();
            AddCharts((WorksheetPart)workbook.GetPartById(sheets[0].Id!.Value!), visibleCharts, outsideCharts);
            AddCharts((WorksheetPart)workbook.GetPartById(sheets[1].Id!.Value!), hiddenCharts, 0);
        }
        return stream.ToArray();
    }

    private static void AddCharts(WorksheetPart sheet, int inside, int outside)
    {
        var drawing = sheet.AddNewPart<DrawingsPart>();
        drawing.WorksheetDrawing = new Xdr.WorksheetDrawing();
        sheet.Worksheet!.Append(new Drawing { Id = sheet.GetIdOfPart(drawing) });
        for (int i = 0; i < inside + outside; i++)
        {
            var chart = drawing.AddNewPart<ChartPart>();
            chart.ChartSpace = CreateChart(i);
            var frame = new Xdr.GraphicFrame(
                new Xdr.NonVisualGraphicFrameProperties(new Xdr.NonVisualDrawingProperties { Id = (uint)i + 1, Name = $"Chart {i}" },
                    new Xdr.NonVisualGraphicFrameDrawingProperties()),
                new Xdr.Transform(new A.Offset { X = 0, Y = 0 }, new A.Extents { Cx = 0, Cy = 0 }),
                new A.Graphic(new A.GraphicData(new C.ChartReference { Id = drawing.GetIdOfPart(chart) })
                { Uri = "http://schemas.openxmlformats.org/drawingml/2006/chart" }));
            int column = i < inside ? 0 : 5;
            drawing.WorksheetDrawing.Append(new Xdr.TwoCellAnchor(
                new Xdr.FromMarker(new Xdr.ColumnId(column.ToString(CultureInfo.InvariantCulture)), new Xdr.ColumnOffset("0"),
                    new Xdr.RowId("0"), new Xdr.RowOffset("0")),
                new Xdr.ToMarker(new Xdr.ColumnId((column + 8).ToString(CultureInfo.InvariantCulture)), new Xdr.ColumnOffset("0"),
                    new Xdr.RowId("11"), new Xdr.RowOffset("0")), frame, new Xdr.ClientData()));
        }
    }

    private static C.ChartSpace CreateChart(int chartIndex)
    {
        var plot = new C.LineChart(new C.Grouping { Val = C.GroupingValues.Standard });
        for (uint series = 0; series < 3; series++)
        {
            var values = new C.NumberLiteral(new C.FormatCode("General"), new C.PointCount { Val = 24 });
            for (uint point = 0; point < 24; point++)
            {
                uint value = (point * (series + 4) + (uint)chartIndex) % 35 + 1;
                values.Append(new C.NumericPoint(new C.NumericValue(value.ToString(CultureInfo.InvariantCulture))) { Index = point });
            }
            plot.Append(new C.LineChartSeries(new C.Index { Val = series }, new C.Order { Val = series }, new C.Values(values)));
        }
        return new C.ChartSpace(new C.Chart(new C.PlotArea(plot)));
    }
}
