using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Xml;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DW = DocumentFormat.OpenXml.Drawing.Wordprocessing;
using PIC = DocumentFormat.OpenXml.Drawing.Pictures;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace OpenPage.Document;

/*
 * Preserve mode (see Ooxml.cs): the document came from a .docx, so a copy of the original package is edited and only
 * the body is replaced. Elements carrying an Ooxml snapshot start from their original property XML and only the
 * properties the user changed are rewritten; opaque content and untouched pictures are re-emitted verbatim.
 */
public partial class DocxWriter
{
    private const string WNs = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

    /// <summary>Namespaces declared around opaque fragments so they parse even without their own declarations.</summary>
    private const string FragmentNs =
        "xmlns:w=\"" + WNs + "\" " +
        "xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\" " +
        "xmlns:m=\"http://schemas.openxmlformats.org/officeDocument/2006/math\" " +
        "xmlns:wp=\"http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing\" " +
        "xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" " +
        "xmlns:pic=\"http://schemas.openxmlformats.org/drawingml/2006/picture\" " +
        "xmlns:mc=\"http://schemas.openxmlformats.org/markup-compatibility/2006\" " +
        "xmlns:v=\"urn:schemas-microsoft-com:vml\" " +
        "xmlns:o=\"urn:schemas-microsoft-com:office:office\" " +
        "xmlns:w10=\"urn:schemas-microsoft-com:office:word\" " +
        "xmlns:w14=\"http://schemas.microsoft.com/office/word/2010/wordml\" " +
        "xmlns:w15=\"http://schemas.microsoft.com/office/word/2012/wordml\" " +
        "xmlns:wp14=\"http://schemas.microsoft.com/office/word/2010/wordprocessingDrawing\" " +
        "xmlns:wps=\"http://schemas.microsoft.com/office/word/2010/wordprocessingShape\" " +
        "xmlns:wpg=\"http://schemas.microsoft.com/office/word/2010/wordprocessingGroup\"";

    private record StyleInfo(string Name, string Type, string BasedOn, bool IsDefault, int? NumId);

    private bool _preserve;
    private readonly Dictionary<string, StyleInfo> _pkgStyles = new(StringComparer.Ordinal);
    private readonly HashSet<string> _missingStyles = new();
    private readonly HashSet<uint> _usedDocPr = new();
    private readonly Dictionary<OpenXmlPart, HashSet<string>> _usedVmlIds = new(); // per part (see RenumberDrawings)
    private bool _hasStylesPart;
    private int _maxNumId;

    private static byte[] SavePreserving(FlowDocument doc, PageSetup page, byte[] source, DocumentSections sections, DocumentReview review = null)
    {
        using var ms = new MemoryStream();
        ms.Write(source, 0, source.Length);
        ms.Position = 0;
        using (var pkg = WordprocessingDocument.Open(ms, true))
        {
            // Templates / macro-enabled originals are saved as a plain document (the file is .docx).
            if (pkg.DocumentType != WordprocessingDocumentType.Document)
                pkg.ChangeDocumentType(WordprocessingDocumentType.Document);
            new DocxWriter { _page = page, _preserve = true, _sections = sections, _review = review }.WritePreserving(pkg, doc);
        }
        return ms.ToArray();
    }

    private void WritePreserving(WordprocessingDocument pkg, FlowDocument doc)
    {
        _main = pkg.MainDocumentPart ?? throw new InvalidDataException("The original package has no document part.");
        _part = _main;
        ScanPackage(pkg);
        PrepareSheetStyles(doc); // the document's styles (DocxWriterStyles.cs)

        var document = _main.Document ?? throw new InvalidDataException("The original package has no document.");
        _nsRoot = document;
        var body = document.Body ?? document.AppendChild(new W.Body());

        // Without a sections model (old callers) the final section keeps its references and only gets the page setup.
        var sections = _sections ?? new DocumentSections();
        var ordered = PrepareSections(sections, doc, includeFinal: _sections != null);
        var referencedBefore = ReferenceIds(body);

        var fragments = new List<(FragKind, string)>();
        CollectFragments(doc.Blocks, fragments);
        fragments.AddRange(ordered.Select(s => (FragKind.SectPr, s.OriginalXml)));
        LoadFragments(fragments);
        PrepareHeadersFooters(ordered);
        PrepareComments(doc); // DocxWriterComments.cs (scans note contents too: before the notes are written)
        PrepareNotes(); // DocxWriterNotes.cs

        W.SectionProperties sect = null;
        if (body.Elements<W.SectionProperties>().LastOrDefault() is W.SectionProperties original)
        {
            try { sect = PreservedSection((W.SectionProperties)original.CloneNode(true), _sections?.Final, _page); }
            catch (Exception ex) { System.Diagnostics.Trace.WriteLine("DocxWriter: section fallback: " + ex.Message); }
        }
        sect ??= BuildSection(sections.Final, _page);

        body.RemoveAllChildren();
        foreach (var el in WriteBlocks(doc.Blocks)) body.Append(el);
        body.Append(sect);

        WriteNewNumbering();
        WriteSheetStyles(); // modified/new/deleted styles into styles.xml, before EnsureStyles (DocxWriterStyles.cs)
        EnsureStyles();
        AddTableStyles(); // DocxWriterTables.cs
        WriteCommentParts(); // DocxWriterComments.cs
        FinishNotes(body); // DocxWriterNotes.cs
        if (_sections?.IsDirty == true) UpdateSettings(_sections.DifferentOddEven);
        UpdateRevisionSettings(); // w:trackRevisions (DocxWriterRevisions.cs)
        document.Save();
        if (_sections != null) RemoveUnusedHeaderParts(referencedBefore, ReferenceIds(body));
        RemoveUnusedRelationships(pkg);
    }

    #region Package scan

