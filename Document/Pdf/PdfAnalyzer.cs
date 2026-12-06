using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Exceptions;

namespace OpenPage.Document.Pdf;

/*
 * PDF → PdfDocModel (PDF import, "PDF Reflow" like Word). Worker thread, no WPF. Per page, PdfPageAnalyzer gives the
 * content in reading order; this class works across pages:
 *  - running headers / footers (the same text, digits ignored, near the top or bottom of most pages) and bare page
 *    numbers are left out;
 *  - page size = the most common one; margins from the content boxes of all pages (10th / 90th percentiles), clamped;
 *  - body font and size = the most used ones;
 *  - lines → paragraphs: a paragraph ends at a bigger baseline gap than its line pitch, a size / weight / font change,
 *    a list marker, an indented first line, or a line that ended although the next line's first word would have fit;
 *    lines that continue into the next column or page (no sentence end, same style, full last line) stay together;
 *  - de-hyphenation of "exam-" + "ple" (lower-case letters on both sides, not after well-/self-/... prefixes);
 *  - alignment (left / centre / right / justified) from the line edges against the column; left and first-line indents;
 *    space before from the gap to the previous paragraph; line spacing when clearly more than single;
 *  - list items (bullets • ◦ ▪ - * and 1. a) i. (a) markers): bullets always, other markers when there are two in a row
 *    or the item has a hanging indent; levels from the marker positions;
 *  - headings: short standalone paragraphs clearly larger than the body text (sizes ranked → Heading 1-3), or bold at
 *    body size (the next level);
 *  - a page break before each page's content unless its first paragraph continues the previous page's last one.
 */
