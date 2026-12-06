using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using OpenPage.Controls;
using OpenPage.Document;

namespace OpenPage;

/// <summary>
/// Word-style rulers: the horizontal ruler (page margins + indents of the caret paragraph) and the vertical ruler
/// (top/bottom margins of the caret's page). Dragging changes indents (one undo step) or page margins (via SetPage,
/// like the Layout tab's Margins menu). Hookups elsewhere: InitRulers() in the constructor, UpdateRulers() from
/// Editor_SelectionChanged and ApplyPageSetup, ShowRuler load/save in MainWindow.Session.cs.
/// </summary>
public partial class MainWindow
{
    private bool _rulerUpdatePending;

    #region Page geometry (swap point for the paged view)

    /// <summary>
    /// Geometry of the page in view (the caret's page while visible, else the page at the viewport's centre), used by the vertical ruler.
    /// PageTop: y of the page's top edge in DocScroller's scrollable content (extent) coordinates, divided by the zoom
    /// (i.e. "before zoom"; the ruler maps it back with: rulerY = DocScrollerTopInRuler + PageTop * zoom - VerticalOffset).
    /// PageHeight: the page's height in unzoomed DIPs.
    /// Defaults to the page view's caret page (<see cref="PagedGeometry"/>).
    /// </summary>
    internal Func<(double PageTop, double PageHeight)> CurrentPageGeometry { get; set; }

    /// <summary>
    /// x of the page's left edge (inside its border) in DocScroller's content coordinates divided by the zoom (same
    /// convention as <see cref="CurrentPageGeometry"/>), used by the horizontal ruler.
    /// </summary>
    internal Func<double> CurrentPageLeft { get; set; }

    /// <summary>The page in view from the page view (MainWindow.Pages.cs RulerPageIndex).</summary>
    private (double PageTop, double PageHeight) PagedGeometry()
    {
        var g = CaretPageGeometry();
        return (g.Top, g.Height);
    }

    private double PagedLeft() => CaretPageGeometry().Left;

    #endregion

    #region Wiring

    private void InitRulers()
    {
        CurrentPageGeometry ??= PagedGeometry;
        CurrentPageLeft ??= PagedLeft;
        DocScroller.ScrollChanged += (_, _) => UpdateRulers();   // scrolling, resize, zoom, nav pane (viewport changes)
        HRuler.SizeChanged += (_, _) => UpdateRulers();
        VRuler.SizeChanged += (_, _) => UpdateRulers();
        Editor.SizeChanged += (_, _) => UpdateRulers();
        ZoomTransform.Changed += (_, _) => UpdateRulers();
        HRuler.DragPreview += (h, v) => ShowRulerGuide(HRuler, v);
        VRuler.DragPreview += (h, v) => ShowRulerGuide(VRuler, v);
        HRuler.DragCompleted += (h, v) =>
        {
            if (h is RulerHandle.MarginStart or RulerHandle.MarginEnd) ApplyMarginDrag(false, h, v);
            else ApplyIndentDrag(h, v);
        };
        VRuler.DragCompleted += (h, v) => ApplyMarginDrag(true, h, v);
        HRuler.DoubleClicked += ShowParagraphDialog;
        VRuler.DoubleClicked += ShowParagraphDialog;
    }