    /// <summary>Reads style ids, numbering maxima and drawing ids straight from the part streams (no DOM is loaded).</summary>
    private void ScanPackage(WordprocessingDocument pkg)
    {
        XNamespace w = WNs;
        if (_main.StyleDefinitionsPart is StyleDefinitionsPart sp && ReadXml(sp)?.Root is XElement styles)
        {
            _hasStylesPart = true;
            foreach (var s in styles.Elements(w + "style"))
            {
                var id = (string)s.Attribute(w + "styleId");
                if (id == null) continue;
                var numId = s.Element(w + "pPr")?.Element(w + "numPr")?.Element(w + "numId")?.Attribute(w + "val");
                _pkgStyles[id] = new StyleInfo(
                    (string)s.Element(w + "name")?.Attribute(w + "val"),
                    (string)s.Attribute(w + "type") ?? "paragraph",
                    (string)s.Element(w + "basedOn")?.Attribute(w + "val"),
                    (string)s.Attribute(w + "default") is "1" or "true" or "on",
                    int.TryParse((string)numId, out var n) ? n : null);
            }
        }

        if (_main.NumberingDefinitionsPart is NumberingDefinitionsPart np && ReadXml(np)?.Root is XElement numbering)
            _maxNumId = numbering.Elements(w + "num").Select(e => int.TryParse((string)e.Attribute(w + "numId"), out var n) ? n : 0).DefaultIfEmpty(0).Max();

        // Drawing ids must be unique across the document, its headers/footers, notes and comments.
        uint maxDocPr = 0;
        var parts = new List<OpenXmlPart> { _main };
        parts.AddRange(_main.HeaderParts);
        parts.AddRange(_main.FooterParts);
        if (_main.FootnotesPart != null) parts.Add(_main.FootnotesPart);
        if (_main.EndnotesPart != null) parts.Add(_main.EndnotesPart);
        if (_main.WordprocessingCommentsPart != null) parts.Add(_main.WordprocessingCommentsPart);
        foreach (var part in parts)
        {
            try
            {
                using var s = part.GetStream(FileMode.Open, FileAccess.Read);
                using var r = XmlReader.Create(s, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
                while (r.Read())
                    if (r.NodeType == XmlNodeType.Element && r.LocalName == "docPr" && uint.TryParse(r.GetAttribute("id"), out var id))
                        maxDocPr = Math.Max(maxDocPr, id);
            }
            catch (XmlException) { }
        }
        _drawingId = maxDocPr + 1;
    }

    private static XDocument ReadXml(OpenXmlPart part)
    {
        try
        {
            using var s = part.GetStream(FileMode.Open, FileAccess.Read);
            return s.Length == 0 ? null : SafeXml.Load(s);
        }
        catch (XmlException) { return null; }
    }

    #endregion

    #region Styles

    /// <summary>
    /// Returns the style id to reference, or null when it can't be referenced. Catalog-like styles missing from the
    /// package are matched by name (e.g. a localized "heading 1") or queued to be added.
    /// </summary>
    private string StyleRef(string id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        if (!_preserve) return id;
        if (_pkgStyles.ContainsKey(id)) return id;

        var (canonical, name, type) = CatalogEntry(id);
        if (canonical == null) return null;
        if (_pkgStyles.ContainsKey(canonical)) return canonical;
        var byName = _pkgStyles.FirstOrDefault(kv => kv.Value.Type == type && string.Equals(kv.Value.Name, name, StringComparison.OrdinalIgnoreCase)).Key;
        if (byName != null) return byName;
        _missingStyles.Add(canonical);
        return canonical;
    }

    private static (string Id, string Name, string Type) CatalogEntry(string id)
    {
        if (DocStyles.Find(id) is ParaStyle s) return (s.Id, s.Name, "paragraph");
        if (DocStyles.FindChar(id) is CharStyleDef c) return (c.Id, c.Name, "character");
        if (id.Equals("ListParagraph", StringComparison.OrdinalIgnoreCase)) return ("ListParagraph", "List Paragraph", "paragraph");
        if (id.Equals("Hyperlink", StringComparison.OrdinalIgnoreCase)) return ("Hyperlink", "Hyperlink", "character");
        if (id.Equals("TableGrid", StringComparison.OrdinalIgnoreCase)) return ("TableGrid", "Table Grid", "table");
        if (FieldStyles.Find(id) is (string fieldId, string fieldName)) return (fieldId, fieldName, "paragraph"); // DocxWriterFields.cs
        return (null, null, null);
    }

    /// <summary>Adds the catalog styles the new body references but the package lacks. Existing styles are never touched.</summary>
    private void EnsureStyles()
    {
        if (!_hasStylesPart)
        {
            var newPart = _main.StyleDefinitionsPart ?? _main.AddNewPart<StyleDefinitionsPart>();
            newPart.Styles = BuildStyles();
            newPart.Styles.Save();
            return;
        }
        if (_missingStyles.Count == 0) return;

        var styles = _main.StyleDefinitionsPart.Styles;
        var catalog = CatalogStyles().Concat(FieldStyles.All(DefaultParagraphStyle, Units.PxToTwips(_page.ContentWidth) - 10)).ToList();
        var add = new List<string>(_missingStyles);
        if (add.Contains("TableGrid") && !_pkgStyles.ContainsKey("TableNormal")) add.Insert(0, "TableNormal");
        foreach (var id in add)
        {
            var style = catalog.FirstOrDefault(s => s.StyleId?.Value == id);
            if (style == null) continue;
            // Never introduce a second default style of a type.
            if (style.Default?.Value == true && _pkgStyles.Values.Any(v => v.IsDefault && v.Type == style.Type?.InnerText))
                style.Default = null;
            styles.Append(style);
        }
        styles.Save();
    }

    /// <summary>Numbering defined by a paragraph style (following basedOn), or null.</summary>
    private int? StyleNumId(string id)
    {
        for (int guard = 0; id != null && guard < 20 && _pkgStyles.TryGetValue(id, out var s); guard++)
        {
            if (s.NumId != null) return s.NumId;
            id = s.BasedOn;
        }
        return null;
    }

    private string DefaultParagraphStyle => _pkgStyles.FirstOrDefault(kv => kv.Value.IsDefault && kv.Value.Type == "paragraph").Key;

    #endregion

    #region Paragraphs and runs

    private readonly record struct Fmt(string Font, double Size, bool Bold, bool Italic, Color Fg, Color? Bg, bool Underline, bool Strike, BaselineAlignment Baseline);

    private static string FirstFamily(string source) => source?.Split(',')[0].Trim();

    private static bool SameLength(double a, double b) => double.IsNaN(a) ? double.IsNaN(b) : !double.IsNaN(b) && Math.Abs(a - b) < 0.01;

    /// <summary>Run-diff base for runs without a snapshot: the paragraph's own (resolved) formatting.</summary>
    private static ParaStyle BaseFromParagraph(Paragraph p) => new()
    {
        Id = p.Tag as string,
        Font = FirstFamily(p.FontFamily?.Source) ?? DocStyles.DefaultFont,
        SizePt = Units.PxToPt(p.FontSize),
        Bold = p.FontWeight.ToOpenTypeWeight() >= 600,
        Italic = p.FontStyle != FontStyles.Normal,
        Color = (p.Foreground as SolidColorBrush)?.Color ?? Colors.Black,
    };

    private W.Paragraph PreservedParagraph(Paragraph p, ParagraphSnapshot snap, int? numId, int level)
    {
        var pPr = ParseProps<W.ParagraphProperties>(Ooxml.GetOriginalProps(p)) ?? new W.ParagraphProperties();

        // Style
        var tag = p.Tag as string;
        var styleChanged = !string.Equals(tag, snap.StyleId, StringComparison.Ordinal);
        if (styleChanged)
        {
            if (tag == null) pPr.ParagraphStyleId = null;
            else if (StyleRef(tag) is string sid) pPr.ParagraphStyleId = new W.ParagraphStyleId { Val = sid };
        }

        // Page break before (also written when it came from a dropped manual break or the style: harmless)
        if (p.BreakPageBefore != snap.PageBreakBefore || p.BreakPageBefore && pPr.PageBreakBefore == null)
            pPr.PageBreakBefore = p.BreakPageBefore ? new W.PageBreakBefore() : new W.PageBreakBefore { Val = false };

        // List membership always follows the List structure.
        if (numId != null)
        {
            // Numbering that already comes from the paragraph style (e.g. "List Bullet") is left implicit.
            var fromStyle = pPr.NumberingProperties == null && level == 0 &&
                            StyleNumId(pPr.ParagraphStyleId?.Val?.Value ?? DefaultParagraphStyle) == numId;
            if (!fromStyle)
                pPr.NumberingProperties = new W.NumberingProperties(new W.NumberingLevelReference { Val = level }, new W.NumberingId { Val = numId.Value });
        }
        else
        {
            if (pPr.NumberingProperties is W.NumberingProperties np && np.NumberingId?.Val?.Value != 0) pPr.NumberingProperties = null;
            var styleId = pPr.ParagraphStyleId?.Val?.Value ?? DefaultParagraphStyle;
            if (pPr.NumberingProperties == null && StyleNumId(styleId) is int sn && sn != 0)
                pPr.NumberingProperties = new W.NumberingProperties(new W.NumberingId { Val = 0 }); // the style numbers it; the user removed that
        }

        // Spacing before/after and line spacing
        bool beforeChanged = Twips(p.Margin.Top) != Twips(snap.Margin.Top);
        bool afterChanged = Twips(p.Margin.Bottom) != Twips(snap.Margin.Bottom);
        bool lineChanged = !SameLength(p.LineHeight, snap.LineHeight) || !double.IsNaN(p.LineHeight) && p.LineStackingStrategy != snap.LineStacking;
        if (beforeChanged || afterChanged || lineChanged)
        {
            var sp = (W.SpacingBetweenLines)pPr.SpacingBetweenLines?.CloneNode(true) ?? new W.SpacingBetweenLines();
            if (beforeChanged)
            {
                sp.Before = Twips(p.Margin.Top).ToString();
                sp.BeforeLines = null;
                sp.BeforeAutoSpacing = null;
            }
            if (afterChanged)
            {
                sp.After = Twips(p.Margin.Bottom).ToString();
                sp.AfterLines = null;
                sp.AfterAutoSpacing = null;
            }
            if (lineChanged && !SetLineSpacing(p, sp))
            {
                sp.Line = null;
                sp.LineRule = null;
            }
            pPr.SpacingBetweenLines = sp.HasAttributes ? sp : null;
        }

        // Indentation (list items take theirs from the numbering definition)
        var inList = numId != null;
        bool leftChanged = !inList && Math.Abs(p.Margin.Left - snap.Margin.Left) > 0.5;
        bool rightChanged = Math.Abs(p.Margin.Right - snap.Margin.Right) > 0.5;
        bool firstChanged = !inList && Math.Abs(p.TextIndent - snap.TextIndent) > 0.5;
        if (leftChanged || rightChanged || firstChanged)
        {
            var ind = (W.Indentation)pPr.Indentation?.CloneNode(true) ?? new W.Indentation();
            if (leftChanged)
            {
                ind.Start = null;
                ind.StartCharacters = null;
                ind.Left = Units.PxToTwips(Math.Max(0, p.Margin.Left)).ToString();
            }
            if (rightChanged)
            {
                ind.End = null;
                ind.EndCharacters = null;
                ind.Right = Units.PxToTwips(Math.Max(0, p.Margin.Right)).ToString();
            }
            if (firstChanged)
            {
                ind.FirstLine = null;
                ind.FirstLineChars = null;
                ind.Hanging = null;
                ind.HangingChars = null;
                if (p.TextIndent < -0.5) ind.Hanging = Units.PxToTwips(-p.TextIndent).ToString();
                else ind.FirstLine = Units.PxToTwips(Math.Max(0, p.TextIndent)).ToString();
            }
            pPr.Indentation = ind.HasAttributes ? ind : null;
        }

        if (p.TextAlignment != snap.Alignment) pPr.Justification = Justify(p.TextAlignment);

        // Paragraph mark run properties: kept unless the paragraph-level font changed.
        var cur = ParagraphFmt(p);
        var old = new Fmt(snap.Font, snap.Size, snap.Weight.ToOpenTypeWeight() >= 600, snap.Style != FontStyles.Normal, snap.Foreground, null, false, false, BaselineAlignment.Baseline);
        if (cur != old)
        {
            if (styleChanged) pPr.ParagraphMarkRunProperties = null; // follow the new style
            else
            {
                var mark = (W.ParagraphMarkRunProperties)pPr.ParagraphMarkRunProperties?.CloneNode(true) ?? new W.ParagraphMarkRunProperties();
                ApplyRunDiff(mark, old, cur);
                pPr.ParagraphMarkRunProperties = mark.HasChildren ? mark : null;
            }
        }

        var para = new W.Paragraph();
        if (pPr.HasChildren) para.Append(pPr);
        WriteInlines(p.Inlines, para, BaseFromParagraph(p), false);
        return para;
    }

    private static Fmt ParagraphFmt(Paragraph p) => new(
        p.FontFamily?.Source, p.FontSize, p.FontWeight.ToOpenTypeWeight() >= 600, p.FontStyle != FontStyles.Normal,
        (p.Foreground as SolidColorBrush)?.Color ?? Colors.Black, null, false, false, BaselineAlignment.Baseline);

    private bool TryPreservedRunProps(Run run, RunSnapshot snap, out W.RunProperties rp)
    {
        rp = null;
        try
        {
            rp = ParseProps<W.RunProperties>(Ooxml.GetOriginalProps(run)) ?? new W.RunProperties();
            var deco = LocalInlineValue(run, Inline.TextDecorationsProperty) as TextDecorationCollection;
            var bg = (LocalInlineValue(run, TextElement.BackgroundProperty) as SolidColorBrush)?.Color;
            var cur = new Fmt(
                run.FontFamily?.Source, run.FontSize, run.FontWeight.ToOpenTypeWeight() >= 600, run.FontStyle != FontStyles.Normal,
                (run.Foreground as SolidColorBrush)?.Color ?? Colors.Black, bg is { A: > 0 } ? bg : null,
                deco?.Any(d => d.Location == TextDecorationLocation.Underline) == true,
                deco?.Any(d => d.Location == TextDecorationLocation.Strikethrough) == true,
                LocalInlineValue(run, Inline.BaselineAlignmentProperty) as BaselineAlignment? ?? BaselineAlignment.Baseline);
            var old = new Fmt(
                snap.Font, snap.Size, snap.Weight.ToOpenTypeWeight() >= 600, snap.Style != FontStyles.Normal, snap.Foreground,
                snap.Background is { A: > 0 } ? snap.Background : null, snap.Underline, snap.Strike, snap.Baseline);
            ApplyRunDiff(rp, old, cur);
            ApplyCharStyleDiff(run, rp); // w:rStyle (DocxWriterStyles.cs)
            return true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine("DocxWriter: run fallback: " + ex.Message);
            return false;
        }
    }

    private static bool IsScript(BaselineAlignment b) => b is Formatting.Superscript or BaselineAlignment.Subscript;

    /// <summary>Rewrites only the run properties whose WPF value differs from the snapshot; everything else stays as it was.</summary>
    private static void ApplyRunDiff(OpenXmlCompositeElement rPr, Fmt old, Fmt cur)
    {
        if (!string.Equals(old.Font, cur.Font, StringComparison.Ordinal) && FirstFamily(cur.Font) is { Length: > 0 } font)
        {
            var f = (W.RunFonts)rPr.GetFirstChild<W.RunFonts>()?.CloneNode(true) ?? new W.RunFonts();
            f.Ascii = font;
            f.HighAnsi = font;
            f.AsciiTheme = null;
            f.HighAnsiTheme = null;
            Put(rPr, f);
        }
        if (old.Bold != cur.Bold)
        {
            Put(rPr, cur.Bold ? new W.Bold() : new W.Bold { Val = false });
            Put<W.BoldComplexScript>(rPr, null);
        }
        if (old.Italic != cur.Italic)
        {
            Put(rPr, cur.Italic ? new W.Italic() : new W.Italic { Val = false });
            Put<W.ItalicComplexScript>(rPr, null);
        }
        if (old.Strike != cur.Strike)
        {
            Put(rPr, cur.Strike ? new W.Strike() : new W.Strike { Val = false });
            Put<W.DoubleStrike>(rPr, null);
        }
        if (old.Fg != cur.Fg) Put(rPr, new W.Color { Val = Hex(cur.Fg) });

        int HalfPts(Fmt x) => (int)Math.Round(Units.PxToPt(x.Size) / (IsScript(x.Baseline) ? Formatting.ScriptScale : 1) * 2);
        var half = HalfPts(cur);
        if (half != HalfPts(old) && half > 0)
        {
            Put(rPr, new W.FontSize { Val = half.ToString() });
            Put(rPr, new W.FontSizeComplexScript { Val = half.ToString() });
        }

        if (old.Bg != cur.Bg)
        {
            var hl = cur.Bg is Color c ? HighlightFor(c) : null;
            Put(rPr, hl != null ? new W.Highlight { Val = hl.Value } : null);
            Put(rPr, cur.Bg is Color fill && hl == null ? new W.Shading { Val = W.ShadingPatternValues.Clear, Color = "auto", Fill = Hex(fill) } : null);
        }
        if (old.Underline != cur.Underline)
            Put(rPr, new W.Underline { Val = cur.Underline ? W.UnderlineValues.Single : W.UnderlineValues.None });
        if (old.Baseline != cur.Baseline)
        {
            Put(rPr, new W.VerticalTextAlignment
            {
                Val = cur.Baseline == Formatting.Superscript ? W.VerticalPositionValues.Superscript
                    : cur.Baseline == BaselineAlignment.Subscript ? W.VerticalPositionValues.Subscript
                    : W.VerticalPositionValues.Baseline
            });
        }
    }

    /// <summary>Replaces (or with null removes) the child of type T, inserting at its schema position.</summary>
    private static void Put<T>(OpenXmlCompositeElement parent, T el) where T : OpenXmlElement
    {
        foreach (var old in parent.Elements<T>().ToList()) old.Remove();
        if (el != null && !parent.AddChild(el, false)) parent.Append(el);
    }

    /// <summary>Parses an original property element; null when missing or unreadable (the caller then writes it the normal way).</summary>
    private T ParseProps<T>(string xml) where T : OpenXmlCompositeElement
    {
        var kind = typeof(T) == typeof(W.ParagraphProperties) ? FragKind.PPr
            : typeof(T) == typeof(W.RunProperties) ? FragKind.RPr
            : typeof(T) == typeof(W.TableProperties) ? FragKind.TblPr
            : typeof(T) == typeof(W.TableRowProperties) ? FragKind.TrPr
            : FragKind.TcPr;
        return Parsed(kind, xml).Count == 1 ? Parsed(kind, xml)[0] as T : null;
    }

    #endregion

    #region Fragment parsing

    /*
     * Original XML strings are parsed by loading them through a temporary part of the package being written: elements
     * parsed standalone (new W.Paragraph(xml), InnerXml) lose attributes in SDK 3.1 (e.g. tblLook firstRow..., and
     * w:ind w:left turns into w:start), while part loading keeps them exactly. All strings are loaded in one batch.
     */
    private enum FragKind { PPr, RPr, TblPr, TrPr, TcPr, Inline, Block, SectPr }

    private readonly Dictionary<(FragKind, string), List<OpenXmlElement>> _parsed = new();

    private static string Wrap(FragKind k, string xml) => k switch
    {
        FragKind.RPr => $"<w:p><w:r>{xml}</w:r></w:p>",
        FragKind.TblPr => $"<w:tbl>{xml}</w:tbl>",
        FragKind.TrPr => $"<w:tbl><w:tr>{xml}</w:tr></w:tbl>",
        FragKind.TcPr => $"<w:tbl><w:tr><w:tc>{xml}</w:tc></w:tr></w:tbl>",
        FragKind.Block => $"<w:sdt><w:sdtContent>{xml}</w:sdtContent></w:sdt>",
        FragKind.SectPr => $"<w:p><w:pPr>{xml}</w:pPr></w:p>",
        _ => $"<w:p>{xml}</w:p>",
    };

    private static IEnumerable<OpenXmlElement> Unwrap(FragKind k, OpenXmlElement w) => (k switch
    {
        FragKind.RPr or FragKind.TrPr or FragKind.SectPr => w.FirstChild,
        FragKind.TcPr => w.FirstChild?.FirstChild,
        FragKind.Block => w.ChildElements.FirstOrDefault(c => c.LocalName == "sdtContent"),
        _ => w,
    })?.ChildElements ?? Enumerable.Empty<OpenXmlElement>();

    private static bool WellFormed(string xml)
    {
        try
        {
            using var r = XmlReader.Create(new StringReader($"<x {FragmentNs}>{xml}</x>"), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
            while (r.Read()) { }
            return true;
        }
        catch (XmlException) { return false; }
    }

    /// <summary>Parses the given strings (one batch through a temporary header part) into the cache.</summary>
    private void LoadFragments(IEnumerable<(FragKind Kind, string Xml)> list)
    {
        var items = list.Where(i => !string.IsNullOrWhiteSpace(i.Xml)).Distinct().Where(i => !_parsed.ContainsKey(i)).ToList();
        foreach (var bad in items.Where(i => !WellFormed(i.Xml)).ToList())
        {
            _parsed[bad] = new List<OpenXmlElement>();
            items.Remove(bad);
            System.Diagnostics.Trace.WriteLine($"DocxWriter: malformed {bad.Kind} XML ignored");
        }
        if (items.Count == 0) return;

        var sb = new System.Text.StringBuilder($"<w:hdr {FragmentNs}>");
        foreach (var (kind, xml) in items) sb.Append(Wrap(kind, xml));
        sb.Append("</w:hdr>");

        List<OpenXmlElement> wrappers = null;
        var part = _main.AddNewPart<HeaderPart>();
        try
        {
            using (var s = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(sb.ToString()))) part.FeedData(s);
            var root = part.Header;
            _ = root.Descendants().Count(); // parse everything while still inside the package
            wrappers = root.ChildElements.ToList();
            if (wrappers.Count == items.Count)
            {
                for (int i = 0; i < items.Count; i++)
                    _parsed[items[i]] = Unwrap(items[i].Kind, wrappers[i]).Select(c => c.CloneNode(true)).ToList();
            }
        }
        catch (Exception ex) { System.Diagnostics.Trace.WriteLine("DocxWriter: fragment batch failed: " + ex.Message); }
        finally { _main.DeletePart(part); }

        if (wrappers?.Count != items.Count)
        {
            // Something in the batch confused the structure: retry one by one so only the culprit is lost.
            if (items.Count > 1)
                foreach (var item in items) LoadFragments(new[] { item });
            else
                _parsed[items[0]] = new List<OpenXmlElement>();
        }
    }

    /// <summary>Fresh copies of the parsed elements of an XML string (empty when missing or unreadable).</summary>
    private List<OpenXmlElement> Parsed(FragKind kind, string xml)
    {
        if (string.IsNullOrWhiteSpace(xml)) return new List<OpenXmlElement>();
        if (!_parsed.ContainsKey((kind, xml))) LoadFragments(new[] { (kind, xml) });
        var result = _parsed.TryGetValue((kind, xml), out var els) ? els.Select(e => e.CloneNode(true)).ToList() : new List<OpenXmlElement>();
        foreach (var el in result)
        {
            // Drop namespace declarations the document root already makes (a sectPr's references repeat xmlns:r each).
            foreach (var e in kind == FragKind.SectPr ? el.Descendants().Prepend(el) : new[] { el })
                foreach (var ns in e.NamespaceDeclarations.ToList())
                    if ((_nsRoot ?? _main.Document).LookupNamespace(ns.Key) == ns.Value) e.RemoveNamespaceDeclaration(ns.Key);
        }
        return result;
    }

    /// <summary>Every original XML string in the document, so they can be parsed in one batch.</summary>
    private static void CollectFragments(IEnumerable<Block> blocks, List<(FragKind, string)> acc)
    {
        foreach (var block in blocks)
        {
            switch (block)
            {
                case Paragraph p:
                    acc.Add((FragKind.PPr, Ooxml.GetOriginalProps(p)));
                    CollectFragments(p.Inlines, acc);
                    break;
                case List l:
                    foreach (var li in l.ListItems) CollectFragments(li.Blocks, acc);
                    break;
                case Section s:
                    CollectFragments(s.Blocks, acc);
                    break;
                case Table t:
                    acc.Add((FragKind.TblPr, Ooxml.GetOriginalProps(t)));
                    foreach (var row in t.RowGroups.SelectMany(g => g.Rows))
                    {
                        acc.Add((FragKind.TrPr, Ooxml.GetOriginalProps(row)));
                        foreach (var cell in row.Cells)
                        {
                            acc.Add((FragKind.TcPr, Ooxml.GetOriginalProps(cell)));
                            CollectFragments(cell.Blocks, acc);
                        }
                    }
                    break;
                case BlockUIContainer { Child: OpaqueElement oe }:
                    acc.Add((FragKind.Block, oe.Xml));
                    break;
                case BlockUIContainer { Child: Image { Tag: ImageData d } }:
                    acc.Add((FragKind.Inline, d.OriginalRunXml));
                    break;
            }
        }
    }

    private static void CollectFragments(InlineCollection inlines, List<(FragKind, string)> acc)
    {
        foreach (var inline in inlines)
        {
            switch (inline)
            {
                case Run r:
                    acc.Add((FragKind.RPr, Ooxml.GetOriginalProps(r)));
                    break;
                case Span s:
                    CollectFragments(s.Inlines, acc);
                    break;
                case InlineUIContainer { Child: OpaqueElement oe }:
                    acc.Add((FragKind.Inline, oe.Xml));
                    break;
                case InlineUIContainer { Child: Image { Tag: ImageData d } }:
                    acc.Add((FragKind.Inline, d.OriginalRunXml));
                    break;
            }
        }
    }

    #endregion

    #region Opaque content and pictures

    private List<OpenXmlElement> ParseFragment(string xml) => Parsed(FragKind.Inline, xml);

    private void AppendOpaque(OpenXmlCompositeElement target, string xml)
    {
        if (string.IsNullOrWhiteSpace(xml)) return;
        try
        {
            foreach (var el in ParseFragment(xml))
            {
                // Content copied from another part (e.g. a header copied when unlinking) can't keep relationships it doesn't have.
                if (_part != _main && !RelationshipsResolve(el)) continue;
                RenumberDrawings(el);
                target.Append(el);
            }
        }
        catch (Exception ex) { System.Diagnostics.Trace.WriteLine("DocxWriter: unreadable opaque content: " + ex.Message); }
    }

    /// <summary>Block-level opaque content: body elements as-is, paragraph content wrapped in a paragraph.</summary>
    private IEnumerable<OpenXmlElement> OpaqueBlocks(string xml)
    {
        List<OpenXmlElement> result = null;
        try
        {
            var els = Parsed(FragKind.Block, xml);
            if (els.Count > 0 && els.All(e => e is W.Paragraph or W.Table or W.SdtBlock or W.CustomXmlBlock or W.BookmarkStart or W.BookmarkEnd))
                result = els;
            else
            {
                var para = new W.Paragraph();
                AppendOpaque(para, xml);
                result = new List<OpenXmlElement> { para };
            }
            foreach (var el in result) RenumberDrawings(el);
        }
        catch (Exception ex) { System.Diagnostics.Trace.WriteLine("DocxWriter: unreadable opaque block: " + ex.Message); }
        return result ?? Enumerable.Empty<OpenXmlElement>();
    }

    /// <summary>Keeps wp:docPr ids and VML ids unique (a picture, shape or text box may have been copied and pasted).</summary>
    private void RenumberDrawings(OpenXmlElement el)
    {
        foreach (var dp in el.Descendants<DW.DocProperties>())
        {
            var id = dp.Id?.Value ?? 0;
            if (id == 0 || !_usedDocPr.Add(id))
            {
                dp.Id = _drawingId++;
                _usedDocPr.Add(dp.Id.Value);
            }
        }
        // VML (mc:Fallback, w:pict): v:shape / v:shapetype ids are XML IDs, unique per part. A duplicate gets a suffix and
        // the fragment's type="#id" references follow it.
        const string Vml = "urn:schemas-microsoft-com:vml";
        Dictionary<string, string> renamed = null;
        if (!_usedVmlIds.TryGetValue(_part, out var used)) _usedVmlIds[_part] = used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in el.Descendants().Where(d => d.NamespaceUri == Vml))
        {
            var attr = e.GetAttributes().FirstOrDefault(a => a.LocalName == "id" && string.IsNullOrEmpty(a.NamespaceUri));
            if (string.IsNullOrEmpty(attr.Value) || used.Add(attr.Value)) continue;
            var n = 2;
            string fresh;
            do fresh = $"{attr.Value}_{n++}"; while (!used.Add(fresh));
            (renamed ??= new Dictionary<string, string>())[attr.Value] = fresh;
            e.SetAttribute(new OpenXmlAttribute("id", "", fresh));
        }
        if (renamed == null) return;
        foreach (var e in el.Descendants().Where(d => d.NamespaceUri == Vml))
        {
            var type = e.GetAttributes().FirstOrDefault(a => a.LocalName == "type" && string.IsNullOrEmpty(a.NamespaceUri));
            if (type.Value is { Length: > 1 } t && t[0] == '#' && renamed.TryGetValue(t[1..], out var to))
                e.SetAttribute(new OpenXmlAttribute("type", "", "#" + to));
        }
    }

