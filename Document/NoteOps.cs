using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace OpenPage.Document;

/*
 * Footnotes and endnotes (model: Review.cs).
 *
 *  - A note's content is an editable FlowDocument (NoteInfo.Content). Its number mark (w:footnoteRef) is a NoteMark
 *    inline; the body reference (w:footnoteReference) is a NoteReference inline. Both are InlineUIContainers whose
 *    TextBlock shows the computed number.
 *  - Numbers follow document order of the references (Renumber), in the format of DocumentReview.FootnoteNumbering /
 *    EndnoteNumbering (decimal / lowerRoman by default; numStart honoured; restarts per section/page are not applied).
 *  - A reference that WPF re-creates from XAML (undo of a deletion, redo, paste) finds its note through NoteKey. When
 *    two references point to the same note (a copied reference was pasted), the later one gets its own copy of the
 *    note, like Word. Notes without a reference stay in the lists (undo can bring the reference back) but are neither
 *    shown nor saved.
 */
public static class NoteOps
{
    public const double NoteTextSizePt = 10; // Word's Footnote Text / Endnote Text

    public static string StyleId(NoteKind kind) => kind == NoteKind.Footnote ? "FootnoteText" : "EndnoteText";
    public static string ReferenceStyleId(NoteKind kind) => kind == NoteKind.Footnote ? "FootnoteReference" : "EndnoteReference";

    #region Numbers

    /// <summary>The label of the n-th note (1-based) in an OOXML number format.</summary>
    public static string FormatNumber(int n, NoteNumbering numbering)
    {
        n = n - 1 + Math.Max(0, numbering?.Start ?? 1);
        if (n <= 0) return n.ToString();
        return (numbering?.Format ?? "decimal") switch
        {
            "lowerRoman" => Roman(n),
            "upperRoman" => Roman(n).ToUpperInvariant(),
            "lowerLetter" => Letters(n),
            "upperLetter" => Letters(n).ToUpperInvariant(),
            "chicago" => Chicago(n),
            "decimalZero" => n < 10 ? "0" + n : n.ToString(),
            _ => n.ToString(),
        };
    }

