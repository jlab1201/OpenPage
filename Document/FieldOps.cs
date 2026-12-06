using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace OpenPage.Document;

/*
 * Phase 5 field model (body text). See also DocxReaderFields.cs, DocxWriterFields.cs, TocBuilder.cs, MainWindow.Fields.cs.
 *
 * An inline field is a WPF Span (exactly typeof(Span), never a Hyperlink) laid out as
 *     [code marker] [result inlines...] [end marker]
 * The markers are hidden OpaqueElements (zero width, Kind = Hidden) whose Xml is the original run XML:
 *  - code marker: w:r runs from fldChar begin through fldChar separate (instrText, nested fields in the code included),
 *    or the whole field (begin..end) when it has no result;
 *  - end marker: the w:r holding fldChar end.
 * The field is recognized from that structure alone (no attached property), so it survives WPF undo/redo (the Span is
 * re-created by type, the markers are repaired by EmbeddedRepair), cut/paste and copies. Preserve mode re-emits the
 * markers verbatim (the instrText is never rewritten) and writes the result runs like any other run (an updated
 * result keeps the formatting XML of the run it replaced). New files write the markers too (DocxWriterFields.cs).
 * Unknown fields use the same structure: they keep their code and cached result and are just never recalculated.
 *
 * A table of contents is a block field: a Section with FieldOps.Toc = true holding the TOC paragraphs; the code
 * marker sits at the start of its first paragraph, the end marker at the end of its last one (the writer puts them
 * back if editing removed them). Its entries end with a TOC leader (an OpaqueElement whose Xml is the w:tab run and
 * whose child draws the dot leader, sized so the page number ends at the right margin; see TocBuilder).
 */

/// <summary>A field found in the document: an inline field Span, or a TOC Section.</summary>
public sealed class FieldInfo
{
    public Span Span { get; init; }
    public Section Section { get; init; }
    public InlineUIContainer Code { get; init; }
    public InlineUIContainer End { get; init; }
    public string Instruction { get; init; }

    public bool IsToc => Section != null;
    public string Name => FieldCode.Parse(Instruction).Name;
    public TextElement Element => (TextElement)Span ?? Section;
    public TextPointer Start => Element.ElementStart;
    public TextPointer EndPointer => Element.ElementEnd;

    /// <summary>Where the result starts / ends (inline fields).</summary>
    public TextPointer ResultStart => Code?.ElementEnd ?? Element.ContentStart;
    public TextPointer ResultEnd => End?.ElementStart ?? Element.ContentEnd;

    public string ResultText => FieldOps.PlainText(ResultStart, ResultEnd);
}

/// <summary>A parsed field instruction: name, arguments, switches (\x value), date picture (\@) and general formats (\*).</summary>
public sealed class FieldCode
{
    public string Name { get; private set; } = "";
    public List<string> Args { get; } = new();
    public Dictionary<char, string> Switches { get; } = new();
    public List<string> Formats { get; } = new();
    public string DatePicture { get; private set; }

    public bool Has(char c) => Switches.ContainsKey(char.ToLowerInvariant(c));
    public string Get(char c) => Switches.TryGetValue(char.ToLowerInvariant(c), out var v) ? v : null;

    /// <summary>Switches taking a value, per field (a quoted token after any switch is always its value).</summary>
    private static readonly Dictionary<string, string> ValueSwitches = new(StringComparer.OrdinalIgnoreCase)
    {
        ["TOC"] = "otbcflnpsda",
        ["SEQ"] = "rs",
        ["REF"] = "d",
        ["INDEX"] = "bcdefghklprsyz",
    };

    public static FieldCode Parse(string instruction)
    {
        var code = new FieldCode();
        var tokens = Tokenize(instruction ?? "");
        if (tokens.Count == 0) return code;
        code.Name = tokens[0].Text.ToUpperInvariant();
        var valueSwitches = ValueSwitches.TryGetValue(code.Name, out var vs) ? vs : "";
        for (int i = 1; i < tokens.Count; i++)
        {
            var tok = tokens[i];
            if (!tok.Quoted && tok.Text.Length >= 2 && tok.Text[0] == '\\')
            {
                var sw = tok.Text[1];
                var next = i + 1 < tokens.Count ? tokens[i + 1] : default;
                var hasNext = i + 1 < tokens.Count && !(next.Text.StartsWith('\\') && !next.Quoted);
                if (sw == '@') { if (hasNext) { code.DatePicture = next.Text; i++; } continue; }
                if (sw == '*') { if (hasNext) { code.Formats.Add(next.Text); i++; } continue; }
                if (sw == '#') { if (hasNext) i++; continue; }
                var lower = char.ToLowerInvariant(sw);
                if (hasNext && (next.Quoted || valueSwitches.IndexOf(lower) >= 0))
                {
                    code.Switches[lower] = next.Text;
                    i++;
                }
                else code.Switches[lower] = "";
                continue;
            }
            code.Args.Add(tok.Text);
        }
        return code;
    }

    private readonly record struct Token(string Text, bool Quoted);

