using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace OpenPage.Document;

/*
 * Editing operations on comments (model: Review.cs), shared by the reader, the writer and the UI.
 *
 *  - A comment lives in DocumentReview.Comments; in the body it is anchored by up to three CommentAnchor markers
 *    (Start / End of the commented range, Reference = Word's balloon anchor). A comment is ALIVE while at least one of
 *    its markers is in the body (or in a footnote/endnote) and its parent (for a reply) is alive. Only alive comments are
 *    shown and saved, so deleting the commented text hides the comment and undoing the deletion brings it back.
 *  - New Comment / Reply / Delete Comment only insert or remove markers, inside one RichTextBox change block, so they
 *    are ordinary undo units of the body editor: Ctrl+Z after New Comment removes the comment, Ctrl+Z after Delete
 *    brings it back. The CommentInfo itself stays in the list (dead) until the document is saved or closed.
 *  - WPF undo does NOT keep embedded UIElements: undoing a deletion re-creates each deleted InlineUIContainer with its
 *    local property values, but its Child comes back as an empty Grid (TextTreeDeleteContentUndoUnit saves the child
 *    with XamlWriter and reloads it through WPF's restrictive XAML reader, which refuses application types). So every
 *    marker container carries an AnchorKey (a local value, which undo does restore) registered with the marker's
 *    comment, kind and original XML; RepairAnchors (run by the UI right after an undo/redo, with undo recording off)
 *    puts a new CommentAnchor back into each such container. Redo works the same way.
 *  - Copy/paste goes through XAML (only Image embedded objects survive), so pasted text never carries markers; if
 *    duplicates appear anyway, the writer uses the first marker of each kind.
 */
public static class CommentOps
{
    #region Markers

    /// <summary>A comment marker for the body (zero-size; see SetReferenceMarker for the visible reference icon).</summary>
    public static InlineUIContainer CreateAnchor(CommentInfo comment, CommentMarker marker, string xml = null) =>
        Keyed(new InlineUIContainer(NewAnchor(comment, marker, xml)) { BaselineAlignment = BaselineAlignment.Baseline }, comment, marker, xml);

    /// <summary>On a marker's InlineUIContainer: the key RepairAnchors uses to rebuild the marker after WPF undo.</summary>
    public static readonly DependencyProperty AnchorKeyProperty =
        DependencyProperty.RegisterAttached("AnchorKey", typeof(string), typeof(CommentOps), new PropertyMetadata(null));

    private static long _lastKey;
    private static readonly Dictionary<string, (WeakReference<CommentInfo> Comment, CommentMarker Marker, string Xml)> Registry = new();

    private static InlineUIContainer Keyed(InlineUIContainer container, CommentInfo comment, CommentMarker marker, string xml)
    {
        var key = "c" + Interlocked.Increment(ref _lastKey).ToString(System.Globalization.CultureInfo.InvariantCulture);
        lock (Registry) Registry[key] = (new WeakReference<CommentInfo>(comment), marker, xml);
        container.SetValue(AnchorKeyProperty, key);
        return container;
    }

    private static bool IsBroken(Inline i) =>
        i is InlineUIContainer c && c.Child is not CommentAnchor && c.ReadLocalValue(AnchorKeyProperty) is string;

    /// <summary>
    /// Puts a marker back into every marker container whose child WPF undo/redo replaced by a placeholder (see the
    /// notes above). Call it with undo recording switched off. Returns the number of markers restored.
    /// </summary>
    public static int RepairAnchors(FlowDocument doc)
    {
        if (doc == null) return 0;
        var broken = new List<InlineUIContainer>();
        void Scan(InlineCollection inlines)
        {
            foreach (var inline in inlines)
            {
                if (IsBroken(inline)) broken.Add((InlineUIContainer)inline);
                else if (inline is Span s) Scan(s.Inlines);
            }
        }
        foreach (var p in DocHelpers.AllParagraphs(doc.Blocks)) Scan(p.Inlines);
        int restored = 0;
        foreach (var c in broken)
        {
            (WeakReference<CommentInfo> Comment, CommentMarker Marker, string Xml) entry;
            lock (Registry)
                if (!Registry.TryGetValue((string)c.GetValue(AnchorKeyProperty), out entry)) continue;
            if (!entry.Comment.TryGetTarget(out var comment)) continue;
            c.Child = NewAnchor(comment, entry.Marker, entry.Xml);
            restored++;
        }
        return restored;
    }

