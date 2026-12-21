using SnowyRiver.Documents.Converter.Model;

namespace SnowyRiver.Documents.Converter.Engines;

/// <summary>
/// 表格分页 / 标题重复 / Excel 打印缩放的共享助手。
/// </summary>
internal static class TableLayoutHelper
{
    public static int GetRepeatableHeaderCount(IrTable table)
    {
        int boundary = Math.Clamp(table.HeaderRowCount, 0, table.Rows.Count);
        // PDF headers and bodies use separate grids. Keep every crossing merge in the body grid.
        for (int row = boundary - 1; row >= 0; row--)
            if (table.Rows[row].Cells.Any(cell => !cell.Suppressed && cell.RowSpan > boundary - row))
                boundary = row;
        return boundary;
    }

    /// <summary>把分页索引列表转成 [start, end) 半开区间序列。</summary>
    public static List<(int start, int end)> SliceRanges(IEnumerable<int> breaks, int total)
    {
        var slices = new List<(int start, int end)>();
        int prev = 0;
        foreach (var b in breaks.Where(i => i > 0 && i < total).Distinct().OrderBy(i => i))
        {
            if (b <= prev) continue;
            slices.Add((prev, b));
            prev = b;
        }
        slices.Add((prev, total));
        return slices;
    }

    public static IEnumerable<(int RowStart, int RowEnd, int ColStart, int ColEnd)> EnumeratePageSlices(
        IrTable table, bool downThenOver)
    {
        var rows = SliceRanges(table.HorizontalPageBreakRowIndices, table.Rows.Count);
        var columns = SliceRanges(table.VerticalPageBreakColIndices, table.ColumnCount);
        for (int page = 0; page < rows.Count * columns.Count; page++)
        {
            int row = downThenOver ? page % rows.Count : page / columns.Count;
            int col = downThenOver ? page / rows.Count : page % columns.Count;
            yield return (rows[row].start, rows[row].end, columns[col].start, columns[col].end);
        }
    }

    /// <summary>从原表中切出 [rowStart,rowEnd)×[colStart,colEnd)，并在切片头部重复 PrintTitle 行/列。</summary>
    public static IrTable SliceTable(IrTable src, int rowStart, int rowEnd, int colStart, int colEnd, int titleRows, int titleCols)
        => new TableSlicer(src).Slice(rowStart, rowEnd, colStart, colEnd, titleRows, titleCols);

    internal sealed class TableSlicer(IrTable source)
    {
        private readonly List<MergeAnchor> _anchors = IndexMerges(source);
        private readonly int _columnCount = source.ColumnCount;

        public IrTable Slice(int rowStart, int rowEnd, int colStart, int colEnd, int titleRows, int titleCols)
        {
            var rows = SelectIndices(rowStart, rowEnd, titleRows, source.Rows.Count);
            var columns = SelectIndices(colStart, colEnd, titleCols, _columnCount);
            return ProjectTable(source, rows, columns, LowerBound(rows, Math.Max(source.HeaderRowCount, titleRows)),
                _anchors, reorderTitles: false);
        }
    }

    public static IrTable OrderPrintTitles(IrTable src, int[] rows, int[] columns, int headerRows)
        => ProjectTable(src, rows, columns, headerRows, IndexMerges(src), reorderTitles: true);

    private readonly record struct MergeAnchor(int Row, int Column, IrCell Cell);

    private static List<MergeAnchor> IndexMerges(IrTable table)
    {
        var anchors = new List<MergeAnchor>();
        for (int row = 0; row < table.Rows.Count; row++)
        {
            var cells = table.Rows[row].Cells;
            for (int column = 0; column < cells.Count; column++)
            {
                var cell = cells[column];
                if (!cell.Suppressed && (cell.RowSpan > 1 || cell.ColSpan > 1))
                    anchors.Add(new MergeAnchor(row, column, cell));
            }
        }
        return anchors;
    }

