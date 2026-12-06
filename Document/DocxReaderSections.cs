using System.Text;
using System.Windows.Documents;
using System.Windows.Media;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace OpenPage.Document;

// DocxReader: sections (w:sectPr), headers/footers and their PAGE / NUMPAGES fields (see Sections.cs).
public partial class DocxReader
{
    private DocumentSections _sections;

    /// <summary>Every section's w:sectPr element → its SectionInfo and how the FOLLOWING section starts (for the break label).</summary>
    private readonly Dictionary<OpenXmlElement, (SectionInfo Info, SectionStart NextStart)> _sectionByElement = new();

    /// <summary>One HeaderFooterContent per relationship id, shared by every section that references the part.</summary>
    private readonly Dictionary<string, HeaderFooterContent> _headersFooters = new();

    private bool _inHeaderFooter;

    /// <summary>Builds a SectionInfo for every sectPr (headers/footers included); body-level is DocumentSections.Final.</summary>
    private void ReadSections(W.Body body)
    {
        try
        {
            _sections.DifferentOddEven = _main.DocumentSettingsPart?.Settings?.GetFirstChild<W.EvenAndOddHeaders>() is W.EvenAndOddHeaders eo && OnOff(eo);
        }
        catch
        {
            // An unreadable settings part only loses the even/odd flag.
        }

        var final = body.Elements<W.SectionProperties>().LastOrDefault();
        var ordered = new List<(W.SectionProperties Element, SectionInfo Info)>();
        foreach (var sect in body.Descendants<W.SectionProperties>())
        {
            if (sect != final && sect.Parent is not W.ParagraphProperties) continue;
            SectionInfo info;
            if (sect == final) info = _sections.Final; // Page was read by Convert (same instance as this.Page)
            else
            {
                info = new SectionInfo { Page = new PageSetup() };
                ReadSection(sect, info.Page);
            }
            FillSection(info, sect);
            ordered.Add((sect, info));
        }
        for (int i = 0; i < ordered.Count; i++)
        {
            var next = i + 1 < ordered.Count ? ordered[i + 1].Info.Start : _sections.Final.Start;
            _sectionByElement[ordered[i].Element] = (ordered[i].Info, next);
        }
    }

    private void FillSection(SectionInfo info, W.SectionProperties sect)
    {
        info.OriginalXml = sect.CloneNode(true).OuterXml;
        info.Start = ParseStart(Attr(Child(sect, "type"), "val"));
        info.DifferentFirstPage = Child(sect, "titlePg") is OpenXmlElement title && OnOff(title);
        var mar = Child(sect, "pgMar");
        if (Num(Attr(mar, "header")) is double hd) info.HeaderDistance = Units.TwipsToPx(hd);
        if (Num(Attr(mar, "footer")) is double fd) info.FooterDistance = Units.TwipsToPx(fd);
        info.PageNumberStart = Num(Attr(Child(sect, "pgNumType"), "start")) is double start ? (int)start : null;

        foreach (var reference in sect.ChildElements.Where(c => c.LocalName is "headerReference" or "footerReference"))
        {
            var kind = reference.LocalName == "headerReference" ? HeaderFooterKind.Header : HeaderFooterKind.Footer;
            var type = Attr(reference, "type") switch { "first" => HeaderFooterType.First, "even" => HeaderFooterType.Even, _ => HeaderFooterType.Default };
            if (Attr(reference, "id") is string id && HeaderFooter(id) is HeaderFooterContent content)
                info.HeadersFooters[(kind, type)] = content;
        }
    }

    /// <summary>w:type → SectionStart ("nextColumn" has no equivalent and reads as continuous; it is kept on save).</summary>
    internal static SectionStart ParseStart(string type) => type switch
    {
        "continuous" or "nextColumn" => SectionStart.Continuous,
        "evenPage" => SectionStart.EvenPage,
        "oddPage" => SectionStart.OddPage,
        _ => SectionStart.NextPage,
    };

    private HeaderFooterContent HeaderFooter(string relId)
    {
        if (_headersFooters.TryGetValue(relId, out var cached)) return cached;
        HeaderFooterContent content = null;
        _main.TryGetPartById(relId, out var part); // a broken reference is dropped from the model (and from the file on save)
        if (part is HeaderPart or FooterPart)
        {
            FlowDocument doc;
            try { doc = ConvertPart(part); }
            catch
            {
                // Unreadable content: shown empty, but the part is kept as it is unless the user edits it.
                doc = SectionOps.CreateDefaultHeaderFooterDocument();
            }
            content = new HeaderFooterContent { Document = doc, RelationshipId = relId };
        }
        _headersFooters[relId] = content;
        return content;
    }

