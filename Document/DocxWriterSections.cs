using System.Text.RegularExpressions;
using System.Windows.Documents;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace OpenPage.Document;

/*
 * DocxWriter: sections (w:sectPr), header/footer parts and PAGE / NUMPAGES fields (model: Sections.cs).
 *
 *  - Every section-ending paragraph gets the w:sectPr of its SectionInfo, the body gets DocumentSections.Final's
 *    (with the display page setup). Preserve mode starts from SectionInfo.OriginalXml and only rewrites what differs from
 *    it (page size/margins, w:type, w:titlePg, w:pgNumType/@w:start, header/footer distances and references), so
 *    columns, borders, line numbering etc. stay verbatim. Sections created here are built from the model.
 *  - Header/footer parts: preserve mode leaves untouched (!IsDirty) parts alone, replaces the content of dirty ones
 *    (with the part as relationship context for pictures and links) and creates parts for new content. References no
 *    longer used by any section are removed, together with their part.
 */
public partial class DocxWriter
{
    private DocumentSections _sections;
    private Dictionary<Paragraph, SectionInfo> _sectionEnds = new();
    private int _tableDepth;
    private readonly Dictionary<(HeaderFooterContent, HeaderFooterKind), string> _hfIds = new();
    private OpenXmlElement _nsRoot; // root element whose namespace declarations parsed fragments can rely on

    private const string RelNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    /// <summary>Sections in document order; fills _sectionEnds (paragraph → the section it ends).</summary>
    private List<SectionInfo> PrepareSections(DocumentSections sections, FlowDocument doc, bool includeFinal)
    {
        var ordered = sections.Enumerate(doc);
        _sectionEnds = ordered.Where(s => s.End != null).ToDictionary(s => s.End, s => s.Section);
        return ordered.Where(s => includeFinal || s.End != null).Select(s => s.Section).ToList();
    }

    private static W.SectionMarkValues SectionMark(SectionStart start) => start switch
    {
        SectionStart.Continuous => W.SectionMarkValues.Continuous,
        SectionStart.EvenPage => W.SectionMarkValues.EvenPage,
        SectionStart.OddPage => W.SectionMarkValues.OddPage,
        _ => W.SectionMarkValues.NextPage,
    };

    private static W.HeaderFooterValues RefType(HeaderFooterType t) => t switch
    {
        HeaderFooterType.First => W.HeaderFooterValues.First,
        HeaderFooterType.Even => W.HeaderFooterValues.Even,
        _ => W.HeaderFooterValues.Default,
    };

    /// <summary>The section's w:headerReference / w:footerReference elements (headers first), from its HeadersFooters.</summary>
    private IEnumerable<OpenXmlElement> References(SectionInfo s)
    {
        foreach (var kind in new[] { HeaderFooterKind.Header, HeaderFooterKind.Footer })
        {
            foreach (var type in new[] { HeaderFooterType.Default, HeaderFooterType.First, HeaderFooterType.Even })
            {
                if (!s.HeadersFooters.TryGetValue((kind, type), out var c) || c == null || !_hfIds.TryGetValue((c, kind), out var id)) continue;
                yield return kind == HeaderFooterKind.Header
                    ? new W.HeaderReference { Type = RefType(type), Id = id }
                    : new W.FooterReference { Type = RefType(type), Id = id };
            }
        }
    }

    /// <summary>The w:sectPr for a section: the original one updated (preserve mode), or one built from the model.</summary>
    private W.SectionProperties SectionXml(SectionInfo s, PageSetup page)
    {
        if (_preserve && s.OriginalXml != null)
        {
            try
            {
                if (Parsed(FragKind.SectPr, s.OriginalXml).FirstOrDefault() is W.SectionProperties original)
                    return PreservedSection(original, s, page);
            }
            catch (Exception ex) { System.Diagnostics.Trace.WriteLine("DocxWriter: section fallback: " + ex.Message); }
        }
        return BuildSection(s, page);
    }

    #region Header and footer parts

