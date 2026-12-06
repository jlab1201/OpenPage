using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using OpenPage.Document;

namespace OpenPage.Controls;

/// <summary>
/// One page of the page view. All coordinates are in Editor coordinates (unzoomed DIPs; y = 0 is the top of page 1).
/// </summary>
public sealed class PageInfo
{
    /// <summary>0-based physical page index.</summary>
    public int Index { get; internal set; }

    /// <summary>Index into DocumentSections.Enumerate of the section the page belongs to (the section of its first block).</summary>
    public int SectionIndex { get; internal set; }

    /// <summary>The number shown by PAGE fields (honours SectionInfo.PageNumberStart restarts).</summary>
    public int PageNumber { get; internal set; }

    public bool FirstPageOfSection { get; internal set; }

    /// <summary>An empty page inserted so an odd/even-page section starts on the right side.</summary>
    public bool IsBlank { get; internal set; }

    public double Top { get; internal set; }

    /// <summary>Normally the page height; taller when a single block doesn't fit on one page (the page grows).</summary>
    public double Height { get; internal set; }

    public double Width { get; internal set; }

    /// <summary>Where body text starts / must end on this page.</summary>
    public double ContentTop { get; internal set; }
    public double ContentBottom { get; internal set; }

    public Rect Bounds => new(0, Top, Width, Height);

    /// <summary>Where the header / footer content is drawn (inside the left/right margins).</summary>
    public Rect HeaderRect { get; internal set; }
    public Rect FooterRect { get; internal set; }

    /// <summary>The resolved header/footer (null = none).</summary>
    public HeaderFooterContent Header { get; internal set; }
    public HeaderFooterContent Footer { get; internal set; }

    /// <summary>First block on the page (Paragraph, TableRow or BlockUIContainer); null for blank pages.</summary>
    public TextElement FirstBlock { get; internal set; }

    /// <summary>Bottom of the last line on the page.</summary>
    public double LastBottom { get; internal set; }

    /// <summary>The bottom band (white) starts here; it hides what the next page's layout padding would show.</summary>
    internal double CoverFrom { get; set; }

    // ---- Footnotes / endnotes (MainWindow.Notes.cs; all Editor coordinates) ----

    /// <summary>Notes drawn on this page: its footnotes (bottom of the page, above the footer) and endnotes (after the text).</summary>
    public List<NotePlacement> Notes { get; } = new();

    /// <summary>Height reserved above the footer for this page's footnotes (separator included); 0 = none.</summary>
    public double FootnoteHeight { get; internal set; }

    /// <summary>Footnote area (separator + notes) and endnote area (Rect.Empty when the page has none).</summary>
    public Rect FootnoteArea { get; internal set; } = Rect.Empty;
    public Rect EndnoteArea { get; internal set; } = Rect.Empty;

    /// <summary>Separator lines (short line above footnotes/endnotes, full-width line on continuation pages).</summary>
    internal List<(Point From, Point To)> NoteLines { get; } = new();

    /// <summary>Footnotes placed while paginating (in reference order).</summary>
    internal List<NoteInfo> PendingFootnotes { get; } = new();

    /// <summary>Caret position at the top of the page (null for blank pages).</summary>
    public TextPointer Start => FirstBlock switch
    {
        TableRow r when r.Cells.Count > 0 => r.Cells[0].ContentStart.GetInsertionPosition(LogicalDirection.Forward),
        Paragraph p => p.ContentStart.GetInsertionPosition(LogicalDirection.Forward),
        TextElement e => e.ElementStart.GetInsertionPosition(LogicalDirection.Forward),
        _ => null,
    };
}

/// <summary>A footnote or endnote drawn on a page: the note, its number and where its text is drawn (Editor coordinates).</summary>
public sealed record NotePlacement(NoteInfo Note, string Label, Rect Rect);

