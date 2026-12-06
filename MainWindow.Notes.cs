using System.IO;
using System.IO.Compression;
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
 * Footnotes and endnotes (References tab), like Word's Print Layout.
 *
 *  - Model: DocumentReview.Footnotes / Endnotes (NoteInfo with an editable FlowDocument); body references are
 *    NoteReference inlines, the number mark inside a note is a NoteMark (Review.cs, NoteOps.cs).
 *  - Every pagination pass (MainWindow.Pages.cs) renumbers the references in document order (NotesForPagination),
 *    tells the paginator which footnotes each unit carries, and PlaceNotes lays out each page's footnote area (short
 *    separator line + notes, above the footer) and the endnotes after the last line of text (more pages if needed).
 *    Notes are rendered read-only (HeaderFooterRenderer) into the front page layer; print/PDF draw the same visuals.
 *  - Editing: References › Insert Footnote (Ctrl+Alt+F) / Insert Endnote (Ctrl+Alt+D) insert a reference at the caret
 *    (one undo step) and open the new note's editor. Clicking a note opens a RichTextBox over it (it becomes
 *    ActiveEditor, so the Home tab, shortcuts and dialogs act on it, with its own undo). Esc or a click in the body
 *    returns. Double-clicking a reference opens its note; double-clicking the number of a note jumps to the reference.
 *  - Deleting a reference: the note disappears from the page right away and is not saved (undo brings both back).
 *    Copy/paste of a reference creates a new note with a copy of the text (cut/paste moves the note), like Word.
 */
public partial class MainWindow
{
    private const double NoteSeparatorHeight = 16;   // the separator "paragraph" above the notes
    private const double NoteSeparatorLength = 192;  // 2 inches, like Word's
    private const double EndnoteGap = 16;            // between the last line of text and the endnotes

    private NoteOps.NoteState _noteState;
    private readonly Dictionary<NoteInfo, (string Key, ContainerVisual Visual, double Height)> _noteRenders = new();
    private bool _notesPasted;
    private NoteEditLayer _noteLayer;
    private RichTextBox _noteBox;
    private NoteInfo _noteEditing;
    private DispatcherTimer _noteTimer;
    private bool _repairingNote;

    /// <summary>The paginator's view of the notes: footnotes per page unit, endnotes in order.</summary>
    private sealed class PaginationNotes
    {
        public readonly Dictionary<TextElement, List<NoteInfo>> Footnotes = new();
        public List<NoteInfo> Endnotes = new();
        public Dictionary<NoteInfo, string> Labels = new();
    }

    /// <summary>True while a footnote or endnote is being edited in place.</summary>
    public bool IsEditingNote => _noteBox != null;

