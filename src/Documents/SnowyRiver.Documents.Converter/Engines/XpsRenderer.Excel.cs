#if SR_WINDOWS
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using SnowyRiver.Documents.Converter.Abstractions;
using SnowyRiver.Documents.Converter.Model;

namespace SnowyRiver.Documents.Converter.Engines;

internal static partial class XpsRenderer
{
    private static DocumentPaginator BuildExcelPaginator(IrDocument ir, ConversionOptions options,
        CancellationToken cancellationToken)
    {
        const double dipPerPoint = 96.0 / 72.0;
        var sections = new List<DocumentPaginator>();
        IrSectionProperties? setup = null;
        FlowDocument? current = null;

        FlowDocument CurrentDocument()
        {
            if (current != null) return current;
            double width = setup?.PageWidthPt ?? ir.PageWidthPt;
            double height = setup?.PageHeightPt ?? ir.PageHeightPt;
            if (setup != null && (setup.Orientation == PageOrientation.Landscape ? width < height : width > height))
                (width, height) = (height, width);

            current = new FlowDocument
            {
                PageWidth = width * dipPerPoint,
                PageHeight = height * dipPerPoint,
                PagePadding = new Thickness(
                    (setup?.MarginLeftPt ?? ir.MarginPt) * dipPerPoint,
                    (setup?.MarginTopPt ?? ir.MarginPt) * dipPerPoint,
                    (setup?.MarginRightPt ?? ir.MarginPt) * dipPerPoint,
                    (setup?.MarginBottomPt ?? ir.MarginPt) * dipPerPoint),
                ColumnWidth = double.PositiveInfinity,
                FontFamily = new FontFamily(options.DefaultFontFamily),
                FontSize = (ir.DefaultFontSizePt ?? 11) * dipPerPoint,
            };
            var paginator = ((IDocumentPaginatorSource)current).DocumentPaginator;
            if (paginator is DynamicDocumentPaginator dynamicPaginator) dynamicPaginator.IsBackgroundPaginationEnabled = false;
            sections.Add(paginator);
            return current;
        }

        foreach (var block in ir.Blocks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (block.Section != null)
            {
                setup = block.Section;
                current = null;
            }
            else if (block.PageBreak != null)
            {
                current = null;
            }
            else if (block.Paragraph != null)
            {
                CurrentDocument().Blocks.Add(BuildFlowParagraph(block.Paragraph, options));
            }
            else if (block.Image != null)
            {
                var picture = BuildFlowImage(block.Image);
                if (picture != null) CurrentDocument().Blocks.Add(picture);
            }
            else if (block.Table != null)
            {
                AppendExcelTable(block.Table);
            }
        }

        if (sections.Count == 0) CurrentDocument().Blocks.Add(new Paragraph());
        return new ExcelDocumentPaginator(sections, cancellationToken);

        void AppendExcelTable(IrTable source)
        {
            var firstDocument = CurrentDocument();
            double contentWidth = Math.Max(1,
                (firstDocument.PageWidth - firstDocument.PagePadding.Left - firstDocument.PagePadding.Right) / dipPerPoint);
            var table = TableLayoutHelper.ApplyExcelScaling(source, setup, contentWidth);
            var titleRows = table.PrintTitleRowCount;
            var titleCols = table.PrintTitleColCount;
            if (titleRows == 0 && table.HorizontalPageBreakRowIndices.Count == 0 &&
                table.VerticalPageBreakColIndices.Count == 0)
            {
                firstDocument.Blocks.Add(BuildFlowTable(table, options, cancellationToken));
                return;
            }

            var slicer = new TableLayoutHelper.TableSlicer(table);
            bool first = true;
            foreach (var (rowStart, rowEnd, colStart, colEnd) in
                TableLayoutHelper.EnumeratePageSlices(table, setup?.PrintDownThenOver == true))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!first) current = null;
                first = false;
                if (titleRows == 0 || rowEnd <= titleRows)
                {
                    var slice = slicer.Slice(rowStart, rowEnd, colStart, colEnd, titleRows, titleCols);
                    CurrentDocument().Blocks.Add(BuildFlowTable(slice, options, cancellationToken));
                    continue;
                }

                int previousPageRows = 24;
                for (int start = Math.Max(rowStart, titleRows); start < rowEnd;)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var document = CurrentDocument();
                    int next = FindLastExcelRow(start, rowEnd, previousPageRows, Fits);
                    if (next == start && document.Blocks.Count > 0)
                    {
                        current = null;
                        document = CurrentDocument();
                        next = FindLastExcelRow(start, rowEnd, previousPageRows, Fits);
                    }

                    // A single oversized row can span pages. Make progress and leave its rendering to WPF.
                    next = Math.Max(next, start + 1);
                    document.Blocks.Add(BuildCandidate(next));
                    previousPageRows = next - start;
                    start = next;
                    if (start < rowEnd) current = null;

                    System.Windows.Documents.Table BuildCandidate(int end) => BuildFlowTable(
                        slicer.Slice(start, end, colStart, colEnd, titleRows, titleCols), options, cancellationToken);

                    bool Fits(int end)
                    {
                        var candidate = BuildCandidate(end);
                        document.Blocks.Add(candidate);
                        try
                        {
                            var paginator = ((IDocumentPaginatorSource)document).DocumentPaginator;
                            return paginator.GetPage(1) == DocumentPage.Missing;
                        }
                        finally
                        {
                            document.Blocks.Remove(candidate);
                        }
                    }
                }
            }
        }
    }

    private static int FindLastExcelRow(int start, int end, int previousPageRows, Func<int, bool> fits)
    {
        int lower = start;
        int candidate = Math.Min(start + previousPageRows, end);
        while (fits(candidate))
        {
            lower = candidate;
            if (candidate == end) return end;
            candidate = Math.Min(end, start + 2 * (candidate - start));
        }
        int upper = candidate - 1;

        while (lower < upper)
        {
            candidate = lower + (upper - lower + 1) / 2;
            if (fits(candidate)) lower = candidate;
            else upper = candidate - 1;
        }
        return lower;
    }

    private sealed class ExcelDocumentPaginator : DocumentPaginator
    {
        private readonly List<(int End, DocumentPaginator Paginator)> _sections = [];
        private readonly CancellationToken _cancellationToken;

        public ExcelDocumentPaginator(List<DocumentPaginator> sections, CancellationToken cancellationToken)
        {
            _cancellationToken = cancellationToken;
            PageSize = sections[0].PageSize;
            foreach (var paginator in sections)
            {
                cancellationToken.ThrowIfCancellationRequested();
                paginator.ComputePageCount();
                PageCount += paginator.PageCount;
                _sections.Add((PageCount, paginator));
            }
        }

        public override bool IsPageCountValid => true;
        public override int PageCount { get; }
        public override Size PageSize { get; set; }
        public override IDocumentPaginatorSource? Source => null;

        public override DocumentPage GetPage(int pageNumber)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            int firstPage = 0;
            foreach (var (end, paginator) in _sections)
            {
                if (pageNumber < end) return paginator.GetPage(pageNumber - firstPage);
                firstPage = end;
            }
            return DocumentPage.Missing;
        }
    }
}
#endif
