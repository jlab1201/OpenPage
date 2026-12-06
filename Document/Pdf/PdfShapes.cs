using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OpenPage.Document.Shapes;

namespace OpenPage.Document.Pdf;

/*
 * PDF vector graphics → floating objects (PDF import, UI thread; the paths come from PdfVectors.cs). Every object floats
 * at its place on the page (positions relative to the page, In Front of Text or Behind Text: it never moves the text):
 *  - one path → an editable shape (Document/Shapes): one straight segment → "line" (flipped for its direction); an
 *    axis-aligned rectangle → "rect"; four lines joined by four quarter arcs → "roundRect"; four Bézier arcs through the
 *    middles of their box's sides → "ellipse"; anything else (polylines, polygons, curves, arrows) → a custom geometry
 *    (a:custGeom: moveTo / lnTo / cubicBezTo / close, ECMA-376 20.1.9). Stroke colour and width, dash (nearest preset
 *    dash), cap, join and fill come along;
 *  - a dense drawing → one PNG picture rendered at 200 dpi with WPF (its paths, and the words drawn inside it);
 *  - a picture under or over the text (PdfPageAnalyzer.Overlay) → the picture itself, Behind / In Front of Text.
 */
internal static class PdfShapes
{
    private const double Dpi = 200;
    private const uint BaseZ = 251659264;

    private static long Emu(double pt) => Units.PxToEmu(Units.PtToPx(pt));

    /// <summary>The floating Image (a ShapeElement or a picture) for a PdfFloat, its layout set; null when it can't be made.</summary>
    public static Image Make(PdfFloat f)
    {
        if (f.Image != null) return MakeImage(f);
        Image img = f.Vector != null ? MakeShape(f.Vector, out var flipH) : MakePicture(f, out flipH);
        if (img == null) return null;
        PictureLayouts.SetLayout(img, PictureLayoutInfo.Default with
        {
            Wrap = f.Behind ? PictureWrap.BehindText : PictureWrap.InFrontOfText,
            HRelative = "page", HOffset = Emu(f.Vector != null ? f.Vector.X0 : f.X0 - Pad(f)),
            VRelative = "page", VOffset = Emu(f.Vector != null ? f.Vector.Y0 : f.Y0 - Pad(f)),
            RelativeHeight = BaseZ + (uint)Math.Clamp(f.Order, 0, 1_000_000),
            DistL = 0, DistR = 0, FlipH = flipH, LayoutInCell = false,
            Descr = f.Vector == null ? "Drawing converted from the PDF" : null,
        });
        return img;
    }

    /// <summary>A picture behind / in front of the text (a page background, a stamp) at its place and size on the page.</summary>
    private static Image MakeImage(PdfFloat f)
    {
        var pi = f.Image;
        var img = new Image
        {
            Source = DocHelpers.LoadBitmap(pi.Bytes), Stretch = Stretch.Fill, Width = Units.PtToPx(pi.WidthPt), Height = Units.PtToPx(pi.HeightPt),
            Tag = new ImageData(pi.Bytes, pi.ContentType),
        };
        PictureLayouts.SetLayout(img, PictureLayoutInfo.Default with
        {
            Wrap = f.Behind ? PictureWrap.BehindText : PictureWrap.InFrontOfText,
            HRelative = "page", HOffset = Emu(pi.X0), VRelative = "page", VOffset = Emu(pi.Y0),
            RelativeHeight = BaseZ + (uint)Math.Clamp(f.Order, 0, 1_000_000), DistL = 0, DistR = 0, LayoutInCell = false,
        });
        return img;
    }

    #region Shapes

    private static ShapeLine LineOf(PdfVector v)
    {
        if (v.Stroke is not int rgb) return ShapeLine.NoLine;
        return new ShapeLine(false, ColorOf(rgb), Emu(v.WidthPt), DashOf(v), Cap: v.Cap switch { 1 => "rnd", 2 => "sq", _ => "flat" },
                             Join: v.Join switch { 1 => "round", 2 => "bevel", _ => "miter" });
    }

