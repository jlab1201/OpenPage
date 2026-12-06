using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace OpenPage.Controls;

/// <summary>Draggable parts of a ruler. On the vertical ruler MarginStart/MarginEnd are the top/bottom margins.</summary>
public enum RulerHandle { None, FirstLineIndent, HangingIndent, LeftIndent, RightIndent, MarginStart, MarginEnd }

/// <summary>
/// Word-style ruler (horizontal above the page, or vertical beside it), drawn in OnRender so it stays crisp at any zoom/DPI.
/// Everything is expressed in page coordinates (DIPs from the page's left/top edge, unzoomed); <see cref="Origin"/> and
/// <see cref="Scale"/> map them onto the ruler. The host sets the geometry with <see cref="SetPage"/> / <see cref="SetIndents"/>
/// and applies the result of a drag in <see cref="DragCompleted"/>; the ruler itself never changes the document.
/// </summary>
public class Ruler : FrameworkElement
{
    // Look: theme brushes (Themes/Light.xaml / Dark.xaml: Ruler*); MainWindow.Theme.cs re-renders the rulers on a theme change.
    private static Brush Background => Services.Theme.Brush("RulerBackground");
    private static Brush MarginFill => Services.Theme.Brush("RulerMargin");
    private static Brush TextFill => Services.Theme.Brush("RulerTextArea");
    private static Brush TickBrush => Services.Theme.Brush("RulerTick");
    private static Brush BorderBrush => Services.Theme.Brush("RulerBorder");
    private static Brush MarkerFill => Services.Theme.Brush("RulerMarkerFill");
    private static Brush MarkerHover => Services.Theme.Brush("RulerMarkerHover");
    private static Brush MarkerStroke => Services.Theme.Brush("RulerMarkerStroke");
    private static readonly Typeface NumberFace = new("Segoe UI");

    private const double StripInset = 4;      // gap between the control edge and the ruler strip
    private const double MarkerHalf = 4.5;    // half width of the indent triangles
    private const double GrabDistance = 4;    // how close to a margin boundary counts as grabbing it

    private static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

    public Orientation Orientation { get; set; } = Orientation.Horizontal;
    private bool Horizontal => Orientation == Orientation.Horizontal;

    /// <summary>Centimeters instead of inches (default: the current region's measurement system).</summary>
    public bool Metric { get; set; } = RegionInfo.CurrentRegion.IsMetric;

    // ---- geometry (page coordinates unless noted) ----
    /// <summary>Ruler coordinate (along the axis) of the page's left/top edge.</summary>
    public double Origin { get; private set; }
    /// <summary>Zoom factor: ruler DIPs per page DIP.</summary>
    public double Scale { get; private set; } = 1;
    public double PageLength { get; private set; } = 816;
    public double MarginStart { get; private set; } = 96;
    /// <summary>Size of the right/bottom margin (not a position).</summary>
    public double MarginEnd { get; private set; } = 96;

    // ---- indents (horizontal only), as absolute page x positions ----
    public bool ShowIndents { get; private set; }
    public double FirstLine { get; private set; }
    public double Left { get; private set; }
    public double Right { get; private set; }
    /// <summary>The area indents may move in (page margins, a table cell...).</summary>
    public double IndentAreaStart { get; private set; }
    public double IndentAreaEnd { get; private set; }

    /// <summary>While dragging: the handle and its (snapped) page coordinate; NaN when the drag ends or is cancelled.</summary>
    public event Action<RulerHandle, double> DragPreview;
    /// <summary>A drag finished: the handle and its new page coordinate (snapped unless Alt was held).</summary>
    public event Action<RulerHandle, double> DragCompleted;
    public event Action DoubleClicked;

    private RulerHandle _hover, _drag;
    private double _grabOffset, _dragValue;
    private readonly ToolTip _tip = new() { Placement = System.Windows.Controls.Primitives.PlacementMode.Mouse };