    public static string Roman(int n)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var (v, s) in new[] { (1000, "m"), (900, "cm"), (500, "d"), (400, "cd"), (100, "c"), (90, "xc"),
                                       (50, "l"), (40, "xl"), (10, "x"), (9, "ix"), (5, "v"), (4, "iv"), (1, "i") })
            while (n >= v) { sb.Append(s); n -= v; }
        return sb.ToString();
    }

    /// <summary>a..z, aa..zz, aaa... (Word's letter numbering repeats the letter).</summary>
    private static string Letters(int n) => new((char)('a' + (n - 1) % 26), (n - 1) / 26 + 1);

    private static string Chicago(int n)
    {
        var symbols = new[] { "*", "†", "‡", "§" };
        return string.Concat(Enumerable.Repeat(symbols[(n - 1) % 4], (n - 1) / 4 + 1));
    }

    #endregion

    #region Inlines

    /*
     * WPF's undo re-creates a deleted TextElement from its type and local values (attached ones included), but a
     * deleted embedded UIElement only through a restricted XAML reader that refuses application types: a NoteReference
     * comes back as an empty Grid. So the InlineUIContainer itself carries the note key (NoteKey) or the mark flag
     * (IsMark), and Repair puts a real child back. These attached properties are not written by WPF's XAML/clipboard
     * serialization (it only writes known formatting properties), so copies stay loadable.
     */

    /// <summary>On the InlineUIContainer of a body reference: NoteInfo.Key of its note.</summary>
    public static readonly DependencyProperty NoteKeyProperty =
        DependencyProperty.RegisterAttached("NoteKey", typeof(string), typeof(NoteOps), new PropertyMetadata(null));

    public static string GetNoteKey(DependencyObject o) => (string)o.GetValue(NoteKeyProperty);
    public static void SetNoteKey(DependencyObject o, string value) => o.SetValue(NoteKeyProperty, value);

    /// <summary>On the InlineUIContainer of a note's number mark.</summary>
    public static readonly DependencyProperty IsMarkProperty =
        DependencyProperty.RegisterAttached("IsMark", typeof(bool), typeof(NoteOps), new PropertyMetadata(false));

    public static bool GetIsMark(DependencyObject o) => (bool)o.GetValue(IsMarkProperty);
    public static void SetIsMark(DependencyObject o, bool value) => o.SetValue(IsMarkProperty, value);

    /// <summary>A reference or number-mark container (also while its child is an undo placeholder).</summary>
    public static bool IsNoteContainer(InlineUIContainer c) =>
        c.Child is NoteReference or NoteMark || GetNoteKey(c) != null || GetIsMark(c);

    /// <summary>A body reference (superscript number) for a note.</summary>
    public static InlineUIContainer CreateReference(NoteInfo note, string xml, FontFamily font, double runSizePx, Brush foreground)
    {
        var c = new InlineUIContainer(ReferenceElement(note, xml, font, runSizePx, foreground)) { BaselineAlignment = Formatting.Superscript };
        SetNoteKey(c, note?.Key);
        return c;
    }

    /// <summary>Inserts a new reference at a position (one undoable change when wrapped in BeginChange/EndChange).</summary>
    public static InlineUIContainer InsertReference(NoteInfo note, TextPointer position, FontFamily font, double runSizePx, Brush foreground)
    {
        var c = new InlineUIContainer(ReferenceElement(note, null, font, runSizePx, foreground), position) { BaselineAlignment = Formatting.Superscript };
        SetNoteKey(c, note?.Key);
        return c;
    }

    public static NoteReference ReferenceElement(NoteInfo note, string xml, FontFamily font, double runSizePx, Brush foreground)
    {
        return new NoteReference(note, xml)
        {
            MinWidth = note?.CustomMark == true ? 4 : 0,
            Child = new TextBlock
            {
                Text = "",
                FontFamily = font ?? new FontFamily(DocStyles.DefaultFont),
                FontSize = Math.Max(1, runSizePx * Formatting.ScriptScale),
                Foreground = foreground ?? Brushes.Black,
            },
        };
    }

    /// <summary>The number mark at the start of a note's text.</summary>
    public static InlineUIContainer CreateMark(string xml, FontFamily font, double runSizePx, Brush foreground)
    {
        var c = new InlineUIContainer(MarkElement(xml, font, runSizePx, foreground)) { BaselineAlignment = Formatting.Superscript };
        SetIsMark(c, true);
        return c;
    }

    public static NoteMark MarkElement(string xml, FontFamily font, double runSizePx, Brush foreground)
    {
        return new NoteMark(xml)
        {
            Child = new TextBlock
            {
                Text = "",
                FontFamily = font ?? new FontFamily(DocStyles.DefaultFont),
                FontSize = Math.Max(1, runSizePx * Formatting.ScriptScale),
                Foreground = foreground ?? Brushes.Black,
            },
        };
    }

    /// <summary>Content of a new note: "‹mark› " in Footnote Text / Endnote Text formatting.</summary>
    public static FlowDocument CreateNoteDocument(NoteKind kind, FlowDocument body = null)
    {
        var doc = DocHelpers.CreateDocument();
        var font = body?.FontFamily ?? new FontFamily(DocStyles.DefaultFont);
        doc.FontFamily = font;
        doc.FontSize = Units.PtToPx(NoteTextSizePt);
        var size = Units.PtToPx(NoteTextSizePt);
        var p = new Paragraph
        {
            Tag = StyleId(kind),
            Margin = new Thickness(0),
            FontFamily = font,
            FontSize = size,
        };
        p.Inlines.Add(CreateMark(null, font, size, Brushes.Black));
        p.Inlines.Add(new Run(" ") { FontFamily = font, FontSize = size });
        doc.Blocks.Add(p);
        return doc;
    }

    /// <summary>Deep copy of a note's content (marks included).</summary>
    public static FlowDocument CloneContent(FlowDocument source)
    {
        var copy = SectionOps.CloneDocument(source);
        // SectionOps.CloneDocument turns any opaque element into a plain OpaqueElement; in note content the Note-kind
        // ones are the number marks.
        foreach (var c in Containers(copy).ToList())
        {
            if (c.Child is OpaqueElement { Kind: OpaqueKind.Note } oe and not NoteMark)
            {
                var tb = oe.Child as TextBlock;
                var mark = new NoteMark(oe.Xml)
                {
                    Child = new TextBlock { Text = tb?.Text ?? "", FontFamily = tb?.FontFamily, FontSize = tb?.FontSize ?? 9, Foreground = tb?.Foreground ?? Brushes.Black },
                };
                c.Child = mark;
                SetIsMark(c, true);
            }
        }
        return copy;
    }

    /// <summary>A new note with a copy of another note's content (a pasted reference).</summary>
    public static NoteInfo CopyNote(NoteInfo note) => new()
    {
        Kind = note.Kind,
        Content = note.Content != null ? CloneContent(note.Content) : CreateNoteDocument(note.Kind),
        IsDirty = true,
    };

    /// <summary>Every InlineUIContainer of a document, in document order.</summary>
    public static IEnumerable<InlineUIContainer> Containers(FlowDocument doc)
    {
        if (doc == null) yield break;
        foreach (var p in DocHelpers.AllParagraphs(doc.Blocks))
            foreach (var c in Containers(p.Inlines)) yield return c;
    }

    private static IEnumerable<InlineUIContainer> Containers(InlineCollection inlines)
    {
        foreach (var i in inlines)
        {
            if (i is InlineUIContainer c) yield return c;
            else if (i is Span s)
                foreach (var x in Containers(s.Inlines)) yield return x;
        }
    }

    public static IEnumerable<NoteMark> Marks(FlowDocument content) => Containers(content).Select(c => c.Child).OfType<NoteMark>();

    /// <summary>
    /// Containers whose NoteReference / NoteMark child WPF's undo replaced by a placeholder (see NoteReferenceContainer);
    /// Repair puts real ones back (callers switch the undo manager off around it).
    /// </summary>
    public static List<InlineUIContainer> Broken(FlowDocument doc) =>
        Containers(doc).Where(c => GetNoteKey(c) != null && c.Child is not NoteReference || GetIsMark(c) && c.Child is not NoteMark).ToList();

    public static void Repair(IEnumerable<InlineUIContainer> broken)
    {
        foreach (var c in broken)
        {
            var size = c.FontSize;
            if (GetNoteKey(c) is string key)
            {
                var note = NoteInfo.FromKey(key);
                c.Child = ReferenceElement(note, note?.ReferenceXml, c.FontFamily, size, c.Foreground);
            }
            else c.Child = MarkElement(null, c.FontFamily, size, c.Foreground);
        }
    }

    /// <summary>Body references in document order.</summary>
    public static List<(NoteReference Ref, InlineUIContainer Container)> Scan(FlowDocument doc)
    {
        var list = new List<(NoteReference, InlineUIContainer)>();
        foreach (var c in Containers(doc))
            if (c.Child is NoteReference r) list.Add((r, c));
        return list;
    }

    /// <summary>True when the document holds any note reference (cheap enough for paste checks).</summary>
    public static bool HasReferences(FlowDocument doc) => Containers(doc).Any(c => c.Child is NoteReference);

    #endregion

    #region Numbering and bookkeeping

    /// <summary>Result of Renumber: referenced notes in reference order and their labels.</summary>
    public sealed class NoteState
    {
        public List<(NoteReference Ref, InlineUIContainer Container)> References = new();
        public List<NoteInfo> Footnotes = new();
        public List<NoteInfo> Endnotes = new();
        public Dictionary<NoteInfo, string> Labels = new();
        public Dictionary<NoteInfo, InlineUIContainer> ReferenceOf = new();
        public bool ModelChanged;
    }

    /// <summary>
    /// Walks the body references: adopts notes missing from the review lists, gives a second reference to the same note
    /// its own copy, numbers the notes and updates the labels of references and marks.
    /// </summary>
    public static NoteState Renumber(FlowDocument body, DocumentReview review)
    {
        var state = new NoteState { References = Scan(body) };
        int fn = 0, en = 0;
        foreach (var (r, c) in state.References)
        {
            var note = r.Note;
            if (note == null) { r.Label = ""; continue; }
            if (state.ReferenceOf.ContainsKey(note))
            {
                // A pasted copy of a reference: it gets its own note (Word copies the note with the reference).
                var copy = CopyNote(note);
                copy.CustomMark = note.CustomMark;
                r.Retarget(copy);
                note = copy;
            }
            var list = note.Kind == NoteKind.Footnote ? review.Footnotes : review.Endnotes;
            if (!list.Contains(note))
            {
                list.Add(note);
                review.IsDirty = true;
                state.ModelChanged = true;
            }
            state.ReferenceOf[note] = c;
            string label;
            if (note.CustomMark) label = "";
            else if (note.Kind == NoteKind.Footnote) label = FormatNumber(++fn, review.FootnoteNumbering);
            else label = FormatNumber(++en, review.EndnoteNumbering);
            (note.Kind == NoteKind.Footnote ? state.Footnotes : state.Endnotes).Add(note);
            state.Labels[note] = label;
            r.Label = label;
            foreach (var m in Marks(note.Content)) m.Label = label;
        }
        return state;
    }

    /// <summary>Plain text of a note (for the reference tooltip).</summary>
    public static string TooltipText(NoteInfo note)
    {
        if (note?.Content == null) return "Note";
        var text = string.Join("\n", DocHelpers.AllParagraphs(note.Content.Blocks)
            .Select(p => new TextRange(p.ContentStart, p.ContentEnd).Text.Trim()).Where(s => s.Length > 0));
        return text.Length > 0 ? text : note.Kind == NoteKind.Footnote ? "Footnote" : "Endnote";
    }

    #endregion
}
