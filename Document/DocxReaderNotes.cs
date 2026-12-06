using System.Windows.Documents;
using System.Windows.Media;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace OpenPage.Document;

// DocxReader: footnotes and endnotes (model: Review.cs, helpers: NoteOps.cs).
public partial class DocxReader
{
    private readonly Dictionary<string, NoteInfo> _footnoteById = new();
    private readonly Dictionary<string, NoteInfo> _endnoteById = new();
    private NoteKind? _inNote; // converting the content of a note (footnoteRef / endnoteRef become NoteMarks)

    /// <summary>The review model filled while loading (notes; other Phase 4 readers may add to it).</summary>
    private DocumentReview ReviewForLoad() => _review; // shared with comments (DocxReader.cs)

    /// <summary>Converts footnotes.xml / endnotes.xml (separator notes are left to the writer) and the number formats.</summary>
    private void ReadNotes(W.Body body)
    {
        var review = ReviewForLoad();
        try
        {
            review.FootnoteNumbering = Numbering(body, "footnotePr", NoteNumbering.FootnoteDefault);
            review.EndnoteNumbering = Numbering(body, "endnotePr", NoteNumbering.EndnoteDefault);
        }
        catch
        {
            // Defaults.
        }
        ReadNotePart(_main.FootnotesPart, _main.FootnotesPart?.Footnotes?.Elements<W.Footnote>(), NoteKind.Footnote, _footnoteById, review.Footnotes);
        ReadNotePart(_main.EndnotesPart, _main.EndnotesPart?.Endnotes?.Elements<W.Endnote>(), NoteKind.Endnote, _endnoteById, review.Endnotes);
    }

    /// <summary>w:footnotePr / w:endnotePr of the last section, else of settings.xml.</summary>
    private NoteNumbering Numbering(W.Body body, string name, NoteNumbering fallback)
    {
        var sect = body?.Elements<W.SectionProperties>().LastOrDefault();
        var pr = Child(sect, name) ?? Child(_main.DocumentSettingsPart?.Settings, name);
        var fmt = Attr(Child(pr, "numFmt"), "val");
        var start = Num(Attr(Child(pr, "numStart"), "val"));
        if (fmt == null && start == null) return fallback;
        return new NoteNumbering(fmt ?? fallback.Format, start is double s ? Math.Max(0, (int)s) : fallback.Start);
    }

    private void ReadNotePart(OpenXmlPart part, IEnumerable<OpenXmlElement> notes, NoteKind kind, Dictionary<string, NoteInfo> byId, List<NoteInfo> list)
    {
        if (part == null || notes == null) return;
        foreach (var el in notes.ToList())
        {
            try
            {
                if (Attr(el, "type") is string type && type != "normal") continue; // separator, continuationSeparator, continuationNotice
                if (Attr(el, "id") is not string id || !int.TryParse(id, out var n)) continue;
                var info = new NoteInfo { Id = n, Kind = kind, OriginalXml = el.CloneNode(true).OuterXml };
                FlowDocument doc;
                try { doc = ConvertNote(part, el, kind); }
                catch { doc = NoteOps.CreateNoteDocument(kind); } // unreadable: shown empty, written back unchanged unless edited
                info.Content = doc;
                byId[id] = info;
                list.Add(info);
            }
            catch
            {
                // A broken note keeps its original XML in the part (the writer re-emits notes it doesn't know).
            }
        }
    }

    /// <summary>Converts a note's blocks with the body machinery, using the notes part's relationships.</summary>
    private FlowDocument ConvertNote(OpenXmlPart part, OpenXmlElement note, NoteKind kind)
    {
        var saved = (_part, _inHeaderFooter, _inNote, _pendingPageBreak, Fields: _fieldStack.ToList(), Counters: new Dictionary<int, int>(_listCounters));
        _part = part;
        _inHeaderFooter = false;
        _inNote = kind;
        _pendingPageBreak = false;
        _fieldStack.Clear();
        _listCounters.Clear();
        try
        {
            var doc = DocHelpers.CreateDocument();
            doc.FontFamily = new FontFamily(_defaults.Font ?? DocStyles.DefaultFont);
            doc.FontSize = Units.PtToPx(_defaults.SizePt ?? 10);
            ConvertBlocks(note.ChildElements, doc.Blocks, null);
            if (doc.Blocks.Count == 0) doc.Blocks.Add(new Paragraph());
            return doc;
        }
        finally
        {
            _part = saved._part;
            _inHeaderFooter = saved._inHeaderFooter;
            _inNote = saved._inNote;
            _pendingPageBreak = saved._pendingPageBreak;
            _fieldStack.Clear();
            _fieldStack.AddRange(saved.Fields);
            _listCounters.Clear();
            foreach (var kv in saved.Counters) _listCounters[kv.Key] = kv.Value;
        }
    }

    /// <summary>A body w:footnoteReference / w:endnoteReference: a NoteReference bound to its NoteInfo.</summary>
    private Inline NoteReferenceInline(string xml, OpenXmlElement reference, Fmt fmt)
    {
        var endnote = reference.LocalName == "endnoteReference";
        var id = Attr(reference, "id");
        var note = id == null || _inNote != null || _inHeaderFooter ? null : (endnote ? _endnoteById : _footnoteById).GetValueOrDefault(id);
        if (note == null) return NoteOpaque(xml, reference, fmt); // unknown note: kept as before (opaque superscript)
        if (Attr(reference, "customMarkFollows") is "1" or "true" or "on") note.CustomMark = true;
        note.ReferenceXml ??= xml;
        var label = note.CustomMark ? "" : NoteOps.FormatNumber(endnote ? ++_endnoteNo : ++_footnoteNo,
                                                                 endnote ? ReviewForLoad().EndnoteNumbering : ReviewForLoad().FootnoteNumbering);
        var inline = NoteOps.CreateReference(note, xml, new FontFamily(fmt.Font ?? DocStyles.DefaultFont),
                                             Units.PtToPx(fmt.SizePt ?? 10), new SolidColorBrush(fmt.Color ?? Colors.Black));
        ((NoteReference)inline.Child).Label = label;
        foreach (var m in NoteOps.Marks(note.Content)) m.Label = label;
        return inline;
    }

    /// <summary>w:footnoteRef / w:endnoteRef inside a note: the note's number mark.</summary>
    private Inline NoteMarkInline(string xml, Fmt fmt)
    {
        if (_inNote == null) return HiddenOpaque(xml);
        return NoteOps.CreateMark(xml, new FontFamily(fmt.Font ?? DocStyles.DefaultFont), Units.PtToPx(fmt.SizePt ?? 10),
                                  new SolidColorBrush(fmt.Color ?? Colors.Black));
    }
}
