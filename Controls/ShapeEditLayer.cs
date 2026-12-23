using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using OpenPage.Document;

namespace OpenPage.Controls;

/// <summary>What the edit layer shows for the selected shape or picture (layer = Editor coordinates).</summary>
public sealed class ShapeSelectionInfo
{
    public Rect Rect;            // unrotated box
    public double Angle;         // degrees, clockwise
    public bool IsLine;
    public Point LineStart, LineEnd;
    public List<Point> Adjust = new();

    // Pictures
    public bool IsPicture;       // corners always keep the proportions; the picture itself is the drag preview
    public bool Locked;          // read-only document: the frame only
    public double Zoom = 1;      // page zoom: below 100% the handles keep their size on screen
    public double MaxBoxWidth = double.PositiveInfinity; // room for the rotated bounding box (in line / wrapped pictures)
    public Action<DrawingContext, Rect, double> DrawPreview; // draws the picture in a box (unrotated) at an angle

    /// <summary>Size factor of the handles and their hit areas.</summary>
    public double ChromeScale => IsPicture ? Math.Max(1, 1 / Math.Max(0.01, Zoom)) : 1;
}

/*
 * The shape editing chrome and the drawing tool, above the floating picture layers in the page view
 * (MainWindow.Shapes.cs). Coordinates are the Editor's (same origin in the page host), unzoomed.
 *  - Selected shape: frame, 8 resize handles (white circles), the rotation handle above the top edge, yellow adjust
 *    handles; a line gets its two end handles instead. Dragging a handle shows a dashed preview and reports the result
 *    on release (Resized, Rotated, Adjusted, LineMoved); Shift keeps the proportions (corners), snaps rotation and line
 *    angles to 15°. Moving the shape itself is FloatingPictureLayer's / the picture drag's job: the layer only takes
 *    the mouse on its handles.
 *  - Selected picture (in line, wrapped, behind or in front of the text): the same frame and handles. The document isn't
 *    touched while a handle is dragged: this layer stands still, so the mouse is measured from where the drag began, and
 *    a see-through copy of the picture follows it. Corners keep the proportions (the drag projected on the diagonal),
 *    sides stretch one dimension, the opposite handle stays put at any rotation (ResizePicture). Esc or losing the
 *    mouse capture cancels.
 *  - Drawing (Insert › Shapes): the whole page area takes the mouse with a crosshair; a drag reports the box (Shift: a
 *    square / 15° line), a click a default-size shape, a scribble its points.
 */
public sealed class ShapeEditLayer : FrameworkElement
{
    private static readonly Brush Accent = Frozen(new SolidColorBrush(Color.FromRgb(0x0F, 0x76, 0x6E)));
    private static readonly Pen FramePen = FrozenPen(new Pen(Accent, 1));
    private static readonly Pen HandlePen = FrozenPen(new Pen(new SolidColorBrush(Color.FromRgb(0x60, 0x60, 0x60)), 1));
    private static readonly Pen GhostPen = FrozenPen(new Pen(Accent, 1) { DashStyle = new DashStyle(new double[] { 3, 2 }, 0) });
    private static readonly Brush AdjustFill = Frozen(new SolidColorBrush(Color.FromRgb(0xFF, 0xD7, 0x00)));
    private static readonly Pen AdjustPen = FrozenPen(new Pen(new SolidColorBrush(Color.FromRgb(0x80, 0x60, 0x00)), 1));
    private const double HandleR = 4.5, HitR = 7, RotateGap = 20;

    private ShapeSelectionInfo _sel;
    private int _drag = -1;                 // handle being dragged: 0..7 resize, 8 rotate, 10+ adjust, 20/21 line ends
    private Point _start, _current;
    private bool _drawing, _drawLine, _scribble, _drawDown;
    private readonly List<Point> _scribblePoints = new();

