using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Xml;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace OpenPage.Document;

/*
 * Phase 5: writing the document's styles (StyleOps.cs) and multilevel lists (ListOps.cs).
 *
 *  - New documents: the built-in catalog (BuildStyles) plus every custom or modified style of the sheet (typed SDK elements).
 *  - Preserve mode: styles.xml is edited as TEXT. Only the w:style elements of modified styles are rewritten (each is
 *    patched: only the properties that changed are replaced), new styles are appended and deleted ones removed; every
 *    other byte of the part stays as it was. Nothing is written when no style changed.
 *  - Lists with a ListOps.Definition get an abstractNum built from it; Restart / Set Numbering Value on a list that keeps
 *    an existing w:numId becomes a new w:num of the same abstractNum with w:lvlOverride/w:startOverride; lists of one
 *    ListOps.Group share a w:num.
 */
public partial class DocxWriter
{
    private StyleSheet _sheet;
    private readonly Dictionary<int, ListDef> _groupDefs = new();
    private readonly Dictionary<int, ListDef> _numIdDefs = new();
    private Dictionary<int, int> _numAbstracts;

    /// <summary>Start of a save: the document's sheet; in preserve mode its new styles become referable.</summary>
    private void PrepareSheetStyles(FlowDocument doc)
    {
        _sheet = StyleOps.GetSheet(doc);
        if (_sheet == null || !_preserve) return;
        foreach (var s in _sheet.Styles)
            if (s.OriginalXml == null && (!s.Latent || s.Dirty) && !_pkgStyles.ContainsKey(s.Id))
                _pkgStyles[s.Id] = new StyleInfo(s.Name, s.Type, s.BasedOn, false, null);
        foreach (var id in _sheet.Deleted) _pkgStyles.Remove(id);
    }

    #region Paragraph and run hooks

    /// <summary>New documents: the paragraph's style from the sheet as a diff base (null: use the catalog).</summary>
    private ParaStyle SheetParaStyle(Paragraph p)
    {
        if (_preserve || _sheet == null || _sheet.ParagraphStyleOf(p) is not DocStyle s) return null;
        var r = _sheet.Resolve(s);
        return new ParaStyle
        {
            Id = s.IsDefault || s == _sheet.DefaultParagraph ? null : s.Id,
            Name = s.Name,
            Font = r.Font ?? DocStyles.DefaultFont,
            SizePt = r.SizePt ?? DocStyles.DefaultSizePt,
            Bold = r.Bold == true,
            Italic = r.Italic == true,
            Color = r.Color ?? Colors.Black,
            SpaceBeforePt = r.BeforePt ?? 0,
            SpaceAfterPt = r.AfterPt ?? 0,
            Alignment = r.Align ?? TextAlignment.Left,
            OutlineLevel = r.OutlineLvl ?? -1,
        };
    }

    private DocStyle CharStyleOf(TextElement el) =>
        el is Run run && StyleOps.GetCharStyle(run) is string id && _sheet?.Find(id) is DocStyle cs && cs.IsCharacter ? cs : null;

    /// <summary>Diff base of a run with a character style: the style's values count as not direct.</summary>
    private ParaStyle CharStyleBase(TextElement el, ParaStyle style)
    {
        if (CharStyleOf(el) is not DocStyle cs) return style;
        var r = _sheet.Resolve(cs);
        return new ParaStyle
        {
            Id = style.Id, Name = style.Name,
            Font = r.Font ?? style.Font, SizePt = r.SizePt ?? style.SizePt, Bold = r.Bold ?? style.Bold, Italic = r.Italic ?? style.Italic,
            Color = r.Color ?? style.Color, SpaceBeforePt = style.SpaceBeforePt, SpaceAfterPt = style.SpaceAfterPt,
            Alignment = style.Alignment, OutlineLevel = style.OutlineLevel,
        };
    }

    /// <summary>w:rStyle for a run written the normal way (null: none).</summary>
    private string CharStyleRef(TextElement el)
    {
        if (el is not Run run || StyleOps.GetCharStyle(run) is not string id) return null;
        if (_sheet != null && _sheet.Find(id) == null && !_preserve) return null;
        return StyleRef(id);
    }