    private static List<Token> Tokenize(string s)
    {
        var list = new List<Token>();
        int i = 0;
        while (i < s.Length)
        {
            if (char.IsWhiteSpace(s[i])) { i++; continue; }
            if (s[i] == '"')
            {
                var sb = new StringBuilder();
                i++;
                while (i < s.Length && s[i] != '"')
                {
                    if (s[i] == '\\' && i + 1 < s.Length && s[i + 1] is '"' or '\\') i++;
                    sb.Append(s[i++]);
                }
                i++;
                list.Add(new Token(sb.ToString(), true));
                continue;
            }
            int start = i;
            if (s[i] == '\\' && i + 1 < s.Length) i += 2;
            while (i < s.Length && !char.IsWhiteSpace(s[i]) && s[i] != '"' && !(s[i] == '\\' && i > start)) i++;
            list.Add(new Token(s[start..i], false));
        }
        return list;
    }
}

/// <summary>Values a field update needs from the window: page numbers, file name, document properties.</summary>
public interface IFieldContext
{
    /// <summary>The page number shown on the page holding the position (0 when unknown).</summary>
    int PageOf(TextPointer position);
    int PageCount { get; }
    /// <summary>Number of pages of the section holding the position.</summary>
    int SectionPages(TextPointer position);
    string FileName(bool fullPath);
    string Author { get; }
    string Title { get; }
    DateTime? Created { get; }
    DateTime? Saved { get; }
    DateTime? Printed { get; }
}

public sealed record BookmarkInfo(string Name, string Id, InlineUIContainer Start, InlineUIContainer End)
{
    public bool IsHidden => Name.StartsWith('_');
}

public static class FieldOps
{
    #region Markup

