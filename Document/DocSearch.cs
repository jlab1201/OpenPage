using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Controls;
using System.Windows.Documents;

namespace OpenPage.Document;

/// <summary>One match of a search: a stretch of the plain-text index (see <see cref="DocSearch.Text"/>).</summary>
public sealed record SearchHit(int Index, int Length, Match Match)
{
    public int End => Index + Length;
}

/// <summary>
/// Text search over a FlowDocument that also matches across formatting boundaries.
/// The document is indexed once (plain text + a table of "atoms" mapping index offsets back to TextPointers, binary
/// searched), so a search over a long document costs one pass plus a Regex scan. See FindOptions.cs for the index's
/// control characters and WordPattern.cs for Word's Find syntax.
/// </summary>
public class DocSearch
{
    private enum AtomKind : byte { Text, ParagraphMark, LineBreak, Object, PageBreak }

    private sealed class Atom
    {
        public int Offset;
        public int Length;
        public AtomKind Kind;
        public TextPointer Start;      // Text: start of the run's text; others: before the element
        public TextPointer End;        // non-text: after the element (paragraph mark: computed on demand)
        public TextElement Element;    // Run, LineBreak, InlineUIContainer, BlockUIContainer, Paragraph (mark / page break)
        public Paragraph Paragraph;    // paragraph the atom belongs to
    }

    private readonly List<Atom> _atoms = new();
    private readonly int[] _offsets;
    private readonly string _text;

    public FlowDocument Document { get; }

    /// <summary>The plain-text index ('\r' paragraph marks, '\v' line breaks, '\f' page breaks, '\u0001' objects...).</summary>
    public string Text => _text;

    /// <summary>Indexes the whole document, tracked deletions included (legacy behaviour used by tests and tools).</summary>
    public DocSearch(FlowDocument doc) : this(doc, includeDeleted: true) { }

    /// <param name="includeDeleted">False for Find/Replace/counts: tracked deletions are not part of the text (like Word).</param>
    public DocSearch(FlowDocument doc, bool includeDeleted)
    {
        Document = doc;
        var sb = new StringBuilder();
        Paragraph para = null;
        for (var p = doc.ContentStart; p != null;)
        {
            var next = (TextPointer)null;
            switch (p.GetPointerContext(LogicalDirection.Forward))
            {
                case TextPointerContext.Text:
                {
                    var run = p.Parent as Run;
                    var s = p.GetTextInRun(LogicalDirection.Forward);
                    if (s.Length > 0 && (includeDeleted || !IsDeleted(run)))
                    {
                        Add(new Atom { Offset = sb.Length, Length = s.Length, Kind = AtomKind.Text, Start = p, Element = run, Paragraph = para });
                        sb.Append(s);
                    }
                    break;
                }
                case TextPointerContext.ElementStart:
                {
                    var el = p.GetAdjacentElement(LogicalDirection.Forward);
                    switch (el)
                    {
                        case Paragraph pg:
                            para = pg;
                            if (pg.BreakPageBefore && sb.Length > 0)
                            {
                                Add(new Atom { Offset = sb.Length, Length = 1, Kind = AtomKind.PageBreak, Start = pg.ContentStart, End = pg.ContentStart, Element = pg, Paragraph = pg });
                                sb.Append(WordPattern.PageBreak);
                            }
                            break;
                        case LineBreak lb:
                            if (includeDeleted || !IsDeleted(lb))
                            {
                                Add(new Atom { Offset = sb.Length, Length = 1, Kind = AtomKind.LineBreak, Start = lb.ElementStart, End = lb.ElementEnd, Element = lb, Paragraph = para });
                                sb.Append(WordPattern.LineBreak);
                            }
                            next = lb.ElementEnd;
                            break;
                        case InlineUIContainer c:
                            if (CharFor(c, includeDeleted) is char ch)
                            {
                                Add(new Atom { Offset = sb.Length, Length = 1, Kind = AtomKind.Object, Start = c.ElementStart, End = c.ElementEnd, Element = c, Paragraph = para });
                                sb.Append(ch);
                            }
                            next = c.ElementEnd;
                            break;
                        case BlockUIContainer b:
                            Add(new Atom { Offset = sb.Length, Length = 1, Kind = AtomKind.Object, Start = b.ElementStart, End = b.ElementEnd, Element = b });
                            sb.Append(WordPattern.Graphic);
                            next = b.ElementEnd;
                            break;
                    }
                    break;
                }
                case TextPointerContext.ElementEnd:
                    if (p.GetAdjacentElement(LogicalDirection.Forward) is Paragraph ended)
                    {
                        Add(new Atom { Offset = sb.Length, Length = 1, Kind = AtomKind.ParagraphMark, Start = p, Element = ended, Paragraph = ended });
                        sb.Append(WordPattern.Para);
                    }
                    break;
            }
            p = next ?? p.GetNextContextPosition(LogicalDirection.Forward);
        }
        _text = sb.ToString();
        _offsets = new int[_atoms.Count];
        for (int i = 0; i < _atoms.Count; i++) _offsets[i] = _atoms[i].Offset;
    }

