using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using DocumentFormat.OpenXml;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace OpenPage.Document;

/*
 * DocxReader: tracked changes (Phase 4, see Review.cs and RevisionOps.cs).
 *  - w:ins / w:del (run level): their content is converted like any other paragraph content, and every inline added
 *    meanwhile (runs, line breaks, pictures, and the opaque placeholders of fields, comment/note references...) gets the
 *    revision key. w:delText is read as text. The writer wraps keyed inlines in w:ins / w:del again.
 *  - A w:del inside a w:ins (inserted by one author, deleted by another) is kept verbatim as a placeholder that carries
 *    the insertion's key, so both marks survive.
 *  - Revisions OpenPage doesn't edit stay verbatim: moveFrom/moveTo (placeholders), rPrChange/pPrChange, paragraph-mark
 *    ins/del, table row/cell revisions and numbering changes (they live in the original property XML, see Ooxml.cs).
 *  - w:trackRevisions in settings.xml → DocumentReview.TrackRevisions.
 */
public partial class DocxReader
{
    /// <summary>Revision key given to inlines added while converting the content of a w:ins / w:del (0 = none).</summary>
    private int _revisionKey;

    private static readonly HashSet<string> PropertyRevisionMarks = new()
    {
        "rPrChange", "pPrChange", "sectPrChange", "tblPrChange", "tblPrExChange", "trPrChange", "tcPrChange", "tblGridChange",
        "numberingChange", "cellIns", "cellDel", "cellMerge",
    };

    private void ReadRevisionSettings()
    {
        try
        {
            if (_main.DocumentSettingsPart?.Settings?.GetFirstChild<W.TrackRevisions>() is W.TrackRevisions track)
                _review.TrackRevisions = OnOff(track);
        }
        catch
        {
            // A damaged settings part just means "not tracking".
        }
    }

    /// <summary>Info bar entries for revisions OpenPage keeps but doesn't let you accept/reject.</summary>
    private void DetectRevisions(W.Body body, HashSet<string> names)
    {
        if (names.Contains("moveFrom") || names.Contains("moveTo")) _preserved.Add("tracked moves");
        if (names.Overlaps(PropertyRevisionMarks) || body.Descendants<W.Inserted>().Any() || body.Descendants<W.Deleted>().Any())
            _preserved.Add("tracked formatting, paragraph-mark and table changes (Accept/Reject skips them)");
    }

    /// <summary>The revision described by a w:ins / w:del element (attributes are kept for an exact round trip).</summary>
    private static int RevisionKey(OpenXmlElement el, RevisionKind kind)
    {
        var dateText = Attr(el, "date");
        DateTime? date = DateTime.TryParse(dateText, CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d) ? d : null;
        var id = int.TryParse(Attr(el, "id"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;
        var info = new RevisionInfo(kind, Attr(el, "author") ?? "", date, id);
        var attrs = el.GetAttributes().Select(a => (a.Prefix, a.LocalName, a.NamespaceUri, a.Value)).ToList();
        return RevisionStore.KeyOf(info, new RevisionStore.OriginalAttributes(attrs));
    }

    /// <summary>w:ins / w:del inside a paragraph (or hyperlink...).</summary>
    private void ConvertRevision(OpenXmlElement el, Paragraph para, Fmt paraFmt, Uri link)
    {
        var kind = el.LocalName == "del" ? RevisionKind.Delete : RevisionKind.Insert;
        if (_revisionKey != 0)
        {
            // Nested revision (e.g. a deletion of inserted text): kept verbatim inside the outer one.
            AddInline(para, link, kind == RevisionKind.Delete ? DeletedOpaque(el, paraFmt) : MovedOpaque(el, paraFmt, inserted: true));
            return;
        }
        var saved = _revisionKey;
        _revisionKey = RevisionKey(el, kind);
        try { ConvertInlines(el.ChildElements, para, paraFmt, link); }
        finally { _revisionKey = saved; }
    }

    /// <summary>Gives an inline the revision being read (called by AddInline).</summary>
    private void ApplyRevisionKey(Inline inline)
    {
        if (_revisionKey != 0) inline.SetValue(RevisionStore.KeyProperty, _revisionKey);
    }

    /// <summary>A w:moveTo (or a nested w:ins) kept verbatim: its text shown double-underlined.</summary>
    private Inline MovedOpaque(OpenXmlElement el, Fmt fmt, bool inserted = false)
    {
        var text = string.Concat(el.Descendants().Where(d => d.LocalName is "t" or "delText").Select(d => d.InnerText));
        var author = Attr(el, "author");
        var verb = inserted ? "Inserted" : "Moved";
        var color = inserted ? Color.FromRgb(0xB7, 0x1C, 0x1C) : Color.FromRgb(0x2E, 0x7D, 0x32);
        var deco = new TextDecorationCollection(TextDecorations.Underline);
        if (!inserted) deco.Add(new TextDecoration(TextDecorationLocation.Underline, new Pen(new SolidColorBrush(color), 1), 2, TextDecorationUnit.Pixel, TextDecorationUnit.Pixel));
        var block = new TextBlock
        {
            Text = text.Length > 0 ? text : "[" + verb.ToLowerInvariant() + "]",
            FontFamily = new FontFamily(fmt.Font ?? DocStyles.DefaultFont),
            FontSize = Math.Max(1, Units.PtToPx(fmt.SizePt ?? 10)),
            Foreground = new SolidColorBrush(color),
            TextDecorations = deco,
        };
        var box = new OpaqueElement(el.CloneNode(true).OuterXml, OpaqueKind.Deleted)
        {
            Child = block,
            ToolTip = string.IsNullOrEmpty(author) ? verb : $"{verb} by {author}",
        };
        return new InlineUIContainer(box) { BaselineAlignment = BaselineAlignment.Center };
    }
}