    private static Color ColorOf(int rgb) => Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    /// <summary>The nearest DrawingML preset dash (ECMA-376 20.1.10.48) for a PDF dash array (in line widths).</summary>
    private static string DashOf(PdfVector v)
    {
        if (v.Dash == null || v.Dash.Length == 0) return "solid";
        double w = Math.Max(0.25, v.WidthPt), on = v.Dash[0] / w, off = (v.Dash.Length > 1 ? v.Dash[1] : v.Dash[0]) / w;
        bool dotted = v.Dash.Length >= 4;
        if (dotted) return on > 6 ? "lgDashDot" : "dashDot";
        if (on <= 1.5) return off <= 1.5 ? "sysDot" : "dot";
        if (on <= 3.5) return off <= 1.5 ? "sysDash" : "dash";
        return on >= 7 ? "lgDash" : "dash";
    }

    private static ShapeFill FillOf(PdfVector v) => v.Fill is int rgb ? ShapeFill.Solid(ColorOf(rgb)) : ShapeFill.NoFill;

    private static ShapeElement MakeShape(PdfVector v, out bool flipH)
    {
        flipH = false;
        var cmds = v.Cmds;
        double w = v.X1 - v.X0, h = v.Y1 - v.Y0;
        var shape = new ShapeInfo { Fill = FillOf(v), Line = LineOf(v), Text = ShapeText.Empty, TextDefaults = new ShapeRun("", Color: Colors.Black) };
        int moves = cmds.Count(c => c.Op == 'M'), lines = cmds.Count(c => c.Op == 'L'), curves = cmds.Count(c => c.Op == 'C');

        if (moves == 1 && lines == 1 && curves == 0 && cmds.Count(c => c.Op == 'Z') == 0 && v.Stroke != null)
        {
            var a = cmds[0].P;
            var b = cmds[1].P;
            flipH = (b[0] - a[0]) * (b[1] - a[1]) < 0; // the "line" preset runs top-left → bottom-right
            shape = shape with { Preset = "line", Fill = ShapeFill.NoFill };
        }
        else if (moves == 1 && curves == 0 && IsRectangle(cmds, v) && w > 0.3 && h > 0.3) shape = shape with { Preset = "rect" };
        else if (moves == 1 && curves == 4 && lines <= 1 && IsEllipse(cmds, v)) shape = shape with { Preset = "ellipse" };
        else if (moves == 1 && curves == 4 && lines is 4 or 5 && RoundRectRadius(cmds, v) is double r)
            shape = shape with { Preset = "roundRect", Adjust = $"adj={Math.Round(Math.Clamp(r / Math.Max(0.1, Math.Min(w, h)) * 100000, 0, 50000)).ToString(CultureInfo.InvariantCulture)}" };
        else shape = shape with { Preset = "custom", CustomGeometry = CustomGeometry(v) };
        return ShapeElement.Create(shape, Units.PtToPx(Math.Max(w, 0)), Units.PtToPx(Math.Max(h, 0)));
    }

    /// <summary>The distinct points of a single straight-sided subpath (the closing point dropped).</summary>
    private static List<double[]> Corners(List<PdfCmd> cmds)
    {
        var pts = cmds.Where(c => c.Op is 'M' or 'L').Select(c => c.P).ToList();
        if (pts.Count > 1 && Math.Abs(pts[0][0] - pts[^1][0]) < 0.3 && Math.Abs(pts[0][1] - pts[^1][1]) < 0.3) pts.RemoveAt(pts.Count - 1);
        return pts;
    }

    private static bool IsRectangle(List<PdfCmd> cmds, PdfVector v)
    {
        var pts = Corners(cmds);
        if (pts.Count != 4) return false;
        bool closed = cmds.Any(c => c.Op == 'Z') || cmds.Count(c => c.Op is 'M' or 'L') == 5;
        if (!closed && v.Fill == null) return false; // an open three-sided outline isn't a rectangle
        double tol = 0.6;
        return pts.All(p => (Math.Abs(p[0] - v.X0) < tol || Math.Abs(p[0] - v.X1) < tol) && (Math.Abs(p[1] - v.Y0) < tol || Math.Abs(p[1] - v.Y1) < tol))
               && pts.Select(p => (Math.Abs(p[0] - v.X0) < tol, Math.Abs(p[1] - v.Y0) < tol)).Distinct().Count() == 4;
    }

