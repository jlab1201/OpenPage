using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using OpenPage.Controls;
using OpenPage.Dialogs;
using OpenPage.Document;
using OpenPage.Document.Shapes;
using OpenPage.Services;

namespace OpenPage;

/*
 * Insert › Shapes and the Shape Format tab (Word's drawing tools). The model is Document/Shapes (ShapeElement, an Image,
 * so shapes are floating objects like pictures and share MainWindow.PictureLayout.cs: wrap, Position, Arrange, Align,
 * Rotate, the Layout dialog, the Layout Options button, dragging, z-order, undo through ReplacePicture).
 *  - Drawing: a gallery item arms ShapeEditLayer's drawing tool (crosshair); drag draws the box (Shift: square, 15° for
 *    lines), a click inserts a 1" × 1" shape (a 1" line), Esc cancels. New shapes are In Front of Text, anchored at the
 *    paragraph under them (column / paragraph relative, like Word), with the Office theme style.
 *  - Editing: ShapeEditLayer draws the 8 resize handles, the rotation handle, the yellow adjust handles (or a line's two
 *    end handles) and reports drags; each result is one ReplacePicture (one undo step). Adjust handles go through the
 *    geometry engine's SolveHandle, so they work for every preset. Arrow keys nudge (Ctrl: 1 px), Delete deletes.
 *  - Text: double-click, typing with a shape selected, or Edit Text opens a RichTextBox over the shape's text area
 *    (ShapeTextEditLayer) with all Home tab formatting (it becomes the ActiveEditor); Esc or a click elsewhere commits the
 *    text (one undo step).
 */
public partial class MainWindow
{
    private ShapeEditLayer _shapeLayer;
    private ShapeTextEditLayer _shapeTextLayer;
    private TabItem _shapeTab;
    private TextBox _shapeHeightBox, _shapeWidthBox;
    private ShapeItem _drawItem;
    private RichTextBox _shapeBox;
    private ShapeElement _shapeEditing;

    /// <summary>True while the text of a shape is edited in place.</summary>
    public bool IsEditingShapeText => _shapeBox != null;

    private void InitShapes()
    {
        _shapeLayer = new ShapeEditLayer();
        PageHost.Children.Insert(PageHost.Children.IndexOf(_frontPictures) + 1, _shapeLayer);
        _shapeTextLayer = new ShapeTextEditLayer();
        PageHost.Children.Add(_shapeTextLayer);
        _shapeLayer.Resized += r =>
        {
            if (SelectedShape() is ShapeElement s) ApplyShapeRect(s, r);
            else if (SelectedPicture() is Image img && !Editor.IsReadOnly) ApplyPictureRect(img, r); // MainWindow.PictureLayout.cs
        };
        _shapeLayer.Rotated += a =>
        {
            if (SelectedShape() is ShapeElement s) RotateShapeTo(s, a);
            else if (SelectedPicture() is Image img && !Editor.IsReadOnly) RotatePictureTo(img, a);
        };
        _shapeLayer.Adjusted += (i, p) => { if (SelectedShape() is ShapeElement s) AdjustShape(s, i, p); };
        _shapeLayer.LineMoved += (a, b) => { if (SelectedShape() is ShapeElement s) MoveLineEnds(s, a, b); };
        _shapeLayer.DrawCompleted += (a, b) => FinishDrawing(a, b);
        _shapeLayer.ScribbleCompleted += pts => FinishScribble(pts);
        _shapeLayer.AdjustPreview = AdjustPreview;
        PreviewKeyDown += Shapes_PreviewKeyDown;
        Editor.PreviewTextInput += Shapes_PreviewTextInput;
        Editor.PreviewMouseLeftButtonDown += (_, _) => { if (_shapeBox != null) EndShapeTextEdit(select: false); };
        PageFront.PreviewMouseLeftButtonDown += (_, _) => { if (_shapeBox != null) EndShapeTextEdit(select: false); };
        EventManager.RegisterClassHandler(typeof(ShapeElement), UIElement.PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler((s, e) =>
        {
            // In-line and wrapped shapes: double-click edits the text (MainWindow.PictureDrag.cs selects and drags them).
            if (s is not ShapeElement shape || e.ClickCount != 2 || IsEditingHeaderFooter || DocHelpers.FindAncestor<FlowDocument>(PictureLayouts.ContainerOf(shape)) != Editor.Document) return;
            e.Handled = true;
            SelectPicture(shape);
            BeginShapeTextEdit(shape);
        }));
        PagesChanged += () => { PositionShapeBox(); };
        BuildShapeTab();
    }

    private ShapeElement SelectedShape() => SelectedPicture() as ShapeElement;

    #region Gallery

    /// <summary>The Shapes gallery: icon buttons grouped like Word's (Lines, Rectangles, Basic Shapes...).</summary>
    private FrameworkElement BuildShapeGallery(Action<ShapeItem> pick, bool includeLines = true)
    {
        var root = new StackPanel { Width = 286 };
        foreach (var (group, items) in ShapeCatalog.Groups)
        {
            if (!includeLines && group == "Lines") continue;
            root.Children.Add(new TextBlock { Text = group, FontWeight = FontWeights.SemiBold, Margin = new Thickness(2, 6, 0, 3), FontSize = 12 }
                .Bind(TextBlock.ForegroundProperty, "TextBrush"));
            var wrap = new WrapPanel();
            foreach (var item in items)
            {
                var it = item;
                var b = new Button
                {
                    Width = 26, Height = 26, Padding = new Thickness(2), Margin = new Thickness(1), Focusable = false, ToolTip = item.Name,
                    Background = Brushes.Transparent, BorderThickness = new Thickness(0), Cursor = Cursors.Hand,
                    Content = new Image { Source = ShapeRenderer.Icon(item), Width = 20, Height = 20 },
                    Tag = item.Key,
                };
                b.Click += (_, _) => pick(it);
                wrap.Children.Add(b);
            }
            root.Children.Add(wrap);
        }
        return new ScrollViewer { Content = root, MaxHeight = 560, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false };
    }

    private Popup _shapePopup;

    private void ShowShapeGallery(FrameworkElement target, Action<ShapeItem> pick, bool includeLines = true)
    {
        if (_shapePopup != null) _shapePopup.IsOpen = false;
        Popup popup = null;
        var gallery = BuildShapeGallery(item => { popup.IsOpen = false; pick(item); }, includeLines);
        popup = PopupHelper.Create(target, gallery);
        _shapePopup = popup;
        popup.IsOpen = true;
    }

    private void InsertShapes_Click(object sender, RoutedEventArgs e) => ShowShapeGallery((FrameworkElement)sender, StartDrawing);

    #endregion

    #region Drawing

    /// <summary>Arms the drawing tool with a gallery item (crosshair on the page; Esc cancels).</summary>
    private void StartDrawing(ShapeItem item)
    {
        EndShapeTextEdit(select: false);
        if (IsEditingHeaderFooter || IsEditingNote) { Flash("Shapes can be inserted in the main text."); return; }
        if (Editor.IsReadOnly) return;
        _drawItem = item;
        _shapeLayer.BeginDraw(ShapeCatalog.IsLine(item.Preset), item.Preset == "scribble");
        Flash(item.Preset == "scribble" ? "Drag to draw (Esc to cancel)" : "Click and drag on the page to draw the shape; Shift keeps the proportions (Esc to cancel)");
    }

    private void CancelDrawing()
    {
        _drawItem = null;
        _shapeLayer?.CancelDraw();
    }

