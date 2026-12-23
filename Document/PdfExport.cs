using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PdfSharp.Drawing;
using PdfSharp.Pdf;

namespace OpenPage.Document;

/*
 * Direct PDF export (Phase 6). No printer: every printed page (the same DocumentPaginator Print uses, so headers/footers,
 * footnotes, list markers, revision markup and field leaders come out exactly as on paper) is walked as a WPF visual
 * tree and re-drawn with PDFsharp 6 (MIT):
 *  - GlyphRunDrawing  -> real PDF text in the run's own font (embedded as a subset, Unicode/ToUnicode so it can be
 *                        selected, searched and extracted), placed glyph cluster by cluster at WPF's positions; runs of
 *                        clusters with the font's natural advances are written as one string.
 *  - GeometryDrawing  -> vector paths (fill rule, dashes, caps, joins); gradient fills approximated, other brushes
 *                        (image/drawing/visual brushes) are rasterized at 192 dpi inside the geometry.
 *  - ImageDrawing     -> images with all their pixels, embedded once per source: the original file of an ordinary JPEG
 *                        (PdfJpeg.CanEmbed), everything else lossless with its transparency; DrawingImages as vectors.
 *  - Visual offsets/transforms, clips and opacity are honoured; opacity masks and bitmap effects are ignored.
 * Per-page sizes come from DocumentPage.Size. Title/author go to the document info, headings to the outline
 * (bookmarks), hyperlinks to link annotations (positions supplied by the caller in page coordinates, DIPs).
 */

/// <summary>A bookmark in the PDF outline (heading). Y is the distance from the top of the page in DIPs.</summary>
public sealed record PdfOutlineItem(string Title, int Level, int PageIndex, double Y);

/// <summary>A clickable area: Uri (external) or TargetPage/TargetY (internal). Rect is in page coordinates (DIPs).</summary>
public sealed record PdfLinkArea(int PageIndex, Rect Rect, string Uri, int TargetPage = -1, double TargetY = 0);

public sealed class PdfExportInfo
{
    public string Title { get; set; }
    public string Author { get; set; }
    public string Subject { get; set; }
    public List<PdfOutlineItem> Outline { get; } = new();
    public List<PdfLinkArea> Links { get; } = new();
}

public static class PdfExport
{
    private const double PtPerDip = 72.0 / 96.0;

