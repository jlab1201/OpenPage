using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace OpenPage.Document;

/// <summary>Table of contents options (Custom Table of Contents dialog) and their TOC instruction.</summary>
public sealed class TocOptions
{
    public int MinLevel { get; set; } = 1;
    public int MaxLevel { get; set; } = 3;
    public bool Hyperlinks { get; set; } = true;
    public bool PageNumbers { get; set; } = true;
    public bool RightAlign { get; set; } = true;
    /// <summary>"dot", "hyphen", "underscore" or "none".</summary>
    public string Leader { get; set; } = "dot";

    /// <summary>TOC \o "1-3" \h \z \u (+ \n when page numbers are hidden, \p " " when they follow the text).</summary>
    public string Instruction()
    {
        var s = $"TOC \\o \"{MinLevel}-{MaxLevel}\"";
        if (Hyperlinks) s += " \\h";
        s += " \\z \\u";
        if (!PageNumbers) s += $" \\n \"{MinLevel}-{MaxLevel}\"";
        else if (!RightAlign) s += " \\p \" \"";
        return s;
    }

    public static TocOptions FromInstruction(string instruction)
    {
        var code = FieldCode.Parse(instruction);
        var o = new TocOptions { Hyperlinks = code.Has('h'), PageNumbers = !code.Has('n'), RightAlign = !code.Has('p') };
        var range = code.Get('o');
        if (range != null)
        {
            var parts = range.Split('-');
            if (parts.Length == 2 && int.TryParse(parts[0], out var a) && int.TryParse(parts[1], out var b))
            {
                o.MinLevel = Math.Clamp(a, 1, 9);
                o.MaxLevel = Math.Clamp(b, o.MinLevel, 9);
            }
        }
        else if (!code.Has('u') && !code.Has('t')) { o.MinLevel = 1; o.MaxLevel = 9; }
        return o;
    }
}

/// <summary>Builds and updates tables of contents (FieldOps.cs: a TOC is a Section with FieldOps.Toc).</summary>
public static class TocBuilder
{
    public sealed record Heading(Paragraph Paragraph, int Level, string Text);

    /// <summary>On generated TOC paragraphs: the leader of their right tab ("dot"...); the writer adds the tab stop.</summary>
    public static readonly DependencyProperty TabLeaderProperty =
        DependencyProperty.RegisterAttached("TabLeader", typeof(string), typeof(TocBuilder), new PropertyMetadata(null));

    public static string GetTabLeader(DependencyObject o) => (string)o.GetValue(TabLeaderProperty);
    public static void SetTabLeader(DependencyObject o, string value) => o.SetValue(TabLeaderProperty, value);

    /// <summary>On a TOC Section: its instruction (used to rebuild the code marker if editing deleted it).</summary>
    public static readonly DependencyProperty InstructionProperty =
        DependencyProperty.RegisterAttached("Instruction", typeof(string), typeof(TocBuilder), new PropertyMetadata(null));

    public static string GetInstruction(DependencyObject o) => (string)o.GetValue(InstructionProperty);
    public static void SetInstruction(DependencyObject o, string value) => o.SetValue(InstructionProperty, value);

    /// <summary>0-based heading level of a paragraph (style catalog first, then the level the reader resolved); -1 when none.</summary>
    public static int HeadingLevel(Paragraph p)
    {
        var style = DocStyles.Find(p.Tag as string);
        if (style != null) return style.OutlineLevel;
        return Ooxml.GetOutlineLevel(p);
    }

    /// <summary>Headings in document order within the options' levels (paragraphs inside TOCs are skipped).</summary>
    public static List<Heading> CollectHeadings(FlowDocument doc, TocOptions o)
    {
        var list = new List<Heading>();
        foreach (var p in DocHelpers.AllParagraphs(doc.Blocks))
        {
            if (FieldOps.TocAt(p.ContentStart) != null) continue;
            var level = HeadingLevel(p) + 1;
            if (level < o.MinLevel || level > o.MaxLevel) continue;
            var text = FieldOps.PlainText(p.ContentStart, p.ContentEnd).Replace('\t', ' ').Replace('\n', ' ').Trim();
            if (text.Length == 0) continue;
            list.Add(new Heading(p, level, text));
        }
        return list;
    }