    private void FinishDrawing(Point start, Point end)
    {
        var item = _drawItem;
        _drawItem = null;
        if (item == null) return;
        var info = ShapeCatalog.NewShape(item);
        bool line = info.IsLine;
        if ((end - start).Length < 3) end = line ? start + new Vector(96, 0) : start + new Vector(96, 96); // a click: 1" shape / line
        var rect = new Rect(start, end);
        if (!line) rect = new Rect(rect.X, rect.Y, Math.Max(4, rect.Width), Math.Max(4, rect.Height));
        InsertShape(info, rect, line && end.X < start.X, line && end.Y < start.Y);
    }

    private void FinishScribble(List<Point> points)
    {
        _drawItem = null;
        if (points.Count < 2) return;
        var minX = points.Min(p => p.X); var minY = points.Min(p => p.Y);
        var w = Math.Max(2, points.Max(p => p.X) - minX); var h = Math.Max(2, points.Max(p => p.Y) - minY);
        long W = Units.PxToEmu(w), H = Units.PxToEmu(h);
        string Pt(Point p) => $"<a:pt x=\"{Units.PxToEmu(p.X - minX)}\" y=\"{Units.PxToEmu(p.Y - minY)}\"/>";
        var sb = new System.Text.StringBuilder("<a:custGeom xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\"><a:avLst/><a:gdLst/><a:ahLst/><a:cxnLst/>");
        sb.Append("<a:rect l=\"l\" t=\"t\" r=\"r\" b=\"b\"/><a:pathLst><a:path w=\"").Append(W).Append("\" h=\"").Append(H).Append("\" fill=\"none\">");
        sb.Append("<a:moveTo>").Append(Pt(points[0])).Append("</a:moveTo>");
        foreach (var p in points.Skip(1)) sb.Append("<a:lnTo>").Append(Pt(p)).Append("</a:lnTo>");
        sb.Append("</a:path></a:pathLst></a:custGeom>");
        var info = ShapeDefaults.New("line") with { Preset = "custom", CustomGeometry = sb.ToString(), Line = new ShapeLine(false, ShapeDefaults.Accent, 12700) };
        InsertShape(info, new Rect(minX, minY, w, h), false, false);
    }

    /// <summary>Inserts a new In Front of Text shape at a rectangle of the page view (Editor coordinates). One undo step.</summary>
    public ShapeElement InsertShape(ShapeInfo info, Rect rect, bool flipH = false, bool flipV = false)
    {
        if (Editor.Document == null) return null;
        var el = ShapeElement.Create(info, Math.Max(1, rect.Width), Math.Max(1, rect.Height));
        if (InsertInFront(el, rect, flipH, flipV) == null) return null;
        if (_shapeTab.Visibility == Visibility.Visible) Ribbon.SelectedItem = _shapeTab;
        return el;
    }

    /// <summary>
    /// Inserts a picture or shape In Front of Text at a rectangle of the page view (Editor coordinates), anchored at the
    /// paragraph under its top, and selects it. One undo step. (Shapes; Insert › Signature, MainWindow.Signature.cs.)
    /// </summary>
    private Image InsertInFront(Image el, Rect rect, bool flipH = false, bool flipV = false)
    {
        if (Editor.Document == null) return null;
        if (_pages.Count == 0) RepaginateNow(true);
        if (_pages.Count == 0) return null;
        var pageIndex = PageIndexAt(Math.Max(0, rect.Top));
        var page = _pages[pageIndex];
        // Anchor: the paragraph at the shape's top on that page (Word anchors to the nearest paragraph).
        var probe = new Point(_page.Margins.Left + 2, Math.Clamp(rect.Top, page.ContentTop + 1, Math.Max(page.ContentTop + 1, page.ContentBottom - 1)));
        var para = Editor.GetPositionFromPoint(probe, true)?.Paragraph ?? Editor.CaretPosition.Paragraph
                   ?? Editor.Document.Blocks.OfType<Paragraph>().FirstOrDefault();
        if (para == null) return null;
        var paraTop = para.ContentStart.GetInsertionPosition(LogicalDirection.Forward).GetCharacterRect(LogicalDirection.Forward).Top;
        if (double.IsInfinity(paraTop) || double.IsNaN(paraTop)) paraTop = page.ContentTop;
        var others = OtherLayouts(null).ToList();
        var top = others.Where(o => o.IsFloating).Select(o => o.RelativeHeight).DefaultIfEmpty(251659263u).Max();
        PictureLayouts.SetLayout(el, PictureLayoutInfo.Default with
        {
            Wrap = PictureWrap.InFrontOfText, RelativeHeight = top + 1,
            HRelative = "column", HOffset = Units.PxToEmu(rect.X - _page.Margins.Left),
            VRelative = "paragraph", VOffset = Units.PxToEmu(rect.Y - paraTop),
            DistL = 114300, DistR = 114300, FlipH = flipH, FlipV = flipV,
        });
        Editor.BeginChange();
        try
        {
            var c = PictureLayouts.BuildContainer(el, _page);
            if (para.Inlines.FirstInline is Inline first) para.Inlines.InsertBefore(first, c);
            else para.Inlines.Add(c);
        }
        finally { Editor.EndChange(); }
        EmbeddedRepair.Flush(Editor);
        MarkDirty();
        _changedSinceAutosave = true;
        _hasFloatingPictures = true;
        Editor.UpdateLayout();
        RefreshFloatingPictures();
        SchedulePagination();
        SelectPicture(el);
        UpdatePictureTab();
        return el;
    }

    #endregion

    #region Selection chrome

    /// <summary>Selection hook (MainWindow.PictureLayout.cs UpdatePictureChrome): frame and handles of the selected shape or picture.</summary>
    private void UpdateShapeChrome(Image img, Rect? rect)
    {
        if (_shapeLayer == null) return;
        if (img is not null and not ShapeElement && rect is Rect { IsEmpty: false } box)
        {
            var pl = PictureLayouts.LayoutOf(img);
            var source = img.Source;
            _shapeLayer.SetSelection(new ShapeSelectionInfo
            {
                Rect = box, Angle = pl.RotationDegrees, IsPicture = true, Locked = Editor.IsReadOnly, Zoom = ZoomTransform.ScaleX, MaxBoxWidth = PictureRoom(img),
                DrawPreview = (dc, r, angle) => FloatingPictureLayer.DrawPicture(dc, source, r, pl with { Rotation = (int)Math.Round(angle * 60000) }),
            });
            return;
        }
        var s = img as ShapeElement;
        if (s?.Shape == null || rect is not Rect r || r.IsEmpty || _shapeBox != null) { _shapeLayer.SetSelection(null); return; }
        var l = PictureLayouts.LayoutOf(s);
        var sel = new ShapeSelectionInfo { Rect = r, Angle = l.RotationDegrees, IsLine = s.Shape.IsLine };
        var c = new Point(r.X + r.Width / 2, r.Y + r.Height / 2);
        Point ToLayer(Point local) => RotatePoint(new Point(r.X + (l.FlipH ? r.Width - local.X : local.X), r.Y + (l.FlipV ? r.Height - local.Y : local.Y)), c, sel.Angle);
        if (sel.IsLine)
        {
            sel.LineStart = ToLayer(new Point(0, 0));
            sel.LineEnd = ToLayer(new Point(r.Width, r.Height));
        }
        var geo = s.Shape.Evaluate(r.Width, r.Height);
        if (geo != null) sel.Adjust.AddRange(geo.Handles.Select(h => ToLayer(h.Pos)));
        _shapeLayer.SetSelection(sel);
    }

