using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;
using PdfSharpReader = PdfSharp.Pdf.IO.PdfReader;

namespace OpenPage.Document.PdfEdit;

/*
 * Watermark Remover for PDFs (PDF › Remove Watermark in Edit as PDF, MainWindow.Watermark.cs; the "leave out watermarks"
 * option of the PDF conversion, Document/PdfReader.cs). Works on the file's own structures (ISO 32000-1), no rendering:
 *  Detect - every page's content stream is interpreted (PdfContentLexer.cs; glyphs, widths and their user-space positions
 *    from PdfTextScanner.cs, Unicode from PdfPig's letters when the counts pair up) and these items are collected:
 *    - marked content tagged as a watermark: /Artifact BDC with /Subtype /Watermark (14.8.2.2, Acrobat and most generators
 *      also add /Type /Pagination), or any BDC whose properties say /Subtype /Watermark;
 *    - optional content (layers, 8.11) whose group is named like "Watermark" or has /Watermark in its /Usage: BDC /OC
 *      sections, XObjects and annotations with /OC;
 *    - annotations of /Subtype /Watermark (12.5.6.22) and, offered separately and unchecked, /Stamp and /FreeText (text
 *      boxes) with the same text on 2 or more pages;
 *    - XObjects (pictures and forms) drawn with Do: grouped by their stream's hash and position, so a picture drawn at the
 *      same place on most pages is one candidate; scored by transparency (ExtGState /ca /CA < 1, also inside a form),
 *      size, rotation, centring, repetition, and the text a form draws (its angle, colour, watermark words);
 *    - vector drawings: consecutive paths painted with the same opacity, colour and angle, grouped like XObjects by the hash
 *      of their operators and their position; only see-through or diagonal ones are checked by default;
 *    - text: runs of text-showing operators of one BT..ET with the same angle, size, colour, opacity and render mode,
 *      grouped across pages by their text (digits ignored), angle and size - or, when the run looks like a watermark
 *      (diagonal, see-through, outlined, light and large), by that look and its place, so a stamp whose text changes per
 *      page is still one group; scored by diagonal angle, size, light colour, transparency, outline rendering
 *      (Tr 1/2/5/6), centring, repetition and words like CONFIDENTIAL / DRAFT / SAMPLE; upright dark opaque text with other
 *      lines right above / below it (a heading or body line in the flow of the page) loses points;
 *    - headers and footers (kind HeaderFooter, listed in their own section and never checked by default): what is drawn
 *      inside /Artifact sections with /Type /Pagination or /Subtype /Header or /Footer (14.8.2.2), and untagged upright
 *      text fully inside the top or bottom 12% of the page whose height, font, size and colour recur on at least half of
 *      the pages (2 or more) whatever it says - one candidate for the header and one for the footer of the whole
 *      document. Watermark-like or big items in a header section stay what they are (a watermark placed in the header).
 *    Items inside a watermark section aren't listed again. A group becomes a candidate when it scores enough and - in a
 *    document of several pages - is on at least 60% of the pages or looks like a watermark (otherwise it counts as
 *    Hidden; at most MaxOther less certain candidates are listed). It is Recommended (listed first, "likely watermark" in
 *    its signals) only when it also has a feature that ordinary content rarely has (diagonal, transparent, outlined, light
 *    and large, or a creator's watermark tag); nothing is ticked until the user ticks it. A picture or drawing (also a
 *    form XObject) on 2 or more pages, or one that can't be seen, is listed even when it scores low ("less likely").
 *    Then the text lines no candidate covers are listed too (WatermarkScan.ListLineGroups), so the dialog's hover box
 *    finds nothing that isn't already a row: hidden lines (even on one page; many of one kind as one row), short codes
 *    that change per page at the same spot (one row: "Similar text at the same spot on N pages"), lines repeated on 2 or
 *    more pages and watermark-like single lines, "less likely" unless hidden. Only visible one-page text is left out.
 *    Hidden from view (WatermarkHidden, any item and any search result): invisible render modes (Tr 3 / 7), an opacity
 *    of about 0, text under 1.5 pt, or drawn outside the visible page (the crop box), and "same colour as what is behind
 *    it": filled text in the colour of the plain upright rectangle (or the white page) drawn right behind it; where that
 *    can't be told (a picture, a shading, another shape: BehindUnknown) the dialog samples the rendered page under the
 *    text in the background (WatermarkDialog, contrast under 1.2).
 *  Search - finds lines of text (BuildLines, also invisible text) and gives the items that draw them: the listed candidate
 *    (the same object the dialog's categories show) or, for lines no listed item draws, a group of them made once with the
 *    categories' text grouping rules (LineKey) and the same signals; each with its place (Header / Footer / Body /
 *    Graphic, per page: inside a header / footer or graphic item, else the top / bottom band).
 *  Outlines - each hit's Outline is the tight area of its ink (per glyph: cap height / x-height / descent from the
 *    font's FontDescriptor, by character), shown in the dialog's preview through the box Windows renders (ToView: the
 *    crop box, turned by /Rotate).
 *  Remove - each page's content is written again with the chosen items neutralised, everything else copied byte for byte:
 *    a text-showing operator becomes a TJ of only the kerning that moves the pen as far as its glyphs did (so text after it
 *    in the same text object stays in place; PdfEditWriter.Replacement); a Do or an inline image is dropped; inside a
 *    watermark section, path-painting operators become "n" (the path ends unpainted) and shadings / XObjects / text are
 *    dropped, while q/Q, BT/ET, cm, colours, fonts and the marked-content operators stay, so the graphics state of the
 *    rest of the page is exactly as before. Watermark annotations are taken out of /Annots; a watermark layer removed
 *    from all pages is also switched off in the document's default configuration (/OCProperties /D /OFF).
 *    The result goes through PdfEditWriter's save path (OpenForChanges / Save: the password is kept).
 */
public enum WatermarkKind
{
    /// <summary>Marked content the creator tagged as a watermark (/Artifact /Watermark).</summary>
    Tagged,
    /// <summary>An optional content group (layer) for watermarks.</summary>
    Layer,
    /// <summary>/Watermark annotations.</summary>
    Annotation,
    /// <summary>/Stamp annotations (offered separately, unchecked).</summary>
    Stamp,
    /// <summary>A picture or form XObject repeated on the pages.</summary>
    Picture,
    /// <summary>Vector paths (lines, shapes, text drawn as outlines) repeated on the pages.</summary>
    Drawing,
    /// <summary>Text that looks like a watermark.</summary>
    Text,
    /// <summary>A running page header or footer (tagged /Artifact /Pagination, or recurring text at the top / bottom of the
    /// pages); offered in its own section, unchecked.</summary>
    HeaderFooter,
    /// <summary>/FreeText (text box) annotations with the same text on several pages (offered unchecked).</summary>
    TextBox,
}

/// <summary>One occurrence of a watermark on a page.</summary>
public sealed class WatermarkHit
{
    public int Page;
    /// <summary>Content operator ranges (inclusive) to neutralise: a watermark-marked section from its BDC to its EMC.</summary>
    public List<(int First, int Last)> Ranges = new();
    /// <summary>Single operators to remove: text-showing operators (kept as pen moves) or a Do.</summary>
    public List<int> Ops = new();
    /// <summary>Index in the page's /Annots (-1 for content).</summary>
    public int Annot = -1;
    /// <summary>Area on the page in PDF user space (y up).</summary>
    public Rect Bounds = Rect.Empty;
    /// <summary>The tight area of its ink (text: per glyph and character, from the font's metrics); Empty = Bounds.</summary>
    public Rect Outline = Rect.Empty;
    /// <summary>Text-showing operators of which only some glyphs are removed: operator index → the glyphs (PdfTextScanner
    /// GlyphRef.Index) to remove; an operator in Ops but not here is removed whole. Null: every operator whole.</summary>
    public Dictionary<int, HashSet<int>> Glyphs;

    /// <summary>The area to outline in a preview.</summary>
    public Rect Shown => Outline.IsEmpty ? Bounds : Outline;

    /// <summary>What it removes (page, annotation, operator ranges and operators, glyphs): two equal keys remove the same thing.</summary>
    public string Key => Page + "|" + Annot + "|" + string.Join(",", Ranges.Select(r => r.First + "-" + r.Last)) + "|" + string.Join(",", Ops.OrderBy(o => o))
                         + (Glyphs == null ? "" : "|" + string.Join(";", Glyphs.OrderBy(g => g.Key).Select(g => g.Key + ":" + string.Join(",", g.Value.OrderBy(i => i)))));
}

/// <summary>Why an item can't be seen on the page (any combination).</summary>
[Flags]
public enum WatermarkHidden
{
    None = 0,
    /// <summary>Text render mode 3 (neither filled nor stroked: an OCR text layer).</summary>
    RenderMode = 1,
    /// <summary>Text render mode 7 (only adds to the clipping path).</summary>
    ClipOnly = 2,
    /// <summary>An opacity of (about) 0.</summary>
    Transparent = 4,
    /// <summary>Text under 1.5 pt.</summary>
    Tiny = 8,
    /// <summary>Drawn outside the visible page (the crop box).</summary>
    OffPage = 16,
    /// <summary>The same colour as what is behind it: the plain rectangle or the white page right behind it in the content (Detect),
    /// or no contrast in the rendered page under it (the dialog samples what it can't tell from the content).</summary>
    Background = 32,
}

/// <summary>One line of text on a page (Search): text runs on the same baseline and angle within normal glyph / word
/// spacing, also when they are split over several show-text operators or BT..ET blocks.</summary>
public sealed class WatermarkTextLine
{
    public int Page;
    public string Text;
    public List<int> Ops = new();
    /// <summary>Operator → the line's glyphs in it (an operator may also draw other text further along).</summary>
    public Dictionary<int, HashSet<int>> Glyphs = new();
    public Rect Bounds = Rect.Empty;
    /// <summary>The tight area of its ink (WatermarkHit.Outline).</summary>
    public Rect Outline = Rect.Empty;
    /// <summary>What is behind it couldn't be told from the content (a picture, a shading or a shape that isn't a plain
    /// rectangle): the dialog samples the rendered page there for "same colour as what is behind it".</summary>
    public bool BehindUnknown;
    /// <summary>Its look: the first glyph's angle and size, the fill opacity, luminance and render mode it is drawn with.</summary>
    public double Angle, Size, Alpha = 1, Luminance;
    public bool LumKnown, Centered;
    public int Tr;
    public WatermarkHidden Hidden;
    /// <summary>Its ink as a turned rectangle along its baseline (user space; the glyph boxes through their text matrix and
    /// CTM): what the dialog's preview hit-tests and outlines when the pointer is over it. Null when it has no ink.</summary>
    public WatermarkQuad Quad;
}

/// <summary>A rectangle turned to a line's baseline (user space): Origin, then Length along U and Height along N (unit
/// vectors). A diagonal line's quad is its band of text, not the much larger upright box around it.</summary>
public sealed class WatermarkQuad
{
    public Point Origin;
    public Vector U, N;
    public double Length, Height;
    public double Area => Length * Height;

    /// <summary>The four corners in order around the quad.</summary>
    public Point[] Corners => new[] { Origin, Origin + U * Length, Origin + U * Length + N * Height, Origin + N * Height };

    /// <summary>Whether p is inside, widened by tolerance on every side (so tiny text can still be pointed at).</summary>
    public bool Contains(Point p, double tolerance = 0)
    {
        var d = p - Origin;
        double s = d.X * U.X + d.Y * U.Y, t = d.X * N.X + d.Y * N.Y;
        return s >= -tolerance && s <= Length + tolerance && t >= -tolerance && t <= Height + tolerance;
    }

    /// <summary>The smallest such rectangle along the direction of angle (degrees) that holds every point; null without points.</summary>
    public static WatermarkQuad Around(IEnumerable<Point> points, double angle)
    {
        double rad = angle * Math.PI / 180;
        var u = new Vector(Math.Cos(rad), Math.Sin(rad));
        var n = new Vector(-u.Y, u.X);
        double s0 = double.MaxValue, s1 = double.MinValue, t0 = double.MaxValue, t1 = double.MinValue;
        bool any = false;
        foreach (var p in points)
        {
            if (double.IsNaN(p.X) || double.IsNaN(p.Y) || double.IsInfinity(p.X) || double.IsInfinity(p.Y)) continue;
            any = true;
            double s = p.X * u.X + p.Y * u.Y, t = p.X * n.X + p.Y * n.Y;
            s0 = Math.Min(s0, s); s1 = Math.Max(s1, s); t0 = Math.Min(t0, t); t1 = Math.Max(t1, t);
        }
        if (!any) return null;
        return new WatermarkQuad { Origin = new Point(u.X * s0 + n.X * t0, u.Y * s0 + n.Y * t0), U = u, N = n, Length = s1 - s0, Height = t1 - t0 };
    }
}

/// <summary>The dialog's sections; every candidate is in exactly one (PdfWatermarks.Category). Search is not a section: the
/// dialog's view of the search results (each of them also belongs to one of the sections).</summary>
public enum WatermarkCategory { Headers, Footers, Graphics, Body, Search }

/// <summary>A group of watermark items found on one or more pages (one checkbox in the dialog).</summary>
public sealed class WatermarkCandidate
{
    public string Key;
    public WatermarkKind Kind;
    /// <summary>What it is ("Text \"CONFIDENTIAL\"").</summary>
    public string Description;
    /// <summary>Why it looks like a watermark ("diagonal, light grey, 60 pt").</summary>
    public string Reasons = "";
    public List<WatermarkHit> Hits = new();
    public int Score;
    /// <summary>A likely watermark (high confidence): listed first, "likely watermark" in its signals. Nothing is ticked by default.</summary>
    public bool Recommended;
    /// <summary>Ticked in the dialog.</summary>
    public bool Selected;
    /// <summary>Why it can't be seen on the page (None: it can).</summary>
    public WatermarkHidden Hidden;
    /// <summary>The dialog sampled its colour against the rendered page (WatermarkHidden.Background).</summary>
    internal bool Sampled;
    /// <summary>Where its hits are ("Header", "Footer", "Body", "Graphic"; mixed: "Header 12 · Body 1"; WatermarkScan.LocationOf).</summary>
    public string Location = "";
    /// <summary>A group made by Search (IsSearchResult): the section it belongs to (where most of its lines are).</summary>
    public WatermarkCategory Home = WatermarkCategory.Body;

    /// <summary>"Hidden from view" reasons ("invisible text (render mode 3), tiny text"), empty when it can be seen.</summary>
    public string HiddenText => PdfWatermarks.DescribeHidden(Hidden);
    /// <summary>The watermark layer's group (object number), for Layer candidates; 0 = none.</summary>
    public int OcgObject;
    /// <summary>The text it shows (empty for pictures without text).</summary>
    public string Text = "";
    /// <summary>Header / footer candidates: "top" or "bottom".</summary>
    public string Band;
    /// <summary>A group of lines no listed item draws, made by WatermarkScan.Search (added to its section when found).</summary>
    public bool IsSearchResult;
    /// <summary>Picked in the dialog's preview (WatermarkScan.Pick): "picked from preview" in its signals and tag.</summary>
    public bool PickedFromPreview;
    /// <summary>A group of text lines no item covers, listed on open (WatermarkScan.ListLineGroups): hidden text, text
    /// repeated on several pages, or a per-page code ("Similar text at the same spot on N pages"). Its section is Home.</summary>
    public bool FromLines;
    /// <summary>Listed although it scores low (a repeated line or shape, a per-page code): "less likely" in its signals and tag.</summary>
    public bool LessLikely;

    public SortedSet<int> Pages => new(Hits.Select(h => h.Page));

    public string KindName => Kind switch
    {
        WatermarkKind.Tagged => "Tagged watermark",
        WatermarkKind.Layer => "Watermark layer",
        WatermarkKind.Annotation => "Watermark annotation",
        WatermarkKind.Stamp => "Stamp",
        WatermarkKind.Picture => "Picture / graphic",
        WatermarkKind.Drawing => "Drawing",
        WatermarkKind.HeaderFooter => "Header / footer",
        WatermarkKind.TextBox => "Text box annotation",
        _ => "Text",
    };

