using System.Windows;
using System.Windows.Documents;

namespace OpenPage.Document;

/*
 * Tracked changes in the editor (Phase 4, see Review.cs).
 *
 * WHERE THE REVISION LIVES: a tracked change is identified by an integer KEY stored in Typography.AnnotationAlternates
 * on the Inline (Run, LineBreak, InlineUIContainer). RevisionStore maps keys to RevisionInfo. Why a Typography
 * property instead of a custom attached property:
 *  - it is a WPF character-formatting property, so TextRange.ApplyPropertyValue splits runs for it, WPF never merges
 *    two runs with different keys (it DOES merge runs that differ only in a custom attached property, which would
 *    spread a revision onto neighbouring text), and splitting a run copies it to both halves;
 *  - WPF undo/redo (local values) and XAML serialization (clipboard, Clone) keep it;
 *  - nothing else in OpenPage reads or writes it: DocxWriter/DocxPreserver, the Phase 2 snapshots (RunSnapshot) and
 *    the format painter ignore it, so it can never be written as user formatting;
 *  - keys start at 1,000,000: an OpenType 'nalt' alternate index that large selects nothing, so text renders unchanged
 *    even in the rare fonts that have annotation alternates.
 * DocumentReview.GetRevision/SetRevision read and write through the key.
 *
 * Display (underline/strike/change bars) is drawn by Controls/RevisionMarkupAdorner; it never touches the document.
 */

/// <summary>Key ↔ RevisionInfo registry (process-wide; keys are only meaningful inside this process).</summary>
public static class RevisionStore
{
    public const int FirstKey = 1_000_000;

    /// <summary>The property that carries the key on an Inline.</summary>
    public static DependencyProperty KeyProperty => System.Windows.Documents.Typography.AnnotationAlternatesProperty;

    /// <summary>Original w:ins / w:del attributes (exact round trip of author/date/extra attributes in preserve mode).</summary>
    public sealed record OriginalAttributes(IReadOnlyList<(string Prefix, string LocalName, string Ns, string Value)> Items);

    private static readonly List<RevisionInfo> ByIndex = new();
    private static readonly Dictionary<RevisionInfo, int> Keys = new();
    private static readonly Dictionary<int, OriginalAttributes> Originals = new();
    private static readonly List<string> Authors = new();
    private static readonly object Gate = new();

    /// <summary>Largest original w:id among registered revisions (new ids are allocated above it).</summary>
    public static int MaxOriginalId { get; private set; }

    /// <summary>The key for a revision (registered on first use). Equal records share a key.</summary>
    public static int KeyOf(RevisionInfo info, OriginalAttributes original = null)
    {
        if (info == null) return 0;
        lock (Gate)
        {
            if (!Keys.TryGetValue(info, out var key))
            {
                key = FirstKey + ByIndex.Count;
                ByIndex.Add(info);
                Keys[info] = key;
                if (!Authors.Contains(info.Author ?? "")) Authors.Add(info.Author ?? "");
                MaxOriginalId = Math.Max(MaxOriginalId, info.Id);
            }
            if (original != null && !Originals.ContainsKey(key)) Originals[key] = original;
            return key;
        }
    }

    /// <summary>The revision of a key; null for 0 or an unknown key (e.g. pasted from another OpenPage process).</summary>
    public static RevisionInfo FromKey(int key)
    {
        lock (Gate)
        {
            var i = key - FirstKey;
            return i >= 0 && i < ByIndex.Count ? ByIndex[i] : null;
        }
    }

    public static OriginalAttributes OriginalOf(int key)
    {
        lock (Gate) return Originals.TryGetValue(key, out var o) ? o : null;
    }

    /// <summary>Effective key of an element (inherited from an enclosing Span/Hyperlink when not set on it).</summary>
    public static int KeyOf(DependencyObject o) => o?.GetValue(KeyProperty) is int k && k >= FirstKey ? k : 0;

    public static RevisionInfo Get(DependencyObject o) => FromKey(KeyOf(o));