    private static Point RotatePoint(Point p, Point c, double deg)
    {
        var a = deg * Math.PI / 180;
        double dx = p.X - c.X, dy = p.Y - c.Y;
        return new Point(c.X + dx * Math.Cos(a) - dy * Math.Sin(a), c.Y + dx * Math.Sin(a) + dy * Math.Cos(a));
    }

    /// <summary>A point of the page view in the shape's own (unrotated, unflipped) coordinates.</summary>
    private static Point ToShapeLocal(Rect r, PictureLayoutInfo l, Point p)
    {
        var c = new Point(r.X + r.Width / 2, r.Y + r.Height / 2);
        var q = RotatePoint(p, c, -l.RotationDegrees);
        double x = q.X - r.X, y = q.Y - r.Y;
        if (l.FlipH) x = r.Width - x;
        if (l.FlipV) y = r.Height - y;
        return new Point(x, y);
    }

    /// <summary>The selected shape's rectangle (Editor coordinates, unrotated).</summary>
    private Rect? ShapeRect(ShapeElement s)
    {
        var l = PictureLayouts.LayoutOf(s);
        if (l.IsOverlay)
            return _behindPictures.Items.Concat(_frontPictures.Items).FirstOrDefault(i => ReferenceEquals(i.Image, s))?.Rect ?? OverlayRect(s, l, out _);
        return CurrentPictureRect(s);
    }

    private Geometry AdjustPreview(int index, Point p)
    {
        if (SelectedShape() is not ShapeElement s || ShapeRect(s) is not Rect r) return null;
        var l = PictureLayouts.LayoutOf(s);
        var adj = PresetGeometry.SolveHandle(s.Shape.Geometry(), r.Width, r.Height, s.Shape.Adj, index, ToShapeLocal(r, l, p));
        var geo = PresetGeometry.Evaluate(s.Shape.Geometry(), r.Width, r.Height, adj);
        var outline = geo.Outline().Clone();
        var t = new TransformGroup();
        t.Children.Add(new TranslateTransform(r.X, r.Y));
        if (PictureLayouts.TransformAround(l, r) is Transform around) t.Children.Add(around);
        outline.Transform = t;
        return outline;
    }

    #endregion

    #region Changing a shape

    /// <summary>Replaces a shape with a copy holding new properties (one undo step); returns the new element.</summary>
    private ShapeElement ReplaceShape(ShapeElement s, ShapeInfo info, double? width = null, double? height = null, PictureLayoutInfo layout = null)
    {
        if (s == null || info == null) return s;
        return ReplacePicture(s, layout ?? PictureLayouts.LayoutOf(s), width, height, modify: c => ((ShapeElement)c).Shape = info) as ShapeElement;
    }

    private ShapeElement ChangeSelectedShape(Func<ShapeInfo, ShapeInfo> change)
    {
        var s = SelectedShape() ?? _shapeEditing;
        if (s?.Shape == null) return null;
        var current = _shapeEditing == s && _shapeBox != null ? s.Shape with { Text = ShapeText.FromFlowDocument(_shapeBox.Document) } : s.Shape;
        var next = change(current);
        if (next == null || next == s.Shape) return s;
        return ReplaceShape(s, next);
    }

    /// <summary>Moves / resizes a shape to a rectangle (Editor coordinates); flips and rotation optionally replaced.</summary>
    private ShapeElement ApplyShapeRect(ShapeElement s, Rect target, bool? flipH = null, bool? flipV = null, int? rotation = null)
    {
        var l = PictureLayouts.LayoutOf(s);
        var next = l with { FlipH = flipH ?? l.FlipH, FlipV = flipV ?? l.FlipV, Rotation = rotation ?? l.Rotation };
        if (l.IsOverlay && OverlayRect(s, l with { HAlign = null, HOffset = 0, VAlign = null, VOffset = 0 }, out _) is Rect origin)
            next = next with { HAlign = null, HOffset = Units.PxToEmu(target.X - origin.X), VAlign = null, VOffset = Units.PxToEmu(target.Y - origin.Y) };
        return ReplacePicture(s, next, Math.Max(1, target.Width), Math.Max(1, target.Height)) as ShapeElement;
    }

    private ShapeElement RotateShapeTo(ShapeElement s, double degrees)
    {
        var rot = (int)(Math.Round(degrees * 60000) % 21600000);
        if (rot < 0) rot += 21600000;
        return ReplacePicture(s, PictureLayouts.LayoutOf(s) with { Rotation = rot }) as ShapeElement;
    }

    private ShapeElement AdjustShape(ShapeElement s, int index, Point layerPoint)
    {
        if (ShapeRect(s) is not Rect r) return s;
        var l = PictureLayouts.LayoutOf(s);
        var adj = PresetGeometry.SolveHandle(s.Shape.Geometry(), r.Width, r.Height, s.Shape.Adj, index, ToShapeLocal(r, l, layerPoint));
        return ReplaceShape(s, s.Shape with { Adjust = ShapeInfo.FormatAdjust(adj) });
    }

    private ShapeElement MoveLineEnds(ShapeElement s, Point a, Point b)
    {
        var rect = new Rect(a, b);
        return ApplyShapeRect(s, rect, b.X < a.X, b.Y < a.Y, 0);
    }

    private ShapeElement NudgeShape(ShapeElement s, Vector delta)
    {
        if (ShapeRect(s) is not Rect r) return s;
        if (!PictureLayouts.LayoutOf(s).IsOverlay) return s; // in-line / wrapped shapes move with the text
        r.Offset(delta);
        return ApplyShapeRect(s, r);
    }

    private ShapeElement SetShapeSize(double? width, double? height)
    {
        var s = SelectedShape();
        if (s == null || ShapeRect(s) is not Rect r) return s;
        var target = new Rect(r.X, r.Y, width ?? r.Width, height ?? r.Height);
        return ApplyShapeRect(s, target);
    }

    private ShapeElement ChangeShapePreset(string preset)
    {
        return ChangeSelectedShape(x => x with
        {
            Preset = preset, Adjust = "", CustomGeometry = null,
            Line = ShapeCatalog.IsLine(preset) || x.IsLine ? x.Line with { Head = ShapeCatalog.IsLine(preset) ? x.Line.Head : "none", Tail = ShapeCatalog.IsLine(preset) ? x.Line.Tail : "none" } : x.Line,
        });
    }

    /// <summary>The quick styles (Shape Styles gallery): theme colored fill, colored outline, intense effect.</summary>
    private static readonly string[] ThemeAccents = { "4472C4", "ED7D31", "A5A5A5", "FFC000", "5B9BD5", "70AD47" };

    private static Color Hex(string h) => (Color)ColorConverter.ConvertFromString("#" + h);

    private static Color Shade(Color c) => ShapeColors.Apply(c, new[] { ("shade", 50000.0) });

    private static (string Name, Func<ShapeInfo, ShapeInfo> Apply, Color Fill, Color Line, Color Text)[] QuickStyles()
    {
        var list = new List<(string, Func<ShapeInfo, ShapeInfo>, Color, Color, Color)>();
        for (int i = 0; i < ThemeAccents.Length; i++)
        {
            var c = Hex(ThemeAccents[i]);
            var n = i + 1;
            list.Add(($"Colored Fill - Accent {n}", s => Restyle(s, ShapeFill.Solid(c), new ShapeLine(false, Shade(c), 12700), Colors.White, false), c, Shade(c), Colors.White));
        }
        for (int i = 0; i < ThemeAccents.Length; i++)
        {
            var c = Hex(ThemeAccents[i]);
            var n = i + 1;
            list.Add(($"Colored Outline - Accent {n}", s => Restyle(s, ShapeFill.Solid(Colors.White), new ShapeLine(false, c, 12700), c, false), Colors.White, c, c));
        }
        for (int i = 0; i < ThemeAccents.Length; i++)
        {
            var c = Hex(ThemeAccents[i]);
            var n = i + 1;
            var light = ShapeColors.Apply(c, new[] { ("tint", 60000.0) });
            list.Add(($"Intense Effect - Accent {n}", s => Restyle(s, new ShapeFill(ShapeFillKind.Gradient, light, c, 90), ShapeLine.NoLine, Colors.White, true), c, c, Colors.White));
        }
        return list.ToArray();
    }

