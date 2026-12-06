using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Documents;
using System.Xml;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace OpenPage.Document;

/*
 * DocxWriter: tracked changes (Phase 4, see Review.cs and RevisionOps.cs).
 *  - Every leaf inline (Run, LineBreak, picture, opaque placeholder) whose revision key is set is written inside a
 *    w:ins / w:del; adjacent inlines with the same key share one wrapper. Text of a deleted run is w:delText.
 *  - Ids: a wrapper keeps the original w:id (and its original attributes, e.g. the exact w:date text) the first time its
 *    revision is written; any other wrapper gets a new id above every w:id already used in the package, so ids stay
 *    unique.
 *  - Content inside w:del uses delText / delInstrText; outside it, t / instrText (an opaque field run that was deleted
 *    and then rejected, or newly deleted, is converted).
 *  - DocumentReview.TrackRevisions → settings.xml w:trackRevisions (preserve mode: only when review.IsDirty and the value
 *    differs; new files: a settings part when tracking is on).
 */
public partial class DocxWriter
{
    private OpenXmlCompositeElement _revWrapper; // last wrapper written, reused by the next inline with the same key
    private int _revWrapperKey;
    private readonly HashSet<int> _revKeysWritten = new();
    private readonly HashSet<int> _revIdsUsed = new();
    private int _nextRevId = -1;

    /// <summary>Where a leaf inline goes: the target itself, or a w:ins / w:del (new or the previous one) inside it.</summary>
    private OpenXmlCompositeElement RevisionTarget(OpenXmlCompositeElement target, Inline inline)
    {
        if (inline is Span) return target; // hyperlinks/spans can't sit in w:ins; their content is wrapped inside them
        var key = RevisionStore.KeyOf(inline);
        var info = RevisionStore.FromKey(key);
        if (info == null) return target;
        if (_revWrapper != null && _revWrapperKey == key && ReferenceEquals(target.LastChild, _revWrapper)) return _revWrapper;

        OpenXmlCompositeElement wrapper = info.Kind == RevisionKind.Insert ? new W.InsertedRun() : new W.DeletedRun();
        var original = RevisionStore.OriginalOf(key);
        if (original != null)
            foreach (var (prefix, local, ns, value) in original.Items)
                wrapper.SetAttribute(new OpenXmlAttribute(prefix, local, ns, value));
        else
        {
            if (!string.IsNullOrEmpty(info.Author)) wrapper.SetAttribute(new OpenXmlAttribute("w", "author", WNs, info.Author));
            if (info.Date is DateTime d)
                wrapper.SetAttribute(new OpenXmlAttribute("w", "date", WNs, d.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)));
        }
        if (string.IsNullOrEmpty(wrapper.GetAttributes().FirstOrDefault(a => a.LocalName == "author").Value))
            wrapper.SetAttribute(new OpenXmlAttribute("w", "author", WNs, "Unknown"));
        wrapper.SetAttribute(new OpenXmlAttribute("w", "id", WNs, RevisionId(key, info).ToString(CultureInfo.InvariantCulture)));