    public event Action<Rect> Resized;
    public event Action<double> Rotated;
    public event Action<int, Point> Adjusted;
    public event Action<Point, Point> LineMoved;
    /// <summary>Drawing finished: start, end (equal for a click).</summary>
    public event Action<Point, Point> DrawCompleted;
    public event Action<List<Point>> ScribbleCompleted;

    /// <summary>Outline of the shape with an adjust handle at a point (layer coordinates), for the drag preview.</summary>
    public Func<int, Point, Geometry> AdjustPreview { get; set; }

    public ShapeSelectionInfo Selection => _sel;
    public bool IsDrawing => _drawing;
    public bool IsDragging => _drag >= 0;

    private ShapeSelectionInfo _pending;    // the selection reported while a handle was dragged
    private bool _hasPending;

    public ShapeEditLayer()
    {
        SnapsToDevicePixels = true;
        Focusable = false;
    }

    public void SetSelection(ShapeSelectionInfo sel)
    {
        if (_drag >= 0) { _pending = sel; _hasPending = true; return; }
        _sel = sel;
        InvalidateVisual();
    }

    private void ApplyPending()
    {
        if (!_hasPending) return;
        _hasPending = false;
        _sel = _pending;
        _pending = null;
        InvalidateVisual();
    }

    public void BeginDraw(bool line, bool scribble = false)
    {
        _drawing = true;
        _drawLine = line;
        _scribble = scribble;
        _drawDown = false;
        _scribblePoints.Clear();
        Cursor = Cursors.Cross;
        InvalidateVisual();
    }

    public void CancelDraw()
    {
        _drawing = _drawDown = false;
        Cursor = null;
        if (IsMouseCaptured) ReleaseMouseCapture();
        InvalidateVisual();
    }

    #region Geometry helpers

    private Point Center => new(_sel.Rect.X + _sel.Rect.Width / 2, _sel.Rect.Y + _sel.Rect.Height / 2);

    private static Point Rotate(Point p, Point c, double deg)
    {
        var a = deg * Math.PI / 180;
        double dx = p.X - c.X, dy = p.Y - c.Y;
        return new Point(c.X + dx * Math.Cos(a) - dy * Math.Sin(a), c.Y + dx * Math.Sin(a) + dy * Math.Cos(a));
    }

    /// <summary>The 8 resize handles (TL, T, TR, R, BR, B, BL, L) and the rotation handle, rotated.</summary>
    public static Point[] HandlePoints(Rect r, double angle, double scale = 1)
    {
        var c = new Point(r.X + r.Width / 2, r.Y + r.Height / 2);
        var pts = new[]
        {
            r.TopLeft, new Point(c.X, r.Top), r.TopRight, new Point(r.Right, c.Y), r.BottomRight, new Point(c.X, r.Bottom), r.BottomLeft, new Point(r.Left, c.Y),
            new Point(c.X, r.Top - RotateGap * scale),
        };
        return pts.Select(p => Rotate(p, c, angle)).ToArray();
    }

    /// <summary>Hit radius of a handle in layer units (at least 7 px on screen for pictures).</summary>
    public double HitRadius => HitR * (_sel?.ChromeScale ?? 1);

    /// <summary>The handles the selected picture shows (its other buttons keep clear of them); empty for shapes.</summary>
    public IReadOnlyList<Point> PictureHandles =>
        _sel is not { IsPicture: true, Locked: false } ? Array.Empty<Point>()
        : HandlePoints(_sel.Rect, _sel.Angle, _sel.ChromeScale).Where((_, i) => HasHandle(_sel.Rect, i)).ToArray();

    /// <summary>Side handles are left out where a side is too short for them.</summary>
    private bool HasHandle(Rect r, int i)
    {
        var min = _sel.IsPicture ? 24 * _sel.ChromeScale : 12;
        return !(i is 1 or 5 && r.Width < min || i is 3 or 7 && r.Height < min);
    }

