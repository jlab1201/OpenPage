using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using OpenPage.Controls;
using OpenPage.Document;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace OpenPage;

/*
 * Tables like Word (user-reported fixes; model and commands: Document/TableOps.cs):
 *  - New tables start on the left edge of their container (the margin; a list item's text indent) and their border box
 *    is exactly the room there, so the right border lands on the right margin (Formatting.InsertTable). A table never
 *    takes the indents of the paragraph it is inserted at; in an empty paragraph it takes the paragraph's place.
 *  - A paragraph always follows a table (TableOps.EnsureParagraphAfter): when a table is inserted, moved, deleted or
 *    split, when a document is shown (SetDocument), after delete / cut / paste (the fix-up runs inside the command's
 *    change block, so it is part of the same undo step) and after undo/redo at the end of the document. Clicking below
 *    the last table puts the caret there. Enter at the start of a table that begins the document, and Ctrl+Shift+Enter
 *    (Split Table) in its first row, put a paragraph above it.
 *  - Table move handle (Controls/TableMoveHandle.cs): shown while the mouse is over a table (outside its top-left
 *    corner); click selects the table, drag moves it before/after the paragraph under the mouse (drop bar + outline),
 *    one undo step (TableOps.MoveTable).
 */
public partial class MainWindow
{
    private TableMoveHandle _tableHandle;
    private DragDropIndicator _dropIndicator;
    private Table _handleTable;
    private (Table Table, Point Start, bool Moving)? _tableDrag;
    private bool _trailBusy;
    private bool? _docHasTables; // cached for hovering; null = unknown (reset by every change)
    private bool _ignoreMouseHover; // self-test: the real mouse doesn't move the handle while hovering is simulated

