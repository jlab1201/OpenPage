using System.Windows;
using System.Windows.Documents;

namespace OpenPage.Document;

/*
 * Phase 3 contract: sections, headers and footers ("real pages").
 *
 * A document is a list of sections. Every section except the last ends at a paragraph that carries it in the
 * attached property DocumentSections.Section (OOXML: w:p/w:pPr/w:sectPr). The last section is
 * DocumentSections.Final (OOXML: w:body/w:sectPr). Because the SectionInfo lives ON the paragraph, deleting that
 * paragraph merges the section into the next one, exactly like deleting a section break in Word. If the same
 * SectionInfo instance ends up on several paragraphs (e.g. Enter copied local values when splitting), only the
 * LAST of them counts (Enumerate takes care of that).
 *
 * Headers/footers are editable FlowDocuments (HeaderFooterContent.Document). Inside them, PAGE / NUMPAGES fields are
 * plain Runs with Ooxml-style attached property DocumentSections.FieldCode = "PAGE" or "NUMPAGES" whose Text is the
 * cached result; the page view substitutes the real number when it renders each page. A section that doesn't define
 * a header/footer type inherits it from the previous section (Word's "Link to Previous"); see Resolve.
 *
 * Who does what:
 *  - DocxReader fills LoadedDocument.Sections (page setup, header/footer documents, title page, distances,
 *    page-number restarts, original sectPr XML) and attaches SectionInfo to section-ending paragraphs.
 *  - DocxWriter writes sectPr from SectionInfo (preserve mode: starts from OriginalXml and updates only what
 *    changed) and rewrites a header/footer part only when HeaderFooterContent.IsDirty.
 *  - The page view (MainWindow.Pages.cs) lays out pages per section and renders the resolved headers/footers.
 *  - The display uses ONE page setup for all pages: DocumentSections.Final.Page (same instance as MainWindow._page).
 */

public enum HeaderFooterKind { Header, Footer }

public enum HeaderFooterType { Default, First, Even }

/// <summary>How a section starts (OOXML w:type of the section's own sectPr).</summary>
public enum SectionStart { NextPage, Continuous, EvenPage, OddPage }

/// <summary>One header or footer: its editable content plus where it came from.</summary>
public sealed class HeaderFooterContent
{
    public FlowDocument Document { get; set; }

    /// <summary>Relationship id of the original header/footer part in the main document part (preserve mode); null when created here.</summary>
    public string RelationshipId { get; set; }

    /// <summary>Set by the editing UI whenever Document changes; the writer only rewrites dirty parts.</summary>
    public bool IsDirty { get; set; }
}

/// <summary>Properties of one section (OOXML w:sectPr).</summary>
public sealed class SectionInfo
{
    public PageSetup Page { get; set; } = new();
    public SectionStart Start { get; set; } = SectionStart.NextPage;

    /// <summary>w:titlePg: the first page of the section uses the First header/footer.</summary>
    public bool DifferentFirstPage { get; set; }

    /// <summary>Distance from the top edge to the header / bottom edge to the footer, in DIPs (w:pgMar header/footer).</summary>
    public double HeaderDistance { get; set; } = 48;
    public double FooterDistance { get; set; } = 48;

    /// <summary>w:pgNumType w:start: page numbering restarts at this number; null continues from the previous section.</summary>
    public int? PageNumberStart { get; set; }

    /// <summary>Only the types this section defines itself; missing types are inherited from the previous section.</summary>
    public Dictionary<(HeaderFooterKind Kind, HeaderFooterType Type), HeaderFooterContent> HeadersFooters { get; } = new();

    /// <summary>Original w:sectPr OuterXml (preserve mode); null for sections created in OpenPage.</summary>
    public string OriginalXml { get; set; }

    /// <summary>A new section that continues this one's layout and inherits its headers/footers (Word's Insert › Section Break).</summary>
    public SectionInfo CloneForNewSection() => new()
    {
        Page = Page.Clone(),
        Start = Start,
        HeaderDistance = HeaderDistance,
        FooterDistance = FooterDistance,
    };
}

public sealed class DocumentSections
{
    /// <summary>The last section (w:body/w:sectPr). Final.Page is the display page setup.</summary>
    public SectionInfo Final { get; set; } = new();

    /// <summary>w:evenAndOddHeaders in settings.xml: even pages use the Even header/footer.</summary>
    public bool DifferentOddEven { get; set; }

    /// <summary>Set when DifferentOddEven changes, so the writer updates settings.xml.</summary>
    public bool IsDirty { get; set; }

