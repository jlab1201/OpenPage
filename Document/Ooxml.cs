using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace OpenPage.Document;

/*
 * Phase 2 contract between DocxReader (fills these in) and DocxWriter (uses them in "preserve mode").
 *
 * When a .docx is opened, the original package bytes are kept (LoadedDocument.SourcePackage). Saving back to .docx
 * re-opens a copy of that package and replaces ONLY the body; every other part (headers, footers, comments,
 * footnotes, styles, theme, settings, numbering) is kept. Inside the body:
 *
 *  - Paragraph/Run/Table/TableRow/TableCell remember their ORIGINAL property element (w:pPr, w:rPr, w:tblPr, w:trPr,
 *    w:tcPr) as OuterXml in Ooxml.OriginalProps, plus a snapshot of the WPF values the reader applied
 *    (Ooxml.Snapshot). The writer compares current WPF values to the snapshot: unchanged properties keep the
 *    original XML elements as-is; changed ones are written explicitly. Elements without a snapshot (typed/created
 *    by the user) are written the normal way.
 *  - Content the editor can't edit is kept as an InlineUIContainer whose Child is an OpaqueElement. Its Xml holds
 *    the OuterXml of one or more consecutive PARAGRAPH-CHILD elements (e.g. w:r, w:bookmarkStart, w:commentRangeStart,
 *    w:del, m:oMath). Run-internal content (fldChar, instrText, a non-picture w:drawing, footnoteReference...) is
 *    stored as a complete w:r (with its w:rPr) so it can be re-emitted verbatim between paragraph children.
 *  - Pictures keep their original w:r (with w:drawing/w:pict) in ImageData.OriginalRunXml; if the picture wasn't
 *    resized the writer re-emits it verbatim (relationship ids are still valid in the copied package).
 *  - Lists created from an existing numbering definition carry Ooxml.NumId; the writer reuses that w:numId.
 *  - Paragraph.Tag holds the ORIGINAL paragraph style id (any style, not just DocStyles); Ooxml.OutlineLevel holds
 *    the heading level resolved from the style chain (-1 = not a heading) for the navigation pane.
 */

/// <summary>Values the reader applied to a Run, used to detect user changes.</summary>
public sealed record RunSnapshot(
    string Font, double Size, FontWeight Weight, FontStyle Style, Color Foreground, Color? Background,
    bool Underline, bool Strike, BaselineAlignment Baseline);

/// <summary>Values the reader applied to a Paragraph, used to detect user changes.</summary>
public sealed record ParagraphSnapshot(
    string StyleId, TextAlignment Alignment, Thickness Margin, double TextIndent, double LineHeight,
    LineStackingStrategy LineStacking, bool PageBreakBefore,
    string Font, double Size, FontWeight Weight, FontStyle Style, Color Foreground);

/// <summary>What an opaque element represents; drives how the reader displays it.</summary>
public enum OpaqueKind
{
    Hidden,         // bookmarks, field codes, comment ranges, permissions: zero-width, invisible
    Comment,        // w:commentReference run: small comment marker, tooltip shows the comment
    Note,           // footnote/endnote reference run: superscript number, tooltip shows the note
    Deleted,        // w:del: tracked deletion, shown as red strikethrough text
    Equation,       // m:oMath / m:oMathPara
    Drawing,        // shape, chart, text box, SmartArt, OLE object... (non-picture graphics)
}

/// <summary>Placeholder for content OpenPage keeps but can't edit. Lives inside an InlineUIContainer.</summary>
public class OpaqueElement : Border
{
    /// <summary>OuterXml of one or more consecutive paragraph-child OOXML elements, re-emitted verbatim on save.</summary>
    public string Xml { get; }

    public OpaqueKind Kind { get; }

    public OpaqueElement(string xml, OpaqueKind kind)
    {
        Xml = xml;
        Kind = kind;
        Focusable = false;
    }
}

public static class Ooxml
{
    /// <summary>Original w:pPr / w:rPr / w:tblPr / w:trPr / w:tcPr OuterXml (null when the element had none).</summary>
    public static readonly DependencyProperty OriginalPropsProperty =
        DependencyProperty.RegisterAttached("OriginalProps", typeof(string), typeof(Ooxml), new PropertyMetadata(null));

    public static string GetOriginalProps(DependencyObject o) => (string)o.GetValue(OriginalPropsProperty);
    public static void SetOriginalProps(DependencyObject o, string value) => o.SetValue(OriginalPropsProperty, value);

    /// <summary>RunSnapshot on Runs, ParagraphSnapshot on Paragraphs.</summary>
    public static readonly DependencyProperty SnapshotProperty =
        DependencyProperty.RegisterAttached("Snapshot", typeof(object), typeof(Ooxml), new PropertyMetadata(null));

    public static object GetSnapshot(DependencyObject o) => o.GetValue(SnapshotProperty);
    public static void SetSnapshot(DependencyObject o, object value) => o.SetValue(SnapshotProperty, value);

    /// <summary>Original w:numId of a List built from an existing numbering definition (0 = none).</summary>
    public static readonly DependencyProperty NumIdProperty =
        DependencyProperty.RegisterAttached("NumId", typeof(int), typeof(Ooxml), new PropertyMetadata(0));

    public static int GetNumId(DependencyObject o) => (int)o.GetValue(NumIdProperty);
    public static void SetNumId(DependencyObject o, int value) => o.SetValue(NumIdProperty, value);

    /// <summary>Heading level (0-based) from the paragraph's style chain; -1 when not a heading.</summary>
    public static readonly DependencyProperty OutlineLevelProperty =
        DependencyProperty.RegisterAttached("OutlineLevel", typeof(int), typeof(Ooxml), new PropertyMetadata(-1));

    public static int GetOutlineLevel(DependencyObject o) => (int)o.GetValue(OutlineLevelProperty);
    public static void SetOutlineLevel(DependencyObject o, int value) => o.SetValue(OutlineLevelProperty, value);

    /// <summary>Takes a snapshot of a run's current formatting (used by the reader after applying it).</summary>
    public static RunSnapshot CaptureRun(Run r)
    {
        var deco = r.TextDecorations;
        return new RunSnapshot(
            r.FontFamily?.Source, r.FontSize, r.FontWeight, r.FontStyle,
            (r.Foreground as SolidColorBrush)?.Color ?? Colors.Black,
            (r.Background as SolidColorBrush)?.Color,
            deco?.Any(d => d.Location == TextDecorationLocation.Underline) == true,
            deco?.Any(d => d.Location == TextDecorationLocation.Strikethrough) == true,
            r.BaselineAlignment);
    }

    /// <summary>Takes a snapshot of a paragraph's current formatting (used by the reader after applying it).</summary>
    public static ParagraphSnapshot CaptureParagraph(Paragraph p) => new(
        p.Tag as string, p.TextAlignment, p.Margin, p.TextIndent, p.LineHeight, p.LineStackingStrategy, p.BreakPageBefore,
        p.FontFamily?.Source, p.FontSize, p.FontWeight, p.FontStyle, (p.Foreground as SolidColorBrush)?.Color ?? Colors.Black);
}
