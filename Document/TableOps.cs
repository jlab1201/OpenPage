using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;

namespace OpenPage.Document;

/*
 * Phase 5 table model (Word-style table tools). WPF's Table/TableRow/TableCell only know one border brush per cell,
 * a background and spans, so the Word properties live in immutable records attached to the elements:
 *
 *  - TableProps on a Table (w:tblPr: style id, tblLook flags, direct tblBorders, layout, alignment, indent, preferred
 *    width, default cell margins), RowProps on a TableRow (w:trPr: height + rule, repeat as header row, can't split),
 *    CellProps on a TableCell (w:tcPr: borders, shading, vertical alignment, margins, text direction).
 *    The column grid (w:tblGrid) is GridProperty (double[] px) on the Table; it drives Table.Columns, which WPF's undo
 *    doesn't track (TableColumn isn't a TextElement), so undo/redo restores the grid through this property.
 *  - The values are attached properties registered with AffectsRender: WPF's undo records their changes like any
 *    TextElement property, and deleted elements come back with them (records are immutable, so sharing is safe).
 *    Every command is one undo step (BeginChange/EndChange around the change and the re-render).
 *  - What is shown (cell Background, BorderBrush/BorderThickness, Padding, bold/colored text from the table style) is
 *    COMPUTED from the model and the table style by TableStyles.Render. The writer never reads those display values
 *    for a table that has a model: it writes the model (DocxWriterTables.cs), so the display equals what is saved.
 *  - The reader stores what it read as a snapshot (SnapshotProperty, same record types). Preserve mode keeps the
 *    original w:tblPr / w:trPr / w:tcPr and rewrites only the properties whose value differs from the snapshot, so an
 *    untouched table round-trips unchanged.
 *  - Tables without a model (e.g. pasted through the clipboard, which drops attached properties) keep the Phase 2
 *    behaviour; a command on such a table first infers a model from what is shown (Ensure, outside undo).
 */

/// <summary>One border line (w:top, w:insideH...): OOXML val ("single", "double", "dotted", "dashed", "thick", "nil"), size in eighths of a point, color (null = auto).</summary>
public sealed record BorderSpec(string Val, int Size, Color? Color, int Space = 0)
{
    public static readonly BorderSpec None = new("nil", 0, null);

    public static BorderSpec Single(int size = 4, Color? color = null) => new("single", size, color);

    public bool IsNone => Val is null or "nil" or "none";

    /// <summary>Displayed thickness in px (at least one device pixel; a double line is drawn as a thicker line).</summary>
    public double DisplayPx => IsNone ? 0 : Val switch
    {
        "double" or "triple" or "thinThickSmallGap" or "thickThinSmallGap" => Math.Max(2.5, Size / 6.0 * 2.5),
        "thick" => Math.Max(2, Size / 6.0 * 2),
        _ => Math.Max(1, Math.Round(Size / 6.0 * 2) / 2),
    };

    /// <summary>Conflict weight (ECMA-376 17.4.66 simplified): wider lines win, double lines count three times.</summary>
    public double Weight => IsNone ? 0 : Size * (Val is "double" ? 3 : 1);

    public static BorderSpec Stronger(BorderSpec a, BorderSpec b)
    {
        if (a == null || a.IsNone) return b != null && !b.IsNone ? b : a ?? b;
        if (b == null || b.IsNone) return a;
        if (Math.Abs(a.Weight - b.Weight) > 0.01) return a.Weight > b.Weight ? a : b;
        return Brightness(a.Color) <= Brightness(b.Color) ? a : b; // equal weight: the darker one wins
    }

    private static double Brightness(Color? c) => c is Color x ? x.R * 0.299 + x.G * 0.587 + x.B * 0.114 : 0;
}

/// <summary>Borders of a table (all six) or a cell (Top/Left/Bottom/Right; Inside* unused). Null = not specified.</summary>
public sealed record Borders(BorderSpec Top, BorderSpec Left, BorderSpec Bottom, BorderSpec Right, BorderSpec InsideH = null, BorderSpec InsideV = null)
{
    public static readonly Borders Empty = new(null, null, null, null);

    public bool IsEmpty => this == Empty;

    /// <summary>Sides of o that are specified replace ours.</summary>
    public Borders Overlay(Borders o) => o == null ? this : new(
        o.Top ?? Top, o.Left ?? Left, o.Bottom ?? Bottom, o.Right ?? Right, o.InsideH ?? InsideH, o.InsideV ?? InsideV);
}

/// <summary>w:tblLook: which conditional formats of the table style apply.</summary>
public sealed record TableLook(bool FirstRow, bool LastRow, bool FirstColumn, bool LastColumn, bool BandedRows, bool BandedColumns)
{
    /// <summary>Word's default for a new table (header row, first column, banded rows).</summary>
    public static readonly TableLook Default = new(true, false, true, false, true, false);

    /// <summary>No w:tblLook in the file: nothing but banding (noHBand/noVBand default to off).</summary>
    public static readonly TableLook Missing = new(false, false, false, false, true, true);

    /// <summary>Legacy w:val bit mask (0x0020 firstRow ... 0x0400 noVBand).</summary>
    public string Hex => ((FirstRow ? 0x20 : 0) | (LastRow ? 0x40 : 0) | (FirstColumn ? 0x80 : 0) | (LastColumn ? 0x100 : 0)
                          | (BandedRows ? 0 : 0x200) | (BandedColumns ? 0 : 0x400)).ToString("X4");
}

/// <param name="StyleId">w:tblStyle (null = none).</param>
/// <param name="Fixed">w:tblLayout fixed (false = autofit).</param>
/// <param name="Align">w:jc: "left" (null), "center", "right".</param>
/// <param name="Indent">w:tblInd in px.</param>
/// <param name="WidthType">w:tblW type: "auto", "dxa" (WidthValue px), "pct" (WidthValue = fiftieths of a percent).</param>
/// <param name="CellMargins">w:tblCellMar in px (null = from the style / Word's default 0.08").</param>
public sealed record TableProps(string StyleId, TableLook Look, Borders Borders, bool Fixed, string Align, double Indent,
                                string WidthType, double WidthValue, Thickness? CellMargins)
{
    public static TableProps NewTable(string styleId = "TableGrid") =>
        new(styleId, TableLook.Default, Borders.Empty, true, null, 0, "auto", 0, null);
}

/// <param name="Height">w:trHeight in px (0 = automatic).</param>
/// <param name="HeightRule">"atLeast" or "exact" (null with Height 0).</param>
/// <param name="Header">w:tblHeader: repeat as header row at the top of each page.</param>
/// <param name="CantSplit">w:cantSplit.</param>
public sealed record RowProps(double Height, string HeightRule, bool Header, bool CantSplit)
{
    public static readonly RowProps Empty = new(0, null, false, false);
}

/// <param name="Borders">w:tcBorders (Top/Left/Bottom/Right).</param>
/// <param name="Fill">w:shd fill (null = none: the table style's shading shows).</param>
/// <param name="VAlign">w:vAlign: null/"top", "center", "bottom".</param>
/// <param name="Margins">w:tcMar in px (null = the table's).</param>
/// <param name="TextDirection">w:textDirection (kept, not displayed).</param>
public sealed record CellProps(Borders Borders, Color? Fill, string VAlign, Thickness? Margins, string TextDirection)
{
    public static readonly CellProps Empty = new(Borders.Empty, null, null, null, null);
}

/// <summary>Grid position of a cell.</summary>
public readonly record struct CellPos(int Row, int Col, int RowSpan, int ColSpan)
{
    public int LastRow => Row + RowSpan - 1;
    public int LastCol => Col + ColSpan - 1;
}

/// <summary>A table laid out on its grid: which cell covers each (row, column).</summary>
public sealed class TableMap
{
    public Table Table { get; }
    public List<TableRow> Rows { get; } = new();
    public int ColCount { get; }
    public TableCell[,] Grid { get; }
    public Dictionary<TableCell, CellPos> Pos { get; } = new();
    public int RowCount => Rows.Count;

    public TableMap(Table table)
    {
        Table = table;
        foreach (var g in table.RowGroups) Rows.AddRange(g.Rows);
        // Same placement as DocxWriter.WriteTable: cells fill the columns left free by row spans from above.
        var placed = new List<(TableCell Cell, CellPos Pos)>();
        var occupied = new HashSet<(int, int)>();
        int maxCol = table.Columns.Count;
        for (int r = 0; r < Rows.Count; r++)
        {
            int col = 0;
            foreach (var cell in Rows[r].Cells)
            {
                while (occupied.Contains((r, col))) col++;
                var p = new CellPos(r, col, Math.Max(1, Math.Min(cell.RowSpan, Rows.Count - r)), Math.Max(1, cell.ColumnSpan));
                placed.Add((cell, p));
                for (int rr = p.Row; rr <= p.LastRow; rr++)
                    for (int cc = p.Col; cc <= p.LastCol; cc++) occupied.Add((rr, cc));
                col += p.ColSpan;
                maxCol = Math.Max(maxCol, col);
            }
        }
        ColCount = Math.Max(1, maxCol);
        Grid = new TableCell[Rows.Count, ColCount];
        foreach (var (cell, p) in placed)
        {
            Pos[cell] = p;
            for (int rr = p.Row; rr <= p.LastRow; rr++)
                for (int cc = p.Col; cc <= p.LastCol && cc < ColCount; cc++) Grid[rr, cc] = cell;
        }
    }

