using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.DocumentLayoutAnalysis.PageSegmenter;
using UglyToad.PdfPig.DocumentLayoutAnalysis.WordExtractor;
using UglyToad.PdfPig.Graphics.Colors;
using UglyToad.PdfPig.Graphics.Operations;
using UglyToad.PdfPig.Graphics.Operations.InlineImages;
using UglyToad.PdfPig.Graphics.Operations.TextShowing;

namespace OpenPage.Document.Pdf;

/*
 * One PDF page → ordered content elements (PDF import). Runs on a worker thread; uses PdfPig (Apache-2.0):
 *  1. Words: NearestNeighbourWordExtractor. Horizontal words become PdfWords with per-letter style parts (font name
 *     mapped by PdfFontMap, size, colour, baseline); rotated words are collected as plain text.
 *  2. Vector paths (ISO 32000-1 8.5): axis-aligned strokes and hairline rectangles become rule segments. Segments that
 *     connect into a grid with every boundary drawn (merged cells allowed when the merged area is a rectangle) make a
 *     ruled table; its words go into the cells. Short rules under / through a line's words are underline / strikeout.
 *     Every other visible path is dropped (counted for the "some graphics could not be converted" note).
 *  3. Images (page.GetImages): PNG via TryGetPng, JPEG (DCTDecode) as the raw stream; image masks, JPEG 2000, JBIG2 and
 *     undecodable colour spaces are skipped. A picture with words on it, or covering most of a page with text, floats at
 *     its place (Overlay): in front of the text when it was painted after those words (a stamp), else behind it (a page
 *     background, a picture with a printed caption); a scan under invisible OCR text is dropped. The others are in the
 *     text flow; a text block running past one (above / beside / below it) is cut at its top and bottom.
 *  4. Blocks: PdfPig's Docstrum (else RecursiveXYCut) groups the remaining words into blocks; lines are rebuilt inside
 *     each block (vertical overlap, so superscripts stay on their line). Lines the segmentation cut into pieces on the
 *     same baseline are joined again, and a superscript / subscript left on a line of its own joins the line it belongs to.
 *  5. Reading order: a recursive X-Y cut over blocks, tables and pictures. Horizontal bands top to bottom; inside a band,
 *     columns left to right. Consecutive bands with the same column gutter and text on both sides are merged first, so a
 *     two-column page reads column by column even where its paragraph gaps line up. A picture alone beside text in a
 *     band is marked as wrapped (left or right).
 */
internal sealed class PdfElement
{
    public List<PdfLine> Lines;   // text block
    public PdfTable Table;
    public PdfImage Image;
    public string RotatedText;
    public double X0, X1, Y0, Y1;
    public double ColL = double.NaN, ColR = double.NaN;

    public void Measure()
    {
        if (Lines == null || Lines.Count == 0) return;
        X0 = Lines.Min(l => l.X0); X1 = Lines.Max(l => l.X1);
        Y0 = Lines.Min(l => l.Y0); Y1 = Lines.Max(l => l.Y1);
    }
}

internal sealed class PdfPageData
{
    public int Index;
    public double W, H;
    public List<PdfElement> Elements = new();
    public bool Failed, Scanned;
    public List<PdfFloat> Floats = new();
    public bool HasText => Elements.Any(e => e.Lines != null || e.Table != null);
}

internal static class PdfPageAnalyzer
{
    private readonly record struct Seg(bool Horizontal, double Pos, double A, double B, int Path);
    private readonly record struct Fill(double X0, double Y0, double X1, double Y1, int Rgb, int Path);

