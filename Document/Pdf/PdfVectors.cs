namespace OpenPage.Document.Pdf;

/*
 * Vector graphics of a PDF page that aren't table rules, cell shading or text decorations (PDF import). Worker thread:
 *  - left out: paths painted white only (kept for drawings, see below), page backgrounds (a fill over most of the page);
 *  - paths are grouped by touching / nearby bounding boxes (3 pt); a group of 40 or more paths is a dense drawing (a chart,
 *    a diagram) and becomes ONE picture (rendered by PdfShapes.cs on the UI thread) with the white fills inside it and,
 *    unless it covers half the page or more, the words inside it (they leave the text flow);
 *  - every other path becomes an editable shape (PdfShapes.cs maps it to a line / rect / roundRect / ellipse preset or a
 *    custom geometry). More than 150 shapes on one page are turned into one picture as well.
 * Shapes and pictures float at their place on the page; filled ones go behind the text, outlines in front.
 */
internal static class PdfVectors
{
    public const int DenseCount = 40;
    private const int MaxShapesPerPage = 150;
    private const double Gap = 3;

    public static List<PdfFloat> Build(List<PdfVector> vectors, PdfPageData page, PdfDocModel stats)
    {
        var floats = new List<PdfFloat>();
        double pageArea = page.W * page.H;
        var white = vectors.Where(v => v.WhiteOnly).ToList();
        var visible = new List<PdfVector>();
        foreach (var v in vectors.Where(v => !v.WhiteOnly))
        {
            if (v.X1 < -2 || v.X0 > page.W + 2 || v.Y1 < -2 || v.Y0 > page.H + 2) continue; // off the page
            bool background = v.Fill != null && (v.X1 - v.X0) * (v.Y1 - v.Y0) > pageArea * 0.85;
            if (background) { stats.DroppedGraphics++; continue; }
            visible.Add(v);
        }
        if (visible.Count == 0) return floats;

        // groups of touching / nearby paths
        var groups = new List<List<PdfVector>>();
        if (visible.Count > 3000) groups.Add(visible); // too many to compare: one drawing
        else
        {
            var parent = Enumerable.Range(0, visible.Count).ToArray();
            int Find(int i) { while (parent[i] != i) i = parent[i] = parent[parent[i]]; return i; }
            var order = Enumerable.Range(0, visible.Count).OrderBy(i => visible[i].X0).ToArray();
            for (int a = 0; a < order.Length; a++)
            {
                var va = visible[order[a]];
                for (int b = a + 1; b < order.Length; b++)
                {
                    var vb = visible[order[b]];
                    if (vb.X0 > va.X1 + Gap) break; // sorted by X0: nothing further can touch
                    if (vb.Y0 <= va.Y1 + Gap && va.Y0 <= vb.Y1 + Gap) parent[Find(order[a])] = Find(order[b]);
                }
            }
            groups = Enumerable.Range(0, visible.Count).GroupBy(Find).Select(g => g.Select(i => visible[i]).ToList()).ToList();
        }

        var singles = new List<PdfVector>();
        foreach (var g in groups)
        {
            if (g.Count >= DenseCount) floats.Add(Drawing(g, white, page, true));
            else singles.AddRange(g);
        }
        if (singles.Count > MaxShapesPerPage)
        {
            floats.Add(Drawing(singles, white, page, false));
            singles.Clear();
        }
        foreach (var v in singles)
            floats.Add(new PdfFloat
            {
                Page = page.Index, Vector = v, X0 = v.X0, Y0 = v.Y0, X1 = v.X1, Y1 = v.Y1, Order = v.Order,
                Behind = v.Fill is int f && f != 0xFFFFFF, // filled boxes and bars sit behind the text; outlines in front
            });
        return floats.OrderBy(f => f.Order).ToList();
    }

    /// <summary>A dense drawing as one picture: its paths, the white fills inside it and (if it isn't page-sized) its words.</summary>
    private static PdfFloat Drawing(List<PdfVector> paths, List<PdfVector> white, PdfPageData page, bool takeText)
    {
        double x0 = paths.Min(v => v.X0), y0 = paths.Min(v => v.Y0), x1 = paths.Max(v => v.X1), y1 = paths.Max(v => v.Y1);
        var inside = white.Where(w => w.X0 >= x0 - 1 && w.X1 <= x1 + 1 && w.Y0 >= y0 - 1 && w.Y1 <= y1 + 1);
        var f = new PdfFloat
        {
            Page = page.Index, Drawing = paths.Concat(inside).OrderBy(v => v.Order).ToList(),
            X0 = x0, Y0 = y0, X1 = x1, Y1 = y1, Order = paths.Min(v => v.Order),
        };
        bool large = (x1 - x0) * (y1 - y0) >= page.W * page.H * 0.5;
        f.Behind = large;
        if (!takeText || large) return f;

        // words inside the drawing (labels, legends, axis values) are drawn into the picture and leave the text flow
        foreach (var e in page.Elements.Where(e => e.Lines != null))
        {
            foreach (var line in e.Lines)
            {
                var taken = line.Words.Where(w => w.CenterX >= x0 - 1 && w.CenterX <= x1 + 1 && w.CenterY >= y0 - 1 && w.CenterY <= y1 + 1).ToList();
                foreach (var w in taken)
                {
                    var main = w.Parts.OrderByDescending(p => p.Text.Length).First();
                    f.Texts.Add(new PdfDrawingText(w.Text, w.X0, w.X1, w.Baseline, main.Font, main.Bold, main.Italic, main.SizePt, main.Rgb));
                    line.Words.Remove(w);
                }
            }
            e.Lines.RemoveAll(l => l.Words.Count == 0);
            foreach (var l in e.Lines) l.Measure();
        }
        page.Elements.RemoveAll(e => e.Lines != null && e.Lines.Count == 0);
        foreach (var e in page.Elements) e.Measure();
        // the picture covers its words too
        if (f.Texts.Count > 0)
        {
            f.X0 = Math.Min(f.X0, f.Texts.Min(t => t.X));
            f.X1 = Math.Max(f.X1, f.Texts.Max(t => t.XEnd));
            f.Y0 = Math.Min(f.Y0, f.Texts.Min(t => t.Baseline - t.SizePt));
            f.Y1 = Math.Max(f.Y1, f.Texts.Max(t => t.Baseline + t.SizePt * 0.3));
        }
        return f;
    }
}
