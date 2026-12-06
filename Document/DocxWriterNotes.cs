using System.IO;
using System.Text.RegularExpressions;
using System.Windows.Documents;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace OpenPage.Document;

/*
 * DocxWriter: footnotes and endnotes (model: Review.cs).
 *
 *  - Body: a NoteReference becomes a run with w:footnoteReference / w:endnoteReference (preserve mode re-emits the
 *    original run while it still points at the same id). A NoteMark inside a note becomes the w:footnoteRef run.
 *  - Notes parts: the notes written are exactly the ones referenced from the final body (references deleted in the
 *    editor drop their note). Preserve mode leaves footnotes.xml / endnotes.xml byte-identical unless a referenced
 *    note is dirty or new or the set of referenced notes changed; then the part is regenerated: separator notes
 *    (w:type) and unchanged notes are copied verbatim from the original part, dirty/new notes are written from their
 *    FlowDocument (the part is the relationship context for pictures and links). New files get Word's standard
 *    separator (-1) and continuation separator (0) notes, and the Footnote Text / Footnote Reference styles (and the
 *    endnote ones) are added when missing.
 */
public partial class DocxWriter
{
    private NoteKind? _writingNote; // kind of the note whose content is being written (NoteMark → w:footnoteRef)
    private readonly Dictionary<NoteKind, List<(NoteInfo Note, int Id)>> _notesWritten = new()
    {
        [NoteKind.Footnote] = new(), [NoteKind.Endnote] = new(),
    };
    private readonly Dictionary<NoteKind, HashSet<int>> _noteIdsUsed = new() { [NoteKind.Footnote] = new(), [NoteKind.Endnote] = new() };
    private readonly HashSet<string> _noteStylesNeeded = new();
    private readonly Dictionary<NoteKind, OriginalNotes> _origNotes = new();

    private sealed class OriginalNotes
    {
        public XElement Root;
        public readonly List<XElement> Special = new();            // separator / continuationSeparator / continuationNotice
        public readonly Dictionary<int, XElement> ById = new();    // normal notes
    }

    private static readonly Regex NoteRefId = new("<w:(footnote|endnote)Reference\\b[^>]*\\bw:id=\"(-?\\d+)\"");

    /// <summary>Before the body is written: reads the original notes parts and gives new notes unique ids.</summary>
    private void PrepareNotes()
    {
        if (_preserve)
        {
            ReadOriginalNotes(NoteKind.Footnote, _main.FootnotesPart);
            ReadOriginalNotes(NoteKind.Endnote, _main.EndnotesPart);
        }
        if (_review == null) return;
        foreach (var (kind, list) in new[] { (NoteKind.Footnote, _review.Footnotes), (NoteKind.Endnote, _review.Endnotes) })
        {
            var used = _noteIdsUsed[kind];
            used.Add(-1);
            used.Add(0);
            if (_origNotes.TryGetValue(kind, out var orig)) used.UnionWith(orig.ById.Keys);
            var seen = new HashSet<int>();
            foreach (var n in list.Where(n => n.Id > 0 && n.OriginalXml != null)) { seen.Add(n.Id); used.Add(n.Id); }
            foreach (var n in list)
            {
                if (n.OriginalXml != null && n.Id > 0) continue;
                if (n.Id > 0 && !used.Contains(n.Id) && seen.Add(n.Id)) { used.Add(n.Id); continue; }
                n.Id = NewNoteId(kind);
                seen.Add(n.Id);
            }
        }
    }

    private int NewNoteId(NoteKind kind)
    {
        var used = _noteIdsUsed[kind];
        var id = Math.Max(1, used.DefaultIfEmpty(0).Max() + 1);
        used.Add(id);
        return id;
    }

    private void ReadOriginalNotes(NoteKind kind, OpenXmlPart part)
    {
        if (part == null || ReadXml(part)?.Root is not XElement root) return;
        XNamespace w = WNs;
        var orig = new OriginalNotes { Root = root };
        foreach (var el in root.Elements())
        {
            var type = (string)el.Attribute(w + "type");
            if (type != null && type != "normal") orig.Special.Add(el);
            else if (int.TryParse((string)el.Attribute(w + "id"), out var id)) orig.ById[id] = el;
        }
        _origNotes[kind] = orig;
    }