    /// <summary>The handle at a point: 0..7 resize, 8 rotate, 10+ adjust, 20/21 line ends; -1 none.</summary>
    public int HandleAt(Point p)
    {
        if (_sel == null || _sel.Locked) return -1;
        if (_sel.IsPicture)
        {
            // The nearest one: the handles of a small picture are close together.
            var pts = HandlePoints(_sel.Rect, _sel.Angle, _sel.ChromeScale);
            int best = -1;
            var near = HitRadius;
            for (int i = 0; i < pts.Length; i++)
            {
                var d = (p - pts[i]).Length;
                if (HasHandle(_sel.Rect, i) && d <= near) { best = i; near = d; }
            }
            return best;
        }
        if (_sel.IsLine)
        {
            if ((p - _sel.LineStart).Length <= HitR) return 20;
            if ((p - _sel.LineEnd).Length <= HitR) return 21;
        }
        for (int i = 0; i < _sel.Adjust.Count; i++)
            if ((p - _sel.Adjust[i]).Length <= HitR) return 10 + i;
        if (_sel.IsLine) return -1;
        var hp = HandlePoints(_sel.Rect, _sel.Angle);
        for (int i = 0; i < hp.Length; i++)
        {
            if (!HasHandle(_sel.Rect, i)) continue;
            if ((p - hp[i]).Length <= HitR) return i;
        }
        return -1;
    }

    /// <summary>The box after dragging resize handle h by the mouse (rotation aware; Shift keeps proportions on corners).</summary>
    public static Rect ResizeBox(Rect r, double angle, int h, Vector delta, bool keepRatio)
    {
        var a = -angle * Math.PI / 180;
        var d = new Vector(delta.X * Math.Cos(a) - delta.Y * Math.Sin(a), delta.X * Math.Sin(a) + delta.Y * Math.Cos(a));
        double l = -r.Width / 2, t = -r.Height / 2, rr = r.Width / 2, b = r.Height / 2;
        bool left = h is 0 or 6 or 7, right = h is 2 or 3 or 4, top = h is 0 or 1 or 2, bottom = h is 4 or 5 or 6;
        if (left) l += d.X;
        if (right) rr += d.X;
        if (top) t += d.Y;
        if (bottom) b += d.Y;
        if (rr - l < 2) { if (left) l = rr - 2; else rr = l + 2; }
        if (b - t < 2) { if (top) t = b - 2; else b = t + 2; }
        if (keepRatio && h is 0 or 2 or 4 or 6 && r.Width > 0 && r.Height > 0)
        {
            double sx = (rr - l) / r.Width, sy = (b - t) / r.Height, s = Math.Max(sx, sy);
            double nw = r.Width * s, nh = r.Height * s;
            if (left) l = rr - nw; else rr = l + nw;
            if (top) t = b - nh; else b = t + nh;
        }
        var lc = new Vector((l + rr) / 2, (t + b) / 2);
        var ra = angle * Math.PI / 180;
        var shift = new Vector(lc.X * Math.Cos(ra) - lc.Y * Math.Sin(ra), lc.X * Math.Sin(ra) + lc.Y * Math.Cos(ra));
        var c = new Point(r.X + r.Width / 2, r.Y + r.Height / 2) + shift;
        double w = rr - l, hh = b - t;
        return new Rect(c.X - w / 2, c.Y - hh / 2, w, hh);
    }