    public static PdfPageData Analyze(Page page, int index, PdfDocModel stats)
    {
        var data = new PdfPageData { Index = index };
        var crop = page.CropBox.Bounds;
        double ox = Math.Min(crop.Left, crop.Right), top = Math.Max(crop.Top, crop.Bottom);
        data.W = Math.Abs(crop.Width) > 1 ? Math.Abs(crop.Width) : page.Width;
        data.H = Math.Abs(crop.Height) > 1 ? Math.Abs(crop.Height) : page.Height;
        double X(double x) => x - ox;
        double Y(double y) => top - y;

        // ---- words ----
        var map = new Dictionary<Word, PdfWord>(ReferenceEqualityComparer.Instance);
        var rotated = new List<string>();
        var invisible = new HashSet<PdfWord>();
        IEnumerable<Word> raw;
        try { raw = page.GetWords(NearestNeighbourWordExtractor.Instance).ToList(); }
        catch (Exception) { raw = Array.Empty<Word>(); }
        foreach (var w in raw)
        {
            var letters = w.Letters.Where(l => !string.IsNullOrWhiteSpace(l.Value)).ToList();
            if (letters.Count == 0) continue;
            if (w.TextOrientation != TextOrientation.Horizontal)
            {
                rotated.Add(Clean(string.Concat(letters.Select(l => l.Value))));
                stats.RotatedWords++;
                continue;
            }
            var pw = MakeWord(letters, X, Y);
            if (pw != null) pw.Seq = letters.Min(l => l.TextSequence);
            if (pw != null && pw.X1 > -5 && pw.X0 < data.W + 5 && pw.Y1 > -5 && pw.Y0 < data.H + 5)
            {
                map[w] = pw;
                if (letters.All(l => l.RenderingMode is TextRenderingMode.Neither or TextRenderingMode.NeitherClip)) invisible.Add(pw); // OCR text of a scan
            }
        }

        // ---- vector graphics: rules, fills, the rest dropped ----
        var segs = new List<Seg>();
        var fills = new List<Fill>();
        var visiblePaths = new List<int>();
        var used = new HashSet<int>();
        var vectors = new Dictionary<int, PdfVector>();
        var simple = new HashSet<int>();
        try { ReadPaths(page, X, Y, segs, fills, visiblePaths, vectors, simple); }
        catch (Exception) { }

        var words = map.Values.ToList();
        foreach (var table in DetectTables(segs, fills, words, used))
        {
            data.Elements.Add(new PdfElement { Table = table, X0 = table.X0, X1 = table.X1, Y0 = table.Y0, Y1 = table.Y1 });
            stats.Tables++;
        }
        var inTable = new HashSet<PdfWord>(data.Elements.SelectMany(e => e.Table.Cells).SelectMany(c => c.Lines).SelectMany(l => l.Words));

        // ---- blocks and lines (PdfPig Docstrum; recursive X-Y cut if that fails) ----
        var free = map.Where(kv => !inTable.Contains(kv.Value)).ToList();
        var blocks = new List<List<PdfWord>>();
        if (free.Count > 0)
        {
            foreach (var segmenter in new Func<IEnumerable<Word>, IEnumerable<UglyToad.PdfPig.DocumentLayoutAnalysis.TextBlock>>[]
                     { w => DocstrumBoundingBoxes.Instance.GetBlocks(w), w => RecursiveXYCut.Instance.GetBlocks(w) })
            {
                try
                {
                    var assigned = new HashSet<PdfWord>();
                    blocks.Clear();
                    foreach (var b in segmenter(free.Select(kv => kv.Key).ToList()))
                    {
                        var group = b.TextLines.SelectMany(l => l.Words).Where(map.ContainsKey).Select(x => map[x]).Where(assigned.Add).ToList();
                        if (group.Count > 0) blocks.Add(group);
                    }
                    var missed = free.Select(kv => kv.Value).Where(x => !assigned.Contains(x)).ToList();
                    if (missed.Count > 0) blocks.Add(missed);
                    break;
                }
                catch (Exception) { blocks.Clear(); }
            }
            if (blocks.Count == 0) blocks.Add(free.Select(kv => kv.Value).ToList());
        }
        foreach (var group in blocks)
        {
            // a block is cut where its lines are far apart (a table or picture may sit in the gap): reading order needs it
            var chunk = new List<PdfLine>();
            void Add()
            {
                if (chunk.Count == 0) return;
                var el = new PdfElement { Lines = chunk };
                el.Measure();
                data.Elements.Add(el);
                chunk = new List<PdfLine>();
            }
            foreach (var line in GroupLines(group, index))
            {
                if (chunk.Count > 0 && line.Y0 - chunk[^1].Y1 > Math.Max(line.SizePt, chunk[^1].SizePt) * 1.0) Add();
                chunk.Add(line);
            }
            Add();
        }
        JoinLineFragments(data.Elements);
        AttachScripts(data.Elements);
        JoinLineFragments(data.Elements); // pieces a marker kept apart ("22" | "nd" | "and they")
        Decorate(data.Elements.Where(e => e.Lines != null).SelectMany(e => e.Lines)
                     .Concat(data.Elements.Where(e => e.Table != null).SelectMany(e => e.Table.Cells).SelectMany(c => c.Lines)), segs, used, simple);

        // ---- images: in the text flow, or floating behind / in front of the text ----
        bool hasText = map.Count > 0;
        var overlays = new List<PdfFloat>();
        try
        {
            var images = page.GetImages().ToList();
            var drawnAfter = ImageOrder(page, images.Count);
            for (int i = 0; i < images.Count; i++)
            {
                var pi = ReadImage(images[i], X, Y, data, stats);
                if (pi == null) continue;
                switch (hasText ? Overlay(pi, i, map.Values, invisible, drawnAfter?[i], data) : null)
                {
                    case null:
                        data.Elements.Add(new PdfElement { Image = pi, X0 = pi.X0, X1 = pi.X1, Y0 = pi.Y0, Y1 = pi.Y1 });
                        break;
                    case PdfFloat f when f.Image == null:
                        stats.DroppedGraphics++; // a scan under its own OCR text: the text is the content
                        break;
                    case PdfFloat f:
                        overlays.Add(f);
                        break;
                }
            }
        }
        catch (Exception) { stats.SkippedImages++; }
        if (!hasText && data.Elements.Any(e => e.Image != null))
        {
            data.Scanned = true;
            foreach (var e in data.Elements.Where(e => e.Image != null)) e.Image.Scanned = true;
        }

        // ---- the other vector graphics: editable shapes, or one picture per dense drawing (PdfVectors.cs) ----
        try { data.Floats = PdfVectors.Build(vectors.Where(kv => !used.Contains(kv.Key)).Select(kv => kv.Value).ToList(), data, stats); }
        catch (Exception) { stats.DroppedGraphics += visiblePaths.Count(p => !used.Contains(p)); }
        data.Floats.AddRange(overlays);

        SplitAroundImages(data.Elements);
        data.Elements = Order(data.Elements);
        if (rotated.Count > 0) data.Elements.Add(new PdfElement { RotatedText = string.Join(" ", rotated), Y0 = data.H, Y1 = data.H });
        return data;
    }

    #region Words and lines