    /// <summary>"page 1", "pages 1-3, 5" (1-based).</summary>
    public string PagesText => PdfWatermarks.PageList(Pages);

    public override string ToString() => $"{Description} [{KindName}; {PagesText}; score {Score}{(Recommended ? "; recommended" : "")}]";
}

/// <summary>The result of Detect: the candidates (listed in the dialog) and every item found.</summary>
public sealed class WatermarkScan
{
    public int PageCount;
    public List<WatermarkCandidate> Candidates = new();
    /// <summary>Every group, listed or not.</summary>
    internal List<WatermarkCandidate> All = new();
    /// <summary>Pages whose content couldn't be read (left as they are).</summary>
    public List<int> FailedPages = new();
    /// <summary>Groups that scored like a candidate but weren't listed (on one or a few pages only, without anything that
    /// looks like a watermark, or beyond the list's limit); Search still finds their text.</summary>
    public int Hidden;

    public IEnumerable<WatermarkCandidate> Recommended => Candidates.Where(c => c.Recommended);
    /// <summary>Every line of text on the pages (page content, not text inside forms), for Search.</summary>
    public List<WatermarkTextLine> Lines = new();
    /// <summary>The pages' media boxes (user space), for the header / footer bands.</summary>
    public List<Rect> PageBoxes = new();
    /// <summary>The pages' visible boxes (user space): the crop box within the media box - what Windows renders.</summary>
    public List<Rect> ViewBoxes = new();
    /// <summary>The pages' /Rotate (0, 90, 180, 270: clockwise when shown).</summary>
    public List<int> Rotations = new();

    /// <summary>The visible box of a page (the media box when unknown, US Letter when there is none).</summary>
    public Rect ViewBox(int page) => page >= 0 && page < ViewBoxes.Count && ViewBoxes[page] is { Width: > 0, Height: > 0 } v ? v
        : page >= 0 && page < PageBoxes.Count && PageBoxes[page] is { Width: > 0, Height: > 0 } m ? m : new Rect(0, 0, 612, 792);

    public int Rotation(int page) => page >= 0 && page < Rotations.Count ? Rotations[page] : 0;

    /// <summary>Whether the page's size is known (a real scan, not one made up in a self-test).</summary>
    public bool HasPageBox(int page) => page >= 0 && (page < ViewBoxes.Count || page < PageBoxes.Count);

    /// <summary>The page's size as shown (points): the visible box, sides swapped when it is turned by 90 or 270 degrees.</summary>
    public Size ViewSize(int page)
    {
        var b = ViewBox(page);
        return Rotation(page) is 90 or 270 ? new Size(b.Height, b.Width) : new Size(b.Width, b.Height);
    }

    /// <summary>An area in user space (y up) on a shown page of width x height (from its top-left corner): through the
    /// visible box and the page's rotation, as Windows renders it.</summary>
    public Rect ToView(int page, Rect user, double width, double height)
    {
        if (user.IsEmpty) return Rect.Empty;
        return new Rect(ToView(page, user.TopLeft, width, height), ToView(page, user.BottomRight, width, height));
    }

    /// <summary>A point in user space on a shown page of width x height (from its top-left corner), as ToView maps areas.</summary>
    public Point ToView(int page, Point p, double width, double height)
    {
        var b = ViewBox(page);
        double u = (p.X - b.X) / b.Width, v = (b.Bottom - p.Y) / b.Height;
        (u, v) = Rotation(page) switch { 90 => (1 - v, u), 180 => (1 - u, 1 - v), 270 => (v, 1 - u), _ => (u, v) };
        return new Point(u * width, v * height);
    }

    /// <summary>The user-space point under a point of the shown page (the inverse of ToView).</summary>
    public Point FromView(int page, Point view, double width, double height)
    {
        var b = ViewBox(page);
        double x = width > 0 ? view.X / width : 0, y = height > 0 ? view.Y / height : 0;
        var (u, v) = Rotation(page) switch { 90 => (y, 1 - x), 180 => (1 - x, 1 - y), 270 => (1 - y, x), _ => (x, y) };
        return new Point(b.X + u * b.Width, b.Bottom - v * b.Height);
    }

    // ---- pointing at text in the preview (the dialog's hover box and click to pick) ----

    private Dictionary<int, List<WatermarkTextLine>> _pageLines;

    /// <summary>The lines of text on a page that have ink (a quad), visible or not: the preview's hit geometry, made once.</summary>
    public IReadOnlyList<WatermarkTextLine> LinesOn(int page)
    {
        _pageLines ??= Lines.Where(l => l.Quad != null).GroupBy(l => l.Page).ToDictionary(g => g.Key, g => g.ToList());
        return _pageLines.TryGetValue(page, out var l) ? l : Array.Empty<WatermarkTextLine>();
    }

    /// <summary>The line of text under a point (user space) of a page: of the lines whose turned ink box (WatermarkQuad, not
    /// the upright box around it) holds the point, the smallest - so a small code under a big diagonal stays reachable;
    /// lines only within tolerance of the point come after those that hold it. Null when there is none.</summary>
    public WatermarkTextLine HitTest(int page, Point user, double tolerance = 0) => HitTest(LinesOn(page), user, tolerance);

    /// <summary>HitTest over a page's lines already in hand.</summary>
    public static WatermarkTextLine HitTest(IReadOnlyList<WatermarkTextLine> lines, Point user, double tolerance)
    {
        WatermarkTextLine best = null;
        bool bestExact = false;
        double bestArea = double.MaxValue;
        foreach (var l in lines)
        {
            var q = l.Quad;
            if (q == null || !q.Contains(user, tolerance)) continue;
            bool exact = tolerance <= 0 || q.Contains(user);
            if (best != null && (bestExact && !exact || bestExact == exact && q.Area >= bestArea)) continue;
            best = l;
            bestExact = exact;
            bestArea = q.Area;
        }
        return best;
    }

    /// <summary>The item that draws a line (one object per item, the same one the categories and Search give): a listed
    /// candidate, else the group of such lines (IsSearchResult). Null when the line isn't known.</summary>
    public WatermarkCandidate OwnerOf(WatermarkTextLine line)
    {
        IndexLines();
        if (line == null || !_lineOwners.TryGetValue(line, out var owners) || owners.Count == 0) return null;
        return owners.FirstOrDefault(c => !c.IsSearchResult) ?? owners[0];
    }

    /// <summary>The item to list for a line picked in the preview: OwnerOf, marked PickedFromPreview ("picked from preview"
    /// in its signals). A short code or number that no listed item draws, different on each page but at about the same spot
    /// (same band, x / y, angle and size) on most pages, becomes one group of all of them ("Similar text at the same spot on
    /// N pages") - unless one of the groups it would join is in use (inUse: it has a row in the dialog).</summary>
    public WatermarkCandidate Pick(WatermarkTextLine line, Func<WatermarkCandidate, bool> inUse = null)
    {
        var own = OwnerOf(line);
        if (own == null || !own.IsSearchResult) return own;
        if (!own.PickedFromPreview && inUse?.Invoke(own) != true && PerPageCode(line, inUse) is { } code) own = code;
        if (!own.PickedFromPreview)
        {
            own.PickedFromPreview = true;
            own.Reasons = own.Reasons.Replace("found by search", "picked from preview");
            if (!own.Reasons.Contains("picked from preview")) own.Reasons += (own.Reasons.Length > 0 ? ", " : "") + "picked from preview";
        }
        return own;
    }

    private static readonly System.Text.RegularExpressions.Regex CodeLike = new(@"\d|^[A-Z0-9][A-Z0-9\-_/.#:]{3,}$", System.Text.RegularExpressions.RegexOptions.Compiled);

    private static bool IsShortCode(WatermarkTextLine l)
    {
        var t = l.Text.Trim();
        return t.Length is > 0 and <= 24 && t.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 3 && CodeLike.IsMatch(t);
    }

    // the per-page code group of a picked line (null when it isn't one): conservative - a short code, the same band, angle
    // and size within 15%, its left edge, centre or right edge within ~1.5 em and its middle within ~0.6 em, on at least
    // 60% of the pages (2 or more), drawn by no listed item, and the texts not all the same (those are one group already)
    private WatermarkCandidate PerPageCode(WatermarkTextLine line, Func<WatermarkCandidate, bool> inUse)
    {
        if (PageCount < 2 || line.Quad == null || !IsShortCode(line)) return null;
        var picked = CodeMatches(line, p => LinesOn(p), l => IsShortCode(l) && OwnerOf(l) is { IsSearchResult: true } g && !g.PickedFromPreview && inUse?.Invoke(g) != true);
        return picked == null ? null : MergeCode(line, picked);
    }

    private string BandOf(WatermarkTextLine l) => l.Page < PageBoxes.Count ? PdfWatermarks.Band(PageBoxes[l.Page], l.Bounds) : null;

    // the lines at about the same spot as line on the other pages (one per page, the nearest), among those ok allows: the same
    // band, angle and size within 15%, the left edge, centre or right edge within ~1.5 em and the middle within ~0.6 em; null
    // when there are fewer than 60% of the pages (2 or more) or they would all be one group already
    private List<WatermarkTextLine> CodeMatches(WatermarkTextLine line, Func<int, IEnumerable<WatermarkTextLine>> on, Func<WatermarkTextLine, bool> ok)
    {
        var band = BandOf(line);
        var r0 = line.Bounds;
        double tolX = Math.Max(10, line.Size * 1.5), tolY = Math.Max(4, line.Size * 0.6);
        bool hidden = line.Hidden != WatermarkHidden.None;
        double Near(WatermarkTextLine l)
        {
            var r = l.Bounds;
            double dy = Math.Abs((r.Y + r.Height / 2) - (r0.Y + r0.Height / 2));
            double dx = Math.Min(Math.Abs(r.Left - r0.Left), Math.Min(Math.Abs(r.Right - r0.Right), Math.Abs((r.Left + r.Right) / 2 - (r0.Left + r0.Right) / 2)));
            return dy <= tolY && dx <= tolX ? dx + dy : double.NaN;
        }
        var picked = new List<WatermarkTextLine> { line };
        for (int p = 0; p < PageCount; p++)
        {
            if (p == line.Page) continue;
            WatermarkTextLine best = null;
            double bestD = double.MaxValue;
            foreach (var l in on(p))
            {
                if (Math.Abs(l.Angle - line.Angle) > 2 || l.Size <= 0 || Math.Abs(l.Size - line.Size) > line.Size * 0.15 || BandOf(l) != band) continue;
                if ((l.Hidden != WatermarkHidden.None) != hidden || !ok(l)) continue;
                var d = Near(l);
                if (!double.IsNaN(d) && d < bestD) { best = l; bestD = d; }
            }
            if (best != null) picked.Add(best);
        }
        int need = Math.Max(2, (int)Math.Ceiling(PageCount * 0.6));
        if (picked.Count < need || picked.Select(OwnerOf).Distinct().Count() < 2) return null;
        return picked;
    }

    // one group of the per-page code lines picked ("Similar text at the same spot on N pages"), in place of their groups
    private WatermarkCandidate MergeCode(WatermarkTextLine line, List<WatermarkTextLine> picked)
    {
        var groups = picked.Select(OwnerOf).Distinct().ToList();
        var code = new WatermarkCandidate
        {
            Key = "pc:" + PdfWatermarks.LineKey(line), Kind = WatermarkKind.Text, Text = line.Text, IsSearchResult = true,
            Description = "Text \"" + line.Text + "\" (changes per page)",
        };
        Merge(groups, code);
        code.Reasons = "Similar text at the same spot on " + code.Pages.Count + " pages, " + code.Reasons;
        return code;
    }

    // the search groups become one (into): their hits and lines, the lines' owner, its signals and section
    private void Merge(List<WatermarkCandidate> groups, WatermarkCandidate into)
    {
        var lines = groups.SelectMany(g => _groupLines[g]).Distinct().OrderBy(l => l.Page).ToList();
        foreach (var g in groups) { into.Hits.AddRange(g.Hits); _groupLines.Remove(g); }
        _groupLines[into] = lines;
        var set = groups.ToHashSet();
        foreach (var l in lines)
        {
            var owners = _lineOwners[l];
            var updated = owners.Select(o => set.Contains(o) ? into : o).Distinct().ToList();
            owners.Clear();
            owners.AddRange(updated);
        }
        PdfWatermarks.SearchSignals(this, into, lines);
        into.Home = Home(into);
    }

    /// <summary>At most this many groups of lines that are only repeated (not hidden, not a per-page code) are listed on open.</summary>
    private const int MaxLineGroups = 300;

    /// <summary>Lists on open (Detect) the text a pointer in the preview finds but no candidate covers, so nothing has to be
    /// clicked to be found: hidden text (3 / 7 Tr, opacity 0, tiny, outside the crop box, in the colour of what is behind it)
    /// even on one page - many single hidden lines of one kind (an OCR text layer) as one row; short codes that change per
    /// page at about the same spot (one row each, "Similar text at the same spot on N pages"); text repeated on 2 or more
    /// pages; and single watermark-like lines (diagonal, see-through, outlined). Each in its section (Home), unticked,
    /// "less likely" unless hidden, ordered with the rest by score. Listed candidates whose every line is drawn in the colour
    /// behind it get WatermarkHidden.Background.</summary>
    internal void ListLineGroups()
    {
        IndexLines();
        var linesOf = new Dictionary<WatermarkCandidate, List<WatermarkTextLine>>();
        foreach (var (l, owners) in _lineOwners)
            foreach (var o in owners)
                if (!o.IsSearchResult) { if (!linesOf.TryGetValue(o, out var ls)) linesOf[o] = ls = new(); ls.Add(l); }
        foreach (var (c, ls) in linesOf)
            if (c.Kind is WatermarkKind.Text or WatermarkKind.HeaderFooter && ls.All(l => l.Hidden.HasFlag(WatermarkHidden.Background)))
                c.Hidden |= WatermarkHidden.Background;
        AutoCodes();
        // many single hidden lines of one kind (an OCR text layer, white text all over): one row for each kind
        foreach (var kind in _groupLines.Keys.Where(g => g.IsSearchResult && g.Hidden != WatermarkHidden.None && g.Pages.Count == 1 && !g.Key.StartsWith("pc:"))
                                         .GroupBy(g => g.Hidden).Where(k => k.Count() > 8).ToList())
        {
            var groups = kind.ToList();
            int n = groups.Sum(g => _groupLines[g].Count);
            var first = groups.SelectMany(g => _groupLines[g]).OrderBy(l => l.Page).First();
            var into = new WatermarkCandidate
            {
                Key = "hid:" + (int)kind.Key, Kind = WatermarkKind.Text, Text = first.Text, IsSearchResult = true,
                Description = $"Hidden text ({n:N0} lines): \"{first.Text}\" ...",
            };
            Merge(groups, into);
        }
        var promote = new List<WatermarkCandidate>();
        foreach (var (g, ls) in _groupLines)
        {
            if (!g.IsSearchResult || g.PickedFromPreview || ls.Count == 0) continue;
            bool hidden = g.Hidden != WatermarkHidden.None, code = g.Key.StartsWith("pc:");
            bool look = ls.All(l => PdfWatermarks.WatermarkLook(l));
            if (hidden || code || g.Pages.Count >= 2 || look) promote.Add(g);
        }
        promote.Sort((x, y) => y.Score != x.Score ? y.Score.CompareTo(x.Score) : y.Pages.Count != x.Pages.Count ? y.Pages.Count.CompareTo(x.Pages.Count) : x.Pages.Min.CompareTo(y.Pages.Min));
        int plain = 0, capped = 0;
        foreach (var g in promote)
        {
            if (g.Hidden == WatermarkHidden.None && !g.Key.StartsWith("pc:") && ++plain > MaxLineGroups) { capped++; continue; }
            Promote(g);
        }
        var listed = Candidates.ToHashSet();
        Hidden = capped + _groupLines.Keys.Count(g => g.IsSearchResult && g.Score >= PdfWatermarks.ListScore)
                 + All.Count(c => !listed.Contains(c) && c.Kind is not WatermarkKind.Text && c.Score >= PdfWatermarks.ListScore);
        PdfWatermarks.Sort(Candidates);
    }