    /// <summary>Preserve mode: the original w:rPr gets the run's current character style.</summary>
    private void ApplyCharStyleDiff(Run run, W.RunProperties rp)
    {
        var want = StyleOps.GetCharStyle(run);
        var have = rp.RunStyle?.Val?.Value;
        if (string.Equals(want, have, StringComparison.Ordinal)) return;
        if (want == null) rp.RunStyle = null;
        else if (StyleRef(want) is string id) rp.RunStyle = new W.RunStyle { Val = id };
    }

    #endregion

    #region Typed styles (new documents)

    /// <summary>The catalog's character styles (Strong, Emphasis...).</summary>
    private static IEnumerable<W.Style> CharacterCatalogStyles() => StyleOps.CatalogCharacterStyles().Select(TypedStyle);

    private static W.Style TypedStyle(DocStyle s)
    {
        var type = s.Type switch
        {
            "character" => W.StyleValues.Character,
            "table" => W.StyleValues.Table,
            "numbering" => W.StyleValues.Numbering,
            _ => W.StyleValues.Paragraph,
        };
        var st = new W.Style { Type = type, StyleId = s.Id };
        if (s.IsDefault) st.Default = true;
        if (s.Custom) st.CustomStyle = true;
        st.Append(new W.StyleName { Val = s.Name ?? s.Id });
        if (s.BasedOn != null) st.Append(new W.BasedOn { Val = s.BasedOn });
        if (s.Next != null) st.Append(new W.NextParagraphStyle { Val = s.Next });
        if (s.Link != null) st.Append(new W.LinkedStyle { Val = s.Link });
        if (s.UiPriority is int pr) st.Append(new W.UIPriority { Val = pr });
        if (s.SemiHidden) st.Append(new W.SemiHidden());
        if (s.UnhideWhenUsed) st.Append(new W.UnhideWhenUsed());
        if (s.QFormat) st.Append(new W.PrimaryStyle());

        var p = s.Props;
        if (type == W.StyleValues.Paragraph)
        {
            var pPr = new W.StyleParagraphProperties();
            var sp = new W.SpacingBetweenLines();
            if (p.BeforePt is double b) sp.Before = Tw(b).ToString();
            if (p.AfterPt is double a) sp.After = Tw(a).ToString();
            if (p.LineExactPt is double le) { sp.Line = Tw(le).ToString(); sp.LineRule = W.LineSpacingRuleValues.Exact; }
            else if (p.LineFactor is double lf) { sp.Line = ((int)Math.Round(240 * lf)).ToString(); sp.LineRule = W.LineSpacingRuleValues.Auto; }
            if (sp.HasAttributes) pPr.Append(sp);
            var ind = new W.Indentation();
            if (p.IndLeft is double il) ind.Left = Units.PxToTwips(il).ToString();
            if (p.IndRight is double ir) ind.Right = Units.PxToTwips(ir).ToString();
            if (p.IndFirst is double fi) { if (fi < 0) ind.Hanging = Units.PxToTwips(-fi).ToString(); else ind.FirstLine = Units.PxToTwips(fi).ToString(); }
            if (ind.HasAttributes) pPr.Append(ind);
            if (p.Align is TextAlignment al) pPr.Append(Justify(al));
            if (p.OutlineLvl is int ol) pPr.Append(new W.OutlineLevel { Val = ol });
            if (pPr.HasChildren) st.Append(pPr);
        }
        if (!s.IsParagraph && !s.IsCharacter) return st;
        var rPr = new W.StyleRunProperties();
        if (p.Font != null) rPr.Append(new W.RunFonts { Ascii = p.Font, HighAnsi = p.Font, ComplexScript = p.Font, EastAsia = p.Font });
        if (p.Bold != null) rPr.Append(p.Bold.Value ? new W.Bold() : new W.Bold { Val = false });
        if (p.Italic != null) rPr.Append(p.Italic.Value ? new W.Italic() : new W.Italic { Val = false });
        if (p.Strike != null) rPr.Append(p.Strike.Value ? new W.Strike() : new W.Strike { Val = false });
        if (p.Color is Color c) rPr.Append(new W.Color { Val = Hex(c) });
        if (p.SizePt is double sz)
        {
            rPr.Append(new W.FontSize { Val = ((int)Math.Round(sz * 2)).ToString() });
            rPr.Append(new W.FontSizeComplexScript { Val = ((int)Math.Round(sz * 2)).ToString() });
        }
        if (p.Underline != null) rPr.Append(new W.Underline { Val = p.Underline.Value ? W.UnderlineValues.Single : W.UnderlineValues.None });
        if (rPr.HasChildren) st.Append(rPr);
        return st;
    }

