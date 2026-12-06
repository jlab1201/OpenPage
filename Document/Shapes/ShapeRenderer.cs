using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using OpenPage.Document;

namespace OpenPage.Document.Shapes;

/// <summary>
/// A shape in the document (see ShapeModel.cs). An Image without a Source: it draws its ShapeInfo itself, so in-line and
/// wrapped shapes show in the text like pictures; behind / in-front shapes are drawn by FloatingPictureLayer (the element
/// stays in the text as the invisible anchor), and printing draws the same.
/// </summary>
public class ShapeElement : Image
{
    public static readonly DependencyProperty ShapeProperty = DependencyProperty.Register(
        nameof(Shape), typeof(ShapeInfo), typeof(ShapeElement), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public ShapeInfo Shape
    {
        get => (ShapeInfo)GetValue(ShapeProperty);
        set => SetValue(ShapeProperty, value);
    }

    public ShapeElement()
    {
        Stretch = Stretch.Fill;
        SnapsToDevicePixels = false;
    }

    /// <summary>A new shape element of a given size (Tag: its ShapeData).</summary>
    public static ShapeElement Create(ShapeInfo shape, double w, double h, string originalXml = null)
    {
        var e = new ShapeElement { Shape = shape, Width = Math.Max(1, w), Height = Math.Max(1, h) };
        e.Tag = new ShapeData(originalXml, originalXml == null ? null : shape, w, h);
        return e;
    }

    public ShapeData Data => Tag as ShapeData;

    private bool _hideText;

    /// <summary>Display only: the text is being edited in place (ShapeTextEditor shows it instead).</summary>
    public bool HideText
    {
        get => _hideText;
        set { _hideText = value; InvalidateVisual(); }
    }

    protected override Size MeasureOverride(Size constraint) =>
        new(double.IsNaN(Width) ? 0 : Width, double.IsNaN(Height) ? 0 : Height);

    protected override Size ArrangeOverride(Size arrangeSize) => arrangeSize;

    protected override void OnRender(DrawingContext dc)
    {
        if (Shape is not ShapeInfo s) return;
        var r = new Rect(0, 0, ActualWidth, ActualHeight);
        // The whole box takes clicks (shapes without fill too); the layout's rotation / flips come from RenderTransform.
        dc.DrawRectangle(Brushes.Transparent, null, r);
        var l = PictureLayouts.GetLayout(this);
        ShapeRenderer.Draw(dc, _hideText ? s with { Text = ShapeText.Empty } : s, r, l?.FlipH == true, l?.FlipV == true);
    }
}

public static class ShapeRenderer
{
    /// <summary>
    /// Draws a shape into rect (unrotated; the caller pushes rotation and flips around the rect's center). flipH / flipV
    /// say which flips are in effect so the text is drawn unmirrored, as Word does (a vertical flip turns text upside down).
    /// </summary>
    public static void Draw(DrawingContext dc, ShapeInfo s, Rect rect, bool flipH = false, bool flipV = false)
    {
        if (s == null || rect.IsEmpty) return;
        var geo = s.Evaluate(rect.Width, rect.Height);
        if (geo == null) return;
        dc.PushTransform(new TranslateTransform(rect.X, rect.Y));
        try
        {
            var pen = PenFor(s.Line);
            var fill = BrushFor(s.Fill);
            if (s.Effects.Shadow) DrawShadow(dc, geo, fill != null, pen);
            if (s.Effects.GlowRadius > 0)
            {
                var c = s.Effects.GlowColor;
                var glow = new Pen(new SolidColorBrush(Color.FromArgb(0x70, c.R, c.G, c.B)), s.Effects.GlowRadius * 2) { LineJoin = PenLineJoin.Round };
                glow.Freeze();
                foreach (var p in geo.Paths) dc.DrawGeometry(null, glow, p.Geometry);
            }
            foreach (var p in geo.Paths)
            {
                Brush b = p.Fill switch
                {
                    "none" => null,
                    "norm" => fill,
                    _ => fill == null ? null : Modified(s.Fill, p.Fill),
                };
                dc.DrawGeometry(b, p.Stroke ? pen : null, p.Geometry);
            }
            if (pen != null && (s.Line.Head != "none" || s.Line.Tail != "none")) DrawArrows(dc, geo, s.Line, pen);
            if (!s.Text.IsEmpty) DrawText(dc, s, geo.TextRect, flipH, flipV);
        }
        finally { dc.Pop(); }
    }