    public Ruler()
    {
        ClipToBounds = true;
        SnapsToDevicePixels = true;
        _tip.PlacementTarget = this;
    }

    public void SetPage(double origin, double scale, double pageLength, double marginStart, double marginEnd)
    {
        if (Origin == origin && Scale == scale && PageLength == pageLength && MarginStart == marginStart && MarginEnd == marginEnd) return;
        (Origin, Scale, PageLength, MarginStart, MarginEnd) = (origin, Math.Max(0.05, scale), pageLength, marginStart, marginEnd);
        InvalidateVisual();
    }

    /// <summary>Indent markers for the current paragraph (absolute page x), or hides them when <paramref name="show"/> is false.</summary>
    public void SetIndents(bool show, double firstLine = 0, double left = 0, double right = 0, double areaStart = 0, double areaEnd = 0)
    {
        if (ShowIndents == show && FirstLine == firstLine && Left == left && Right == right && IndentAreaStart == areaStart && IndentAreaEnd == areaEnd) return;
        (ShowIndents, FirstLine, Left, Right, IndentAreaStart, IndentAreaEnd) = (show, firstLine, left, right, areaStart, areaEnd);
        InvalidateVisual();
    }

    public double ToRuler(double page) => Origin + page * Scale;
    public double ToPage(double ruler) => (ruler - Origin) / Scale;

    /// <summary>Snap step in page DIPs: 1/16 inch, or 0.25 cm.</summary>
    public double SnapStep => Metric ? 96 / 2.54 / 4 : 6;

    /// <summary>Rounds <paramref name="value"/> to the snap grid measured from <paramref name="from"/>.</summary>
    public double Snap(double value, double from) => from + Math.Round((value - from) / SnapStep) * SnapStep;

    public static string Describe(RulerHandle h, bool horizontal) => h switch
    {
        RulerHandle.FirstLineIndent => "First Line Indent",
        RulerHandle.HangingIndent => "Hanging Indent",
        RulerHandle.LeftIndent => "Left Indent",
        RulerHandle.RightIndent => "Right Indent",
        RulerHandle.MarginStart => horizontal ? "Left Margin" : "Top Margin",
        RulerHandle.MarginEnd => horizontal ? "Right Margin" : "Bottom Margin",
        _ => null,
    };

    /// <summary>Current page coordinate of a handle.</summary>
    public double HandlePosition(RulerHandle h) => h switch
    {
        RulerHandle.FirstLineIndent => FirstLine,
        RulerHandle.HangingIndent or RulerHandle.LeftIndent => Left,
        RulerHandle.RightIndent => Right,
        RulerHandle.MarginStart => MarginStart,
        RulerHandle.MarginEnd => PageLength - MarginEnd,
        _ => double.NaN,
    };

    #region Hit testing & dragging

    private double StripTop => StripInset;
    private double StripBottom => (Horizontal ? ActualHeight : ActualWidth) - StripInset;

    /// <summary>Which handle is under a point in ruler coordinates.</summary>
    public RulerHandle HitTestHandle(Point p)
    {
        double along = Horizontal ? p.X : p.Y, across = Horizontal ? p.Y : p.X;
        double mid = (StripTop + StripBottom) / 2;
        bool Near(double page, double tolerance) => Math.Abs(along - ToRuler(page)) <= tolerance;

        var nearStart = Near(MarginStart, GrabDistance);
        var nearEnd = Near(PageLength - MarginEnd, GrabDistance);
        if (Horizontal && ShowIndents)
        {
            // The "waist" between the first-line and hanging triangles grabs the margin, like Word.
            var waist = Math.Abs(across - mid) <= 2;
            if (waist && nearStart) return RulerHandle.MarginStart;
            if (Near(Right, MarkerHalf + 1) && across >= mid - 1) return RulerHandle.RightIndent;
            if (Near(FirstLine, MarkerHalf + 1) && across < mid) return RulerHandle.FirstLineIndent;
            if (Near(Left, MarkerHalf + 1) && across >= mid)
                return across >= StripBottom - 4.5 ? RulerHandle.LeftIndent : RulerHandle.HangingIndent;
        }
        if (across < StripTop - 2 || across > StripBottom + 2) return RulerHandle.None;
        if (nearStart) return RulerHandle.MarginStart;
        if (nearEnd) return RulerHandle.MarginEnd;
        return RulerHandle.None;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var p = e.GetPosition(this);
        if (_drag != RulerHandle.None)
        {
            UpdateDrag(ToPage(Horizontal ? p.X : p.Y) + _grabOffset, !Keyboard.Modifiers.HasFlag(ModifierKeys.Alt));
            return;
        }
        SetHover(HitTestHandle(p));
    }

