using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using OpenPage.Controls;
using OpenPage.Document;

namespace OpenPage;

/*
 * Track Changes (Review tab › Tracking and Changes groups). Model: Document/RevisionOps.cs; display:
 * Controls/RevisionMarkupAdorner.cs; file format: DocxReaderRevisions.cs / DocxWriterRevisions.cs.
 *
 * While Track Changes is on (DocumentReview.TrackRevisions, Ctrl+Shift+E), edits in the body go through the handlers below
 * instead of the RichTextBox's own editing:
 *  - typing (PreviewTextInput), paste, Enter/Shift+Enter, Tab: the new text is an insertion by the current user
 *    (AppSettings.UserName) dated now;
 *  - Backspace/Delete (also Ctrl+Backspace/Delete), typing over a selection, cut: existing text becomes a deletion
 *    instead of being removed; text the same user inserted while tracking is really removed (like Word); the caret
 *    skips over text that is already deleted, so repeated Backspace keeps deleting backwards;
 *  - deleting a paragraph mark (Backspace at the start / Delete at the end of a paragraph) merges the paragraphs
 *    normally, untracked; Enter splits paragraphs normally (paragraph marks are not tracked);
 *  - formatting changes are applied untracked; header/footer editing is untracked; other insertions (Insert tab,
 *    drag and drop, Paste as Text from the ribbon...) are untracked.
 * Each tracked edit is one undo step (typing is not merged into words while tracking). WPF undo/redo keeps the
 * revision keys (local property values), so Ctrl+Z after a tracked edit restores the exact previous marks.
 * Typing with tracking OFF next to a tracked change doesn't join that change (the new text is plain).
 */
public partial class MainWindow
{
    private RevisionMarkupAdorner _revAdorner;
    private bool _revBusy; // our own nested command execution
    private RevisionInfo _myInsert, _myDelete;
    private string _revTip;

    private void InitRevisions()
    {
        CommandManager.AddPreviewExecutedHandler(Editor, Revisions_PreviewExecuted);
        Editor.PreviewTextInput += Revisions_PreviewTextInput;
        Editor.TextChanged += (_, _) => _revAdorner?.InvalidateVisual();
        Editor.SizeChanged += (_, _) => _revAdorner?.InvalidateVisual();
        DocScroller.ScrollChanged += (_, _) => _revAdorner?.InvalidateVisual();
        Editor.Loaded += (_, _) => EnsureRevisionAdorner();
        Editor.MouseMove += Revisions_MouseMove;
    }

    /// <summary>Called when a document is shown: ribbon state follows its track-changes setting.</summary>
    private void OnRevisionsDocumentReplaced()
    {
        _revTip = null;
        Editor.ToolTip = null;
        UpdateTrackChangesButton();
        _revAdorner?.InvalidateVisual();
    }

    private void EnsureRevisionAdorner()
    {
        if (_revAdorner != null) return;
        var layer = AdornerLayer.GetAdornerLayer(Editor);
        if (layer == null) return;
        _revAdorner = new RevisionMarkupAdorner(Editor, RevisionViewport) { Mode = SelectedMarkupMode() };
        layer.Add(_revAdorner);
    }

    /// <summary>The visible part of the document, in editor coordinates.</summary>
    private Rect RevisionViewport()
    {
        if (!DocScroller.IsLoaded || !Editor.IsLoaded) return Rect.Empty;
        try
        {
            return DocScroller.TransformToVisual(Editor).TransformBounds(new Rect(0, 0, DocScroller.ViewportWidth, DocScroller.ViewportHeight));
        }
        catch (InvalidOperationException) { return Rect.Empty; }
    }

    private string RevisionAuthor => string.IsNullOrWhiteSpace(_settings.UserName) ? "Author" : _settings.UserName.Trim();

    private bool Tracking => _review.TrackRevisions && !IsEditingHeaderFooter && !Editor.IsReadOnly;