    /// <summary>The picture's original run (resized if needed); null to write it as a new picture.</summary>
    private OpenXmlElement PreservedPicture(Image img)
    {
        if (img.Tag is not ImageData { OriginalRunXml: { Length: > 0 } xml } data) return null;
        try
        {
            if (ParseFragment(xml).FirstOrDefault() is not W.Run run || _part != _main && !RelationshipsResolve(run)) return null;
            var (w, h) = ImageSize(img);
            if (Math.Abs(w - data.OriginalWidth) >= 0.5 || Math.Abs(h - data.OriginalHeight) >= 0.5)
            {
                long cx = Units.PxToEmu(w), cy = Units.PxToEmu(h);
                var extents = run.Descendants<DW.Extent>().ToList();
                var xfrms = run.Descendants<PIC.ShapeProperties>().Select(s => s.Transform2D?.Extents).Where(e => e != null).ToList();
                var shapes = run.Descendants().Where(e => e.LocalName == "shape" && e.NamespaceUri == "urn:schemas-microsoft-com:vml").ToList();
                if (extents.Count == 0 && shapes.Count == 0) return null;
                foreach (var e in extents) { e.Cx = cx; e.Cy = cy; }
                foreach (var e in xfrms) { e.Cx = cx; e.Cy = cy; }
                foreach (var shape in shapes)
                {
                    var style = shape.GetAttributes().FirstOrDefault(a => a.LocalName == "style" && string.IsNullOrEmpty(a.NamespaceUri)).Value;
                    if (style == null) continue;
                    style = SetCss(SetCss(style, "width", w), "height", h);
                    shape.SetAttribute(new OpenXmlAttribute("style", "", style));
                }
            }
            RenumberDrawings(run);
            return run;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine("DocxWriter: picture fallback: " + ex.Message);
            return null;
        }
    }