    public static Brush BrushFor(ShapeFill f)
    {
        Brush b = f?.Kind switch
        {
            ShapeFillKind.Solid => new SolidColorBrush(f.Color),
            ShapeFillKind.Gradient => new LinearGradientBrush(f.Color, f.Color2, f.Angle),
            _ => null,
        };
        b?.Freeze();
        return b;
    }

    private static Brush Modified(ShapeFill f, string mode)
    {
        Color M(Color c) => mode switch
        {
            "lighten" => Blend(c, Colors.White, 0.4),
            "lightenLess" => Blend(c, Colors.White, 0.2),
            "darken" => Blend(c, Colors.Black, 0.4),
            "darkenLess" => Blend(c, Colors.Black, 0.2),
            _ => c,
        };
        return BrushFor(f with { Color = M(f.Color), Color2 = M(f.Color2) });
    }

    private static Color Blend(Color a, Color b, double t) => Color.FromArgb(a.A,
        (byte)Math.Round(a.R + (b.R - a.R) * t), (byte)Math.Round(a.G + (b.G - a.G) * t), (byte)Math.Round(a.B + (b.B - a.B) * t));

    public static Pen PenFor(ShapeLine l)
    {
        if (l == null || l.None) return null;
        var pen = new Pen(new SolidColorBrush(l.Color), Math.Max(0.5, Units.EmuToPx(l.Width))) { MiterLimit = 8 };
        var cap = l.Cap switch { "rnd" => PenLineCap.Round, "sq" => PenLineCap.Square, _ => PenLineCap.Flat };
        pen.StartLineCap = pen.EndLineCap = pen.DashCap = cap;
        pen.LineJoin = l.Join switch { "round" => PenLineJoin.Round, "bevel" => PenLineJoin.Bevel, _ => PenLineJoin.Miter };
        pen.DashStyle = l.Dash switch
        {
            "dash" => new DashStyle(new[] { 4.0, 3.0 }, 0),
            "sysDash" => new DashStyle(new[] { 3.0, 1.0 }, 0),
            "sysDot" => new DashStyle(new[] { 1.0, 1.0 }, 0),
            "dot" => new DashStyle(new[] { 1.0, 3.0 }, 0),
            "dashDot" => new DashStyle(new[] { 4.0, 3.0, 1.0, 3.0 }, 0),
            "lgDash" => new DashStyle(new[] { 8.0, 3.0 }, 0),
            "lgDashDot" => new DashStyle(new[] { 8.0, 3.0, 1.0, 3.0 }, 0),
            "lgDashDotDot" => new DashStyle(new[] { 8.0, 3.0, 1.0, 3.0, 1.0, 3.0 }, 0),
            _ => DashStyles.Solid,
        };
        pen.Freeze();
        return pen;
    }

    private static void DrawShadow(DrawingContext dc, EvaluatedGeometry geo, bool filled, Pen pen)
    {
        // Word's "Offset: Bottom Right" outer shadow (3 pt at 45°), drawn without blur so it prints and exports as vectors.
        var brush = new SolidColorBrush(Color.FromArgb(0x55, 0, 0, 0));
        brush.Freeze();
        dc.PushTransform(new TranslateTransform(3, 3));
        Pen shadowPen = null;
        if (pen != null) { shadowPen = new Pen(brush, pen.Thickness); shadowPen.Freeze(); }
        foreach (var p in geo.Paths) dc.DrawGeometry(filled && p.Fill != "none" ? brush : null, p.Stroke ? shadowPen : null, p.Geometry);
        dc.Pop();
    }

    private static void DrawArrows(DrawingContext dc, EvaluatedGeometry geo, ShapeLine l, Pen pen)
    {
        var path = geo.Paths.FirstOrDefault(p => p.Stroke)?.Geometry;
        if (path == null || path.Figures.Count == 0) return;
        var brush = pen.Brush;
        var solid = new Pen(brush, pen.Thickness) { LineJoin = PenLineJoin.Miter };
        solid.Freeze();
        double len = Math.Max(6, pen.Thickness * 3 + 4);
        try
        {
            path.GetPointAtFractionLength(0, out var p0, out var t0);
            path.GetPointAtFractionLength(1, out var p1, out var t1);
            if (l.Head != "none") Arrow(dc, l.Head, p0, -Norm((Vector)t0), len, brush, solid);
            if (l.Tail != "none") Arrow(dc, l.Tail, p1, Norm((Vector)t1), len, brush, solid);
        }
        catch (Exception) { }
    }

