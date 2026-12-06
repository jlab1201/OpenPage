using System.Collections;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using OpenPage.Controls;
using OpenPage.Document;

namespace OpenPage;

/*
 * Page view ("Print Layout"). The single Editor RichTextBox still holds the whole document as one flow; pages are an
 * illusion built around it:
 *  - PageBack (behind the transparent editor) draws the white pages; PageFront (in front) draws the top/bottom
 *    margins with the headers/footers and the gray gaps between pages.
 *  - Text is pushed past each page boundary by LAYOUT PADDING on the first block of every page (see LayoutPadding in
 *    DocHelpers.cs): extra top padding = unused space at the bottom of the previous page + its bottom margin + the gap
 *    + the next page's top margin. It is a coerced value, kept out of undo, dirty tracking, saving, the clipboard,
 *    Clone and the Phase 2 snapshots.
 *  - Units: a paragraph (anywhere in lists/sections), a table row or a block container. A unit that doesn't fit at the
 *    bottom of a page moves to the next page as a whole; a unit taller than a page makes that page grow (nothing is
 *    hidden). Page breaks and NextPage/EvenPage/OddPage section breaks start new pages.
 *  - Positions come from the live editor layout (one walk over WPF's paragraph layout results, no second layout);
 *    only pads that change are touched, so the editor re-lays out only from the first changed page onward.
 *  - Printing / PDF / Print Preview clone the document and force the same page breaks (PrepareForPaging), then draw
 *    the headers/footers on each printed page (HeaderFooterPaginator).
 *
 * API for in-place header/footer editing: Pages, PagesChanged, PageAt, HeaderFooterAt, HeaderFooterDoubleClick,
 * RefreshHeadersFooters. All points/rectangles are in Editor coordinates.
 *
 * Footnotes (MainWindow.Notes.cs): every unit knows the footnotes referenced inside it. A unit only fits on a page if
 * the page's body bottom minus the height of the page's footnotes (separator + notes, its own included) leaves room
 * for it; otherwise it moves to the next page together with its notes. The page's ContentBottom is then the body
 * bottom above the footnote area, which is drawn (like the footer) in the bottom band. Because a unit and its notes
 * move together and note heights don't depend on the page, one pass is stable (the usual pad/relayout loop applies).
 * Endnotes are placed after the last line of text (adding pages when they don't fit). Print/PDF draw the same.
 */
public partial class MainWindow
{
    private const double PageTolerance = 1; // a unit must end this far above the content bottom (print never spills over)
    private List<PageInfo> _pages = new();
    private DispatcherTimer _pageTimer;
    private bool _applyingPads;
    private bool _lastPassChanged;
    private int _layoutOnlyPasses;
    private int _hfVersion;
    private double _topExtent = 96, _bottomExtent = 96;
    private readonly HashSet<DependencyObject> _padded = new();
    private readonly Dictionary<HeaderFooterContent, double> _hfHeights = new();
    private readonly Dictionary<(int Page, HeaderFooterKind Kind), (string Key, ContainerVisual Visual)> _hfVisuals = new();
    private (int Page, HeaderFooterKind Kind)? _hfHidden; // the header/footer being edited in place isn't drawn read-only
    private Point _lastPageClick;

    static MainWindow()
    {
        LayoutPadding.Register();
        HeaderFooterRenderer.CloneDocument = CloneHeaderFooter;
    }

    /// <summary>Every header/footer copy goes through here.</summary>
    private static FlowDocument CloneHeaderFooter(FlowDocument d) => SectionOps.CloneDocument(d); // keeps FieldCode

    /// <summary>Pages as currently shown (recomputed after edits, page setup changes and loading).</summary>
    public IReadOnlyList<PageInfo> Pages => _pages;

    /// <summary>Raised after every repagination.</summary>
    public event Action PagesChanged;

    /// <summary>Double-click in a page's top margin (Header) or bottom margin (Footer).</summary>
    public event Action<PageInfo, HeaderFooterKind> HeaderFooterDoubleClick;

    /// <summary>True while the page view changes layout padding (TextChanged raised then is not an edit).</summary>
    public bool IsApplyingPageLayout => _applyingPads;