    /// <summary>Refreshes the rulers once layout has settled (cheap to call often: coalesced).</summary>
    private void UpdateRulers()
    {
        if (_rulerUpdatePending || HRuler == null) return;
        _rulerUpdatePending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            _rulerUpdatePending = false;
            UpdateRulersNow();
        });
    }

    private void UpdateRulersNow()
    {
        if (RulerCheck.IsChecked != true || Editor.Document == null || CurrentPageGeometry == null || !HRuler.IsVisible) return;
        try
        {
            var left = CurrentPageLeft();
            var x0 = DocScroller.TranslatePoint(new Point(0, 0), HRuler).X + left * _zoom - DocScroller.HorizontalOffset;
            HRuler.SetPage(x0, _zoom, _page.Width, _page.Margins.Left, _page.Margins.Right);

            if (ComputeIndentInfo() is { } info)
            {
                var p = info.Para;
                HRuler.SetIndents(true,
                    firstLine: info.ContainerLeft + p.Margin.Left + p.TextIndent - info.FirstLineShift,
                    left: info.ContainerLeft + p.Margin.Left,
                    right: info.ContainerRight - p.Margin.Right,
                    areaStart: info.ContainerLeft,
                    areaEnd: info.ContainerRight);
            }
            else HRuler.SetIndents(false);

            var (top, height) = CurrentPageGeometry();
            var y0 = DocScroller.TranslatePoint(new Point(0, 0), VRuler).Y + top * _zoom - DocScroller.VerticalOffset;
            VRuler.SetPage(y0, _zoom, height, _page.Margins.Top, _page.Margins.Bottom);
        }
        catch (InvalidOperationException)
        {
            // Not connected to the visual tree yet (startup); the next layout pass updates again.
        }
    }

    private void Ruler_Changed(object sender, RoutedEventArgs e)
    {
        if (HRulerBar == null || VRuler == null) return; // fires during InitializeComponent
        var show = RulerCheck.IsChecked == true;
        HRulerBar.Visibility = VRuler.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show) UpdateRulers();
    }

    private void ShowRulerGuide(Ruler ruler, double value)
    {
        if (double.IsNaN(value))
        {
            RulerGuide.Visibility = Visibility.Collapsed;
            return;
        }
        var area = new Rect(DocScroller.TranslatePoint(new Point(0, 0), RulerGuideLayer), new Size(DocScroller.ViewportWidth, DocScroller.ViewportHeight));
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        double Crisp(double v) => (Math.Floor(v * dpi) + 0.5) / dpi;
        if (ruler.Orientation == Orientation.Horizontal)
        {
            var x = Crisp(ruler.TranslatePoint(new Point(ruler.ToRuler(value), 0), RulerGuideLayer).X);
            (RulerGuide.X1, RulerGuide.X2, RulerGuide.Y1, RulerGuide.Y2) = (x, x, area.Top, area.Bottom);
        }
        else
        {
            var y = Crisp(ruler.TranslatePoint(new Point(0, ruler.ToRuler(value)), RulerGuideLayer).Y);
            (RulerGuide.X1, RulerGuide.X2, RulerGuide.Y1, RulerGuide.Y2) = (area.Left, area.Right, y, y);
        }
        RulerGuide.Visibility = Visibility.Visible;
    }

    #endregion

    #region Indents & margins

    /// <summary>
    /// The caret paragraph and the area its indents are measured from, in page x coordinates.
    /// FirstLineShift: list items show the first-line marker at the bullet/number (the marker hangs into the list's padding).
    /// </summary>
    private readonly record struct IndentInfo(Paragraph Para, double ContainerLeft, double ContainerRight, double FirstLineShift);

    private static double Len(double v) => double.IsNaN(v) || double.IsInfinity(v) ? 0 : v;

    private IndentInfo? ComputeIndentInfo()
    {
        var rtb = ActiveEditor; // the header/footer editor while one is edited (same left/right margins as the body)
        var p = rtb.Selection.Start.Paragraph ?? rtb.CaretPosition.Paragraph;
        if (p == null) return null;

        // Offsets added by the blocks around the paragraph (lists, list items, sections) up to the page or a table cell.
        double offL = 0, offR = 0, shift = 0;
        TableCell cell = null;
        for (DependencyObject d = p.Parent; d != null && d is not FlowDocument; d = (d as TextElement)?.Parent)
        {
            if (d is TableCell tc) { cell = tc; break; }
            if (d is Block b)
            {
                offL += Len(b.Margin.Left) + Len(b.Padding.Left) + Len(b.BorderThickness.Left);
                offR += Len(b.Margin.Right) + Len(b.Padding.Right) + Len(b.BorderThickness.Right);
                if (b is List l && shift == 0 && p.Parent is ListItem li && li.Blocks.FirstBlock == p && DocHelpers.FindAncestor<List>(p) == l)
                    shift = Len(l.Padding.Left);
            }
            else if (d is ListItem item)
            {
                offL += Len(item.Margin.Left) + Len(item.Padding.Left) + Len(item.BorderThickness.Left);
                offR += Len(item.Margin.Right) + Len(item.Padding.Right) + Len(item.BorderThickness.Right);
            }
        }

        if (cell == null)
            return new IndentInfo(p, _page.Margins.Left + offL, _page.Width - _page.Margins.Right - offR, shift);

        // Table cell: measure where the paragraph's first line actually starts (needs left-aligned text) and
        // take the cell's width from its column(s).
        if (p.TextAlignment is not (TextAlignment.Left or TextAlignment.Justify)) return null;
        var rect = p.ContentStart.GetCharacterRect(LogicalDirection.Forward);
        if (rect.IsEmpty || double.IsInfinity(rect.X)) return null;
        if (rtb != Editor) rect.Offset(rtb.TranslatePoint(new Point(), Editor) - new Point());
        var containerLeft = rect.X - p.Margin.Left - Len(p.Padding.Left) - Len(p.BorderThickness.Left) - p.TextIndent;
        if (DocHelpers.FindAncestor<Table>(cell) is not Table table || cell.Parent is not TableRow row) return null;
        int col = 0;
        foreach (var c in row.Cells)
        {
            if (c == cell) break;
            col += Math.Max(1, c.ColumnSpan);
        }
        double width = 0;
        for (int i = col; i < col + Math.Max(1, cell.ColumnSpan); i++)
        {
            if (i >= table.Columns.Count || !table.Columns[i].Width.IsAbsolute) return null;
            width += table.Columns[i].Width.Value;
        }
        var cellContentLeft = containerLeft - offL;
        var cellContentWidth = width - Len(cell.Padding.Left) - Len(cell.Padding.Right) - Len(cell.BorderThickness.Left) - Len(cell.BorderThickness.Right);
        return new IndentInfo(p, containerLeft, cellContentLeft + Math.Max(24, cellContentWidth) - offR, shift);
    }

    /// <summary>Applies a dragged indent marker (new absolute page x) to the selected paragraphs as one undo step.</summary>
    public void ApplyIndentDrag(RulerHandle handle, double pageX)
    {
        if (ComputeIndentInfo() is not { } info) return;
        var p = info.Para;
        double cl = info.ContainerLeft, left = p.Margin.Left;
        double firstAbs = cl + left + p.TextIndent - info.FirstLineShift;
        switch (handle)
        {
            case RulerHandle.FirstLineIndent:
                Formatting.SetIndents(ActiveEditor, null, pageX + info.FirstLineShift - cl - left, null);
                break;
            case RulerHandle.HangingIndent:
                // The first line stays where it is; the rest of the paragraph moves.
                var newLeft = Math.Max(0, pageX - cl);
                Formatting.SetIndents(ActiveEditor, newLeft, firstAbs + info.FirstLineShift - cl - newLeft, null);
                break;
            case RulerHandle.LeftIndent:
                Formatting.SetIndents(ActiveEditor, Math.Max(0, pageX - cl), null, null);
                break;
            case RulerHandle.RightIndent:
                Formatting.SetIndents(ActiveEditor, null, null, Math.Max(0, info.ContainerRight - pageX));
                break;
            default:
                return;
        }
        ActiveEditor.Focus();
        UpdateRulers();
    }

    /// <summary>Applies a dragged margin boundary (page coordinate along the ruler) through SetPage, like the Margins menu.</summary>
    public void ApplyMarginDrag(bool vertical, RulerHandle handle, double pageValue)
    {
        var m = _page.Margins;
        var v = Math.Round(Math.Max(0, pageValue), 2);
        if (vertical)
        {
            if (handle == RulerHandle.MarginStart) m.Top = v;
            else if (handle == RulerHandle.MarginEnd) m.Bottom = Math.Max(0, Math.Round(_page.Height - pageValue, 2));
            else return;
        }
        else
        {
            if (handle == RulerHandle.MarginStart) m.Left = v;
            else if (handle == RulerHandle.MarginEnd) m.Right = Math.Max(0, Math.Round(_page.Width - pageValue, 2));
            else return;
        }
        SetPage(p => p.Margins = m);
        UpdateRulers();
    }

    #endregion

    #region Self-test

    partial void SelfTestRuler(Action<string, Func<bool>> step, string folder)
    {
        void Settle()
        {
            UpdateLayout();
            Dispatcher.Invoke(() => { }, DispatcherPriority.Loaded);
            UpdateRulersNow();
        }
        bool Near(double a, double b, double tol = 0.6) => Math.Abs(a - b) <= tol;

        var metric = HRuler.Metric;
        HRuler.Metric = VRuler.Metric = false; // the expected values below are in inch steps
        NewDocument(force: true);
        RulerCheck.IsChecked = true;
        SetZoom(1);
        Editor.Focus();
        Editor.Selection.Text = "Ruler test paragraph with enough words to wrap onto a second line so hanging and first-line indents are visible on screen. " +
                                "More words here to make it long enough for the layout to wrap at least once more.";
        Editor.CaretPosition = Editor.Document.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
        var para = Editor.CaretPosition.Paragraph;
        Settle();

        step("ruler: shown by default and mapped to the page", () =>
            new Services.AppSettings().ShowRuler && HRulerBar.IsVisible && VRuler.IsVisible && HRuler.ShowIndents
            && Near(HRuler.ToRuler(_page.Margins.Left), Editor.TranslatePoint(new Point(_page.Margins.Left, 0), HRuler).X)
            && Near(VRuler.ToRuler(_page.Margins.Top), Editor.TranslatePoint(new Point(0, _page.Margins.Top), VRuler).Y));

        step("ruler: left indent drag + undo", () =>
        {
            var moved = HRuler.SimulateDrag(RulerHandle.LeftIndent, _page.Margins.Left + 49); // snaps to 1/16" (48 px = 0.5")
            var ok = moved && Near(para.Margin.Left, 48, 0.01) && Near(para.TextIndent, 0, 0.01);
            Editor.Undo();
            return ok && Near(para.Margin.Left, 0, 0.01);
        });

        step("ruler: first line, hanging and right indent drags", () =>
        {
            Settle();
            HRuler.SimulateDrag(RulerHandle.FirstLineIndent, _page.Margins.Left + 48);
            var first = Near(para.TextIndent, 48, 0.01);
            Settle();
            HRuler.SimulateDrag(RulerHandle.HangingIndent, _page.Margins.Left + 72);   // first line stays at 0.5"
            var hanging = Near(para.Margin.Left, 72, 0.01) && Near(para.TextIndent, -24, 0.01);
            Settle();
            HRuler.SimulateDrag(RulerHandle.RightIndent, _page.Width - _page.Margins.Right - 96);
            var right = Near(para.Margin.Right, 96, 0.01);
            Settle();
            var markers = Near(HRuler.FirstLine, _page.Margins.Left + 48) && Near(HRuler.Left, _page.Margins.Left + 72)
                          && Near(HRuler.Right, _page.Width - _page.Margins.Right - 96);
            return first && hanging && right && markers;
        });

        step("ruler: Alt-drag skips snapping; markers follow the caret", () =>
        {
            Settle();
            HRuler.SimulateDrag(RulerHandle.LeftIndent, _page.Margins.Left + 75, snap: false);
            var exact = Near(para.Margin.Left, 75, 0.01);
            NewParagraphAtEnd();
            Settle();
            return exact && Near(HRuler.Left, _page.Margins.Left + Editor.CaretPosition.Paragraph.Margin.Left);
        });

        step("ruler: bulleted list item shows its indents", () =>
        {
            Editor.Selection.Text = "List item";
            Formatting.SetIndents(ActiveEditor, 0, 0, 0);
            Bullets_Click(null, null);
            Settle();
            var lp = Editor.CaretPosition.Paragraph;
            var textX = lp.ContentStart.GetCharacterRect(LogicalDirection.Forward).X;
            var ok = HRuler.ShowIndents && Near(HRuler.Left, textX, 1) && HRuler.FirstLine < HRuler.Left;
            HRuler.SimulateDrag(RulerHandle.LeftIndent, HRuler.Left + 48);
            Settle();
            return ok && Near(lp.ContentStart.GetCharacterRect(LogicalDirection.Forward).X, textX + 48, 1);
        });

        step("ruler: table cell doesn't break the ruler", () =>
        {
            NewParagraphAtEnd();
            if (DocHelpers.FindAncestor<List>(Editor.CaretPosition.Paragraph) != null) Bullets_Click(null, null); // leave the list
            Formatting.InsertTable(Editor, 2, 2, _page.ContentWidth);
            var cell = ((TableRow)Formatting.CurrentCell(Editor).Parent).Cells[1];
            Editor.CaretPosition = cell.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
            Settle();
            var cellLeft = _page.Margins.Left + _page.ContentWidth / 2;
            var cellRight = _page.Margins.Left + _page.ContentWidth;
            return HRuler.ShowIndents && Near(HRuler.Left, cellLeft + 7.5, 2) && Near(HRuler.Right, cellRight - 7.5, 2);
        });

        step("ruler: margin drags change page setup", () =>
        {
            var before = _page.Margins;
            Editor.CaretPosition = Editor.Document.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
            Settle();
            HRuler.SimulateDrag(RulerHandle.MarginStart, 72);
            HRuler.SimulateDrag(RulerHandle.MarginEnd, _page.Width - 120);
            VRuler.SimulateDrag(RulerHandle.MarginStart, 48);
            VRuler.SimulateDrag(RulerHandle.MarginEnd, _page.Height - 60);
            var m = _page.Margins;
            var ok = Near(m.Left, 72, 0.01) && Near(m.Right, 120, 0.01) && Near(m.Top, 48, 0.01) && Near(m.Bottom, 60, 0.01)
                     && Editor.Padding == m && _dirty;
            Settle();
            ok &= Near(HRuler.MarginStart, 72) && Near(VRuler.MarginStart, 48);
            SetPage(p => p.Margins = before);
            return ok;
        });

        step("ruler: maps correctly at 150% zoom", () =>
        {
            SetZoom(1.5);
            DocScroller.ScrollToTop();
            Settle();
            var ok = Near(HRuler.Scale, 1.5, 0.001)
                     && Near(HRuler.ToRuler(_page.Margins.Left), Editor.TranslatePoint(new Point(_page.Margins.Left, 0), HRuler).X)
                     && Near(HRuler.ToRuler(_page.Width - _page.Margins.Right), Editor.TranslatePoint(new Point(_page.Width - _page.Margins.Right, 0), HRuler).X)
                     && Near(VRuler.ToRuler(_page.Margins.Top), Editor.TranslatePoint(new Point(0, _page.Margins.Top), VRuler).Y);
            SaveRulerShot(Path.Combine(folder, "ruler_150.png"));
            SetZoom(1);
            return ok;
        });

        step("ruler: follows the nav pane and horizontal scrolling", () =>
        {
            NavPaneCheck.IsChecked = true;
            SetZoom(2.5);
            DocScroller.ScrollToHorizontalOffset(150);
            Settle();
            var ok = Near(HRuler.ToRuler(_page.Margins.Left), Editor.TranslatePoint(new Point(_page.Margins.Left, 0), HRuler).X);
            SetZoom(1);
            Settle();
            ok &= Near(HRuler.ToRuler(_page.Margins.Left), Editor.TranslatePoint(new Point(_page.Margins.Left, 0), HRuler).X);
            SaveRulerShot(Path.Combine(folder, "ruler_nav.png"));
            NavPaneCheck.IsChecked = false;
            return ok;
        });

        step("ruler: hidden and shown from the View tab", () =>
        {
            RulerCheck.IsChecked = false;
            UpdateLayout();
            var hidden = !HRulerBar.IsVisible && !VRuler.IsVisible;
            RulerCheck.IsChecked = true;
            Settle();
            SaveRulerShot(Path.Combine(folder, "ruler_100.png"));
            return hidden && HRulerBar.IsVisible && VRuler.IsVisible;
        });

        step("ruler: centimeter snapping", () =>
        {
            HRuler.Metric = true;
            var cm = 96 / 2.54;
            return Near(HRuler.Constrain(RulerHandle.MarginStart, 2.1 * cm, snap: true), 2 * cm, 0.01)
                   && Near(HRuler.Constrain(RulerHandle.MarginStart, 2.2 * cm, snap: true), 2.25 * cm, 0.01)
                   && Near(HRuler.Constrain(RulerHandle.MarginStart, 2.2 * cm, snap: false), 2.2 * cm, 0.01);
        });

        HRuler.Metric = VRuler.Metric = metric;
        _dirty = false;
    }

    private void NewParagraphAtEnd()
    {
        Editor.CaretPosition = Editor.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
        EditingCommands.EnterParagraphBreak.Execute(null, Editor);
        Formatting.SetIndents(ActiveEditor, 0, 0, 0);
    }

    private void SaveRulerShot(string path)
    {
        var root = (FrameworkElement)Content;
        root.UpdateLayout();
        var dpi = VisualTreeHelper.GetDpi(root);
        var bmp = new RenderTargetBitmap((int)(root.ActualWidth * dpi.DpiScaleX), (int)(root.ActualHeight * dpi.DpiScaleY),
            dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bmp.Render(root);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(path);
        enc.Save(fs);
    }

    #endregion
}