    private static Vector Norm(Vector v) => v.Length < 1e-9 ? new Vector(1, 0) : v / v.Length;

    private static void Arrow(DrawingContext dc, string type, Point tip, Vector dir, double len, Brush brush, Pen pen)
    {
        var n = new Vector(-dir.Y, dir.X);
        Point B(double back, double side) => tip - dir * back + n * side;
        double hw = len * 0.5;
        StreamGeometry g = new();
        using (var c = g.Open())
        {
            switch (type)
            {
                case "stealth":
                    c.BeginFigure(tip, true, true);
                    c.PolyLineTo(new[] { B(len, hw), B(len * 0.65, 0), B(len, -hw) }, true, true);
                    break;
                case "arrow":
                    c.BeginFigure(B(len, hw), false, false);
                    c.PolyLineTo(new[] { tip, B(len, -hw) }, true, true);
                    break;
                case "diamond":
                    c.BeginFigure(tip + dir * hw, true, true);
                    c.PolyLineTo(new[] { tip + n * hw, tip - dir * hw, tip - n * hw }, true, true);
                    break;
                case "oval":
                    g = null;
                    break;
                default: // triangle
                    c.BeginFigure(tip, true, true);
                    c.PolyLineTo(new[] { B(len, hw), B(len, -hw) }, true, true);
                    break;
            }
        }
        if (g == null) { dc.DrawEllipse(brush, null, tip, hw * 0.8, hw * 0.8); return; }
        g.Freeze();
        dc.DrawGeometry(type == "arrow" ? null : brush, pen, g);
    }

    /// <summary>The rectangle the text goes in (shape coordinates, insets applied).</summary>
    public static Rect TextArea(ShapeInfo s, Rect textRect)
    {
        double l = Units.EmuToPx(s.LIns), t = Units.EmuToPx(s.TIns), r = Units.EmuToPx(s.RIns), b = Units.EmuToPx(s.BIns);
        var x = textRect.X + l;
        var y = textRect.Y + t;
        return new Rect(x, y, Math.Max(1, textRect.Width - l - r), Math.Max(1, textRect.Height - t - b));
    }

    private static void DrawText(DrawingContext dc, ShapeInfo s, Rect textRect, bool flipH, bool flipV)
    {
        var area = TextArea(s, textRect);
        var center = new Point(area.X + area.Width / 2, area.Y + area.Height / 2);
        int pushes = 0;
        // Text is never mirrored; a vertical flip turns it upside down (Word).
        if (flipH || flipV) { dc.PushTransform(new ScaleTransform(flipH != flipV ? -1 : 1, 1, center.X, center.Y)); pushes++; }
        if (flipV) { dc.PushTransform(new RotateTransform(180, center.X, center.Y)); pushes++; }
        if (s.Vert is "vert" or "vert270" or "eaVert")
        {
            dc.PushTransform(new RotateTransform(s.Vert == "vert270" ? -90 : 90, center.X, center.Y));
            pushes++;
            area = new Rect(center.X - area.Height / 2, center.Y - area.Width / 2, area.Height, area.Width);
        }
        var lines = Layout(s, area.Width);
        double total = lines.Sum(x => x.Height);
        double y = s.Anchor switch
        {
            "ctr" => area.Y + (area.Height - total) / 2,
            "b" => area.Bottom - total,
            _ => area.Y,
        };
        foreach (var ft in lines)
        {
            dc.DrawText(ft, new Point(area.X, y));
            y += ft.Height;
        }
        for (int i = 0; i < pushes; i++) dc.Pop();
    }