    private static int Tw(double pt) => (int)Math.Round(pt * 20);

    /// <summary>New documents: the catalog plus the sheet's custom, package and modified styles.</summary>
    private W.Styles AddSheetStyles(W.Styles styles)
    {
        if (_sheet == null) return styles;
        foreach (var s in _sheet.Styles)
        {
            if (s.Latent && !s.Dirty) continue;
            var existing = styles.Elements<W.Style>().FirstOrDefault(x => x.StyleId?.Value == s.Id);
            if (existing != null)
            {
                if (!s.Dirty) continue;
                var typed = TypedStyle(s);
                if (existing.Default?.Value == true) typed.Default = true;
                existing.InsertAfterSelf(typed);
                existing.Remove();
            }
            else
            {
                var typed = TypedStyle(s);
                if (typed.Default?.Value == true && styles.Elements<W.Style>().Any(x => x.Default?.Value == true && x.Type?.InnerText == typed.Type?.InnerText))
                    typed.Default = null;
                styles.Append(typed);
            }
        }
        return styles;
    }

    #endregion

    #region styles.xml patching (preserve mode)

    private static readonly XNamespace Wx = WNs;

    private static readonly string[] StyleOrder = { "name", "aliases", "basedOn", "next", "link", "autoRedefine", "hidden", "uiPriority", "semiHidden", "unhideWhenUsed", "qFormat", "locked", "personal", "personalCompose", "personalReply", "rsid", "pPr", "rPr", "tblPr", "trPr", "tcPr", "tblStylePr" };
    private static readonly string[] PPrOrder = { "pStyle", "keepNext", "keepLines", "pageBreakBefore", "framePr", "widowControl", "numPr", "suppressLineNumbers", "pBdr", "shd", "tabs", "suppressAutoHyphens", "kinsoku", "wordWrap", "overflowPunct", "topLinePunct", "autoSpaceDE", "autoSpaceDN", "bidi", "adjustRightInd", "snapToGrid", "spacing", "ind", "contextualSpacing", "mirrorIndents", "suppressOverlap", "jc", "textDirection", "textAlignment", "textboxTightWrap", "outlineLvl", "divId", "cnfStyle", "rPr", "sectPr", "pPrChange" };
    private static readonly string[] RPrOrder = { "rStyle", "rFonts", "b", "bCs", "i", "iCs", "caps", "smallCaps", "strike", "dstrike", "outline", "shadow", "emboss", "imprint", "noProof", "snapToGrid", "vanish", "webHidden", "color", "spacing", "w", "kern", "position", "sz", "szCs", "highlight", "u", "effect", "bdr", "shd", "fitText", "vertAlign", "rtl", "cs", "em", "lang", "eastAsianLayout", "specVanish", "oMath", "rPrChange" };

    private static XElement Ordered(XElement parent, string name, string[] order)
    {
        var existing = parent.Element(Wx + name);
        if (existing != null) return existing;
        var el = new XElement(Wx + name);
        var index = Array.IndexOf(order, name);
        var before = parent.Elements().FirstOrDefault(e => e.Name.Namespace == Wx && Array.IndexOf(order, e.Name.LocalName) > index);
        if (before != null) before.AddBeforeSelf(el); else parent.Add(el);
        return el;
    }

    private static void Remove(XElement parent, params string[] names)
    {
        foreach (var n in names) parent?.Elements(Wx + n).Remove();
    }

    private static void RemoveIfEmpty(XElement e)
    {
        if (e != null && !e.HasElements && !e.HasAttributes) e.Remove();
    }

    private static void SetVal(XElement parent, string name, string value, string[] order)
    {
        if (value == null) { Remove(parent, name); return; }
        Ordered(parent, name, order).SetAttributeValue(Wx + "val", value);
    }

    private static void OnOffEl(XElement parent, string name, bool? value, string[] order, params string[] alsoRemove)
    {
        Remove(parent, alsoRemove);
        if (value == null) { Remove(parent, name); return; }
        var e = Ordered(parent, name, order);
        e.RemoveAttributes();
        if (!value.Value) e.SetAttributeValue(Wx + "val", "0");
    }