    private static string SetCss(string style, string prop, double px)
    {
        var value = Units.PxToPt(px).ToString("0.##", CultureInfo.InvariantCulture) + "pt";
        var re = new Regex(@"(^|;)(\s*)" + prop + @"\s*:[^;]*", RegexOptions.IgnoreCase);
        return re.IsMatch(style) ? re.Replace(style, m => $"{m.Groups[1].Value}{m.Groups[2].Value}{prop}:{value}", 1) : style;
    }

    #endregion

    #region Tables

    private W.TableRowProperties PreservedRowProps(TableRow row)
    {
        var trPr = ParseProps<W.TableRowProperties>(Ooxml.GetOriginalProps(row));
        if (trPr == null) return null;
        // Skipped grid columns aren't modelled by the editor; the rewritten row starts at column 0.
        foreach (var e in trPr.ChildElements.Where(e => e is W.GridBefore or W.GridAfter or W.WidthBeforeTableRow or W.WidthAfterTableRow).ToList())
            e.Remove();
        return trPr.HasChildren ? trPr : null;
    }

    /// <param name="src">The cell (or, for a vertical-merge continuation, the merge's first cell).</param>
    /// <param name="isCell">False for a continuation cell, which has no content or background of its own.</param>
    private W.TableCellProperties PreservedCellProps(TableCell src, bool isCell, double width, int span, W.MergedCellValues? merge)
    {
        if (src == null || ParseProps<W.TableCellProperties>(Ooxml.GetOriginalProps(src)) is not W.TableCellProperties tcPr) return null;

        // Percentage/auto widths are kept; fixed ones follow the (possibly resized) grid.
        var tcW = tcPr.TableCellWidth;
        if (tcW?.Type == null || tcW.Type.Value == W.TableWidthUnitValues.Dxa)
            tcPr.TableCellWidth = new W.TableCellWidth { Width = Units.PxToTwips(width).ToString(), Type = W.TableWidthUnitValues.Dxa };
        tcPr.GridSpan = span > 1 ? new W.GridSpan { Val = span } : null;
        tcPr.VerticalMerge = merge == null ? null : merge == W.MergedCellValues.Restart ? new W.VerticalMerge { Val = merge.Value } : new W.VerticalMerge(); // continuation: bare, as Word writes it

        if (isCell && TableOps.GetCellProps(src) == null) // with a table model the shading comes from the model (DocxWriterTables.cs)
        {
            Color? current = src.Background is SolidColorBrush { Color.A: > 0 } bg ? bg.Color : null;
            Color? original = null;
            var fill = tcPr.Shading?.Fill?.Value;
            if (fill is { Length: 6 } && int.TryParse(fill, NumberStyles.HexNumber, null, out var rgb))
                original = Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
            if (current != original)
                tcPr.Shading = current is Color c ? new W.Shading { Val = W.ShadingPatternValues.Clear, Color = "auto", Fill = Hex(c) } : null;
        }
        return tcPr;
    }