    /// <summary>Writes every page of the paginator to a PDF file. Returns the number of pages written.</summary>
    public static int Write(DocumentPaginator paginator, string path, PdfExportInfo info = null)
    {
        info ??= new PdfExportInfo();
        if (!paginator.IsPageCountValid) paginator.ComputePageCount();
        int count = paginator.PageCount;
        using var doc = new PdfDocument();
        doc.Info.Creator = "OpenPage";
        if (!string.IsNullOrWhiteSpace(info.Title)) doc.Info.Title = info.Title;
        if (!string.IsNullOrWhiteSpace(info.Author)) doc.Info.Author = info.Author;
        if (!string.IsNullOrWhiteSpace(info.Subject)) doc.Info.Subject = info.Subject;
        var writer = new VisualToPdf();
        var heights = new List<double>();
        for (int i = 0; i < count; i++)
        {
            var dp = paginator.GetPage(i);
            if (dp == null || dp == DocumentPage.Missing) break;
            var size = dp.Size;
            if (!(size.Width > 1) || !(size.Height > 1)) size = paginator.PageSize;
            var page = doc.AddPage();
            page.Width = XUnit.FromPoint(size.Width * PtPerDip);
            page.Height = XUnit.FromPoint(size.Height * PtPerDip);
            heights.Add(size.Height);
            using (var g = XGraphics.FromPdfPage(page, XGraphicsUnit.Presentation))
            {
                g.IntersectClip(new XRect(0, 0, size.Width, size.Height));
                if (dp.Visual != null) writer.DrawVisual(g, dp.Visual);
            }
        }
        PdfJpeg.RestoreOriginals(doc, writer.OriginalJpegs);
        int written = doc.PageCount;

        // ---- links ----
        foreach (var link in info.Links)
        {
            if (link.PageIndex < 0 || link.PageIndex >= written || link.Rect.IsEmpty) continue;
            var page = doc.Pages[link.PageIndex];
            double h = heights[link.PageIndex];
            var r = new PdfRectangle(new XPoint(link.Rect.Left * PtPerDip, (h - link.Rect.Bottom) * PtPerDip),
                                     new XPoint(link.Rect.Right * PtPerDip, (h - link.Rect.Top) * PtPerDip));
            if (!string.IsNullOrEmpty(link.Uri)) page.AddWebLink(r, link.Uri);
            else if (link.TargetPage >= 0 && link.TargetPage < written)
                page.AddDocumentLink(r, link.TargetPage + 1,
                    new XPoint(0, Math.Max(0, (heights[link.TargetPage] - Math.Max(0, link.TargetY - 12)) * PtPerDip)));
        }

        // ---- outline (bookmarks from headings) ----
        var stack = new List<(int Level, PdfOutline Outline)>();
        foreach (var item in info.Outline)
        {
            if (item.PageIndex < 0 || item.PageIndex >= written || string.IsNullOrWhiteSpace(item.Title)) continue;
            while (stack.Count > 0 && stack[^1].Level >= item.Level) stack.RemoveAt(stack.Count - 1);
            var parent = stack.Count > 0 ? stack[^1].Outline.Outlines : doc.Outlines;
            var o = parent.Add(item.Title.Trim(), doc.Pages[item.PageIndex], true);
            o.PageDestinationType = PdfPageDestinationType.Xyz;
            o.Left = 0;
            o.Top = Math.Max(0, (heights[item.PageIndex] - Math.Max(0, item.Y - 12)) * PtPerDip); // PDF y (from the bottom), a little above the heading
            stack.Add((item.Level, o));
        }
        if (doc.Outlines.Count > 0) doc.PageMode = PdfPageMode.UseOutlines;

        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        // Write to a temporary file first so a failure never leaves a half-written PDF behind.
        var temp = path + ".tmp";
        try
        {
            doc.Save(temp);
            File.Move(temp, path, true);
        }
        catch
        {
            try { File.Delete(temp); } catch (Exception) { }
            throw;
        }
        return written;
    }

    /// <summary>Re-draws WPF visuals and drawings with an XGraphics.</summary>
    private sealed class VisualToPdf
    {
        private XGraphics _g;
        private double _opacity = 1;
        private readonly Dictionary<(Uri, StyleSimulations, double), XFont> _fonts = new();
        private readonly Dictionary<(Uri, StyleSimulations), XGlyphTypeface> _typefaces = new();
        private readonly Dictionary<ImageSource, XImage> _images = new();

        /// <summary>JPEG files PDFsharp got with an added header (PdfJpeg.WithJfif).</summary>
        public HashSet<byte[]> OriginalJpegs { get; } = new();

        public void DrawVisual(XGraphics g, Visual root)
        {
            _g = g;
            _opacity = 1;
            Walk(root);
        }

        private void Walk(Visual v)
        {
            if (v is UIElement ue && ue.Visibility != Visibility.Visible) return;
            var opacity = VisualTreeHelper.GetOpacity(v);
            if (opacity <= 0.001) return;
            var state = _g.Save();
            var saved = _opacity;
            try
            {
                var offset = VisualTreeHelper.GetOffset(v);
                if (offset.X != 0 || offset.Y != 0) _g.TranslateTransform(offset.X, offset.Y, XMatrixOrder.Prepend);
                if (VisualTreeHelper.GetTransform(v) is Transform t && !t.Value.IsIdentity) Multiply(t.Value);
                if (VisualTreeHelper.GetClip(v) is Geometry clip) Clip(clip);
                _opacity *= opacity;
                if (VisualTreeHelper.GetDrawing(v) is Drawing d) DrawDrawing(d);
                int n = VisualTreeHelper.GetChildrenCount(v);
                for (int i = 0; i < n; i++)
                    if (VisualTreeHelper.GetChild(v, i) is Visual c) Walk(c);
            }
            finally
            {
                _opacity = saved;
                _g.Restore(state);
            }
        }

        private void Multiply(Matrix m) =>
            _g.MultiplyTransform(new XMatrix(m.M11, m.M12, m.M21, m.M22, m.OffsetX, m.OffsetY), XMatrixOrder.Prepend);