    private static ShapeInfo Restyle(ShapeInfo s, ShapeFill fill, ShapeLine line, Color text, bool shadow)
    {
        if (s.IsLine) return s with { Line = s.Line with { None = false, Color = line.None ? fill.Color : line.Color } };
        return WithTextColor(s with { Fill = fill, Line = line with { Head = s.Line.Head, Tail = s.Line.Tail }, Effects = s.Effects with { Shadow = shadow } }, text);
    }

    private static ShapeInfo WithTextColor(ShapeInfo s, Color c) => s with
    {
        TextDefaults = s.TextDefaults with { Color = c },
        Text = new ShapeText(s.Text.Paragraphs.Select(p => new ShapeParagraph(p.Alignment, p.Runs.Select(r => r with { Color = c })))),
    };

    #endregion

    #region Text in shapes

    /// <summary>Opens the in-place text editor of a shape (typed: characters to insert at the end).</summary>
    public bool BeginShapeTextEdit(ShapeElement s, string typed = null)
    {
        if (s?.Shape == null || Editor.IsReadOnly || IsEditingHeaderFooter) return false;
        if (_shapeBox != null) EndShapeTextEdit(select: false);
        if (DocHelpers.FindAncestor<FlowDocument>(PictureLayouts.ContainerOf(s)) != Editor.Document) return false;
        if (s.Shape.IsLine || s.Shape.CustomGeometry != null && s.Shape.Text.IsEmpty && s.Shape.Fill.Kind == ShapeFillKind.None) return false;
        var align = s.Shape.IsTextBox ? TextAlignment.Left : TextAlignment.Center;
        var doc = s.Shape.Text.ToFlowDocument(s.Shape.TextDefaults, align);
        var box = new RichTextBox
        {
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Padding = new Thickness(0),
            AcceptsTab = true,
            AcceptsReturn = true,
            IsInactiveSelectionHighlightEnabled = true,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            FocusVisualStyle = null,
            Document = doc,
            CaretBrush = new SolidColorBrush(s.Shape.TextDefaults.Color.A == 0 ? Colors.Black : s.Shape.TextDefaults.Color), // visible on the shape's fill
        };
        SafePaste.Attach(box); // pasted rich text: no font locations, no unsafe links (Document/SafePaste.cs)
        doc.PagePadding = new Thickness(0);
        TextOptions.SetTextFormattingMode(box, TextFormattingMode.Ideal);
        box.Loaded += (_, _) => doc.PagePadding = new Thickness(0);
        box.SpellCheck.IsEnabled = SpellCheckBox.IsChecked == true;
        box.SelectionChanged += (_, _) => { if (box == _shapeBox) UpdateToolbar(); };
        box.TextChanged += (_, _) => { if (box == _shapeBox) Dispatcher.BeginInvoke(DispatcherPriority.Render, PositionShapeBox); };
        box.SizeChanged += (_, _) => PositionShapeBox();
        _shapeTextLayer.Children.Add(box);
        _shapeBox = box;
        _shapeEditing = s;
        s.HideText = true;
        _frontPictures.InvalidateVisual();
        _behindPictures.InvalidateVisual();
        _shapeLayer.SetSelection(null);
        RetargetCommandButtons(box);
        PositionShapeBox();
        UpdateLayout();
        PositionShapeBox();
        box.Focus();
        Keyboard.Focus(box);
        box.CaretPosition = doc.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
        if (!string.IsNullOrEmpty(typed))
        {
            box.Selection.Text = typed;
            box.CaretPosition = box.Selection.End;
        }
        UpdateToolbar();
        return true;
    }

    /// <summary>Places the text editor over the shape's text area (rotated with the shape).</summary>
    private void PositionShapeBox()
    {
        if (_shapeBox == null || _shapeEditing == null) return;
        if (ShapeRect(_shapeEditing) is not Rect r || r.IsEmpty) return;
        Point origin;
        try { origin = Editor.TranslatePoint(new Point(), _shapeTextLayer); }
        catch (InvalidOperationException) { return; }
        var s = _shapeEditing.Shape;
        var l = PictureLayouts.LayoutOf(_shapeEditing);
        var geo = s.Evaluate(r.Width, r.Height);
        var area = ShapeRenderer.TextArea(s, geo?.TextRect ?? new Rect(0, 0, r.Width, r.Height));
        if (l.FlipH) area = new Rect(r.Width - area.Right, area.Y, area.Width, area.Height);
        if (l.FlipV) area = new Rect(area.X, r.Height - area.Bottom, area.Width, area.Height);
        if (double.IsNaN(_shapeBox.Width) || Math.Abs(_shapeBox.Width - area.Width) > 0.01) _shapeBox.Width = Math.Max(4, area.Width);
        _shapeBox.Measure(new Size(_shapeBox.Width, double.PositiveInfinity));
        var h = Math.Max(_shapeBox.DesiredSize.Height, 16);
        double y = s.Anchor switch
        {
            "ctr" => area.Y + (area.Height - h) / 2,
            "b" => area.Bottom - h,
            _ => area.Y,
        };
        var left = origin.X + r.X + area.X;
        var top = origin.Y + r.Y + y;
        Canvas.SetLeft(_shapeBox, left);
        Canvas.SetTop(_shapeBox, top);
        var center = new Point(origin.X + r.X + r.Width / 2, origin.Y + r.Y + r.Height / 2);
        _shapeBox.RenderTransform = l.Rotation == 0 ? Transform.Identity : new RotateTransform(l.RotationDegrees, center.X - left, center.Y - top);
        _shapeTextLayer.SetFrame(new Rect(origin.X + r.X, origin.Y + r.Y, r.Width, r.Height), l.RotationDegrees);
    }

    /// <summary>Closes the text editor; the text goes into the shape (one undo step) when it changed.</summary>
    public bool EndShapeTextEdit(bool select = true)
    {
        if (_shapeBox == null) return false;
        var s = _shapeEditing;
        var text = CloseShapeBox();
        if (s == null || PictureLayouts.ContainerOf(s) is not TextElement c || DocHelpers.FindAncestor<FlowDocument>(c) != Editor.Document) return true;
        if (text != null && !text.Equals(s.Shape.Text))
        {
            var fresh = ReplaceShape(s, s.Shape with { Text = text });
            if (!select && fresh != null) { var p = PictureLayouts.ContainerOf(fresh).ElementEnd; Editor.Selection.Select(p, p); }
        }
        else if (select) SelectPicture(s);
        Editor.Focus();
        UpdatePictureTab();
        return true;
    }

    /// <summary>Saving: whatever was typed into a shape goes into the document.</summary>
    private void CommitShapeTextEdit() { if (_shapeBox != null) EndShapeTextEdit(select: true); }

