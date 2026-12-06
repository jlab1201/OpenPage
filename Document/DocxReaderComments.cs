using System.Globalization;
using System.Windows.Documents;
using System.Windows.Media;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace OpenPage.Document;

/*
 * DocxReader: comments (model: Review.cs, operations: CommentOps.cs).
 *
 *  - comments.xml: one CommentInfo per w:comment (author, initials, date, original OuterXml); its content is converted
 *    with the same block machinery as the body, using the comments part's relationships (links, pictures). Word's
 *    w:annotationRef run is dropped from the content (the writer adds it back).
 *  - commentsExtended.xml (w15:commentEx): done flag and reply parent, matched through the w14:paraId of the comment's
 *    last paragraph (CommentInfo.ParaId).
 *  - Body: w:commentRangeStart / w:commentRangeEnd / the w:commentReference run become CommentAnchor markers holding the
 *    original XML. Markers of a comment that isn't in comments.xml stay plain opaque content (kept verbatim).
 *  - Date: Word writes local time marked "Z"; it is read as wall-clock time (Kind = Unspecified), like Word shows it.
 */
public partial class DocxReader
{
    private readonly Dictionary<string, CommentInfo> _commentById = new();

    private void ReadComments()
    {
        WordprocessingCommentsPart part;
        W.Comments comments;
        try
        {
            part = _main.WordprocessingCommentsPart;
            comments = part?.Comments;
        }
        catch
        {
            return; // unreadable comments part: markers stay opaque and the part is kept as it is
        }
        if (comments == null) return;

        var byParaId = new Dictionary<string, CommentInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in comments.Elements<W.Comment>())
        {
            var id = c.Id?.Value;
            if (id == null || !int.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) || _commentById.ContainsKey(id)) continue;
            var info = new CommentInfo
            {
                Id = n,
                Author = Attr(c, "author") ?? "",
                Initials = Attr(c, "initials"),
                Date = ParseCommentDate(Attr(c, "date")),
                OriginalXml = c.OuterXml,
                ParaId = c.Descendants<W.Paragraph>().LastOrDefault()?.ParagraphId?.Value,
            };
            try { info.Content = ConvertCommentContent(c, part); }
            catch { info.Content = CommentOps.CreateContent(null, BlockText(c)); }
            _review.Comments.Add(info);
            _commentById[id] = info;
            if (!string.IsNullOrEmpty(info.ParaId)) byParaId[info.ParaId] = info;
        }

        try
        {
            var ex = _main.WordprocessingCommentsExPart?.RootElement;
            foreach (var e in ex?.ChildElements.Where(e => e.LocalName == "commentEx") ?? Enumerable.Empty<OpenXmlElement>())
            {
                if (Attr(e, "paraId") is not string pid || !byParaId.TryGetValue(pid, out var info)) continue;
                info.Done = Attr(e, "done") is "1" or "true" or "on";
                if (Attr(e, "paraIdParent") is string parent && byParaId.TryGetValue(parent, out var p) && p != info) info.Parent = p;
            }
            // A broken file could make a parent cycle; such comments become top-level.
            foreach (var info in _review.Comments)
            {
                var seen = new HashSet<CommentInfo> { info };
                for (var p = info.Parent; p != null; p = p.Parent)
                    if (!seen.Add(p)) { info.Parent = null; break; }
            }
        }
        catch
        {
            // Without commentsExtended every comment is open and top-level.
        }
    }

    private static DateTime? ParseCommentDate(string s)
    {
        if (string.IsNullOrEmpty(s)) return null;
        if (!DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var d)) return null;
        return DateTime.SpecifyKind(d, DateTimeKind.Unspecified);
    }

    /// <summary>Converts a comment's paragraphs/tables like a header part: same machinery, the comments part's relationships.</summary>
    private FlowDocument ConvertCommentContent(W.Comment comment, OpenXmlPart part)
    {
        var saved = (_part, _inHeaderFooter, _pendingPageBreak, Fields: _fieldStack.ToList(), Counters: new Dictionary<int, int>(_listCounters));
        _part = part;
        _inHeaderFooter = false;
        _pendingPageBreak = false;
        _fieldStack.Clear();
        _listCounters.Clear();
        try
        {
            var doc = CommentOps.CreateContent();
            doc.Blocks.Clear();
            doc.FontFamily = new FontFamily(_defaults.Font ?? DocStyles.DefaultFont);
            ConvertBlocks(comment.ChildElements, doc.Blocks, null);
            CommentOps.StripAnnotationRef(doc);
            if (doc.Blocks.Count == 0) doc.Blocks.Add(new Paragraph { Tag = CommentOps.CommentTextStyle });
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

    /// <summary>A CommentAnchor for a w:commentRangeStart / w:commentRangeEnd element; null when its comment is unknown.</summary>
    private Inline CommentRangeMarker(OpenXmlElement el)
    {
        if (Attr(el, "id") is not string id || !_commentById.TryGetValue(id, out var info)) return null;
        var marker = el.LocalName == "commentRangeStart" ? CommentMarker.Start : CommentMarker.End;
        return CommentOps.CreateAnchor(info, marker, el.CloneNode(true).OuterXml);
    }

    /// <summary>A CommentAnchor for a w:commentReference (xml = the complete w:r); null when its comment is unknown.</summary>
    private Inline CommentReferenceMarker(string runXml, string id)
    {
        if (id == null || !_commentById.TryGetValue(id, out var info)) return null;
        return CommentOps.CreateAnchor(info, CommentMarker.Reference, runXml);
    }

    /// <summary>Hidden markers are merged into one opaque element, except comment markers (each is its own anchor).</summary>
    private static bool Mergeable(OpaqueElement o) => o is not CommentAnchor;
}