    private static IrTable ProjectTable(IrTable src, int[] rows, int[] columns, int headerRows,
        List<MergeAnchor> anchors, bool reorderTitles)
    {
        var dst = new IrTable
        {
            HeaderRowCount = headerRows,
            PrintGridlines = src.PrintGridlines,
        };
        dst.ColumnWidthsPt.Capacity = columns.Length;
        dst.Rows.Capacity = rows.Length;

        foreach (var column in columns)
            dst.ColumnWidthsPt.Add(column < src.ColumnWidthsPt.Count ? src.ColumnWidthsPt[column] : null);

        foreach (var index in rows)
        {
            var sourceRow = src.Rows[index];
            var row = new IrRow { HeightPt = sourceRow.HeightPt, CantSplit = sourceRow.CantSplit };
            row.Cells.Capacity = columns.Length;
            foreach (var column in columns)
                row.Cells.Add(column < sourceRow.Cells.Count ? sourceRow.Cells[column] : new IrCell());
            dst.Rows.Add(row);
        }

        // Move clipped anchors into each page and keep their spans inside the selected grid.
        if (rows.Length == 0 || columns.Length == 0) return dst;
        foreach (var (row, column, cell) in anchors)
        {
            if (reorderTitles)
            {
                int sourceRowSlot = Array.IndexOf(rows, row);
                int sourceColumnSlot = Array.IndexOf(columns, column);
                if (sourceRowSlot >= 0 && sourceColumnSlot >= 0)
                    dst.Rows[sourceRowSlot].Cells[sourceColumnSlot] = new IrCell { Suppressed = true };
                var keepContent = true;
                foreach (var (top, bottom) in ProjectSpans(rows, row, cell.RowSpan))
                {
                    foreach (var (left, right) in ProjectSpans(columns, column, cell.ColSpan))
                    {
                        var anchor = keepContent ? cell : new IrCell { Style = cell.Style };
                        dst.Rows[top].Cells[left] = anchor.WithSpan(bottom - top, right - left);
                        keepContent = false;
                    }
                }
                continue;
            }

            if (row > rows[^1]) break;
            if (row + cell.RowSpan <= rows[0] || column > columns[^1] || column + cell.ColSpan <= columns[0]) continue;
            var firstRow = LowerBound(rows, row);
            var endRow = LowerBound(rows, row + cell.RowSpan);
            var firstCol = LowerBound(columns, column);
            var endCol = LowerBound(columns, column + cell.ColSpan);
            if (firstRow >= endRow || firstCol >= endCol) continue;
            var rowSpan = endRow - firstRow;
            var colSpan = endCol - firstCol;
            dst.Rows[firstRow].Cells[firstCol] = rowSpan == cell.RowSpan && colSpan == cell.ColSpan
                ? cell : cell.WithSpan(rowSpan, colSpan);
        }

        return dst;
    }

    private static IEnumerable<(int Start, int End)> ProjectSpans(int[] indices, int start, int span)
    {
        int index = 0;
        while (index < indices.Length)
        {
            if (indices[index] < start || indices[index] - start >= span)
            {
                index++;
                continue;
            }
            int first = index++;
            while (index < indices.Length && indices[index] >= start && indices[index] - start < span) index++;
            yield return (first, index);
        }
    }

    private static int[] SelectIndices(int start, int end, int titles, int count)
    {
        titles = Math.Clamp(titles, 0, count);
        start = Math.Max(start, titles);
        end = Math.Clamp(end, 0, count);
        var indices = new int[titles + Math.Max(0, end - start)];
        for (int index = 0; index < titles; index++) indices[index] = index;
        for (int index = titles; index < indices.Length; index++) indices[index] = start + index - titles;
        return indices;
    }

    private static int LowerBound(int[] indices, int value)
    {
        var index = Array.BinarySearch(indices, value);
        return index < 0 ? ~index : index;
    }