        target.Append(wrapper);
        _revWrapper = wrapper;
        _revWrapperKey = key;
        return wrapper;
    }

    /// <summary>After an inline was written into <paramref name="dest"/>: drops empty wrappers, fixes del/normal text elements.</summary>
    private void FinishRevisionTarget(OpenXmlCompositeElement target, OpenXmlCompositeElement dest, Inline inline)
    {
        if (!ReferenceEquals(dest, target))
        {
            if (!dest.HasChildren)
            {
                dest.Remove();
                if (ReferenceEquals(_revWrapper, dest)) _revWrapper = null;
                return;
            }
            if (dest is W.DeletedRun) ToDeleted(dest);
            else ToNormal(dest);
        }
        else if (inline is InlineUIContainer { Child: OpaqueElement } && target.LastChild is OpenXmlCompositeElement last)
            ToNormal(last); // a placeholder that used to be deleted (rejected deletion)
    }

    /// <summary>w:t → w:delText and w:instrText → w:delInstrText in content written inside a w:del.</summary>
    private static void ToDeleted(OpenXmlElement root)
    {
        foreach (var t in root.Descendants<W.Text>().ToList())
            t.Parent.ReplaceChild(new W.DeletedText(t.Text) { Space = t.Space }, t);
        foreach (var c in root.Descendants<W.FieldCode>().ToList())
            c.Parent.ReplaceChild(new W.DeletedFieldCode(c.Text) { Space = c.Space }, c);
    }

    /// <summary>The reverse, except inside nested w:del / w:moveFrom (kept verbatim).</summary>
    private static void ToNormal(OpenXmlElement root)
    {
        static bool InDeletion(OpenXmlElement e, OpenXmlElement stop)
        {
            for (var p = e.Parent; p != null && !ReferenceEquals(p, stop.Parent); p = p.Parent)
                if (p is W.DeletedRun or W.MoveFromRun) return true;
            return false;
        }
        foreach (var t in root.Descendants<W.DeletedText>().Where(t => !InDeletion(t, root)).ToList())
            t.Parent.ReplaceChild(new W.Text(t.Text) { Space = t.Space }, t);
        foreach (var c in root.Descendants<W.DeletedFieldCode>().Where(c => !InDeletion(c, root)).ToList())
            c.Parent.ReplaceChild(new W.FieldCode(c.Text) { Space = c.Space }, c);
    }

    /// <summary>A w:t, or a w:delText for a run that is a tracked deletion.</summary>
    private static OpenXmlElement RunText(Run run, string text) =>
        RevisionStore.Get(run)?.Kind == RevisionKind.Delete
            ? new W.DeletedText(text) { Space = SpaceProcessingModeValues.Preserve }
            : new W.Text(text) { Space = SpaceProcessingModeValues.Preserve };

    private int RevisionId(int key, RevisionInfo info)
    {
        if (_revKeysWritten.Add(key) && info.Id > 0 && _revIdsUsed.Add(info.Id)) return info.Id;
        if (_nextRevId < 0) _nextRevId = Math.Max(RevisionStore.MaxOriginalId, _preserve ? MaxPackageId() : 0) + 1;
        while (!_revIdsUsed.Add(_nextRevId)) _nextRevId++;
        return _nextRevId++;
    }

    /// <summary>Largest w:id of any element in the original package parts that can hold annotations.</summary>
    private int MaxPackageId()
    {
        var max = 0;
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
                    if (r.NodeType == XmlNodeType.Element && int.TryParse(r.GetAttribute("id", WNs), out var id))
                        max = Math.Max(max, id);
            }
            catch (Exception ex) when (ex is XmlException or IOException) { }
        }
        return max;
    }

    /// <summary>Preserve mode: w:trackRevisions follows the model (settings.xml untouched unless review.IsDirty and it differs).</summary>
    private void UpdateRevisionSettings()
    {
        if (_review?.IsDirty != true) return;
        var part = _main.DocumentSettingsPart;
        if (part == null)
        {
            if (!_review.TrackRevisions) return;
            part = _main.AddNewPart<DocumentSettingsPart>();
            part.Settings = new W.Settings(new W.TrackRevisions());
            part.Settings.Save();
            return;
        }
        var settings = ReadXml(part) != null ? part.Settings : null;
        if (settings == null) part.Settings = settings = new W.Settings();
        var current = settings.GetFirstChild<W.TrackRevisions>() is W.TrackRevisions t && (t.Val == null || t.Val.Value);
        if (current == _review.TrackRevisions) return;
        Put(settings, _review.TrackRevisions ? new W.TrackRevisions() : null);
        settings.Save();
    }

    /// <summary>New package: a settings part with w:trackRevisions when tracking is on.</summary>
    private void WriteRevisionSettingsNew()
    {
        if (_review?.TrackRevisions != true) return;
        var part = _main.DocumentSettingsPart;
        if (part == null)
        {
            part = _main.AddNewPart<DocumentSettingsPart>();
            part.Settings = new W.Settings();
        }
        Put(part.Settings, new W.TrackRevisions());
        part.Settings.Save();
    }
}