    /// <summary>
    /// A picture's box after dragging resize handle h by the mouse, the opposite handle fixed: corners keep the proportions
    /// (the drag projected on the diagonal, so moving in either direction counts), sides stretch one dimension. The rotated
    /// bounding box stays within maxBoxWidth.
    /// </summary>
    public static Rect ResizePicture(Rect r, double angle, int h, Vector delta, double maxBoxWidth)
    {
        const double maxSide = 2112; // 22", Word's limit
        double a = angle * Math.PI / 180, cos = Math.Cos(a), sin = Math.Sin(a), w = r.Width, ht = r.Height;
        var d = new Vector(delta.X * cos + delta.Y * sin, -delta.X * sin + delta.Y * cos); // in the picture's own axes
        int dx = h is 0 or 6 or 7 ? -1 : h is 2 or 3 or 4 ? 1 : 0, dy = h is 0 or 1 or 2 ? -1 : h is 4 or 5 or 6 ? 1 : 0;
        double nw = w, nh = ht;
        if (dx != 0 && dy != 0)
        {
            var s = 1 + (d.X * dx * w + d.Y * dy * ht) / (w * w + ht * ht);
            var min = Math.Min(1, Math.Max(16 / Math.Max(w, ht), 4 / Math.Min(w, ht)));
            s = Math.Clamp(s, min, Math.Max(1, maxSide / Math.Max(w, ht)));
            nw = w * s;
            nh = ht * s;
        }
        else if (dx != 0)
        {
            nw = Math.Clamp(w + dx * d.X, Math.Min(8, w), Math.Max(maxSide, w));
            var room = Math.Abs(cos) < 1e-6 ? double.PositiveInfinity : (maxBoxWidth - ht * Math.Abs(sin)) / Math.Abs(cos);
            if (room >= 8) nw = Math.Min(nw, room);
        }
        else
        {
            nh = Math.Clamp(ht + dy * d.Y, Math.Min(8, ht), Math.Max(maxSide, ht));
            var room = Math.Abs(sin) < 1e-6 ? double.PositiveInfinity : (maxBoxWidth - w * Math.Abs(cos)) / Math.Abs(sin);
            if (room >= 8) nh = Math.Min(nh, room);
        }
        (nw, nh) = PictureLayouts.FitWidth(nw, nh, angle, maxBoxWidth);
        double lx = dx * (nw - w) / 2, ly = dy * (nh - ht) / 2; // how far the center moves (own axes)
        var c = new Point(r.X + w / 2 + lx * cos - ly * sin, r.Y + ht / 2 + lx * sin + ly * cos);
        return new Rect(c.X - nw / 2, c.Y - nh / 2, nw, nh);
    }

    /// <summary>15° steps for a line from a to b (Shift).</summary>
    public static Point SnapLine(Point a, Point b)
    {
        var v = b - a;
        var len = v.Length;
        var ang = Math.Round(Math.Atan2(v.Y, v.X) / (Math.PI / 12)) * (Math.PI / 12);
        return a + new Vector(Math.Cos(ang) * len, Math.Sin(ang) * len);
    }

    public static double RotationAt(Point center, Point p, bool snap)
    {
        var deg = Math.Atan2(p.Y - center.Y, p.X - center.X) * 180 / Math.PI + 90;
        if (snap) deg = Math.Round(deg / 15) * 15;
        return (deg % 360 + 360) % 360;
    }

    #endregion

    #region Rendering

    protected override void OnRender(DrawingContext dc)
    {
        if (_drawing && _drawDown) DrawRubberBand(dc);
        if (_sel == null || _drawing) return;
        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        if (_sel.IsPicture) { DrawPictureChrome(dc, shift); return; }
        if (_drag >= 0) DrawGhost(dc, shift);
        if (_sel.IsLine)
        {
            Handle(dc, _sel.LineStart);
            Handle(dc, _sel.LineEnd);
        }
        else
        {
            var r = _sel.Rect;
            var c = Center;
            dc.PushTransform(new RotateTransform(_sel.Angle, c.X, c.Y));
            dc.DrawRectangle(null, FramePen, r);
            dc.DrawLine(FramePen, new Point(c.X, r.Top), new Point(c.X, r.Top - RotateGap + HandleR));
            dc.Pop();
            var hp = HandlePoints(r, _sel.Angle);
            for (int i = 0; i < 8; i++)
            {
                if (HasHandle(r, i)) Handle(dc, hp[i]);
            }
            RotateHandle(dc, hp[8]);
        }
        foreach (var a in _sel.Adjust)
        {
            var d = new StreamGeometry();
            using (var g = d.Open())
            {
                g.BeginFigure(new Point(a.X, a.Y - 5), true, true);
                g.PolyLineTo(new[] { new Point(a.X + 5, a.Y), new Point(a.X, a.Y + 5), new Point(a.X - 5, a.Y) }, true, true);
            }
            d.Freeze();
            dc.DrawGeometry(AdjustFill, AdjustPen, d);
        }
    }

