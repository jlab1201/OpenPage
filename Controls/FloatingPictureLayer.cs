using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using OpenPage.Document;
using OpenPage.Document.Shapes;
using OpenPage.Services;

namespace OpenPage.Controls;

/// <summary>A behind-text or in-front-of-text picture as drawn: its Image (in the text, invisible), rectangle and layout.</summary>
public sealed record FloatingPicture(Image Image, ImageSource Source, Rect Rect, PictureLayoutInfo Layout, int PageIndex, Rect PageRect);

/*
 * Pictures that left the text flow (PictureLayout.cs), drawn in the page view (MainWindow.PictureLayout.cs):
 *  - Behind: between the white pages (PageBack) and the transparent editor: text is drawn over them. Not hit-testable;
 *    a click where there is no text (or Ctrl+click) selects them (MainWindow.PictureLayout.cs).
 *  - Front: above the editor and the page margins. Its pictures can be clicked and dragged. It also draws the selection
 *    chrome of the selected picture: frame, corner handles (behind / in front pictures; in line and wrapped pictures
 *    keep ImageResizeAdorner) and Word's Layout Options button next to the top-right corner.
 * Coordinates are the layer's own, which are the Editor's (same origin in the page host).
 * Floating objects: the items are pictures or shapes (Document/Shapes: ShapeElement derives from Image), drawn by
 * DrawObject; for a selected shape this layer keeps the drag area and the Layout Options button while ShapeEditLayer
 * draws the frame and the shape handles (resize, rotate, adjust).
 * Move handle (MoveHandle.cs): the selected object - picture or shape, in line, wrapped or floating - and an object under
 * the mouse (SetHover, from MainWindow.PictureDrag.cs) get the four-way arrow square outside the top-left corner of their
 * bounding box. Pressing it raises MoveHandleDown (MainWindow selects the object, then starts this layer's drag for a
 * behind / in-front object - BeginMove - or the in-text picture drag otherwise). The move cursor shows over the handle
 * and over floating objects.
 */
public sealed class FloatingPictureLayer : FrameworkElement
{
    private static readonly Brush Accent = Freeze(new SolidColorBrush(Color.FromRgb(0x0F, 0x76, 0x6E)));
    private static readonly Pen FramePen = FreezePen(new Pen(Accent, 1));
    private readonly VisualCollection _children;
    private readonly bool _front;
    private IReadOnlyList<FloatingPicture> _items = Array.Empty<FloatingPicture>();
    private readonly Thumb[] _thumbs = new Thumb[4];
    private readonly Button _optionsButton;
    private Rect? _selection;          // selected picture (layer coordinates)
    private bool _selectionFloats;     // behind / in front: draggable, handles drawn here
    private bool _selectionShape;      // a shape: ShapeEditLayer draws its frame and handles
    private FloatingPicture _dragItem;
    private Point _dragStart;
    private Vector _dragDelta;
    private bool _dragging;
    private Rect _resizeRect;
    private double _ratio;
    private readonly Border _moveHandle;
    private Image _hoverImage;          // object under the mouse (its move handle shows when it isn't the selected one)
    private Rect _hoverBounds;

    /// <summary>The move handle was pressed: the object it belongs to (selected or hovered).</summary>
    public event Action<Image, MouseButtonEventArgs> MoveHandleDown;

    /// <summary>Mouse down on a picture of this layer (or on the selected picture's frame): the picture.</summary>
    public event Action<Image, MouseButtonEventArgs> PictureMouseDown;

    /// <summary>A drag of the selected floating picture ended: the picture and the move (layer units).</summary>
    public event Action<Image, Vector> PictureMoved;

    /// <summary>A corner drag ended: the new rectangle of the selected floating picture.</summary>
    public event Action<Rect> PictureResized;

    /// <summary>The Layout Options button was clicked (the button, for placing a popup).</summary>
    public event Action<FrameworkElement> LayoutOptionsClick;

    /// <summary>The picture whose chrome is shown (null = none).</summary>
    public Image SelectedImage { get; private set; }

    public IReadOnlyList<FloatingPicture> Items => _items;