internal static class PdfAnalyzer
{
    private static readonly Regex PageNumber = new(@"^\W*((page|seite|página|pagina)\s*)?\d{1,4}(\s*(of|/|de|von)\s*\d{1,4})?\W*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex NumberMarker = new(@"^\(?(\d{1,3}|[a-zA-Z]|[ivxlcdm]{1,6}|[IVXLCDM]{1,6})[.)]$", RegexOptions.Compiled);
    private static readonly Regex Roman = new(@"^(?=[ivxlcdm]+$)m{0,3}(cm|cd|d?c{0,3})(xc|xl|l?x{0,3})(ix|iv|v?i{0,3})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private const string BulletChars = "•◦▪▫■□●○‣⁃∙·–-*➢►▶✓✔❖◆◇→";
    private const string StrongBullets = "•◦▪▫■□●○‣⁃∙➢►▶✓✔❖◆◇";
    private static readonly HashSet<string> KeepHyphen = new(StringComparer.OrdinalIgnoreCase) { "self", "well", "all", "half", "cross", "ex", "non", "co" };

    /// <summary>Throws PdfPermissionException when the PDF is encrypted, its permission flags deny copying its content and
    /// neither password nor ownerPassword is its owner password: converting it would bypass that restriction.</summary>
    internal static void EnsureMayExtract(byte[] bytes, string password, string ownerPassword)
    {
        if (!PdfEdit.PdfEditWriter.IsEncrypted(bytes, password)) return;
        // a file that needs its open password asks for that first (the permissions can't be read without it)
        try
        {
            var options = new ParsingOptions { UseLenientParsing = true, SkipMissingFonts = true };
            if (!string.IsNullOrEmpty(password)) options.Password = password;
            using var probe = PdfDocument.Open(bytes, options);
        }
        catch (PdfDocumentEncryptedException) { throw new PdfPasswordException(!string.IsNullOrEmpty(password)); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (ex.Message.Contains("password", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("encrypt", StringComparison.OrdinalIgnoreCase))
                throw new PdfPasswordException(!string.IsNullOrEmpty(password));
        }
        if (PdfEdit.PdfEditWriter.GetPermissions(bytes, password).Extract) return;
        if (PdfEdit.PdfEditWriter.VerifyOwnerPassword(bytes, ownerPassword) || PdfEdit.PdfEditWriter.VerifyOwnerPassword(bytes, password)) return;
        throw new PdfPermissionException();
    }

    /// <summary>Reads and analyses a PDF. Throws PdfPasswordException (encrypted), PdfPermissionException (copying the content
    /// isn't allowed without the owner password: ownerPassword) or InvalidDataException (not readable).</summary>
    public static PdfDocModel Analyze(byte[] bytes, string password, Action<int, int> progress = null, string ownerPassword = null)
    {
        var model = new PdfDocModel();
        PdfDocument doc;
        try
        {
            var options = new ParsingOptions { UseLenientParsing = true, SkipMissingFonts = true };
            if (!string.IsNullOrEmpty(password)) options.Password = password;
            doc = PdfDocument.Open(bytes, options);
        }
        catch (PdfDocumentEncryptedException) { throw new PdfPasswordException(!string.IsNullOrEmpty(password)); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (ex.Message.Contains("password", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("encrypt", StringComparison.OrdinalIgnoreCase))
                throw new PdfPasswordException(!string.IsNullOrEmpty(password));
            throw new InvalidDataException("The file isn't a PDF, or it is damaged and can't be read.", ex);
        }
        var pages = new List<PdfPageData>();
        using (doc)
        {
            bool encrypted;
            try { encrypted = doc.IsEncrypted; } catch (Exception) { encrypted = true; }
            if (encrypted) EnsureMayExtract(bytes, password, ownerPassword); // the content is copied out: the copy permission is needed
            try { model.Pages = doc.NumberOfPages; }
            catch (Exception ex) { throw new InvalidDataException("The file isn't a PDF, or it is damaged and can't be read.", ex); }
            try { model.Title = doc.Information?.Title; } catch (Exception) { }
            for (int i = 1; i <= model.Pages; i++)
            {
                progress?.Invoke(i, model.Pages);
                try { pages.Add(PdfPageAnalyzer.Analyze(doc.GetPage(i), i - 1, model)); }
                catch (PdfDocumentEncryptedException) { throw new PdfPasswordException(!string.IsNullOrEmpty(password)); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    model.FailedPages++;
                    pages.Add(new PdfPageData { Index = i - 1, Failed = true, W = 612, H = 792 });
                }
            }
        }
        if (model.Pages == 0) throw new InvalidDataException("The PDF has no pages.");
        if (model.FailedPages == model.Pages) throw new InvalidDataException("None of the pages of this PDF could be read. It may be damaged.");
        Compose(model, pages);
        return model;
    }

    #region Document level

    private static void Compose(PdfDocModel model, List<PdfPageData> pages)
    {
        var good = pages.Where(p => !p.Failed).ToList();
        var size = good.GroupBy(p => (Math.Round(p.W), Math.Round(p.H))).OrderByDescending(g => g.Count()).First().First();
        model.PageWidthPt = size.W;
        model.PageHeightPt = size.H;
        model.ScannedPages = good.Count(p => p.Scanned);

        RemoveRunningText(model, good);
        Margins(model, good);

        var parts = good.SelectMany(p => p.Elements).SelectMany(AllLines).SelectMany(l => l.Words).SelectMany(w => w.Parts).ToList();
        if (parts.Count > 0)
        {
            model.BodySizePt = parts.GroupBy(p => p.SizePt).OrderByDescending(g => g.Sum(p => p.Text.Length)).First().Key;
            model.BodyFont = parts.GroupBy(p => p.Font).OrderByDescending(g => g.Sum(p => p.Text.Length)).First().Key;
        }

        foreach (var page in good)
        {
            ComposePage(model, page);
            model.Floats.AddRange(page.Floats);
        }
        ConfirmLists(model.Items);
        DetectHeadings(model);
        model.Images = model.Items.OfType<PdfImage>().Count() + model.Items.OfType<PdfParagraph>().Sum(p => p.Floats.Count);
    }

    private static IEnumerable<PdfLine> AllLines(PdfElement e) =>
        e.Lines ?? e.Table?.Cells.SelectMany(c => c.Lines) ?? Enumerable.Empty<PdfLine>();

    /// <summary>Running headers/footers repeated on most pages (digits ignored), and bare page numbers, near the page edges.</summary>
    private static void RemoveRunningText(PdfDocModel model, List<PdfPageData> pages)
    {
        static string Key(PdfLine l) => Regex.Replace(Regex.Replace(l.Text.ToLowerInvariant(), @"\d+", "#"), @"\s+", " ").Trim();
        var candidates = new List<(PdfPageData Page, PdfElement El, PdfLine Line, string Key)>();
        foreach (var p in pages)
            foreach (var e in p.Elements.Where(e => e.Lines != null))
                foreach (var l in e.Lines.Where(l => l.Y1 < p.H * 0.09 || l.Y0 > p.H * 0.91))
                    candidates.Add((p, e, l, Key(l)));
        int textPages = pages.Count(p => p.HasText);
        var repeated = candidates.GroupBy(c => c.Key).Where(g => g.Select(c => c.Page).Distinct().Count() is var n && textPages >= 3 && n >= Math.Max(3, (textPages + 1) / 2))
                                 .Select(g => g.Key).ToHashSet();
        var headerTops = new List<double>();
        var footerBottoms = new List<double>();
        foreach (var c in candidates)
        {
            if (!repeated.Contains(c.Key) && !(textPages >= 2 && PageNumber.IsMatch(c.Line.Text))) continue;
            c.El.Lines.Remove(c.Line);
            if (c.Line.Y1 < c.Page.H / 2) headerTops.Add(c.Line.Y0); else footerBottoms.Add(c.Page.H - c.Line.Y1);
        }
        // where the running headers / footers were: the section's header / footer distance
        if (headerTops.Count > 0) model.HeaderDistancePt = Math.Clamp(Math.Round(headerTops.OrderBy(x => x).ElementAt(headerTops.Count / 2)), 12, 108);
        if (footerBottoms.Count > 0) model.FooterDistancePt = Math.Clamp(Math.Round(footerBottoms.OrderBy(x => x).ElementAt(footerBottoms.Count / 2)), 12, 108);
        foreach (var p in pages)
        {
            p.Elements.RemoveAll(e => e.Lines != null && e.Lines.Count == 0);
            foreach (var e in p.Elements) e.Measure();
        }
    }

    /// <summary>Clusters of values within tol of their neighbour: (centre, count), left to right.</summary>
    private static List<(double Center, int Weight)> Clusters(IEnumerable<double> values, double tol)
    {
        var result = new List<(double, int)>();
        var cur = new List<double>();
        foreach (var v in values.OrderBy(v => v))
        {
            if (cur.Count > 0 && v - cur[^1] > tol) { result.Add((cur.Average(), cur.Count)); cur.Clear(); }
            cur.Add(v);
        }
        if (cur.Count > 0) result.Add((cur.Average(), cur.Count));
        return result;
    }

    private static double Percentile(IEnumerable<double> v, double q)
    {
        var s = v.OrderBy(x => x).ToList();
        return s.Count == 0 ? double.NaN : s[Math.Clamp((int)Math.Round((s.Count - 1) * q), 0, s.Count - 1)];
    }

    /// <summary>Common page margins (1", 0.75", 1.25", 0.5", 1.5", 2 / 2.5 / 3 / 1.5 cm): a value within 3 pt snaps to one.</summary>
    private static readonly double[] CommonMargins = { 72, 54, 90, 36, 108, 56.69, 70.87, 85.04, 42.52 };

    private static double Snap(double m)
    {
        var near = CommonMargins.OrderBy(c => Math.Abs(c - m)).First();
        return Math.Abs(near - m) <= 3 ? near : Math.Round(m * 2) / 2;
    }

    /// <summary>
    /// Page margins from the body text of all pages:
    ///  - left: the leftmost strong cluster of line starts (centred lines ignored; indents, list markers and stray
    ///    outliers have too few lines to count);
    ///  - right: the rightmost strong cluster of the ends of full lines (lines that aren't the last of their block, and
    ///    tables), among the longest ones; ragged-right text has no such cluster, so its right margin is unreliable;
    ///  - nearly equal reliable margins, or an unreliable side close to a reliable one (within 10 % of the page width),
    ///    become equal; then common values snap (72 pt = 1" ...);
    ///  - top / bottom: the first and last body lines (running headers / footers are already gone).
    /// Multi-column pages work the same way: their outer columns give the outer edges.
    /// </summary>
    private static void Margins(PdfDocModel model, List<PdfPageData> pages)
    {
        double W = model.PageWidthPt, H = model.PageHeightPt;
        var text = pages.Where(p => !p.Scanned).ToList();
        var lines = text.SelectMany(p => p.Elements.Where(e => e.Lines != null).SelectMany(e => e.Lines.Select((l, i) => (Line: l, Last: i == e.Lines.Count - 1, Count: e.Lines.Count)))).ToList();
        bool CenteredOnPage(PdfLine l) => Math.Abs((l.X0 + l.X1) / 2 - W / 2) < 3 && l.X0 > W * 0.15;
        if (lines.Count > 0)
        {
            var starts = lines.Where(t => !CenteredOnPage(t.Line)).Select(t => t.Line.X0).ToList();
            if (starts.Count == 0) starts = lines.Select(t => t.Line.X0).ToList();
            var lc = Clusters(starts, 2);
            int lmax = lc.Max(c => c.Weight);
            var leftCluster = lc.First(c => c.Weight >= Math.Max(Math.Min(2, lmax), lmax * 0.15));
            bool leftReliable = leftCluster.Weight >= 3;

            var ends = lines.Where(t => !t.Last && t.Count >= 2 && !CenteredOnPage(t.Line)).Select(t => t.Line.X1)
                            .Concat(text.SelectMany(p => p.Elements.Where(e => e.Table != null).Select(e => e.X1))).ToList();
            var allEnds = lines.Select(t => t.Line.X1).ToList();
            double rightEdge;
            bool rightReliable = false;
            if (ends.Count > 0)
            {
                var rc = Clusters(ends, 1.5);
                int rmax = rc.Max(c => c.Weight);
                double p90 = Percentile(ends, 0.9);
                var strong = rc.Where(c => c.Weight >= Math.Max(3, rmax * 0.15) && c.Center >= p90 - 2).ToList();
                if (strong.Count > 0) { rightEdge = strong.Max(c => c.Center); rightReliable = true; }
                else rightEdge = Percentile(ends, 0.95);
            }
            else rightEdge = Percentile(allEnds, 0.95);

            double mL = leftCluster.Center, mR = W - rightEdge, tenth = W * 0.10;
            if (leftReliable && rightReliable) { if (Math.Abs(mL - mR) <= 6) mL = mR = (mL + mR) / 2; }
            else if (leftReliable) { if (mR >= mL - 3 && mR - mL <= tenth) mR = mL; }        // ragged right: the measured margin is too big
            else if (rightReliable) { if (mL >= mR - 3 && mL - mR <= tenth) mL = mR; }
            else if (Math.Abs(mL - mR) <= tenth) mL = mR = (mL + mR) / 2;
            model.MarginL = Math.Clamp(Snap(mL), 18, 144);
            model.MarginR = Math.Clamp(Snap(mR), 18, 144);
            if (Math.Abs(mL - mR) < 0.01) model.MarginR = model.MarginL;

            var tops = text.Where(p => p.Elements.Any(e => e.RotatedText == null)).Select(p => p.Elements.Where(e => e.RotatedText == null).Min(e => e.Y0)).ToList();
            var bottoms = text.Where(p => p.Elements.Any(e => e.RotatedText == null)).Select(p => p.Elements.Where(e => e.RotatedText == null).Max(e => e.Y1)).ToList();
            if (tops.Count > 0)
            {
                model.MarginT = Math.Clamp(Snap(Math.Floor(Percentile(tops, 0.1)) - 2), 18, 144);
                model.MarginB = Math.Clamp(Snap(Math.Floor(H - Percentile(bottoms, 0.9)) - 2), 18, 144);
            }
            if (W - model.MarginL - model.MarginR < 144) model.MarginL = model.MarginR = Math.Min(72, W / 4);
            if (H - model.MarginT - model.MarginB < 144) model.MarginT = model.MarginB = Math.Min(72, H / 4);
            model.HeaderDistancePt = Math.Min(model.HeaderDistancePt, Math.Max(12, model.MarginT - 12));
            model.FooterDistancePt = Math.Min(model.FooterDistancePt, Math.Max(12, model.MarginB - 12));
            return;
        }
        // no text (scanned pages, pictures only): the content boxes
        var boxes = pages.Where(p => !p.Scanned && p.Elements.Count > 0)
                         .Select(p => (p, X0: p.Elements.Where(e => e.RotatedText == null).Select(e => e.X0).DefaultIfEmpty(72).Min(),
                                          X1: p.Elements.Where(e => e.RotatedText == null).Select(e => e.X1).DefaultIfEmpty(p.W - 72).Max(),
                                          Y0: p.Elements.Where(e => e.RotatedText == null).Select(e => e.Y0).DefaultIfEmpty(72).Min(),
                                          Y1: p.Elements.Where(e => e.RotatedText == null).Select(e => e.Y1).DefaultIfEmpty(p.H - 72).Max())).ToList();
        if (boxes.Count == 0) return;
        static double Pct(IEnumerable<double> v, double q) => Percentile(v, q);
        model.MarginL = Math.Clamp(Math.Floor(Pct(boxes.Select(b => b.X0), 0.1)), 18, 144);
        model.MarginR = Math.Clamp(Math.Floor(W - Pct(boxes.Select(b => b.X1), 0.9)), 18, 144);
        model.MarginT = Math.Clamp(Math.Floor(Pct(boxes.Select(b => b.Y0), 0.1)) - 4, 18, 144);
        model.MarginB = Math.Clamp(Math.Floor(H - Pct(boxes.Select(b => b.Y1), 0.9)) - 4, 18, 144);
        if (W - model.MarginL - model.MarginR < 144) model.MarginL = model.MarginR = Math.Min(72, W / 4);
        if (H - model.MarginT - model.MarginB < 144) model.MarginT = model.MarginB = Math.Min(72, H / 4);
    }

    private static void ComposePage(PdfDocModel model, PdfPageData page)
    {
        double left = model.MarginL, right = page.W - model.MarginR;
        var items = new List<PdfItem>();
        var pending = new List<PdfLine>();
        PdfImage waiting = null;               // a wrapped picture before the text beside it
        var wrapped = new List<PdfImage>();    // wrapped pictures whose text beside them is pending

        void Flush()
        {
            if (pending.Count == 0) return;
            var paras = BuildParagraphs(MergeSplitLines(pending), model.BodySizePt);
            pending.Clear();
            foreach (var img in wrapped)
            {
                var host = paras.FirstOrDefault(p => p.Lines.Any(l => l.Words.Contains(img.AnchorWord))) ?? paras.FirstOrDefault();
                if (host == null) { items.Add(img); continue; }
                host.Floats.Add(img);
                AnchorFloats(host);
            }
            wrapped.Clear();
            items.AddRange(paras);
        }

        foreach (var e in page.Elements)
        {
            if (e.Lines != null)
            {
                foreach (var l in e.Lines)
                {
                    if (double.IsNaN(l.ColL)) l.ColL = Math.Min(left, l.X0);
                    if (double.IsNaN(l.ColR)) l.ColR = Math.Max(right, l.X1);
                    pending.Add(l);
                }
                if (waiting != null && e.Lines.Count > 0)
                {
                    waiting.AnchorWord = e.Lines.OrderBy(l => l.Baseline).First().Words[0];
                    wrapped.Add(waiting);
                    waiting = null;
                }
                continue;
            }
            if (e.Image is { WrapSide: not null } wi)
            {
                // text flows beside it: no flush, the text beside it may carry on the paragraph above it. Aligned to the
                // margins when it touches one (or is centred between them), else at its place on the page
                if (waiting != null) { Flush(); items.Add(waiting); }
                wi.HAlign = Math.Abs(wi.X0 - left) <= 6 ? "left" : Math.Abs(wi.X1 - right) <= 6 ? "right"
                          : Math.Abs((wi.X0 + wi.X1) / 2 - (left + right) / 2) <= 6 ? "center" : null;
                waiting = wi;
                continue;
            }
            Flush();
            if (waiting != null) { items.Add(waiting); waiting = null; }
            if (e.Table != null)
            {
                e.Table.Page = page.Index;
                foreach (var cell in e.Table.Cells)
                {
                    double cl = e.Table.Xs[cell.Col], cr = e.Table.Xs[cell.Col + cell.ColSpan];
                    foreach (var l in cell.Lines) { l.ColL = cl + 2; l.ColR = cr - 2; l.Page = page.Index; }
                    cell.Paragraphs = BuildParagraphs(MergeSplitLines(cell.Lines), model.BodySizePt);
                    foreach (var p in cell.Paragraphs) { Unmark(p); p.SpaceBeforePt = 0; p.LeftIndentPt = Math.Min(p.LeftIndentPt, 18); }
                }
                items.Add(e.Table);
            }
            else if (e.Image != null)
            {
                var img = e.Image;
                double cl = double.IsNaN(e.ColL) ? left : e.ColL, cr = double.IsNaN(e.ColR) ? right : e.ColR;
                double cw = Math.Max(1, cr - cl), center = (img.X0 + img.X1) / 2;
                img.Align = Math.Abs(center - (cl + cr) / 2) < cw * 0.08 ? PdfAlign.Center
                          : img.X1 > cr - cw * 0.05 && img.X0 > cl + cw * 0.3 ? PdfAlign.Right : PdfAlign.Left;
                img.IndentPt = img.Align == PdfAlign.Left ? Math.Clamp(img.X0 - cl, 0, cw / 2) : 0;
                if (img.IndentPt < 6) img.IndentPt = 0;
                items.Add(img);
            }
            else if (e.RotatedText != null)
            {
                var style = new PdfRunStyle(model.BodyFont, false, false, model.BodySizePt, 0, 0, false, false);
                items.Add(new PdfParagraph { Runs = { new PdfRun { Text = e.RotatedText, Style = style } }, SizePt = model.BodySizePt, Font = model.BodyFont, Page = page.Index });
            }
        }
        Flush();
        if (waiting != null) items.Add(waiting);
        foreach (var it in items) it.Page = page.Index;

        // space before: the gap to the previous paragraph on the page. Big empty areas aren't spacing (36 pt at most), except
        // on a page with floating graphics, where the text keeps its place next to them
        double maxGap = page.Floats.Count > 0 ? 600 : 36;
        double? bottom = null; // bottom of the previous item on the page (paragraph, picture or, on pages with graphics, table)
        foreach (var it in items)
        {
            if (it is PdfParagraph p && p.Lines.Count > 0)
            {
                if (bottom is double b)
                {
                    var gap = p.First.Y0 - b - p.SizePt * 0.17;
                    p.SpaceBeforePt = gap > 1 ? Math.Min(maxGap, Math.Round(gap * 2) / 2) : 0;
                }
                bottom = p.Last.Y1;
            }
            else if (it is PdfImage img)
            {
                if (bottom is double b)
                {
                    var gap = img.Y0 - b - 2;
                    img.SpaceBeforePt = gap > 1 ? Math.Min(maxGap, Math.Round(gap * 2) / 2) : 0;
                }
                bottom = img.Y1;
            }
            else bottom = it is PdfTable t && page.Floats.Count > 0 ? t.Y1 + 6 : null; // a table is followed by its 6 pt spacing
        }

        // shapes and drawings need a paragraph of their page to anchor to (an empty one when the page has none)
        bool Anchorable(PdfItem i) => i is PdfParagraph or PdfImage;
        if (page.Floats.Count > 0 && !items.Any(Anchorable)) items.Insert(0, new PdfParagraph { Page = page.Index });

        // the previous page's last paragraph may continue on this page (no page break then)
        var first = items.FirstOrDefault();
        var last = model.Items.LastOrDefault();
        if (first is PdfParagraph fp && last is PdfParagraph lp && fp.Lines.Count > 0 && lp.Lines.Count > 0 && fp.Marker == null && Continues(lp, fp.First))
        {
            lp.Floats.AddRange(fp.Floats);
            AppendLines(lp, fp);
            items.RemoveAt(0);
            if (page.Floats.Count > 0 && !items.Any(Anchorable)) items.Insert(0, new PdfParagraph { Page = page.Index }); // after the continued text
        }
        else if (first is PdfParagraph fl && last is PdfParagraph ll && fl.Marker != null && ll.Marker != null && model.Items.Count > 0)
        {
            fl.SpaceBeforePt = 0; // a list running on: no page break inside it
        }
        else if (first != null && model.Items.Count > 0)
        {
            first.PageBreakBefore = true;
            if (first is PdfParagraph pb) pb.SpaceBeforePt = 0;
        }
        model.Items.AddRange(items);
    }

    /// <summary>Lines split by the block segmentation (same baseline, side by side, next in order) joined again.</summary>
    private static List<PdfLine> MergeSplitLines(List<PdfLine> lines)
    {
        var result = new List<PdfLine>();
        foreach (var l in lines)
        {
            var last = result.LastOrDefault();
            if (last != null && Math.Abs(last.Baseline - l.Baseline) < Math.Max(1.5, last.SizePt * 0.25) && l.X0 >= last.X1 - 1)
            {
                var merged = new PdfLine { Words = last.Words.Concat(l.Words).ToList(), Page = last.Page, ColL = Math.Min(last.ColL, l.ColL), ColR = Math.Max(last.ColR, l.ColR) };
                merged.Measure();
                result[^1] = merged;
            }
            else result.Add(l);
        }
        return result;
    }

    #endregion

    #region Paragraphs

    private static (PdfListKind Kind, int Number, string Marker)? ListMarker(PdfLine line)
    {
        if (line.Words.Count < 2) return null;
        var w0 = line.Words[0];
        var t = w0.Text.Trim();
        if (w0.X1 > line.Words[1].X0 - line.SizePt * 0.12) return null; // the marker is followed by a gap
        if (t.Length == 1 && BulletChars.Contains(t[0])) return (PdfListKind.Bullet, 1, t);
        var m = NumberMarker.Match(t);
        if (!m.Success || t.StartsWith('(') && !t.EndsWith(')')) return null;
        var v = m.Groups[1].Value;
        if (int.TryParse(v, out var n)) return (PdfListKind.Decimal, n, t);
        if (v.Length > 1 && Roman.IsMatch(v)) return (char.IsLower(v[0]) ? PdfListKind.LowerRoman : PdfListKind.UpperRoman, RomanValue(v), t);
        if (v.Length == 1) return (char.IsLower(v[0]) ? PdfListKind.LowerLatin : PdfListKind.UpperLatin, char.ToLowerInvariant(v[0]) - 'a' + 1, t);
        return null;
    }

    private static int RomanValue(string s)
    {
        var map = new Dictionary<char, int> { ['i'] = 1, ['v'] = 5, ['x'] = 10, ['l'] = 50, ['c'] = 100, ['d'] = 500, ['m'] = 1000 };
        int total = 0;
        s = s.ToLowerInvariant();
        for (int i = 0; i < s.Length; i++)
        {
            int v = map[s[i]];
            total += i + 1 < s.Length && map[s[i + 1]] > v ? -v : v;
        }
        return Math.Max(1, total);
    }

    private static bool IsCentered(PdfLine l) =>
        Math.Abs((l.X0 + l.X1) / 2 - (l.ColL + l.ColR) / 2) < Math.Max(3, (l.ColR - l.ColL) * 0.02) && l.X0 - l.ColL > Math.Max(12, (l.ColR - l.ColL) * 0.05);

    private static bool EndsSentence(string text)
    {
        text = text.TrimEnd(' ', '"', '\'', '”', '’', ')', ']', '»');
        return text.Length > 0 && ".!?:;".Contains(text[^1]);
    }

    /// <summary>The line ended early: the next line's first word would have fitted after it.</summary>
    private static bool EndedEarly(PdfLine prev, PdfLine next)
    {
        var first = next.Words[0];
        var room = prev.ColR - prev.X1;
        return room > first.X1 - first.X0 + prev.SizePt * 0.4 + 2;
    }

    private static bool SameStyle(PdfLine a, PdfLine b) =>
        Math.Abs(a.SizePt - b.SizePt) <= 0.6 && a.AllBold == b.AllBold && a.Font == b.Font;

    /// <summary>The next line (in another column or on the next page) carries on the paragraph.</summary>
    private static bool Continues(PdfParagraph para, PdfLine next)
    {
        var last = para.Last;
        if (ListMarker(next) != null || EndsSentence(last.Text) || !SameStyle(last, next) || EndedEarly(last, next)) return false;
        if (para.Align == PdfAlign.Center || para.Align == PdfAlign.Right) return false;
        double indent = next.X0 - next.ColL;
        double expected = para.Marker != null ? para.TextLeft - para.ColL : para.LeftIndentPt;
        return Math.Abs(indent - expected) < Math.Max(4, next.SizePt * 0.8);
    }

    private static List<PdfParagraph> BuildParagraphs(List<PdfLine> lines, double bodySize)
    {
        var result = new List<PdfParagraph>();
        PdfParagraph cur = null;
        foreach (var line in lines)
        {
            if (line.Words.Count == 0) continue;
            if (cur == null || Breaks(cur, line))
            {
                if (cur != null) Finish(cur, result);
                cur = new PdfParagraph { Page = line.Page, ColL = line.ColL, ColR = line.ColR };
                if (ListMarker(line) is { } m)
                {
                    cur.ListKind = m.Kind;
                    cur.ListNumber = m.Number;
                    cur.Marker = m.Marker;
                    cur.MarkerX = line.Words[0].X0;
                    cur.TextLeft = line.Words[1].X0;
                }
            }
            cur.Lines.Add(line);
        }
        if (cur != null) Finish(cur, result);
        return result;
    }

    private static bool Breaks(PdfParagraph cur, PdfLine line)
    {
        var prev = cur.Last;
        if (ListMarker(line) != null) return true;
        bool sameColumn = Math.Abs(prev.ColL - line.ColL) < 5 && Math.Abs(prev.ColR - line.ColR) < 5 && line.Baseline > prev.Baseline;
        if (!sameColumn)
        {
            Measure(cur);
            return !Continues(cur, line);
        }
        if (!SameStyle(prev, line)) return true;
        // vertical gap
        var gap = line.Baseline - prev.Baseline;
        double pitch = cur.Lines.Count >= 2 ? Median(cur.Lines.Zip(cur.Lines.Skip(1)).Select(z => z.Second.Baseline - z.First.Baseline)) : 0;
        if (pitch > 0 ? gap > pitch * 1.25 + 0.5 : gap > line.SizePt * 1.65) return true;
        bool bothCentered = IsCentered(prev) && IsCentered(line);
        // indentation
        double em = line.SizePt;
        if (cur.Marker != null)
        {
            if (Math.Abs(line.X0 - cur.TextLeft) <= em * 0.6) return EndedEarly(prev, line) && EndsSentence(prev.Text);
            if (line.X0 < cur.TextLeft - em * 0.6) return true;
        }
        else if (!bothCentered)
        {
            // against the paragraph's lines in this column (text beside a wrapped picture starts at the picture's edge)
            var col = cur.Lines.Where(l => Math.Abs(l.ColL - line.ColL) < 5 && Math.Abs(l.ColR - line.ColR) < 5).ToList();
            var bodyLines = col.Count > 0 && col[0] == cur.Lines[0] ? col.Skip(1).ToList() : col;
            double body = bodyLines.Count > 0 ? bodyLines.Min(l => l.X0) : prev.X0;
            if (line.X0 > body + em * 0.8) return true;                                  // an indented first line starts a paragraph
            if (bodyLines.Count > 0 && line.X0 < body - em * 0.8) return true;           // back out of an indented block
        }
        if (bothCentered) return EndsSentence(prev.Text) && EndedEarly(prev, line);
        // right-aligned lines (ragged left) go on while they end at the same place
        if (Math.Abs(prev.X1 - line.X1) < 2 && prev.X0 - prev.ColL > (prev.ColR - prev.ColL) * 0.3) return false;
        return EndedEarly(prev, line);
    }

    private static double Median(IEnumerable<double> values)
    {
        var s = values.OrderBy(v => v).ToList();
        return s.Count == 0 ? 0 : s[s.Count / 2];
    }

    /// <summary>Alignment, indents and line spacing from the paragraph's lines (those in its first column).</summary>
    private static void Measure(PdfParagraph p)
    {
        var lines = p.Lines.Where(l => Math.Abs(l.ColL - p.ColL) < 5).ToList();
        if (lines.Count == 0) lines = p.Lines;
        double cl = p.ColL, cr = p.ColR, cw = Math.Max(1, cr - cl);
        double size = lines[0].SizePt;
        p.SizePt = size;
        p.Font = lines[0].Font;
        p.AllBold = lines.All(l => l.AllBold);
        double tol = Math.Max(2.5, size * 0.3);
        var first = lines[0];
        double textStart = p.Marker != null ? p.TextLeft : first.X0;

        if (lines.Count >= 2)
        {
            var body = lines.Take(lines.Count - 1).ToList();
            bool rightAligned = body.All(l => Math.Abs(l.X1 - cr) < tol) || body.Max(l => l.X1) - body.Min(l => l.X1) < 1.5;
            bool leftAligned = lines.Skip(1).Max(l => l.X0) - lines.Skip(1).Min(l => l.X0) < tol;
            bool centered = lines.All(IsCentered) && !leftAligned;
            if (centered) p.Align = PdfAlign.Center;
            else if (leftAligned && rightAligned && body.All(l => l.X1 - l.X0 > cw * 0.6)) p.Align = PdfAlign.Justify;
            else if (!leftAligned && lines.Max(l => l.X1) - lines.Min(l => l.X1) < tol && first.X0 - cl > cw * 0.2) p.Align = PdfAlign.Right;
            else p.Align = PdfAlign.Left;
        }
        else
        {
            if (IsCentered(first) && first.X1 - first.X0 < cw * 0.9) p.Align = PdfAlign.Center;
            else if (cr - first.X1 < tol && first.X0 - cl > cw * 0.3) p.Align = PdfAlign.Right;
            else p.Align = PdfAlign.Left;
        }

        if (p.Align is PdfAlign.Left or PdfAlign.Justify)
        {
            double bodyLeft = p.Marker != null ? p.TextLeft : lines.Count >= 2 ? lines.Skip(1).Min(l => l.X0) : first.X0;
            p.LeftIndentPt = Math.Max(0, bodyLeft - cl);
            p.FirstIndentPt = p.Marker != null ? 0 : textStart - bodyLeft;
            if (p.LeftIndentPt < 2) p.LeftIndentPt = 0;
            if (Math.Abs(p.FirstIndentPt) < 2) p.FirstIndentPt = 0;
            p.LeftIndentPt = Math.Min(p.LeftIndentPt, cw * 0.6);
        }
        if (lines.Count >= 2)
        {
            var pitch = Median(lines.Zip(lines.Skip(1)).Select(z => z.Second.Baseline - z.First.Baseline).Where(d => d > 0));
            if (pitch > size * 1.45 && pitch < size * 4) p.LineSpacingPt = Math.Round(pitch * 2) / 2;
        }
    }

    private static void Finish(PdfParagraph p, List<PdfParagraph> result)
    {
        Measure(p);
        BuildRuns(p);
        if (p.Runs.Count > 0) result.Add(p);
    }

    /// <summary>Appends the next page's / column's first paragraph to a paragraph it continues.</summary>
    private static void AppendLines(PdfParagraph p, PdfParagraph next)
    {
        p.Lines.AddRange(next.Lines);
        BuildRuns(p);
        AnchorFloats(p);
    }

    /// <summary>Wrapped pictures anchor where the text beside them starts (offset in the paragraph's text).</summary>
    private static void AnchorFloats(PdfParagraph p)
    {
        foreach (var img in p.Floats)
            img.AnchorChar = img.AnchorWord != null && p.WordStarts.TryGetValue(img.AnchorWord, out var at) ? at : 0;
    }

    private static void BuildRuns(PdfParagraph p)
    {
        var runs = new List<PdfRun>();
        void Add(string text, PdfRunStyle style)
        {
            if (string.IsNullOrEmpty(text)) return;
            if (runs.Count > 0 && runs[^1].Style == style) runs[^1].Text += text;
            else runs.Add(new PdfRun { Text = text, Style = style });
        }
        // superscript / subscript runs carry the size of the text they belong to (Word's w:sz; shown smaller)
        static PdfRunStyle StyleOf(PdfPart part, PdfWord w) =>
            new(part.Font, part.Bold, part.Italic, part.Script != 0 && part.BaseSizePt > 0 ? part.BaseSizePt : part.SizePt, part.Rgb, part.Script, w.Underline, w.Strike);
        int Length() => runs.Sum(r => r.Text.Length);
        p.WordStarts.Clear();

        PdfWord prevWord = null;
        for (int li = 0; li < p.Lines.Count; li++)
        {
            var line = p.Lines[li];
            for (int wi = 0; wi < line.Words.Count; wi++)
            {
                if (li == 0 && wi == 0 && p.Marker != null) continue; // the marker becomes the list's own
                var w = line.Words[wi];
                if (prevWord != null && runs.Count > 0)
                {
                    var prevStyle = runs[^1].Style;
                    var nextStyle = StyleOf(w.Parts[0], w);
                    var sepStyle = prevStyle with { Script = 0, Underline = prevStyle.Underline && nextStyle.Underline, Strike = prevStyle.Strike && nextStyle.Strike };
                    if (prevStyle.Script != 0 && nextStyle.Script == 0) sepStyle = nextStyle with { Underline = sepStyle.Underline, Strike = sepStyle.Strike };
                    if (wi == 0)
                    {
                        // line end: de-hyphenate "exam-" + "ple", keep "well-" + "known", otherwise a space
                        var last = runs[^1];
                        var core = prevWord.Text.TrimEnd('-', '‐', '­');
                        bool hyphen = prevWord.Text.Length > core.Length;
                        if (prevWord.Text.EndsWith('­'))
                            last.Text = last.Text.TrimEnd('­');
                        else if (hyphen && core.Length >= 2 && core.All(char.IsLetter) && char.IsLower(core[^1]) && char.IsLower(w.Text[0])
                                 && !KeepHyphen.Contains(core))
                            last.Text = last.Text[..^1];
                        else if (!(hyphen && core.Length >= 1 && char.IsLetterOrDigit(core[^1])))
                            Add(" ", sepStyle);
                        if (last.Text.Length == 0) runs.Remove(last);
                    }
                    else
                    {
                        var gap = w.X0 - prevWord.X1;
                        if (gap > line.SizePt * 0.12) Add(gap > Math.Max(line.SizePt * 2.5, 18) ? "\t" : " ", sepStyle); // touching words stay one (e.g. mc²)
                    }
                }
                p.WordStarts[w] = Length();
                foreach (var part in w.Parts) Add(part.Text, StyleOf(part, w));
                prevWord = w;
            }
        }
        p.Runs = runs;
    }

    #endregion

    #region Lists and headings

    /// <summary>Keeps list markers that are clearly lists; levels from the marker positions; others go back into the text.</summary>
    private static void ConfirmLists(List<PdfItem> items)
    {
        var paras = items.OfType<PdfParagraph>().ToList();
        for (int i = 0; i < paras.Count; i++)
        {
            var p = paras[i];
            if (p.Marker == null) continue;
            bool strong = p.ListKind == PdfListKind.Bullet && StrongBullets.Contains(p.Marker[0]);
            bool hanging = p.Lines.Count >= 2 && Math.Abs(p.Lines[1].X0 - p.TextLeft) < p.SizePt * 0.6;
            bool neighbour = Neighbour(items, p, -1) is PdfParagraph a && SameKind(a, p) || Neighbour(items, p, 1) is PdfParagraph b && SameKind(b, p);
            if (strong || hanging || neighbour) continue;
            Unmark(p); // not a list: the marker is text again
        }
        // single letters that are roman numerals in a roman list (i. ii. iii. / v. after iv.)
        PdfParagraph prev = null;
        foreach (var it in items)
        {
            if (it is not PdfParagraph p || p.Marker == null) { prev = null; continue; }
            if (p.ListKind is PdfListKind.LowerLatin or PdfListKind.UpperLatin && Roman.IsMatch(p.Marker.Trim('(', ')', '.'))
                && (p.Marker.Trim('(', ')', '.').ToLowerInvariant() == "i" && (prev == null || prev.ListKind is not (PdfListKind.LowerLatin or PdfListKind.UpperLatin) || Math.Abs(prev.MarkerX - p.MarkerX) > 3)
                    || prev != null && prev.ListKind is PdfListKind.LowerRoman or PdfListKind.UpperRoman && Math.Abs(prev.MarkerX - p.MarkerX) <= 3))
            {
                var v = p.Marker.Trim('(', ')', '.');
                p.ListKind = char.IsLower(v[0]) ? PdfListKind.LowerRoman : PdfListKind.UpperRoman;
                p.ListNumber = RomanValue(v);
            }
            prev = p;
        }
        // levels: distinct marker positions within a run of consecutive items
        var run = new List<PdfParagraph>();
        void Levels()
        {
            var xs = new List<double>();
            foreach (var x in run.Select(r => r.MarkerX).OrderBy(x => x))
                if (xs.Count == 0 || x - xs[^1] > 6) xs.Add(x);
            foreach (var r in run) r.ListLevel = Math.Min(2, xs.Count(x => r.MarkerX - x > 6));
            run.Clear();
        }
        foreach (var it in items)
        {
            if (it is PdfParagraph p && p.Marker != null) run.Add(p);
            else if (run.Count > 0) Levels();
        }
        if (run.Count > 0) Levels();
    }

    /// <summary>A list marker that isn't a list after all goes back into the text.</summary>
    private static void Unmark(PdfParagraph p)
    {
        if (p.Marker == null) return;
        var style = p.Runs.FirstOrDefault()?.Style ?? new PdfRunStyle(p.Font, false, false, p.SizePt, 0, 0, false, false);
        p.Runs.Insert(0, new PdfRun { Text = p.Marker + " ", Style = style with { Script = 0, Underline = false, Strike = false } });
        foreach (var img in p.Floats) img.AnchorChar += p.Marker.Length + 1; // the text moved on
        p.LeftIndentPt = Math.Max(0, p.MarkerX - p.ColL);
        if (p.LeftIndentPt < 2) p.LeftIndentPt = 0;
        p.Marker = null;
        p.ListKind = PdfListKind.None;
    }

    private static PdfItem Neighbour(List<PdfItem> items, PdfItem p, int dir)
    {
        int i = items.IndexOf(p) + dir;
        return i >= 0 && i < items.Count ? items[i] : null;
    }

    private static bool SameKind(PdfParagraph a, PdfParagraph b) =>
        a.Marker != null && (a.ListKind == b.ListKind || IsLetterOrRoman(a.ListKind) && IsLetterOrRoman(b.ListKind)) && Math.Abs(a.MarkerX - b.MarkerX) < 4;

    private static bool IsLetterOrRoman(PdfListKind k) => k is PdfListKind.LowerLatin or PdfListKind.UpperLatin or PdfListKind.LowerRoman or PdfListKind.UpperRoman;

    private static void DetectHeadings(PdfDocModel model)
    {
        double body = model.BodySizePt;
        bool Short(PdfParagraph p)
        {
            var text = p.Text.Trim();
            return p.Lines.Count is >= 1 and <= 2 && text.Length is > 0 and <= 150 && text.Any(char.IsLetter)
                   && !text.EndsWith('.') && !text.EndsWith(',') && p.Marker == null;
        }
        var paras = model.Items.OfType<PdfParagraph>().Where(p => p.Lines.Count > 0).ToList();
        var bySize = paras.Where(p => Short(p) && p.SizePt >= body + 1.5 && p.SizePt >= body * 1.12).ToList();
        var sizes = bySize.Select(p => Math.Round(p.SizePt)).Distinct().OrderByDescending(s => s).ToList();
        foreach (var p in bySize) p.HeadingLevel = Math.Min(3, sizes.IndexOf(Math.Round(p.SizePt)) + 1);
        int boldLevel = Math.Min(3, sizes.Count + 1);
        foreach (var p in paras.Where(p => p.HeadingLevel == 0 && Short(p) && p.AllBold && p.Lines.Count == 1 && p.SizePt >= body - 0.5 && p.Text.Trim().Length <= 80))
        {
            // a bold line followed by body text (not another bold line, as in a bold list or a bold paragraph)
            if (Neighbour(model.Items, p, 1) is PdfParagraph next && (next.AllBold && next.HeadingLevel == 0)) continue;
            p.HeadingLevel = boldLevel;
        }
    }

    #endregion
}

/// <summary>Converting (copying the content out of) a PDF whose permission flags deny copying needs its owner password.</summary>
public sealed class PdfPermissionException : Exception
{
    public PdfPermissionException(string message = null)
        : base(message ?? "This PDF's permissions don't allow copying its content, so it can't be converted without its owner password.") { }
}