    /// <summary>A NoteReference (body) or NoteMark (inside a note) inline.</summary>
    private void WriteNoteInline(InlineUIContainer container, OpenXmlCompositeElement target)
    {
        var child = container.Child switch
        {
            null or NoteReference or NoteMark => container.Child,
            _ => NoteOps.GetNoteKey(container) != null ? new NoteReference(null) : new NoteMark(), // undo placeholder (see NoteOps)
        };
        switch (child)
        {
            case NoteReference r:
                if (_part != _main || _writingNote != null) return; // references only live in the body
                var note = r.Note ?? NoteInfo.FromKey(NoteOps.GetNoteKey(container));
                if (note == null)
                {
                    if (_preserve && r.Xml != null) AppendOpaque(target, r.Xml);
                    return;
                }
                var written = _notesWritten[note.Kind];
                if (written.Any(x => ReferenceEquals(x.Note, note)))
                {
                    // Two references to one note (pasted copy not yet split by the editor): the second gets its own note.
                    note = new NoteInfo { Kind = note.Kind, Content = note.Content, CustomMark = note.CustomMark, IsDirty = true };
                    note.Id = NewNoteId(note.Kind);
                }
                if (note.Id <= 0) note.Id = NewNoteId(note.Kind);
                written.Add((note, note.Id));
                var xml = (r.Note == note ? r.Xml : null) ?? note.ReferenceXml;
                if (_preserve && xml != null && NoteRefId.Match(xml) is { Success: true } m && m.Groups[2].Value == note.Id.ToString()
                    && (m.Groups[1].Value == "endnote") == (note.Kind == NoteKind.Endnote))
                {
                    var count = target.ChildElements.Count;
                    AppendOpaque(target, xml);
                    if (target.ChildElements.Count > count) return;
                }
                var run = new W.Run(NoteRunProps(note.Kind));
                if (note.Kind == NoteKind.Footnote)
                    run.Append(new W.FootnoteReference { Id = note.Id, CustomMarkFollows = note.CustomMark ? true : null });
                else
                    run.Append(new W.EndnoteReference { Id = note.Id, CustomMarkFollows = note.CustomMark ? true : null });
                target.Append(run);
                break;
            case NoteMark mark:
                if (_writingNote is not NoteKind kind) return;
                if (_preserve && mark.Xml != null && mark.Xml.Contains(kind == NoteKind.Footnote ? "footnoteRef" : "endnoteRef"))
                {
                    var count = target.ChildElements.Count;
                    AppendOpaque(target, mark.Xml);
                    if (target.ChildElements.Count > count) return;
                }
                var markRun = new W.Run(NoteRunProps(kind));
                markRun.Append(kind == NoteKind.Footnote ? new W.FootnoteReferenceMark() : new W.EndnoteReferenceMark());
                target.Append(markRun);
                break;
        }
    }

    private W.RunProperties NoteRunProps(NoteKind kind)
    {
        var style = NoteOps.ReferenceStyleId(kind);
        _noteStylesNeeded.Add(style);
        return new W.RunProperties(new W.RunStyle { Val = style });
    }

    /// <summary>After the body is complete: writes/creates the notes parts that need it and adds missing note styles.</summary>
    private void FinishNotes(W.Body body)
    {
        foreach (var kind in new[] { NoteKind.Footnote, NoteKind.Endnote })
        {
            try { WriteNotesPart(kind, body); }
            catch (Exception ex) { System.Diagnostics.Trace.WriteLine($"DocxWriter: {kind} part left as it was: " + ex.Message); }
        }
        try { EnsureNoteStyles(); }
        catch (Exception ex) { System.Diagnostics.Trace.WriteLine("DocxWriter: note styles skipped: " + ex.Message); }
    }

    private void WriteNotesPart(NoteKind kind, W.Body body)
    {
        bool foot = kind == NoteKind.Footnote;
        // Every reference in the final body counts, including ones inside content kept verbatim (e.g. a tracked deletion).
        var referenced = (foot ? body.Descendants<W.FootnoteReference>().Select(r => r.Id?.Value)
                               : body.Descendants<W.EndnoteReference>().Select(r => r.Id?.Value))
            .Where(id => id != null).Select(id => (int)id.Value).Distinct().ToList();
        var written = _notesWritten[kind].GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.First().Note);
        _origNotes.TryGetValue(kind, out var orig);
        OpenXmlPart part = foot ? _main.FootnotesPart : _main.EndnotesPart;