    /// <summary>Sets (or with null clears) the revision of one element.</summary>
    public static void Set(DependencyObject o, RevisionInfo info)
    {
        if (info == null)
        {
            if (o.ReadLocalValue(KeyProperty) != DependencyProperty.UnsetValue) o.ClearValue(KeyProperty);
            if (KeyOf(o) != 0) o.SetValue(KeyProperty, 0); // inherited from an enclosing span
        }
        else o.SetValue(KeyProperty, KeyOf(info));
    }

    /// <summary>0-based index of an author (stable for the session): drives the markup color.</summary>
    public static int AuthorIndex(string author)
    {
        lock (Gate)
        {
            var i = Authors.IndexOf(author ?? "");
            if (i < 0) { Authors.Add(author ?? ""); i = Authors.Count - 1; }
            return i;
        }
    }
}

/// <summary>One tracked change in the document: a contiguous stretch of inlines with the same key, inside one paragraph.</summary>
public sealed record RevisionSpan(TextPointer Start, TextPointer End, RevisionInfo Info, int Key)
{
    public string Text => new TextRange(Start, End).Text;
}

/// <summary>Accept/reject, tracked deletion and navigation over a FlowDocument (no UI; the caller opens the change block).</summary>
public static class RevisionOps
{
    /// <summary>A piece of content inside a range: text of one Run, or a whole LineBreak / InlineUIContainer.</summary>
    public readonly record struct Segment(TextPointer Start, TextPointer End, TextElement Element)
    {
        public bool IsText => Element is Run;
        /// <summary>Zero-width markers (bookmarks, comment ranges, field codes): never tracked on their own.</summary>
        public bool IsHiddenMarker => Element is InlineUIContainer { Child: OpaqueElement { Kind: OpaqueKind.Hidden } };
    }

    /// <summary>Content segments between two positions, in document order (paragraph boundaries are skipped).</summary>
    public static List<Segment> Segments(TextPointer start, TextPointer end)
    {
        var list = new List<Segment>();
        if (start == null || end == null || start.CompareTo(end) >= 0) return list;
        var p = start;
        while (p != null && p.CompareTo(end) < 0)
        {
            var next = p.GetNextContextPosition(LogicalDirection.Forward);
            if (next == null) break;
            switch (p.GetPointerContext(LogicalDirection.Forward))
            {
                case TextPointerContext.Text:
                    if (p.Parent is Run run)
                        list.Add(new Segment(p, next.CompareTo(end) > 0 ? end : next, run));
                    break;
                case TextPointerContext.ElementStart:
                    if (p.GetAdjacentElement(LogicalDirection.Forward) is Inline el and (LineBreak or InlineUIContainer))
                    {
                        if (el.ElementEnd.CompareTo(end) <= 0) list.Add(new Segment(el.ElementStart, el.ElementEnd, el));
                        next = el.ElementEnd;
                    }
                    break;
            }
            p = next;
        }
        return list;
    }

    private static int KeyOf(Segment s) => RevisionStore.KeyOf(s.Element);

    /// <summary>Marks a range with a revision key (0 = untracked). Runs are split as needed.</summary>
    public static void Mark(TextPointer start, TextPointer end, int key)
    {
        foreach (var s in Segments(start, end))
        {
            if (s.IsHiddenMarker || KeyOf(s) == key) continue;
            if (!s.IsText)
            {
                if (key == 0) RevisionStore.Set(s.Element, null);
                else s.Element.SetValue(RevisionStore.KeyProperty, key);
            }
        }
        // One call for all text: WPF splits/merges runs itself.
        var range = new TextRange(start, end);
        if (!(range.GetPropertyValue(RevisionStore.KeyProperty) is int k && k == key) && Segments(start, end).Any(s => s.IsText))
            range.ApplyPropertyValue(RevisionStore.KeyProperty, key);
    }

    /// <summary>Removes the content of a segment from the document.</summary>
    private static void Remove(Segment s)
    {
        if (s.IsText) new TextRange(s.Start, s.End).Text = "";
        else if (s.Element is Inline inline && inline.SiblingInlines != null) inline.SiblingInlines.Remove(inline);
    }