    /// <summary>The rotation handle: a circular arrow.</summary>
    private static void RotateHandle(DrawingContext dc, Point rp)
    {
        dc.DrawEllipse(Brushes.White, HandlePen, rp, 6, 6);
        var arc = new StreamGeometry();
        using (var g = arc.Open())
        {
            g.BeginFigure(new Point(rp.X + 3.2, rp.Y - 1.5), false, false);
            g.ArcTo(new Point(rp.X - 1.5, rp.Y - 3.2), new Size(3.5, 3.5), 0, true, SweepDirection.Clockwise, true, false);
        }
        arc.Freeze();
        dc.DrawGeometry(null, FramePen, arc);
    }

    /// <summary>A picture's frame and handles; while a handle is dragged, around the see-through picture as it will be.</summary>
    private void DrawPictureChrome(DrawingContext dc, bool shift)
    {
        var (r, angle) = (_sel.Rect, _sel.Angle);
        var k = _sel.ChromeScale;
        if (PicturePreview(shift) is { } preview)
        {
            (r, angle) = preview;
            dc.PushOpacity(0.55);
            _sel.DrawPreview?.Invoke(dc, r, angle);
            dc.Pop();
        }
        var pen = k > 1 ? FrozenPen(new Pen(Accent, k)) : FramePen;
        var hp = HandlePoints(r, angle, k);
        var frame = new StreamGeometry();
        using (var g = frame.Open())
        {
            g.BeginFigure(hp[0], false, true);
            g.PolyLineTo(new[] { hp[2], hp[4], hp[6] }, true, true);
        }
        frame.Freeze();
        dc.DrawGeometry(null, pen, frame);
        if (_sel.Locked) return;
        dc.DrawLine(pen, hp[1], hp[8]);
        for (int i = 0; i < hp.Length; i++)
        {
            if (!HasHandle(r, i)) continue;
            dc.PushTransform(new ScaleTransform(k, k, hp[i].X, hp[i].Y));
            if (i == 8) RotateHandle(dc, hp[i]);
            else Handle(dc, hp[i]);
            dc.Pop();
        }
    }

    /// <summary>The picture's box (unrotated) and angle as dragged so far; null when no handle was dragged (a click).</summary>
    public (Rect Rect, double Angle)? PicturePreview(bool shift)
    {
        if (_sel is not { IsPicture: true } || _drag is < 0 or > 8 || (_current - _start).Length < 2 / _sel.Zoom) return null;
        if (_drag < 8) return (ResizePicture(_sel.Rect, _sel.Angle, _drag, _current - _start, _sel.MaxBoxWidth), _sel.Angle);
        // Turned by as much as the mouse went around the center (no jump to where the handle was grabbed).
        var angle = _sel.Angle + RotationAt(Center, _current, false) - RotationAt(Center, _start, false);
        if (shift) angle = Math.Round(angle / 15) * 15;
        angle = (angle % 360 + 360) % 360;
        var (w, h) = PictureLayouts.FitWidth(_sel.Rect.Width, _sel.Rect.Height, angle, _sel.MaxBoxWidth);
        return (new Rect(Center.X - w / 2, Center.Y - h / 2, w, h), angle);
    }

    private static void Handle(DrawingContext dc, Point p) => dc.DrawEllipse(Brushes.White, HandlePen, p, HandleR, HandleR);