    /// <summary>True when some marker container lost its marker (WPF undo/redo); RepairAnchors fixes it.</summary>
    public static bool NeedsRepair(FlowDocument doc) =>
        doc != null && DocHelpers.AllParagraphs(doc.Blocks).Any(p => HasBroken(p.Inlines));

    private static bool HasBroken(InlineCollection inlines) => inlines.Any(i => IsBroken(i) || i is Span s && HasBroken(s.Inlines));

    private static CommentAnchor NewAnchor(CommentInfo comment, CommentMarker marker, string xml = null) => new(comment, marker, xml)
    {
        Width = 0,
        Height = 0,
        IsHitTestVisible = false,
    };

    /// <summary>Inserts a new marker at a position (inside a paragraph).</summary>
    private static InlineUIContainer InsertAnchor(CommentInfo comment, CommentMarker marker, TextPointer pos) =>
        Keyed(new InlineUIContainer(NewAnchor(comment, marker), pos) { BaselineAlignment = BaselineAlignment.Baseline }, comment, marker, null);

    private static readonly Brush MarkerFill = Frozen(Color.FromRgb(0xFF, 0xE2, 0x6E));
    private static readonly Brush MarkerBorder = Frozen(Color.FromRgb(0xD9, 0xB1, 0x00));
    private static readonly Brush MarkerGlyph = Frozen(Color.FromRgb(0x6B, 0x55, 0x00));