    private static readonly Regex FieldToken = new(
        @"<w:fldChar\b[^>]*?w:fldCharType=""(?<t>begin|separate|end)""[^>]*?/?>|<w:instrText\b[^>]*?(?:/>|>(?<i>.*?)</w:instrText>)",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex FldCharType = new(@"<w:fldChar\b[^>]*?w:fldCharType=""(begin|separate|end)""", RegexOptions.Compiled);

    /// <summary>fldChar types in document order ("begin", "separate", "end").</summary>
    public static List<string> CharTypes(string xml) =>
        string.IsNullOrEmpty(xml) ? new List<string>() : FldCharType.Matches(xml).Select(m => m.Groups[1].Value).ToList();

    /// <summary>The instruction of the outermost field in a code marker (nested fields' instructions left out).</summary>
    public static string InstructionOf(string codeXml)
    {
        if (string.IsNullOrEmpty(codeXml)) return "";
        var sb = new StringBuilder();
        int depth = 0;
        foreach (Match m in FieldToken.Matches(codeXml))
        {
            if (m.Groups["t"].Success)
            {
                switch (m.Groups["t"].Value)
                {
                    case "begin": depth++; break;
                    case "separate": if (depth == 1) return sb.ToString(); break;
                    case "end": depth--; if (depth <= 0) return sb.ToString(); break;
                }
            }
            else if (depth == 1 && m.Groups["i"].Success) sb.Append(WebUtility.HtmlDecode(m.Groups["i"].Value));
        }
        return sb.ToString();
    }

    /// <summary>"code" when the XML runs from a begin to its separate, "whole" when it holds a complete field without result.</summary>
    public static string CodeState(string xml)
    {
        var types = CharTypes(xml);
        if (types.Count == 0 || types[0] != "begin") return null;
        int depth = 0;
        for (int i = 0; i < types.Count; i++)
        {
            switch (types[i])
            {
                case "begin": depth++; break;
                case "separate": if (depth == 1) return i == types.Count - 1 ? "code" : null; break;
                case "end":
                    depth--;
                    if (depth == 0) return i == types.Count - 1 ? "whole" : null;
                    break;
            }
        }
        return null;
    }

    private static string Esc(string s) => SecurityEscape(s);

    private static string SecurityEscape(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    private static string Run(string rPr, string content) => $"<w:r>{rPr}{content}</w:r>";

    /// <summary>Code marker XML of a new complex field: begin, instrText (" INSTR "), separate.</summary>
    public static string CodeXml(string instruction, string rPr = null) =>
        Run(rPr, "<w:fldChar w:fldCharType=\"begin\"/>")
        + Run(rPr, $"<w:instrText xml:space=\"preserve\"> {Esc(instruction.Trim())} </w:instrText>")
        + Run(rPr, "<w:fldChar w:fldCharType=\"separate\"/>");

    public static string EndXml(string rPr = null) => Run(rPr, "<w:fldChar w:fldCharType=\"end\"/>");

    /// <summary>The run properties of the first run of a marker (so a rebuilt marker keeps its formatting).</summary>
    public static string FirstRunProps(string xml)
    {
        var m = Regex.Match(xml ?? "", @"^<w:r\b[^>]*>(<w:rPr>.*?</w:rPr>|<w:rPr\s*/>)", RegexOptions.Singleline);
        return m.Success ? m.Groups[1].Value : null;
    }

    public static OpaqueElement HiddenMarker(string xml) => new(xml, OpaqueKind.Hidden) { Width = 0, Height = 0, IsHitTestVisible = false };

    public static InlineUIContainer MarkerInline(string xml) => new(HiddenMarker(xml)) { BaselineAlignment = BaselineAlignment.Baseline };

    private static readonly Regex TabRun = new(@"^<w:r\b[^>]*>(<w:rPr>.*?</w:rPr>|<w:rPr\s*/>)?<w:(p?tab)\b[^>]*/>\s*</w:r>$", RegexOptions.Singleline | RegexOptions.Compiled);

    /// <summary>
    /// Opaque content new (non-preserve) files write too: field markers (fldChar / instrText runs only) and TOC leaders.
    /// </summary>
    public static bool IsWritableMarkup(OpaqueElement oe)
    {
        if (oe?.Xml is not { Length: > 0 } xml) return false;
        if (IsLeader(oe)) return TabRun.IsMatch(xml);
        if (oe.Kind != OpaqueKind.Hidden || !xml.StartsWith("<w:r")) return false;
        // Only runs made of fldChar / instrText (and their rPr); anything else stays preserve-mode only.
        var stripped = Regex.Replace(xml, @"<w:rPr>.*?</w:rPr>|<w:rPr\s*/>", "", RegexOptions.Singleline);
        stripped = FieldToken.Replace(stripped, "");
        stripped = Regex.Replace(stripped, @"<w:r\b[^>]*>|</w:r>|<w:t\b[^>]*>[^<]*</w:t>|<w:t\b[^>]*/>|<w:lastRenderedPageBreak\s*/>", "");
        return stripped.Trim().Length == 0 && CharTypes(xml).Count > 0;
    }

    #endregion

    #region Recognition

    private static bool IsHidden(Inline i, out OpaqueElement oe)
    {
        oe = (i as InlineUIContainer)?.Child as OpaqueElement;
        return oe is { Kind: OpaqueKind.Hidden } && oe is not CommentAnchor;
    }

    /// <summary>A code marker (begin..separate, or a whole field without result).</summary>
    public static bool IsCodeMarker(Inline i) => IsHidden(i, out var oe) && CodeState(oe.Xml) != null;

    public static bool IsEndMarker(Inline i) => IsHidden(i, out var oe) && CharTypes(oe.Xml) is { Count: 1 } t && t[0] == "end";

    public static string MarkerXml(Inline i) => ((i as InlineUIContainer)?.Child as OpaqueElement)?.Xml;

    /// <summary>The field a Span represents, or null.</summary>
    public static FieldInfo AsField(Span s)
    {
        if (s == null || s.GetType() != typeof(Span) || s.Inlines.FirstInline is not InlineUIContainer code || !IsCodeMarker(code)) return null;
        var xml = MarkerXml(code);
        InlineUIContainer end = null;
        if (CodeState(xml) == "code")
            for (var i = s.Inlines.LastInline; i != null && i != code; i = i.PreviousInline)
                if (i is InlineUIContainer e && IsEndMarker(e)) { end = e; break; }
        return new FieldInfo { Span = s, Code = code, End = end, Instruction = InstructionOf(xml) };
    }

    /// <summary>On a Section: it holds a table of contents (a TOC field spanning its paragraphs).</summary>
    public static readonly DependencyProperty TocProperty =
        DependencyProperty.RegisterAttached("Toc", typeof(bool), typeof(FieldOps), new PropertyMetadata(false));

    public static bool GetToc(DependencyObject o) => (bool)o.GetValue(TocProperty);
    public static void SetToc(DependencyObject o, bool value) => o.SetValue(TocProperty, value);

    public static bool IsToc(Section s) => s != null && GetToc(s);

    /// <summary>The TOC field of a TOC Section (its code marker is the first code marker of its first paragraph).</summary>
    public static FieldInfo AsToc(Section s)
    {
        if (!IsToc(s)) return null;
        InlineUIContainer code = null, end = null;
        var first = DocHelpers.AllParagraphs(s.Blocks).FirstOrDefault();
        var last = DocHelpers.AllParagraphs(s.Blocks).LastOrDefault();
        if (first != null) code = FlatInlines(first.Inlines).OfType<InlineUIContainer>().FirstOrDefault(IsCodeMarker);
        if (last != null) end = FlatInlines(last.Inlines).OfType<InlineUIContainer>().LastOrDefault(IsEndMarker);
        var instr = code != null ? InstructionOf(MarkerXml(code)) : "TOC \\o \"1-3\" \\h \\z \\u";
        return new FieldInfo { Section = s, Code = code, End = end, Instruction = instr };
    }

    /// <summary>Inlines in order, looking into hyperlinks and plain spans but not into fields.</summary>
    public static IEnumerable<Inline> FlatInlines(InlineCollection inlines)
    {
        foreach (var i in inlines)
        {
            yield return i;
            if (i is Span s && AsField(s) == null)
                foreach (var c in FlatInlines(s.Inlines)) yield return c;
        }
    }

    /// <summary>The collection holding an inline (its parent's Inlines).</summary>
    public static InlineCollection Siblings(Inline i) => i.Parent switch
    {
        Paragraph p => p.Inlines,
        Span s => s.Inlines,
        _ => i.SiblingInlines,
    };

    /// <summary>Leaf inlines in order (runs, containers, line breaks), looking into every span.</summary>
    public static IEnumerable<Inline> FlatInlinesDeep(InlineCollection inlines)
    {
        foreach (var i in inlines)
        {
            if (i is Span s) { foreach (var c in FlatInlinesDeep(s.Inlines)) yield return c; }
            else yield return i;
        }
    }

    /// <summary>Every field of a document in document order (outer fields before the fields nested in their results).</summary>
    public static List<FieldInfo> Fields(FlowDocument doc)
    {
        var list = new List<FieldInfo>();
        if (doc != null) CollectBlocks(doc.Blocks, list);
        return list;
    }

    private static void CollectBlocks(BlockCollection blocks, List<FieldInfo> list)
    {
        foreach (var b in blocks)
        {
            switch (b)
            {
                case Paragraph p: CollectInlines(p.Inlines, list); break;
                case Section s:
                    if (AsToc(s) is FieldInfo toc) list.Add(toc);
                    CollectBlocks(s.Blocks, list);
                    break;
                case List l: foreach (var li in l.ListItems) CollectBlocks(li.Blocks, list); break;
                case Table t:
                    foreach (var cell in t.RowGroups.SelectMany(g => g.Rows).SelectMany(r => r.Cells)) CollectBlocks(cell.Blocks, list);
                    break;
            }
        }
    }

    /// <summary>The inline fields of an inline collection (nested ones included), in order.</summary>
    public static List<FieldInfo> InlineFields(InlineCollection inlines)
    {
        var list = new List<FieldInfo>();
        CollectInlines(inlines, list);
        return list;
    }

    private static void CollectInlines(InlineCollection inlines, List<FieldInfo> list)
    {
        foreach (var i in inlines)
        {
            if (i is not Span s) continue;
            if (AsField(s) is FieldInfo f) list.Add(f);
            CollectInlines(s.Inlines, list);
        }
    }

    /// <summary>The innermost field containing a position (inline field, else the TOC around it), or null.</summary>
    public static FieldInfo FieldAt(TextPointer p, bool includeToc = true)
    {
        for (var o = p?.Parent as DependencyObject; o != null; o = (o as TextElement)?.Parent)
        {
            if (o is Span s && AsField(s) is FieldInfo f) return f;
            if (includeToc && o is Section sec && AsToc(sec) is FieldInfo toc) return toc;
            if (o is FlowDocument) break;
        }
        return null;
    }

    /// <summary>The TOC section around a position, or null.</summary>
    public static Section TocAt(TextPointer p)
    {
        for (var o = p?.Parent as DependencyObject; o != null; o = (o as TextElement)?.Parent)
            if (o is Section s && IsToc(s)) return s;
        return null;
    }

    #endregion

    #region Results

    /// <summary>Visible text between two positions (runs only; paragraphs separated by '\n').</summary>
    public static string PlainText(TextPointer start, TextPointer end)
    {
        if (start == null || end == null) return "";
        var sb = new StringBuilder();
        for (var p = start; p != null && p.CompareTo(end) < 0; p = p.GetNextContextPosition(LogicalDirection.Forward))
        {
            var ctx = p.GetPointerContext(LogicalDirection.Forward);
            if (ctx == TextPointerContext.Text)
            {
                var text = p.GetTextInRun(LogicalDirection.Forward);
                var max = p.GetOffsetToPosition(end);
                sb.Append(text.Length > max ? text[..max] : text);
            }
            else if (ctx == TextPointerContext.ElementEnd && p.GetAdjacentElement(LogicalDirection.Forward) is Paragraph && sb.Length > 0)
                sb.Append('\n');
            else if (ctx == TextPointerContext.ElementStart && p.GetAdjacentElement(LogicalDirection.Forward) is LineBreak)
                sb.Append(' ');
        }
        return sb.ToString();
    }

    /// <summary>Inlines of the result (between the markers).</summary>
    public static List<Inline> ResultInlines(FieldInfo f)
    {
        var list = new List<Inline>();
        if (f.Span == null) return list;
        bool inside = false;
        foreach (var i in f.Span.Inlines)
        {
            if (i == f.Code) { inside = true; continue; }
            if (i == f.End) break;
            if (inside) list.Add(i);
        }
        return list;
    }

    private static Run FirstRun(IEnumerable<Inline> inlines)
    {
        foreach (var i in inlines)
        {
            if (i is Run r) return r;
            if (i is Span s && FirstRun(s.Inlines) is Run inner) return inner;
        }
        return null;
    }

    private static readonly DependencyProperty[] RunFormat =
    {
        TextElement.FontFamilyProperty, TextElement.FontSizeProperty, TextElement.FontWeightProperty, TextElement.FontStyleProperty,
        TextElement.ForegroundProperty, TextElement.BackgroundProperty, Inline.TextDecorationsProperty, Inline.BaselineAlignmentProperty,
    };

    /// <summary>A run with the local formatting (and original rPr / snapshot) of a template run.</summary>
    public static Run RunLike(Run template, string text)
    {
        var run = new Run(text);
        if (template == null) return run;
        foreach (var dp in RunFormat)
        {
            var v = template.ReadLocalValue(dp);
            if (v != DependencyProperty.UnsetValue && v is not Expression) run.SetValue(dp, v);
        }
        Ooxml.SetOriginalProps(run, Ooxml.GetOriginalProps(template));
        if (Ooxml.GetSnapshot(template) is RunSnapshot snap) Ooxml.SetSnapshot(run, snap);
        return run;
    }

    /// <summary>Replaces an inline field's result by one run formatted like the old result. False when nothing changed.</summary>
    public static bool SetResult(FieldInfo f, string text)
    {
        if (f?.Span == null || f.Code == null) return false;
        if (f.End == null && CodeState(MarkerXml(f.Code)) == "whole") return false; // no result part (e.g. a field without separate)
        var old = ResultInlines(f);
        if (old.Count == 1 && old[0] is Run only && only.Text == text) return false;
        if (old.Count == 0 && string.IsNullOrEmpty(text)) return false;
        var template = FirstRun(old) ?? FirstRun(f.Span.Inlines);
        foreach (var i in old) f.Span.Inlines.Remove(i);
        if (!string.IsNullOrEmpty(text))
        {
            var run = template != null ? RunLike(template, text) : new Run(text);
            f.Span.Inlines.InsertAfter(f.Code, run);
        }
        return true;
    }

    /// <summary>A new field Span: code marker, result run (formatted like template) and end marker.</summary>
    public static Span CreateField(string instruction, string result, Run template = null)
    {
        var span = new Span();
        span.Inlines.Add(MarkerInline(CodeXml(instruction)));
        span.Inlines.Add(template != null ? RunLike(template, result ?? "") : new Run(result ?? ""));
        span.Inlines.Add(MarkerInline(EndXml()));
        return span;
    }

    /// <summary>Replaces a field's instruction (Edit Field): the code marker is rebuilt, keeping its run formatting.</summary>
    public static void SetInstruction(FieldInfo f, string instruction)
    {
        if (f?.Code == null) return;
        var rPr = FirstRunProps(MarkerXml(f.Code));
        var marker = MarkerInline(CodeXml(instruction, rPr));
        FieldOps.Siblings(f.Code).InsertBefore(f.Code, marker);
        FieldOps.Siblings(f.Code).Remove(f.Code);
    }

    #endregion

    #region Formatting

    /// <summary>Converts a Word date-time picture (\@ "dddd, MMMM d, yyyy") to a .NET custom format string.</summary>
    public static string DateFormat(string picture)
    {
        if (string.IsNullOrEmpty(picture)) return null;
        var sb = new StringBuilder();
        int i = 0;
        void Literal(string s) { foreach (var ch in s) sb.Append(ch is '\'' or '\\' or '"' or '%' or '/' or ':' || char.IsLetter(ch) ? "\\" + ch : ch.ToString()); }
        while (i < picture.Length)
        {
            var c = picture[i];
            if (c == '\'')
            {
                var close = picture.IndexOf('\'', i + 1);
                if (close < 0) close = picture.Length;
                Literal(picture.Substring(i + 1, Math.Max(0, close - i - 1)));
                i = close + 1;
                continue;
            }
            if (picture.Length - i >= 5 && string.Compare(picture, i, "am/pm", 0, 5, StringComparison.OrdinalIgnoreCase) == 0)
            {
                sb.Append(char.IsLower(picture[i]) ? "\u0001" : "tt"); // lower-case am/pm: patched after formatting
                i += 5;
                continue;
            }
            if ("dMyYhHmsS".IndexOf(c) >= 0)
            {
                int n = 1;
                while (i + n < picture.Length && picture[i + n] == c) n++;
                var letter = c switch { 'Y' => 'y', 'S' => 's', 'D' => 'd', _ => c };
                var count = letter switch
                {
                    'y' => n <= 2 ? 2 : 4,
                    'd' or 'M' => Math.Min(n, 4),
                    _ => Math.Min(n, 2),
                };
                sb.Append(letter, count);
                i += n;
                continue;
            }
            Literal(c.ToString());
            i++;
        }
        return sb.ToString(); // a single specifier gets "%" in FormatDate (else .NET reads it as a standard format)
    }

    public static string FormatDate(DateTime when, string picture, string fallback = "M/d/yyyy")
    {
        var fmt = DateFormat(picture) ?? DateFormat(fallback);
        if (fmt.Length == 1) fmt = "%" + fmt;
        string text;
        try
        {
            var lowerAmPm = fmt.Contains('\u0001');
            text = when.ToString(fmt.Replace("\u0001", "tt"), CultureInfo.CurrentCulture);
            if (lowerAmPm)
                text = text.Replace(CultureInfo.CurrentCulture.DateTimeFormat.AMDesignator, CultureInfo.CurrentCulture.DateTimeFormat.AMDesignator.ToLowerInvariant())
                           .Replace(CultureInfo.CurrentCulture.DateTimeFormat.PMDesignator, CultureInfo.CurrentCulture.DateTimeFormat.PMDesignator.ToLowerInvariant());
        }
        catch (FormatException) { text = when.ToString(CultureInfo.CurrentCulture); }
        return text;
    }

    /// <summary>A number in a \* format (Arabic, roman, ROMAN, alphabetic, ALPHABETIC, Ordinal, ArabicDash, Hex).</summary>
    public static string FormatNumber(int n, IEnumerable<string> formats)
    {
        string text = n.ToString(CultureInfo.InvariantCulture);
        foreach (var f in formats ?? Enumerable.Empty<string>())
        {
            var lower = f.ToLowerInvariant();
            bool upper = f.Length > 0 && char.IsUpper(f[0]) && f.Length > 1 && char.IsUpper(f[1]);
            switch (lower)
            {
                case "roman": text = Roman(n); if (upper || f == "ROMAN") text = text.ToUpperInvariant(); break;
                case "alphabetic": text = Alpha(n); if (upper || f == "ALPHABETIC") text = text.ToUpperInvariant(); break;
                case "arabic": text = n.ToString(CultureInfo.InvariantCulture); break;
                case "ordinal": text = Ordinal(n); break;
                case "arabicdash": text = $"- {n} -"; break;
                case "hex": text = n.ToString("X"); break;
            }
        }
        return ApplyCase(text, formats);
    }

    /// <summary>Upper / Lower / Caps / FirstCap text formats (MERGEFORMAT and CHARFORMAT are ignored).</summary>
    public static string ApplyCase(string text, IEnumerable<string> formats)
    {
        foreach (var f in formats ?? Enumerable.Empty<string>())
        {
            switch (f.ToLowerInvariant())
            {
                case "upper": text = text.ToUpper(CultureInfo.CurrentCulture); break;
                case "lower": text = text.ToLower(CultureInfo.CurrentCulture); break;
                case "caps": text = CultureInfo.CurrentCulture.TextInfo.ToTitleCase(text.ToLower(CultureInfo.CurrentCulture)); break;
                case "firstcap": if (text.Length > 0) text = char.ToUpper(text[0]) + text[1..]; break;
            }
        }
        return text;
    }

    public static string Roman(int n)
    {
        if (n <= 0) return n.ToString(CultureInfo.InvariantCulture);
        var sb = new StringBuilder();
        foreach (var (v, s) in new[] { (1000, "m"), (900, "cm"), (500, "d"), (400, "cd"), (100, "c"), (90, "xc"),
                                       (50, "l"), (40, "xl"), (10, "x"), (9, "ix"), (5, "v"), (4, "iv"), (1, "i") })
            while (n >= v) { sb.Append(s); n -= v; }
        return sb.ToString();
    }

    /// <summary>a..z, then aa..zz, aaa... (Word's alphabetic numbering).</summary>
    public static string Alpha(int n)
    {
        if (n <= 0) return n.ToString(CultureInfo.InvariantCulture);
        return new string((char)('a' + (n - 1) % 26), (n - 1) / 26 + 1);
    }

    private static string Ordinal(int n)
    {
        var suffix = (n % 100) is 11 or 12 or 13 ? "th" : (n % 10) switch { 1 => "st", 2 => "nd", 3 => "rd", _ => "th" };
        return n + suffix;
    }

    #endregion

    #region Bookmarks

    private static readonly Regex BookmarkStart = new(@"<w:bookmarkStart\b[^>]*?/?>", RegexOptions.Compiled);
    private static readonly Regex BookmarkEnd = new(@"<w:bookmarkEnd\b[^>]*?/?>", RegexOptions.Compiled);
    private static readonly Regex AttrName = new(@"w:name=""([^""]*)""", RegexOptions.Compiled);
    private static readonly Regex AttrId = new(@"w:id=""([^""]*)""", RegexOptions.Compiled);

    /// <summary>Every bookmark of a document (from the hidden markers), in document order.</summary>
    public static List<BookmarkInfo> Bookmarks(FlowDocument doc)
    {
        var starts = new List<(string Name, string Id, InlineUIContainer At)>();
        var ends = new Dictionary<string, InlineUIContainer>();
        foreach (var c in EmbeddedRepair.Containers(doc).OfType<InlineUIContainer>())
        {
            if (c.Child is not OpaqueElement { Kind: OpaqueKind.Hidden } oe || oe.Xml == null || !oe.Xml.Contains("bookmark")) continue;
            foreach (Match m in BookmarkStart.Matches(oe.Xml))
            {
                var name = AttrName.Match(m.Value);
                var id = AttrId.Match(m.Value);
                if (name.Success) starts.Add((WebUtility.HtmlDecode(name.Groups[1].Value), id.Success ? id.Groups[1].Value : "", c));
            }
            foreach (Match m in BookmarkEnd.Matches(oe.Xml))
            {
                var id = AttrId.Match(m.Value);
                if (id.Success) ends.TryAdd(id.Groups[1].Value, c);
            }
        }
        return starts.Select(s => new BookmarkInfo(s.Name, s.Id, s.At, ends.GetValueOrDefault(s.Id) ?? s.At)).ToList();
    }

    public static BookmarkInfo FindBookmark(FlowDocument doc, string name) =>
        Bookmarks(doc).FirstOrDefault(b => string.Equals(b.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The text a bookmark encloses.</summary>
    public static string BookmarkText(BookmarkInfo b) =>
        b == null ? null : PlainText(b.Start.ElementEnd, b.End == b.Start ? b.Start.ElementEnd : b.End.ElementStart).Trim();

    /// <summary>The next free bookmark id (ids are unique per document).</summary>
    public static int NextBookmarkId(FlowDocument doc)
    {
        int max = 0;
        foreach (var c in EmbeddedRepair.Containers(doc).OfType<InlineUIContainer>())
            if (c.Child is OpaqueElement { Xml: { } xml } && xml.Contains("bookmark"))
                foreach (Match m in Regex.Matches(xml, @"<w:bookmark(?:Start|End)\b[^>]*?w:id=""(\d+)"""))
                    if (int.TryParse(m.Groups[1].Value, out var n)) max = Math.Max(max, n);
        return max + 1;
    }

    /// <summary>Adds a bookmark around a range (two hidden markers). Returns its id.</summary>
    public static int AddBookmark(FlowDocument doc, string name, TextPointer start, TextPointer end)
    {
        var id = NextBookmarkId(doc);
        var n = WebUtility.HtmlEncode(name);
        if (end.CompareTo(start) < 0) (start, end) = (end, start);
        var endPos = InsertionSpot(end, LogicalDirection.Backward);
        _ = new InlineUIContainer(HiddenMarker($"<w:bookmarkEnd w:id=\"{id}\"/>"), endPos) { BaselineAlignment = BaselineAlignment.Baseline };
        var startPos = InsertionSpot(start, LogicalDirection.Forward);
        _ = new InlineUIContainer(HiddenMarker($"<w:bookmarkStart w:id=\"{id}\" w:name=\"{n}\"/>"), startPos) { BaselineAlignment = BaselineAlignment.Baseline };
        return id;
    }

    /// <summary>A position where an inline can be inserted (inside a paragraph).</summary>
    private static TextPointer InsertionSpot(TextPointer p, LogicalDirection dir)
    {
        var pos = p.IsAtInsertionPosition ? p : p.GetInsertionPosition(dir);
        return pos ?? p;
    }

    /// <summary>Removes a bookmark's markers (other content sharing the markers is kept).</summary>
    public static bool DeleteBookmark(FlowDocument doc, string name)
    {
        var b = FindBookmark(doc, name);
        if (b == null) return false;
        var startRe = new Regex(@"<w:bookmarkStart\b[^>]*?w:name=""" + Regex.Escape(WebUtility.HtmlEncode(b.Name)) + @"""[^>]*?/?>", RegexOptions.IgnoreCase);
        var endRe = new Regex(@"<w:bookmarkEnd\b[^>]*?w:id=""" + Regex.Escape(b.Id) + @"""[^>]*?/?>");
        foreach (var c in new[] { b.Start, b.End }.Distinct())
        {
            if (c.Child is not OpaqueElement oe) continue;
            var xml = endRe.Replace(startRe.Replace(oe.Xml, "", 1), "", 1);
            if (xml == oe.Xml) continue;
            var siblings = FieldOps.Siblings(c);
            if (xml.Trim().Length > 0) siblings.InsertBefore(c, new InlineUIContainer(HiddenMarker(xml)) { BaselineAlignment = c.BaselineAlignment });
            siblings.Remove(c);
        }
        return true;
    }

    /// <summary>A unique hidden bookmark name like Word's (_Toc123456789, _Ref123456789).</summary>
    public static string NewHiddenName(FlowDocument doc, string prefix)
    {
        var used = new HashSet<string>(Bookmarks(doc).Select(b => b.Name), StringComparer.OrdinalIgnoreCase);
        var rnd = new Random();
        string name;
        do name = prefix + rnd.Next(100000000, 999999999).ToString(CultureInfo.InvariantCulture); while (used.Contains(name));
        return name;
    }

    #endregion

    #region Leaders

    public const string LeaderTag = "OpenPage.TocLeader";

    public static bool IsLeader(OpaqueElement oe) => oe?.Tag is string s && s.StartsWith(LeaderTag, StringComparison.Ordinal);

    public static bool IsLeader(Inline i) => (i as InlineUIContainer)?.Child is OpaqueElement oe && IsLeader(oe);

    /// <summary>"dot", "hyphen", "underscore", "middleDot" or "none".</summary>
    public static string LeaderKind(OpaqueElement oe) => IsLeader(oe) && ((string)oe.Tag).Length > LeaderTag.Length + 1 ? ((string)oe.Tag)[(LeaderTag.Length + 1)..] : "dot";

    /// <summary>A TOC leader: saved as the tab run (xml), shown as a right-aligned row of dots that ends at the page number.</summary>
    public static InlineUIContainer CreateLeader(string leader, string tabRunXml, Run format)
    {
        leader = string.IsNullOrEmpty(leader) ? "dot" : leader;
        var ch = leader switch { "hyphen" => '-', "underscore" => '_', "middleDot" => '·', "none" => ' ', _ => '.' };
        var block = new TextBlock
        {
            Text = leader == "none" ? "" : new string(ch, 400),
            TextAlignment = TextAlignment.Right,
            TextWrapping = TextWrapping.NoWrap,
            ClipToBounds = true,
        };
        if (format != null)
        {
            block.FontFamily = format.FontFamily;
            block.FontSize = format.FontSize;
        } // the color is inherited from the entry (TocBuilder.PlainLink)
        var oe = new OpaqueElement(tabRunXml ?? "<w:r><w:tab/></w:r>", OpaqueKind.Drawing)
        {
            Tag = LeaderTag + ":" + leader,
            Child = block,
            Width = 24,
            ClipToBounds = true,
            Background = Brushes.Transparent,
            IsHitTestVisible = false,
        };
        return new InlineUIContainer(oe) { BaselineAlignment = BaselineAlignment.TextBottom };
    }

    #endregion
}

/// <summary>Recalculates supported fields (F9). TOC fields are updated by TocBuilder.</summary>
public static class FieldUpdater
{
    public static readonly string[] Supported =
    {
        "PAGE", "NUMPAGES", "SECTIONPAGES", "DATE", "TIME", "CREATEDATE", "SAVEDATE", "PRINTDATE",
        "FILENAME", "AUTHOR", "TITLE", "SEQ", "REF", "PAGEREF",
    };

    public static bool IsSupported(string name) => Supported.Contains(name?.ToUpperInvariant());

    /// <summary>Fields whose result depends on the page layout.</summary>
    public static bool IsPageDependent(string name) => name?.ToUpperInvariant() is "PAGE" or "NUMPAGES" or "SECTIONPAGES" or "PAGEREF";

    /// <summary>Updates the given inline fields; returns how many results changed.</summary>
    /// <param name="pages">null: every field; true: only page-dependent fields; false: only the others.</param>
    public static int Update(FlowDocument doc, IEnumerable<FieldInfo> targets, IFieldContext ctx, bool? pages = null)
    {
        var wanted = new HashSet<Span>(targets.Where(f => !f.IsToc && f.Span != null).Select(f => f.Span));
        if (wanted.Count == 0) return 0;
        var all = FieldOps.Fields(doc).Where(f => !f.IsToc).ToList();
        var seq = SeqValues(doc, all);
        int changed = 0;
        foreach (var seqPass in new[] { true, false }) // captions first: REF fields read the numbers SEQ fields produce
        {
            foreach (var f in all)
            {
                if (!wanted.Contains(f.Span)) continue;
                var code = FieldCode.Parse(f.Instruction);
                if ((code.Name == "SEQ") != seqPass) continue;
                if (pages != null && IsPageDependent(code.Name) != pages.Value) continue;
                string text;
                try { text = Evaluate(doc, f, code, ctx, seq); }
                catch (Exception ex) { System.Diagnostics.Trace.WriteLine("FieldUpdater: " + ex.Message); text = null; }
                if (text != null && FieldOps.SetResult(f, text)) changed++;
            }
        }
        return changed;
    }

    /// <summary>The value of every SEQ field (numbering per identifier, \r resets, \c repeats, \s restarts after headings).</summary>
    public static Dictionary<Span, int> SeqValues(FlowDocument doc, List<FieldInfo> all)
    {
        var result = new Dictionary<Span, int>();
        var paragraphs = DocHelpers.AllParagraphs(doc.Blocks).ToList();
        var index = new Dictionary<Paragraph, int>();
        for (int i = 0; i < paragraphs.Count; i++) index[paragraphs[i]] = i;
        var headings = paragraphs.Select((p, i) => (Index: i, Level: TocBuilder.HeadingLevel(p))).Where(h => h.Level >= 0).ToList();
        var counters = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var lastPara = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in all)
        {
            var code = FieldCode.Parse(f.Instruction);
            if (code.Name != "SEQ" || code.Args.Count == 0) continue;
            var id = code.Args[0];
            var para = f.Span.ElementStart.Paragraph;
            var at = para != null && index.TryGetValue(para, out var pi) ? pi : -1;
            var value = counters.GetValueOrDefault(id);
            if (code.Get('s') is string s && int.TryParse(s, out var lvl) && lastPara.TryGetValue(id, out var prev)
                && headings.Any(h => h.Index > prev && h.Index <= at && h.Level < lvl))
                value = 0;
            if (code.Get('r') is string r && int.TryParse(r, out var reset)) value = reset;
            else if (!code.Has('c')) value++;
            counters[id] = value;
            lastPara[id] = at;
            result[f.Span] = value;
        }
        return result;
    }

    private static string Evaluate(FlowDocument doc, FieldInfo f, FieldCode code, IFieldContext ctx, Dictionary<Span, int> seq)
    {
        switch (code.Name)
        {
            case "PAGE":
                var page = ctx.PageOf(f.Start);
                return page > 0 ? FieldOps.FormatNumber(page, code.Formats) : null;
            case "NUMPAGES":
                return ctx.PageCount > 0 ? FieldOps.FormatNumber(ctx.PageCount, code.Formats) : null;
            case "SECTIONPAGES":
                var sp = ctx.SectionPages(f.Start);
                return sp > 0 ? FieldOps.FormatNumber(sp, code.Formats) : null;
            case "DATE":
                return FieldOps.ApplyCase(FieldOps.FormatDate(DateTime.Now, code.DatePicture, "M/d/yyyy"), code.Formats);
            case "TIME":
                return FieldOps.ApplyCase(FieldOps.FormatDate(DateTime.Now, code.DatePicture, "h:mm AM/PM"), code.Formats);
            case "CREATEDATE" or "SAVEDATE" or "PRINTDATE":
                var when = code.Name switch { "CREATEDATE" => ctx.Created, "SAVEDATE" => ctx.Saved, _ => ctx.Printed };
                return when is DateTime d ? FieldOps.ApplyCase(FieldOps.FormatDate(d, code.DatePicture, "M/d/yyyy h:mm:ss AM/PM"), code.Formats) : null;
            case "FILENAME":
                return FieldOps.ApplyCase(ctx.FileName(code.Has('p')) ?? "", code.Formats);
            case "AUTHOR":
                return FieldOps.ApplyCase(ctx.Author ?? "", code.Formats);
            case "TITLE":
                return FieldOps.ApplyCase(ctx.Title ?? "", code.Formats);
            case "SEQ":
                if (!seq.TryGetValue(f.Span, out var n)) return null;
                return code.Has('h') && code.Formats.Count == 0 ? "" : FieldOps.FormatNumber(n, code.Formats);
            case "REF":
                if (code.Args.Count == 0) return null;
                var b = FieldOps.FindBookmark(doc, code.Args[0]);
                if (b == null) return "Error! Reference source not found.";
                if (b.Start.ElementStart.CompareTo(f.Start) <= 0 && b.End.ElementEnd.CompareTo(f.EndPointer) >= 0) return null; // would quote itself
                return FieldOps.ApplyCase(FieldOps.BookmarkText(b), code.Formats);
            case "PAGEREF":
                if (code.Args.Count == 0) return null;
                var target = FieldOps.FindBookmark(doc, code.Args[0]);
                if (target == null) return "Error! Bookmark not defined.";
                var p = ctx.PageOf(target.Start.ElementEnd);
                return p > 0 ? FieldOps.FormatNumber(p, code.Formats) : null;
            default:
                return null;
        }
    }
}