    /// <summary>
    /// 按 Excel 节属性的 Scale/FitToPagesWide 缩放表格列宽，必要时返回新副本。
    /// 不修改原表。<paramref name="contentWidthPt"/> 为页面可用宽度（除去左右边距）。
    /// </summary>
    public static IrTable ApplyExcelScaling(IrTable src, IrSectionProperties? props, double contentWidthPt)
    {
        double factor = 1.0;
        if (props?.Scale is { } pct && pct > 0 && pct != 100) factor *= pct / 100.0;
        // FitToPagesWide：将列总宽缩到 N 页内（仅当当前总宽 > N×可用宽时缩小）。
        // 注意：早期实现要求所有列宽都 HasValue 才进行缩放，但实际表格末尾常出现未设宽度的列，
        // 一旦存在 null 列就会整张表都不缩，进而触发 QuestPDF 横向 Wrap。
        // 这里改为按"已知列宽之和"判断是否需要缩放：只要已知列总宽超出可用宽度，就按比例缩放
        // （未知列宽保持为 null，由 RenderTable 兜底）。
        bool hasAnyKnown = src.ColumnWidthsPt.Any(w => w.HasValue);
        double knownSum = hasAnyKnown ? src.ColumnWidthsPt.Where(w => w.HasValue).Sum(w => w!.Value) : 0;
        double scaledKnownSum = knownSum * factor;
        if (hasAnyKnown && props?.FitToPagesWide is { } pages && pages > 0 && contentWidthPt > 0)
        {
            double maxAllowed = pages * contentWidthPt;
            if (scaledKnownSum > maxAllowed && scaledKnownSum > 0)
                factor *= maxAllowed / scaledKnownSum;
        }

        // FitToPagesTall：按设置的总行高与可用页高估算需要纵向缩小的比例。
        // 这里只记录纵向缩放比 vFactor，最后通过缩小 IrRow.HeightPt（最小 0.5×）应用，
        // 不影响列宽因子 factor。这样可避免“缩列宽反而让行更高”的副作用。
        double vFactor = 1.0;
        if (props?.FitToPagesTall is { } pagesTall && pagesTall > 0)
        {
            double rowHeightSum = src.Rows.Where(r => r.HeightPt.HasValue).Sum(r => r.HeightPt!.Value);
            // 简化估算：扣除常见上下边距（约 72pt）后，A4 每页可用高度约 770pt；
            // 若实际页高/边距已由节属性给出，则按节属性更精确计算。
            double pageHt = props.PageHeightPt ?? 842;
            double mt = props.MarginTopPt ?? 36;
            double mb = props.MarginBottomPt ?? 36;
            double pageContentHt = Math.Max(100, pageHt - mt - mb);
            double maxAllowedHt = pagesTall * pageContentHt;
            if (rowHeightSum > maxAllowedHt && maxAllowedHt > 0)
                vFactor = Math.Max(0.5, maxAllowedHt / rowHeightSum);
        }

        // 兜底：无论 props 是否提供 Scale/FitToPagesWide，只要已知列宽之和超出单页可用宽度，
        // 就按比例进一步缩小，避免 QuestPDF 因横向放不下而抛 DocumentLayoutException(Wrap)。
        if (hasAnyKnown && contentWidthPt > 0)
        {
            double currentSum = knownSum * factor;
            if (currentSum > contentWidthPt && currentSum > 0)
                factor *= contentWidthPt / currentSum;
        }

        // 与 RenderTable 中的 MinTableColumnWidthPt 协同：渲染时每列宽度会被抬高到不小于该下限，
        // 抬高后的总宽若仍超出 contentWidthPt，则会触发 RelativeColumn 回退，列宽比例随之被破坏。
        // 这里在缩放阶段就基于"抬高后的列宽之和"再做一次收敛迭代，使最终 ConstantColumn 的总宽
        // 即便扣除最小列宽下限也能放进可用宽度内，从而尽量保留 Excel 原始列宽比例。
        if (hasAnyKnown && contentWidthPt > 0)
        {
            double minPt = PdfRenderer.MinTableColumnWidthPt;
            var widths = src.ColumnWidthsPt.Where(w => w.HasValue).Select(w => w!.Value).ToList();
            for (int iter = 0; iter < 8; iter++)
            {
                double clamped = widths.Sum(w => Math.Max(minPt, w * factor));
                if (clamped <= contentWidthPt || clamped <= 0) break;
                // 仅 max 项（即 w*factor > minPt 的列）能通过缩放来减小总宽；
                // 已经被抬高到 minPt 的列再缩小 factor 也不会变化。
                double scalable = widths.Where(w => w * factor > minPt).Sum(w => w * factor);
                double pinned = widths.Count(w => w * factor <= minPt) * minPt;
                double room = contentWidthPt - pinned;
                if (scalable <= 0 || room <= 0) break;
                double shrink = room / scalable;
                if (shrink >= 1.0 || double.IsNaN(shrink) || double.IsInfinity(shrink)) break;
                factor *= shrink;
            }
        }

        if (Math.Abs(factor - 1.0) < 1e-6 && Math.Abs(vFactor - 1.0) < 1e-6) return src;

        var dst = new IrTable
        {
            HeaderRowCount = src.HeaderRowCount,
            PrintGridlines = src.PrintGridlines,
            PrintTitleRowCount = src.PrintTitleRowCount,
            PrintTitleColCount = src.PrintTitleColCount,
        };
        foreach (var w in src.ColumnWidthsPt) dst.ColumnWidthsPt.Add(w * factor);
        if (Math.Abs(vFactor - 1.0) < 1e-6)
        {
            foreach (var r in src.Rows) dst.Rows.Add(r);
        }
        else
        {
            foreach (var r in src.Rows)
            {
                var nr = new IrRow
                {
                    HeightPt = r.HeightPt.HasValue ? r.HeightPt.Value * vFactor : r.HeightPt,
                    CantSplit = r.CantSplit,
                };
                foreach (var c in r.Cells) nr.Cells.Add(c);
                dst.Rows.Add(nr);
            }
        }
        foreach (var i in src.HorizontalPageBreakRowIndices) dst.HorizontalPageBreakRowIndices.Add(i);
        foreach (var i in src.VerticalPageBreakColIndices) dst.VerticalPageBreakColIndices.Add(i);
        return dst;
    }
}