    /// <summary>Converts a header/footer part with the same machinery as the body, using the part's own relationships.</summary>
    private FlowDocument ConvertPart(OpenXmlPart part)
    {
        var saved = (_part, _inHeaderFooter, _pendingPageBreak, Fields: _fieldStack.ToList(), Counters: new Dictionary<int, int>(_listCounters));
        _part = part;
        _inHeaderFooter = true;
        _pendingPageBreak = false;
        _fieldStack.Clear();
        _listCounters.Clear();
        try
        {
            var doc = DocHelpers.CreateDocument();
            doc.FontFamily = new FontFamily(_defaults.Font ?? DocStyles.DefaultFont);
            doc.FontSize = Units.PtToPx(_defaults.SizePt ?? 10);
            if (part.RootElement is OpenXmlElement root) ConvertBlocks(root.ChildElements, doc.Blocks, null);
            if (doc.Blocks.Count == 0) doc.Blocks.Add(new Paragraph());
            return doc;
        }
        finally
        {
            _part = saved._part;
            _inHeaderFooter = saved._inHeaderFooter;
            _pendingPageBreak = saved._pendingPageBreak;
            _fieldStack.Clear();
            _fieldStack.AddRange(saved.Fields);
            _listCounters.Clear();
            foreach (var kv in saved.Counters) _listCounters[kv.Key] = kv.Value;
        }
    }

    #region PAGE / NUMPAGES fields

    /// <summary>
    /// A complete PAGE / NUMPAGES field starting at list[i] (a w:fldSimple, or w:r runs from fldChar begin to end) becomes
    /// one Run with DocumentSections.FieldCode; i is moved to the field's last element. False for anything else.
    /// </summary>
    private bool TryPageField(IList<OpenXmlElement> list, ref int i, Paragraph para, Fmt paraFmt, Uri link)
    {
        var el = list[i];
        if (el.LocalName == "fldSimple")
        {
            var code = DocumentSections.PageFieldCode(Attr(el, "instr"));
            if (code == null || el.Descendants().Any(d => d.LocalName is "fldChar" or "fldSimple" or "drawing" or "pict")) return false;
            var text = string.Concat(el.Descendants().Where(d => d.LocalName == "t").Select(d => d.InnerText));
            var rPr = el.ChildElements.FirstOrDefault(c => c.LocalName == "r")?.ChildElements.FirstOrDefault(c => c.LocalName == "rPr");
            AddFieldRun(para, paraFmt, link, code, rPr, text, el.CloneNode(true).OuterXml);
            return true;
        }

        if (el.LocalName != "r" || !IsBeginRun(el)) return false;
        var instr = new StringBuilder();
        var result = new StringBuilder();
        OpenXmlElement resultProps = null;
        var inResult = false;
        for (int j = i + 1; j < list.Count; j++)
        {
            var r = list[j];
            if (r.LocalName != "r") return false;
            var children = r.ChildElements.Where(c => c.LocalName is not ("rPr" or "lastRenderedPageBreak")).ToList();
            for (int k = 0; k < children.Count; k++)
            {
                var c = children[k];
                switch (c.LocalName)
                {
                    case "instrText" when !inResult:
                        instr.Append(c.InnerText);
                        break;
                    case "t" when inResult:
                        result.Append(c.InnerText);
                        resultProps ??= Child(r, "rPr");
                        break;
                    case "fldChar":
                        var type = Attr(c, "fldCharType");
                        if (type == "separate" && !inResult) { inResult = true; break; }
                        if (type != "end" || k != children.Count - 1) return false; // nested field or trailing content
                        var code = DocumentSections.PageFieldCode(instr.ToString());
                        if (code == null) return false;
                        var xml = string.Concat(list.Skip(i).Take(j - i + 1).Select(e => e.CloneNode(true).OuterXml));
                        AddFieldRun(para, paraFmt, link, code, resultProps ?? Child(el, "rPr"), result.ToString(), xml);
                        i = j;
                        return true;
                    default:
                        return false;
                }
            }
        }
        return false;
    }

    /// <summary>A w:r holding only its properties and a fldChar begin.</summary>
    private static bool IsBeginRun(OpenXmlElement r)
    {
        var content = r.ChildElements.Where(c => c.LocalName is not ("rPr" or "lastRenderedPageBreak")).ToList();
        return content.Count == 1 && content[0].LocalName == "fldChar" && Attr(content[0], "fldCharType") == "begin";
    }

    private void AddFieldRun(Paragraph para, Fmt paraFmt, Uri link, string code, OpenXmlElement rPr, string text, string xml)
    {
        var fmt = paraFmt.Clone();
        var rStyle = Attr(Child(rPr, "rStyle"), "val");
        foreach (var s in StyleChain(rStyle)) fmt.Merge(s.Run);
        ReadRunProps(rPr, fmt);
        var run = new Run(text.Length > 0 ? text : "1");
        ApplyRunFormatting(run, fmt);
        Ooxml.SetOriginalProps(run, rPr?.CloneNode(true).OuterXml);
        Ooxml.SetSnapshot(run, Ooxml.CaptureRun(run));
        DocumentSections.SetFieldCode(run, code);
        DocumentSections.SetFieldXml(run, xml);
        AddInline(para, link, run);
    }

    #endregion
}