        if (_preserve && part != null && orig != null)
        {
            var before = orig.ById.Keys.ToHashSet();
            bool changed = !before.SetEquals(referenced)
                           || referenced.Any(id => written.TryGetValue(id, out var n) && (n.IsDirty || n.OriginalXml == null));
            if (!changed) return; // untouched: byte-identical
        }
        else if (referenced.Count == 0) return;

        bool fresh = part == null;
        if (fresh) part = foot ? _main.AddNewPart<FootnotesPart>() : _main.AddNewPart<EndnotesPart>();

        var name = foot ? "footnote" : "endnote";
        var sb = new System.Text.StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        if (!fresh && orig?.Root != null)
        {
            sb.Append("<w:").Append(name).Append('s');
            foreach (var a in orig.Root.Attributes())
            {
                var prefix = a.IsNamespaceDeclaration ? (a.Name.Namespace == XNamespace.None ? "xmlns" : "xmlns:" + a.Name.LocalName)
                           : a.Name.Namespace == XNamespace.None ? a.Name.LocalName
                           : (orig.Root.GetPrefixOfNamespace(a.Name.Namespace) is string p ? p + ":" : "") + a.Name.LocalName;
                sb.Append(' ').Append(prefix).Append("=\"").Append(System.Security.SecurityElement.Escape(a.Value)).Append('"');
            }
            if (orig.Root.GetPrefixOfNamespace(WNs) != "w") sb.Append(" xmlns:w=\"").Append(WNs).Append('"');
            sb.Append('>');
            foreach (var el in orig.Special) sb.Append(el.ToString(SaveOptions.DisableFormatting));
        }
        else
        {
            sb.Append("<w:").Append(name).Append("s ").Append(FragmentNs).Append('>');
            var spacing = "<w:pPr><w:spacing w:after=\"0\" w:line=\"240\" w:lineRule=\"auto\"/></w:pPr>";
            sb.Append($"<w:{name} w:type=\"separator\" w:id=\"-1\"><w:p>{spacing}<w:r><w:separator/></w:r></w:p></w:{name}>");
            sb.Append($"<w:{name} w:type=\"continuationSeparator\" w:id=\"0\"><w:p>{spacing}<w:r><w:continuationSeparator/></w:r></w:p></w:{name}>");
        }

        foreach (var id in referenced)
        {
            written.TryGetValue(id, out var note);
            XElement original = null;
            orig?.ById.TryGetValue(id, out original);
            if (note != null && !note.IsDirty && note.OriginalXml != null && original != null)
                sb.Append(original.ToString(SaveOptions.DisableFormatting));
            else if (note?.Content != null)
                sb.Append(NoteXml(note, id, part));
            else if (original != null)
                sb.Append(original.ToString(SaveOptions.DisableFormatting));
            else if (note?.OriginalXml != null)
                sb.Append(note.OriginalXml);
            else
                sb.Append($"<w:{name} w:id=\"{id}\"><w:p/></w:{name}>"); // a reference must find its note
        }
        sb.Append("</w:").Append(name).Append("s>");

