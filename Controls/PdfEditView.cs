using System.Globalization;
using System.IO;
using Path = System.Windows.Shapes.Path;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using OpenPage.Document;
using OpenPage.Document.PdfEdit;

namespace OpenPage.Controls;

/*
 * The page view of "Edit as PDF" (MainWindow.PdfEdit.cs): the PDF's pages as bitmaps from Windows' renderer, stacked with
 * gaps and a shadow like the Word page view, and the editable text on top.
 *  - Virtualized: only the pages near the viewport have elements and bitmaps; renders run on the session's worker at the
 *    zoom × monitor DPI resolution, re-rendered 250 ms after the zoom stops changing (the old bitmap is stretched meanwhile).
 *  - Each page has an overlay in page DIPs (scaled by the zoom): hover outline (a dashed grey one with "This text can't be
 *    edited" for locked text), the selection, the in-place editor and patches that show an edit until the page's preview
 *    render (the edited one-page PDF through the same renderer) arrives.
 *  - Mouse: click a block to edit it in place (a RichTextBox in the block's font, size, colour and line pitch, with a white
 *    background over the original text; Ctrl+B / Ctrl+I and the ribbon format the selection), drag a block to move it,
 *    click empty space to finish. Add Text: the next click places a new text box. Esc finishes editing, Delete removes the
 *    selected block (MainWindow's key handling).
 *  - Inserted pictures and shapes (Insert group of the PDF tab; PdfObject in a new block's state): drawn here by each page's
 *    ObjectLayer over the preview (the preview renders leave them out; PdfEditWriter puts them in the saved file). Click to
 *    select, drag the object or its move handle (MoveHandle.cs; also shown while the mouse is over an object, and for the
 *    selected text block) to move it, drag a corner (a line: an end) to resize it (pictures keep their proportions, Shift
 *    for shapes), Delete removes it; every change is one undo step. Insert › Shapes: the next drag on a page draws the shape.
 *  - Find / Replace bar (Ctrl+F / Ctrl+H): searches every page's blocks; Replace edits the block's text.
 * The page stays white in both themes; the canvas behind follows the theme (CanvasBackground).
 */
public sealed class PdfEditView : Grid
{
    private const double TopMargin = 24, Gap = 16, Side = 24, Px = 96.0 / 72.0;

    private sealed class PageView
    {
        public int Page;
        public Border Frame;
        public Image Image;
        public Canvas Overlay;
        public Rectangle Hover, Selection, Highlight;
        public PatchLayer Patches;
        public ObjectLayer Objects;
        public Rectangle[] Handles;
        public Path Ghost;
        public Border Move;
        public Border Banner;
        public int Version = -1;
        public int PixelWidth;
        public bool Requested;
    }