    private void Add(Atom a) => _atoms.Add(a);

    private static bool IsDeleted(TextElement el) => el != null && RevisionStore.Get(el)?.Kind == RevisionKind.Delete;

    /// <summary>The index character of an inline container (null = not in the text: hidden markers, comment marks, deletions).</summary>
    private static char? CharFor(InlineUIContainer c, bool includeDeleted)
    {
        if (!includeDeleted && IsDeleted(c)) return null;
        return c.Child switch
        {
            NoteReference r => r.Note?.Kind == NoteKind.Endnote ? WordPattern.EndnoteMark : WordPattern.FootnoteMark,
            NoteMark => WordPattern.FootnoteMark,
            OpaqueElement { Kind: OpaqueKind.Hidden or OpaqueKind.Comment } => null,
            OpaqueElement { Kind: OpaqueKind.Deleted } => includeDeleted ? WordPattern.Graphic : null,
            _ => WordPattern.Graphic,
        };
    }

    #region Offsets <-> pointers

    /// <summary>Index of the last atom whose offset is &lt;= index (strict: &lt; index); -1 when none.</summary>
    private int AtomAt(int index, bool strict)
    {
        int lo = 0, hi = _offsets.Length - 1, found = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            if (strict ? _offsets[mid] < index : _offsets[mid] <= index) { found = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        return found;
    }

    private static TextPointer EndOf(Atom a)
    {
        if (a.Kind == AtomKind.ParagraphMark)
            a.End ??= a.Start.GetNextInsertionPosition(LogicalDirection.Forward) ?? a.Start;
        return a.End;
    }

    /// <summary>The document position of an index offset (<paramref name="isEnd"/>: as the end of a range).</summary>
    public TextPointer PointerAt(int index, bool isEnd)
    {
        var i = AtomAt(index, isEnd);
        if (i < 0) return isEnd ? null : _atoms.Count > 0 ? _atoms[0].Start : Document.ContentStart;
        var a = _atoms[i];
        if (index > a.Offset + a.Length || (!isEnd && index == a.Offset + a.Length))
            return null; // past the last atom (end of the text)
        if (a.Kind == AtomKind.Text) return a.Start.GetPositionAtOffset(index - a.Offset);
        return isEnd && index == a.Offset + a.Length ? EndOf(a) : a.Start;
    }

    /// <summary>The index offset of a document position.</summary>
    public int IndexOf(TextPointer pointer)
    {
        int lo = 0, hi = _atoms.Count - 1, found = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            if (_atoms[mid].Start.CompareTo(pointer) <= 0) { found = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        if (found < 0) return 0;
        var a = _atoms[found];
        if (a.Kind == AtomKind.Text)
        {
            var delta = a.Start.GetOffsetToPosition(pointer);
            return a.Offset + Math.Clamp(delta, 0, a.Length);
        }
        return a.Start.CompareTo(pointer) == 0 ? a.Offset : a.Offset + a.Length;
    }

    private TextRange RangeAt(int index, int length)
    {
        var start = PointerAt(index, false);
        var end = PointerAt(index + length, true);
        return start != null && end != null ? new TextRange(start, end) : null;
    }

    public TextRange RangeOf(SearchHit hit) => hit == null ? null : RangeAt(hit.Index, hit.Length);

    #endregion

    #region Legacy simple search (tests, tools)

    public TextRange FindNext(string query, TextPointer from, bool matchCase, bool forward, out bool wrapped)
    {
        wrapped = false;
        if (string.IsNullOrEmpty(query) || _text.Length == 0) return null;
        var cmp = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var start = Math.Clamp(IndexOf(from), 0, _text.Length);

        int idx;
        if (forward)
        {
            idx = _text.IndexOf(query, start, cmp);
            if (idx < 0) { idx = _text.IndexOf(query, 0, cmp); wrapped = true; }
        }
        else
        {
            // Matches ending at or before the start position.
            idx = start > 0 ? _text.LastIndexOf(query, start - 1, cmp) : -1;
            if (idx < 0) { idx = _text.LastIndexOf(query, cmp); wrapped = true; }
        }
        return idx < 0 ? null : RangeAt(idx, query.Length);
    }

    public List<TextRange> FindAll(string query, bool matchCase)
    {
        var result = new List<TextRange>();
        if (string.IsNullOrEmpty(query)) return result;
        var cmp = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        for (int idx = _text.IndexOf(query, 0, cmp); idx >= 0; idx = _text.IndexOf(query, idx + query.Length, cmp))
            if (RangeAt(idx, query.Length) is TextRange r) result.Add(r);
        return result;
    }

    #endregion

    #region Word-style search

    /// <summary>
    /// All matches of a Find (text pattern and/or formatting) between index offsets <paramref name="from"/> and
    /// <paramref name="to"/> (-1 = end), in document order. Throws <see cref="PatternException"/> for an invalid pattern.
    /// </summary>
    public List<SearchHit> FindAll(FindOptions o, int from = 0, int to = -1, int limit = int.MaxValue)
    {
        var hits = new List<SearchHit>();
        if (o == null || !o.IsValid) return hits;
        if (to < 0 || to > _text.Length) to = _text.Length;
        from = Math.Clamp(from, 0, to);
        if (string.IsNullOrEmpty(o.Text))
        {
            FormatRuns(o.Format, from, to, hits, limit);
            return hits;
        }
        var regex = WordPattern.Build(o);
        for (var m = regex.Match(_text, from, to - from); m.Success && hits.Count < limit; m = m.NextMatch())
        {
            if (m.Length == 0) continue; // e.g. "<" alone: nothing to select
            if (o.HasFormat && !FormatMatches(o.Format, m.Index, m.Index + m.Length)) continue;
            hits.Add(new SearchHit(m.Index, m.Length, m));
        }
        return hits;
    }

    /// <summary>
    /// The next match after (or before, going up) index <paramref name="position"/> within [from, to);
    /// wraps around when <paramref name="wrap"/> is set.
    /// </summary>
    public SearchHit FindNext(FindOptions o, int position, bool forward, bool wrap, out bool wrapped, int from = 0, int to = -1)
    {
        wrapped = false;
        var all = FindAll(o, from, to);
        if (all.Count == 0) return null;
        SearchHit hit = forward ? all.FirstOrDefault(h => h.Index >= position) : all.LastOrDefault(h => h.End <= position);
        if (hit == null && wrap)
        {
            wrapped = true;
            hit = forward ? all[0] : all[^1];
        }
        return hit;
    }

    private IEnumerable<Atom> AtomsIn(int start, int end)
    {
        var i = Math.Max(0, AtomAt(start, false));
        for (; i < _atoms.Count && _atoms[i].Offset < end; i++)
            if (_atoms[i].Offset + _atoms[i].Length > start) yield return _atoms[i];
    }

    private bool FormatMatches(FormatSpec f, int start, int end)
    {
        Paragraph lastPara = null;
        foreach (var a in AtomsIn(start, end))
        {
            if (f.HasCharacterFormat && a.Kind == AtomKind.Text && !f.MatchesRun((Run)a.Element)) return false;
            if (f.HasParagraphFormat && a.Paragraph != null && a.Paragraph != lastPara)
            {
                if (!f.MatchesParagraph(a.Paragraph)) return false;
                lastPara = a.Paragraph;
            }
        }
        return true;
    }

    /// <summary>Formatting-only Find: each stretch of text (within a paragraph) that has the formatting.</summary>
    private void FormatRuns(FormatSpec f, int from, int to, List<SearchHit> hits, int limit)
    {
        int runStart = -1, runEnd = -1;
        void Flush()
        {
            if (runStart >= 0 && runEnd > runStart && hits.Count < limit) hits.Add(new SearchHit(runStart, runEnd - runStart, null));
            runStart = -1;
        }
        foreach (var a in AtomsIn(from, to))
        {
            var ok = a.Kind == AtomKind.Text && (!f.HasCharacterFormat || f.MatchesRun((Run)a.Element))
                     && (!f.HasParagraphFormat || f.MatchesParagraph(a.Paragraph));
            if (!ok) { Flush(); continue; }
            var s = Math.Max(a.Offset, from);
            var e = Math.Min(a.Offset + a.Length, to);
            if (runStart < 0 || s != runEnd) { Flush(); runStart = s; }
            runEnd = e;
        }
        Flush();
    }

    /// <summary>Context for a results list: text before the match, the match, text after (within the paragraph).</summary>
    public (string Before, string Match, string After) Snippet(SearchHit hit, int before = 32, int after = 48)
    {
        static string Clean(string s) => new(s.Select(c => c is WordPattern.Para or WordPattern.LineBreak or WordPattern.PageBreak or '\t' ? ' '
            : c < ' ' ? '\u25A1' : c).ToArray());
        int s = hit.Index, e = hit.End;
        int a = s;
        while (a > 0 && s - a < before && _text[a - 1] != WordPattern.Para) a--;
        int b = e;
        while (b < _text.Length && b - e < after && _text[b] != WordPattern.Para) b++;
        var pre = Clean(_text[a..s]);
        var post = Clean(_text[e..b]);
        if (a > 0 && _text[a - 1] != WordPattern.Para)
        {
            var sp = pre.IndexOf(' ');
            pre = "\u2026" + (sp >= 0 && sp < pre.Length - 1 ? pre[(sp + 1)..] : pre);
        }
        if (b < _text.Length && _text[b] != WordPattern.Para)
        {
            var sp = post.LastIndexOf(' ');
            post = (sp > 0 ? post[..sp] : post) + "\u2026";
        }
        return (pre, Clean(_text[s..e]), post);
    }

    #endregion

    #region Replace

    /// <summary>
    /// Replaces one match. <paramref name="replacement"/> is already expanded (WordPattern.ExpandReplacement); null =
    /// formatting only. With <paramref name="tracking"/> the old text becomes a tracked deletion and the new text a
    /// tracked insertion (paragraph marks are never tracked, like typing). Returns the new text's range.
    /// The caller groups calls in one change block (one undo step).
    /// </summary>
    public TextRange Replace(SearchHit hit, string replacement, FormatSpec format, ReplaceTracking tracking)
    {
        // Raw pointers, not TextRange's normalized ones: the start must stay inside the match's first run.
        var start = PointerAt(hit.Index, false);
        var end = PointerAt(hit.End, true);
        if (start == null || end == null) return null;
        if (replacement == null)
        {
            var range = new TextRange(start, end);
            format?.Apply(range);
            return range;
        }
        // Page breaks inside the match: removing them clears the paragraph's page break.
        foreach (var a in AtomsIn(hit.Index, hit.End).Where(a => a.Kind == AtomKind.PageBreak).ToList())
            ((Paragraph)a.Element).BreakPageBefore = false;
        return ReplaceRange(start, end, replacement, format, tracking);
    }

    /// <summary>
    /// Replaces the content between two positions by text ('\r' new paragraph, '\v' line break, '\f' page break) that takes
    /// the formatting of the first replaced character; tracked when <paramref name="tracking"/> is given (Replace,
    /// spelling Change). <paramref name="start"/> should be a raw (not TextRange-normalized) position inside the first run.
    /// </summary>
    public static TextRange ReplaceRange(TextPointer start, TextPointer end, string replacement, FormatSpec format, ReplaceTracking tracking)
    {
        replacement = new string(replacement.Where(c => c >= ' ' || c is '\t' or WordPattern.Para or WordPattern.LineBreak or WordPattern.PageBreak).ToArray());
        var keepBefore = start.GetPositionAtOffset(0, LogicalDirection.Backward);
        var oldEnd = end.GetPositionAtOffset(0, LogicalDirection.Forward);
        // New text goes in front of the old one, inside its first run, so it takes that formatting (like Word).
        var cur = start.GetPositionAtOffset(0, LogicalDirection.Forward);
        var piece = new StringBuilder();
        void FlushText()
        {
            if (piece.Length == 0) return;
            cur.InsertTextInRun(piece.ToString());
            piece.Clear();
        }
        foreach (var c in replacement)
        {
            switch (c)
            {
                case WordPattern.Para:
                    FlushText();
                    cur = cur.InsertParagraphBreak().GetPositionAtOffset(0, LogicalDirection.Forward);
                    break;
                case WordPattern.PageBreak:
                    FlushText();
                    cur = cur.InsertParagraphBreak().GetPositionAtOffset(0, LogicalDirection.Forward);
                    if (cur.Paragraph != null) cur.Paragraph.BreakPageBefore = true;
                    break;
                case WordPattern.LineBreak:
                    FlushText();
                    cur = cur.InsertLineBreak().GetPositionAtOffset(0, LogicalDirection.Forward);
                    break;
                default:
                    piece.Append(c);
                    break;
            }
        }
        FlushText();
        var newEnd = cur.GetPositionAtOffset(0, LogicalDirection.Backward);
        var newStart = keepBefore.GetPositionAtOffset(0, LogicalDirection.Forward);
        if (tracking != null)
        {
            if (newStart.CompareTo(newEnd) < 0) RevisionOps.Mark(newStart, newEnd, tracking.InsertKey());
            RevisionOps.TrackDelete(newEnd, oldEnd, tracking.Author, tracking.DeleteKey());
        }
        else if (newEnd.CompareTo(oldEnd) < 0)
            new TextRange(newEnd, oldEnd).Text = "";
        var result = new TextRange(newStart, newEnd);
        if (format != null && !result.IsEmpty) format.Apply(result);
        return result;
    }

    /// <summary>
    /// Replace All in one change block (one undo step). Returns the number of replacements.
    /// <paramref name="replaceText"/> null or empty with a replace format = formatting only.
    /// </summary>
    public static int ReplaceAll(RichTextBox editor, FindOptions find, string replaceText, FormatSpec replaceFormat,
        ReplaceTracking tracking, TextPointer scopeStart = null, TextPointer scopeEnd = null)
    {
        var search = new DocSearch(editor.Document, includeDeleted: false);
        int from = scopeStart != null ? search.IndexOf(scopeStart) : 0;
        int to = scopeEnd != null ? search.IndexOf(scopeEnd) : -1;
        var hits = search.FindAll(find, from, to);
        if (hits.Count == 0) return 0;
        var formatOnly = string.IsNullOrEmpty(replaceText) && replaceFormat is { IsEmpty: false };
        WordPattern.ValidateReplacement(replaceText, find.UseWildcards);
        using (editor.DeclareChangeBlock())
        {
            for (int i = hits.Count - 1; i >= 0; i--)
            {
                var text = formatOnly ? null : WordPattern.ExpandReplacement(replaceText, hits[i].Match, find.UseWildcards);
                if (text != null && hits[i].Match != null && text == hits[i].Match.Value && replaceFormat is not { IsEmpty: false })
                    continue; // same text, nothing to change (still counted, like Word)
                search.Replace(hits[i], text, replaceFormat is { IsEmpty: false } ? replaceFormat : null, tracking);
            }
        }
        return hits.Count;
    }

    #endregion

    #region Statistics

    /// <summary>Word-style counts of the indexed text (build the index with includeDeleted: false).</summary>
    public TextStatistics Statistics(int from = 0, int to = -1)
    {
        var st = new TextStatistics();
        bool inWord = false, paraHasContent = false;
        if (to < 0 || to > _text.Length) to = _text.Length;
        for (int i = Math.Max(0, from); i < to; i++)
        {
            var c = _text[i];
            if (c == WordPattern.Para)
            {
                if (paraHasContent) st.Paragraphs++;
                paraHasContent = false;
                inWord = false;
                continue;
            }
            if (c is WordPattern.Graphic or WordPattern.FootnoteMark or WordPattern.EndnoteMark)
            {
                if (c == WordPattern.Graphic) paraHasContent = true;
                inWord = false;
                continue;
            }
            if (c is WordPattern.LineBreak or WordPattern.PageBreak) { inWord = false; continue; }
            if (char.IsWhiteSpace(c))
            {
                st.CharactersWithSpaces++;
                inWord = false;
                continue;
            }
            st.Characters++;
            st.CharactersWithSpaces++;
            paraHasContent = true;
            if (!inWord) { st.Words++; inWord = true; }
        }
        if (paraHasContent) st.Paragraphs++;
        return st;
    }

    #endregion
}

/// <summary>Counts shown by the status bar and the Word Count dialog.</summary>
public sealed class TextStatistics
{
    public int Words;
    public int Characters;            // no spaces
    public int CharactersWithSpaces;
    public int Paragraphs;

    public void Add(TextStatistics o)
    {
        Words += o.Words;
        Characters += o.Characters;
        CharactersWithSpaces += o.CharactersWithSpaces;
        Paragraphs += o.Paragraphs;
    }

    /// <summary>Counts for plain text (text boxes): words separated by white space.</summary>
    public static TextStatistics Of(string text)
    {
        var st = new TextStatistics();
        bool inWord = false;
        foreach (var line in text.Split('\n'))
        {
            if (line.Trim().Length > 0) st.Paragraphs++;
            foreach (var c in line)
            {
                if (c == '\r') continue;
                if (char.IsWhiteSpace(c)) { st.CharactersWithSpaces++; inWord = false; continue; }
                st.Characters++;
                st.CharactersWithSpaces++;
                if (!inWord) { st.Words++; inWord = true; }
            }
            inWord = false;
        }
        return st;
    }
}
