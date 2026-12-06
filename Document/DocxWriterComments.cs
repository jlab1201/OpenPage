using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Documents;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using W = DocumentFormat.OpenXml.Wordprocessing;
using W15 = DocumentFormat.OpenXml.Office2013.Word;

namespace OpenPage.Document;

/*
 * DocxWriter: comments (model: Review.cs, operations: CommentOps.cs).
 *
 *  - PrepareComments (before the body is written) finds the comment markers in the body and in footnotes/endnotes,
 *    decides which comments are alive (CommentOps.Alive) and gives each a w:id (original ids are kept). Markers of
 *    removed comments are dropped; of each kind only a comment's first marker is written; a range needs Start before
 *    End, otherwise only a reference is written; a missing reference is written right after the End marker.
 *  - Body markers: Start → w:commentRangeStart, End → w:commentRangeEnd, Reference → a run with w:commentReference
 *    (+ CommentReference character style). Preserve mode re-emits a marker's original XML while its id is unchanged.
 *  - Parts (WriteCommentParts, after the body): preserve mode leaves comments.xml, commentsExtended.xml,
 *    commentsIds.xml and commentsExtensible.xml byte-identical unless a comment was added, removed (all its markers
 *    deleted), edited, resolved/reopened or renumbered. Then comments.xml is regenerated: unchanged comments re-emit
 *    their original XML verbatim, the others are written from the model (content with the comments part as
 *    relationship context; Word's annotationRef run; CommentText style; w14:paraId on the last paragraph).
 *    commentsExtended (done / paraIdParent, which Word needs to show replies as threads) is rebuilt from the model;
 *    commentsIds / commentsExtensible, when present, keep the entries of surviving comments and get entries for new
 *    ones. No comment left: the comment parts are removed. New-file mode creates comments.xml and commentsExtended.xml.
 *  - Dates: Word writes local time with a "Z" suffix and reads it back the same way; so does OpenPage.
 */
public partial class DocxWriter
{
    private enum AnchorAction { Skip, Write, WriteThenReference, ReferenceInstead }

    private readonly Dictionary<CommentAnchor, AnchorAction> _anchorActions = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<CommentInfo, int> _commentIds = new();
    private List<CommentInfo> _aliveComments = new();
    private bool _commentsChanged;   // the comment parts must be (re)written
    private bool _needCommentStyles; // something written here references CommentText / CommentReference

    private const string CommentReferenceStyle = "CommentReference";
    private const string W14Ns = "http://schemas.microsoft.com/office/word/2010/wordml";

    /// <summary>Decides which comments are written, their ids, and what each body marker becomes.</summary>
    private void PrepareComments(FlowDocument doc)
    {
        _anchorActions.Clear();
        _commentIds.Clear();
        _aliveComments = new List<CommentInfo>();
        _commentsChanged = _needCommentStyles = false;
        if (_review == null) return;

        var anchors = CommentOps.FindAnchors(doc);
        foreach (var note in _review.Footnotes.Concat(_review.Endnotes))
            anchors.AddRange(CommentOps.FindAnchors(note.Content));
        var opaqueIds = CommentOps.IdsInOpaqueContent(doc);
        var alive = CommentOps.Alive(_review, anchors, opaqueIds);
        _aliveComments = _review.Comments.Where(alive.Contains).ToList();

        // Ids: comments referenced from raw XML must keep theirs, then every original id is kept when still unique.
        var used = new HashSet<int>();
        foreach (var c in _aliveComments)
            if (opaqueIds.Contains(c.Id) && used.Add(c.Id)) _commentIds[c] = c.Id;
        foreach (var c in _aliveComments)
            if (!_commentIds.ContainsKey(c) && c.Id >= 0 && used.Add(c.Id)) _commentIds[c] = c.Id;
        var next = used.Count == 0 ? 0 : used.Max() + 1;
        foreach (var c in _aliveComments)
            if (!_commentIds.ContainsKey(c)) { _commentIds[c] = next; used.Add(next++); }

        var index = new Dictionary<CommentAnchor, int>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < anchors.Count; i++) index.TryAdd(anchors[i], i);
        foreach (var group in anchors.Where(a => a.Comment != null && alive.Contains(a.Comment)).GroupBy(a => a.Comment))
        {
            var s = group.FirstOrDefault(a => a.Marker == CommentMarker.Start);
            var e = group.FirstOrDefault(a => a.Marker == CommentMarker.End);
            var r = group.FirstOrDefault(a => a.Marker == CommentMarker.Reference);
            var range = s != null && e != null && index[s] < index[e];
            if (range)
            {
                _anchorActions[s] = AnchorAction.Write;
                _anchorActions[e] = r == null ? AnchorAction.WriteThenReference : AnchorAction.Write;
            }
            if (r != null) _anchorActions[r] = AnchorAction.Write;
            else if (!range && (s ?? e) is CommentAnchor at) _anchorActions[at] = AnchorAction.ReferenceInstead;
        }