    public TableCell At(int r, int c) => r >= 0 && r < RowCount && c >= 0 && c < ColCount ? Grid[r, c] : null;

    public IEnumerable<TableCell> Cells => Pos.Keys;

    /// <summary>Cells inside (or overlapping) a rectangle of grid positions, each once, in reading order.</summary>
    public List<TableCell> CellsIn(int r0, int c0, int r1, int c1)
    {
        var list = new List<TableCell>();
        for (int r = r0; r <= r1; r++)
            for (int c = c0; c <= c1; c++)
                if (At(r, c) is TableCell cell && !list.Contains(cell)) list.Add(cell);
        return list;
    }
}

public static class TableOps
{
    #region Attached model

    private static FrameworkPropertyMetadata Meta(object def = null, PropertyChangedCallback cb = null) =>
        new(def, FrameworkPropertyMetadataOptions.AffectsRender, cb); // AffectsRender: WPF's undo records the change

    public static readonly DependencyProperty PropsProperty =
        DependencyProperty.RegisterAttached("TableProps", typeof(TableProps), typeof(TableOps), Meta());
    public static readonly DependencyProperty RowPropsProperty =
        DependencyProperty.RegisterAttached("RowProps", typeof(RowProps), typeof(TableOps), Meta());
    public static readonly DependencyProperty CellPropsProperty =
        DependencyProperty.RegisterAttached("CellProps", typeof(CellProps), typeof(TableOps), Meta());
    /// <summary>What the reader read (TableProps / RowProps / CellProps); preserve mode writes only what differs.</summary>
    public static readonly DependencyProperty SnapshotProperty =
        DependencyProperty.RegisterAttached("TableSnapshot", typeof(object), typeof(TableOps), Meta());
    public static readonly DependencyProperty GridProperty =
        DependencyProperty.RegisterAttached("TableGrid", typeof(double[]), typeof(TableOps), Meta(null, OnGridChanged));

    public static TableProps GetProps(DependencyObject t) => (TableProps)t.GetValue(PropsProperty);
    public static void SetProps(DependencyObject t, TableProps v) => t.SetValue(PropsProperty, v);
    public static RowProps GetRowProps(DependencyObject r) => (RowProps)r.GetValue(RowPropsProperty);
    public static void SetRowProps(DependencyObject r, RowProps v) => r.SetValue(RowPropsProperty, v);
    public static CellProps GetCellProps(DependencyObject c) => (CellProps)c.GetValue(CellPropsProperty);
    public static void SetCellProps(DependencyObject c, CellProps v) => c.SetValue(CellPropsProperty, v);
    public static object GetSnapshot(DependencyObject o) => o.GetValue(SnapshotProperty);
    public static void SetSnapshot(DependencyObject o, object v) => o.SetValue(SnapshotProperty, v);
    public static double[] GetGrid(DependencyObject t) => (double[])t.GetValue(GridProperty);

    /// <summary>The grid as read (preserve mode keeps the cells' original w:tcW while the grid is unchanged).</summary>
    public static readonly DependencyProperty GridSnapshotProperty =
        DependencyProperty.RegisterAttached("TableGridSnapshot", typeof(double[]), typeof(TableOps), new PropertyMetadata(null));

    public static bool GridUnchanged(Table t) =>
        t != null && t.GetValue(GridSnapshotProperty) is double[] s && GetGrid(t) is double[] g && s.Length == g.Length && s.Zip(g).All(x => Math.Abs(x.First - x.Second) < 0.01);

    public static RowProps RowOf(TableRow r) => GetRowProps(r) ?? RowProps.Empty;
    public static CellProps CellOf(TableCell c) => GetCellProps(c) ?? CellProps.Empty;

    /// <summary>Sets the column grid (px) and the Table.Columns that show it.</summary>
    public static void SetGrid(Table t, IEnumerable<double> widths)
    {
        var g = widths.Select(w => Math.Max(8, w)).ToArray();
        t.SetValue(GridProperty, g);
        SyncColumns(t);
    }