        private void Clip(Geometry clip)
        {
            if (clip is RectangleGeometry rg && rg.RadiusX == 0 && rg.RadiusY == 0 && (rg.Transform == null || rg.Transform.Value.IsIdentity))
            {
                var r = rg.Rect;
                if (r.IsEmpty) r = new Rect(0, 0, 0, 0);
                _g.IntersectClip(new XRect(r.X, r.Y, r.Width, r.Height));
            }
            else if (ToPath(clip) is XGraphicsPath p) _g.IntersectClip(p);
        }

        private void DrawDrawing(Drawing d)
        {
            switch (d)
            {
                case DrawingGroup group:
                {
                    if (group.Opacity <= 0.001 || group.Children.Count == 0) return;
                    var state = _g.Save();
                    var saved = _opacity;
                    try
                    {
                        if (group.Transform != null && !group.Transform.Value.IsIdentity) Multiply(group.Transform.Value);
                        if (group.ClipGeometry != null) Clip(group.ClipGeometry);
                        _opacity *= group.Opacity;
                        foreach (var child in group.Children) DrawDrawing(child);
                    }
                    finally
                    {
                        _opacity = saved;
                        _g.Restore(state);
                    }
                    break;
                }
                case GeometryDrawing gd:
                    DrawGeometry(gd.Geometry, gd.Brush, gd.Pen);
                    break;
                case GlyphRunDrawing grd:
                    DrawGlyphRun(grd.GlyphRun, grd.ForegroundBrush);
                    break;
                case ImageDrawing id:
                    DrawImage(id.ImageSource, id.Rect);
                    break;
            }
        }

        // ---------------------------------------------------------------- colors, brushes, pens

        private static Color AverageColor(Brush b) => b switch
        {
            SolidColorBrush s => s.Color,
            GradientBrush gb when gb.GradientStops.Count > 0 => Color.FromArgb(
                (byte)gb.GradientStops.Average(s => s.Color.A), (byte)gb.GradientStops.Average(s => s.Color.R),
                (byte)gb.GradientStops.Average(s => s.Color.G), (byte)gb.GradientStops.Average(s => s.Color.B)),
            _ => Colors.Black,
        };

        private XColor ToXColor(Color c, double brushOpacity)
        {
            var a = Math.Clamp(c.A / 255.0 * brushOpacity * _opacity, 0, 1);
            return XColor.FromArgb((int)Math.Round(a * 255), c.R, c.G, c.B);
        }

        /// <summary>Null when the brush is invisible; NotSupported (null + rasterize=true) for image/drawing/visual brushes.</summary>
        private XBrush ToXBrush(Brush b, Rect bounds, out bool rasterize)
        {
            rasterize = false;
            if (b == null || b.Opacity <= 0.001) return null;
            switch (b)
            {
                case SolidColorBrush s:
                    return s.Color.A == 0 ? null : new XSolidBrush(ToXColor(s.Color, s.Opacity));
                case LinearGradientBrush lg when lg.GradientStops.Count >= 2 && (lg.Transform == null || lg.Transform.Value.IsIdentity)
                                                 && (lg.RelativeTransform == null || lg.RelativeTransform.Value.IsIdentity):
                {
                    var stops = lg.GradientStops.OrderBy(s => s.Offset).ToList();
                    Point p1 = lg.StartPoint, p2 = lg.EndPoint;
                    if (lg.MappingMode == BrushMappingMode.RelativeToBoundingBox && !bounds.IsEmpty)
                    {
                        p1 = new Point(bounds.X + p1.X * bounds.Width, bounds.Y + p1.Y * bounds.Height);
                        p2 = new Point(bounds.X + p2.X * bounds.Width, bounds.Y + p2.Y * bounds.Height);
                    }
                    if ((p2 - p1).Length < 0.01) return new XSolidBrush(ToXColor(AverageColor(lg), lg.Opacity));
                    return new XLinearGradientBrush(new XPoint(p1.X, p1.Y), new XPoint(p2.X, p2.Y),
                                                    ToXColor(stops[0].Color, lg.Opacity), ToXColor(stops[^1].Color, lg.Opacity));
                }
                case GradientBrush gb:
                    return new XSolidBrush(ToXColor(AverageColor(gb), gb.Opacity));
                default:
                    rasterize = true;
                    return null;
            }
        }