    /// <summary>One FormattedText per paragraph, wrapped to the width.</summary>
    public static List<FormattedText> Layout(ShapeInfo s, double width)
    {
        var list = new List<FormattedText>();
        foreach (var p in s.Text.Paragraphs)
        {
            var runs = p.Runs.Count > 0 ? p.Runs : new[] { s.TextDefaults with { Text = "" } };
            var text = string.Concat(runs.Select(r => r.Text)).Replace('\v', '\n');
            var first = runs[0];
            var ft = new FormattedText(text.Length == 0 ? " " : text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface(new FontFamily(first.Font), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
                Units.PtToPx(first.SizePt), new SolidColorBrush(first.Color), 1.0)
            {
                MaxTextWidth = Math.Max(1, width),
                TextAlignment = p.Alignment,
                Trimming = TextTrimming.None,
            };
            int pos = 0;
            foreach (var r in runs)
            {
                int n = r.Text.Length;
                if (n == 0) continue;
                ft.SetFontFamily(new FontFamily(r.Font), pos, n);
                ft.SetFontSize(Math.Max(1, Units.PtToPx(r.SizePt)), pos, n);
                ft.SetFontWeight(r.Bold ? FontWeights.Bold : FontWeights.Normal, pos, n);
                ft.SetFontStyle(r.Italic ? FontStyles.Italic : FontStyles.Normal, pos, n);
                var brush = new SolidColorBrush(r.Color);
                brush.Freeze();
                ft.SetForegroundBrush(brush, pos, n);
                if (r.Underline) ft.SetTextDecorations(TextDecorations.Underline, pos, n);
                pos += n;
            }
            list.Add(ft);
        }
        return list;
    }

    #region Gallery icons

    private static readonly Dictionary<string, DrawingImage> Icons = new();

    /// <summary>The gallery icon of a shape (outline, theme line color), 20 × 20.</summary>
    public static DrawingImage Icon(ShapeItem item)
    {
        var key = (Services.Theme.IsDark ? "d:" : "l:") + item.Key;
        lock (Icons) if (Icons.TryGetValue(key, out var cached)) return cached;
        var line = Services.Theme.Brush("IconLineBrush");
        var g = new DrawingGroup();
        using (var dc = g.Open())
        {
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, 20, 20));
            var pen = new Pen(line, 1) { LineJoin = PenLineJoin.Round };
            pen.Freeze();
            if (item.Preset == "scribble")
                dc.DrawGeometry(null, pen, Geometry.Parse("M2,14 C4,4 7,4 8,10 S12,18 14,9 S17,3 18,6"));
            else if (item.TextBox)
            {
                dc.DrawRectangle(null, pen, new Rect(2.5, 3.5, 15, 13));
                dc.DrawGeometry(null, pen, Geometry.Parse("M5,7 L15,7 M5,10 L13,10 M5,13 L11,13"));
            }
            else
            {
                var s = ShapeCatalog.NewShape(item);
                double w = 16, h = 16;
                if (item.Preset is "leftRightArrow" or "stripedRightArrow" or "notchedRightArrow" or "rightArrow" or "leftArrow" or "homePlate" or "chevron"
                    or "wave" or "doubleWave" or "ribbon" or "ribbon2" or "horizontalScroll" or "flowChartTerminator" or "flowChartProcess" or "flowChartAlternateProcess"
                    or "rect" or "roundRect" or "snip1Rect" or "snip2SameRect" or "snip2DiagRect" or "snipRoundRect" or "round1Rect" or "round2SameRect" or "round2DiagRect"
                    or "flowChartPredefinedProcess" or "flowChartDocument" or "flowChartMultidocument" or "mathMinus" or "mathEqual" or "parallelogram" or "flowChartInputOutput"
                    or "mathPlus" or "mathMultiply" or "mathDivide" or "mathNotEqual" or "rightArrowCallout" or "leftArrowCallout")
                    h = 12;
                if (item.Preset is "upArrow" or "downArrow" or "upDownArrow" or "verticalScroll" or "can" or "leftBracket" or "rightBracket" or "leftBrace" or "rightBrace"
                    or "downArrowCallout" or "upArrowCallout")
                    w = 10;
                var r = new Rect((20 - w) / 2, (20 - h) / 2, w, h);
                var shape = s with { Fill = ShapeFill.NoFill, Line = new ShapeLine(false, ((SolidColorBrush)line).Color, 9525, Head: s.Line.Head, Tail: s.Line.Tail), Text = ShapeText.Empty };
                if (item.Preset.StartsWith("border", StringComparison.Ordinal) || item.Preset.Contains("allout1") && !item.Preset.StartsWith("wedge"))
                    r = new Rect(7, 3, 11, 9); // line callouts: room for the leader to the left/below
                if (item.Preset.StartsWith("wedge", StringComparison.Ordinal) || item.Preset == "cloudCallout") r = new Rect(3, 2, 15, 11);
                Draw(dc, shape, r);
            }
        }
        g.Freeze();
        var img = new DrawingImage(g);
        img.Freeze();
        lock (Icons) Icons[key] = img;
        return img;
    }

    #endregion
}