    public FloatingPictureLayer(bool front)
    {
        _front = front;
        _children = new VisualCollection(this);
        IsHitTestVisible = front;
        SnapsToDevicePixels = true;
        if (!front) return;
        var cursors = new[] { Cursors.SizeNWSE, Cursors.SizeNESW, Cursors.SizeNESW, Cursors.SizeNWSE };
        for (int i = 0; i < 4; i++)
        {
            int corner = i;
            var t = new Thumb { Width = 9, Height = 9, Cursor = cursors[i], Template = HandleTemplate(), Visibility = Visibility.Collapsed };
            t.DragStarted += (_, _) => { _resizeRect = _selection ?? Rect.Empty; _ratio = _resizeRect.Height / Math.Max(1, _resizeRect.Width); };
            t.DragDelta += (_, e) => ResizeDrag(corner, e.HorizontalChange);
            t.DragCompleted += (_, _) => { if (_selection is Rect r && SelectedImage != null) PictureResized?.Invoke(r); };
            _thumbs[i] = t;
            _children.Add(t);
        }
        _optionsButton = new Button
        {
            Width = 24, Height = 24, Focusable = false, Visibility = Visibility.Collapsed, ToolTip = "Layout Options",
            Cursor = Cursors.Arrow, Padding = new Thickness(0),
            Content = new Image { Source = PictureIcons.Wrap(PictureWrap.Square), Width = 16, Height = 16 },
        };
        _optionsButton.Bind(Control.BackgroundProperty, "PaneBackground").Bind(Control.BorderBrushProperty, "InputBorder"); // theme (Services/Theme.cs)
        _optionsButton.Click += (_, _) => LayoutOptionsClick?.Invoke(_optionsButton);
        _children.Add(_optionsButton);
        _moveHandle = MoveHandle.Create("Drag to move", MoveHandle.Size);
        _moveHandle.Visibility = Visibility.Collapsed;
        _moveHandle.MouseLeftButtonDown += (_, e) =>
        {
            if (HandleTarget is not Image img) return;
            e.Handled = true;
            MoveHandleDown?.Invoke(img, e);
        };
        _children.Add(_moveHandle);
    }

    public Button LayoutOptionsButton => _optionsButton;

    /// <summary>The move handle's square (self-test; null when hidden), layer coordinates.</summary>
    public Rect? MoveHandleRect => _moveHandle?.Visibility == Visibility.Visible && HandleBounds is Rect b
        ? new Rect(MoveHandle.PositionFor(DragOffset(b)), new Size(MoveHandle.Size, MoveHandle.Size)) : null;

    /// <summary>The object the move handle belongs to: the hovered one, else the selected one.</summary>
    public Image HandleTarget => _hoverImage ?? (_selection != null ? SelectedImage : null);

    /// <summary>The handle's element (self-test input).</summary>
    public FrameworkElement MoveHandleElement => _moveHandle;

    // (an in-text picture's selection rectangle is already its box as drawn; a floating one's is unrotated)
    private Rect? HandleBounds => _hoverImage != null ? _hoverBounds : _selection is Rect s && SelectedImage != null ? (_selectionFloats ? BoundsOf(SelectedImage, s) : s) : null;

    private Rect DragOffset(Rect b)
    {
        if (_dragging && _dragItem != null && ReferenceEquals(_dragItem.Image, HandleTarget)) b.Offset(_dragDelta);
        return b;
    }

    /// <summary>An object's bounding box as drawn (its rotation applied), layer coordinates.</summary>
    public static Rect BoundsOf(Image img, Rect rect)
    {
        var t = PictureLayouts.TransformAround(PictureLayouts.LayoutOf(img), rect);
        return t != null ? t.TransformBounds(rect) : rect;
    }

    /// <summary>Shows the move handle for an object under the mouse (bounds: its box as drawn); null hides it.</summary>
    public void SetHover(Image image, Rect? bounds)
    {
        if (!_front || _dragging) return;
        if (image != null && ReferenceEquals(image, SelectedImage)) image = null; // the selection's handle already shows
        if (ReferenceEquals(image, _hoverImage) && (image == null || bounds == _hoverBounds)) return;
        _hoverImage = bounds == null ? null : image;
        _hoverBounds = bounds ?? Rect.Empty;
        UpdateMoveHandle();
    }

