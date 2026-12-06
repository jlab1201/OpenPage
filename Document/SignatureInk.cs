using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace OpenPage.Document;

/*
 * Hand-drawn signatures (Dialogs/SignatureDialog.cs): the raw mouse / pen / touch points of each stroke are cleaned and
 * smoothed automatically, then drawn as Bézier curves with round caps and joins. RenderPng makes the transparent picture
 * that is saved (Services/SignatureStore.cs) and inserted.
 *  1. Simplify: points closer than MinDistance to the last kept point are dropped (jitter, repeated events); the last point
 *     is always kept, so a stroke ends where the pen was lifted.
 *  2. Smooth: a light moving average (weights 1-2-1) and two passes of Chaikin corner cutting; both keep the end points.
 *  3. Geometry: the smoothed points as a Catmull-Rom spline turned into cubic Béziers (a StreamGeometry). A single point
 *     (a dot over an "i") becomes a very short line, which the round caps draw as a dot.
 * TotalTurning measures how wiggly a stroke is (the self-test checks that smoothing lowers it).
 */
public static class SignatureInk
{
    /// <summary>Points closer than this (DIPs) to the previous kept point are dropped.</summary>
    public const double MinDistance = 1.5;

    public static List<Point> Simplify(IReadOnlyList<Point> points, double minDistance = MinDistance)
    {
        var result = new List<Point>();
        if (points == null || points.Count == 0) return result;
        result.Add(points[0]);
        for (int i = 1; i < points.Count; i++)
        {
            bool last = i == points.Count - 1;
            if ((points[i] - result[^1]).Length >= minDistance) result.Add(points[i]);
            else if (last && result.Count > 1) result[^1] = points[i]; // the pen-up point replaces a too-close one
            else if (last && points[i] != result[0]) result.Add(points[i]);
        }
        return result;
    }

    /// <summary>A 1-2-1 moving average; the first and last points stay.</summary>
    public static List<Point> Average(IReadOnlyList<Point> p)
    {
        if (p.Count < 3) return p.ToList();
        var result = new List<Point>(p.Count) { p[0] };
        for (int i = 1; i < p.Count - 1; i++)
            result.Add(new Point((p[i - 1].X + 2 * p[i].X + p[i + 1].X) / 4, (p[i - 1].Y + 2 * p[i].Y + p[i + 1].Y) / 4));
        result.Add(p[^1]);
        return result;
    }

    /// <summary>Chaikin corner cutting (each segment → points at 1/4 and 3/4); the first and last points stay.</summary>
    public static List<Point> Chaikin(IReadOnlyList<Point> points, int passes = 2)
    {
        var p = points.ToList();
        for (int pass = 0; pass < passes && p.Count >= 3; pass++)
        {
            var next = new List<Point>(p.Count * 2) { p[0] };
            for (int i = 0; i < p.Count - 1; i++)
            {
                Point a = p[i], b = p[i + 1];
                if (i > 0) next.Add(new Point(0.75 * a.X + 0.25 * b.X, 0.75 * a.Y + 0.25 * b.Y));
                if (i < p.Count - 2) next.Add(new Point(0.25 * a.X + 0.75 * b.X, 0.25 * a.Y + 0.75 * b.Y));
            }
            next.Add(p[^1]);
            p = next;
        }
        return p;
    }

    /// <summary>The automatic smoothing of one raw stroke: simplify, average, Chaikin.</summary>
    public static List<Point> Smooth(IReadOnlyList<Point> raw) => Chaikin(Average(Simplify(raw)), 2);

    /// <summary>Smoothed strokes as one geometry of cubic Bézier curves (Catmull-Rom through the points).</summary>
    public static Geometry ToGeometry(IEnumerable<IReadOnlyList<Point>> strokes)
    {
        var g = new StreamGeometry();
        using (var c = g.Open())
        {
            foreach (var p in strokes)
            {
                if (p == null || p.Count == 0) continue;
                c.BeginFigure(p[0], false, false);
                if (p.Count == 1) { c.LineTo(p[0] + new Vector(0.01, 0), true, true); continue; }
                for (int i = 0; i < p.Count - 1; i++)
                {
                    Point p0 = i > 0 ? p[i - 1] : p[i], p1 = p[i], p2 = p[i + 1], p3 = i + 2 < p.Count ? p[i + 2] : p[i + 1];
                    var c1 = p1 + (p2 - p0) / 6;
                    var c2 = p2 - (p3 - p1) / 6;
                    c.BezierTo(c1, c2, p2, true, true);
                }
            }
        }
        g.Freeze();
        return g;
    }

    /// <summary>Sum of the absolute direction changes along a polyline (radians): higher = more wiggly.</summary>
    public static double TotalTurning(IReadOnlyList<Point> p)
    {
        double total = 0;
        for (int i = 1; i < p.Count - 1; i++)
        {
            Vector a = p[i] - p[i - 1], b = p[i + 1] - p[i];
            if (a.Length < 1e-9 || b.Length < 1e-9) continue;
            total += Math.Abs(Vector.AngleBetween(a, b)) * Math.PI / 180;
        }
        return total;
    }

    public static Pen MakePen(Color color, double thickness)
    {
        var pen = new Pen(new SolidColorBrush(color), thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        pen.Freeze();
        return pen;
    }

    /// <summary>
    /// The signature as a transparent PNG cropped to the ink (plus the pen's width), rendered at scale × 96 dpi (3 = sharp
    /// when printed); the file's dpi says so, so its natural size is the size drawn. size = that size in DIPs.
    /// </summary>
    public static byte[] RenderPng(IReadOnlyList<IReadOnlyList<Point>> rawStrokes, Color color, double thickness, out Size size, double scale = 3)
    {
        var strokes = rawStrokes.Where(s => s != null && s.Count > 0).Select(s => (IReadOnlyList<Point>)Smooth(s)).ToList();
        if (strokes.Count == 0) throw new InvalidOperationException("The signature is empty.");
        var geometry = ToGeometry(strokes);
        var pen = MakePen(color, thickness);
        var bounds = geometry.GetRenderBounds(pen);
        bounds.Inflate(2, 2);
        int w = Math.Max(1, (int)Math.Ceiling(bounds.Width * scale)), h = Math.Max(1, (int)Math.Ceiling(bounds.Height * scale));
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.PushTransform(new TranslateTransform(-bounds.X, -bounds.Y));
            dc.DrawGeometry(null, pen, geometry);
            dc.Pop();
        }
        var rtb = new RenderTargetBitmap(w, h, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        rtb.Render(visual);
        // straight (not premultiplied) alpha for the file
        var straight = new FormatConvertedBitmap(rtb, PixelFormats.Bgra32, null, 0);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(straight));
        using var ms = new MemoryStream();
        enc.Save(ms);
        size = new Size(w / scale, h / scale);
        return ms.ToArray();
    }
}