/// <summary>Behind the editor: white pages with a soft shadow on the gray canvas.</summary>
public sealed class PageBackLayer : FrameworkElement
{
    private static readonly Brush Shadow1 = Freeze(new SolidColorBrush(Color.FromArgb(0x16, 0, 0, 0)));
    private static readonly Brush Shadow2 = Freeze(new SolidColorBrush(Color.FromArgb(0x10, 0, 0, 0)));
    private IReadOnlyList<PageInfo> _pages = Array.Empty<PageInfo>();

    public PageBackLayer() => IsHitTestVisible = false;

    public void SetPages(IReadOnlyList<PageInfo> pages)
    {
        _pages = pages;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        foreach (var p in _pages)
        {
            dc.DrawRectangle(Shadow2, null, new Rect(-1, p.Top + 1, p.Width + 3, p.Height + 2));
            dc.DrawRectangle(Shadow1, null, new Rect(0, p.Top + 1, p.Width + 1, p.Height + 1));
            dc.DrawRectangle(Brushes.White, null, p.Bounds);
        }
    }

    internal static Brush Freeze(Brush b) { b.Freeze(); return b; }
}

/// <summary>
/// In front of the editor: the top/bottom page margins (white, with the headers and footers) and the gaps between
/// pages. It hides the layout padding the page view adds to push text onto the next page; the text areas themselves
/// are not drawn, so clicks there reach the editor.
/// </summary>
public sealed class PageFrontLayer : FrameworkElement
{
    public const double Gap = 16;
    private static readonly Pen Edge = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0xD0, 0xD0, 0xD0)), 1));
    private static readonly Brush ShadowBrush = PageBackLayer.Freeze(new LinearGradientBrush(Color.FromArgb(0x30, 0, 0, 0), Color.FromArgb(0, 0, 0, 0), 90));
    private readonly VisualCollection _children;
    private IReadOnlyList<PageInfo> _pages = Array.Empty<PageInfo>();
    // Gaps between pages: the canvas color (theme; MainWindow.Theme.cs re-renders). With the dark page this layer is drawn through
    // the page effect, so it paints the color the effect turns into the canvas color.
    private static Brush Canvas => Services.Theme.DarkPage ? Services.Theme.PagePreimage("CanvasBackground") : Services.Theme.Brush("CanvasBackground");

    public PageFrontLayer()
    {
        _children = new VisualCollection(this);
    }

    public void SetPages(IReadOnlyList<PageInfo> pages)
    {
        _pages = pages;
        InvalidateVisual();
    }

    private IReadOnlyList<FloatingPicture> _behind = Array.Empty<FloatingPicture>();

    /// <summary>
    /// The behind-text pictures (FloatingPictureLayer, under this layer): the parts that reach into the white top / bottom
    /// margins are drawn here again, so a page background or a letterhead picture isn't cut off at the margins.
    /// </summary>
    public void SetBehind(IReadOnlyList<FloatingPicture> items)
    {
        if (_behind.Count == 0 && (items == null || items.Count == 0)) return;
        _behind = items ?? Array.Empty<FloatingPicture>();
        InvalidateVisual();
    }

    private void DrawBehind(DrawingContext dc, Rect band, bool top)
    {
        if (band.Height <= 0) return;
        var hits = _behind.Where(i => i.Rect.IntersectsWith(band)).ToList();
        if (hits.Count == 0) return;
        // 1 px into the text area (where the layer below draws the same pixels): no light seam at the band's edge
        dc.PushClip(new RectangleGeometry(new Rect(band.X, top ? band.Y : band.Y - 1, band.Width, band.Height + 1)));
        foreach (var i in hits) FloatingPictureLayer.DrawObject(dc, i.Image, i.Source, i.Rect, i.Layout);
        dc.Pop();
    }

    /// <summary>Replaces the header/footer visuals (already positioned in Editor coordinates).</summary>
    public void SetOverlays(IEnumerable<Visual> visuals)
    {
        _children.Clear();
        foreach (var v in visuals)
        {
            if (VisualTreeHelper.GetParent(v) is ContainerVisual old) old.Children.Remove(v);
            _children.Add(v);
        }
    }

    protected override int VisualChildrenCount => _children.Count;
    protected override Visual GetVisualChild(int index) => _children[index];

    protected override void OnRender(DrawingContext dc)
    {
        for (int i = 0; i < _pages.Count; i++)
        {
            var p = _pages[i];
            double bottom = p.Top + p.Height;
            var topBand = new Rect(0, p.Top, p.Width, Math.Max(0, p.ContentTop - p.Top));
            var bottomBand = new Rect(0, p.CoverFrom, p.Width, Math.Max(0, bottom - p.CoverFrom));
            dc.DrawRectangle(Brushes.White, null, topBand);
            dc.DrawRectangle(Brushes.White, null, bottomBand);
            DrawBehind(dc, topBand, true);
            DrawBehind(dc, bottomBand, false);
            if (i + 1 < _pages.Count)
            {
                var gap = new Rect(0, bottom, p.Width, Math.Max(0, _pages[i + 1].Top - bottom));
                dc.DrawRectangle(Canvas, null, gap);
                dc.DrawRectangle(ShadowBrush, null, new Rect(1, bottom, p.Width, Math.Min(4, gap.Height)));
            }
            dc.DrawRectangle(null, Edge, new Rect(-0.5, p.Top - 0.5, p.Width + 1, p.Height + 1));
            // Endnote area: transparent but hit-testable, so clicks there edit the endnotes (MainWindow.Notes.cs).
            if (!p.EndnoteArea.IsEmpty) dc.DrawRectangle(Brushes.Transparent, null, p.EndnoteArea);
            foreach (var (a, b) in p.NoteLines) dc.DrawLine(NoteLine, a, b);
        }
    }

    internal static readonly Pen NoteLine = Freeze(new Pen(Brushes.Black, 0.75));

    private static Pen Freeze(Pen p) { p.Freeze(); return p; }

    protected override void OnQueryCursor(QueryCursorEventArgs e)
    {
        // I-beam over the page margins (text-like, as in Word), arrow over the gaps.
        var y = e.GetPosition(this).Y;
        e.Cursor = _pages.Any(p => y >= p.Top && y <= p.Top + p.Height) ? Cursors.IBeam : Cursors.Arrow;
        e.Handled = true;
    }
}