    public Image HoverImage => _hoverImage;

    /// <summary>True while a point is on the hovered object or on its way to the handle (keeps the hover).</summary>
    public bool KeepsHover(Point p)
    {
        if (_hoverImage == null) return false;
        var b = _hoverBounds;
        var area = new Rect(b.Left - MoveHandle.Size - MoveHandle.Gap - 3, b.Top - MoveHandle.Size - MoveHandle.Gap - 3,
                            b.Width + MoveHandle.Size + MoveHandle.Gap + 3, b.Height + MoveHandle.Size + MoveHandle.Gap + 3);
        return area.Contains(p);
    }

    private void UpdateMoveHandle()
    {
        if (_moveHandle == null) return;
        _moveHandle.Visibility = HandleTarget != null && HandleBounds != null ? Visibility.Visible : Visibility.Collapsed;
        InvalidateArrange();
    }

    /// <summary>Starts dragging a behind / in-front object from a point (the move handle was pressed; mouse captured here).</summary>
    public void BeginMove(Image img, Point start)
    {
        if (!_front || img == null) return;
        var item = _items.FirstOrDefault(i => ReferenceEquals(i.Image, img));
        if (item == null && ReferenceEquals(img, SelectedImage) && _selection is Rect s)
            item = new FloatingPicture(img, null, s, PictureLayouts.LayoutOf(img), -1, Rect.Empty); // a behind-text one (drawn by the other layer)
        if (item == null) return;
        _hoverImage = null;
        UpdateMoveHandle();
        _dragItem = item;
        _dragStart = start;
        _dragDelta = default;
        CaptureMouse();
    }

    public void SetItems(IReadOnlyList<FloatingPicture> items)
    {
        _items = items ?? Array.Empty<FloatingPicture>();
        InvalidateVisual();
    }

    /// <summary>Shows the chrome around the selected picture (rect in layer coordinates; null hides it).</summary>
    public void SetSelection(Image image, Rect? rect, bool floats, PictureWrap wrap)
    {
        if (!_front) return;
        if (_dragging) return;
        SelectedImage = rect == null ? null : image;
        _selection = rect;
        _selectionFloats = floats && rect != null;
        _selectionShape = image is ShapeElement && rect != null;
        foreach (var t in _thumbs) t.Visibility = _selectionFloats && !_selectionShape ? Visibility.Visible : Visibility.Collapsed;
        _optionsButton.Visibility = rect != null ? Visibility.Visible : Visibility.Collapsed;
        if (_optionsButton.Content is Image icon) icon.Source = PictureIcons.Wrap(wrap);
        if (_hoverImage != null && ReferenceEquals(_hoverImage, SelectedImage)) _hoverImage = null;
        UpdateMoveHandle();
        InvalidateArrange();
        InvalidateVisual();
    }