    /// <summary>Gives every header/footer used by the sections a relationship id, writing or creating parts as needed.</summary>
    private void PrepareHeadersFooters(IEnumerable<SectionInfo> sections)
    {
        foreach (var s in sections)
        {
            foreach (var ((kind, _), c) in s.HeadersFooters)
            {
                if (c?.Document == null || _hfIds.ContainsKey((c, kind))) continue;
                try
                {
                    OpenXmlPart existing = null;
                    if (_preserve && c.RelationshipId != null)
                    {
                        _main.TryGetPartById(c.RelationshipId, out existing);
                        if (existing is not (HeaderPart or FooterPart) || existing is HeaderPart != (kind == HeaderFooterKind.Header)) existing = null;
                    }
                    if (existing != null)
                    {
                        if (c.IsDirty) WritePartContent(existing, c.Document, kind, fresh: false);
                        _hfIds[(c, kind)] = c.RelationshipId;
                    }
                    else
                    {
                        OpenXmlPart part = kind == HeaderFooterKind.Header ? _main.AddNewPart<HeaderPart>() : _main.AddNewPart<FooterPart>();
                        WritePartContent(part, c.Document, kind, fresh: true);
                        _hfIds[(c, kind)] = _main.GetIdOfPart(part);
                    }
                }
                catch (Exception ex)
                {
                    // An unwritable header must not make the document unsaveable; an untouched original keeps its reference.
                    System.Diagnostics.Trace.WriteLine("DocxWriter: header/footer skipped: " + ex.Message);
                    if (_preserve && c.RelationshipId != null && !c.IsDirty) _hfIds[(c, kind)] = c.RelationshipId;
                }
            }
        }
    }

    /// <summary>Writes a header/footer document into its part (fresh = a new part; otherwise the content is replaced).</summary>
    private void WritePartContent(OpenXmlPart part, FlowDocument doc, HeaderFooterKind kind, bool fresh)
    {
        var saved = (_part, _nsRoot, _tableDepth, _sectionEnds);
        _part = part;
        _tableDepth = 0;
        _sectionEnds = new Dictionary<Paragraph, SectionInfo>();
        try
        {
            OpenXmlPartRootElement root;
            if (fresh)
            {
                root = kind == HeaderFooterKind.Header ? new W.Header() : new W.Footer();
                foreach (Match m in Regex.Matches(FragmentNs, "xmlns:(\\w+)=\"([^\"]+)\""))
                    root.AddNamespaceDeclaration(m.Groups[1].Value, m.Groups[2].Value);
            }
            else
            {
                root = part.RootElement;
                root.RemoveAllChildren();
            }
            _nsRoot = root;
            if (_preserve)
            {
                var fragments = new List<(FragKind, string)>();
                CollectFragments(doc.Blocks, fragments);
                LoadFragments(fragments);
            }
            foreach (var el in WriteBlocks(doc.Blocks)) root.Append(el);
            if (!root.HasChildren) root.Append(new W.Paragraph());

            if (fresh)
            {
                if (root is W.Header h) ((HeaderPart)part).Header = h;
                else ((FooterPart)part).Footer = (W.Footer)root;
            }
            root.Save();
            if (!fresh) RemoveUnusedPartRelationships(part, root);
        }
        finally
        {
            (_part, _nsRoot, _tableDepth, _sectionEnds) = saved;
        }
    }

    /// <summary>Drops pictures and hyperlink targets a rewritten header/footer no longer references.</summary>
    private static void RemoveUnusedPartRelationships(OpenXmlPart part, OpenXmlElement root)
    {
        var used = new HashSet<string>(root.Descendants().SelectMany(e => e.GetAttributes()).Where(a => a.NamespaceUri == RelNs).Select(a => a.Value));
        foreach (var rel in part.HyperlinkRelationships.Where(r => !used.Contains(r.Id)).ToList())
            part.DeleteReferenceRelationship(rel);
        foreach (var pair in part.Parts.Where(p => p.OpenXmlPart is ImagePart && !used.Contains(p.RelationshipId)).ToList())
            part.DeletePart(pair.RelationshipId);
    }