/// <summary>Hosts a Visual (e.g. a DocumentPage visual) as an element, for FixedPage content.</summary>
public sealed class VisualHost : FrameworkElement
{
    private readonly Visual _child;

    public VisualHost(Visual child)
    {
        _child = child;
        if (VisualTreeHelper.GetParent(child) is ContainerVisual old) old.Children.Remove(child);
        AddVisualChild(child);
    }

    protected override int VisualChildrenCount => 1;
    protected override Visual GetVisualChild(int index) => _child;
}

/// <summary>Renders read-only copies of header/footer documents with PAGE / NUMPAGES fields filled in.</summary>
public static class HeaderFooterRenderer
{
    private const double MaxHeight = 2000;

    /// <summary>Deep copy used for every header/footer rendering (set by the page view).</summary>
    public static Func<FlowDocument, FlowDocument> CloneDocument { get; set; } = DocHelpers.Clone;

    /// <summary>A copy of the content with field results replaced by the page number / page count.</summary>
    public static FlowDocument BuildDocument(HeaderFooterContent content, int pageNumber, int totalPages)
    {
        if (content?.Document == null) return null;
        var source = content.Document;
        var copy = CloneDocument(source);
        var from = DocHelpers.AllRuns(source).ToList();
        var to = DocHelpers.AllRuns(copy).ToList();
        string Value(Run r) => DocumentSections.GetFieldCode(r)?.Trim().ToUpperInvariant() switch
        {
            "PAGE" => pageNumber.ToString(),
            "NUMPAGES" or "SECTIONPAGES" => totalPages.ToString(),
            _ => null,
        };
        if (to.Any(r => DocumentSections.GetFieldCode(r) != null))
        {
            // The copy kept the field codes.
            foreach (var r in to)
                if (Value(r) is string v) r.Text = v;
        }
        else if (from.Count == to.Count && from.Zip(to).All(z => z.First.Text == z.Second.Text))
        {
            for (int i = 0; i < from.Count; i++)
                if (Value(from[i]) is string v) to[i].Text = v;
        }
        else
        {
            // Structure changed in the copy: match field runs by their cached text, in order.
            int cursor = 0;
            foreach (var r in from)
            {
                if (Value(r) is not string v) continue;
                for (int j = cursor; j < to.Count; j++)
                {
                    if (to[j].Text != r.Text) continue;
                    to[j].Text = v;
                    cursor = j + 1;
                    break;
                }
            }
        }
        return copy;
    }