    protected override int VisualChildrenCount => _children.Count;
    protected override Visual GetVisualChild(int index) => _children[index];

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (UIElement c in _children) c.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return new Size(0, 0);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (!_front) return finalSize;
        var r = _selection ?? new Rect(0, 0, 0, 0);
        if (_dragging) r.Offset(_dragDelta);
        double s = 4.5;
        _thumbs[0].Arrange(new Rect(r.Left - s, r.Top - s, 9, 9));
        _thumbs[1].Arrange(new Rect(r.Right - s, r.Top - s, 9, 9));
        _thumbs[2].Arrange(new Rect(r.Left - s, r.Bottom - s, 9, 9));
        _thumbs[3].Arrange(new Rect(r.Right - s, r.Bottom - s, 9, 9));
        _optionsButton.Arrange(new Rect(r.Right + 8, r.Top, 24, 24));
        if (HandleBounds is Rect hb) _moveHandle.Arrange(new Rect(MoveHandle.PositionFor(DragOffset(hb)), new Size(MoveHandle.Size, MoveHandle.Size)));
        else _moveHandle.Arrange(new Rect(0, 0, 0, 0));
        return finalSize;
    }

    protected override void OnQueryCursor(QueryCursorEventArgs e)
    {
        // The move cursor over floating objects (the handles keep their own cursors).
        if (_front && (_dragging || e.OriginalSource == this && (ItemAt(e.GetPosition(this)) != null || _selection is Rect s && _selectionFloats && s.Contains(e.GetPosition(this)))))
        {
            e.Cursor = Cursors.SizeAll;
            e.Handled = true;
            return;
        }
        base.OnQueryCursor(e);
    }

    protected override void OnRender(DrawingContext dc)
    {
        foreach (var item in _items) DrawObject(dc, item.Image, item.Source, item.Rect, item.Layout);
        if (!_front || _selection is not Rect sel) return;
        if (_dragging)
        {
            sel.Offset(_dragDelta);
            if (_dragItem != null) { dc.PushOpacity(0.5); DrawObject(dc, _dragItem.Image, _dragItem.Source, sel, _dragItem.Layout); dc.Pop(); }
        }
        // A transparent fill makes the whole selected floating picture draggable (also when it lies behind the text).
        dc.DrawRectangle(_selectionFloats ? Brushes.Transparent : null, _selectionShape && !_dragging ? null : FramePen, sel);
    }

    /// <summary>Draws a floating object: a shape (Document/Shapes) or a picture, with its rotation / flips (also for printing).</summary>
    public static void DrawObject(DrawingContext dc, Image img, ImageSource source, Rect rect, PictureLayoutInfo layout)
    {
        if (img is not ShapeElement { Shape: ShapeInfo s } shape) { DrawPicture(dc, source, rect, layout); return; }
        if (rect.IsEmpty) return;
        var t = PictureLayouts.TransformAround(layout, rect);
        if (t != null) dc.PushTransform(t);
        ShapeRenderer.Draw(dc, shape.HideText ? s with { Text = ShapeText.Empty } : s, rect, layout?.FlipH == true, layout?.FlipV == true);
        if (t != null) dc.Pop();
    }

    /// <summary>Draws a picture with its rotation / flips (also used for printing).</summary>
    public static void DrawPicture(DrawingContext dc, ImageSource source, Rect rect, PictureLayoutInfo layout)
    {
        if (source == null || rect.IsEmpty) return;
        var t = PictureLayouts.TransformAround(layout, rect);
        if (t != null) dc.PushTransform(t);
        dc.DrawImage(source, rect);
        if (t != null) dc.Pop();
    }

    #region Mouse

    private FloatingPicture ItemAt(Point p) => _items.Where(i => i.Rect.Contains(p)).OrderByDescending(i => i.Layout.RelativeHeight).FirstOrDefault();

    protected override HitTestResult HitTestCore(PointHitTestParameters hit)
    {
        if (!_front) return null;
        var p = hit.HitPoint;
        if (_selection is Rect s && _selectionFloats && s.Contains(p) || ItemAt(p) != null) return new PointHitTestResult(this, p);
        return null;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        var p = e.GetPosition(this);
        var item = ItemAt(p);
        // Clicking inside the selected picture (also one lying behind the text) starts a move.
        if (_selection is Rect s && _selectionFloats && s.Contains(p) && SelectedImage != null
            && (item == null || ReferenceEquals(item.Image, SelectedImage) || item.Layout.RelativeHeight <= RelativeHeightOf(SelectedImage)))
            item = _items.FirstOrDefault(i => ReferenceEquals(i.Image, SelectedImage)) ?? new FloatingPicture(SelectedImage, null, s, PictureLayouts.LayoutOf(SelectedImage), -1, Rect.Empty);
        if (item == null) return;
        PictureMouseDown?.Invoke(item.Image, e);
        e.Handled = true;
        if (e.ClickCount > 1) return;
        _dragItem = item;
        _dragStart = p;
        _dragDelta = default;
        CaptureMouse();
    }

    private uint RelativeHeightOf(Image img) => PictureLayouts.LayoutOf(img).RelativeHeight;

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_dragItem == null || !IsMouseCaptured) { base.OnMouseMove(e); return; }
        var d = e.GetPosition(this) - _dragStart;
        if (!_dragging && Math.Abs(d.X) + Math.Abs(d.Y) < 3) return;
        _dragging = true;
        _dragDelta = d;
        Cursor = Cursors.SizeAll;
        InvalidateArrange();
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_dragItem == null) return;
        FinishDrag();
        e.Handled = true;
    }

    /// <summary>Self-test: ends a drag begun with BeginMove as if the mouse had moved by delta (layer units).</summary>
    public bool SimulateDragEnd(Vector delta)
    {
        if (_dragItem == null) return false;
        _dragging = delta.Length >= 1;
        _dragDelta = delta;
        FinishDrag();
        return true;
    }

    public bool IsMoving => _dragItem != null;

    private void FinishDrag()
    {
        var item = _dragItem;
        var moved = _dragging ? _dragDelta : default;
        _dragItem = null;
        _dragging = false;
        _dragDelta = default;
        Cursor = null;
        if (IsMouseCaptured) ReleaseMouseCapture();
        InvalidateArrange();
        InvalidateVisual();
        if (moved.Length >= 1) PictureMoved?.Invoke(item.Image, moved);
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_dragItem == null) return;
        _dragItem = null;
        _dragging = false;
        _dragDelta = default;
        Cursor = null;
        InvalidateArrange();
        InvalidateVisual();
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        var item = ItemAt(e.GetPosition(this));
        if (item == null && _selection is Rect s && _selectionFloats && s.Contains(e.GetPosition(this)))
            item = _items.FirstOrDefault(i => ReferenceEquals(i.Image, SelectedImage));
        if (item == null) return;
        PictureMouseDown?.Invoke(item.Image, e);
        e.Handled = true;
    }

    private void ResizeDrag(int corner, double dx)
    {
        if (_resizeRect.IsEmpty || _selection is not Rect) return;
        // Proportions are kept; the opposite corner stays put.
        var sign = corner is 1 or 3 ? 1 : -1;
        var cur = _selection.Value;
        var w = Math.Clamp(cur.Width + sign * dx, 8, 4000);
        var h = Math.Max(4, w * _ratio);
        double x = corner is 1 or 3 ? cur.Left : cur.Right - w;
        double y = corner is 2 or 3 ? cur.Top : cur.Bottom - h;
        _selection = new Rect(x, y, w, h);
        InvalidateArrange();
        InvalidateVisual();
    }

    #endregion

    private static ControlTemplate _template;

    private static ControlTemplate HandleTemplate()
    {
        if (_template != null) return _template;
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.BackgroundProperty, Brushes.White);
        border.SetValue(Border.BorderBrushProperty, Accent);
        border.SetValue(Border.BorderThicknessProperty, new Thickness(1.2));
        _template = new ControlTemplate(typeof(Thumb)) { VisualTree = border };
        return _template;
    }

    private static Brush Freeze(Brush b) { b.Freeze(); return b; }
    private static Pen FreezePen(Pen p) { p.Freeze(); return p; }
}