        var xml = sb.ToString();
        using (var s = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(xml))) part.FeedData(s);
        if (!fresh) RemoveUnusedNoteRelationships(part, xml);
    }

    /// <summary>A note written from its FlowDocument (w:footnote / w:endnote with the given id).</summary>
    private string NoteXml(NoteInfo note, int id, OpenXmlPart part)
    {
        var saved = (_part, _nsRoot, _tableDepth, _sectionEnds, _writingNote);
        _part = part;
        _nsRoot = new W.Footnotes(); // declares nothing: fragments keep their own namespace declarations
        _tableDepth = 0;
        _sectionEnds = new Dictionary<System.Windows.Documents.Paragraph, SectionInfo>();
        _writingNote = note.Kind;
        try
        {
            OpenXmlCompositeElement el = note.Kind == NoteKind.Footnote ? new W.Footnote { Id = id } : new W.Endnote { Id = id };
            if (_preserve)
            {
                var fragments = new List<(FragKind, string)>();
                CollectFragments(note.Content.Blocks, fragments);
                LoadFragments(fragments);
            }
            foreach (var b in WriteBlocks(note.Content.Blocks)) el.Append(b);
            if (!el.Elements<W.Paragraph>().Any() && !el.Elements<W.Table>().Any()) el.Append(new W.Paragraph());
            if (el.LastChild is W.Table) el.Append(new W.Paragraph());
            if (note.OriginalXml == null)
            {
                // Created here: its paragraphs use Footnote Text / Endnote Text like Word's.
                var style = NoteOps.StyleId(note.Kind);
                foreach (var p in el.Elements<W.Paragraph>())
                {
                    var pPr = p.ParagraphProperties;
                    if (pPr?.ParagraphStyleId != null) continue;
                    if (pPr == null) p.PrependChild(pPr = new W.ParagraphProperties());
                    pPr.ParagraphStyleId = new W.ParagraphStyleId { Val = style };
                    _noteStylesNeeded.Add(style);
                }
            }
            return el.OuterXml;
        }
        finally
        {
            (_part, _nsRoot, _tableDepth, _sectionEnds, _writingNote) = saved;
        }
    }

    /// <summary>Drops pictures and hyperlink targets a regenerated notes part no longer references.</summary>
    private static void RemoveUnusedNoteRelationships(OpenXmlPart part, string xml)
    {
        HashSet<string> used;
        try
        {
            used = SafeXml.Parse(xml).Descendants().SelectMany(e => e.Attributes())
                .Where(a => a.Name.NamespaceName == RelNs).Select(a => a.Value).ToHashSet();
        }
        catch (System.Xml.XmlException) { return; }
        foreach (var rel in part.HyperlinkRelationships.Where(r => !used.Contains(r.Id)).ToList())
            part.DeleteReferenceRelationship(rel);
        foreach (var pair in part.Parts.Where(p => p.OpenXmlPart is ImagePart && !used.Contains(p.RelationshipId)).ToList())
            part.DeletePart(pair.RelationshipId);
    }

    /// <summary>Adds Footnote Text / Footnote Reference (and endnote) styles the written notes use but the package lacks.</summary>
    private void EnsureNoteStyles()
    {
        if (_noteStylesNeeded.Count == 0) return;
        var part = _main.StyleDefinitionsPart ?? _main.AddNewPart<StyleDefinitionsPart>();
        var styles = part.Styles ??= new W.Styles();
        var existing = styles.Elements<W.Style>().Select(s => s.StyleId?.Value).Where(id => id != null).ToHashSet();
        bool added = false;
        foreach (var id in _noteStylesNeeded.OrderBy(x => x))
        {
            if (existing.Contains(id) || _pkgStyles.ContainsKey(id)) continue;
            var foot = id.StartsWith("Footnote");
            var what = foot ? "footnote" : "endnote";
            W.Style style;
            if (id.EndsWith("Text"))
            {
                style = new W.Style(
                    new W.StyleName { Val = what + " text" },
                    new W.BasedOn { Val = "Normal" },
                    new W.UIPriority { Val = 99 },
                    new W.SemiHidden(),
                    new W.UnhideWhenUsed(),
                    new W.StyleParagraphProperties(new W.SpacingBetweenLines { After = "0", Line = "240", LineRule = W.LineSpacingRuleValues.Auto }),
                    new W.StyleRunProperties(new W.FontSize { Val = "20" }, new W.FontSizeComplexScript { Val = "20" }))
                { Type = W.StyleValues.Paragraph, StyleId = id };
            }
            else
            {
                style = new W.Style(
                    new W.StyleName { Val = what + " reference" },
                    new W.UIPriority { Val = 99 },
                    new W.SemiHidden(),
                    new W.UnhideWhenUsed(),
                    new W.StyleRunProperties(new W.VerticalTextAlignment { Val = W.VerticalPositionValues.Superscript }))
                { Type = W.StyleValues.Character, StyleId = id };
            }
            if (!existing.Contains("Normal") && !_pkgStyles.ContainsKey("Normal")) style.BasedOn = null;
            styles.Append(style);
            existing.Add(id);
            added = true;
        }
        if (added) styles.Save();
    }
}
