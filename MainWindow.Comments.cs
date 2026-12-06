using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using OpenPage.Controls;
using OpenPage.Dialogs;
using OpenPage.Document;

namespace OpenPage;

/*
 * Comments, like Word's (model: Review.cs, operations: CommentOps.cs, file format: DocxReader/WriterComments.cs).
 *
 *  - Comments pane (CommentsPane, Word's markup area): right of the pages, same zoom, scrolls with the document. One
 *    card per thread (top-level comment + replies), aligned with the anchor and pushed down to avoid overlap; the
 *    active thread gets a blue border and a dashed connector. Visible when the document has comments and Review ›
 *    Show Comments is on; when it is off, a small comment icon marks each reference in the text instead.
 *  - Highlight: commented ranges are tinted by CommentHighlightAdorner (display only), the active one stronger. The
 *    caret inside a commented range activates its card; clicking a card selects the range.
 *  - Editing a comment: its RichTextBox edits CommentInfo.Content directly and becomes the ActiveEditor while focused,
 *    so Home formatting, the Font dialog and shortcuts apply to it (ribbon Cut/Copy/Paste/Undo are retargeted as for
 *    headers/footers). Every change marks the comment dirty, so only then is comments.xml rewritten.
 *  - Undo: New Comment, Reply and Delete only add/remove body markers inside one change block, so Ctrl+Z in the body
 *    undoes them (and redoes them); deleting the commented text deletes its markers, and undoing that deletion restores
 *    the same markers, so the comment comes back. Resolve/Reopen and the comment's own text are not body edits (the
 *    comment box has its own undo stack).
 */
public partial class MainWindow
{
    private readonly Dictionary<CommentInfo, CommentCard> _cards = new();
    private CommentHighlightAdorner _commentAdorner;
    private RichTextBox _commentBox;           // focused comment editor (ActiveEditor), null otherwise
    private CommentInfo _activeComment;        // top-level comment of the active thread
    private bool _showComments = true;
    private FlowDocument _commentsDoc;         // body the cards belong to
    private List<CommentAnchor> _anchors = new();
    private List<CommentInfo> _threads = new(); // alive top-level comments in document order
    private DispatcherTimer _commentTimer;