        if (_preserve)
        {
            var loaded = _review.Comments.Where(c => c.OriginalXml != null).ToHashSet();
            _commentsChanged = !loaded.SetEquals(alive) ||
                               _aliveComments.Any(c => c.IsDirty || c.OriginalXml == null || _commentIds[c] != c.Id);
        }
        else _commentsChanged = _aliveComments.Count > 0;
        _needCommentStyles = _commentsChanged && _aliveComments.Count > 0
                             || _anchorActions.Values.Any(a => a is AnchorAction.WriteThenReference or AnchorAction.ReferenceInstead)
                             || anchors.Any(a => a.Xml == null && _anchorActions.ContainsKey(a));
    }

    /// <summary>A comment marker in the body (or a note).</summary>
    private void WriteCommentAnchor(CommentAnchor a, OpenXmlCompositeElement target)
    {
        if (!_anchorActions.TryGetValue(a, out var action) || action == AnchorAction.Skip) return;
        var id = _commentIds[a.Comment];
        if (action == AnchorAction.ReferenceInstead)
        {
            target.Append(CommentReferenceRun(id));
            return;
        }
        var count = target.ChildElements.Count;
        if (_preserve && a.Xml != null && id == a.Comment.Id) AppendOpaque(target, a.Xml);
        if (target.ChildElements.Count == count)
        {
            var sid = id.ToString(CultureInfo.InvariantCulture);
            target.Append(a.Marker switch
            {
                CommentMarker.Start => new W.CommentRangeStart { Id = sid },
                CommentMarker.End => new W.CommentRangeEnd { Id = sid },
                _ => CommentReferenceRun(id),
            });
        }
        if (action == AnchorAction.WriteThenReference) target.Append(CommentReferenceRun(id));
    }

    private W.Run CommentReferenceRun(int id)
    {
        var run = new W.Run();
        if (_needCommentStyles || _preserve && _pkgStyles.ContainsKey(CommentReferenceStyle))
            run.Append(new W.RunProperties(new W.RunStyle { Val = CommentReferenceStyle }));
        run.Append(new W.CommentReference { Id = id.ToString(CultureInfo.InvariantCulture) });
        return run;
    }

    /// <summary>Writes (or keeps, or removes) the comment parts; called after the body was written.</summary>
    private void WriteCommentParts()
    {
        if (_review == null) return;
        try
        {
            if (_aliveComments.Count == 0)
            {
                // Every comment was deleted: drop the parts (only when they were read, so an unreadable part is kept).
                if (_preserve && _review.Comments.Count > 0) RemoveCommentParts();
                return;
            }
            if (_needCommentStyles) EnsureCommentStyles();
            if (_commentsChanged) WriteComments();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine("DocxWriter: comments not written: " + ex);
            if (!_preserve) throw;
        }
    }

    private void RemoveCommentParts()
    {
        foreach (var pair in _main.Parts.Where(p => p.OpenXmlPart is WordprocessingCommentsPart || IsCommentSidePart(p.OpenXmlPart)).ToList())
            _main.DeletePart(pair.RelationshipId);
    }

    private static bool IsCommentSidePart(OpenXmlPart p) =>
        p.ContentType.Contains("commentsExtended") || p.ContentType.Contains("commentsIds") || p.ContentType.Contains("commentsExtensible");

    private OpenXmlPart SidePart(string kind) =>
        _main.Parts.Select(p => p.OpenXmlPart).FirstOrDefault(p => p.ContentType.Contains(kind));

    #region comments.xml

    private void WriteComments()
    {
        var part = _main.WordprocessingCommentsPart ?? _main.AddNewPart<WordprocessingCommentsPart>();
        var (rootTag, rootName, declarations) = CommentsRoot(part);

        // Para ids: unique in the package; surviving comments keep theirs.
        var usedParaIds = ScanParaIds(part);
        foreach (var c in _aliveComments) if (c.ParaId != null) usedParaIds.Add(c.ParaId.ToUpperInvariant());
        var withReplies = _aliveComments.Where(c => c.Parent != null).Select(c => c.Parent).ToHashSet();
        var paraIds = new Dictionary<CommentInfo, string>();

        var sb = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\r\n");
        sb.Append(rootTag);
        var saved = (_part, _nsRoot, _tableDepth, _sectionEnds);
        _part = part;
        _tableDepth = 0;
        _sectionEnds = new Dictionary<Paragraph, SectionInfo>();
        var nsRoot = new W.Comments();
        foreach (var (prefix, uri) in declarations)
            if (nsRoot.LookupNamespace(prefix) == null) nsRoot.AddNamespaceDeclaration(prefix, uri);
        _nsRoot = nsRoot;
        try
        {
            bool Verbatim(CommentInfo c) =>
                _preserve && !c.IsDirty && c.OriginalXml != null && _commentIds[c] == c.Id &&
                (c.ParaId != null || !(c.Done || c.Parent != null || withReplies.Contains(c)));

            if (_preserve)
            {
                var fragments = new List<(FragKind, string)>();
                foreach (var c in _aliveComments.Where(c => !Verbatim(c) && c.Content != null)) CollectFragments(c.Content.Blocks, fragments);
                LoadFragments(fragments);
            }
            foreach (var c in _aliveComments)
            {
                if (Verbatim(c))
                {
                    sb.Append(c.OriginalXml);
                    paraIds[c] = c.ParaId;
                    continue;
                }
                var paraId = c.ParaId ?? NewParaId(usedParaIds);
                sb.Append(BuildComment(c, _commentIds[c], paraId).OuterXml);
                paraIds[c] = paraId;
            }
        }
        finally
        {
            (_part, _nsRoot, _tableDepth, _sectionEnds) = saved;
        }
        sb.Append("</").Append(rootName).Append('>');
        var xml = sb.ToString();
        using (var ms = new MemoryStream(new UTF8Encoding(false).GetBytes(xml))) part.FeedData(ms);
        RemoveUnusedCommentRelationships(part, xml);

        WriteCommentsExtended(paraIds);
        UpdateCommentsIds(paraIds);
    }

    /// <summary>The comments root start tag (the original one, plus the namespaces generated content may use), its name and declarations.</summary>
    private static (string Tag, string Name, List<(string Prefix, string Uri)> Declarations) CommentsRoot(OpenXmlPart part)
    {
        string tag = null;
        try
        {
            using var s = part.GetStream(FileMode.Open, FileAccess.Read);
            using var reader = new StreamReader(s);
            var text = reader.ReadToEnd();
            var m = Regex.Match(text, "<([A-Za-z_][\\w.-]*:)?comments\\b[^>]*>");
            if (m.Success && (m.Groups[1].Value.Length == 0 || text.Contains("xmlns:" + m.Groups[1].Value.TrimEnd(':') + "=\"" + WNs + "\"")))
                tag = m.Value.EndsWith("/>") ? m.Value[..^2].TrimEnd() + ">" : m.Value;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException) { }

        tag ??= "<w:comments xmlns:mc=\"http://schemas.openxmlformats.org/markup-compatibility/2006\" mc:Ignorable=\"w14 w15\">";
        var name = Regex.Match(tag, "^<([^\\s>]+)").Groups[1].Value;
        var declarations = Regex.Matches(tag, "xmlns:(\\w+)=\"([^\"]*)\"").Select(m => (m.Groups[1].Value, m.Groups[2].Value)).ToList();
        var extra = new StringBuilder();
        foreach (Match m in Regex.Matches(FragmentNs, "xmlns:(\\w+)=\"([^\"]+)\""))
        {
            if (declarations.Any(d => d.Item1 == m.Groups[1].Value)) continue;
            declarations.Add((m.Groups[1].Value, m.Groups[2].Value));
            extra.Append(' ').Append(m.Value);
        }
        if (extra.Length > 0) tag = tag[..^1].TrimEnd() + extra + ">";
        return (tag, name, declarations);
    }

    private W.Comment BuildComment(CommentInfo c, int id, string paraId)
    {
        var comment = new W.Comment
        {
            Id = id.ToString(CultureInfo.InvariantCulture),
            Author = string.IsNullOrEmpty(c.Author) ? "Author" : c.Author,
            // Word's convention: local wall-clock time written with a "Z".
            Date = new DateTimeValue(DateTime.SpecifyKind(TrimToSeconds(c.Date ?? CommentOps.Now()), DateTimeKind.Utc)),
        };
        if (!string.IsNullOrEmpty(c.Initials)) comment.Initials = c.Initials;
        foreach (var el in WriteBlocks((c.Content ?? CommentOps.CreateContent()).Blocks)) comment.Append(el);
        if (comment.LastChild is not W.Paragraph) comment.Append(new W.Paragraph());

        var paragraphs = comment.Elements<W.Paragraph>().ToList();
        foreach (var p in paragraphs)
        {
            var pPr = p.ParagraphProperties;
            if (pPr?.ParagraphStyleId != null) continue;
            if (pPr == null) p.PrependChild(pPr = new W.ParagraphProperties());
            pPr.ParagraphStyleId = new W.ParagraphStyleId { Val = CommentOps.CommentTextStyle };
        }
        var mark = new W.Run(new W.RunProperties(new W.RunStyle { Val = CommentReferenceStyle }), new W.AnnotationReferenceMark());
        var first = paragraphs[0];
        if (first.ParagraphProperties is W.ParagraphProperties firstPPr) first.InsertAfter(mark, firstPPr);
        else first.PrependChild(mark);
        paragraphs[^1].ParagraphId = paraId;
        return comment;
    }

    private static DateTime TrimToSeconds(DateTime d) => new(d.Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, d.Kind);

    private static readonly Regex ParaIdAttr = new(":paraId=\"([0-9A-Fa-f]{1,8})\"");

    /// <summary>
    /// w14:paraId values of the comments part as it was (new ids are random 31-bit values, so a clash with another part is
    /// negligible; other parts are not read here because reading a part whose DOM is loaded would discard its changes, and
    /// loading the DOM of an untouched part would make it be re-saved).
    /// </summary>
    private static HashSet<string> ScanParaIds(OpenXmlPart commentsPart)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var s = commentsPart.GetStream(FileMode.Open, FileAccess.Read);
            using var reader = new StreamReader(s);
            foreach (Match m in ParaIdAttr.Matches(reader.ReadToEnd())) ids.Add(m.Groups[1].Value.PadLeft(8, '0'));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException) { }
        return ids;
    }

    /// <summary>A new w14:paraId / durable id: 8 hex digits, below 0x80000000 and not 0 (Word's rules).</summary>
    private static string NewParaId(HashSet<string> used)
    {
        while (true)
        {
            var id = Random.Shared.Next(1, int.MaxValue).ToString("X8", CultureInfo.InvariantCulture);
            if (used.Add(id)) return id;
        }
    }

    /// <summary>Drops pictures and hyperlink targets the regenerated comments no longer reference.</summary>
    private static void RemoveUnusedCommentRelationships(OpenXmlPart part, string xml)
    {
        bool Used(string id) => xml.Contains("\"" + id + "\"") || xml.Contains("'" + id + "'");
        foreach (var rel in part.HyperlinkRelationships.Where(r => !Used(r.Id)).ToList())
            part.DeleteReferenceRelationship(rel);
        foreach (var pair in part.Parts.Where(p => p.OpenXmlPart is ImagePart && !Used(p.RelationshipId)).ToList())
            part.DeletePart(pair.RelationshipId);
    }

    #endregion

    #region commentsExtended / commentsIds / commentsExtensible

    private void WriteCommentsExtended(Dictionary<CommentInfo, string> paraIds)
    {
        var part = _main.WordprocessingCommentsExPart ?? _main.AddNewPart<WordprocessingCommentsExPart>();
        var root = new W15.CommentsEx();
        root.AddNamespaceDeclaration("w15", "http://schemas.microsoft.com/office/word/2012/wordml");
        foreach (var c in _aliveComments)
        {
            if (!paraIds.TryGetValue(c, out var pid) || pid == null) continue;
            var ex = new W15.CommentEx { ParaId = pid, Done = c.Done };
            if (c.Parent != null && paraIds.TryGetValue(c.Parent, out var parent) && parent != null) ex.ParaIdParent = parent;
            root.Append(ex);
        }
        using var ms = new MemoryStream();
        using (var w = System.Xml.XmlWriter.Create(ms, new System.Xml.XmlWriterSettings { Encoding = new UTF8Encoding(false) }))
        {
            w.WriteStartDocument(true);
            root.WriteTo(w);
        }
        ms.Position = 0;
        part.FeedData(ms);
    }

    /// <summary>commentsIds (w16cid) and commentsExtensible (w16cex), only when the package has them: drop stale entries, add new ones.</summary>
    private void UpdateCommentsIds(Dictionary<CommentInfo, string> paraIds)
    {
        var idsPart = SidePart("commentsIds");
        if (idsPart == null) return;
        XNamespace cid = "http://schemas.microsoft.com/office/word/2016/wordml/cid";
        var doc = LoadX(idsPart);
        if (doc?.Root == null) return;
        var alive = paraIds.Where(kv => kv.Value != null).ToDictionary(kv => kv.Value.ToUpperInvariant(), kv => kv.Key);
        var durable = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // durableId → paraId
        foreach (var e in doc.Root.Elements(cid + "commentId").ToList())
        {
            var pid = ((string)e.Attribute(cid + "paraId"))?.ToUpperInvariant();
            if (pid == null || !alive.ContainsKey(pid) || durable.ContainsValue(pid)) { e.Remove(); continue; }
            durable[(string)e.Attribute(cid + "durableId") ?? ""] = pid;
        }
        var used = new HashSet<string>(durable.Keys, StringComparer.OrdinalIgnoreCase);
        var added = new Dictionary<string, CommentInfo>();
        foreach (var (pid, c) in alive)
        {
            if (durable.ContainsValue(pid)) continue;
            var d = NewParaId(used);
            doc.Root.Add(new XElement(cid + "commentId", new XAttribute(cid + "paraId", pid), new XAttribute(cid + "durableId", d)));
            durable[d] = pid;
            added[d] = c;
        }
        SaveX(idsPart, doc);

        var extPart = SidePart("commentsExtensible");
        if (extPart == null) return;
        XNamespace cex = "http://schemas.microsoft.com/office/word/2018/wordml/cex";
        var ext = LoadX(extPart);
        if (ext?.Root == null) return;
        foreach (var e in ext.Root.Elements(cex + "commentExtensible").ToList())
            if (!durable.ContainsKey((string)e.Attribute(cex + "durableId") ?? "")) e.Remove();
        foreach (var (d, c) in added)
        {
            var utc = (c.Date ?? DateTime.Now).ToUniversalTime();
            ext.Root.Add(new XElement(cex + "commentExtensible", new XAttribute(cex + "durableId", d),
                new XAttribute(cex + "dateUtc", utc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture))));
        }
        SaveX(extPart, ext);
    }

    private static XDocument LoadX(OpenXmlPart part)
    {
        try
        {
            using var s = part.GetStream(FileMode.Open, FileAccess.Read);
            return SafeXml.Load(s);
        }
        catch (Exception ex) when (ex is IOException or System.Xml.XmlException) { return null; }
    }

    private static void SaveX(OpenXmlPart part, XDocument doc)
    {
        using var ms = new MemoryStream();
        using (var w = System.Xml.XmlWriter.Create(ms, new System.Xml.XmlWriterSettings { Encoding = new UTF8Encoding(false) }))
            doc.Save(w);
        ms.Position = 0;
        part.FeedData(ms);
    }

    #endregion

    #region Styles

    /// <summary>Adds Word's "annotation text" (CommentText) and "annotation reference" (CommentReference) styles when missing.</summary>
    private void EnsureCommentStyles()
    {
        var part = _main.StyleDefinitionsPart;
        var styles = part?.Styles;
        if (styles == null) return;
        var have = styles.Elements<W.Style>().Select(s => s.StyleId?.Value).Where(s => s != null).ToHashSet();
        var normal = _preserve ? DefaultParagraphStyle : "Normal";
        var changed = false;
        if (!have.Contains(CommentOps.CommentTextStyle))
        {
            var style = new W.Style { Type = W.StyleValues.Paragraph, StyleId = CommentOps.CommentTextStyle };
            style.Append(new W.StyleName { Val = "annotation text" });
            if (normal != null) style.Append(new W.BasedOn { Val = normal });
            style.Append(new W.UIPriority { Val = 99 });
            style.Append(new W.UnhideWhenUsed());
            style.Append(new W.StyleParagraphProperties(new W.SpacingBetweenLines { Line = "240", LineRule = W.LineSpacingRuleValues.Auto }));
            style.Append(new W.StyleRunProperties(new W.FontSize { Val = "20" }, new W.FontSizeComplexScript { Val = "20" }));
            styles.Append(style);
            changed = true;
        }
        if (!have.Contains(CommentReferenceStyle))
        {
            var style = new W.Style { Type = W.StyleValues.Character, StyleId = CommentReferenceStyle };
            style.Append(new W.StyleName { Val = "annotation reference" });
            style.Append(new W.UIPriority { Val = 99 });
            style.Append(new W.SemiHidden());
            style.Append(new W.UnhideWhenUsed());
            style.Append(new W.StyleRunProperties(new W.FontSize { Val = "16" }, new W.FontSizeComplexScript { Val = "16" }));
            styles.Append(style);
            changed = true;
        }
        if (changed) styles.Save();
        if (_preserve)
        {
            _pkgStyles.TryAdd(CommentOps.CommentTextStyle, new StyleInfo("annotation text", "paragraph", normal, false, null));
            _pkgStyles.TryAdd(CommentReferenceStyle, new StyleInfo("annotation reference", "character", null, false, null));
        }
    }

    #endregion
}