    private void SetHover(RulerHandle h)
    {
        if (h == _hover) return;
        _hover = h;
        Cursor = h is RulerHandle.MarginStart or RulerHandle.MarginEnd ? (Horizontal ? Cursors.SizeWE : Cursors.SizeNS) : null;
        _tip.IsOpen = false;
        if (h != RulerHandle.None)
        {
            _tip.Content = Describe(h, Horizontal);
            _tip.IsOpen = true;
        }
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (_drag == RulerHandle.None) SetHover(RulerHandle.None);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        e.Handled = true;
        if (e.ClickCount == 2)
        {
            CancelDrag();
            DoubleClicked?.Invoke();
            return;
        }
        var p = e.GetPosition(this);
        var h = HitTestHandle(p);
        if (h == RulerHandle.None) return;
        _tip.IsOpen = false;
        _drag = h;
        _grabOffset = HandlePosition(h) - ToPage(Horizontal ? p.X : p.Y);
        _dragValue = HandlePosition(h);
        CaptureMouse();
        UpdateDrag(_dragValue, false);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_drag == RulerHandle.None) return;
        e.Handled = true;
        var (handle, value) = (_drag, _dragValue);
        var changed = Math.Abs(value - HandlePosition(handle)) > 0.01;
        EndDrag();
        if (changed) DragCompleted?.Invoke(handle, value);
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        CancelDrag(); // e.g. Alt+Tab while dragging
    }

    private void CancelDrag()
    {
        if (_drag == RulerHandle.None) return;
        EndDrag();
    }

    private void EndDrag()
    {
        _drag = RulerHandle.None;
        if (IsMouseCaptured) ReleaseMouseCapture();
        DragPreview?.Invoke(RulerHandle.None, double.NaN);
        InvalidateVisual();
    }

    /// <summary>Constrains (and snaps) a proposed page coordinate for a handle, the way a mouse drag would.</summary>
    public double Constrain(RulerHandle h, double value, bool snap)
    {
        const double minText = 24; // keep at least a quarter inch of text width
        switch (h)
        {
            case RulerHandle.MarginStart:
                if (snap) value = Snap(value, 0);
                return Math.Clamp(value, 0, Math.Max(0, PageLength - MarginEnd - 96));
            case RulerHandle.MarginEnd:
                if (snap) value = Snap(value, PageLength);
                return Math.Clamp(value, Math.Min(PageLength, MarginStart + 96), PageLength);
            case RulerHandle.FirstLineIndent:
                if (snap) value = Snap(value, IndentAreaStart);
                return Math.Clamp(value, IndentAreaStart, Math.Max(IndentAreaStart, Right - minText));
            case RulerHandle.HangingIndent:
                if (snap) value = Snap(value, IndentAreaStart);
                return Math.Clamp(value, IndentAreaStart, Math.Max(IndentAreaStart, Right - minText));
            case RulerHandle.LeftIndent:
                if (snap) value = Snap(value, IndentAreaStart);
                // The first line moves along, so it must stay inside the area too.
                var lo = IndentAreaStart + Math.Max(0, Left - FirstLine);
                var hi = Right - minText - Math.Max(0, FirstLine - Left);
                return Math.Clamp(value, lo, Math.Max(lo, hi));
            case RulerHandle.RightIndent:
                if (snap) value = Snap(value, IndentAreaStart);
                var min = Math.Max(Left, FirstLine) + minText;
                return Math.Clamp(value, Math.Min(min, IndentAreaEnd), IndentAreaEnd);
        }
        return value;
    }

    private void UpdateDrag(double value, bool snap)
    {
        _dragValue = Constrain(_drag, value, snap);
        DragPreview?.Invoke(_drag, _dragValue);
        InvalidateVisual();
    }

    /// <summary>Simulates dragging a handle to a page coordinate (self-test / keyboard use); raises the same events as the mouse.</summary>
    public bool SimulateDrag(RulerHandle h, double pageValue, bool snap = true)
    {
        var value = Constrain(h, pageValue, snap);
        if (Math.Abs(value - HandlePosition(h)) <= 0.01) return false;
        DragCompleted?.Invoke(h, value);
        return true;
    }

    #endregion

    #region Rendering

    // Drawn positions follow the drag before the document is changed.
    private (double FirstLine, double Left, double Right, double MarginStart, double MarginEndPos) Drawn()
    {
        double first = FirstLine, left = Left, right = Right, ms = MarginStart, me = PageLength - MarginEnd;
        switch (_drag)
        {
            case RulerHandle.FirstLineIndent: first = _dragValue; break;
            case RulerHandle.HangingIndent: left = _dragValue; break;
            case RulerHandle.LeftIndent: first += _dragValue - left; left = _dragValue; break;
            case RulerHandle.RightIndent: right = _dragValue; break;
            case RulerHandle.MarginStart: ms = _dragValue; break;
            case RulerHandle.MarginEnd: me = _dragValue; break;
        }
        return (first, left, right, ms, me);
    }

    protected override void OnRender(DrawingContext dc)
    {
        var size = new Size(ActualWidth, ActualHeight);
        dc.DrawRectangle(Background, null, new Rect(size));
        if (size.Width <= 0 || size.Height <= 0) return;

        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        double Px(double v) => Math.Round(v * dpi) / dpi;                // edge on a device pixel
        double Mid(double v) => (Math.Floor(v * dpi) + 0.5) / dpi;      // centre of a device pixel (1px lines)
        Point P(double along, double across) => Horizontal ? new Point(along, across) : new Point(across, along);
        Rect R(double a0, double a1, double c0, double c1) =>
            Horizontal ? new Rect(new Point(Px(a0), Px(c0)), new Point(Px(a1), Px(c1))) : new Rect(new Point(Px(c0), Px(a0)), new Point(Px(c1), Px(a1)));
        var hair = new Pen(TickBrush, 1 / dpi);
        hair.Freeze();
        var border = new Pen(BorderBrush, 1 / dpi);
        border.Freeze();

        var (first, left, right, ms, me) = Drawn();
        double s0 = StripTop, s1 = StripBottom, a0 = ToRuler(0), a1 = ToRuler(PageLength);
        double m0 = ToRuler(ms), m1 = ToRuler(me);

        // Strip: gray margins, white text area, thin border.
        dc.DrawRectangle(MarginFill, null, R(a0, a1, s0, s1));
        if (m1 > m0) dc.DrawRectangle(TextFill, null, R(m0, m1, s0, s1));
        dc.DrawRectangle(null, border, Horizontal
            ? new Rect(new Point(Mid(a0), Mid(s0)), new Point(Mid(a1), Mid(s1)))
            : new Rect(new Point(Mid(s0), Mid(a0)), new Point(Mid(s1), Mid(a1))));

        // Ticks and numbers, counted from the start margin like Word.
        double unit = Metric ? 96 / 2.54 : 96;                       // page DIPs per labelled unit
        int minorPerUnit = Metric ? 4 : 8;                            // 0.25 cm / 1/8 in
        while (minorPerUnit > 1 && unit / minorPerUnit * Scale < 4.5) minorPerUnit /= 2;
        int labelEvery = unit * Scale < 22 ? (unit * Scale < 11 ? 4 : 2) : 1;
        double minor = unit / minorPerUnit, centre = (s0 + s1) / 2;
        int kFrom = (int)Math.Ceiling((0 - ms) / minor), kTo = (int)Math.Floor((PageLength - ms) / minor);
        for (int k = kFrom; k <= kTo; k++)
        {
            if (k == 0) continue;
            var pagePos = ms + k * minor;
            var edgeGap = Math.Min(pagePos, PageLength - pagePos) * Scale; // keep marks off the strip's border
            if (edgeGap < 3) continue;
            var a = Mid(ToRuler(pagePos));
            if (k % minorPerUnit == 0)
            {
                if (edgeGap < 7) continue;
                var n = Math.Abs(k / minorPerUnit);
                if (n % labelEvery != 0) { dc.DrawLine(hair, P(a, centre - 2.5), P(a, centre + 2.5)); continue; }
                var text = new FormattedText(n.ToString(CultureInfo.CurrentCulture), CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                    NumberFace, 10, TickBrush, dpi);
                var origin = P(a, centre);
                dc.DrawText(text, new Point(Px(origin.X - text.Width / 2), Px(origin.Y - text.Height / 2)));
            }
            else
            {
                var half = minorPerUnit >= 2 && k % (minorPerUnit / 2) == 0;
                var len = half ? 2.5 : 1;
                dc.DrawLine(hair, P(a, centre - len), P(a, centre + len));
            }
        }

        if (Horizontal && ShowIndents)
        {
            DrawDownTriangle(dc, Px(ToRuler(first)), s0 - 1.5, s0 + 5, _hover == RulerHandle.FirstLineIndent);
            var lx = Px(ToRuler(left));
            DrawUpTriangle(dc, lx, centre + 1, s1 - 3.5, _hover == RulerHandle.HangingIndent);
            DrawBox(dc, lx, s1 - 3.5, s1 + 2.5, _hover == RulerHandle.LeftIndent);
            DrawUpTriangle(dc, Px(ToRuler(right)), centre + 1, s1 - 3.5, _hover == RulerHandle.RightIndent);
        }
    }

    private Pen MarkerPen()
    {
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var pen = new Pen(MarkerStroke, 1 / dpi) { LineJoin = PenLineJoin.Miter };
        pen.Freeze();
        return pen;
    }

    private void DrawDownTriangle(DrawingContext dc, double x, double top, double apex, bool hot) =>
        dc.DrawGeometry(hot ? MarkerHover : MarkerFill, MarkerPen(), Poly(new(x - MarkerHalf, top), new(x + MarkerHalf, top), new(x, apex + 1), new(x, apex + 1)));

    private void DrawUpTriangle(DrawingContext dc, double x, double apex, double bottom, bool hot) =>
        dc.DrawGeometry(hot ? MarkerHover : MarkerFill, MarkerPen(), Poly(new(x, apex - 1), new(x + MarkerHalf, bottom), new(x - MarkerHalf, bottom), new(x - MarkerHalf, bottom)));

    private void DrawBox(DrawingContext dc, double x, double top, double bottom, bool hot) =>
        dc.DrawRectangle(hot ? MarkerHover : MarkerFill, MarkerPen(), new Rect(new Point(x - MarkerHalf, top), new Point(x + MarkerHalf, bottom)));

    private static Geometry Poly(params Point[] points)
    {
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(points[0], true, true);
            for (int i = 1; i < points.Length; i++) ctx.LineTo(points[i], true, true);
        }
        g.Freeze();
        return g;
    }

    #endregion
}