/// <summary>Word-like icons for the wrap styles, positions, z-order and rotation commands (vector, frozen).</summary>
public static class PictureIcons
{
    // Theme colors (Themes/*.xaml Icon* keys): the icons are built for the theme in effect and cached per theme.
    private static Brush Text => Services.Theme.Brush("IconLineBrush");
    private static Brush Pic => Services.Theme.Brush("IconPictureBrush");
    private static Brush PicLight => Frozen(Color.FromArgb(0x90, Services.Theme.Color("IconPictureBrush").R, Services.Theme.Color("IconPictureBrush").G, Services.Theme.Color("IconPictureBrush").B));
    private static Brush Paper => Services.Theme.Brush("IconPaperBrush");
    private static Brush Muted => Services.Theme.Brush("IconMutedBrush");
    private static readonly Dictionary<string, DrawingImage> Cache = new();

    private static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

    private static DrawingImage Build(string key, Action<DrawingGroup> draw)
    {
        key = (Services.Theme.IsDark ? "dark:" : "light:") + key;
        if (Cache.TryGetValue(key, out var img)) return img;
        var g = new DrawingGroup();
        // A fixed 32x32 canvas so every icon has the same size.
        g.Children.Add(new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, 32, 32))));
        draw(g);
        g.Freeze();
        img = new DrawingImage(g);
        img.Freeze();
        return Cache[key] = img;
    }

    private static void Lines(DrawingGroup g, double y0, double y1, Func<double, (double, double)[]> spans)
    {
        for (double y = y0; y <= y1; y += 4)
            foreach (var (a, b) in spans(y))
                if (b - a > 0.5) g.Children.Add(new GeometryDrawing(Text, null, new RectangleGeometry(new Rect(a, y, b - a, 1.6))));
    }

    private static void Box(DrawingGroup g, Rect r, Brush b = null) => g.Children.Add(new GeometryDrawing(b ?? Pic, null, new RectangleGeometry(r)));

    public static DrawingImage Wrap(PictureWrap wrap) => wrap switch
    {
        PictureWrap.Inline => Build("inline", g =>
        {
            Lines(g, 4, 28, y => y is >= 12 and <= 20 ? (y >= 19 ? new[] { (3.0, 11.0), (21.0, 29.0) } : Array.Empty<(double, double)>()) : new[] { (3.0, 29.0) });
            Box(g, new Rect(12, 11, 8, 10));
        }),
        PictureWrap.Square => Build("square", g =>
        {
            Lines(g, 4, 28, y => y is >= 9 and <= 23 ? new[] { (3.0, 9.0), (23.0, 29.0) } : new[] { (3.0, 29.0) });
            Box(g, new Rect(11, 10, 10, 12));
        }),
        PictureWrap.Tight or PictureWrap.Through => Build(wrap.ToString(), g =>
        {
            Lines(g, 4, 28, y => y is >= 9 and <= 23 ? new[] { (3.0, 11.0 - (y > 16 ? 0 : 1)), (21.0, 29.0) } : new[] { (3.0, 29.0) });
            var geo = Geometry.Parse(wrap == PictureWrap.Tight ? "M16,9 L22,23 L10,23 Z" : "M16,9 L22,23 L10,23 Z M14,15 L18,15 L19,18 L13,18 Z");
            g.Children.Add(new GeometryDrawing(Pic, null, geo));
        }),
        PictureWrap.TopAndBottom => Build("topbottom", g =>
        {
            Lines(g, 4, 28, y => y is >= 9 and <= 23 ? Array.Empty<(double, double)>() : new[] { (3.0, 29.0) });
            Box(g, new Rect(11, 10, 10, 12));
        }),
        PictureWrap.BehindText => Build("behind", g =>
        {
            Box(g, new Rect(9, 8, 14, 16), PicLight);
            Lines(g, 4, 28, y => new[] { (3.0, 29.0) });
        }),
        _ => Build("front", g =>
        {
            Lines(g, 4, 28, y => new[] { (3.0, 29.0) });
            Box(g, new Rect(9, 8, 14, 16));
        }),
    };

    /// <summary>Position ▾: a page with the picture at row/col (0..2).</summary>
    public static DrawingImage Position(int row, int col) => Build($"pos{row}{col}", g =>
    {
        g.Children.Add(new GeometryDrawing(Paper, new Pen(Text, 1), new RectangleGeometry(new Rect(5.5, 2.5, 21, 27))));
        double px = 8 + col * 6, py = 5 + row * 8;
        Lines(g, 6, 27, y => y >= py - 1 && y <= py + 7
            ? new[] { (8.0, px - 1), (px + 7, 24.0) }
            : new[] { (8.0, 24.0) });
        Box(g, new Rect(px, py, 6, 7));
    });

    /// <summary>Bring Forward / Send Backward family (front, forward, back, backward, frontText, behindText).</summary>
    public static DrawingImage Order(string kind) => Build("order" + kind, g =>
    {
        var back = new Rect(4, 4, 14, 14);
        var front = new Rect(14, 14, 14, 14);
        bool up = kind is "front" or "forward" or "frontText";
        var gray = Muted;
        if (kind is "frontText" or "behindText")
        {
            if (kind == "behindText") Box(g, new Rect(9, 8, 14, 16), PicLight);
            Lines(g, 6, 26, y => new[] { (3.0, 29.0) });
            if (kind == "frontText") Box(g, new Rect(9, 8, 14, 16));
            return;
        }
        if (up) { Box(g, back, gray); Box(g, front, Pic); }
        else { Box(g, front, gray); Box(g, back, Pic); }
        if (kind is "front" or "back")
            g.Children.Add(new GeometryDrawing(null, new Pen(Text, 1), new RectangleGeometry(new Rect(9.5, 9.5, 13, 13))));
    });

    public static DrawingImage Rotate(string kind) => Build("rot" + kind, g =>
    {
        var pen = new Pen(Pic, 2);
        switch (kind)
        {
            case "right":
                g.Children.Add(new GeometryDrawing(null, pen, Geometry.Parse("M8,22 A9,9 0 1 1 24,16")));
                g.Children.Add(new GeometryDrawing(Pic, null, Geometry.Parse("M20,14 L28,14 L24,20 Z")));
                break;
            case "left":
                g.Children.Add(new GeometryDrawing(null, pen, Geometry.Parse("M24,22 A9,9 0 1 0 8,16")));
                g.Children.Add(new GeometryDrawing(Pic, null, Geometry.Parse("M4,14 L12,14 L8,20 Z")));
                break;
            case "flipV":
                g.Children.Add(new GeometryDrawing(Pic, null, Geometry.Parse("M6,13 L26,13 L16,4 Z")));
                g.Children.Add(new GeometryDrawing(null, new Pen(Pic, 1.5), Geometry.Parse("M6,19 L26,19 L16,28 Z")));
                break;
            default: // flipH
                g.Children.Add(new GeometryDrawing(Pic, null, Geometry.Parse("M13,6 L13,26 L4,16 Z")));
                g.Children.Add(new GeometryDrawing(null, new Pen(Pic, 1.5), Geometry.Parse("M19,6 L19,26 L28,16 Z")));
                break;
        }
    });

    public static DrawingImage Align(string kind) => Build("align" + kind, g =>
    {
        var pen = new Pen(Text, 1.4);
        bool vertical = kind is "left" or "center" or "right";
        double guide = kind switch { "left" or "top" => 5, "right" or "bottom" => 27, _ => 16 };
        if (vertical)
        {
            g.Children.Add(new GeometryDrawing(null, pen, new LineGeometry(new Point(guide, 3), new Point(guide, 29))));
            double x1 = kind == "left" ? 6 : kind == "right" ? 26 - 16 : 8, x2 = kind == "left" ? 6 : kind == "right" ? 26 - 10 : 11;
            Box(g, new Rect(x1, 7, 16, 7));
            Box(g, new Rect(x2, 18, 10, 7));
        }
        else
        {
            g.Children.Add(new GeometryDrawing(null, pen, new LineGeometry(new Point(3, guide), new Point(29, guide))));
            double y1 = kind == "top" ? 6 : kind == "bottom" ? 26 - 16 : 8, y2 = kind == "top" ? 6 : kind == "bottom" ? 26 - 10 : 11;
            Box(g, new Rect(7, y1, 7, 16));
            Box(g, new Rect(18, y2, 7, 10));
        }
    });

    public static DrawingImage Picture(string kind) => Build("pic" + kind, g =>
    {
        g.Children.Add(new GeometryDrawing(Paper, new Pen(Text, 1.2), new RectangleGeometry(new Rect(4.5, 6.5, 23, 19))));
        g.Children.Add(new GeometryDrawing(Pic, null, Geometry.Parse("M6,24 L13,15 L18,21 L21,18 L26,24 Z")));
        g.Children.Add(new GeometryDrawing(Pic, null, new EllipseGeometry(new Point(21, 11.5), 2, 2)));
        if (kind == "reset")
            g.Children.Add(new GeometryDrawing(null, new Pen(Frozen(Color.FromRgb(0xC0, 0x30, 0x30)), 2), Geometry.Parse("M2,30 A8,8 0 1 1 12,30")));
        if (kind == "alt")
        {
            Box(g, new Rect(14, 18, 16, 12), Paper);
            g.Children.Add(new GeometryDrawing(null, new Pen(Text, 1), new RectangleGeometry(new Rect(14.5, 18.5, 15, 11))));
            Lines(g, 21, 27, y => new[] { (17.0, 27.0) });
        }
        if (kind == "size")
            g.Children.Add(new GeometryDrawing(null, new Pen(Text, 1.2), Geometry.Parse("M2,2 L2,30 M30,2 L30,30")));
    });
}
