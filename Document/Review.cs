using System.Windows;
using System.Windows.Documents;

namespace OpenPage.Document;

/*
 * Phase 4 contract: comments, tracked changes, footnotes/endnotes.
 *
 * Like headers/footers (Sections.cs), the content of comments and notes lives in editable FlowDocuments outside the
 * body; the body only holds small anchors. DocxReader fills LoadedDocument.Review; DocxWriter writes it back
 * (preserve mode: comments.xml / footnotes.xml / endnotes.xml parts are rewritten only when something in them is
 * dirty; untouched parts stay byte-identical).
 *
 *  - Comments: CommentInfo per w:comment (replies point to their parent; "done" from commentsExtended). In the body a
 *    comment is anchored by three inline markers (start, end, reference) — see CommentAnchor below. A comment whose
 *    anchors are all deleted from the body is dropped on save, like Word.
 *  - Notes: NoteInfo per w:footnote / w:endnote (separator notes with w:type are kept by the writer and are not in
 *    the lists). In the body a note is a NoteReference marker; its visible number is computed from document order.
 *  - Tracked changes: a Run inside an insertion or deletion carries Review.Revision (RevisionInfo). Deleted text stays
 *    in the document (shown struck through) until accepted. Revision markup (colors, underline/strike) is DISPLAY
 *    ONLY: it must never be written as formatting, never change Phase 2 snapshots, never enter the undo stack.
 *    Implementation: Document/RevisionOps.cs (storage key, accept/reject), Controls/RevisionMarkupAdorner.cs (display),
 *    DocxReaderRevisions.cs / DocxWriterRevisions.cs (w:ins / w:del), MainWindow.Revisions.cs (tracking, Review tab).
 *
 * Inline markers are InlineUIContainers whose Child derives from OpaqueElement (so Phase 2 code that skips/keeps
 * opaque content keeps working); their Xml holds the original OOXML when loaded from a file.
 */

public enum RevisionKind { Insert, Delete }

/// <summary>One tracked change (w:ins / w:del): who and when. Id is the w:id (unique per document; 0 = assign on save).</summary>
public sealed record RevisionInfo(RevisionKind Kind, string Author, DateTime? Date, int Id = 0);

public sealed class CommentInfo
{
    /// <summary>w:id, unique among comments.</summary>
    public int Id { get; set; }
    public string Author { get; set; }
    public string Initials { get; set; }
    public DateTime? Date { get; set; }
    public FlowDocument Content { get; set; }

    /// <summary>Resolved ("done", commentsExtended w15:done).</summary>
    public bool Done { get; set; }

    /// <summary>The comment this one replies to (commentsExtended w15:paraIdParent); null for a top-level comment.</summary>
    public CommentInfo Parent { get; set; }

    /// <summary>Original w:comment OuterXml (preserve mode); null when created here.</summary>
    public string OriginalXml { get; set; }

    /// <summary>Set whenever Content, Done or Parent changes.</summary>
    public bool IsDirty { get; set; }

    /// <summary>
    /// w14:paraId of the comment's last paragraph, which commentsExtended (done / reply parent) refers to. Read from the
    /// file; the writer assigns one when it regenerates a comment that has none.
    /// </summary>
    public string ParaId { get; set; }
}

public enum NoteKind { Footnote, Endnote }

public sealed class NoteInfo
{
    /// <summary>w:id, unique among notes of the same kind.</summary>
    public int Id { get; set; }
    public NoteKind Kind { get; set; }
    public FlowDocument Content { get; set; }

    /// <summary>Original w:footnote / w:endnote OuterXml (preserve mode); null when created here.</summary>
    public string OriginalXml { get; set; }

    public bool IsDirty { get; set; }

    // ---- Phase 4 notes additions (NoteOps.cs / MainWindow.Notes.cs) ----

    /// <summary>
    /// Process-wide key of this note. A NoteReference stores it in NoteReference.NoteKey, so a reference that WPF
    /// re-creates from XAML (undo/redo of a deletion, clipboard, DocHelpers.Clone) finds its note again.
    /// </summary>
    public string Key { get; }

    /// <summary>Original body reference run (w:r with w:footnoteReference) from the file; re-emitted when unchanged.</summary>
    public string ReferenceXml { get; set; }

    /// <summary>The reference has w:customMarkFollows: no automatic number (the mark is the text after it).</summary>
    public bool CustomMark { get; set; }

    private static readonly Dictionary<string, WeakReference<NoteInfo>> Registry = new();

    public NoteInfo()
    {
        Key = Guid.NewGuid().ToString("N");
        lock (Registry)
        {
            if (Registry.Count > 4096)
                foreach (var dead in Registry.Where(kv => !kv.Value.TryGetTarget(out _)).Select(kv => kv.Key).ToList()) Registry.Remove(dead);
            Registry[Key] = new WeakReference<NoteInfo>(this);
        }
    }

    /// <summary>The live note with this key (null when unknown, e.g. pasted from another process).</summary>
    public static NoteInfo FromKey(string key)
    {
        if (string.IsNullOrEmpty(key)) return null;
        lock (Registry) return Registry.TryGetValue(key, out var w) && w.TryGetTarget(out var n) ? n : null;
    }
}

/// <summary>Number format of footnotes/endnotes (w:footnotePr / w:endnotePr: w:numFmt, w:numStart).</summary>
public sealed record NoteNumbering(string Format, int Start = 1)
{
    public static readonly NoteNumbering FootnoteDefault = new("decimal");
    public static readonly NoteNumbering EndnoteDefault = new("lowerRoman");
}