    #endregion

    #region Section, numbering, cleanup

    /// <summary>
    /// An original section (columns, borders, line numbering...) with what the model changed written back: page size and
    /// margins always; with a SectionInfo also w:type, w:titlePg, w:pgNumType/@w:start, header/footer distances and references.
    /// </summary>
    /// <param name="sect">A copy of the original w:sectPr; it is modified and returned.</param>
    private W.SectionProperties PreservedSection(W.SectionProperties sect, SectionInfo info, PageSetup page)
    {
        var size = sect.GetFirstChild<W.PageSize>();
        if (size == null) { size = new W.PageSize(); Put(sect, size); }
        var w = (uint)Units.PxToTwips(page.Width);
        var h = (uint)Units.PxToTwips(page.Height);
        if (size.Width?.Value != w) size.Width = w;
        if (size.Height?.Value != h) size.Height = h;
        var wasLandscape = size.Orient?.Value == W.PageOrientationValues.Landscape;
        if (wasLandscape != page.IsLandscape) size.Orient = page.IsLandscape ? W.PageOrientationValues.Landscape : null;

        var m = page.Margins;
        var mar = sect.GetFirstChild<W.PageMargin>();
        if (mar == null)
        {
            mar = new W.PageMargin { Header = 720U, Footer = 720U, Gutter = 0U };
            Put(sect, mar);
        }
        int top = Units.PxToTwips(m.Top), bottom = Units.PxToTwips(m.Bottom);
        uint left = (uint)Units.PxToTwips(m.Left), right = (uint)Units.PxToTwips(m.Right);
        if (mar.Top == null || Math.Abs(mar.Top.Value) != top) mar.Top = top;       // the reader drops the sign
        if (mar.Bottom == null || Math.Abs(mar.Bottom.Value) != bottom) mar.Bottom = bottom;
        if (mar.Left?.Value != left) mar.Left = left;
        if (mar.Right?.Value != right) mar.Right = right;
        mar.Header ??= 720U;
        mar.Footer ??= 720U;
        mar.Gutter ??= 0U;
        if (info == null) return sect;

        var hd = (uint)Units.PxToTwips(info.HeaderDistance);
        var fd = (uint)Units.PxToTwips(info.FooterDistance);
        if (mar.Header.Value != hd) mar.Header = hd;
        if (mar.Footer.Value != fd) mar.Footer = fd;

        if (DocxReader.ParseStart(sect.GetFirstChild<W.SectionType>()?.Val?.InnerText) != info.Start)
            Put(sect, info.Start == SectionStart.NextPage ? null : new W.SectionType { Val = SectionMark(info.Start) });

        var title = sect.GetFirstChild<W.TitlePage>();
        if ((title != null && (title.Val == null || title.Val.Value)) != info.DifferentFirstPage)
            Put(sect, info.DifferentFirstPage ? new W.TitlePage() : null);

        var numType = sect.GetFirstChild<W.PageNumberType>();
        if (numType?.Start?.Value != info.PageNumberStart)
        {
            if (numType == null) Put(sect, numType = new W.PageNumberType());
            numType.Start = info.PageNumberStart is int n ? new Int32Value(n) : null;
            if (!numType.HasAttributes && !numType.HasChildren) numType.Remove();
        }

        // References: rewritten only when the set differs from the original one.
        var current = sect.ChildElements.OfType<W.HeaderFooterReferenceType>()
            .Select(r => (r is W.HeaderReference, r.Type?.InnerText ?? "default", r.Id?.Value)).ToHashSet();
        var wanted = References(info).Cast<W.HeaderFooterReferenceType>().ToList();
        if (!current.SetEquals(wanted.Select(r => (r is W.HeaderReference, r.Type?.InnerText ?? "default", r.Id?.Value))))
        {
            foreach (var r in sect.ChildElements.OfType<W.HeaderFooterReferenceType>().ToList()) r.Remove();
            for (int i = wanted.Count - 1; i >= 0; i--) sect.PrependChild(wanted[i]);
        }
        return sect;
    }