        private XPen ToXPen(Pen p)
        {
            if (p?.Brush == null || p.Brush.Opacity <= 0.001 || p.Thickness <= 0 || double.IsNaN(p.Thickness)) return null;
            var color = AverageColor(p.Brush);
            if (color.A == 0) return null;
            var pen = new XPen(ToXColor(color, p.Brush.Opacity), p.Thickness)
            {
                LineCap = p.StartLineCap switch
                {
                    PenLineCap.Round => XLineCap.Round,
                    PenLineCap.Square => XLineCap.Square,
                    _ => XLineCap.Flat,
                },
                LineJoin = p.LineJoin switch
                {
                    PenLineJoin.Round => XLineJoin.Round,
                    PenLineJoin.Bevel => XLineJoin.Bevel,
                    _ => XLineJoin.Miter,
                },
                MiterLimit = Math.Max(1, p.MiterLimit),
            };
            if (p.DashStyle?.Dashes is { Count: > 0 } dashes && dashes.Any(x => x > 0))
            {
                // WPF and PDFsharp both express dashes in multiples of the pen width; PDF can't draw zero-length dashes
                // with flat caps, so they become tiny dots.
                pen.DashPattern = dashes.Select(x => Math.Max(x, 0.01)).ToArray();
                pen.DashOffset = p.DashStyle.Offset;
            }
            return pen;
        }

        // ---------------------------------------------------------------- geometry

        private void DrawGeometry(Geometry geometry, Brush brush, Pen pen)
        {
            if (geometry == null || geometry.IsEmpty()) return;
            var bounds = geometry.Bounds;
            var xbrush = ToXBrush(brush, bounds, out bool rasterize);
            var xpen = ToXPen(pen);
            if (rasterize) RasterizeFill(geometry, brush);
            if (xbrush == null && xpen == null) return;

            bool plain = geometry.Transform == null || geometry.Transform.Value.IsIdentity;
            if (plain && geometry is RectangleGeometry rg && rg.RadiusX == 0 && rg.RadiusY == 0)
            {
                var r = rg.Rect;
                var xr = new XRect(r.X, r.Y, r.Width, r.Height);
                if (xbrush != null && xpen != null) _g.DrawRectangle(xpen, xbrush, xr);
                else if (xbrush != null) _g.DrawRectangle(xbrush, xr);
                else _g.DrawRectangle(xpen, xr);
                return;
            }
            if (plain && geometry is LineGeometry lg)
            {
                if (xpen != null) _g.DrawLine(xpen, lg.StartPoint.X, lg.StartPoint.Y, lg.EndPoint.X, lg.EndPoint.Y);
                return;
            }
            var path = ToPath(geometry);
            if (path == null) return;
            if (xbrush != null && xpen != null) _g.DrawPath(xpen, xbrush, path);
            else if (xbrush != null) _g.DrawPath(xbrush, path);
            else _g.DrawPath(xpen, path);
        }

