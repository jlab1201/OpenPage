using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using OpenPage.Controls;
using OpenPage.Dialogs;
using OpenPage.Document;

namespace OpenPage;

/*
 * Find & Replace, navigation pane search and Go To (Phase 5).
 *  - Ctrl+F: navigation pane search box (live results with context, all matches highlighted, ▲▼, magnifier menu).
 *  - Ctrl+H / Ctrl+G / Advanced Find: the Find and Replace dialog (Dialogs/FindReplaceWindow.cs), Replace / Go To tabs.
 *  - The search engine is Document/DocSearch.cs (one plain-text index per search, Word wildcards in WordPattern.cs).
 *    Tracked deletions are not searched; Replace while Track Changes is on makes the old text a tracked deletion and the
 *    new text a tracked insertion (DocSearch.Replace with a ReplaceTracking context).
 */
public partial class MainWindow : IFindHost
{
    private SearchResultsAdorner _resultsAdorner;
    private DocSearch _searchIndex;
    private DispatcherTimer _navSearchTimer;
    private DocSearch _navSearch;
    private List<SearchHit> _navHits = new();
    private int _navCurrent = -1;
    private bool _navSelecting;
    private bool _navResultsStale;
    private int _navPagesShown = -1;

    private sealed class NavResult
    {
        private readonly DocSearch _search;
        private (string Before, string Match, string After)? _snippet;
        public SearchHit Hit { get; }
        public NavResult(DocSearch search, SearchHit hit) { _search = search; Hit = hit; }
        private (string Before, string Match, string After) S => _snippet ??= _search.Snippet(Hit);
        public string Before => S.Before;
        public string Match => S.Match;
        public string After => S.After;
    }

