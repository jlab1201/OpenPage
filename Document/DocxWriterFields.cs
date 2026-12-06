using System.Windows.Documents;
using DocumentFormat.OpenXml;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace OpenPage.Document;

/*
 * DocxWriter: fields (model: FieldOps.cs).
 *  - Field markers are opaque XML: preserve mode re-emits them like any kept content; new files write them too (the
 *    WriteInlines hook accepts FieldOps.IsWritableMarkup: fldChar/instrText runs and TOC leader tab runs only).
 *  - A TOC Section is written paragraph by paragraph; if editing removed its code or end marker they are put back
 *    (so the field stays balanced), generated entries get their right tab stop (with the leader) and keep Word's
 *    plain look (no Hyperlink character style).
 *  - TOC n / Caption / Table of Figures / TOC Heading styles are added to styles.xml when the body uses them and the
 *    package doesn't define them (FieldStyles).
 */
public partial class DocxWriter
{
    private IEnumerable<OpenXmlElement> WriteTocSection(Section s)
    {
        var output = new List<OpenXmlElement>();
        var generated = new List<(Paragraph Source, W.Paragraph Written)>();
        foreach (var block in s.Blocks)
        {
            var els = WriteBlock(block).ToList();
            if (block is Paragraph p && els.Count == 1 && els[0] is W.Paragraph wp && TocBuilder.GetTabLeader(p) != null) generated.Add((p, wp));
            output.AddRange(els);
        }
        var paragraphs = output.OfType<W.Paragraph>().ToList();
        if (paragraphs.Count == 0) return output;
        try
        {
            // Keep the field balanced: code marker first, end marker last.
            var chars = output.SelectMany(e => e.Descendants<W.FieldChar>()).ToList();
            var first = chars.FirstOrDefault();
            var instr = string.Concat(paragraphs[0].Descendants<W.FieldCode>().Select(c => c.Text));
            if (first?.FieldCharType?.Value != W.FieldCharValues.Begin || FieldCode.Parse(instr).Name != "TOC")
            {
                var code = Parsed(FragKind.Inline, FieldOps.CodeXml(TocBuilder.GetInstruction(s) ?? new TocOptions().Instruction()));
                var anchor = paragraphs[0].ParagraphProperties;
                foreach (var el in Enumerable.Reverse(code))
                {
                    if (anchor != null) paragraphs[0].InsertAfter(el, anchor); else paragraphs[0].PrependChild(el);
                }
                chars = output.SelectMany(e => e.Descendants<W.FieldChar>()).ToList();
            }
            int depth = 0;
            foreach (var c in chars)
            {
                if (c.FieldCharType?.Value == W.FieldCharValues.Begin) depth++;
                else if (c.FieldCharType?.Value == W.FieldCharValues.End) depth--;
            }
            for (; depth > 0; depth--)
                foreach (var el in Parsed(FragKind.Inline, FieldOps.EndXml())) paragraphs[^1].Append(el);

            foreach (var (source, written) in generated)
            {
                var leader = TocBuilder.GetTabLeader(source);
                if (!string.IsNullOrEmpty(leader))
                {
                    var pPr = written.ParagraphProperties;
                    if (pPr == null) written.PrependChild(pPr = new W.ParagraphProperties());
                    if (pPr.Tabs == null)
                    {
                        var pos = Units.PxToTwips(_page.ContentWidth - Math.Max(0, source.Margin.Right)) - 10;
                        pPr.Tabs = new W.Tabs(new W.TabStop { Val = W.TabStopValues.Right, Leader = LeaderValue(leader), Position = pos });
                    }
                }
                // Entries are links without the Hyperlink character style (Word shows them as plain text).
                foreach (var rs in written.Descendants<W.Hyperlink>().SelectMany(h => h.Descendants<W.RunStyle>()).Where(r => r.Val?.Value == StyleRef("Hyperlink")).ToList())
                {
                    var rPr = rs.Parent;
                    rs.Remove();
                    if (rPr is W.RunProperties { HasChildren: false } empty) empty.Remove();
                }
            }
        }
        catch (Exception ex) { System.Diagnostics.Trace.WriteLine("DocxWriter: TOC fix-up skipped: " + ex.Message); }
        return output;
    }

    private static W.TabStopLeaderCharValues LeaderValue(string leader) => leader switch
    {
        "hyphen" => W.TabStopLeaderCharValues.Hyphen,
        "underscore" => W.TabStopLeaderCharValues.Underscore,
        "middleDot" => W.TabStopLeaderCharValues.MiddleDot,
        "none" => W.TabStopLeaderCharValues.None,
        _ => W.TabStopLeaderCharValues.Dot,
    };

