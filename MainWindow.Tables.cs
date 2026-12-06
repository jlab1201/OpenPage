using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using OpenPage.Controls;
using OpenPage.Dialogs;
using OpenPage.Document;

using OpenPage.Services;

namespace OpenPage;

/*
 * Word-style table tools (Phase 5). Model, commands and rendering: Document/TableOps.cs, TableStyles.cs,
 * DocxReaderTables.cs, DocxWriterTables.cs; dialogs: Dialogs/TableDialogs.cs.
 *  - Contextual tabs "Table Design" / "Table Layout" (tinted, like Header & Footer) are shown while the caret of the
 *    active editor is in a table (UpdateTableTabs, from the selection-changed handlers).
 *  - Vertical cell alignment and row heights: WPF's TableCell has neither, so after layout the cell's top/bottom padding
 *    is set to its base padding plus the free space of its row (center: half on top; bottom: all on top), and a row with
 *    a minimum height gets the missing space as bottom padding. Measured from the live layout (first/last line of each
 *    cell) and applied as a page-layout change (no undo unit, no dirty flag); it is re-run after every repagination and
 *    table command, so it follows typing. Printing copies the padding, so it prints the same.
 *  - Repeat Header Rows is saved (w:tblHeader) and shown on the button; the page view doesn't repeat the row on
 *    following pages (it would need a copy of the row in the layout padding of MainWindow.Pages.cs).
 *  - Column borders can be dragged in the text (SizeWE cursor over a column boundary of a top-level table): a dashed
 *    guide follows the mouse and the new widths are applied as one undo step on release (TableOps.ResizeColumn).
 */
public partial class MainWindow
{
    private string _penVal = "single";
    private int _penSize = 4;
    private Color? _penColor;
    private TabItem _tablePreviousTab;
    private bool _cellLayoutPending;

    private void InitTables()
    {
        TableOps.ContentWidth = () => _page?.ContentWidth ?? 624;
        TableOps.WithoutUndo = (rtb, action) => { if (rtb == Editor) WithPageLayoutChange(action); else action(); };
        TableOps.Changed += rtb =>
        {
            if (rtb == Editor) MarkDirty();
            ScheduleCellLayout();
            UpdateTableTabs();
            UpdateRulers();
        };
        PagesChanged += ScheduleCellLayout;

        foreach (var (name, _) in BordersShadingDialog.Styles) BorderStyleBox.Items.Add(name);
        foreach (var (name, _) in BordersShadingDialog.Widths) BorderWidthBox.Items.Add(name);
        BorderStyleBox.SelectedIndex = 0;
        BorderWidthBox.SelectedIndex = 1;
        BorderStyleBox.SelectionChanged += (_, _) => _penVal = BordersShadingDialog.Styles[Math.Max(0, BorderStyleBox.SelectedIndex)].Val;
        BorderWidthBox.SelectionChanged += (_, _) => _penSize = BordersShadingDialog.Widths[Math.Max(0, BorderWidthBox.SelectedIndex)].Size;

        foreach (var b in TableStyles.Catalog.Take(7)) TableStyleGallery.Children.Add(StyleThumbButton(b.Id, b.Name));
        BuildAlignGrid();

        Editor.PreviewMouseMove += TableResize_MouseMove;
        Editor.PreviewMouseLeftButtonDown += TableResize_MouseDown;
        Editor.PreviewMouseLeftButtonUp += TableResize_MouseUp;
        Editor.LostMouseCapture += (_, _) => EndColumnDrag(apply: false);
        InitTableMove(); // move handle, paragraph after tables (MainWindow.TableMove.cs)
    }

    /// <summary>A new document is shown (SetDocument hook): its own table styles are used for display.</summary>
    private void OnTablesDocumentReplaced()
    {
        TableStyles.SetPackage(_sourcePackage);
        _docHasTables = null; // MainWindow.TableMove.cs
        HideTableHandle();
        UpdateTableTabs();
    }

    private RichTextBox TableEditor => ActiveEditor;

    #region Contextual tabs

    /// <summary>Shows/hides the table tabs and refreshes their state (selection-changed hook).</summary>
    private void UpdateTableTabs()
    {
        if (TableDesignTab == null) return;
        var rtb = TableEditor;
        var table = rtb?.Document != null && !rtb.IsReadOnly ? TableOps.CurrentTable(rtb) : null;
        var show = table != null;
        var visible = TableDesignTab.Visibility == Visibility.Visible;
        if (show != visible)
        {
            if (show)
            {
                TableDesignTab.Visibility = TableLayoutTab.Visibility = Visibility.Visible;
            }
            else
            {
                if (Ribbon.SelectedItem == TableDesignTab || Ribbon.SelectedItem == TableLayoutTab)
                    Ribbon.SelectedItem = _tablePreviousTab != null && _tablePreviousTab.Visibility == Visibility.Visible ? _tablePreviousTab : Ribbon.Items[0];
                TableDesignTab.Visibility = TableLayoutTab.Visibility = Visibility.Collapsed;
            }
        }
        if (Ribbon.SelectedItem is TabItem sel && sel != TableDesignTab && sel != TableLayoutTab) _tablePreviousTab = sel;
        if (!show) return;

        var props = TableOps.GetProps(table) ?? TableProps.NewTable(null);
        var look = props.Look;
        HeaderRowCheck.IsChecked = look.FirstRow;
        TotalRowCheck.IsChecked = look.LastRow;
        BandedRowsCheck.IsChecked = look.BandedRows;
        FirstColumnCheck.IsChecked = look.FirstColumn;
        LastColumnCheck.IsChecked = look.LastColumn;
        BandedColumnsCheck.IsChecked = look.BandedColumns;
        foreach (Button b in TableStyleGallery.Children)
            b.BorderBrush = (b.Tag as string) == props.StyleId ? (Brush)FindResource("AccentBrush") : Brushes.Transparent;
        ViewGridlinesButton.IsChecked = TableStyles.ShowGridlines;
        RepeatHeaderButton.IsChecked = TableOps.IsHeaderRow(rtb);
        MergeCellsButton.IsEnabled = TableOps.CanMerge(rtb);

        if (!CellHeightBox.IsKeyboardFocusWithin && !CellWidthBox.IsKeyboardFocusWithin)
        {
            var map = new TableMap(table);
            if (TableOps.SelectedRect(rtb, map) is var (r0, c0, _, c1))
            {
                var rp = TableOps.RowOf(map.Rows[r0]);
                CellHeightBox.Text = rp.Height > 0 ? TableUnits.Format(rp.Height) : "";
                var w = TableOps.Widths(table, map.ColCount, _page.ContentWidth);
                CellWidthBox.Text = TableUnits.Format(w.Skip(c0).Take(c1 - c0 + 1).Sum());
            }
        }
    }