    private static Brush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    /// <summary>
    /// Shows (comments pane hidden, like Word's "Simple Markup" icon) or hides the small comment icon of a Reference marker.
    /// Changing the marker's size is a layout change only: no undo unit, no dirty flag.
    /// </summary>
    public static void SetReferenceMarker(CommentAnchor anchor, bool show)
    {
        if (anchor.Marker != CommentMarker.Reference) return;
        if (!show)
        {
            if (anchor.Width == 0) return;
            anchor.Width = 0;
            anchor.Height = 0;
            anchor.Child = null;
            anchor.ToolTip = null;
            anchor.Background = null;
            anchor.BorderBrush = null;
            anchor.IsHitTestVisible = false;
            return;
        }
        anchor.Width = 14;
        anchor.Height = 13;
        anchor.Margin = new Thickness(1, 0, 1, 0);
        anchor.CornerRadius = new CornerRadius(2);
        anchor.Background = MarkerFill;
        anchor.BorderBrush = MarkerBorder;
        anchor.BorderThickness = new Thickness(0.5);
        anchor.IsHitTestVisible = true;
        var text = PlainText(anchor.Comment?.Content);
        anchor.ToolTip = string.IsNullOrEmpty(anchor.Comment?.Author) ? text : $"{anchor.Comment.Author}: {text}";
        anchor.Child = new TextBlock
        {
            Text = "",
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = 8,
            Foreground = MarkerGlyph,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
    }

    /// <summary>Every comment marker of a document, in document order (inside lists, tables, spans and links too).</summary>
    public static List<CommentAnchor> FindAnchors(FlowDocument doc)
    {
        var list = new List<CommentAnchor>();
        if (doc == null) return list;
        foreach (var p in DocHelpers.AllParagraphs(doc.Blocks)) Collect(p.Inlines, list);
        return list;
    }

    private static void Collect(InlineCollection inlines, List<CommentAnchor> acc)
    {
        foreach (var inline in inlines)
        {
            if (inline is InlineUIContainer { Child: CommentAnchor a }) acc.Add(a);
            else if (inline is Span s) Collect(s.Inlines, acc);
        }
    }

    private static readonly Regex OpaqueCommentId = new("<w:comment(?:Reference|RangeStart|RangeEnd)\\b[^>]*?w:id=\"(-?\\d+)\"");

    /// <summary>Ids of comments referenced from content kept as raw XML (e.g. inside a text box or a tracked deletion).</summary>
    public static HashSet<int> IdsInOpaqueContent(FlowDocument doc)
    {
        var ids = new HashSet<int>();
        if (doc == null) return ids;
        void Scan(string xml)
        {
            if (xml == null || !xml.Contains("w:comment")) return;
            foreach (Match m in OpaqueCommentId.Matches(xml))
                if (int.TryParse(m.Groups[1].Value, out var id)) ids.Add(id);
        }
        void Inlines(InlineCollection inlines)
        {
            foreach (var inline in inlines)
            {
                if (inline is InlineUIContainer { Child: OpaqueElement o } && o is not CommentAnchor) Scan(o.Xml);
                else if (inline is Span s) Inlines(s.Inlines);
            }
        }
        void Blocks(BlockCollection blocks)
        {
            foreach (var b in blocks)
            {
                switch (b)
                {
                    case Paragraph p: Inlines(p.Inlines); break;
                    case Section s: Blocks(s.Blocks); break;
                    case List l: foreach (var li in l.ListItems) Blocks(li.Blocks); break;
                    case Table t:
                        foreach (var cell in t.RowGroups.SelectMany(g => g.Rows).SelectMany(r => r.Cells)) Blocks(cell.Blocks);
                        break;
                    case BlockUIContainer { Child: OpaqueElement o }: Scan(o.Xml); break;
                }
            }
        }
        Blocks(doc.Blocks);
        return ids;
    }

    /// <summary>
    /// Comments that are alive given the markers found: at least one marker (or a reference from raw XML), and the
    /// parent of a reply alive as well. Only comments of the review count (markers of removed comments are ignored).
    /// </summary>
    public static HashSet<CommentInfo> Alive(DocumentReview review, IEnumerable<CommentAnchor> anchors, ICollection<int> opaqueIds = null)
    {
        var result = new HashSet<CommentInfo>();
        if (review == null) return result;
        var known = new HashSet<CommentInfo>(review.Comments);
        var marked = new HashSet<CommentInfo>(anchors.Select(a => a.Comment).Where(c => c != null && known.Contains(c)));
        if (opaqueIds != null && opaqueIds.Count > 0)
            foreach (var c in review.Comments) if (opaqueIds.Contains(c.Id)) marked.Add(c);
        foreach (var c in marked)
        {
            var ok = true;
            var seen = new HashSet<CommentInfo> { c };
            for (var p = c.Parent; p != null; p = p.Parent)
            {
                if (!seen.Add(p) || !marked.Contains(p)) { ok = false; break; }
            }
            if (ok) result.Add(c);
        }
        return result;
    }

    /// <summary>The top-level comment of a thread (replies point to their parent; nested replies are flattened like Word).</summary>
    public static CommentInfo Root(CommentInfo c)
    {
        var seen = new HashSet<CommentInfo>();
        while (c?.Parent != null && seen.Add(c)) c = c.Parent;
        return c;
    }

    #endregion

    #region Content

    public const string CommentTextStyle = "CommentText";

    /// <summary>Content document of a new comment: Word's comment text (10 pt, no paragraph spacing) in the body's font.</summary>
    public static FlowDocument CreateContent(FlowDocument body = null, string text = "")
    {
        var doc = DocHelpers.CreateDocument();
        doc.Resources[typeof(Paragraph)] = new Style(typeof(Paragraph)) { Setters = { new Setter(Block.MarginProperty, new Thickness(0)) } };
        if (body != null) doc.FontFamily = body.FontFamily;
        doc.FontSize = Units.PtToPx(10);
        doc.Blocks.Add(new Paragraph(new Run(text ?? "")) { Tag = CommentTextStyle });
        return doc;
    }

    public static string PlainText(FlowDocument doc) =>
        doc == null ? "" : new TextRange(doc.ContentStart, doc.ContentEnd).Text.Trim();

    /// <summary>Removes the w:annotationRef run (Word's comment mark inside the comment); the writer adds it back.</summary>
    public static void StripAnnotationRef(FlowDocument doc)
    {
        foreach (var p in DocHelpers.AllParagraphs(doc.Blocks).ToList())
        {
            foreach (var container in p.Inlines.OfType<InlineUIContainer>().Where(c => c.Child is OpaqueElement { Kind: OpaqueKind.Hidden }).ToList())
            {
                var oe = (OpaqueElement)container.Child;
                if (oe.Xml == null || !oe.Xml.Contains("annotationRef")) continue;
                var rest = AnnotationRun.Replace(oe.Xml, "");
                if (rest.Trim().Length == 0) p.Inlines.Remove(container);
                else container.Child = new OpaqueElement(rest, OpaqueKind.Hidden) { Width = 0, Height = 0, IsHitTestVisible = false };
            }
        }
    }

    private static readonly Regex AnnotationRun = new("<w:r\\b(?:(?!<w:r\\b).)*?<w:annotationRef\\b[^>]*/>\\s*</w:r>", RegexOptions.Singleline);

    #endregion

    #region Editing (all marker changes are undo units of the body editor)

    /// <summary>The next free comment id.</summary>
    public static int NextId(DocumentReview review) => review.Comments.Count == 0 ? 0 : review.Comments.Max(c => c.Id) + 1;

    /// <summary>Word's local-time stamp (Word writes local time with a "Z"; see DocxWriterComments).</summary>
    public static DateTime Now() => DateTime.SpecifyKind(new DateTime(DateTime.Now.Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond), DateTimeKind.Unspecified);

    private static bool IsWordChar(char ch) => char.IsLetterOrDigit(ch) || ch is '\'' or '’' or '_' or '-';

    /// <summary>The word around a position (empty range when it isn't in a word), crossing formatting boundaries.</summary>
    public static (TextPointer Start, TextPointer End) WordAt(TextPointer pos)
    {
        TextPointer Extend(TextPointer p, LogicalDirection dir)
        {
            for (int guard = 0; guard < 10000; guard++)
            {
                var ctx = p.GetPointerContext(dir);
                if (ctx == TextPointerContext.Text)
                {
                    var s = p.GetTextInRun(dir);
                    int n = 0;
                    if (dir == LogicalDirection.Forward) while (n < s.Length && IsWordChar(s[n])) n++;
                    else while (n < s.Length && IsWordChar(s[s.Length - 1 - n])) n++;
                    if (n > 0) p = p.GetPositionAtOffset(dir == LogicalDirection.Forward ? n : -n);
                    if (n < s.Length) return p;
                }
                else if (ctx is TextPointerContext.ElementStart or TextPointerContext.ElementEnd && p.GetAdjacentElement(dir) is Run or Span)
                {
                    var next = p.GetNextContextPosition(dir);
                    if (next == null) return p;
                    p = next;
                }
                else return p;
            }
            return p;
        }
        var start = Extend(pos, LogicalDirection.Backward);
        var end = Extend(pos, LogicalDirection.Forward);
        return (start, end);
    }

    private static InlineUIContainer ContainerOf(CommentAnchor a) => a?.Parent as InlineUIContainer;

    /// <summary>
    /// Adds a comment around the selection (or the word at the caret; an empty range when there is none): Start before,
    /// End after, Reference right after End. One undo unit.
    /// </summary>
    public static CommentInfo InsertComment(RichTextBox editor, DocumentReview review, string author, string initials)
    {
        TextPointer s, e;
        if (!editor.Selection.IsEmpty) (s, e) = (editor.Selection.Start, editor.Selection.End);
        else (s, e) = WordAt(editor.CaretPosition);
        s = s.GetInsertionPosition(LogicalDirection.Forward);
        e = e.GetInsertionPosition(LogicalDirection.Backward);
        if (e.CompareTo(s) < 0) e = s;

        var info = new CommentInfo
        {
            Id = NextId(review),
            Author = author ?? "",
            Initials = initials,
            Date = Now(),
            Content = CreateContent(editor.Document),
            IsDirty = true,
        };
        review.Comments.Add(info);
        review.IsDirty = true;

        editor.BeginChange();
        try
        {
            InlineUIContainer end;
            if (s.CompareTo(e) == 0)
                end = InsertAnchor(info, CommentMarker.End, InsertAnchor(info, CommentMarker.Start, s).ElementEnd);
            else
            {
                end = InsertAnchor(info, CommentMarker.End, e);
                InsertAnchor(info, CommentMarker.Start, s);
            }
            InsertAnchor(info, CommentMarker.Reference, end.ElementEnd);
        }
        finally
        {
            editor.EndChange();
        }
        return info;
    }

    /// <summary>A reply to a top-level comment: its markers go right after the parent's (one undo unit). Null when the parent has no markers.</summary>
    public static CommentInfo InsertReply(RichTextBox editor, DocumentReview review, CommentInfo parent, string author, string initials)
    {
        parent = Root(parent);
        var anchors = FindAnchors(editor.Document).Where(a => a.Comment == parent).ToList();
        if (anchors.Count == 0) return null;
        var info = new CommentInfo
        {
            Id = NextId(review),
            Author = author ?? "",
            Initials = initials,
            Date = Now(),
            Content = CreateContent(editor.Document),
            Parent = parent,
            IsDirty = true,
        };
        review.Comments.Add(info);
        review.IsDirty = true;

        editor.BeginChange();
        try
        {
            InlineUIContainer last = null;
            foreach (var marker in new[] { CommentMarker.Start, CommentMarker.End, CommentMarker.Reference })
            {
                var after = ContainerOf(anchors.FirstOrDefault(a => a.Marker == marker));
                if (after == null && marker == CommentMarker.Reference) after = last; // parent without reference: after the reply's End
                if (after == null) continue;
                // After the parent's marker and after replies already there (keeps replies in order).
                var pos = after.ElementEnd;
                while (pos.GetAdjacentElement(LogicalDirection.Forward) is InlineUIContainer { Child: CommentAnchor next }
                       && next.Marker == marker && Root(next.Comment) == parent && next.Comment != parent)
                    pos = ((InlineUIContainer)pos.GetAdjacentElement(LogicalDirection.Forward)).ElementEnd;
                last = InsertAnchor(info, marker, pos);
            }
        }
        finally
        {
            editor.EndChange();
        }
        return info;
    }

    /// <summary>Removes the markers of a comment and of its replies (one undo unit). The comment then is no longer alive.</summary>
    public static bool DeleteComment(RichTextBox editor, CommentInfo comment) =>
        RemoveAnchors(editor, a => a.Comment != null && (a.Comment == comment || IsReplyOf(a.Comment, comment)));

    /// <summary>Removes every comment marker of the document (one undo unit).</summary>
    public static bool DeleteAll(RichTextBox editor) => RemoveAnchors(editor, _ => true);

    private static bool IsReplyOf(CommentInfo c, CommentInfo ancestor)
    {
        var seen = new HashSet<CommentInfo>();
        for (var p = c.Parent; p != null && seen.Add(p); p = p.Parent)
            if (p == ancestor) return true;
        return false;
    }

    private static bool RemoveAnchors(RichTextBox editor, Func<CommentAnchor, bool> which)
    {
        var victims = FindAnchors(editor.Document).Where(which).Select(ContainerOf).Where(c => c != null).ToList();
        if (victims.Count == 0) return false;
        editor.BeginChange();
        try
        {
            foreach (var c in victims)
            {
                switch (c.Parent)
                {
                    case Paragraph p: p.Inlines.Remove(c); break;
                    case Span s: s.Inlines.Remove(c); break;
                }
            }
        }
        finally
        {
            editor.EndChange();
        }
        return true;
    }

    /// <summary>
    /// The commented range of a comment: from after its Start marker to before its End marker (a point at whichever marker
    /// exists when the range is incomplete). Null when the comment has no markers. With doc, markers that are no longer in
    /// that document (a stale list after an edit) are ignored.
    /// </summary>
    public static (TextPointer Start, TextPointer End)? RangeOf(IEnumerable<CommentAnchor> anchors, CommentInfo comment, FlowDocument doc = null)
    {
        CommentAnchor s = null, e = null, r = null;
        foreach (var a in anchors)
        {
            if (a.Comment != comment) continue;
            if (doc != null && (ContainerOf(a) is not InlineUIContainer c || !c.ElementStart.IsInSameDocument(doc.ContentStart))) continue;
            switch (a.Marker)
            {
                case CommentMarker.Start: s ??= a; break;
                case CommentMarker.End: e ??= a; break;
                default: r ??= a; break;
            }
        }
        var sc = ContainerOf(s); var ec = ContainerOf(e); var rc = ContainerOf(r);
        if (sc != null && ec != null && sc.ElementEnd.IsInSameDocument(ec.ElementStart) && sc.ElementEnd.CompareTo(ec.ElementStart) <= 0)
            return (sc.ElementEnd, ec.ElementStart);
        var any = sc ?? ec ?? rc;
        if (any == null) return null;
        return (any.ElementStart, any.ElementStart);
    }

    #endregion
}
