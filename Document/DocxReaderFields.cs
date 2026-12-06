using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using DocumentFormat.OpenXml;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace OpenPage.Document;

// DocxReader: body fields become field Spans and TOC Sections (model: FieldOps.cs).
public partial class DocxReader
{
    /// <summary>Hidden markers holding fldChar runs (never merged with other hidden content) and their fldChar types.</summary>
    private readonly Dictionary<OpaqueElement, string[]> _fieldMarks = new();

    private bool IsFieldMark(OpaqueElement o) => o != null && _fieldMarks.ContainsKey(o);

    /// <summary>A hidden marker for a run holding fldChar(s) (complex fields, and the begin/end of a w:fldSimple).</summary>
    private Inline FieldCharInline(string runXml)
    {
        var el = CreateHidden(runXml);
        _fieldMarks[el] = FieldOps.CharTypes(runXml).ToArray();
        return new InlineUIContainer(el) { BaselineAlignment = BaselineAlignment.Baseline };
    }

    #region Info bar

    /// <summary>Field names with nothing to calculate (Word doesn't update them either): not reported.</summary>
    private static readonly HashSet<string> ResultlessFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "HYPERLINK", "XE", "TC", "TA", "RD", "PRIVATE", "ADDIN", "FORMTEXT", "FORMCHECKBOX", "FORMDROPDOWN", "GOTOBUTTON", "MACROBUTTON",
    };

    /// <summary>
    /// Info bar entries for body fields that stay locked: fields OpenPage can't calculate (kept with their last result)
    /// and fields left unstructured (spanning paragraphs, holding pictures/notes/comments, or tracked), kept verbatim.
    /// </summary>
    private void DetectFields(FlowDocument doc)
    {
        try
        {
            var unknown = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in FieldOps.Fields(doc))
                if (!f.IsToc && f.Name.Length > 0 && !FieldUpdater.IsSupported(f.Name) && !ResultlessFields.Contains(f.Name)) unknown.Add(f.Name);
            if (unknown.Count > 0)
                _preserved.Add($"fields OpenPage can't update ({string.Join(", ", unknown.Take(3))}{(unknown.Count > 3 ? ", ..." : "")}; their last result is kept)");

            // A begin marker still in the body was never grouped into a field Span or TOC Section.
            bool InBody(DependencyObject o)
            {
                while (o != null && o is not FlowDocument) o = LogicalTreeHelper.GetParent(o);
                return ReferenceEquals(o, doc);
            }
            if (_fieldMarks.Any(m => m.Value.Contains("begin") && InBody(m.Key)))
                _preserved.Add("complex fields (spanning paragraphs, holding pictures or notes, or tracked)");
        }
        catch (Exception ex) { System.Diagnostics.Trace.WriteLine("DocxReader: field detection: " + ex.Message); }
    }

    #endregion

    #region Inline fields

    private sealed class OpenField
    {
        public int Begin, Separate = -1, End = -1;
        public OpenField Parent;
    }

    /// <summary>Groups the field markers of a body paragraph into field Spans (fields that open and close in the same container).</summary>
    private void StructureFields(Paragraph para)
    {
        if (_part != _main || _fieldMarks.Count == 0) return;
        try { StructureInlines(para.Inlines); }
        catch (Exception ex) { System.Diagnostics.Trace.WriteLine("DocxReader: fields left flat: " + ex.Message); }
    }

    private void StructureInlines(InlineCollection inlines)
    {
        foreach (var h in inlines.OfType<Hyperlink>().ToList()) StructureInlines(h.Inlines);
        var items = inlines.ToList();
        var stack = new List<OpenField>();
        var all = new List<OpenField>();
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is not InlineUIContainer { Child: OpaqueElement o } || !_fieldMarks.TryGetValue(o, out var events)) continue;
            foreach (var ev in events)
            {
                switch (ev)
                {
                    case "begin":
                        var f = new OpenField { Begin = i, Parent = stack.LastOrDefault() };
                        stack.Add(f);
                        all.Add(f);
                        break;
                    case "separate":
                        if (stack.Count > 0 && stack[^1].Separate < 0) stack[^1].Separate = i;
                        break;
                    case "end":
                        if (stack.Count == 0) break;
                        stack[^1].End = i;
                        stack.RemoveAt(stack.Count - 1);
                        break;
                }
            }
        }
        // Top-level fields of this container: closed, and not nested in another closed field (that one structures its
        // own result) nor in the code of an open one.
        var groups = all.Where(f => f.End >= 0 && (f.Parent == null || f.Parent.End < 0 && f.Parent.Separate >= 0 && f.Begin > f.Parent.Separate))
                        .OrderByDescending(f => f.Begin).ToList();
        foreach (var g in groups) Group(inlines, items, g);
    }

    private static bool IsPlainHidden(Inline i) => i is InlineUIContainer { Child: OpaqueElement { Kind: OpaqueKind.Hidden } oe } && oe is not CommentAnchor;

    private void Group(InlineCollection inlines, List<Inline> items, OpenField f)
    {
        var codeEnd = f.Separate >= 0 ? f.Separate : f.End;
        if (codeEnd < f.Begin) return;
        var code = items.GetRange(f.Begin, codeEnd - f.Begin + 1);
        if (!code.All(IsPlainHidden)) return;
        var result = f.Separate >= 0 ? items.GetRange(f.Separate + 1, f.End - f.Separate - 1) : new List<Inline>();
        if (!result.All(r => r is Run or LineBreak or Span || IsPlainHidden(r))) return; // pictures, notes, comments: kept flat
        var end = f.Separate >= 0 ? items[f.End] : null;
        if (items.GetRange(f.Begin, f.End - f.Begin + 1).Any(i => RevisionStore.KeyOf(i) != 0)) return; // tracked: leave alone

        var span = new Span();
        inlines.InsertBefore(items[f.Begin], span);
        span.Inlines.Add(new InlineUIContainer(CreateHidden(string.Concat(code.Select(FieldOps.MarkerXml)))) { BaselineAlignment = BaselineAlignment.Baseline });
        foreach (var c in code) inlines.Remove(c);
        foreach (var r in result)
        {
            inlines.Remove(r);
            span.Inlines.Add(r);
        }
        if (end != null)
        {
            inlines.Remove(end);
            span.Inlines.Add(end);
        }
        StructureInlines(span.Inlines); // fields nested in the result
    }

    #endregion

    #region Table of contents

    /// <summary>Puts the paragraphs of each TOC field (begin in one top-level paragraph, end in a later one) into a TOC Section.</summary>
    private void StructureBlockFields(BlockCollection blocks)
    {
        if (_fieldMarks.Count == 0) return;
        try
        {
            var list = blocks.ToList();
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] is not Paragraph first || !TocBegin(first, out var codeItems)) continue;
                int depth = 0, endIndex = -1;
                for (int j = i; j < list.Count && endIndex < 0; j++)
                {
                    if (list[j] is not Paragraph p) continue;
                    foreach (var ev in FlatEvents(p))
                    {
                        if (ev == "begin") depth++;
                        else if (ev == "end" && --depth == 0) { endIndex = j; break; }
                    }
                }
                if (endIndex < 0) continue;

                // One code marker (same XML, so the saved file doesn't change).
                var siblings = FieldOps.Siblings(codeItems[0]);
                siblings.InsertBefore(codeItems[0], new InlineUIContainer(CreateHidden(string.Concat(codeItems.Select(FieldOps.MarkerXml)))) { BaselineAlignment = BaselineAlignment.Baseline });
                foreach (var c in codeItems) siblings.Remove(c);

                var section = new Section { Margin = new Thickness(0) };
                FieldOps.SetToc(section, true);
                TocBuilder.SetInstruction(section, FieldOps.InstructionOf(string.Concat(codeItems.Select(FieldOps.MarkerXml))));
                blocks.InsertBefore(list[i], section);
                for (int k = i; k <= endIndex; k++)
                {
                    blocks.Remove(list[k]);
                    section.Blocks.Add(list[k]);
                }
                PrepareTocEntries(section);
                i = endIndex;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine("DocxReader: TOC kept flat: " + ex.Message);
        }
    }

    /// <summary>fldChar events of the markers left flat in a paragraph (not inside field Spans).</summary>
    private IEnumerable<string> FlatEvents(Paragraph p)
    {
        foreach (var i in FieldOps.FlatInlines(p.Inlines))
            if (i is InlineUIContainer { Child: OpaqueElement o } && _fieldMarks.TryGetValue(o, out var evs))
                foreach (var ev in evs) yield return ev;
    }

    /// <summary>True when the paragraph opens a TOC field it doesn't close; codeItems = its contiguous begin..separate markers.</summary>
    private bool TocBegin(Paragraph p, out List<Inline> codeItems)
    {
        codeItems = null;
        var flat = FieldOps.FlatInlines(p.Inlines).ToList();
        var depth = 0;
        foreach (var i in flat)
            if (i is InlineUIContainer { Child: OpaqueElement o } && _fieldMarks.TryGetValue(o, out var evs))
                foreach (var ev in evs) depth += ev == "begin" ? 1 : ev == "end" ? -1 : 0;
        if (depth <= 0) return false;
        var begin = flat.FirstOrDefault(i => i is InlineUIContainer { Child: OpaqueElement o } && _fieldMarks.TryGetValue(o, out var e) && e.FirstOrDefault() == "begin");
        if (begin == null) return false;
        var items = new List<Inline>();
        for (var cur = begin; cur != null; cur = cur.NextInline)
        {
            if (!IsPlainHidden(cur)) return false;
            items.Add(cur);
            if (FieldOps.CodeState(string.Concat(items.Select(FieldOps.MarkerXml))) == "code") break;
            if (cur.NextInline == null) return false;
        }
        var xml = string.Concat(items.Select(FieldOps.MarkerXml));
        if (FieldOps.CodeState(xml) != "code" || FieldCode.Parse(FieldOps.InstructionOf(xml)).Name != "TOC") return false;
        codeItems = items;
        return true;
    }

    /// <summary>TOC entries: the tab before the page number becomes a leader, and link runs keep the entry's color.</summary>
    private void PrepareTocEntries(Section section)
    {
        foreach (var p in DocHelpers.AllParagraphs(section.Blocks).ToList())
        {
            var leader = TabLeader(p);
            var tab = FieldOps.FlatInlines(p.Inlines).OfType<Run>().LastOrDefault(r => r.Text == "\t");
            if (tab != null && leader != null)
            {
                var xml = "<w:r>" + Ooxml.GetOriginalProps(tab) + "<w:tab/></w:r>";
                FieldOps.Siblings(tab).InsertBefore(tab, FieldOps.CreateLeader(leader, xml, tab));
                FieldOps.Siblings(tab).Remove(tab);
            }
            foreach (var h in p.Inlines.OfType<Hyperlink>().ToList())
                TocBuilder.PlainLink(h, p);
        }
        TocBuilder.LayoutLeaders(section, Page.ContentWidth);
    }

    private static readonly Regex TabStop = new(@"<w:tab\b[^>]*?/>", RegexOptions.Compiled);

    /// <summary>The leader of the paragraph's right tab stop (direct, else from its style chain); null when it has no right tab.</summary>
    private string TabLeader(Paragraph p)
    {
        string FromXml(string xml)
        {
            if (string.IsNullOrEmpty(xml)) return null;
            foreach (Match m in TabStop.Matches(xml))
            {
                if (!Regex.IsMatch(m.Value, @"w:val=""(right|end)""")) continue;
                var leader = Regex.Match(m.Value, @"w:leader=""(\w+)""");
                return leader.Success ? leader.Groups[1].Value : "none";
            }
            return null;
        }
        var direct = FromXml(Ooxml.GetOriginalProps(p));
        if (direct != null) return direct;
        try
        {
            var styles = _main.StyleDefinitionsPart?.Styles;
            var id = p.Tag as string;
            for (int guard = 0; id != null && styles != null && guard < 10; guard++)
            {
                var s = styles.Elements<W.Style>().FirstOrDefault(x => x.StyleId?.Value == id);
                if (s == null) break;
                if (FromXml(s.StyleParagraphProperties?.OuterXml) is string fromStyle) return fromStyle;
                id = s.BasedOn?.Val?.Value;
            }
        }
        catch (Exception) { }
        return "dot"; // TOC entries without tab stops still get Word's default dot leader on screen
    }

    #endregion
}