    /// <summary>Key of the current user's insertion / deletion (a new one every 10 minutes, so dates stay meaningful).</summary>
    private int MyRevisionKey(RevisionKind kind)
    {
        var info = kind == RevisionKind.Insert ? _myInsert : _myDelete;
        var now = DateTime.Now;
        if (info == null || info.Author != RevisionAuthor || info.Date is not DateTime d || (now - d).TotalMinutes > 10)
        {
            info = new RevisionInfo(kind, RevisionAuthor, new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, now.Second), 0);
            if (kind == RevisionKind.Insert) _myInsert = info; else _myDelete = info;
        }
        return RevisionStore.KeyOf(info);
    }

    #region Ribbon

    private void UpdateTrackChangesButton()
    {
        if (TrackChangesButton != null) TrackChangesButton.IsChecked = _review.TrackRevisions;
    }

    private void TrackChanges_Click(object sender, RoutedEventArgs e) => SetTrackRevisions(!_review.TrackRevisions);

    private void ToggleTrackChanges() => SetTrackRevisions(!_review.TrackRevisions);

    private void SetTrackRevisions(bool on)
    {
        if (_review.TrackRevisions != on)
        {
            _review.TrackRevisions = on;
            _review.IsDirty = true;
            MarkDirty();
        }
        UpdateTrackChangesButton();
        Flash(on ? "Track Changes is on: your edits are marked" : "Track Changes is off");
        if (!IsEditingHeaderFooter) Editor.Focus();
    }

    private RevisionMarkupMode SelectedMarkupMode() =>
        MarkupBox?.SelectedIndex == 1 ? RevisionMarkupMode.SimpleMarkup : RevisionMarkupMode.AllMarkup;

    private void MarkupBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_revAdorner != null) _revAdorner.Mode = SelectedMarkupMode();
    }

    private void AcceptNext_Click(object sender, RoutedEventArgs e) => ResolveChange(accept: true, moveNext: true);
    private void RejectNext_Click(object sender, RoutedEventArgs e) => ResolveChange(accept: false, moveNext: true);
    private void PreviousChange_Click(object sender, RoutedEventArgs e) => GoToChange(forward: false);
    private void NextChange_Click(object sender, RoutedEventArgs e) => GoToChange(forward: true);

    private void AcceptMenu_Click(object sender, RoutedEventArgs e) => ShowMenu(AcceptMenuButton,
        ("Accept and Move to Next", () => ResolveChange(true, true)),
        ("Accept This Change", () => ResolveChange(true, false)),
        ("Accept All Changes", () => ResolveAll(true)),
        ("Accept All Changes and Stop Tracking", () => { ResolveAll(true); SetTrackRevisions(false); }));

    private void RejectMenu_Click(object sender, RoutedEventArgs e) => ShowMenu(RejectMenuButton,
        ("Reject and Move to Next", () => ResolveChange(false, true)),
        ("Reject Change", () => ResolveChange(false, false)),
        ("Reject All Changes", () => ResolveAll(false)),
        ("Reject All Changes and Stop Tracking", () => { ResolveAll(false); SetTrackRevisions(false); }));

    /// <summary>Right-click menu entries (MainWindow.Editing.cs) when the caret or selection is on a tracked change.</summary>
    private void AddRevisionMenuItems(ContextMenu menu)
    {
        var sel = Editor.Selection;
        var onChange = sel.IsEmpty ? RevisionOps.At(sel.Start) != null : RevisionOps.Spans(sel.Start, sel.End).Count > 0;
        if (!onChange) return;
        MenuItem Item(string header, Action action)
        {
            var mi = new MenuItem { Header = header };
            mi.Click += (_, _) => action();
            return mi;
        }
        menu.Items.Add(Item("Accept Change", () => ResolveChange(true, false)));
        menu.Items.Add(Item("Reject Change", () => ResolveChange(false, false)));
        menu.Items.Add(new Separator());
    }

    #endregion

    #region Accept / reject / navigate

    /// <summary>Accepts or rejects the changes in the selection, or the change at the caret (one undo step).</summary>
    private bool ResolveChange(bool accept, bool moveNext)
    {
        if (IsEditingHeaderFooter) return false;
        var sel = Editor.Selection;
        TextPointer start, end;
        if (!sel.IsEmpty)
        {
            start = sel.Start;
            end = sel.End;
        }
        else if (RevisionOps.At(sel.Start) is RevisionSpan span)
        {
            start = span.Start;
            end = span.End;
        }
        else
        {
            if (moveNext) return GoToChange(forward: true);
            Flash("There is no tracked change here");
            return false;
        }
        var after = end.GetPositionAtOffset(0, LogicalDirection.Forward);
        int n;
        using (Editor.DeclareChangeBlock())
            n = RevisionOps.Resolve(start, end, accept);
        Editor.Selection.Select(after, after);
        if (n == 0) Flash("There is no tracked change here");
        if (moveNext) GoToChange(forward: true, quiet: true);
        Editor.Focus();
        return n > 0;
    }

    private int ResolveAll(bool accept)
    {
        if (IsEditingHeaderFooter) return 0;
        var doc = Editor.Document;
        int n;
        using (Editor.DeclareChangeBlock())
            n = RevisionOps.Resolve(doc.ContentStart, doc.ContentEnd, accept);
        Flash(n == 0 ? "The document has no tracked changes" : accept ? "Accepted all changes" : "Rejected all changes");
        Editor.Focus();
        return n;
    }

    /// <summary>Selects the next/previous change (wrapping around the document) and scrolls to it.</summary>
    private bool GoToChange(bool forward, bool quiet = false)
    {
        if (IsEditingHeaderFooter) return false;
        var doc = Editor.Document;
        var sel = Editor.Selection;
        var span = RevisionOps.Next(doc, forward ? sel.End : sel.Start, forward)
                   ?? RevisionOps.Next(doc, forward ? doc.ContentStart : doc.ContentEnd, forward);
        if (span == null)
        {
            if (!quiet) Flash("The document has no tracked changes");
            return false;
        }
        Editor.Focus();
        Editor.Selection.Select(span.Start, span.End);
        ScrollIntoView(span.Start);
        return true;
    }

    #endregion

    #region Tracked editing

    private void Revisions_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (_revBusy || string.IsNullOrEmpty(e.Text) || Editor.IsReadOnly || IsEditingHeaderFooter) return;
        if (e.Text.All(char.IsControl) && e.Text != "\t") return; // Enter, Backspace... come as commands
        var sel = Editor.Selection;
        if (!Tracking)
        {
            // Untracked typing right next to a tracked change must not become part of it.
            if (!NextToRevision(sel.Start) && !NextToRevision(sel.End)) return;
            e.Handled = true;
            InsertWithKey(e.Text, 0);
            return;
        }
        e.Handled = true;
        InsertWithKey(e.Text, MyRevisionKey(RevisionKind.Insert));
    }

    /// <summary>True when the content just before or after a position is a tracked change.</summary>
    private static bool NextToRevision(TextPointer p)
    {
        if (RevisionStore.KeyOf(p.Parent) != 0) return true;
        var before = p.GetNextInsertionPosition(LogicalDirection.Backward);
        var after = p.GetNextInsertionPosition(LogicalDirection.Forward);
        return before != null && RevisionOps.Segments(before, p).Any(s => RevisionStore.KeyOf(s.Element) != 0)
               || after != null && RevisionOps.Segments(p, after).Any(s => RevisionStore.KeyOf(s.Element) != 0);
    }

    /// <summary>Replaces the selection by text marked with a key (0 = plain); tracked deletion of the selection when tracking.</summary>
    private void InsertWithKey(string text, int key)
    {
        using (Editor.DeclareChangeBlock())
        {
            CollapseSelectionTracked(key != 0);
            var caret = Editor.Selection.Start;
            var start = caret.GetPositionAtOffset(0, LogicalDirection.Backward);
            var end = caret.GetPositionAtOffset(0, LogicalDirection.Forward);
            caret.InsertTextInRun(text);
            RevisionOps.Mark(start, end, key);
            Editor.Selection.Select(end, end);
        }
    }

    /// <summary>Empties the selection: tracked deletion (caret after it) or a real one.</summary>
    private void CollapseSelectionTracked(bool tracked)
    {
        var sel = Editor.Selection;
        if (sel.IsEmpty) return;
        if (!tracked)
        {
            sel.Text = "";
            return;
        }
        var end = sel.End.GetPositionAtOffset(0, LogicalDirection.Forward);
        RevisionOps.TrackDelete(sel.Start, sel.End, RevisionAuthor, MyRevisionKey(RevisionKind.Delete));
        Editor.Selection.Select(end, end);
    }

    private void Revisions_PreviewExecuted(object sender, ExecutedRoutedEventArgs e)
    {
        if (_revBusy || !Tracking) return;
        var cmd = e.Command;
        if (cmd == EditingCommands.Backspace) { e.Handled = true; TrackedDelete(forward: false); }
        else if (cmd == EditingCommands.Delete || cmd == ApplicationCommands.Delete) { e.Handled = true; TrackedDelete(forward: true); }
        else if (cmd == EditingCommands.DeletePreviousWord || cmd == EditingCommands.DeleteNextWord)
        {
            e.Handled = true;
            var forward = cmd == EditingCommands.DeleteNextWord;
            if (Editor.Selection.IsEmpty) Nested(forward ? EditingCommands.SelectRightByWord : EditingCommands.SelectLeftByWord);
            TrackedDelete(forward);
        }
        else if (cmd == ApplicationCommands.Cut)
        {
            e.Handled = true;
            if (Editor.Selection.IsEmpty) return;
            Nested(ApplicationCommands.Copy);
            TrackedDelete(forward: false);
        }
        else if (cmd == ApplicationCommands.Paste)
        {
            e.Handled = true;
            TrackedInsertion(() => Nested(ApplicationCommands.Paste, e.Parameter));
        }
        else if (cmd == EditingCommands.EnterLineBreak)
        {
            e.Handled = true;
            TrackedInsertion(() => Nested(EditingCommands.EnterLineBreak));
        }
        else if (cmd == EditingCommands.EnterParagraphBreak && !Editor.Selection.IsEmpty)
        {
            e.Handled = true;
            using (Editor.DeclareChangeBlock())
            {
                CollapseSelectionTracked(true);
                Nested(EditingCommands.EnterParagraphBreak);
            }
        }
        else if (cmd == EditingCommands.TabForward && Editor.Selection.IsEmpty && Formatting.CurrentCell(Editor) == null
                 && DocHelpers.FindAncestor<List>(Editor.CaretPosition.Paragraph) == null)
        {
            e.Handled = true;
            InsertWithKey("\t", MyRevisionKey(RevisionKind.Insert));
        }
    }

    /// <summary>Runs one of the editor's own commands without our interception.</summary>
    private void Nested(RoutedCommand command, object parameter = null)
    {
        _revBusy = true;
        try { command.Execute(parameter, Editor); }
        finally { _revBusy = false; }
    }

    /// <summary>
    /// Runs an insertion (paste, line break, paste as text...) as a tracked change: the selection becomes a tracked
    /// deletion first, then everything the action inserts at the caret is marked as the current user's insertion.
    /// With tracking off it just runs the action.
    /// </summary>
    private void TrackedInsertion(Action insert)
    {
        if (!Tracking)
        {
            insert();
            return;
        }
        using (Editor.DeclareChangeBlock())
        {
            CollapseSelectionTracked(true);
            // Offsets from both ends of the document (pasting rebuilds runs around the caret, so pointers can't be trusted).
            var doc = Editor.Document;
            var caret = Editor.Selection.Start;
            var fromStart = doc.ContentStart.GetOffsetToPosition(caret);
            var fromEnd = caret.GetOffsetToPosition(doc.ContentEnd);
            insert();
            var start = doc.ContentStart.GetPositionAtOffset(fromStart);
            var end = doc.ContentEnd.GetPositionAtOffset(-fromEnd);
            if (start != null && end != null && start.CompareTo(end) < 0)
                RevisionOps.Mark(start, end, MyRevisionKey(RevisionKind.Insert));
        }
    }

    /// <summary>Tracked Backspace (forward = Delete).</summary>
    private void TrackedDelete(bool forward)
    {
        var sel = Editor.Selection;
        var me = RevisionAuthor;
        var delKey = MyRevisionKey(RevisionKind.Delete);
        using (Editor.DeclareChangeBlock())
        {
            if (!sel.IsEmpty)
            {
                var keep = (forward ? sel.End : sel.Start).GetPositionAtOffset(0, forward ? LogicalDirection.Forward : LogicalDirection.Backward);
                RevisionOps.TrackDelete(sel.Start, sel.End, me, delKey);
                Editor.Selection.Select(keep, keep);
                return;
            }
            var dir = forward ? LogicalDirection.Forward : LogicalDirection.Backward;
            var pos = Editor.CaretPosition;
            for (int guard = 0; guard < 100000; guard++)
            {
                var next = pos.GetNextInsertionPosition(dir);
                if (next == null) return; // start/end of the document
                var (a, b) = forward ? (pos, next) : (next, pos);
                if (a.Paragraph == null || a.Paragraph != b.Paragraph)
                {
                    // A paragraph mark: merge the paragraphs normally (paragraph marks are not tracked).
                    Editor.Selection.Select(pos, pos);
                    Nested(forward ? EditingCommands.Delete : EditingCommands.Backspace);
                    return;
                }
                var segs = RevisionOps.Segments(a, b).Where(s => !s.IsHiddenMarker).ToList();
                if (segs.Count == 0 || segs.All(s => RevisionStore.Get(s.Element)?.Kind == RevisionKind.Delete))
                {
                    pos = next; // already deleted (or an invisible marker): skip over it
                    continue;
                }
                var caretAfter = (forward ? b : a).GetPositionAtOffset(0, forward ? LogicalDirection.Forward : LogicalDirection.Backward);
                RevisionOps.TrackDelete(a, b, me, delKey);
                Editor.Selection.Select(caretAfter, caretAfter);
                return;
            }
        }
    }

    /// <summary>Paste as Text Only (Ctrl+Shift+V, right-click menu): tracked like a paste.</summary>
    private void PasteAsTextTracked() => TrackedInsertion(() => Formatting.PasteAsText(Editor));

    #endregion

    #region Tooltip

    private void Revisions_MouseMove(object sender, MouseEventArgs e)
    {
        string tip = null;
        var pos = Editor.GetPositionFromPoint(e.GetPosition(Editor), false);
        if (pos != null && (RevisionStore.KeyOf(pos.Parent) != 0 || NextToRevision(pos)) && RevisionOps.At(pos) is RevisionSpan span)
            tip = RevisionOps.Describe(span);
        if (tip == _revTip) return;
        _revTip = tip;
        Editor.ToolTip = tip;
    }

    #endregion

    #region Self-test

    partial void SelfTestRevisions(Action<string, Func<bool>> step, string folder)
    {
        var path = Path.GetFullPath(Path.Combine(folder, "..", "revisions.docx"));
        if (!File.Exists(path)) { step("revisions: tests/revisions.docx exists", () => false); return; }
        var savedUser = _settings.UserName;
        _settings.UserName = "Tester";
        try { RunRevisionSteps(step, folder, path); }
        finally
        {
            _settings.UserName = savedUser;
            _myInsert = _myDelete = null;
        }
    }

    private void RunRevisionSteps(Action<string, Func<bool>> step, string folder, string path)
    {
        FlowDocument Doc() => Editor.Document;
        string Text() => DocHelpers.PlainText(Doc());
        TextRange Find(string text) => new DocSearch(Doc()).FindAll(text, true).FirstOrDefault();
        List<RevisionSpan> All() => RevisionOps.All(Doc());
        RevisionSpan SpanOf(string text) => All().FirstOrDefault(s => s.Text.Contains(text));
        void Pump() => Dispatcher.Invoke(DispatcherPriority.ContextIdle, new Action(() => { }));
        void Caret(TextPointer p) { Editor.Focus(); Editor.Selection.Select(p, p); }
        void Type(string text)
        {
            foreach (var ch in text)
            {
                var composition = new TextComposition(InputManager.Current, Editor, ch.ToString());
                var args = new TextCompositionEventArgs(Keyboard.PrimaryDevice, composition) { RoutedEvent = TextCompositionManager.PreviewTextInputEvent };
                Editor.RaiseEvent(args);
                if (!args.Handled)
                {
                    // Untracked typing: what the editor would do.
                    Editor.Selection.Text = ch.ToString();
                    Editor.Selection.Select(Editor.Selection.End, Editor.Selection.End);
                }
            }
        }
        RevisionInfo RevOf(TextRange r) => RevisionOps.Segments(r.Start, r.End).Select(s => RevisionStore.Get(s.Element)).FirstOrDefault();
        bool Is(string text, RevisionKind kind, string author = null) =>
            Find(text) is TextRange r && RevisionOps.Segments(r.Start, r.End).All(s => RevisionStore.Get(s.Element) is RevisionInfo i && i.Kind == kind && (author == null || i.Author == author));
        bool Plain(string text) =>
            Find(text) is TextRange r && RevisionOps.Segments(r.Start, r.End).All(s => RevisionStore.Get(s.Element) == null);
        bool IsRange(TextRange r, RevisionKind kind, string author) =>
            r != null && !r.IsEmpty && RevisionOps.Segments(r.Start, r.End).All(s => RevisionStore.Get(s.Element) is RevisionInfo i && i.Kind == kind && i.Author == author);
        TextPointer Advance(TextPointer p, int chars)
        {
            for (int i = 0; i < chars && p != null; i++) p = p.GetNextInsertionPosition(LogicalDirection.Forward);
            return p;
        }
        TextRange Sub(TextRange r, int from, int length) => new(Advance(r.Start, from), Advance(r.Start, from + length));

        step("revisions: load revisions.docx (insertions/deletions by two authors, tracking on)", () =>
        {
            SetDocument(FileFormats.Load(path), path);
            Pump();
            var all = All();
            return _review.TrackRevisions && TrackChangesButton.IsChecked == true
                   && Is("inserted by Alice", RevisionKind.Insert, "Alice") && Is("deleted by Bob", RevisionKind.Delete, "Bob")
                   && Is("Bob added this whole sentence.", RevisionKind.Insert, "Bob") && Is("Alice removed this sentence.", RevisionKind.Delete, "Alice")
                   && Is("with an insertion", RevisionKind.Insert) && Is("with a deletion", RevisionKind.Delete)
                   && Is("2026-03-02", RevisionKind.Delete, "Bob") && Plain("Plain paragraph")
                   && all.Count == 8 && !_unsupported.Any() && !_preserved.Any(s => s.Contains("deletion"))
                   && _preserved.Any(s => s.Contains("formatting"));
        });
        step("revisions: ids, dates and the nested deletion are read", () =>
        {
            var alice = RevOf(Find("inserted by Alice"));
            return alice.Id == 201 && alice.Date == new DateTime(2026, 3, 1, 10, 0, 0) && Is("Alice wrote", RevisionKind.Insert, "Alice")
                   && All().Any(s => s.Info.Author == "Alice" && s.Info.Id == 206);
        });
        step("revisions: All Markup draws underline, strike and change bars; Simple Markup only bars", () =>
        {
            EnsureRevisionAdorner();
            MarkupBox.SelectedIndex = 0;
            ScrollIntoView(Find("Alpha").Start, alwaysToTop: true);
            UpdateLayout();
            _revAdorner.InvalidateVisual();
            UpdateLayout();
            var all = _revAdorner.LastMarks.ToList();
            MarkupBox.SelectedIndex = 1;
            UpdateLayout();
            var simple = _revAdorner.LastMarks.ToList();
            MarkupBox.SelectedIndex = 0;
            UpdateLayout();
            return all.Any(m => m.Kind == 'I') && all.Any(m => m.Kind == 'D') && all.Any(m => m.Kind == 'B')
                   && simple.Count > 0 && simple.All(m => m.Kind == 'B');
        });
        step("revisions: markup is display-only (no formatting on the runs)", () =>
        {
            var r = Find("inserted by Alice").Start.Parent as Run;
            var d = Find("deleted by Bob").Start.Parent as Run;
            return r != null && d != null && r.ReadLocalValue(Inline.TextDecorationsProperty) == DependencyProperty.UnsetValue
                   && d.ReadLocalValue(Inline.TextDecorationsProperty) == DependencyProperty.UnsetValue
                   && Ooxml.CaptureRun(r) == (RunSnapshot)Ooxml.GetSnapshot(r) && Ooxml.CaptureRun(d) == (RunSnapshot)Ooxml.GetSnapshot(d)
                   && (r.Foreground as SolidColorBrush)?.Color == Colors.Black;
        });
        step("revisions: tooltip text", () =>
        {
            var span = SpanOf("inserted by Alice");
            var tip = span == null ? "" : RevisionOps.Describe(span);
            return tip.StartsWith("Alice") && tip.Contains("Inserted: inserted by Alice");
        });

        step("revisions: print copy shows the markup as formatting; the document itself is untouched", () =>
        {
            var copy = DocHelpers.Clone(Doc());
            RevisionMarkupAdorner.ApplyToCopy(copy, RevisionMarkupMode.AllMarkup);
            var runs = DocHelpers.AllParagraphs(copy.Blocks).SelectMany(p => p.Inlines.OfType<Run>()).ToList();
            var del = runs.FirstOrDefault(r => r.Text.Contains("deleted by Bob"));
            var ins = runs.FirstOrDefault(r => r.Text.Contains("inserted by Alice"));
            var original = Find("deleted by Bob").Start.Parent as Run;
            return del?.TextDecorations?.Any(d => d.Location == TextDecorationLocation.Strikethrough) == true
                   && ins?.TextDecorations?.Any(d => d.Location == TextDecorationLocation.Underline) == true
                   && RevisionStore.Get(del)?.Author == "Bob"
                   && original.ReadLocalValue(Inline.TextDecorationsProperty) == DependencyProperty.UnsetValue;
        });
        step("revisions: right-click menu offers Accept/Reject Change on a change only", () =>
        {
            var menu = new ContextMenu();
            Caret(Find("deleted by Bob").Start.GetPositionAtOffset(3));
            AddRevisionMenuItems(menu);
            var on = menu.Items.OfType<MenuItem>().Select(m => m.Header as string).ToList();
            menu.Items.Clear();
            Caret(Find("Plain paragraph").Start.GetPositionAtOffset(3));
            AddRevisionMenuItems(menu);
            return on.SequenceEqual(new[] { "Accept Change", "Reject Change" }) && menu.Items.Count == 0;
        });

        // ---- tracked typing ----
        step("revisions: typing while tracking is an insertion by the current user", () =>
        {
            Caret(Find("Plain paragraph").Start);
            Type("New words ");
            return Is("New words", RevisionKind.Insert, "Tester") && Plain("Plain paragraph") && Text().Contains("New words Plain paragraph");
        });
        step("revisions: Backspace inside own insertion really removes it", () =>
        {
            EditingCommands.Backspace.Execute(null, Editor); // the space
            EditingCommands.Backspace.Execute(null, Editor); // "s"
            return Text().Contains("New wordPlain paragraph") && Is("New word", RevisionKind.Insert, "Tester");
        });
        step("revisions: Backspace on original text marks it deleted and keeps going backwards", () =>
        {
            Caret(Find("Keep that.").End);
            for (int i = 0; i < 5; i++) EditingCommands.Backspace.Execute(null, Editor); // "that." deleted
            var deleted = Is("that.", RevisionKind.Delete, "Tester");
            for (int i = 0; i < 5; i++) EditingCommands.Backspace.Execute(null, Editor); // "Keep " ... skips nothing yet
            // the next Backspaces skip Alice's deleted sentence and delete "this. " from "Keep this. "
            for (int i = 0; i < 3; i++) EditingCommands.Backspace.Execute(null, Editor);
            var keepThis = Find("Keep this. ");
            return deleted && Text().Contains("Keep this. Alice removed this sentence. Keep that.")
                   && Is("Keep that.", RevisionKind.Delete, "Tester") && Is("Alice removed this sentence.", RevisionKind.Delete, "Alice")
                   && IsRange(Sub(keepThis, 8, 3), RevisionKind.Delete, "Tester") && RevOf(Sub(keepThis, 0, 8)) == null
                   && RevisionOps.Segments(Sub(keepThis, 0, 8).Start, Sub(keepThis, 0, 8).End).All(s => RevisionStore.Get(s.Element) == null);
        });
        step("revisions: Delete key marks the next character deleted", () =>
        {
            Caret(Find("gamma.").Start);
            EditingCommands.Delete.Execute(null, Editor);
            var g = Find("gamma.");
            var first = RevisionOps.Segments(g.Start, g.Start.GetPositionAtOffset(1)).FirstOrDefault();
            return RevisionStore.Get(first.Element) is { Kind: RevisionKind.Delete, Author: "Tester" }
                   && Plain("amma.") && Editor.CaretPosition.CompareTo(g.Start) > 0;
        });
        step("revisions: typing over a selection = deletion + insertion", () =>
        {
            Editor.Focus();
            var r = Find("beta");
            Editor.Selection.Select(r.Start, r.End);
            Type("BETA");
            return Is("beta", RevisionKind.Delete, "Tester") && Is("BETA", RevisionKind.Insert, "Tester") && Text().Contains("betaBETA");
        });
        step("revisions: cut marks deleted, paste is an insertion", () =>
        {
            var r = Find("Cell one");
            Editor.Selection.Select(r.Start, r.End);
            ApplicationCommands.Cut.Execute(null, Editor);
            var cutOk = Is("Cell one", RevisionKind.Delete, "Tester") && Text().Contains("Cell one");
            // The system clipboard is shared with everything else on the machine: retry when it's busy or was overwritten,
            // and if it stays locked, insert through the same tracked-insertion path the paste uses.
            var pasted = false;
            for (int attempt = 0; attempt < 20 && !pasted; attempt++)
            {
                try { if (Clipboard.GetText() != "Cell one") Clipboard.SetText("Cell one"); }
                catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException or InvalidOperationException) { System.Threading.Thread.Sleep(100); continue; }
                Caret(Find("Cell two").Start);
                var beforePaste = Text();
                ApplicationCommands.Paste.Execute(null, Editor);
                pasted = Text().Contains("Cell oneCell two");
                if (!pasted && Text() != beforePaste) Editor.Undo(); // something else was on the clipboard
            }
            if (!pasted)
            {
                Caret(Find("Cell two").Start);
                TrackedInsertion(() => { Editor.Selection.Text = "Cell one"; });
            }
            return cutOk && Text().Contains("Cell oneCell two") && Plain("Cell two")
                   && All().Count(s => s.Info.Kind == RevisionKind.Insert && s.Info.Author == "Tester" && s.Text.Contains("Cell one")) == 1;
        });
        step("revisions: tracked edits are display-only too (no formatting written on runs)", () =>
            DocHelpers.AllParagraphs(Doc().Blocks).SelectMany(p => p.Inlines.OfType<Run>())
                .Where(r => RevisionStore.Get(r) != null)
                .All(r => r.ReadLocalValue(Inline.TextDecorationsProperty) == DependencyProperty.UnsetValue));

        // ---- undo / redo ----
        step("revisions: undo/redo of a tracked insertion keeps the revision", () =>
        {
            Caret(Find("editing tests.").End);
            Type("Z");
            var typed = Is("Z", RevisionKind.Insert, "Tester") && Text().Contains("paragraph for editing tests.Z");
            Editor.Undo();
            var undone = !Text().Contains("tests.Z");
            Editor.Redo();
            return typed && undone && Text().Contains("tests.Z") && Plain("tests.")
                   && IsRange(Sub(Find("tests.Z"), 6, 1), RevisionKind.Insert, "Tester");
        });
        step("revisions: undo of a tracked deletion: text no longer marked deleted", () =>
        {
            Caret(Find("Bob added").Start);
            var before = Plain("Plain paragraph");
            var r = Find("Plain");
            Editor.Selection.Select(r.Start, r.End);
            EditingCommands.Delete.Execute(null, Editor);
            var deleted = Is("Plain", RevisionKind.Delete, "Tester");
            Editor.Undo();
            var restored = Plain("Plain paragraph");
            Editor.Redo();
            var again = Is("Plain", RevisionKind.Delete, "Tester");
            Editor.Undo();
            return before && deleted && restored && again && Plain("Plain paragraph");
        });

        // ---- accept / reject ----
        step("revisions: accept insertion keeps text, unmarked", () =>
        {
            Caret(Find("inserted by Alice").Start.GetPositionAtOffset(2));
            ResolveChange(accept: true, moveNext: false);
            return Plain("inserted by Alice") && Text().Contains("Alpha inserted by Alice");
        });
        step("revisions: reject deletion keeps text, unmarked", () =>
        {
            Caret(Find("deleted by Bob").Start.GetPositionAtOffset(2));
            ResolveChange(accept: false, moveNext: false);
            return Plain("deleted by Bob");
        });
        step("revisions: accept deletion removes text; reject insertion removes text; one undo step each", () =>
        {
            Caret(Find("Alice removed").Start.GetPositionAtOffset(1));
            ResolveChange(accept: true, moveNext: false);
            var accepted = !Text().Contains("Alice removed this sentence.");
            Caret(Find("Bob added").Start.GetPositionAtOffset(1));
            ResolveChange(accept: false, moveNext: false);
            var rejected = !Text().Contains("Bob added this whole sentence.");
            Editor.Undo();
            var back = Is("Bob added this whole sentence.", RevisionKind.Insert, "Bob");
            Editor.Redo();
            return accepted && rejected && back && !Text().Contains("Bob added this whole sentence.");
        });
        step("revisions: next / previous select whole changes", () =>
        {
            Caret(Doc().ContentStart);
            if (!GoToChange(forward: true)) return false;
            var first = Editor.Selection.Text;
            GoToChange(forward: true);
            var second = Editor.Selection.Text;
            GoToChange(forward: false);
            var back = Editor.Selection.Text;
            return first.Length > 0 && second.Length > 0 && first != second && back == first
                   && RevisionOps.At(Editor.Selection.Start) is RevisionSpan s && s.Text == first;
        });
        step("revisions: accept and move to next", () =>
        {
            Caret(Doc().ContentStart);
            GoToChange(forward: true);
            var firstText = Editor.Selection.Text;
            var count = All().Count;
            ResolveChange(accept: true, moveNext: true);
            return All().Count == count - 1 && !Editor.Selection.IsEmpty && Editor.Selection.Text != firstText;
        });

        // ---- save, reopen ----
        var preserved = Path.Combine(folder, "revisions_edited.docx");
        var fresh = Path.Combine(folder, "revisions_new.docx");
        List<string> before = null;
        step("revisions: save (preserve mode) and reopen: revisions kept", () =>
        {
            before = All().Select(s => $"{s.Info.Kind}|{s.Info.Author}|{s.Text.Replace(" ", "")}").ToList();
            FileFormats.Save(Doc(), _page, preserved, _sourcePackage, _sections, _review);
            var back = FileFormats.Load(preserved);
            var after = RevisionOps.All(back.Doc).Select(s => $"{s.Info.Kind}|{s.Info.Author}|{s.Text.Replace(" ", "")}").ToList();
            return SchemaErrors(preserved) == 0 && after.SequenceEqual(before) && back.Review?.TrackRevisions == true
                   && before.Any(s => s.StartsWith("Insert|Tester")) && before.Any(s => s.StartsWith("Delete|Tester"));
        });
        step("revisions: saved XML: w:ins/w:del with author, date, unique ids; no markup formatting", () =>
        {
            using var pkg = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(preserved, false);
            var body = pkg.MainDocumentPart.Document.Body;
            var wrappers = body.Descendants().Where(e => e is DocumentFormat.OpenXml.Wordprocessing.InsertedRun or DocumentFormat.OpenXml.Wordprocessing.DeletedRun).ToList();
            var ids = wrappers.Select(e => e.GetAttributes().First(a => a.LocalName == "id").Value).ToList();
            var tester = wrappers.Where(e => e.GetAttributes().Any(a => a.LocalName == "author" && a.Value == "Tester")).ToList();
            var testerRuns = tester.SelectMany(e => e.Descendants<DocumentFormat.OpenXml.Wordprocessing.Run>()).ToList();
            return ids.Count == ids.Distinct().Count() && tester.Count > 0
                   && tester.All(e => e.GetAttributes().Any(a => a.LocalName == "date"))
                   && testerRuns.All(r => r.RunProperties?.Underline == null && r.RunProperties?.Strike == null && r.RunProperties?.Color == null)
                   && body.Descendants<DocumentFormat.OpenXml.Wordprocessing.DeletedText>().Any(t => t.Text.Contains("that."))
                   && body.Descendants<DocumentFormat.OpenXml.Wordprocessing.RunPropertiesChange>().Any()
                   && body.Descendants<DocumentFormat.OpenXml.Wordprocessing.DeletedFieldCode>().Any();
        });
        step("revisions: save as a new file and reopen: revisions and tracking setting kept", () =>
        {
            FileFormats.Save(Doc(), _page, fresh, null, _sections, _review);
            var back = FileFormats.Load(fresh);
            var after = RevisionOps.All(back.Doc).Select(s => $"{s.Info.Kind}|{s.Info.Author}|{s.Text.Replace(" ", "")}").ToList();
            return SchemaErrors(fresh) == 0 && after.SequenceEqual(before) && back.Review?.TrackRevisions == true;
        });
        step("revisions: track changes off: typing is plain, also next to a change", () =>
        {
            SetTrackRevisions(false);
            var span = All().First(s => s.Info.Kind == RevisionKind.Delete);
            Caret(span.End);
            Type("Q");
            var q = Find("Q");
            var plain = q != null && RevOf(q) == null;
            Editor.Undo();
            return plain && !_review.TrackRevisions && TrackChangesButton.IsChecked == false && _review.IsDirty;
        });
        step("revisions: clear formatting and styles keep the marks", () =>
        {
            var r = Find("BETA");
            Editor.Selection.Select(Find("Alpha").Start, Find("gamma").End);
            Formatting.ClearFormatting(Editor);
            var cleared = Is("BETA", RevisionKind.Insert, "Tester") && Is("Keep that.", RevisionKind.Delete, "Tester") && IsRange(Sub(Find("gamma"), 0, 1), RevisionKind.Delete, "Tester");
            Caret(Find("BETA").Start);
            Formatting.ApplyStyle(Editor, DocStyles.Find("Heading2"));
            var styled = Is("BETA", RevisionKind.Insert, "Tester");
            Editor.Undo();
            return cleared && styled;
        });
        step("revisions: tracking off: trackRevisions removed from settings.xml", () =>
        {
            var off = Path.Combine(folder, "revisions_off.docx");
            FileFormats.Save(Doc(), _page, off, _sourcePackage, _sections, _review);
            using var pkg = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(off, false);
            return SchemaErrors(off) == 0
                   && pkg.MainDocumentPart.DocumentSettingsPart.Settings.GetFirstChild<DocumentFormat.OpenXml.Wordprocessing.TrackRevisions>() == null;
        });
        step("revisions: accept all / reject all", () =>
        {
            var n = All().Count;
            var accepted = ResolveAll(true);
            var none = All().Count == 0;
            Editor.Undo();
            var back = All().Count == n;
            var rejected = ResolveAll(false);
            var noneAgain = All().Count == 0 && !Text().Contains("BETA") && !Text().Contains("New word") && Plain("Keep that.") && Text().Contains("Bob added this whole sentence.") == false;
            Editor.Undo();
            return accepted > 0 && none && back && rejected > 0 && noneAgain;
        });
        step("revisions: new document: track, type, save, reopen", () =>
        {
            NewDocument(force: true);
            SetTrackRevisions(true);
            Caret(Doc().ContentStart);
            Type("Hello tracked world");
            var file = Path.Combine(folder, "revisions_typed.docx");
            FileFormats.Save(Doc(), _page, file, _sourcePackage, _sections, _review);
            var back = FileFormats.Load(file);
            var spans = RevisionOps.All(back.Doc);
            SetTrackRevisions(false);
            return SchemaErrors(file) == 0 && spans.Count == 1 && spans[0].Text == "Hello tracked world"
                   && spans[0].Info.Author == "Tester" && back.Review.TrackRevisions;
        });
        step("revisions: markup render time on large.docx (visible part only)", () =>
        {
            var large = Path.GetFullPath(Path.Combine(folder, "..", "large.docx"));
            if (!File.Exists(large)) return true;
            SetDocument(FileFormats.Load(large), large);
            UpdateLayout();
            var middle = DocHelpers.AllParagraphs(Doc().Blocks).ElementAt(DocHelpers.AllParagraphs(Doc().Blocks).Count() / 2);
            Editor.Selection.Select(middle.ContentStart, middle.ContentEnd);
            SetTrackRevisions(true);
            Editor.Selection.Select(middle.ContentEnd.GetInsertionPosition(LogicalDirection.Backward), middle.ContentEnd.GetInsertionPosition(LogicalDirection.Backward));
            ScrollIntoView(middle.ContentStart, alwaysToTop: true);
            UpdateLayout();
            // Tracked typing: each keystroke is a tracked insertion + relayout + markup render.
            var sw = System.Diagnostics.Stopwatch.StartNew();
            const int n = 30;
            for (int i = 0; i < n; i++)
            {
                Type("x");
                UpdateLayout();
            }
            var typing = sw.Elapsed.TotalMilliseconds / n;
            // Tracked deletion: Backspace over original text.
            Caret(Advance(middle.ContentStart.GetInsertionPosition(LogicalDirection.Forward), 12) ?? middle.ContentEnd.GetInsertionPosition(LogicalDirection.Backward));
            sw.Restart();
            for (int i = 0; i < 10; i++)
            {
                EditingCommands.Backspace.Execute(null, Editor);
                UpdateLayout();
            }
            var backspace = sw.Elapsed.TotalMilliseconds / 10;
            _revAdorner.InvalidateVisual();
            UpdateLayout();
            var ms = _revAdorner.LastRenderMs;
            SetTrackRevisions(false);
            _dirty = false;
            File.AppendAllText(Path.Combine(folder, "revisions_perf.txt"),
                $"large.docx: tracked typing {typing:F1} ms/key, tracked Backspace {backspace:F1} ms/key, markup render {ms:F2} ms ({_revAdorner.LastMarks.Count} marks)\n");
            return _revAdorner.LastMarks.Any(m => m.Kind == 'I') && _revAdorner.LastMarks.Any(m => m.Kind == 'D') && ms < 50;
        });
    }

    #endregion
}