    /// <summary>Applies a style's settings to its w:style element: only what differs from the element as read changes.</summary>
    private static void PatchStyleElement(XElement e, DocStyle s)
    {
        string Val(string name) => (string)e.Element(Wx + name)?.Attribute(Wx + "val");
        if (Val("name") != s.Name && s.Name != null) SetVal(e, "name", s.Name, StyleOrder);
        if (Val("basedOn") != s.BasedOn) SetVal(e, "basedOn", s.BasedOn, StyleOrder);
        if (s.IsParagraph && Val("next") != s.Next) SetVal(e, "next", s.Next, StyleOrder);
        var q = e.Element(Wx + "qFormat");
        var hasQ = q != null && (string)q.Attribute(Wx + "val") is null or "1" or "true" or "on";
        if (hasQ != s.QFormat)
        {
            q?.Remove();
            if (s.QFormat) Ordered(e, "qFormat", StyleOrder);
        }

        var o = s.OriginalProps ?? new StyleProps();
        var p = s.Props;
        if (s.IsParagraph)
        {
            var pPr = e.Element(Wx + "pPr");
            XElement PPr() => pPr ??= Ordered(e, "pPr", StyleOrder);
            if (p.BeforePt != o.BeforePt || p.AfterPt != o.AfterPt || p.LineFactor != o.LineFactor || p.LineExactPt != o.LineExactPt)
            {
                var sp = Ordered(PPr(), "spacing", PPrOrder);
                if (p.BeforePt != o.BeforePt)
                {
                    sp.SetAttributeValue(Wx + "before", p.BeforePt is double b ? Tw(b).ToString() : null);
                    sp.SetAttributeValue(Wx + "beforeLines", null);
                    sp.SetAttributeValue(Wx + "beforeAutospacing", null);
                }
                if (p.AfterPt != o.AfterPt)
                {
                    sp.SetAttributeValue(Wx + "after", p.AfterPt is double a ? Tw(a).ToString() : null);
                    sp.SetAttributeValue(Wx + "afterLines", null);
                    sp.SetAttributeValue(Wx + "afterAutospacing", null);
                }
                if (p.LineFactor != o.LineFactor || p.LineExactPt != o.LineExactPt)
                {
                    if (p.LineExactPt is double le) { sp.SetAttributeValue(Wx + "line", Tw(le).ToString()); sp.SetAttributeValue(Wx + "lineRule", "exact"); }
                    else if (p.LineFactor is double lf) { sp.SetAttributeValue(Wx + "line", ((int)Math.Round(240 * lf)).ToString()); sp.SetAttributeValue(Wx + "lineRule", "auto"); }
                    else { sp.SetAttributeValue(Wx + "line", null); sp.SetAttributeValue(Wx + "lineRule", null); }
                }
                RemoveIfEmpty(sp);
            }
            if (p.IndLeft != o.IndLeft || p.IndRight != o.IndRight || p.IndFirst != o.IndFirst)
            {
                var ind = Ordered(PPr(), "ind", PPrOrder);
                if (p.IndLeft != o.IndLeft)
                {
                    ind.SetAttributeValue(Wx + "start", null);
                    ind.SetAttributeValue(Wx + "left", p.IndLeft is double il ? Units.PxToTwips(il).ToString() : null);
                }
                if (p.IndRight != o.IndRight)
                {
                    ind.SetAttributeValue(Wx + "end", null);
                    ind.SetAttributeValue(Wx + "right", p.IndRight is double ir ? Units.PxToTwips(ir).ToString() : null);
                }
                if (p.IndFirst != o.IndFirst)
                {
                    foreach (var a in new[] { "firstLine", "hanging", "firstLineChars", "hangingChars" }) ind.SetAttributeValue(Wx + a, null);
                    if (p.IndFirst is double fi)
                        ind.SetAttributeValue(Wx + (fi < 0 ? "hanging" : "firstLine"), Units.PxToTwips(Math.Abs(fi)).ToString());
                }
                RemoveIfEmpty(ind);
            }
            if (p.Align != o.Align)
                SetVal(PPr(), "jc", p.Align switch
                {
                    TextAlignment.Center => "center", TextAlignment.Right => "right", TextAlignment.Justify => "both",
                    TextAlignment.Left => "left", _ => null,
                }, PPrOrder);
            if (p.OutlineLvl != o.OutlineLvl) SetVal(PPr(), "outlineLvl", p.OutlineLvl?.ToString(), PPrOrder);
            RemoveIfEmpty(pPr);
        }
        if (!s.IsParagraph && !s.IsCharacter) return;

        var rPr = e.Element(Wx + "rPr");
        XElement RPr() => rPr ??= Ordered(e, "rPr", StyleOrder);
        if (!string.Equals(p.Font, o.Font, StringComparison.Ordinal))
        {
            if (p.Font == null) Remove(rPr, "rFonts");
            else
            {
                var f = Ordered(RPr(), "rFonts", RPrOrder);
                foreach (var a in new[] { "asciiTheme", "hAnsiTheme", "cstheme", "eastAsiaTheme" }) f.SetAttributeValue(Wx + a, null);
                f.SetAttributeValue(Wx + "ascii", p.Font);
                f.SetAttributeValue(Wx + "hAnsi", p.Font);
                f.SetAttributeValue(Wx + "cs", p.Font);
                f.SetAttributeValue(Wx + "eastAsia", p.Font);
            }
        }
        if (p.Bold != o.Bold) OnOffEl(RPr(), "b", p.Bold, RPrOrder, "bCs");
        if (p.Italic != o.Italic) OnOffEl(RPr(), "i", p.Italic, RPrOrder, "iCs");
        if (p.Strike != o.Strike) OnOffEl(RPr(), "strike", p.Strike, RPrOrder, "dstrike");
        if (p.Color != o.Color)
        {
            if (p.Color is Color c)
            {
                var ce = Ordered(RPr(), "color", RPrOrder);
                ce.RemoveAttributes();
                ce.SetAttributeValue(Wx + "val", Hex(c));
            }
            else Remove(rPr, "color");
        }
        if (p.SizePt != o.SizePt)
        {
            var half = p.SizePt is double sz ? ((int)Math.Round(sz * 2)).ToString() : null;
            SetVal(RPr(), "sz", half, RPrOrder);
            SetVal(RPr(), "szCs", half, RPrOrder);
        }
        if (p.Underline != o.Underline) SetVal(RPr(), "u", p.Underline switch { true => "single", false => "none", _ => null }, RPrOrder);
        RemoveIfEmpty(rPr);
    }