    /// <summary>
    /// Tracked deletion of a range by <paramref name="author"/>: text the same author inserted (tracked) is really removed,
    /// text already deleted is left alone, everything else is marked deleted with <paramref name="deleteKey"/>.
    /// </summary>
    /// <returns>True when anything changed.</returns>
    public static bool TrackDelete(TextPointer start, TextPointer end, string author, int deleteKey)
    {
        var segs = Segments(start, end);
        var changed = false;
        for (int i = segs.Count - 1; i >= 0; i--)
        {
            var s = segs[i];
            if (s.IsHiddenMarker) continue;
            var info = RevisionStore.Get(s.Element);
            if (info?.Kind == RevisionKind.Delete) continue;
            if (info?.Kind == RevisionKind.Insert && string.Equals(info.Author, author, StringComparison.Ordinal))
                Remove(s);
            else
                Mark(s.Start, s.End, deleteKey);
            changed = true;
        }
        return changed;
    }

    /// <summary>Accepts (or rejects) every tracked change in a range. Returns the number of segments changed.</summary>
    public static int Resolve(TextPointer start, TextPointer end, bool accept)
    {
        var segs = Segments(start, end);
        int n = 0;
        for (int i = segs.Count - 1; i >= 0; i--)
        {
            var s = segs[i];
            var info = RevisionStore.Get(s.Element);
            if (info == null) continue;
            var keep = (info.Kind == RevisionKind.Insert) == accept;
            if (keep) Mark(s.Start, s.End, 0);
            else Remove(s);
            n++;
        }
        return n;
    }

    /// <summary>All tracked changes of the document, in order (also inside tables and lists).</summary>
    public static List<RevisionSpan> All(FlowDocument doc) => Spans(doc.ContentStart, doc.ContentEnd);

    /// <summary>Tracked changes touching a range (each one complete, even when it extends past the range).</summary>
    public static List<RevisionSpan> Spans(TextPointer start, TextPointer end)
    {
        var result = new List<RevisionSpan>();
        RevisionSpan cur = null;
        foreach (var s in Segments(start, end))
        {
            var key = KeyOf(s);
            if (s.IsHiddenMarker && cur != null) continue; // markers inside a change don't split it
            if (key == 0 || RevisionStore.FromKey(key) == null) { Flush(); continue; }
            if (cur != null && cur.Key == key && cur.End.Paragraph == s.Start.Paragraph && Contiguous(cur.End, s.Start))
                cur = cur with { End = s.End };
            else
            {
                Flush();
                cur = new RevisionSpan(s.Start, s.End, RevisionStore.FromKey(key), key);
            }
        }
        Flush();
        // Extend the first and last change to their full extent.
        if (result.Count > 0)
        {
            result[0] = Expand(result[0]);
            if (result.Count > 1) result[^1] = Expand(result[^1]);
        }
        return result;

        void Flush()
        {
            if (cur != null) result.Add(cur);
            cur = null;
        }
    }

    /// <summary>True when only formatting tags (run/span boundaries) separate two positions.</summary>
    private static bool Contiguous(TextPointer a, TextPointer b)
    {
        var p = a;
        while (p != null && p.CompareTo(b) < 0)
        {
            var ctx = p.GetPointerContext(LogicalDirection.Forward);
            if (ctx is TextPointerContext.Text or TextPointerContext.EmbeddedElement) return false;
            if (ctx == TextPointerContext.ElementStart && p.GetAdjacentElement(LogicalDirection.Forward) is InlineUIContainer
                { Child: OpaqueElement { Kind: OpaqueKind.Hidden } } marker)
            {
                p = marker.ElementEnd; // zero-width markers don't separate content
                continue;
            }
            if (ctx == TextPointerContext.ElementStart && p.GetAdjacentElement(LogicalDirection.Forward) is not (Run or Span)) return false;
            if (ctx == TextPointerContext.ElementEnd && p.GetAdjacentElement(LogicalDirection.Forward) is not (Run or Span)) return false;
            p = p.GetNextContextPosition(LogicalDirection.Forward);
        }
        return true;
    }