    private static string Clean(string s)
    {
        if (string.IsNullOrEmpty(s)) return s;
        var chars = s.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            chars[i] = chars[i] switch
            {
                '' or '' or '' or '' or '' or '' or '' or '' => '•',
                '' or '' => '▪',
                ' ' => ' ',
                _ => chars[i],
            };
        }
        return new string(chars).Replace("ﬁ", "fi").Replace("ﬂ", "fl").Replace("ﬀ", "ff").Replace("ﬃ", "ffi").Replace("ﬄ", "ffl");
    }

    private static PdfWord MakeWord(List<Letter> letters, Func<double, double> X, Func<double, double> Y)
    {
        var w = new PdfWord();
        PdfPart cur = null;
        foreach (var l in letters)
        {
            var details = l.FontDetails;
            var (family, bold, italic) = PdfFontMap.Map(l.FontName, details?.IsBold == true || details?.Weight >= 600, details?.IsItalic == true);
            if (l.RenderingMode == TextRenderingMode.FillThenStroke) bold = true; // "poor man's bold": filled and outlined
            var size = l.PointSize > 0.5 ? l.PointSize : l.FontSize;
            if (!(size > 0.5) || double.IsNaN(size)) size = 10;
            size = Math.Round(size * 2) / 2;
            var rgb = Rgb(l.FillColor ?? l.Color);
            var baseline = Y(l.StartBaseLine.Y);
            if (cur != null && cur.Font == family && cur.Bold == bold && cur.Italic == italic && Math.Abs(cur.SizePt - size) < 0.01 && cur.Rgb == rgb
                && Math.Abs(cur.Baseline - baseline) < size * 0.1)
                cur.Text += Clean(l.Value);
            else
            {
                cur = new PdfPart { Text = Clean(l.Value), Font = family, Bold = bold, Italic = italic, SizePt = size, Rgb = rgb, Baseline = baseline };
                w.Parts.Add(cur);
            }
        }
        w.Text = string.Concat(w.Parts.Select(p => p.Text));
        if (w.Text.Trim().Length == 0) return null;
        w.X0 = letters.Min(l => Math.Min(X(l.StartBaseLine.X), X(l.BoundingBox.Left)));
        w.X1 = letters.Max(l => Math.Max(X(l.EndBaseLine.X), X(l.BoundingBox.Right)));
        var main = w.Parts.OrderByDescending(p => p.Text.Length * p.SizePt).First();
        w.SizePt = main.SizePt;
        w.Baseline = main.Baseline;
        w.Y0 = w.Baseline - w.SizePt * 0.8;
        w.Y1 = w.Baseline + w.SizePt * 0.22;
        return w;
    }

    private static int Rgb(IColor c)
    {
        if (c == null) return 0;
        try
        {
            var (r, g, b) = c.ToRGBValues();
            int R = (int)Math.Round(Math.Clamp(r, 0, 1) * 255), G = (int)Math.Round(Math.Clamp(g, 0, 1) * 255), B = (int)Math.Round(Math.Clamp(b, 0, 1) * 255);
            if (R < 24 && G < 24 && B < 24) return 0; // near black is black
            return (R << 16) | (G << 8) | B;
        }
        catch (Exception) { return 0; } // pattern / unusual colour spaces
    }

    /// <summary>Groups words into lines by vertical overlap with each line's main box (so smaller raised/lowered text stays).</summary>
    public static List<PdfLine> GroupLines(IEnumerable<PdfWord> words, int page)
    {
        var lines = new List<(PdfLine Line, double Y0, double Y1, double Size)>();
        foreach (var w in words.OrderByDescending(w => w.SizePt).ThenBy(w => w.Baseline))
        {
            int best = -1;
            double bestOverlap = 0;
            for (int i = 0; i < lines.Count; i++)
            {
                var (_, y0, y1, size) = lines[i];
                var overlap = Math.Min(y1, w.Y1) - Math.Max(y0, w.Y0);
                var need = 0.5 * Math.Min(y1 - y0, w.Y1 - w.Y0);
                if (overlap >= need && overlap > bestOverlap) { best = i; bestOverlap = overlap; }
            }
            if (best < 0) lines.Add((new PdfLine { Words = { w }, Page = page }, w.Y0, w.Y1, w.SizePt));
            else lines[best].Line.Words.Add(w);
        }
        var result = lines.Select(l => l.Line).ToList();
        foreach (var l in result) l.Measure();
        result.Sort((a, b) => a.Baseline.CompareTo(b.Baseline));
        return result;
    }

    /// <summary>
    /// The block segmentation sometimes cuts a line into pieces in different blocks (around a lowered subscript or a raised
    /// marker, whose small boxes upset its neighbour distances): a line on the same baseline as a line of another block, at
    /// most a wide word space away (0.6 em; column gutters are wider), joins that line. Smaller blocks join bigger ones.
    /// </summary>
    internal static void JoinLineFragments(List<PdfElement> elements)
    {
        var texts = elements.Where(e => e.Lines != null).ToList();
        if (texts.Count < 2) return;
        static bool Fragment(PdfLine a, PdfLine b)
        {
            double em = Math.Max(a.SizePt, b.SizePt);
            if (Math.Min(a.SizePt, b.SizePt) < em * 0.7 || Math.Abs(a.Baseline - b.Baseline) > Math.Max(1, em * 0.2)) return false;
            double gap = Math.Max(b.X0 - a.X1, a.X0 - b.X1);
            return gap > -1 && gap < em * 0.6;
        }
        bool joined = true;
        while (joined)
        {
            joined = false;
            foreach (var e in texts.Where(e => e.Lines.Count > 0).OrderBy(e => e.Lines.Count).ToList())
                foreach (var line in e.Lines.ToList())
                {
                    var host = texts.Where(o => o != e).SelectMany(o => o.Lines).FirstOrDefault(l => Fragment(l, line));
                    if (host == null) continue;
                    host.Words.AddRange(line.Words);
                    host.Measure();
                    e.Lines.Remove(line);
                    joined = true;
                }
        }
        foreach (var e in texts) e.Measure();
        elements.RemoveAll(e => e.Lines is { Count: 0 });
    }

    /// <summary>
    /// Superscripts / subscripts the block segmentation left on a line of their own (a raised footnote number, an ordinal
    /// suffix, a chemical index in another block, or too far off the line for GroupLines): a short line of smaller text,
    /// raised or lowered within the height of a line it touches on the left or right, joins that line.
    /// </summary>
    internal static void AttachScripts(List<PdfElement> elements)
    {
        var all = elements.Where(e => e.Lines != null).SelectMany(e => e.Lines).ToList();
        foreach (var small in all.Where(l => l.Words.Count <= 2 && l.Text.Length <= 8).OrderBy(l => l.SizePt).ToList())
        {
            if (small.Words.Count == 0) continue;
            PdfLine best = null;
            double bestGap = double.MaxValue;
            foreach (var l in all)
            {
                if (l == small || l.Words.Count == 0 || small.SizePt >= l.SizePt * 0.9) continue;
                double em = l.SizePt, rise = l.Baseline - small.Baseline;
                if (!(rise > em * 0.15 && rise < em * 0.65 || rise < -em * 0.08 && rise > -em * 0.45)) continue;
                double gap = Math.Max(l.X0 - small.X1, small.X0 - l.X1); // negative: within the line's width
                if (gap > em * 0.6) continue;
                if (gap < 0 && l.Words.Any(w => w.X0 < small.X1 - 0.5 && small.X0 < w.X1 - 0.5)) continue; // over / under a word: not beside it
                gap = Math.Max(0, gap) + Math.Abs(rise) * 0.01;
                if (gap < bestGap) { best = l; bestGap = gap; }
            }
            if (best == null) continue;
            best.Words.AddRange(small.Words);
            best.Measure();
            small.Words.Clear();
        }
        foreach (var e in elements.Where(e => e.Lines != null))
        {
            e.Lines.RemoveAll(l => l.Words.Count == 0);
            e.Measure();
        }
        elements.RemoveAll(e => e.Lines is { Count: 0 });
    }

    /// <summary>Underline / strikeout from short rules under or through a line's words.</summary>
    private static void Decorate(IEnumerable<PdfLine> lines, List<Seg> segs, HashSet<int> used, HashSet<int> simple)
    {
        var horizontal = segs.Where(s => s.Horizontal && !used.Contains(s.Path) && simple.Contains(s.Path)).ToList();
        if (horizontal.Count == 0) return;
        foreach (var line in lines)
        {
            var s = line.SizePt;
            foreach (var seg in horizontal)
            {
                if (seg.A < line.X0 - s * 0.6 || seg.B > line.X1 + s * 0.6) continue; // a rule wider than the text isn't a decoration
                bool under = seg.Pos >= line.Baseline - s * 0.05 && seg.Pos <= line.Baseline + s * 0.3;
                bool strike = seg.Pos >= line.Baseline - s * 0.45 && seg.Pos <= line.Baseline - s * 0.15;
                if (!under && !strike) continue;
                bool any = false;
                foreach (var w in line.Words)
                {
                    var overlap = Math.Min(w.X1, seg.B) - Math.Max(w.X0, seg.A);
                    if (overlap < (w.X1 - w.X0) * 0.7) continue;
                    if (under) w.Underline = true; else w.Strike = true;
                    any = true;
                }
                if (any) used.Add(seg.Path);
            }
        }
    }

    #endregion

    #region Paths, rules and tables

    private static void ReadPaths(Page page, Func<double, double> X, Func<double, double> Y, List<Seg> segs, List<Fill> fills, List<int> visible,
                                  Dictionary<int, PdfVector> vectors, HashSet<int> simple)
    {
        int index = -1;
        foreach (var path in page.Paths)
        {
            index++;
            if (path.IsClipping || !path.IsStroked && !path.IsFilled) continue;
            int strokeRgb = path.IsStroked ? Rgb(path.StrokeColor) : -1, fillRgb = path.IsFilled ? Rgb(path.FillColor) : -1;
            bool whiteFill = fillRgb == 0xFFFFFF, whiteStroke = strokeRgb == 0xFFFFFF;
            var vector = MakeVector(path, X, Y, index, strokeRgb, fillRgb);
            if ((!path.IsFilled || whiteFill) && (!path.IsStroked || whiteStroke))
            {
                // invisible on a white page; a white fill can still matter inside a dense drawing (e.g. a chart's plot area)
                if (vector != null && whiteFill) { vector.WhiteOnly = true; vectors[index] = vector; }
                continue;
            }
            visible.Add(index);
            if (vector != null)
            {
                vectors[index] = vector;
                // one straight segment or a hairline bar: the only kind of path that can be an underline / strikeout
                var lines = vector.Cmds.Count(c => c.Op == 'L');
                if (vector.Cmds.All(c => c.Op != 'C') && vector.Cmds.Count(c => c.Op == 'M') == 1
                    && (lines == 1 || Math.Min(vector.X1 - vector.X0, vector.Y1 - vector.Y0) <= 2.5)) simple.Add(index);
            }
            foreach (var sub in path)
            {
                var pts = new List<(double X, double Y)>();
                bool curve = false;
                foreach (var cmd in sub.Commands)
                {
                    switch (cmd)
                    {
                        case PdfSubpath.Move m: pts.Add((X(m.Location.X), Y(m.Location.Y))); break;
                        case PdfSubpath.Line l:
                            if (pts.Count == 0) pts.Add((X(l.From.X), Y(l.From.Y)));
                            pts.Add((X(l.To.X), Y(l.To.Y)));
                            break;
                        case PdfSubpath.CubicBezierCurve: curve = true; break;
                    }
                }
                if (curve || pts.Count < 2) continue;
                double x0 = pts.Min(p => p.X), x1 = pts.Max(p => p.X), y0 = pts.Min(p => p.Y), y1 = pts.Max(p => p.Y);
                bool axisAligned = pts.Zip(pts.Skip(1)).All(z => Math.Abs(z.First.X - z.Second.X) < 0.6 || Math.Abs(z.First.Y - z.Second.Y) < 0.6);
                bool rect = sub.IsDrawnAsRectangle || axisAligned && pts.Count is 4 or 5 && x1 - x0 > 0.1 && y1 - y0 > 0.1;
                if (rect)
                {
                    double w = x1 - x0, h = y1 - y0;
                    if (path.IsFilled && !whiteFill && Math.Min(w, h) <= 2.5 && Math.Max(w, h) >= 3)
                    {
                        if (w >= h) segs.Add(new Seg(true, (y0 + y1) / 2, x0, x1, index));
                        else segs.Add(new Seg(false, (x0 + x1) / 2, y0, y1, index));
                    }
                    else if (path.IsStroked && !whiteStroke)
                    {
                        segs.Add(new Seg(true, y0, x0, x1, index));
                        segs.Add(new Seg(true, y1, x0, x1, index));
                        segs.Add(new Seg(false, x0, y0, y1, index));
                        segs.Add(new Seg(false, x1, y0, y1, index));
                    }
                    else if (path.IsFilled && !whiteFill) fills.Add(new Fill(x0, y0, x1, y1, fillRgb, index));
                    continue;
                }
                if (!path.IsStroked || whiteStroke) continue;
                for (int i = 1; i < pts.Count; i++)
                {
                    var (ax, ay) = pts[i - 1];
                    var (bx, by) = pts[i];
                    if (Math.Abs(ay - by) < 0.6 && Math.Abs(ax - bx) >= 3) segs.Add(new Seg(true, (ay + by) / 2, Math.Min(ax, bx), Math.Max(ax, bx), index));
                    else if (Math.Abs(ax - bx) < 0.6 && Math.Abs(ay - by) >= 3) segs.Add(new Seg(false, (ax + bx) / 2, Math.Min(ay, by), Math.Max(ay, by), index));
                }
            }
        }
    }

    /// <summary>The path's geometry and paint in page points (top-left origin); null when it has no drawable segment.</summary>
    private static PdfVector MakeVector(UglyToad.PdfPig.Graphics.PdfPath path, Func<double, double> X, Func<double, double> Y, int index, int strokeRgb, int fillRgb)
    {
        var v = new PdfVector { Order = index, Stroke = strokeRgb >= 0 ? strokeRgb : null, Fill = fillRgb >= 0 ? fillRgb : null };
        try
        {
            v.WidthPt = Math.Max(0.1, (double)path.LineWidth);
            v.Cap = (int)path.LineCapStyle;
            v.Join = (int)path.LineJoinStyle;
            v.EvenOdd = path.FillingRule == FillingRule.EvenOdd;
            var dp = path.LineDashPattern;
            if (dp?.Array is { Count: > 0 } arr && arr.Any(d => d > 0)) v.Dash = arr.Select(d => Math.Max(0, (double)d)).ToArray();
        }
        catch (Exception) { }
        foreach (var sub in path)
        {
            double[] last = null;
            foreach (var cmd in sub.Commands)
            {
                switch (cmd)
                {
                    case PdfSubpath.Move m:
                        last = new[] { X(m.Location.X), Y(m.Location.Y) };
                        v.Cmds.Add(new PdfCmd('M', last));
                        break;
                    case PdfSubpath.Line l:
                        if (last == null) v.Cmds.Add(new PdfCmd('M', new[] { X(l.From.X), Y(l.From.Y) }));
                        last = new[] { X(l.To.X), Y(l.To.Y) };
                        v.Cmds.Add(new PdfCmd('L', last));
                        break;
                    case PdfSubpath.CubicBezierCurve c:
                        if (last == null) v.Cmds.Add(new PdfCmd('M', new[] { X(c.StartPoint.X), Y(c.StartPoint.Y) }));
                        last = new[] { X(c.EndPoint.X), Y(c.EndPoint.Y) };
                        v.Cmds.Add(new PdfCmd('C', new[] { X(c.FirstControlPoint.X), Y(c.FirstControlPoint.Y), X(c.SecondControlPoint.X), Y(c.SecondControlPoint.Y), last[0], last[1] }));
                        break;
                    case PdfSubpath.QuadraticBezierCurve q:
                        double sx = last?[0] ?? X(q.StartPoint.X), sy = last?[1] ?? Y(q.StartPoint.Y);
                        if (last == null) v.Cmds.Add(new PdfCmd('M', new[] { sx, sy }));
                        double qx = X(q.ControlPoint.X), qy = Y(q.ControlPoint.Y), ex = X(q.EndPoint.X), ey = Y(q.EndPoint.Y);
                        v.Cmds.Add(new PdfCmd('C', new[] { sx + 2 * (qx - sx) / 3, sy + 2 * (qy - sy) / 3, ex + 2 * (qx - ex) / 3, ey + 2 * (qy - ey) / 3, ex, ey }));
                        last = new[] { ex, ey };
                        break;
                    case PdfSubpath.Close:
                        v.Cmds.Add(new PdfCmd('Z', Array.Empty<double>()));
                        break;
                }
            }
        }
        // a subpath that is only a move draws nothing
        v.Cmds = v.Cmds.Where((c, i) => c.Op != 'M' || i + 1 < v.Cmds.Count && v.Cmds[i + 1].Op != 'M').ToList();
        if (v.Cmds.Count(c => c.Op is 'L' or 'C') == 0) return null;
        v.Measure();
        return v;
    }

    /// <summary>Collinear, overlapping or touching segments merged into one.</summary>
    private static List<(Seg Seg, List<int> Paths)> MergeCollinear(IEnumerable<Seg> segs)
    {
        var result = new List<(Seg, List<int>)>();
        foreach (var group in segs.OrderBy(s => s.Pos).ThenBy(s => s.A).Aggregate(new List<List<Seg>>(), (acc, s) =>
                 {
                     if (acc.Count > 0 && Math.Abs(acc[^1][0].Pos - s.Pos) <= 1.0) acc[^1].Add(s); else acc.Add(new List<Seg> { s });
                     return acc;
                 }))
        {
            double pos = group.Average(s => s.Pos);
            foreach (var s in group.OrderBy(s => s.A))
            {
                if (result.Count > 0 && result[^1].Item1.Horizontal == s.Horizontal && Math.Abs(result[^1].Item1.Pos - pos) < 0.01 && s.A <= result[^1].Item1.B + 2)
                {
                    var last = result[^1];
                    result[^1] = (last.Item1 with { B = Math.Max(last.Item1.B, s.B) }, last.Item2);
                    last.Item2.Add(s.Path);
                }
                else result.Add((s with { Pos = pos }, new List<int> { s.Path }));
            }
        }
        return result;
    }

    private static List<double> Cluster(IEnumerable<double> values, double tol)
    {
        var list = new List<double>();
        var cur = new List<double>();
        foreach (var v in values.OrderBy(v => v))
        {
            if (cur.Count > 0 && v - cur[^1] > tol) { list.Add(cur.Average()); cur.Clear(); }
            cur.Add(v);
        }
        if (cur.Count > 0) list.Add(cur.Average());
        return list;
    }

    /// <summary>Ruled tables: rule segments that connect into a fully drawn grid. Words inside go into the cells.</summary>
    private static List<PdfTable> DetectTables(List<Seg> segs, List<Fill> fills, List<PdfWord> words, HashSet<int> used)
    {
        var tables = new List<PdfTable>();
        var hs = MergeCollinear(segs.Where(s => s.Horizontal && s.B - s.A >= 6));
        var vs = MergeCollinear(segs.Where(s => !s.Horizontal && s.B - s.A >= 4));
        if (hs.Count < 2 || vs.Count < 2 || hs.Count + vs.Count > 4000) return tables;

        // connected components of crossing / touching horizontal and vertical segments
        int n = hs.Count + vs.Count;
        var parent = Enumerable.Range(0, n).ToArray();
        int Find(int i) { while (parent[i] != i) i = parent[i] = parent[parent[i]]; return i; }
        const double tol = 2.0;
        for (int i = 0; i < hs.Count; i++)
        {
            var h = hs[i].Seg;
            for (int j = 0; j < vs.Count; j++)
            {
                var v = vs[j].Seg;
                if (v.Pos >= h.A - tol && v.Pos <= h.B + tol && h.Pos >= v.A - tol && h.Pos <= v.B + tol)
                    parent[Find(i)] = Find(hs.Count + j);
            }
        }
        var taken = new HashSet<PdfWord>();
        foreach (var comp in Enumerable.Range(0, n).GroupBy(Find))
        {
            var ch = comp.Where(i => i < hs.Count).Select(i => hs[i]).ToList();
            var cv = comp.Where(i => i >= hs.Count).Select(i => vs[i - hs.Count]).ToList();
            if (ch.Count < 2 || cv.Count < 2) continue;
            var xs = Cluster(cv.Select(v => v.Seg.Pos), 3);
            var ys = Cluster(ch.Select(h => h.Seg.Pos), 3);
            if (xs.Count < 2 || ys.Count < 2 || xs.Count > 41 || ys.Count > 401) continue;
            int rows = ys.Count - 1, cols = xs.Count - 1;
            if (rows * cols < 2 || xs[^1] - xs[0] < 30 || ys[^1] - ys[0] < 10) continue;
            if (xs.Zip(xs.Skip(1)).Any(z => z.Second - z.First < 5) || ys.Zip(ys.Skip(1)).Any(z => z.Second - z.First < 5)) continue;

            bool HasV(double x, double y) => cv.Any(v => Math.Abs(v.Seg.Pos - x) <= 3 && v.Seg.A <= y + 1 && v.Seg.B >= y - 1);
            bool HasH(double y, double x) => ch.Any(h => Math.Abs(h.Seg.Pos - y) <= 3 && h.Seg.A <= x + 1 && h.Seg.B >= x - 1);
            var vPresent = new bool[rows, cols + 1];
            var hPresent = new bool[rows + 1, cols];
            for (int r = 0; r < rows; r++)
                for (int c = 0; c <= cols; c++) vPresent[r, c] = HasV(xs[c], (ys[r] + ys[r + 1]) / 2);
            for (int r = 0; r <= rows; r++)
                for (int c = 0; c < cols; c++) hPresent[r, c] = HasH(ys[r], (xs[c] + xs[c + 1]) / 2);
            // the outer border must be drawn: a ruled table, not a few crossing lines
            bool outer = Enumerable.Range(0, rows).All(r => vPresent[r, 0] && vPresent[r, cols])
                         && Enumerable.Range(0, cols).All(c => hPresent[0, c] && hPresent[rows, c]);
            if (!outer) continue;

            // merged cells: missing inner boundaries join cells; every merged area must be a rectangle
            var owner = new int[rows, cols];
            for (int r = 0; r < rows; r++) for (int c = 0; c < cols; c++) owner[r, c] = r * cols + c;
            var up = Enumerable.Range(0, rows * cols).ToArray();
            int F(int i) { while (up[i] != i) i = up[i] = up[up[i]]; return i; }
            for (int r = 0; r < rows; r++)
                for (int c = 0; c < cols; c++)
                {
                    if (c + 1 < cols && !vPresent[r, c + 1]) up[F(r * cols + c)] = F(r * cols + c + 1);
                    if (r + 1 < rows && !hPresent[r + 1, c]) up[F(r * cols + c)] = F((r + 1) * cols + c);
                }
            var cells = new List<PdfCell>();
            bool valid = true;
            foreach (var g in Enumerable.Range(0, rows * cols).GroupBy(F))
            {
                int r0 = g.Min(i => i / cols), r1 = g.Max(i => i / cols), c0 = g.Min(i => i % cols), c1 = g.Max(i => i % cols);
                if (g.Count() != (r1 - r0 + 1) * (c1 - c0 + 1)) { valid = false; break; }
                cells.Add(new PdfCell { Row = r0, Col = c0, RowSpan = r1 - r0 + 1, ColSpan = c1 - c0 + 1 });
            }
            if (!valid || cells.Count < 2) continue;

            // words go to the cell holding their centre; a word across a drawn boundary means this isn't a table
            var cellWords = cells.ToDictionary(c => c, _ => new List<PdfWord>());
            foreach (var w in words)
            {
                if (taken.Contains(w) || w.CenterX < xs[0] || w.CenterX > xs[^1] || w.CenterY < ys[0] || w.CenterY > ys[^1]) continue;
                var cell = cells.FirstOrDefault(c => w.CenterX >= xs[c.Col] && w.CenterX <= xs[c.Col + c.ColSpan] && w.CenterY >= ys[c.Row] && w.CenterY <= ys[c.Row + c.RowSpan]);
                if (cell == null) continue;
                double cl = xs[cell.Col], cr = xs[cell.Col + cell.ColSpan];
                if (w.X0 < cl - (w.X1 - w.X0) * 0.3 || w.X1 > cr + (w.X1 - w.X0) * 0.3) { valid = false; break; }
                cellWords[cell].Add(w);
            }
            if (!valid) continue;

            var table = new PdfTable { Xs = xs.ToArray(), Ys = ys.ToArray(), X0 = xs[0], X1 = xs[^1], Y0 = ys[0], Y1 = ys[^1] };
            foreach (var cell in cells.OrderBy(c => c.Row).ThenBy(c => c.Col))
            {
                if (cellWords[cell].Count > 0) cell.Lines = GroupLines(cellWords[cell], 0);
                foreach (var w in cellWords[cell]) taken.Add(w);
                double cx = (xs[cell.Col] + xs[cell.Col + cell.ColSpan]) / 2, cy = (ys[cell.Row] + ys[cell.Row + cell.RowSpan]) / 2;
                var shade = fills.Cast<Fill?>().LastOrDefault(f => f.Value.X0 <= cx && f.Value.X1 >= cx && f.Value.Y0 <= cy && f.Value.Y1 >= cy
                                                                   && f.Value.X1 - f.Value.X0 < (table.X1 - table.X0) * 1.05 && f.Value.Y1 - f.Value.Y0 < (table.Y1 - table.Y0) * 1.05);
                if (shade is Fill s) cell.Fill = s.Rgb;
                table.Cells.Add(cell);
            }
            foreach (var p in ch.Concat(cv).SelectMany(s => s.Paths)) used.Add(p);
            foreach (var f in fills.Where(f => f.X0 >= table.X0 - 2 && f.X1 <= table.X1 + 2 && f.Y0 >= table.Y0 - 2 && f.Y1 <= table.Y1 + 2)) used.Add(f.Path);
            tables.Add(table);
        }
        return tables;
    }

    #endregion

    #region Images

    private static PdfImage ReadImage(IPdfImage img, Func<double, double> X, Func<double, double> Y, PdfPageData page, PdfDocModel stats)
    {
        var b = img.BoundingBox;
        var xsRaw = new[] { b.TopLeft.X, b.TopRight.X, b.BottomLeft.X, b.BottomRight.X };
        var ysRaw = new[] { b.TopLeft.Y, b.TopRight.Y, b.BottomLeft.Y, b.BottomRight.Y };
        double x0 = Math.Max(0, X(xsRaw.Min())), x1 = Math.Min(page.W, X(xsRaw.Max()));
        double y0 = Math.Max(0, Y(ysRaw.Max())), y1 = Math.Min(page.H, Y(ysRaw.Min()));
        if (x1 - x0 < 8 || y1 - y0 < 8) return null; // tiny (or off the page): decoration, skipped quietly
        if (img.IsImageMask) { stats.SkippedImages++; return null; }
        // the declared size is checked before anything is decoded (a few bytes can declare billions of pixels):
        // over DocxLimits.MaxImagePixels, or past the document's total, the picture is skipped
        long declared;
        try { declared = (long)img.WidthInSamples * img.HeightInSamples; }
        catch (Exception) { declared = 0; }
        if (declared <= 0 || declared > DocxLimits.MaxImagePixels || stats.ImagePixels + declared > DocxLimits.MaxTotalImagePixels)
        { stats.SkippedImages++; return null; }

        byte[] bytes = null;
        string type = null;
        try
        {
            if (img.TryGetPng(out var png) && png is { Length: > 0 }) { bytes = png; type = "image/png"; }
        }
        catch (Exception) { }
        if (bytes == null)
        {
            try
            {
                var rawBytes = img.RawMemory.ToArray();
                // DCTDecode: the stream is a JPEG file (ISO 32000-1 7.4.8). JPEG 2000 / JBIG2 / other filters are skipped.
                if (rawBytes.Length > 4 && rawBytes[0] == 0xFF && rawBytes[1] == 0xD8 && rawBytes[2] == 0xFF
                    && DocxLimits.PixelCount(rawBytes) <= DocxLimits.MaxImagePixels) // the JPEG's own header may say otherwise
                { bytes = rawBytes; type = "image/jpeg"; }
            }
            catch (Exception) { }
        }
        if (bytes == null) { stats.SkippedImages++; return null; }
        stats.ImagePixels += declared;
        return new PdfImage { Bytes = bytes, ContentType = type, X0 = x0, X1 = x1, Y0 = y0, Y1 = y1, Page = page.Index };
    }

    /// <summary>
    /// For each picture of page.GetImages() (content order), the number of text-showing operations painted before it; null
    /// when the page's own content stream doesn't invoke exactly those pictures (forms, pictures inside forms): order unknown.
    /// </summary>
    private static int[] ImageOrder(Page page, int count)
    {
        try
        {
            var result = new List<int>();
            int text = 0;
            foreach (var op in page.Operations)
            {
                switch (op)
                {
                    case ShowText or ShowTextsWithPositioning or MoveToNextLineShowText or MoveToNextLineShowTextWithSpacing: text++; break;
                    case InvokeNamedXObject or BeginInlineImage: result.Add(text); break;
                }
            }
            return result.Count == count ? result.ToArray() : null;
        }
        catch (Exception) { return null; }
    }

    /// <summary>
    /// Whether a picture floats over / under the text instead of sitting in the text flow:
    ///  - null: in the flow (no text on it; a page-sized picture with text is never in the flow);
    ///  - in front of the text when it was painted after all the words on it (a stamp, a signature), else behind it (a page
    ///    background, a picture with a caption or title printed on it, a watermark);
    ///  - a page-sized scan under invisible text (OCR) is dropped: returned as a PdfFloat without Image.
    /// </summary>
    private static PdfFloat Overlay(PdfImage pi, int index, IEnumerable<PdfWord> words, HashSet<PdfWord> invisible, int? textBefore, PdfPageData page)
    {
        var on = words.Where(w => w.CenterX > pi.X0 + 1 && w.CenterX < pi.X1 - 1 && w.CenterY > pi.Y0 + 1 && w.CenterY < pi.Y1 - 1).ToList();
        bool pageSized = pi.WidthPt * pi.HeightPt > page.W * page.H * 0.85;
        if (on.Count == 0 && !pageSized) return null;
        if (pageSized && on.Count > 0 && on.All(invisible.Contains)) return new PdfFloat();
        // TextSequence counts the text-showing operations from 1
        bool front = !pageSized && textBefore is int n && on.Count > 0 && on.All(w => w.Seq <= n);
        return new PdfFloat
        {
            Page = page.Index, Image = pi, X0 = pi.X0, Y0 = pi.Y0, X1 = pi.X1, Y1 = pi.Y1, Behind = !front,
            Order = front ? 1_000_000 + index : index, // backgrounds under the shapes (ordered by their path index), stamps on top
        };
    }

    #endregion

    #region Reading order

    /// <summary>Gaps of at least minGap in the projection of the elements on one axis (start, end).</summary>
    private static List<(double A, double B)> Gaps(IEnumerable<PdfElement> els, bool xAxis, double minGap)
    {
        var spans = els.Select(e => xAxis ? (e.X0, e.X1) : (e.Y0, e.Y1)).OrderBy(s => s.Item1).ToList();
        var gaps = new List<(double, double)>();
        if (spans.Count == 0) return gaps;
        double end = spans[0].Item2;
        foreach (var (a, bb) in spans.Skip(1))
        {
            if (a - end >= minGap) gaps.Add((end, a));
            end = Math.Max(end, bb);
        }
        return gaps;
    }

    private static List<List<PdfElement>> SplitAt(List<PdfElement> els, List<(double A, double B)> gaps, bool xAxis)
    {
        var groups = new List<List<PdfElement>>();
        foreach (var e in els.OrderBy(e => xAxis ? e.X0 : e.Y0))
        {
            var start = xAxis ? e.X0 : e.Y0;
            int k = gaps.Count(g => start >= g.B - 0.01);
            while (groups.Count <= k) groups.Add(new List<PdfElement>());
            groups[k].Add(e);
        }
        return groups.Where(g => g.Count > 0).ToList();
    }

    private const double MinGutter = 7;

    /// <summary>
    /// A text block running past a picture of the text flow (lines above it, shorter lines beside it, lines below it, as
    /// text wrapped around a picture prints) is cut at the picture's top and bottom: the reading order then sees the lines
    /// beside the picture as a column next to it (wrapped), and the paragraph is joined again across the cuts.
    /// </summary>
    private static void SplitAroundImages(List<PdfElement> elements)
    {
        foreach (var img in elements.Where(e => e.Image != null).ToList())
        {
            foreach (var e in elements.Where(e => e.Lines is { Count: > 1 }).ToList())
            {
                if (e.X1 <= img.X0 - MinGutter || e.X0 >= img.X1 + MinGutter || e.Y1 <= img.Y0 || e.Y0 >= img.Y1) continue; // too far to matter
                if (e.Lines.Any(l => l.X0 < img.X1 && l.X1 > img.X0 && l.Y0 < img.Y1 && l.Y1 > img.Y0)) continue; // a line runs across it
                var groups = new[]
                {
                    e.Lines.Where(l => l.Y1 <= img.Y0).ToList(),
                    e.Lines.Where(l => l.Y1 > img.Y0 && l.Y0 < img.Y1).ToList(),
                    e.Lines.Where(l => l.Y0 >= img.Y1).ToList(),
                }.Where(g => g.Count > 0).ToList();
                if (groups.Count < 2) continue;
                int at = elements.IndexOf(e);
                elements.RemoveAt(at);
                foreach (var g in groups)
                {
                    var part = new PdfElement { Lines = g };
                    part.Measure();
                    elements.Insert(at++, part);
                }
            }
        }
    }

    public static List<PdfElement> Order(List<PdfElement> els)
    {
        var result = new List<PdfElement>();
        OrderInto(els, double.NaN, double.NaN, result);
        return result;
    }

    private static void OrderInto(List<PdfElement> els, double colL, double colR, List<PdfElement> result)
    {
        if (els.Count == 0) return;
        if (els.Count == 1) { Assign(els[0], colL, colR); result.Add(els[0]); return; }

        var bands = SplitAt(els, Gaps(els, false, 0.01), false);
        if (bands.Count > 1)
        {
            // merge neighbouring bands that are two text columns with the same gutter (aligned paragraph gaps)
            var merged = new List<List<PdfElement>> { bands[0] };
            foreach (var band in bands.Skip(1))
            {
                if (SameColumns(merged[^1], band)) merged[^1] = merged[^1].Concat(band).ToList();
                else merged.Add(band);
            }
            if (merged.Count > 1)
            {
                foreach (var band in merged) OrderInto(band, colL, colR, result);
                return;
            }
            els = merged[0];
        }

        var gutters = Gaps(els, true, MinGutter);
        if (gutters.Count > 0)
        {
            var columns = SplitAt(els, gutters, true);
            if (RowAligned(columns))
            {
                // label / value rows (a borderless form): keep the rows, line by line
                var combined = new PdfElement { Lines = columns.SelectMany(c => c).SelectMany(e => e.Lines).OrderBy(l => l.Baseline).ThenBy(l => l.X0).ToList() };
                combined.Measure();
                Assign(combined, colL, colR);
                result.Add(combined);
                return;
            }
            if (columns.Count == 2 && columns.Count(c => c.Count == 1 && c[0].Image != null) == 1 && columns.Any(c => c.All(e => e.Lines != null)))
            {
                var img = columns.First(c => c.Count == 1 && c[0].Image != null)[0];
                var text = columns.First(c => c[0] != img);
                if (img.X1 - img.X0 <= (els.Max(e => e.X1) - els.Min(e => e.X0)) * 0.6)
                {
                    img.Image.WrapSide = columns[0][0] == img ? "left" : "right";
                    Assign(img, colL, colR);
                    result.Add(img);
                    // the text beside the picture starts at its own edge on the picture's side (the picture wraps it)
                    bool left = img.Image.WrapSide == "left";
                    img.Image.GapPt = left ? text.Min(e => e.X0) - img.X1 : img.X0 - text.Max(e => e.X1);
                    OrderInto(text, left ? text.Min(e => e.X0) : colL, left ? colR : text.Max(e => e.X1), result);
                    return;
                }
            }
            foreach (var col in columns) OrderInto(col, col.Min(e => e.X0), col.Max(e => e.X1), result);
            return;
        }
        foreach (var e in els.OrderBy(e => e.Y0).ThenBy(e => e.X0))
        {
            Assign(e, colL, colR);
            result.Add(e);
        }
    }

    private static void Assign(PdfElement e, double colL, double colR)
    {
        e.ColL = colL;
        e.ColR = colR;
        if (e.Lines != null) foreach (var l in e.Lines) { l.ColL = colL; l.ColR = colR; }
    }

    /// <summary>Both bands are text split by a gutter at the same place, with a real column (≥ 30 %) on each side.</summary>
    private static bool SameColumns(List<PdfElement> a, List<PdfElement> b)
    {
        if (a.Count < 2 || b.Count < 2 || a.Concat(b).Any(e => e.Lines == null)) return false;
        var ga = TextGutters(a);
        var gb = TextGutters(b);
        return ga.Any(x => gb.Any(y => x.A < y.B && y.A < x.B));
    }

    private static List<(double A, double B)> TextGutters(List<PdfElement> els)
    {
        double l = els.Min(e => e.X0), r = els.Max(e => e.X1), span = r - l;
        return Gaps(els, true, MinGutter).Where(g => g.A - l >= span * 0.3 && r - g.B >= span * 0.3).ToList();
    }

    /// <summary>Columns whose lines pair up by baseline and whose first column is narrow: rows of a form, not text columns.</summary>
    private static bool RowAligned(List<List<PdfElement>> columns)
    {
        if (columns.Count < 2 || columns.Any(c => c.Any(e => e.Lines == null))) return false;
        var first = columns[0].SelectMany(e => e.Lines).ToList();
        var rest = columns.Skip(1).SelectMany(c => c).SelectMany(e => e.Lines).ToList();
        if (first.Count < 2 || rest.Count == 0) return false;
        double l = columns[0].Min(e => e.X0), r = columns[^1].Max(e => e.X1);
        if (columns[0].Max(e => e.X1) - l > (r - l) * 0.3) return false;
        int paired = first.Count(f => rest.Any(x => Math.Abs(x.Baseline - f.Baseline) < Math.Max(1.5, f.SizePt * 0.2)));
        return paired >= first.Count * 0.7;
    }

    #endregion
}