    /// <summary>A new w:style element (as a string with the w prefix) for a style the package doesn't have.</summary>
    private static XElement NewStyleElement(DocStyle s)
    {
        var e = new XElement(Wx + "style", new XAttribute(Wx + "type", s.Type ?? "paragraph"));
        if (s.Custom) e.Add(new XAttribute(Wx + "customStyle", "1"));
        e.Add(new XAttribute(Wx + "styleId", s.Id));
        e.Add(new XElement(Wx + "name", new XAttribute(Wx + "val", s.Name ?? s.Id)));
        if (s.UiPriority is int pr) Ordered(e, "uiPriority", StyleOrder).SetAttributeValue(Wx + "val", pr);
        if (s.SemiHidden) Ordered(e, "semiHidden", StyleOrder);
        if (s.UnhideWhenUsed) Ordered(e, "unhideWhenUsed", StyleOrder);
        if (s.Link != null) SetVal(e, "link", s.Link, StyleOrder);
        var copy = s.Clone();
        copy.OriginalProps = null;
        PatchStyleElement(e, copy);
        return e;
    }

    /// <summary>Saves the sheet's changes into styles.xml (preserve mode). Runs before EnsureStyles.</summary>
    private void WriteSheetStyles()
    {
        if (_sheet == null) return;
        var dirty = _sheet.Styles.Where(s => s.Dirty).ToList();
        if (dirty.Count == 0 && _sheet.Deleted.Count == 0) return;

        if (!_hasStylesPart)
        {
            var part = _main.StyleDefinitionsPart ?? _main.AddNewPart<StyleDefinitionsPart>();
            part.Styles = AddSheetStyles(BuildStyles());
            part.Styles.Save();
            _hasStylesPart = true;
            foreach (var s in part.Styles.Elements<W.Style>())
                if (s.StyleId?.Value is string id) _pkgStyles[id] = new StyleInfo(s.StyleName?.Val?.Value, s.Type?.InnerText ?? "paragraph", null, s.Default?.Value == true, null);
            _missingStyles.RemoveWhere(_pkgStyles.ContainsKey);
            return;
        }

        var stylesPart = _main.StyleDefinitionsPart;
        byte[] bytes;
        using (var s = stylesPart.GetStream(FileMode.Open, FileAccess.Read))
        using (var ms = new MemoryStream())
        {
            s.CopyTo(ms);
            bytes = ms.ToArray();
        }
        var patched = PatchStylesXml(bytes, dirty, _sheet.Deleted);
        if (patched == null) return;
        using (var ms = new MemoryStream(patched)) stylesPart.FeedData(ms);
    }