    /// <summary>Lays out a header/footer document at the given width. Height is the bottom of the drawn content.</summary>
    public static ContainerVisual Render(FlowDocument doc, double width, out double height)
    {
        height = 0;
        if (doc == null) return null;
        doc.PageWidth = width;
        doc.PageHeight = MaxHeight;
        doc.PagePadding = new Thickness(0);
        doc.ColumnWidth = double.PositiveInfinity;
        doc.ColumnGap = 0;
        doc.Background = null;
        var paginator = ((IDocumentPaginatorSource)doc).DocumentPaginator;
        paginator.PageSize = new Size(width, MaxHeight);
        var page = paginator.GetPage(0);
        if (page?.Visual == null) return null;
        height = ContentBottom(page.Visual, Matrix.Identity, true);
        var host = new ContainerVisual { Clip = new RectangleGeometry(new Rect(-4, -4, width + 8, Math.Max(1, height + 8))) };
        if (VisualTreeHelper.GetParent(page.Visual) is ContainerVisual old) old.Children.Remove(page.Visual);
        host.Children.Add(page.Visual);
        return host;
    }

    /// <summary>Bottom of everything drawn below a visual (the page's own background excluded).</summary>
    private static double ContentBottom(Visual v, Matrix m, bool isRoot)
    {
        var offset = VisualTreeHelper.GetOffset(v);
        if (VisualTreeHelper.GetTransform(v) is Transform t) m = t.Value * m;
        m.Translate(offset.X, offset.Y);
        double bottom = 0;
        if (!isRoot && VisualTreeHelper.GetDrawing(v) is Drawing d && !d.Bounds.IsEmpty)
            bottom = Math.Max(bottom, new Rect(m.Transform(d.Bounds.TopLeft), m.Transform(d.Bounds.BottomRight)).Bottom);
        int n = VisualTreeHelper.GetChildrenCount(v);
        for (int i = 0; i < n; i++)
            if (VisualTreeHelper.GetChild(v, i) is Visual c) bottom = Math.Max(bottom, ContentBottom(c, m, false));
        return bottom;
    }

    /// <summary>All characters drawn below a visual, in drawing order (for tests).</summary>
    public static string DrawnText(Visual v)
    {
        var sb = new System.Text.StringBuilder();
        void FromDrawing(Drawing d)
        {
            switch (d)
            {
                case GlyphRunDrawing g when g.GlyphRun?.Characters != null: sb.Append(g.GlyphRun.Characters.ToArray()); break;
                case DrawingGroup grp: foreach (var c in grp.Children) FromDrawing(c); break;
            }
        }
        void Walk(Visual x)
        {
            if (VisualTreeHelper.GetDrawing(x) is Drawing d) FromDrawing(d);
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(x); i++)
                if (VisualTreeHelper.GetChild(x, i) is Visual c) Walk(c);
        }
        Walk(v);
        return sb.ToString();
    }
}