    private static void OnGridChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Table t) return;
        // Undo/redo of an attached table, or a table re-created by undo (not in a tree yet: copies made by
        // SectionOps/DocHelpers set their own columns right after copying local values, so wait for them).
        if (t.Parent != null) SyncColumns(t);
        else t.Dispatcher.BeginInvoke(DispatcherPriority.Send, () => SyncColumns(t));
    }

    public static void SyncColumns(Table t)
    {
        if (GetGrid(t) is not double[] g) return;
        while (t.Columns.Count > g.Length) t.Columns.RemoveAt(t.Columns.Count - 1);
        for (int i = 0; i < g.Length; i++)
        {
            if (i >= t.Columns.Count) t.Columns.Add(new TableColumn { Width = new GridLength(g[i]) });
            else if (!t.Columns[i].Width.IsAbsolute || Math.Abs(t.Columns[i].Width.Value - g[i]) > 0.01) t.Columns[i].Width = new GridLength(g[i]);
        }
    }

    /// <summary>Column widths (px): the grid, else Table.Columns, padded to the column count.</summary>
    public static double[] Widths(Table t, int colCount, double fallbackTotal)
    {
        var src = GetGrid(t) ?? t.Columns.Select(c => c.Width.IsAbsolute ? c.Width.Value : 0).ToArray();
        var w = new double[colCount];
        var fallback = fallbackTotal / Math.Max(1, colCount);
        for (int i = 0; i < colCount; i++) w[i] = i < src.Length && src[i] > 0 ? src[i] : fallback;
        return w;
    }

    /// <summary>Page text width for the current document (set by the window); used for AutoFit and alignment.</summary>
    public static Func<double> ContentWidth = () => 624;

    /// <summary>
    /// Width a block placed in <paramref name="container"/> can use (a table inserted there should not be wider): the
    /// text width minus the indents of enclosing lists/list items/sections, or the content width of an enclosing cell.
    /// </summary>
    public static double AvailableWidth(DependencyObject container, double textWidth)
    {
        double inset = 0;
        for (var d = container; d != null && d is not FlowDocument; d = (d as FrameworkContentElement)?.Parent)
        {
            if (d is TableCell cell && TableOf(cell) is Table t)
            {
                var map = new TableMap(t);
                if (!map.Pos.TryGetValue(cell, out var p)) break;
                var w = Widths(t, map.ColCount, AvailableWidth(t.Parent, textWidth)).Skip(p.Col).Take(p.ColSpan).Sum();
                return Math.Max(24, w - cell.Padding.Left - cell.Padding.Right - cell.BorderThickness.Left - cell.BorderThickness.Right - inset);
            }
            if (d is Block b) inset += b.Margin.Left + b.Margin.Right + b.Padding.Left + b.Padding.Right; // List, Section
            else if (d is ListItem li) inset += li.Margin.Left + li.Margin.Right + li.Padding.Left + li.Padding.Right;
        }
        return Math.Max(24, textWidth - inset);
    }

    /// <summary>Runs a change without undo units or dirty marking (set by the window: its page-layout change).</summary>
    public static Action<RichTextBox, Action> WithoutUndo = (_, a) => a();

    /// <summary>Gives a table that has no model (e.g. pasted) one inferred from what it shows. Outside undo.</summary>
    public static void Ensure(RichTextBox rtb, Table t)
    {
        if (t == null || GetProps(t) != null) return;
        WithoutUndo(rtb, () => InferModel(t));
    }

    public static void InferModel(Table t)
    {
        var map = new TableMap(t);
        var bordered = t.BorderThickness.Left > 0 || map.Cells.Any(c => c.BorderThickness.Left > 0 || c.BorderThickness.Top > 0);
        SetProps(t, TableProps.NewTable(bordered ? "TableGrid" : null));
        t.SetValue(GridProperty, Widths(t, map.ColCount, ContentWidth()));
        foreach (var r in map.Rows) if (GetRowProps(r) == null) SetRowProps(r, RowProps.Empty);
        foreach (var c in map.Cells)
            if (GetCellProps(c) == null)
                SetCellProps(c, CellProps.Empty with { Fill = c.ReadLocalValue(TextElement.BackgroundProperty) is SolidColorBrush { Color.A: > 0 } b ? b.Color : null });
    }

    #endregion

    #region Finding tables and cells

    public static TableCell CurrentCell(RichTextBox rtb) =>
        DocHelpers.FindAncestor<TableCell>(rtb.Selection.Start.Paragraph ?? rtb.CaretPosition.Paragraph ?? rtb.Selection.Start.Parent);

    public static Table CurrentTable(RichTextBox rtb) => CurrentCell(rtb) is TableCell c ? DocHelpers.FindAncestor<Table>(c) : null;

    public static Table TableOf(TableCell c) => DocHelpers.FindAncestor<Table>(c);

    private static TableCell CellIn(Table table, TextPointer p)
    {
        for (DependencyObject d = p?.Paragraph ?? p?.Parent; d != null; d = (d as FrameworkContentElement)?.Parent)
        {
            if (d is TableCell c && TableOf(c) == table) return c;
            if (d is FlowDocument) break;
        }
        return null;
    }

    /// <summary>Selected rectangle of grid positions (the caret's cell when nothing spans cells), expanded to whole cells.</summary>
    public static (int R0, int C0, int R1, int C1)? SelectedRect(RichTextBox rtb, TableMap map)
    {
        var cur = CurrentCell(rtb);
        if (cur == null || !map.Pos.ContainsKey(cur)) return null;
        if (_lastSelect is { } ls && ls.Box.TryGetTarget(out var box) && box == rtb && ls.Table == map.Table && !rtb.Selection.IsEmpty
            && rtb.Selection.Start.CompareTo(ls.Start) == 0 && rtb.Selection.End.CompareTo(ls.End) == 0
            && ls.Rect.Item3 < map.RowCount && ls.Rect.Item4 < map.ColCount)
            return ls.Rect; // the selection Select made (see there)
        var a = CellIn(map.Table, rtb.Selection.Start) ?? cur;
        var end = rtb.Selection.End;
        // A selection that ends right at the start of a cell doesn't include that cell.
        var b = CellIn(map.Table, end) ?? a;
        if (b != a && !rtb.Selection.IsEmpty && end.CompareTo(b.ContentStart.GetInsertionPosition(LogicalDirection.Forward)) <= 0
            && CellBefore(map, b) is TableCell prev)
            b = prev;
        if (!map.Pos.ContainsKey(a) || !map.Pos.ContainsKey(b)) return null;
        var pa = map.Pos[a];
        var pb = map.Pos[b];
        int r0 = Math.Min(pa.Row, pb.Row), c0 = Math.Min(pa.Col, pb.Col), r1 = Math.Max(pa.LastRow, pb.LastRow), c1 = Math.Max(pa.LastCol, pb.LastCol);
        for (bool grown = true; grown;)
        {
            grown = false;
            foreach (var cell in map.CellsIn(r0, c0, r1, c1))
            {
                var p = map.Pos[cell];
                if (p.Row < r0) { r0 = p.Row; grown = true; }
                if (p.Col < c0) { c0 = p.Col; grown = true; }
                if (p.LastRow > r1) { r1 = p.LastRow; grown = true; }
                if (p.LastCol > c1) { c1 = p.LastCol; grown = true; }
            }
        }
        return (r0, c0, r1, c1);
    }

    private static TableCell CellBefore(TableMap map, TableCell cell)
    {
        var all = map.Rows.SelectMany(r => r.Cells).ToList();
        var i = all.IndexOf(cell);
        return i > 0 ? all[i - 1] : null;
    }

    /// <summary>The selected cells of the caret's table (the caret's cell when nothing spans cells).</summary>
    public static List<TableCell> SelectedCells(RichTextBox rtb)
    {
        var t = CurrentTable(rtb);
        if (t == null) return new List<TableCell>();
        var map = new TableMap(t);
        return SelectedRect(rtb, map) is var (r0, c0, r1, c1) ? map.CellsIn(r0, c0, r1, c1) : new List<TableCell>();
    }

    #endregion

    #region Command plumbing

    /// <summary>
    /// Runs a table command on the caret's table as one undo step and re-renders the table(s). The action gets the
    /// table and its map; it returns false when nothing was done.
    /// </summary>
    public static bool Run(RichTextBox rtb, Func<Table, TableMap, bool> action, bool render = true)
    {
        var table = CurrentTable(rtb);
        if (table == null) return false;
        Ensure(rtb, table);
        bool ok;
        rtb.BeginChange();
        try
        {
            ok = action(table, new TableMap(table));
            if (ok && render)
            {
                if (table.Parent != null) TableStyles.Render(table);
                foreach (var extra in _alsoRender) if (extra.Parent != null) TableStyles.Render(extra);
            }
        }
        finally
        {
            _alsoRender.Clear();
            rtb.EndChange();
        }
        Changed?.Invoke(rtb);
        return ok;
    }

    private static readonly List<Table> _alsoRender = new();

    /// <summary>Raised after a table command (the window re-applies vertical alignment, rulers...).</summary>
    public static event Action<RichTextBox> Changed;

    public static void RaiseChanged(RichTextBox rtb) => Changed?.Invoke(rtb);

    /// <summary>A new cell (one empty paragraph) with the formatting of a template cell (like Word's inserted cells).</summary>
    public static TableCell NewCell(TableCell template)
    {
        var p = new Paragraph();
        var tp = template?.Blocks.FirstBlock as Paragraph ?? (template != null ? DocHelpers.AllParagraphs(template.Blocks).FirstOrDefault() : null);
        if (tp != null)
        {
            foreach (var dp in new[] { Block.MarginProperty, Paragraph.TextAlignmentProperty, Paragraph.LineHeightProperty, Block.LineStackingStrategyProperty,
                                       TextElement.FontFamilyProperty, TextElement.FontSizeProperty, TextElement.FontWeightProperty,
                                       TextElement.FontStyleProperty, TextElement.ForegroundProperty })
            {
                var v = tp.ReadLocalValue(dp);
                if (v != DependencyProperty.UnsetValue && v is not Expression) p.SetValue(dp, v);
            }
            p.Tag = tp.Tag;
        }
        else p.Margin = new Thickness(0);
        var cell = new TableCell(p) { Padding = template?.Padding ?? new Thickness(7, 1, 7, 1) };
        var props = template != null ? CellOf(template) : CellProps.Empty;
        SetCellProps(cell, props with { Borders = props.Borders }); // a fresh record keeps the cells independent
        if (template != null && TableStyles.GetAppliedText(template) is CellText applied) TableStyles.SetAppliedText(cell, applied);
        return cell;
    }

    private static bool IsEmptyCell(TableCell c) =>
        c.Blocks.Count == 1 && c.Blocks.FirstBlock is Paragraph p && new TextRange(p.ContentStart, p.ContentEnd).IsEmpty
        && !p.Inlines.OfType<InlineUIContainer>().Any();

    private static void InsertCell(TableRow row, TableCell cell, int startCol, TableMap map, Dictionary<TableCell, int> extraStarts = null)
    {
        int index = 0;
        foreach (var c in row.Cells)
        {
            var start = extraStarts != null && extraStarts.TryGetValue(c, out var s) ? s : map.Pos.TryGetValue(c, out var p) ? p.Col : int.MaxValue;
            if (start < startCol) index++;
        }
        row.Cells.Insert(Math.Min(index, row.Cells.Count), cell);
    }

    private static void DeleteWholeTable(Table t)
    {
        var siblings = t.SiblingBlocks;
        if (siblings == null) return;
        if (t.NextBlock == null && t.PreviousBlock == null) siblings.Add(new Paragraph());
        var before = t.PreviousBlock as Table;
        siblings.Remove(t);
        if (before != null) EnsureParagraphAfter(before); // two tables must not end up touching (Word would join them)
    }

    #endregion

    #region Paragraph after a table (Word always keeps one)

    /// <summary>
    /// True when a table has no paragraph to type into after it: it is the last block of its document / section / list
    /// item / cell, or another table follows directly. Word never allows either (its tables are always followed by a
    /// paragraph mark), so the editor keeps one there.
    /// </summary>
    public static bool NeedsParagraphAfter(Table t) => t?.SiblingBlocks != null && t.NextBlock is null or Table;

    /// <summary>Adds an empty paragraph after the table when it needs one (see NeedsParagraphAfter). Returns it, or null.</summary>
    public static Paragraph EnsureParagraphAfter(Table t)
    {
        if (!NeedsParagraphAfter(t)) return null;
        var p = new Paragraph();
        t.SiblingBlocks.InsertAfter(t, p);
        return p;
    }

    /// <summary>Every table of a document (cells, sections and list items included) without a paragraph after it.</summary>
    public static List<Table> TablesNeedingParagraph(FlowDocument doc)
    {
        var list = new List<Table>();
        if (doc != null) Collect(doc.Blocks, list);
        return list;

        static void Collect(BlockCollection blocks, List<Table> list)
        {
            foreach (var b in blocks)
            {
                switch (b)
                {
                    case Section s: Collect(s.Blocks, list); break;
                    case List l: foreach (var li in l.ListItems) Collect(li.Blocks, list); break;
                    case Table t:
                        if (NeedsParagraphAfter(t)) list.Add(t);
                        foreach (var cell in t.RowGroups.SelectMany(g => g.Rows).SelectMany(r => r.Cells)) Collect(cell.Blocks, list);
                        break;
                }
            }
        }
    }

    /// <summary>Adds the missing paragraphs after tables (document load, after edits). Returns how many were added.</summary>
    public static int EnsureParagraphsAfterTables(FlowDocument doc)
    {
        var tables = TablesNeedingParagraph(doc);
        foreach (var t in tables) EnsureParagraphAfter(t);
        return tables.Count;
    }

    /// <summary>Whether any table in the document lacks its paragraph (cheap check: blocks only).</summary>
    public static bool AnyTableNeedsParagraph(FlowDocument doc) => TablesNeedingParagraph(doc).Count > 0;

    /// <summary>The outermost table around a text element (a table nested in a cell gives its outer table).</summary>
    public static Table OutermostTable(DependencyObject d)
    {
        Table found = null;
        for (var x = d; x != null; x = (x as FrameworkContentElement)?.Parent)
            if (x is Table t) found = t;
        return found;
    }

    /// <summary>
    /// Moves a table before or after another block (Word's table move handle drag), as one undo step. The table keeps
    /// its model; a paragraph stays after it (and after any table left touching another one). Returns false when the
    /// target is the table itself or inside it.
    /// </summary>
    public static bool MoveTable(RichTextBox rtb, Table t, Block target, bool before)
    {
        if (t?.SiblingBlocks == null || target?.SiblingBlocks == null || target == t) return false;
        for (DependencyObject x = target; x != null; x = (x as FrameworkContentElement)?.Parent)
            if (x == t) return false;
        if (before && target.PreviousBlock == t || !before && target.NextBlock == t) return false; // already there
        rtb.BeginChange();
        try
        {
            var oldSiblings = t.SiblingBlocks;
            var oldPrevious = t.PreviousBlock as Table;
            oldSiblings.Remove(t);
            if (oldSiblings.Count == 0) oldSiblings.Add(new Paragraph()); // a list item / cell / section can't be left empty
            if (before) target.SiblingBlocks.InsertBefore(target, t);
            else target.SiblingBlocks.InsertAfter(target, t);
            EnsureParagraphAfter(t);
            if (oldPrevious != null) EnsureParagraphAfter(oldPrevious);
            if (t.PreviousBlock is Table prev) EnsureParagraphAfter(prev);
            if (t.RowGroups.SelectMany(g => g.Rows).SelectMany(r => r.Cells).FirstOrDefault() is TableCell first)
            {
                var p = first.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
                rtb.Selection.Select(p, p);
                Select(rtb, SelectWhat.Table); // the moved table stays selected, as in Word
            }
        }
        finally { rtb.EndChange(); }
        Changed?.Invoke(rtb);
        return true;
    }

    /// <summary>
    /// Word's Enter at the very start of a table that begins the document (or Split Table in its first row): a new
    /// paragraph goes above the table and gets the caret. Returns false when the table doesn't start its container.
    /// </summary>
    public static bool InsertParagraphBefore(RichTextBox rtb, Table t)
    {
        if (t?.SiblingBlocks == null) return false;
        rtb.BeginChange();
        try
        {
            var p = new Paragraph();
            t.SiblingBlocks.InsertBefore(t, p);
            rtb.Selection.Select(p.ContentStart, p.ContentStart);
        }
        finally { rtb.EndChange(); }
        Changed?.Invoke(rtb);
        return true;
    }

    private static void CaretTo(RichTextBox rtb, TableCell cell)
    {
        if (cell == null) return;
        var p = cell.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
        rtb.Selection.Select(p, p);
    }

    #endregion

    #region Create

    /// <summary>A new Word "Table Grid" table (header row, first column and banded rows options on, like Word).</summary>
    public static Table CreateTable(int rows, int cols, double width)
    {
        var table = new Table { CellSpacing = 0 };
        SetProps(table, TableProps.NewTable());
        SetGrid(table, Enumerable.Repeat(width / cols, cols));
        var group = new TableRowGroup();
        for (int r = 0; r < rows; r++)
        {
            var row = new TableRow();
            SetRowProps(row, RowProps.Empty);
            for (int c = 0; c < cols; c++)
            {
                var cell = new TableCell(new Paragraph { Margin = new Thickness(0) }) { Padding = new Thickness(7, 1, 7, 1) };
                SetCellProps(cell, CellProps.Empty);
                row.Cells.Add(cell);
            }
            group.Rows.Add(row);
        }
        table.RowGroups.Add(group);
        TableStyles.Render(table);
        return table;
    }

    #endregion

    #region Rows and columns

    /// <summary>Inserts as many rows as are selected above or below the selection.</summary>
    public static bool InsertRows(RichTextBox rtb, bool below) => Run(rtb, (t, map) =>
    {
        if (SelectedRect(rtb, map) is not var (r0, _, r1, _)) return false;
        var count = r1 - r0 + 1;
        var anchor = below ? r1 : r0;
        TableRow first = null;
        for (int n = 0; n < count; n++)
        {
            map = new TableMap(t);
            var refRow = map.Rows[anchor];
            var row = new TableRow();
            SetRowProps(row, RowOf(refRow) with { Header = !below && RowOf(refRow).Header });
            for (int c = 0; c < map.ColCount;)
            {
                var x = map.Grid[anchor, c];
                if (x == null) { c++; continue; }
                var p = map.Pos[x];
                var spansAcross = below ? p.LastRow > anchor : p.Row < anchor;
                if (spansAcross) x.RowSpan = p.RowSpan + 1;
                else
                {
                    var cell = NewCell(x);
                    cell.ColumnSpan = p.ColSpan;
                    row.Cells.Add(cell);
                }
                c = p.LastCol + 1;
            }
            var group = (TableRowGroup)refRow.Parent;
            var gi = group.Rows.IndexOf(refRow);
            group.Rows.Insert(below ? gi + 1 : gi, row);
            first ??= row;
            anchor++; // below: after the row just added; above: the reference row moved down by one
        }
        if (first?.Cells.Count > 0) CaretTo(rtb, first.Cells[0]);
        return true;
    });

    /// <summary>Inserts as many columns as are selected to the left or right of the selection.</summary>
    public static bool InsertColumns(RichTextBox rtb, bool right) => Run(rtb, (t, map) =>
    {
        if (SelectedRect(rtb, map) is not var (r0, c0, _, c1)) return false;
        var count = c1 - c0 + 1;
        var widths = Widths(t, map.ColCount, ContentWidth()).ToList();
        var total = widths.Sum();
        TableCell caret = null;
        for (int n = 0; n < count; n++)
        {
            map = new TableMap(t);
            var k = right ? c1 + 1 : c0; // new column index
            var templateCol = Math.Clamp(right ? k - 1 : k, 0, widths.Count - 1);
            var extend = new HashSet<TableCell>();
            var inserted = new Dictionary<TableCell, int>();
            for (int r = 0; r < map.RowCount; r++)
            {
                var leftCell = map.At(r, k - 1);
                var rightCell = map.At(r, k);
                if (leftCell != null && leftCell == rightCell)
                {
                    if (extend.Add(leftCell)) leftCell.ColumnSpan++;
                    continue;
                }
                var template = map.At(r, right ? k - 1 : k) ?? leftCell ?? rightCell;
                var cell = NewCell(template);
                InsertCell(map.Rows[r], cell, k, map, inserted);
                inserted[cell] = k;
                if (r == r0) caret ??= cell;
            }
            widths.Insert(Math.Min(k, widths.Count), widths[templateCol]);
            if (right) c1++;
            else { c0++; c1++; }
        }
        var max = AvailableWidth(t.Parent, ContentWidth());
        if (widths.Sum() > max && total <= max + 1) widths = widths.Select(w => w * total / widths.Sum()).ToList();
        SetGrid(t, widths);
        CaretTo(rtb, caret);
        return true;
    });

    /// <summary>Deletes the selected rows (the whole table when every row is selected).</summary>
    public static bool DeleteRows(RichTextBox rtb) => Run(rtb, (t, map) =>
    {
        if (SelectedRect(rtb, map) is not var (r0, _, r1, _)) return false;
        if (r0 == 0 && r1 == map.RowCount - 1) { DeleteWholeTable(t); return true; }
        DeleteRowRange(t, map, r0, r1);
        map = new TableMap(t);
        var row = Math.Min(r0, map.RowCount - 1);
        CaretTo(rtb, map.At(row, 0) ?? map.Rows[row].Cells.FirstOrDefault());
        return true;
    });

    private static void DeleteRowRange(Table t, TableMap map, int r0, int r1)
    {
        foreach (var cell in map.Cells.ToList())
        {
            var p = map.Pos[cell];
            if (p.LastRow < r0 || p.Row > r1) continue;
            if (p.Row < r0) { cell.RowSpan = p.RowSpan - (Math.Min(p.LastRow, r1) - r0 + 1); continue; }
            if (p.LastRow > r1)
            {
                // Starts in the deleted rows but continues below: move it to the first row that stays.
                ((TableRow)cell.Parent).Cells.Remove(cell);
                cell.RowSpan = p.LastRow - r1;
                InsertCell(map.Rows[r1 + 1], cell, p.Col, map);
            }
        }
        for (int r = r1; r >= r0; r--)
        {
            var row = map.Rows[r];
            ((TableRowGroup)row.Parent).Rows.Remove(row);
        }
        foreach (var g in t.RowGroups.ToList()) if (g.Rows.Count == 0) t.RowGroups.Remove(g);
    }

    /// <summary>Deletes the selected columns (the whole table when every column is selected).</summary>
    public static bool DeleteColumns(RichTextBox rtb) => Run(rtb, (t, map) =>
    {
        if (SelectedRect(rtb, map) is not var (r0, c0, _, c1)) return false;
        if (c0 == 0 && c1 >= map.ColCount - 1) { DeleteWholeTable(t); return true; }
        DeleteColumnRange(t, map, c0, c1);
        map = new TableMap(t);
        CaretTo(rtb, map.At(Math.Min(r0, map.RowCount - 1), Math.Min(c0, map.ColCount - 1)));
        return true;
    });

    private static void DeleteColumnRange(Table t, TableMap map, int c0, int c1)
    {
        foreach (var cell in map.Cells.ToList())
        {
            var p = map.Pos[cell];
            var overlap = Math.Min(p.LastCol, c1) - Math.Max(p.Col, c0) + 1;
            if (overlap <= 0) continue;
            if (overlap >= p.ColSpan) ((TableRow)cell.Parent).Cells.Remove(cell);
            else cell.ColumnSpan = p.ColSpan - overlap;
        }
        var widths = Widths(t, map.ColCount, ContentWidth()).ToList();
        widths.RemoveRange(c0, Math.Min(c1, widths.Count - 1) - c0 + 1);
        SetGrid(t, widths);
        // Rows left without cells (and not covered from above) go too.
        var after = new TableMap(t);
        for (int r = after.RowCount - 1; r >= 0; r--)
        {
            var row = after.Rows[r];
            var covered = Enumerable.Range(0, after.ColCount).Any(c => after.Grid[r, c] != null);
            if (row.Cells.Count == 0 && !covered) ((TableRowGroup)row.Parent).Rows.Remove(row);
        }
    }

    public static bool DeleteTable(RichTextBox rtb) => Run(rtb, (t, _) => { DeleteWholeTable(t); return true; }, render: false);

    public enum DeleteCellsMode { ShiftLeft, ShiftUp, EntireRow, EntireColumn }

    /// <summary>Word's Delete Cells dialog.</summary>
    public static bool DeleteCells(RichTextBox rtb, DeleteCellsMode mode)
    {
        if (mode == DeleteCellsMode.EntireRow) return DeleteRows(rtb);
        if (mode == DeleteCellsMode.EntireColumn) return DeleteColumns(rtb);
        return Run(rtb, (t, map) =>
        {
            if (SelectedRect(rtb, map) is not var (r0, c0, r1, c1)) return false;
            var cells = map.CellsIn(r0, c0, r1, c1);
            if (mode == DeleteCellsMode.ShiftLeft)
            {
                foreach (var cell in cells) ((TableRow)cell.Parent).Cells.Remove(cell);
                foreach (var row in map.Rows.ToList()) if (row.Cells.Count == 0) ((TableRowGroup)row.Parent).Rows.Remove(row);
                if (!t.RowGroups.Any(g => g.Rows.Count > 0)) DeleteWholeTable(t);
                return true;
            }
            // Shift up: contents of the cells below move up; simple (1x1) cells only.
            for (int c = c0; c <= c1; c++)
            {
                var column = Enumerable.Range(0, map.RowCount).Select(r => map.Grid[r, c]).ToList();
                if (column.Any(x => x == null || map.Pos[x].RowSpan != 1 || map.Pos[x].ColSpan != 1)) return false;
            }
            var height = r1 - r0 + 1;
            for (int c = c0; c <= c1; c++)
            {
                for (int r = r0; r < map.RowCount; r++)
                {
                    var dst = map.Grid[r, c];
                    dst.Blocks.Clear();
                    var srcRow = r + height;
                    if (srcRow < map.RowCount)
                    {
                        var src = map.Grid[srcRow, c];
                        foreach (var b in src.Blocks.ToList()) { src.Blocks.Remove(b); dst.Blocks.Add(b); }
                    }
                    if (dst.Blocks.Count == 0) dst.Blocks.Add(new Paragraph { Margin = new Thickness(0) });
                }
            }
            return true;
        });
    }

    #endregion

    #region Merge, split

    /// <summary>Merges the selected cells (a rectangle) into its top-left cell, keeping every cell's text.</summary>
    public static bool MergeCells(RichTextBox rtb) => Run(rtb, (t, map) =>
    {
        if (SelectedRect(rtb, map) is not var (r0, c0, r1, c1) || r0 == r1 && c0 == c1) return false;
        var cells = map.CellsIn(r0, c0, r1, c1);
        if (cells.Count < 2) return false;
        var target = map.Grid[r0, c0];
        var targetWasEmpty = IsEmptyCell(target);
        var keep = targetWasEmpty ? target.Blocks.FirstBlock : null;
        foreach (var cell in cells)
        {
            if (cell == target) continue;
            if (!IsEmptyCell(cell))
                foreach (var b in cell.Blocks.ToList()) { cell.Blocks.Remove(b); target.Blocks.Add(b); }
            ((TableRow)cell.Parent).Cells.Remove(cell);
        }
        if (keep != null && target.Blocks.Count > 1) target.Blocks.Remove(keep);
        target.ColumnSpan = c1 - c0 + 1;
        target.RowSpan = r1 - r0 + 1;
        CaretTo(rtb, target);
        return true;
    });

    public static bool CanMerge(RichTextBox rtb)
    {
        var t = CurrentTable(rtb);
        if (t == null) return false;
        var map = new TableMap(t);
        return SelectedRect(rtb, map) is var (r0, c0, r1, c1) && map.CellsIn(r0, c0, r1, c1).Count > 1;
    }

    /// <summary>Splits the caret's cell into rows × cols cells (Word's Split Cells for one cell).</summary>
    public static bool SplitCell(RichTextBox rtb, int rows, int cols) => Run(rtb, (t, map) =>
    {
        rows = Math.Clamp(rows, 1, 63);
        cols = Math.Clamp(cols, 1, 63);
        var x = CurrentCell(rtb);
        if (x == null || !map.Pos.ContainsKey(x) || rows == 1 && cols == 1 && x.RowSpan == 1 && x.ColumnSpan == 1) return false;
        var p = map.Pos[x];

        // 1. More columns than the cell spans: split its last grid column so there are enough.
        if (cols > p.ColSpan)
        {
            var add = cols - p.ColSpan;
            var widths = Widths(t, map.ColCount, ContentWidth()).ToList();
            var last = p.LastCol;
            var w = widths[last] / (add + 1);
            widths[last] = w;
            widths.InsertRange(last + 1, Enumerable.Repeat(w, add));
            foreach (var cell in map.Cells)
            {
                var cp = map.Pos[cell];
                if (cp.Col <= last && cp.LastCol >= last) cell.ColumnSpan = cp.ColSpan + add; // x too
            }
            SetGrid(t, widths);
            map = new TableMap(t);
            p = map.Pos[x];
        }
        // 2. More rows than the cell spans: add rows below it; the other cells of its last row span them.
        if (rows > p.RowSpan)
        {
            var add = rows - p.RowSpan;
            var lastRow = map.Rows[p.LastRow];
            foreach (var cell in map.Cells)
            {
                var cp = map.Pos[cell];
                if (cp.Row <= p.LastRow && cp.LastRow >= p.LastRow && cell != x) cell.RowSpan = cp.RowSpan + add;
            }
            x.RowSpan = p.RowSpan + add;
            var group = (TableRowGroup)lastRow.Parent;
            for (int i = 0; i < add; i++)
            {
                var nr = new TableRow();
                SetRowProps(nr, RowOf(lastRow) with { Header = false });
                group.Rows.Insert(group.Rows.IndexOf(lastRow) + 1 + i, nr);
            }
            map = new TableMap(t);
            p = map.Pos[x];
        }
        // 3. Distribute the cell's spans over the pieces.
        static int[] Parts(int total, int n)
        {
            var a = new int[n];
            for (int i = 0; i < n; i++) a[i] = total / n + (i < total % n ? 1 : 0);
            return a;
        }
        var rowParts = Parts(p.RowSpan, rows);
        var colParts = Parts(p.ColSpan, cols);
        x.RowSpan = rowParts[0];
        x.ColumnSpan = colParts[0];
        var starts = new Dictionary<TableCell, int>();
        int rOff = 0;
        for (int i = 0; i < rows; i++)
        {
            int cOff = 0;
            for (int j = 0; j < cols; j++)
            {
                if (i > 0 || j > 0)
                {
                    var cell = NewCell(x);
                    cell.RowSpan = rowParts[i];
                    cell.ColumnSpan = colParts[j];
                    var startCol = p.Col + cOff;
                    InsertCell(map.Rows[p.Row + rOff], cell, startCol, map, starts);
                    starts[cell] = startCol;
                }
                cOff += colParts[j];
            }
            rOff += rowParts[i];
        }
        CaretTo(rtb, x);
        return true;
    });

    /// <summary>Splits the table before the caret's row (Word's Split Table).</summary>
    public static bool SplitTable(RichTextBox rtb) => Run(rtb, (t, map) =>
    {
        var cur = CurrentCell(rtb);
        if (cur == null || !map.Pos.ContainsKey(cur) || t.SiblingBlocks == null) return false;
        var r = map.Pos[cur].Row;
        if (r == 0)
        {
            // Word: Split Table in the first row puts an empty paragraph above the table.
            var above = new Paragraph();
            t.SiblingBlocks.InsertBefore(t, above);
            rtb.Selection.Select(above.ContentStart, above.ContentStart);
            return true;
        }
        // Cells spanning the split: the top part stays, the rest becomes a new cell in the first moved row.
        var starts = new Dictionary<TableCell, int>();
        foreach (var cell in map.Cells.ToList())
        {
            var p = map.Pos[cell];
            if (p.Row < r && p.LastRow >= r)
            {
                cell.RowSpan = r - p.Row;
                var rest = NewCell(cell);
                rest.ColumnSpan = p.ColSpan;
                rest.RowSpan = p.LastRow - r + 1;
                InsertCell(map.Rows[r], rest, p.Col, map, starts);
                starts[rest] = p.Col;
            }
        }
        var copy = new Table { CellSpacing = t.CellSpacing };
        SetProps(copy, GetProps(t));
        SetGrid(copy, GetGrid(t) ?? Widths(t, map.ColCount, ContentWidth()));
        var group = new TableRowGroup();
        copy.RowGroups.Add(group);
        foreach (var row in map.Rows.Skip(r).ToList())
        {
            ((TableRowGroup)row.Parent).Rows.Remove(row);
            group.Rows.Add(row);
        }
        foreach (var g in t.RowGroups.ToList()) if (g.Rows.Count == 0) t.RowGroups.Remove(g);
        var para = new Paragraph();
        t.SiblingBlocks.InsertAfter(t, para);
        para.SiblingBlocks.InsertAfter(para, copy);
        _alsoRender.Add(copy);
        rtb.Selection.Select(para.ContentStart, para.ContentStart);
        return true;
    });

    #endregion

    #region Size

    /// <summary>Moves the boundary after grid column `boundary` by delta px (the next column gives the space; the table's right edge resizes the last column).</summary>
    public static bool ResizeColumn(RichTextBox rtb, Table t, int boundary, double delta)
    {
        if (t == null) return false;
        Ensure(rtb, t);
        var map = new TableMap(t);
        if (boundary < 0 || boundary >= map.ColCount) return false;
        var w = Widths(t, map.ColCount, ContentWidth());
        const double min = 12;
        if (boundary == map.ColCount - 1) w[boundary] = Math.Max(min, w[boundary] + delta);
        else
        {
            var sum = w[boundary] + w[boundary + 1];
            var a = Math.Clamp(w[boundary] + delta, min, sum - min);
            w[boundary] = a;
            w[boundary + 1] = sum - a;
        }
        rtb.BeginChange();
        try
        {
            SetGrid(t, w);
            var props = GetProps(t);
            if (props.WidthType == "pct" || !props.Fixed) SetProps(t, props with { Fixed = true, WidthType = "auto", WidthValue = 0 });
            TableStyles.Render(t);
        }
        finally { rtb.EndChange(); }
        Changed?.Invoke(rtb);
        return true;
    }

    public enum AutoFitMode { Contents, Window, Fixed }

    public static bool AutoFit(RichTextBox rtb, AutoFitMode mode) => Run(rtb, (t, map) =>
    {
        var props = GetProps(t);
        var max = AvailableWidth(t.Parent, ContentWidth());
        var widths = Widths(t, map.ColCount, max);
        switch (mode)
        {
            case AutoFitMode.Fixed:
                SetProps(t, props with { Fixed = true, WidthType = "auto", WidthValue = 0 });
                break;
            case AutoFitMode.Window:
                var scale = max / widths.Sum();
                SetGrid(t, widths.Select(w => w * scale));
                SetProps(t, props with { Fixed = false, WidthType = "pct", WidthValue = 5000 });
                break;
            case AutoFitMode.Contents:
                var want = new double[map.ColCount];
                foreach (var cell in map.Cells)
                {
                    var p = map.Pos[cell];
                    if (p.ColSpan != 1) continue;
                    var cellWant = PreferredWidth(cell) + cell.Padding.Left + cell.Padding.Right + 2;
                    want[p.Col] = Math.Max(want[p.Col], cellWant);
                }
                for (int i = 0; i < want.Length; i++) want[i] = Math.Max(want[i], 24);
                if (want.Sum() > max) { var s = max / want.Sum(); want = want.Select(w => w * s).ToArray(); }
                SetGrid(t, want);
                SetProps(t, props with { Fixed = false, WidthType = "auto", WidthValue = 0 });
                break;
        }
        return true;
    });

    /// <summary>Width of a cell's widest paragraph laid out on one line (px).</summary>
    public static double PreferredWidth(TableCell cell)
    {
        double best = 0;
        var dpi = 1.0;
        foreach (var p in DocHelpers.AllParagraphs(cell.Blocks))
        {
            double w = p.Margin.Left + p.Margin.Right + Math.Max(0, p.TextIndent);
            foreach (var run in RunsOf(p.Inlines))
            {
                if (string.IsNullOrEmpty(run.Text)) continue;
                var typeface = new Typeface(run.FontFamily, run.FontStyle, run.FontWeight, run.FontStretch);
                var ft = new FormattedText(run.Text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, run.FontSize, Brushes.Black, dpi);
                w += ft.WidthIncludingTrailingWhitespace;
            }
            w += p.Inlines.OfType<InlineUIContainer>().Sum(i => (i.Child as FrameworkElement)?.Width is double iw && !double.IsNaN(iw) ? iw : 0);
            best = Math.Max(best, w);
        }
        return best;
    }

    private static IEnumerable<Run> RunsOf(InlineCollection inlines)
    {
        foreach (var i in inlines)
        {
            if (i is Run r) yield return r;
            else if (i is Span s) foreach (var x in RunsOf(s.Inlines)) yield return x;
        }
    }

    /// <summary>Sets the width (px) of the selected columns.</summary>
    public static bool SetColumnWidth(RichTextBox rtb, double px) => Run(rtb, (t, map) =>
    {
        if (SelectedRect(rtb, map) is not var (_, c0, _, c1) || px < 8) return false;
        var w = Widths(t, map.ColCount, ContentWidth());
        for (int c = c0; c <= c1; c++) w[c] = px;
        SetGrid(t, w);
        var props = GetProps(t);
        if (props.WidthType == "pct") SetProps(t, props with { WidthType = "auto", WidthValue = 0 });
        return true;
    });

    /// <summary>Sets the height (px, at least; 0 = automatic) of the selected rows.</summary>
    public static bool SetRowHeight(RichTextBox rtb, double px, string rule = "atLeast") => Run(rtb, (t, map) =>
    {
        if (SelectedRect(rtb, map) is not var (r0, _, r1, _)) return false;
        for (int r = r0; r <= r1; r++)
            SetRowProps(map.Rows[r], RowOf(map.Rows[r]) with { Height = Math.Max(0, px), HeightRule = px > 0 ? rule ?? "atLeast" : null });
        return true;
    });

    public static bool DistributeColumns(RichTextBox rtb) => Run(rtb, (t, map) =>
    {
        if (SelectedRect(rtb, map) is not var (r0, c0, r1, c1)) return false;
        if (c0 == c1) { c0 = 0; c1 = map.ColCount - 1; } // nothing to distribute in one column: the whole table, like Word
        var w = Widths(t, map.ColCount, ContentWidth());
        var each = w.Skip(c0).Take(c1 - c0 + 1).Sum() / (c1 - c0 + 1);
        for (int c = c0; c <= c1; c++) w[c] = each;
        SetGrid(t, w);
        return true;
    });

    /// <summary>Gives the selected rows (the whole table for one row) the height of the tallest of them.</summary>
    public static bool DistributeRows(RichTextBox rtb, Func<TableRow, double> measure) => Run(rtb, (t, map) =>
    {
        if (SelectedRect(rtb, map) is not var (r0, _, r1, _)) return false;
        if (r0 == r1) { r0 = 0; r1 = map.RowCount - 1; }
        var h = 0.0;
        for (int r = r0; r <= r1; r++) h = Math.Max(h, Math.Max(measure(map.Rows[r]), RowOf(map.Rows[r]).Height));
        if (h <= 0) return false;
        for (int r = r0; r <= r1; r++) SetRowProps(map.Rows[r], RowOf(map.Rows[r]) with { Height = h, HeightRule = "atLeast" });
        return true;
    });

    #endregion

    #region Cell formatting

    /// <summary>Changes the CellProps of every selected cell.</summary>
    public static bool ForSelectedCells(RichTextBox rtb, Func<CellProps, CellProps> change) => Run(rtb, (t, map) =>
    {
        if (SelectedRect(rtb, map) is not var (r0, c0, r1, c1)) return false;
        foreach (var cell in map.CellsIn(r0, c0, r1, c1)) SetCellProps(cell, change(CellOf(cell)));
        return true;
    });

    public static bool SetShading(RichTextBox rtb, Color? fill) => ForSelectedCells(rtb, p => p with { Fill = fill });

    /// <summary>9-way alignment: horizontal through the paragraphs, vertical through the cell (w:vAlign).</summary>
    public static bool SetAlignment(RichTextBox rtb, TextAlignment horizontal, string vertical) => Run(rtb, (t, map) =>
    {
        if (SelectedRect(rtb, map) is not var (r0, c0, r1, c1)) return false;
        foreach (var cell in map.CellsIn(r0, c0, r1, c1))
        {
            SetCellProps(cell, CellOf(cell) with { VAlign = vertical == "top" ? null : vertical });
            foreach (var p in DocHelpers.AllParagraphs(cell.Blocks))
                if (p.TextAlignment != horizontal) p.TextAlignment = horizontal;
        }
        return true;
    });

    public enum BorderTarget { All, Outside, Inside, None, Top, Bottom, Left, Right, InsideH, InsideV }

    /// <summary>Applies a border to the selected cells like Word's Borders menu (also the adjacent side of neighbouring cells).</summary>
    public static bool ApplyBorders(RichTextBox rtb, BorderTarget target, BorderSpec line) => Run(rtb, (t, map) =>
    {
        if (SelectedRect(rtb, map) is not var (r0, c0, r1, c1)) return false;
        var nil = BorderSpec.None;
        foreach (var cell in map.CellsIn(r0, c0, r1, c1))
        {
            var p = map.Pos[cell];
            bool top = p.Row == r0, bottom = p.LastRow == r1, left = p.Col == c0, right = p.LastCol == c1;
            BorderSpec Pick(bool outer, bool isHorizontal) => target switch
            {
                BorderTarget.All => line,
                BorderTarget.None => nil,
                BorderTarget.Outside => outer ? line : null,
                BorderTarget.Inside => outer ? null : line,
                BorderTarget.InsideH => !outer && isHorizontal ? line : null,
                BorderTarget.InsideV => !outer && !isHorizontal ? line : null,
                _ => null,
            };
            var b = new Borders(
                target == BorderTarget.Top ? (top ? line : null) : target == BorderTarget.Bottom || target == BorderTarget.Left || target == BorderTarget.Right ? null : Pick(top, true),
                target == BorderTarget.Left ? (left ? line : null) : target is BorderTarget.Top or BorderTarget.Bottom or BorderTarget.Right ? null : Pick(left, false),
                target == BorderTarget.Bottom ? (bottom ? line : null) : target is BorderTarget.Top or BorderTarget.Left or BorderTarget.Right ? null : Pick(bottom, true),
                target == BorderTarget.Right ? (right ? line : null) : target is BorderTarget.Top or BorderTarget.Bottom or BorderTarget.Left ? null : Pick(right, false));
            SetCellBorders(map, cell, b);
        }
        return true;
    });

    /// <summary>Sets the given sides of a cell and the facing side of its neighbours, so the shared edge shows the new line.</summary>
    private static void SetCellBorders(TableMap map, TableCell cell, Borders b)
    {
        var props = CellOf(cell);
        SetCellProps(cell, props with { Borders = props.Borders.Overlay(b) });
        var p = map.Pos[cell];
        void Neighbour(int r, int c, Func<Borders, Borders> side)
        {
            if (map.At(r, c) is TableCell n && n != cell)
            {
                var np = CellOf(n);
                SetCellProps(n, np with { Borders = side(np.Borders) });
            }
        }
        for (int c = p.Col; c <= p.LastCol; c++)
        {
            if (b.Top != null) Neighbour(p.Row - 1, c, x => x with { Bottom = b.Top });
            if (b.Bottom != null) Neighbour(p.LastRow + 1, c, x => x with { Top = b.Bottom });
        }
        for (int r = p.Row; r <= p.LastRow; r++)
        {
            if (b.Left != null) Neighbour(r, p.Col - 1, x => x with { Right = b.Left });
            if (b.Right != null) Neighbour(r, p.LastCol + 1, x => x with { Left = b.Right });
        }
    }

    /// <summary>Changes the table's own properties.</summary>
    public static bool SetTableProps(RichTextBox rtb, Func<TableProps, TableProps> change) =>
        Run(rtb, (t, _) => { SetProps(t, change(GetProps(t))); return true; });

    /// <summary>Repeat Header Rows: toggles w:tblHeader on the rows from the first one to the selection's last row.</summary>
    public static bool ToggleHeaderRows(RichTextBox rtb) => Run(rtb, (t, map) =>
    {
        if (SelectedRect(rtb, map) is not var (_, _, r1, _)) return false;
        var on = !Enumerable.Range(0, r1 + 1).All(r => RowOf(map.Rows[r]).Header);
        for (int r = 0; r <= r1; r++) SetRowProps(map.Rows[r], RowOf(map.Rows[r]) with { Header = on });
        if (!on) for (int r = r1 + 1; r < map.RowCount; r++) SetRowProps(map.Rows[r], RowOf(map.Rows[r]) with { Header = false });
        return true;
    });

    public static bool IsHeaderRow(RichTextBox rtb) =>
        CurrentCell(rtb)?.Parent is TableRow row && RowOf(row).Header;

    #endregion

    #region Select

    public enum SelectWhat { Cell, Column, Row, Table }

    public static bool Select(RichTextBox rtb, SelectWhat what)
    {
        var t = CurrentTable(rtb);
        if (t == null) return false;
        var map = new TableMap(t);
        if (SelectedRect(rtb, map) is not var (r0, c0, r1, c1)) return false;
        switch (what)
        {
            case SelectWhat.Row: c0 = 0; c1 = map.ColCount - 1; break;
            case SelectWhat.Column: r0 = 0; r1 = map.RowCount - 1; break;
            case SelectWhat.Table: r0 = 0; c0 = 0; r1 = map.RowCount - 1; c1 = map.ColCount - 1; break;
        }
        var first = map.At(r0, c0) ?? map.CellsIn(r0, c0, r1, c1).FirstOrDefault();
        var last = map.At(r1, c1) ?? map.CellsIn(r0, c0, r1, c1).LastOrDefault();
        if (first == null || last == null) return false;
        if (first == last && what == SelectWhat.Cell)
        {
            rtb.Selection.Select(first.ContentStart.GetInsertionPosition(LogicalDirection.Forward), first.ContentEnd.GetInsertionPosition(LogicalDirection.Backward));
            if (map.CellsIn(r0, c0, r1, c1).Count == 1) { rtb.Selection.Select(first.ContentStart, first.ContentEnd); }
        }
        else rtb.Selection.Select(first.ContentStart, last.ContentEnd);
        // Remember the rectangle: when the last cell is empty, the selection's end can't be told from the start of that
        // cell, and SelectedRect would leave it out (Select Table on an empty table acted on all but the last column).
        // (WPF still highlights such a selection without that cell; the commands get the whole rectangle.)
        _lastSelect = (new WeakReference<RichTextBox>(rtb), rtb.Selection.Start, rtb.Selection.End, t, (r0, c0, r1, c1));
        rtb.Focus();
        return true;
    }

    private static (WeakReference<RichTextBox> Box, TextPointer Start, TextPointer End, Table Table, (int, int, int, int) Rect)? _lastSelect;

    #endregion

    #region Convert, sort

    /// <summary>Replaces the caret's table with paragraphs: one per row, cells separated by the separator ("\t", ",", "\n" = a paragraph per cell, or any text).</summary>
    public static bool ConvertToText(RichTextBox rtb, string separator) => Run(rtb, (t, map) =>
    {
        if (t.SiblingBlocks == null) return false;
        var paras = new List<Paragraph>();
        foreach (var row in map.Rows)
        {
            if (separator == "\n")
            {
                foreach (var cell in row.Cells) paras.AddRange(TakeParagraphs(cell));
                continue;
            }
            var para = new Paragraph();
            bool firstCell = true;
            foreach (var cell in row.Cells)
            {
                if (!firstCell) para.Inlines.Add(new Run(separator));
                firstCell = false;
                bool firstPara = true;
                foreach (var p in TakeParagraphs(cell))
                {
                    if (!firstPara) para.Inlines.Add(new Run(" "));
                    if (firstPara && para.Inlines.Count == 0) CopyParagraphLook(p, para);
                    firstPara = false;
                    foreach (var i in p.Inlines.ToList()) { p.Inlines.Remove(i); para.Inlines.Add(i); }
                }
            }
            paras.Add(para);
        }
        Block anchor = t;
        foreach (var p in paras)
        {
            anchor.SiblingBlocks.InsertAfter(anchor, p);
            anchor = p;
        }
        var caret = paras.FirstOrDefault();
        t.SiblingBlocks.Remove(t);
        if (caret != null) rtb.Selection.Select(caret.ContentStart, caret.ContentStart);
        return true;
    }, render: false);

    private static List<Paragraph> TakeParagraphs(TableCell cell)
    {
        var list = new List<Paragraph>();
        foreach (var b in cell.Blocks.ToList())
        {
            if (b is Paragraph p) { cell.Blocks.Remove(p); list.Add(p); }
            else
            {
                var text = new TextRange(b.ContentStart, b.ContentEnd).Text.Trim();
                if (text.Length > 0) list.Add(new Paragraph(new Run(text.Replace("\r\n", " "))));
            }
        }
        // Text from a cell no longer carries the table style's look (it becomes ordinary text).
        foreach (var p in list)
        {
            if (Ooxml.GetSnapshot(p) != null) Ooxml.SetSnapshot(p, null);
            if (p.Margin.Bottom == 0 && p.ReadLocalValue(Block.MarginProperty) != DependencyProperty.UnsetValue) p.ClearValue(Block.MarginProperty);
        }
        return list;
    }

    private static void CopyParagraphLook(Paragraph from, Paragraph to)
    {
        to.TextAlignment = from.TextAlignment;
        to.Tag = from.Tag;
    }

    /// <summary>Turns the selected paragraphs into a table. separator: "\t", ",", "\n" (each paragraph a cell, `columns` per row) or any text.</summary>
    public static Table ConvertTextToTable(RichTextBox rtb, string separator, int columns = 0)
    {
        var paras = DocHelpers.ParagraphsIn(rtb.Selection).Where(p => DocHelpers.FindAncestor<TableCell>(p) == null).ToList();
        if (paras.Count == 0 || paras[0].SiblingBlocks == null) return null;
        var siblings = paras[0].SiblingBlocks;
        var parent = paras[0].Parent;
        paras = paras.Where(p => p.Parent == parent).ToList(); // one level (not across lists)
        List<List<string>> rows;
        if (separator == "\n")
        {
            var n = Math.Max(1, columns);
            var texts = paras.Select(p => new TextRange(p.ContentStart, p.ContentEnd).Text).ToList();
            rows = Enumerable.Range(0, (texts.Count + n - 1) / n).Select(i => texts.Skip(i * n).Take(n).ToList()).ToList();
        }
        else rows = paras.Select(p => new TextRange(p.ContentStart, p.ContentEnd).Text.Split(separator).ToList()).ToList();
        var cols = Math.Max(columns, rows.Max(r => r.Count));
        rtb.BeginChange();
        Table table;
        try
        {
            table = CreateTable(rows.Count, cols, AvailableWidth(parent, ContentWidth()));
            var map = new TableMap(table);
            for (int r = 0; r < rows.Count; r++)
                for (int c = 0; c < rows[r].Count; c++)
                    if (map.At(r, c)?.Blocks.FirstBlock is Paragraph cp && rows[r][c].Length > 0) cp.Inlines.Add(new Run(rows[r][c].Trim('\r')));
            siblings.InsertBefore(paras[0], table);
            if (paras[^1].NextBlock == null) siblings.InsertAfter(paras[^1], new Paragraph()); // before the removal (a list item can't be left holding just the table)
            foreach (var p in paras) siblings.Remove(p);
            TableStyles.Render(table);
            CaretTo(rtb, map.At(0, 0));
        }
        finally { rtb.EndChange(); }
        Changed?.Invoke(rtb);
        return table;
    }

    public enum SortType { Text, Number, Date }

    /// <summary>Sorts the rows of the caret's table by a column (0-based). Rows with merged cells can't be sorted.</summary>
    public static bool Sort(RichTextBox rtb, int column, SortType type, bool descending, bool hasHeader) => Run(rtb, (t, map) =>
    {
        if (column < 0 || column >= map.ColCount) return false;
        var start = hasHeader ? 1 : 0;
        if (map.RowCount - start < 2) return false;
        for (int r = start; r < map.RowCount; r++)
            foreach (var cell in map.Rows[r].Cells)
                if (cell.RowSpan > 1) return false;
        if (map.Rows.Skip(start).Any(row => row.Parent != map.Rows[start].Parent)) return false;
        string KeyText(TableRow row) => map.At(map.Rows.IndexOf(row), column) is TableCell c ? new TextRange(c.ContentStart, c.ContentEnd).Text.Trim() : "";
        var rows = map.Rows.Skip(start).ToList();
        var keyed = rows.Select((row, i) => (Row: row, Index: i, Text: KeyText(row))).ToList();
        IComparer<(TableRow Row, int Index, string Text)> cmp = Comparer<(TableRow Row, int Index, string Text)>.Create((a, b) =>
        {
            int Compare()
            {
                switch (type)
                {
                    case SortType.Number:
                        var na = ParseNumber(a.Text);
                        var nb = ParseNumber(b.Text);
                        if (na == null || nb == null) return (na == null).CompareTo(nb == null); // text after numbers
                        return na.Value.CompareTo(nb.Value);
                    case SortType.Date:
                        var da = DateTime.TryParse(a.Text, CultureInfo.CurrentCulture, DateTimeStyles.None, out var x) ? x : (DateTime?)null;
                        var db = DateTime.TryParse(b.Text, CultureInfo.CurrentCulture, DateTimeStyles.None, out var y) ? y : (DateTime?)null;
                        if (da == null || db == null) return (da == null).CompareTo(db == null);
                        return da.Value.CompareTo(db.Value);
                    default:
                        return string.Compare(a.Text, b.Text, CultureInfo.CurrentCulture, CompareOptions.IgnoreCase);
                }
            }
            var c = Compare();
            if (descending) c = -c;
            return c != 0 ? c : a.Index.CompareTo(b.Index); // stable
        });
        var sorted = keyed.OrderBy(k => k, cmp).Select(k => k.Row).ToList();
        if (sorted.SequenceEqual(rows)) return true;
        var group = (TableRowGroup)rows[0].Parent;
        var firstIndex = group.Rows.IndexOf(rows[0]);
        foreach (var row in rows) group.Rows.Remove(row);
        for (int i = 0; i < sorted.Count; i++) group.Rows.Insert(firstIndex + i, sorted[i]);
        CaretTo(rtb, sorted[0].Cells.FirstOrDefault());
        return true;
    });

    private static double? ParseNumber(string s)
    {
        var clean = new string(s.Where(ch => char.IsDigit(ch) || ch is '.' or ',' or '-' or '+').ToArray());
        if (double.TryParse(clean, NumberStyles.Any, CultureInfo.CurrentCulture, out var d)) return d;
        if (double.TryParse(clean, NumberStyles.Any, CultureInfo.InvariantCulture, out d)) return d;
        return null;
    }

    #endregion
}