    /// <summary>True when every r:id-style attribute of the element resolves in the part being written.</summary>
    private bool RelationshipsResolve(OpenXmlElement el)
    {
        foreach (var a in el.Descendants().Prepend(el).SelectMany(e => e.GetAttributes()).Where(a => a.NamespaceUri == RelNs))
        {
            var id = a.Value;
            if (_part.Parts.Any(p => p.RelationshipId == id) || _part.HyperlinkRelationships.Any(r => r.Id == id) ||
                _part.ExternalRelationships.Any(r => r.Id == id) || _part.DataPartReferenceRelationships.Any(r => r.Id == id))
                continue;
            return false;
        }
        return true;
    }

    /// <summary>Relationship ids of header/footer references in a body.</summary>
    private static HashSet<string> ReferenceIds(OpenXmlElement body) => new(
        body.Descendants().Where(e => e is W.HeaderReference or W.FooterReference)
            .Select(e => ((W.HeaderFooterReferenceType)e).Id?.Value).Where(id => id != null));

    /// <summary>Deletes header/footer parts that sections referenced originally but no longer do.</summary>
    private void RemoveUnusedHeaderParts(HashSet<string> before, HashSet<string> after)
    {
        foreach (var id in before.Except(after))
        {
            if (_main.TryGetPartById(id, out var part) && part is HeaderPart or FooterPart) _main.DeletePart(id);
        }
    }

    /// <summary>w:evenAndOddHeaders in settings.xml (preserve mode; only called when the flag was changed).</summary>
    private void UpdateSettings(bool evenAndOdd)
    {
        var part = _main.DocumentSettingsPart;
        if (part == null)
        {
            if (!evenAndOdd) return;
            part = _main.AddNewPart<DocumentSettingsPart>();
            part.Settings = new W.Settings(new W.EvenAndOddHeaders());
            part.Settings.Save();
            return;
        }
        var settings = ReadXml(part) != null ? part.Settings : null;
        if (settings == null) part.Settings = settings = new W.Settings();
        var current = settings.GetFirstChild<W.EvenAndOddHeaders>() is W.EvenAndOddHeaders e && (e.Val == null || e.Val.Value);
        if (current == evenAndOdd) return;
        Put(settings, evenAndOdd ? new W.EvenAndOddHeaders() : null);
        settings.Save();
    }

    #endregion

    #region Fields

    private static readonly Regex FieldInstruction = new("w:instr=\"([^\"]*)\"|<w:instrText[^>]*>([^<]*)</w:instrText>");

    /// <summary>A PAGE / NUMPAGES field run: the original field when unchanged (preserve mode), else a complex field.</summary>
    private void WriteField(Run run, string code, OpenXmlCompositeElement target, ParaStyle style, bool inLink)
    {
        if (_preserve && DocumentSections.GetFieldXml(run) is string xml && Ooxml.GetSnapshot(run) is RunSnapshot snap &&
            Ooxml.CaptureRun(run) == snap &&
            DocumentSections.PageFieldCode(string.Concat(FieldInstruction.Matches(xml).Select(m => m.Groups[1].Value + m.Groups[2].Value))) == code)
        {
            var count = target.ChildElements.Count;
            AppendOpaque(target, xml);
            if (target.ChildElements.Count > count) return;
        }

        W.RunProperties rp = null;
        if (!(_preserve && Ooxml.GetSnapshot(run) is RunSnapshot s && TryPreservedRunProps(run, s, out rp)))
            rp = BuildRunProps(run, style, inLink);
        W.Run R(OpenXmlElement content)
        {
            var r = new W.Run();
            if (rp is { HasChildren: true }) r.Append(rp.CloneNode(true));
            r.Append(content);
            return r;
        }
        target.Append(R(new W.FieldChar { FieldCharType = W.FieldCharValues.Begin }));
        target.Append(R(new W.FieldCode($" {code} \\* MERGEFORMAT ") { Space = SpaceProcessingModeValues.Preserve }));
        target.Append(R(new W.FieldChar { FieldCharType = W.FieldCharValues.Separate }));
        target.Append(R(new W.Text(string.IsNullOrEmpty(run.Text) ? "1" : run.Text) { Space = SpaceProcessingModeValues.Preserve }));
        target.Append(R(new W.FieldChar { FieldCharType = W.FieldCharValues.End }));
    }

    #endregion
}