/// <summary>Body marker of a comment: start / end of the commented range, and the reference (balloon anchor).</summary>
public enum CommentMarker { Start, End, Reference }

public class CommentAnchor : OpaqueElement
{
    public CommentInfo Comment { get; }
    public CommentMarker Marker { get; }

    public CommentAnchor(CommentInfo comment, CommentMarker marker, string xml = null)
        : base(xml, marker == CommentMarker.Reference ? OpaqueKind.Comment : OpaqueKind.Hidden)
    {
        Comment = comment;
        Marker = marker;
    }
}

/// <summary>Body marker of a footnote/endnote reference (the superscript number).</summary>
public class NoteReference : OpaqueElement
{
    public NoteInfo Note { get; private set; }

    public NoteReference(NoteInfo note, string xml = null) : base(xml, OpaqueKind.Note)
    {
        Note = note;
        if (note != null) NoteKey = note.Key;
        Init();
    }

    /// <summary>For XAML (undo/redo of a deleted reference, copy/paste, Clone): the note is found again through NoteKey.</summary>
    public NoteReference() : base(null, OpaqueKind.Note) => Init();

    private void Init()
    {
        Background = System.Windows.Media.Brushes.Transparent;
        if (ToolTip == null) ToolTip = "Note";
        ToolTipOpening += (_, _) => ToolTip = NoteOps.TooltipText(Note);
    }

    /// <summary>NoteInfo.Key of the note (serialized with the element, unlike Note).</summary>
    public static readonly DependencyProperty NoteKeyProperty = DependencyProperty.Register(
        nameof(NoteKey), typeof(string), typeof(NoteReference),
        new PropertyMetadata(null, (d, e) => ((NoteReference)d).Note = NoteInfo.FromKey(e.NewValue as string) ?? ((NoteReference)d).Note));

    public string NoteKey
    {
        get => (string)GetValue(NoteKeyProperty);
        set => SetValue(NoteKeyProperty, value);
    }

    /// <summary>Points this reference at another note (a pasted copy gets its own note).</summary>
    public void Retarget(NoteInfo note)
    {
        Note = note;
        NoteKey = note?.Key;
        if (Parent is InlineUIContainer c) NoteOps.SetNoteKey(c, note?.Key);
    }

    /// <summary>The number shown (computed from document order by NoteOps.Renumber).</summary>
    public string Label
    {
        get => (Child as System.Windows.Controls.TextBlock)?.Text ?? "";
        set
        {
            if (Child is System.Windows.Controls.TextBlock tb) { if (tb.Text != value) tb.Text = value; }
            else Child = new System.Windows.Controls.TextBlock { Text = value };
        }
    }
}

/// <summary>
/// Inside a note's content: the note's own number mark (w:footnoteRef / w:endnoteRef, normally at the start of the
/// note text). Shows the note's computed number; Xml holds the original run when loaded from a file.
/// </summary>
public class NoteMark : OpaqueElement
{
    public NoteMark(string xml) : base(xml, OpaqueKind.Note) => Background = System.Windows.Media.Brushes.Transparent;

    /// <summary>For XAML (undo/redo inside a note editor).</summary>
    public NoteMark() : this(null) { }

    public string Label
    {
        get => (Child as System.Windows.Controls.TextBlock)?.Text ?? "";
        set
        {
            if (Child is System.Windows.Controls.TextBlock tb) { if (tb.Text != value) tb.Text = value; }
            else Child = new System.Windows.Controls.TextBlock { Text = value };
        }
    }
}

public sealed class DocumentReview
{
    public List<CommentInfo> Comments { get; } = new();
    public List<NoteInfo> Footnotes { get; } = new();
    public List<NoteInfo> Endnotes { get; } = new();

    /// <summary>Footnote / endnote number format (from settings.xml or the last section's w:footnotePr / w:endnotePr).</summary>
    public NoteNumbering FootnoteNumbering { get; set; } = NoteNumbering.FootnoteDefault;
    public NoteNumbering EndnoteNumbering { get; set; } = NoteNumbering.EndnoteDefault;

    /// <summary>w:trackRevisions in settings.xml: new edits are tracked.</summary>
    public bool TrackRevisions { get; set; }

    /// <summary>Set when TrackRevisions changes (the writer then updates settings.xml) or a comment/note is added or removed.</summary>
    public bool IsDirty { get; set; }

    /// <summary>
    /// On a Run: the tracked change it belongs to (null = not tracked). Not used as storage: WPF merges adjacent runs that
    /// differ only in a custom attached property (spreading a revision onto its neighbours), so the revision is kept as a
    /// key in Typography.AnnotationAlternates (RevisionStore in RevisionOps.cs). Always use GetRevision / SetRevision.
    /// </summary>
    public static readonly DependencyProperty RevisionProperty =
        DependencyProperty.RegisterAttached("Revision", typeof(RevisionInfo), typeof(DocumentReview), new PropertyMetadata(null));

    /// <summary>The tracked change of an Inline (Run, LineBreak, InlineUIContainer), inherited from an enclosing span; null = none.</summary>
    public static RevisionInfo GetRevision(DependencyObject o) => RevisionStore.Get(o);
    public static void SetRevision(DependencyObject o, RevisionInfo value) => RevisionStore.Set(o, value);
}
