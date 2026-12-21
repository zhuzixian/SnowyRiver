using System.IO;
using ClosedXML.Excel;
using ClosedXML.Excel.Drawings;
using DocumentFormat.OpenXml.Packaging;
using Microsoft.Extensions.Logging;
using SnowyRiver.Documents.Converter.Abstractions;
using SnowyRiver.Documents.Converter.Engines.Charts;
using SnowyRiver.Documents.Converter.Model;
using ChartReference = DocumentFormat.OpenXml.Drawing.Charts.ChartReference;
using Xdr = DocumentFormat.OpenXml.Drawing.Spreadsheet;

namespace SnowyRiver.Documents.Converter.Engines;

/// <summary>
/// 使用 ClosedXML（MIT，可商用）读取 .xlsx 为 IR；
/// 图表通过 <see cref="DocumentFormat.OpenXml"/> 直接读 ChartPart，再交给 SkiaSharp 自绘。
/// </summary>
internal static class ExcelReader
{
    public static IrDocument Read(Stream source, ConversionOptions options) => Read(source, options, null, null);

    public static IrDocument Read(Stream source, ConversionOptions options, ConversionDiagnostics? diagnostics)
        => Read(source, options, diagnostics, null);

    public static IrDocument Read(Stream source, ConversionOptions options, ConversionDiagnostics? diagnostics, string? sourceFileName,
        CancellationToken cancellationToken = default)
    {
        var log = options.LoggerFactory?.CreateLogger("SnowyRiver.Documents.Converter.ExcelReader");
        var ir = new IrDocument
        {
            Title = options.Title,
            Author = options.Author,
            PageWidthPt = 842,
            PageHeightPt = 595,
            MarginPt = 18,
        };

        // ClosedXML 与 SpreadsheetDocument 都需要可寻址流；如不是先复制到 MemoryStream。
        Stream wbStream = source;
        MemoryStream? owned = null;
        if (!source.CanSeek)
        {
            owned = new MemoryStream();
            wbStream = owned;
        }
        long origPos = wbStream.Position;

        try
        {
            if (owned != null)
            {
                DocumentConverter.CopyInput(source, owned, cancellationToken);
                owned.Position = 0;
            }
            using var workbook = new XLWorkbook(wbStream);

            // 工作簿默认字号（pt）。Excel 默认通常是 10 或 11；用作 PDF 页面的 DefaultTextStyle，
            // 避免渲染端写死 11pt 导致整张表行高偏离原文档。
            try
            {
                var defSize = workbook.Style?.Font?.FontSize;
                if (defSize.HasValue && defSize.Value > 0)
                    ir.DefaultFontSizePt = defSize.Value;
            }
            catch { /* 个别 xlsx 无显式默认字号 */ }

            // 公式重算回退：xlsx 缓存值缺失时，调用 ClosedXML 内置计算引擎补齐。
            // 失败时静默忽略，避免影响整体导出。
            if (NeedsFormulaRecalc(workbook))
            {
                try { workbook.RecalculateAllFormulas(); }
                catch (Exception ex) { log?.LogDebug(ex, "Recalculate formulas failed; continuing with cached values."); }
            }

            var visibleSheets = workbook.Worksheets.Where(sheet => sheet.Visibility == XLWorksheetVisibility.Visible).ToArray();
            var printAreasBySheet = visibleSheets.ToDictionary(sheet => sheet.Name,
                sheet => sheet.PageSetup?.PrintAreas?.ToArray() ?? [], StringComparer.OrdinalIgnoreCase);
            var chartImages = options.RenderExcelCharts
                ? ExtractChartsByOpenXml(wbStream, origPos, options, printAreasBySheet, cancellationToken)
                : new Dictionary<string, List<WorksheetChart>>(StringComparer.OrdinalIgnoreCase);

            bool first = true;
            int sheetIndex = 0;
            foreach (var ws in visibleSheets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                sheetIndex++;
                if (!first) ir.Blocks.Add(IrBlock.NewPage());
                first = false;

                // 为每个工作表生成一个节属性：页面方向、页边距、适配页数、缩放。
                var sec = BuildSectionFromPageSetup(ws, sourceFileName);
                if (sec != null)
                {
                    // 打印标题行/列（Print_Titles）
                    try
                    {
                        var rng = ws.PageSetup?.FirstRowToRepeatAtTop;
                        var rngE = ws.PageSetup?.LastRowToRepeatAtTop;
                        if (rng.HasValue && rngE.HasValue && rng.Value > 0 && rngE.Value >= rng.Value)
                            sec.PrintTitleRows = (rng.Value, rngE.Value);
                        var cf = ws.PageSetup?.FirstColumnToRepeatAtLeft;
                        var cl = ws.PageSetup?.LastColumnToRepeatAtLeft;
                        if (cf.HasValue && cl.HasValue && cf.Value > 0 && cl.Value >= cf.Value)
                            sec.PrintTitleCols = (cf.Value, cl.Value);
                    }
                    catch (Exception ex) { log?.LogDebug(ex, "Read print titles failed for sheet '{Sheet}'.", ws.Name); }

                    // 水平分页符
                    try
                    {
                        foreach (var rb in ws.PageSetup?.RowBreaks ?? Enumerable.Empty<int>())
                            if (rb > 0) sec.HorizontalPageBreaks.Add(rb);
                    }
                    catch { }

                    // 垂直分页符
                    try
                    {
                        foreach (var cb in ws.PageSetup?.ColumnBreaks ?? Enumerable.Empty<int>())
                            if (cb > 0) sec.VerticalPageBreaks.Add(cb);
                    }
                    catch { }

                    // 网格线打印
                    try { sec.PrintGridlines = ws.PageSetup?.ShowGridlines; } catch { }

                    ir.Blocks.Add(IrBlock.Of(sec));
                }

                // 仅在存在多个可见工作表时插入工作表名作为标题；单 sheet 时与 Excel 原始输出一致，不额外加标题。
                if (visibleSheets.Length > 1)
                {
                    ir.Blocks.Add(IrBlock.Of(new IrParagraph
                    {
                        IsHeading = true,
                        HeadingLevel = 1,
                        AnchorId = MakeSheetAnchor(sheetIndex, ws.Name),
                        Runs = { new IrRun { Text = ws.Name, Bold = true, FontSize = 14 } },
                    }));
                }

                var used = ws.RangeUsed();
                var printAreas = printAreasBySheet[ws.Name];
                var formats = options.EnableExcelConditionalFormat ? ReadConditionalFormats(ws) : [];
                IEnumerable<IXLRange?> areas = printAreas.Length == 0 ? [null] : printAreas;
                var hasPrintedArea = false;
                foreach (var area in areas)
                {
                    var areaStart = ir.Blocks.Count;
                    AppendTable(used, area);

                    foreach (var pic in ws.Pictures)
                    {
                        try
                        {
                            if (area != null && (pic.TopLeftCell is not { } anchor || !RangeContains(area, anchor)))
                                continue;
                            using var ms = new MemoryStream();
                            pic.ImageStream.Position = 0;
                            pic.ImageStream.CopyTo(ms);
                            ir.Blocks.Add(IrBlock.Of(new IrImage
                            {
                                Data = ms.ToArray(),
                                Format = pic.Format.ToString().ToLowerInvariant(),
                            }));
                        }
                        catch (Exception ex) { log?.LogDebug(ex, "Failed to extract embedded picture in worksheet '{Sheet}'.", ws.Name); }
                    }

                    if (chartImages.TryGetValue(ws.Name, out var charts))
                    {
                        foreach (var chart in charts)
                        {
                            if (IsChartInArea(chart.Anchor, area))
                                ir.Blocks.Add(IrBlock.Of(new IrImage { Data = chart.Data, Format = "png" }));
                        }
                    }

                    if (ir.Blocks.Count == areaStart) continue;
                    if (hasPrintedArea) ir.Blocks.Insert(areaStart, IrBlock.NewPage());
                    hasPrintedArea = true;
                }

                void AppendTable(IXLRange? usedRange, IXLRange? printArea)
                {
                    if (usedRange == null) return;
                    var firstAddr = usedRange.RangeAddress.FirstAddress;
                    var lastAddr = usedRange.RangeAddress.LastAddress;
                    int fromRow = firstAddr.RowNumber;
                    int toRow = lastAddr.RowNumber;
                    int fromCol = firstAddr.ColumnNumber;
                    int toCol = lastAddr.ColumnNumber;

                    if (printArea != null)
                    {
                        var areaFirst = printArea.RangeAddress.FirstAddress;
                        var areaLast = printArea.RangeAddress.LastAddress;
                        fromRow = Math.Max(fromRow, areaFirst.RowNumber);
                        fromCol = Math.Max(fromCol, areaFirst.ColumnNumber);
                        toRow = Math.Min(toRow, areaLast.RowNumber);
                        toCol = Math.Min(toCol, areaLast.ColumnNumber);
                    }

                    if (fromRow > toRow || fromCol > toCol) return;

                    var table = new IrTable();
                    var titleRows = options.RepeatExcelPrintTitles ? sec?.PrintTitleRows : null;
                    var titleColumns = options.RepeatExcelPrintTitles ? sec?.PrintTitleCols : null;
                    var visibleRows = GetPrintedIndices(fromRow, toRow, firstAddr.RowNumber, lastAddr.RowNumber,
                        titleRows, row => options.SkipHiddenExcelRowsAndColumns && ws.Row(row).IsHidden);
                    var visibleCols = GetPrintedIndices(fromCol, toCol, firstAddr.ColumnNumber, lastAddr.ColumnNumber,
                        titleColumns, col => options.SkipHiddenExcelRowsAndColumns && ws.Column(col).IsHidden);
                    if (visibleRows.Count == 0 || visibleCols.Count == 0) return;

                    // 列宽精度：Excel 列宽单位 = 默认字体下 '0' 字符在 96DPI 下的像素宽度。
                    // 公式：pixels = Truncate(((256*width + Truncate(128/MDW))/256) * MDW)
                    // 然后 px -> pt：pt = px * 72 / 96。
                    double mdw = MeasureMaxDigitWidthPx(workbook);
                    foreach (int c in visibleCols)
                    {
                        var w = ws.Column(c).Width;
                        if (w <= 0) w = workbook.ColumnWidth;
                        double px = Math.Truncate(((256 * w + Math.Truncate(128.0 / mdw)) / 256.0) * mdw);
                        table.ColumnWidthsPt.Add(px * 72.0 / 96.0);
                    }

                    var anchors = new Dictionary<(int Row, int Column), (int RowSpan, int ColSpan, int SourceRow, int SourceCol)>();
                    var suppressed = new HashSet<(int Row, int Column)>();
                    foreach (var range in ws.MergedRanges)
                    {
                        var firstCell = range.RangeAddress.FirstAddress;
                        var lastCell = range.RangeAddress.LastAddress;
                        var (rowStart, rowEnd) = GetVisibleSlice(visibleRows, firstCell.RowNumber, lastCell.RowNumber);
                        var (colStart, colEnd) = GetVisibleSlice(visibleCols, firstCell.ColumnNumber, lastCell.ColumnNumber);
                        if (rowStart == rowEnd || colStart == colEnd) continue;

                        var anchor = (Row: visibleRows[rowStart], Column: visibleCols[colStart]);
                        // A merged value can come from a hidden anchor in the body or an explicit title band.
                        var sourceInArea = printArea == null ||
                            (InInterval(firstCell.RowNumber, fromRow, toRow) || InTitle(firstCell.RowNumber, titleRows)) &&
                            (InInterval(firstCell.ColumnNumber, fromCol, toCol) || InTitle(firstCell.ColumnNumber, titleColumns));
                        anchors[anchor] = (rowEnd - rowStart, colEnd - colStart,
                            sourceInArea ? firstCell.RowNumber : anchor.Row,
                            sourceInArea ? firstCell.ColumnNumber : anchor.Column);
                        for (int rr = rowStart; rr < rowEnd; rr++)
                            for (int cc = colStart; cc < colEnd; cc++)
                                if (rr != rowStart || cc != colStart) suppressed.Add((visibleRows[rr], visibleCols[cc]));
                    }

                    foreach (var r in visibleRows)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var row = new IrRow();
                        var rh = ws.Row(r).Height;
                        if (rh <= 0) rh = workbook.RowHeight;
                        if (rh > 0) row.HeightPt = rh;

                        foreach (var c in visibleCols)
                        {
                            if (suppressed.Contains((r, c)))
                            {
                                row.Cells.Add(new IrCell { Suppressed = true });
                                continue;
                            }
                            var merged = anchors.TryGetValue((r, c), out var span);
                            var xc = merged ? ws.Cell(span.SourceRow, span.SourceCol) : ws.Cell(r, c);
                            var culture = System.Globalization.CultureInfo.InvariantCulture;
                            var displayText = options.EnableExcelNumberFormat ? xc.GetFormattedString(culture) : xc.Value.ToString(culture);
                            var cell = new IrCell { Text = displayText, FormattedText = options.EnableExcelNumberFormat ? displayText : null };
                            if (merged)
                            {
                                cell.RowSpan = span.RowSpan;
                                cell.ColSpan = span.ColSpan;
                            }

                            var st = xc.Style;
                            cell.Style = new IrCellStyle
                            {
                                BackgroundHex = ExtractFillColor(st.Fill),
                                BorderHex = ExtractBorderColor(st.Border),
                                BorderThickness = HasAnyBorder(st.Border) ? 0.5 : 0,
                                Borders = ExtractBorders(st.Border),
                                HAlign = MapH(st.Alignment.Horizontal, xc),
                                VAlign = MapV(st.Alignment.Vertical),
                                FontFamily = string.IsNullOrEmpty(st.Font.FontName) ? null : st.Font.FontName,
                                FontSize = st.Font.FontSize > 0 ? st.Font.FontSize : null,
                                Bold = st.Font.Bold,
                                Italic = st.Font.Italic,
                                FontColorHex = ColorToHex(st.Font.FontColor),
                                WrapText = st.Alignment.WrapText,
                                Underline = st.Font.Underline != XLFontUnderlineValues.None,
                                Strikethrough = st.Font.Strikethrough,
                                IndentLevel = st.Alignment.Indent,
                                ShrinkToFit = st.Alignment.ShrinkToFit,
                                TextRotation = st.Alignment.TextRotation,
                            };
                            ApplyConditionalFormats(formats, xc, cell.Style);

                            // 富文本：单元格内多个 Run 具有不同字体/字号/颜色/粗体等。
                            // 优先于多行拆分，因为 IXLRichString 自身可能包含 \n。
                            bool richHandled = false;
                            try
                            {
                                if (xc.HasRichText && xc.GetRichText() is { } rt && rt.Count > 0)
                                {
                                    var para = new IrParagraph();
                                    bool sawNewline = false;
                                    foreach (var rs in rt)
                                    {
                                        var text = rs.Text ?? string.Empty;
                                        if (text.IndexOf('\n') >= 0 || text.IndexOf('\r') >= 0) sawNewline = true;
                                        para.Runs.Add(new IrRun
                                        {
                                            Text = text,
                                            FontFamily = string.IsNullOrEmpty(rs.FontName) ? null : rs.FontName,
                                            FontSize = rs.FontSize > 0 ? rs.FontSize : null,
                                            Bold = rs.Bold,
                                            Italic = rs.Italic,
                                            Underline = rs.Underline != XLFontUnderlineValues.None,
                                            Strikethrough = rs.Strikethrough,
                                            Superscript = rs.VerticalAlignment == XLFontVerticalTextAlignmentValues.Superscript,
                                            Subscript = rs.VerticalAlignment == XLFontVerticalTextAlignmentValues.Subscript,
                                            ColorHex = ColorToHex(rs.FontColor),
                                        });
                                    }
                                    cell.Paragraphs.Add(para);
                                    if (sawNewline) cell.Style.WrapText = true;
                                    richHandled = true;
                                }
                            }
                            catch { /* 富文本访问异常时回退到普通文本 */ }

                            // 多行文本（Alt+Enter 产生的 \n 或 \r\n）：拆分到 Paragraphs，使 PdfRenderer 走多行分支
                            // 自然换行；Excel 中含 \n 的文本默认就是按行显示的（即使未显式开启 WrapText）。
                            if (!richHandled && !string.IsNullOrEmpty(displayText) && (displayText.IndexOf('\n') >= 0 || displayText.IndexOf('\r') >= 0))
                            {
                                var lines = displayText.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
                                if (lines.Length > 1)
                                {
                                    foreach (var line in lines)
                                    {
                                        var para = new IrParagraph();
                                        para.Runs.Add(new IrRun { Text = line });
                                        cell.Paragraphs.Add(para);
                                    }
                                    cell.Style.WrapText = true;
                                }
                            }

                            // 单元格超链接（外部 URL）
                            try
                            {
                                if (xc.HasHyperlink)
                                {
                                    var hl = xc.GetHyperlink();
                                    if (hl.IsExternal && hl.ExternalAddress != null)
                                        cell.Hyperlink = hl.ExternalAddress.ToString();
                                    else if (!hl.IsExternal && !string.IsNullOrEmpty(hl.InternalAddress))
                                        cell.Hyperlink = "#" + hl.InternalAddress;
                                }
                            }
                            catch { /* ignore malformed hyperlink */ }

                            // 单元格批注 / 注释
                            try
                            {
                                if (xc.HasComment)
                                {
                                    var ct = xc.GetComment()?.Text;
                                    if (!string.IsNullOrWhiteSpace(ct)) cell.Comment = ct;
                                }
                            }
                            catch { /* ignore */ }

                            row.Cells.Add(cell);
                        }
                        table.Rows.Add(row);
                    }

                    var rowOrder = GetTitleOrder(visibleRows, titleRows, out int rowTitleCount);
                    var colOrder = GetTitleOrder(visibleCols, titleColumns, out int colTitleCount);
                    if (rowOrder != null || colOrder != null)
                    {
                        table = TableLayoutHelper.OrderPrintTitles(table,
                            rowOrder ?? Enumerable.Range(0, visibleRows.Count).ToArray(),
                            colOrder ?? Enumerable.Range(0, visibleCols.Count).ToArray(), rowTitleCount);
                        if (rowOrder != null) visibleRows = rowOrder.Select(index => visibleRows[index]).ToList();
                        if (colOrder != null) visibleCols = colOrder.Select(index => visibleCols[index]).ToList();
                    }
                    table.HeaderRowCount = rowTitleCount;
                    table.PrintTitleRowCount = rowTitleCount;
                    table.PrintTitleColCount = colTitleCount;

                    if (sec != null)
                    {
                        if (sec.PrintGridlines == true) table.PrintGridlines = true;
                        AddPageBreaks(sec.HorizontalPageBreaks, visibleRows, rowTitleCount, fromRow, toRow,
                            table.HorizontalPageBreakRowIndices);
                        AddPageBreaks(sec.VerticalPageBreaks, visibleCols, colTitleCount, fromCol, toCol,
                            table.VerticalPageBreakColIndices);
                    }

                    ir.Blocks.Add(IrBlock.Of(table));
                    if (options.EnableExcelAutoFitColumns)
                    {
                        try { ExcelAutoFit.AutoFit(table, options.DefaultFontFamily); }
                        catch (Exception ex) { log?.LogDebug(ex, "Excel auto-fit failed for sheet '{Sheet}'.", ws.Name); }
                    }
                }

            }
        }
        finally
        {
            owned?.Dispose();
        }