    public static DocumentSections ForPage(PageSetup page) => new() { Final = new SectionInfo { Page = page } };

    #region Attached properties

    /// <summary>On a Paragraph: the section this paragraph ends (OOXML w:pPr/w:sectPr).</summary>
    public static readonly DependencyProperty SectionProperty =
        DependencyProperty.RegisterAttached("Section", typeof(SectionInfo), typeof(DocumentSections), new PropertyMetadata(null));

    public static SectionInfo GetSection(DependencyObject o) => (SectionInfo)o.GetValue(SectionProperty);
    public static void SetSection(DependencyObject o, SectionInfo value) => o.SetValue(SectionProperty, value);

    /// <summary>On a Run inside a header/footer: "PAGE" or "NUMPAGES"; the Run's text is replaced when rendered.</summary>
    public static readonly DependencyProperty FieldCodeProperty =
        DependencyProperty.RegisterAttached("FieldCode", typeof(string), typeof(DocumentSections), new PropertyMetadata(null));

    public static string GetFieldCode(DependencyObject o) => (string)o.GetValue(FieldCodeProperty);
    public static void SetFieldCode(DependencyObject o, string value) => o.SetValue(FieldCodeProperty, value);

    /// <summary>
    /// On a field Run read from a .docx: OuterXml of the original field (a w:fldSimple, or the w:r sequence from fldChar
    /// begin to end). Preserve mode re-emits it verbatim while the run's formatting and FieldCode are unchanged.
    /// </summary>
    public static readonly DependencyProperty FieldXmlProperty =
        DependencyProperty.RegisterAttached("FieldXml", typeof(string), typeof(DocumentSections), new PropertyMetadata(null));

    public static string GetFieldXml(DependencyObject o) => (string)o.GetValue(FieldXmlProperty);
    public static void SetFieldXml(DependencyObject o, string value) => o.SetValue(FieldXmlProperty, value);

    #endregion

    /// <summary>The sections in document order (Enumerate without the end paragraphs).</summary>
    public List<SectionInfo> Ordered(FlowDocument doc) => Enumerate(doc).Select(s => s.Section).ToList();

    /// <summary>
    /// Sections in document order with the paragraph that ends each one (null for Final). When one SectionInfo is
    /// attached to several paragraphs, only the last occurrence counts.
    /// </summary>
    public List<(SectionInfo Section, Paragraph End)> Enumerate(FlowDocument doc)
    {
        var found = new List<(SectionInfo Section, Paragraph End)>();
        if (doc != null)
        {
            foreach (var p in DocHelpers.AllParagraphs(doc.Blocks))
            {
                if (GetSection(p) is not SectionInfo s || ReferenceEquals(s, Final)) continue;
                found.RemoveAll(f => ReferenceEquals(f.Section, s));
                found.Add((s, p));
            }
        }
        found.Add((Final, null));
        return found;
    }

    /// <summary>The field code of a PAGE / NUMPAGES field instruction (e.g. "PAGE \* MERGEFORMAT"), or null for other fields.</summary>
    public static string PageFieldCode(string instruction)
    {
        var first = instruction?.Trim().Split(new[] { ' ', '\t', '\\' }, 2)[0].ToUpperInvariant();
        return first is "PAGE" or "NUMPAGES" ? first : null;
    }

    /// <summary>
    /// The header/footer shown on a page, following Word's rules: the first page of a section with DifferentFirstPage
    /// uses First, even pages use Even when DifferentOddEven, otherwise Default; a type the section doesn't define is
    /// inherited from the previous section. Null means the page has no header/footer.
    /// </summary>
    /// <param name="ordered">Sections in document order (from Enumerate).</param>
    public HeaderFooterContent Resolve(IReadOnlyList<SectionInfo> ordered, int sectionIndex, HeaderFooterKind kind,
                                       bool firstPageOfSection, int pageNumber)
    {
        if (ordered == null || ordered.Count == 0) return null;
        sectionIndex = Math.Clamp(sectionIndex, 0, ordered.Count - 1);
        var type = firstPageOfSection && ordered[sectionIndex].DifferentFirstPage ? HeaderFooterType.First
                 : DifferentOddEven && pageNumber % 2 == 0 ? HeaderFooterType.Even
                 : HeaderFooterType.Default;
        for (int i = sectionIndex; i >= 0; i--)
            if (ordered[i].HeadersFooters.TryGetValue((kind, type), out var content)) return content;
        return null;
    }
}