        private static XGraphicsPath ToPath(Geometry geometry)
        {
            var pg = PathGeometry.CreateFromGeometry(geometry);
            if (pg == null || pg.Figures.Count == 0) return null;
            var m = pg.Transform?.Value ?? Matrix.Identity;
            XPoint P(Point p) { p = m.Transform(p); return new XPoint(p.X, p.Y); }
            var path = new XGraphicsPath { FillMode = pg.FillRule == FillRule.Nonzero ? XFillMode.Winding : XFillMode.Alternate };
            foreach (var figure in pg.Figures)
            {
                var f = figure;
                // Arcs under a non-uniform transform can't be expressed directly: flatten those figures.
                if (!m.IsIdentity && f.Segments.Any(s => s is ArcSegment))
                {
                    var flat = new PathGeometry(new[] { f.Clone() }).GetFlattenedPathGeometry();
                    if (flat.Figures.Count == 0) continue;
                    f = flat.Figures[0];
                }
                path.StartFigure();
                var cur = f.StartPoint;
                foreach (var seg in f.Segments)
                {
                    switch (seg)
                    {
                        case LineSegment l:
                            path.AddLine(P(cur), P(l.Point)); cur = l.Point; break;
                        case PolyLineSegment pl:
                            foreach (var pt in pl.Points) { path.AddLine(P(cur), P(pt)); cur = pt; }
                            break;
                        case BezierSegment b:
                            path.AddBezier(P(cur), P(b.Point1), P(b.Point2), P(b.Point3)); cur = b.Point3; break;
                        case PolyBezierSegment pb:
                            for (int i = 0; i + 2 < pb.Points.Count; i += 3)
                            {
                                path.AddBezier(P(cur), P(pb.Points[i]), P(pb.Points[i + 1]), P(pb.Points[i + 2]));
                                cur = pb.Points[i + 2];
                            }
                            break;
                        case QuadraticBezierSegment q:
                            AddQuadratic(path, P, cur, q.Point1, q.Point2); cur = q.Point2; break;
                        case PolyQuadraticBezierSegment pq:
                            for (int i = 0; i + 1 < pq.Points.Count; i += 2)
                            {
                                AddQuadratic(path, P, cur, pq.Points[i], pq.Points[i + 1]);
                                cur = pq.Points[i + 1];
                            }
                            break;
                        case ArcSegment a:
                            path.AddArc(P(cur), P(a.Point), new XSize(a.Size.Width, a.Size.Height), a.RotationAngle, a.IsLargeArc,
                                        a.SweepDirection == SweepDirection.Clockwise ? XSweepDirection.Clockwise : XSweepDirection.Counterclockwise);
                            cur = a.Point;
                            break;
                    }
                }
                if (f.IsClosed) path.CloseFigure();
            }
            return path;
        }

        private static void AddQuadratic(XGraphicsPath path, Func<Point, XPoint> P, Point p0, Point c, Point p1)
        {
            var c1 = p0 + 2.0 / 3.0 * (c - p0);
            var c2 = p1 + 2.0 / 3.0 * (c - p1);
            path.AddBezier(P(p0), P(c1), P(c2), P(p1));
        }

        /// <summary>Image/drawing/visual brushes: rendered to a bitmap clipped to the geometry.</summary>
        private void RasterizeFill(Geometry geometry, Brush brush)
        {
            var b = geometry.Bounds;
            if (b.IsEmpty || b.Width < 0.5 || b.Height < 0.5) return;
            double scale = 2;
            while (b.Width * scale * b.Height * scale > 4_000_000 && scale > 0.25) scale /= 2;
            int w = Math.Max(1, (int)Math.Ceiling(b.Width * scale)), h = Math.Max(1, (int)Math.Ceiling(b.Height * scale));
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                dc.PushTransform(new ScaleTransform(scale, scale));
                dc.PushTransform(new TranslateTransform(-b.X, -b.Y));
                dc.DrawGeometry(brush, null, geometry);
            }
            var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            rtb.Freeze();
            var img = ToXImage(rtb);
            if (img == null) return;
            var state = _g.Save();
            try
            {
                Clip(geometry);
                _g.DrawImage(img, b.X, b.Y, w / scale, h / scale);
            }
            finally { _g.Restore(state); }
        }

        // ---------------------------------------------------------------- images

        private void DrawImage(ImageSource source, Rect rect)
        {
            if (source == null || rect.IsEmpty || rect.Width <= 0 || rect.Height <= 0) return;
            if (source is DrawingImage di)
            {
                var drawing = di.Drawing;
                var b = drawing?.Bounds ?? Rect.Empty;
                if (b.IsEmpty || b.Width <= 0 || b.Height <= 0) return;
                var state = _g.Save();
                try
                {
                    _g.IntersectClip(new XRect(rect.X, rect.Y, rect.Width, rect.Height));
                    var m = Matrix.Identity;
                    m.Translate(-b.X, -b.Y);
                    m.Scale(rect.Width / b.Width, rect.Height / b.Height);
                    m.Translate(rect.X, rect.Y);
                    Multiply(m);
                    DrawDrawing(drawing);
                }
                finally { _g.Restore(state); }
                return;
            }
            if (source is not BitmapSource bs) return;
            if (!_images.TryGetValue(source, out var img)) _images[source] = img = ToXImage(bs);
            if (img == null) return; // (partially transparent pictures are drawn opaque: PDFsharp has no image alpha constant)
            _g.DrawImage(img, rect.X, rect.Y, rect.Width, rect.Height);
        }