    private void InitPages()
    {
        _pageTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(120) };
        _pageTimer.Tick += (_, _) => RepaginateNow();
        Editor.SizeChanged += (_, e) => { if (e.HeightChanged) SchedulePagination(fromLayout: true); };
        DocScroller.ScrollChanged += (_, _) => UpdateHeaderFooterVisuals();
        PageFront.MouseLeftButtonDown += PageFront_MouseLeftButtonDown;
        DataObject.AddCopyingHandler(Editor, Editor_Copying);
    }

    /// <summary>Repaginates shortly (at most ~120 ms after the first change, even while typing continues).</summary>
    private void SchedulePagination(bool fromLayout = false)
    {
        if (_pageTimer == null || _applyingPads) return;
        if (fromLayout && _layoutOnlyPasses >= 3) return; // our own pad changes resize the editor; don't loop
        if (!fromLayout) _layoutOnlyPasses = 0;
        if (!_pageTimer.IsEnabled) _pageTimer.Start();
    }

    /// <summary>A new document is shown: forget the old pages and paginate once the new one is laid out.</summary>
    private void OnPagesDocumentReplaced()
    {
        _applyingPads = true;
        try { foreach (var el in _padded) LayoutPadding.Set(el, 0); } // elements of the previous document
        finally { _applyingPads = false; }
        _padded.Clear();
        _pages = new List<PageInfo>();
        _hfHeights.Clear();
        _hfVisuals.Clear();
        ResetNoteCaches(); // MainWindow.Notes.cs
        PageFront.SetOverlays(Array.Empty<Visual>());
        PageFront.SetPages(_pages);
        PageBack.SetPages(_pages);
        _layoutOnlyPasses = 0;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => RepaginateNow()); // (a method group with an optional parameter can't be invoked with no arguments)
    }

    private void OnPageSetupChanged()
    {
        _hfHeights.Clear();
        _hfVisuals.Clear();
        ResetNoteCaches();
        _layoutOnlyPasses = 0;
        SchedulePagination();
    }

    /// <summary>Re-renders headers/footers after their content changed (also re-measures them).</summary>
    public void RefreshHeadersFooters()
    {
        _hfVersion++;
        _hfHeights.Clear();
        _hfVisuals.Clear();
        RepaginateNow();
    }

    /// <summary>
    /// For the rulers: the page in view's top (<see cref="RulerPageIndex"/>) in DocScroller extent coordinates divided by
    /// the zoom, its unzoomed height, and the page's left edge (same convention).
    /// </summary>
    internal (double Top, double Height, double Left) CaretPageGeometry()
    {
        var origin = Editor.TranslatePoint(new Point(), DocScroller);
        double left = (origin.X + DocScroller.HorizontalOffset) / _zoom;
        double top = (origin.Y + DocScroller.VerticalOffset) / _zoom;
        if (_pages.Count == 0) return (top, _page.Height, left);
        var p = _pages[RulerPageIndex(origin.Y)];
        return (top + p.Top, p.Height, left);
    }

    /// <summary>
    /// The page the vertical ruler shows, as in Word: the caret's page (the edited header/footer's page) while any of it
    /// is in the viewport, otherwise the page at the viewport's vertical centre (scrolled away without moving the caret).
    /// </summary>
    /// <param name="editorTop">The Editor's top in DocScroller viewport coordinates (zoomed).</param>
    private int RulerPageIndex(double editorTop)
    {
        var caret = Math.Clamp(_hfMode ? _hfPage : CaretPageIndex(), 0, _pages.Count - 1);
        var viewport = DocScroller.ViewportHeight;
        if (!(viewport > 0)) return caret;
        double vTop = -editorTop / _zoom, vBottom = (viewport - editorTop) / _zoom; // the viewport in Editor coordinates
        var p = _pages[caret];
        if (p.Top < vBottom && p.Top + p.Height > vTop) return caret;
        return PageIndexAt((vTop + vBottom) / 2);
    }

    #region Pagination

    private sealed class Unit
    {
        public TextElement Element;   // Paragraph, TableRow or BlockUIContainer
        public double Top, Bottom;    // measured, Editor coordinates
        public bool PadInside;        // rows/containers: the measured box contains the pad; paragraphs: it starts below it
        public double Pad;            // layout padding currently applied
        public double ExtraBottom;    // padding + border below a paragraph's text
    }

    /// <summary>Recomputes the pages from the current layout and updates pads, page layers and the status bar.</summary>
    /// <param name="waitForLayout">
    /// WPF formats long documents in the background after loading; true waits until the whole document is laid out
    /// (print, Go To, tests). Otherwise the laid-out part is paginated and another pass is scheduled.
    /// </param>
    public void RepaginateNow(bool waitForLayout = false)
    {
        _pageTimer?.Stop();
        if (Editor.Document == null) return;
        Editor.UpdateLayout();
        var units = MeasureUnits();
        int expected = DocHelpers.PageUnits(Editor.Document.Blocks).Count();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (waitForLayout && (units?.Count ?? 0) < expected && sw.ElapsedMilliseconds < 15000)
        {
            Dispatcher.Invoke(DispatcherPriority.ContextIdle, new Action(() => { }));
            Editor.UpdateLayout();
            units = MeasureUnits();
        }
        if (units == null) return;
        if (units.Count < expected) _pageTimer?.Start(); // background formatting still running
        var sections = _sections.Enumerate(Editor.Document);
        var ordered = sections.Select(s => s.Section).ToList();
        var notes = NotesForPagination(); // MainWindow.Notes.cs; null when the document has no notes
        var pages = Paginate(units, sections, ordered, out var pads, notes);
        _lastPassChanged = ApplyPads(pads);
        _layoutOnlyPasses = _lastPassChanged ? _layoutOnlyPasses + 1 : 0;
        var last = pages[^1];
        Editor.MinHeight = last.Top + last.Height;
        _pages = pages;
        PageBack.SetPages(pages);
        PageFront.SetPages(pages);
        UpdateHeaderFooterVisuals();
        UpdatePageStatus();
        PagesChanged?.Invoke();
    }

    private List<Unit> MeasureUnits()
    {
        var units = new List<Unit>();
        if (LayoutProbe.TopLevelResults(Editor, out var origin) is IList results)
        {
            try
            {
                foreach (var r in results) CollectUnits(r, units, origin);
            }
            catch (Exception) { units.Clear(); }
            if (units.Count > 0) return units;
        }
        // Fallback (layout internals unavailable): character rectangles, slower but public API.
        foreach (var el in DocHelpers.PageUnits(Editor.Document.Blocks))
        {
            var (start, end) = el is BlockUIContainer ? (el.ElementStart, el.ElementEnd) : (el.ContentStart, el.ContentEnd);
            var a = start.GetInsertionPosition(LogicalDirection.Forward).GetCharacterRect(LogicalDirection.Forward);
            var z = end.GetInsertionPosition(LogicalDirection.Backward).GetCharacterRect(LogicalDirection.Backward);
            if (a.IsEmpty || z.IsEmpty) continue;
            units.Add(new Unit { Element = el, Top = a.Top, Bottom = Math.Max(a.Bottom, z.Bottom), Pad = CurrentPad(el) });
        }
        return units.Count > 0 ? units : null;
    }

    private void CollectUnits(object result, List<Unit> units, Point origin)
    {
        var element = LayoutProbe.Get(result, "Element");
        if (element is Paragraph p)
        {
            var text = result.GetType().Name == "TextParagraphResult" ? result : null;
            if (text == null && LayoutProbe.Get(result, "Paragraphs") is IEnumerable kids)
                foreach (var k in kids)
                    if (k.GetType().Name == "TextParagraphResult") { text = k; break; }
            AddUnit(units, p, LayoutProbe.Get(text ?? result, "LayoutBox"), origin, padInside: text == null);
        }
        else if (element is BlockUIContainer b)
        {
            AddUnit(units, b, LayoutProbe.Get(result, "LayoutBox"), origin, padInside: true);
        }
        else if (element is Table && LayoutProbe.Get(result, "Paragraphs") is IEnumerable rows)
        {
            foreach (var row in rows)
                if (LayoutProbe.Get(row, "Element") is TableRow tr) AddUnit(units, tr, LayoutProbe.Get(row, "LayoutBox"), origin, padInside: true);
        }
        else if (LayoutProbe.Get(result, "Paragraphs") is IEnumerable children)
        {
            foreach (var c in children) CollectUnits(c, units, origin);
        }
    }

    private void AddUnit(List<Unit> units, TextElement el, object box, Point origin, bool padInside)
    {
        if (box is not Rect r || r.IsEmpty) return;
        units.Add(new Unit
        {
            Element = el,
            Top = r.Top + origin.Y,
            Bottom = PictureUnitBottom(el, r.Bottom + origin.Y), // wrapped pictures (MainWindow.PictureLayout.cs)
            PadInside = padInside,
            Pad = CurrentPad(el),
            ExtraBottom = el is Paragraph p ? p.Padding.Bottom + p.BorderThickness.Bottom : 0,
        });
    }

    private static double CurrentPad(TextElement el) => el is TableRow row
        ? RowPadTargets(row).Select(LayoutPadding.Get).DefaultIfEmpty(0).Max()
        : LayoutPadding.Get(el);

    /// <summary>A row is pushed down by padding the first block of every cell.</summary>
    private static IEnumerable<Block> RowPadTargets(TableRow row) =>
        row.Cells.Select(c => DocHelpers.PadTargets(c.Blocks).FirstOrDefault()).Where(b => b != null);

    private static TableRow OutermostRow(DependencyObject o)
    {
        TableRow row = null;
        for (var x = o; x != null; x = (x as FrameworkContentElement)?.Parent)
            if (x is TableRow r) row = r;
        return row;
    }

    private static bool BreaksBefore(TextElement el) => el switch
    {
        Block { BreakPageBefore: true } => true,
        TableRow r => r.Parent is TableRowGroup g && g.Parent is Table { BreakPageBefore: true } t
                      && t.RowGroups.IndexOf(g) == 0 && g.Rows.IndexOf(r) == 0,
        _ => false,
    };

    private List<PageInfo> Paginate(List<Unit> units, List<(SectionInfo Section, Paragraph End)> sections, List<SectionInfo> ordered,
                                    out Dictionary<TextElement, double> pads, PaginationNotes notes = null)
    {
        pads = new Dictionary<TextElement, double>();
        ComputeExtents(ordered);
        var endOf = new Dictionary<DependencyObject, int>();
        for (int s = 0; s + 1 < sections.Count; s++)
            if (sections[s].End is Paragraph end) endOf[(DependencyObject)OutermostRow(end) ?? end] = s;

        var pages = new List<PageInfo>();
        PageInfo page = null;
        double offset = 0, oldCum = 0, lastExtra = 0;
        int section = 0;
        bool sectionBreak = false;
        foreach (var u in units)
        {
            // Natural position (all pads removed), then shifted by the pads decided so far.
            double natTop = u.Top - oldCum - (u.PadInside ? 0 : u.Pad);
            double height = Math.Max(0, u.Bottom - u.Top - (u.PadInside ? u.Pad : 0));
            oldCum += u.Pad;
            double start = natTop + offset;
            List<NoteInfo> unitNotes = null;
            notes?.Footnotes.TryGetValue(u.Element, out unitNotes);

            if (page == null) page = AddPage(pages, section, ordered);
            else if (page.FirstBlock != null && (sectionBreak || BreaksBefore(u.Element)
                                                 || start + height > page.ContentBottom - FootnoteNeed(page, unitNotes) - PageTolerance))
            {
                page.CoverFrom = lastExtra; // the page's bottom extra (finalized below)
                if (sectionBreak) AddParityPage(pages, section, ordered);
                page = AddPage(pages, section, ordered);
            }
            sectionBreak = false;

            if (page.FirstBlock == null)
            {
                page.FirstBlock = u.Element;
                var pad = Math.Max(0, page.ContentTop - start);
                if (pad > 0.01) pads[u.Element] = pad;
                start += pad;
                offset += pad;
            }
            var footnotes = FootnoteNeed(page, unitNotes);
            if (start + height > page.ContentBottom - footnotes)
            {
                // Taller than a page: the page grows rather than hiding text.
                var extra = start + height - (page.ContentBottom - footnotes);
                page.Height += extra;
                page.ContentBottom += extra;
            }
            if (unitNotes != null)
            {
                page.PendingFootnotes.AddRange(unitNotes);
                page.FootnoteHeight = footnotes;
            }
            page.LastBottom = start + height;
            lastExtra = u.ExtraBottom;
            if (endOf.TryGetValue(u.Element, out var ended) && ended + 1 < ordered.Count)
            {
                section = ended + 1;
                sectionBreak = ordered[section].Start != SectionStart.Continuous;
            }
        }
        if (page == null) page = AddPage(pages, 0, ordered);
        page.CoverFrom = lastExtra;
        if (notes != null) PlaceNotes(pages, ordered, notes); // MainWindow.Notes.cs: footnote areas, endnotes (may add pages)

        var m = _page.Margins;
        for (int i = 0; i < pages.Count; i++)
        {
            var p = pages[i];
            var next = i + 1 < pages.Count ? pages[i + 1] : null;
            // Hide the next page's padding where it would show (row borders/shading, paragraph shading or borders).
            bool cover = next?.FirstBlock is TableRow
                         || next?.FirstBlock is Block b && (b.Background != null || b.BorderThickness.Top > 0 || b.BorderThickness.Left > 0);
            p.CoverFrom = cover && !p.IsBlank ? Math.Min(p.ContentBottom, p.LastBottom + p.CoverFrom + 1) : p.ContentBottom;
            var sec = ordered[Math.Clamp(p.SectionIndex, 0, ordered.Count - 1)];
            double hh = HeaderFooterHeight(p.Header), fh = HeaderFooterHeight(p.Footer);
            p.HeaderRect = new Rect(m.Left, p.Top + sec.HeaderDistance, _page.ContentWidth, hh);
            p.FooterRect = new Rect(m.Left, p.Top + p.Height - sec.FooterDistance - fh, _page.ContentWidth, fh);
        }
        return pages;
    }

    private PageInfo AddPage(List<PageInfo> pages, int sectionIndex, IReadOnlyList<SectionInfo> ordered, bool blank = false)
    {
        var prev = pages.Count > 0 ? pages[^1] : null;
        sectionIndex = Math.Clamp(sectionIndex, 0, ordered.Count - 1);
        var sec = ordered[sectionIndex];
        bool first = prev == null || prev.SectionIndex != sectionIndex;
        int number = first && sec.PageNumberStart is int restart ? restart : (prev?.PageNumber ?? 0) + 1;
        double top = prev == null ? 0 : prev.Top + prev.Height + PageFrontLayer.Gap;
        var p = new PageInfo
        {
            Index = pages.Count,
            SectionIndex = sectionIndex,
            PageNumber = number,
            FirstPageOfSection = first,
            IsBlank = blank,
            Top = top,
            Height = _page.Height,
            Width = _page.Width,
            ContentTop = top + _topExtent,
            ContentBottom = top + _page.Height - _bottomExtent,
            Header = _sections.Resolve(ordered, sectionIndex, HeaderFooterKind.Header, first, number),
            Footer = _sections.Resolve(ordered, sectionIndex, HeaderFooterKind.Footer, first, number),
        };
        p.LastBottom = p.ContentTop;
        pages.Add(p);
        return p;
    }

    /// <summary>Odd/even-page section starts: inserts a blank page when the next page number has the wrong parity.</summary>
    private void AddParityPage(List<PageInfo> pages, int section, IReadOnlyList<SectionInfo> ordered)
    {
        var sec = ordered[Math.Clamp(section, 0, ordered.Count - 1)];
        if (sec.Start is not (SectionStart.EvenPage or SectionStart.OddPage) || sec.PageNumberStart != null) return;
        var prev = pages[^1];
        bool nextEven = (prev.PageNumber + 1) % 2 == 0;
        if (nextEven == (sec.Start == SectionStart.EvenPage)) return;
        AddPage(pages, prev.SectionIndex, ordered, blank: true);
    }

    /// <summary>Body text starts below the tallest header and ends above the tallest footer (same on every page, like the printout).</summary>
    private void ComputeExtents(IReadOnlyList<SectionInfo> ordered)
    {
        var m = _page.Margins;
        double top = m.Top, bottom = m.Bottom;
        for (int s = 0; s < ordered.Count; s++)
        {
            foreach (var (first, number) in new[] { (true, 1), (false, 1), (false, 2) })
            {
                var h = _sections.Resolve(ordered, s, HeaderFooterKind.Header, first, number);
                if (h != null) top = Math.Max(top, ordered[s].HeaderDistance + HeaderFooterHeight(h) + 2);
                var f = _sections.Resolve(ordered, s, HeaderFooterKind.Footer, first, number);
                if (f != null) bottom = Math.Max(bottom, ordered[s].FooterDistance + HeaderFooterHeight(f) + 2);
            }
        }
        var room = _page.Height - 96;
        if (top + bottom > room)
        {
            var scale = room / (top + bottom);
            top *= scale;
            bottom *= scale;
        }
        _topExtent = top;
        _bottomExtent = bottom;
    }

    private double HeaderFooterHeight(HeaderFooterContent content)
    {
        if (content?.Document == null) return 0;
        if (_hfHeights.TryGetValue(content, out var h)) return h;
        try { HeaderFooterRenderer.Render(HeaderFooterRenderer.BuildDocument(content, 1, 1), _page.ContentWidth, out h); }
        catch (Exception) { h = 0; }
        return _hfHeights[content] = h;
    }

    /// <summary>Applies the pads that changed. Returns true when anything changed.</summary>
    private bool ApplyPads(Dictionary<TextElement, double> unitPads)
    {
        var targets = new Dictionary<DependencyObject, double>();
        foreach (var (el, pad) in unitPads)
        {
            if (el is TableRow row)
                foreach (var t in RowPadTargets(row)) targets[t] = pad;
            else targets[el] = pad;
        }
        var changes = _padded.Where(t => !targets.ContainsKey(t)).Select(t => (Target: t, Pad: 0.0))
            .Concat(targets.Where(kv => Math.Abs(LayoutPadding.Get(kv.Key) - kv.Value) >= 0.01).Select(kv => (Target: kv.Key, Pad: kv.Value)))
            .ToList();
        if (changes.Count == 0) return false;
        WithPageLayoutChange(() =>
        {
            foreach (var (target, pad) in changes)
            {
                LayoutPadding.Set(target, pad);
                if (pad > 0) _padded.Add(target);
                else _padded.Remove(target);
            }
        });
        return true;
    }

    /// <summary>Runs a display-only change: no undo units, no dirty flag, no TextChanged side effects.</summary>
    private void WithPageLayoutChange(Action change)
    {
        var undo = UndoSwitch.Off(Editor.Document);
        _applyingPads = true;
        try { change(); }
        finally
        {
            _applyingPads = false;
            undo?.On();
        }
    }

    /// <summary>Switches the editor's undo manager off (internal API); TextContainer changes then create no undo units.</summary>
    private sealed class UndoSwitch
    {
        private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        private object _manager;
        private PropertyInfo _enabled;

        private static object Manager(FlowDocument doc)
        {
            var container = typeof(FlowDocument).GetProperty("TextContainer", Any)?.GetValue(doc);
            return container?.GetType().GetProperty("UndoManager", Any)?.GetValue(container);
        }

        public static UndoSwitch Off(FlowDocument doc)
        {
            try
            {
                var manager = Manager(doc);
                var enabled = manager?.GetType().GetProperty("IsEnabled", Any);
                if (enabled == null || enabled.GetValue(manager) is not true) return null;
                if (manager.GetType().GetProperty("OpenedUnit", Any)?.GetValue(manager) != null) return null; // inside an edit
                enabled.SetValue(manager, false);
                return new UndoSwitch { _manager = manager, _enabled = enabled };
            }
            catch (Exception) { return null; }
        }

        public void On() => _enabled.SetValue(_manager, true);

        /// <summary>Number of undo units (tests).</summary>
        public static int Count(FlowDocument doc)
        {
            var manager = Manager(doc);
            return manager?.GetType().GetProperty("UndoCount", Any)?.GetValue(manager) is int n ? n : -1;
        }
    }

    /// <summary>Reads WPF's paragraph layout results for the editor's single bottomless page (internal API, via reflection).</summary>
    private static class LayoutProbe
    {
        private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        private static readonly Dictionary<(Type, string), PropertyInfo> Props = new();

        public static object Get(object o, string name)
        {
            if (o == null) return null;
            var key = (o.GetType(), name);
            if (!Props.TryGetValue(key, out var pi)) Props[key] = pi = o.GetType().GetProperty(name, Any);
            return pi?.GetValue(o);
        }

        /// <summary>Top-level ParagraphResults with the origin of their coordinates in editor coordinates; null if unavailable.</summary>
        public static IList TopLevelResults(RichTextBox rtb, out Point origin)
        {
            origin = default;
            try
            {
                var editor = typeof(TextBoxBase).GetProperty("TextEditor", Any)?.GetValue(rtb);
                var view = Get(editor, "TextView");
                if (view == null || Get(view, "IsValid") is not true || Get(view, "RenderScope") is not UIElement scope) return null;
                var inner = view.GetType().GetField("_pageTextView", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(view) ?? view;
                if (Get(inner, "Columns") is not IEnumerable columns) return null;
                origin = scope.TranslatePoint(new Point(), rtb);
                var list = new List<object>();
                foreach (var c in columns)
                    if (Get(c, "Paragraphs") is IEnumerable ps)
                        foreach (var p in ps) list.Add(p);
                return list;
            }
            catch (Exception) { return null; }
        }
    }

    #endregion

    #region Headers and footers on screen

    private void UpdateHeaderFooterVisuals()
    {
        if (_pages.Count == 0 || !IsLoaded) { PageFront.SetOverlays(Array.Empty<Visual>()); return; }
        Rect view;
        try { view = DocScroller.TransformToDescendant(Editor).TransformBounds(new Rect(0, 0, DocScroller.ViewportWidth, DocScroller.ViewportHeight)); }
        catch (InvalidOperationException) { return; }
        view.Inflate(0, _page.Height / 2);
        var visuals = new List<Visual>();
        var keep = new HashSet<(int, HeaderFooterKind)>();
        foreach (var p in _pages)
        {
            if (p.Top + p.Height < view.Top || p.Top > view.Bottom) continue;
            foreach (var kind in new[] { HeaderFooterKind.Header, HeaderFooterKind.Footer })
            {
                var content = kind == HeaderFooterKind.Header ? p.Header : p.Footer;
                if (content?.Document == null) continue;
                var id = (p.Index, kind);
                if (_hfHidden == id) continue; // being edited in place (MainWindow.HeaderFooter.cs)
                var key = $"{RuntimeHelpers.GetHashCode(content)}|{p.PageNumber}|{_pages.Count}|{_page.ContentWidth}|{_hfVersion}";
                if (!_hfVisuals.TryGetValue(id, out var entry) || entry.Key != key)
                {
                    ContainerVisual v = null;
                    try { v = HeaderFooterRenderer.Render(HeaderFooterRenderer.BuildDocument(content, p.PageNumber, _pages.Count), _page.ContentWidth, out _); }
                    catch (Exception) { }
                    _hfVisuals[id] = entry = (key, v);
                }
                if (entry.Visual == null) continue;
                keep.Add(id);
                var rect = kind == HeaderFooterKind.Header ? p.HeaderRect : p.FooterRect;
                entry.Visual.Offset = new Vector(rect.X, rect.Y);
                visuals.Add(entry.Visual);
            }
        }
        foreach (var id in _hfVisuals.Keys.Where(k => !keep.Contains(k)).ToList()) _hfVisuals.Remove(id);
        AddNoteVisuals(visuals, view); // MainWindow.Notes.cs
        PageFront.SetOverlays(visuals);
    }

    #endregion

    #region Hit testing, status bar, Go To

    private int PageIndexAt(double y)
    {
        int lo = 0, hi = _pages.Count - 1, found = 0;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (_pages[mid].Top <= y) { found = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        return found;
    }

    /// <summary>The page at a point (Editor coordinates); a point in a gap belongs to the page above.</summary>
    public PageInfo PageAt(Point editorPoint) => _pages.Count == 0 ? null : _pages[PageIndexAt(editorPoint.Y)];

    /// <summary>The header/footer area under a point (Editor coordinates): Kind is null in the body or the gaps.</summary>
    public (PageInfo Page, HeaderFooterKind? Kind) HeaderFooterAt(Point editorPoint)
    {
        var page = PageAt(editorPoint);
        if (page == null || editorPoint.X < 0 || editorPoint.X > page.Width) return (page, null);
        double y = editorPoint.Y;
        if (y >= page.Top && y < page.ContentTop) return (page, HeaderFooterKind.Header);
        if (page.FootnoteArea.Contains(editorPoint) || page.EndnoteArea.Contains(editorPoint)) return (page, null); // notes
        if (y > page.ContentBottom && y <= page.Top + page.Height) return (page, HeaderFooterKind.Footer);
        return (page, null);
    }

    private int CaretPageIndex()
    {
        if (_pages.Count == 0) return 0;
        var r = Editor.CaretPosition.GetCharacterRect(LogicalDirection.Forward);
        return r.IsEmpty || double.IsInfinity(r.Top) ? 0 : PageIndexAt(r.Top + r.Height / 2);
    }

    private void PageFront_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var pt = e.GetPosition(Editor);
        var (page, kind) = HeaderFooterAt(pt);
        if (page == null) return;
        e.Handled = true;
        _lastPageClick = pt;
        if (!IsEditingHeaderFooter && NoteAreaClicked(page, pt, e.ClickCount)) return; // MainWindow.Notes.cs
        if (IsEditingHeaderFooter)
        {
            // Header/footer mode: a click in any header or footer area edits that one (like Word); the rest is inactive.
            if (kind is HeaderFooterKind other) HeaderFooterAreaClicked(page, other, pt);
            return;
        }
        if (e.ClickCount == 2 && kind is HeaderFooterKind k)
        {
            HeaderFooterDoubleClick?.Invoke(page, k);
            return;
        }
        PlaceCaretNear(pt);
    }

    /// <summary>Margins and gaps: puts the caret on the nearest line of that page, as Word does.</summary>
    private void PlaceCaretNear(Point pt)
    {
        var page = PageAt(pt);
        if (page == null) return;
        double y = pt.Y < page.ContentTop ? page.ContentTop + 1 : Math.Min(pt.Y, page.LastBottom - 1);
        double x = Math.Clamp(pt.X, _page.Margins.Left + 1, _page.Width - _page.Margins.Right - 1);
        var pos = Editor.GetPositionFromPoint(new Point(x, Math.Max(y, page.ContentTop + 1)), true);
        Editor.Focus();
        if (pos != null) Editor.CaretPosition = pos;
    }

    private void GoToPageNumber(int number)
    {
        RepaginateNow(true);
        if (_pages.Count == 0) return;
        int i = Math.Clamp(number - 1, 0, _pages.Count - 1);
        var target = _pages.Skip(i).FirstOrDefault(p => !p.IsBlank) ?? _pages[i];
        if (target.Start is TextPointer pos) Editor.CaretPosition = pos;
        Editor.Focus();
        UpdateLayout();
        var y = Editor.TranslatePoint(new Point(0, _pages[i].Top), DocScroller).Y;
        DocScroller.ScrollToVerticalOffset(DocScroller.VerticalOffset + y - 12);
    }

    #endregion

    #region Keeping the padding out of copies, saves and prints

    private sealed class Restore : IDisposable
    {
        private Action _action;
        public Restore(Action action) => _action = action;
        public void Dispose() { _action?.Invoke(); _action = null; }
    }

    /// <summary>Temporarily removes the layout padding (and hidden hint lines) from the given elements.</summary>
    private IDisposable SuspendPageLayout(IEnumerable<DependencyObject> elements)
    {
        var list = elements.Where(LayoutPadding.IsAdjusted).Distinct().ToList();
        if (list.Count == 0) return null;
        void Apply(bool suspended) => WithPageLayoutChange(() =>
        {
            LayoutPadding.Suspended = suspended;
            foreach (var el in list) LayoutPadding.Refresh(el);
        });
        Apply(true);
        return new Restore(() => Apply(false));
    }

    private IDisposable SuspendAllPageLayout() =>
        SuspendPageLayout(_padded.Concat(DocHelpers.AllParagraphs(Editor.Document.Blocks).Where(LayoutPadding.IsHint)).ToList());

    /// <summary>Copy/cut/drag: regenerates the rich formats with the padding removed (WPF serializes effective values).</summary>
    private void Editor_Copying(object sender, DataObjectCopyingEventArgs e)
    {
        var sel = Editor.Selection;
        // Note references are UI elements WPF doesn't serialize: they are copied as their numbers (MainWindow.Notes.cs).
        using var notes = ReferencesAsText(sel.Start, sel.End, out var notesRange, restoreSelection: true);
        bool Inside(DependencyObject o) => o is TextElement te && te.ContentStart.IsInSameDocument(sel.Start)
                                           && te.ContentStart.CompareTo(sel.End) <= 0 && te.ContentEnd.CompareTo(sel.Start) >= 0;
        var affected = _padded.Where(Inside).Concat(DocHelpers.ParagraphsIn(sel).Where(LayoutPadding.IsHint)).ToList();
        using var restore = SuspendPageLayout(affected);
        var range = notesRange ?? new TextRange(sel.Start, sel.End);
        // Pictures and kept Word content travel marked in the XamlPackage (Document/EmbeddedRepair.cs, MainWindow.UndoRepair.cs).
        var embedded = e.DataObject.GetDataPresent(DataFormats.XamlPackage, false) && EmbeddedRepair.HasEmbedded(range.Start, range.End);
        if (restore == null && notes == null && !embedded) return;
        if (notes != null && e.DataObject.GetDataPresent(DataFormats.UnicodeText, false)) e.DataObject.SetData(DataFormats.UnicodeText, range.Text);
        foreach (var format in new[] { DataFormats.XamlPackage, DataFormats.Rtf, DataFormats.Xaml })
        {
            if (!e.DataObject.GetDataPresent(format, false)) continue;
            var ms = new MemoryStream();
            using (format == DataFormats.XamlPackage ? EmbeddedRepair.MarkForCopy(Editor.Document, range.Start, range.End, WithPageLayoutChange, e.DataObject) : null)
                range.Save(ms, format);
            if (format == DataFormats.XamlPackage)
            {
                ms.Position = 0;
                e.DataObject.SetData(format, ms);
            }
            else e.DataObject.SetData(format, System.Text.Encoding.UTF8.GetString(ms.ToArray()));
        }
    }

    /// <summary>Print/PDF/preview: a clone with the screen's page breaks, plus headers/footers on every page.</summary>
    private DocumentPaginator CreatePagedPaginator()
    {
        RepaginateNow(true);
        var pages = _pages.ToList();
        var units = DocHelpers.PageUnits(Editor.Document.Blocks).ToList();
        FlowDocument clone;
        string marks = null;
        using (ReferencesAsText(Editor.Document.ContentStart, Editor.Document.ContentEnd, out _)) // note numbers print as text
        using (EmbeddedRepair.MarkForCopy(Editor.Document, Editor.Document.ContentStart, Editor.Document.ContentEnd, WithPageLayoutChange, null, out marks))
            clone = DocHelpers.Clone(Editor.Document);
        EmbeddedRepair.RestoreMarks(clone, marks); // equations, drawings and text boxes print too (the copy drops them otherwise)
        SectionOps.StripBreakDecorations(clone); // "Section Break (…)" labels are screen-only
        RevisionMarkupAdorner.ApplyToCopy(clone, SelectedMarkupMode()); // tracked changes on paper (MainWindow.Revisions.cs)
        ListOps.ApplyMarkersToCopy(Editor.Document, clone); // computed list markers on paper (ListOps.cs)
        var cloneUnits = DocHelpers.PageUnits(clone.Blocks).ToList();
        List<(int, int)> breaks = null;
        if (cloneUnits.Count == units.Count)
        {
            var index = new Dictionary<TextElement, int>();
            for (int i = 0; i < units.Count; i++) index[units[i]] = i;
            breaks = new List<(int, int)>();
            int blanks = 0;
            foreach (var p in pages.Skip(1))
            {
                if (p.IsBlank) { blanks++; continue; }
                if (p.FirstBlock != null && index.TryGetValue(p.FirstBlock, out var ui) && (units[ui] is TableRow) == (cloneUnits[ui] is TableRow))
                    breaks.Add((ui, blanks));
                blanks = 0;
            }
        }
        var m = _page.Margins;
        var setup = _page.Clone();
        setup.Margins = new Thickness(m.Left, _topExtent, m.Right, _bottomExtent);
        var doc = DocHelpers.PrepareForPaging(clone, setup, breaks);
        var ordered = _sections.Enumerate(Editor.Document).Select(s => s.Section).ToList();
        return new HeaderFooterPaginator(WithFloatingPictures(((IDocumentPaginatorSource)doc).DocumentPaginator), m, i => // floating pictures: MainWindow.PictureLayout.cs
        {
            var last = pages.Count > 0 ? pages[Math.Min(i, pages.Count - 1)] : null;
            if (last == null) return null;
            var sec = ordered[Math.Clamp(last.SectionIndex, 0, ordered.Count - 1)];
            if (i < pages.Count) return new PrintedHeaderFooter(last.Header, last.Footer, last.PageNumber, sec.HeaderDistance, sec.FooterDistance);
            var number = last.PageNumber + i - pages.Count + 1; // the printout ran longer than the screen (oversized blocks)
            return new PrintedHeaderFooter(_sections.Resolve(ordered, last.SectionIndex, HeaderFooterKind.Header, false, number),
                                           _sections.Resolve(ordered, last.SectionIndex, HeaderFooterKind.Footer, false, number),
                                           number, sec.HeaderDistance, sec.FooterDistance);
        }, i => i < pages.Count ? PrintedNotes(pages[i]) : null, pages.Count); // footnotes/endnotes: MainWindow.Notes.cs
    }

    #endregion

    #region Self-test

    partial void SelfTestPages(Action<string, Func<bool>> step, string folder)
    {
        var tests = Path.GetFullPath(Path.Combine(folder, ".."));
        void TypeAtEnd(string text, bool newParagraph = true)
        {
            Editor.CaretPosition = Editor.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
            if (newParagraph && DocHelpers.PlainText(Editor.Document).Trim().Length > 0) EditingCommands.EnterParagraphBreak.Execute(null, Editor);
            Editor.Selection.Text = text;
            Editor.CaretPosition = Editor.Selection.End;
        }
        const string Filler = "The quick brown fox jumps over the lazy dog while the committee reviews the quarterly figures and drafts recommendations. ";
        Paragraph FindParagraph(string text) => DocHelpers.AllParagraphs(Editor.Document.Blocks).FirstOrDefault(p => new TextRange(p.ContentStart, p.ContentEnd).Text.Contains(text));
        Unit Measured(TextElement el) => MeasureUnits()?.FirstOrDefault(u => ReferenceEquals(u.Element, el));
        bool Landed(PageInfo p) => p.FirstBlock == null || Measured(p.FirstBlock) is Unit u
                                   && Math.Abs((u.PadInside ? u.Top + u.Pad : u.Top) - p.ContentTop) < 1;

        step("pages: layout padding installed", () => LayoutPadding.IsAvailable);

        // ---- screen vs print, on the sample documents ----
        foreach (var name in new[] { "sample.docx", "large.docx" })
        {
            var path = Path.Combine(tests, name);
            int screen = -1, print = -1;
            string error = null;
            try
            {
                OpenFile(path);
                RepaginateNow(true);
                screen = _pages.Count;
                print = ComputePages(CreatePaginator());
            }
            catch (Exception ex) { error = ex.Message; }
            step($"pages: {name}: {screen} pages on screen, {print} printed", () => error == null && screen > 0 && screen == print);
            step($"pages: {name}: every page starts at its top margin, pagination is stable", () =>
            {
                RepaginateNow(true);
                return !_lastPassChanged && _pages.All(Landed);
            });
            step($"pages: {name}: no text in margins or gaps", () =>
            {
                foreach (var u in MeasureUnits())
                {
                    double top = u.PadInside ? u.Top + u.Pad : u.Top;
                    var p = _pages[PageIndexAt(top)];
                    if (top < p.ContentTop - 1 || u.Bottom > p.ContentBottom + 1) return false;
                }
                return true;
            });
            if (name == "large.docx")
            {
                step("pages: large.docx: relayout leaves the document clean (not dirty, no undo, pads applied)",
                    () => !_dirty && !Editor.CanUndo && _padded.Count > 10 && !Title.Contains('•'));
                var sw = System.Diagnostics.Stopwatch.StartNew();
                RepaginateNow(true);
                var idle = sw.Elapsed.TotalMilliseconds;
                // Shift everything: type text at the top, then repaginate (every page boundary moves).
                Editor.CaretPosition = Editor.Document.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
                Editor.Selection.Text = Filler + Filler + Filler;
                Editor.UpdateLayout();
                sw.Restart();
                RepaginateNow(true);
                var full = sw.Elapsed.TotalMilliseconds;
                Editor.Undo();
                step($"pages: large.docx repaginate: {idle:F0} ms unchanged, {full:F0} ms after an edit on page 1 ({_pages.Count} pages)", () => idle < 500 && full < 3000);

                step("pages: saved .docx is identical with and without layout padding (preserve mode)", () =>
                {
                    RepaginateNow(true);
                    var a = Path.Combine(folder, "pages_padded.docx");
                    var b = Path.Combine(folder, "pages_unpadded.docx");
                    FileFormats.Save(Editor.Document, _page, a, _sourcePackage, _sections);
                    using (SuspendAllPageLayout()) FileFormats.Save(Editor.Document, _page, b, _sourcePackage, _sections);
                    return _padded.Count > 0 && DocumentXml(a) == DocumentXml(b);
                });
            }
        }

        // ---- undo / dirty / save / clipboard with a document typed here ----
        NewDocument(force: true);
        Editor.Focus();
        for (int i = 0; i < 40; i++) TypeAtEnd($"Filler {i}: " + Filler + Filler);
        RepaginateNow(true);
        int pagesTyped = _pages.Count;
        step($"pages: typed document spans {pagesTyped} pages; page status reads them", () =>
            pagesTyped >= 3 && _padded.Count >= 2 && PageStatus.Text.EndsWith($" of {pagesTyped}"));
        step("pages: repagination adds no undo units and doesn't mark the document dirty", () =>
        {
            _dirty = false;
            int before = UndoSwitch.Count(Editor.Document);
            foreach (var el in _padded.ToList()) WithPageLayoutChange(() => LayoutPadding.Set(el, 0));
            _padded.Clear();
            RepaginateNow(true);
            return _lastPassChanged && UndoSwitch.Count(Editor.Document) == before && before > 0 && !_dirty;
        });
        step("pages: undo after typing undoes the typing, not the pagination", () =>
        {
            Editor.CaretPosition = Editor.Document.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
            Editor.Selection.Text = "UNDO-ME " + Filler + Filler + Filler;
            RepaginateNow(true);
            var moved = _lastPassChanged;
            Editor.Undo();
            var text = DocHelpers.PlainText(Editor.Document);
            RepaginateNow(true);
            return moved && !text.Contains("UNDO-ME") && text.Contains("Filler 39") && text.Contains("Filler 0") && _pages.Count == pagesTyped;
        });
        step("pages: .rtf save and Clone carry no layout padding", () =>
        {
            RepaginateNow(true);
            var a = Path.Combine(folder, "pages_padded.rtf");
            var b = Path.Combine(folder, "pages_unpadded.rtf");
            SaveTo(a);
            using (SuspendAllPageLayout()) FileFormats.Save(Editor.Document, _page, b, null, _sections);
            var from = DocHelpers.PadTargets(Editor.Document.Blocks).ToList();
            var to = DocHelpers.PadTargets(DocHelpers.Clone(Editor.Document).Blocks).ToList();
            bool cloneClean = from.Count == to.Count && Enumerable.Range(0, from.Count)
                .All(i => !_padded.Contains(from[i]) || to[i].Padding.Top < 0.5);
            return _padded.Count > 0 && File.ReadAllBytes(a).SequenceEqual(File.ReadAllBytes(b)) && cloneClean;
        });
        step("pages: copied rich text (copy/cut/drag data) carries no layout padding", () =>
        {
            Editor.SelectAll();
            var range = new TextRange(Editor.Selection.Start, Editor.Selection.End);
            string Save(string format) { var ms = new MemoryStream(); range.Save(ms, format); return System.Text.Encoding.UTF8.GetString(ms.ToArray()); }
            string padded = Save(DataFormats.Xaml), clean;
            using (SuspendAllPageLayout()) clean = Save(DataFormats.Xaml);
            // What WPF's copy puts on the clipboard (effective values, pads included), then the Copying event.
            var data = new DataObject();
            data.SetData(DataFormats.Xaml, padded);
            data.SetData(DataFormats.Rtf, Save(DataFormats.Rtf));
            Editor.RaiseEvent(new DataObjectCopyingEventArgs(data, false));
            var copied = data.GetData(DataFormats.Xaml) as string;
            Editor.CaretPosition = Editor.Document.ContentEnd;
            return padded != clean && copied == clean && _padded.Count > 0 && Save(DataFormats.Xaml) == padded;
        });
        step("pages: clicking in a page gap puts the caret on that page's last line", () =>
        {
            var p = _pages[0];
            PlaceCaretNear(new Point(300, p.Top + p.Height + PageFrontLayer.Gap / 2));
            var r = Editor.CaretPosition.GetCharacterRect(LogicalDirection.Forward);
            return CaretPageIndex() == 0 && Math.Abs(r.Bottom - p.LastBottom) < 30;
        });
        step("pages: Go To page moves the caret to the top of that page", () =>
        {
            GoToPageNumber(3);
            return CaretPageIndex() == 2 && PageStatus.Text.StartsWith("Page 3 of");
        });

        // ---- headers and footers ----
        var footerDoc = DocHelpers.CreateDocument();
        var line = new Paragraph { TextAlignment = TextAlignment.Center };
        line.Inlines.Add(new Run("Page "));
        var pageField = new Run("1");
        DocumentSections.SetFieldCode(pageField, "PAGE");
        line.Inlines.Add(pageField);
        line.Inlines.Add(new Run(" of "));
        var countField = new Run("1");
        DocumentSections.SetFieldCode(countField, "NUMPAGES");
        line.Inlines.Add(countField);
        footerDoc.Blocks.Add(line);
        var footer = new HeaderFooterContent { Document = footerDoc };
        _sections.Final.HeadersFooters[(HeaderFooterKind.Footer, HeaderFooterType.Default)] = footer;
        RefreshHeadersFooters();
        step("pages: footer shows Page X of Y on screen", () =>
        {
            GoToPageNumber(2);
            UpdateLayout();
            UpdateHeaderFooterVisuals();
            var n = _pages.Count;
            return _pages.All(p => p.Footer == footer) && _hfVisuals.TryGetValue((1, HeaderFooterKind.Footer), out var v)
                   && HeaderFooterRenderer.DrawnText(v.Visual).Contains($"Page 2 of {n}")
                   && DocHelpers.PlainText(HeaderFooterRenderer.BuildDocument(footer, 3, n)).Contains($"Page 3 of {n}");
        });
        step("pages: footer is printed on every page", () =>
        {
            var paginator = CreatePaginator();
            var n = ComputePages(paginator);
            return n == _pages.Count && HeaderFooterRenderer.DrawnText(paginator.GetPage(1).Visual).Contains($"Page 2 of {n}");
        });
        step("pages: page numbering restarts (PageNumberStart)", () =>
        {
            _sections.Final.PageNumberStart = 5;
            RepaginateNow(true);
            UpdateHeaderFooterVisuals();
            var ok = _pages[0].PageNumber == 5 && _pages[1].PageNumber == 6
                     && DocHelpers.PlainText(HeaderFooterRenderer.BuildDocument(footer, _pages[0].PageNumber, _pages.Count)).Contains("Page 5 of");
            _sections.Final.PageNumberStart = null;
            return ok;
        });
        step("pages: a header taller than the top margin pushes the body down", () =>
        {
            var headerDoc = DocHelpers.CreateDocument();
            for (int i = 0; i < 6; i++) headerDoc.Blocks.Add(new Paragraph(new Run($"Header line {i}")));
            _sections.Final.HeadersFooters[(HeaderFooterKind.Header, HeaderFooterType.Default)] = new HeaderFooterContent { Document = headerDoc };
            RefreshHeadersFooters();
            RepaginateNow(true);
            var p = _pages[1];
            var ok = p.ContentTop - p.Top > _page.Margins.Top + 40 && _pages.All(Landed) && !_lastPassChanged;
            _sections.Final.HeadersFooters.Remove((HeaderFooterKind.Header, HeaderFooterType.Default));
            _sections.Final.HeadersFooters.Remove((HeaderFooterKind.Footer, HeaderFooterType.Default));
            RefreshHeadersFooters();
            return ok;
        });

        // ---- page breaks, section breaks, tables, oversized blocks ----
        NewDocument(force: true);
        Editor.Focus();
        TypeAtEnd("Before the break.");
        Formatting.InsertPageBreak(Editor);
        TypeAtEnd("After the break.", newParagraph: false);
        RepaginateNow(true);
        step("pages: page break starts a new page (screen and print)", () =>
            _pages.Count == 2 && ReferenceEquals(_pages[1].FirstBlock, FindParagraph("After the break")) && _pages.All(Landed)
            && ComputePages(CreatePaginator()) == 2);

        NewDocument(force: true);
        Editor.Focus();
        TypeAtEnd("Section one.");
        TypeAtEnd("Section two.");
        DocumentSections.SetSection(FindParagraph("Section one"), new SectionInfo { Page = _page.Clone() });
        step("pages: section breaks: next page, continuous, odd page", () =>
        {
            _sections.Final.Start = SectionStart.NextPage;
            RepaginateNow(true);
            bool next = _pages.Count == 2 && _pages[1].SectionIndex == 1 && _pages[1].FirstPageOfSection;
            _sections.Final.Start = SectionStart.Continuous;
            RepaginateNow(true);
            bool continuous = _pages.Count == 1;
            _sections.Final.Start = SectionStart.OddPage;
            RepaginateNow(true);
            bool odd = _pages.Count == 3 && _pages[1].IsBlank && _pages[2].PageNumber == 3 && ComputePages(CreatePaginator()) == 3;
            return next && continuous && odd;
        });

        NewDocument(force: true);
        Editor.Focus();
        for (int i = 0; i < 6; i++) TypeAtEnd($"Intro {i}: " + Filler + Filler);
        Formatting.InsertTable(Editor, 45, 3, _page.ContentWidth);
        RepaginateNow(true);
        step("pages: a long table breaks between rows (screen and print)", () =>
            _pages.Skip(1).Any(p => p.FirstBlock is TableRow r && r.Parent is TableRowGroup g && g.Rows.IndexOf(r) > 0)
            && _pages.All(Landed) && ComputePages(CreatePaginator()) == _pages.Count);

        NewDocument(force: true);
        Editor.Focus();
        TypeAtEnd("Short first paragraph.");
        TypeAtEnd(string.Concat(Enumerable.Repeat(Filler, 70)));
        RepaginateNow(true);
        step("pages: a paragraph taller than a page grows its page instead of hiding text", () =>
            _pages.Any(p => p.Height > _page.Height + 1) && MeasureUnits().All(u => u.Bottom <= _pages[PageIndexAt(u.Top)].ContentBottom + 1));

        NewDocument(force: true);
    }

    private static string DocumentXml(string docx)
    {
        using var zip = ZipFile.OpenRead(docx);
        using var reader = new StreamReader(zip.GetEntry("word/document.xml")!.Open());
        return reader.ReadToEnd();
    }

    #endregion
}