    /// <summary>The _Toc bookmark around a heading: an existing one, or a new one (markers inserted into the paragraph).</summary>
    public static string EnsureBookmark(FlowDocument doc, Paragraph p)
    {
        foreach (var c in FieldOps.FlatInlines(p.Inlines).OfType<InlineUIContainer>())
        {
            if (c.Child is not OpaqueElement { Xml: { } xml } || !xml.Contains("bookmarkStart")) continue;
            var m = System.Text.RegularExpressions.Regex.Match(xml, @"<w:bookmarkStart\b[^>]*?w:name=""(_Toc[^""]*)""");
            if (m.Success) return m.Groups[1].Value;
        }
        var name = FieldOps.NewHiddenName(doc, "_Toc");
        var id = FieldOps.NextBookmarkId(doc);
        var start = FieldOps.MarkerInline($"<w:bookmarkStart w:id=\"{id}\" w:name=\"{name}\"/>");
        var end = FieldOps.MarkerInline($"<w:bookmarkEnd w:id=\"{id}\"/>");
        if (p.Inlines.FirstInline is Inline first) p.Inlines.InsertBefore(first, start); else p.Inlines.Add(start);
        p.Inlines.Add(end);
        return name;
    }

    /// <summary>Word's TOC n paragraph look: indent 0.15" per level, 5 pt after.</summary>
    public static Paragraph EntryParagraph(int level, FlowDocument doc)
    {
        var p = new Paragraph
        {
            Tag = "TOC" + level,
            Margin = new Thickness(Units.TwipsToPx(220 * (level - 1)), 0, 0, Units.PtToPx(5)),
            TextAlignment = TextAlignment.Left,
        };
        if (doc != null)
        {
            p.FontFamily = doc.FontFamily;
            p.FontSize = doc.FontSize;
        }
        p.FontWeight = FontWeights.Normal;
        p.FontStyle = FontStyles.Normal;
        p.Foreground = Brushes.Black;
        return p;
    }

    /// <summary>
    /// The TOC paragraphs: per heading [link: text, leader, PAGEREF field], with the TOC code marker at the start of the first
    /// paragraph and the end marker at the end of the last. codeXml/endXml: the original markers when updating a TOC.
    /// </summary>
    public static List<Paragraph> BuildParagraphs(FlowDocument doc, TocOptions o, List<(Heading Heading, string Bookmark, int Page)> entries,
                                                  string codeXml, string endXml)
    {
        var paragraphs = new List<Paragraph>();
        foreach (var (h, bookmark, page) in entries)
        {
            var p = EntryParagraph(h.Level, doc);
            var leader = o.PageNumbers && o.RightAlign ? o.Leader : null;
            SetTabLeader(p, leader ?? ""); // marks the paragraph as generated (DocxWriterFields.cs)
            InlineCollection target = p.Inlines;
            if (o.Hyperlinks)
            {
                var link = new Hyperlink { NavigateUri = new Uri("#" + bookmark, UriKind.Relative) };
                p.Inlines.Add(link);
                target = link.Inlines;
            }
            var text = new Run(h.Text);
            target.Add(text);
            if (o.PageNumbers)
            {
                if (o.RightAlign) target.Add(FieldOps.CreateLeader(leader, "<w:r><w:tab/></w:r>", null));
                else target.Add(new Run(" "));
                target.Add(FieldOps.CreateField($"PAGEREF {bookmark} \\h", page.ToString(CultureInfo.InvariantCulture), null));
            }
            if (o.Hyperlinks) PlainLink((Hyperlink)p.Inlines.FirstInline, p);
            paragraphs.Add(p);
        }
        if (paragraphs.Count == 0)
        {
            var empty = EntryParagraph(1, doc);
            empty.Inlines.Add(new Run("No table of contents entries found."));
            paragraphs.Add(empty);
        }
        var firstPara = paragraphs[0];
        var code = FieldOps.MarkerInline(codeXml ?? FieldOps.CodeXml(o.Instruction()));
        if (firstPara.Inlines.FirstInline is Inline head) firstPara.Inlines.InsertBefore(head, code); else firstPara.Inlines.Add(code);
        paragraphs[^1].Inlines.Add(FieldOps.MarkerInline(endXml ?? FieldOps.EndXml()));
        return paragraphs;
    }

    /// <summary>TOC links look like the entry text (Word doesn't show TOC entries as blue links).</summary>
    public static void PlainLink(Hyperlink h, Paragraph p)
    {
        var fg = p.Foreground is SolidColorBrush b ? b : Brushes.Black;
        h.Foreground = fg;
        h.TextDecorations = new TextDecorationCollection();
        foreach (var r in AllRuns(h.Inlines))
        {
            var original = Ooxml.GetOriginalProps(r) ?? "";
            if (original.Contains("<w:color") || original.Contains("<w:u ")) continue; // the document's own formatting
            if (Ooxml.GetSnapshot(r) is RunSnapshot)
            {
                r.Foreground = fg;
                r.TextDecorations = new TextDecorationCollection();
                Ooxml.SetSnapshot(r, Ooxml.CaptureRun(r)); // display only: the run's XML stays as it was
            }
            else
            {
                r.ClearValue(TextElement.ForegroundProperty);
                r.ClearValue(Inline.TextDecorationsProperty);
            }
        }
    }