        private XImage ToXImage(BitmapSource bs)
        {
            try
            {
                if (DocHelpers.OriginalBytes(bs) is byte[] file && PdfJpeg.CanEmbed(file, bs))
                {
                    var jpeg = PdfJpeg.WithJfif(file);
                    if (jpeg != file) OriginalJpegs.Add(file);
                    return XImage.FromStream(new MemoryStream(jpeg, 0, jpeg.Length, false, true));
                }
            }
            catch (Exception) { } // embedded lossless instead
            try
            {
                // PNG keeps transparency (PDFsharp writes an SMask); bitmaps are converted to 32 bpp first.
                BitmapSource src = bs;
                if (src.Format != PixelFormats.Bgra32 && src.Format != PixelFormats.Bgr24 && src.Format != PixelFormats.Bgr32)
                    src = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(src));
                var ms = new MemoryStream();
                enc.Save(ms);
                ms.Position = 0;
                return XImage.FromStream(ms);
            }
            catch (Exception)
            {
                try { return XImage.FromBitmapSource(bs); }
                catch (Exception) { return null; }
            }
        }

        // ---------------------------------------------------------------- text

        private void DrawGlyphRun(GlyphRun run, Brush foreground)
        {
            if (run?.GlyphIndices == null || run.GlyphIndices.Count == 0 || run.GlyphTypeface == null) return;
            var brush = ToXBrush(foreground, Rect.Empty, out bool rasterize);
            if (rasterize) brush = new XSolidBrush(ToXColor(Colors.Black, 1));
            if (brush == null) return;
            var gt = run.GlyphTypeface;
            double em = run.FontRenderingEmSize;
            var font = GetFont(gt, em);
            if (font == null) return;

            var glyphs = run.GlyphIndices;
            var adv = run.AdvanceWidths;
            var offs = run.GlyphOffsets;
            var chars = run.Characters;
            var map = run.ClusterMap;
            var origin = run.BaselineOrigin;
            bool rtl = (run.BidiLevel & 1) == 1;
            int glyphCount = glyphs.Count;

            // Glyph x positions (relative to the origin, along the baseline).
            var x = new double[glyphCount + 1];
            for (int i = 0; i < glyphCount; i++) x[i + 1] = x[i] + adv[i];

            IDictionary<int, ushort> cmap = null;
            IDictionary<ushort, double> natural = null;
            try { cmap = gt.CharacterToGlyphMap; natural = gt.AdvanceWidths; } catch (Exception) { }

            if (chars == null || chars.Count == 0) return; // nothing to extract or map to
            int charCount = chars.Count;
            var segment = new System.Text.StringBuilder();
            double segX = 0, segY = 0;
            bool prevNatural = false;
            void Flush()
            {
                if (segment.Length > 0)
                    _g.DrawString(segment.ToString(), font, brush, origin.X + segX, origin.Y + segY, XStringFormats.Default);
                segment.Clear();
            }

            int c = 0;
            while (c < charCount)
            {
                // A cluster: characters c..c2-1 drawn by glyphs g0..g1-1.
                int g0 = map != null && map.Count == charCount ? map[c] : Math.Min(c, glyphCount - 1);
                int c2 = c + 1;
                if (map != null && map.Count == charCount) while (c2 < charCount && map[c2] == g0) c2++;
                int g1 = map != null && map.Count == charCount ? (c2 < charCount ? map[c2] : glyphCount) : Math.Min(c2, glyphCount);
                if (g1 <= g0) g1 = Math.Min(g0 + 1, glyphCount);

                var text = new string(chars.Skip(c).Take(c2 - c).Select(ch => ch < ' ' && ch != '\t' ? ' ' : ch).ToArray());
                double gx = rtl ? -x[g1] : x[g0];
                double ox = offs != null && g0 < offs.Count ? offs[g0].X : 0;
                double oy = offs != null && g0 < offs.Count ? -offs[g0].Y : 0;

                bool mappable = c2 - c == 1 && g1 - g0 == 1 && cmap != null && cmap.TryGetValue(chars[c], out var mg) && mg == glyphs[g0];
                bool advNatural = mappable && natural != null && natural.TryGetValue(glyphs[g0], out var na) && Math.Abs(na * em - adv[g0]) < 0.01;
                bool noOffset = Math.Abs(ox) < 0.001 && Math.Abs(oy) < 0.001;

                if (segment.Length > 0 && prevNatural && mappable && noOffset && !rtl) segment.Append(text);
                else
                {
                    Flush();
                    segX = gx + ox;
                    segY = oy;
                    segment.Append(text);
                }
                prevNatural = advNatural && noOffset && !rtl;
                c = c2;
            }
            Flush();
        }

        private XFont GetFont(GlyphTypeface gt, double em)
        {
            var uri = gt.FontUri;
            var sim = gt.StyleSimulations;
            var key = (uri, sim, Math.Round(em, 3));
            if (_fonts.TryGetValue(key, out var font)) return font;
            try
            {
                if (!_typefaces.TryGetValue((uri, sim), out var xgt))
                    _typefaces[(uri, sim)] = xgt = new XGlyphTypeface(XFontSource.GetOrCreateFrom(FontBytes(gt)));
                font = new XFont(xgt, em, XPdfFontOptions.UnicodeDefault, (XStyleSimulations)(int)sim);
            }
            catch (Exception)
            {
                // A font PDFsharp can't read: fall back to a standard font (text stays searchable).
                try { font = new XFont("Arial", em, XFontStyleEx.Regular, XPdfFontOptions.UnicodeDefault); }
                catch (Exception) { font = null; }
            }
            return _fonts[key] = font;
        }

        /// <summary>The font file of a glyph typeface; a face of a TrueType collection is extracted into a standalone font.</summary>
        private static byte[] FontBytes(GlyphTypeface gt)
        {
            byte[] bytes;
            var uri = gt.FontUri;
            if (uri != null && uri.IsFile && File.Exists(uri.LocalPath)) bytes = File.ReadAllBytes(uri.LocalPath);
            else
            {
                using var s = gt.GetFontStream();
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                bytes = ms.ToArray();
            }
            if (bytes.Length > 12 && bytes[0] == 't' && bytes[1] == 't' && bytes[2] == 'c' && bytes[3] == 'f')
                bytes = ExtractCollectionFace(bytes, FaceIndex(gt));
            return bytes;
        }

        private static int FaceIndex(GlyphTypeface gt)
        {
            var fragment = gt.FontUri?.Fragment;
            if (!string.IsNullOrEmpty(fragment) && int.TryParse(fragment.TrimStart('#'), out var n)) return n;
            try
            {
                var prop = typeof(GlyphTypeface).GetProperty("FaceIndex", BindingFlags.Instance | BindingFlags.NonPublic);
                if (prop?.GetValue(gt) is int i) return i;
            }
            catch (Exception) { }
            return 0;
        }

        /// <summary>Copies the tables of one face of a .ttc into a standalone .ttf/.otf.</summary>
        internal static byte[] ExtractCollectionFace(byte[] ttc, int index)
        {
            static int U32(byte[] b, int o) => (b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3];
            static int U16(byte[] b, int o) => (b[o] << 8) | b[o + 1];
            static void W32(byte[] b, int o, int v) { b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v; }
            int numFonts = U32(ttc, 8);
            if (index < 0 || index >= numFonts) index = 0;
            int off = U32(ttc, 12 + 4 * index);
            int numTables = U16(ttc, off + 4);
            var tables = new List<(int Dir, int Offset, int Length)>();
            int size = 12 + 16 * numTables;
            for (int i = 0; i < numTables; i++)
            {
                int dir = off + 12 + 16 * i;
                int length = U32(ttc, dir + 12);
                tables.Add((dir, U32(ttc, dir + 8), length));
                size += (length + 3) & ~3;
            }
            var result = new byte[size];
            Array.Copy(ttc, off, result, 0, 12 + 16 * numTables);
            int pos = 12 + 16 * numTables;
            for (int i = 0; i < numTables; i++)
            {
                var (_, tOffset, length) = tables[i];
                Array.Copy(ttc, tOffset, result, pos, Math.Min(length, ttc.Length - tOffset));
                W32(result, 12 + 16 * i + 8, pos);
                pos += (length + 3) & ~3;
            }
            return result;
        }
    }
}