    /// <summary>Grows a change over neighbouring content with the same key (within the paragraph).</summary>
    public static RevisionSpan Expand(RevisionSpan span)
    {
        var para = span.Start.Paragraph;
        if (para == null) return span;
        var all = Segments(para.ContentStart, para.ContentEnd);
        int first = -1, last = -1;
        for (int i = 0; i < all.Count; i++)
        {
            if (all[i].End.CompareTo(span.Start) > 0 && first < 0) first = i;
            if (all[i].Start.CompareTo(span.End) < 0) last = i;
        }
        if (first < 0 || last < first) return span;
        bool Same(Segment s) => KeyOf(s) == span.Key || s.IsHiddenMarker;
        while (first > 0 && Same(all[first - 1]) && Contiguous(all[first - 1].End, all[first].Start)) first--;
        while (last < all.Count - 1 && Same(all[last + 1]) && Contiguous(all[last].End, all[last + 1].Start)) last++;
        while (first < last && all[first].IsHiddenMarker) first++;
        while (last > first && all[last].IsHiddenMarker) last--;
        var start = all[first].Start.CompareTo(span.Start) < 0 ? all[first].Start : span.Start;
        var end = all[last].End.CompareTo(span.End) > 0 ? all[last].End : span.End;
        return span with { Start = start, End = end };
    }

    /// <summary>The change at a position: the content just after it, else just before it (null when neither is tracked).</summary>
    public static RevisionSpan At(TextPointer pos)
    {
        if (pos == null) return null;
        var after = pos.GetNextInsertionPosition(LogicalDirection.Forward);
        var before = pos.GetNextInsertionPosition(LogicalDirection.Backward);
        foreach (var (a, b) in new[] { (pos, after), (before, pos) })
        {
            if (a == null || b == null) continue;
            var seg = Segments(a, b).FirstOrDefault(s => !s.IsHiddenMarker);
            if (seg.Element == null) continue;
            var key = KeyOf(seg);
            if (key != 0 && RevisionStore.FromKey(key) is RevisionInfo info)
                return Expand(new RevisionSpan(seg.Start, seg.End, info, key));
        }
        return null;
    }

    /// <summary>Next change starting after <paramref name="pos"/> (or the previous one ending before it).</summary>
    public static RevisionSpan Next(FlowDocument doc, TextPointer pos, bool forward)
    {
        if (forward)
        {
            var spans = Spans(pos, doc.ContentEnd);
            return spans.FirstOrDefault(s => s.Start.CompareTo(pos) >= 0);
        }
        var before = Spans(doc.ContentStart, pos);
        return before.LastOrDefault(s => s.End.CompareTo(pos) <= 0 && s.Start.CompareTo(pos) < 0);
    }

    /// <summary>
    /// Keeps the revision keys of a range across an operation that clears all character properties
    /// (TextRange.ClearAllProperties: Clear Formatting, applying a paragraph style). Dispose re-applies them.
    /// </summary>
    public static IDisposable KeepKeys(TextPointer start, TextPointer end)
    {
        var marks = new List<(TextPointer S, TextPointer E, TextElement El, int Key)>();
        foreach (var s in Segments(start, end))
        {
            var key = KeyOf(s);
            if (key == 0) continue;
            marks.Add((s.Start.GetPositionAtOffset(0, LogicalDirection.Forward), s.End.GetPositionAtOffset(0, LogicalDirection.Backward), s.Element, key));
        }
        return new Restore(marks);
    }

    private sealed class Restore : IDisposable
    {
        private readonly List<(TextPointer S, TextPointer E, TextElement El, int Key)> _marks;
        public Restore(List<(TextPointer, TextPointer, TextElement, int)> marks) => _marks = marks;

        public void Dispose()
        {
            foreach (var (s, e, el, key) in _marks)
            {
                if (el is Run) Mark(s, e, key);
                else if (el.Parent != null && RevisionStore.KeyOf(el) != key) el.SetValue(RevisionStore.KeyProperty, key);
            }
            _marks.Clear();
        }
    }

    /// <summary>"Author, date: Inserted/Deleted: text" for tooltips.</summary>
    public static string Describe(RevisionSpan span)
    {
        var text = span.Text.Replace("\r\n", " ").Replace('\n', ' ').Trim();
        if (text.Length > 80) text = text[..77] + "...";
        var who = string.IsNullOrEmpty(span.Info.Author) ? "Unknown author" : span.Info.Author;
        var when = span.Info.Date is DateTime d ? ", " + d.ToString("g") : "";
        return $"{who}{when}\n{(span.Info.Kind == RevisionKind.Insert ? "Inserted" : "Deleted")}: {text}";
    }
}