    private static bool IsEllipse(List<PdfCmd> cmds, PdfVector v)
    {
        double w = v.X1 - v.X0, h = v.Y1 - v.Y0, cx = (v.X0 + v.X1) / 2, cy = (v.Y0 + v.Y1) / 2;
        if (w < 1 || h < 1) return false;
        double tx = Math.Max(0.6, w * 0.03), ty = Math.Max(0.6, h * 0.03);
        var ends = cmds.Where(c => c.Op is 'M' or 'C').Select(c => c.Op == 'M' ? c.P : c.P[4..]).ToList();
        bool OnSide(double[] p) =>
            Math.Abs(p[0] - cx) < tx && (Math.Abs(p[1] - v.Y0) < ty || Math.Abs(p[1] - v.Y1) < ty)
            || Math.Abs(p[1] - cy) < ty && (Math.Abs(p[0] - v.X0) < tx || Math.Abs(p[0] - v.X1) < tx);
        return ends.All(OnSide) && ends.Take(4).Select(p => (Math.Round((p[0] - cx) / w * 2), Math.Round((p[1] - cy) / h * 2))).Distinct().Count() == 4;
    }

    /// <summary>The corner radius of a rounded rectangle (four axis-aligned lines joined by four arcs), else null.</summary>
    private static double? RoundRectRadius(List<PdfCmd> cmds, PdfVector v)
    {
        var body = cmds.Where(c => c.Op is 'L' or 'C').ToList();
        var prev = cmds[0].P;
        var radii = new List<double>();
        int straight = 0;
        foreach (var c in body)
        {
            var end = c.Op == 'L' ? c.P : c.P[4..];
            double dx = Math.Abs(end[0] - prev[0]), dy = Math.Abs(end[1] - prev[1]);
            if (c.Op == 'L')
            {
                if (dx < 0.01 && dy < 0.01) { prev = end; continue; } // the closing segment
                if (dx > 0.6 && dy > 0.6) return null;
                straight++;
            }
            else
            {
                if (Math.Abs(dx - dy) > Math.Max(0.6, Math.Max(dx, dy) * 0.1)) return null;
                radii.Add((dx + dy) / 2);
            }
            prev = end;
        }
        if (straight != 4 || radii.Count != 4 || radii.Max() - radii.Min() > Math.Max(0.6, radii.Max() * 0.1)) return null;
        return radii.Average();
    }

    /// <summary>An a:custGeom of the path, relative to its box (EMU): moveTo / lnTo / cubicBezTo / close.</summary>
    private static string CustomGeometry(PdfVector v)
    {
        long W = Math.Max(1, Emu(v.X1 - v.X0)), H = Math.Max(1, Emu(v.Y1 - v.Y0));
        string Pt(double x, double y) => $"<a:pt x=\"{Math.Clamp(Emu(x - v.X0), 0, W)}\" y=\"{Math.Clamp(Emu(y - v.Y0), 0, H)}\"/>";
        var sb = new StringBuilder("<a:custGeom xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\"><a:avLst/><a:gdLst/><a:ahLst/><a:cxnLst/>");
        sb.Append("<a:rect l=\"l\" t=\"t\" r=\"r\" b=\"b\"/><a:pathLst><a:path w=\"").Append(W).Append("\" h=\"").Append(H).Append('"');
        if (v.Fill == null) sb.Append(" fill=\"none\"");
        if (v.Stroke == null) sb.Append(" stroke=\"0\"");
        sb.Append('>');
        foreach (var c in v.Cmds)
        {
            switch (c.Op)
            {
                case 'M': sb.Append("<a:moveTo>").Append(Pt(c.P[0], c.P[1])).Append("</a:moveTo>"); break;
                case 'L': sb.Append("<a:lnTo>").Append(Pt(c.P[0], c.P[1])).Append("</a:lnTo>"); break;
                case 'C': sb.Append("<a:cubicBezTo>").Append(Pt(c.P[0], c.P[1])).Append(Pt(c.P[2], c.P[3])).Append(Pt(c.P[4], c.P[5])).Append("</a:cubicBezTo>"); break;
                case 'Z': sb.Append("<a:close/>"); break;
            }
        }
        return sb.Append("</a:path></a:pathLst></a:custGeom>").ToString();
    }