    private void InitComments()
    {
        CommentsPane.LayoutTransform = ZoomTransform; // same zoom as the pages
        _commentTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(150) };
        _commentTimer.Tick += (_, _) => { _commentTimer.Stop(); RefreshComments(); };
        Editor.TextChanged += (_, e) =>
        {
            if (_applyingPads) return;
            _commentAdorner?.SetRanges(null); // positions are stale until the refresh
            if (e.UndoAction is UndoAction.Undo or UndoAction.Redo && _review.Comments.Count > 0)
                Dispatcher.BeginInvoke(DispatcherPriority.Send, RepairCommentAnchors); // after Undo() returns
            ScheduleCommentRefresh();
        };
        Editor.SelectionChanged += (_, _) => UpdateActiveCommentFromCaret();
        Editor.GotKeyboardFocus += (_, _) => LeaveCommentBox();
        PagesChanged += RefreshComments;
        PreviewKeyDown += Comments_PreviewKeyDown;
    }

    /// <summary>WPF undo/redo brings marker containers back without their marker (CommentOps notes): put the markers back.</summary>
    private void RepairCommentAnchors()
    {
        if (!CommentOps.NeedsRepair(Editor.Document)) return;
        WithPageLayoutChange(() => CommentOps.RepairAnchors(Editor.Document)); // not an edit: no undo unit, no dirty flag
        ScheduleCommentRefresh();
    }

    private void ScheduleCommentRefresh()
    {
        _commentTimer.Stop();
        _commentTimer.Start();
    }

    private string CommentAuthor => string.IsNullOrWhiteSpace(_settings.UserName) ? Environment.UserName : _settings.UserName.Trim();

    private string CommentInitials
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(_settings.UserInitials)) return _settings.UserInitials.Trim();
            var parts = CommentAuthor.Split(new[] { ' ', '.', '_' }, StringSplitOptions.RemoveEmptyEntries);
            return parts.Length switch
            {
                0 => null,
                1 => parts[0][..1].ToUpperInvariant(),
                _ => (parts[0][..1] + parts[^1][..1]).ToUpperInvariant(),
            };
        }
    }

    #region Pane

    /// <summary>Rebuilds the threads from the body markers and lays out the cards and highlights.</summary>
    private void RefreshComments()
    {
        _commentTimer?.Stop();
        var doc = Editor.Document;
        if (_review.Comments.Count > 0) RepairCommentAnchors();
        if (!ReferenceEquals(doc, _commentsDoc))
        {
            foreach (var card in _cards.Values) card.Release();
            _cards.Clear();
            _activeComment = null;
            LeaveCommentBox();
            _commentsDoc = doc;
        }
        _anchors = _review.Comments.Count == 0 ? new List<CommentAnchor>() : CommentOps.FindAnchors(doc);
        var alive = CommentOps.Alive(_review, _anchors);
        var order = new Dictionary<CommentInfo, int>();
        for (int i = 0; i < _anchors.Count; i++) order.TryAdd(_anchors[i].Comment, i);
        _threads = alive.Where(c => c.Parent == null).OrderBy(c => order.GetValueOrDefault(c, int.MaxValue)).ToList();
        if (_activeComment != null && !alive.Contains(_activeComment)) _activeComment = null;

        var visible = _showComments && _threads.Count > 0;
        CommentsPane.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        foreach (var a in _anchors.Where(a => a.Marker == CommentMarker.Reference))
            CommentOps.SetReferenceMarker(a, !visible && alive.Contains(a.Comment) && a.Comment.Parent == null);

        // Cards: reuse per comment; drop the ones whose thread is gone (deleted text, deleted comment, other document).
        foreach (var gone in _cards.Keys.Where(c => !visible || !_threads.Contains(c)).ToList())
        {
            var card = _cards[gone];
            if (_commentBox != null && card.Boxes.Any(b => b.Box == _commentBox)) LeaveCommentBox();
            card.Release();
            _cards.Remove(gone);
        }
        if (!visible)
        {
            CommentsPane.Arrange(Array.Empty<(CommentCard, double)>(), null, 0);
            _commentAdorner?.SetRanges(null);
            return;
        }
        foreach (var t in _threads)
        {
            if (!_cards.TryGetValue(t, out var card)) _cards[t] = card = CreateCard(t);
            var replies = alive.Where(c => c != t && CommentOps.Root(c) == t)
                .OrderBy(c => c.Date ?? DateTime.MaxValue).ThenBy(c => _review.Comments.IndexOf(c)).ToList();
            card.SetReplies(replies);
            card.UpdateState();
        }
        LayoutComments();
    }

    /// <summary>Positions the cards next to their anchors and redraws the highlights (no rebuild).</summary>
    private void LayoutComments()
    {
        if (CommentsPane.Visibility != Visibility.Visible) return;
        var items = new List<(CommentCard, double)>();
        var ranges = new List<(TextPointer, TextPointer, bool)>();
        foreach (var t in _threads)
        {
            if (!_cards.TryGetValue(t, out var card)) continue;
            card.SetActive(t == _activeComment);
            var range = RangeOf(t);
            double top = items.Count > 0 ? items[^1].Item2 : 0;
            if (range is var (start, end) && start.IsInSameDocument(Editor.Document.ContentStart))
            {
                ranges.Add((start, end, t == _activeComment));
                var rect = start.GetCharacterRect(LogicalDirection.Forward);
                if (!rect.IsEmpty && !double.IsInfinity(rect.Top))
                {
                    try { top = Editor.TranslatePoint(rect.TopLeft, CommentsPane).Y - 6; }
                    catch (InvalidOperationException) { }
                }
            }
            items.Add((card, top));
        }
        CommentsPane.Arrange(items, _activeComment != null && _cards.TryGetValue(_activeComment, out var active) ? active : null, 0);
        EnsureCommentAdorner();
        _commentAdorner?.SetRanges(ranges);
    }

    private void EnsureCommentAdorner()
    {
        if (_commentAdorner != null) return;
        var layer = System.Windows.Documents.AdornerLayer.GetAdornerLayer(Editor);
        if (layer == null) return;
        _commentAdorner = new CommentHighlightAdorner(Editor);
        layer.Add(_commentAdorner);
    }

    private CommentCard CreateCard(CommentInfo c)
    {
        var card = new CommentCard(c);
        card.Activated += k => SelectComment(k.Comment, focusBody: true);
        card.ReplyRequested += k => { if (!RefuseWhileLocked()) ReplyToComment(k.Comment); }; // locked: a protected .docx (MainWindow.Password.cs)
        card.ResolveToggled += k => { if (!RefuseWhileLocked()) ToggleResolved(k.Comment); };
        card.DeleteRequested += (_, target) => { if (!RefuseWhileLocked()) DeleteComment(target); };
        card.EditorFocused += (box, comment) => EnterCommentBox(box, comment);
        card.ContentChanged += comment =>
        {
            comment.IsDirty = true;
            MarkDirty();
            _changedSinceAutosave = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Background, LayoutComments); // the card may have grown
        };
        card.EditorSelectionChanged += _ => UpdateToolbar();
        foreach (var (_, box) in card.Boxes) box.SpellCheck.IsEnabled = SpellCheckBox.IsChecked == true;
        return card;
    }

    private void EnterCommentBox(RichTextBox box, CommentInfo comment)
    {
        if (IsEditingHeaderFooter) return;
        box.IsReadOnly = IsEditLocked; // a protected .docx (MainWindow.Password.cs)
        _commentBox = box;
        RetargetCommandButtons(box);
        var root = CommentOps.Root(comment);
        if (_activeComment != root)
        {
            _activeComment = root;
            LayoutComments();
        }
        UpdateToolbar();
    }

    private void LeaveCommentBox()
    {
        if (_commentBox == null) return;
        _commentBox = null;
        if (!IsEditingHeaderFooter) RetargetCommandButtons(Editor);
        UpdateToolbar();
    }

    /// <summary>The innermost commented range around the caret activates its card.</summary>
    private void UpdateActiveCommentFromCaret()
    {
        if (_threads.Count == 0 || _loading) return;
        var caret = Editor.Selection.Start;
        CommentInfo best = null;
        int bestLength = int.MaxValue;
        foreach (var t in _threads)
        {
            if (RangeOf(t) is not var (s, e)) continue;
            if (!s.IsInSameDocument(caret) || caret.CompareTo(s) < 0 || caret.CompareTo(e) > 0) continue;
            var length = s.GetOffsetToPosition(e);
            if (length < bestLength) { best = t; bestLength = length; }
        }
        if (best == null || best == _activeComment) return;
        _activeComment = best;
        foreach (var card in _cards.Values) card.UpdateState();
        LayoutComments();
    }

    /// <summary>A thread's commented range in the body (markers of the cached list that are still in the document).</summary>
    private (TextPointer Start, TextPointer End)? RangeOf(CommentInfo c) => CommentOps.RangeOf(_anchors, c, Editor.Document);

    private CommentCard CardOf(CommentInfo c) => c != null && _cards.TryGetValue(CommentOps.Root(c), out var card) ? card : null;

    #endregion

    #region Commands

    private void NewComment_Click(object sender, RoutedEventArgs e) => NewComment();
    private void PreviousComment_Click(object sender, RoutedEventArgs e) => GoToComment(-1);
    private void NextComment_Click(object sender, RoutedEventArgs e) => GoToComment(1);

    private void ShowComments_Click(object sender, RoutedEventArgs e)
    {
        _showComments = ShowCommentsButton.IsChecked == true;
        if (!_showComments) { LeaveCommentBox(); Editor.Focus(); }
        RefreshComments();
    }

    private void DeleteCommentMenu_Click(object sender, RoutedEventArgs e) => ShowMenu((FrameworkElement)sender,
        ("Delete", () => DeleteComment(CurrentComment())),
        ("Delete All Comments in Document", DeleteAllComments));

    private void UserName_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new InputDialog("User Name", "Your name, shown on the comments you add:", CommentAuthor) { Owner = this };
        if (dlg.ShowDialog() != true || dlg.Value.Length == 0) return;
        _settings.UserName = dlg.Value;
        _settings.UserInitials = null; // derived from the name again
        _settings.Save();
        Flash($"Comments will be added as {CommentAuthor}");
    }

    private void Comments_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Handled) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.M && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Alt))
        {
            e.Handled = true;
            NewComment();
        }
        else if (key == Key.Escape && _commentBox != null && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true; // back to the text, like Word
            Editor.Focus();
        }
    }

    /// <summary>Review › New Comment (Ctrl+Alt+M): comments the selection or the word at the caret and focuses the new card.</summary>
    public CommentInfo NewComment()
    {
        if (IsEditingHeaderFooter) { Flash("Comments can't be added to a header or footer."); return null; }
        if (Editor.IsReadOnly) return null;
        if (!_showComments) { _showComments = true; ShowCommentsButton.IsChecked = true; }
        var comment = CommentOps.InsertComment(Editor, _review, CommentAuthor, CommentInitials);
        _activeComment = comment;
        MarkDirty();
        RefreshComments();
        FocusCommentBox(comment);
        return comment;
    }

    private void ReplyToComment(CommentInfo parent)
    {
        var reply = CommentOps.InsertReply(Editor, _review, parent, CommentAuthor, CommentInitials);
        if (reply == null) return;
        _activeComment = CommentOps.Root(parent);
        if (_activeComment.Done) { _activeComment.Done = false; _activeComment.IsDirty = true; } // replying reopens, like Word
        MarkDirty();
        RefreshComments();
        FocusCommentBox(reply);
    }

    private void FocusCommentBox(CommentInfo c)
    {
        UpdateLayout();
        LayoutComments();
        var box = CardOf(c)?.BoxOf(c);
        if (box == null) return;
        box.Focus();
        Keyboard.Focus(box);
        box.CaretPosition = box.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
        ScrollCardIntoView(CardOf(c));
    }

    private void ScrollCardIntoView(FrameworkElement card)
    {
        if (card == null || !IsLoaded) return;
        UpdateLayout();
        try
        {
            var top = card.TranslatePoint(new Point(), DocScroller).Y;
            var bottom = card.TranslatePoint(new Point(0, card.ActualHeight), DocScroller).Y;
            if (top < 0) DocScroller.ScrollToVerticalOffset(DocScroller.VerticalOffset + top - 20);
            else if (bottom > DocScroller.ViewportHeight) DocScroller.ScrollToVerticalOffset(DocScroller.VerticalOffset + Math.Min(top - 20, bottom - DocScroller.ViewportHeight + 20));
        }
        catch (InvalidOperationException) { }
    }

    private void ToggleResolved(CommentInfo c)
    {
        c = CommentOps.Root(c);
        c.Done = !c.Done;
        c.IsDirty = true;
        MarkDirty();
        _changedSinceAutosave = true;
        if (c.Done && _commentBox != null && CardOf(c)?.Boxes.Any(b => b.Box == _commentBox) == true) Editor.Focus();
        if (c.Done && _activeComment == c) _activeComment = null;
        RefreshComments();
    }

    /// <summary>The comment the user is on: the focused comment box's, else the active card's, else the caret's.</summary>
    private CommentInfo CurrentComment()
    {
        if (_commentBox != null)
            foreach (var card in _cards.Values)
                foreach (var (c, box) in card.Boxes)
                    if (box == _commentBox) return c;
        return _activeComment;
    }

    /// <summary>Deletes a comment (a thread with its replies, or one reply): its markers go, as one undo unit of the body.</summary>
    private void DeleteComment(CommentInfo c)
    {
        if (c == null) { Flash("Put the cursor in a commented part of the text first."); return; }
        if (_commentBox != null && CardOf(c)?.Boxes.Any(b => b.Box == _commentBox && (b.Comment == c || c.Parent == null)) == true) Editor.Focus();
        if (!CommentOps.DeleteComment(Editor, c)) return;
        if (_activeComment == c) _activeComment = null;
        RefreshComments();
    }

    private void DeleteAllComments()
    {
        if (_commentBox != null) Editor.Focus();
        if (!CommentOps.DeleteAll(Editor)) { Flash("The document has no comments."); return; }
        _activeComment = null;
        RefreshComments();
    }

    /// <summary>Review › Previous / Next: selects the commented range of the previous/next thread.</summary>
    private void GoToComment(int direction)
    {
        if (_threads.Count == 0) { Flash("The document has no comments."); return; }
        var index = _activeComment != null ? _threads.IndexOf(_activeComment) : -1;
        if (index < 0)
        {
            // From the caret: the first thread after it (or before it, going back).
            var caret = Editor.Selection.Start;
            var starts = _threads.Select(t => RangeOf(t)?.Start).ToList();
            index = direction > 0
                ? starts.FindIndex(s => s != null && s.CompareTo(caret) > 0)
                : starts.FindLastIndex(s => s != null && s.CompareTo(caret) < 0);
            if (index < 0) index = direction > 0 ? 0 : _threads.Count - 1;
        }
        else index = (index + direction + _threads.Count) % _threads.Count;
        SelectComment(_threads[index], focusBody: true);
    }

    /// <summary>Selects a thread's commented range in the body and activates its card.</summary>
    private void SelectComment(CommentInfo c, bool focusBody)
    {
        c = CommentOps.Root(c);
        _activeComment = c;
        if (RangeOf(c) is var (s, e))
        {
            if (focusBody) Editor.Focus();
            Editor.Selection.Select(s, e);
            ScrollIntoView(s);
        }
        foreach (var card in _cards.Values) card.UpdateState();
        LayoutComments();
        if (_cards.TryGetValue(c, out var active)) ScrollCardIntoView(active);
    }

    /// <summary>Right-click menu entries (MainWindow.Editing.cs).</summary>
    private void AddCommentMenuItems(ContextMenu menu)
    {
        MenuItem Item(string header, Action action, string gesture = "")
        {
            var mi = new MenuItem { Header = header, InputGestureText = gesture };
            mi.Click += (_, _) => { action(); UpdateToolbar(); };
            return mi;
        }
        menu.Items.Add(Item("New Comment", () => NewComment(), "Ctrl+Alt+M"));
        UpdateActiveCommentFromCaret();
        var caretComment = ThreadAt(Editor.Selection.Start);
        if (caretComment != null) menu.Items.Add(Item("Delete Comment", () => DeleteComment(caretComment)));
        menu.Items.Add(new Separator());
    }

    private CommentInfo ThreadAt(TextPointer pos)
    {
        foreach (var t in _threads.AsEnumerable().Reverse())
            if (RangeOf(t) is var (s, e) && s.IsInSameDocument(pos) && pos.CompareTo(s) >= 0 && pos.CompareTo(e) <= 0)
                return t;
        return null;
    }

    #endregion

    #region Self-test

    partial void SelfTestComments(Action<string, Func<bool>> step, string folder)
    {
        var source = Path.GetFullPath(Path.Combine(folder, "..", "comments.docx"));
        if (!File.Exists(source)) { step("comments: tests/comments.docx exists", () => false); return; }
        TextRange Find(string text) => new DocSearch(Editor.Document).FindAll(text, true).FirstOrDefault();
        CommentInfo ByText(string text) => _review.Comments.FirstOrDefault(c => CommentOps.PlainText(c.Content).Contains(text));
        bool AliveNow(CommentInfo c) => CommentOps.Alive(_review, CommentOps.FindAnchors(Editor.Document)).Contains(c);
        void Settle() { UpdateLayout(); RepaginateNow(); UpdateLayout(); RefreshComments(); }
        static bool IsBold(Run r) => r.FontWeight.ToOpenTypeWeight() >= 600;

        step("comments: load model (authors, reply, resolved, formatting, spanning range)", () =>
        {
            SetDocument(FileFormats.Load(source), source);
            Settle();
            var c = _review.Comments;
            var q = ByText("Is this claim");
            var reply = ByText("I checked");
            var done = ByText("Fixed the wording");
            var fmt = ByText("style guide");
            var span = ByText("spans two");
            var spanAnchors = CommentOps.FindAnchors(Editor.Document).Where(a => a.Comment == span).ToList();
            return c.Count == 5 && q?.Author == "Alice Smith" && q.Initials == "AS" && q.Date == new DateTime(2026, 9, 28, 9, 0, 0)
                   && reply?.Parent == q && done?.Done == true && !q.Done && fmt != null
                   && DocHelpers.AllRuns(fmt.Content).Any(r => r.Text == "bold" && IsBold(r))
                   && DocHelpers.AllRuns(fmt.Content).Any(r => r.Text == "italic" && r.FontStyle == FontStyles.Italic)
                   && DocHelpers.AllParagraphs(fmt.Content.Blocks).SelectMany(p => p.Inlines).OfType<Hyperlink>().Any(h => h.NavigateUri?.AbsoluteUri == "https://example.com/style-guide")
                   && DocHelpers.AllParagraphs(span.Content.Blocks).Count() == 2
                   && spanAnchors.Count == 3 && spanAnchors[0].Marker == CommentMarker.Start
                   && ((InlineUIContainer)spanAnchors[0].Parent).Parent != ((InlineUIContainer)spanAnchors[1].Parent).Parent // range spans paragraphs
                   && !_preserved.Contains("comments") && c.All(x => x.OriginalXml != null && !x.IsDirty);
        });
        step("comments: pane shows one card per thread, aligned with the anchors", () =>
        {
            var tops = _threads.Select(t => Canvas.GetTop(_cards[t])).ToList();
            var firstAnchor = RangeOf(_threads[0]).Value.Start.GetCharacterRect(LogicalDirection.Forward);
            var anchorY = Editor.TranslatePoint(firstAnchor.TopLeft, CommentsPane).Y;
            return CommentsPane.Visibility == Visibility.Visible && _threads.Count == 4 && _cards.Count == 4
                   && tops.Zip(tops.Skip(1)).All(p => p.Second > p.First)
                   && Math.Abs(tops[0] - anchorY) < 12
                   && _cards[_threads[0]].Boxes.Count() == 2; // the reply is in its parent's card
        });
        step("comments: caret in a commented range activates its card", () =>
        {
            Editor.Focus();
            Editor.CaretPosition = Find("resolved remark").Start.GetPositionAtOffset(3);
            UpdateActiveCommentFromCaret();
            return _activeComment == ByText("Fixed the wording") && _cards[_activeComment].IsActive;
        });

        CommentInfo added = null, reply2 = null;
        step("comments: New Comment around the selection, focused card, typed text", () =>
        {
            var r = Find("closing paragraph");
            Editor.Focus();
            Editor.Selection.Select(r.Start, r.End);
            added = NewComment();
            var box = CardOf(added)?.BoxOf(added);
            if (box == null) return false;
            EnterCommentBox(box, added); // what GotKeyboardFocus does
            box.CaretPosition.InsertTextInRun("Please expand this ending.");
            var anchors = CommentOps.FindAnchors(Editor.Document).Where(a => a.Comment == added).ToList();
            var range = CommentOps.RangeOf(CommentOps.FindAnchors(Editor.Document), added).Value;
            return _review.Comments.Count == 6 && added.Author == CommentAuthor && added.IsDirty && _dirty
                   && anchors.Select(a => a.Marker).SequenceEqual(new[] { CommentMarker.Start, CommentMarker.End, CommentMarker.Reference })
                   && new TextRange(range.Start, range.End).Text == "closing paragraph"
                   && ActiveEditor == box && CommentOps.PlainText(added.Content) == "Please expand this ending.";
        });
        step("comments: Home > Bold acts on the focused comment box", () =>
        {
            var box = CardOf(added).BoxOf(added);
            var words = new DocSearch(added.Content).FindAll("expand", true).First();
            box.Selection.Select(words.Start, words.End);
            Bold_Click(null, null);
            return DocHelpers.AllRuns(added.Content).Any(r => r.Text == "expand" && IsBold(r)) && BoldButton.IsChecked == true
                   && !DocHelpers.AllRuns(Editor.Document).Any(r => r.Text.Contains("expand"));
        });
        step("comments: New Comment at the caret comments the word; undo removes it", () =>
        {
            Editor.Focus();
            LeaveCommentBox();
            Editor.CaretPosition = Find("without").Start.GetPositionAtOffset(2);
            var c = NewComment();
            var range = CommentOps.RangeOf(CommentOps.FindAnchors(Editor.Document), c).Value;
            var ok = new TextRange(range.Start, range.End).Text == "without";
            Editor.Focus();
            Editor.Undo();
            Settle();
            return ok && !AliveNow(c) && !_threads.Contains(c);
        });
        step("comments: reply goes into the thread", () =>
        {
            ReplyToComment(added);
            reply2 = _review.Comments.Last();
            var box = CardOf(reply2)?.BoxOf(reply2);
            box?.CaretPosition.InsertTextInRun("Agreed, will do.");
            return reply2.Parent == added && box != null && AliveNow(reply2)
                   && CommentOps.FindAnchors(Editor.Document).Count(a => a.Comment == reply2) == 3
                   && _cards[added].Boxes.Count() == 2;
        });
        var question = ByText("Is this claim");
        step("comments: resolve and reopen", () =>
        {
            ToggleResolved(question);
            var resolved = question.Done && question.IsDirty && _cards[question].Opacity < 1;
            ToggleResolved(ByText("Fixed the wording"));
            return resolved && !ByText("Fixed the wording").Done;
        });
        step("comments: edit existing comment text with bold", () =>
        {
            var fmt = ByText("style guide");
            var box = CardOf(fmt).BoxOf(fmt);
            EnterCommentBox(box, fmt);
            var r = new DocSearch(fmt.Content).FindAll("Please", true).First();
            box.Selection.Select(r.Start, r.End);
            Bold_Click(null, null);
            return fmt.IsDirty && DocHelpers.AllRuns(fmt.Content).Any(x => x.Text == "Please" && IsBold(x));
        });
        var wording = ByText("Fixed the wording");
        step("comments: delete a comment; undo brings it back, redo deletes it again", () =>
        {
            Editor.Focus();
            LeaveCommentBox();
            DeleteComment(wording);
            var gone = !AliveNow(wording) && !_threads.Contains(wording);
            Editor.Undo();
            Settle();
            var back = AliveNow(wording) && _threads.Contains(wording);
            Editor.Redo();
            Settle();
            return gone && back && !AliveNow(wording);
        });
        step("comments: deleting the commented text hides the comment, undo restores it", DeleteTextStep);
        bool DeleteTextStep()
        {
            var span = ByText("spans two");
            var start = Find("the fourth paragraph").End; // before the Start marker
            var end = Find("The rest is not").Start;
            Editor.Selection.Select(start, end);
            EditingCommands.Delete.Execute(null, Editor);
            Settle();
            var hidden = !AliveNow(span) && !_threads.Contains(span);
            Editor.Undo();
            Settle();
            var anchors = CommentOps.FindAnchors(Editor.Document).Where(a => a.Comment == span).ToList();
            return hidden && AliveNow(span) && _threads.Contains(span) && anchors.Count == 3 && DocHelpers.PlainText(Editor.Document).Contains("right here");
        }

        var edited = Path.Combine(folder, "comments_edited.docx");
        step("comments: save (preserve) and reopen", () =>
        {
            FileFormats.Save(Editor.Document, _page, edited, _sourcePackage, _sections, _review);
            var back = FileFormats.Load(edited);
            var c = back.Review.Comments;
            CommentInfo T(string text) => c.FirstOrDefault(x => CommentOps.PlainText(x.Content).Contains(text));
            using var pkg = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(edited, false);
            var main = pkg.MainDocumentPart;
            var body = main.Document.Body.OuterXml;
            var comments = new StreamReader(main.WordprocessingCommentsPart.GetStream()).ReadToEnd();
            var ext = new StreamReader(main.WordprocessingCommentsExPart.GetStream()).ReadToEnd();
            return c.Count == 6 && T("Fixed the wording") == null
                   && T("Is this claim")?.Done == true && T("I checked")?.Parent == T("Is this claim")
                   && T("Agreed, will do.")?.Parent == T("Please expand") && T("Please expand")?.Author == CommentAuthor
                   && DocHelpers.AllRuns(T("Please expand").Content).Any(r => r.Text == "expand" && IsBold(r))
                   && DocHelpers.AllRuns(T("style guide").Content).Any(r => r.Text == "Please" && IsBold(r))
                   && DocHelpers.AllParagraphs(T("style guide").Content.Blocks).SelectMany(p => p.Inlines).OfType<Hyperlink>().Any()
                   && Count(body, "<w:commentReference ") == 6 && Count(body, "<w:commentRangeStart ") == 6 && Count(body, "<w:commentRangeEnd ") == 6
                   && comments.Contains("w14:paraId=\"1A2B3C05\"") && comments.Contains("annotationRef") && comments.Contains("w:val=\"CommentText\"")
                   && ext.Contains("paraIdParent") && Count(ext, "commentEx ") == 6
                   && !body.Contains("w:id=\"2\"") // the deleted comment's markers are gone
                   && main.WordprocessingCommentsPart.HyperlinkRelationships.Count() == 1;
        });
        step("comments: second save of the reopened file keeps the comment parts byte-identical", () =>
        {
            var again = Path.Combine(folder, "comments_edited2.docx");
            var back = FileFormats.Load(edited);
            FileFormats.Save(back.Doc, back.Page, again, back.SourcePackage, back.Sections, back.Review);
            return PartBytes(edited, "/word/comments.xml").SequenceEqual(PartBytes(again, "/word/comments.xml"))
                   && PartBytes(edited, "/word/commentsExtended.xml").SequenceEqual(PartBytes(again, "/word/commentsExtended.xml"));
        });
        step("comments: deleting all comments removes the comment parts", () =>
        {
            DeleteAllComments();
            var output = Path.Combine(folder, "comments_none.docx");
            FileFormats.Save(Editor.Document, _page, output, _sourcePackage, _sections, _review);
            using var pkg = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(output, false);
            var main = pkg.MainDocumentPart;
            return main.WordprocessingCommentsPart == null && main.WordprocessingCommentsExPart == null
                   && !main.Document.Body.OuterXml.Contains("<w:comment") && CommentsPane.Visibility == Visibility.Collapsed;
        });

        var fresh = Path.Combine(folder, "comments_new.docx");
        step("comments: new document + comment, reply, resolve, save, reopen", NewDocStep);
        bool NewDocStep()
        {
            NewDocument(force: true);
            Editor.Focus();
            Editor.CaretPosition.InsertTextInRun("Hello comment world.");
            var r = Find("comment");
            Editor.Selection.Select(r.Start, r.End);
            var c = NewComment();
            CardOf(c).BoxOf(c).CaretPosition.InsertTextInRun("A fresh note.");
            ReplyToComment(c);
            var rp = _review.Comments.Last();
            CardOf(rp).BoxOf(rp).CaretPosition.InsertTextInRun("A reply.");
            ToggleResolved(c);
            FileFormats.Save(Editor.Document, _page, fresh, _sourcePackage, _sections, _review);
            var back = FileFormats.Load(fresh);
            var top = back.Review.Comments.FirstOrDefault(x => x.Parent == null);
            var rep = back.Review.Comments.FirstOrDefault(x => x.Parent != null);
            var anchors = CommentOps.FindAnchors(back.Doc).Where(a => a.Comment == top).ToList();
            var range = CommentOps.RangeOf(anchors, top);
            return back.Review.Comments.Count == 2 && CommentOps.PlainText(top?.Content) == "A fresh note." && top.Done
                   && rep?.Parent == top && CommentOps.PlainText(rep.Content) == "A reply." && top.Author == CommentAuthor
                   && range is var (s, e) && new TextRange(s, e).Text.Trim() == "comment"; // the reply's start marker is inside the range
        }
        step("comments: new comment in a document that had comments (complex.docx)", () =>
        {
            var complex = Path.GetFullPath(Path.Combine(folder, "..", "complex.docx"));
            if (!File.Exists(complex)) return true;
            SetDocument(FileFormats.Load(complex), complex);
            Settle();
            var r = Find("plain text");
            Editor.Selection.Select(r.Start, r.End);
            var c = NewComment();
            CardOf(c).BoxOf(c).CaretPosition.InsertTextInRun("Added to complex.docx");
            var output = Path.Combine(folder, "complex_comment.docx");
            FileFormats.Save(Editor.Document, _page, output, _sourcePackage, _sections, _review);
            var back = FileFormats.Load(output);
            return back.Review.Comments.Count == 3 && back.Review.Comments.Any(x => CommentOps.PlainText(x.Content) == "Added to complex.docx")
                   && back.Review.Comments.Count(x => x.Author.StartsWith("Reviewer")) == 2;
        });
        step("comments: untouched comments of complex.docx stay byte-identical after a body edit", () =>
        {
            var complex = Path.GetFullPath(Path.Combine(folder, "..", "complex.docx"));
            if (!File.Exists(complex)) return true;
            SetDocument(FileFormats.Load(complex), complex);
            Settle();
            Editor.CaretPosition = Editor.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
            Editor.CaretPosition.InsertTextInRun(" Body edit.");
            var output = Path.Combine(folder, "complex_bodyedit.docx");
            FileFormats.Save(Editor.Document, _page, output, _sourcePackage, _sections, _review);
            using var pkg = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(output, false);
            var body = pkg.MainDocumentPart.Document.Body.OuterXml;
            return PartBytes(complex, "/word/comments.xml").SequenceEqual(PartBytes(output, "/word/comments.xml"))
                   && Count(body, "<w:commentReference ") == 2 && Count(body, "<w:commentRangeStart ") == 2;
        });
        _dirty = false;
    }

    private static int Count(string text, string needle)
    {
        int n = 0;
        for (int i = text.IndexOf(needle, StringComparison.Ordinal); i >= 0; i = text.IndexOf(needle, i + needle.Length, StringComparison.Ordinal)) n++;
        return n;
    }

    private static byte[] PartBytes(string docx, string partName)
    {
        using var zip = System.IO.Compression.ZipFile.OpenRead(docx);
        var entry = zip.GetEntry(partName.TrimStart('/'));
        if (entry == null) return Array.Empty<byte>();
        using var s = entry.Open();
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    #endregion
}