    // a search group becomes a listed candidate (FromLines): "hidden from view" or "less likely" in its signals
    private void Promote(WatermarkCandidate g)
    {
        bool hidden = g.Hidden != WatermarkHidden.None, code = g.Key.StartsWith("pc:");
        g.IsSearchResult = false;
        g.FromLines = true;
        g.LessLikely = !hidden;
        var reasons = g.Reasons.Split(", ").Where(r => r is not ("likely watermark" or "found by search" or "less likely" or "hidden from view")).ToList();
        reasons.Insert(code ? Math.Min(1, reasons.Count) : 0, hidden ? "hidden from view" : "less likely");
        g.Reasons = string.Join(", ", reasons);
        Candidates.Add(g);
        All.Add(g);
    }

    /// <summary>A line the dialog found in the colour of what is behind it (sampling the rendered page, where the content
    /// couldn't tell: BehindUnknown): flagged Background and, when no listed item draws it and all its group's lines are
    /// hidden now, its group is listed (added to Candidates, "hidden from view"). The group, or null when nothing was listed.</summary>
    public WatermarkCandidate ListSampledLine(WatermarkTextLine line)
    {
        IndexLines();
        if (line == null || !_lineOwners.TryGetValue(line, out var owners)) return null;
        line.Hidden |= WatermarkHidden.Background;
        if (owners.Count != 1 || owners[0] is not { IsSearchResult: true, PickedFromPreview: false } g) return null;
        var ls = _groupLines[g];
        if (ls.Any(l => l.Hidden == WatermarkHidden.None)) return null;
        PdfWatermarks.SearchSignals(this, g, ls);
        Promote(g);
        return g;
    }

    // per-page codes: a short code alone at its spot (no line of the same angle right above or below it), its own group on
    // one page, at about the same spot as such codes of most other pages (CodeMatches) - one group of all of them
    private void AutoCodes()
    {
        if (PageCount < 2) return;
        var eligible = new Dictionary<int, List<WatermarkTextLine>>();
        foreach (var page in Lines.Where(l => l.Quad != null).GroupBy(l => l.Page))
        {
            var ls = page.OrderBy(l => l.Bounds.Y + l.Bounds.Height / 2).ToList();
            for (int i = 0; i < ls.Count; i++)
            {
                var l = ls[i];
                if (!IsShortCode(l) || OwnerOf(l) is not { IsSearchResult: true } g || g.Pages.Count != 1 || Crowded(ls, i)) continue;
                if (!eligible.TryGetValue(l.Page, out var e)) eligible[l.Page] = e = new();
                e.Add(l);
            }
        }
        var used = new HashSet<WatermarkTextLine>();
        foreach (var seed in eligible.OrderBy(e => e.Key).SelectMany(e => e.Value).ToList())
        {
            if (used.Contains(seed)) continue;
            var picked = CodeMatches(seed, p => eligible.TryGetValue(p, out var e) ? e : Enumerable.Empty<WatermarkTextLine>(), l => !used.Contains(l));
            if (picked == null) continue;
            used.UnionWith(picked);
            MergeCode(seed, picked);
        }
    }

    // another visible line of the same angle right above or below (within 1.6 lines) that overlaps it across: a table or body column
    private static bool Crowded(List<WatermarkTextLine> byMiddle, int i)
    {
        var l = byMiddle[i];
        double mid = l.Bounds.Y + l.Bounds.Height / 2, lim = Math.Max(4, l.Size * 1.6);
        bool Near(WatermarkTextLine o) => o.Hidden == WatermarkHidden.None && Math.Abs(o.Angle - l.Angle) <= 2 && o.Bounds.Left < l.Bounds.Right && o.Bounds.Right > l.Bounds.Left;
        for (int j = i - 1; j >= 0 && mid - (byMiddle[j].Bounds.Y + byMiddle[j].Bounds.Height / 2) < lim; j--) if (Near(byMiddle[j])) return true;
        for (int j = i + 1; j < byMiddle.Count && (byMiddle[j].Bounds.Y + byMiddle[j].Bounds.Height / 2) - mid < lim; j++) if (Near(byMiddle[j])) return true;
        return false;
    }

    // which item every line of text belongs to (built at the first search): a listed candidate whose operators draw it, or
    // a group made for the lines no listed item has (the categories' text grouping rules, PdfWatermarks.LineKey)
    private Dictionary<(int Page, int Op), List<WatermarkCandidate>> _opOwner;
    private Dictionary<int, List<(int First, int Last, WatermarkCandidate Owner)>> _rangeOwner;
    private Dictionary<WatermarkTextLine, List<WatermarkCandidate>> _lineOwners;
    private Dictionary<WatermarkCandidate, List<WatermarkTextLine>> _groupLines;

    private void IndexLines()
    {
        if (_lineOwners != null) return;
        _opOwner = new();
        _rangeOwner = new();
        foreach (var c in Candidates)
            foreach (var h in c.Hits)
            {
                foreach (var o in h.Ops)
                {
                    if (!_opOwner.TryGetValue((h.Page, o), out var l)) _opOwner[(h.Page, o)] = l = new List<WatermarkCandidate>();
                    if (!l.Contains(c)) l.Add(c);
                }
                foreach (var (f, la) in h.Ranges)
                {
                    if (!_rangeOwner.TryGetValue(h.Page, out var rl)) _rangeOwner[h.Page] = rl = new();
                    rl.Add((f, la, c));
                }
            }
        _lineOwners = new();
        _groupLines = new();
        var groups = new Dictionary<string, WatermarkCandidate>(StringComparer.Ordinal);
        foreach (var line in Lines)
        {
            var owners = new List<WatermarkCandidate>();
            foreach (var o in line.Ops)
            {
                if (_opOwner.TryGetValue((line.Page, o), out var l)) foreach (var c in l) if (!owners.Contains(c)) owners.Add(c);
                if (_rangeOwner.TryGetValue(line.Page, out var rl)) foreach (var r in rl) if (o >= r.First && o <= r.Last && !owners.Contains(r.Owner)) owners.Add(r.Owner);
            }
            if (owners.Count == 0)
            {
                // no listed item draws it: the group of such lines with the same text (digits ignored), angle and size - or,
                // for a watermark-like line, the same look and place - as the categories group text items
                var key = "s:" + PdfWatermarks.LineKey(line);
                if (!groups.TryGetValue(key, out var g))
                {
                    groups[key] = g = new WatermarkCandidate
                    {
                        Key = key, Kind = WatermarkKind.Text, Text = line.Text, IsSearchResult = true, Description = "Text \"" + line.Text + "\"",
                    };
                    _groupLines[g] = new List<WatermarkTextLine>();
                }
                var hit = new WatermarkHit { Page = line.Page, Bounds = line.Bounds, Outline = line.Outline, Glyphs = line.Glyphs };
                hit.Ops.AddRange(line.Ops);
                g.Hits.Add(hit);
                _groupLines[g].Add(line);
                owners.Add(g);
            }
            _lineOwners[line] = owners;
        }
        foreach (var (g, ls) in _groupLines)
        {
            PdfWatermarks.SearchSignals(this, g, ls);
            g.Home = Home(g);
        }
    }

    // a hit's place: inside a listed header / footer / graphic item, else the top / bottom band, else the body
    private string Place(WatermarkHit h)
    {
        foreach (var o in h.Ops)
        {
            if (_opOwner.TryGetValue((h.Page, o), out var l))
                foreach (var c in l)
                    if (PlaceOf(c) is { } p) return p;
            if (_rangeOwner.TryGetValue(h.Page, out var rl)) foreach (var r in rl) if (o >= r.First && o <= r.Last && PlaceOf(r.Owner) is { } p2) return p2;
        }
        if (!h.Bounds.IsEmpty && h.Page < PageBoxes.Count)
        {
            var band = PdfWatermarks.Band(PageBoxes[h.Page], h.Bounds);
            if (band == "top") return "Header";
            if (band == "bottom") return "Footer";
        }
        return "Body";
    }

    private string PlaceOf(WatermarkCandidate c)
    {
        if (c.IsSearchResult || c.FromLines) return null;
        var cat = PdfWatermarks.Category(this, c);
        return c.Kind == WatermarkKind.HeaderFooter ? (cat == WatermarkCategory.Footers ? "Footer" : "Header") : cat == WatermarkCategory.Graphics ? "Graphic" : null;
    }

    private List<IGrouping<string, WatermarkHit>> Places(WatermarkCandidate c) =>
        c.Hits.GroupBy(Place).OrderByDescending(g => g.Count()).ThenBy(g => g.Key == "Body" ? 0 : 1).ToList();

    private WatermarkCategory Home(WatermarkCandidate g) => Places(g).FirstOrDefault()?.Key switch
    {
        "Header" => WatermarkCategory.Headers, "Footer" => WatermarkCategory.Footers, "Graphic" => WatermarkCategory.Graphics, _ => WatermarkCategory.Body,
    };

    /// <summary>Where a candidate's hits are: "Header", "Footer", "Body" or "Graphic"; mixed: "Header 12 · Body 1".</summary>
    public string LocationOf(WatermarkCandidate c)
    {
        IndexLines();
        if (c.Location.Length > 0) return c.Location;
        var places = Places(c);
        return c.Location = places.Count == 0 ? "" : places.Count == 1 ? places[0].Key : string.Join(" · ", places.Select(g => g.Key + " " + g.Count().ToString("N0")));
    }

    /// <summary>The items with a line of text that contains the query (case-insensitive; also ignoring spaces): the listed
    /// candidate that draws the line (the same object the categories list), or - for a line no listed item draws - the
    /// group of such lines made with the categories' grouping rules (IsSearchResult, Home: its section; made once per scan,
    /// so searching again gives the same object). Each one once, in the order of their first match; their Location is set.
    /// The groups have the signals of a listed text item and their "Hidden from view" reasons. total: the items found
    /// (also beyond max).</summary>
    public List<WatermarkCandidate> Search(string query, out int total, int max = 500)
    {
        total = 0;
        var result = new List<WatermarkCandidate>();
        var q = System.Text.RegularExpressions.Regex.Replace(query ?? "", @"\s+", " ").Trim();
        if (q.Length == 0) return result;
        var qs = q.Replace(" ", "");
        IndexLines();
        var seen = new HashSet<WatermarkCandidate>();
        foreach (var line in Lines)
        {
            if (line.Text.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0
                && line.Text.Replace(" ", "").IndexOf(qs, StringComparison.OrdinalIgnoreCase) < 0) continue;
            foreach (var c in _lineOwners[line])
            {
                if (!seen.Add(c)) continue;
                total++;
                if (result.Count < max) result.Add(c);
            }
        }
        foreach (var c in result) LocationOf(c);
        return result;
    }

    /// <summary>The lines of text an item draws (a listed candidate's or a search group's), for self-tests.</summary>
    public IEnumerable<WatermarkTextLine> LinesOf(WatermarkCandidate c)
    {
        IndexLines();
        return Lines.Where(l => _lineOwners[l].Contains(c));
    }
}

