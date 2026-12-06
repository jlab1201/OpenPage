using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using OpenPage.Controls;
using OpenPage.Document;

namespace OpenPage;

/*
 * In-place header/footer editing, like Word's header/footer mode.
 *
 *  - Entering: double-click a page's top/bottom margin (PageFront → HeaderFooterDoubleClick), Insert › Header / Footer /
 *    Page Number, or the contextual "Header & Footer" tab. A RichTextBox (_hfBox) is placed exactly over that page's
 *    header (top-anchored) or footer (bottom-anchored) in HeaderFooterLayer, showing the content the page resolves to
 *    (section + first/even/default; DocumentSections.Resolve). The page's read-only rendering is hidden (_hfHidden),
 *    the body is dimmed and read-only, and Word's dashed boundary with its blue tab label is drawn.
 *  - The box edits the model's FlowDocument directly (HeaderFooterContent.Document), so "Same as Previous" content is
 *    shared exactly like in Word. A page without content starts on a fresh document and only gets a HeaderFooterContent
 *    (SectionOps.GetOrCreateHeaderFooter) on the first real change, so an untouched empty header is never written.
 *  - Command routing: ActiveEditor is the box while editing, otherwise Editor. The Home/Insert/Layout handlers, keyboard
 *    shortcuts, Font/Paragraph dialogs and the rulers use ActiveEditor; ribbon buttons bound to Editor through
 *    CommandTarget (Paste/Cut/Copy/Undo/Redo/indent/Select All) are retargeted while editing. Built-in RichTextBox
 *    shortcuts (Ctrl+B, Ctrl+Z...) act on the focused box, which has its own undo stack.
 *  - Every change marks the content dirty (the writer rewrites only dirty parts) and the document dirty; the pages
 *    re-render shortly after (RefreshHeadersFooters), so other pages showing the same content and the body position
 *    (a taller header pushes the body down) follow while typing.
 *  - Leaving: Esc, double-click in the body, or Close Header and Footer; the body caret comes back where it was.
 */
public partial class MainWindow
{
    private bool _hfMode;
    private RichTextBox _hfBox;
    private int _hfPage;
    private HeaderFooterKind _hfKind;
    private int _hfSection;
    private HeaderFooterType _hfType;
    private HeaderFooterContent _hfContent;       // null until the first change when the page had no content
    private TextPointer _hfBodyStart, _hfBodyEnd;  // body selection to restore on exit
    private TabItem _hfPreviousTab;
    private DispatcherTimer _hfTimer;
    private List<ButtonBase> _hfCommandButtons;

    /// <summary>True while a header or footer is being edited in place.</summary>
    public bool IsEditingHeaderFooter => _hfMode;

    /// <summary>The editor that formatting and insert commands act on: the header/footer box while editing, a focused comment box (MainWindow.Comments.cs), else the body.</summary>
    private RichTextBox ActiveEditor => _hfBox ?? _noteBox ?? _commentBox ?? _shapeBox ?? Editor; // note: MainWindow.Notes.cs, comment: MainWindow.Comments.cs, shape text: MainWindow.Shapes.cs