    /// <summary>
    /// styles.xml with the dirty styles patched/added and the deleted ones removed, editing the text in place so all other
    /// bytes stay identical (falls back to re-serializing the part when the text can't be mapped). Null when unchanged.
    /// </summary>
    internal static byte[] PatchStylesXml(byte[] bytes, IReadOnlyCollection<DocStyle> dirty, ISet<string> deleted)
    {
        var bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        string text;
        Encoding encoding;
        using (var reader = new StreamReader(new MemoryStream(bytes), new UTF8Encoding(false), true))
        {
            text = reader.ReadToEnd();
            encoding = reader.CurrentEncoding;
        }
        var utf8 = encoding is UTF8Encoding;
        string result = null;
        try { result = utf8 ? SpliceStyles(text, dirty, deleted) : null; }
        catch (Exception ex) { System.Diagnostics.Trace.WriteLine("DocxWriter: styles splice failed: " + ex.Message); }
        if (result == null)
        {
            // Fallback: whole-part XLinq edit (other styles stay equal as XML, not byte for byte).
            var doc = SafeXml.Parse(text, LoadOptions.PreserveWhitespace);
            var root = doc.Root;
            foreach (var el in root.Elements(Wx + "style").ToList())
            {
                var id = (string)el.Attribute(Wx + "styleId");
                if (id != null && deleted.Contains(id)) { el.Remove(); continue; }
                if (dirty.FirstOrDefault(d => d.Id == id) is DocStyle s) PatchStyleElement(el, s);
            }
            var present = root.Elements(Wx + "style").Select(e => (string)e.Attribute(Wx + "styleId")).ToHashSet();
            foreach (var s in dirty.Where(d => !present.Contains(d.Id))) root.Add(NewStyleElement(s));
            using var ms = new MemoryStream();
            using (var xw = XmlWriter.Create(ms, new XmlWriterSettings { Encoding = new UTF8Encoding(bom), OmitXmlDeclaration = doc.Declaration == null }))
                doc.Save(xw);
            return ms.ToArray();
        }
        if (result == text) return null;
        var enc = new UTF8Encoding(bom);
        return enc.GetPreamble().Concat(enc.GetBytes(result)).ToArray();
    }

    private static string SpliceStyles(string text, IReadOnlyCollection<DocStyle> dirty, ISet<string> deleted)
    {
        // Line start offsets, counting line breaks like XmlReader (\r\n, \r, \n).
        var lineStarts = new List<int> { 0 };
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\r') { if (i + 1 < text.Length && text[i + 1] == '\n') i++; lineStarts.Add(i + 1); }
            else if (text[i] == '\n') lineStarts.Add(i + 1);
        }