public static class PdfWatermarks
{
    private static readonly Regex Words = new(
        @"\b(confidential|strictly confidential|draft|sample|copy|watermark|preview|specimen|void|evaluation|trial|secret|internal use|proprietary|" +
        @"not for (distribution|resale|sale)|unofficial|duplicate|demo|restricted|classified|for review|do not (copy|distribute)|" +
        @"vertraulich|entwurf|muster|confidentiel|brouillon|borrador|confidencial|copia|bozza|riservato)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex LayerName = new(@"water\s*mark|wasserzeichen|filigrane|marca\s+de\s+agua|filigrana|watermerk", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly HashSet<string> ShowOps = new() { "Tj", "TJ", "'", "\"" };
    private static readonly HashSet<string> PaintOps = new() { "S", "s", "f", "F", "f*", "B", "B*", "b", "b*" };

    /// <summary>A score of at least this lists a group in the dialog.</summary>
    public const int ListScore = 4;
    /// <summary>A score of at least this (and a strong feature) checks it by default.</summary>
    public const int RecommendScore = 6;
    /// <summary>The top and bottom bands where running headers and footers are looked for (fraction of the page height).</summary>
    private const double BandFraction = 0.12;
    /// <summary>At most this many "other" candidates are listed (the strongest); the rest count as hidden.</summary>
    private const int MaxOther = 100;

    #region Detect

    /// <summary>One item on a page before grouping.</summary>
    private sealed class Item
    {
        public string Key;
        public WatermarkKind Kind;
        public WatermarkHit Hit;
        public string Text = "";
        public double Angle, Size, Alpha = 1, Luminance;
        public bool Outline, IsImage, IsForm, Light, Centered;
        public double Area; // fraction of the page
        public Point LastOrigin; // text: where the run's last glyph is
        public string Label;
        public int OcgObject;
        public int Tr;
        public string FontName = "";
        /// <summary>Text with other lines of text right above or below it in the same column (the body's flow).</summary>
        public bool InFlow;
        /// <summary>"top" / "bottom": where a header / footer item is (tagged ones: the half of the page).</summary>
        public string Band;
        /// <summary>Untagged text inside the top or bottom band: band, height and style without the text (null otherwise).</summary>
        public string BandKey;
        /// <summary>Drawn inside a /Artifact /Pagination (header / footer) section.</summary>
        public bool HfTagged;
        /// <summary>Why it can't be seen (opacity 0, tiny, outside the crop box).</summary>
        public WatermarkHidden Hide;
    }

    /// <summary>A font's cap height, x-height and descent (fractions of the em; FontDescriptor, else typical values).</summary>
    private readonly record struct FontLook(double Cap, double XHeight, double Descent)
    {
        public static readonly FontLook Default = new(0.72, 0.53, 0.21);
    }

    private sealed class State
    {
        public Matrix Ctm = Matrix.Identity;
        public double FillAlpha = 1, StrokeAlpha = 1;
        public double Lum, StrokeLum; // fill / stroke luminance (0 black .. 1 white)
        public bool LumKnown = true, StrokeLumKnown = true;
        public State Clone() => (State)MemberwiseClone();
    }

    /// <summary>Finds watermark candidates. Throws only when the file can't be opened at all (InvalidDataException).</summary>
    public static WatermarkScan Detect(byte[] bytes, string password, Action<int, int> progress = null, System.Threading.CancellationToken cancel = default)
    {
        PdfSharp.Pdf.PdfDocument doc;
        try { doc = PdfSharpReader.Open(new MemoryStream(bytes), password, PdfDocumentOpenMode.Import); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { throw new InvalidDataException("The PDF couldn't be read: " + ex.Message, ex); }
        UglyToad.PdfPig.PdfDocument pig = null;
        try
        {
            var options = new UglyToad.PdfPig.ParsingOptions { UseLenientParsing = true, SkipMissingFonts = true };
            if (!string.IsNullOrEmpty(password)) options.Password = password;
            pig = UglyToad.PdfPig.PdfDocument.Open(bytes, options);
        }
        catch (Exception) { pig = null; } // text falls back to the raw codes
        var scan = new WatermarkScan { PageCount = doc.PageCount };
        var items = new List<Item>();
        var hashes = new Dictionary<PdfDictionary, string>(ReferenceEqualityComparer.Instance);
        try
        {
            for (int p = 0; p < doc.PageCount; p++)
            {
                cancel.ThrowIfCancellationRequested();
                progress?.Invoke(p + 1, doc.PageCount);
                try
                {
                    scan.PageBoxes.Add(PageRect(doc.Pages[p]));
                }
                catch (Exception) { scan.PageBoxes.Add(new Rect(0, 0, 612, 792)); }
                try
                {
                    scan.ViewBoxes.Add(ViewRect(doc.Pages[p]));
                    scan.Rotations.Add(PageRotation(doc.Pages[p]));
                }
                catch (Exception)
                {
                    while (scan.ViewBoxes.Count <= p) scan.ViewBoxes.Add(scan.PageBoxes[p]);
                    while (scan.Rotations.Count <= p) scan.Rotations.Add(0);
                }
                try
                {
                    IReadOnlyList<UglyToad.PdfPig.Content.Letter> letters = null;
                    try { letters = pig?.GetPage(p + 1).Letters; } catch (Exception) { letters = null; }
                    ScanPage(doc.Pages[p], p, letters, items, hashes, scan.Lines);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    scan.FailedPages.Add(p);
                    Services.Log.Warn($"Watermark scan of page {p + 1}: {ex.Message}");
                }
            }
        }
        finally { pig?.Dispose(); }
        Group(scan, items);
        scan.ListLineGroups();
        return scan;
    }

    private static void ScanPage(PdfPage page, int index, IReadOnlyList<UglyToad.PdfPig.Content.Letter> letters, List<Item> items,
                                 Dictionary<PdfDictionary, string> hashes, List<WatermarkTextLine> lines)
    {
        var pageRect = PageRect(page);
        double pageArea = pageRect.Width * pageRect.Height;
        var map = PdfTextScanner.Scan(page);
        var ops = map.Ops;
        var resources = PdfTextScanner.Resolve(page.Elements["/Resources"]) as PdfDictionary;
        bool paired = letters != null && map.Glyphs.Count == letters.Count;
        string Unicode(GlyphRef g) => paired ? letters[g.Index].Value
            : g.ByteLength == 1 ? ((char)g.Code).ToString() : g.Font is { IdentityCid: false } && g.Code >= 32 ? ((char)g.Code).ToString() : "";
        var glyphsByOp = map.Glyphs.GroupBy(g => g.TopOp).ToDictionary(g => g.Key, g => g.ToList());

        bool Centered(Rect r) => !r.IsEmpty && Math.Abs(r.X + r.Width / 2 - (pageRect.X + pageRect.Width / 2)) < pageRect.Width * 0.22
                                 && Math.Abs(r.Y + r.Height / 2 - (pageRect.Y + pageRect.Height / 2)) < pageRect.Height * 0.25;
        // the visible page (crop box): something drawn (almost) entirely outside it can't be seen
        var viewRect = ViewRect(page);
        bool OffPage(Rect r)
        {
            if (r.IsEmpty) return false;
            var i = Rect.Intersect(r, viewRect);
            if (r.Width * r.Height < 1e-6) return i.IsEmpty; // a line (a rule): outside only when it doesn't touch the page
            return i.IsEmpty || i.Width * i.Height < r.Width * r.Height * 0.1;
        }
        // the tight box of a glyph's ink (the font's cap height, x-height and descent, by character)
        var metrics = new Dictionary<PdfFontInfo, FontLook>(ReferenceEqualityComparer.Instance);
        FontLook Metrics(PdfFontInfo f)
        {
            if (f == null) return FontLook.Default;
            if (!metrics.TryGetValue(f, out var m)) metrics[f] = m = FontMetrics(resources, f);
            return m;
        }
        Rect Ink(GlyphRef g) => TightBox(g, Unicode(g), Metrics(g.Font));
        Point[] InkCorners(GlyphRef g) => TightCorners(g, Unicode(g), Metrics(g.Font));
        // each text-showing operator's look (for the lines of Search)
        var styles = new Dictionary<int, (double Alpha, double Lum, bool Known)>();

        var gs = new State();
        var stack = new Stack<State>();
        // marked content: (BDC index, watermark key or null, label, ocg object, bounds so far)
        var marks = new Stack<(int Start, string Key, WatermarkKind Kind, string Label, int Ocg)>();
        int flagged = 0;                 // open watermark sections
        var sectionBounds = Rect.Empty;  // what the outermost open watermark section drew
        var sectionInk = Rect.Empty;     // ... its tight outline
        var sectionText = new StringBuilder();
        Item run = null, draw = null;
        string runSig = null, drawSig = null;
        var pathPoints = new List<Point>();
        int pathFirst = -1;              // first operator of the path being built
        int pathRects = 0;               // its re operators ...
        bool pathOther = false;          // ... and whether it has other segments (m, l, c, v, y)
        // what text is drawn on, for "same colour as what is behind it": in content order, opaque fills of one upright
        // rectangle with their luminance, and what can't be told here (NaN: pictures, forms, shadings, other shapes)
        var backs = new List<(int Op, Rect Box, double Lum)>();
        double Behind(int op, Rect r)
        {
            if (r.IsEmpty || backs.Count > 5000) return double.NaN;
            double area = Math.Max(1e-6, r.Width * r.Height);
            for (int k = backs.Count - 1; k >= 0; k--)
            {
                var b = backs[k];
                if (b.Op >= op) continue;
                var i = Rect.Intersect(b.Box, r);
                if (i.IsEmpty) continue;
                if (i.Width * i.Height >= area * 0.9) return b.Lum;
                if (i.Width * i.Height >= area * 0.1) return double.NaN; // partly over something
            }
            return 1; // the white page
        }
        int firstItem = items.Count;     // this page's items start here
        var hf = new Stack<string>();    // open /Artifact /Pagination sections: "top", "bottom" or "" (unknown)
        double band = pageRect.Height * BandFraction, mid = pageRect.Y + pageRect.Height / 2;

        void AddBounds(Rect r, Rect? ink = null)
        {
            if (flagged > 0 && !r.IsEmpty) sectionBounds.Union(r);
            if (flagged > 0 && (ink ?? r) is { IsEmpty: false } k) sectionInk.Union(k);
        }
        // an item drawn inside a header / footer section: tagged, at the section's band (or the half of the page it is on)
        void Tag(Item i)
        {
            if (hf.Count == 0) return;
            i.HfTagged = true;
            var hint = hf.FirstOrDefault(h => h.Length > 0);
            var b = i.Hit.Bounds;
            i.Band = hint ?? (b.IsEmpty || b.Y + b.Height / 2 >= mid ? "top" : "bottom");
        }
        void CloseRun()
        {
            if (run != null && run.Text.Trim().Length > 0)
            {
                var r = run.Hit.Bounds;
                // text that looks like a watermark is grouped by its look and place (the text may differ from page to page:
                // a name or a number stamped on each copy); other text (also light large titles) by what it says
                run.Key = Diagonal(run.Angle) || run.Alpha < 0.95 || run.Outline
                    ? "tv:" + Math.Round(run.Angle / 5) * 5 + "|" + Math.Round(run.Size) + "|" + Math.Round(run.Luminance * 20) + "|" + Math.Round(run.Alpha * 20) + "|" + run.Tr
                      + "|" + Math.Round((r.X + r.Width / 2) / 8) + "," + Math.Round((r.Y + r.Height / 2) / 8)
                    : "t:" + Normalize(run.Text) + "|" + Math.Round(run.Angle / 5) * 5 + "|" + Math.Round(run.Size);
                run.Centered = Centered(r);
                if (run.Alpha < 0.05) run.Hide |= WatermarkHidden.Transparent;
                if (run.Size < 1.5) run.Hide |= WatermarkHidden.Tiny;
                if (OffPage(r)) run.Hide |= WatermarkHidden.OffPage;
                Tag(run);
                // untagged horizontal text inside the top or bottom band: a possible running header / footer, matched across
                // pages by its height and style, whatever it says
                if (!run.HfTagged && !r.IsEmpty && Math.Abs(run.Angle) < 3 && run.Size < 36)
                {
                    string where = r.Y >= pageRect.Y + pageRect.Height - band ? "top" : r.Y + r.Height <= pageRect.Y + band ? "bottom" : null;
                    if (where != null)
                    {
                        run.Band = where;
                        run.BandKey = "b:" + where + "|" + Math.Round(r.Y / 4) + "|" + run.FontName + "|" + Math.Round(run.Size, 1) + "|" + Math.Round(run.Luminance, 1) + "|" + run.Tr;
                    }
                }
                items.Add(run);
            }
            run = null;
            runSig = null;
        }
        void CloseDraw()
        {
            if (draw != null)
            {
                var (first, last) = draw.Hit.Ranges[0];
                int from = ops[first].Start, to = ops[last].End;
                var hash = Convert.ToHexString(SHA1.HashData(map.Content.AsSpan(from, Math.Max(0, to - from))))[..12];
                var b = draw.Hit.Bounds;
                draw.Key = "p:" + hash + "|" + Math.Round(b.X / 4) + "," + Math.Round(b.Y / 4) + "," + Math.Round(b.Width / 4) + "," + Math.Round(b.Height / 4);
                draw.Area = Math.Min(1, b.Width * b.Height / pageArea);
                draw.Centered = Centered(b);
                if (draw.Alpha < 0.05) draw.Hide |= WatermarkHidden.Transparent;
                if (OffPage(b)) draw.Hide |= WatermarkHidden.OffPage;
                Tag(draw);
                items.Add(draw);
            }
            draw = null;
            drawSig = null;
        }

        for (int oi = 0; oi < ops.Count; oi++)
        {
            var op = ops[oi];
            switch (op.Op)
            {
                case "q": stack.Push(gs.Clone()); break;
                case "Q": if (stack.Count > 0) gs = stack.Pop(); break;
                case "cm":
                    if (op.Operands.Count >= 6) gs.Ctm = Matrix.Multiply(new Matrix(op.Num(0), op.Num(1), op.Num(2), op.Num(3), op.Num(4), op.Num(5)), gs.Ctm);
                    break;
                case "gs":
                    if (op.Operands.Count > 0 && op.Operands[0] is ContentName gn && Resource(resources, "/ExtGState", gn.Name) is PdfDictionary ext)
                    {
                        if (ext.Elements.ContainsKey("/ca")) gs.FillAlpha = Number(ext.Elements["/ca"]);
                        if (ext.Elements.ContainsKey("/CA")) gs.StrokeAlpha = Number(ext.Elements["/CA"]);
                    }
                    break;
                case "g": gs.Lum = op.Num(0); gs.LumKnown = true; break;
                case "rg": gs.Lum = Luminance(op.Num(0), op.Num(1), op.Num(2)); gs.LumKnown = true; break;
                case "k": gs.Lum = Cmyk(op.Num(0), op.Num(1), op.Num(2), op.Num(3)); gs.LumKnown = true; break;
                case "cs": gs.Lum = 0; gs.LumKnown = true; break;
                case "sc":
                case "scn":
                {
                    var n = op.Operands.TakeWhile(o => o is double).Count();
                    if (op.Operands.Count > n) { gs.LumKnown = false; break; } // a pattern
                    gs.Lum = n switch { 1 => op.Num(0), 3 => Luminance(op.Num(0), op.Num(1), op.Num(2)), 4 => Cmyk(op.Num(0), op.Num(1), op.Num(2), op.Num(3)), _ => gs.Lum };
                    gs.LumKnown = n is 1 or 3 or 4;
                    break;
                }
                case "G": gs.StrokeLum = op.Num(0); gs.StrokeLumKnown = true; break;
                case "RG": gs.StrokeLum = Luminance(op.Num(0), op.Num(1), op.Num(2)); gs.StrokeLumKnown = true; break;
                case "K": gs.StrokeLum = Cmyk(op.Num(0), op.Num(1), op.Num(2), op.Num(3)); gs.StrokeLumKnown = true; break;
                case "CS": gs.StrokeLum = 0; gs.StrokeLumKnown = true; break;
                case "SC":
                case "SCN":
                {
                    var n = op.Operands.TakeWhile(o => o is double).Count();
                    gs.StrokeLumKnown = op.Operands.Count == n && n is 1 or 3 or 4;
                    if (gs.StrokeLumKnown) gs.StrokeLum = n switch { 1 => op.Num(0), 3 => Luminance(op.Num(0), op.Num(1), op.Num(2)), _ => Cmyk(op.Num(0), op.Num(1), op.Num(2), op.Num(3)) };
                    break;
                }
                case "BMC":
                    CloseDraw();
                    marks.Push((oi, null, WatermarkKind.Tagged, null, 0));
                    break;
                case "BDC":
                {
                    CloseDraw();
                    var (key, kind, label, ocg) = MarkedWatermark(op, resources);
                    if (kind == WatermarkKind.HeaderFooter)
                    {
                        // a header / footer section: its items are found as usual and grouped as the header or footer
                        // (unless they look like a watermark: generators put a watermark drawn from the header in here)
                        CloseRun();
                        marks.Push((oi, null, kind, key, flagged == 0 ? 1 : 0));
                        if (flagged == 0) hf.Push(key ?? "");
                        break;
                    }
                    marks.Push((oi, key, kind, label, ocg));
                    if (key != null)
                    {
                        if (flagged == 0) { sectionBounds = Rect.Empty; sectionInk = Rect.Empty; sectionText.Clear(); CloseRun(); }
                        flagged++;
                    }
                    break;
                }
                case "EMC":
                {
                    CloseDraw();
                    if (marks.Count == 0) break;
                    var m = marks.Pop();
                    if (m.Kind == WatermarkKind.HeaderFooter && m.Key == null)
                    {
                        if (m.Ocg == 1 && hf.Count > 0) { CloseRun(); hf.Pop(); }
                        break;
                    }
                    if (m.Key == null) break;
                    flagged--;
                    if (flagged > 0) break;
                    if (sectionBounds.IsEmpty && sectionText.ToString().Trim().Length == 0) break; // draws nothing (already removed)
                    var hit = new WatermarkHit { Page = index, Bounds = sectionBounds, Outline = sectionInk };
                    hit.Ranges.Add((m.Start, oi));
                    items.Add(new Item
                    {
                        Key = m.Key, Kind = m.Kind, Hit = hit, Label = m.Label, OcgObject = m.Ocg, Text = Clean(sectionText.ToString()),
                    });
                    break;
                }
                case "BT": CloseRun(); CloseDraw(); break;
                case "ET": CloseRun(); break;
                case "Tj":
                case "TJ":
                case "'":
                case "\"":
                {
                    if (!glyphsByOp.TryGetValue(oi, out var glyphs) || glyphs.Count == 0) break;
                    var text = string.Concat(glyphs.Select(Unicode));
                    Rect bounds = Rect.Empty, ink = Rect.Empty;
                    foreach (var g in glyphs) { bounds.Union(GlyphBox(g)); ink.Union(Ink(g)); }
                    var first = glyphs[0];
                    bool outline = first.Tr is 1 or 2 or 5 or 6;
                    var alpha = outline ? Math.Min(gs.FillAlpha, gs.StrokeAlpha) : gs.FillAlpha;
                    styles[oi] = (alpha, gs.Lum, gs.LumKnown);
                    if (flagged > 0) { AddBounds(bounds, ink); sectionText.Append(text); break; }
                    var angle = Angle(first.TextToUser);
                    var size = first.Tfs * Math.Sqrt(first.TextToUser.M21 * first.TextToUser.M21 + first.TextToUser.M22 * first.TextToUser.M22);
                    if (first.Tr is 3 or 7) { CloseRun(); break; } // invisible (an OCR text layer) or clip-only text isn't a watermark (Search finds it)
                    var sig = $"{Math.Round(angle)}|{Math.Round(size, 1)}|{(gs.LumKnown ? Math.Round(gs.Lum, 2) : -1)}|{Math.Round(alpha, 2)}|{first.Tr}";
                    // a new run also where the text continues on another line or far along it (text of one BT..ET in many places)
                    if (run != null && sig == runSig)
                    {
                        var d = first.Origin - run.LastOrigin;
                        double rad = angle * Math.PI / 180, along = d.X * Math.Cos(rad) + d.Y * Math.Sin(rad), across = Math.Abs(d.Y * Math.Cos(rad) - d.X * Math.Sin(rad));
                        if (across > Math.Max(1, size) * 0.6 || along < -Math.Max(1, size) || along > Math.Max(1, size) * 4) CloseRun();
                    }
                    if (run == null || sig != runSig)
                    {
                        CloseRun();
                        run = new Item
                        {
                            Kind = WatermarkKind.Text, Hit = new WatermarkHit { Page = index }, Angle = angle, Size = size, Alpha = alpha,
                            Luminance = gs.LumKnown ? gs.Lum : 0, Light = gs.LumKnown && gs.Lum >= 0.6, Outline = outline,
                            Tr = first.Tr, FontName = FontName(first.Font),
                        };
                        runSig = sig;
                    }
                    run.Hit.Ops.Add(oi);
                    run.Hit.Bounds.Union(bounds);
                    run.Hit.Outline.Union(ink);
                    run.Text += text;
                    run.LastOrigin = glyphs[^1].Origin;
                    break;
                }
                case "re":
                    if (pathFirst < 0) pathFirst = oi;
                    pathRects++;
                    if (op.Operands.Count >= 4)
                    {
                        double x = op.Num(0), y = op.Num(1), w = op.Num(2), h = op.Num(3);
                        pathPoints.AddRange(new[] { new Point(x, y), new Point(x + w, y), new Point(x, y + h), new Point(x + w, y + h) }.Select(gs.Ctm.Transform));
                    }
                    break;
                case "m":
                case "l":
                case "c":
                case "v":
                case "y":
                    if (pathFirst < 0) pathFirst = oi;
                    pathOther = true;
                    for (int k = 0; k + 1 < op.Operands.Count; k += 2) pathPoints.Add(gs.Ctm.Transform(new Point(op.Num(k), op.Num(k + 1))));
                    break;
                case "S": case "s": case "f": case "F": case "f*": case "B": case "B*": case "b": case "b*": case "n":
                {
                    var box = Bounds(pathPoints);
                    if (op.Op is not ("S" or "s" or "n") && !box.IsEmpty && gs.FillAlpha >= 0.95)
                        backs.Add((oi, box, pathRects == 1 && !pathOther && gs.LumKnown && Math.Abs(gs.Ctm.M12) < 1e-6 && Math.Abs(gs.Ctm.M21) < 1e-6 ? gs.Lum : double.NaN));
                    pathRects = 0;
                    pathOther = false;
                    if (flagged > 0) { if (op.Op != "n") AddBounds(box); }
                    else if (op.Op != "n" && pathFirst >= 0 && !box.IsEmpty)
                    {
                        // consecutive paths painted the same way (opacity, colour, angle) form one drawing
                        bool stroke = op.Op is "S" or "s";
                        var alpha = stroke ? gs.StrokeAlpha : op.Op is "B" or "B*" or "b" or "b*" ? Math.Min(gs.FillAlpha, gs.StrokeAlpha) : gs.FillAlpha;
                        bool known = stroke ? gs.StrokeLumKnown : gs.LumKnown;
                        var lum = stroke ? gs.StrokeLum : gs.Lum;
                        var angle = Angle(gs.Ctm);
                        var sig = $"{Math.Round(alpha, 2)}|{(known ? Math.Round(lum, 2) : -1)}|{Math.Round(angle)}";
                        if (draw != null && sig != drawSig) CloseDraw();
                        if (draw == null)
                        {
                            draw = new Item { Kind = WatermarkKind.Drawing, Hit = new WatermarkHit { Page = index }, Alpha = alpha, Angle = angle, Light = known && lum >= 0.6 && lum < 0.995, Luminance = lum };
                            draw.Hit.Ranges.Add((pathFirst, oi));
                            drawSig = sig;
                        }
                        draw.Hit.Ranges[0] = (draw.Hit.Ranges[0].First, oi);
                        draw.Hit.Bounds.Union(box);
                    }
                    pathPoints.Clear();
                    pathFirst = -1;
                    break;
                }
                case "sh":
                    CloseDraw();
                    backs.Add((oi, viewRect, double.NaN));
                    break;
                case "Do":
                {
                    if (op.Operands.Count == 0 || op.Operands[0] is not ContentName xn) break;
                    if (Resource(resources, "/XObject", xn.Name) is not PdfDictionary x) break;
                    var subtype = x.Elements.GetName("/Subtype");
                    bool isForm = subtype == "/Form", isImage = subtype == "/Image";
                    if (!isForm && !isImage) break;
                    var matrix = gs.Ctm;
                    Rect local = new(0, 0, 1, 1);
                    if (isForm)
                    {
                        if (PdfTextScanner.Resolve(x.Elements["/Matrix"]) is PdfArray fm && fm.Elements.Count == 6)
                            matrix = Matrix.Multiply(new Matrix(Number(fm.Elements[0]), Number(fm.Elements[1]), Number(fm.Elements[2]), Number(fm.Elements[3]), Number(fm.Elements[4]), Number(fm.Elements[5])), gs.Ctm);
                        if (PdfTextScanner.Resolve(x.Elements["/BBox"]) is PdfArray bb && bb.Elements.Count == 4)
                        {
                            double x1 = Number(bb.Elements[0]), y1 = Number(bb.Elements[1]), x2 = Number(bb.Elements[2]), y2 = Number(bb.Elements[3]);
                            local = new Rect(new Point(x1, y1), new Point(x2, y2));
                        }
                    }
                    var box = Bounds(new[] { local.TopLeft, local.TopRight, local.BottomLeft, local.BottomRight }.Select(matrix.Transform));
                    backs.Add((oi, box, double.NaN));
                    glyphsByOp.TryGetValue(oi, out var formGlyphs);
                    var formText = formGlyphs == null ? "" : Clean(string.Concat(formGlyphs.Where(g => g.Tr is not (3 or 7)).Select(Unicode)));
                    if (flagged > 0) { AddBounds(box); sectionText.Append(formText); break; }
                    CloseRun();
                    CloseDraw();
                    var hit = new WatermarkHit { Page = index, Bounds = box };
                    hit.Ops.Add(oi);
                    var ocg = Ocg(x.Elements["/OC"]);
                    if (ocg.Object != 0 || ocg.Watermark)
                    {
                        if (ocg.Watermark)
                        {
                            items.Add(new Item { Key = "ocg:" + ocg.Object, Kind = WatermarkKind.Layer, Hit = hit, Label = ocg.Name, OcgObject = ocg.Object, Text = formText });
                            break;
                        }
                    }
                    var det = Math.Abs(matrix.M11 * matrix.M22 - matrix.M12 * matrix.M21);
                    var item = new Item
                    {
                        Kind = WatermarkKind.Picture, Hit = hit, IsForm = isForm, IsImage = isImage, Text = formText,
                        Area = Math.Min(1, local.Width * local.Height * det / pageArea),
                        Angle = formGlyphs is { Count: > 0 } ? Angle(formGlyphs[0].TextToUser) : Angle(matrix),
                        Alpha = gs.FillAlpha,
                        Centered = Centered(box),
                    };
                    if (formGlyphs is { Count: > 0 })
                    {
                        var g0 = formGlyphs[0];
                        item.Size = g0.Tfs * Math.Sqrt(g0.TextToUser.M21 * g0.TextToUser.M21 + g0.TextToUser.M22 * g0.TextToUser.M22);
                        item.Outline = g0.Tr is 1 or 2 or 5 or 6;
                    }
                    if (isForm)
                    {
                        var (alpha, light) = FormLook(x, 0);
                        item.Alpha = Math.Min(item.Alpha, alpha);
                        item.Light = light;
                    }
                    item.Key = "x:" + Hash(x, hashes) + "|" + Math.Round(box.X / 4) + "," + Math.Round(box.Y / 4) + "," + Math.Round(box.Width / 4) + "," + Math.Round(box.Height / 4);
                    if (item.Alpha < 0.05) item.Hide |= WatermarkHidden.Transparent;
                    if (OffPage(box)) item.Hide |= WatermarkHidden.OffPage;
                    Tag(item);
                    items.Add(item);
                    break;
                }
                case "BI":
                    CloseRun();
                    CloseDraw();
                    backs.Add((oi, Bounds(new[] { new Point(0, 0), new Point(1, 0), new Point(0, 1), new Point(1, 1) }.Select(gs.Ctm.Transform)), double.NaN));
                    break;
            }
        }
        CloseRun();
        CloseDraw();
        MarkFlow(items, firstItem);
        BuildLines(map, index, Unicode, InkCorners, styles, OffPage, Centered, Behind, lines);

        // annotations
        if (PdfTextScanner.Resolve(page.Elements["/Annots"]) is PdfArray annots)
            for (int a = 0; a < annots.Elements.Count; a++)
            {
                if (PdfTextScanner.Resolve(annots.Elements[a]) is not PdfDictionary annot) continue;
                var subtype = annot.Elements.GetName("/Subtype");
                var rect = Rect.Empty;
                if (PdfTextScanner.Resolve(annot.Elements["/Rect"]) is PdfArray ra && ra.Elements.Count == 4)
                    rect = new Rect(new Point(Number(ra.Elements[0]), Number(ra.Elements[1])), new Point(Number(ra.Elements[2]), Number(ra.Elements[3])));
                var hit = new WatermarkHit { Page = index, Annot = a, Bounds = rect };
                var contents = Clean(annot.Elements.GetString("/Contents") ?? "");
                var ocg = Ocg(annot.Elements["/OC"]);
                if (ocg.Watermark) items.Add(new Item { Key = "ocg:" + ocg.Object, Kind = WatermarkKind.Layer, Hit = hit, Label = ocg.Name, OcgObject = ocg.Object, Text = contents });
                else if (subtype == "/Watermark") items.Add(new Item { Key = "a:watermark", Kind = WatermarkKind.Annotation, Hit = hit, Text = contents });
                else if (subtype == "/Stamp")
                {
                    var name = (annot.Elements.GetName("/Name") ?? "").TrimStart('/');
                    items.Add(new Item { Key = "a:stamp:" + name, Kind = WatermarkKind.Stamp, Hit = hit, Label = name, Text = contents });
                }
                // a text box with the same text (digits aside) on several pages: listed when it is on 2 or more (Group)
                else if (subtype == "/FreeText" && contents.Length > 0)
                    items.Add(new Item { Key = "a:freetext:" + Normalize(contents), Kind = WatermarkKind.TextBox, Hit = hit, Text = contents });
            }
    }

    /// <summary>Whether a BDC opens a watermark section: (group key, kind, layer name, layer object), key null when not.
    /// A header / footer section (/Artifact with /Type /Pagination or /Subtype /Header or /Footer, 14.8.2.2) comes back
    /// as kind HeaderFooter with the key "top", "bottom" or null (not said).</summary>
    private static (string, WatermarkKind, string, int) MarkedWatermark(ContentOp op, PdfDictionary resources)
    {
        if (op.Operands.Count < 2 || op.Operands[0] is not ContentName tag) return (null, 0, null, 0);
        var props = op.Operands[1];
        if (props is ContentDict inline)
        {
            if (Regex.IsMatch(inline.Raw, @"/Subtype\s*/Watermark\b")) return ("mc:watermark", WatermarkKind.Tagged, null, 0);
            if (tag.Name == "Artifact")
            {
                var sub = Regex.Match(inline.Raw, @"/Subtype\s*/(Header|Footer)\b");
                if (sub.Success) return (sub.Groups[1].Value == "Header" ? "top" : "bottom", WatermarkKind.HeaderFooter, null, 0);
                if (Regex.IsMatch(inline.Raw, @"/Type\s*/Pagination\b")) return (null, WatermarkKind.HeaderFooter, null, 0);
            }
            return (null, 0, null, 0);
        }
        if (props is not ContentName pn) return (null, 0, null, 0);
        var entry = Resource(resources, "/Properties", pn.Name);
        if (entry == null) return (null, 0, null, 0);
        if (tag.Name == "OC")
        {
            var ocg = Ocg(ResourceItem(resources, "/Properties", pn.Name));
            return ocg.Watermark ? ("ocg:" + ocg.Object, WatermarkKind.Layer, ocg.Name, ocg.Object) : (null, 0, null, 0);
        }
        var subtype = entry.Elements.GetName("/Subtype");
        if (subtype == "/Watermark") return ("mc:watermark", WatermarkKind.Tagged, null, 0);
        if (tag.Name == "Artifact")
        {
            if (subtype is "/Header" or "/Footer") return (subtype == "/Header" ? "top" : "bottom", WatermarkKind.HeaderFooter, null, 0);
            if (entry.Elements.GetName("/Type") == "/Pagination") return (null, WatermarkKind.HeaderFooter, null, 0);
        }
        return (null, 0, null, 0);
    }

    /// <summary>An /OC entry (group or membership dictionary): its watermark group's object number and name.</summary>
    private static (bool Watermark, int Object, string Name) Ocg(PdfItem item)
    {
        var obj = item is PdfReference r ? r.ObjectNumber : 0;
        if (PdfTextScanner.Resolve(item) is not PdfDictionary d) return (false, 0, null);
        if (d.Elements.GetName("/Type") == "/OCMD")
        {
            var groups = PdfTextScanner.Resolve(d.Elements["/OCGs"]);
            var list = groups is PdfArray a ? a.Elements.ToList() : groups != null ? new List<PdfItem> { d.Elements["/OCGs"] } : new List<PdfItem>();
            foreach (var g in list)
                if (Ocg(g) is { Watermark: true } hit) return hit;
            return (false, 0, null);
        }
        var name = d.Elements.GetString("/Name") ?? "";
        bool usage = PdfTextScanner.Resolve(d.Elements["/Usage"]) is PdfDictionary u && HasName(u, "/Watermark", 0);
        return (usage || LayerName.IsMatch(name), obj, name);
    }

    private static bool HasName(PdfItem item, string name, int depth)
    {
        if (depth > 4) return false;
        switch (PdfTextScanner.Resolve(item))
        {
            case PdfName n: return n.Value == name;
            case PdfDictionary d: return d.Elements.Keys.Any(k => k == name) || d.Elements.Values.Any(v => HasName(v, name, depth + 1));
            case PdfArray a: return a.Elements.Any(v => HasName(v, name, depth + 1));
            default: return false;
        }
    }

    /// <summary>The lowest opacity a form's graphics states set, and whether every colour it fills with is light.</summary>
    private static (double Alpha, bool Light) FormLook(PdfDictionary form, int depth)
    {
        double alpha = 1;
        bool light = false;
        try
        {
            var res = PdfTextScanner.Resolve(form.Elements["/Resources"]) as PdfDictionary;
            if (PdfTextScanner.Resolve(res?.Elements["/ExtGState"]) is PdfDictionary states)
                foreach (var v in states.Elements.Values)
                    if (PdfTextScanner.Resolve(v) is PdfDictionary st)
                    {
                        if (st.Elements.ContainsKey("/ca")) alpha = Math.Min(alpha, Number(st.Elements["/ca"]));
                        if (st.Elements.ContainsKey("/CA")) alpha = Math.Min(alpha, Number(st.Elements["/CA"]));
                    }
            var ops = PdfContentLexer.Parse(form.Stream?.UnfilteredValue ?? Array.Empty<byte>());
            var colours = new List<double>();
            foreach (var op in ops)
            {
                switch (op.Op)
                {
                    case "g": colours.Add(op.Num(0)); break;
                    case "rg": colours.Add(Luminance(op.Num(0), op.Num(1), op.Num(2))); break;
                    case "k": colours.Add(Cmyk(op.Num(0), op.Num(1), op.Num(2), op.Num(3))); break;
                    case "sc" or "scn" when op.Operands.Count is 1 or 3 && op.Operands.All(o => o is double):
                        colours.Add(op.Operands.Count == 1 ? op.Num(0) : Luminance(op.Num(0), op.Num(1), op.Num(2)));
                        break;
                    case "Do" when depth < 3 && op.Operands.Count > 0 && op.Operands[0] is ContentName xn && Resource(res, "/XObject", xn.Name) is PdfDictionary inner
                                   && inner.Elements.GetName("/Subtype") == "/Form":
                        var (a, _) = FormLook(inner, depth + 1);
                        alpha = Math.Min(alpha, a);
                        break;
                }
            }
            light = colours.Count > 0 && colours.All(c => c >= 0.6 && c < 0.995);
        }
        catch (Exception) { }
        return (alpha, light);
    }

    private static void Group(WatermarkScan scan, List<Item> items)
    {
        int total = Math.Max(1, scan.PageCount);
        // headers and footers first: items of a tagged header / footer section, and untagged text in the top / bottom band
        // whose height and style recur on at least half of the pages (2 or more), whatever it says (a section title, a page
        // number). Each band becomes one candidate for the whole document. Big or watermark-like things stay what they are.
        bool HeaderLike(Item i) => !Visual(i) && i.Size < 36 && !(i.Kind is WatermarkKind.Picture or WatermarkKind.Drawing && i.Area >= 0.12);
        if (total >= 2)
        {
            int need = Math.Max(2, (int)Math.Ceiling(total * 0.5));
            var recurring = items.Where(i => i.BandKey != null).GroupBy(i => i.BandKey)
                                 .Where(g => g.Select(i => i.Hit.Page).Distinct().Count() >= need).Select(g => g.Key).ToHashSet();
            foreach (var i in items)
                if (i.BandKey != null && recurring.Contains(i.BandKey) && HeaderLike(i)) { i.Kind = WatermarkKind.HeaderFooter; i.Key = "hf:" + i.Band; }
        }
        foreach (var i in items)
            if (i.HfTagged && i.Kind is WatermarkKind.Text or WatermarkKind.Picture or WatermarkKind.Drawing && HeaderLike(i))
            {
                i.Kind = WatermarkKind.HeaderFooter;
                i.Key = "hf:" + i.Band;
            }

        var other = new List<WatermarkCandidate>();
        foreach (var g in items.GroupBy(i => i.Key))
        {
            var list = g.ToList();
            var first = list[0];
            var c = new WatermarkCandidate { Key = g.Key, Kind = first.Kind, Hits = list.Select(i => i.Hit).ToList(), OcgObject = first.OcgObject };
            c.Text = list.Select(i => i.Text).FirstOrDefault(t => t.Length > 0) ?? "";
            var pages = c.Hits.Select(h => h.Page).Distinct().Count();
            bool repeated = total >= 2 && pages >= Math.Max(2, Math.Ceiling(total * 0.6));
            var reasons = new List<string>();
            bool keyword = Words.IsMatch(c.Text);
            bool listed = true;
            switch (first.Kind)
            {
                case WatermarkKind.Tagged:
                    c.Description = "Watermark tagged by the PDF's creator" + (c.Text.Length > 0 ? ": " + Quote(c.Text) : "");
                    reasons.Add("marked as a watermark in the file");
                    c.Score = 10;
                    c.Recommended = true;
                    break;
                case WatermarkKind.Layer:
                    c.Description = $"Watermark layer \"{(string.IsNullOrWhiteSpace(first.Label) ? "Watermark" : first.Label)}\"" + (c.Text.Length > 0 ? ": " + Quote(c.Text) : "");
                    reasons.Add("an optional content layer for watermarks");
                    c.Score = 10;
                    c.Recommended = true;
                    break;
                case WatermarkKind.Annotation:
                    c.Description = "Watermark annotation" + (c.Text.Length > 0 ? ": " + Quote(c.Text) : "");
                    reasons.Add("a watermark annotation");
                    c.Score = 10;
                    c.Recommended = true;
                    break;
                case WatermarkKind.Stamp:
                    c.Description = "Stamp" + (string.IsNullOrEmpty(first.Label) ? "" : $" \"{first.Label}\"") + (c.Text.Length > 0 ? ": " + Quote(c.Text) : "");
                    reasons.Add("a stamp annotation (check it only if it is a watermark)");
                    c.Score = ListScore;
                    break;
                case WatermarkKind.TextBox:
                    c.Description = "Text box annotation" + (c.Text.Length > 0 ? ": " + Quote(c.Text) : "");
                    reasons.Add("less likely");
                    reasons.Add($"a text box annotation on {pages} of {total} pages");
                    c.Score = ListScore;
                    c.LessLikely = true;
                    listed = pages >= 2;
                    break;
                case WatermarkKind.HeaderFooter:
                {
                    bool header = g.Key == "hf:top";
                    // a sample: what it says on the first page it is on, top to bottom, left to right
                    string PageText(IEnumerable<Item> on) => Clean(string.Join("   ", on.Where(i => i.Text.Length > 0)
                        .OrderByDescending(i => Math.Round(i.Hit.Bounds.Y / 4)).ThenBy(i => i.Hit.Bounds.X).Select(i => i.Text)));
                    var byPage = list.GroupBy(i => i.Hit.Page).OrderBy(p => p.Key).ToList();
                    c.Text = PageText(byPage[0]);
                    bool varies = byPage.Select(p => Normalize(PageText(p))).Distinct().Count() > 1;
                    var sample = Regex.Replace(c.Text, @"\d+", "#");
                    c.Description = (header ? "Header" : "Footer") + (sample.Length > 0 ? ": " + Quote(sample) : " (graphics)");
                    c.Band = header ? "top" : "bottom";
                    if (list.Any(i => i.HfTagged)) reasons.Add($"marked as a page {(header ? "header" : "footer")} in the file");
                    reasons.Add((header ? "at the top of " : "at the bottom of ") + (pages == total ? (total == 1 ? "the page" : "every page") : $"{pages} of {total} pages"));
                    if (varies) reasons.Add("the text changes from page to page");
                    reasons.Add("check it to remove it from every page");
                    c.Score = ListScore + 1;
                    break;
                }
                default:
                {
                    // the typical occurrence: the most common angle and size
                    double angle = Median(list.Select(i => i.Angle)), size = Median(list.Select(i => i.Size));
                    double alpha = list.Min(i => i.Alpha), area = Median(list.Select(i => i.Area));
                    bool light = list.All(i => i.Light), outline = list.All(i => i.Outline), centered = list.Count(i => i.Centered) * 2 >= list.Count;
                    var sig = Signals(first.Kind, c.Text.Length > 0, angle, size, alpha, light, outline, centered, area, keyword, repeated, pages, total, reasons);
                    bool rotated = sig.Rotated, diagonal = sig.Diagonal, transparent = sig.Transparent;
                    int s = sig.Score;
                    bool graphic = first.Kind is WatermarkKind.Picture or WatermarkKind.Drawing;
                    // a heading or body line in the page's flow (other lines right above / below it), upright, opaque and dark:
                    // size, wording and centring alone don't make it a watermark
                    bool look = sig.Look;
                    if (first.Kind == WatermarkKind.Text && !look && list.Count(i => i.InFlow) * 2 > list.Count) s -= 3;
                    c.Score = s;
                    bool strong = look;
                    bool repeatedOrTelling = repeated || light || transparent || keyword || outline;
                    // pictures and drawings: not small ones (icons, logos) unless they say so; drawings also only when see-through
                    // or diagonal (a light page background or a table shading on every page isn't a watermark)
                    if (graphic && area < 0.04 && !diagonal && !keyword) strong = false;
                    if (first.Kind == WatermarkKind.Drawing && !transparent && !diagonal) strong = false;
                    c.Recommended = s >= RecommendScore && strong && repeatedOrTelling;
                    // in a document of several pages, something on only one or a few of them is listed only when it looks
                    // like a watermark (otherwise every heading or picture that differs from page to page would be offered)
                    listed = total < 2 || repeated || look || rotated;
                    c.Description = first.Kind switch
                    {
                        WatermarkKind.Text => "Text " + Quote(c.Text),
                        WatermarkKind.Drawing => "Drawing",
                        _ => (first.IsImage ? "Picture" : "Graphic") + (c.Text.Length > 0 ? " with the text " + Quote(c.Text) : ""),
                    };
                    break;
                }
            }
            // nothing is ticked by default: the likely watermarks are listed first and say so
            if (c.Recommended) reasons.Insert(0, "likely watermark");
            c.Reasons = string.Join(", ", reasons);
            c.Hidden = list.Aggregate(~WatermarkHidden.None, (h, i) => h & i.Hide) & ~WatermarkHidden.Background;
            scan.All.Add(c);
            if (c.Kind == WatermarkKind.TextBox && !listed) continue;
            // a picture or drawing repeated on 2 or more pages, or one that can't be seen, is listed even when it scores low
            // (after the rest, "less likely"); text like that is listed from its lines (WatermarkScan.ListLineGroups)
            if ((c.Score < ListScore || !listed) && c.Kind is WatermarkKind.Picture or WatermarkKind.Drawing && (pages >= 2 || c.Hidden != WatermarkHidden.None))
            {
                c.LessLikely = c.Hidden == WatermarkHidden.None;
                c.Reasons = (c.LessLikely ? "less likely" : "hidden from view") + (c.Reasons.Length > 0 ? ", " + c.Reasons : "");
                other.Add(c);
                continue;
            }
            if (c.Score < ListScore) continue;
            if (!listed) { scan.Hidden++; continue; }
            if (c.Recommended || c.Kind != WatermarkKind.Text && c.Kind != WatermarkKind.Picture && c.Kind != WatermarkKind.Drawing) scan.Candidates.Add(c);
            else other.Add(c);
        }
        // the less certain ones: the strongest MaxOther
        other.Sort((x, y) => y.Score != x.Score ? y.Score.CompareTo(x.Score) : y.Hits.Count.CompareTo(x.Hits.Count));
        if (other.Count > MaxOther) { scan.Hidden += other.Count - MaxOther; other.RemoveRange(MaxOther, other.Count - MaxOther); }
        scan.Candidates.AddRange(other);
        Sort(scan.Candidates);
        JoinGraphicText(scan);
    }

    /// <summary>The listing's order: the likely watermarks, the headers and footers (header first), then the rest by score.</summary>
    internal static void Sort(List<WatermarkCandidate> candidates)
    {
        int Rank(WatermarkCandidate c) => c.Recommended ? 0 : c.Kind == WatermarkKind.HeaderFooter ? 1 : 2;
        candidates.Sort((x, y) => Rank(x) != Rank(y) ? Rank(x).CompareTo(Rank(y))
                                  : x.Kind == WatermarkKind.HeaderFooter && y.Kind == WatermarkKind.HeaderFooter ? string.CompareOrdinal(y.Key, x.Key) // header, then footer
                                  : y.Score != x.Score ? y.Score.CompareTo(x.Score)
                                  : x.Pages.Count == 0 || y.Pages.Count == 0 ? y.Pages.Count.CompareTo(x.Pages.Count) : x.Pages.Min.CompareTo(y.Pages.Min));
    }

    /// <summary>A line that looks like a watermark whatever it says: diagonal, see-through or outlined.</summary>
    internal static bool WatermarkLook(WatermarkTextLine l) => Diagonal(l.Angle) || l.Alpha < 0.95 || l.Tr is 1 or 2 or 5 or 6;

    /// <summary>Text drawn over or inside a listed picture / drawing (not a big background one) on every page it is on -
    /// a logo with its name, text in a drawn box or over an image - becomes part of that graphic: one item, removed together.</summary>
    private static void JoinGraphicText(WatermarkScan scan)
    {
        var graphics = scan.Candidates.Where(c => c.Kind is WatermarkKind.Picture or WatermarkKind.Drawing).ToList();
        if (graphics.Count == 0) return;
        bool Small(WatermarkHit h) => !h.Bounds.IsEmpty && h.Page < scan.PageBoxes.Count
                                      && h.Bounds.Width * h.Bounds.Height <= scan.PageBoxes[h.Page].Width * scan.PageBoxes[h.Page].Height * 0.5;
        foreach (var t in scan.All.Where(c => c.Kind == WatermarkKind.Text && !c.Recommended).ToList())
        {
            if (t.Hits.Count == 0 || t.Hits.Any(h => h.Bounds.IsEmpty)) continue;
            var g = graphics.FirstOrDefault(g => t.Hits.All(th => g.Hits.Any(gh => gh.Page == th.Page && gh.Ops.Count + gh.Ranges.Count > 0 && Small(gh) && Covers(gh.Bounds, th.Bounds))));
            if (g == null) continue;
            g.Hits.AddRange(t.Hits);
            g.Text = Clean(g.Text + " " + t.Text);
            g.Description = (g.Kind == WatermarkKind.Drawing ? "Drawing" : g.Description.StartsWith("Picture") ? "Picture" : "Graphic") + " with the text " + Quote(g.Text);
            if (!g.Reasons.Contains("with its text")) g.Reasons += (g.Reasons.Length > 0 ? ", " : "") + "with its text";
            scan.Candidates.Remove(t);
            scan.All.Remove(t);
        }
    }

    /// <summary>At least half of the text's box is inside the graphic's box.</summary>
    private static bool Covers(Rect graphic, Rect text)
    {
        var i = Rect.Intersect(graphic, text);
        return !i.IsEmpty && i.Width * i.Height >= Math.Max(0.01, text.Width * text.Height) * 0.5;
    }

    /// <summary>A description's quote of the text: very long text ends with "..." (the dialog's tooltip shows all of it).</summary>
    private static string Quote(string s) => s.Length > 300 ? "\"" + s[..297].TrimEnd() + "...\"" : "\"" + s + "\"";

    /// <summary>The dialog section a candidate is listed in: headers (everything in the top band of the pages) and footers
    /// (the bottom band); graphics (pictures, drawings, stamps and other annotations, also with the text drawn over them);
    /// the rest of the text (body text). A search result: where most of its lines are (WatermarkScan.Search: Home).</summary>
    public static WatermarkCategory Category(WatermarkScan scan, WatermarkCandidate c)
    {
        if (c.IsSearchResult || c.FromLines) return c.Home;
        if (c.Kind == WatermarkKind.HeaderFooter)
            return c.Band == "bottom" || c.Band == null && c.Description?.StartsWith("Footer") == true ? WatermarkCategory.Footers : WatermarkCategory.Headers;
        string band = null;
        foreach (var h in c.Hits)
        {
            if (h.Bounds.IsEmpty || scan == null || h.Page >= scan.PageBoxes.Count) { band = null; break; }
            var b = Band(scan.PageBoxes[h.Page], h.Bounds);
            if (b == null || band != null && band != b) { band = null; break; }
            band = b;
        }
        if (band == "top") return WatermarkCategory.Headers;
        if (band == "bottom") return WatermarkCategory.Footers;
        return c.Kind == WatermarkKind.Text ? WatermarkCategory.Body : WatermarkCategory.Graphics;
    }

    /// <summary>"top" / "bottom" when an area is fully inside the top / bottom band of a page (BandFraction), else null.</summary>
    internal static string Band(Rect box, Rect bounds)
    {
        var lim = box.Height * BandFraction;
        return bounds.Y >= box.Bottom - lim ? "top" : bounds.Bottom <= box.Top + lim ? "bottom" : null;
    }

    private static Rect PageRect(PdfPage page)
    {
        var media = page.MediaBox;
        var pageRect = new Rect(Math.Min(media.X1, media.X2), Math.Min(media.Y1, media.Y2), Math.Abs(media.Width), Math.Abs(media.Height));
        return pageRect.Width <= 0 || pageRect.Height <= 0 ? new Rect(0, 0, 612, 792) : pageRect;
    }

    /// <summary>The visible box: the page's /CropBox within its media box (8.7.1 / 14.11.2; the media box without one).</summary>
    private static Rect ViewRect(PdfPage page)
    {
        var media = PageRect(page);
        if (PdfTextScanner.Resolve(page.Elements["/CropBox"]) is PdfArray a && a.Elements.Count == 4)
        {
            var crop = new Rect(new Point(Number(a.Elements[0]), Number(a.Elements[1])), new Point(Number(a.Elements[2]), Number(a.Elements[3])));
            var i = Rect.Intersect(crop, media);
            if (!i.IsEmpty && i.Width > 1 && i.Height > 1) return i;
        }
        return media;
    }

    /// <summary>The page's /Rotate as 0, 90, 180 or 270.</summary>
    private static int PageRotation(PdfPage page)
    {
        var r = PdfTextScanner.Resolve(page.Elements["/Rotate"]) is { } item ? (int)Math.Round(Number(item)) : 0;
        r = ((r % 360) + 360) % 360;
        return (int)(Math.Round(r / 90.0) * 90) % 360;
    }

    /// <summary>The look of a group (or a search result): its score, the reasons ("diagonal (45°)", "on every page") added to
    /// reasons, and whether it looks like a watermark (diagonal, see-through, outlined, light and large).</summary>
    private static (int Score, bool Look, bool Diagonal, bool Transparent, bool Rotated) Signals(WatermarkKind kind, bool hasText, double angle, double size, double alpha,
        bool light, bool outline, bool centered, double area, bool keyword, bool repeated, int pages, int total, List<string> reasons)
    {
        var a = Math.Abs(((angle % 180) + 180) % 180);
        bool diagonal = Diagonal(angle);
        bool vertical = Math.Abs(a - 90) < 15;
        bool transparent = alpha < 0.95;
        bool rotated = false;
        int s = 0;
        if (diagonal) { s += 3; reasons.Add($"diagonal ({Math.Round(angle)}°)"); }
        else if (vertical && (kind == WatermarkKind.Text || hasText)) { s += 1; reasons.Add("vertical"); }
        else if (kind == WatermarkKind.Picture && Math.Abs(a) > 1 && Math.Abs(a - 90) > 1 && Math.Abs(a - 180) > 1) { s += 2; reasons.Add("rotated"); rotated = true; }
        if (transparent) { s += 3; reasons.Add($"semi-transparent ({Math.Round(alpha * 100)}%)"); }
        if (light) { s += 2; reasons.Add("light colour"); }
        if (outline) { s += 2; reasons.Add("outlined"); }
        if (size >= 40) { s += 2; reasons.Add($"{Math.Round(size)} pt"); }
        else if (size >= 24) { s += 1; reasons.Add($"{Math.Round(size)} pt"); }
        if (kind is WatermarkKind.Picture or WatermarkKind.Drawing)
        {
            if (area >= 0.25) { s += 2; reasons.Add("large"); }
            else if (area >= 0.08) s += 1;
        }
        if (keyword) { s += 2; reasons.Add("watermark wording"); }
        if (centered) { s += 1; reasons.Add("centred on the page"); }
        if (repeated) { s += 2; reasons.Add(pages == total ? "on every page" : $"on {pages} of {total} pages"); }
        bool look = diagonal || transparent || outline || light && (size >= 24 || area >= 0.08);
        return (s, look, diagonal, transparent, rotated);
    }

    /// <summary>The key a line of text no listed item draws is grouped by: as CloseRun groups text items (by its text with
    /// digits ignored, angle and size; a watermark-like line by its look and place), invisible lines apart.</summary>
    internal static string LineKey(WatermarkTextLine l)
    {
        var r = l.Bounds;
        bool outline = l.Tr is 1 or 2 or 5 or 6;
        var key = Diagonal(l.Angle) || l.Alpha < 0.95 || outline
            ? "tv:" + Math.Round(l.Angle / 5) * 5 + "|" + Math.Round(l.Size) + "|" + Math.Round((l.LumKnown ? l.Luminance : 0) * 20) + "|" + Math.Round(l.Alpha * 20) + "|" + l.Tr
              + "|" + Math.Round((r.X + r.Width / 2) / 8) + "," + Math.Round((r.Y + r.Height / 2) / 8)
            : "t:" + Normalize(l.Text) + "|" + Math.Round(l.Angle / 5) * 5 + "|" + Math.Round(l.Size);
        return key + (l.Hidden != WatermarkHidden.None ? "|hidden" : "");
    }

    /// <summary>A search group's signals (as a listed text item's, from its lines), "likely watermark" when it scores like
    /// one, and its Hidden reasons (those true of all its lines).</summary>
    internal static void SearchSignals(WatermarkScan scan, WatermarkCandidate c, List<WatermarkTextLine> lines)
    {
        int total = Math.Max(1, scan.PageCount);
        int pages = c.Hits.Select(h => h.Page).Distinct().Count();
        bool repeated = total >= 2 && pages >= Math.Max(2, Math.Ceiling(total * 0.6));
        double angle = Median(lines.Select(l => l.Angle)), size = Median(lines.Select(l => l.Size)), alpha = lines.Min(l => l.Alpha);
        bool light = lines.All(l => l.LumKnown && l.Luminance >= 0.6), outline = lines.All(l => l.Tr is 1 or 2 or 5 or 6);
        bool centered = lines.Count(l => l.Centered) * 2 >= lines.Count;
        bool keyword = Words.IsMatch(c.Text);
        var reasons = new List<string>();
        var sig = Signals(WatermarkKind.Text, true, angle, size, alpha, light, outline, centered, 0, keyword, repeated, pages, total, reasons);
        if (!reasons.Any(r => r.EndsWith(" pt"))) reasons.Add($"{(size >= 10 ? Math.Round(size) : Math.Round(size, 1))} pt");
        if (sig.Score >= RecommendScore && sig.Look && (repeated || light || sig.Transparent || keyword || outline)) reasons.Insert(0, "likely watermark");
        reasons.Add("found by search");
        c.Score = sig.Score;
        c.Reasons = string.Join(", ", reasons);
        c.Hidden = lines.Aggregate(~WatermarkHidden.None, (h, l) => h & l.Hidden);
    }

    /// <summary>"invisible text (render mode 3), tiny text (under 1.5 pt)" (empty for None).</summary>
    public static string DescribeHidden(WatermarkHidden h)
    {
        var parts = new List<string>();
        if (h.HasFlag(WatermarkHidden.RenderMode)) parts.Add("invisible text (render mode 3)");
        if (h.HasFlag(WatermarkHidden.ClipOnly)) parts.Add("clipping-only text (render mode 7)");
        if (h.HasFlag(WatermarkHidden.Transparent)) parts.Add("fully transparent");
        if (h.HasFlag(WatermarkHidden.Tiny)) parts.Add("tiny text (under 1.5 pt)");
        if (h.HasFlag(WatermarkHidden.OffPage)) parts.Add("outside the visible page");
        if (h.HasFlag(WatermarkHidden.Background)) parts.Add("same colour as what is behind it (e.g. white on white)");
        return string.Join(", ", parts);
    }

    /// <summary>A font's cap height, x-height and descent from its /FontDescriptor (a Type 0 font: its descendant's), in
    /// fractions of the em; typical values for what is missing or implausible (and for Type 3 fonts).</summary>
    private static FontLook FontMetrics(PdfDictionary resources, PdfFontInfo font)
    {
        var look = FontLook.Default;
        try
        {
            if (font.Type3 || string.IsNullOrEmpty(font.ResourceName)) return look;
            var name = font.ResourceName.TrimStart('/');
            if (Resource(resources, "/Font", name) is not PdfDictionary f) return look;
            if (f.Elements.GetName("/Subtype") == "/Type0" && PdfTextScanner.Resolve(f.Elements["/DescendantFonts"]) is PdfArray df && df.Elements.Count > 0
                && PdfTextScanner.Resolve(df.Elements[0]) is PdfDictionary d0) f = d0;
            if (PdfTextScanner.Resolve(f.Elements["/FontDescriptor"]) is not PdfDictionary fd) return look;
            double Get(string key) => fd.Elements.ContainsKey(key) ? Number(fd.Elements[key]) / 1000 : double.NaN;
            double cap = Get("/CapHeight"), xh = Get("/XHeight"), desc = Get("/Descent"), asc = Get("/Ascent");
            if (!(cap is > 0.3 and < 1.2) && asc is > 0.3 and < 1.2) cap = Math.Min(asc, 0.8);
            if (!(cap is > 0.3 and < 1.2)) cap = look.Cap;
            if (!(xh is > 0.2 && xh < cap)) xh = Math.Min(look.XHeight, cap * 0.75);
            desc = desc is < -0.02 and > -0.6 ? -desc : look.Descent;
            return new FontLook(cap, xh, desc);
        }
        catch (Exception) { return look; }
    }

    private const string XHeightChars = "acemnorsuvwxz-–—~=+*<>:·•";
    private const string LowChars = ".,_";
    private const string DescenderChars = "gjpqyQ,;()[]{}|/\\@$§µçşţąęįų";

    /// <summary>The tight box of a glyph's ink in user space: as wide as its advance, from the baseline (or the descent, for
    /// characters that go below it) up to the x-height or the cap height (with a little overshoot) by character; Empty for a
    /// space; the whole em box (0.75 / -0.21) when the character isn't known.</summary>
    private static Rect TightBox(GlyphRef g, string ch, FontLook f) => TightCorners(g, ch, f) is { } c ? Bounds(c) : Rect.Empty;

    /// <summary>The corners of TightBox before they are made upright (user space); null for a space.</summary>
    private static Point[] TightCorners(GlyphRef g, string ch, FontLook f)
    {
        if (ch != null && ch.Length > 0 && ch.All(char.IsWhiteSpace)) return null;
        var w = double.IsNaN(g.W0) ? 0.5 : g.W0;
        double adv = w * g.Tfs * g.Th, top, bottom;
        if (string.IsNullOrEmpty(ch)) { top = 0.75; bottom = -0.21; }
        else
        {
            char c = ch[0];
            bool x = XHeightChars.IndexOf(c) >= 0, low = LowChars.IndexOf(c) >= 0;
            top = low ? f.XHeight * 0.4 : x ? f.XHeight * 1.04 : c > 127 && char.IsLetter(c) ? Math.Max(f.Cap * 1.06, 0.8) : f.Cap * 1.06;
            if (c is 'b' or 'd' or 'f' or 'h' or 'k' or 'l' or 't' or 'i' or 'j') top = Math.Max(top, f.Cap * 1.06);
            bottom = DescenderChars.IndexOf(c) >= 0 ? -f.Descent : -0.02;
        }
        top = g.Rise + g.Tfs * top;
        bottom = g.Rise + g.Tfs * bottom;
        var m = g.TextToUser;
        return new[] { new Point(0, bottom), new Point(adv, bottom), new Point(0, top), new Point(adv, top) }.Select(m.Transform).ToArray();
    }

    /// <summary>A line being assembled from glyphs (BuildLines).</summary>
    private sealed class LineBuild
    {
        public double Angle, Size;
        public Point Start, End;
        public StringBuilder Text = new();
        public List<GlyphRef> Glyphs = new();
    }

    /// <summary>Whether a glyph starting at start continues a line ending at end: on the same baseline (within a third of
    /// an em) and at most 2.5 em further along (or a little back: kerning, overlapping glyphs). along: the gap.</summary>
    private static bool Continues(Point end, Point start, double angle, double size, out double along)
    {
        double rad = angle * Math.PI / 180;
        var d = start - end;
        along = d.X * Math.Cos(rad) + d.Y * Math.Sin(rad);
        double across = Math.Abs(d.Y * Math.Cos(rad) - d.X * Math.Sin(rad));
        return across <= size * 0.35 && along >= -size * 0.6 && along <= size * 2.5;
    }

    private static void AppendText(LineBuild l, string text, bool gap)
    {
        if (text.Length == 0) return;
        if (gap && l.Text.Length > 0 && !char.IsWhiteSpace(l.Text[^1]) && !char.IsWhiteSpace(text[0])) l.Text.Append(' ');
        l.Text.Append(text);
    }

    /// <summary>Assembles the page's glyphs (page content; text inside forms is drawn by their Do and left out) into lines:
    /// glyph after glyph in content order while the next one continues the line (Continues); then pieces of a line drawn by
    /// separate operators or text objects (also out of order) are joined when one starts where another ends. A space is put
    /// where the gap between two glyphs is wider than a fifth of an em.</summary>
    private static void BuildLines(PageGlyphMap map, int page, Func<GlyphRef, string> unicode, Func<GlyphRef, Point[]> ink,
                                   Dictionary<int, (double Alpha, double Lum, bool Known)> styles, Func<Rect, bool> offPage, Func<Rect, bool> centered,
                                   Func<int, Rect, double> behind, List<WatermarkTextLine> lines)
    {
        var pieces = new List<LineBuild>();
        LineBuild cur = null;
        foreach (var g in map.Glyphs)
        {
            if (g.OpIndex < 0 || g.FormDepth > 0 || g.Tfs == 0) continue;
            var m = g.TextToUser;
            double size = Math.Abs(g.Tfs) * Math.Sqrt(m.M21 * m.M21 + m.M22 * m.M22);
            if (!(size > 0) || double.IsInfinity(size)) continue;
            double angle = Angle(m);
            var w = double.IsNaN(g.W0) ? 0.5 : g.W0;
            double adv = (w * g.Tfs + g.Tc + (g.WordSpace ? g.Tw : 0)) * g.Th;
            var start = g.Origin;
            var end = m.Transform(new Point(adv, g.Rise));
            double along = 0;
            if (cur != null && (Math.Abs(angle - cur.Angle) > 2 || !Continues(cur.End, start, angle, Math.Max(size, cur.Size), out along))) cur = null;
            var text = unicode(g) ?? "";
            if (cur == null)
            {
                cur = new LineBuild { Angle = angle, Size = size, Start = start };
                pieces.Add(cur);
                cur.Text.Append(text);
            }
            else AppendText(cur, text, along > Math.Max(size, cur.Size) * 0.2);
            cur.Size = Math.Max(cur.Size, size);
            cur.End = end;
            cur.Glyphs.Add(g);
        }
        // join pieces: one that starts where a line ends goes after it, one that ends where a line starts goes before it
        var built = new List<LineBuild>();
        foreach (var piece in pieces)
        {
            LineBuild into = null;
            bool after = true;
            double along = 0;
            if (pieces.Count <= 4000)
                for (int k = built.Count - 1; k >= 0 && into == null; k--)
                {
                    var l = built[k];
                    if (Math.Abs(l.Angle - piece.Angle) > 2) continue;
                    var size = Math.Max(l.Size, piece.Size);
                    if (Continues(l.End, piece.Start, l.Angle, size, out along)) { into = l; after = true; }
                    else if (Continues(piece.End, l.Start, l.Angle, size, out along)) { into = l; after = false; }
                }
            if (into == null) { built.Add(piece); continue; }
            bool gap = along > Math.Max(into.Size, piece.Size) * 0.2;
            if (after)
            {
                AppendText(into, piece.Text.ToString(), gap);
                into.End = piece.End;
                into.Glyphs.AddRange(piece.Glyphs);
            }
            else
            {
                var rest = into.Text.ToString();
                into.Text.Clear().Append(piece.Text);
                AppendText(into, rest, gap);
                into.Start = piece.Start;
                into.Glyphs.InsertRange(0, piece.Glyphs);
            }
            into.Size = Math.Max(into.Size, piece.Size);
        }
        foreach (var l in built)
        {
            var text = Clean(l.Text.ToString());
            if (text.Length == 0) continue;
            var first = l.Glyphs[0];
            var line = new WatermarkTextLine { Page = page, Text = text, Angle = l.Angle, Size = l.Size, Tr = first.Tr };
            var corners = new List<Point>();
            foreach (var g in l.Glyphs)
            {
                if (!line.Glyphs.TryGetValue(g.OpIndex, out var set)) { line.Glyphs[g.OpIndex] = set = new HashSet<int>(); line.Ops.Add(g.OpIndex); }
                set.Add(g.Index);
                line.Bounds.Union(GlyphBox(g));
                if (ink(g) is { } c) { corners.AddRange(c); line.Outline.Union(Bounds(c)); }
            }
            line.Quad = WatermarkQuad.Around(corners, l.Angle);
            if (styles.TryGetValue(first.OpIndex, out var st)) { line.Alpha = st.Alpha; line.Luminance = st.Lum; line.LumKnown = st.Known; }
            line.Centered = centered(line.Bounds);
            // can't be seen: invisible render modes, no opacity, tiny, outside the crop box
            if (l.Glyphs.All(g => g.Tr is 3 or 7)) line.Hidden |= l.Glyphs.Any(g => g.Tr == 3) ? WatermarkHidden.RenderMode : WatermarkHidden.ClipOnly;
            if (line.Alpha < 0.05) line.Hidden |= WatermarkHidden.Transparent;
            if (line.Size < 1.5) line.Hidden |= WatermarkHidden.Tiny;
            if (offPage(line.Bounds)) line.Hidden |= WatermarkHidden.OffPage;
            // filled text in the colour of the plain rectangle (or the white page) right behind it
            if (line.Hidden == WatermarkHidden.None && line.Tr is 0 or 4 && line.Alpha >= 0.95)
            {
                var back = line.LumKnown ? behind(line.Ops.Min(), line.Outline.IsEmpty ? line.Bounds : line.Outline) : double.NaN;
                if (double.IsNaN(back)) line.BehindUnknown = true;
                else if (Math.Abs(back - line.Luminance) < 0.03) line.Hidden |= WatermarkHidden.Background;
            }
            lines.Add(line);
        }
    }

    #endregion

    #region Remove

    /// <summary>The PDF with the chosen candidates removed from the pages in scope (null = all pages). removed: the items
    /// taken out; warning: what couldn't be kept (PdfEditWriter.OpenForChanges). The result keeps the PDF's protection like
    /// Save does (PdfEditWriter.SaveLikeOriginal: AES-256, open password, permission flags); a restricted file needs its owner
    /// password for that (ownerPassword, verified by the caller; without it: InvalidOperationException, nothing is written).
    /// keepProtection false: an in-memory copy for the conversion's analysis only (PdfReader.WithoutWatermarks), never saved.</summary>
    public static byte[] Remove(byte[] bytes, string password, IEnumerable<WatermarkCandidate> selected, ICollection<int> pages, out int removed, out string warning,
                                string ownerPassword = null, bool keepProtection = true)
    {
        var chosen = selected.Distinct().ToList();
        var openWith = !string.IsNullOrEmpty(ownerPassword) ? ownerPassword : password;
        var encrypted = PdfEditWriter.IsEncrypted(bytes, openWith);
        var doc = PdfEditWriter.OpenForChanges(bytes, openWith, out warning, out var rebuilt);
        if (keepProtection && encrypted && rebuilt && PdfEditWriter.HasRestrictions(bytes, openWith))
            throw new InvalidOperationException("This PDF has permission restrictions; saving it needs its owner password.");
        removed = 0;
        // the same thing chosen twice (two items sharing a hit) is removed once
        var seen = new HashSet<string>();
        foreach (var g in chosen.SelectMany(c => c.Hits).Where(h => seen.Add(h.Key)).Where(h => (pages == null || pages.Contains(h.Page)) && h.Page < doc.PageCount).GroupBy(h => h.Page))
            removed += RemoveFromPage(doc.Pages[g.Key], g.ToList());
        if (pages == null)
            foreach (var c in chosen.Where(c => c.Kind == WatermarkKind.Layer && c.OcgObject != 0)) HideLayer(doc, c.OcgObject);
        return keepProtection ? PdfEditWriter.SaveLikeOriginal(doc, bytes, password, ownerPassword, encrypted, rebuilt) : PdfEditWriter.Save(doc, password);
    }

    /// <summary>One page of an Import-mode document with the chosen candidates removed, as a one-page PDF (the dialog's preview).</summary>
    public static byte[] PreviewPage(PdfSharp.Pdf.PdfDocument import, int page, IEnumerable<WatermarkCandidate> selected)
    {
        var doc = new PdfSharp.Pdf.PdfDocument();
        var p = doc.AddPage(import.Pages[page]);
        var hits = selected.SelectMany(c => c.Hits).Where(h => h.Page == page).ToList();
        if (hits.Count > 0) RemoveFromPage(p, hits, annotsOptional: true);
        var ms = new MemoryStream();
        doc.Save(ms, false);
        return ms.ToArray();
    }

    /// <summary>Neutralises the hits' operators (see the top) and removes their annotations. Returns the hits removed.</summary>
    private static int RemoveFromPage(PdfPage page, List<WatermarkHit> hits, bool annotsOptional = false)
    {
        int count = 0;
        var content = hits.Where(h => h.Annot < 0).ToList();
        if (content.Count > 0)
        {
            var map = PdfTextScanner.Scan(page);
            var ops = map.Ops;
            var replace = new SortedDictionary<int, string>();
            var glyphsByOp = map.Glyphs.Where(g => g.OpIndex >= 0).GroupBy(g => g.OpIndex).ToDictionary(g => g.Key, g => g.ToList());
            string Pen(int oi)
            {
                var op = ops[oi];
                glyphsByOp.TryGetValue(oi, out var glyphs);
                // the line move of ' and " stays; the glyphs become kerning so the pen moves as far as they did
                var prefix = op.Op == "'" ? " T* " : op.Op == "\"" ? $" {PdfContentLexer.Num(op.Num(0))} Tw {PdfContentLexer.Num(op.Num(1))} Tc T* " : " ";
                if (glyphs == null || glyphs.Count == 0 || glyphs.Any(g => g.Tfs == 0)) return prefix;
                // a font without widths (a standard 14 font): about half an em per glyph
                var fallback = glyphs.Where(g => double.IsNaN(g.W0)).ToDictionary(g => g.Index, _ => 0.5);
                return PdfEditWriter.Replacement(op, glyphs, glyphs.Select(g => g.Index).ToHashSet(), fallback);
            }
            // text-showing operators: removed whole, or only some of their glyphs (a line found by Search that shares an
            // operator with other text); several hits on one operator add up
            var whole = new HashSet<int>();
            var some = new Dictionary<int, HashSet<int>>();
            void Show(int oi, WatermarkHit h)
            {
                if (h?.Glyphs != null && h.Glyphs.TryGetValue(oi, out var set) && glyphsByOp.TryGetValue(oi, out var gl)
                    && gl.All(g => g.Tfs != 0) && !gl.All(g => set.Contains(g.Index)))
                {
                    if (!some.TryGetValue(oi, out var acc)) some[oi] = acc = new HashSet<int>();
                    acc.UnionWith(set);
                }
                else whole.Add(oi);
            }
            foreach (var h in content)
            {
                bool any = false;
                foreach (var (first, last) in h.Ranges)
                    for (int oi = Math.Max(0, first); oi <= last && oi < ops.Count; oi++)
                    {
                        var name = ops[oi].Op;
                        if (ShowOps.Contains(name)) Show(oi, null);
                        else if (PaintOps.Contains(name)) replace[oi] = " n ";
                        else if (name is "sh" or "Do" or "BI") replace[oi] = " ";
                        any = true;
                    }
                foreach (var oi in h.Ops.Where(oi => oi >= 0 && oi < ops.Count))
                {
                    var name = ops[oi].Op;
                    if (ShowOps.Contains(name)) Show(oi, h);
                    else if (name is "Do" or "BI") replace[oi] = " ";
                    else continue;
                    any = true;
                }
                if (any) count++;
            }
            foreach (var oi in whole) replace[oi] = Pen(oi);
            foreach (var (oi, set) in some)
            {
                if (whole.Contains(oi)) continue;
                var glyphs = glyphsByOp[oi];
                if (glyphs.All(g => set.Contains(g.Index))) { replace[oi] = Pen(oi); continue; }
                var fallback = glyphs.Where(g => double.IsNaN(g.W0)).ToDictionary(g => g.Index, _ => 0.5);
                replace[oi] = PdfEditWriter.Replacement(ops[oi], glyphs, set, fallback);
            }
            if (replace.Count > 0)
            {
                var output = new MemoryStream(map.Content.Length);
                int last = 0;
                foreach (var (oi, text) in replace)
                {
                    var op = ops[oi];
                    if (op.Start < last) continue;
                    output.Write(map.Content, last, op.Start - last);
                    var b = Encoding.ASCII.GetBytes(text);
                    output.Write(b, 0, b.Length);
                    last = op.End;
                }
                output.Write(map.Content, last, map.Content.Length - last);
                PdfEditWriter.SetContent(page, output.ToArray());
                PdfEditWriter.Compress(page);
            }
        }
        var annotHits = hits.Where(h => h.Annot >= 0).Select(h => h.Annot).Distinct().OrderByDescending(a => a).ToList();
        if (annotHits.Count > 0 && PdfTextScanner.Resolve(page.Elements["/Annots"]) is PdfArray annots)
            foreach (var a in annotHits)
            {
                if (a >= annots.Elements.Count) { if (!annotsOptional) Services.Log.Warn($"Watermark annotation {a} not found on a page"); continue; }
                annots.Elements.RemoveAt(a);
                count++;
            }
        return count;
    }

    /// <summary>Switches a layer off in the default configuration (/OCProperties /D: out of /ON, into /OFF).</summary>
    private static void HideLayer(PdfSharp.Pdf.PdfDocument doc, int objectNumber)
    {
        try
        {
            if (PdfTextScanner.Resolve(doc.Internals.Catalog.Elements["/OCProperties"]) is not PdfDictionary oc) return;
            if (PdfTextScanner.Resolve(oc.Elements["/D"]) is not PdfDictionary d) return;
            var all = PdfTextScanner.Resolve(oc.Elements["/OCGs"]) as PdfArray;
            var reference = all?.Elements.OfType<PdfReference>().FirstOrDefault(r => r.ObjectNumber == objectNumber);
            if (reference == null) return;
            if (PdfTextScanner.Resolve(d.Elements["/ON"]) is PdfArray on)
                for (int i = on.Elements.Count - 1; i >= 0; i--)
                    if (on.Elements[i] is PdfReference r && r.ObjectNumber == objectNumber) on.Elements.RemoveAt(i);
            if (PdfTextScanner.Resolve(d.Elements["/OFF"]) is not PdfArray off) { off = new PdfArray(doc); d.Elements["/OFF"] = off; }
            if (!off.Elements.OfType<PdfReference>().Any(r => r.ObjectNumber == objectNumber)) off.Elements.Add(reference);
        }
        catch (Exception ex) { Services.Log.Warn("Watermark layer: " + ex.Message); }
    }

    #endregion

    #region Helpers

    /// <summary>"1-3, 5" style page list (1-based) of 0-based pages.</summary>
    public static string PageList(IEnumerable<int> pages)
    {
        var list = pages.Distinct().OrderBy(p => p).ToList();
        if (list.Count == 0) return "no pages";
        var parts = new List<string>();
        for (int i = 0; i < list.Count;)
        {
            int j = i;
            while (j + 1 < list.Count && list[j + 1] == list[j] + 1) j++;
            parts.Add(j == i ? $"{list[i] + 1}" : $"{list[i] + 1}-{list[j] + 1}");
            i = j + 1;
        }
        return (list.Count == 1 ? "page " : "pages ") + string.Join(", ", parts);
    }

    /// <summary>Parses "1-3, 5" (1-based) into 0-based pages within the document; null when it isn't valid.</summary>
    public static HashSet<int> ParsePages(string text, int pageCount)
    {
        var set = new HashSet<int>();
        if (string.IsNullOrWhiteSpace(text)) return null;
        foreach (var part in text.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var m = Regex.Match(part.Trim(), @"^(\d+)\s*(?:[-–]\s*(\d+))?$");
            if (!m.Success) return null;
            int a = int.Parse(m.Groups[1].Value), b = m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : a;
            if (a > b) (a, b) = (b, a);
            if (a < 1 || b > pageCount) return null;
            for (int p = a; p <= b; p++) set.Add(p - 1);
        }
        return set.Count > 0 ? set : null;
    }

    private static PdfDictionary Resource(PdfDictionary resources, string category, string name) =>
        PdfTextScanner.Resolve(ResourceItem(resources, category, name)) as PdfDictionary;

    private static PdfItem ResourceItem(PdfDictionary resources, string category, string name) =>
        (PdfTextScanner.Resolve(resources?.Elements[category]) as PdfDictionary)?.Elements["/" + name];

    private static string Hash(PdfDictionary x, Dictionary<PdfDictionary, string> cache)
    {
        if (cache.TryGetValue(x, out var h)) return h;
        var data = x.Stream?.Value ?? Array.Empty<byte>();
        h = Convert.ToHexString(SHA1.HashData(data))[..12] + ":" + x.Elements.GetInteger("/Width") + "x" + x.Elements.GetInteger("/Height");
        cache[x] = h;
        return h;
    }

    private static Rect GlyphBox(GlyphRef g)
    {
        var w = double.IsNaN(g.W0) ? 0.5 : g.W0;
        double adv = w * g.Tfs * g.Th, top = g.Rise + g.Tfs * 0.75, bottom = g.Rise - g.Tfs * 0.2;
        var m = g.TextToUser;
        return Bounds(new[] { new Point(0, bottom), new Point(adv, bottom), new Point(0, top), new Point(adv, top) }.Select(m.Transform));
    }

    private static Rect Bounds(IEnumerable<Point> points)
    {
        var r = Rect.Empty;
        foreach (var p in points) r.Union(p);
        return r;
    }

    private static double Angle(Matrix m) => Math.Atan2(m.M12, m.M11) * 180 / Math.PI;

    /// <summary>At an angle that is neither horizontal nor vertical.</summary>
    private static bool Diagonal(double angle)
    {
        var a = Math.Abs(((angle % 180) + 180) % 180);
        return a is >= 15 and <= 165 && Math.Abs(a - 90) >= 15;
    }

    /// <summary>A feature ordinary page content rarely has: diagonal, see-through, outlined, or light and large.</summary>
    private static bool Visual(Item i) => Diagonal(i.Angle) || i.Alpha < 0.95 || i.Outline || i.Light && (i.Size >= 24 || i.Area >= 0.08);

    /// <summary>The font's name without a subset prefix ("ABCDEF+Arial" → "Arial").</summary>
    private static string FontName(PdfFontInfo font)
    {
        var name = font?.BaseFont ?? "";
        int plus = name.IndexOf('+');
        return plus == 6 ? name[7..] : name;
    }

    /// <summary>Marks the page's horizontal text items that have another line of text right above or below them in the same
    /// column (body text and headings in the flow of the page, not a watermark floating over it).</summary>
    private static void MarkFlow(List<Item> items, int from)
    {
        var text = new List<Item>();
        for (int k = from; k < items.Count; k++)
            if (items[k].Kind == WatermarkKind.Text && !items[k].Hit.Bounds.IsEmpty && Math.Abs(items[k].Angle) < 3) text.Add(items[k]);
        text.Sort((a, b) => a.Hit.Bounds.Y.CompareTo(b.Hit.Bounds.Y));
        var close = new List<(Item, Item)>(); // lines set as one block of text (line spacing apart)
        for (int a = 0; a < text.Count; a++)
        {
            var ra = text[a].Hit.Bounds;
            for (int b = a + 1; b < text.Count; b++)
            {
                var rb = text[b].Hit.Bounds;
                var size = Math.Max(text[a].Size, text[b].Size);
                var limit = size * 1.6 + 4;
                if (rb.Y - (ra.Y + ra.Height) > Math.Max(limit, 120)) break; // sorted by bottom: the rest are further up
                double gap = Math.Max(0, Math.Max(ra.Y, rb.Y) - Math.Min(ra.Y + ra.Height, rb.Y + rb.Height));
                bool column = ra.X < rb.X + rb.Width && rb.X < ra.X + ra.Width;
                bool sameLine = Math.Abs(ra.Y - rb.Y) < Math.Min(ra.Height, rb.Height) * 0.5;
                if (!column || sameLine) continue;
                if (gap < limit) { text[a].InFlow = true; text[b].InFlow = true; }
                // line spacing or a paragraph's space apart: one block of text (a header is set further from the body)
                if (gap < size * 1.2 + 2) close.Add((text[a], text[b]));
            }
        }
        // body text that runs on into the top / bottom band (small margins) isn't a header / footer: band lines joined to the
        // body by line spacing (directly or through other band lines) lose their band key
        if (!text.Any(t => t.BandKey != null)) return;
        var next = new Dictionary<Item, List<Item>>();
        foreach (var (x, y) in close)
        {
            (next.TryGetValue(x, out var lx) ? lx : next[x] = new List<Item>()).Add(y);
            (next.TryGetValue(y, out var ly) ? ly : next[y] = new List<Item>()).Add(x);
        }
        var reached = new Queue<Item>(next.Keys.Where(t => t.BandKey == null));
        while (reached.Count > 0)
            foreach (var other in next[reached.Dequeue()])
                if (other.BandKey != null) { other.BandKey = null; reached.Enqueue(other); }
    }

    private static double Luminance(double r, double g, double b) => 0.299 * r + 0.587 * g + 0.114 * b;

    private static double Cmyk(double c, double m, double y, double k) => Luminance((1 - c) * (1 - k), (1 - m) * (1 - k), (1 - y) * (1 - k));

    private static double Median(IEnumerable<double> values)
    {
        var l = values.OrderBy(v => v).ToList();
        return l.Count == 0 ? 0 : l[l.Count / 2];
    }

    private static string Normalize(string text) => Regex.Replace(Regex.Replace(text.ToUpperInvariant(), @"\d+", "#"), @"\s+", " ").Trim();

    private static string Clean(string text) => Regex.Replace(text ?? "", @"\s+", " ").Trim();

    private static double Number(PdfItem item) => PdfTextScanner.Resolve(item) switch
    {
        PdfInteger i => i.Value,
        PdfReal r => r.Value,
        PdfLongInteger l => l.Value,
        _ => 0,
    };

    #endregion
}