    private void InitHeaderFooter()
    {
        _hfTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
        _hfTimer.Tick += (_, _) => { _hfTimer.Stop(); RefreshHeadersFooters(); };
        HeaderFooterDoubleClick += (page, kind) => BeginHeaderFooterEdit(page.Index, kind, _lastPageClick);
        PagesChanged += PositionHeaderFooterBox;
        Editor.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (!_hfMode) return;
            e.Handled = true; // the dimmed body is inactive; a double-click goes back to it (like Word)
            if (e.ClickCount != 2) return;
            var pt = e.GetPosition(Editor);
            EndHeaderFooterEdit(restoreCaret: false);
            if (Editor.GetPositionFromPoint(pt, true) is TextPointer pos) Editor.CaretPosition = pos;
        };
    }

    #region Entering and leaving

    private static HeaderFooterType TypeOf(PageInfo page, IReadOnlyList<SectionInfo> ordered, DocumentSections sections)
    {
        var sec = ordered[Math.Clamp(page.SectionIndex, 0, ordered.Count - 1)];
        return page.FirstPageOfSection && sec.DifferentFirstPage ? HeaderFooterType.First
             : sections.DifferentOddEven && page.PageNumber % 2 == 0 ? HeaderFooterType.Even
             : HeaderFooterType.Default;
    }

    /// <summary>Edits the header or footer of a page in place (switches when another one is being edited).</summary>
    /// <param name="click">Where the user clicked (Editor coordinates): the caret goes there.</param>
    public void BeginHeaderFooterEdit(int pageIndex, HeaderFooterKind kind, Point? click = null)
    {
        if (RefuseWhileLocked()) return; // a protected .docx (MainWindow.Password.cs)
        if (_pages.Count == 0) RepaginateNow(true);
        if (_pages.Count == 0) return;
        if (_hfMode)
        {
            if (CloseHeaderFooterBox()) RefreshHeadersFooters();
        }
        else
        {
            _hfBodyStart = Editor.Selection.Start;
            _hfBodyEnd = Editor.Selection.End;
            _hfPreviousTab = Ribbon.SelectedItem as TabItem;
        }

        pageIndex = Math.Clamp(pageIndex, 0, _pages.Count - 1);
        var page = _pages[pageIndex];
        var ordered = _sections.Ordered(Editor.Document);
        _hfPage = pageIndex;
        _hfKind = kind;
        _hfSection = Math.Clamp(page.SectionIndex, 0, ordered.Count - 1);
        _hfType = TypeOf(page, ordered, _sections);
        _hfContent = kind == HeaderFooterKind.Header ? page.Header : page.Footer;
        var doc = _hfContent?.Document ?? SectionOps.CreateDefaultHeaderFooterDocument(Editor.Document);
        ShowFieldResults(doc, page.PageNumber, _pages.Count); // cached results only; not an edit
        EmbeddedRepair.Stamp(doc); // keys for undo repair, before the box owns the document (MainWindow.UndoRepair.cs)

        var box = new RichTextBox
        {
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Padding = new Thickness(0),
            AcceptsTab = true,
            IsDocumentEnabled = true,
            IsInactiveSelectionHighlightEnabled = true,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            FocusVisualStyle = null,
            Document = doc,
        };
        doc.PagePadding = new Thickness(0); // RichTextBox imposes side padding on assignment
        TextOptions.SetTextFormattingMode(box, TextFormattingMode.Ideal);
        box.SpellCheck.IsEnabled = SpellCheckBox.IsChecked == true;
        box.TextChanged += HeaderFooterBox_TextChanged;
        EmbeddedRepair.Attach(box);
        box.PreviewTextInput += (_, _) => MoveCaretOutOfField(box);
        box.SelectionChanged += HeaderFooterBox_SelectionChanged;
        box.SizeChanged += (_, _) => PositionHeaderFooterBox();
        box.Loaded += (_, _) => doc.PagePadding = new Thickness(0); // the template re-imposes RichTextBox's 5px padding
        box.PreviewMouseLeftButtonUp += Editor_PreviewMouseLeftButtonUp; // format painter
        box.AddHandler(Hyperlink.RequestNavigateEvent, new System.Windows.Navigation.RequestNavigateEventHandler(Hyperlink_RequestNavigate));
        HeaderFooterLayer.Children.Add(box);
        _hfBox = box;
        _hfHidden = (pageIndex, kind);

        if (!_hfMode)
        {
            _hfMode = true;
            Editor.IsReadOnly = true;
            Editor.Opacity = 0.5;
            HeaderFooterTab.Visibility = Visibility.Visible;
            Ribbon.SelectedItem = HeaderFooterTab;
        }
        RetargetCommandButtons(box);
        UpdateHeaderFooterVisuals();
        PositionHeaderFooterBox();
        UpdateLayout();
        PositionHeaderFooterBox();
        UpdateHeaderFooterRibbon();

        box.Focus();
        Keyboard.Focus(box);
        if (click is Point pt) PlaceHeaderFooterCaret(pt);
        else box.CaretPosition = doc.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
        EnsureHeaderFooterVisible();
        UpdateToolbar();
        UpdateRulers();
    }

    /// <summary>Leaves header/footer mode: pages re-render and the body caret returns.</summary>
    public void EndHeaderFooterEdit(bool restoreCaret = true)
    {
        if (!_hfMode) return;
        CloseHeaderFooterBox();
        _hfMode = false;
        _hfHidden = null;
        HeaderFooterLayer.ClearMarker();
        Editor.IsReadOnly = false;
        Editor.ClearValue(OpacityProperty);
        RetargetCommandButtons(Editor);
        if (Ribbon.SelectedItem == HeaderFooterTab)
            Ribbon.SelectedItem = _hfPreviousTab != null && _hfPreviousTab != HeaderFooterTab ? _hfPreviousTab : Ribbon.Items[0];
        HeaderFooterTab.Visibility = Visibility.Collapsed;
        RefreshHeadersFooters();
        if (restoreCaret && _hfBodyStart != null && _hfBodyStart.IsInSameDocument(Editor.Document.ContentStart))
        {
            try { Editor.Selection.Select(_hfBodyStart, _hfBodyEnd); } catch (ArgumentException) { }
        }
        _hfBodyStart = _hfBodyEnd = null;
        Editor.Focus();
        UpdateToolbar();
        UpdateRulers();
    }

    /// <summary>Removes the box (the mode stays). True when a re-render was still pending.</summary>
    private bool CloseHeaderFooterBox()
    {
        var pending = _hfTimer.IsEnabled;
        _hfTimer.Stop();
        var box = _hfBox;
        if (box == null) return pending;
        _hfBox = null;
        box.TextChanged -= HeaderFooterBox_TextChanged;
        box.SelectionChanged -= HeaderFooterBox_SelectionChanged;
        box.Document = new FlowDocument(); // a FlowDocument can belong to one RichTextBox only; free the model's
        HeaderFooterLayer.Children.Remove(box);
        return pending;
    }

    /// <summary>
    /// --tab "Header &amp; Footer" (or "Footer"): the contextual tab only exists while editing, so this enters editing of
    /// the header (footer) of the page at the top of the window once the document is laid out.
    /// </summary>
    private bool SelectHeaderFooterTab(string name)
    {
        HeaderFooterKind kind;
        if (string.Equals(name, "Header & Footer", StringComparison.OrdinalIgnoreCase) || string.Equals(name, "Header", StringComparison.OrdinalIgnoreCase)) kind = HeaderFooterKind.Header;
        else if (string.Equals(name, "Footer", StringComparison.OrdinalIgnoreCase)) kind = HeaderFooterKind.Footer;
        else return false;
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
        {
            RepaginateNow(true);
            UpdateLayout();
            var top = DocScroller.TranslatePoint(new Point(0, 40), Editor);
            BeginHeaderFooterEdit(PageAt(top)?.Index ?? 0, kind);
        });
        return true;
    }

    /// <summary>Scrolls so the whole header/footer being edited is visible (Go to Footer, Next, menus).</summary>
    private void EnsureHeaderFooterVisible()
    {
        if (_hfBox == null || !IsLoaded) return;
        UpdateLayout();
        double top, bottom;
        try
        {
            top = _hfBox.TranslatePoint(new Point(), DocScroller).Y;
            bottom = _hfBox.TranslatePoint(new Point(0, _hfBox.ActualHeight), DocScroller).Y;
        }
        catch (InvalidOperationException) { return; }
        if (top >= 0 && bottom <= DocScroller.ViewportHeight) return;
        DocScroller.ScrollToVerticalOffset(_hfKind == HeaderFooterKind.Header
            ? DocScroller.VerticalOffset + top - 96                                   // header near the top of the window
            : DocScroller.VerticalOffset + bottom - DocScroller.ViewportHeight + 96); // footer near the bottom
    }

    /// <summary>Re-opens the header/footer of the same page (after the model changed under it).</summary>
    private void ReloadHeaderFooter(Action change)
    {
        var (page, kind) = (_hfPage, _hfKind);
        CloseHeaderFooterBox();
        change();
        MarkDirty();
        _changedSinceAutosave = true;
        RefreshHeadersFooters();
        BeginHeaderFooterEdit(page, kind);
    }

    /// <summary>Applies pending re-rendering now (tests, and before reading the pages).</summary>
    private void FlushHeaderFooterRefresh()
    {
        if (!_hfTimer.IsEnabled) return;
        _hfTimer.Stop();
        RefreshHeadersFooters();
    }

    private void HeaderFooterAreaClicked(PageInfo page, HeaderFooterKind kind, Point pt)
    {
        if (page.Index == _hfPage && kind == _hfKind && _hfBox != null)
        {
            _hfBox.Focus();
            PlaceHeaderFooterCaret(pt);
            return;
        }
        BeginHeaderFooterEdit(page.Index, kind, pt);
    }

    private void PlaceHeaderFooterCaret(Point editorPoint)
    {
        if (_hfBox == null) return;
        var p = Editor.TranslatePoint(editorPoint, _hfBox);
        p = new Point(Math.Clamp(p.X, 0, Math.Max(0, _hfBox.ActualWidth - 1)), Math.Clamp(p.Y, 1, Math.Max(1, _hfBox.ActualHeight - 2)));
        if (_hfBox.GetPositionFromPoint(p, true) is TextPointer pos) _hfBox.CaretPosition = pos;
    }

    /// <summary>Gives PAGE / NUMPAGES field runs this page's values (their cached text) so the box shows real numbers.</summary>
    private static void ShowFieldResults(FlowDocument doc, int pageNumber, int totalPages)
    {
        foreach (var r in DocHelpers.AllRuns(doc).ToList())
        {
            var value = DocumentSections.GetFieldCode(r)?.Trim().ToUpperInvariant() switch
            {
                "PAGE" => pageNumber.ToString(CultureInfo.InvariantCulture),
                "NUMPAGES" or "SECTIONPAGES" => totalPages.ToString(CultureInfo.InvariantCulture),
                _ => null,
            };
            if (value != null && r.Text != value) r.Text = value;
        }
    }

    private void HeaderFooterBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_hfBox == null || sender != _hfBox) return;
        if (_hfContent == null)
        {
            // First real change on a page that had no header/footer of this type: create it now.
            _hfContent = SectionOps.GetOrCreateHeaderFooter(_sections, Editor.Document, _hfSection, _hfKind, _hfType);
            _hfContent.Document = _hfBox.Document;
        }
        _hfContent.IsDirty = true;
        MarkDirty();
        _changedSinceAutosave = true;
        _hfTimer.Stop();
        _hfTimer.Start();
    }

    private void HeaderFooterBox_SelectionChanged(object sender, RoutedEventArgs e)
    {
        if (sender != _hfBox) return;
        UpdateToolbar();
        UpdateRulers();
    }

    #endregion

    #region Placement

    private void PositionHeaderFooterBox()
    {
        if (!_hfMode || _hfBox == null || _pages.Count == 0) return;
        _hfPage = Math.Clamp(_hfPage, 0, _pages.Count - 1);
        _hfHidden = (_hfPage, _hfKind);
        var page = _pages[_hfPage];
        var ordered = _sections.Ordered(Editor.Document);
        var sec = ordered[Math.Clamp(_hfSection, 0, ordered.Count - 1)];
        Point origin;
        try { origin = Editor.TranslatePoint(new Point(), HeaderFooterLayer); }
        catch (InvalidOperationException) { return; }
        var rect = _hfKind == HeaderFooterKind.Header ? page.HeaderRect : page.FooterRect;
        if (!(Math.Abs(_hfBox.Width - rect.Width) <= 0.01)) _hfBox.Width = rect.Width; // Width starts as NaN
        Canvas.SetLeft(_hfBox, origin.X + rect.X);
        double lineY;
        if (_hfKind == HeaderFooterKind.Header)
        {
            double top = page.Top + sec.HeaderDistance;
            Canvas.SetTop(_hfBox, origin.Y + top);
            _hfBox.MinHeight = Math.Max(0, page.ContentTop - top - 2); // the whole header area takes clicks
            lineY = Math.Max(page.ContentTop - 1, top + _hfBox.ActualHeight);
        }
        else
        {
            double bottom = page.Top + page.Height - sec.FooterDistance;
            _hfBox.MinHeight = 0;
            double top = bottom - _hfBox.ActualHeight;
            Canvas.SetTop(_hfBox, origin.Y + top);
            lineY = Math.Min(page.ContentBottom + 1, top);
        }
        HeaderFooterLayer.SetMarker(origin.Y + lineY, page.Width, _page.Margins.Left, _page.Margins.Right,
            HeaderFooterLabel(ordered), SameAsPrevious(ordered) ? "Same as Previous" : null, _hfKind == HeaderFooterKind.Footer);
    }

    /// <summary>Word's tab label: "First Page Header -Section 2-", "Even Page Footer", "Header"...</summary>
    private string HeaderFooterLabel(IReadOnlyList<SectionInfo> ordered)
    {
        var what = _hfKind == HeaderFooterKind.Header ? "Header" : "Footer";
        var label = _hfType switch
        {
            HeaderFooterType.First => "First Page " + what,
            HeaderFooterType.Even => "Even Page " + what,
            _ => _sections.DifferentOddEven ? "Odd Page " + what : what,
        };
        return ordered.Count > 1 ? $"{label} -Section {_hfSection + 1}-" : label;
    }

    /// <summary>The section doesn't define this header/footer itself (it shows the previous section's).</summary>
    private bool SameAsPrevious(IReadOnlyList<SectionInfo> ordered) =>
        _hfSection > 0 && _hfSection < ordered.Count && !ordered[_hfSection].HeadersFooters.ContainsKey((_hfKind, _hfType));

    /// <summary>Ribbon buttons bound to the body through CommandTarget act on the header/footer box while editing.</summary>
    private void RetargetCommandButtons(IInputElement target)
    {
        if (_hfCommandButtons == null)
        {
            static IEnumerable<DependencyObject> Descendants(DependencyObject root)
            {
                foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
                {
                    yield return child;
                    foreach (var d in Descendants(child)) yield return d;
                }
            }
            var roots = new List<DependencyObject> { Ribbon };
            if (Ribbon.Tag is DependencyObject qat) roots.Add(qat); // quick access toolbar (Undo/Redo)
            _hfCommandButtons = roots.SelectMany(r => Descendants(r).Prepend(r)).OfType<ButtonBase>()
                .Where(b => b.Command != null && (BindingOperations.GetBinding(b, ButtonBase.CommandTargetProperty)?.ElementName == nameof(Editor)
                                                  || ReferenceEquals(b.CommandTarget, Editor)))
                .Distinct().ToList();
        }
        foreach (var b in _hfCommandButtons) b.CommandTarget = target;
        CommandManager.InvalidateRequerySuggested();
    }

    #endregion

    #region Ribbon: menus and Header & Footer tab

    private void UpdateHeaderFooterRibbon()
    {
        if (!_hfMode) return;
        var ordered = _sections.Ordered(Editor.Document);
        var sec = ordered[Math.Clamp(_hfSection, 0, ordered.Count - 1)];
        _updatingUi = true;
        try
        {
            DifferentFirstPageCheck.IsChecked = sec.DifferentFirstPage;
            DifferentOddEvenCheck.IsChecked = _sections.DifferentOddEven;
            LinkToPreviousButton.IsEnabled = _hfSection > 0;
            LinkToPreviousButton.IsChecked = SameAsPrevious(ordered);
            if (!HeaderDistanceBox.IsKeyboardFocusWithin) HeaderDistanceBox.Text = FormatLength(sec.HeaderDistance);
            if (!FooterDistanceBox.IsKeyboardFocusWithin) FooterDistanceBox.Text = FormatLength(sec.FooterDistance);
        }
        finally
        {
            _updatingUi = false;
        }
        PositionHeaderFooterBox();
    }

    private void HeaderMenu_Click(object sender, RoutedEventArgs e) => ShowMenu((FrameworkElement)sender,
        ("Edit Header", () => EditHeaderFooter(HeaderFooterKind.Header)),
        ("Remove Header", () => ClearHeaderFooter(HeaderFooterKind.Header)));

    private void FooterMenu_Click(object sender, RoutedEventArgs e) => ShowMenu((FrameworkElement)sender,
        ("Edit Footer", () => EditHeaderFooter(HeaderFooterKind.Footer)),
        ("Remove Footer", () => ClearHeaderFooter(HeaderFooterKind.Footer)));

    private void PageNumberMenu_Click(object sender, RoutedEventArgs e) => ShowMenu((FrameworkElement)sender,
        ("Top of Page: Left", () => InsertPageNumber(HeaderFooterKind.Header, TextAlignment.Left, false)),
        ("Top of Page: Center", () => InsertPageNumber(HeaderFooterKind.Header, TextAlignment.Center, false)),
        ("Top of Page: Right", () => InsertPageNumber(HeaderFooterKind.Header, TextAlignment.Right, false)),
        (null, null),
        ("Bottom of Page: Left", () => InsertPageNumber(HeaderFooterKind.Footer, TextAlignment.Left, false)),
        ("Bottom of Page: Center", () => InsertPageNumber(HeaderFooterKind.Footer, TextAlignment.Center, false)),
        ("Bottom of Page: Right", () => InsertPageNumber(HeaderFooterKind.Footer, TextAlignment.Right, false)),
        ("Bottom of Page: Page X of Y", () => InsertPageNumber(HeaderFooterKind.Footer, TextAlignment.Center, true)),
        (null, null),
        ("Current Position: Plain Number", () => InsertPageNumber(null, TextAlignment.Left, false)),
        ("Current Position: Page X of Y", () => InsertPageNumber(null, TextAlignment.Left, true)),
        (null, null),
        ("Remove Page Numbers", RemovePageNumbers));

    /// <summary>The page whose header/footer the menus act on: the one being edited, else the caret's page.</summary>
    private int CurrentHeaderFooterPage()
    {
        if (_hfMode) return _hfPage;
        if (_pages.Count == 0) RepaginateNow(true);
        return CaretPageIndex();
    }

    private void EditHeaderFooter(HeaderFooterKind kind)
    {
        if (_hfMode && _hfKind == kind && _hfBox != null) { _hfBox.Focus(); return; }
        BeginHeaderFooterEdit(CurrentHeaderFooterPage(), kind);
    }

    /// <summary>Header › Remove Header: empties the header this page shows (shared by linked sections, like Word).</summary>
    private void ClearHeaderFooter(HeaderFooterKind kind)
    {
        int index = CurrentHeaderFooterPage();
        if (_pages.Count == 0) return;
        var page = _pages[Math.Clamp(index, 0, _pages.Count - 1)];
        var content = kind == HeaderFooterKind.Header ? page.Header : page.Footer;
        if (content == null)
        {
            Flash(kind == HeaderFooterKind.Header ? "This page has no header." : "This page has no footer.");
            return;
        }
        void Clear()
        {
            content.Document = SectionOps.CreateDefaultHeaderFooterDocument(Editor.Document);
            content.IsDirty = true;
        }
        if (_hfMode && _hfKind == kind) ReloadHeaderFooter(Clear);
        else
        {
            Clear();
            MarkDirty();
            RefreshHeadersFooters();
        }
    }

    /// <summary>
    /// Page Number › Top/Bottom of Page: a paragraph with a PAGE field (optionally "Page X of Y") at the top of the header
    /// or the bottom of the footer, entering editing if needed. kind null = at the caret of the header/footer being edited.
    /// </summary>
    private void InsertPageNumber(HeaderFooterKind? kind, TextAlignment alignment, bool ofTotal)
    {
        if (kind is HeaderFooterKind k)
        {
            if (!_hfMode || _hfKind != k) BeginHeaderFooterEdit(CurrentHeaderFooterPage(), k);
        }
        else if (!_hfMode)
        {
            Flash("Double-click a header or footer first, then insert the page number at the cursor.");
            return;
        }
        var box = _hfBox;
        if (box == null) return;
        box.BeginChange();
        try
        {
            if (kind is HeaderFooterKind where)
            {
                var doc = box.Document;
                var target = doc.Blocks.Count == 1 && doc.Blocks.FirstBlock is Paragraph only && IsEmpty(only) ? only : null;
                if (target == null)
                {
                    target = new Paragraph();
                    if (where == HeaderFooterKind.Header) doc.Blocks.InsertBefore(doc.Blocks.FirstBlock, target);
                    else doc.Blocks.Add(target);
                }
                target.TextAlignment = alignment;
                box.CaretPosition = target.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
            }
            void Type(string text) { box.Selection.Text = text; box.CaretPosition = box.Selection.End; }
            if (ofTotal) Type("Page ");
            SectionOps.InsertPageNumberField(box, "PAGE");
            if (ofTotal)
            {
                Type(" of ");
                SectionOps.InsertPageNumberField(box, "NUMPAGES");
            }
            if (_pages.Count > 0) ShowFieldResults(box.Document, _pages[Math.Clamp(_hfPage, 0, _pages.Count - 1)].PageNumber, _pages.Count);
        }
        finally
        {
            box.EndChange();
        }
        box.Focus();
    }

    private static bool IsEmpty(Paragraph p) =>
        new TextRange(p.ContentStart, p.ContentEnd).Text.Length == 0 && !p.Inlines.Any(i => i is InlineUIContainer);

    /// <summary>Page Number › Remove Page Numbers: removes PAGE/NUMPAGES fields (and "Page … of …" lines) from every header/footer.</summary>
    private void RemovePageNumbers()
    {
        var contents = _sections.Ordered(Editor.Document).SelectMany(s => s.HeadersFooters.Values).Where(c => c?.Document != null).Distinct().ToList();
        var removed = 0;
        foreach (var c in contents)
        {
            var inBox = _hfBox != null && _hfBox.Document == c.Document;
            if (inBox) _hfBox.BeginChange();
            try
            {
                var n = RemovePageNumberFields(c.Document);
                if (n > 0) { c.IsDirty = true; removed += n; }
            }
            finally
            {
                if (inBox) _hfBox.EndChange();
            }
        }
        if (removed == 0) { Flash("There are no page numbers to remove."); return; }
        MarkDirty();
        RefreshHeadersFooters();
    }

    private static readonly Regex PageNumberLeftover = new(@"^\s*(page)?\s*(of)?\s*$", RegexOptions.IgnoreCase);

    private static int RemovePageNumberFields(FlowDocument doc)
    {
        int count = 0;
        foreach (var p in DocHelpers.AllParagraphs(doc.Blocks).ToList())
        {
            var fields = FieldRuns(doc).Where(r => r.ContentStart.Paragraph == p).ToList();
            if (fields.Count == 0) continue;
            count += fields.Count;
            var rest = string.Concat(p.Inlines.SelectMany(Runs).Except(fields).Select(r => r.Text));
            if (PageNumberLeftover.IsMatch(rest) && !p.Inlines.Any(i => i is InlineUIContainer) && p.SiblingBlocks.Count > 1)
                p.SiblingBlocks.Remove(p);
            else if (PageNumberLeftover.IsMatch(rest) && !p.Inlines.Any(i => i is InlineUIContainer))
                p.Inlines.Clear();
            else
                foreach (var r in fields) (r.Parent as Paragraph)?.Inlines.Remove(r);
        }
        return count;
    }

    private void GoToHeader_Click(object sender, RoutedEventArgs e) { if (_hfMode) BeginHeaderFooterEdit(_hfPage, HeaderFooterKind.Header); }
    private void GoToFooter_Click(object sender, RoutedEventArgs e) { if (_hfMode) BeginHeaderFooterEdit(_hfPage, HeaderFooterKind.Footer); }
    private void PreviousHeaderFooter_Click(object sender, RoutedEventArgs e) => NavigateHeaderFooter(-1);
    private void NextHeaderFooter_Click(object sender, RoutedEventArgs e) => NavigateHeaderFooter(1);
    private void CloseHeaderFooter_Click(object sender, RoutedEventArgs e) => EndHeaderFooterEdit();

    /// <summary>Previous / Next: the nearest page that shows a different header/footer slot (section + first/even/default).</summary>
    private bool NavigateHeaderFooter(int direction)
    {
        if (!_hfMode || _pages.Count == 0) return false;
        FlushHeaderFooterRefresh();
        var ordered = _sections.Ordered(Editor.Document);
        (int, HeaderFooterType) Slot(PageInfo p) => (Math.Clamp(p.SectionIndex, 0, ordered.Count - 1), TypeOf(p, ordered, _sections));
        var current = Slot(_pages[_hfPage]);
        PageInfo target = null;
        if (direction > 0)
        {
            var seen = _pages.Take(_hfPage + 1).Select(Slot).ToHashSet();
            target = _pages.Skip(_hfPage + 1).FirstOrDefault(p => !seen.Contains(Slot(p)));
        }
        else
        {
            for (int i = _hfPage - 1; i >= 0 && target == null; i--)
            {
                var slot = Slot(_pages[i]);
                if (slot != current) target = _pages.First(p => Slot(p) == slot);
            }
        }
        if (target == null)
        {
            Flash(direction > 0 ? "This is the last section." : "This is the first section.");
            return false;
        }
        BeginHeaderFooterEdit(target.Index, _hfKind);
        return true;
    }

    private void LinkToPrevious_Click(object sender, RoutedEventArgs e)
    {
        if (!_hfMode) return;
        var ordered = _sections.Ordered(Editor.Document);
        if (_hfSection <= 0 || _hfSection >= ordered.Count) { UpdateHeaderFooterRibbon(); return; }
        var sec = ordered[_hfSection];
        var (section, kind, type) = (_hfSection, _hfKind, _hfType);
        if (!sec.HeadersFooters.ContainsKey((kind, type)))
        {
            // Unlink: the section gets its own copy of what it showed.
            ReloadHeaderFooter(() => SectionOps.GetOrCreateHeaderFooter(_sections, Editor.Document, section, kind, type));
            return;
        }
        var what = kind == HeaderFooterKind.Header ? "header" : "footer";
        if (!Confirm($"Do you want to delete this {what} and connect to the {what} in the previous section?"))
        {
            UpdateHeaderFooterRibbon();
            return;
        }
        ReloadHeaderFooter(() => SectionOps.RemoveHeaderFooter(sec, kind, type));
    }

    private bool Confirm(string message) =>
        App.TestMode || MessageBox.Show(this, message, "OpenPage", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;

    private void DifferentFirstPage_Click(object sender, RoutedEventArgs e)
    {
        if (!_hfMode || _updatingUi) return;
        var on = DifferentFirstPageCheck.IsChecked == true;
        var ordered = _sections.Ordered(Editor.Document);
        var sec = ordered[Math.Clamp(_hfSection, 0, ordered.Count - 1)];
        ReloadHeaderFooter(() => SectionOps.SetDifferentFirstPage(sec, on));
    }

    private void DifferentOddEven_Click(object sender, RoutedEventArgs e)
    {
        if (!_hfMode || _updatingUi) return;
        var on = DifferentOddEvenCheck.IsChecked == true;
        ReloadHeaderFooter(() => SectionOps.SetDifferentOddEven(_sections, on));
    }

    #endregion

    #region Position (Header from Top / Footer from Bottom)

    private bool MetricUnits => HRuler.Metric;

    private string FormatLength(double px) => MetricUnits
        ? (px / 96 * 2.54).ToString("0.##", CultureInfo.CurrentCulture) + " cm"
        : (px / 96).ToString("0.##", CultureInfo.CurrentCulture) + "\"";

    private static readonly Regex LengthPattern = new(@"^\s*([0-9]*[.,]?[0-9]+)\s*(cm|mm|in|""|pt|px)?\s*$", RegexOptions.IgnoreCase);

    /// <summary>Parses "1.25 cm", "0.5\"", "36 pt"...; a bare number is in the ruler's units.</summary>
    private bool TryParseLength(string text, out double px)
    {
        px = 0;
        var m = LengthPattern.Match(text ?? "");
        if (!m.Success || !double.TryParse(m.Groups[1].Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) return false;
        var unit = m.Groups[2].Success ? m.Groups[2].Value.ToLowerInvariant() : MetricUnits ? "cm" : "in";
        px = unit switch
        {
            "cm" => v / 2.54 * 96,
            "mm" => v / 25.4 * 96,
            "pt" => Units.PtToPx(v),
            "px" => v,
            _ => v * 96,
        };
        return true;
    }

    private void DistanceBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            ApplyDistance((TextBox)sender);
            _hfBox?.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            _hfBox?.Focus();
            UpdateHeaderFooterRibbon();
            e.Handled = true;
        }
    }

    private void DistanceBox_LostFocus(object sender, KeyboardFocusChangedEventArgs e) => ApplyDistance((TextBox)sender);

    /// <summary>Sets the current section's header (or footer) distance from the box's text.</summary>
    private void ApplyDistance(TextBox box)
    {
        if (!_hfMode || _updatingUi) return;
        var ordered = _sections.Ordered(Editor.Document);
        var sec = ordered[Math.Clamp(_hfSection, 0, ordered.Count - 1)];
        bool header = box == HeaderDistanceBox;
        var current = header ? sec.HeaderDistance : sec.FooterDistance;
        if (box.Text.Trim() == FormatLength(current)) return;
        if (!TryParseLength(box.Text, out var px)) { box.Text = FormatLength(current); return; }
        px = Math.Clamp(px, 0, _page.Height / 2);
        if (Math.Abs(px - current) < 0.01) { box.Text = FormatLength(current); return; }
        if (header) sec.HeaderDistance = px;
        else sec.FooterDistance = px;
        MarkDirty();
        _changedSinceAutosave = true;
        RefreshHeadersFooters();
        box.Text = FormatLength(px);
        UpdateHeaderFooterRibbon();
    }

    #endregion

    #region Self-test

    partial void SelfTestHeaderEditing(Action<string, Func<bool>> step, string folder)
    {
        const HeaderFooterKind H = HeaderFooterKind.Header, F = HeaderFooterKind.Footer;
        static bool Near(double a, double b, double tol = 0.6) => Math.Abs(a - b) <= tol;
        static bool IsBold(Run r) => r.FontWeight.ToOpenTypeWeight() >= 600;
        void Settle()
        {
            UpdateLayout();
            Dispatcher.Invoke(() => { }, DispatcherPriority.Loaded);
        }
        void Press(Key key)
        {
            var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(this), 0, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            Window_PreviewKeyDown(this, args);
        }

        var headers = Path.GetFullPath(Path.Combine(folder, "..", "headers.docx"));
        if (File.Exists(headers))
        {
            List<SectionInfo> ordered = null;
            HeaderFooterContent defaultHeader = null;
            int page3 = -1;
            string bodyText = null;
            step("hf edit: open headers.docx; double-click a page's header enters editing", () =>
            {
                OpenFile(headers);
                SetZoom(1);
                // Section 1 fits on one page; make it five pages long so its even and default (odd) headers show too.
                const string Filler = "Header editing test text that makes the first section long enough to span several pages. ";
                Editor.CaretPosition = Editor.Document.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
                Editor.Selection.Text = string.Join(Environment.NewLine, Enumerable.Range(1, 24).Select(i => $"Filler {i}: " + string.Concat(Enumerable.Repeat(Filler, 9))));
                RepaginateNow(true);
                ordered = _sections.Ordered(Editor.Document);
                defaultHeader = ordered[0].HeadersFooters[(H, HeaderFooterType.Default)];
                page3 = _pages.FindIndex(p => p.Header == defaultHeader);
                bodyText = DocHelpers.PlainText(Editor.Document);
                Editor.CaretPosition = Editor.Document.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
                var p = _pages[page3];
                _lastPageClick = new Point(p.HeaderRect.X + 5, p.HeaderRect.Y + 5);
                HeaderFooterDoubleClick?.Invoke(p, H);
                Settle();
                return page3 > 0 && _hfMode && _hfBox != null && ReferenceEquals(_hfBox.Document, defaultHeader.Document)
                       && ActiveEditor == _hfBox && Editor.IsReadOnly && Editor.Opacity < 0.9
                       && HeaderFooterTab.Visibility == Visibility.Visible && Ribbon.SelectedItem == HeaderFooterTab
                       && _hfHidden == (page3, H) && !_hfVisuals.ContainsKey((page3, H));
            });
            step("hf edit: editor sits exactly over the page's header, labeled like Word", () =>
            {
                var p = _pages[page3];
                var at = _hfBox.TranslatePoint(new Point(), Editor);
                return Near(at.X, p.HeaderRect.X) && Near(at.Y, p.HeaderRect.Y) && Near(_hfBox.ActualWidth, p.HeaderRect.Width)
                       && HeaderFooterLayer.MarkerText == "Odd Page Header -Section 1-"
                       && LinkToPreviousButton.IsEnabled == false && DifferentFirstPageCheck.IsChecked == true && DifferentOddEvenCheck.IsChecked == true;
            });
            SaveRulerShot(Path.Combine(folder, "hf_header.png"));

            int bodyUndo = 0;
            step("hf edit: Bold / typing act on the header, not the body; dirty flags set", () =>
            {
                _dirty = false;
                bodyUndo = UndoSwitch.Count(Editor.Document);
                var range = new DocSearch(_hfBox.Document).FindAll("Default header S1", true).FirstOrDefault();
                if (range == null) return false;
                _hfBox.Selection.Select(range.Start, range.End);
                Bold_Click(null, null);
                bool bold = DocHelpers.AllRuns(_hfBox.Document).Where(r => r.Text.Contains("Default")).All(IsBold) && BoldButton.IsChecked == true;
                _hfBox.CaretPosition = range.End;
                _hfBox.Selection.Text = " edited";
                return bold && Text(defaultHeader).Contains("Default header S1 edited") && defaultHeader.IsDirty && _dirty
                       && DocHelpers.PlainText(Editor.Document) == bodyText && !DocHelpers.AllRuns(Editor.Document).Any(r => r.Text.Contains("edited"));
            });
            step("hf edit: built-in shortcut commands go to the focused header box (Ctrl+B path)", () =>
            {
                var focused = FocusManager.GetFocusedElement(this) == _hfBox;
                var range = new DocSearch(_hfBox.Document).FindAll("edited", true).First();
                _hfBox.Selection.Select(range.Start, range.End);
                EditingCommands.ToggleItalic.Execute(null, (IInputElement)FocusManager.GetFocusedElement(this) ?? _hfBox);
                var italic = DocHelpers.AllRuns(_hfBox.Document).Any(r => r.Text.Contains("edited") && r.FontStyle == FontStyles.Italic);
                EditingCommands.ToggleItalic.Execute(null, _hfBox);
                // the dimmed body ignores editing commands
                var bodyRun = DocHelpers.AllRuns(Editor.Document).First(r => r.Text.Length > 0);
                Editor.Selection.Select(bodyRun.ContentStart, bodyRun.ContentEnd);
                EditingCommands.ToggleItalic.Execute(null, Editor);
                var bodyUntouched = DocHelpers.AllRuns(Editor.Document).All(r => r.FontStyle != FontStyles.Italic);
                Editor.Selection.Select(_hfBodyStart, _hfBodyEnd);
                return focused && italic && bodyUntouched;
            });
            step("hf edit: undo in the header has its own stack (body undo untouched)", () =>
            {
                var before = Text(defaultHeader);
                _hfBox.Undo(); _hfBox.Undo(); _hfBox.Undo(); // italic off, italic on, typing
                var undone = !Text(defaultHeader).Contains("edited");
                _hfBox.Redo(); _hfBox.Redo(); _hfBox.Redo();
                return undone && Text(defaultHeader) == before && UndoSwitch.Count(Editor.Document) == bodyUndo;
            });
            step("hf edit: other pages showing the same header re-render", () =>
            {
                FlushHeaderFooterRefresh();
                var other = _pages.First(p => p.Header == defaultHeader && p.Index != page3);
                Settle();
                DocScroller.ScrollToVerticalOffset(DocScroller.VerticalOffset + Editor.TranslatePoint(new Point(0, other.Top), DocScroller).Y);
                Settle();
                UpdateHeaderFooterVisuals();
                return _hfVisuals.TryGetValue((other.Index, H), out var v) && HeaderFooterRenderer.DrawnText(v.Visual).Contains("edited");
            });
            step("hf edit: the ruler shows the header paragraph's indents", () =>
            {
                Formatting.SetIndents(_hfBox, 48, null, null);
                UpdateRulersNow();
                var ok = HRuler.ShowIndents && Near(HRuler.Left, _page.Margins.Left + 48);
                _hfBox.Undo();
                return ok;
            });
            step("hf edit: Esc leaves editing, body caret returns", () =>
            {
                var caret = _hfBodyStart;
                Press(Key.Escape);
                return !_hfMode && _hfBox == null && !Editor.IsReadOnly && Editor.Opacity == 1 && HeaderFooterTab.Visibility == Visibility.Collapsed
                       && Ribbon.SelectedItem != HeaderFooterTab && ActiveEditor == Editor && Editor.Selection.Start.CompareTo(caret) == 0
                       && _hfHidden == null && HeaderFooterLayer.Children.Count == 0;
            });
            step("hf edit: an untouched empty footer is not created", () =>
            {
                BeginHeaderFooterEdit(0, F);
                var empty = _hfContent == null && _hfType == HeaderFooterType.First && HeaderFooterLayer.MarkerText == "First Page Footer -Section 1-";
                EndHeaderFooterEdit();
                return empty && !ordered[0].HeadersFooters.ContainsKey((F, HeaderFooterType.First));
            });
            step("hf edit: Page Number › Page X of Y into a new first-page footer", () =>
            {
                BeginHeaderFooterEdit(0, F);
                InsertPageNumber(F, TextAlignment.Center, ofTotal: true);
                var created = ordered[0].HeadersFooters.GetValueOrDefault((F, HeaderFooterType.First));
                var ok = created != null && created == _hfContent && created.IsDirty && ReferenceEquals(created.Document, _hfBox.Document)
                         && FieldRuns(created.Document).Select(DocumentSections.GetFieldCode).SequenceEqual(new[] { "PAGE", "NUMPAGES" })
                         && Text(created).Contains($"Page 1 of {_pages.Count}")
                         && ((Paragraph)created.Document.Blocks.FirstBlock).TextAlignment == TextAlignment.Center;
                FlushHeaderFooterRefresh();
                DocScroller.ScrollToVerticalOffset(Editor.TranslatePoint(new Point(0, _pages[0].Top + _pages[0].Height - 300), PageHost).Y);
                Settle();
                SaveRulerShot(Path.Combine(folder, "hf_footer.png"));
                return ok && _pages[0].Footer == created;
            });
            step("hf edit: Go to Header / Next / Previous", () =>
            {
                GoToHeader_Click(null, null);
                var header = _hfKind == H && _hfPage == 0 && _hfType == HeaderFooterType.First;
                var next = NavigateHeaderFooter(1) && _hfPage == 1 && _hfType == HeaderFooterType.Even;
                var back = NavigateHeaderFooter(-1) && _hfPage == 0;
                // jump to section 2 (it inherits everything from section 1)
                while (_hfSection < 1 && NavigateHeaderFooter(1)) { }
                return header && next && back && _hfSection == 1 && LinkToPreviousButton.IsChecked == true
                       && HeaderFooterLayer.MarkerText.EndsWith("| Same as Previous");
            });
            step("hf edit: Link to Previous off copies, on reconnects", () =>
            {
                var (sec, type) = (ordered[1], _hfType);
                var inherited = _hfContent;
                LinkToPrevious_Click(null, null);
                var own = sec.HeadersFooters.GetValueOrDefault((H, type));
                var unlinked = own != null && own != inherited && own.IsDirty && _hfContent == own && LinkToPreviousButton.IsChecked == false
                               && Text(own) == Text(inherited) && !HeaderFooterLayer.MarkerText.Contains("Same as Previous");
                LinkToPrevious_Click(null, null);
                return unlinked && !sec.HeadersFooters.ContainsKey((H, type)) && _hfContent == inherited && LinkToPreviousButton.IsChecked == true;
            });
            step("hf edit: Different Odd & Even off, Header from Top = 2 cm", () =>
            {
                NavigateHeaderFooter(-1);
                while (_hfSection > 0 && NavigateHeaderFooter(-1)) { }
                DifferentOddEvenCheck.IsChecked = false;
                DifferentOddEven_Click(null, null);
                HeaderDistanceBox.Text = "2 cm";
                ApplyDistance(HeaderDistanceBox);
                var p = _pages[_hfPage];
                return !_sections.DifferentOddEven && _sections.IsDirty && _hfMode && DifferentOddEvenCheck.IsChecked == false
                       && Near(ordered[0].HeaderDistance, 2 / 2.54 * 96, 0.01) && Near(p.HeaderRect.Y - p.Top, 2 / 2.54 * 96, 0.01)
                       && HeaderDistanceBox.Text == FormatLength(2 / 2.54 * 96);
            });
            var edited = Path.Combine(folder, "headers_hfedit.docx");
            step("hf edit: save (preserve mode) and reopen", () =>
            {
                EndHeaderFooterEdit();
                if (!SaveTo(edited)) return false;
                var back = FileFormats.Load(edited);
                var o = back.Sections.Ordered(back.Doc);
                var hdr = o[0].HeadersFooters.GetValueOrDefault((H, HeaderFooterType.Default));
                var first = o[0].HeadersFooters.GetValueOrDefault((F, HeaderFooterType.First));
                using var zip = ZipFile.OpenRead(edited);
                string Entry(string name) { using var r = new StreamReader(zip.GetEntry(name)!.Open()); return r.ReadToEnd(); }
                var settings = Entry("word/settings.xml");
                var document = Entry("word/document.xml");
                return SchemaErrors(edited) == 0 && hdr != null && Text(hdr).Contains("Default header S1 edited")
                       && DocHelpers.AllRuns(hdr.Document).Where(r => r.Text.Contains("Default")).All(IsBold)
                       && DocHelpers.ImagesIn(new TextRange(hdr.Document.ContentStart, hdr.Document.ContentEnd)).Any()
                       && first != null && FieldRuns(first.Document).Select(DocumentSections.GetFieldCode).SequenceEqual(new[] { "PAGE", "NUMPAGES" })
                       && o[0].DifferentFirstPage && !back.Sections.DifferentOddEven && !settings.Contains("evenAndOddHeaders")
                       && Near(o[0].HeaderDistance, 2 / 2.54 * 96, 0.5) && document.Contains("w:header=\"1134\"")
                       && o[1].HeadersFooters.Count == 0 && DocHelpers.PlainText(back.Doc) == bodyText && !_dirty;
            });
        }

        var fresh = Path.Combine(folder, "hf_new.docx");
        step("hf edit: new document › Insert › Page Number › Bottom Center", () =>
        {
            NewDocument(force: true);
            Editor.Selection.Text = "Body text of a new document.";
            Editor.CaretPosition = Editor.Selection.End;
            RepaginateNow(true);
            InsertPageNumber(F, TextAlignment.Center, ofTotal: false);
            var footer = _sections.Final.HeadersFooters.GetValueOrDefault((F, HeaderFooterType.Default));
            var ok = _hfMode && _hfKind == F && footer != null && FieldRuns(footer.Document).Count == 1
                     && HeaderFooterLayer.MarkerText == "Footer" && _dirty;
            EndHeaderFooterEdit();
            return ok && !_hfMode && _pages[0].Footer == footer;
        });
        step("hf edit: new document saved as .docx reopens with the footer PAGE field", () =>
        {
            if (!SaveTo(fresh)) return false;
            var back = FileFormats.Load(fresh);
            var footer = back.Sections.Final.HeadersFooters.GetValueOrDefault((F, HeaderFooterType.Default));
            return SchemaErrors(fresh) == 0 && footer != null
                   && FieldRuns(footer.Document).Select(DocumentSections.GetFieldCode).SequenceEqual(new[] { "PAGE" })
                   && ((Paragraph)footer.Document.Blocks.FirstBlock).TextAlignment == TextAlignment.Center
                   && back.Sections.Final.HeadersFooters.Count == 1;
        });
        step("hf edit: typing next to a page-number field read from a file stays outside the field", () =>
        {
            var back = FileFormats.Load(fresh);
            SetDocument(back, fresh);
            RepaginateNow(true);
            BeginHeaderFooterEdit(0, F);
            var field = FieldRuns(_hfBox.Document).Single();
            _hfBox.Focus();
            _hfBox.CaretPosition = field.ContentEnd;
            var composition = new TextComposition(InputManager.Current, _hfBox, " typed");
            _hfBox.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice, composition) { RoutedEvent = TextCompositionManager.PreviewTextInputEvent });
            _hfBox.Selection.Text = " typed"; // what the RichTextBox does with the input at the caret
            var ok = field.Text != null && !field.Text.Contains("typed")
                     && new TextRange(_hfBox.Document.ContentStart, _hfBox.Document.ContentEnd).Text.Contains("typed");
            EndHeaderFooterEdit();
            return ok;
        });
        NewDocument(force: true);
    }

    #endregion

    /// <summary>
    /// A PAGE/NUMPAGES field is a Run whose text is replaced when rendered, so typing must never land inside it
    /// (WPF puts text typed at a Run's edge into that Run). Moves the caret into a plain run beside the field.
    /// </summary>
    private static void MoveCaretOutOfField(RichTextBox box)
    {
        if (!box.Selection.IsEmpty || box.CaretPosition.Parent is not Run field || DocumentSections.GetFieldCode(field) == null) return;
        var atStart = box.CaretPosition.CompareTo(field.ContentStart) <= 0;
        var plain = new Run("", atStart ? field.ElementStart : field.ElementEnd);
        foreach (var dp in new[] { TextElement.FontFamilyProperty, TextElement.FontSizeProperty, TextElement.FontWeightProperty,
                                   TextElement.FontStyleProperty, TextElement.ForegroundProperty, Inline.TextDecorationsProperty })
            if (field.ReadLocalValue(dp) is var v && v != DependencyProperty.UnsetValue) plain.SetValue(dp, v);
        box.CaretPosition = plain.ContentStart.GetPositionAtOffset(0, LogicalDirection.Forward);
    }
}