    private void InitNotes()
    {
        _noteLayer = new NoteEditLayer();
        PageHost.Children.Add(_noteLayer);
        _noteTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
        _noteTimer.Tick += (_, _) => { _noteTimer.Stop(); RepaginateNow(); };
        PagesChanged += PositionNoteBox;
        PreviewKeyDown += Notes_PreviewKeyDown;
        DataObject.AddPastingHandler(Editor, (_, _) => _notesPasted = true);
        Editor.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (IsEditingHeaderFooter) return;
            if (e.ClickCount == 2 && ReferenceUnder(e.OriginalSource as DependencyObject) is NoteReference { Note: NoteInfo note })
            {
                e.Handled = true;
                BeginNoteEdit(note);
                return;
            }
            if (_noteBox != null) EndNoteEdit(focusBody: false); // the click goes on to the body
        };
    }

    private static T Up<T>(DependencyObject o) where T : DependencyObject
    {
        for (var x = o; x != null; x = x is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(x) ?? LogicalTreeHelper.GetParent(x) : LogicalTreeHelper.GetParent(x))
            if (x is T t) return t;
        return null;
    }

    private static NoteReference ReferenceUnder(DependencyObject source) => Up<NoteReference>(source);

    /// <summary>Forgets per-document note state (new document shown, page setup changed).</summary>
    private void ResetNoteCaches()
    {
        _noteRenders.Clear();
        _noteState = null;
        if (_noteBox != null && (_noteEditing == null || !_review.Footnotes.Concat(_review.Endnotes).Contains(_noteEditing)))
            EndNoteEdit(focusBody: false);
    }

    #region Pagination

    /// <summary>Renumbers the references and maps footnotes to page units; null when the document has no notes.</summary>
    private PaginationNotes NotesForPagination()
    {
        if (Editor.Document == null) return null;
        if (_review.Footnotes.Count + _review.Endnotes.Count == 0 && !_notesPasted && _noteState == null) return null;
        _notesPasted = false;
        NoteOps.NoteState state = null;
        try
        {
            // Display-only bookkeeping: undo placeholders get their reference back, labels and copied notes are updated.
            WithPageLayoutChange(() =>
            {
                var broken = NoteOps.Broken(Editor.Document);
                if (broken.Count > 0) NoteOps.Repair(broken);
                state = NoteOps.Renumber(Editor.Document, _review);
            });
        }
        catch (Exception) { return null; }
        _noteState = state;
        if (_noteEditing != null && !state.ReferenceOf.ContainsKey(_noteEditing))
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () => { if (_noteEditing != null && _noteState?.ReferenceOf.ContainsKey(_noteEditing) != true) EndNoteEdit(); });
        if (state.References.Count == 0)
        {
            if (_review.Footnotes.Count + _review.Endnotes.Count == 0) _noteState = null;
            return null;
        }
        var result = new PaginationNotes { Endnotes = state.Endnotes, Labels = state.Labels };
        foreach (var note in state.Footnotes)
        {
            if (UnitOf(state.ReferenceOf[note]) is not TextElement unit) continue;
            if (!result.Footnotes.TryGetValue(unit, out var list)) result.Footnotes[unit] = list = new List<NoteInfo>();
            list.Add(note);
        }
        return result;
    }

    /// <summary>The page unit (paragraph, or the outermost table row) holding an inline.</summary>
    private static TextElement UnitOf(TextElement inline)
    {
        DependencyObject x = inline;
        while (x is TextElement te and not Paragraph) x = te.Parent;
        if (x is not Paragraph p) return null;
        return (TextElement)OutermostRow(p) ?? p;
    }

    /// <summary>Height of the page's footnote area once the given notes are added to it.</summary>
    private double FootnoteNeed(PageInfo page, List<NoteInfo> notes)
    {
        if (notes == null || notes.Count == 0) return page.FootnoteHeight;
        var h = page.FootnoteHeight > 0 ? page.FootnoteHeight : NoteSeparatorHeight;
        foreach (var n in notes) h += NoteRender(n).Height;
        return h;
    }

    /// <summary>The read-only rendering of a note at the text width (cached until its label or content changes).</summary>
    private (string Key, ContainerVisual Visual, double Height) NoteRender(NoteInfo note)
    {
        var label = _noteState?.Labels.GetValueOrDefault(note) ?? "";
        var key = $"{label}|{_page.ContentWidth:F2}";
        if (_noteRenders.TryGetValue(note, out var r) && r.Key == key) return r;
        ContainerVisual visual = null;
        double h = 0;
        try { visual = RenderNote(note, out h); }
        catch (Exception) { }
        return _noteRenders[note] = (key, visual, Math.Max(h, 4));
    }

    private ContainerVisual RenderNote(NoteInfo note, out double height)
    {
        height = 0;
        if (note.Content == null) return null;
        return HeaderFooterRenderer.Render(NoteOps.CloneContent(note.Content), _page.ContentWidth, out height);
    }

    /// <summary>After the body is paginated: footnote areas (bottom of each page) and endnotes (after the text).</summary>
    private void PlaceNotes(List<PageInfo> pages, IReadOnlyList<SectionInfo> ordered, PaginationNotes notes)
    {
        var left = _page.Margins.Left;
        var width = _page.ContentWidth;
        var line = Math.Min(NoteSeparatorLength, width);
        string Label(NoteInfo n) => notes.Labels.GetValueOrDefault(n) ?? "";

        foreach (var p in pages)
        {
            if (p.FootnoteHeight <= 0 || p.PendingFootnotes.Count == 0) continue;
            p.ContentBottom -= p.FootnoteHeight;
            double y = p.ContentBottom;
            p.FootnoteArea = new Rect(left, y, width, p.FootnoteHeight);
            p.NoteLines.Add((new Point(left, y + NoteSeparatorHeight / 2), new Point(left + line, y + NoteSeparatorHeight / 2)));
            y += NoteSeparatorHeight;
            foreach (var n in p.PendingFootnotes)
            {
                var h = NoteRender(n).Height;
                p.Notes.Add(new NotePlacement(n, Label(n), new Rect(left, y, width, h)));
                y += h;
            }
        }

        if (notes.Endnotes.Count == 0) return;
        var page = pages[^1];
        double top = page.FirstBlock == null ? page.ContentTop : page.LastBottom + EndnoteGap;
        double areaTop = top, cursor = top + NoteSeparatorHeight;
        bool continuation = false;
        int onPage = 0;
        page.NoteLines.Add((new Point(left, top + NoteSeparatorHeight / 2), new Point(left + line, top + NoteSeparatorHeight / 2)));
        foreach (var n in notes.Endnotes)
        {
            var h = NoteRender(n).Height;
            if (cursor + h > page.ContentBottom && (onPage > 0 || page.FirstBlock != null || page.LastBottom > page.ContentTop + 1))
            {
                if (onPage > 0) page.EndnoteArea = new Rect(left, areaTop, width, cursor - areaTop);
                else page.NoteLines.RemoveAt(page.NoteLines.Count - 1); // nothing fits here: the separator moves too
                page = AddPage(pages, page.SectionIndex, ordered);
                areaTop = page.ContentTop;
                double ly = areaTop + NoteSeparatorHeight / 2;
                // Word: the first page of endnotes has the short separator, continuation pages a full-width one.
                page.NoteLines.Add((new Point(left, ly), new Point(left + (continuation || onPage > 0 ? width : line), ly)));
                continuation |= onPage > 0;
                cursor = areaTop + NoteSeparatorHeight;
                onPage = 0;
            }
            if (cursor + h > page.ContentBottom)
            {
                var extra = cursor + h - page.ContentBottom; // a note taller than a page: the page grows
                page.Height += extra;
                page.ContentBottom += extra;
            }
            page.Notes.Add(new NotePlacement(n, Label(n), new Rect(left, cursor, width, h)));
            cursor += h;
            onPage++;
        }
        page.EndnoteArea = new Rect(left, areaTop, width, cursor - areaTop);
    }

    /// <summary>Note visuals for the pages in view (front page layer).</summary>
    private void AddNoteVisuals(List<Visual> visuals, Rect view)
    {
        if (_noteState == null) return;
        foreach (var p in _pages)
        {
            if (p.Notes.Count == 0 || p.Top + p.Height < view.Top || p.Top > view.Bottom) continue;
            foreach (var n in p.Notes)
            {
                if (ReferenceEquals(n.Note, _noteEditing)) continue; // being edited in place
                var r = NoteRender(n.Note);
                if (r.Visual == null) continue;
                if (VisualTreeHelper.GetParent(r.Visual) is ContainerVisual old) old.Children.Remove(r.Visual);
                r.Visual.Offset = new Vector(n.Rect.X, n.Rect.Y);
                visuals.Add(r.Visual);
            }
        }
    }

    /// <summary>The notes and separators of a printed page (page coordinates); null when the page has none.</summary>
    private Visual PrintedNotes(PageInfo page)
    {
        if (page.Notes.Count == 0 && page.NoteLines.Count == 0) return null;
        var root = new ContainerVisual();
        var lines = new DrawingVisual();
        using (var dc = lines.RenderOpen())
            foreach (var (a, b) in page.NoteLines)
                dc.DrawLine(PageFrontLayer.NoteLine, new Point(a.X, a.Y - page.Top), new Point(b.X, b.Y - page.Top));
        root.Children.Add(lines);
        foreach (var n in page.Notes)
        {
            ContainerVisual v = null;
            try { v = RenderNote(n.Note, out _); } catch (Exception) { }
            if (v == null) continue;
            v.Offset = new Vector(n.Rect.X, n.Rect.Y - page.Top);
            root.Children.Add(v);
        }
        return root;
    }

    #endregion

    #region Editing in place

    private (PageInfo Page, NotePlacement Placement) FindPlacement(NoteInfo note)
    {
        foreach (var p in _pages)
            foreach (var n in p.Notes)
                if (ReferenceEquals(n.Note, note)) return (p, n);
        return (null, null);
    }

    /// <summary>A click in a page's note area: edits the note under it (or the nearest one in that area).</summary>
    private bool NoteAreaClicked(PageInfo page, Point pt, int clickCount)
    {
        bool inArea = page.FootnoteArea.Contains(pt) || page.EndnoteArea.Contains(pt);
        if (!inArea)
        {
            if (_noteBox != null) EndNoteEdit(focusBody: false);
            return false;
        }
        var area = page.FootnoteArea.Contains(pt) ? page.FootnoteArea : page.EndnoteArea;
        var hit = page.Notes.Where(n => area.Contains(n.Rect.TopLeft))
            .OrderBy(n => n.Rect.Contains(pt) ? 0 : Math.Min(Math.Abs(pt.Y - n.Rect.Top), Math.Abs(pt.Y - n.Rect.Bottom))).FirstOrDefault();
        if (hit == null) return true;
        if (clickCount == 2 && ReferenceEquals(hit.Note, _noteEditing) && hit.Rect.Contains(pt) && pt.X < hit.Rect.Left + 24)
        {
            GoToReference(hit.Note); // double-click on the number: back to the reference
            return true;
        }
        if (ReferenceEquals(hit.Note, _noteEditing) && _noteBox != null)
        {
            _noteBox.Focus();
            PlaceNoteCaret(pt);
            return true;
        }
        BeginNoteEdit(hit.Note, pt);
        return true;
    }

    /// <summary>Opens the in-place editor of a note (on the page showing it).</summary>
    /// <param name="click">Editor coordinates of the click (caret goes there); otherwise the caret goes to the end of the note text.</param>
    public bool BeginNoteEdit(NoteInfo note, Point? click = null)
    {
        if (note?.Content == null) return false;
        if (RefuseWhileLocked()) return false; // a protected .docx (MainWindow.Password.cs)
        if (IsEditingHeaderFooter) EndHeaderFooterEdit(restoreCaret: false);
        if (_noteBox != null) CloseNoteBox();
        if (FindPlacement(note).Page == null) RepaginateNow(true);
        if (FindPlacement(note).Page == null) return false;

        var doc = note.Content;
        EmbeddedRepair.Stamp(doc); // keys for undo repair, before the box owns the document (MainWindow.UndoRepair.cs)
        var box = new RichTextBox
        {
            BorderThickness = new Thickness(0),
            Background = Brushes.White,
            Padding = new Thickness(0),
            AcceptsTab = true,
            IsDocumentEnabled = true,
            IsInactiveSelectionHighlightEnabled = true,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            FocusVisualStyle = null,
            Document = doc,
        };
        doc.PagePadding = new Thickness(0);
        TextOptions.SetTextFormattingMode(box, TextFormattingMode.Ideal);
        box.SpellCheck.IsEnabled = SpellCheckBox.IsChecked == true;
        box.Loaded += (_, _) => doc.PagePadding = new Thickness(0);
        box.TextChanged += NoteBox_TextChanged;
        EmbeddedRepair.Attach(box);
        box.SelectionChanged += NoteBox_SelectionChanged;
        box.SizeChanged += (_, _) => PositionNoteBox();
        box.PreviewMouseLeftButtonUp += Editor_PreviewMouseLeftButtonUp; // format painter
        box.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2 && Up<NoteMark>(e.OriginalSource as DependencyObject) != null && _noteEditing != null)
            {
                e.Handled = true;
                GoToReference(_noteEditing);
            }
        };
        box.AddHandler(Hyperlink.RequestNavigateEvent, new System.Windows.Navigation.RequestNavigateEventHandler(Hyperlink_RequestNavigate));
        _noteLayer.Children.Add(box);
        _noteBox = box;
        _noteEditing = note;
        RetargetCommandButtons(box);
        UpdateHeaderFooterVisuals();
        PositionNoteBox();
        UpdateLayout();
        PositionNoteBox();
        box.Focus();
        Keyboard.Focus(box);
        if (click is Point pt) PlaceNoteCaret(pt);
        else box.CaretPosition = doc.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
        EnsureNoteVisible();
        UpdateToolbar();
        UpdateRulers();
        return true;
    }

    /// <summary>Leaves the note editor (focusBody: the body caret goes after the note's reference).</summary>
    public void EndNoteEdit(bool focusBody = true)
    {
        if (_noteBox == null) return;
        var note = _noteEditing;
        CloseNoteBox();
        RetargetCommandButtons(Editor);
        _noteRenders.Remove(note);
        RepaginateNow();
        if (focusBody)
        {
            if (note != null && _noteState?.ReferenceOf.TryGetValue(note, out var c) == true)
                Editor.CaretPosition = c.ElementEnd;
            Editor.Focus();
        }
        UpdateToolbar();
        UpdateRulers();
    }

    private void CloseNoteBox()
    {
        _noteTimer.Stop();
        var box = _noteBox;
        if (box == null) return;
        _noteBox = null;
        _noteEditing = null;
        box.TextChanged -= NoteBox_TextChanged;
        box.SelectionChanged -= NoteBox_SelectionChanged;
        box.Document = new FlowDocument(); // a FlowDocument belongs to one RichTextBox at a time; free the note's
        _noteLayer.Children.Remove(box);
        _noteLayer.SetOutline(Rect.Empty);
    }

    private void PositionNoteBox()
    {
        if (_noteBox == null || _noteEditing == null) return;
        var (page, placement) = FindPlacement(_noteEditing);
        if (page == null) return;
        Point origin;
        try { origin = Editor.TranslatePoint(new Point(), _noteLayer); }
        catch (InvalidOperationException) { return; }
        var rect = placement.Rect;
        if (!(Math.Abs(_noteBox.Width - rect.Width) <= 0.01)) _noteBox.Width = rect.Width;
        Canvas.SetLeft(_noteBox, origin.X + rect.X);
        Canvas.SetTop(_noteBox, origin.Y + rect.Y);
        var h = Math.Max(rect.Height, _noteBox.ActualHeight);
        _noteLayer.SetOutline(new Rect(origin.X + rect.X, origin.Y + rect.Y, rect.Width, h));
    }

    private void PlaceNoteCaret(Point editorPoint)
    {
        if (_noteBox == null) return;
        _noteBox.UpdateLayout();
        var p = Editor.TranslatePoint(editorPoint, _noteBox);
        p = new Point(Math.Clamp(p.X, 0, Math.Max(0, _noteBox.ActualWidth - 1)), Math.Clamp(p.Y, 1, Math.Max(1, _noteBox.ActualHeight - 2)));
        if (_noteBox.GetPositionFromPoint(p, true) is TextPointer pos) _noteBox.CaretPosition = pos;
    }

    private void EnsureNoteVisible()
    {
        if (_noteBox == null || !IsLoaded) return;
        UpdateLayout();
        double top, bottom;
        try
        {
            top = _noteBox.TranslatePoint(new Point(), DocScroller).Y;
            bottom = _noteBox.TranslatePoint(new Point(0, _noteBox.ActualHeight), DocScroller).Y;
        }
        catch (InvalidOperationException) { return; }
        if (top >= 0 && bottom <= DocScroller.ViewportHeight) return;
        DocScroller.ScrollToVerticalOffset(DocScroller.VerticalOffset + bottom - DocScroller.ViewportHeight + 96);
    }

    private void NoteBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (sender != _noteBox || _noteEditing == null || _repairingNote) return;
        var box = _noteBox;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            // Undo/redo of the number mark inside the note editor (see NoteMarkContainer).
            if (box != _noteBox || NoteOps.Broken(box.Document) is not { Count: > 0 } broken) return;
            var undo = UndoSwitch.Off(box.Document);
            _repairingNote = true;
            try { NoteOps.Repair(broken); foreach (var m in NoteOps.Marks(box.Document)) m.Label = _noteState?.Labels.GetValueOrDefault(_noteEditing) ?? ""; }
            finally { _repairingNote = false; undo?.On(); }
        });
        _noteEditing.IsDirty = true;
        _noteRenders.Remove(_noteEditing);
        MarkDirty();
        _changedSinceAutosave = true;
        _noteTimer.Stop();
        _noteTimer.Start();
    }

    private void NoteBox_SelectionChanged(object sender, RoutedEventArgs e)
    {
        if (sender != _noteBox) return;
        UpdateToolbar();
        UpdateRulers();
    }

    /// <summary>Selects the position after a note's reference in the body and scrolls to it.</summary>
    private void GoToReference(NoteInfo note)
    {
        if (_noteBox != null) EndNoteEdit(focusBody: false);
        if (note == null || _noteState?.ReferenceOf.TryGetValue(note, out var c) != true) return;
        Editor.Focus();
        Editor.CaretPosition = c.ElementEnd;
        ScrollIntoView(c.ElementStart);
    }

    /// <summary>
    /// Clipboard and print copies: WPF serializes no embedded UI elements, so the references between start and end are
    /// replaced (display-only, no undo) by superscript Runs showing their numbers until the result is disposed. Pasting
    /// a copied reference therefore pastes its number as text. range: the same range in the modified document.
    /// </summary>
    private IDisposable ReferencesAsText(TextPointer start, TextPointer end, out TextRange range, bool restoreSelection = false)
    {
        range = null;
        var doc = Editor.Document;
        if (doc == null || _review.Footnotes.Count + _review.Endnotes.Count == 0 || !start.IsInSameDocument(doc.ContentStart)) return null;
        var refs = NoteOps.Scan(doc).Where(r => r.Container.ElementStart.CompareTo(start) >= 0 && r.Container.ElementEnd.CompareTo(end) <= 0
                                                && r.Ref.Label.Length > 0).ToList();
        if (refs.Count == 0) return null;
        int s0 = doc.ContentStart.GetOffsetToPosition(start), e0 = doc.ContentStart.GetOffsetToPosition(end), growth = 0;
        var swapped = new List<(InlineUIContainer Container, Run Run)>();
        WithPageLayoutChange(() =>
        {
            foreach (var (r, c) in refs)
            {
                var tb = r.Child as TextBlock;
                var run = new Run(r.Label) { BaselineAlignment = Formatting.Superscript };
                if (tb != null) { run.FontFamily = tb.FontFamily; run.FontSize = tb.FontSize; run.Foreground = tb.Foreground; }
                c.SiblingInlines.InsertBefore(c, run);
                c.SiblingInlines.Remove(c);
                swapped.Add((c, run));
                growth += r.Label.Length - 1; // a container and a one-character run take the same number of positions
            }
        });
        range = new TextRange(doc.ContentStart.GetPositionAtOffset(s0), doc.ContentStart.GetPositionAtOffset(e0 + growth));
        return new Restore(() => WithPageLayoutChange(() =>
        {
            for (int i = swapped.Count - 1; i >= 0; i--)
            {
                var (c, run) = swapped[i];
                run.SiblingInlines.InsertBefore(run, c);
                run.SiblingInlines.Remove(run);
            }
            if (restoreSelection) Editor.Selection.Select(doc.ContentStart.GetPositionAtOffset(s0), doc.ContentStart.GetPositionAtOffset(e0));
        }));
    }

    #endregion

    #region Commands

    private void Notes_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Handled) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var mods = Keyboard.Modifiers;
        if (mods == (ModifierKeys.Control | ModifierKeys.Alt) && key is Key.F or Key.D)
        {
            e.Handled = true;
            InsertNote(key == Key.F ? NoteKind.Footnote : NoteKind.Endnote);
        }
        else if (mods == ModifierKeys.None && key == Key.Escape && _noteBox != null)
        {
            e.Handled = true;
            EndNoteEdit();
        }
    }

    private void InsertFootnote_Click(object sender, RoutedEventArgs e) => InsertNote(NoteKind.Footnote);
    private void InsertEndnote_Click(object sender, RoutedEventArgs e) => InsertNote(NoteKind.Endnote);
    private void NextFootnote_Click(object sender, RoutedEventArgs e) => NavigateNote(NoteKind.Footnote, 1);

    private void NextFootnoteMenu_Click(object sender, RoutedEventArgs e) => ShowMenu((FrameworkElement)sender,
        ("Next Footnote", () => NavigateNote(NoteKind.Footnote, 1)),
        ("Previous Footnote", () => NavigateNote(NoteKind.Footnote, -1)),
        ("Next Endnote", () => NavigateNote(NoteKind.Endnote, 1)),
        ("Previous Endnote", () => NavigateNote(NoteKind.Endnote, -1)));

    private void ShowNotes_Click(object sender, RoutedEventArgs e) => ShowNotes();

    /// <summary>Inserts a footnote/endnote reference at the caret and opens the new note's editor.</summary>
    public NoteInfo InsertNote(NoteKind kind)
    {
        var what = kind == NoteKind.Footnote ? "Footnotes" : "Endnotes";
        if (IsEditingHeaderFooter) { Flash($"{what} can't be inserted in a header or footer."); return null; }
        if (_noteBox != null) { Flash($"{what} can't be inserted inside a note."); return null; }
        Editor.Focus();
        var note = new NoteInfo { Kind = kind, Content = NoteOps.CreateNoteDocument(kind, Editor.Document), IsDirty = true };
        (kind == NoteKind.Footnote ? _review.Footnotes : _review.Endnotes).Add(note);
        _review.IsDirty = true;

        var sel = Editor.Selection;
        var font = sel.GetPropertyValue(TextElement.FontFamilyProperty) as FontFamily ?? Editor.Document.FontFamily;
        var size = sel.GetPropertyValue(TextElement.FontSizeProperty) is double d && d > 0 ? d : Editor.Document.FontSize;
        if (sel.GetPropertyValue(Inline.BaselineAlignmentProperty) is BaselineAlignment b && b is Formatting.Superscript or BaselineAlignment.Subscript)
            size /= Formatting.ScriptScale;
        var fg = sel.GetPropertyValue(TextElement.ForegroundProperty) as Brush ?? Brushes.Black;
        InlineUIContainer container;
        Editor.BeginChange();
        try
        {
            var pos = sel.End.GetInsertionPosition(LogicalDirection.Forward);
            container = NoteOps.InsertReference(note, pos, font, size, fg);
            Editor.CaretPosition = container.ElementEnd;
        }
        finally { Editor.EndChange(); }
        MarkDirty();
        _changedSinceAutosave = true;
        RepaginateNow(true);
        BeginNoteEdit(note);
        return note;
    }

    /// <summary>Next/previous reference of a kind in the body (or the next/previous note while editing one).</summary>
    private void NavigateNote(NoteKind kind, int direction)
    {
        RepaginateNow(true);
        var state = _noteState;
        var what = kind == NoteKind.Footnote ? "footnote" : "endnote";
        if (state == null) { Flash($"There are no {what}s."); return; }
        var notes = kind == NoteKind.Footnote ? state.Footnotes : state.Endnotes;
        if (_noteBox != null && _noteEditing?.Kind == kind)
        {
            var i = notes.IndexOf(_noteEditing) + direction;
            if (i >= 0 && i < notes.Count) BeginNoteEdit(notes[i]);
            else Flash($"No more {what}s.");
            return;
        }
        if (_noteBox != null) EndNoteEdit();
        var caret = Editor.CaretPosition;
        var refs = state.References.Where(r => r.Ref.Note?.Kind == kind).Select(r => r.Container).ToList();
        // Compare normalized positions: the caret "after a reference" may sit just inside the following run.
        var at = caret.GetInsertionPosition(LogicalDirection.Forward);
        TextPointer After(InlineUIContainer c) => c.ElementEnd.GetInsertionPosition(LogicalDirection.Forward);
        var target = direction > 0
            ? refs.FirstOrDefault(c => After(c).CompareTo(at) > 0)
            : refs.LastOrDefault(c => After(c).CompareTo(at) < 0);
        if (target == null) { Flash($"No more {what}s."); return; }
        Editor.Focus();
        Editor.CaretPosition = target.ElementEnd;
        ScrollIntoView(target.ElementStart);
    }

    /// <summary>Show Notes: from a note to its reference, from the body to the note of the nearest reference.</summary>
    private void ShowNotes()
    {
        if (_noteBox != null) { GoToReference(_noteEditing); return; }
        RepaginateNow(true);
        if (_noteState == null || _noteState.References.Count == 0) { Flash("There are no footnotes or endnotes."); return; }
        var caret = Editor.CaretPosition;
        var near = _noteState.References.LastOrDefault(r => r.Container.ElementStart.CompareTo(caret) < 0 && r.Ref.Note != null);
        if (near.Ref == null) near = _noteState.References.First(r => r.Ref.Note != null);
        BeginNoteEdit(near.Ref.Note);
    }

    #endregion

    #region Self-test

    partial void SelfTestNotes(Action<string, Func<bool>> step, string folder)
    {
        var tests = Path.GetFullPath(Path.Combine(folder, ".."));
        var notesPath = Path.Combine(tests, "notes.docx");
        step("notes: notes.docx exists (tests/make_notes.py)", () => File.Exists(notesPath));
        if (!File.Exists(notesPath)) return;

        SelfTestNotesCore(step, folder, tests, notesPath);
    }

    private void SelfTestNotesCore(Action<string, Func<bool>> step, string folder, string tests, string notesPath)
    {
        static byte[] PartBytes(string docx, string name)
        {
            using var zip = ZipFile.OpenRead(docx);
            var entry = zip.GetEntry(name);
            if (entry == null) return null;
            using var s = entry.Open();
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            return ms.ToArray();
        }
        static string Part(string docx, string name) => PartBytes(docx, name) is byte[] b ? System.Text.Encoding.UTF8.GetString(b) : null;
        static int Count(string text, string what) => System.Text.RegularExpressions.Regex.Matches(text ?? "", System.Text.RegularExpressions.Regex.Escape(what)).Count;
        string Text(NoteInfo n) => NoteOps.TooltipText(n);
        NoteInfo Footnote(string text) => _review.Footnotes.FirstOrDefault(n => Text(n).Contains(text));
        Paragraph FindParagraph(string text) => DocHelpers.AllParagraphs(Editor.Document.Blocks).FirstOrDefault(p => new TextRange(p.ContentStart, p.ContentEnd).Text.Contains(text));
        List<NoteReference> Refs(NoteKind kind) => NoteOps.Scan(Editor.Document).Select(r => r.Ref).Where(r => r.Note?.Kind == kind).ToList();
        PageInfo PageOfReference(NoteInfo n)
        {
            var c = _noteState.ReferenceOf[n];
            var rect = c.ElementStart.GetCharacterRect(LogicalDirection.Forward);
            return _pages[PageIndexAt(rect.Top + rect.Height / 2)];
        }
        bool PagesConsistent(out string why)
        {
            why = "";
            var withNotes = _pages.Where(p => p.Notes.Any(n => n.Note.Kind == NoteKind.Footnote)).ToList();
            if (withNotes.Count < 2) { why = $"{withNotes.Count} pages with footnotes"; return false; }
            foreach (var p in _pages)
            {
                var bottomLimit = p.Top + p.Height - _bottomExtent + 1;
                foreach (var n in p.Notes.Where(n => n.Note.Kind == NoteKind.Footnote))
                {
                    if (n.Rect.Bottom > bottomLimit || n.Rect.Top < p.ContentBottom - 0.5) { why = $"page {p.Index + 1}: note outside its area"; return false; }
                    if (PageOfReference(n.Note) != p) { why = $"page {p.Index + 1}: note {n.Label} belongs to another page"; return false; }
                }
            }
            foreach (var note in _noteState.Footnotes)
            {
                var p = PageOfReference(note);
                if (!p.Notes.Any(n => n.Note == note)) { why = $"note {_noteState.Labels[note]} missing from page {p.Index + 1}"; return false; }
            }
            foreach (var u in MeasureUnits())
            {
                double top = u.PadInside ? u.Top + u.Pad : u.Top;
                var p = _pages[PageIndexAt(top)];
                if (u.Bottom > p.ContentBottom + 1) { why = $"text runs into the footnote area on page {p.Index + 1}"; return false; }
            }
            return true;
        }
        bool Consistent() => PagesConsistent(out var why) ? true : throw new Exception(why);

        // ---- reading ----
        OpenFile(notesPath);
        RepaginateNow(true);
        step("notes: notes.docx loads 18 footnotes and 3 endnotes as editable notes (not 'kept but not editable')", () =>
            _review.Footnotes.Count == 18 && _review.Endnotes.Count == 3 && _review.Footnotes.All(n => n.OriginalXml != null && n.Content != null)
            && !_preserved.Any(p => p.Contains("note")) && Text(_review.Footnotes[0]).Contains("Footnote 1: a short explanatory note"));
        step("notes: footnote content keeps formatting and links (notes part relationships)", () =>
        {
            var n = Footnote("Bold source");
            var runs = DocHelpers.AllRuns(n.Content).ToList();
            var link = DocHelpers.AllParagraphs(n.Content.Blocks).SelectMany(p => p.Inlines).OfType<Hyperlink>().FirstOrDefault();
            return runs.Any(r => r.Text.Contains("Bold source") && r.FontWeight == FontWeights.Bold)
                   && runs.Any(r => r.Text.Contains("italic title") && r.FontStyle == FontStyles.Italic)
                   && link?.NavigateUri?.ToString() == "https://example.com/notes";
        });
        step("notes: numbering follows document order (1, 2, 3... / custom endnote format A, B, C) and marks match", () =>
        {
            var f = Refs(NoteKind.Footnote);
            var e = Refs(NoteKind.Endnote);
            return f.Select(r => r.Label).SequenceEqual(Enumerable.Range(1, 18).Select(i => i.ToString()))
                   && e.Select(r => r.Label).SequenceEqual(new[] { "A", "B", "C" })
                   && _review.EndnoteNumbering.Format == "upperLetter"
                   && f.All(r => NoteOps.Marks(r.Note.Content).Any() && NoteOps.Marks(r.Note.Content).All(m => m.Label == r.Label));
        });
        step("notes: number formats (lowerRoman, upperLetter, chicago, numStart)", () =>
            NoteOps.FormatNumber(4, new NoteNumbering("lowerRoman")) == "iv" && NoteOps.FormatNumber(28, new NoteNumbering("upperLetter")) == "BB"
            && NoteOps.FormatNumber(2, new NoteNumbering("chicago")) == "†" && NoteOps.FormatNumber(1, new NoteNumbering("decimal", 5)) == "5");

        // ---- page view ----
        step("notes: page view: footnotes sit above the footer of the page holding their reference; text stays above them", Consistent);
        step("notes: pagination with footnotes is stable", () => { RepaginateNow(true); RepaginateNow(true); return !_lastPassChanged; });
        step("notes: endnotes follow the last line of text on the last page", () =>
        {
            var en = _pages.SelectMany(p => p.Notes).Where(n => n.Note.Kind == NoteKind.Endnote).ToList();
            var last = _pages.Last(p => p.Notes.Any(n => n.Note.Kind == NoteKind.Endnote));
            return en.Count == 3 && en[0].Label == "A" && last.Index == _pages.Count - 1
                   && en[0].Rect.Top > _pages.Last(p => p.FirstBlock != null).LastBottom;
        });
        step("notes: print/PDF pages draw the footnotes and endnotes", () =>
        {
            var paginator = CreatePaginator();
            var n = ComputePages(paginator);
            var first = HeaderFooterRenderer.DrawnText(paginator.GetPage(0).Visual);
            var lastText = HeaderFooterRenderer.DrawnText(paginator.GetPage(n - 1).Visual);
            return n == _pages.Count && first.Contains("Footnote 1:") && lastText.Contains("Endnote 3,") ? true
                : throw new Exception($"{n} vs {_pages.Count}: {first[^Math.Min(200, first.Length)..]} || {lastText[..Math.Min(200, lastText.Length)]}");
        });
        step("notes: the reference tooltip shows the note text", () => NoteOps.TooltipText(Refs(NoteKind.Footnote)[0].Note).StartsWith("Footnote 1:"));
        step("notes: copies made through XAML (print, clipboard) show the reference numbers as superscript text", () =>
        {
            var before = NoteOps.Scan(Editor.Document).Select(r => r.Container).ToList();
            FlowDocument clone;
            using (ReferencesAsText(Editor.Document.ContentStart, Editor.Document.ContentEnd, out _)) clone = DocHelpers.Clone(Editor.Document);
            var after = NoteOps.Scan(Editor.Document).Select(r => r.Container).ToList();
            var p1 = DocHelpers.AllParagraphs(clone.Blocks).First(p => new TextRange(p.ContentStart, p.ContentEnd).Text.Contains("Paragraph 1."));
            var sup = p1.Inlines.OfType<Run>().FirstOrDefault(r => r.BaselineAlignment == Formatting.Superscript);
            return sup?.Text == "1" && before.Count == 21 && after.SequenceEqual(before) && !_dirty && !Editor.CanUndo;
        });

        // ---- editing ----
        step("notes: clicking a note at the bottom of a page edits it in place (ActiveEditor)", () =>
        {
            var p = _pages.First(x => x.Notes.Count > 1);
            var n = p.Notes[1];
            NoteAreaClicked(p, new Point(n.Rect.Left + 60, n.Rect.Top + n.Rect.Height / 2), 1);
            UpdateLayout();
            var ok = IsEditingNote && _noteEditing == n.Note && ActiveEditor == _noteBox && _noteBox.Document == n.Note.Content;
            EndNoteEdit();
            return ok && !IsEditingNote && ActiveEditor == Editor;
        });
        step("notes: Next/Previous Footnote move between references; Show Notes opens the note; Esc returns", () =>
        {
            Editor.CaretPosition = Editor.Document.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
            NavigateNote(NoteKind.Footnote, 1);
            NavigateNote(NoteKind.Footnote, 1);
            var refs = Refs(NoteKind.Footnote);
            bool After(NoteInfo n) => Math.Abs(_noteState.ReferenceOf[n].ElementEnd.GetOffsetToPosition(Editor.CaretPosition)) <= 1;
            var atSecond = After(refs[1].Note);
            NavigateNote(NoteKind.Footnote, -1);
            var atFirst = After(refs[0].Note);
            ShowNotes();
            var opened = _noteEditing == refs[0].Note;
            var esc = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(this), 0, Key.Escape) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            Notes_PreviewKeyDown(this, esc);
            var back = After(refs[0].Note);
            return atSecond && atFirst && opened && !IsEditingNote && back ? true : throw new Exception($"{atSecond} {atFirst} {opened} {IsEditingNote} {back}");
        });

        NoteInfo inserted = null;
        step("notes: Insert Footnote adds a reference at the caret, renumbers, and opens the note editor", () =>
        {
            Editor.CaretPosition = FindParagraph("Paragraph 3.").ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
            inserted = InsertNote(NoteKind.Footnote);
            var refs = Refs(NoteKind.Footnote);
            return inserted != null && IsEditingNote && _noteEditing == inserted && refs[2].Note == inserted && refs[2].Label == "3"
                   && refs.Count == 19 && refs[^1].Label == "19" && Footnote("Bold source") == refs[3].Note
                   && NoteOps.Marks(inserted.Content).Single().Label == "3";
        });
        step("notes: typing and bold in the note editor", () =>
        {
            _noteBox.Selection.Text = "Inserted by the self-test, ";
            _noteBox.CaretPosition = _noteBox.Selection.End;
            _noteBox.Selection.Text = "bold part";
            EditingCommands.ToggleBold.Execute(null, _noteBox);
            _noteBox.CaretPosition = _noteBox.Selection.End;
            var runs = DocHelpers.AllRuns(inserted.Content).ToList();
            return inserted.IsDirty && Text(inserted).Contains("Inserted by the self-test, bold part")
                   && runs.Any(r => r.Text == "bold part" && r.FontWeight == FontWeights.Bold);
        });
        step("notes: the edited note is laid out on the page of its reference", () =>
        {
            EndNoteEdit();
            RepaginateNow(true);
            return Consistent() && PageOfReference(inserted).Notes.Any(n => n.Note == inserted && n.Label == "3");
        });
        step("notes: Insert Footnote is refused while a header is edited", () =>
        {
            BeginHeaderFooterEdit(0, HeaderFooterKind.Header);
            var n = InsertNote(NoteKind.Footnote);
            EndHeaderFooterEdit();
            return n == null && Refs(NoteKind.Footnote).Count == 19;
        });

        NoteInfo endnote = null;
        step("notes: Insert Endnote (end of paragraph 1) renumbers the endnotes", () =>
        {
            Editor.CaretPosition = FindParagraph("Paragraph 1.").ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
            endnote = InsertNote(NoteKind.Endnote);
            _noteBox.Selection.Text = "New endnote.";
            EndNoteEdit();
            RepaginateNow(true);
            var e = Refs(NoteKind.Endnote);
            return e.Count == 4 && e[0].Note == endnote && e[0].Label == "A" && e[1].Label == "B" && Text(endnote).Contains("New endnote.");
        });
        step("notes: undo of Insert Endnote removes the reference (note hidden), redo brings the same note back", () =>
        {
            Editor.Focus();
            Editor.Undo();
            RepaginateNow(true);
            var afterUndo = Refs(NoteKind.Endnote).Count == 3 && !_pages.SelectMany(p => p.Notes).Any(n => n.Note == endnote);
            var u1 = Refs(NoteKind.Endnote).Count;
            Editor.Redo();
            RepaginateNow(true);
            var e = Refs(NoteKind.Endnote);
            if (!(afterUndo && e.Count == 4 && e[0].Note == endnote)) throw new Exception($"undo {u1} redo {e.Count} same {e.FirstOrDefault()?.Note == endnote} kinds {string.Join(",", NoteOps.Containers(Editor.Document).Select(c => c.Child?.GetType().Name ?? "null").Distinct())}");
            return afterUndo && e.Count == 4 && e[0].Note == endnote && _pages.SelectMany(p => p.Notes).Any(n => n.Note == endnote);
        });

        var deleted = Footnote("Footnote 5: a short");
        step("notes: deleting a reference hides its note and renumbers; undo restores the same note; redo deletes again", () =>
        {
            var c = _noteState.ReferenceOf[deleted];
            Editor.Selection.Select(c.ElementStart, c.ElementEnd);
            Editor.Selection.Text = "";
            RepaginateNow(true);
            var gone = !_noteState.ReferenceOf.ContainsKey(deleted) && Refs(NoteKind.Footnote).Count == 18
                       && !_pages.SelectMany(p => p.Notes).Any(n => n.Note == deleted);
            Editor.Undo();
            RepaginateNow(true);
            var back = _noteState.ReferenceOf.ContainsKey(deleted) && Refs(NoteKind.Footnote).Count == 19;
            Editor.Redo();
            RepaginateNow(true);
            return gone && back && !_noteState.ReferenceOf.ContainsKey(deleted) && Refs(NoteKind.Footnote).Count == 18;
        });

        step("notes: copy + paste of a reference pastes its number as superscript text (no second note); the original stays", () =>
        {
            var source = Footnote("Footnote 6: a short");
            var c = _noteState.ReferenceOf[source];
            var label = _noteState.Labels[source];
            var para = FindParagraph("Paragraph 8.");
            Editor.Selection.Select(c.ElementStart, c.ElementEnd);
            // What WPF's Copy puts in the data object, then the Copying event (no system clipboard: other processes may hold it).
            var data = new DataObject();
            data.SetData(DataFormats.UnicodeText, Editor.Selection.Text);
            data.SetData(DataFormats.Xaml, "");
            Editor.RaiseEvent(new DataObjectCopyingEventArgs(data, false));
            var copiedText = data.GetData(DataFormats.UnicodeText) as string;
            var xaml = data.GetData(DataFormats.Xaml) as string;
            var stillThere = _noteState.ReferenceOf.ContainsKey(source) && NoteOps.Scan(Editor.Document).Any(r => r.Container == c)
                             && Math.Abs(Editor.Selection.Start.GetOffsetToPosition(c.ElementStart)) <= 1;
            Editor.CaretPosition = para.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
            Editor.BeginChange();
            using (var ms = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(xaml ?? "")))
                new TextRange(Editor.CaretPosition, Editor.CaretPosition).Load(ms, DataFormats.Xaml); // = Paste of the XAML format
            Editor.EndChange();
            RepaginateNow(true);
            var last = para.Inlines.OfType<Run>().LastOrDefault(r => r.BaselineAlignment == Formatting.Superscript);
            return copiedText == label && stillThere && last?.Text == label && Refs(NoteKind.Footnote).Count == 18
                   && _noteState.ReferenceOf.ContainsKey(source);
        });
        step("notes: two references to one note (e.g. pasted from another copy) get separate notes", () =>
        {
            var source = Footnote("Footnote 6: a short");
            var c = _noteState.ReferenceOf[source];
            var para = FindParagraph("Paragraph 8.");
            Editor.BeginChange();
            NoteOps.InsertReference(source, para.ContentEnd.GetInsertionPosition(LogicalDirection.Backward), para.FontFamily, para.FontSize, Brushes.Black);
            Editor.EndChange();
            RepaginateNow(true);
            var copy = Refs(NoteKind.Footnote).Select(r => r.Note).FirstOrDefault(n => n != source && Text(n) == Text(source));
            return copy != null && copy.Content != source.Content && _review.Footnotes.Contains(copy) && Refs(NoteKind.Footnote).Count == 19;
        });
        step("notes: after all edits the page view is consistent", () => { RepaginateNow(true); return Consistent(); });

        // ---- saving ----
        var edited = Path.Combine(folder, "notes_edited.docx");
        step("notes: save (preserve mode) writes new/edited notes, drops the deleted one, keeps separators", () =>
        {
            SaveTo(edited);
            var fx = Part(edited, "word/footnotes.xml");
            var ex = Part(edited, "word/endnotes.xml");
            var dx = Part(edited, "word/document.xml");
            return fx.Contains("Inserted by the self-test") && fx.Contains("w:type=\"separator\"") && fx.Contains("continuationSeparator")
                   && !fx.Contains("Footnote 5: a short") && Count(fx, "Footnote 6: a short") == 2 && ex.Contains("New endnote.")
                   && Count(dx, "<w:footnoteReference ") == 19 && Count(dx, "<w:endnoteReference ") == 4;
        });
        step("notes: the saved file reopens with the same notes (bold kept, numbers)", () =>
        {
            var back = FileFormats.Load(edited);
            var r = back.Review;
            var refs = NoteOps.Scan(back.Doc);
            var mine = r.Footnotes.FirstOrDefault(n => NoteOps.TooltipText(n).Contains("Inserted by the self-test"));
            return r.Footnotes.Count == 19 && r.Endnotes.Count == 4 && refs.Count(x => x.Ref.Note?.Kind == NoteKind.Footnote) == 19
                   && mine != null && DocHelpers.AllRuns(mine.Content).Any(x => x.Text.Contains("bold part") && x.FontWeight == FontWeights.Bold)
                   && refs.First(x => x.Ref.Note == mine).Ref.Label == "3"
                   && NoteOps.TooltipText(refs.First(x => x.Ref.Note?.Kind == NoteKind.Endnote).Ref.Note).Contains("New endnote.");
        });
        var fresh = Path.Combine(folder, "notes_new.docx");
        step("notes: save as a new file (no original package) writes notes parts, separators and note styles", () =>
        {
            FileFormats.Save(Editor.Document, _page, fresh, null, _sections, _review);
            var fx = Part(fresh, "word/footnotes.xml");
            var sx = Part(fresh, "word/styles.xml");
            var back = FileFormats.Load(fresh);
            return fx != null && fx.Contains("w:id=\"-1\"") && fx.Contains("w:id=\"0\"") && fx.Contains("footnoteRef")
                   && sx.Contains("FootnoteReference") && sx.Contains("FootnoteText") && sx.Contains("EndnoteReference")
                   && back.Review.Footnotes.Count == 19 && back.Review.Endnotes.Count == 4
                   && NoteOps.Scan(back.Doc).Where(x => x.Ref.Note?.Kind == NoteKind.Footnote).Select(x => x.Ref.Label)
                       .SequenceEqual(Enumerable.Range(1, 19).Select(i => i.ToString()));
        });
        step("notes: documents opened and saved untouched keep footnotes.xml / endnotes.xml byte for byte (notes.docx, complex.docx)", () =>
        {
            OpenFile(notesPath);
            RepaginateNow(true);
            var a = Path.Combine(folder, "notes_untouched.docx");
            SaveTo(a);
            var complex = Path.Combine(tests, "complex.docx");
            OpenFile(complex);
            RepaginateNow(true);
            var b = Path.Combine(folder, "complex_notes_untouched.docx");
            SaveTo(b);
            return PartBytes(a, "word/footnotes.xml").SequenceEqual(PartBytes(notesPath, "word/footnotes.xml"))
                   && PartBytes(a, "word/endnotes.xml").SequenceEqual(PartBytes(notesPath, "word/endnotes.xml"))
                   && PartBytes(b, "word/footnotes.xml").SequenceEqual(PartBytes(complex, "word/footnotes.xml"))
                   && PartBytes(b, "word/endnotes.xml").SequenceEqual(PartBytes(complex, "word/endnotes.xml"));
        });
        step("notes: complex.docx: editing a footnote rewrites footnotes.xml only (endnotes.xml stays identical)", () =>
        {
            var complex = Path.Combine(tests, "complex.docx");
            var n = _review.Footnotes.First();
            BeginNoteEdit(n);
            _noteBox.CaretPosition = n.Content.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
            _noteBox.Selection.Text = " Edited.";
            EndNoteEdit();
            var c = Path.Combine(folder, "complex_notes_edited.docx");
            SaveTo(c);
            var fx = Part(c, "word/footnotes.xml");
            return fx.Contains("Edited.") && fx.Contains("Second footnote, with more detail.") && fx.Contains("w:type=\"separator\"")
                   && PartBytes(c, "word/endnotes.xml").SequenceEqual(PartBytes(complex, "word/endnotes.xml"));
        });

        // ---- a new document ----
        NewDocument(force: true);
        Editor.Focus();
        step("notes: new document: two footnotes on page 1, saved and reopened", () =>
        {
            Editor.Selection.Text = "First sentence.";
            Editor.CaretPosition = Editor.Selection.End;
            InsertNote(NoteKind.Footnote);
            _noteBox.Selection.Text = "Note A.";
            EndNoteEdit();
            Editor.CaretPosition = Editor.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
            Editor.Selection.Text = " Second sentence.";
            Editor.CaretPosition = Editor.Selection.End;
            InsertNote(NoteKind.Footnote);
            _noteBox.Selection.Text = "Note B.";
            EndNoteEdit();
            RepaginateNow(true);
            var path = Path.Combine(folder, "notes_typed.docx");
            SaveTo(path);
            var back = FileFormats.Load(path);
            return _pages[0].Notes.Count == 2 && _pages[0].Notes[1].Label == "2" && back.Review.Footnotes.Count == 2
                   && NoteOps.TooltipText(back.Review.Footnotes[1]).Contains("Note B.");
        });

        // ---- performance: documents without notes pay nothing ----
        step("notes: large.docx (no notes): the notes pass is skipped", () =>
        {
            OpenFile(Path.Combine(tests, "large.docx"));
            RepaginateNow(true);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var r = NotesForPagination();
            return r == null && _noteState == null && sw.Elapsed.TotalMilliseconds < 5;
        });
        NewDocument(force: true);
    }

    #endregion
}