/// <summary>What the printed page i shows in its margins.</summary>
public sealed record PrintedHeaderFooter(HeaderFooterContent Header, HeaderFooterContent Footer, int PageNumber, double HeaderDistance, double FooterDistance);

/// <summary>Wraps a FlowDocument paginator and draws the headers/footers onto every printed page.</summary>
public sealed class HeaderFooterPaginator : DocumentPaginator
{
    private readonly DocumentPaginator _inner;
    private readonly Func<int, PrintedHeaderFooter> _resolve;
    private readonly Thickness _margins;
    private readonly Dictionary<int, DocumentPage> _cache = new();
    private readonly Func<int, Visual> _extras;
    private readonly int _minPages;

    /// <param name="extras">Optional: more content drawn on printed page i (footnotes, endnotes; page coordinates).</param>
    /// <param name="minPages">At least this many pages (pages after the text, e.g. endnotes, are added blank plus extras).</param>
    public HeaderFooterPaginator(DocumentPaginator inner, Thickness margins, Func<int, PrintedHeaderFooter> resolve,
                                 Func<int, Visual> extras = null, int minPages = 0)
    {
        _inner = inner;
        _margins = margins;
        _resolve = resolve;
        _extras = extras;
        _minPages = minPages;
        _inner.ComputePageCount();
    }

    public override bool IsPageCountValid => _inner.IsPageCountValid;
    public override int PageCount => Math.Max(_inner.PageCount, _minPages);
    public override Size PageSize { get => _inner.PageSize; set => _inner.PageSize = value; }
    public override IDocumentPaginatorSource Source => _inner.Source;

    public override DocumentPage GetPage(int pageNumber)
    {
        if (_cache.TryGetValue(pageNumber, out var cached)) return cached;
        DocumentPage page;
        if (pageNumber >= _inner.PageCount && pageNumber < _minPages)
        {
            // A page after the text (endnotes): blank, the extras are drawn below.
            _inner.ComputePageCount();
            var size0 = _inner.PageSize;
            page = new DocumentPage(new ContainerVisual(), size0, new Rect(size0), new Rect(size0));
        }
        else page = _inner.GetPage(pageNumber);
        if (page == DocumentPage.Missing || page.Visual == null) return page;
        var info = _resolve?.Invoke(pageNumber);
        var extra = _extras?.Invoke(pageNumber);
        if ((info == null || info.Header == null && info.Footer == null) && extra == null) return _cache[pageNumber] = page;

        var root = new ContainerVisual();
        if (VisualTreeHelper.GetParent(page.Visual) is ContainerVisual old) old.Children.Remove(page.Visual);
        root.Children.Add(page.Visual);
        if (extra != null)
        {
            if (VisualTreeHelper.GetParent(extra) is ContainerVisual oldExtra) oldExtra.Children.Remove(extra);
            root.Children.Add(extra);
        }
        if (info == null) return _cache[pageNumber] = new DocumentPage(root, page.Size, page.BleedBox, page.ContentBox);
        var size = page.Size;
        var width = Math.Max(48, size.Width - _margins.Left - _margins.Right);
        var header = HeaderFooterRenderer.Render(HeaderFooterRenderer.BuildDocument(info.Header, info.PageNumber, PageCount), width, out _);
        if (header != null)
        {
            header.Offset = new Vector(_margins.Left, info.HeaderDistance);
            root.Children.Add(header);
        }
        var footer = HeaderFooterRenderer.Render(HeaderFooterRenderer.BuildDocument(info.Footer, info.PageNumber, PageCount), width, out var fh);
        if (footer != null)
        {
            footer.Offset = new Vector(_margins.Left, size.Height - info.FooterDistance - fh);
            root.Children.Add(footer);
        }
        return _cache[pageNumber] = new DocumentPage(root, size, page.BleedBox, page.ContentBox);
    }
}