    private readonly ScrollViewer _scroller = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false };
    private readonly Canvas _canvas = new() { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
    private readonly Dictionary<int, PageView> _views = new();
    private readonly Dictionary<int, (BitmapSource Bmp, int Version, int Width)> _bitmaps = new();
    private readonly HashSet<int> _textRequested = new();
    private readonly Dictionary<int, Rect> _knownBounds = new();
    private readonly Dictionary<int, List<Rect>> _stale = new();
    private readonly DispatcherTimer _zoomTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private double[] _tops = Array.Empty<double>();
    private double _zoom = 1;
    private volatile int _wantFirst, _wantLast = -1, _zoomGen;
    private int _currentPage;

    // editing
    private RichTextBox _editor;
    private int _editPage = -1, _editId = -1;
    private BlockState _editNew; // a new text box being typed
    private TextContent _editStart;
    private double _editBaselineDip, _editLeftDip;
    private bool _editWraps;
    private Point _down;
    private int _downPage = -1, _downId = -1;
    private bool _dragging, _downWord;

    // inserted pictures and shapes
    private int _hoverObject = -1;              // object under the mouse (its move handle shows)
    private int _resizeHandle = -1;             // corner 0..3 (TL, TR, BL, BR) or line end 0 / 1 being dragged
    private Rect _resizeFrom;                   // the object's rectangle (page DIPs) when the drag began
    private Point _resizeStart, _resizeEnd;     // a line's ends (page DIPs) when the drag began
    private bool _handlePress;                  // the press was on the move handle: no editing on release
    private PdfShapeKind? _drawShape;           // Insert › Shapes: the next drag on a page draws this shape
    private bool _drawDown;
    private readonly Dictionary<byte[], BitmapSource> _pictures = new(ReferenceEqualityComparer.Instance);

    /// <summary>Self-test: the pointer position (screen pixels) used instead of the mouse device's when events are raised
    /// through WPF's InputManager without the real cursor over the window.</summary>
    public Point? TestPointer { get; set; }

    private Point Pos(MouseEventArgs e, UIElement relativeTo) =>
        TestPointer is Point screen && PresentationSource.FromVisual(relativeTo) != null ? relativeTo.PointFromScreen(screen) : e.GetPosition(relativeTo);

    // find
    private readonly Border _findBar;
    private readonly TextBox _findBox = new() { Width = 180, Height = 24, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly TextBox _replaceBox = new() { Width = 180, Height = 24, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly CheckBox _matchCase = new() { Content = "Match case", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
    private readonly TextBlock _findStatus = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 4, 0), MinWidth = 70 };
    private readonly StackPanel _replaceRow;
    private (int Page, int Id, int Index, int Length)? _match;

    public PdfEditDocument Doc { get; private set; }
    public bool EditTextMode { get; set; } = true;
    public bool AddTextMode { get; set; }
    public int SelectedBlock { get; private set; } = -1;
    public bool IsEditing => _editor != null;
    public RichTextBox Editor => _editor;
    public int CurrentPage => _currentPage;
    /// <summary>Read Mode: no selecting or editing, only scrolling and zooming.</summary>
    public bool ReadOnly { get; set; }
    /// <summary>The PDF's permissions deny changes and no owner password is known (MainWindow.PdfEdit.cs): view-only - pages
    /// scroll, zoom and Find work; nothing can be selected, typed, moved, inserted, deleted or replaced. Separate from
    /// ReadOnly, which Read Mode sets and clears.</summary>
    public bool EditLocked { get; set; }
    /// <summary>Nothing may change (Read Mode or EditLocked); EditLocked also tells the user why (Message).</summary>
    private bool Locked(bool tell = true)
    {
        if (ReadOnly) return true;
        if (!EditLocked) return false;
        if (tell) Message?.Invoke(PdfPermissionLockedText);
        return true;
    }
    /// <summary>The note shown when an edit is refused by EditLocked.</summary>
    public string PdfPermissionLockedText { get; set; } = "This PDF's permissions don't allow changes.";
    /// <summary>The PDF's permissions deny copying (extracting) its content and no owner password is known: Copy, Cut and
    /// dragging text out of the inline text editor are refused (MainWindow.PdfEdit.cs sets it).</summary>
    public bool CopyLocked { get; set; }
    /// <summary>The note shown when Copy / Cut is refused by CopyLocked.</summary>
    public string PdfCopyLockedText { get; set; } = "This PDF's permissions don't allow copying its text.";
    /// <summary>Self-test: Copy / Cut attempts refused by CopyLocked.</summary>
    public int CopyRefusals { get; private set; }
    public double VerticalOffset => _scroller.VerticalOffset;
    /// <summary>Self-test: horizontal centre of the current page and of the viewport, both in viewport pixels (null when the page is not shown).</summary>
    public (double Page, double Viewport)? CenterCheck() =>
        _views.TryGetValue(_currentPage, out var v) ? (Canvas.GetLeft(v.Frame) + v.Frame.Width / 2 - _scroller.HorizontalOffset, _scroller.ViewportWidth / 2) : null;
    public double ViewportHeight => _scroller.ViewportHeight;
    public void ScrollToOffset(double y) => _scroller.ScrollToVerticalOffset(y);
    public int EditingBlock => _editId;
    /// <summary>Style for new text boxes (ribbon font settings with nothing selected).</summary>
    public RunStyle NewTextStyle { get; set; } = new("Arial", 12, false, false, Colors.Black);

    /// <summary>Selection or editing state changed (ribbon state).</summary>
    public event Action SelectionChanged;
    /// <summary>The page at the middle of the view changed.</summary>
    public event Action PageStatusChanged;
    /// <summary>Ctrl+wheel: +1 / -1.</summary>
    public event Action<int> ZoomRequested;
    /// <summary>A message for the status bar.</summary>
    public event Action<string> Message;
    /// <summary>Add Text placed its box (the ribbon toggle turns off).</summary>
    public event Action AddTextDone;

    /// <summary>Outline, fill and weight of new shapes (the PDF tab's Shape group with no shape selected).</summary>
    public PdfObject NewShapeStyle { get; set; } = new() { Fill = null, Stroke = Color.FromRgb(0x1F, 0x4E, 0x79), Thickness = 2 };
    public bool IsDrawingShape => _drawShape != null;

    public PdfEditView()
    {
        Focusable = true;
        FocusVisualStyle = null;
        _scroller.SetResourceReference(BackgroundProperty, "CanvasBackground");
        _scroller.Content = _canvas;
        Children.Add(_scroller);
        _scroller.ScrollChanged += (_, e) =>
        {
            if (e.ViewportWidthChange != 0 && Doc != null && _scroller.ViewportWidth > 0) Relayout(); // keeps the pages centered when the viewport width changes (Read Mode)
            UpdateVisible();
        };
        SizeChanged += (_, _) => { Relayout(); };
        _zoomTimer.Tick += (_, _) => { _zoomTimer.Stop(); _zoomGen++; UpdateVisible(); };
        PreviewMouseWheel += (_, e) =>
        {
            if (Keyboard.Modifiers != ModifierKeys.Control) return;
            ZoomRequested?.Invoke(e.Delta > 0 ? 1 : -1);
            e.Handled = true;
        };
        PreviewMouseDown += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject d && IsInside(d, _findBar)) return;
            if (_editor == null || !_editor.IsKeyboardFocusWithin) Focus();
        };

        // ---- find bar ----
        var close = Small("", "Close (Esc)");
        close.Click += (_, _) => HideFind();
        var next = Small("", "Find Next (Enter)");
        next.Click += (_, _) => FindNext(true);
        var prev = Small("", "Find Previous (Shift+Enter)");
        prev.Click += (_, _) => FindNext(false);
        _findBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { FindNext(Keyboard.Modifiers != ModifierKeys.Shift); e.Handled = true; }
            else if (e.Key == Key.Escape) { HideFind(); e.Handled = true; }
        };
        _findBox.TextChanged += (_, _) => { _match = null; ClearHighlight(); _findStatus.Text = ""; };
        var row1 = new StackPanel { Orientation = Orientation.Horizontal };
        row1.Children.Add(new TextBlock { Text = "Find", Width = 54, VerticalAlignment = VerticalAlignment.Center });
        row1.Children.Add(_findBox);
        row1.Children.Add(prev);
        row1.Children.Add(next);
        row1.Children.Add(_matchCase);
        row1.Children.Add(_findStatus);
        row1.Children.Add(close);
        var replace = TextButton("Replace");
        replace.Click += (_, _) => ReplaceCurrent();
        var replaceAll = TextButton("Replace All");
        replaceAll.Click += (_, _) => ReplaceAll();
        _replaceBox.KeyDown += (_, e) => { if (e.Key == Key.Escape) { HideFind(); e.Handled = true; } };
        _replaceRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
        _replaceRow.Children.Add(new TextBlock { Text = "Replace", Width = 54, VerticalAlignment = VerticalAlignment.Center });
        _replaceRow.Children.Add(_replaceBox);
        _replaceRow.Children.Add(replace);
        _replaceRow.Children.Add(replaceAll);
        var panel = new StackPanel();
        panel.Children.Add(row1);
        panel.Children.Add(_replaceRow);
        _findBar = new Border
        {
            Child = panel,
            Padding = new Thickness(10, 8, 8, 8),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 8, 28, 0),
            Visibility = Visibility.Collapsed,
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 8, ShadowDepth = 2, Opacity = 0.25 },
        };
        _findBar.SetResourceReference(Border.BackgroundProperty, "PaneBackground");
        _findBar.SetResourceReference(Border.BorderBrushProperty, "RibbonBorder");
        _findBar.SetResourceReference(TextElement.ForegroundProperty, "TextBrush");
        Children.Add(_findBar);
    }

    private static Button Small(string glyph, string tip)
    {
        var b = new Button { Content = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 11 }, ToolTip = tip, Width = 26, Height = 24, Margin = new Thickness(4, 0, 0, 0), Focusable = false };
        b.SetResourceReference(StyleProperty, "RibbonSmall");
        return b;
    }

    private static Button TextButton(string text) => new() { Content = text, Height = 24, Padding = new Thickness(10, 0, 10, 0), Margin = new Thickness(6, 0, 0, 0), Focusable = false };

    private static bool IsInside(DependencyObject d, DependencyObject ancestor)
    {
        for (; d != null; d = d is Visual || d is System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d == ancestor) return true;
        return false;
    }

    #region Document and layout

    public void SetDocument(PdfEditDocument doc)
    {
        EndEdit(commit: false);
        if (Doc != null) Doc.PageChanged -= OnPageChanged;
        Doc = doc;
        _bitmaps.Clear();
        _textRequested.Clear();
        _knownBounds.Clear();
        _stale.Clear();
        SelectedBlock = -1;
        _hoverObject = -1;
        _drawShape = null;
        _match = null;
        foreach (var v in _views.Values) _canvas.Children.Remove(v.Frame);
        _views.Clear();
        if (doc != null)
        {
            doc.PageChanged += OnPageChanged;
            for (int i = 0; i < doc.PageCount; i++) // the text of every page in the background (Find, status)
                RequestText(i, PdfEditSession.PriorityBackground);
        }
        Relayout();
        _scroller.ScrollToTop();
        _scroller.ScrollToLeftEnd();
        SelectionChanged?.Invoke();
    }

    /// <summary>After Save: the saved file's text is found again and every page renders anew.</summary>
    public void Reload()
    {
        var offset = _scroller.VerticalOffset;
        var doc = Doc;
        SetDocument(doc);
        _scroller.UpdateLayout();
        _scroller.ScrollToVerticalOffset(offset);
    }

    public double Zoom
    {
        get => _zoom;
        set
        {
            value = Math.Clamp(value, 0.25, 3.0);
            if (Math.Abs(value - _zoom) < 1e-6) return;
            var anchor = _scroller.ViewportHeight > 0 ? (_scroller.VerticalOffset + _scroller.ViewportHeight / 2) / Math.Max(1, _canvas.Height) : 0;
            _zoom = value;
            Relayout();
            _scroller.UpdateLayout();
            if (anchor > 0) _scroller.ScrollToVerticalOffset(anchor * _canvas.Height - _scroller.ViewportHeight / 2);
            _zoomTimer.Stop();
            _zoomTimer.Start(); // sharper renders once the zoom settles
        }
    }

    private Size PageSize(int i) => Doc.Session.PageSizes[i];

    private void Relayout()
    {
        if (Doc == null) { _canvas.Width = _canvas.Height = 0; return; }
        int n = Doc.PageCount;
        _tops = new double[n];
        double y = TopMargin, maxW = 0;
        for (int i = 0; i < n; i++)
        {
            _tops[i] = y;
            var s = PageSize(i);
            y += s.Height * _zoom + Gap;
            maxW = Math.Max(maxW, s.Width * _zoom);
        }
        _canvas.Height = y - Gap + 40;
        _canvas.Width = Math.Max(maxW + 2 * Side, _scroller.ViewportWidth > 0 ? _scroller.ViewportWidth : ActualWidth - 20);
        foreach (var v in _views.Values) PlacePage(v);
        UpdateVisible();
        UpdateSelectionVisual(); // handle sizes follow the zoom
    }

    private void PlacePage(PageView v)
    {
        var s = PageSize(v.Page);
        v.Frame.Width = s.Width * _zoom;
        v.Frame.Height = s.Height * _zoom;
        Canvas.SetLeft(v.Frame, Math.Max(Side, (_canvas.Width - s.Width * _zoom) / 2));
        Canvas.SetTop(v.Frame, _tops[v.Page]);
        v.Overlay.RenderTransform = new ScaleTransform(_zoom, _zoom);
    }

    private void UpdateVisible()
    {
        if (Doc == null || _tops.Length == 0) return;
        double top = _scroller.VerticalOffset, bottom = top + Math.Max(_scroller.ViewportHeight, 100);
        int first = -1, last = -1;
        for (int i = 0; i < _tops.Length; i++)
        {
            double t = _tops[i], b = t + PageSize(i).Height * _zoom;
            if (b < top - 200 || t > bottom + 200) continue;
            if (first < 0) first = i;
            last = i;
        }
        if (first < 0) { first = 0; last = Math.Min(0, _tops.Length - 1); }
        _wantFirst = first;
        _wantLast = last;
        // current page: the one under the middle of the viewport
        double mid = (top + bottom) / 2;
        int current = 0;
        for (int i = 0; i < _tops.Length; i++) if (_tops[i] <= mid) current = i;
        if (current != _currentPage) { _currentPage = current; PageStatusChanged?.Invoke(); }

        foreach (var p in _views.Keys.Where(p => p < first - 1 || p > last + 1).ToList())
        {
            if (p == _editPage) continue;
            _canvas.Children.Remove(_views[p].Frame);
            _views.Remove(p);
        }
        foreach (var p in _bitmaps.Keys.Where(p => p < first - 3 || p > last + 3).ToList()) _bitmaps.Remove(p);
        for (int p = first; p <= last; p++)
        {
            if (!_views.TryGetValue(p, out var v)) _views[p] = v = CreatePage(p);
            EnsureBitmap(v);
            if (!Doc.HasText(p)) RequestText(p, PdfEditSession.PriorityText);
        }
    }

    private PageView CreatePage(int p)
    {
        var v = new PageView { Page = p };
        v.Image = new Image { Stretch = Stretch.Fill };
        RenderOptions.SetBitmapScalingMode(v.Image, BitmapScalingMode.HighQuality);
        var s = PageSize(p);
        v.Overlay = new Canvas { Width = s.Width, Height = s.Height, Background = Brushes.Transparent, ClipToBounds = false, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        v.Hover = new Rectangle { StrokeThickness = 1, Visibility = Visibility.Collapsed, IsHitTestVisible = false };
        v.Selection = new Rectangle { StrokeThickness = 1.5, Visibility = Visibility.Collapsed, IsHitTestVisible = false };
        v.Selection.SetResourceReference(Shape.StrokeProperty, "AccentBrush");
        v.Highlight = new Rectangle { Fill = new SolidColorBrush(Color.FromArgb(0x70, 0xFF, 0xD7, 0x00)), Visibility = Visibility.Collapsed, IsHitTestVisible = false };
        v.Patches = new PatchLayer { Width = s.Width, Height = s.Height, IsHitTestVisible = false };
        v.Objects = new ObjectLayer(this, p) { Width = s.Width, Height = s.Height, IsHitTestVisible = false };
        v.Ghost = new Path { StrokeDashArray = new DoubleCollection { 4, 2 }, Visibility = Visibility.Collapsed, IsHitTestVisible = false };
        v.Ghost.SetResourceReference(Shape.StrokeProperty, "AccentBrush");
        v.Overlay.Children.Add(v.Patches);
        v.Overlay.Children.Add(v.Objects);
        v.Overlay.Children.Add(v.Highlight);
        v.Overlay.Children.Add(v.Hover);
        v.Overlay.Children.Add(v.Selection);
        v.Overlay.Children.Add(v.Ghost);
        v.Handles = new Rectangle[4];
        for (int i = 0; i < 4; i++)
        {
            int index = i;
            var h = new Rectangle { Fill = Brushes.White, Visibility = Visibility.Collapsed, Cursor = i is 0 or 3 ? Cursors.SizeNWSE : Cursors.SizeNESW };
            h.SetResourceReference(Shape.StrokeProperty, "AccentBrush");
            h.MouseLeftButtonDown += (_, e) => OnHandleDown(v, index, e);
            v.Handles[i] = h;
            v.Overlay.Children.Add(h);
        }
        v.Move = MoveHandle.Create("Drag to move");
        v.Move.Visibility = Visibility.Collapsed;
        v.Move.MouseLeftButtonDown += (_, e) => OnMoveHandleDown(v, e);
        v.Overlay.Children.Add(v.Move);
        var grid = new Grid { Background = Brushes.White, ClipToBounds = true };
        grid.Children.Add(v.Image);
        grid.Children.Add(v.Overlay);
        v.Frame = new Border
        {
            Child = grid,
            Background = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x30, 0, 0, 0)),
            BorderThickness = new Thickness(0.5),
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 6, ShadowDepth = 1.5, Direction = 270, Opacity = 0.22 },
        };
        v.Overlay.MouseMove += (_, e) => OnMouseMove(v, e);
        v.Overlay.MouseLeave += (_, _) =>
        {
            if (_dragging || v.Overlay.IsMouseCaptured || IgnoreMouseHover) return;
            v.Hover.Visibility = Visibility.Collapsed;
            if (_hoverObject >= 0) { _hoverObject = -1; UpdateSelectionVisual(); }
        };
        v.Overlay.MouseLeftButtonDown += (_, e) => OnMouseDown(v, e);
        v.Overlay.MouseLeftButtonUp += (_, e) => OnMouseUp(v, e);
        _canvas.Children.Add(v.Frame);
        PlacePage(v);
        if (_bitmaps.TryGetValue(p, out var cached)) { v.Image.Source = cached.Bmp; v.Version = cached.Version; v.PixelWidth = cached.Width; }
        UpdateBanner(v);
        UpdatePatches(v);
        UpdateSelectionVisual();
        return v;
    }

    private int TargetPixelWidth(int page)
    {
        var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        var size = PageSize(page);
        return RenderPixelSize(size.Width, size.Height, _zoom * dpi).Width;
    }

    /// <summary>Largest bitmap side and pixel count of a page render (extreme page sizes or aspect ratios at high zoom).</summary>
    internal const int MaxRenderSide = 16384;
    internal const long MaxRenderPixels = 50_000_000;

    /// <summary>The bitmap size of a page of w x h DIPs rendered at scale: at least 16 px a side, at most MaxRenderSide a side
    /// and MaxRenderPixels in all (scaled down keeping the aspect; a very thin page keeps 16 px across and is cut to the side limit).</summary>
    internal static (int Width, int Height) RenderPixelSize(double w, double h, double scale)
    {
        if (!(w > 0) || double.IsInfinity(w)) w = 1;
        if (!(h > 0) || double.IsInfinity(h)) h = 1;
        if (!(scale > 0) || double.IsInfinity(scale)) scale = 1;
        double pw = w * scale, ph = h * scale;
        double shrink = Math.Min(1, Math.Min(MaxRenderSide / pw, MaxRenderSide / ph));
        shrink = Math.Min(shrink, Math.Sqrt(MaxRenderPixels / Math.Max(1, pw * ph)));
        int width = (int)Math.Clamp(Math.Round(pw * shrink), 16, MaxRenderSide);
        int height = (int)Math.Clamp(Math.Round(width * h / w), 16, MaxRenderSide);
        return (width, height);
    }

    private void EnsureBitmap(PageView v)
    {
        int width = TargetPixelWidth(v.Page);
        int version = Doc.Versions[v.Page];
        bool sharpEnough = v.PixelWidth > 0 && Math.Abs(v.PixelWidth - width) <= Math.Max(2, width * 0.08);
        if (v.Image.Source != null && v.Version == version && (sharpEnough || _zoomTimer.IsEnabled)) return;
        if (v.Requested) return;
        v.Requested = true;
        var page = v.Page;
        var size = PageSize(page);
        int height = (int)Math.Clamp(Math.Round(width * size.Height / Math.Max(1e-6, size.Width)), 16, MaxRenderSide); // RenderPixelSize keeps width x height within MaxRenderPixels
        var edits = version > 0 ? Doc.EditsFor(page, objects: false) : null; // pictures and shapes: the ObjectLayer
        int gen = _zoomGen;
        var session = Doc.Session;
        session.RequestRender(page, width, height, version, edits,
            () => page >= _wantFirst - 1 && page <= _wantLast + 1,
            bmp =>
            {
                if (Doc?.Session != session) return;
                if (_views.TryGetValue(page, out var view))
                {
                    view.Requested = false;
                    if (bmp != null && version >= view.Version)
                    {
                        view.Image.Source = bmp;
                        view.Version = version;
                        view.PixelWidth = width;
                        _bitmaps[page] = (bmp, version, width);
                        if (version == Doc.Versions[page]) { _stale.Remove(page); UpdatePatches(view); }
                    }
                    if (bmp != null && (view.Version != Doc.Versions[page] || gen != _zoomGen)) EnsureBitmap(view);
                }
                else if (bmp != null) _bitmaps[page] = (bmp, version, width);
                RenderedPage?.Invoke(page, version);
            });
    }

    /// <summary>A page's bitmap arrived (page, version) — the self-test waits for this.</summary>
    public event Action<int, int> RenderedPage;

    private void RequestText(int page, int priority)
    {
        if (Doc == null || Doc.HasText(page) || !_textRequested.Add(page)) return;
        var doc = Doc;
        doc.Session.RequestText(page, PdfEditDocument.FirstIdForPage(page), text =>
        {
            if (Doc != doc) return;
            doc.SetText(text);
            foreach (var b in text.Blocks) _knownBounds[b.Id] = b.Bounds;
            if (_views.TryGetValue(page, out var v)) UpdateBanner(v);
            TextLoaded?.Invoke(page);
        }, priority);
    }

    /// <summary>A page's text blocks are known.</summary>
    public event Action<int> TextLoaded;

    /// <summary>Asks for the text of every page now (Find); done runs when all pages have it.</summary>
    public void EnsureAllText(Action done)
    {
        if (Doc == null) return;
        var missing = Enumerable.Range(0, Doc.PageCount).Where(p => !Doc.HasText(p)).ToList();
        if (missing.Count == 0) { done(); return; }
        int left = missing.Count;
        void OnLoaded(int p)
        {
            if (!missing.Contains(p)) return;
            if (--left == 0) { TextLoaded -= OnLoaded; done(); }
        }
        TextLoaded += OnLoaded;
        foreach (var p in missing)
        {
            _textRequested.Remove(p);
            RequestText(p, PdfEditSession.PriorityText);
        }
    }

    private void UpdateBanner(PageView v)
    {
        if (v.Banner != null) { v.Overlay.Children.Remove(v.Banner); v.Banner = null; }
        var text = Doc.Text[v.Page];
        if (text?.Message == null || !EditTextMode) return;
        v.Banner = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xE8, 0xFF, 0xF4, 0xCE)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xE0, 0xC0, 0x60)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 4, 8, 4),
            Child = new TextBlock { Text = text.Message, Foreground = Brushes.Black, FontSize = 11, TextWrapping = TextWrapping.Wrap, MaxWidth = Math.Max(100, PageSize(v.Page).Width - 40) },
            IsHitTestVisible = false,
        };
        Canvas.SetLeft(v.Banner, 12);
        Canvas.SetTop(v.Banner, 8);
        v.Overlay.Children.Add(v.Banner);
    }

    #endregion

    #region Coordinates

    private Rect ToDip(int page, Rect user)
    {
        var crop = Doc.Text[page]?.Crop ?? new Rect(0, 0, PageSize(page).Width / Px, PageSize(page).Height / Px);
        return new Rect((user.X - crop.X) * Px, (crop.Y + crop.Height - (user.Y + user.Height)) * Px, user.Width * Px, user.Height * Px);
    }

    private Point ToUser(int page, Point dip)
    {
        var crop = Doc.Text[page]?.Crop ?? new Rect(0, 0, PageSize(page).Width / Px, PageSize(page).Height / Px);
        return new Point(dip.X / Px + crop.X, crop.Y + crop.Height - dip.Y / Px);
    }

    private double BaselineToDip(int page, double y)
    {
        var crop = Doc.Text[page]?.Crop ?? new Rect(0, 0, PageSize(page).Width / Px, PageSize(page).Height / Px);
        return (crop.Y + crop.Height - y) * Px;
    }

    private bool PageEditable(int page) => Doc.Text[page] is { Rotation: 0 };

    /// <summary>The topmost block under a point (page DIPs), -1 when none.</summary>
    private int HitBlock(int page, Point dip)
    {
        if (Doc.Text[page] == null) return -1;
        var obj = HitObject(page, dip);
        if (obj >= 0) return obj; // pictures and shapes lie on top of the text
        int best = -1;
        double bestArea = double.MaxValue;
        foreach (var id in Doc.BlockIds(page))
        {
            if (Doc.IsDeleted(id) || Doc.IsObject(id)) continue;
            var b = Doc.Bounds(id);
            if (b.IsEmpty) continue;
            var r = ToDip(page, b);
            r.Inflate(2, 2);
            if (!r.Contains(dip)) continue;
            var area = r.Width * r.Height;
            if (area < bestArea) { best = id; bestArea = area; }
        }
        return best;
    }

    #endregion

    #region Mouse

    /// <summary>Self-test: the real mouse doesn't hover while the test simulates it.</summary>
    public bool IgnoreMouseHover { get; set; }

    private void OnMouseMove(PageView v, MouseEventArgs e)
    {
        if (IgnoreMouseHover) return;
        if (Doc == null || !EditTextMode || ReadOnly || EditLocked) { v.Overlay.Cursor = null; v.Hover.Visibility = Visibility.Collapsed; return; }
        var pos = Pos(e, v.Overlay);
        bool pressed = e.LeftButton == MouseButtonState.Pressed;
        if (_drawShape != null)
        {
            v.Overlay.Cursor = Cursors.Cross;
            v.Hover.Visibility = Visibility.Collapsed;
            if (_drawDown && _downPage == v.Page) ShowDrawGhost(v, pos);
            return;
        }
        if (_resizeHandle >= 0 && _downPage == v.Page)
        {
            if (pressed) ResizeDrag(v, pos, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
            return;
        }
        if (_downPage == v.Page && _downId >= 0 && pressed && Doc.IsEditable(_downId) && DragTo(v, pos)) return;
        if (AddTextMode) { v.Overlay.Cursor = Cursors.IBeam; v.Hover.Visibility = Visibility.Collapsed; return; }
        var id = UpdateHover(v, pos);
        if (id >= 0 && Doc.IsObject(id))
        {
            if (id != SelectedBlock)
            {
                ShowRect(v.Hover, ToDip(v.Page, Doc.Bounds(id)));
                v.Hover.StrokeDashArray = null;
                v.Hover.Stroke = (Brush)TryFindResource("AccentBrush") ?? Brushes.SteelBlue;
                v.Hover.StrokeThickness = 1 / _zoom;
            }
            else v.Hover.Visibility = Visibility.Collapsed;
            v.Overlay.Cursor = Cursors.SizeAll;
            v.Overlay.ToolTip = null;
            return;
        }
        if (id < 0 || id == _editId) { v.Hover.Visibility = Visibility.Collapsed; v.Overlay.Cursor = null; v.Overlay.ToolTip = null; return; }
        bool editable = Doc.IsEditable(id) && PageEditable(v.Page);
        ShowRect(v.Hover, ToDip(v.Page, Doc.Bounds(id)));
        v.Hover.StrokeDashArray = editable ? null : new DoubleCollection { 3, 2 };
        v.Hover.Stroke = editable ? (Brush)TryFindResource("AccentBrush") ?? Brushes.SteelBlue : Brushes.Gray;
        v.Hover.StrokeThickness = 1 / _zoom;
        v.Overlay.Cursor = editable ? Cursors.IBeam : Cursors.No;
        v.Overlay.ToolTip = editable ? null : "This text can't be edited" + (Doc.Block(id)?.Reason is string why ? $" ({why})." : ".");
    }

    /// <summary>The block under the mouse; an object there (or the one whose handle the mouse is heading for) gets the move handle.</summary>
    private int UpdateHover(PageView v, Point pos)
    {
        var id = HitBlock(v.Page, pos);
        int hover = id >= 0 && Doc.IsObject(id) ? id
                  : _hoverObject >= 0 && Doc.PageOf(_hoverObject) == v.Page && Doc.ObjectOf(_hoverObject) != null && KeepsHover(v.Page, _hoverObject, pos) ? _hoverObject : -1;
        if (hover != _hoverObject) { _hoverObject = hover; UpdateSelectionVisual(); }
        return id;
    }

    /// <summary>True while a point is on the object or between it and its move handle (above / left of its corner).</summary>
    private bool KeepsHover(int page, int id, Point dip)
    {
        var r = ToDip(page, Doc.Bounds(id));
        double reach = (MoveHandle.Size + MoveHandle.Gap + 3) / _zoom;
        return new Rect(r.Left - reach, r.Top - reach, r.Width + reach, r.Height + reach).Contains(dip);
    }

    /// <summary>Dragging the pressed block (after a few pixels): the selection outline and the move handle follow the mouse.</summary>
    private bool DragTo(PageView v, Point pos)
    {
        if (!_dragging && (pos - _down).Length > 4 / _zoom) { _dragging = true; v.Overlay.CaptureMouse(); }
        if (!_dragging) return false;
        var r = ToDip(v.Page, Doc.Bounds(_downId));
        r.Offset(pos.X - _down.X, pos.Y - _down.Y);
        ShowRect(v.Selection, r);
        foreach (var h in v.Handles) h.Visibility = Visibility.Collapsed;
        PlaceMove(v, r);
        v.Overlay.Cursor = Cursors.SizeAll;
        return true;
    }

    private static void ShowRect(Rectangle rect, Rect r)
    {
        Canvas.SetLeft(rect, r.X);
        Canvas.SetTop(rect, r.Y);
        rect.Width = Math.Max(1, r.Width);
        rect.Height = Math.Max(1, r.Height);
        rect.Visibility = Visibility.Visible;
    }

    private void OnMouseDown(PageView v, MouseButtonEventArgs e)
    {
        if (Doc == null || !EditTextMode || ReadOnly) return;
        if (EditLocked) { Locked(); return; }
        var pos = Pos(e, v.Overlay);
        if (_editor != null && e.OriginalSource is DependencyObject d && IsInside(d, _editor)) return; // clicks inside the editor
        if (_editor != null) EndEdit(commit: true);
        if (!PageEditable(v.Page)) { if (Doc.Text[v.Page] != null) Message?.Invoke("Text on rotated pages can't be edited."); return; }
        if (_drawShape != null)
        {
            _drawDown = true;
            _down = pos;
            _downPage = v.Page;
            _downId = -1;
            v.Overlay.CaptureMouse();
            e.Handled = true;
            return;
        }
        if (AddTextMode)
        {
            AddTextMode = false;
            AddTextDone?.Invoke();
            var user = ToUser(v.Page, pos);
            BeginNewText(v.Page, user.X, user.Y - NewTextStyle.Size * 0.8);
            e.Handled = true;
            return;
        }
        var id = HitBlock(v.Page, pos);
        _down = pos;
        _downPage = v.Page;
        _downId = id;
        _downWord = e.ClickCount >= 2; // a double-click opens the editor with the word selected
        _dragging = false;
        _handlePress = false;
        if (id < 0) { Select(-1); return; }
        if (!Doc.IsEditable(id))
        {
            // locked text: say so where the user clicked (it isn't selected, so nothing looks "half open")
            _downId = -1;
            Select(-1);
            ShowLockedTip(v, id);
            e.Handled = true;
            return;
        }
        Select(id);
        e.Handled = true;
    }

    /// <summary>The move handle was pressed: the object (or text block) is selected and dragging it moves it.</summary>
    private void OnMoveHandleDown(PageView v, MouseButtonEventArgs e)
    {
        if (Doc == null) return;
        var id = MoveTarget(v.Page);
        if (id < 0) return;
        e.Handled = true;
        Focus();
        PressMoveHandle(v, id, Pos(e, v.Overlay));
    }

    private void PressMoveHandle(PageView v, int id, Point pos)
    {
        if (_editor != null) EndEdit(commit: true);
        _hoverObject = -1;
        Select(id);
        _down = pos;
        _downPage = v.Page;
        _downId = id;
        _dragging = false;
        _handlePress = true;
        v.Overlay.CaptureMouse();
        UpdateSelectionVisual();
    }

    /// <summary>A resize handle of the selected object was pressed (corner 0..3, or line end 0 / 1).</summary>
    private void OnHandleDown(PageView v, int index, MouseButtonEventArgs e)
    {
        if (Doc?.ObjectOf(SelectedBlock) is not PdfObject o || Doc.PageOf(SelectedBlock) != v.Page) return;
        e.Handled = true;
        Focus();
        _resizeHandle = index;
        _downPage = v.Page;
        _downId = SelectedBlock;
        _resizeFrom = ToDip(v.Page, o.Rect);
        _resizeStart = ToDipPoint(v.Page, o.LineStart);
        _resizeEnd = ToDipPoint(v.Page, o.LineEnd);
        v.Overlay.CaptureMouse();
    }

    private ToolTip _lockedTip;

    private void ShowLockedTip(PageView v, int id)
    {
        var text = "This text can't be edited" + (Doc.Block(id)?.Reason is string why ? $" ({why})." : ".");
        Message?.Invoke(text);
        if (_lockedTip != null) _lockedTip.IsOpen = false;
        _lockedTip = new ToolTip { Content = text, PlacementTarget = v.Overlay, Placement = PlacementMode.Mouse, StaysOpen = true };
        _lockedTip.IsOpen = true;
        var tip = _lockedTip;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        timer.Tick += (_, _) => { timer.Stop(); tip.IsOpen = false; };
        timer.Start();
    }

    /// <summary>The last "can't be edited" message shown at the mouse (self-test).</summary>
    public string LockedTipText => _lockedTip?.IsOpen == true ? _lockedTip.Content as string : null;

    private void OnMouseUp(PageView v, MouseButtonEventArgs e)
    {
        if (Doc == null || _downPage != v.Page) return;
        Release(v, Pos(e, v.Overlay), Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
    }

    /// <summary>The end of a press on a page: finishes a shape being drawn, a resize, a move, or opens the editor.</summary>
    private void Release(PageView v, Point pos, bool shift)
    {
        if (_drawShape != null && _drawDown) { FinishDraw(v, pos); return; }
        if (_resizeHandle >= 0) { FinishResize(v, pos, shift); return; }
        int id = _downId;
        bool dragged = _dragging, handle = _handlePress;
        _downId = -1;
        _downPage = -1;
        _dragging = false;
        _handlePress = false;
        if (v.Overlay.IsMouseCaptured) v.Overlay.ReleaseMouseCapture();
        if (id < 0) return;
        if (dragged)
        {
            MoveBlock(id, (pos.X - _down.X) / Px, -(pos.Y - _down.Y) / Px);
            UpdateSelectionVisual();
            return;
        }
        if (handle || Doc.IsObject(id)) { UpdateSelectionVisual(); return; } // selected; pictures and shapes have no text to edit
        if (!Doc.IsEditable(id)) { Message?.Invoke("This text can't be edited" + (Doc.Block(id)?.Reason is string why ? $" ({why})." : ".")); return; }
        BeginEdit(id, pos, _downWord);
    }

    #endregion

    #region Pictures and shapes

    private Point ToDipPoint(int page, Point user)
    {
        var d = ToDip(page, new Rect(user, new Size(0, 0)));
        return d.TopLeft;
    }

    /// <summary>The topmost inserted picture or shape under a point (page DIPs), -1 when none.</summary>
    private int HitObject(int page, Point dip)
    {
        foreach (var id in Doc.BlockIds(page).Reverse())
        {
            if (Doc.ObjectOf(id) is not PdfObject o) continue;
            if (o.IsLine)
            {
                var a = ToDipPoint(page, o.LineStart);
                var b = ToDipPoint(page, o.LineEnd);
                if (DistanceToSegment(dip, a, b) <= Math.Max(4 / _zoom, o.Thickness * Px / 2 + 2)) return id;
                continue;
            }
            var r = ToDip(page, o.Rect);
            r.Inflate(2, 2);
            if (r.Contains(dip)) return id;
        }
        return -1;
    }

    private static double DistanceToSegment(Point p, Point a, Point b)
    {
        var ab = b - a;
        var len2 = ab.LengthSquared;
        if (len2 < 1e-9) return (p - a).Length;
        var t = Math.Clamp(Vector.Multiply(p - a, ab) / len2, 0, 1);
        return (p - (a + ab * t)).Length;
    }

    /// <summary>The block the move handle of a page belongs to: the hovered object, else the selected object or text block.</summary>
    private int MoveTarget(int page)
    {
        if (Doc == null || !EditTextMode || !PageEditable(page)) return -1;
        if (_hoverObject >= 0 && Doc.PageOf(_hoverObject) == page && Doc.ObjectOf(_hoverObject) != null) return _hoverObject;
        if (SelectedBlock >= 0 && Doc.PageOf(SelectedBlock) == page && !Doc.IsDeleted(SelectedBlock) && _editId != SelectedBlock && Doc.IsEditable(SelectedBlock)
            && !Doc.Bounds(SelectedBlock).IsEmpty) return SelectedBlock;
        return -1;
    }

    /// <summary>Puts a page's move handle outside the top-left corner of an area (page DIPs), the same size on screen at every zoom.</summary>
    private void PlaceMove(PageView v, Rect dip)
    {
        double size = MoveHandle.Size / _zoom;
        MoveHandle.SetSize(v.Move, size);
        var p = MoveHandle.PositionFor(dip, size, MoveHandle.Gap / _zoom);
        Canvas.SetLeft(v.Move, Math.Max(0, p.X)); // stays on the page (the page clips)
        Canvas.SetTop(v.Move, Math.Max(0, p.Y));
        v.Move.Visibility = Visibility.Visible;
    }

    /// <summary>The selected object's resize handles: four corners, or a line's two ends.</summary>
    private void ShowHandles(PageView v, PdfObject o)
    {
        double s = 8 / _zoom;
        var points = o.IsLine ? new[] { ToDipPoint(v.Page, o.LineStart), ToDipPoint(v.Page, o.LineEnd) }
                              : ToDip(v.Page, o.Rect) is var r ? new[] { r.TopLeft, r.TopRight, r.BottomLeft, r.BottomRight } : null;
        for (int i = 0; i < v.Handles.Length; i++)
        {
            var h = v.Handles[i];
            if (i >= points.Length) { h.Visibility = Visibility.Collapsed; continue; }
            h.Width = h.Height = s;
            h.StrokeThickness = 1 / _zoom;
            h.Cursor = o.IsLine ? Cursors.Cross : i is 0 or 3 ? Cursors.SizeNWSE : Cursors.SizeNESW;
            Canvas.SetLeft(h, points[i].X - s / 2);
            Canvas.SetTop(h, points[i].Y - s / 2);
            h.Visibility = Visibility.Visible;
        }
    }

    /// <summary>The object after dragging resize handle h to a point (page DIPs): a corner (the opposite one stays; pictures keep
    /// their proportions, shapes with Shift) or a line end.</summary>
    private PdfObject Resized(int page, PdfObject o, int h, Point pos, bool shift)
    {
        if (o.IsLine) return o.WithLine(ToUser(page, h == 0 ? pos : _resizeStart), ToUser(page, h == 0 ? _resizeEnd : pos));
        var r = _resizeFrom;
        var fixedPt = h switch { 0 => r.BottomRight, 1 => r.BottomLeft, 2 => r.TopRight, _ => r.TopLeft };
        double w = Math.Abs(pos.X - fixedPt.X), hh = Math.Abs(pos.Y - fixedPt.Y);
        if (o.IsImage != shift && r.Width > 0 && r.Height > 0)
        {
            var k = Math.Max(w / r.Width, hh / r.Height);
            w = r.Width * k;
            hh = r.Height * k;
        }
        w = Math.Max(4, w);
        hh = Math.Max(4, hh);
        double x = h is 1 or 3 ? fixedPt.X : fixedPt.X - w, y = h is 2 or 3 ? fixedPt.Y : fixedPt.Y - hh;
        return o with { Rect = new Rect(ToUser(page, new Point(x, y)), ToUser(page, new Point(x + w, y + hh))) };
    }

    private void ResizeDrag(PageView v, Point pos, bool shift)
    {
        if (Doc.ObjectOf(_downId) is not PdfObject o) return;
        var n = Resized(v.Page, o, _resizeHandle, pos, shift);
        foreach (var h in v.Handles) h.Visibility = Visibility.Collapsed;
        v.Move.Visibility = Visibility.Collapsed;
        if (n.IsLine) ShowGhostLine(v, ToDipPoint(v.Page, n.LineStart), ToDipPoint(v.Page, n.LineEnd));
        else
        {
            var r = ToDip(v.Page, n.Rect);
            r.Inflate(2, 2);
            ShowRect(v.Selection, r);
        }
    }

    private void FinishResize(PageView v, Point pos, bool shift)
    {
        int id = _downId, h = _resizeHandle;
        _resizeHandle = -1;
        _downId = -1;
        _downPage = -1;
        v.Ghost.Visibility = Visibility.Collapsed;
        if (v.Overlay.IsMouseCaptured) v.Overlay.ReleaseMouseCapture();
        if (Doc.ObjectOf(id) is PdfObject o && ((pos - (o.IsLine ? (h == 0 ? _resizeStart : _resizeEnd) : HandlePoint(_resizeFrom, h))).Length >= 1))
            Doc.Apply("Resize", Doc.Edit(id) with { Object = Resized(v.Page, o, h, pos, shift) });
        UpdateSelectionVisual();
        SelectionChanged?.Invoke();
    }

    private static Point HandlePoint(Rect r, int h) => h switch { 0 => r.TopLeft, 1 => r.TopRight, 2 => r.BottomLeft, _ => r.BottomRight };

    private void ShowGhostLine(PageView v, Point a, Point b)
    {
        v.Ghost.Data = new LineGeometry(a, b);
        v.Ghost.StrokeThickness = 1.2 / _zoom;
        v.Ghost.Visibility = Visibility.Visible;
    }

    private void ShowDrawGhost(PageView v, Point pos)
    {
        if (_drawShape is PdfShapeKind.Line or PdfShapeKind.Arrow) { ShowGhostLine(v, _down, pos); return; }
        var r = new Rect(_down, pos);
        v.Ghost.Data = _drawShape == PdfShapeKind.Ellipse ? new EllipseGeometry(r) : new RectangleGeometry(r);
        v.Ghost.StrokeThickness = 1.2 / _zoom;
        v.Ghost.Visibility = Visibility.Visible;
    }

    /// <summary>Insert › Shapes: the next drag on a page draws the shape (a click: a default size); Esc cancels.</summary>
    public void BeginInsertShape(PdfShapeKind kind)
    {
        if (Locked()) return;
        EndEdit(commit: true);
        AddTextMode = false;
        _drawShape = kind;
        _drawDown = false;
        Focus();
    }

    public void CancelInsertShape()
    {
        _drawShape = null;
        _drawDown = false;
        foreach (var v in _views.Values) { v.Ghost.Visibility = Visibility.Collapsed; if (v.Overlay.IsMouseCaptured) v.Overlay.ReleaseMouseCapture(); }
        ShapeDone?.Invoke();
    }

    /// <summary>Drawing a shape ended or was cancelled (the ribbon's state).</summary>
    public event Action ShapeDone;

    private void FinishDraw(PageView v, Point pos)
    {
        var kind = _drawShape.Value;
        var start = _down;
        _drawShape = null;
        _drawDown = false;
        _downPage = -1;
        v.Ghost.Visibility = Visibility.Collapsed;
        if (v.Overlay.IsMouseCaptured) v.Overlay.ReleaseMouseCapture();
        ShapeDone?.Invoke();
        DrawShape(v.Page, kind, ToUser(v.Page, start), ToUser(v.Page, pos), (pos - start).Length < 4 / _zoom);
    }

    /// <summary>Adds a shape between two points (user space; click = a 120 × 72 pt shape or a 120 pt line from a). Returns its id.</summary>
    public int DrawShape(int page, PdfShapeKind kind, Point a, Point b, bool click = false)
    {
        if (Locked()) return -1;
        bool line = kind is PdfShapeKind.Line or PdfShapeKind.Arrow;
        if (click) b = new Point(a.X + 120, line ? a.Y : a.Y - 72);
        var o = NewShapeStyle with { Image = null, Shape = kind };
        if (line) o = o.WithLine(a, b);
        else
        {
            var r = new Rect(a, b);
            o = o with { Rect = new Rect(r.X, r.Y, Math.Max(4, r.Width), Math.Max(4, r.Height)) };
        }
        return InsertObject(page, o, "Insert Shape");
    }

    /// <summary>Adds a picture or shape to a page as one undoable step and selects it. Returns its id (-1 when the page can't take it).</summary>
    public int InsertObject(int page, PdfObject o, string name)
    {
        if (Locked()) return -1;
        if (Doc == null || page < 0 || page >= Doc.PageCount) return -1;
        if (!PageEditable(page)) { Message?.Invoke(Doc.Text[page] == null ? "The page is still loading; try again in a moment." : "Pictures and shapes can't be added to rotated pages."); return -1; }
        EndEdit(commit: true);
        if (!EditTextMode) { EditTextMode = true; Refresh(); }
        var st = Doc.NewObject(page, o);
        Doc.Apply(name, st);
        Select(st.Id);
        Focus();
        return st.Id;
    }

    /// <summary>
    /// Insert › Picture / Signature: a picture on the current page, centred in the part shown, at its natural size (widthPt:
    /// that width) and at most half the page. PNG / JPEG are kept; other formats (BMP, GIF) become PNG. Returns its id.
    /// </summary>
    public int InsertPicture(byte[] bytes, double? widthPt = null, string name = "Insert Picture")
    {
        if (Locked()) return -1;
        if (Doc == null) return -1;
        var bmp = DecodePicture(bytes) ?? throw new InvalidDataException("The file isn't a picture OpenPage can read.");
        bytes = PdfPictureBytes(bytes);
        int page = Math.Clamp(_currentPage, 0, Doc.PageCount - 1);
        var size = PageSize(page);
        double w = bmp.PixelWidth * 72 / (bmp.DpiX > 1 ? bmp.DpiX : 96), h = bmp.PixelHeight * 72 / (bmp.DpiY > 1 ? bmp.DpiY : 96);
        if (widthPt is double wanted) { h *= wanted / w; w = wanted; }
        double maxW = size.Width / Px * 0.5, maxH = size.Height / Px * 0.5;
        var k = Math.Min(1, Math.Min(maxW / w, maxH / h));
        w *= k;
        h *= k;
        // centre of the part of the page in view (page DIPs)
        double cy = page < _tops.Length ? (_scroller.VerticalOffset + Math.Max(100, _scroller.ViewportHeight) / 2 - _tops[page]) / _zoom : size.Height / 2;
        cy = Math.Clamp(cy, h * Px / 2 + 10, Math.Max(h * Px / 2 + 10, size.Height - h * Px / 2 - 10));
        var center = ToUser(page, new Point(size.Width / 2, cy));
        var o = new PdfObject { Image = bytes, Rect = new Rect(center.X - w / 2, center.Y - h / 2, w, h), Stroke = null, Thickness = 0 };
        return InsertObject(page, o, name);
    }

    private static BitmapSource DecodePicture(byte[] bytes)
    {
        try
        {
            var frame = BitmapFrame.Create(new MemoryStream(bytes), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            frame.Freeze();
            return frame;
        }
        catch (Exception) { return null; }
    }

    /// <summary>JPEG and PNG as they are; other pictures re-encoded as PNG (transparency kept) for the PDF writer.</summary>
    public static byte[] PdfPictureBytes(byte[] bytes)
    {
        bool jpeg = bytes.Length > 3 && bytes[0] == 0xFF && bytes[1] == 0xD8;
        bool png = bytes.Length > 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47;
        if (jpeg || png) return bytes;
        var bmp = DecodePicture(bytes) ?? throw new InvalidDataException("The file isn't a picture OpenPage can read.");
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp.Format == PixelFormats.Bgra32 || bmp.Format == PixelFormats.Bgr24 ? bmp : new FormatConvertedBitmap(bmp, PixelFormats.Bgra32, null, 0)));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    private BitmapSource Picture(byte[] bytes)
    {
        if (_pictures.TryGetValue(bytes, out var bmp)) return bmp;
        return _pictures[bytes] = DecodePicture(bytes);
    }

    /// <summary>The selected shape (null when the selection isn't one).</summary>
    public PdfObject SelectedShape => Doc?.ObjectOf(SelectedBlock) is { IsImage: false } o ? o : null;

    /// <summary>Shape group of the PDF tab: changes the selected shape (one undo step), else the style of new shapes.</summary>
    public void ApplyShapeStyle(string name, Func<PdfObject, PdfObject> change)
    {
        if (Locked()) return;
        if (Doc != null && SelectedShape is PdfObject o) Doc.Apply(name, Doc.Edit(SelectedBlock) with { Object = change(o) });
        else NewShapeStyle = change(NewShapeStyle);
        SelectionChanged?.Invoke();
    }

    /// <summary>Draws an inserted picture or shape on a page (page DIPs).</summary>
    private void DrawObject(DrawingContext dc, int page, PdfObject o)
    {
        var r = ToDip(page, o.Rect);
        if (o.IsImage)
        {
            if (Picture(o.Image) is BitmapSource b) dc.DrawImage(b, r);
            return;
        }
        var pen = o.Stroke is Color sc && o.Thickness > 0
            ? new Pen(new SolidColorBrush(sc), o.Thickness * Px) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round } : null;
        var brush = o.Fill is Color fc ? new SolidColorBrush(fc) : null;
        switch (o.Shape)
        {
            case PdfShapeKind.Line:
            case PdfShapeKind.Arrow:
                if (pen == null) return;
                if (o.Shape == PdfShapeKind.Arrow)
                {
                    var (stop, head) = PdfObject.ArrowHead(o.LineStart, o.LineEnd, o.Thickness); // in points, then to DIPs (as the writer)
                    dc.DrawLine(pen, ToDipPoint(page, o.LineStart), ToDipPoint(page, stop));
                    var g = new StreamGeometry();
                    using (var c = g.Open())
                    {
                        c.BeginFigure(ToDipPoint(page, head[0]), true, true);
                        c.PolyLineTo(head.Skip(1).Select(p => ToDipPoint(page, p)).ToList(), true, true);
                    }
                    dc.DrawGeometry(pen.Brush, null, g);
                }
                else dc.DrawLine(pen, ToDipPoint(page, o.LineStart), ToDipPoint(page, o.LineEnd));
                break;
            case PdfShapeKind.Ellipse:
                dc.DrawEllipse(brush, pen, new Point(r.X + r.Width / 2, r.Y + r.Height / 2), r.Width / 2, r.Height / 2);
                break;
            case PdfShapeKind.RoundedRectangle:
                var radius = PdfObject.CornerRadius(o.Rect) * Px;
                dc.DrawRoundedRectangle(brush, pen, r, radius, radius);
                break;
            default:
                dc.DrawRectangle(brush, pen, r);
                break;
        }
    }

    /// <summary>A page's inserted pictures and shapes, over the page preview (page DIPs).</summary>
    private sealed class ObjectLayer : FrameworkElement
    {
        private readonly PdfEditView _view;
        private readonly int _page;

        public ObjectLayer(PdfEditView view, int page)
        {
            _view = view;
            _page = page;
        }

        protected override void OnRender(DrawingContext dc)
        {
            var doc = _view.Doc;
            if (doc == null || _page >= doc.PageCount) return;
            foreach (var id in doc.BlockIds(_page))
                if (doc.ObjectOf(id) is PdfObject o) _view.DrawObject(dc, _page, o);
        }
    }

    // ---- self-test access ----

    /// <summary>The move handle of a page (page DIPs), null when hidden.</summary>
    public Rect? MoveHandleRect(int page) => _views.TryGetValue(page, out var v) && v.Move.Visibility == Visibility.Visible
        ? new Rect(Canvas.GetLeft(v.Move), Canvas.GetTop(v.Move), v.Move.Width, v.Move.Height) : null;

    /// <summary>The block whose move handle a page shows (-1 when none).</summary>
    public int MoveHandleTarget(int page) => _views.TryGetValue(page, out var v) && v.Move.Visibility == Visibility.Visible ? MoveTarget(page) : -1;

    /// <summary>Hovers a point of a page (user space) as the mouse would; returns the block there.</summary>
    public int TestHover(int page, Point user)
    {
        if (!_views.TryGetValue(page, out var v)) { ScrollToPage(page, Rect.Empty); if (!_views.TryGetValue(page, out v)) return -1; }
        return UpdateHover(v, ToDipPoint(page, user));
    }

    /// <summary>Presses a block's move handle and drags it by a distance (points, y up), through the same code as the mouse.
    /// False when the handle wasn't shown.</summary>
    public bool TestDragMoveHandle(int id, Vector byPoints)
    {
        int page = Doc?.PageOf(id) ?? -1;
        if (page < 0) return false;
        ScrollToPage(page, Doc.Bounds(id));
        if (!_views.TryGetValue(page, out var v)) return false;
        _hoverObject = -1;
        Select(id);
        if (MoveTarget(page) != id || MoveHandleRect(page) is not Rect handle) return false;
        var from = new Point(handle.X + handle.Width / 2, handle.Y + handle.Height / 2);
        var to = from + new Vector(byPoints.X * Px, -byPoints.Y * Px);
        PressMoveHandle(v, id, from);
        DragTo(v, from + (to - from) / 2);
        DragTo(v, to);
        Release(v, to, false);
        return true;
    }

    /// <summary>Drags a resize handle of the selected object (corner 0..3 / line end 0..1) by a distance in points (y up).</summary>
    public bool TestDragResizeHandle(int handle, Vector byPoints, bool shift = false)
    {
        if (Doc?.ObjectOf(SelectedBlock) is not PdfObject o || !_views.TryGetValue(Doc.PageOf(SelectedBlock), out var v)) return false;
        if (v.Handles[handle].Visibility != Visibility.Visible) return false;
        var from = new Point(Canvas.GetLeft(v.Handles[handle]) + v.Handles[handle].Width / 2, Canvas.GetTop(v.Handles[handle]) + v.Handles[handle].Height / 2);
        _resizeHandle = handle;
        _downPage = v.Page;
        _downId = SelectedBlock;
        _resizeFrom = ToDip(v.Page, o.Rect);
        _resizeStart = ToDipPoint(v.Page, o.LineStart);
        _resizeEnd = ToDipPoint(v.Page, o.LineEnd);
        var to = from + new Vector(byPoints.X * Px, -byPoints.Y * Px);
        ResizeDrag(v, to, shift);
        Release(v, to, shift);
        return true;
    }

    /// <summary>Draws the selected shape kind with a drag between two points (user space), through the drawing tool's code.</summary>
    public int TestDrawShape(int page, PdfShapeKind kind, Point a, Point b)
    {
        if (!_views.TryGetValue(page, out var v)) { ScrollToPage(page, Rect.Empty); if (!_views.TryGetValue(page, out v)) return -1; }
        BeginInsertShape(kind);
        _drawDown = true;
        _down = ToDipPoint(page, a);
        _downPage = page;
        var end = ToDipPoint(page, b);
        ShowDrawGhost(v, end);
        int before = Doc.BlockIds(page).Count();
        Release(v, end, false);
        return Doc.BlockIds(page).Count() > before ? Doc.BlockIds(page).Last() : -1;
    }

    #endregion

    #region Selection and editing

    public void Select(int id)
    {
        if (SelectedBlock == id) { UpdateSelectionVisual(); return; }
        SelectedBlock = id;
        UpdateSelectionVisual();
        SelectionChanged?.Invoke();
    }

    private void UpdateSelectionVisual()
    {
        foreach (var v in _views.Values)
        {
            foreach (var h in v.Handles) h.Visibility = Visibility.Collapsed;
            v.Move.Visibility = Visibility.Collapsed;
            if (Doc == null) { v.Selection.Visibility = Visibility.Collapsed; continue; }
            if (SelectedBlock >= 0 && Doc.PageOf(SelectedBlock) == v.Page && !Doc.IsDeleted(SelectedBlock) && _editId != SelectedBlock && !Doc.Bounds(SelectedBlock).IsEmpty)
            {
                var r = ToDip(v.Page, Doc.Bounds(SelectedBlock));
                r.Inflate(2, 2);
                ShowRect(v.Selection, r);
                v.Selection.StrokeThickness = 1.5 / _zoom;
                if (Doc.ObjectOf(SelectedBlock) is PdfObject o && EditTextMode) ShowHandles(v, o);
            }
            else v.Selection.Visibility = Visibility.Collapsed;
            var target = MoveTarget(v.Page);
            if (target >= 0) PlaceMove(v, ToDip(v.Page, Doc.Bounds(target)));
        }
    }

    /// <summary>Starts editing a block in place (click position → caret; null = end of text).</summary>
    public void BeginEdit(int id, Point? at = null, bool selectWord = false)
    {
        if (Locked()) return;
        if (Doc == null || !Doc.IsEditable(id) || Doc.IsDeleted(id) || Doc.IsObject(id)) return;
        EndEdit(commit: true);
        int page = Doc.PageOf(id);
        if (!PageEditable(page)) return;
        ScrollToPage(page, Doc.Bounds(id));
        if (!_views.TryGetValue(page, out var v)) { UpdateVisible(); if (!_views.TryGetValue(page, out v)) return; }
        Select(id);
        var block = Doc.Block(id);
        var content = Doc.Content(id);
        var layout = Doc.Layout(id);
        double firstBaseline, left, width, pitch;
        if (block != null)
        {
            var st = Doc.State(id);
            double dx = st?.Dx ?? 0, dy = st?.Dy ?? 0;
            var lines = layout.Lines.Count > 0 && layout.Kept.Count == 0 ? layout.Lines.Select(l => (Baseline: l.Baseline, Left: l.Left)).ToList()
                                                                           : block.Lines.Select(l => (Baseline: l.Baseline + dy, Left: l.Left + dx)).ToList();
            firstBaseline = lines.Max(l => l.Baseline);
            left = Math.Min(block.Left + dx, layout.Bounds.IsEmpty ? block.Left + dx : layout.Bounds.Left);
            width = block.MultiLine ? block.EditWidth : 0;
            pitch = block.Pitch > 0 ? block.Pitch : block.Size * 1.2;
        }
        else
        {
            var st = Doc.State(id);
            firstBaseline = st.Baseline + st.Dy;
            left = st.X + st.Dx;
            width = 0;
            pitch = content.MaxSize * 1.2;
        }
        StartEditor(v, id, null, content, firstBaseline, left, width, pitch, at, selectWord);
    }

    /// <summary>Add Text: a new, empty text box at a point (user space: left end of the first baseline).</summary>
    public void BeginNewText(int page, double x, double baseline, string text = "")
    {
        if (Locked()) return;
        EndEdit(commit: true);
        if (!_views.TryGetValue(page, out var v)) { ScrollToPage(page, Rect.Empty); UpdateVisible(); if (!_views.TryGetValue(page, out v)) return; }
        var content = TextContent.Plain(text, NewTextStyle);
        _editNew = Doc.NewTextBox(page, x, baseline, content);
        Select(-1);
        StartEditor(v, _editNew.Id, _editNew, text.Length > 0 ? content : TextContent.Empty, baseline, x, 0, NewTextStyle.Size * 1.2, null);
    }

    private void StartEditor(PageView v, int id, BlockState newBox, TextContent content, double firstBaseline, double left, double width, double pitch, Point? at, bool selectWord = false)
    {
        _editPage = v.Page;
        _editId = id;
        _editStart = content;
        _editWraps = width > 0;
        // the editor covers the original text with the page's own colour there (a dark page stays dark, so light text stays readable)
        var pageColor = PageColorAround(v, ToDip(v.Page, Doc.Bounds(id).IsEmpty ? new Rect(left, firstBaseline, 10, 10) : Doc.Bounds(id)));
        var doc = new FlowDocument { PagePadding = new Thickness(0), FontFamily = SafeFonts.Family(NewTextStyle.Family) };
        var style = content.Length > 0 ? content.FirstStyle : NewTextStyle;
        doc.FontSize = style.Size * Px;
        doc.Foreground = new SolidColorBrush(style.Color);
        doc.FontFamily = SafeFonts.Family(style.Family);
        var paraStyle = (Action<Paragraph>)(p =>
        {
            p.Margin = new Thickness(0);
            p.LineHeight = Math.Max(1, pitch * Px);
            p.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        });
        var para = new Paragraph();
        paraStyle(para);
        doc.Blocks.Add(para);
        foreach (var run in content.Runs)
        {
            var parts = run.Text.Split('\n');
            for (int k = 0; k < parts.Length; k++)
            {
                if (k > 0) { para = new Paragraph(); paraStyle(para); doc.Blocks.Add(para); }
                if (parts[k].Length > 0) para.Inlines.Add(MakeRun(parts[k], run.Style));
            }
        }
        if (content.Length == 0) { para.FontFamily = SafeFonts.Family(style.Family); para.FontSize = style.Size * Px; }
        var editor = new RichTextBox
        {
            Document = doc,
            Background = new SolidColorBrush(pageColor),
            BorderThickness = new Thickness(1 / _zoom),
            Padding = new Thickness(0),
            AcceptsReturn = true,
            AcceptsTab = false,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            FocusVisualStyle = null,
            Foreground = Brushes.Black,
            CaretBrush = IsDark(pageColor) ? Brushes.White : Brushes.Black,
            SelectionBrush = SystemColors.HighlightBrush,
        };
        SpellCheck.SetIsEnabled(editor, false);
        SafePaste.Attach(editor); // pasted rich text: no font locations (Document/SafePaste.cs)
        // Permissions that deny copying: no Copy / Cut (keys, context menu) and no drag of text out of the editor.
        CommandManager.AddPreviewExecutedHandler(editor, (_, e) =>
        {
            if (!CopyLocked || (e.Command != ApplicationCommands.Copy && e.Command != ApplicationCommands.Cut)) return;
            e.Handled = true;
            CopyRefusals++;
            Message?.Invoke(PdfCopyLockedText);
        });
        DataObject.AddCopyingHandler(editor, (_, e) => { if (CopyLocked) e.CancelCommand(); });
        editor.SetResourceReference(Control.BorderBrushProperty, "AccentBrush");
        TextOptions.SetTextFormattingMode(editor, TextFormattingMode.Ideal);
        _editBaselineDip = BaselineToDip(v.Page, firstBaseline);
        var crop = Doc.Text[v.Page]?.Crop ?? new Rect(0, 0, 612, 792);
        _editLeftDip = (left - crop.X) * Px;
        double ascent = PdfTextMeasure.Ascent(style) * Px;
        double lineBox = Math.Max(1, pitch * Px);
        Canvas.SetLeft(editor, _editLeftDip - 1 / _zoom - 2);
        Canvas.SetTop(editor, _editBaselineDip - ascent - (lineBox - (PdfTextMeasure.Ascent(style) + PdfTextMeasure.Descent(style)) * Px) / 2 - 1 / _zoom);
        editor.Padding = new Thickness(2, 0, 2, 0);
        if (_editWraps) { editor.Width = width * Px + 6 + 2 / _zoom; doc.PageWidth = width * Px + 2; }
        else { doc.PageWidth = 10000; editor.Width = NaturalWidth(doc) + 24; }
        editor.MinWidth = 24;
        editor.TextChanged += (_, _) =>
        {
            if (!_editWraps) editor.Width = NaturalWidth(editor.Document) + 24;
        };
        editor.SelectionChanged += (_, _) => SelectionChanged?.Invoke();
        editor.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { EndEdit(commit: true); Focus(); e.Handled = true; }
        };
        v.Overlay.Children.Add(editor);
        _editor = editor;
        UpdateSelectionVisual();
        v.Hover.Visibility = Visibility.Collapsed;
        editor.Loaded += (_, _) =>
        {
            AlignEditorBaseline();
            editor.Focus();
            TextPointer caret = null;
            if (at is Point p) { try { caret = editor.GetPositionFromPoint(v.Overlay.TranslatePoint(p, editor), true); } catch (Exception) { } }
            editor.CaretPosition = caret ?? editor.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
            if (selectWord && caret != null) SelectWord(editor, caret);
        };
        // double-click in the editor: the word under the pointer (as in Word and Acrobat)
        editor.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount < 2) return;
            TextPointer at2 = null;
            try { at2 = editor.GetPositionFromPoint(Pos(e, editor), true); } catch (Exception) { }
            if (at2 == null) return;
            SelectWord(editor, at2);
            e.Handled = true;
        };
        SelectionChanged?.Invoke();
    }

    private static bool IsDark(Color c) => 0.299 * c.R + 0.587 * c.G + 0.114 * c.B < 128;

    /// <summary>The most common colour of the rendered page just around an area (page DIPs); white when unknown.</summary>
    private Color PageColorAround(PageView v, Rect dip)
    {
        if (v.Image.Source is not BitmapSource bmp || bmp.PixelWidth < 2) return Colors.White;
        try
        {
            var src = bmp.Format == PixelFormats.Bgr32 || bmp.Format == PixelFormats.Bgra32 ? bmp : new FormatConvertedBitmap(bmp, PixelFormats.Bgr32, null, 0);
            var size = PageSize(v.Page);
            double kx = src.PixelWidth / size.Width, ky = src.PixelHeight / size.Height;
            var r = dip;
            r.Inflate(3, 3);
            var counts = new Dictionary<int, int>();
            var px = new byte[4];
            void Sample(double x, double y)
            {
                int ix = (int)(x * kx), iy = (int)(y * ky);
                if (ix < 0 || iy < 0 || ix >= src.PixelWidth || iy >= src.PixelHeight) return;
                src.CopyPixels(new Int32Rect(ix, iy, 1, 1), px, 4, 0);
                int key = (px[2] >> 3 << 10) | (px[1] >> 3 << 5) | (px[0] >> 3);
                counts[key] = counts.TryGetValue(key, out var n) ? n + 1 : 1;
            }
            for (double x = r.Left; x <= r.Right; x += 3) { Sample(x, r.Top); Sample(x, r.Bottom); }
            for (double y = r.Top; y <= r.Bottom; y += 3) { Sample(r.Left, y); Sample(r.Right, y); }
            if (counts.Count == 0) return Colors.White;
            var best = counts.OrderByDescending(kv => kv.Value).First().Key;
            return Color.FromRgb((byte)(((best >> 10) & 31) << 3 | 4), (byte)(((best >> 5) & 31) << 3 | 4), (byte)((best & 31) << 3 | 4));
        }
        catch (Exception) { return Colors.White; }
    }

    /// <summary>Selects the word (letters, digits, apostrophes) around a position.</summary>
    private static void SelectWord(RichTextBox editor, TextPointer at)
    {
        static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c is '\'' or '’' or '_';
        var start = at;
        while (true)
        {
            var text = start.GetTextInRun(LogicalDirection.Backward);
            if (text.Length == 0 || !IsWordChar(text[^1])) break;
            var next = start.GetPositionAtOffset(-1, LogicalDirection.Backward);
            if (next == null) break;
            start = next;
        }
        var end = at;
        while (true)
        {
            var text = end.GetTextInRun(LogicalDirection.Forward);
            if (text.Length == 0 || !IsWordChar(text[0])) break;
            var next = end.GetPositionAtOffset(1, LogicalDirection.Forward);
            if (next == null) break;
            end = next;
        }
        if (start.CompareTo(end) < 0) editor.Selection.Select(start, end);
    }

    /// <summary>Moves the editor so its first line's baseline sits on the original baseline.</summary>
    private void AlignEditorBaseline()
    {
        if (_editor == null) return;
        try
        {
            _editor.UpdateLayout();
            var start = _editor.Document.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
            var rect = start.GetCharacterRect(LogicalDirection.Forward);
            if (rect.IsEmpty) return;
            var style = start.Parent is TextElement te ? StyleOf(te) : NewTextStyle;
            double baselineInEditor = rect.Bottom - PdfTextMeasure.Descent(style) * Px;
            var origin = _editor.TranslatePoint(new Point(0, baselineInEditor), (UIElement)_editor.Parent);
            double delta = _editBaselineDip - origin.Y;
            if (Math.Abs(delta) > 0.2) Canvas.SetTop(_editor, Canvas.GetTop(_editor) + delta);
            // the first character's left edge on the original left
            var leftNow = _editor.TranslatePoint(new Point(rect.Left, 0), (UIElement)_editor.Parent).X;
            if (Math.Abs(_editLeftDip - leftNow) > 0.2) Canvas.SetLeft(_editor, Canvas.GetLeft(_editor) + _editLeftDip - leftNow);
        }
        catch (Exception) { }
    }

    private static double NaturalWidth(FlowDocument doc)
    {
        double max = 0;
        foreach (var p in doc.Blocks.OfType<Paragraph>())
            max = Math.Max(max, PdfTextMeasure.Width(ContentOf(new[] { p })) * Px);
        return max;
    }

    private static Run MakeRun(string text, RunStyle s) => new(text)
    {
        FontFamily = SafeFonts.Family(s.Family),
        FontSize = s.Size * Px,
        FontWeight = s.Bold ? FontWeights.Bold : FontWeights.Normal,
        FontStyle = s.Italic ? FontStyles.Italic : FontStyles.Normal,
        Foreground = new SolidColorBrush(s.Color),
    };

    private static RunStyle StyleOf(TextElement e)
    {
        var family = e.FontFamily?.Source?.Split(',')[0].Trim() ?? "Arial";
        var color = e.Foreground is SolidColorBrush b ? b.Color : Colors.Black;
        return new RunStyle(family, Math.Round(e.FontSize / Px * 2) / 2, e.FontWeight.ToOpenTypeWeight() >= 600, e.FontStyle != FontStyles.Normal, Color.FromRgb(color.R, color.G, color.B));
    }

    private static TextContent ContentOf(IEnumerable<Block> blocks)
    {
        var runs = new List<StyledRun>();
        bool firstPara = true;
        foreach (var p in blocks.OfType<Paragraph>())
        {
            if (!firstPara) runs.Add(new StyledRun("\n", runs.Count > 0 ? runs[^1].Style : RunStyle.Default));
            firstPara = false;
            Collect(p.Inlines, runs);
        }
        return TextContent.From(runs);
    }

    private static void Collect(InlineCollection inlines, List<StyledRun> runs)
    {
        foreach (var inline in inlines)
        {
            switch (inline)
            {
                case Run r: runs.Add(new StyledRun(r.Text.Replace("\r", "").Replace('\t', ' '), StyleOf(r))); break;
                case LineBreak: runs.Add(new StyledRun("\n", runs.Count > 0 ? runs[^1].Style : StyleOf(inline))); break;
                case Span s: Collect(s.Inlines, runs); break;
            }
        }
    }

    /// <summary>Ends in-place editing; commit applies the text as one undoable step.</summary>
    public void EndEdit(bool commit)
    {
        if (_editor == null) return;
        var editor = _editor;
        int id = _editId, page = _editPage;
        var newBox = _editNew;
        var start = _editStart;
        _editor = null;
        _editId = -1;
        _editPage = -1;
        _editNew = null;
        var content = ContentOf(editor.Document.Blocks);
        // a trailing empty paragraph isn't text
        while (content.Length > 0 && content.Text[^1] == '\n') content = content.Sub(0, content.Length - 1);
        (editor.Parent as Panel)?.Children.Remove(editor);
        if (commit && Doc != null)
        {
            if (newBox != null)
            {
                if (content.Text.Trim().Length > 0)
                {
                    Doc.Apply("Add Text", newBox with { Content = content });
                    SelectedBlock = newBox.Id;
                }
            }
            else if (!content.SameAs(start))
            {
                if (content.Text.Trim().Length == 0) Doc.Apply("Delete Text", Doc.Edit(id) with { Deleted = true });
                else Doc.Apply("Typing", Doc.Edit(id) with { Content = content });
            }
        }
        UpdateSelectionVisual();
        SelectionChanged?.Invoke();
    }

    public void MoveBlock(int id, double dx, double dy)
    {
        if (Locked()) return;
        if (Doc == null || !Doc.IsEditable(id) || dx == 0 && dy == 0) return;
        var st = Doc.Edit(id);
        if (st.Object is PdfObject o) Doc.Apply("Move", st with { Object = o with { Rect = Rect.Offset(o.Rect, dx, dy) } }); // a picture / shape: its own rectangle
        else Doc.Apply("Move", st with { Dx = st.Dx + dx, Dy = st.Dy + dy });
        Select(id);
    }

    public bool DeleteSelected()
    {
        if (Locked()) return false;
        if (Doc == null || SelectedBlock < 0 || IsEditing || !Doc.IsEditable(SelectedBlock)) return false;
        var id = SelectedBlock;
        Doc.Apply("Delete", Doc.Edit(id) with { Deleted = true });
        Select(-1);
        return true;
    }

    /// <summary>Esc: finish editing, else clear the selection / Add Text, else close Find.</summary>
    public bool Escape()
    {
        if (IsEditing) { EndEdit(commit: true); Focus(); return true; }
        if (_drawShape != null) { CancelInsertShape(); return true; }
        if (AddTextMode) { AddTextMode = false; AddTextDone?.Invoke(); return true; }
        if (_findBar.Visibility == Visibility.Visible) { HideFind(); return true; }
        if (SelectedBlock >= 0) { Select(-1); return true; }
        return false;
    }

    /// <summary>The style shown on the ribbon: the editor's selection, the selected block's first run, or the new-text style.</summary>
    public RunStyle CurrentStyle
    {
        get
        {
            if (_editor != null)
            {
                var sel = _editor.Selection;
                var family = sel.GetPropertyValue(TextElement.FontFamilyProperty) as FontFamily;
                var size = sel.GetPropertyValue(TextElement.FontSizeProperty) is double px ? Math.Round(px / Px * 2) / 2 : double.NaN;
                var weight = sel.GetPropertyValue(TextElement.FontWeightProperty) is FontWeight w && w.ToOpenTypeWeight() >= 600;
                var italic = sel.GetPropertyValue(TextElement.FontStyleProperty) is FontStyle fs && fs != FontStyles.Normal;
                var color = sel.GetPropertyValue(TextElement.ForegroundProperty) is SolidColorBrush b ? b.Color : Colors.Black;
                return new RunStyle(family?.Source?.Split(',')[0] ?? "", size, weight, italic, color);
            }
            if (SelectedBlock >= 0 && Doc != null) return Doc.Content(SelectedBlock).FirstStyle;
            return NewTextStyle;
        }
    }

    /// <summary>Ribbon formatting: the editor's selection (all of it when nothing is selected) or the whole selected block.</summary>
    public void ApplyFormat(string name, Func<RunStyle, RunStyle> change, DependencyProperty property, Func<object, object> editorValue)
    {
        if (Locked()) return;
        if (_editor != null)
        {
            var range = _editor.Selection.IsEmpty ? new TextRange(_editor.Document.ContentStart, _editor.Document.ContentEnd) : new TextRange(_editor.Selection.Start, _editor.Selection.End);
            range.ApplyPropertyValue(property, editorValue(range.GetPropertyValue(property)));
            if (!_editWraps) _editor.Width = NaturalWidth(_editor.Document) + 24;
            _editor.Focus();
            SelectionChanged?.Invoke();
            return;
        }
        if (SelectedBlock >= 0 && Doc != null && Doc.IsObject(SelectedBlock)) { SelectionChanged?.Invoke(); return; } // a picture / shape has no text
        if (SelectedBlock >= 0 && Doc != null && Doc.IsEditable(SelectedBlock) && !Doc.IsDeleted(SelectedBlock))
        {
            Doc.Apply(name, Doc.Edit(SelectedBlock) with { Content = Doc.Content(SelectedBlock).WithStyle(change) });
            SelectionChanged?.Invoke();
            return;
        }
        NewTextStyle = change(NewTextStyle);
        SelectionChanged?.Invoke();
    }

    #endregion

    #region Changes and patches

    private void OnPageChanged(int page, IReadOnlyCollection<int> ids)
    {
        if (!_stale.TryGetValue(page, out var rects)) _stale[page] = rects = new List<Rect>();
        foreach (var id in ids)
        {
            if (Doc.IsObject(id)) continue; // pictures and shapes are drawn by the ObjectLayer, not in the preview
            if (_knownBounds.TryGetValue(id, out var old) && !old.IsEmpty) rects.Add(old);
            var block = Doc.Block(id);
            if (block != null) rects.Add(block.Bounds);
            var now = Doc.Bounds(id);
            if (!now.IsEmpty) rects.Add(now);
            _knownBounds[id] = now;
        }
        if (_views.TryGetValue(page, out var v))
        {
            UpdatePatches(v);
            EnsureBitmap(v);
            v.Objects.InvalidateVisual();
        }
        if (SelectedBlock >= 0 && Doc.IsDeleted(SelectedBlock)) SelectedBlock = -1;
        if (_hoverObject >= 0 && Doc.ObjectOf(_hoverObject) == null) _hoverObject = -1;
        UpdateSelectionVisual();
        SelectionChanged?.Invoke();
    }

    /// <summary>Until the page's preview arrives: white over the changed areas and the current text of the blocks there.</summary>
    private void UpdatePatches(PageView v)
    {
        if (!_stale.TryGetValue(v.Page, out var rects) || rects.Count == 0 || v.Version == Doc.Versions[v.Page]) { v.Patches.Set(null, null); return; }
        var dipRects = rects.Select(r => { var d = ToDip(v.Page, r); d.Inflate(2, 2); return d; }).ToList();
        var lines = new List<(DrawnSegment Seg, double Top)>();
        var segs = new List<(string Text, RunStyle Style, Point Baseline)>();
        foreach (var id in Doc.BlockIds(v.Page))
        {
            if (Doc.IsDeleted(id)) continue;
            var bounds = Doc.Bounds(id);
            if (bounds.IsEmpty) continue;
            var dip = ToDip(v.Page, bounds);
            if (!dipRects.Any(r => r.IntersectsWith(dip))) continue;
            var layout = Doc.Layout(id);
            var block = Doc.Block(id);
            foreach (var l in layout.Lines)
                foreach (var s in l.Segments) segs.Add((s.Text, s.Style, new Point(ToDip(v.Page, new Rect(s.X, s.Baseline, 0, 0)).X, BaselineToDip(v.Page, s.Baseline))));
            if (block != null)
                foreach (var k in layout.Kept)
                {
                    var line = block.Lines[k];
                    double x = line.Left;
                    for (int c = 0; c < line.Content.Runs.Count; c++)
                    {
                        var run = line.Content.Runs[c];
                        segs.Add((run.Text, run.Style, new Point(ToDip(v.Page, new Rect(x, line.Baseline, 0, 0)).X, BaselineToDip(v.Page, line.Baseline))));
                        x += PdfTextMeasure.Width(run.Text, run.Style);
                    }
                }
        }
        v.Patches.Set(dipRects, segs, dipRects.Select(r => PageColorAround(v, r)).ToList());
    }

    /// <summary>Draws the pending patches (white areas + text) in page DIPs.</summary>
    private sealed class PatchLayer : FrameworkElement
    {
        private List<Rect> _rects;
        private List<(string Text, RunStyle Style, Point Baseline)> _segs;

        private List<Color> _colors;

        public void Set(List<Rect> rects, List<(string, RunStyle, Point)> segs, List<Color> colors = null)
        {
            _rects = rects;
            _segs = segs;
            _colors = colors;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            if (_rects == null) return;
            for (int i = 0; i < _rects.Count; i++)
                dc.DrawRectangle(_colors != null && i < _colors.Count ? new SolidColorBrush(_colors[i]) : Brushes.White, null, _rects[i]);
            if (_segs == null) return;
            var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            foreach (var (text, s, at) in _segs)
            {
                if (string.IsNullOrEmpty(text)) continue;
                var tf = new Typeface(SafeFonts.Family(s.Family), s.Italic ? FontStyles.Italic : FontStyles.Normal, s.Bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal);
                var ft = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, tf, s.Size * Px, new SolidColorBrush(s.Color), dpi);
                dc.DrawText(ft, new Point(at.X, at.Y - ft.Baseline));
            }
        }
    }

    #endregion

    #region Navigation