    #endregion

    #region Dense drawings

    /// <summary>Room around a drawing for half its widest stroke.</summary>
    private static double Pad(PdfFloat f) => f.Drawing == null ? 0 : f.Drawing.Where(v => v.Stroke != null).Select(v => v.WidthPt / 2).DefaultIfEmpty(0).Max() + 1;

    private static Image MakePicture(PdfFloat f, out bool flipH)
    {
        flipH = false;
        double pad = Pad(f), wPt = f.X1 - f.X0 + 2 * pad, hPt = f.Y1 - f.Y0 + 2 * pad;
        if (wPt < 1 || hPt < 1) return null;
        double scale = Dpi / 72;
        if (Math.Max(wPt, hPt) * scale > 4000) scale = 4000 / Math.Max(wPt, hPt);
        int pw = Math.Max(1, (int)Math.Ceiling(wPt * scale)), ph = Math.Max(1, (int)Math.Ceiling(hPt * scale));
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.PushTransform(new ScaleTransform(scale, scale));
            dc.PushTransform(new TranslateTransform(pad - f.X0, pad - f.Y0));
            foreach (var v in f.Drawing) DrawVector(dc, v);
            foreach (var t in f.Texts)
            {
                var ft = new FormattedText(t.Text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                    new Typeface(SafeFonts.Family(t.Font), t.Italic ? FontStyles.Italic : FontStyles.Normal, t.Bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal),
                    Math.Max(1, t.SizePt), new SolidColorBrush(ColorOf(t.Rgb)), 1.0);
                dc.DrawText(ft, new Point(t.X, t.Baseline - ft.Baseline));
            }
        }
        var rtb = new RenderTargetBitmap(pw, ph, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var ms = new MemoryStream();
        enc.Save(ms);
        var bytes = ms.ToArray();
        return DocHelpers.CreateImage(bytes, "image/png", Units.PtToPx(wPt), Units.PtToPx(hPt));
    }

    private static void DrawVector(DrawingContext dc, PdfVector v)
    {
        var geo = new PathGeometry { FillRule = v.EvenOdd ? FillRule.EvenOdd : FillRule.Nonzero };
        PathFigure fig = null;
        foreach (var c in v.Cmds)
        {
            switch (c.Op)
            {
                case 'M':
                    fig = new PathFigure { StartPoint = new Point(c.P[0], c.P[1]), IsFilled = v.Fill != null };
                    geo.Figures.Add(fig);
                    break;
                case 'L': fig?.Segments.Add(new LineSegment(new Point(c.P[0], c.P[1]), true)); break;
                case 'C': fig?.Segments.Add(new BezierSegment(new Point(c.P[0], c.P[1]), new Point(c.P[2], c.P[3]), new Point(c.P[4], c.P[5]), true)); break;
                case 'Z': if (fig != null) fig.IsClosed = true; break;
            }
        }
        Brush brush = v.Fill is int f ? new SolidColorBrush(ColorOf(f)) : null;
        Pen pen = null;
        if (v.Stroke is int s)
        {
            pen = new Pen(new SolidColorBrush(ColorOf(s)), Math.Max(0.1, v.WidthPt))
            {
                StartLineCap = v.Cap switch { 1 => PenLineCap.Round, 2 => PenLineCap.Square, _ => PenLineCap.Flat },
                LineJoin = v.Join switch { 1 => PenLineJoin.Round, 2 => PenLineJoin.Bevel, _ => PenLineJoin.Miter },
            };
            pen.EndLineCap = pen.DashCap = pen.StartLineCap;
            if (v.Dash != null) pen.DashStyle = new DashStyle(v.Dash.Select(d => d / Math.Max(0.1, v.WidthPt)), 0);
        }
        dc.DrawGeometry(brush, pen, geo);
    }

    #endregion
}