    /// <summary>--tab "Table Design" / "Table Layout" (screenshots): puts the caret in the first table first.</summary>
    private bool SelectTableTab(string name)
    {
        if (!string.Equals(name, "Table Design", StringComparison.OrdinalIgnoreCase) && !string.Equals(name, "Table Layout", StringComparison.OrdinalIgnoreCase))
            return false;
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
        {
            var table = TableStyles.AllTables(Editor.Document.Blocks).FirstOrDefault();
            if (table == null) return;
            var cell = table.RowGroups.SelectMany(g => g.Rows).SelectMany(r => r.Cells).Skip(1).FirstOrDefault()
                       ?? table.RowGroups[0].Rows[0].Cells[0];
            Editor.Focus();
            var p = cell.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
            Editor.Selection.Select(p, p);
            UpdateTableTabs();
            Ribbon.SelectedItem = name.EndsWith("Design", StringComparison.OrdinalIgnoreCase) ? TableDesignTab : TableLayoutTab;
        });
        return true;
    }

    #endregion

    #region Table Design

    private Button StyleThumbButton(string id, string name)
    {
        var b = new Button
        {
            Tag = id,
            ToolTip = name,
            Width = 60,
            Height = 56,
            Margin = new Thickness(1),
            Padding = new Thickness(2),
            Background = Brushes.White,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(2),
            Focusable = false,
            Cursor = Cursors.Hand,
            Content = StylePreview(id, 50, 40),
        };
        b.Click += (_, _) => ApplyTableStyle(id);
        return b;
    }

    /// <summary>A small picture of a 5×5 table in a style (drawn from the same resolution as the editor).</summary>
    public static FrameworkElement StylePreview(string styleId, double width, double height, TableLook look = null)
    {
        const int rows = 5, cols = 5;
        var t = new Table();
        TableOps.SetProps(t, TableProps.NewTable(styleId) with { Look = look ?? TableLook.Default });
        var g = new TableRowGroup();
        for (int r = 0; r < rows; r++)
        {
            var row = new TableRow();
            for (int c = 0; c < cols; c++) row.Cells.Add(new TableCell(new Paragraph()));
            g.Rows.Add(row);
        }
        t.RowGroups.Add(g);
        var map = new TableMap(t);
        var def = TableStyles.Resolve(styleId);
        var canvas = new Canvas { Width = width, Height = height, Background = Brushes.White, SnapsToDevicePixels = true };
        double cw = width / cols, rh = height / rows;
        foreach (var cell in map.Cells)
        {
            var p = map.Pos[cell];
            var look2 = TableStyles.ResolveCell(TableOps.GetProps(t), def, map, cell);
            double x = p.Col * cw, y = p.Row * rh;
            if (look2.Fill is Color f) { var rect = new Rectangle { Width = cw, Height = rh, Fill = new SolidColorBrush(f) }; Canvas.SetLeft(rect, x); Canvas.SetTop(rect, y); canvas.Children.Add(rect); }
            var text = new Rectangle { Width = cw * 0.55, Height = look2.Text.Bold ? 2 : 1, Fill = new SolidColorBrush(look2.Text.Color ?? Color.FromRgb(0x60, 0x60, 0x60)) };
            Canvas.SetLeft(text, x + cw * 0.2); Canvas.SetTop(text, y + rh / 2 - 0.5); canvas.Children.Add(text);
            void Line(BorderSpec b, double x1, double y1, double x2, double y2)
            {
                if (b == null || b.IsNone) return;
                canvas.Children.Add(new Line { X1 = x1, Y1 = y1, X2 = x2, Y2 = y2, Stroke = new SolidColorBrush(b.Color ?? Colors.Black), StrokeThickness = b.Size >= 12 ? 1.5 : 0.8 });
            }
            Line(look2.Top, x, y, x + cw, y);
            Line(look2.Left, x, y, x, y + rh);
            if (p.LastRow == rows - 1) Line(look2.Bottom, x, y + rh, x + cw, y + rh);
            if (p.LastCol == cols - 1) Line(look2.Right, x + cw, y, x + cw, y + rh);
        }
        return canvas;
    }

    private void ApplyTableStyle(string id)
    {
        TableOps.SetTableProps(TableEditor, p => p with { StyleId = id });
        TableEditor.Focus();
    }

    private void TableStyleMore_Click(object sender, RoutedEventArgs e)
    {
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock { Text = "Table Styles", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) });
        var wrap = new WrapPanel { Width = 6 * 64 };
        Popup popup = null;
        foreach (var b in TableStyles.Catalog)
        {
            var btn = StyleThumbButton(b.Id, b.Name);
            btn.Click += (_, _) => popup.IsOpen = false;
            wrap.Children.Add(btn);
        }
        panel.Children.Add(wrap);
        var clear = new Button { Content = "Clear (no table style)", HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(6, 3, 6, 3), Margin = new Thickness(0, 6, 0, 0), Focusable = false };
        clear.Click += (_, _) => { popup.IsOpen = false; ApplyTableStyle(null); };
        panel.Children.Add(clear);
        popup = new Popup
        {
            PlacementTarget = TableStyleGallery, Placement = PlacementMode.Bottom, StaysOpen = false, AllowsTransparency = true,
            Child = new Border { Background = Brushes.White, BorderBrush = Brushes.Silver, BorderThickness = new Thickness(1), Padding = new Thickness(8), Child = panel }.Paper(), // table previews: paper-like in both themes
        };
        popup.IsOpen = true;
    }

    private void TableStyleOption_Click(object sender, RoutedEventArgs e)
    {
        var look = new TableLook(HeaderRowCheck.IsChecked == true, TotalRowCheck.IsChecked == true, FirstColumnCheck.IsChecked == true,
                                 LastColumnCheck.IsChecked == true, BandedRowsCheck.IsChecked == true, BandedColumnsCheck.IsChecked == true);
        TableOps.SetTableProps(TableEditor, p => p with { Look = look });
        TableEditor.Focus();
    }

    private void TableShading_Click(object sender, RoutedEventArgs e) =>
        ColorPalette.Show(TableShadingButton, ColorPalette.FontColors, "No Color", c =>
        {
            TableOps.SetShading(TableEditor, c);
            if (c is Color color) TableShadingSwatch.Fill = new SolidColorBrush(color);
            TableEditor.Focus();
        });

    private void PenColor_Click(object sender, RoutedEventArgs e) =>
        ColorPalette.Show(PenColorButton, ColorPalette.FontColors, "Automatic", c =>
        {
            _penColor = c;
            PenColorSwatch.Fill = new SolidColorBrush(c ?? Colors.Black);
        });

    private BorderSpec Pen => new(_penVal, _penSize, _penColor);

    private void ApplyBorders(TableOps.BorderTarget target)
    {
        TableOps.ApplyBorders(TableEditor, target, Pen);
        TableEditor.Focus();
    }

    private IEnumerable<(string, Action)> BorderMenuItems() => new (string, Action)[]
    {
        ("Bottom Border", () => ApplyBorders(TableOps.BorderTarget.Bottom)),
        ("Top Border", () => ApplyBorders(TableOps.BorderTarget.Top)),
        ("Left Border", () => ApplyBorders(TableOps.BorderTarget.Left)),
        ("Right Border", () => ApplyBorders(TableOps.BorderTarget.Right)),
        (null, null),
        ("No Border", () => ApplyBorders(TableOps.BorderTarget.None)),
        ("All Borders", () => ApplyBorders(TableOps.BorderTarget.All)),
        ("Outside Borders", () => ApplyBorders(TableOps.BorderTarget.Outside)),
        ("Inside Borders", () => ApplyBorders(TableOps.BorderTarget.Inside)),
        (null, null),
        ("Inside Horizontal Border", () => ApplyBorders(TableOps.BorderTarget.InsideH)),
        ("Inside Vertical Border", () => ApplyBorders(TableOps.BorderTarget.InsideV)),
        (null, null),
        (TableStyles.ShowGridlines ? "Hide Gridlines" : "View Gridlines", () => SetGridlines(!TableStyles.ShowGridlines)),
        ("Borders and Shading...", ShowBordersShadingDialog),
    };

    private void TableBorders_Click(object sender, RoutedEventArgs e) => ShowMenu(TableBordersButton, BorderMenuItems().ToArray());

    private void BordersShadingDialog_Click(object sender, RoutedEventArgs e) => ShowBordersShadingDialog();

    private void ShowBordersShadingDialog()
    {
        var rtb = TableEditor;
        var table = TableOps.CurrentTable(rtb);
        if (table == null) return;
        var cells = TableOps.SelectedCells(rtb);
        var map = new TableMap(table);
        var whole = cells.Count == map.Pos.Count;
        var dlg = new BordersShadingDialog(Pen, cells.Select(c => TableOps.CellOf(c).Fill).FirstOrDefault(), whole) { Owner = this };
        if (dlg.ShowDialog() != true) return;
        var line = dlg.Line;
        _penVal = line.Val; _penSize = line.Size; _penColor = line.Color;
        BorderStyleBox.SelectedIndex = Math.Max(0, Array.FindIndex(BordersShadingDialog.Styles, s => s.Val == line.Val));
        BorderWidthBox.SelectedIndex = Math.Max(0, Array.FindIndex(BordersShadingDialog.Widths, s => s.Size == line.Size));
        PenColorSwatch.Fill = new SolidColorBrush(line.Color ?? Colors.Black);
        if (dlg.ApplyToTable) TableOps.Select(rtb, TableOps.SelectWhat.Table);
        if (dlg.Target is TableOps.BorderTarget target) TableOps.ApplyBorders(rtb, target, line);
        if (dlg.FillChanged) TableOps.SetShading(rtb, dlg.Fill);
        rtb.Focus();
    }

    #endregion

    #region Table Layout

    private void TableSelect_Click(object sender, RoutedEventArgs e) => ShowMenu(TableSelectButton,
        ("Select Cell", () => TableOps.Select(TableEditor, TableOps.SelectWhat.Cell)),
        ("Select Column", () => TableOps.Select(TableEditor, TableOps.SelectWhat.Column)),
        ("Select Row", () => TableOps.Select(TableEditor, TableOps.SelectWhat.Row)),
        ("Select Table", () => TableOps.Select(TableEditor, TableOps.SelectWhat.Table)));

    private void ViewGridlines_Click(object sender, RoutedEventArgs e) => SetGridlines(ViewGridlinesButton.IsChecked == true);

    private void SetGridlines(bool on)
    {
        TableStyles.ShowGridlines = on;
        ViewGridlinesButton.IsChecked = on;
        WithPageLayoutChange(() => TableStyles.RenderAll(Editor.Document)); // display only: no undo step, not dirty
        if (_hfBox != null) TableStyles.RenderAll(_hfBox.Document);
    }

    private void TableDelete_Click(object sender, RoutedEventArgs e) => ShowMenu(TableDeleteButton,
        ("Delete Cells...", ShowDeleteCellsDialog),
        ("Delete Columns", () => TableOps.DeleteColumns(TableEditor)),
        ("Delete Rows", () => TableOps.DeleteRows(TableEditor)),
        ("Delete Table", () => TableOps.DeleteTable(TableEditor)));

    private void ShowDeleteCellsDialog()
    {
        var dlg = new DeleteCellsDialog { Owner = this };
        if (dlg.ShowDialog() == true && !TableOps.DeleteCells(TableEditor, dlg.Mode))
            Flash("Cells can't be shifted up where cells are merged.");
        TableEditor.Focus();
    }

    private void MergeCells_Click(object sender, RoutedEventArgs e)
    {
        if (!TableOps.MergeCells(TableEditor)) Flash("Select two or more cells to merge.");
        TableEditor.Focus();
    }

    private void SplitCells_Click(object sender, RoutedEventArgs e) => ShowSplitCellsDialog();

    private void ShowSplitCellsDialog()
    {
        var dlg = new SplitCellsDialog { Owner = this };
        if (dlg.ShowDialog() == true) TableOps.SplitCell(TableEditor, dlg.Rows, dlg.Columns);
        TableEditor.Focus();
    }

    private void SplitTable_Click(object sender, RoutedEventArgs e)
    {
        if (!TableOps.SplitTable(TableEditor)) Flash("Put the cursor in the row that should start the new table (not the first row).");
        TableEditor.Focus();
    }

    private void AutoFit_Click(object sender, RoutedEventArgs e) => ShowMenu(AutoFitButton,
        ("AutoFit Contents", () => TableOps.AutoFit(TableEditor, TableOps.AutoFitMode.Contents)),
        ("AutoFit Window", () => TableOps.AutoFit(TableEditor, TableOps.AutoFitMode.Window)),
        ("Fixed Column Width", () => TableOps.AutoFit(TableEditor, TableOps.AutoFitMode.Fixed)));

    private void CellSizeBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { ApplyCellSizeBox((TextBox)sender); TableEditor.Focus(); e.Handled = true; }
        else if (e.Key == Key.Escape) { UpdateTableTabs(); TableEditor.Focus(); e.Handled = true; }
    }

    private void CellSizeBox_LostFocus(object sender, KeyboardFocusChangedEventArgs e) => ApplyCellSizeBox((TextBox)sender);

    private void ApplyCellSizeBox(TextBox box)
    {
        if (TableOps.CurrentTable(TableEditor) == null) return;
        var value = TableUnits.Parse(box.Text);
        if (box == CellHeightBox)
        {
            var current = TableOps.CurrentCell(TableEditor)?.Parent is TableRow row ? TableOps.RowOf(row).Height : 0;
            var px = value ?? 0;
            if (Math.Abs(px - current) > 0.5) TableOps.SetRowHeight(TableEditor, px);
        }
        else if (value is double w && w >= 8)
        {
            var t = TableOps.CurrentTable(TableEditor);
            var map = new TableMap(t);
            if (TableOps.SelectedRect(TableEditor, map) is var (_, c0, _, c1))
            {
                var cur = TableOps.Widths(t, map.ColCount, _page.ContentWidth).Skip(c0).Take(c1 - c0 + 1).Sum();
                if (Math.Abs(cur - w) > 0.5) TableOps.SetColumnWidth(TableEditor, w / (c1 - c0 + 1));
            }
        }
        UpdateTableTabs();
    }

    private void DistributeRows_Click(object sender, RoutedEventArgs e) { TableOps.DistributeRows(TableEditor, MeasureRow); TableEditor.Focus(); }

    private void DistributeColumns_Click(object sender, RoutedEventArgs e) { TableOps.DistributeColumns(TableEditor); TableEditor.Focus(); }

    private static readonly (string Tag, TextAlignment H, string V, string Tip)[] AlignCells =
    {
        ("tl", TextAlignment.Left, "top", "Align Top Left"), ("tc", TextAlignment.Center, "top", "Align Top Center"), ("tr", TextAlignment.Right, "top", "Align Top Right"),
        ("cl", TextAlignment.Left, "center", "Align Center Left"), ("cc", TextAlignment.Center, "center", "Align Center"), ("cr", TextAlignment.Right, "center", "Align Center Right"),
        ("bl", TextAlignment.Left, "bottom", "Align Bottom Left"), ("bc", TextAlignment.Center, "bottom", "Align Bottom Center"), ("br", TextAlignment.Right, "bottom", "Align Bottom Right"),
    };

    private void BuildAlignGrid()
    {
        foreach (var a in AlignCells)
        {
            // Three short lines placed like the text would be in the cell.
            double y0 = a.V switch { "top" => 2, "center" => 5, _ => 8 };
            var data = string.Join(" ", Enumerable.Range(0, 3).Select(i =>
            {
                var len = i == 1 ? 6 : 9;
                double x = a.H switch { TextAlignment.Left => 2, TextAlignment.Center => 8 - len / 2.0, _ => 14 - len };
                return FormattableString.Invariant($"M{x},{y0 + i * 3} H{x + len}");
            }));
            var b = new Button
            {
                Style = (Style)FindResource("RibbonSmall"),
                ToolTip = a.Tip,
                Width = 24,
                Height = 22,
                Content = new Path { Data = Geometry.Parse("M0.5,0.5 H15.5 V15.5 H0.5 Z " + data), StrokeThickness = 1, Width = 16, Height = 16 }.Bind(Shape.StrokeProperty, "IconBrush"),
            };
            var align = a;
            b.Click += (_, _) => { TableOps.SetAlignment(TableEditor, align.H, align.V); TableEditor.Focus(); UpdateToolbar(); };
            CellAlignGrid.Children.Add(b);
        }
    }

    private void CellMargins_Click(object sender, RoutedEventArgs e)
    {
        var t = TableOps.CurrentTable(TableEditor);
        if (t == null) return;
        var props = TableOps.GetProps(t) ?? TableProps.NewTable(null);
        var current = props.CellMargins ?? TableStyles.Resolve(props.StyleId)?.CellMargins ?? new Thickness(Units.TwipsToPx(108), 0, Units.TwipsToPx(108), 0);
        var dlg = new CellMarginsDialog(current) { Owner = this };
        if (dlg.ShowDialog() == true) TableOps.SetTableProps(TableEditor, p => p with { CellMargins = dlg.Margins });
        TableEditor.Focus();
    }

    private void TableSort_Click(object sender, RoutedEventArgs e)
    {
        var t = TableOps.CurrentTable(TableEditor);
        if (t == null) return;
        var map = new TableMap(t);
        var props = TableOps.GetProps(t);
        var header = TableOps.RowOf(map.Rows[0]).Header || props?.Look.FirstRow == true;
        var names = Enumerable.Range(0, map.ColCount).Select(c =>
        {
            var text = map.At(0, c) is TableCell cell ? new TextRange(cell.ContentStart, cell.ContentEnd).Text.Trim() : "";
            return header && text.Length > 0 && text.Length < 40 ? text : $"Column {c + 1}";
        }).ToList();
        var dlg = new SortDialog(names, header) { Owner = this };
        var cur = TableOps.CurrentCell(TableEditor);
        if (dlg.ShowDialog() == true && !TableOps.Sort(TableEditor, dlg.Column, dlg.SortType, dlg.Descending, dlg.HasHeader))
            Flash("Tables with vertically merged cells can't be sorted.");
        TableEditor.Focus();
    }

    private void RepeatHeaderRows_Click(object sender, RoutedEventArgs e)
    {
        TableOps.ToggleHeaderRows(TableEditor);
        RepeatHeaderButton.IsChecked = TableOps.IsHeaderRow(TableEditor);
        TableEditor.Focus();
    }

    private void ConvertToText_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new ConvertToTextDialog { Owner = this };
        if (dlg.ShowDialog() == true) TableOps.ConvertToText(TableEditor, dlg.Separator);
        TableEditor.Focus();
    }

    private void ShowConvertTextToTableDialog()
    {
        var rtb = TableEditor;
        var paras = DocHelpers.ParagraphsIn(rtb.Selection);
        var guess = paras.Select(p => new TextRange(p.ContentStart, p.ContentEnd).Text.Split('\t').Length).DefaultIfEmpty(1).Max();
        var dlg = new ConvertTextToTableDialog(guess) { Owner = this };
        if (dlg.ShowDialog() == true) TableOps.ConvertTextToTable(rtb, dlg.Separator, dlg.Columns);
        rtb.Focus();
    }

    private void TableProperties_Click(object sender, RoutedEventArgs e) => ShowTablePropertiesDialog();

    private void ShowTablePropertiesDialog()
    {
        var rtb = TableEditor;
        var t = TableOps.CurrentTable(rtb);
        var cell = TableOps.CurrentCell(rtb);
        if (t == null || cell == null) return;
        TableOps.Ensure(rtb, t);
        var map = new TableMap(t);
        var pos = map.Pos[cell];
        var widths = TableOps.Widths(t, map.ColCount, _page.ContentWidth);
        var dlg = new TablePropertiesDialog(TableOps.GetProps(t), TableOps.RowOf((TableRow)cell.Parent), widths.Skip(pos.Col).Take(pos.ColSpan).Sum(),
                                            TableOps.CellOf(cell).VAlign, widths.Sum()) { Owner = this };
        if (dlg.ShowDialog() != true) { rtb.Focus(); return; }
        TableOps.Run(rtb, (table, m) =>
        {
            var props = dlg.Table;
            // A preferred table width scales the columns, like Word.
            if (props.WidthType is "dxa" or "pct")
            {
                var target = props.WidthType == "dxa" ? props.WidthValue : _page.ContentWidth * props.WidthValue / 5000;
                var w = TableOps.Widths(table, m.ColCount, _page.ContentWidth);
                if (target > 8 && Math.Abs(w.Sum() - target) > 0.5) TableOps.SetGrid(table, w.Select(x => x * target / w.Sum()));
            }
            TableOps.SetProps(table, props);
            if (TableOps.SelectedRect(rtb, m) is var (r0, c0, r1, c1))
            {
                for (int r = r0; r <= r1; r++)
                    TableOps.SetRowProps(m.Rows[r], dlg.RowResult with { });
                foreach (var c in m.CellsIn(r0, c0, r1, c1)) TableOps.SetCellProps(c, TableOps.CellOf(c) with { VAlign = dlg.VAlign });
                if (dlg.ColumnWidth is double cw && cw >= 8)
                {
                    var w = TableOps.Widths(table, m.ColCount, _page.ContentWidth);
                    var cur = w.Skip(pos.Col).Take(pos.ColSpan).Sum();
                    if (Math.Abs(cur - cw) > 0.5)
                    {
                        for (int c = pos.Col; c < pos.Col + pos.ColSpan; c++) w[c] = cw / pos.ColSpan;
                        TableOps.SetGrid(table, w);
                    }
                }
            }
            return true;
        });
        rtb.Focus();
    }

    #endregion

    #region Context menu

    /// <summary>Right-click menu entries for tables (MainWindow.Editing.cs hook).</summary>
    private void AddTableMenuItems(ContextMenu menu)
    {
        MenuItem Item(string header, Action action, bool enabled = true)
        {
            var mi = new MenuItem { Header = header, IsEnabled = enabled };
            mi.Click += (_, _) => { action(); UpdateToolbar(); };
            return mi;
        }
        if (Formatting.CurrentCell(Editor) == null)
        {
            if (!Editor.Selection.IsEmpty && DocHelpers.ParagraphsIn(Editor.Selection).Count > 0)
            {
                menu.Items.Add(Item("Convert Text to Table...", ShowConvertTextToTableDialog));
                menu.Items.Add(new Separator());
            }
            return;
        }
        var insert = new MenuItem { Header = "Insert" };
        insert.Items.Add(Item("Insert Columns to the Left", () => Formatting.InsertColumn(Editor, right: false)));
        insert.Items.Add(Item("Insert Columns to the Right", () => Formatting.InsertColumn(Editor, right: true)));
        insert.Items.Add(Item("Insert Rows Above", () => Formatting.InsertRow(Editor, below: false)));
        insert.Items.Add(Item("Insert Rows Below", () => Formatting.InsertRow(Editor, below: true)));
        menu.Items.Add(insert);
        var delete = new MenuItem { Header = "Delete" };
        delete.Items.Add(Item("Delete Cells...", ShowDeleteCellsDialog));
        delete.Items.Add(Item("Delete Rows", () => Formatting.DeleteRow(Editor)));
        delete.Items.Add(Item("Delete Columns", () => Formatting.DeleteColumn(Editor)));
        delete.Items.Add(Item("Delete Table", () => Formatting.DeleteTable(Editor)));
        menu.Items.Add(delete);
        if (TableOps.CanMerge(Editor)) menu.Items.Add(Item("Merge Cells", () => TableOps.MergeCells(Editor)));
        menu.Items.Add(Item("Split Cells...", ShowSplitCellsDialog));
        var borders = new MenuItem { Header = "Borders" };
        foreach (var (header, action) in BorderMenuItems())
        {
            if (header == null) borders.Items.Add(new Separator());
            else borders.Items.Add(Item(header, action));
        }
        menu.Items.Add(borders);
        menu.Items.Add(Item("Table Properties...", ShowTablePropertiesDialog));
        menu.Items.Add(new Separator());
    }

    #endregion

    #region Vertical alignment and row height (layout pass)

    private void ScheduleCellLayout()
    {
        if (_cellLayoutPending) return;
        _cellLayoutPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            _cellLayoutPending = false;
            ApplyCellLayout();
        });
    }

    /// <summary>Height a cell's content takes (first line top to last line bottom plus the outer paragraph spacing), px.</summary>
    private static double? NaturalHeight(TableCell cell)
    {
        var start = cell.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
        var end = cell.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
        var a = start.GetCharacterRect(LogicalDirection.Forward);
        var b = end.GetCharacterRect(LogicalDirection.Backward);
        if (a.IsEmpty || b.IsEmpty || double.IsInfinity(a.Top) || double.IsInfinity(b.Bottom)) return null;
        var first = cell.Blocks.FirstBlock;
        var last = cell.Blocks.LastBlock;
        static double M(double v) => double.IsNaN(v) ? 0 : v;
        return Math.Max(0, b.Bottom - a.Top) + M(first?.Margin.Top ?? 0) + M(last?.Margin.Bottom ?? 0);
    }

    /// <summary>Height a row needs for its content (without alignment space), px; 0 when unknown.</summary>
    private double MeasureRow(TableRow row)
    {
        var t = TableOps.TableOf(row.Cells.FirstOrDefault());
        if (t == null) return 0;
        UpdateLayout();
        var props = TableOps.GetProps(t);
        var def = TableStyles.Resolve(props?.StyleId);
        double h = 0;
        foreach (var cell in row.Cells.Where(c => c.RowSpan == 1))
        {
            if (NaturalHeight(cell) is not double n) continue;
            var bp = TableStyles.BasePadding(cell, props, def);
            h = Math.Max(h, n + bp.Top + bp.Bottom + cell.BorderThickness.Top + cell.BorderThickness.Bottom);
        }
        return h;
    }

    /// <summary>Applies vertical alignment and minimum row heights as cell padding (display only).</summary>
    private void ApplyCellLayout()
    {
        if (Editor.Document == null || !IsLoaded) return;
        var changes = new List<(TableCell Cell, Thickness Pad)>();
        foreach (var t in TableStyles.AllTables(Editor.Document.Blocks))
        {
            var props = TableOps.GetProps(t);
            if (props == null) continue;
            var map = new TableMap(t);
            var def = TableStyles.Resolve(props.StyleId);
            bool any = map.Rows.Any(r => TableOps.RowOf(r).Height > 0) || map.Cells.Any(c => TableOps.CellOf(c).VAlign != null);
            foreach (var row in map.Rows)
            {
                var cells = row.Cells.ToList();
                var bases = cells.ToDictionary(c => c, c => TableStyles.BasePadding(c, props, def));
                var need = any || cells.Any(c => Math.Abs(c.Padding.Top - bases[c].Top) > 0.5 || Math.Abs(c.Padding.Bottom - bases[c].Bottom) > 0.5);
                if (!need) continue;
                var totals = new Dictionary<TableCell, double>();
                foreach (var c in cells.Where(c => c.RowSpan == 1))
                    if (NaturalHeight(c) is double n) totals[c] = n + bases[c].Top + bases[c].Bottom + c.BorderThickness.Top + c.BorderThickness.Bottom;
                if (totals.Count == 0) continue;
                var target = Math.Max(totals.Values.Max(), TableOps.RowOf(row).Height);
                foreach (var c in cells)
                {
                    var bp = bases[c];
                    Thickness pad = bp;
                    if (totals.TryGetValue(c, out var total))
                    {
                        var free = Math.Max(0, target - total);
                        var top = TableOps.CellOf(c).VAlign switch { "center" => free / 2, "bottom" => free, _ => 0 };
                        pad = new Thickness(bp.Left, bp.Top + top, bp.Right, bp.Bottom + free - top);
                    }
                    if (Math.Abs(c.Padding.Top - pad.Top) > 0.5 || Math.Abs(c.Padding.Bottom - pad.Bottom) > 0.5 || Math.Abs(c.Padding.Left - pad.Left) > 0.01)
                        changes.Add((c, pad));
                }
            }
        }
        if (changes.Count == 0) return;
        WithPageLayoutChange(() => { foreach (var (c, pad) in changes) c.Padding = pad; });
        SchedulePagination(fromLayout: true);
    }

    #endregion

    #region Column border dragging

    private TableResizeAdorner _resizeAdorner;
    private (Table Table, int Boundary, double StartX, double Min, double Max, double Top, double Bottom)? _hover, _drag;
    private bool _resizeCursor;

    /// <summary>Left edge and column boundaries (editor x) of a top-level table, or null.</summary>
    private (double Left, double[] Edges, double Top, double Bottom)? TableGeometry(Table t)
    {
        if (t.Parent is not FlowDocument) return null;
        var map = new TableMap(t);
        if (map.RowCount == 0) return null;
        var widths = TableOps.Widths(t, map.ColCount, _page.ContentWidth);
        var left = Editor.Padding.Left + (double.IsNaN(t.Margin.Left) ? 0 : t.Margin.Left);
        var edges = new double[widths.Length + 1];
        edges[0] = left;
        for (int i = 0; i < widths.Length; i++) edges[i + 1] = edges[i] + widths[i];
        var first = map.Rows[0].Cells.FirstOrDefault();
        var last = map.Rows[^1].Cells.LastOrDefault();
        if (first == null || last == null) return null;
        var a = first.ContentStart.GetInsertionPosition(LogicalDirection.Forward).GetCharacterRect(LogicalDirection.Forward);
        var b = last.ContentEnd.GetInsertionPosition(LogicalDirection.Backward).GetCharacterRect(LogicalDirection.Backward);
        if (a.IsEmpty || b.IsEmpty) return null;
        return (left, edges, a.Top - first.Padding.Top - 4, b.Bottom + last.Padding.Bottom + 4);
    }

    private void TableResize_MouseMove(object sender, MouseEventArgs e)
    {
        var pt = e.GetPosition(Editor);
        if (_drag is { } d)
        {
            var x = Math.Clamp(pt.X, d.Min, d.Max);
            _resizeAdorner?.SetLine(x, d.Top, d.Bottom);
            e.Handled = true;
            return;
        }
        _hover = null;
        if (e.LeftButton == MouseButtonState.Released && !Editor.IsReadOnly && _painterFormat == null)
        {
            var pos = Editor.GetPositionFromPoint(pt, true);
            var cell = DocHelpers.FindAncestor<TableCell>(pos?.Paragraph);
            for (var t = cell != null ? TableOps.TableOf(cell) : null; t != null; t = DocHelpers.FindAncestor<Table>(t.Parent))
            {
                if (t.Parent is not FlowDocument) continue;
                if (TableGeometry(t) is not var (_, edges, top, bottom) || pt.Y < top || pt.Y > bottom) break;
                for (int i = 1; i < edges.Length; i++)
                {
                    if (Math.Abs(pt.X - edges[i]) > 3) continue;
                    var min = edges[i - 1] + 12;
                    var max = i < edges.Length - 1 ? edges[i + 1] - 12 : Editor.ActualWidth - 4;
                    _hover = (t, i - 1, edges[i], min, max, top, bottom);
                    break;
                }
                break;
            }
        }
        if (_hover != null && !_resizeCursor) { Editor.Cursor = Cursors.SizeWE; _resizeCursor = true; }
        else if (_hover == null && _resizeCursor) { Editor.ClearValue(CursorProperty); _resizeCursor = false; }
    }

    private void TableResize_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_hover is not { } h || e.ClickCount > 1) return;
        _drag = h;
        var layer = AdornerLayer.GetAdornerLayer(Editor);
        if (layer != null)
        {
            _resizeAdorner = new TableResizeAdorner(Editor);
            layer.Add(_resizeAdorner);
            _resizeAdorner.SetLine(h.StartX, h.Top, h.Bottom);
        }
        Editor.CaptureMouse();
        e.Handled = true;
    }

    private void TableResize_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_drag == null) return;
        EndColumnDrag(apply: true, x: Math.Clamp(e.GetPosition(Editor).X, _drag.Value.Min, _drag.Value.Max));
        e.Handled = true;
    }

    private void EndColumnDrag(bool apply, double x = 0)
    {
        if (_drag is not { } d) return;
        _drag = null;
        if (_resizeAdorner != null)
        {
            AdornerLayer.GetAdornerLayer(Editor)?.Remove(_resizeAdorner);
            _resizeAdorner = null;
        }
        if (Editor.IsMouseCaptured) Editor.ReleaseMouseCapture();
        if (apply && Math.Abs(x - d.StartX) > 0.5) ResizeTableColumn(d.Table, d.Boundary, x - d.StartX);
    }

    /// <summary>Moves the right border of a column by delta px (public for the self-test: what a drag does).</summary>
    public bool ResizeTableColumn(Table t, int column, double delta) => TableOps.ResizeColumn(Editor, t, column, delta);

    #endregion

    #region Self-test

    partial void SelfTestTables(Action<string, Func<bool>> step, string folder)
    {
        void Pump() => Dispatcher.Invoke(DispatcherPriority.ContextIdle, new Action(() => { }));
        void Caret(TableCell c) { Editor.Focus(); var p = c.ContentStart.GetInsertionPosition(LogicalDirection.Forward); Editor.Selection.Select(p, p); }
        void SelectCells(TableCell a, TableCell b) { Editor.Focus(); Editor.Selection.Select(a.ContentStart, b.ContentEnd); }
        Table First() => TableStyles.AllTables(Editor.Document.Blocks).First();
        TableMap Map() => new(First());
        Color? Fill(TableCell c) => (c.Background as SolidColorBrush)?.Color;
        bool Bold(TableCell c) => DocHelpers.AllParagraphs(c.Blocks).First().FontWeight.ToOpenTypeWeight() >= 600;
        static string Xml(string path)
        {
            using var pkg = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(path, false);
            return pkg.MainDocumentPart.Document.Body.OuterXml + "\n<!--styles-->\n" + pkg.MainDocumentPart.StyleDefinitionsPart?.Styles?.OuterXml;
        }
        void Save(string name) => FileFormats.Save(Editor.Document, _page, System.IO.Path.Combine(folder, name), _sourcePackage, _sections, _review);
        string CellText(TableCell c) => new TextRange(c.ContentStart, c.ContentEnd).Text.Trim();

        NewDocument(force: true);
        Editor.Focus();
        Editor.Selection.Text = "Before the table";
        Editor.CaretPosition = Editor.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
        Formatting.InsertTable(Editor, 4, 3, _page.ContentWidth);
        Pump();

        step("tables: contextual tabs appear in a table and hide outside", () =>
        {
            UpdateTableTabs();
            var shown = TableDesignTab.Visibility == Visibility.Visible && TableLayoutTab.Visibility == Visibility.Visible;
            Ribbon.SelectedItem = TableLayoutTab;
            var start = Editor.Document.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
            Editor.Selection.Select(start, start);
            UpdateTableTabs();
            var hidden = TableDesignTab.Visibility == Visibility.Collapsed && Ribbon.SelectedItem != TableLayoutTab;
            Caret(Map().At(0, 0));
            UpdateTableTabs();
            return shown && hidden && TableDesignTab.Visibility == Visibility.Visible;
        });

        var m0 = Map();
        string[,] text = { { "Name", "Qty", "Note" }, { "pears", "30", "a" }, { "apples", "5", "b" }, { "figs", "120", "c" } };
        for (int r = 0; r < 4; r++)
            for (int c = 0; c < 3; c++)
                ((Paragraph)m0.At(r, c).Blocks.FirstBlock).Inlines.Add(new Run(text[r, c]));

        step("tables: apply Grid Table 4 Accent 1 (header shading, white bold text, banding) and undo it", () =>
        {
            Caret(Map().At(1, 1));
            ApplyTableStyle("GridTable4-Accent1");
            var m = Map();
            var ok = Fill(m.At(0, 0)) == Color.FromRgb(0x44, 0x72, 0xC4) && Bold(m.At(0, 1))
                     && (DocHelpers.AllParagraphs(m.At(0, 1).Blocks).First().Foreground as SolidColorBrush)?.Color == Colors.White
                     && Fill(m.At(1, 1)) == Color.FromRgb(0xD9, 0xE2, 0xF3) && Fill(m.At(2, 1)) == null && Bold(m.At(1, 0)) && !Bold(m.At(1, 1));
            Editor.Undo();
            m = Map();
            var undone = TableOps.GetProps(m.Table).StyleId == "TableGrid" && Fill(m.At(0, 0)) == null && !Bold(m.At(0, 1));
            Editor.Redo();
            return ok && undone && TableOps.GetProps(First()).StyleId == "GridTable4-Accent1" && Fill(Map().At(0, 0)) != null;
        });

        step("tables: style options (header row off, total row on)", () =>
        {
            Caret(Map().At(1, 1));
            UpdateTableTabs();
            HeaderRowCheck.IsChecked = false;
            TotalRowCheck.IsChecked = true;
            TableStyleOption_Click(null, null);
            var m = Map();
            var look = TableOps.GetProps(m.Table).Look;
            var ok = !look.FirstRow && look.LastRow && Fill(m.At(0, 1)) != Color.FromRgb(0x44, 0x72, 0xC4) && !Bold(m.At(0, 1)) && Bold(m.At(3, 1))
                     && m.At(3, 1).BorderThickness.Top >= 2; // double line above the total row
            HeaderRowCheck.IsChecked = true;
            TotalRowCheck.IsChecked = false;
            TableStyleOption_Click(null, null);
            return ok && Bold(Map().At(0, 1)) && !Bold(Map().At(3, 1));
        });

        step("tables: borders (all borders, red double) and shading", () =>
        {
            var m = Map();
            Caret(m.At(2, 2));
            _penVal = "double"; _penSize = 6; _penColor = Colors.Red;
            ApplyBorders(TableOps.BorderTarget.All);
            TableOps.SetShading(Editor, Colors.Yellow);
            m = Map();
            var cp = TableOps.CellOf(m.At(2, 2));
            var shared = TableOps.CellOf(m.At(1, 2)).Borders.Bottom; // the cell above gets the shared edge too
            _penVal = "single"; _penSize = 4; _penColor = null;
            return cp.Borders.Top?.Val == "double" && cp.Borders.Left?.Color == Colors.Red && shared?.Val == "double"
                   && cp.Fill == Colors.Yellow && Fill(m.At(2, 2)) == Colors.Yellow && (m.At(2, 2).BorderBrush as SolidColorBrush)?.Color == Colors.Red;
        });

        step("tables: merge cells (2x2) and split them again", () =>
        {
            var m = Map();
            SelectCells(m.At(1, 0), m.At(2, 1));
            if (!TableOps.MergeCells(Editor)) return false;
            m = Map();
            var merged = m.At(1, 0) == m.At(2, 1) && m.At(1, 0).ColumnSpan == 2 && m.At(1, 0).RowSpan == 2 && CellText(m.At(1, 0)).Contains("apples");
            Caret(m.At(1, 0));
            TableOps.SplitCell(Editor, 2, 2);
            m = Map();
            var split = m.Cells.Count() == 12 && m.At(1, 0) != m.At(2, 1) && m.ColCount == 3 && m.RowCount == 4;
            Editor.Undo(); // back to merged
            m = Map();
            return merged && split && m.At(1, 0) == m.At(2, 1);
        });

        step("tables: insert/delete rows and columns around merged cells", () =>
        {
            var m = Map();
            Caret(m.At(0, 2));
            TableOps.InsertColumns(Editor, right: true);
            m = Map();
            var cols = m.ColCount == 4 && TableOps.GetGrid(m.Table).Length == 4 && m.Table.Columns.Count == 4;
            TableOps.DeleteColumns(Editor);
            m = Map();
            var back = m.ColCount == 3 && m.Table.Columns.Count == 3;
            Caret(m.At(1, 2));
            TableOps.InsertRows(Editor, below: true); // below row 1: the merged cell (rows 1-2) grows
            m = Map();
            var rows = m.RowCount == 5 && m.At(1, 0).RowSpan == 3;
            TableOps.DeleteRows(Editor);
            m = Map();
            return cols && back && rows && m.RowCount == 4 && m.At(1, 0).RowSpan == 2;
        });

        step("tables: column border drag (public API) is one undo step; distribute columns", () =>
        {
            var t = First();
            var before = TableOps.Widths(t, 3, _page.ContentWidth);
            ResizeTableColumn(t, 0, 40);
            var after = TableOps.Widths(t, 3, _page.ContentWidth);
            var moved = Math.Abs(after[0] - before[0] - 40) < 0.5 && Math.Abs(after[1] - before[1] + 40) < 0.5 && Math.Abs(t.Columns[0].Width.Value - after[0]) < 0.5;
            Editor.Undo();
            var undone = Math.Abs(t.Columns[0].Width.Value - before[0]) < 0.5 && Math.Abs(TableOps.Widths(t, 3, 0)[0] - before[0]) < 0.5;
            Editor.Redo();
            Caret(Map().At(0, 0));
            TableOps.DistributeColumns(Editor);
            var w = TableOps.Widths(t, 3, 0);
            return moved && undone && Math.Abs(w[0] - w[2]) < 0.5 && Math.Abs(w.Sum() - before.Sum()) < 1;
        });

        step("tables: cell alignment (center/center), row height, distribute rows", () =>
        {
            var m = Map();
            Caret(m.At(3, 2));
            TableOps.SetRowHeight(Editor, 60);
            TableOps.SetAlignment(Editor, TextAlignment.Center, "center");
            UpdateLayout();
            ApplyCellLayout();
            UpdateLayout();
            m = Map();
            var c = m.At(3, 2);
            var p = (Paragraph)c.Blocks.FirstBlock;
            var props = TableOps.GetProps(m.Table);
            var basePad = TableStyles.BasePadding(c, props, TableStyles.Resolve(props.StyleId));
            var centered = p.TextAlignment == TextAlignment.Center && TableOps.CellOf(c).VAlign == "center" && c.Padding.Top > basePad.Top + 10
                           && Math.Abs(c.Padding.Top - basePad.Top - (c.Padding.Bottom - basePad.Bottom)) < 1.5;
            Caret(m.At(0, 0));
            TableOps.DistributeRows(Editor, MeasureRow);
            m = Map();
            var heights = m.Rows.Select(r => TableOps.RowOf(r).Height).ToList();
            return centered && heights.All(h => Math.Abs(h - heights[0]) < 0.5 && h >= 59);
        });

        step("tables: repeat header row, sort by number (descending)", () =>
        {
            Editor.CaretPosition = Editor.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
            Formatting.InsertTable(Editor, 4, 2, _page.ContentWidth);
            var t = TableStyles.AllTables(Editor.Document.Blocks).Last();
            var m = new TableMap(t);
            string[] names = { "Item", "pears", "apples", "figs" }, counts = { "Count", "30", "5", "120" };
            for (int r = 0; r < 4; r++)
            {
                ((Paragraph)m.At(r, 0).Blocks.FirstBlock).Inlines.Add(new Run(names[r]));
                ((Paragraph)m.At(r, 1).Blocks.FirstBlock).Inlines.Add(new Run(counts[r]));
            }
            Caret(m.At(0, 0));
            TableOps.ToggleHeaderRows(Editor);
            var header = TableOps.RowOf(m.Rows[0]).Header && TableOps.IsHeaderRow(Editor);
            TableOps.Sort(Editor, 1, TableOps.SortType.Number, descending: true, hasHeader: true);
            m = new TableMap(t);
            return header && CellText(m.At(0, 0)) == "Item" && CellText(m.At(1, 0)) == "figs" && CellText(m.At(2, 0)) == "pears" && CellText(m.At(3, 0)) == "apples";
        });

        step("tables: convert table to text (tabs) and text back to a table", () =>
        {
            var t = TableStyles.AllTables(Editor.Document.Blocks).Last();
            Caret(new TableMap(t).At(0, 0));
            TableOps.ConvertToText(Editor, "\t");
            var gone = TableStyles.AllTables(Editor.Document.Blocks).Count() == 1 && DocHelpers.PlainText(Editor.Document).Contains("figs\t120");
            var paras = DocHelpers.AllParagraphs(Editor.Document.Blocks).Where(p => new TextRange(p.ContentStart, p.ContentEnd).Text.Contains('\t')).ToList();
            Editor.Selection.Select(paras.First().ContentStart, paras.Last().ContentEnd);
            var table = TableOps.ConvertTextToTable(Editor, "\t");
            var m = new TableMap(table);
            return gone && m.RowCount == 4 && m.ColCount == 2 && CellText(m.At(1, 1)) == "120";
        });

        step("tables: new .docx keeps style, look, merges, borders, shading, alignment, height, header row", () =>
        {
            Caret(new TableMap(TableStyles.AllTables(Editor.Document.Blocks).Last()).At(0, 0));
            TableOps.ToggleHeaderRows(Editor);
            Save("tables_new.docx");
            var xml = Xml(System.IO.Path.Combine(folder, "tables_new.docx"));
            var body = xml.Substring(0, xml.IndexOf("<!--styles-->", StringComparison.Ordinal));
            return xml.Contains("w:tblStyle w:val=\"GridTable4-Accent1\"") && xml.Contains("w:styleId=\"GridTable4-Accent1\"")
                   && xml.Contains("<w:gridSpan w:val=\"2\"") && xml.Contains("w:vMerge w:val=\"restart\"") && xml.Contains("<w:vMerge />")
                   && xml.Contains("w:val=\"double\"") && xml.Contains("w:color=\"FF0000\"") && xml.Contains("w:fill=\"FFFF00\"")
                   && xml.Contains("w:vAlign w:val=\"center\"") && xml.Contains("w:hRule=\"atLeast\"") && xml.Contains("<w:tblHeader />")
                   && !body.Contains("w:fill=\"4472C4\"") && !body.Contains("w:fill=\"D9E2F3\"") // style shading isn't direct formatting
                   && !body.Contains("<w:color w:val=\"FFFFFF\""); // nor is the header's white text
        });

        step("tables: new .docx reopens with the same model", () =>
        {
            var back = FileFormats.Load(System.IO.Path.Combine(folder, "tables_new.docx"));
            var t = TableStyles.AllTables(back.Doc.Blocks).First();
            var m = new TableMap(t);
            return TableOps.GetProps(t).StyleId == "GridTable4-Accent1" && m.At(1, 0).RowSpan == 2 && m.At(1, 0).ColumnSpan == 2
                   && TableOps.CellOf(m.At(3, 2)).VAlign == "center" && TableOps.CellOf(m.At(2, 2)).Fill == Colors.Yellow
                   && (m.At(0, 0).Background as SolidColorBrush)?.Color == Color.FromRgb(0x44, 0x72, 0xC4);
        });

        // ---- preserve mode on tests/tables.docx ----
        var path = System.IO.Path.GetFullPath(System.IO.Path.Combine(folder, "..", "tables.docx"));
        if (!System.IO.File.Exists(path)) { step("tables: tests/tables.docx exists", () => false); return; }
        SetDocument(FileFormats.Load(path), path);
        Pump();
        static List<string> Tables(string p)
        {
            using var pkg = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(p, false);
            return pkg.MainDocumentPart.Document.Body.Elements<DocumentFormat.OpenXml.Wordprocessing.Table>().Select(t => Canon(t.OuterXml)).ToList();
        }
        // Canonical XML (attribute order and empty-element spelling don't matter).
        static string Canon(string xml)
        {
            var e = System.Xml.Linq.XElement.Parse(xml);
            foreach (var x in e.DescendantsAndSelf().ToList())
            {
                var attrs = x.Attributes().Where(a => !a.IsNamespaceDeclaration).OrderBy(a => a.Name.ToString()).ToList();
                x.RemoveAttributes();
                foreach (var a in attrs) x.Add(a);
            }
            // Table properties (tblPr, tblGrid, trPr, tcPr) and cell text: run formatting isn't the table's business.
            System.Xml.Linq.XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
            var props = e.Descendants().Where(x => x.Name == w + "tblPr" || x.Name == w + "tblGrid" || x.Name == w + "trPr" || x.Name == w + "tcPr")
                .Select(x => x.ToString(System.Xml.Linq.SaveOptions.DisableFormatting));
            return string.Join("", props) + "|" + string.Join("|", e.Descendants(w + "t").Select(t => t.Value));
        }
        step("tables: tables.docx renders its styles (header fill, banding, merges, vertical alignment)", () =>
        {
            var tables = TableStyles.AllTables(Editor.Document.Blocks).ToList();
            var m1 = new TableMap(tables[0]);
            var m2 = new TableMap(tables[1]);
            UpdateLayout();
            ApplyCellLayout();
            var centered = m2.At(3, 2);
            return tables.Count == 6 && Fill(m1.At(0, 1)) == Color.FromRgb(0x44, 0x72, 0xC4) && Fill(m1.At(1, 1)) == Color.FromRgb(0xD9, 0xE2, 0xF3)
                   && Bold(m1.At(1, 0)) && TableOps.RowOf(m1.Rows[0]).Header
                   && m2.At(0, 0).ColumnSpan == 2 && m2.At(1, 0).RowSpan == 2 && TableOps.CellOf(centered).VAlign == "center" && centered.Padding.Top > 5;
        });
        step("tables: untouched tables.docx saves its tables unchanged", () =>
        {
            Save("tables_untouched.docx");
            return Tables(path).SequenceEqual(Tables(System.IO.Path.Combine(folder, "tables_untouched.docx")));
        });
        step("tables: preserve mode writes only the changed table properties", () =>
        {
            var tables = TableStyles.AllTables(Editor.Document.Blocks).ToList(); // 0 styled, 1 merged, 2 outer, 3 nested, 4 borderless, 5 sortable
            Caret(new TableMap(tables[1]).At(0, 2));
            TableOps.SetShading(Editor, Color.FromRgb(0xFF, 0xC0, 0x00));
            Caret(new TableMap(tables[4]).At(1, 0));
            ApplyTableStyle("ListTable4-Accent1");
            Caret(new TableMap(tables[5]).At(1, 0));
            TableOps.Sort(Editor, 0, TableOps.SortType.Text, false, true);
            var output = System.IO.Path.Combine(folder, "tables_edited.docx");
            Save("tables_edited.docx");
            var before = Tables(path);
            var after = Tables(output);
            var xml = Xml(output);
            var untouchedSame = before[0] == after[0] && before[2] == after[2];
            return untouchedSame && after.Count == before.Count && after[1].Contains("FFC000") && after[1].Contains("gridSpan") && after[1].Contains("vMerge")
                   && after[3].Contains("ListTable4-Accent1") && xml.Contains("w:styleId=\"ListTable4-Accent1\"") && xml.Contains("w:styleId=\"GridTable4-Accent1\"")
                   && after[4].IndexOf("|apples|", StringComparison.Ordinal) < after[4].IndexOf("|pears|", StringComparison.Ordinal);
        });
        step("tables: edited tables.docx reopens", () =>
        {
            var back = FileFormats.Load(System.IO.Path.Combine(folder, "tables_edited.docx"));
            var tables = TableStyles.AllTables(back.Doc.Blocks).ToList();
            return tables.Count == 6 && TableOps.GetProps(tables[4]).StyleId == "ListTable4-Accent1"
                   && TableOps.CellOf(new TableMap(tables[1]).At(0, 2)).Fill == Color.FromRgb(0xFF, 0xC0, 0x00);
        });

        step("tables: dialogs and the right-click menu build", () =>
        {
            var t = TableStyles.AllTables(Editor.Document.Blocks).First();
            Caret(new TableMap(t).At(1, 1));
            var windows = new Window[]
            {
                new SplitCellsDialog(), new InsertTableDialog(), new DeleteCellsDialog(), new SortDialog(new[] { "A", "B" }, true),
                new ConvertToTextDialog(), new ConvertTextToTableDialog(3), new CellMarginsDialog(new Thickness(7, 0, 7, 0)),
                new BordersShadingDialog(Pen, Colors.Yellow, false),
                new TablePropertiesDialog(TableOps.GetProps(t), RowProps.Empty, 100, "center", 600),
            };
            var menu = new ContextMenu();
            AddTableMenuItems(menu);
            var headers = menu.Items.OfType<MenuItem>().Select(i => i.Header as string).ToList();
            return windows.All(w => w.Content != null) && headers.Contains("Insert") && headers.Contains("Split Cells...") && headers.Contains("Table Properties...");
        });

        step("tables: pagination still breaks a long styled table between rows", () =>
        {
            NewDocument(force: true);
            Editor.Focus();
            Formatting.InsertTable(Editor, 60, 3, _page.ContentWidth);
            Caret(Map().At(0, 0));
            ApplyTableStyle("GridTable4-Accent1");
            TableOps.ToggleHeaderRows(Editor);
            RepaginateNow(true);
            return _pages.Count >= 2 && _pages.Skip(1).Any(p => p.FirstBlock is TableRow r && r.Parent is TableRowGroup g && g.Rows.IndexOf(r) > 0);
        });
        NewDocument(force: true);
    }

    #endregion
}