    private void InitTableMove()
    {
        CommandManager.AddPreviewExecutedHandler(Editor, TableTrail_PreviewExecuted);
        Editor.TextChanged += (_, e) =>
        {
            if (Editor.Document == null || _applyingPads || _loading) return;
            _docHasTables = null;
            if (e.UndoAction is UndoAction.Undo or UndoAction.Redo)
                Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(FixTrailingParagraphAfterUndo));
            if (_tableHandle?.IsShown == true) Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(RefreshTableHandle));
        };
        Editor.PreviewMouseMove += (_, e) =>
        {
            if (e.LeftButton == MouseButtonState.Released && _tableDrag == null && !_ignoreMouseHover) UpdateTableHover(e.GetPosition(Editor));
        };
        Editor.MouseLeave += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (_tableDrag == null && _tableHandle != null && !_ignoreMouseHover && !_tableHandle.Box.IsMouseOver && !Editor.IsMouseOver) HideTableHandle();
        }));
        PagesChanged += () => { if (_tableHandle?.IsShown == true) RefreshTableHandle(); };
    }

    #region Paragraph after a table

    /// <summary>Delete / cut / paste: runs the command and the fix-up in one change block (one undo step).</summary>
    private void TableTrail_PreviewExecuted(object sender, ExecutedRoutedEventArgs e)
    {
        if (_trailBusy || Editor.IsReadOnly || Editor.Document == null || e.Command is not RoutedCommand cmd) return;
        if (cmd != EditingCommands.Backspace && cmd != EditingCommands.Delete && cmd != EditingCommands.DeletePreviousWord
            && cmd != EditingCommands.DeleteNextWord && cmd != ApplicationCommands.Delete && cmd != ApplicationCommands.Cut
            && cmd != ApplicationCommands.Paste)
            return;
        if (!TableStyles.AllTables(Editor.Document.Blocks).Any() && cmd != ApplicationCommands.Paste) return;
        e.Handled = true;
        _trailBusy = true;
        try
        {
            using (Editor.DeclareChangeBlock())
            {
                cmd.Execute(e.Parameter, Editor);
                TableOps.EnsureParagraphsAfterTables(Editor.Document);
            }
        }
        finally { _trailBusy = false; }
    }

    /// <summary>True when nothing follows the table in the document (it is the last thing in it).</summary>
    private static bool IsAtDocumentEnd(Table t)
    {
        for (DependencyObject x = t; x is TextElement el && x is not FlowDocument; x = el.Parent)
        {
            switch (x)
            {
                case Block b when b.NextBlock != null: return false;
                case ListItem li when li.NextListItem != null: return false;
                case TableCell or TableRow or TableRowGroup: return false; // inside another table: not the end
            }
            if (el.Parent is FlowDocument) return true;
        }
        return false;
    }

    /// <summary>
    /// After undo/redo: a table left as the very last thing of the document gets its paragraph back, outside undo (an
    /// addition at the very end doesn't shift anything the undo stack refers to; any other case is fixed by the next
    /// edit or a click below the table).
    /// </summary>
    private void FixTrailingParagraphAfterUndo()
    {
        if (Editor.Document == null) return;
        var last = TableOps.TablesNeedingParagraph(Editor.Document).Where(IsAtDocumentEnd).ToList();
        if (last.Count == 0) return;
        WithPageLayoutChange(() => { foreach (var t in last) TableOps.EnsureParagraphAfter(t); });
        SchedulePagination();
    }

    /// <summary>Click below the text: the caret goes to the end; a table there first gets its paragraph (an edit).</summary>
    private void EnsureParagraphAtDocumentEnd()
    {
        var last = TableOps.TablesNeedingParagraph(Editor.Document).Where(IsAtDocumentEnd).ToList();
        if (last.Count == 0) return;
        Editor.BeginChange();
        try { foreach (var t in last) TableOps.EnsureParagraphAfter(t); }
        finally { Editor.EndChange(); }
    }

    /// <summary>The table whose very start holds the caret when nothing precedes it in its container (Enter adds a paragraph above).</summary>
    private static Table TableToOpenAbove(RichTextBox rtb)
    {
        if (rtb?.Document == null || !rtb.Selection.IsEmpty) return null;
        var para = rtb.CaretPosition.Paragraph;
        var cell = DocHelpers.FindAncestor<TableCell>(para);
        if (cell == null || TableOps.TableOf(cell) is not Table t) return null;
        var map = new TableMap(t);
        if (map.RowCount == 0 || map.At(0, 0) != cell || cell.Blocks.FirstBlock != para) return null;
        if (rtb.CaretPosition.CompareTo(para.ContentStart.GetInsertionPosition(LogicalDirection.Forward)) > 0) return null;
        // Nothing before the table: it starts the document (or its cell / list item), sections included.
        for (DependencyObject x = t; x is Block b; x = b.Parent)
        {
            if (b.PreviousBlock != null) return null;
            if (b.Parent is not Section) break;
        }
        return t;
    }

    #endregion

    #region Move handle

    private bool CanMoveTable(Table t) => t?.Parent is FlowDocument or Section or ListItem && DocHelpers.FindAncestor<FlowDocument>(t) == Editor.Document
                                          && !Editor.IsReadOnly && !IsEditingHeaderFooter;

    /// <summary>Left edge of a block's container in Editor coordinates (page margin plus list/section indents).</summary>
    private double ContainerLeft(DependencyObject parent)
    {
        double x = Editor.Padding.Left + Editor.Document.PagePadding.Left;
        static double V(double v) => double.IsNaN(v) ? 0 : v;
        for (var d = parent; d != null && d is not FlowDocument; d = (d as FrameworkContentElement)?.Parent)
        {
            if (d is Block b) x += V(b.Margin.Left) + V(b.Padding.Left) + V(b.BorderThickness.Left);
            else if (d is ListItem li) x += V(li.Margin.Left) + V(li.Padding.Left) + V(li.BorderThickness.Left);
        }
        return x;
    }

    /// <summary>The table's border box as laid out (Editor coordinates); a table split over pages spans the gap.</summary>
    public Rect? TableBounds(Table t)
    {
        if (t?.Parent == null || Editor.Document == null) return null;
        var map = new TableMap(t);
        if (map.RowCount == 0) return null;
        var first = map.Rows[0].Cells.FirstOrDefault();
        var lastRow = map.Rows[^1];
        if (first == null || lastRow.Cells.Count == 0) return null;
        var widths = TableOps.Widths(t, map.ColCount, TableOps.AvailableWidth(t.Parent, _page.ContentWidth));
        var left = ContainerLeft(t.Parent) + (double.IsNaN(t.Margin.Left) ? 0 : t.Margin.Left);
        var fp = first.Blocks.FirstBlock;
        var a = first.ContentStart.GetInsertionPosition(LogicalDirection.Forward).GetCharacterRect(LogicalDirection.Forward);
        if (a.IsEmpty || double.IsInfinity(a.Top)) return null;
        double top = a.Top - (fp?.Padding.Top ?? 0) - (fp != null && !double.IsNaN(fp.Margin.Top) ? fp.Margin.Top : 0) - first.Padding.Top - first.BorderThickness.Top;
        if (fp != null && LayoutPadding.Get(fp) > 0 && _pages.Count > 0) top = Math.Max(top, _pages[PageIndexAt(a.Top)].ContentTop); // first row pushed to a new page
        double bottom = a.Bottom;
        foreach (var c in lastRow.Cells)
        {
            var b = c.ContentEnd.GetInsertionPosition(LogicalDirection.Backward).GetCharacterRect(LogicalDirection.Backward);
            if (b.IsEmpty || double.IsInfinity(b.Bottom)) continue;
            var lb = c.Blocks.LastBlock;
            bottom = Math.Max(bottom, b.Bottom + (lb != null && !double.IsNaN(lb.Margin.Bottom) ? lb.Margin.Bottom : 0) + c.Padding.Bottom + c.BorderThickness.Bottom);
        }
        return new Rect(left, top, Math.Max(1, widths.Sum()), Math.Max(1, bottom - top));
    }

    /// <summary>Where the handle goes for a table (its top-left corner, Editor coordinates).</summary>
    private Point? HandlePosition(Table t) => TableBounds(t) is Rect r ? new Point(r.Left - TableMoveHandle.Size - 3, r.Top - TableMoveHandle.Size - 3) : null;

    private void EnsureTableHandle()
    {
        if (_tableHandle != null) return;
        var layer = AdornerLayer.GetAdornerLayer(Editor);
        if (layer == null) return;
        _tableHandle = new TableMoveHandle(Editor);
        layer.Add(_tableHandle);
        var box = _tableHandle.Box;
        box.MouseLeftButtonDown += TableHandle_MouseDown;
        box.MouseMove += TableHandle_MouseMove;
        box.MouseLeftButtonUp += TableHandle_MouseUp;
        box.LostMouseCapture += (_, _) => EndTableDrag(apply: false, default);
        box.MouseLeave += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (_tableDrag == null && !_ignoreMouseHover && !box.IsMouseOver && !Editor.IsMouseOver) HideTableHandle();
        }));
    }

    /// <summary>Shows the handle for the table under the mouse (Editor coordinates); hides it elsewhere.</summary>
    public void UpdateTableHover(Point pt)
    {
        if (Editor.Document == null || Editor.IsReadOnly || IsEditingHeaderFooter) { HideTableHandle(); return; }
        _docHasTables ??= TableStyles.AllTables(Editor.Document.Blocks).Any();
        if (_docHasTables == false) { HideTableHandle(); return; }
        // Keep the current table while the mouse is over it or on its way to the handle (above / left of the corner).
        if (_handleTable != null && TableBounds(_handleTable) is Rect cur && Inflate(cur).Contains(pt)) { ShowTableHandle(_handleTable); return; }
        var pos = Editor.GetPositionFromPoint(pt, true);
        var t = pos != null ? TableOps.OutermostTable(pos.Parent) : null;
        if (t != null && CanMoveTable(t) && TableBounds(t) is Rect r && Inflate(r).Contains(pt)) ShowTableHandle(t);
        else HideTableHandle();

        static Rect Inflate(Rect r) => new(r.Left - TableMoveHandle.Size - 6, r.Top - TableMoveHandle.Size - 6, r.Width + TableMoveHandle.Size + 6, r.Height + TableMoveHandle.Size + 6);
    }

    /// <summary>Shows the move handle of a table (also used by the self-test to simulate hovering).</summary>
    public bool ShowTableHandle(Table t)
    {
        EnsureTableHandle();
        if (_tableHandle == null || !CanMoveTable(t) || HandlePosition(t) is not Point p) { HideTableHandle(); return false; }
        _handleTable = t;
        _tableHandle.Show(p);
        return true;
    }

    private void HideTableHandle()
    {
        _handleTable = null;
        _tableHandle?.Hide();
    }

    private void RefreshTableHandle()
    {
        if (_tableHandle?.IsShown != true || _tableDrag != null) return;
        if (_handleTable == null || !CanMoveTable(_handleTable)) { HideTableHandle(); return; }
        ShowTableHandle(_handleTable);
    }

    /// <summary>The move handle's square in Editor coordinates while shown (self-test).</summary>
    public Rect? TableHandleRect => _tableHandle?.IsShown == true ? new Rect(_tableHandle.Position, new Size(TableMoveHandle.Size, TableMoveHandle.Size)) : null;

    /// <summary>Click on the handle: selects the whole table (Word).</summary>
    public void SelectWholeTable(Table t)
    {
        var first = t.RowGroups.SelectMany(g => g.Rows).SelectMany(r => r.Cells).FirstOrDefault();
        if (first == null) return;
        Editor.Focus();
        var p = first.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
        Editor.Selection.Select(p, p);
        TableOps.Select(Editor, TableOps.SelectWhat.Table); // Layout › Select › Select Table
        UpdateTableTabs();
    }

    private void TableHandle_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_handleTable == null) return;
        e.Handled = true;
        SelectWholeTable(_handleTable);
        if (e.ClickCount > 1) return;
        _tableDrag = (_handleTable, e.GetPosition(Editor), false);
        _tableHandle.Box.CaptureMouse();
    }

    private void TableHandle_MouseMove(object sender, MouseEventArgs e)
    {
        if (_tableDrag is not { } d || !_tableHandle.Box.IsMouseCaptured || e.LeftButton != MouseButtonState.Pressed) return;
        var pt = e.GetPosition(Editor);
        if (!d.Moving && (pt - d.Start).Length < 4) return;
        _tableDrag = d with { Moving = true };
        ShowTableDrop(d.Table, pt, pt - d.Start);
        e.Handled = true;
    }

    private void TableHandle_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_tableDrag == null) return;
        e.Handled = true;
        EndTableDrag(apply: true, e.GetPosition(Editor));
    }

    private void EndTableDrag(bool apply, Point pt)
    {
        if (_tableDrag is not { } d) return;
        _tableDrag = null;
        HideDropIndicator();
        if (_tableHandle?.Box.IsMouseCaptured == true) _tableHandle.Box.ReleaseMouseCapture();
        if (apply && d.Moving) DropTable(d.Table, pt);
        RefreshTableHandle();
    }

    /// <summary>Where a table dropped at a point goes: before or after this block, with the drop bar (Editor coordinates).</summary>
    private (Block Target, bool Before, double Y, double X0, double X1)? TableDropTarget(Table t, Point pt)
    {
        var pos = Editor.GetPositionFromPoint(pt, true);
        if (pos == null) return null;
        var para = pos.Paragraph ?? DocHelpers.FindAncestor<Paragraph>(pos.Parent);
        Block target = TableOps.OutermostTable(pos.Parent) is Table outer ? outer : para;
        if (target == null) return null;
        // A table of contents is one unit; anything else inside a Section / list item is a fine neighbour.
        for (var x = target.Parent; x != null && x is not FlowDocument; x = (x as FrameworkContentElement)?.Parent)
            if (x is Section s && FieldOps.IsToc(s)) target = s;
        if (target.Parent is not (FlowDocument or Section or ListItem)) return null;
        for (DependencyObject x = target; x != null; x = (x as FrameworkContentElement)?.Parent)
            if (x == t) return null; // onto itself
        double top, bottom;
        if (target is Table tt && TableBounds(tt) is Rect tb) { top = tb.Top; bottom = tb.Bottom; }
        else
        {
            var a = target.ContentStart.GetInsertionPosition(LogicalDirection.Forward).GetCharacterRect(LogicalDirection.Forward);
            var b = target.ContentEnd.GetInsertionPosition(LogicalDirection.Backward).GetCharacterRect(LogicalDirection.Backward);
            if (a.IsEmpty || b.IsEmpty) return null;
            top = a.Top;
            bottom = Math.Max(a.Bottom, b.Bottom);
        }
        var before = pt.Y < (top + bottom) / 2;
        var x0 = ContainerLeft(target.Parent);
        return (target, before, before ? top : bottom, x0, x0 + TableOps.AvailableWidth(target.Parent, _page.ContentWidth));
    }

    private void ShowTableDrop(Table t, Point pt, Vector delta)
    {
        if (_dropIndicator == null)
        {
            var layer = AdornerLayer.GetAdornerLayer(Editor);
            if (layer == null) return;
            _dropIndicator = new DragDropIndicator(Editor);
            layer.Add(_dropIndicator);
        }
        Rect? ghost = TableBounds(t) is Rect r ? Rect.Offset(r, delta) : null;
        var target = TableDropTarget(t, pt);
        _dropIndicator.Set(null, target is { } d ? (d.Y, d.X0, d.X1) : null, ghost);
    }

    private void HideDropIndicator()
    {
        if (_dropIndicator == null) return;
        AdornerLayer.GetAdornerLayer(Editor)?.Remove(_dropIndicator);
        _dropIndicator = null;
    }

    /// <summary>Drops a dragged table at a point (Editor coordinates): one undo step. Public for the self-test.</summary>
    public bool DropTable(Table t, Point pt)
    {
        if (TableDropTarget(t, pt) is not { } d) return false;
        if (!TableOps.MoveTable(Editor, t, d.Target, d.Before)) return false;
        MarkDirty();
        SchedulePagination();
        return true;
    }

    #endregion
    #region Self-test

    partial void SelfTestTableMove(Action<string, Func<bool>> step, string folder)
    {
        void Pump() => Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
        var report = new StringBuilder();
        var root = (FrameworkElement)Content;
        _ignoreMouseHover = true; // hovering is simulated below (UpdateTableHover); the real mouse must not interfere

        RenderTargetBitmap Render()
        {
            root.UpdateLayout();
            var bmp = new RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth), (int)Math.Ceiling(root.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            bmp.Render(root);
            return bmp;
        }
        void Shot(string name)
        {
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(Render()));
            using var fs = File.Create(Path.Combine(folder, name));
            enc.Save(fs);
        }
        void ScrollTo(double yEditor)
        {
            UpdateLayout();
            var at = Editor.TranslatePoint(new Point(_page.Margins.Left, yEditor), DocScroller);
            DocScroller.ScrollToVerticalOffset(DocScroller.VerticalOffset + at.Y - 150);
            DocScroller.ScrollToHorizontalOffset(DocScroller.HorizontalOffset + at.X - 80);
            UpdateLayout();
        }
        // Rendered left/right border edges (Editor coordinates) across the middle of the table's first row: the first and
        // last ink pixels between the page's left edge and its right edge (the caret is kept out of the row).
        (double Left, double Right) RenderedEdges(Table t)
        {
            var first = t.RowGroups[0].Rows[0].Cells[0];
            var r = first.ContentStart.GetInsertionPosition(LogicalDirection.Forward).GetCharacterRect(LogicalDirection.Forward);
            var yEditor = r.Top + r.Height / 2;
            ScrollTo(yEditor);
            var bmp = Render();
            int w = bmp.PixelWidth;
            var y = (int)Editor.TranslatePoint(new Point(0, yEditor), root).Y;
            var row = new byte[w * 4];
            bmp.CopyPixels(new Int32Rect(0, y, w, 1), row, w * 4, 0);
            bool Ink(int x) => x >= 0 && x < w && row[x * 4] + row[x * 4 + 1] + row[x * 4 + 2] < 600 && row[x * 4 + 3] > 200;
            var x0 = (int)Math.Ceiling(Editor.TranslatePoint(new Point(4, yEditor), root).X);
            var x1 = (int)Editor.TranslatePoint(new Point(_page.Width - 4, yEditor), root).X;
            int left = -1, right = -1;
            for (int x = x0; x <= x1; x++) if (Ink(x)) { left = x; break; }
            for (int x = x1; x >= x0; x--) if (Ink(x)) { right = x + 1; break; }
            double ToEditor(int px) => root.TranslatePoint(new Point(px, y), Editor).X;
            return (left < 0 ? double.NaN : ToEditor(left), right < 0 ? double.NaN : ToEditor(right));
        }
        double MarginL() => _page.Margins.Left;
        double MarginR() => _page.Margins.Left + _page.ContentWidth;
        Table CaretTable() => DocHelpers.FindAncestor<Table>(Editor.CaretPosition.Paragraph);
        void CaretAfter(Table t) { if (t.NextBlock is Paragraph p) Editor.CaretPosition = p.ContentStart; }
        void Caret(TextPointer p) { Editor.Focus(); Editor.Selection.Select(p, p); }
        string Text(Block b) => new TextRange(b.ContentStart, b.ContentEnd).Text.Trim();
        bool Near(double a, double b, double tol) => Math.Abs(a - b) <= tol;
        string Order() => string.Join("|", Editor.Document.Blocks.Select(b => b is Table ? "T" : Text(b)));
        // The table where the user inserts it (grid picker call), measured on screen.
        (Table T, double L, double R) Insert(Action setup, int cols = 3)
        {
            NewDocument(force: true);
            Editor.Focus();
            setup();
            Formatting.InsertTable(Editor, 2, cols, TextWidthOf(Editor));
            Pump();
            var t = CaretTable();
            CaretAfter(t);
            Pump();
            var (l, r) = RenderedEdges(t);
            report.AppendLine($"table: parent {t.Parent?.GetType().Name}, rendered {l:0.##}..{r:0.##}, margins {MarginL():0.##}..{MarginR():0.##}, zoom {_zoom}, cols {string.Join(",", t.Columns.Select(c => c.Width.Value.ToString("0.##")))}");
            return (t, l, r);
        }
        void TypeText(string text)
        {
            Editor.Selection.Text = text;
            Editor.CaretPosition = Editor.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
        }

        // ---------------- 1. new table at the margins (measured on screen) ----------------
        step("table margins: at the start of a document the table starts on the left margin and ends on the right margin", () =>
        {
            var (t, l, r) = Insert(() => { });
            return Editor.Document.Blocks.FirstBlock == t && t.NextBlock is Paragraph && Near(l, MarginL(), 1) && Near(r, MarginR(), 1);
        });
        step("table margins: after a normal paragraph", () =>
        {
            var (t, l, r) = Insert(() => TypeText("Before the table"));
            return t.Parent is FlowDocument && Near(l, MarginL(), 1) && Near(r, MarginR(), 1) && Near(TableBounds(t)?.Right ?? 0, MarginR(), 0.5);
        });
        step("table margins: an indented paragraph's indents are not taken by the table", () =>
        {
            var (t, l, r) = Insert(() =>
            {
                TypeText("Indented");
                var p = Editor.CaretPosition.Paragraph;
                p.Margin = new Thickness(72, 0, 24, 10);
                p.TextIndent = 36;
            });
            return t.Margin.Left == 0 && Near(l, MarginL(), 1) && Near(r, MarginR(), 1);
        });
        step("table margins: in a list item the table starts at the list's indent and still ends on the right margin", () =>
        {
            var (t, l, r) = Insert(() => { TypeText("Item"); Bullets_Click(null, null); });
            return t.Parent is ListItem && Near(l, ContainerLeft(t.Parent), 1) && l > MarginL() + 10 && Near(r, MarginR(), 1);
        });
        step("table margins: 90% and 150% zoom, 7 columns, custom margins", () =>
        {
            var ok = true;
            foreach (var zoom in new[] { 0.9, 1.5 })
            {
                SetZoom(zoom);
                var (_, l, r) = Insert(() => { SetPage(p => p.Margins = new Thickness(60, 96, 130, 96)); TypeText("Text"); }, cols: 7);
                ok &= Near(l, MarginL(), 1.5 / zoom) && Near(r, MarginR(), 1.5 / zoom);
            }
            SetZoom(1);
            return ok;
        });
        Insert(() => TypeText("A new table: left border on the left margin, right border on the right margin."));
        Shot("tablefix_margins.png");

        // ---------------- 2. paragraph after a table ----------------
        step("trailing paragraph: a table inserted at the end of the document has a paragraph after it; clicking below goes there", () =>
        {
            NewDocument(force: true);
            Editor.Focus();
            TypeText("Above");
            Formatting.InsertTable(Editor, 2, 2, TextWidthOf(Editor));
            Pump();
            var t = CaretTable();
            var last = Editor.Document.Blocks.LastBlock as Paragraph;
            // Click in the page below the text (PageBorder) and hit-test just below the table.
            var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.MouseDownEvent };
            PageBorder.RaiseEvent(args);
            var clicked = Editor.CaretPosition.Paragraph == last;
            var below = TableBounds(t) is Rect b ? Editor.GetPositionFromPoint(new Point(b.Left + 40, b.Bottom + 6), true)?.Paragraph : null;
            Editor.Selection.Text = "Typed below the table";
            Pump();
            ScrollTo(TableBounds(t)?.Top ?? 0);
            Shot("tablefix_trailing_paragraph.png");
            Editor.Undo();
            return t.NextBlock == last && last != null && clicked && below == last;
        });
        step("trailing paragraph: Enter at the end of the last cell stays in the cell", () =>
        {
            var t = Editor.Document.Blocks.OfType<Table>().First();
            var lastCell = t.RowGroups[0].Rows[^1].Cells[^1];
            Caret(lastCell.ContentEnd.GetInsertionPosition(LogicalDirection.Backward));
            var blocks = Editor.Document.Blocks.Count;
            EditingCommands.EnterParagraphBreak.Execute(null, Editor);
            var ok = lastCell.Blocks.Count == 2 && Editor.Document.Blocks.Count == blocks && DocHelpers.FindAncestor<TableCell>(Editor.CaretPosition.Paragraph) == lastCell;
            Editor.Undo();
            return ok && lastCell.Blocks.Count == 1;
        });
        step("trailing paragraph: Backspace / Delete / Cut of the paragraph after the table leave one there", () =>
        {
            var t = Editor.Document.Blocks.OfType<Table>().First();
            var ok = true;
            foreach (var cmd in new RoutedCommand[] { EditingCommands.Backspace, EditingCommands.Delete, ApplicationCommands.Cut })
            {
                if (t.NextBlock is not Paragraph p) return false;
                if (cmd == EditingCommands.Backspace) Caret(p.ContentStart);
                else Editor.Selection.Select(t.ElementEnd, Editor.Document.ContentEnd); // everything after the table
                cmd.Execute(null, Editor);
                ok &= t.NextBlock is Paragraph && Editor.Document.Blocks.LastBlock is Paragraph;
                report.AppendLine($"after {cmd.Name}: {Order()}");
            }
            return ok;
        });
        step("trailing paragraph: delete the table and undo/redo keep a paragraph after it", () =>
        {
            var t = Editor.Document.Blocks.OfType<Table>().First();
            Caret(t.RowGroups[0].Rows[0].Cells[0].ContentStart.GetInsertionPosition(LogicalDirection.Forward));
            TableOps.DeleteTable(Editor);
            var gone = !Editor.Document.Blocks.OfType<Table>().Any() && Editor.Document.Blocks.LastBlock is Paragraph;
            Editor.Undo();
            Pump();
            var back = Editor.Document.Blocks.OfType<Table>().FirstOrDefault();
            var ok = back != null && back.NextBlock is Paragraph && TableOps.GetProps(back) != null;
            Editor.Redo();
            Pump();
            Editor.Undo();
            Pump();
            back = Editor.Document.Blocks.OfType<Table>().FirstOrDefault();
            return gone && ok && back?.NextBlock is Paragraph;
        });
        step("trailing paragraph: pasting a table at the end of the document keeps a paragraph after it", () =>
        {
            var t = Editor.Document.Blocks.OfType<Table>().First();
            SelectWholeTable(t);
            ApplicationCommands.Copy.Execute(null, Editor);
            var end = (Paragraph)Editor.Document.Blocks.LastBlock;
            Caret(end.ContentStart);
            ApplicationCommands.Paste.Execute(null, Editor);
            Pump();
            var tables = TableStyles.AllTables(Editor.Document.Blocks).ToList();
            report.AppendLine($"paste: {Order()}");
            var ok = tables.Count == 2 && tables.All(x => !TableOps.NeedsParagraphAfter(x)) && Editor.Document.Blocks.LastBlock is Paragraph;
            Editor.Undo();
            Pump();
            return ok && TableStyles.AllTables(Editor.Document.Blocks).Count() == 1 && Editor.Document.Blocks.LastBlock is Paragraph;
        });
        step("trailing paragraph: a .docx whose body ends with a table opens with a paragraph after it; save/reopen adds no more", () =>
        {
            var path = Path.Combine(folder, "tablefix_ends_with_table.docx");
            using (var pkg = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Create(path, DocumentFormat.OpenXml.WordprocessingDocumentType.Document))
            {
                var main = pkg.AddMainDocumentPart();
                W.TableCell Cell(string text) => new(new W.TableCellProperties(new W.TableCellWidth { Width = "4680", Type = W.TableWidthUnitValues.Dxa }), new W.Paragraph(new W.Run(new W.Text(text))));
                var tbl = new W.Table(new W.TableProperties(new W.TableBorders(new W.TopBorder { Val = W.BorderValues.Single, Size = 4 }, new W.LeftBorder { Val = W.BorderValues.Single, Size = 4 },
                                                                                 new W.BottomBorder { Val = W.BorderValues.Single, Size = 4 }, new W.RightBorder { Val = W.BorderValues.Single, Size = 4 },
                                                                                 new W.InsideHorizontalBorder { Val = W.BorderValues.Single, Size = 4 }, new W.InsideVerticalBorder { Val = W.BorderValues.Single, Size = 4 })),
                                      new W.TableGrid(new W.GridColumn { Width = "4680" }, new W.GridColumn { Width = "4680" }),
                                      new W.TableRow(Cell("a"), Cell("b")), new W.TableRow(Cell("c"), Cell("d")));
                main.Document = new W.Document(new W.Body(new W.Paragraph(new W.Run(new W.Text("Intro"))), tbl,
                    new W.SectionProperties(new W.PageSize { Width = 12240, Height = 15840 }, new W.PageMargin { Top = 1440, Bottom = 1440, Left = 1440U, Right = 1440U })));
                main.Document.Save();
            }
            int Trailing(string file)
            {
                using var pkg = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(file, false);
                var els = pkg.MainDocumentPart.Document.Body.ChildElements.Where(c => c is not W.SectionProperties).ToList();
                return els.Count - 1 - els.FindLastIndex(c => c is W.Table);
            }
            OpenFile(path);
            Pump();
            var t = Editor.Document.Blocks.OfType<Table>().First();
            var shown = t.NextBlock is Paragraph && !_dirty;
            var saved1 = Path.Combine(folder, "tablefix_ends_with_table_1.docx");
            var saved2 = Path.Combine(folder, "tablefix_ends_with_table_2.docx");
            FileFormats.Save(Editor.Document, _page, saved1, _sourcePackage, _sections, _review);
            OpenFile(saved1);
            Pump();
            FileFormats.Save(Editor.Document, _page, saved2, _sourcePackage, _sections, _review);
            var n1 = Trailing(saved1);
            var n2 = Trailing(saved2);
            report.AppendLine($"ends with table: shown with paragraph {shown}, paragraphs after the table on save {n1}, after reopen+save {n2}");
            return shown && n1 == 1 && n2 == 1 && Editor.Document.Blocks.OfType<Table>().Single().NextBlock is Paragraph;
        });
        step("trailing paragraph: Enter at the start of a table that begins the document opens a paragraph above it", () =>
        {
            NewDocument(force: true);
            Editor.Focus();
            Formatting.InsertTable(Editor, 2, 2, TextWidthOf(Editor));
            var t = CaretTable();
            var first = t.RowGroups[0].Rows[0].Cells[0];
            Caret(first.ContentStart.GetInsertionPosition(LogicalDirection.Forward));
            var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(Editor), 0, Key.Enter) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            Window_PreviewKeyDown(this, args);
            var ok = args.Handled && Editor.Document.Blocks.FirstBlock is Paragraph p && p.NextBlock == t && Editor.CaretPosition.Paragraph == p;
            Editor.Undo();
            var undone = Editor.Document.Blocks.FirstBlock == t;
            // Not at the start of the first cell: Enter is the editor's own (a new paragraph in the cell).
            Caret(t.RowGroups[0].Rows[0].Cells[1].ContentStart.GetInsertionPosition(LogicalDirection.Forward));
            var args2 = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(Editor), 0, Key.Enter) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            Window_PreviewKeyDown(this, args2);
            return ok && undone && !args2.Handled && Editor.Document.Blocks.FirstBlock == t;
        });
        step("trailing paragraph: Split Table (Ctrl+Shift+Enter) splits with a paragraph between; in the first row it opens one above", () =>
        {
            NewDocument(force: true);
            Editor.Focus();
            TypeText("Above");
            Formatting.InsertTable(Editor, 4, 2, TextWidthOf(Editor));
            var t = CaretTable();
            Caret(t.RowGroups[0].Rows[2].Cells[0].ContentStart.GetInsertionPosition(LogicalDirection.Forward));
            var split = TableOps.SplitTable(Editor);
            var tables = Editor.Document.Blocks.OfType<Table>().ToList();
            var ok = split && tables.Count == 2 && tables[0].NextBlock is Paragraph mid && mid.NextBlock == tables[1] && tables[1].NextBlock is Paragraph
                     && new TableMap(tables[0]).RowCount == 2 && new TableMap(tables[1]).RowCount == 2;
            Caret(tables[1].RowGroups[0].Rows[0].Cells[0].ContentStart.GetInsertionPosition(LogicalDirection.Forward));
            var above = TableOps.SplitTable(Editor);
            var ok2 = above && tables[1].PreviousBlock is Paragraph p1 && p1.PreviousBlock is Paragraph && Editor.CaretPosition.Paragraph == tables[1].PreviousBlock;
            report.AppendLine($"split: {Order()}");
            Editor.Undo();
            Editor.Undo();
            return ok && ok2 && Editor.Document.Blocks.OfType<Table>().Count() == 1;
        });

        // ---------------- 3. move handle ----------------
        Table moving = null;
        step("move handle: shown at the table's top-left corner while the mouse is over the table, hidden elsewhere", () =>
        {
            NewDocument(force: true);
            Editor.Focus();
            TypeText("First paragraph");
            EditingCommands.EnterParagraphBreak.Execute(null, Editor);
            TypeText("Second paragraph");
            EditingCommands.EnterParagraphBreak.Execute(null, Editor);
            TypeText("Third paragraph");
            var second = Editor.Document.Blocks.OfType<Paragraph>().ElementAt(1);
            Caret(second.ContentEnd.GetInsertionPosition(LogicalDirection.Backward));
            Formatting.InsertTable(Editor, 3, 3, TextWidthOf(Editor));
            moving = CaretTable();
            TableOps.SetTableProps(Editor, p => p with { StyleId = "GridTable4-Accent1" });
            CaretAfter(moving);
            Pump();
            var b = TableBounds(moving).Value;
            ScrollTo(b.Top);
            UpdateTableHover(new Point(b.Left + 30, b.Top + 8));
            var shown = TableHandleRect is Rect h && Near(h.Right, b.Left - 3, 0.5) && Near(h.Bottom, b.Top - 3, 0.5);
            Pump();
            // The handle is drawn: ink (its border / arrow) inside its square on screen.
            var bmp = Render();
            var hr = TableHandleRect.Value;
            var tl = Editor.TranslatePoint(hr.TopLeft, root);
            var size = (int)Math.Round(TableMoveHandle.Size * _zoom);
            var px = new byte[size * size * 4];
            bmp.CopyPixels(new Int32Rect((int)tl.X, (int)tl.Y, size, size), px, size * 4, 0);
            var ink = Enumerable.Range(0, size * size).Count(i => px[i * 4] + px[i * 4 + 1] + px[i * 4 + 2] < 500);
            Shot("tablefix_move_handle.png");
            UpdateTableHover(new Point(b.Left + 30, b.Bottom + 120)); // far below the table
            var hidden = TableHandleRect == null;
            UpdateTableHover(new Point(b.Left - 8, b.Top - 8)); // next to the corner, no table hovered yet
            var none = TableHandleRect == null;
            UpdateTableHover(new Point(b.Left + 30, b.Top + 8));
            UpdateTableHover(new Point(b.Left - 8, b.Top - 8)); // on the way to the handle
            var kept = TableHandleRect != null;
            report.AppendLine($"handle: shown {shown}, ink pixels {ink}, hidden {hidden}, none {none}, kept {kept}");
            return shown && ink >= 10 && hidden && none && kept;
        });
        step("move handle: clicking it selects the whole table", () =>
        {
            ShowTableHandle(moving);
            Caret(Editor.Document.ContentStart.GetInsertionPosition(LogicalDirection.Forward));
            var down = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonDownEvent };
            _tableHandle.Box.RaiseEvent(down);
            var cells = TableOps.SelectedCells(Editor);
            var armed = _tableDrag?.Table == moving;
            EndTableDrag(apply: false, default); // (a real release without moving does the same)
            report.AppendLine($"click: selection {TableOps.SelectedRect(Editor, new TableMap(moving))}, cells {cells.Count}, design tab {TableDesignTab.Visibility}, handle table {_handleTable == moving}");
            return down.Handled && armed && cells.Count == 9 && TableDesignTab.Visibility == Visibility.Visible && Editor.Document.Blocks.OfType<Table>().Single() == moving;
        });
        step("move handle: dragging shows a drop bar and moves the table below a paragraph (one undo step, model kept)", () =>
        {
            var third = Editor.Document.Blocks.OfType<Paragraph>().First(p => Text(p) == "Third paragraph");
            var r = third.ContentEnd.GetInsertionPosition(LogicalDirection.Backward).GetCharacterRect(LogicalDirection.Backward);
            var drop = new Point(r.Left - 10, r.Bottom - 2); // lower half of the paragraph: after it
            var start = TableHandleRect?.TopLeft ?? new Point();
            ShowTableDrop(moving, drop, drop - start);
            var bar = _dropIndicator?.Bar;
            Shot("tablefix_move_drag.png");
            HideDropIndicator();
            var order0 = Order();
            var moved = DropTable(moving, drop);
            Pump();
            var order1 = Order();
            Editor.Undo();
            Pump();
            var order2 = Order();
            var restored = Editor.Document.Blocks.OfType<Table>().Single();
            var model = TableOps.GetProps(restored)?.StyleId == "GridTable4-Accent1";
            Editor.Redo();
            Pump();
            var order3 = Order();
            report.AppendLine($"move: {order0} -> {order1} -> undo {order2} -> redo {order3}; bar {bar}");
            return bar != null && moved && order0 == "First paragraph|Second paragraph|T|Third paragraph"
                   && order1 == "First paragraph|Second paragraph|Third paragraph|T|" && order2 == order0 && order3 == order1 && model;
        });
        step("move handle: drop above the first paragraph; a drop onto the table itself does nothing", () =>
        {
            var t = Editor.Document.Blocks.OfType<Table>().Single();
            var firstPara = (Paragraph)Editor.Document.Blocks.FirstBlock;
            var r = firstPara.ContentStart.GetInsertionPosition(LogicalDirection.Forward).GetCharacterRect(LogicalDirection.Forward);
            var onItself = TableBounds(t) is Rect b && !DropTable(t, new Point(b.Left + 20, b.Top + 10));
            var moved = DropTable(t, new Point(r.Left + 5, r.Top + 1));
            var order = Order();
            report.AppendLine("moved to the top: " + order);
            var ok = Editor.Document.Blocks.FirstBlock == t && t.NextBlock == firstPara && Editor.Document.Blocks.LastBlock is Paragraph;
            Editor.Undo();
            return onItself && moved && ok;
        });
        step("move handle: works for a table on page 2 and in the dark theme (theme brushes)", () =>
        {
            NewDocument(force: true);
            Editor.Focus();
            for (int i = 0; i < 45; i++) { TypeText($"Line {i + 1}"); EditingCommands.EnterParagraphBreak.Execute(null, Editor); }
            Formatting.InsertTable(Editor, 2, 3, TextWidthOf(Editor));
            var t = CaretTable();
            CaretAfter(t);
            RepaginateNow(true);
            Pump();
            var b = TableBounds(t).Value;
            var page = PageIndexAt(b.Top);
            UpdateTableHover(new Point(b.Left + 20, b.Top + 6));
            var ok = page >= 1 && TableHandleRect is Rect h && h.Top >= _pages[page].Top && Near(h.Right, b.Left - 3, 0.5);
            SetTheme(Services.Theme.Dark);
            Pump();
            ScrollTo(b.Top);
            UpdateTableHover(new Point(b.Left + 20, b.Top + 6));
            var bg = (_tableHandle.Box as Border)?.Background as SolidColorBrush;
            var dark = bg != null && bg.Color == Services.Theme.Color("MoveHandleBackground") && bg.Color == Color.FromRgb(0x4F, 0xD1, 0xC5);
            Shot("tablefix_move_handle_dark.png");
            SetTheme(Services.Theme.Light);
            Pump();
            var light = ((_tableHandle.Box as Border)?.Background as SolidColorBrush)?.Color == Color.FromRgb(0x0F, 0x76, 0x6E); // the teal accent
            report.AppendLine($"page {page + 1}: handle ok {ok}, dark {dark}, light {light}");
            HideTableHandle();
            return ok && dark && light;
        });
        step("move handle: a moved table saves and reopens with one paragraph after it", () =>
        {
            NewDocument(force: true);
            Editor.Focus();
            TypeText("One");
            EditingCommands.EnterParagraphBreak.Execute(null, Editor);
            TypeText("Two");
            var one = (Paragraph)Editor.Document.Blocks.FirstBlock;
            Caret(one.ContentEnd.GetInsertionPosition(LogicalDirection.Backward));
            Formatting.InsertTable(Editor, 2, 2, TextWidthOf(Editor));
            var t = CaretTable();
            Pump();
            var two = Editor.Document.Blocks.OfType<Paragraph>().First(p => Text(p) == "Two");
            var r = two.ContentEnd.GetInsertionPosition(LogicalDirection.Backward).GetCharacterRect(LogicalDirection.Backward);
            DropTable(t, new Point(r.Left, r.Bottom - 2));
            var path = Path.Combine(folder, "tablefix_moved.docx");
            FileFormats.Save(Editor.Document, _page, path, _sourcePackage, _sections, _review);
            var back = FileFormats.Load(path);
            var blocks = back.Doc.Blocks.Select(b => b is Table ? "T" : new TextRange(b.ContentStart, b.ContentEnd).Text.Trim()).ToList();
            report.AppendLine("moved and reopened: " + string.Join("|", blocks));
            return string.Join("|", blocks) == "One|Two|T|";
        });

        SelfTestPictureDrag(step, folder, report, Shot, ScrollTo);

        File.WriteAllText(Path.Combine(folder, "tablefix.txt"), report.ToString());
        _ignoreMouseHover = false;
        NewDocument(force: true);
    }

    #endregion
}