    /// <summary>New files: paragraphs in TOC n / Caption... styles keep their style (DocStyles doesn't know them).</summary>
    private void FixFieldStyle(Paragraph p, W.Paragraph para)
    {
        if (_preserve || FieldStyles.Find(p.Tag as string) is not (string id, _)) return;
        var pPr = para.ParagraphProperties;
        if (pPr == null) para.PrependChild(pPr = new W.ParagraphProperties());
        pPr.ParagraphStyleId ??= new W.ParagraphStyleId { Val = id };
    }

    /// <summary>New files: definitions for the field styles the body uses.</summary>
    private void AddFieldStyles(W.Styles styles, W.Body body)
    {
        var have = new HashSet<string>(styles.Elements<W.Style>().Select(s => s.StyleId?.Value).Where(v => v != null));
        var used = body.Descendants<W.ParagraphStyleId>().Select(s => s.Val?.Value).Where(v => v != null && !have.Contains(v)).Distinct().ToList();
        foreach (var style in FieldStyles.All("Normal", Units.PxToTwips(_page.ContentWidth) - 10))
            if (used.Contains(style.StyleId?.Value)) styles.Append(style);
    }
}

/// <summary>Paragraph styles the field features use (Word's built-in definitions), added to packages that lack them.</summary>
public static class FieldStyles
{
    public static (string Id, string Name)? Find(string id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        if (id.Length == 4 && id.StartsWith("TOC", StringComparison.OrdinalIgnoreCase) && id[3] is >= '1' and <= '9')
            return ("TOC" + id[3], "toc " + id[3]);
        if (id.Equals("Caption", StringComparison.OrdinalIgnoreCase)) return ("Caption", "caption");
        if (id.Equals("TableofFigures", StringComparison.OrdinalIgnoreCase)) return ("TableofFigures", "table of figures");
        if (id.Equals("TOCHeading", StringComparison.OrdinalIgnoreCase)) return ("TOCHeading", "TOC Heading");
        return null;
    }

    public static IEnumerable<W.Style> All(string basedOn, int tabPos)
    {
        basedOn ??= "Normal";
        for (int n = 1; n <= 9; n++)
        {
            var pPr = new W.StyleParagraphProperties(
                new W.Tabs(new W.TabStop { Val = W.TabStopValues.Right, Leader = W.TabStopLeaderCharValues.Dot, Position = tabPos }),
                new W.SpacingBetweenLines { After = "100" });
            if (n > 1) pPr.Append(new W.Indentation { Left = (220 * (n - 1)).ToString() });
            yield return new W.Style(
                new W.StyleName { Val = "toc " + n }, new W.BasedOn { Val = basedOn }, new W.NextParagraphStyle { Val = basedOn },
                new W.AutoRedefine(), new W.UIPriority { Val = 39 }, new W.UnhideWhenUsed(), pPr)
            { Type = W.StyleValues.Paragraph, StyleId = "TOC" + n };
        }
        yield return new W.Style(
            new W.StyleName { Val = "caption" }, new W.BasedOn { Val = basedOn }, new W.NextParagraphStyle { Val = basedOn },
            new W.UIPriority { Val = 35 }, new W.UnhideWhenUsed(), new W.PrimaryStyle(),
            new W.StyleParagraphProperties(new W.SpacingBetweenLines { After = "200", Line = "240", LineRule = W.LineSpacingRuleValues.Auto }),
            new W.StyleRunProperties(new W.Italic(), new W.ItalicComplexScript(), new W.Color { Val = "44546A" },
                new W.FontSize { Val = "18" }, new W.FontSizeComplexScript { Val = "18" }))
        { Type = W.StyleValues.Paragraph, StyleId = "Caption" };
        yield return new W.Style(
            new W.StyleName { Val = "table of figures" }, new W.BasedOn { Val = basedOn }, new W.NextParagraphStyle { Val = basedOn },
            new W.UIPriority { Val = 99 }, new W.UnhideWhenUsed(),
            new W.StyleParagraphProperties(new W.SpacingBetweenLines { After = "0" }))
        { Type = W.StyleValues.Paragraph, StyleId = "TableofFigures" };
        yield return new W.Style(
            new W.StyleName { Val = "TOC Heading" }, new W.BasedOn { Val = basedOn }, new W.NextParagraphStyle { Val = basedOn },
            new W.UIPriority { Val = 39 }, new W.UnhideWhenUsed(), new W.PrimaryStyle(),
            new W.StyleParagraphProperties(new W.KeepNext(), new W.KeepLines(), new W.SpacingBetweenLines { Before = "240", After = "0" },
                new W.OutlineLevel { Val = 9 }),
            new W.StyleRunProperties(new W.RunFonts { Ascii = "Calibri Light", HighAnsi = "Calibri Light" }, new W.Color { Val = "2F5496" },
                new W.FontSize { Val = "32" }, new W.FontSizeComplexScript { Val = "32" }))
        { Type = W.StyleValues.Paragraph, StyleId = "TOCHeading" };
    }
}