    private static IEnumerable<Run> AllRuns(InlineCollection inlines)
    {
        foreach (var i in inlines)
        {
            if (i is Run r) yield return r;
            else if (i is Span s) foreach (var x in AllRuns(s.Inlines)) yield return x;
        }
    }

    #region Leaders

    /// <summary>Sizes every leader of the TOC paragraphs so the page number ends at the right edge of the text column.</summary>
    public static void LayoutLeaders(Section section, double contentWidth)
    {
        if (section == null) return;
        foreach (var p in DocHelpers.AllParagraphs(section.Blocks).ToList()) LayoutLeader(p, contentWidth);
    }

    public static void LayoutLeaders(FlowDocument doc, double contentWidth)
    {
        if (doc == null) return;
        foreach (var s in TocSections(doc.Blocks).ToList()) LayoutLeaders(s, contentWidth);
    }

    public static IEnumerable<Section> TocSections(BlockCollection blocks)
    {
        foreach (var b in blocks)
        {
            if (b is Section s)
            {
                if (FieldOps.IsToc(s)) yield return s;
                foreach (var inner in TocSections(s.Blocks)) yield return inner;
            }
        }
    }

    private const double Slack = 4; // keeps the number from wrapping on rounding differences

    /// <summary>Width so that [text][leader][number] fills the line (on the last line of a wrapped entry). True when changed.</summary>
    public static bool LayoutLeader(Paragraph p, double contentWidth)
    {
        var flat = FieldOps.FlatInlinesDeep(p.Inlines).ToList();
        var leaderIndex = flat.FindIndex(FieldOps.IsLeader);
        if (leaderIndex < 0) return false;
        var leader = (OpaqueElement)((InlineUIContainer)flat[leaderIndex]).Child;
        var available = contentWidth - Math.Max(0, p.Margin.Left) - Math.Max(0, p.Margin.Right) - p.Padding.Left - p.Padding.Right;
        if (available < 40) return false;
        double before = Math.Max(0, p.TextIndent);
        for (int i = 0; i < leaderIndex; i++)
        {
            if (flat[i] is LineBreak) { before = 0; continue; }
            before += Measure(flat[i]);
        }
        double after = 0;
        for (int i = leaderIndex + 1; i < flat.Count; i++) after += Measure(flat[i]);
        var lastLine = before > available ? before % available : before;
        var width = available - lastLine - after - Slack;
        if (width < 8) width = Math.Max(8, available - after - Slack); // no room: the leader starts a new line, like Word
        width = Math.Floor(width);
        if (Math.Abs(leader.Width - width) < 0.5) return false;
        leader.Width = width;
        if (leader.Child is TextBlock tb)
        {
            tb.Width = width;
            var run = flat.Take(leaderIndex).OfType<Run>().LastOrDefault() ?? flat.Skip(leaderIndex + 1).OfType<Run>().FirstOrDefault();
            if (run != null)
            {
                tb.FontFamily = run.FontFamily;
                tb.FontSize = run.FontSize;
            }
            leader.Height = Math.Ceiling((tb.FontFamily?.LineSpacing ?? 1.2) * tb.FontSize);
        }
        return true;
    }

    private static double Measure(Inline i)
    {
        switch (i)
        {
            case Run r when !string.IsNullOrEmpty(r.Text):
                var ft = new FormattedText(r.Text.Replace('\t', ' '), CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                    new Typeface(r.FontFamily, r.FontStyle, r.FontWeight, r.FontStretch), Math.Max(1, r.FontSize), Brushes.Black, null,
                    TextFormattingMode.Ideal, 1.0);
                return ft.WidthIncludingTrailingWhitespace;
            case InlineUIContainer { Child: FrameworkElement fe }:
                if (FieldOps.IsLeader(i)) return 0;
                var w = !double.IsNaN(fe.Width) ? fe.Width : fe.DesiredSize.Width;
                return Math.Max(0, w + fe.Margin.Left + fe.Margin.Right);
            default:
                return 0;
        }
    }

    #endregion
}