        string rootName = null;
        var rootDecls = new List<(string Prefix, string Uri)>();
        var spans = new List<(string Id, int Start, int End)>();
        using (var xr = XmlReader.Create(new StringReader(text), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit }))
        {
            var info = (IXmlLineInfo)xr;
            while (xr.Read())
            {
                if (xr.NodeType != XmlNodeType.Element) continue;
                if (xr.Depth == 0)
                {
                    rootName = xr.Name;
                    if (xr.MoveToFirstAttribute())
                    {
                        do
                        {
                            if (xr.Prefix == "xmlns") rootDecls.Add((xr.LocalName, xr.Value));
                            else if (xr.Name == "xmlns") rootDecls.Add(("", xr.Value));
                        } while (xr.MoveToNextAttribute());
                        xr.MoveToElement();
                    }
                    continue;
                }
                if (xr.Depth != 1 || xr.LocalName != "style" || xr.NamespaceURI != WNs) continue;
                var offset = lineStarts[info.LineNumber - 1] + info.LinePosition - 1;
                var start = offset > 0 && text[offset - 1] == '<' ? offset - 1 : offset < text.Length && text[offset] == '<' ? offset : -1;
                if (start < 0 || string.CompareOrdinal(text, start + 1, xr.Name, 0, xr.Name.Length) != 0) return null;
                var id = xr.GetAttribute("styleId", WNs);
                int end;
                if (xr.IsEmptyElement) end = text.IndexOf("/>", start, StringComparison.Ordinal) + 2;
                else
                {
                    var m = new Regex("</" + Regex.Escape(xr.Name) + @"\s*>").Match(text, start);
                    if (!m.Success) return null;
                    end = m.Index + m.Length;
                }
                if (end <= start) return null;
                spans.Add((id, start, end));
            }
        }
        if (rootName == null) return null;
        var prefix = rootDecls.FirstOrDefault(d => d.Uri == WNs).Prefix;
        if (prefix == null) return null;
        var wrapperOpen = "<x " + string.Join(" ", rootDecls.Select(d => d.Prefix == "" ? $"xmlns=\"{d.Uri}\"" : $"xmlns:{d.Prefix}=\"{d.Uri}\"")) + ">";

        string Serialize(XElement e)
        {
            // Serialized inside a wrapper declaring the root's namespaces, so the root's prefixes are used and not redeclared.
            var wrapper = XElement.Parse(wrapperOpen + "</x>");
            wrapper.Add(e);
            var s = wrapper.ToString(SaveOptions.DisableFormatting);
            var open = s.IndexOf('>') + 1;
            return s[open..s.LastIndexOf("</", StringComparison.Ordinal)];
        }

        var sb = new StringBuilder(text.Length + 256);
        var pos = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (id, start, end) in spans)
        {
            if (id == null) continue;
            seen.Add(id);
            var del = deleted.Contains(id);
            var style = dirty.FirstOrDefault(d => d.Id == id);
            if (!del && style == null) continue;
            sb.Append(text, pos, start - pos);
            if (!del)
            {
                var wrapped = XElement.Parse(wrapperOpen + text[start..end] + "</x>", LoadOptions.PreserveWhitespace);
                var el = wrapped.Elements().First();
                PatchStyleElement(el, style);
                el.Remove();
                sb.Append(Serialize(el));
            }
            else
            {
                // Drop the whitespace/indentation that preceded the removed element as well.
                while (sb.Length > 0 && (sb[^1] == ' ' || sb[^1] == '\t')) sb.Length--;
                if (sb.Length > 0 && sb[^1] == '\n') { sb.Length--; if (sb.Length > 0 && sb[^1] == '\r') sb.Length--; }
            }
            pos = end;
        }
        var added = dirty.Where(d => !seen.Contains(d.Id)).ToList();
        if (added.Count > 0)
        {
            var close = text.LastIndexOf("</" + rootName, StringComparison.Ordinal);
            if (close < pos) return null;
            sb.Append(text, pos, close - pos);
            foreach (var s in added) sb.Append(Serialize(NewStyleElement(s)));
            pos = close;
        }
        sb.Append(text, pos, text.Length - pos);
        return sb.ToString();
    }

    #endregion

    #region Lists

    /// <summary>Numbering for a list with a definition, a group or a start override (null: the default handling).</summary>
    private ListDef NewListDefFor(List list)
    {
        var def = ListOps.DefinitionOf(list);
        var group = ListOps.GetGroup(list);
        var startOverride = ListOps.GetStartOverride(list);
        if (def == null && group == 0 && startOverride == 0) return null;
        if (group > 0 && startOverride == 0 && _groupDefs.TryGetValue(group, out var shared)) return shared;
        var numId = Ooxml.GetNumId(list);
        // New files: lists of one w:numId of the original stay one numbering instance.
        if (!_preserve && numId > 0 && startOverride == 0 && _numIdDefs.TryGetValue(numId, out var same)) return same;
        var level = ListOps.LevelOf(list);
        ListDef d;
        if (_preserve && numId > 0 && startOverride == 0)
            d = new ListDef { NumId = numId, Existing = true };
        else if (_preserve && numId > 0 && ExistingAbstractOf(numId) is int abs)
            d = new ListDef { NumId = ++_maxNumId, ExistingAbstract = abs, OverrideLevel = level, OverrideStart = startOverride };
        else
        {
            var copy = def?.Clone();
            if (copy != null && startOverride > 0)
            {
                copy.Levels[level] = copy.Level(level).Clone();
                copy.Levels[level].Start = startOverride;
            }
            var start = Math.Max(1, startOverride > 0 ? startOverride : list.StartIndex);
            d = _preserve
                ? new ListDef { NumId = ++_maxNumId, Start = start, Definition = copy }
                : new ListDef { NumId = _lists.Count + 1, AbstractId = _lists.Count + 1, Start = start, Definition = copy };
        }
        _lists.Add(d);
        if (group > 0) _groupDefs[group] = d;
        if (!_preserve && numId > 0 && startOverride == 0) _numIdDefs[numId] = d;
        return d;
    }

    private int? ExistingAbstractOf(int numId)
    {
        if (_numAbstracts == null)
        {
            _numAbstracts = new Dictionary<int, int>();
            XNamespace w = WNs;
            if (_main.NumberingDefinitionsPart is NumberingDefinitionsPart np && ReadXml(np)?.Root is XElement root)
                foreach (var num in root.Elements(w + "num"))
                    if (int.TryParse((string)num.Attribute(w + "numId"), out var n) && int.TryParse((string)num.Element(w + "abstractNumId")?.Attribute(w + "val"), out var a))
                        _numAbstracts[n] = a;
        }
        return _numAbstracts.TryGetValue(numId, out var abs) ? abs : null;
    }

    private static W.NumberFormatValues NumFmt(string f) => f switch
    {
        "bullet" => W.NumberFormatValues.Bullet,
        "none" => W.NumberFormatValues.None,
        "lowerLetter" => W.NumberFormatValues.LowerLetter,
        "upperLetter" => W.NumberFormatValues.UpperLetter,
        "lowerRoman" => W.NumberFormatValues.LowerRoman,
        "upperRoman" => W.NumberFormatValues.UpperRoman,
        "decimalZero" => W.NumberFormatValues.DecimalZero,
        "ordinal" => W.NumberFormatValues.Ordinal,
        "cardinalText" => W.NumberFormatValues.CardinalText,
        "ordinalText" => W.NumberFormatValues.OrdinalText,
        _ => W.NumberFormatValues.Decimal,
    };

    /// <summary>An abstractNum from a ListOps definition (all 9 levels).</summary>
    private W.AbstractNum BuildDefinedAbstractNum(ListDef d)
    {
        var def = d.Definition;
        var abs = new W.AbstractNum { AbstractNumberId = d.AbstractId };
        abs.Append(new W.MultiLevelType
        {
            Val = def.MultiLevelType switch { "multilevel" => W.MultiLevelValues.Multilevel, "singleLevel" => W.MultiLevelValues.SingleLevel, _ => W.MultiLevelValues.HybridMultilevel }
        });
        for (int i = 0; i < 9; i++)
        {
            var l = def.Level(i);
            var lvl = new W.Level { LevelIndex = i };
            lvl.Append(new W.StartNumberingValue { Val = l.Start });
            lvl.Append(new W.NumberingFormat { Val = NumFmt(l.Format) });
            if (l.PStyle != null && (_sheet?.Find(l.PStyle) is DocStyle ps && (!ps.Latent || ps.Dirty) || DocStyles.Find(l.PStyle) != null) && StyleRef(l.PStyle) is string psid)
                lvl.Append(new W.ParagraphStyleIdInLevel { Val = psid });
            if (l.IsLegal) lvl.Append(new W.IsLegalNumberingStyle());
            if (l.Suffix is "space" or "nothing")
                lvl.Append(new W.LevelSuffix { Val = l.Suffix == "space" ? W.LevelSuffixValues.Space : W.LevelSuffixValues.Nothing });
            lvl.Append(new W.LevelText { Val = l.Text ?? "" });
            lvl.Append(new W.LevelJustification { Val = W.LevelJustificationValues.Left });
            var ind = new W.Indentation { Left = l.LeftTw.ToString() };
            if (l.HangingTw >= 0) ind.Hanging = l.HangingTw.ToString(); else ind.FirstLine = (-l.HangingTw).ToString();
            lvl.Append(new W.PreviousParagraphProperties(ind));
            if (l.Font != null)
                lvl.Append(new W.NumberingSymbolRunProperties(new W.RunFonts { Ascii = l.Font, HighAnsi = l.Font, Hint = W.FontTypeHintValues.Default }));
            abs.Append(lvl);
        }
        return abs;
    }

    /// <summary>The w:num of a list definition (with its start override, for a restart of an existing abstractNum).</summary>
    private static W.NumberingInstance NumInstance(ListDef d)
    {
        var num = new W.NumberingInstance(new W.AbstractNumId { Val = d.ExistingAbstract >= 0 ? d.ExistingAbstract : d.AbstractId }) { NumberID = d.NumId };
        if (d.OverrideStart > 0)
            num.Append(new W.LevelOverride(new W.StartOverrideNumberingValue { Val = d.OverrideStart }) { LevelIndex = d.OverrideLevel });
        return num;
    }

    #endregion
}