/// <summary>A point inside a block's first line (xFraction across it), in screen pixels; null when the page isn't shown (self-test input).</summary>
    public Point? BlockScreenPoint(int id, double xFraction)
    {
        if (Doc == null) return null;
        int page = Doc.PageOf(id);
        var bounds = Doc.Bounds(id);
        if (page < 0 || bounds.IsEmpty) return null;
        ScrollToPage(page, bounds);
        UpdateLayout();
        if (!_views.TryGetValue(page, out var v)) return null;
        var block = Doc.Block(id);
        double y = block != null && Doc.State(id) == null ? block.Lines[0].Baseline + block.Lines[0].Size * 0.3 : bounds.Y + bounds.Height / 2;
        double x0 = block != null && Doc.State(id) == null ? block.Lines[0].Left : bounds.Left;
        double x1 = block != null && Doc.State(id) == null ? block.Lines[0].Right : bounds.Right;
        var dip = new Point(ToDip(page, new Rect(x0 + (x1 - x0) * xFraction, y, 0, 0)).X, BaselineToDip(page, y));
        return v.Overlay.PointToScreen(dip);
    }

    /// <summary>The editor's area in screen pixels (self-test).</summary>
    public Rect EditorScreenRect => _editor == null || !_editor.IsVisible ? Rect.Empty
        : new Rect(_editor.PointToScreen(new Point(0, 0)), _editor.PointToScreen(new Point(_editor.ActualWidth, _editor.ActualHeight)));

    public void ScrollToPage(int page, Rect userArea)
    {
        if (Doc == null || page < 0 || page >= _tops.Length) return;
        double y = _tops[page];
        if (!userArea.IsEmpty && Doc.Text[page] != null)
        {
            var r = ToDip(page, userArea);
            double top = y + r.Y * _zoom, bottom = y + r.Bottom * _zoom;
            if (top >= _scroller.VerticalOffset && bottom <= _scroller.VerticalOffset + _scroller.ViewportHeight) return;
            _scroller.ScrollToVerticalOffset(Math.Max(0, top - _scroller.ViewportHeight / 3));
        }
        else _scroller.ScrollToVerticalOffset(Math.Max(0, y - 10));
        _scroller.UpdateLayout();
        UpdateVisible();
    }

    #endregion

    #region Find and replace

    public bool IsFindOpen => _findBar.Visibility == Visibility.Visible;

    public void ShowFind(bool replace)
    {
        if (IsEditing) EndEdit(commit: true);
        _findBar.Visibility = Visibility.Visible;
        _replaceRow.Visibility = replace ? Visibility.Visible : Visibility.Collapsed;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () => { _findBox.Focus(); _findBox.SelectAll(); });
    }

    public void HideFind()
    {
        _findBar.Visibility = Visibility.Collapsed;
        ClearHighlight();
        _match = null;
        Focus();
    }

    public string FindText { get => _findBox.Text; set => _findBox.Text = value; }
    public string ReplaceText { get => _replaceBox.Text; set => _replaceBox.Text = value; }
    public bool MatchCase { get => _matchCase.IsChecked == true; set => _matchCase.IsChecked = value; }
    public (int Page, int Id, int Index, int Length)? CurrentMatch => _match;

    /// <summary>All matches in reading order (pages whose text is known).</summary>
    public List<(int Page, int Id, int Index, int Length)> FindAll(string query, bool matchCase)
    {
        var result = new List<(int, int, int, int)>();
        if (Doc == null || string.IsNullOrEmpty(query)) return result;
        var cmp = matchCase ? StringComparison.Ordinal : StringComparison.CurrentCultureIgnoreCase;
        for (int p = 0; p < Doc.PageCount; p++)
        {
            if (!Doc.HasText(p)) continue;
            foreach (var id in Doc.BlockIds(p))
            {
                if (Doc.IsDeleted(id)) continue;
                var text = Doc.Content(id).Text;
                for (int i = text.IndexOf(query, cmp); i >= 0; i = text.IndexOf(query, i + Math.Max(1, query.Length), cmp))
                    result.Add((p, id, i, query.Length));
            }
        }
        return result;
    }

    public void FindNext(bool forward)
    {
        var query = _findBox.Text;
        if (string.IsNullOrEmpty(query) || Doc == null) return;
        if (Enumerable.Range(0, Doc.PageCount).Any(p => !Doc.HasText(p)))
        {
            _findStatus.Text = "Reading...";
            EnsureAllText(() => FindNext(forward));
            return;
        }
        var all = FindAll(query, MatchCase);
        if (all.Count == 0) { _findStatus.Text = "No results"; _match = null; ClearHighlight(); return; }
        int index;
        if (_match is { } m)
        {
            int cur = all.FindIndex(x => x == m);
            if (cur < 0) cur = all.FindIndex(x => x.Page > m.Page || x.Page == m.Page && x.Id >= m.Id) - (forward ? 1 : 0);
            index = forward ? cur + 1 : cur - 1;
        }
        else
        {
            index = all.FindIndex(x => x.Page >= _currentPage);
            if (index < 0) index = 0;
            if (!forward) index = index - 1;
        }
        index = (index % all.Count + all.Count) % all.Count;
        ShowMatch(all[index]);
        _findStatus.Text = $"{index + 1} of {all.Count}";
    }

    private void ShowMatch((int Page, int Id, int Index, int Length) m)
    {
        _match = m;
        ScrollToPage(m.Page, Doc.Bounds(m.Id));
        Select(m.Id);
        ClearHighlight();
        if (!_views.TryGetValue(m.Page, out var v)) return;
        var area = MatchArea(m);
        if (area.IsEmpty) return;
        ShowRect(v.Highlight, ToDip(m.Page, area));
    }

    /// <summary>The match's area: exact on unchanged original text, the whole block otherwise.</summary>
    private Rect MatchArea((int Page, int Id, int Index, int Length) m)
    {
        var block = Doc.Block(m.Id);
        if (block == null || Doc.State(m.Id) != null) return Doc.Bounds(m.Id);
        int at = 0;
        Rect result = Rect.Empty;
        for (int i = 0; i < block.Lines.Count; i++)
        {
            var line = block.Lines[i];
            int len = line.Content.Length;
            int s = Math.Max(m.Index, at), e = Math.Min(m.Index + m.Length, at + len);
            if (s < e && line.CharLeft.Length >= len)
            {
                var r = new Rect(line.CharLeft[s - at], line.Baseline - line.Size * 0.25, Math.Max(1, line.CharRight[e - 1 - at] - line.CharLeft[s - at]), line.Size * 1.15);
                result = result.IsEmpty ? r : Rect.Union(result, r);
            }
            at += len + block.Separator(i).Length;
        }
        return result.IsEmpty ? Doc.Bounds(m.Id) : result;
    }

    private void ClearHighlight()
    {
        foreach (var v in _views.Values) v.Highlight.Visibility = Visibility.Collapsed;
    }

    /// <summary>Replaces the current match (then finds the next one). False when there is none or it can't be edited.</summary>
    public bool ReplaceCurrent()
    {
        if (Locked()) { _findStatus.Text = "Not allowed"; return false; }
        if (_match is not { } m || Doc == null) { FindNext(true); return false; }
        if (!Doc.IsEditable(m.Id)) { _findStatus.Text = "Can't be edited"; Message?.Invoke("This text can't be edited."); return false; }
        var content = Doc.Content(m.Id);
        if (m.Index + m.Length > content.Length) { _match = null; FindNext(true); return false; }
        Doc.Apply("Replace", Doc.Edit(m.Id) with { Content = content.Replace(m.Index, m.Length, _replaceBox.Text) });
        _match = (m.Page, m.Id, m.Index + _replaceBox.Text.Length - 1, 0); // continue after the replacement
        FindNext(true);
        return true;
    }

    /// <summary>Replaces every match in editable text as one undoable step; returns the count.</summary>
    public int ReplaceAll()
    {
        if (Locked()) { _findStatus.Text = "Not allowed"; return 0; }
        var query = _findBox.Text;
        if (string.IsNullOrEmpty(query) || Doc == null) return 0;
        if (Enumerable.Range(0, Doc.PageCount).Any(p => !Doc.HasText(p)))
        {
            _findStatus.Text = "Reading...";
            EnsureAllText(() => ReplaceAll());
            return 0;
        }
        var all = FindAll(query, MatchCase);
        var states = new List<BlockState>();
        int count = 0, locked = 0;
        foreach (var group in all.GroupBy(x => x.Id))
        {
            if (!Doc.IsEditable(group.Key)) { locked += group.Count(); continue; }
            var content = Doc.Content(group.Key);
            foreach (var m in group.OrderByDescending(x => x.Index)) { content = content.Replace(m.Index, m.Length, _replaceBox.Text); count++; }
            states.Add(Doc.Edit(group.Key) with { Content = content });
        }
        if (states.Count > 0) Doc.Apply("Replace All", states.ToArray());
        _match = null;
        ClearHighlight();
        _findStatus.Text = count == 0 ? "No results" : $"Replaced {count}";
        Message?.Invoke($"Replaced {count} occurrence{(count == 1 ? "" : "s")}" + (locked > 0 ? $"; {locked} in text that can't be edited." : "."));
        return count;
    }

    #endregion

    /// <summary>Re-requests renders of the visible pages (after the page's text arrived or a theme change).</summary>
    public void Refresh()
    {
        foreach (var v in _views.Values) { UpdateBanner(v); EnsureBitmap(v); v.Objects.InvalidateVisual(); }
        UpdateSelectionVisual();
    }
}