    /// <summary>ReplacePicture hook: a shape being edited closes its editor and hands over its text (null otherwise).</summary>
    private ShapeText TakeShapeTextEdit(Image img)
    {
        if (_shapeBox == null || !ReferenceEquals(img, _shapeEditing)) return null;
        return CloseShapeBox();
    }

    private ShapeText CloseShapeBox()
    {
        var box = _shapeBox;
        var s = _shapeEditing;
        if (box == null) return null;
        var text = ShapeText.FromFlowDocument(box.Document);
        _shapeBox = null;
        _shapeEditing = null;
        box.Document = new FlowDocument();
        _shapeTextLayer.Children.Remove(box);
        _shapeTextLayer.SetFrame(Rect.Empty, 0);
        if (s != null) s.HideText = false;
        _frontPictures.InvalidateVisual();
        _behindPictures.InvalidateVisual();
        RetargetCommandButtons(Editor);
        return text;
    }

    /// <summary>SetDocument hook: drop the editor and the drawing tool of the previous document.</summary>
    private void ResetShapes()
    {
        if (_shapeBox != null) CloseShapeBox();
        CancelDrawing();
        _shapeLayer?.CancelDrag();
        _shapeLayer?.SetSelection(null);
    }

    private void Shapes_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (_shapeBox != null || string.IsNullOrEmpty(e.Text) || e.Text[0] < ' ' || SelectedShape() is not ShapeElement s) return;
        if (BeginShapeTextEdit(s, e.Text)) e.Handled = true;
    }

    private void Shapes_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Handled) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var mods = Keyboard.Modifiers;
        if (key == Key.Escape && _shapeLayer.IsDragging) { _shapeLayer.CancelDrag(); e.Handled = true; return; }
        if (key == Key.Escape && _shapeLayer.IsDrawing) { CancelDrawing(); Flash(""); e.Handled = true; return; }
        if (key == Key.Escape && _shapeBox != null) { EndShapeTextEdit(); e.Handled = true; return; }
        if (_shapeBox != null || !Editor.IsKeyboardFocusWithin) return;
        if (SelectedShape() is not ShapeElement s) return;
        if (key is Key.Left or Key.Right or Key.Up or Key.Down && (mods == ModifierKeys.None || mods == ModifierKeys.Control) && PictureLayouts.LayoutOf(s).IsOverlay)
        {
            double step = mods == ModifierKeys.Control ? 1 : 6;
            var d = key switch { Key.Left => new Vector(-step, 0), Key.Right => new Vector(step, 0), Key.Up => new Vector(0, -step), _ => new Vector(0, step) };
            NudgeShape(s, d);
            e.Handled = true;
        }
        else if (key == Key.F2 && mods == ModifierKeys.None) { BeginShapeTextEdit(s); e.Handled = true; }
    }

    #endregion

    #region Shape Format tab

    private void BuildShapeTab()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };

        // Insert Shapes: a strip of common shapes, the full gallery, Edit Shape › Change Shape, Text Box.
        var strip = new WrapPanel { Width = 7 * 22, VerticalAlignment = VerticalAlignment.Center };
        foreach (var key in new[] { "line", "arrow", "rect", "ellipse", "triangle", "rightArrow", "star5", "roundRect", "textBox", "flowChartDecision", "wedgeRectCallout", "heart", "cloud", "moon" })
        {
            var item = ShapeCatalog.Find(key);
            var b = new Button
            {
                Width = 22, Height = 22, Padding = new Thickness(1), Focusable = false, ToolTip = item.Name, Background = Brushes.Transparent, BorderThickness = new Thickness(0),
                Content = new Image { Source = ShapeRenderer.Icon(item), Width = 18, Height = 18 },
            };
            b.Click += (_, _) => StartDrawing(item);
            strip.Children.Add(b);
        }
        var insert = new StackPanel { Orientation = Orientation.Horizontal };
        insert.Children.Add(strip);
        var more = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0) };
        Button all = null, edit = null;
        all = PicSmallButton("More ▾", ShapeRenderer.Icon(ShapeCatalog.Find("star5")), "All shapes", () => ShowShapeGallery(all, StartDrawing));
        edit = PicSmallButton("Edit Shape ▾", ShapeRenderer.Icon(ShapeCatalog.Find("snip1Rect")), "Edit Shape: Change Shape", () => ShowShapeGallery(edit, i => ChangeShapePreset(i.Preset), includeLines: false));
        more.Children.Add(all);
        more.Children.Add(edit);
        more.Children.Add(PicSmallButton("Text Box", ShapeRenderer.Icon(ShapeCatalog.Find("textBox")), "Draw a text box", () => StartDrawing(ShapeCatalog.Find("textBox"))));
        insert.Children.Add(more);
        row.Children.Add(PicGroup("Insert Shapes", insert));

        // Shape Styles.
        var styles = new StackPanel { Orientation = Orientation.Horizontal };
        var quick = new WrapPanel { Width = 7 * 34, VerticalAlignment = VerticalAlignment.Center };
        foreach (var st in QuickStyles().Where((_, i) => i % 6 == 0 || i < 6).Take(7))
            quick.Children.Add(StyleSwatch(st));
        styles.Children.Add(quick);
        var styleCommands = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0) };
        Button moreStyles = null, fill = null, outline = null, effects = null;
        moreStyles = PicSmallButton("Styles ▾", StyleIcon(Hex("4472C4"), Shade(Hex("4472C4"))), "More shape styles", () => ShowQuickStyles(moreStyles));
        fill = PicSmallButton("Shape Fill ▾", FillIcon(), "Shape Fill: color, no fill or gradient", () => FillMenu(fill).IsOpen = true);
        outline = PicSmallButton("Shape Outline ▾", OutlineIcon(), "Shape Outline: color, weight, dashes, arrows", () => OutlineMenu(outline).IsOpen = true);
        effects = PicSmallButton("Shape Effects ▾", EffectsIcon(), "Shape Effects: shadow, glow", () => EffectsMenu(effects).IsOpen = true);
        styleCommands.Children.Add(fill);
        styleCommands.Children.Add(outline);
        styleCommands.Children.Add(effects);
        styles.Children.Add(styleCommands);
        styles.Children.Add(new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { moreStyles } });
        row.Children.Add(PicGroup("Shape Styles", styles));

        // Text.
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        Button direction = null, alignText = null;
        direction = PicSmallButton("Text Direction ▾", TextIcon("dir"), "Text Direction", () => TextDirectionMenu(direction).IsOpen = true);
        alignText = PicSmallButton("Align Text ▾", TextIcon("align"), "Align Text: top, middle or bottom of the shape", () => AlignTextMenu(alignText).IsOpen = true);
        text.Children.Add(direction);
        text.Children.Add(alignText);
        text.Children.Add(PicSmallButton("Edit Text", TextIcon("edit"), "Edit the text in the shape", () => { if (SelectedShape() is ShapeElement s) BeginShapeTextEdit(s); }));
        row.Children.Add(PicGroup("Text", text));

        // Arrange (the picture commands work on shapes too).
        var arrange = new StackPanel { Orientation = Orientation.Horizontal };
        Button pos = null, wrap = null, fwd = null, back = null, align = null, rotate = null;
        pos = PicLargeButton("Position ▾", PictureIcons.Position(1, 1), "Position: where the shape goes on the page; text wraps around it", () => PositionMenu(pos).IsOpen = true);
        wrap = PicLargeButton("Wrap Text ▾", PictureIcons.Wrap(PictureWrap.InFrontOfText), "Wrap Text: how text flows around the shape", () => WrapMenu(wrap).IsOpen = true);
        fwd = PicLargeButton("Bring Forward ▾", PictureIcons.Order("forward"), "Bring Forward: in front of other objects", () => OrderMenu(fwd, true).IsOpen = true);
        back = PicLargeButton("Send Backward ▾", PictureIcons.Order("backward"), "Send Backward: behind other objects", () => OrderMenu(back, false).IsOpen = true);
        arrange.Children.Add(pos);
        arrange.Children.Add(wrap);
        arrange.Children.Add(fwd);
        arrange.Children.Add(back);
        var small = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        align = PicSmallButton("Align ▾", PictureIcons.Align("left"), "Align: line the shape up with the margins or the page", () => AlignMenu(align).IsOpen = true);
        rotate = PicSmallButton("Rotate ▾", PictureIcons.Rotate("right"), "Rotate or flip the shape", () => RotateMenu(rotate).IsOpen = true);
        small.Children.Add(align);
        small.Children.Add(rotate);
        small.Children.Add(PicSmallButton("Layout...", PictureIcons.Wrap(PictureWrap.Tight), "More Layout Options: position, text wrapping and size", () => ShowPictureLayoutDialog(1)));
        arrange.Children.Add(small);
        row.Children.Add(PicGroup("Arrange", arrange));

        // Size.
        _shapeHeightBox = new TextBox { Width = 64, Height = 24, VerticalContentAlignment = VerticalAlignment.Center, ToolTip = "Shape Height" };
        _shapeWidthBox = new TextBox { Width = 64, Height = 24, VerticalContentAlignment = VerticalAlignment.Center, ToolTip = "Shape Width" };
        void SizeBox(TextBox box, bool height)
        {
            void Apply()
            {
                if (TableUnits.Parse(box.Text) is not double v || v < 1 || SelectedShape() is not ShapeElement s || ShapeRect(s) is not Rect r) { UpdateShapeTab(SelectedShape()); return; }
                if (Math.Abs((height ? r.Height : r.Width) - v) < 0.5) return;
                if (height) SetShapeSize(null, v); else SetShapeSize(v, null);
            }
            box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Apply(); Editor.Focus(); e.Handled = true; } else if (e.Key == Key.Escape) { UpdateShapeTab(SelectedShape()); Editor.Focus(); } };
            box.LostKeyboardFocus += (_, _) => Apply();
        }
        SizeBox(_shapeHeightBox, true);
        SizeBox(_shapeWidthBox, false);
        var sizes = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        StackPanel SizeRow(string label, TextBox box)
        {
            var p = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
            p.Children.Add(new TextBlock { Text = label, Width = 50, VerticalAlignment = VerticalAlignment.Center, FontSize = 12 }.Bind(TextBlock.ForegroundProperty, "TextBrush"));
            p.Children.Add(box);
            return p;
        }
        sizes.Children.Add(SizeRow("Height:", _shapeHeightBox));
        sizes.Children.Add(SizeRow("Width:", _shapeWidthBox));
        sizes.Children.Add(PicSmallButton("Format Shape...", PictureIcons.Picture("size"), "Format Shape: fill, line, effects, text box and size", () => ShowFormatShapeDialog()));
        row.Children.Add(PicGroup("Size", sizes));

        _shapeTab = new TabItem
        {
            Header = "Shape Format",
            Style = RibbonStyle("RibbonContextualTab"),
            Visibility = Visibility.Collapsed,
            Content = row,
        };
        Ribbon.Items.Add(_shapeTab);
    }

    /// <summary>Theme change: the tab's icons are drawn in theme colors, so it is built again.</summary>
    private void RebuildShapeTab()
    {
        var old = _shapeTab;
        var index = Ribbon.Items.IndexOf(old);
        var selected = Ribbon.SelectedItem == old;
        var visibility = old.Visibility;
        BuildShapeTab(); // appends the new tab
        Ribbon.Items.Remove(_shapeTab);
        Ribbon.Items.Remove(old);
        Ribbon.Items.Insert(Math.Max(0, Math.Min(index, Ribbon.Items.Count)), _shapeTab);
        _shapeTab.Visibility = visibility;
        if (selected) Ribbon.SelectedItem = _shapeTab;
        UpdateShapeTab(SelectedShape());
    }

    /// <summary>Selection hook (UpdatePictureTab): shows the Shape Format tab while a shape is selected.</summary>
    private void UpdateShapeTab(ShapeElement s)
    {
        if (_shapeTab == null) return;
        var show = (s != null || _shapeBox != null) && !Editor.IsReadOnly;
        var visible = _shapeTab.Visibility == Visibility.Visible;
        if (show != visible)
        {
            if (show) _shapeTab.Visibility = Visibility.Visible;
            else
            {
                if (Ribbon.SelectedItem == _shapeTab)
                    Ribbon.SelectedItem = _picturePreviousTab is { Visibility: Visibility.Visible } ? _picturePreviousTab : Ribbon.Items[0];
                _shapeTab.Visibility = Visibility.Collapsed;
            }
        }
        if (s != null && ShapeRect(s) is Rect r)
        {
            if (!_shapeHeightBox.IsKeyboardFocusWithin) _shapeHeightBox.Text = TableUnits.Format(r.Height);
            if (!_shapeWidthBox.IsKeyboardFocusWithin) _shapeWidthBox.Text = TableUnits.Format(r.Width);
        }
    }

    private Button StyleSwatch((string Name, Func<ShapeInfo, ShapeInfo> Apply, Color Fill, Color Line, Color Text) st)
    {
        var b = new Button
        {
            Width = 32, Height = 26, Margin = new Thickness(1), Padding = new Thickness(0), Focusable = false, ToolTip = st.Name,
            Background = new SolidColorBrush(st.Fill), BorderBrush = new SolidColorBrush(st.Line), BorderThickness = new Thickness(1.5),
            Content = new TextBlock { Text = "Abc", Foreground = new SolidColorBrush(st.Text), FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
            Template = SwatchButtonTemplate(),
        };
        var apply = st.Apply;
        b.Click += (_, _) => { ChangeSelectedShape(apply); _shapePopup?.SetCurrentValue(Popup.IsOpenProperty, false); };
        return b;
    }

    private static ControlTemplate _swatchButtonTemplate;

    private static ControlTemplate SwatchButtonTemplate()
    {
        if (_swatchButtonTemplate != null) return _swatchButtonTemplate;
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        border.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
        border.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Control.BorderThicknessProperty));
        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        content.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(content);
        _swatchButtonTemplate = new ControlTemplate(typeof(Button)) { VisualTree = border };
        return _swatchButtonTemplate;
    }

    private void ShowQuickStyles(FrameworkElement target)
    {
        var grid = new UniformGrid { Columns = 6 };
        foreach (var st in QuickStyles()) grid.Children.Add(StyleSwatch(st));
        var panel = new StackPanel();
        panel.Children.Add(PopupHelper.Caption("Theme Styles"));
        panel.Children.Add(grid);
        if (_shapePopup != null) _shapePopup.IsOpen = false;
        _shapePopup = PopupHelper.Create(target, panel);
        _shapePopup.IsOpen = true;
    }

    /// <summary>A menu whose first entry is a grid of color swatches (Word's Shape Fill / Shape Outline drop-downs).</summary>
    private ContextMenu ColorMenu(FrameworkElement target, string noneLabel, Action<Color?> pick, IEnumerable<object> extra)
    {
        var menu = new ContextMenu { PlacementTarget = target, Placement = PlacementMode.Bottom };
        menu.Items.Add(new MenuItem { Header = "Theme Colors", IsEnabled = false, FontWeight = FontWeights.SemiBold });
        var grid = new UniformGrid { Columns = 10, Margin = new Thickness(0, 0, 0, 4) };
        foreach (var color in ColorPalette.FontColors)
        {
            var c = color;
            var swatch = new Button
            {
                Width = 16, Height = 16, Margin = new Thickness(2), Focusable = false, Background = new SolidColorBrush(c), Cursor = Cursors.Hand,
                BorderBrush = new SolidColorBrush(Color.FromRgb(0xBB, 0xBB, 0xBB)), BorderThickness = new Thickness(1), ToolTip = $"#{c.R:X2}{c.G:X2}{c.B:X2}",
                Template = SwatchButtonTemplate(),
            };
            swatch.Click += (_, _) => { menu.IsOpen = false; pick(c); UpdateToolbar(); };
            grid.Children.Add(swatch);
        }
        menu.Items.Add(new MenuItem { Header = grid, StaysOpenOnClick = true, Padding = new Thickness(0) });
        menu.Items.Add(PicItem(noneLabel, null, () => pick(null)));
        foreach (var x in extra) menu.Items.Add(x);
        return menu;
    }

    private MenuItem Sub(string header, params object[] children)
    {
        var mi = new MenuItem { Header = header };
        foreach (var c in children) mi.Items.Add(c);
        return mi;
    }

    private ContextMenu FillMenu(FrameworkElement target)
    {
        var s = SelectedShape()?.Shape;
        var baseColor = s?.Fill.Kind != ShapeFillKind.None ? s.Fill.Color : ShapeDefaults.Accent;
        Color Lighter(Color c) => ShapeColors.Apply(c, new[] { ("tint", 50000.0) });
        Color Darker(Color c) => ShapeColors.Apply(c, new[] { ("shade", 60000.0) });
        return ColorMenu(target, "No Fill", c => ChangeSelectedShape(x => x with { Fill = c is Color col ? ShapeFill.Solid(col) : ShapeFill.NoFill }), new object[]
        {
            new Separator(),
            Sub("Gradient",
                PicItem("No Gradient", null, () => ChangeSelectedShape(x => x with { Fill = ShapeFill.Solid(x.Fill.Kind == ShapeFillKind.None ? ShapeDefaults.Accent : x.Fill.Color) })),
                PicItem("Light Variation: Linear Down", null, () => ChangeSelectedShape(x => x with { Fill = new ShapeFill(ShapeFillKind.Gradient, Lighter(baseColor), baseColor, 90) })),
                PicItem("Light Variation: Linear Right", null, () => ChangeSelectedShape(x => x with { Fill = new ShapeFill(ShapeFillKind.Gradient, Lighter(baseColor), baseColor, 0) })),
                PicItem("Dark Variation: Linear Down", null, () => ChangeSelectedShape(x => x with { Fill = new ShapeFill(ShapeFillKind.Gradient, baseColor, Darker(baseColor), 90) })),
                PicItem("Dark Variation: Linear Diagonal", null, () => ChangeSelectedShape(x => x with { Fill = new ShapeFill(ShapeFillKind.Gradient, baseColor, Darker(baseColor), 45) }))),
            PicItem("More Fill Options...", null, () => ShowFormatShapeDialog(0)),
        });
    }

    private static readonly (string Value, string Label)[] Dashes =
        { ("solid", "Solid"), ("sysDot", "Round Dot"), ("sysDash", "Square Dot"), ("dash", "Dash"), ("dashDot", "Dash Dot"), ("lgDash", "Long Dash"), ("lgDashDot", "Long Dash Dot") };

    private static readonly double[] Weights = { 0.25, 0.5, 0.75, 1, 1.5, 2.25, 3, 4.5, 6 };

    private ContextMenu OutlineMenu(FrameworkElement target)
    {
        var s = SelectedShape()?.Shape;
        var l = s?.Line ?? new ShapeLine(false, ShapeDefaults.Outline);
        ShapeLine Visible(ShapeLine x) => x.None ? x with { None = false, Color = ShapeDefaults.Outline, Width = Math.Max(x.Width, 6350) } : x;
        var weights = Weights.Select(w => (object)PicItem($"{w} pt", null, () => ChangeSelectedShape(x => x with { Line = Visible(x.Line) with { Width = (long)Math.Round(w * 12700) } }),
            !l.None && Math.Abs(l.Width - w * 12700) < 1)).ToArray();
        var dashes = Dashes.Select(d => (object)PicItem(d.Label, null, () => ChangeSelectedShape(x => x with { Line = Visible(x.Line) with { Dash = d.Value } }), !l.None && l.Dash == d.Value)).ToArray();
        var arrows = new (string Label, string Head, string Tail)[]
        {
            ("No Arrows", "none", "none"), ("Arrow at End", "none", "triangle"), ("Arrow at Start", "triangle", "none"), ("Arrows at Both Ends", "triangle", "triangle"),
            ("Open Arrow at End", "none", "arrow"), ("Stealth Arrow at End", "none", "stealth"), ("Oval at Both Ends", "oval", "oval"), ("Diamond at End", "none", "diamond"),
        }.Select(a => (object)PicItem(a.Label, null, () => ChangeSelectedShape(x => x with { Line = Visible(x.Line) with { Head = a.Head, Tail = a.Tail } }),
            l.Head == a.Head && l.Tail == a.Tail, s?.IsLine == true || s?.CustomGeometry != null)).ToArray();
        return ColorMenu(target, "No Outline", c => ChangeSelectedShape(x => x with { Line = c is Color col ? Visible(x.Line) with { Color = col } : x.Line with { None = true } }), new object[]
        {
            new Separator(),
            Sub("Weight", weights),
            Sub("Dashes", dashes),
            Sub("Arrows", arrows),
            PicItem("More Lines...", null, () => ShowFormatShapeDialog(0)),
        });
    }

    private ContextMenu EffectsMenu(FrameworkElement target)
    {
        var e = SelectedShape()?.Shape?.Effects ?? ShapeEffects.None;
        return PicMenu(target, new object[]
        {
            Sub("Shadow",
                PicItem("No Shadow", null, () => ChangeSelectedShape(x => x with { Effects = x.Effects with { Shadow = false } }), !e.Shadow),
                PicItem("Offset: Bottom Right", null, () => ChangeSelectedShape(x => x with { Effects = x.Effects with { Shadow = true } }), e.Shadow)),
            Sub("Glow",
                PicItem("No Glow", null, () => ChangeSelectedShape(x => x with { Effects = x.Effects with { GlowRadius = 0 } }), e.GlowRadius <= 0),
                PicItem("Glow: 5 pt, Accent color", null, () => ChangeSelectedShape(x => x with { Effects = x.Effects with { GlowRadius = Units.PtToPx(5), GlowColor = AccentOf(x) } })),
                PicItem("Glow: 8 pt, Accent color", null, () => ChangeSelectedShape(x => x with { Effects = x.Effects with { GlowRadius = Units.PtToPx(8), GlowColor = AccentOf(x) } })),
                PicItem("Glow: 11 pt, Accent color", null, () => ChangeSelectedShape(x => x with { Effects = x.Effects with { GlowRadius = Units.PtToPx(11), GlowColor = AccentOf(x) } }))),
            new Separator(),
            PicItem("No Effects", null, () => ChangeSelectedShape(x => x with { Effects = ShapeEffects.None }), !e.Any),
        });
    }

    private static Color AccentOf(ShapeInfo s) => s.Fill.Kind != ShapeFillKind.None ? s.Fill.Color : s.Line.None ? ShapeDefaults.Accent : s.Line.Color;

    private ContextMenu AlignTextMenu(FrameworkElement target)
    {
        var a = SelectedShape()?.Shape?.Anchor;
        return PicMenu(target, new object[]
        {
            PicItem("Top", TextIcon("top"), () => ChangeSelectedShape(x => x with { Anchor = "t" }), a == "t"),
            PicItem("Middle", TextIcon("ctr"), () => ChangeSelectedShape(x => x with { Anchor = "ctr" }), a == "ctr"),
            PicItem("Bottom", TextIcon("b"), () => ChangeSelectedShape(x => x with { Anchor = "b" }), a == "b"),
        });
    }

    private ContextMenu TextDirectionMenu(FrameworkElement target)
    {
        var v = SelectedShape()?.Shape?.Vert;
        return PicMenu(target, new object[]
        {
            PicItem("Horizontal", null, () => ChangeSelectedShape(x => x with { Vert = "horz" }), v is null or "horz"),
            PicItem("Rotate all text 90°", null, () => ChangeSelectedShape(x => x with { Vert = "vert" }), v == "vert"),
            PicItem("Rotate all text 270°", null, () => ChangeSelectedShape(x => x with { Vert = "vert270" }), v == "vert270"),
        });
    }

    private void ShowFormatShapeDialog(int tab = 0)
    {
        var s = SelectedShape();
        if (s == null || ShapeRect(s) is not Rect r) return;
        var l = PictureLayouts.LayoutOf(s);
        var dlg = new FormatShapeDialog(s.Shape, r.Width, r.Height, l.RotationDegrees, tab) { Owner = this };
        if (dlg.ShowDialog() != true) return;
        var info = dlg.Result;
        bool sized = Math.Abs(dlg.ResultWidth - r.Width) >= 0.5 || Math.Abs(dlg.ResultHeight - r.Height) >= 0.5;
        var rot = (int)Math.Round(dlg.ResultRotation * 60000) % 21600000;
        if (rot < 0) rot += 21600000;
        if (info == s.Shape && !sized && rot == l.Rotation) return;
        ReplaceShape(s, info, sized ? dlg.ResultWidth : null, sized ? dlg.ResultHeight : null, l with { Rotation = rot });
    }

    #endregion

    #region Context menu

    /// <summary>Right-click menu hook (MainWindow.Editing.cs) for a selected in-line / wrapped shape.</summary>
    private void AddShapeMenuItems(ContextMenu menu)
    {
        if (SelectedShape() == null) return;
        AddShapeItems(menu.Items);
        menu.Items.Add(new Separator());
    }

    /// <summary>Edit Text / Add Text, Change Shape, Wrap Text, Bring to Front, Send to Back, Format Shape, Alt Text.</summary>
    private void AddShapeItems(ItemCollection items)
    {
        var s = SelectedShape();
        if (s == null) return;
        if (!s.Shape.IsLine) items.Add(PicItem(s.Shape.Text.IsEmpty ? "Add Text" : "Edit Text", TextIcon("edit"), () => { if (SelectedShape() is ShapeElement x) BeginShapeTextEdit(x); }));
        MenuItem SubMenu(string header, ImageSource icon, IEnumerable<object> children)
        {
            var mi = new MenuItem { Header = header, Icon = icon == null ? null : new Image { Source = icon, Width = 20, Height = 20 } };
            foreach (var c in children) mi.Items.Add(c);
            return mi;
        }
        items.Add(SubMenu("Wrap Text", PictureIcons.Wrap(PictureLayouts.LayoutOf(s).Wrap), WrapItems()));
        items.Add(SubMenu("Bring to Front", PictureIcons.Order("front"), OrderItems(true)));
        items.Add(SubMenu("Send to Back", PictureIcons.Order("back"), OrderItems(false)));
        items.Add(PicItem("Format Shape...", PictureIcons.Picture("size"), () => ShowFormatShapeDialog()));
        items.Add(PicItem("Size and Position...", PictureIcons.Picture("size"), () => ShowPictureLayoutDialog(0)));
        items.Add(PicItem("Edit Alt Text...", PictureIcons.Picture("alt"), EditAltText));
    }

    #endregion

    #region Icons

    private static DrawingImage DrawIcon(Action<DrawingContext> draw)
    {
        var g = new DrawingGroup();
        using (var dc = g.Open())
        {
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, 32, 32));
            draw(dc);
        }
        g.Freeze();
        var img = new DrawingImage(g);
        img.Freeze();
        return img;
    }

    private static Brush Line => Theme.Brush("IconLineBrush");

    private static DrawingImage StyleIcon(Color fill, Color line) => DrawIcon(dc =>
    {
        dc.DrawRoundedRectangle(new SolidColorBrush(fill), new Pen(new SolidColorBrush(line), 2), new Rect(4, 7, 24, 18), 3, 3);
    });

    private static DrawingImage FillIcon() => DrawIcon(dc =>
    {
        dc.DrawGeometry(null, new Pen(Line, 2), Geometry.Parse("M8,16 L16,6 L26,16 L16,24 Z"));
        dc.DrawRectangle(new SolidColorBrush(ShapeDefaults.Accent), null, new Rect(3, 27, 26, 4));
    });

    private static DrawingImage OutlineIcon() => DrawIcon(dc =>
    {
        dc.DrawGeometry(null, new Pen(Line, 2), Geometry.Parse("M6,22 L20,8 L24,12 L10,26 L5,27 Z"));
        dc.DrawRectangle(new SolidColorBrush(ShapeDefaults.Outline), null, new Rect(3, 28, 26, 3));
    });

    private static DrawingImage EffectsIcon() => DrawIcon(dc =>
    {
        dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(0x60, 0, 0, 0)), null, new Rect(10, 10, 18, 16));
        dc.DrawRectangle(new SolidColorBrush(ShapeDefaults.Accent), new Pen(Line, 1), new Rect(5, 5, 18, 16));
    });

    private static DrawingImage TextIcon(string kind) => DrawIcon(dc =>
    {
        var pen = new Pen(Line, 1.6);
        switch (kind)
        {
            case "dir":
                dc.DrawText(new FormattedText("A", CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 16, Line, 1), new Point(4, 5));
                dc.DrawGeometry(null, pen, Geometry.Parse("M22,6 L22,26 M18,22 L22,26 L26,22"));
                break;
            case "edit":
                dc.DrawRectangle(null, pen, new Rect(4, 6, 24, 20));
                dc.DrawText(new FormattedText("A", CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 13, Line, 1), new Point(11, 8));
                break;
            default: // align / top / ctr / b
                dc.DrawRectangle(null, pen, new Rect(4, 4, 24, 24));
                double y = kind switch { "top" => 8, "b" => 20, _ => 14 };
                dc.DrawLine(pen, new Point(9, y), new Point(23, y));
                dc.DrawLine(pen, new Point(9, y + 4), new Point(19, y + 4));
                break;
        }
    });

    #endregion

    /// <summary>--tab "Shape Format" (screenshots): selects the first shape first.</summary>
    private bool SelectShapeTab(string name)
    {
        if (!string.Equals(name, "Shape Format", StringComparison.OrdinalIgnoreCase)) return false;
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
        {
            RepaginateNow(true);
            RefreshFloatingPictures();
            var shape = PictureLayouts.Pictures(Editor.Document).OfType<ShapeElement>().FirstOrDefault();
            if (shape == null) return;
            SelectPicture(shape);
            UpdatePictureTab();
            Ribbon.SelectedItem = _shapeTab;
        });
        return true;
    }
}