    private void InitSearch()
    {
        _navSearchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _navSearchTimer.Tick += (_, _) => { _navSearchTimer.Stop(); RunNavSearch(); };
        Editor.TextChanged += (_, _) =>
        {
            if (_applyingPads) return; // page view padding, not an edit
            _searchIndex = null;
            if (_resultsAdorner?.Count > 0) _resultsAdorner.SetRanges(null);
            if (!string.IsNullOrEmpty(NavSearchBox.Text)) { _navResultsStale = true; _navSearchTimer.Stop(); _navSearchTimer.Interval = TimeSpan.FromMilliseconds(900); _navSearchTimer.Start(); }
        };
        DocScroller.ScrollChanged += (_, _) => _resultsAdorner?.InvalidateVisual();
        Editor.SizeChanged += (_, _) => _resultsAdorner?.InvalidateVisual();

        NavSearchBox.TextChanged += (_, _) =>
        {
            NavSearchHint.Visibility = NavSearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            NavSearchClear.Visibility = NavSearchBox.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (_settings.Find.Incremental || NavSearchBox.Text.Length == 0)
            {
                _navSearchTimer.Stop();
                _navSearchTimer.Interval = TimeSpan.FromMilliseconds(250);
                _navSearchTimer.Start();
            }
        };
        NavSearchBox.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                if (_navSearchTimer.IsEnabled || _navResultsStale || _navSearch == null) { _navSearchTimer.Stop(); RunNavSearch(); }
                NavStep(Keyboard.Modifiers == ModifierKeys.Shift ? -1 : 1);
            }
            else if (e.Key == Key.Escape) { e.Handled = true; Editor.Focus(); }
        };
        NavSearchClear.Click += (_, _) => { NavSearchBox.Text = ""; NavSearchBox.Focus(); };
        NavSearchMenuButton.Click += (_, _) => ShowNavSearchMenu();
        NavPrevButton.Click += (_, _) => NavStep(-1);
        NavNextButton.Click += (_, _) => NavStep(1);
        NavTabHeadings.Checked += (_, _) => ShowNavTab(0);
        NavTabPages.Checked += (_, _) => ShowNavTab(1);
        NavTabResults.Checked += (_, _) => ShowNavTab(2);
        NavResultsList.ItemTemplate = (DataTemplate)XamlReader.Parse(
            "<DataTemplate xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\">" +
            "<Border Padding=\"6,6,4,7\" BorderBrush=\"#E6E6E6\" BorderThickness=\"0,0,0,1\">" +
            "<TextBlock TextWrapping=\"Wrap\" Foreground=\"#262626\">" +
            "<Run Text=\"{Binding Before, Mode=OneWay}\"/><Run Text=\"{Binding Match, Mode=OneWay}\" FontWeight=\"Bold\"/><Run Text=\"{Binding After, Mode=OneWay}\"/>" +
            "</TextBlock></Border></DataTemplate>");
        NavResultsList.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        NavResultsList.SelectionChanged += (_, _) =>
        {
            if (_navSelecting || NavResultsList.SelectedIndex < 0) return;
            SelectNavResult(NavResultsList.SelectedIndex, fromList: true);
        };
        NavPagesList.SelectionChanged += (_, _) =>
        {
            if (_navSelecting || NavPagesList.SelectedItem is not ListBoxItem { Tag: int page }) return;
            GoToPageNumber(page + 1);
        };
    }

    #region Shortcuts and entry points

    /// <summary>Ctrl+F: opens the navigation pane with the search box focused (selected text becomes the search).</summary>
    private void ShowNavigationSearch()
    {
        NavPaneCheck.IsChecked = true;
        var sel = ActiveEditor.Selection;
        if (!sel.IsEmpty && sel.Text.Length < 256 && !sel.Text.Contains('\n') && !sel.Text.Contains('\r')) NavSearchBox.Text = sel.Text;
        NavSearchBox.Focus();
        NavSearchBox.SelectAll();
        if (NavSearchBox.Text.Length > 0) { _navSearchTimer.Stop(); RunNavSearch(); }
    }

    /// <summary>Ctrl+H (Replace), Ctrl+G (Go To), Advanced Find (Find tab).</summary>
    private void ShowFindReplace(FindTab tab)
    {
        if (_findWindow == null || !_findWindow.IsLoaded)
        {
            _findWindow = new FindReplaceWindow(this) { Owner = this };
            _findWindow.Show();
        }
        var sel = ActiveEditor.Selection;
        var text = sel.IsEmpty ? (tab == FindTab.GoTo ? null : NavSearchBox.Text.Length > 0 ? NavSearchBox.Text : null) : sel.Text;
        _findWindow.ShowTab(tab, text);
        _findWindow.Activate();
    }

    private void ShowNavSearchMenu()
    {
        var menu = new ContextMenu { PlacementTarget = NavSearchMenuButton, Placement = PlacementMode.Bottom };
        void Add(string header, Action action, string glyph = null, string gesture = "")
        {
            var mi = new MenuItem { Header = header, InputGestureText = gesture };
            if (glyph != null) mi.Icon = new TextBlock { Text = glyph, FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 13 };
            mi.Click += (_, _) => action();
            menu.Items.Add(mi);
        }
        Add("Options...", ShowNavSearchOptions, "\uE713");
        Add("Advanced Find...", () => ShowFindReplace(FindTab.Find), "\uE721");
        Add("Replace...", () => ShowFindReplace(FindTab.Replace), null, "Ctrl+H");
        Add("Go To...", () => ShowFindReplace(FindTab.GoTo), null, "Ctrl+G");
        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem { Header = "Find:", IsEnabled = false });
        Add("Graphics", () => SearchFor("^g"), "\uE8B9");
        Add("Footnotes/Endnotes", () => SearchFor("^f"), null);
        menu.IsOpen = true;
    }

    private void SearchFor(string text)
    {
        NavSearchBox.Text = text;
        _navSearchTimer.Stop();
        RunNavSearch();
    }

    private void ShowNavSearchOptions()
    {
        var dlg = new FindOptionsDialog(_settings.Find) { Owner = this };
        if (dlg.ShowDialog() != true) return;
        SaveSettings();
        RunNavSearch();
    }

    #endregion

    #region IFindHost

    RichTextBox IFindHost.SearchTarget => SearchTarget;

    private RichTextBox SearchTarget => ActiveEditor;

    /// <summary>Search index of the active editor; the body's is cached until the next edit.</summary>
    public DocSearch SearchIndex()
    {
        var target = SearchTarget;
        if (target != Editor) return new DocSearch(target.Document, includeDeleted: false);
        if (_searchIndex == null || _searchIndex.Document != Editor.Document) _searchIndex = new DocSearch(Editor.Document, includeDeleted: false);
        return _searchIndex;
    }

    void IFindHost.ShowMatch(TextRange range)
    {
        var target = SearchTarget;
        target.Selection.Select(range.Start, range.End);
        if (target == Editor) ScrollIntoView(range.Start);
    }

    public int HighlightAll(FindOptions options)
    {
        EnsureResultsAdorner();
        if (options == null || !options.IsValid || SearchTarget != Editor)
        {
            _resultsAdorner?.SetRanges(null);
            return 0;
        }
        var search = SearchIndex();
        var hits = search.FindAll(options);
        _resultsAdorner?.SetRanges(RangesOf(search, hits));
        return hits.Count;
    }

    private static List<(TextPointer, TextPointer)> RangesOf(DocSearch search, List<SearchHit> hits)
    {
        var list = new List<(TextPointer, TextPointer)>(hits.Count);
        foreach (var h in hits)
        {
            var s = search.PointerAt(h.Index, false);
            var e = search.PointerAt(h.End, true);
            if (s != null && e != null) list.Add((s, e));
        }
        return list;
    }

    private void EnsureResultsAdorner()
    {
        if (_resultsAdorner != null) return;
        var layer = AdornerLayer.GetAdornerLayer(Editor);
        if (layer == null) return;
        _resultsAdorner = new SearchResultsAdorner(Editor, RevisionViewport);
        layer.Add(_resultsAdorner);
    }

    ReplaceTracking IFindHost.ReplaceTracking => CurrentReplaceTracking();


    /// <summary>Replacements are tracked like typing when Track Changes is on (body only).</summary>
    private ReplaceTracking CurrentReplaceTracking() => Tracking && SearchTarget == Editor
        ? new ReplaceTracking { Author = RevisionAuthor, InsertKey = () => MyRevisionKey(RevisionKind.Insert), DeleteKey = () => MyRevisionKey(RevisionKind.Delete) }
        : null;

    Color IFindHost.HighlightColor => _highlightColor ?? Colors.Yellow;

    public IReadOnlyList<(string Id, string Name)> StyleChoices()
    {
        var list = DocStyles.All.Select(s => (s.Id, char.ToUpper(s.Name[0]) + s.Name[1..])).ToList();
        foreach (var p in DocHelpers.AllParagraphs(Editor.Document.Blocks))
            if (p.Tag is string id && !list.Any(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase)))
                list.Add((id, id));
        return list;
    }

    FindSettings IFindHost.Settings => _settings.Find ??= new FindSettings();

    void IFindHost.SaveSettings() => SaveSettings();

    private void SaveSettings()
    {
        if (!App.TestMode) _settings.Save();
    }

    #endregion

    #region Navigation pane search

    private void ShowNavTab(int index)
    {
        if (NavHeadingsView == null) return;
        NavHeadingsView.Visibility = index == 0 ? Visibility.Visible : Visibility.Collapsed;
        NavPagesList.Visibility = index == 1 ? Visibility.Visible : Visibility.Collapsed;
        NavResultsView.Visibility = index == 2 ? Visibility.Visible : Visibility.Collapsed;
        if (index == 1) RefreshNavPages();
    }

    /// <summary>The options of the navigation pane search (Options... dialog; shared with the Find dialog's settings).</summary>
    private FindOptions NavOptions(string text)
    {
        var o = new FindOptions { Text = text };
        (_settings.Find ??= new FindSettings()).CopyTo(o);
        o.Direction = FindDirection.All;
        return o;
    }

    /// <summary>Runs the search box's search: results list, count, highlights.</summary>
    private void RunNavSearch()
    {
        _navResultsStale = false;
        var text = NavSearchBox.Text;
        _navHits = new List<SearchHit>();
        _navCurrent = -1;
        NavResultsList.ItemsSource = null;
        if (string.IsNullOrEmpty(text))
        {
            _navSearch = null;
            _resultsAdorner?.SetRanges(null);
            NavResultsText.Text = "Search for text, or use the magnifying glass to find anything else.";
            UpdateNavButtons();
            return;
        }
        var options = NavOptions(text);
        try
        {
            _navSearch = new DocSearch(Editor.Document, includeDeleted: false);
            _searchIndex = _navSearch;
            _navHits = _navSearch.FindAll(options);
        }
        catch (PatternException ex)
        {
            _navSearch = null;
            NavResultsText.Text = ex.Message;
            _resultsAdorner?.SetRanges(null);
            UpdateNavButtons();
            NavTabResults.IsChecked = true;
            return;
        }
        EnsureResultsAdorner();
        _resultsAdorner?.SetRanges(_settings.Find.HighlightAll ? RangesOf(_navSearch, _navHits) : null);
        const int MaxListed = 5000;
        NavResultsList.ItemsSource = _navHits.Take(MaxListed).Select(h => new NavResult(_navSearch, h)).ToList();
        // The first result after the caret becomes "current" (like Word).
        var caret = _navSearch.IndexOf(Editor.Selection.Start);
        _navCurrent = _navHits.Count == 0 ? -1 : Math.Max(0, _navHits.FindIndex(h => h.Index >= caret));
        UpdateNavResultText();
        UpdateNavButtons();
        NavTabResults.IsChecked = true;
    }

    private void UpdateNavResultText()
    {
        var n = _navHits.Count;
        NavResultsText.Text = n == 0 ? "No matches. Check your spelling, or use the magnifying glass to change the search options."
            : _navCurrent >= 0 && NavResultsList.SelectedIndex >= 0 ? $"Result {_navCurrent + 1} of {n}"
            : n == 1 ? "1 result" : $"{n:N0} results";
    }

    private void UpdateNavButtons()
    {
        NavPrevButton.IsEnabled = NavNextButton.IsEnabled = _navHits.Count > 0;
    }

    /// <summary>▲ / ▼ (and Enter in the search box): previous / next result, wrapping around.</summary>
    private void NavStep(int direction)
    {
        if (_navHits.Count == 0) return;
        int index;
        if (NavResultsList.SelectedIndex < 0)
        {
            // From the caret.
            var pos = _navSearch.IndexOf(direction > 0 ? Editor.Selection.End : Editor.Selection.Start);
            index = direction > 0 ? _navHits.FindIndex(h => h.Index >= pos) : _navHits.FindLastIndex(h => h.End <= pos);
            if (index < 0) index = direction > 0 ? 0 : _navHits.Count - 1;
        }
        else index = (_navCurrent + direction + _navHits.Count) % _navHits.Count;
        SelectNavResult(index, fromList: false);
    }

    private void SelectNavResult(int index, bool fromList)
    {
        if (index < 0 || index >= _navHits.Count || _navSearch == null) return;
        if (_navResultsStale) { RunNavSearch(); if (index >= _navHits.Count) return; }
        _navCurrent = index;
        var range = _navSearch.RangeOf(_navHits[index]);
        if (range != null)
        {
            Editor.Selection.Select(range.Start, range.End);
            ScrollIntoView(range.Start);
        }
        _resultsAdorner?.SetCurrent(index);
        if (!fromList && index < (NavResultsList.ItemsSource as System.Collections.IList)?.Count)
        {
            _navSelecting = true;
            NavResultsList.SelectedIndex = index;
            NavResultsList.ScrollIntoView(NavResultsList.SelectedItem);
            _navSelecting = false;
        }
        UpdateNavResultText();
    }

    /// <summary>Pages tab: one thumbnail per page (a live picture of the page) with its number.</summary>
    private void RefreshNavPages()
    {
        if (NavPagesList.Visibility != Visibility.Visible) return;
        var count = Math.Max(1, _pages.Count);
        if (_navPagesShown == count && NavPagesList.Items.Count == count) return;
        _navPagesShown = count;
        _navSelecting = true;
        NavPagesList.Items.Clear();
        for (int i = 0; i < count; i++)
        {
            var page = i < _pages.Count ? _pages[i] : null;
            double w = page?.Width ?? _page.Width, h = page?.Height ?? _page.Height, top = page?.Top ?? 0;
            const double thumbWidth = 130;
            var brush = new VisualBrush(PageHost)
            {
                ViewboxUnits = BrushMappingMode.Absolute,
                Viewbox = new Rect(0, top, w, h),
                Stretch = Stretch.Uniform,
            };
            RenderOptions.SetCachingHint(brush, CachingHint.Cache);
            var thumb = new Rectangle { Width = thumbWidth, Height = thumbWidth * h / Math.Max(1, w), Fill = brush, Stroke = new SolidColorBrush(Color.FromRgb(0xC8, 0xC8, 0xC8)), StrokeThickness = 1 };
            var panel = new StackPanel { Margin = new Thickness(0, 8, 0, 4) };
            panel.Children.Add(new Border { Background = Brushes.White, Child = thumb, HorizontalAlignment = HorizontalAlignment.Center });
            panel.Children.Add(new TextBlock { Text = (i + 1).ToString(), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 3, 0, 0), Foreground = (Brush)FindResource("SubtleTextBrush") });
            NavPagesList.Items.Add(new ListBoxItem { Content = panel, Tag = i, ToolTip = $"Page {i + 1}", HorizontalContentAlignment = HorizontalAlignment.Center });
        }
        var current = Math.Clamp(CaretPageIndex(), 0, count - 1);
        NavPagesList.SelectedIndex = current;
        _navSelecting = false;
    }

    #endregion

    #region Go To

    IReadOnlyList<string> IFindHost.GoToNames(GoToTarget what) => what switch
    {
        GoToTarget.Bookmark => GoToBookmarkNames(),
        GoToTarget.Comment => new[] { "Any reviewer" }.Concat(_threads.Select(t => t.Author).Where(a => !string.IsNullOrEmpty(a)).Distinct()).ToList(),
        _ => null,
    };

    private static readonly Regex BookmarkName = new("<w:bookmarkStart\\b[^>]*\\bw:name=\"([^\"]*)\"", RegexOptions.Compiled);

    /// <summary>Bookmarks kept from the file (hidden ones, starting with "_", are left out like Word).</summary>
    private List<(string Name, InlineUIContainer Container)> Bookmarks()
    {
        var list = new List<(string, InlineUIContainer)>();
        for (var p = Editor.Document.ContentStart; p != null; p = p.GetNextContextPosition(LogicalDirection.Forward))
        {
            if (p.GetPointerContext(LogicalDirection.Forward) != TextPointerContext.ElementStart) continue;
            if (p.GetAdjacentElement(LogicalDirection.Forward) is InlineUIContainer { Child: OpaqueElement { Kind: OpaqueKind.Hidden } o } c && o.Xml != null && o.Xml.Contains("bookmarkStart"))
                foreach (Match m in BookmarkName.Matches(o.Xml))
                {
                    var name = System.Net.WebUtility.HtmlDecode(m.Groups[1].Value);
                    if (!name.StartsWith('_')) list.Add((name, c));
                }
        }
        return list;
    }

    private List<string> GoToBookmarkNames() => Bookmarks().Select(b => b.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();

    private List<Paragraph> HeadingParagraphs() => DocHelpers.AllParagraphs(Editor.Document.Blocks).Where(p =>
    {
        var style = DocStyles.Find(p.Tag as string);
        var level = style?.OutlineLevel ?? -1;
        if (level < 0) level = Ooxml.GetOutlineLevel(p);
        return level >= 0 && new TextRange(p.ContentStart, p.ContentEnd).Text.Trim().Length > 0;
    }).ToList();

    private static IEnumerable<Table> AllTables(BlockCollection blocks)
    {
        foreach (var b in blocks)
        {
            switch (b)
            {
                case Table t:
                    yield return t;
                    foreach (var c in t.RowGroups.SelectMany(g => g.Rows).SelectMany(r => r.Cells))
                        foreach (var inner in AllTables(c.Blocks)) yield return inner;
                    break;
                case Section s:
                    foreach (var x in AllTables(s.Blocks)) yield return x;
                    break;
                case List l:
                    foreach (var x in l.ListItems.SelectMany(i => AllTables(i.Blocks))) yield return x;
                    break;
            }
        }
    }

    private List<TextElement> Graphics()
    {
        var list = new List<TextElement>();
        for (var p = Editor.Document.ContentStart; p != null; p = p.GetNextContextPosition(LogicalDirection.Forward))
        {
            if (p.GetPointerContext(LogicalDirection.Forward) != TextPointerContext.ElementStart) continue;
            var el = p.GetAdjacentElement(LogicalDirection.Forward);
            if (el is InlineUIContainer { Child: Image or OpaqueElement { Kind: OpaqueKind.Drawing } } or BlockUIContainer { Child: Image })
                list.Add((TextElement)el);
        }
        return list;
    }

    /// <summary>Parses a Go To value: (absolute number, relative steps). Empty = one step in <paramref name="direction"/>.</summary>
    private static bool ParseGoTo(string value, int direction, out int? absolute, out int relative)
    {
        absolute = null;
        relative = 0;
        value = (value ?? "").Trim().Replace('\u2013', '-');
        if (value.Length == 0) { relative = direction == 0 ? 1 : direction; return true; }
        if (value[0] is '+' or '-')
        {
            var rest = value[1..].Trim();
            var n = rest.Length == 0 ? 1 : int.TryParse(rest, out var k) ? k : -1;
            if (n < 0) return false;
            relative = value[0] == '+' ? n : -n;
            return true;
        }
        if (!int.TryParse(value, out var abs) || abs < 0) return false;
        if (direction != 0) { relative = direction; return true; } // Previous / Next ignore an absolute number
        absolute = abs;
        return true;
    }

    /// <summary>Go To over a list of items in document order (each identified by its start position).</summary>
    private string GoToInList<T>(IReadOnlyList<T> items, Func<T, TextPointer> startOf, Action<T> go, string what, string value, int direction)
    {
        if (items.Count == 0) return $"The document has no {what}s.";
        if (!ParseGoTo(value, direction, out var absolute, out var relative)) return $"Enter a valid {what} number, or + and \u2013 with a number.";
        int index;
        if (absolute is int n)
        {
            if (n < 1 || n > items.Count) return $"There is no {what} {n} in the document (it has {items.Count}).";
            index = n - 1;
        }
        else
        {
            var caret = Editor.Selection.Start;
            if (relative > 0)
            {
                var next = -1;
                for (int i = 0; i < items.Count; i++) if (startOf(items[i])?.CompareTo(caret) > 0) { next = i; break; }
                if (next < 0) return $"There are no more {what}s after this point.";
                index = next + relative - 1;
            }
            else
            {
                var prev = -1;
                // An item the caret sits just after (where Go To put it) is the current one, not the previous one.
                for (int i = items.Count - 1; i >= 0; i--)
                    if (startOf(items[i]) is TextPointer s && (s.GetNextInsertionPosition(LogicalDirection.Forward) ?? s).CompareTo(caret) < 0) { prev = i; break; }
                if (prev < 0) return $"There are no more {what}s before this point.";
                index = prev + relative + 1;
            }
            index = Math.Clamp(index, 0, items.Count - 1);
        }
        go(items[index]);
        return null;
    }

    private void MoveCaret(TextPointer p, TextPointer selectEnd = null)
    {
        if (p == null) return;
        if (IsEditingHeaderFooter) EndHeaderFooterEdit(restoreCaret: false);
        Editor.Selection.Select(p, selectEnd ?? p);
        ScrollIntoView(p);
    }

    string IFindHost.GoTo(GoToTarget what, string value, int direction) => GoTo(what, value, direction);

    /// <summary>Go To tab: moves to a page, section, line, bookmark, comment, note, heading, table or graphic.</summary>
    public string GoTo(GoToTarget what, string value, int direction)
    {
        RepaginateNow(true);
        switch (what)
        {
            case GoToTarget.Page:
            {
                if (!ParseGoTo(value, direction, out var abs, out var rel)) return "Enter a valid page number.";
                var total = Math.Max(1, _pages.Count);
                var target = abs ?? CaretPageIndex() + 1 + rel;
                if (abs is int a && (a < 1 || a > total)) return $"There is no page {a}; the document has {total} page{(total == 1 ? "" : "s")}.";
                GoToPageNumber(Math.Clamp(target, 1, total));
                return null;
            }
            case GoToTarget.Section:
            {
                var sections = _sections.Enumerate(Editor.Document);
                var starts = new List<TextPointer> { Editor.Document.ContentStart.GetInsertionPosition(LogicalDirection.Forward) };
                for (int i = 0; i < sections.Count - 1; i++)
                    if (sections[i].End?.ElementEnd.GetNextInsertionPosition(LogicalDirection.Forward) is TextPointer s) starts.Add(s);
                return GoToInList(starts, s => s, s => MoveCaret(s), "section", value, direction);
            }
            case GoToTarget.Line:
            {
                if (!ParseGoTo(value, direction, out var abs, out var rel)) return "Enter a valid line number.";
                if (abs is int n)
                {
                    var start = Editor.Document.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
                    var line = n <= 1 ? start : start.GetLineStartPosition(n - 1, out var moved) is TextPointer l && moved == n - 1 ? l : null;
                    if (line == null) return $"There is no line {n} in the document.";
                    MoveCaret(line);
                    return null;
                }
                var target = Editor.Selection.Start.GetLineStartPosition(rel, out var steps);
                if (target == null || steps == 0) return rel > 0 ? "There are no more lines after this point." : "There are no more lines before this point.";
                MoveCaret(target);
                return null;
            }
            case GoToTarget.Bookmark:
            {
                var marks = Bookmarks();
                if (marks.Count == 0) return "The document has no bookmarks.";
                if (string.IsNullOrWhiteSpace(value)) return "Enter a bookmark name.";
                var hit = marks.FirstOrDefault(b => string.Equals(b.Name, value.Trim(), StringComparison.OrdinalIgnoreCase));
                if (hit.Container == null) return $"There is no bookmark named \"{value.Trim()}\".";
                MoveCaret(hit.Container.ElementEnd);
                return null;
            }
            case GoToTarget.Comment:
            {
                var reviewer = string.IsNullOrWhiteSpace(value) || value == "Any reviewer" ? null : value.Trim();
                var threads = _threads.Where(t => reviewer == null || string.Equals(t.Author, reviewer, StringComparison.OrdinalIgnoreCase)).ToList();
                if (threads.Count == 0 && reviewer != null) return $"There are no comments by {reviewer}.";
                return GoToInList(threads, t => RangeOf(t)?.Start, t => SelectComment(t, focusBody: false), "comment", "", direction == 0 ? 1 : direction);
            }
            case GoToTarget.Footnote:
            case GoToTarget.Endnote:
            {
                var kind = what == GoToTarget.Footnote ? NoteKind.Footnote : NoteKind.Endnote;
                var refs = NoteOps.Scan(Editor.Document).Where(r => r.Ref.Note?.Kind == kind).Select(r => r.Container).ToList();
                return GoToInList(refs, c => c.ElementStart, c => MoveCaret(c.ElementEnd), kind == NoteKind.Footnote ? "footnote" : "endnote", value, direction);
            }
            case GoToTarget.Heading:
                return GoToInList(HeadingParagraphs(), p => p.ContentStart, p => MoveCaret(p.ContentStart.GetInsertionPosition(LogicalDirection.Forward)), "heading", value, direction);
            case GoToTarget.Table:
                return GoToInList(AllTables(Editor.Document.Blocks).ToList(), t => t.ContentStart,
                    t => MoveCaret(t.ContentStart.GetInsertionPosition(LogicalDirection.Forward)), "table", value, direction);
            case GoToTarget.Graphic:
                return GoToInList(Graphics(), g => g.ElementStart, g => MoveCaret(g.ElementStart, g.ElementEnd), "graphic", value, direction);
        }
        return null;
    }

    #endregion
}