    private void DrawRubberBand(DrawingContext dc)
    {
        if (_scribble)
        {
            if (_scribblePoints.Count < 2) return;
            var g = new StreamGeometry();
            using (var c = g.Open())
            {
                c.BeginFigure(_scribblePoints[0], false, false);
                c.PolyLineTo(_scribblePoints.Skip(1).ToList(), true, true);
            }
            g.Freeze();
            dc.DrawGeometry(null, FramePen, g);
            return;
        }
        var end = DrawEnd(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
        if (_drawLine) dc.DrawLine(GhostPen, _start, end);
        else dc.DrawRectangle(null, GhostPen, new Rect(_start, end));
    }

    /// <summary>The drawing's end point with Shift applied (square box / 15° line).</summary>
    private Point DrawEnd(bool shift)
    {
        if (!shift) return _current;
        if (_drawLine) return SnapLine(_start, _current);
        var v = _current - _start;
        var s = Math.Max(Math.Abs(v.X), Math.Abs(v.Y));
        return _start + new Vector(Math.Sign(v.X == 0 ? 1 : v.X) * s, Math.Sign(v.Y == 0 ? 1 : v.Y) * s);
    }

    private void DrawGhost(DrawingContext dc, bool shift)
    {
        var delta = _current - _start;
        if (_drag is >= 0 and < 8)
        {
            var r = ResizeBox(_sel.Rect, _sel.Angle, _drag, delta, shift);
            var c = new Point(r.X + r.Width / 2, r.Y + r.Height / 2);
            dc.PushTransform(new RotateTransform(_sel.Angle, c.X, c.Y));
            dc.DrawRectangle(null, GhostPen, r);
            dc.Pop();
        }
        else if (_drag == 8)
        {
            var c = Center;
            dc.PushTransform(new RotateTransform(RotationAt(c, _current, shift), c.X, c.Y));
            dc.DrawRectangle(null, GhostPen, _sel.Rect);
            dc.Pop();
        }
        else if (_drag >= 10 && _drag < 20)
        {
            if (AdjustPreview?.Invoke(_drag - 10, _current) is Geometry g) dc.DrawGeometry(null, GhostPen, g);
        }
        else if (_drag is 20 or 21)
        {
            var (a, b) = LineDrag(shift);
            dc.DrawLine(GhostPen, a, b);
        }
    }

    private (Point Start, Point End) LineDrag(bool shift)
    {
        if (_drag == 20) return (shift ? SnapLine(_sel.LineEnd, _current) : _current, _sel.LineEnd);
        return (_sel.LineStart, shift ? SnapLine(_sel.LineStart, _current) : _current);
    }

    #endregion

    #region Mouse

    protected override HitTestResult HitTestCore(PointHitTestParameters hit)
    {
        if (_drawing || _drag >= 0 || HandleAt(hit.HitPoint) >= 0) return new PointHitTestResult(this, hit.HitPoint);
        return null;
    }

    protected override void OnQueryCursor(QueryCursorEventArgs e)
    {
        if (_drawing) { e.Cursor = Cursors.Cross; e.Handled = true; return; }
        var h = _drag >= 0 ? _drag : HandleAt(e.GetPosition(this));
        if (h < 0) return;
        e.Cursor = CursorFor(h, _sel?.Angle ?? 0);
        e.Handled = true;
    }

    /// <summary>
    /// The cursor of a handle: a resize handle's direction on screen, turned with the object. (Flips mirror the content
    /// inside the frame, not the frame, so they don't change it.)
    /// </summary>
    public static Cursor CursorFor(int h, double angle)
    {
        if (h == 8) return Cursors.Hand;
        if (h is < 0 or > 8) return Cursors.Arrow;
        var dirs = new[] { 135.0, 90, 45, 0, 135, 90, 45, 0 };
        var d = ((dirs[h] - angle) % 180 + 180) % 180;
        return d < 22.5 || d >= 157.5 ? Cursors.SizeWE : d < 67.5 ? Cursors.SizeNESW : d < 112.5 ? Cursors.SizeNS : Cursors.SizeNWSE;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        var p = e.GetPosition(this);
        if (_drawing)
        {
            _drawDown = true;
            _start = _current = p;
            _scribblePoints.Clear();
            _scribblePoints.Add(p);
            CaptureMouse();
            e.Handled = true;
            return;
        }
        if (BeginDrag(p)) e.Handled = true;
    }

    /// <summary>Mouse down at a point: starts dragging the handle there (false: none).</summary>
    public bool BeginDrag(Point p)
    {
        var h = HandleAt(p);
        if (h < 0) return false;
        _drag = h;
        _start = _current = p;
        CaptureMouse();
        InvalidateVisual();
        return true;
    }

    /// <summary>The mouse moved to a point while a handle is dragged.</summary>
    public void DragTo(Point p)
    {
        _current = p;
        InvalidateVisual();
    }

    /// <summary>Ends a handle drag without a change (Esc, lost mouse capture).</summary>
    public void CancelDrag()
    {
        if (_drag < 0) return;
        _drag = -1;
        if (IsMouseCaptured) ReleaseMouseCapture();
        ApplyPending();
        InvalidateVisual();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (!IsMouseCaptured) return;
        DragTo(e.GetPosition(this));
        if (_drawing && _scribble && _drawDown && (_current - _scribblePoints[^1]).Length >= 2) _scribblePoints.Add(_current);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (!IsMouseCaptured) return;
        _current = e.GetPosition(this);
        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        e.Handled = true;
        if (_drawing)
        {
            ReleaseMouseCapture();
            var scribble = _scribble;
            var pts = _scribblePoints.ToList();
            var start = _start;
            var end = (_current - _start).Length < 3 ? _start : DrawEnd(shift);
            CancelDraw();
            if (scribble && pts.Count >= 2) ScribbleCompleted?.Invoke(pts);
            else if (!scribble) DrawCompleted?.Invoke(start, end);
            return;
        }
        Finish(shift);
    }

    /// <summary>Ends a handle drag at the current point (also used by the self-test).</summary>
    public void Finish(bool shift)
    {
        var h = _drag;
        var picture = PicturePreview(shift);
        _drag = -1; // before the capture goes: losing it during a drag cancels
        if (IsMouseCaptured) ReleaseMouseCapture();
        ApplyPending();
        InvalidateVisual();
        if (h < 0 || _sel == null) return;
        if (_sel.IsPicture)
        {
            if (picture is not { } p) return;
            if (h == 8) Rotated?.Invoke(p.Angle);
            else Resized?.Invoke(p.Rect);
            return;
        }
        if ((_current - _start).Length < 1) return;
        if (h < 8) Resized?.Invoke(ResizeBox(_sel.Rect, _sel.Angle, h, _current - _start, shift));
        else if (h == 8) Rotated?.Invoke(RotationAt(Center, _current, shift));
        else if (h < 20) Adjusted?.Invoke(h - 10, _current);
        else
        {
            _drag = h;
            var (a, b) = LineDrag(shift);
            _drag = -1;
            LineMoved?.Invoke(a, b);
        }
    }

    /// <summary>Simulated drag of a handle (self-test): handle index as in HandleAt, from its position to a point.</summary>
    public void SimulateDrag(int handle, Point from, Point to, bool shift = false)
    {
        _drag = handle;
        _start = from;
        _current = to;
        Finish(shift);
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        CancelDrag();
        if (_drawDown) { _drawDown = false; InvalidateVisual(); }
    }

    #endregion

    private static Brush Frozen(Brush b) { b.Freeze(); return b; }
    private static Pen FrozenPen(Pen p) { p.Freeze(); return p; }
}