    /// <summary>Adds definitions for lists the user created, numbered above the package's existing ones.</summary>
    private void WriteNewNumbering()
    {
        var defs = _lists.Where(d => !d.Existing).ToList();
        if (defs.Count == 0) return;

        var part = _main.NumberingDefinitionsPart;
        W.Numbering numbering = null;
        if (part == null) part = _main.AddNewPart<NumberingDefinitionsPart>();
        else numbering = ReadXml(part) != null ? part.Numbering : null;
        if (numbering == null) part.Numbering = numbering = new W.Numbering();

        var maxAbs = numbering.Elements<W.AbstractNum>().Select(a => a.AbstractNumberId?.Value ?? 0).DefaultIfEmpty(-1).Max();
        var firstNum = numbering.GetFirstChild<W.NumberingInstance>();
        var cleanup = numbering.GetFirstChild<W.NumberingIdMacAtCleanup>();
        foreach (var def in defs.Where(d => d.ExistingAbstract < 0))
        {
            def.AbstractId = ++maxAbs;
            var abs = BuildAbstractNum(def);
            // Schema order: numPicBullet*, abstractNum*, num*, numIdMacAtCleanup?
            if (firstNum != null) numbering.InsertBefore(abs, firstNum);
            else if (cleanup != null) numbering.InsertBefore(abs, cleanup);
            else numbering.Append(abs);
        }
        foreach (var def in defs)
        {
            var num = NumInstance(def); // with a start override for restarts (DocxWriterStyles.cs)
            if (cleanup != null) numbering.InsertBefore(num, cleanup); else numbering.Append(num);
        }
        numbering.Save();
    }

    /// <summary>Drops main-part pictures and hyperlink targets the new body no longer references.</summary>
    private void RemoveUnusedRelationships(WordprocessingDocument pkg)
    {
        var xml = _main.Document.OuterXml;
        bool Used(string id) => xml.Contains("\"" + id + "\"") || xml.Contains("'" + id + "'");

        foreach (var rel in _main.HyperlinkRelationships.Where(r => !Used(r.Id)).ToList())
            _main.DeleteReferenceRelationship(rel);

        var others = pkg.GetAllParts().Where(p => p != _main).ToList();
        foreach (var pair in _main.Parts.Where(p => p.OpenXmlPart is ImagePart && !Used(p.RelationshipId)).ToList())
        {
            if (others.Any(o => o.Parts.Any(c => c.OpenXmlPart == pair.OpenXmlPart))) continue; // still used by a header etc.
            _main.DeletePart(pair.RelationshipId);
        }
    }

    #endregion
}
