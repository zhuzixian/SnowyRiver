using System.IO;
using System.IO.Compression;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using ClosedXML.Excel;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using SnowyRiver.Documents.Converter.Abstractions;
using SnowyRiver.Documents.Converter.Engines;
using SnowyRiver.Documents.Converter.Model;
using A = DocumentFormat.OpenXml.Drawing;
using P = DocumentFormat.OpenXml.Presentation;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace SnowyRiver.Documents.Converter.Tests;

public sealed class OfficeLayoutRegressionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExcelXpsRepeatsTitlesOnAutomaticallyPaginatedRows(bool repeatTitles)
    {
        var source = CreateWorkbook(sheet =>
        {
            sheet.Column(1).Width = 24;
            sheet.Cell("A1").Value = "PRINTTITLE";
            sheet.PageSetup.SetRowsToRepeatAtTop(1, 1);
            for (int row = 2; row <= 125; row++) sheet.Cell(row, 1).Value = $"ROW{row:000}";
        });
        var options = Options();
        options.RepeatExcelPrintTitles = repeatTitles;

        var pages = ReadXpsPages(source, DocFormat.Excel, options).Select(PageText).ToArray();

        Assert.True(pages.Length > 1);
        Assert.StartsWith("PRINTTITLE", pages[0]);
        Assert.All(pages.Skip(1), text => Assert.Equal(repeatTitles, text.StartsWith("PRINTTITLE", StringComparison.Ordinal)));
        Assert.Equal(Enumerable.Range(2, 124).Select(row => $"ROW{row:000}"),
            pages.SelectMany(page => Regex.Matches(page, "ROW[0-9]{3}").Select(match => match.Value)));
    }

    [Fact]
    public void ExcelXpsUsesEachWorksheetsPaperSizeAndOrientation()
    {
        using var workbook = new XLWorkbook();
        var portrait = workbook.AddWorksheet("Portrait");
        portrait.Cell("A1").Value = "SMALLPAGE";
        portrait.PageSetup.PaperSize = XLPaperSize.A5Paper;
        portrait.PageSetup.PageOrientation = XLPageOrientation.Portrait;
        var landscape = workbook.AddWorksheet("Landscape");
        landscape.Cell("A1").Value = "WIDEPAGE";
        landscape.PageSetup.PaperSize = XLPaperSize.A4Paper;
        landscape.PageSetup.PageOrientation = XLPageOrientation.Landscape;
        using var stream = new MemoryStream();
        workbook.SaveAs(stream);

        var pages = ReadXpsPages(stream.ToArray(), DocFormat.Excel, Options());

        Assert.Equal(2, pages.Length);
        CheckSize(pages[0], "SMALLPAGE", 420, 595);
        CheckSize(pages[1], "WIDEPAGE", 842, 595);

        static void CheckSize(XDocument page, string label, double widthPt, double heightPt)
        {
            Assert.Contains(label, PageText(page));
            Assert.Equal(widthPt * 96 / 72, double.Parse(page.Root!.Attribute("Width")!.Value, CultureInfo.InvariantCulture), 2);
            Assert.Equal(heightPt * 96 / 72, double.Parse(page.Root!.Attribute("Height")!.Value, CultureInfo.InvariantCulture), 2);
        }
    }

    [Theory]
    [InlineData(XLPageOrderValues.DownThenOver, "BOTTOMLEFT", "TOPRIGHT")]
    [InlineData(XLPageOrderValues.OverThenDown, "TOPRIGHT", "BOTTOMLEFT")]
    public void ExcelRespectsTheOrderOfCombinedManualPageBreaks(XLPageOrderValues order, string second, string third)
    {
        var source = CreateWorkbook(sheet =>
        {
            sheet.Columns(1, 2).Width = 22;
            sheet.Cell("A1").Value = "TOPLEFT";
            sheet.Cell("B1").Value = "TOPRIGHT";
            sheet.Cell("A2").Value = "BOTTOMLEFT";
            sheet.Cell("B2").Value = "BOTTOMRIGHT";
            sheet.PageSetup.PageOrder = order;
            sheet.PageSetup.AddHorizontalPageBreak(1);
            sheet.PageSetup.AddVerticalPageBreak(1);
        });

        var pages = ReadXpsPages(source, DocFormat.Excel, Options()).Select(PageText);

        Assert.Equal(new[] { "TOPLEFT", second, third, "BOTTOMRIGHT" }, pages);
    }

    [Fact]
    public void ExcelPdfKeepsTheBodyGridIntactWhenAMergeCrossesTheTitleBoundary()
    {
        var source = CreateWorkbook(sheet =>
        {
            sheet.Cell("A1").Value = "HEADER";
            sheet.Range("A2:A3").Merge();
            sheet.Cell("A2").Value = "MERGED";
            sheet.Cell("B2").Value = "TOPRIGHT";
            sheet.Cell("B3").Value = "BODYRIGHT";
            sheet.PageSetup.SetRowsToRepeatAtTop(1, 2);
        });
        using var input = new MemoryStream(source);
        var table = GetTable(ExcelReader.Read(input, Options()));

        Assert.Equal(2, table.HeaderRowCount);
        Assert.Equal(1, TableLayoutHelper.GetRepeatableHeaderCount(table));
        Assert.Equal(2, table.Rows[1].Cells[0].RowSpan);
        Assert.True(table.Rows[2].Cells[0].Suppressed);

        var pdf = new DocumentConverter().Convert(source, DocFormat.Excel, DocFormat.Pdf, Options(), TestContext.Current.CancellationToken);
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(pdf, 0, 4));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExcelManualPagesRespectThePrintTitlesOption(bool repeatTitles)
    {
        var source = CreateWorkbook(sheet =>
        {
            sheet.Column(1).Width = 22;
            sheet.Cell("A1").Value = "TITLE";
            sheet.Cell("A2").Value = "FIRST";
            sheet.Cell("A3").Value = "SECOND";
            sheet.PageSetup.SetRowsToRepeatAtTop(1, 1);
            sheet.PageSetup.AddHorizontalPageBreak(2);
        });
        var options = Options();
        options.RepeatExcelPrintTitles = repeatTitles;

        var pages = ReadXpsPages(source, DocFormat.Excel, options).Select(PageText);

        Assert.Equal(new[] { "TITLEFIRST", repeatTitles ? "TITLESECOND" : "SECOND" }, pages);
    }

    [Fact]
    public void ExcelPrintsOnlyTheSpecifiedTitleBandsOutsideThePrintArea()
    {
        var source = CreateWorkbook(sheet =>
        {
            sheet.Columns(1, 3).Width = 18;
            sheet.Cell("A1").Value = "TITLE";
            sheet.Cell("C1").Value = "HEADER";
            sheet.Cell("A3").Value = "LABELONE";
            sheet.Cell("A4").Value = "LABELTWO";
            sheet.Cell("B3").Value = "OUTSIDE";
            sheet.Cell("C3").Value = "FIRST";
            sheet.Cell("C4").Value = "SECOND";
            sheet.Cell("A2").Value = "OUTSIDE";
            sheet.PageSetup.SetRowsToRepeatAtTop(1, 1);
            sheet.PageSetup.SetColumnsToRepeatAtLeft(1, 1);
            sheet.PageSetup.PrintAreas.Add("C3:C4");
            sheet.PageSetup.AddHorizontalPageBreak(3);
        });

        var pages = ReadXpsPages(source, DocFormat.Excel, Options()).Select(PageText);

        Assert.Equal(new[] { "TITLEHEADERLABELONEFIRST", "TITLEHEADERLABELTWOSECOND" }, pages);
    }

    [Fact]
    public void ExcelPlacesNonLeadingTitlesBeforeTheBodyAndKeepsTheManualBreak()
    {
        var source = CreateWorkbook(sheet =>
        {
            sheet.Column(1).Width = 18;
            sheet.Cell("A1").Value = "FIRST";
            sheet.Cell("A2").Value = "TITLE";
            sheet.Cell("A3").Value = "SECOND";
            sheet.PageSetup.SetRowsToRepeatAtTop(2, 2);
            sheet.PageSetup.AddHorizontalPageBreak(2);
        });

        var pages = ReadXpsPages(source, DocFormat.Excel, Options()).Select(PageText);

        Assert.Equal(new[] { "TITLEFIRST", "TITLESECOND" }, pages);
    }

    [Fact]
    public void ExcelExportsDisjointPrintAreasOnSeparateXpsPages()
    {
        var source = CreateWorkbook(sheet =>
        {
            sheet.Cell("A1").Value = "FIRSTPAGE";
            sheet.Cell("A2").Value = "OUTSIDE";
            sheet.Cell("A3").Value = "SECONDPAGE";
            sheet.PageSetup.PrintAreas.Add("A1");
            sheet.PageSetup.PrintAreas.Add("A3");
        });

        var xps = new DocumentConverter().Convert(source, DocFormat.Excel, DocFormat.Xps, Options(),
            TestContext.Current.CancellationToken);
        using var archive = new ZipArchive(new MemoryStream(xps));
        var pages = archive.Entries.Where(entry => entry.Name.EndsWith(".fpage", StringComparison.Ordinal))
            .Select(entry =>
            {
                using var page = entry.Open();
                return string.Concat(XDocument.Load(page).Descendants().Attributes("UnicodeString").Select(attribute => attribute.Value));
            });
        Assert.Equal(new[] { "FIRSTPAGE", "SECONDPAGE" }, pages);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void ExcelMergeSpansUseVisibleRowsAndColumns(int hiddenColumn)
    {
        var source = CreateWorkbook(sheet =>
        {
            sheet.Range("A1:C2").Merge();
            sheet.Cell("A1").Value = "merged";
            sheet.Cell("D1").Value = "right";
            sheet.Cell("D2").Value = "hidden";
            sheet.Column(hiddenColumn).Hide();
            sheet.Row(2).Hide();
        });

        using var input = new MemoryStream(source);
        var table = GetTable(ExcelReader.Read(input, Options()));
        Assert.Equal(3, table.ColumnCount);
        var row = Assert.Single(table.Rows);
        Assert.Equal((2, 1, "merged"), (row.Cells[0].ColSpan, row.Cells[0].RowSpan, row.Cells[0].Text));
        Assert.True(row.Cells[1].Suppressed);
        Assert.Equal("right", row.Cells[2].Text);
    }

    [Fact]
    public void ExcelDoesNotReadAMergeValueFromOutsideThePrintArea()
    {
        var source = CreateWorkbook(sheet =>
        {
            sheet.Range("A1:C2").Merge();
            sheet.Cell("A1").Value = "OUTSIDE";
            sheet.Cell("D2").Value = "INSIDE";
            sheet.PageSetup.PrintAreas.Add("B1:D2");
        });

        using var input = new MemoryStream(source);
        var table = GetTable(ExcelReader.Read(input, Options()));
        Assert.Equal((2, 2), (table.Rows[0].Cells[0].ColSpan, table.Rows[0].Cells[0].RowSpan));
        Assert.Empty(table.Rows[0].Cells[0].Text);
        Assert.Equal("INSIDE", table.Rows[1].Cells[2].Text);
    }

    [Fact]
    public void ExcelManualPageSlicesClipMergedCellsWithoutChangingTheSource()
    {
        var source = CreateWorkbook(sheet =>
        {
            sheet.Range("A1:C2").Merge();
            sheet.Cell("A1").Value = "merged";
            sheet.Cell("D2").Value = "right";
        });

        using var input = new MemoryStream(source);
        var table = GetTable(ExcelReader.Read(input, Options()));
        var sliced = TableLayoutHelper.SliceTable(table, 1, 2, 1, 4, titleRows: 0, titleCols: 0);
        var row = Assert.Single(sliced.Rows);
        Assert.Equal((2, 1, "merged"), (row.Cells[0].ColSpan, row.Cells[0].RowSpan, row.Cells[0].Text));
        Assert.True(row.Cells[1].Suppressed);
        Assert.Equal("right", row.Cells[2].Text);
        Assert.Equal((3, 2), (table.Rows[0].Cells[0].ColSpan, table.Rows[0].Cells[0].RowSpan));
    }

    [Fact]
    public void WordTracksVerticalMergesOnlyFromAnExplicitRestart()
    {
        using var source = new MemoryStream();
        using (var package = WordprocessingDocument.Create(source, WordprocessingDocumentType.Document))
        {
            var doc = package.AddMainDocumentPart();
            doc.Document = new W.Document(new W.Body(new W.Table(
                new W.TableProperties(), new W.TableGrid(new W.GridColumn { Width = "1400" }, new W.GridColumn { Width = "1400" }),
                new W.TableRow(Cell("left"), Cell("right")),
                new W.TableRow(Cell("horizontal", 2)),
                new W.TableRow(Cell("both directions", 2, W.MergedCellValues.Restart)),
                new W.TableRow(Cell("", 2, W.MergedCellValues.Continue)))));
        }
        source.Position = 0;

        var table = GetTable(WordReader.Read(source, Options()));
        Assert.Equal(2, table.ColumnCount);
        Assert.Equal(1, table.Rows[0].Cells[1].RowSpan);
        Assert.Equal(2, table.Rows[1].Cells[0].ColSpan);
        Assert.Equal(2, table.Rows[2].Cells[0].RowSpan);
        Assert.All(table.Rows[3].Cells, cell => Assert.True(cell.Suppressed));

        static W.TableCell Cell(string text, int span = 1, W.MergedCellValues? merge = null)
        {
            var properties = new W.TableCellProperties(new W.GridSpan { Val = span });
            if (merge is { } value) properties.Append(new W.VerticalMerge { Val = value });
            return new W.TableCell(properties, new W.Paragraph(new W.Run(new W.Text(text))));
        }
    }

    [Fact]
    public void WordOmittedGridColumnsKeepVerticalMergesAndRightCellsAligned()
    {
        using var source = new MemoryStream();
        using (var package = WordprocessingDocument.Create(source, WordprocessingDocumentType.Document))
        {
            var main = package.AddMainDocumentPart();
            main.Document = new W.Document(new W.Body(new W.Table(new W.TableProperties(),
                new W.TableGrid(new W.GridColumn { Width = "2200" }, new W.GridColumn { Width = "2200" },
                    new W.GridColumn { Width = "2200" }),
                new W.TableRow(Cell("LEFT"), Cell("MERGED", W.MergedCellValues.Restart), Cell("TOPRIGHT")),
                new W.TableRow(new W.TableRowProperties(new W.GridBefore { Val = 1 }),
                    Cell("", W.MergedCellValues.Continue), Cell("BOTTOMRIGHT")),
                new W.TableRow(new W.TableRowProperties(new W.GridAfter { Val = 1 }), Cell("LASTLEFT"), Cell("LASTCENTER")))));
        }
        source.Position = 0;
        var table = GetTable(WordReader.Read(source, Options()));
        Assert.Equal(2, table.Rows[0].Cells[1].RowSpan);
        Assert.True(table.Rows[1].Cells[0].Omitted);
        Assert.True(table.Rows[1].Cells[1].Suppressed);
        Assert.True(table.Rows[2].Cells[2].Omitted);

        var page = Assert.Single(ReadXpsPages(source.ToArray(), DocFormat.Word, Options()));
        Assert.Equal(LeftEdge(page, "TOPRIGHT"), LeftEdge(page, "BOTTOMRIGHT"), precision: 2);

        static W.TableCell Cell(string text, W.MergedCellValues? merge = null)
        {
            var props = new W.TableCellProperties();
            if (merge is { } kind) props.VerticalMerge = new W.VerticalMerge { Val = kind };
            return new W.TableCell(props, new W.Paragraph(new W.Run(new W.Text(text))));
        }

        static double LeftEdge(XDocument page, string text)
        {
            var glyph = Assert.Single(page.Descendants(), element => (string?)element.Attribute("UnicodeString") == text);
            return GlyphOrigin(glyph).X;
        }
    }

    [Fact]
    public void PowerPointKeepsNestedGroupsAndInParagraphBreaksInSourceOrder()
    {
        using var source = new MemoryStream();
        using (var package = PresentationDocument.Create(source, PresentationDocumentType.Presentation))
        {
            var presentation = package.AddPresentationPart();
            var part = presentation.AddNewPart<SlidePart>("slide");
            presentation.Presentation = new P.Presentation(
                new P.SlideIdList(new P.SlideId { Id = 256U, RelationshipId = "slide" }),
                new P.SlideSize { Cx = 9144000, Cy = 6858000 },
                new P.NotesSize { Cx = 6858000, Cy = 9144000 });
            var inner = new P.GroupShape(new P.GroupShapeProperties(), Shape(4, new A.Run(new A.Text("inner"))));
            var table = new A.Table(new A.TableProperties(), new A.TableGrid(new A.GridColumn { Width = 1905000 }),
                new A.TableRow(new A.TableCell(new A.TextBody(new A.BodyProperties(), new A.ListStyle(),
                        new A.Paragraph(new A.Field(new A.RunProperties { Italic = true }, new A.Text("tablefield"))
                        { Id = "{C602FC97-B55E-4164-9EF8-9F508B21F850}", Type = "datetime" })), new A.TableCellProperties()))
                { Height = 381000 });
            var frame = new P.GraphicFrame(
                new P.NonVisualGraphicFrameProperties(new P.NonVisualDrawingProperties { Id = 5, Name = "Table" },
                    new P.NonVisualGraphicFrameDrawingProperties(), new P.ApplicationNonVisualDrawingProperties()),
                new P.Transform(new A.Offset { X = 0, Y = 0 }, new A.Extents { Cx = 1905000, Cy = 381000 }),
                new A.Graphic(new A.GraphicData(table) { Uri = "http://schemas.openxmlformats.org/drawingml/2006/table" }));
            var outer = new P.GroupShape(new P.GroupShapeProperties(), Shape(3, new A.Run(new A.Text("outer"))), inner, frame);
            part.Slide = new P.Slide(new P.CommonSlideData(new P.ShapeTree(
                new P.NonVisualGroupShapeProperties(new P.NonVisualDrawingProperties { Id = 1, Name = "Tree" },
                    new P.NonVisualGroupShapeDrawingProperties(), new P.ApplicationNonVisualDrawingProperties()),
                new P.GroupShapeProperties(),
                Shape(2, new A.Run(new A.Text("before")), new A.Break(),
                    new A.Field(new A.RunProperties { Bold = true }, new A.Text("field"))
                    { Id = "{110CF4DA-FA71-4C14-BB21-CEA465059955}", Type = "slidenum" },
                    new A.Break(), new A.Run(new A.Text("after"))), outer)));
        }
        source.Position = 0;

        var document = PowerPointReader.Read(source, Options());
        Assert.Equal(new[] { "before\nfield\nafter", "outer", "inner" },
            document.Blocks.Select(block => block.Paragraph).OfType<IrParagraph>().Select(paragraph => paragraph.PlainText));
        Assert.True(Assert.Single(document.Blocks[0].Paragraph!.Runs, run => run.Text == "field").Bold);
        var tableRun = Assert.Single(GetTable(document).Rows[0].Cells[0].Paragraphs[0].Runs);
        Assert.Equal("tablefield", tableRun.Text);
        Assert.True(tableRun.Italic);

        var xps = new DocumentConverter().Convert(source.ToArray(), DocFormat.PowerPoint, DocFormat.Xps, Options(),
            TestContext.Current.CancellationToken);
        using var archive = new ZipArchive(new MemoryStream(xps));
        using var page = Assert.Single(archive.Entries, entry => entry.Name.EndsWith(".fpage", StringComparison.Ordinal)).Open();
        var glyphs = XDocument.Load(page).Descendants().Where(element => element.Attribute("UnicodeString") != null)
            .ToDictionary(element => element.Attribute("UnicodeString")!.Value, element => GlyphOrigin(element).Y);
        Assert.True(glyphs["before"] < glyphs["field"]);
        Assert.True(glyphs["field"] < glyphs["after"]);
        Assert.True(glyphs["after"] < glyphs["outer"]);
        Assert.True(glyphs["outer"] < glyphs["inner"]);
        Assert.True(glyphs["inner"] < glyphs["tablefield"]);

        static P.Shape Shape(uint id, params OpenXmlElement[] content)
            => new(new P.NonVisualShapeProperties(new P.NonVisualDrawingProperties { Id = id, Name = "Text" },
                    new P.NonVisualShapeDrawingProperties(), new P.ApplicationNonVisualDrawingProperties()),
                new P.ShapeProperties(), new P.TextBody(new A.BodyProperties(), new A.ListStyle(), new A.Paragraph(content)));
    }

    [Theory]
    [InlineData(false, false, "0.125", "#0000FF")]
    [InlineData(false, true, "0.125", "#FF0000")]
    [InlineData(true, false, "12.5%", "#0000FF")]
    [InlineData(true, true, "12.5%", "#FF0000")]
    public void ExcelUsesFormattingOptionsForTheRenderedContent(bool numbers, bool conditional, string expectedText, string expectedColor)
    {
        var source = CreateWorkbook(sheet =>
        {
            sheet.Cell("A1").Value = 0.125;
            sheet.Cell("A1").Style.NumberFormat.Format = "0.0%";
            sheet.Cell("A1").Style.Fill.SetBackgroundColor(XLColor.Blue);
            sheet.Range("A1").AddConditionalFormat().WhenGreaterThan(0).Fill.SetBackgroundColor(XLColor.Red);
        });
        var options = Options();
        options.EnableExcelConditionalFormat = conditional;
        options.EnableExcelNumberFormat = numbers;

        using var input = new MemoryStream(source);
        var cell = Assert.Single(Assert.Single(GetTable(ExcelReader.Read(input, options)).Rows).Cells);
        Assert.Equal(expectedText, cell.Text);
        Assert.Equal(expectedColor, cell.Style.BackgroundHex);
    }

    [Fact]
    public void ExcelColorScaleUsesTheSameRuleBoundsForSeparatePrintAreas()
    {
        var source = CreateWorkbook(sheet =>
        {
            sheet.Cell("A1").Value = 0;
            sheet.Cell("A2").Value = 50;
            sheet.Cell("A3").Value = 100;
            sheet.Range("A1:A3").AddConditionalFormat().ColorScale().LowestValue(XLColor.Red).HighestValue(XLColor.Green);
            sheet.PageSetup.PrintAreas.Add("A1");
            sheet.PageSetup.PrintAreas.Add("A3");
        });

        using var input = new MemoryStream(source);
        var tables = ExcelReader.Read(input, Options()).Blocks.Select(block => block.Table).OfType<IrTable>();
        Assert.Equal(new[] { "#FF0000", "#008000" }, tables.Select(table => table.Rows[0].Cells[0].Style.BackgroundHex));
    }

    [Fact]
    public void ExcelColorScaleUsesAllRangesOfTheRuleAndSkipsTheGap()
    {
        var source = CreateWorkbook(sheet =>
        {
            sheet.Cell("A1").Value = 0;
            sheet.Cell("A2").Value = 20;
            sheet.Cell("B1").Value = 500;
            sheet.Cell("C1").Value = 50;
            sheet.Cell("C2").Value = 100;
            var rule = sheet.Range("A1:A2").AddConditionalFormat();
            rule.Ranges.Add(sheet.Range("C1:C2"));
            rule.ColorScale().LowestValue(XLColor.Red).HighestValue(XLColor.Green);
        });

        using var input = new MemoryStream(source);
        var table = GetTable(ExcelReader.Read(input, Options()));
        Assert.Equal("#FF0000", table.Rows[0].Cells[0].Style.BackgroundHex);
        Assert.Null(table.Rows[0].Cells[1].Style.BackgroundHex);
        Assert.Equal("#7F4000", table.Rows[0].Cells[2].Style.BackgroundHex);
        Assert.Equal("#008000", table.Rows[1].Cells[2].Style.BackgroundHex);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 3)]
    public void ExcelKeepsChartsOnVisibleSheetsThatBelongToThePrintArea(bool setPrintArea, int expectedCharts)
    {
        var source = ExcelChartWorkbook.Create(visibleCharts: 1, outsideCharts: 2, hiddenCharts: 1, setPrintArea);
        var options = Options();
        options.RenderExcelCharts = true;
        using var input = new MemoryStream(source);

        var document = ExcelReader.Read(input, options);

        Assert.Equal(expectedCharts, document.Blocks.Count(block => block.Image is { Data.Length: > 0 }));
        Assert.Single(document.Blocks.Select(block => block.Table).OfType<IrTable>());
    }

    private static XDocument[] ReadXpsPages(byte[] source, DocFormat input, ConversionOptions options)
    {
        var xps = new DocumentConverter().Convert(source, input, DocFormat.Xps, options, TestContext.Current.CancellationToken);
        using var archive = new ZipArchive(new MemoryStream(xps));
        return archive.Entries.Where(entry => entry.Name.EndsWith(".fpage", StringComparison.Ordinal))
            .Select(entry =>
            {
                using var page = entry.Open();
                return XDocument.Load(page);
            }).ToArray();
    }

    private static string PageText(XDocument page)
        => string.Concat(page.Descendants().Attributes("UnicodeString").Select(attribute => attribute.Value));

    private static System.Windows.Point GlyphOrigin(XElement glyph)
    {
        var point = new System.Windows.Point(double.Parse(glyph.Attribute("OriginX")!.Value, CultureInfo.InvariantCulture),
            double.Parse(glyph.Attribute("OriginY")!.Value, CultureInfo.InvariantCulture));
        foreach (var transform in glyph.AncestorsAndSelf().Attributes("RenderTransform"))
            point = System.Windows.Media.Matrix.Parse(transform.Value).Transform(point);
        return point;
    }

    private static ConversionOptions Options() => new()
    {
        RenderExcelCharts = false, EnableExcelAutoFitColumns = false, EnableSystemFontScan = false
    };

    private static IrTable GetTable(IrDocument document) => Assert.Single(document.Blocks.Select(block => block.Table).OfType<IrTable>());

    private static byte[] CreateWorkbook(Action<IXLWorksheet> write)
    {
        using var workbook = new XLWorkbook();
        write(workbook.AddWorksheet("Data"));
        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }
}