        return ir;
    }

    private static List<int> GetPrintedIndices(int from, int to, int usedFirst, int usedLast,
        (int From, int To)? titles, Func<int, bool> isHidden)
    {
        var indices = new List<int>();
        for (int index = from; index <= to; index++)
            if (!isHidden(index)) indices.Add(index);
        if (indices.Count == 0 || titles is not { } repeat) return indices;

        for (int index = Math.Max(usedFirst, repeat.From); index <= Math.Min(usedLast, repeat.To); index++)
            if (!InInterval(index, from, to) && !isHidden(index)) indices.Add(index);
        indices.Sort();
        return indices;
    }

    private static bool InInterval(int index, int from, int to) => index >= from && index <= to;

    private static bool InTitle(int index, (int From, int To)? titles)
        => titles is { } range && InInterval(index, range.From, range.To);

    private static int[]? GetTitleOrder(List<int> visible, (int From, int To)? titles, out int count)
    {
        count = 0;
        if (titles is not { } range) return null;
        var (start, end) = GetVisibleSlice(visible, range.From, range.To);
        count = end - start;
        if (count == 0 || start == 0) return null;
        return Enumerable.Range(start, count).Concat(Enumerable.Range(0, start))
            .Concat(Enumerable.Range(end, visible.Count - end)).ToArray();
    }

    private static void AddPageBreaks(IReadOnlyList<int> breaks, List<int> visible, int titleCount, int from, int to,
        List<int> destination)
    {
        foreach (int position in breaks)
        {
            int next = visible.FindIndex(titleCount, cell => cell > position);
            if (next > titleCount || next == titleCount && next > 0 &&
                visible.Take(titleCount).Any(cell => InInterval(cell, from, Math.Min(to, position))))
                destination.Add(next);
        }
    }

    private static (int Start, int End) GetVisibleSlice(List<int> indices, int first, int last)
    {
        var start = indices.BinarySearch(first);
        var end = indices.BinarySearch(last);
        return (start >= 0 ? start : ~start, end >= 0 ? end + 1 : ~end);
    }

    private static bool NeedsFormulaRecalc(XLWorkbook wb)
    {
        try
        {
            foreach (var ws in wb.Worksheets)
            {
                if (ws.Visibility != XLWorksheetVisibility.Visible) continue;
                foreach (var c in ws.CellsUsed(XLCellsUsedOptions.AllContents, x => x.HasFormula))
                {
                    var v = c.CachedValue;
                    if (v.IsBlank) return true;
                }
            }
        }
        catch { return false; }
        return false;
    }

    /// <summary>
    /// 应用工作表上覆盖该单元格的条件格式规则。仅实现常用且稳定子集：
    /// CellIs（数值/字符串比较）、ColorScale（双色/三色渐变）。
    /// 不支持的规则类型静默跳过，不影响导出。
    /// </summary>
    private static List<ConditionalFormatRule> ReadConditionalFormats(IXLWorksheet sheet)
    {
        var rules = new List<ConditionalFormatRule>();
        foreach (var format in sheet.ConditionalFormats)
        {
            try
            {
                var ranges = format.Ranges.ToArray();
                if (ranges.Length > 0) rules.Add(new ConditionalFormatRule(format, ranges));
            }
            catch { /* 单条规则失败不阻断 */ }
        }
        return rules;
    }

    private static void ApplyConditionalFormats(List<ConditionalFormatRule> rules, IXLCell cell, IrCellStyle style)
    {
        foreach (var rule in rules)
        {
            try
            {
                if (!rule.Contains(cell)) continue;
                ApplyConditionalFormatRule(rule, cell.CachedValue, style);
            }
            catch { /* 单条规则失败不阻断 */ }
        }
    }

    private static bool RangeContains(IXLRange range, IXLCell cell)
        => RangeContains(range, cell.Address.RowNumber, cell.Address.ColumnNumber);

    private static bool RangeContains(IXLRange range, int row, int column)
    {
        if (range == null) return false;
        var f = range.RangeAddress.FirstAddress;
        var l = range.RangeAddress.LastAddress;
        return row >= f.RowNumber && row <= l.RowNumber &&
               column >= f.ColumnNumber && column <= l.ColumnNumber;
    }

    private static void ApplyConditionalFormatRule(ConditionalFormatRule rule, XLCellValue v, IrCellStyle style)
    {
        var cf = rule.Format;
        var type = cf.ConditionalFormatType;
        bool match = false;

        switch (type)
        {
            case XLConditionalFormatType.CellIs:
                match = EvaluateCellIs(cf, v);
                break;
            case XLConditionalFormatType.IsBlank:
                match = v.IsBlank;
                break;
            case XLConditionalFormatType.NotBlank:
                match = !v.IsBlank;
                break;
            case XLConditionalFormatType.IsError:
                match = v.IsError;
                break;
            case XLConditionalFormatType.NotError:
                match = !v.IsError;
                break;
            case XLConditionalFormatType.ContainsText:
                if (v.IsText && cf.Values is { Count: > 0 } cv && cv.TryGetValue(1, out var tv))
                    match = v.GetText().Contains(tv.Value ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                break;
            case XLConditionalFormatType.ColorScale:
                ApplyColorScale(rule, v, style);
                return;
            case XLConditionalFormatType.DataBar:
                ApplyDataBar(rule, v, style);
                return;
            case XLConditionalFormatType.IconSet:
                ApplyIconSet(rule, v, style);
                return;
            default:
                return;
        }

        if (!match) return;

        // 命中规则：用规则定义的样式覆盖
        var s = cf.Style;
        var bg = ColorToHex(s.Fill.BackgroundColor);
        if (!string.IsNullOrEmpty(bg)) style.BackgroundHex = bg;
        var fc = ColorToHex(s.Font.FontColor);
        if (!string.IsNullOrEmpty(fc)) style.FontColorHex = fc;
        if (s.Font.Bold) style.Bold = true;
        if (s.Font.Italic) style.Italic = true;
    }

    private static bool EvaluateCellIs(IXLConditionalFormat cf, XLCellValue v)
    {
        if (!v.IsNumber && !v.IsText) return false;

        double? a = TryNumber(cf, 1);
        double? b = TryNumber(cf, 2);
        string? sa = TryText(cf, 1);

        if (v.IsNumber)
        {
            double n = v.GetNumber();
            return cf.Operator switch
            {
                XLCFOperator.Equal => a.HasValue && n == a.Value,
                XLCFOperator.NotEqual => a.HasValue && n != a.Value,
                XLCFOperator.GreaterThan => a.HasValue && n > a.Value,
                XLCFOperator.LessThan => a.HasValue && n < a.Value,
                XLCFOperator.EqualOrGreaterThan => a.HasValue && n >= a.Value,
                XLCFOperator.EqualOrLessThan => a.HasValue && n <= a.Value,
                XLCFOperator.Between => a.HasValue && b.HasValue && n >= Math.Min(a.Value, b.Value) && n <= Math.Max(a.Value, b.Value),
                XLCFOperator.NotBetween => a.HasValue && b.HasValue && (n < Math.Min(a.Value, b.Value) || n > Math.Max(a.Value, b.Value)),
                _ => false,
            };
        }
        if (v.IsText && !string.IsNullOrEmpty(sa))
        {
            string s = v.GetText();
            return cf.Operator switch
            {
                XLCFOperator.Equal => string.Equals(s, sa, StringComparison.Ordinal),
                XLCFOperator.NotEqual => !string.Equals(s, sa, StringComparison.Ordinal),
                _ => false,
            };
        }
        return false;
    }

    private static double? TryNumber(IXLConditionalFormat cf, int key)
    {
        if (!cf.Values.TryGetValue(key, out var fv) || fv?.Value == null) return null;
        if (double.TryParse(fv.Value, System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture, out var d))
            return d;
        return null;
    }

    private static string? TryText(IXLConditionalFormat cf, int key)
        => cf.Values.TryGetValue(key, out var fv) ? fv?.Value : null;

    private sealed class ConditionalFormatRule(IXLConditionalFormat format, IXLRange[] ranges)
    {
        private (double Min, double Max)? _bounds;
        private List<(double Position, uint Color)>? _colorStops;

        public IXLConditionalFormat Format { get; } = format;
        public List<(double Position, uint Color)> ColorStops => _colorStops ??= ReadColorStops();

        public bool Contains(IXLCell cell)
        {
            foreach (var range in ranges)
                if (RangeContains(range, cell)) return true;
            return false;
        }

        public bool TryGetPosition(XLCellValue value, out double position)
        {
            position = 0;
            if (!value.IsNumber) return false;
            var (min, max) = _bounds ??= ReadBounds();
            if (max <= min) return false;
            position = Math.Clamp((value.GetNumber() - min) / (max - min), 0, 1);
            return true;
        }

        private (double Min, double Max) ReadBounds()
        {
            double min = double.PositiveInfinity, max = double.NegativeInfinity;
            foreach (var range in ranges)
            {
                foreach (var cell in range.CellsUsed())
                {
                    var value = cell.CachedValue;
                    if (!value.IsNumber) continue;
                    var number = value.GetNumber();
                    min = Math.Min(min, number);
                    max = Math.Max(max, number);
                }
            }
            return (min, max);
        }

        private List<(double Position, uint Color)> ReadColorStops()
        {
            var stops = new List<(double Position, uint Color)>();
            for (int i = 1; i <= 3; i++)
            {
                if (Format.Colors.TryGetValue(i, out var color) && ColorToHex(color) is { } hex)
                    stops.Add(((i - 1) / (double)Math.Max(1, Format.Colors.Count - 1), HexToArgb(hex)));
            }
            return stops;
        }
    }

    private static void ApplyColorScale(ConditionalFormatRule rule, XLCellValue value, IrCellStyle style)
    {
        if (!rule.TryGetPosition(value, out var position)) return;
        var stops = rule.ColorStops;
        for (int i = 0; i < stops.Count - 1; i++)
        {
            var (start, startColor) = stops[i];
            var (end, endColor) = stops[i + 1];
            if (position >= start && position <= end)
            {
                uint mixed = LerpArgb(startColor, endColor, end <= start ? 0 : (position - start) / (end - start));
                style.BackgroundHex = $"#{(mixed & 0x00FFFFFF):X6}";
                return;
            }
        }
    }

    /// <summary>DataBar 占位渲染：根据值在范围 min..max 的位置，用规则颜色按比例淡化为单元格背景。</summary>
    private static void ApplyDataBar(ConditionalFormatRule rule, XLCellValue value, IrCellStyle style)
    {
        if (!rule.TryGetPosition(value, out var t)) return;

        var hex = ColorToHex(rule.Format.Colors.TryGetValue(1, out var color) ? color : null) ?? "#638EC6";
        uint argb = HexToArgb(hex);
        // 用白色按 (1-t) 比例稀释；t 越大颜色越深
        uint mixed = LerpArgb(0xFFFFFFFF, argb, t * 0.85);
        style.BackgroundHex = $"#{(mixed & 0x00FFFFFF):X6}";
    }

    /// <summary>IconSet 占位渲染：根据值在范围中的分位插入 ▲▶▼ 等占位字符到 FormattedText 前缀。</summary>
    private static void ApplyIconSet(ConditionalFormatRule rule, XLCellValue value, IrCellStyle style)
    {
        if (!rule.TryGetPosition(value, out var t)) return;
        string icon = t >= 2.0 / 3 ? "▲" : t >= 1.0 / 3 ? "▶" : "▼";
        string color = t >= 2.0 / 3 ? "#2E7D32" : t >= 1.0 / 3 ? "#F9A825" : "#C62828";
        // 通过字体颜色提示；图标作为前缀写入 FontFamily 不合适，这里只调字体颜色 + 在样式上记一个标识。
        style.FontColorHex = color;
        style.IconPrefix = icon;
    }

    private static uint HexToArgb(string hex)
    {
        var s = hex.TrimStart('#');
        if (s.Length == 6) s = "FF" + s;
        return uint.Parse(s, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static uint LerpArgb(uint a, uint b, double t)
    {
        byte ar = (byte)((a >> 16) & 0xFF), ag = (byte)((a >> 8) & 0xFF), ab = (byte)(a & 0xFF);
        byte br = (byte)((b >> 16) & 0xFF), bg = (byte)((b >> 8) & 0xFF), bb = (byte)(b & 0xFF);
        byte r = (byte)(ar + (br - ar) * t);
        byte g = (byte)(ag + (bg - ag) * t);
        byte bl = (byte)(ab + (bb - ab) * t);
        return 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | bl;
    }

    private sealed record WorksheetChart(byte[] Data, (int Row, int Column)? Anchor);

    private static Dictionary<string, List<WorksheetChart>> ExtractChartsByOpenXml(
        Stream stream, long origPos, ConversionOptions options, IReadOnlyDictionary<string, IXLRange[]> printAreasBySheet,
        CancellationToken cancellationToken)
    {
        var map = new Dictionary<string, List<WorksheetChart>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            stream.Position = origPos;
            using var doc = SpreadsheetDocument.Open(stream, isEditable: false);
            var wbPart = doc.WorkbookPart;
            if (wbPart?.Workbook?.Sheets == null) return map;

            foreach (var sheet in wbPart.Workbook.Sheets.Elements<DocumentFormat.OpenXml.Spreadsheet.Sheet>())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var rid = sheet.Id?.Value;
                var name = sheet.Name?.Value;
                if (string.IsNullOrEmpty(rid) || string.IsNullOrEmpty(name) ||
                    !printAreasBySheet.TryGetValue(name, out var areas)) continue;
                if (wbPart.GetPartById(rid) is not WorksheetPart wsPart) continue;

                var list = new List<WorksheetChart>();
                if (wsPart.DrawingsPart is { } drawing)
                {
                    var anchors = drawing.WorksheetDrawing?.Descendants<ChartReference>().ToLookup(reference => reference.Id?.Value);
                    foreach (var dp in drawing.ChartParts)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        try
                        {
                            var placements = anchors?[drawing.GetIdOfPart(dp)].Select(GetChartAnchor).ToArray() ?? [];
                            if (placements.Length == 0) placements = [null];
                            if (areas.Length > 0)
                                placements = placements.Where(anchor => areas.Any(area => IsChartInArea(anchor, area))).ToArray();
                            if (placements.Length == 0) continue;

                            var data = ChartDataExtractor.Extract(dp);
                            if (data == null) continue;
                            var png = ChartRenderer.Render(data, options.ChartRenderDpi, options.ChartFontFamily);
                            if (png == null || png.Length == 0) continue;
                            foreach (var placement in placements)
                                list.Add(new WorksheetChart(png, placement));
                        }
                        catch { }
                    }
                }
                if (list.Count > 0) map[name!] = list;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 静默：图表抽取失败时跳过，不影响其余内容
        }
        finally
        {
            try { stream.Position = origPos; } catch { }
        }
        return map;
    }

    private static bool IsChartInArea((int Row, int Column)? anchor, IXLRange? area)
        => area == null || anchor is { } position && RangeContains(area, position.Row, position.Column);

    private static (int Row, int Column)? GetChartAnchor(ChartReference reference)
    {
        var marker = reference.Ancestors<Xdr.TwoCellAnchor>().FirstOrDefault()?.FromMarker
            ?? reference.Ancestors<Xdr.OneCellAnchor>().FirstOrDefault()?.FromMarker;
        return int.TryParse(marker?.RowId?.Text, out var row) &&
               int.TryParse(marker?.ColumnId?.Text, out var column)
            ? (row + 1, column + 1) : null;
    }

    private static string? ColorToHex(XLColor? color)
    {
        if (color == null) return null;
        try
        {
            var c = color.Color;
            if (c.A == 0) return null;
            return $"#{c.R:X2}{c.G:X2}{c.B:X2}";
        }
        catch { return null; }
    }

    private static string? ExtractBorderColor(IXLBorder b)
    {
        if (b == null) return null;
        return ColorToHex(b.TopBorderColor)
            ?? ColorToHex(b.BottomBorderColor)
            ?? ColorToHex(b.LeftBorderColor)
            ?? ColorToHex(b.RightBorderColor)
            ?? "#000000";
    }

    /// <summary>
    /// 提取单元格填充颜色：仅当 PatternType 为非 None 时返回有效值。
    /// Solid 模式下颜色实际取自 BackgroundColor；其他图案模式 (Gray/DarkHorizontal 等)
    /// 在 PDF 中没有原生支持，按 PatternColor 与 BackgroundColor 的简单混合近似。
    /// 这避免了"无填充"单元格仍被强制写入 #FFFFFF 背景导致覆盖页面底色的问题。
    /// </summary>
    private static string? ExtractFillColor(IXLFill fill)
    {
        if (fill == null) return null;
        try
        {
            if (fill.PatternType == XLFillPatternValues.None) return null;
            if (fill.PatternType == XLFillPatternValues.Solid)
                return ColorToHex(fill.BackgroundColor);
            // 其他图案：取 PatternColor，回退到 BackgroundColor。
            return ColorToHex(fill.PatternColor) ?? ColorToHex(fill.BackgroundColor);
        }
        catch { return null; }
    }

    private static bool HasAnyBorder(IXLBorder b)
    {
        if (b == null) return false;
        return b.TopBorder != XLBorderStyleValues.None
            || b.BottomBorder != XLBorderStyleValues.None
            || b.LeftBorder != XLBorderStyleValues.None
            || b.RightBorder != XLBorderStyleValues.None;
    }

    /// <summary>将 Excel 边框样式映射到磅值厚度（用于 QuestPDF Border*）。</summary>
    private static double MapBorderThickness(XLBorderStyleValues s) => s switch
    {
        XLBorderStyleValues.None => 0,
        XLBorderStyleValues.Hair => 0.25,
        XLBorderStyleValues.Thin => 0.5,
        XLBorderStyleValues.Dotted => 0.5,
        XLBorderStyleValues.Dashed => 0.5,
        XLBorderStyleValues.DashDot => 0.5,
        XLBorderStyleValues.DashDotDot => 0.5,
        XLBorderStyleValues.Medium => 1.0,
        XLBorderStyleValues.MediumDashed => 1.0,
        XLBorderStyleValues.MediumDashDot => 1.0,
        XLBorderStyleValues.MediumDashDotDot => 1.0,
        XLBorderStyleValues.SlantDashDot => 1.0,
        XLBorderStyleValues.Thick => 1.75,
        XLBorderStyleValues.Double => 1.5,
        _ => 0.5,
    };

    private static IrBorders? ExtractBorders(IXLBorder b)
    {
        if (b == null) return null;
        if (b.TopBorder == XLBorderStyleValues.None
            && b.RightBorder == XLBorderStyleValues.None
            && b.BottomBorder == XLBorderStyleValues.None
            && b.LeftBorder == XLBorderStyleValues.None) return null;

        IrBorder? Make(XLBorderStyleValues s, XLColor color)
        {
            var t = MapBorderThickness(s);
            if (t <= 0) return null;
            // Excel 边框默认颜色为 Auto（黑色），未取到具体颜色时回退到 #000000，
            // 而不是更浅的 #666666，否则边框会看起来偏灰，与 Excel 视觉不符。
            return new IrBorder { Thickness = t, ColorHex = ColorToHex(color) ?? "#000000" };
        }

        return new IrBorders
        {
            Top = Make(b.TopBorder, b.TopBorderColor),
            Right = Make(b.RightBorder, b.RightBorderColor),
            Bottom = Make(b.BottomBorder, b.BottomBorderColor),
            Left = Make(b.LeftBorder, b.LeftBorderColor),
        };
    }

    private static HorizontalAlign MapH(XLAlignmentHorizontalValues h, IXLCell? cell = null) => h switch
    {
        XLAlignmentHorizontalValues.Center or XLAlignmentHorizontalValues.CenterContinuous => HorizontalAlign.Center,
        XLAlignmentHorizontalValues.Right => HorizontalAlign.Right,
        XLAlignmentHorizontalValues.Justify or XLAlignmentHorizontalValues.Distributed => HorizontalAlign.Justify,
        XLAlignmentHorizontalValues.Left => HorizontalAlign.Left,
        // General 默认：Excel 对数字/日期/时间右对齐、布尔居中、其余左对齐。
        _ => cell == null ? HorizontalAlign.Left : (cell.DataType switch
        {
            XLDataType.Number or XLDataType.DateTime or XLDataType.TimeSpan => HorizontalAlign.Right,
            XLDataType.Boolean => HorizontalAlign.Center,
            _ => HorizontalAlign.Left,
        }),
    };

    private static VerticalAlign MapV(XLAlignmentVerticalValues v) => v switch
    {
        XLAlignmentVerticalValues.Center => VerticalAlign.Middle,
        XLAlignmentVerticalValues.Top => VerticalAlign.Top,
        // Excel 默认垂直对齐为 Bottom。
        _ => VerticalAlign.Bottom,
    };

    private static string MakeSheetAnchor(int index, string name)
    {
        var safe = string.Concat((name ?? string.Empty).Where(c => char.IsLetterOrDigit(c)));
        if (safe.Length > 24) safe = safe.Substring(0, 24);
        return $"sheet_{index:D3}_{safe}";
    }

    /// <summary>
    /// 从 ClosedXML 工作表的 PageSetup 构建 IR 节属性，覆盖方向、纸张大小、页边距、缩放与适配页数。
    /// </summary>
    private static IrSectionProperties? BuildSectionFromPageSetup(IXLWorksheet ws, string? sourceFileName)
    {
        try
        {
            var ps = ws.PageSetup;
            if (ps == null) return null;
            var sec = new IrSectionProperties
            {
                Orientation = ps.PageOrientation == XLPageOrientation.Landscape
                    ? PageOrientation.Landscape
                    : PageOrientation.Portrait,
                // ClosedXML 的页边距单位是英寸；1 in = 72 pt。
                MarginTopPt = ps.Margins?.Top * 72,
                MarginBottomPt = ps.Margins?.Bottom * 72,
                MarginLeftPt = ps.Margins?.Left * 72,
                MarginRightPt = ps.Margins?.Right * 72,
                HeaderMarginPt = ps.Margins?.Header * 72,
                FooterMarginPt = ps.Margins?.Footer * 72,
                Scale = ps.Scale > 0 ? ps.Scale : (int?)null,
                FitToPagesWide = ps.PagesWide > 0 ? ps.PagesWide : (int?)null,
                FitToPagesTall = ps.PagesTall > 0 ? ps.PagesTall : (int?)null,
                PrintDownThenOver = ps.PageOrder == XLPageOrderValues.DownThenOver,
            };

            try { sec.CenterHorizontally = ps.CenterHorizontally; } catch { }
            try { sec.CenterVertically = ps.CenterVertically; } catch { }

            // 简化的常见纸张尺寸映射（pt）。未识别时不设，沿用 IR 默认。
            (double w, double h)? size = ps.PaperSize switch
            {
                XLPaperSize.A4Paper => (595, 842),
                XLPaperSize.A3Paper => (842, 1191),
                XLPaperSize.A5Paper => (420, 595),
                XLPaperSize.LetterPaper => (612, 792),
                XLPaperSize.LegalPaper => (612, 1008),
                _ => null,
            };
            if (size.HasValue)
            {
                sec.PageWidthPt = size.Value.w;
                sec.PageHeightPt = size.Value.h;
            }

            // 页眉/页脚：把 ClosedXML 的左/中/右 拼接为 "left\tcenter\tright" 文本，
            // 然后展开 &P/&N/&D/&T/&A/&F 等占位为 IrRun（FieldKind / 静态文本）。
            try
            {
                AddHfParagraph(sec.HeaderParagraphs, ps.Header, ws.Name, isHeader: true, sourceFileName);
                AddHfParagraph(sec.FooterParagraphs, ps.Footer, ws.Name, isHeader: false, sourceFileName);
            }
            catch { }

            return sec;
        }
        catch
        {
            return null;
        }
    }

    private static void AddHfParagraph(List<IrParagraph> sink, IXLHeaderFooter? hf, string sheetName, bool isHeader, string? sourceFileName)
    {
        if (hf == null) return;
        // 取 odd（默认）三段
        string left = SafeHfText(() => hf.Left.GetText(XLHFOccurrence.OddPages));
        string center = SafeHfText(() => hf.Center.GetText(XLHFOccurrence.OddPages));
        string right = SafeHfText(() => hf.Right.GetText(XLHFOccurrence.OddPages));
        if (string.IsNullOrEmpty(left) && string.IsNullOrEmpty(center) && string.IsNullOrEmpty(right)) return;

        // 用三个段落表示左/中/右对齐
        if (!string.IsNullOrEmpty(left))
        {
            var p = new IrParagraph { Alignment = HorizontalAlign.Left };
            ExpandHfText(p, left, sheetName, sourceFileName);
            if (p.Runs.Count > 0) sink.Add(p);
        }
        if (!string.IsNullOrEmpty(center))
        {
            var p = new IrParagraph { Alignment = HorizontalAlign.Center };
            ExpandHfText(p, center, sheetName, sourceFileName);
            if (p.Runs.Count > 0) sink.Add(p);
        }
        if (!string.IsNullOrEmpty(right))
        {
            var p = new IrParagraph { Alignment = HorizontalAlign.Right };
            ExpandHfText(p, right, sheetName, sourceFileName);
            if (p.Runs.Count > 0) sink.Add(p);
        }
    }

    private static string SafeHfText(Func<string?> get)
    {
        try { return get() ?? string.Empty; } catch { return string.Empty; }
    }

    /// <summary>展开 Excel 页眉页脚 &amp; 占位符为 IR Run 集合。</summary>
    private static void ExpandHfText(IrParagraph p, string raw, string sheetName, string? sourceFileName)
    {
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < raw.Length; i++)
        {
            char ch = raw[i];
            if (ch == '&' && i + 1 < raw.Length)
            {
                char code = raw[++i];
                // 跳过字体/样式格式开关：&"...,..."、&数字（字号）、&B/&I/&U/&S/&E/&X/&Y/&K... 等
                if (code == '"')
                {
                    // 跳到下一个引号
                    int end = raw.IndexOf('"', i + 1);
                    i = end < 0 ? raw.Length - 1 : end;
                    continue;
                }
                if (char.IsDigit(code))
                {
                    while (i + 1 < raw.Length && char.IsDigit(raw[i + 1])) i++;
                    continue;
                }
                if ("BIUSEXYK".IndexOf(char.ToUpperInvariant(code)) >= 0)
                {
                    // 颜色 &K 后跟 6 位十六进制
                    if (char.ToUpperInvariant(code) == 'K')
                    {
                        int take = Math.Min(6, raw.Length - i - 1);
                        i += take;
                    }
                    continue;
                }
                // 字段类
                FlushHfStatic(p, sb);
                switch (char.ToUpperInvariant(code))
                {
                    case 'P':
                        p.Runs.Add(new IrRun { Text = "#", FieldKind = RunFieldKind.Page, IsPageNumberField = true });
                        break;
                    case 'N':
                        p.Runs.Add(new IrRun { Text = "#", FieldKind = RunFieldKind.NumPages, IsPageCountField = true });
                        break;
                    case 'D':
                        p.Runs.Add(new IrRun { Text = "#", FieldKind = RunFieldKind.Date });
                        break;
                    case 'T':
                        p.Runs.Add(new IrRun { Text = "#", FieldKind = RunFieldKind.Time });
                        break;
                    case 'A':
                        p.Runs.Add(new IrRun { Text = sheetName, FieldKind = RunFieldKind.SheetName });
                        break;
                    case 'F':
                        p.Runs.Add(new IrRun { Text = string.IsNullOrEmpty(sourceFileName) ? string.Empty : Path.GetFileName(sourceFileName), FieldKind = RunFieldKind.FileName });
                        break;
                    case 'Z':
                        p.Runs.Add(new IrRun { Text = string.IsNullOrEmpty(sourceFileName) ? string.Empty : (Path.GetDirectoryName(sourceFileName) ?? string.Empty), FieldKind = RunFieldKind.FilePath });
                        break;
                    case '&':
                        sb.Append('&');
                        break;
                    case 'L':
                    case 'C':
                    case 'R':
                        // 对齐分隔符已展开为 3 段，这里忽略
                        break;
                    default:
                        // 未识别的代码：忽略
                        break;
                }
                continue;
            }
            sb.Append(ch);
        }
        FlushHfStatic(p, sb);
    }

    private static void FlushHfStatic(IrParagraph p, System.Text.StringBuilder sb)
    {
        if (sb.Length == 0) return;
        p.Runs.Add(new IrRun { Text = sb.ToString() });
        sb.Clear();
    }

    /// <summary>
    /// 估算工作簿默认字体下数字 '0' 的最大像素宽度（96 DPI）。
    /// 优先用 SkiaSharp 实测：以默认字体加载 SKFont，按 96DPI 度量数字 '0' 的宽度；
    /// 失败时回退到经验系数（与 Excel 常见字体接近）。
    /// </summary>
    private static double MeasureMaxDigitWidthPx(XLWorkbook wb)
    {
        var font = wb.Style?.Font;
        double size = font?.FontSize > 0 ? font.FontSize : 11.0;
        string name = string.IsNullOrEmpty(font?.FontName) ? "Calibri" : font!.FontName;

        // SkiaSharp 实测路径：尝试匹配字体并按字体度量数字 '0' 的宽度（已含 96DPI 转换）。
        try
        {
            using var typeface = SkiaSharp.SKTypeface.FromFamilyName(name) ?? SkiaSharp.SKTypeface.Default;
            if (typeface != null)
            {
                using var skFont = new SkiaSharp.SKFont(typeface, (float)(size * 96.0 / 72.0));
                float w = skFont.MeasureText("0");
                if (w > 0)
                {
                    // Excel 习惯将 MDW 向下取整为整数像素
                    return Math.Max(1.0, Math.Floor(w));
                }
            }
        }
        catch { /* 回退到经验值 */ }

        try
        {
            // 常见字体的 '0' 字符在 96DPI 下约为：fontSize * factor 像素。
            double factor = name switch
            {
                "Calibri" => 0.55,
                "Arial" => 0.56,
                "Times New Roman" => 0.50,
                "Microsoft YaHei" => 0.55,
                "宋体" or "SimSun" => 0.50,
                _ => 0.55,
            };
            double px = size * 96.0 / 72.0 * factor;
            return Math.Max(1.0, Math.Floor(px));
        }
        catch
        {
            return 7.0;
        }
    }
}
