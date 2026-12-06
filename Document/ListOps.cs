using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace OpenPage.Document;

/*
 * Phase 5: multilevel lists (Home › Multilevel List, Change List Level, Restart / Continue Numbering, Set Numbering
 * Value, Define New Bullet).
 *
 * The document keeps WPF's structure: a List per level, nested Lists inside ListItems. What WPF can't express lives in
 * attached properties of the List:
 *  - ListOps.Definition: the w:abstractNum (9 levels: format, level text such as "%1.%2.", start, indents, bullet
 *    character/font, linked paragraph style). Set on the top List (nested Lists inherit it); read from numbering.xml by
 *    DocxReaderStyles.cs, written by DocxWriterStyles.cs.
 *  - ListOps.Level: the w:ilvl when it isn't the nesting depth (e.g. a "1.1" heading that isn't inside a "1" list).
 *  - ListOps.StartOverride: Restart Numbering / Set Numbering Value (saved as a w:num with w:lvlOverride/w:startOverride).
 *  - ListOps.Group: lists created here that continue each other (Continue Numbering) share one w:num.
 *
 * Markers: a level whose marker WPF can draw exactly ("%N." decimal/letter/roman, •/○/▪ bullets) keeps WPF's
 * MarkerStyle. Any other level (e.g. "1.1.", "1)", "(a)", "Article I.", custom bullets) gets MarkerStyle None and its
 * marker text is computed (ComputeMarkers: Word's counters per numbering instance and level, restarts, start overrides)
 * and drawn by Controls/ListMarkerAdorner over the editor; print/PDF copies get the text as an inline element
 * (ApplyMarkersToCopy). Nothing display-only is ever inserted into the edited document, so saving, undo, the clipboard
 * and find are unaffected.
 */

/// <summary>One level of a list definition (w:lvl).</summary>
public sealed class LevelDef
{
    public string Format = "decimal";   // w:numFmt
    public string Text = "%1.";         // w:lvlText
    public int Start = 1;               // w:start
    public string Font;                 // w:rPr/w:rFonts (bullet symbol font)
    public int LeftTw = 720, HangingTw = 360;
    public string PStyle;               // w:pStyle (heading numbering)
    public bool IsLegal;                // w:isLgl
    public string Suffix;               // w:suff (null = tab)

    public LevelDef Clone() => (LevelDef)MemberwiseClone();
}

/// <summary>A list definition (w:abstractNum) with the start overrides of the w:num instances that use it.</summary>
public sealed class ListDefinition
{
    public LevelDef[] Levels = new LevelDef[9];
    public string MultiLevelType = "hybridMultilevel";
    /// <summary>w:abstractNumId in the package; -1 = defined here (written as a new abstractNum).</summary>
    public int AbstractId = -1;
    /// <summary>numId → level → w:startOverride, from numbering.xml.</summary>
    public Dictionary<int, Dictionary<int, int>> NumStarts = new();
    public string Name;

    public ListDefinition Clone()
    {
        var c = (ListDefinition)MemberwiseClone();
        c.Levels = Levels.Select(l => l?.Clone()).ToArray();
        c.NumStarts = NumStarts.ToDictionary(kv => kv.Key, kv => new Dictionary<int, int>(kv.Value));
        return c;
    }

    public LevelDef Level(int i) => Levels[Math.Clamp(i, 0, 8)] ?? ListOps.DefaultLevel(Math.Clamp(i, 0, 8));
}

/// <summary>Marker of a list item paragraph.</summary>
public sealed record ListMarker(string Text, string Font, bool Custom, double HangingPx, double PaddingPx);

public static class ListOps
{
    #region Attached properties

    public static readonly DependencyProperty DefinitionProperty =
        DependencyProperty.RegisterAttached("Definition", typeof(ListDefinition), typeof(ListOps), new PropertyMetadata(null));
    public static ListDefinition GetDefinition(DependencyObject d) => (ListDefinition)d.GetValue(DefinitionProperty);
    public static void SetDefinition(DependencyObject d, ListDefinition v) => d.SetValue(DefinitionProperty, v);

    public static readonly DependencyProperty LevelProperty =
        DependencyProperty.RegisterAttached("Level", typeof(int), typeof(ListOps), new PropertyMetadata(-1));
    public static int GetLevel(DependencyObject d) => (int)d.GetValue(LevelProperty);
    public static void SetLevel(DependencyObject d, int v) => d.SetValue(LevelProperty, v);

    public static readonly DependencyProperty StartOverrideProperty =
        DependencyProperty.RegisterAttached("StartOverride", typeof(int), typeof(ListOps), new PropertyMetadata(0));
    public static int GetStartOverride(DependencyObject d) => (int)d.GetValue(StartOverrideProperty);
    public static void SetStartOverride(DependencyObject d, int v) => d.SetValue(StartOverrideProperty, v);

    public static readonly DependencyProperty GroupProperty =
        DependencyProperty.RegisterAttached("Group", typeof(int), typeof(ListOps), new PropertyMetadata(0));
    public static int GetGroup(DependencyObject d) => (int)d.GetValue(GroupProperty);
    public static void SetGroup(DependencyObject d, int v) => d.SetValue(GroupProperty, v);

    private static int _nextGroup = 1;
    public static int NewGroup() => _nextGroup++;

    #endregion

    #region Structure

    public static List ParentList(List l) => (l.Parent as ListItem)?.Parent as List;

    public static List TopList(List l)
    {
        while (ParentList(l) is List p) l = p;
        return l;
    }

    public static List ListOf(Paragraph p) => (p?.Parent as ListItem)?.Parent as List;

    public static List TopListOf(Paragraph p) => ListOf(p) is List l ? TopList(l) : null;

    /// <summary>Number of List ancestors.</summary>
    public static int Depth(List l)
    {
        int d = 0;
        for (var p = ParentList(l); p != null; p = ParentList(p)) d++;
        return d;
    }

    /// <summary>The list's level (w:ilvl): its explicit Level, else its parent's level + 1, else 0.</summary>
    public static int LevelOf(List l)
    {
        var explicitLevel = GetLevel(l);
        if (explicitLevel >= 0) return Math.Min(8, explicitLevel);
        return ParentList(l) is List p ? Math.Min(8, LevelOf(p) + 1) : 0;
    }

    /// <summary>Writer: the explicit level when set, else the level the writer computed from nesting.</summary>
    public static int LevelOf(List l, int fallback) => GetLevel(l) is int e && e >= 0 ? Math.Min(8, e) : fallback;

    /// <summary>The list's definition (its own or the nearest ancestor list's).</summary>
    public static ListDefinition DefinitionOf(List l)
    {
        for (var c = l; c != null; c = ParentList(c))
            if (GetDefinition(c) is ListDefinition d) return d;
        return null;
    }

    public static IEnumerable<List> SubLists(List l)
    {
        yield return l;
        foreach (var item in l.ListItems)
            foreach (var nested in item.Blocks.OfType<List>())
                foreach (var x in SubLists(nested)) yield return x;
    }

    /// <summary>Every List of a document in document order (lists in tables, sections and list items included).</summary>
    public static List<List> AllLists(FlowDocument doc)
    {
        var result = new List<List>();
        void Walk(BlockCollection blocks)
        {
            foreach (var b in blocks)
            {
                switch (b)
                {
                    case List l:
                        result.Add(l);
                        foreach (var item in l.ListItems) Walk(item.Blocks);
                        break;
                    case Section s: Walk(s.Blocks); break;
                    case Table t:
                        foreach (var cell in t.RowGroups.SelectMany(g => g.Rows).SelectMany(r => r.Cells)) Walk(cell.Blocks);
                        break;
                }
            }
        }
        Walk(doc.Blocks);
        return result;
    }

    #endregion

    #region Markers

    public static LevelDef DefaultLevel(int i) => new()
    {
        Format = (i % 3) switch { 0 => "decimal", 1 => "lowerLetter", _ => "lowerRoman" },
        Text = $"%{i + 1}.",
        LeftTw = 720 * (i + 1),
        HangingTw = 360,
    };

    /// <summary>The WPF marker that shows a level exactly, or null when it needs a computed marker.</summary>
    public static TextMarkerStyle? NativeMarker(LevelDef lvl, int level)
    {
        if (lvl == null) return null;
        var simple = lvl.Text == $"%{level + 1}.";
        switch (lvl.Format)
        {
            case "bullet":
                var g = BulletGlyph(lvl).Text;
                return g switch { "•" => TextMarkerStyle.Disc, "o" or "○" or "◦" => TextMarkerStyle.Circle, "▪" or "■" => TextMarkerStyle.Square, _ => null };
            case "none": return string.IsNullOrEmpty(lvl.Text) ? TextMarkerStyle.None : null;
            case "decimal": return simple ? TextMarkerStyle.Decimal : null;
            case "lowerLetter": return simple ? TextMarkerStyle.LowerLatin : null;
            case "upperLetter": return simple ? TextMarkerStyle.UpperLatin : null;
            case "lowerRoman": return simple ? TextMarkerStyle.LowerRoman : null;
            case "upperRoman": return simple ? TextMarkerStyle.UpperRoman : null;
            default: return null;
        }
    }

    private static readonly Dictionary<int, char> WingdingsMap = new()
    {
        [0xA7] = '▪', [0xD8] = '➢', [0xFC] = '✓', [0x76] = '❖', [0x71] = '❑', [0x6E] = '■', [0x75] = '◆', [0xA8] = '◻',
        [0x9F] = '•', [0xA1] = '○', [0x6C] = '●', [0xE0] = '➔', [0xFB] = '✗', [0xFE] = '☑',
    };

    /// <summary>A bullet's character as Unicode, and the font to draw it with (null = the paragraph's font).</summary>
    public static (string Text, string Font) BulletGlyph(LevelDef lvl)
    {
        var text = lvl.Text ?? "";
        if (text.Length == 0) return ("", null);
        int ch = text[0];
        var font = lvl.Font ?? "";
        if (ch >= 0xF000 && ch <= 0xF0FF) ch -= 0xF000;
        if (font.StartsWith("Symbol", StringComparison.OrdinalIgnoreCase))
            return (ch switch { 0xB7 => "•", 0xA8 => "♦", 0xD8 => "¬", 0xE0 => "◊", _ => "•" }, null);
        if (font.StartsWith("Wingdings", StringComparison.OrdinalIgnoreCase))
            return (WingdingsMap.TryGetValue(ch, out var w) ? w.ToString() : "•", "Segoe UI Symbol");
        if (font.StartsWith("Courier", StringComparison.OrdinalIgnoreCase) && ch == 'o') return ("o", "Courier New");
        if (text[0] >= 0xF000) return ("•", null); // a private-use symbol of another font
        return (text, text[0] > 0x2000 ? "Segoe UI Symbol" : null);
    }

    public static string FormatNumber(int n, string format)
    {
        switch (format)
        {
            case "bullet": case "none": return "";
            case "decimalZero": return n is >= 0 and < 10 ? "0" + n : n.ToString(CultureInfo.InvariantCulture);
            case "lowerLetter": return Letters(n).ToLowerInvariant();
            case "upperLetter": return Letters(n);
            case "lowerRoman": return Roman(n).ToLowerInvariant();
            case "upperRoman": return Roman(n);
            case "ordinal":
                var suffix = (n % 100) is 11 or 12 or 13 ? "th" : (n % 10) switch { 1 => "st", 2 => "nd", 3 => "rd", _ => "th" };
                return n + suffix;
            default: return n.ToString(CultureInfo.InvariantCulture);
        }
    }

    private static string Letters(int n)
    {
        if (n <= 0) return n.ToString(CultureInfo.InvariantCulture);
        var letter = (char)('A' + (n - 1) % 26);
        return new string(letter, (n - 1) / 26 + 1); // Word: a..z, aa..zz, aaa...
    }

    private static string Roman(int n)
    {
        if (n <= 0 || n >= 4000) return n.ToString(CultureInfo.InvariantCulture);
        var sb = new StringBuilder();
        foreach (var (v, s) in new[] { (1000, "M"), (900, "CM"), (500, "D"), (400, "CD"), (100, "C"), (90, "XC"), (50, "L"), (40, "XL"), (10, "X"), (9, "IX"), (5, "V"), (4, "IV"), (1, "I") })
            while (n >= v) { sb.Append(s); n -= v; }
        return sb.ToString();
    }

    /// <summary>Marker text of a level for the given counters (counters[k] = current number of level k).</summary>
    public static string MarkerText(ListDefinition def, int level, int[] counters)
    {
        var lvl = def.Level(level);
        if (lvl.Format == "bullet") return BulletGlyph(lvl).Text;
        var text = lvl.Text ?? "";
        var sb = new StringBuilder();
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '%' && i + 1 < text.Length && text[i + 1] is >= '1' and <= '9')
            {
                var k = text[i + 1] - '1';
                var fmt = lvl.IsLegal && k < level ? "decimal" : def.Level(k).Format;
                if (k == level && lvl.IsLegal) fmt = lvl.Format == "decimalZero" ? "decimalZero" : "decimal";
                sb.Append(FormatNumber(Math.Max(0, counters[k]), fmt));
                i++;
            }
            else sb.Append(text[i]);
        }
        return sb.ToString();
    }

    private sealed class Counters
    {
        public readonly int[] Value = new int[9];
        public readonly bool[] Has = new bool[9];
        public readonly HashSet<(int, int)> Applied = new();
    }

    private static object InstanceKey(List l, ListDefinition def)
    {
        var top = TopList(l);
        if (GetGroup(top) is int g && g > 0) return "g" + g;
        var numId = Ooxml.GetNumId(l);
        if (numId == 0 && l != top) return ParentList(l) is List p ? InstanceKey(p, DefinitionOf(p) ?? def) : top;
        if (numId > 0 && def.AbstractId >= 0) return "a" + def.AbstractId;
        if (numId > 0) return "n" + numId;
        return top;
    }

    /// <summary>
    /// Markers of every list item paragraph of lists that have a definition, computed like Word: one set of counters per
    /// numbering instance; a level's counter restarts after a higher level's item; start overrides apply at their first use.
    /// </summary>
    public static Dictionary<Paragraph, ListMarker> ComputeMarkers(FlowDocument doc)
    {
        var result = new Dictionary<Paragraph, ListMarker>();
        var states = new Dictionary<object, Counters>();
        void WalkBlocks(BlockCollection blocks)
        {
            foreach (var b in blocks)
            {
                switch (b)
                {
                    case List l: WalkList(l); break;
                    case Section s: WalkBlocks(s.Blocks); break;
                    case Table t:
                        foreach (var cell in t.RowGroups.SelectMany(g => g.Rows).SelectMany(r => r.Cells)) WalkBlocks(cell.Blocks);
                        break;
                }
            }
        }
        void WalkList(List l)
        {
            var def = DefinitionOf(l);
            if (def == null)
            {
                foreach (var item in l.ListItems) WalkBlocks(item.Blocks);
                return;
            }
            var level = LevelOf(l);
            var key = InstanceKey(l, def);
            if (!states.TryGetValue(key, out var st)) states[key] = st = new Counters();
            var lvl = def.Level(level);
            var custom = l.MarkerStyle == TextMarkerStyle.None && NativeMarker(lvl, level) != TextMarkerStyle.None;
            var first = true;
            foreach (var item in l.ListItems)
            {
                if (first)
                {
                    first = false;
                    var numId = Ooxml.GetNumId(l);
                    if (GetStartOverride(l) is int so && so > 0) st.Value[level] = so;
                    else if (numId > 0 && def.NumStarts.TryGetValue(numId, out var starts) && starts.TryGetValue(level, out var ov) && st.Applied.Add((numId, level)))
                        st.Value[level] = ov;
                    else if (st.Has[level]) st.Value[level]++;
                    else st.Value[level] = lvl.Start;
                }
                else st.Value[level]++;
                st.Has[level] = true;
                for (int k = level + 1; k < 9; k++) st.Has[k] = false;
                for (int k = 0; k < level; k++) if (!st.Has[k]) { st.Value[k] = def.Level(k).Start; } // "1.1" without a "1" before it

                if (item.Blocks.FirstBlock is Paragraph p)
                {
                    var glyph = lvl.Format == "bullet" ? BulletGlyph(lvl) : (MarkerText(def, level, st.Value), null);
                    result[p] = new ListMarker(glyph.Item1, glyph.Item2, custom, Units.TwipsToPx(lvl.HangingTw), l.Padding.Left);
                }
                WalkBlocks(item.Blocks);
            }
        }
        WalkBlocks(doc.Blocks);
        return result;
    }

    /// <summary>Sets every list of a list tree to its level's native marker (or None, drawn by the adorner) and indent.</summary>
    public static void Normalize(List top)
    {
        foreach (var l in SubLists(top).ToList())
        {
            var def = DefinitionOf(l);
            if (def == null) continue;
            var level = LevelOf(l);
            var marker = NativeMarker(def.Level(level), level) ?? TextMarkerStyle.None;
            if (l.MarkerStyle != marker) l.MarkerStyle = marker;
            FitPadding(l);
        }
    }

    /// <summary>Computed-marker lists take the definition's text indent (native ones keep WPF's default).</summary>
    public static void FitPadding(List l)
    {
        var def = DefinitionOf(l);
        if (def == null) return;
        if (l.MarkerStyle != TextMarkerStyle.None)
        {
            if (l.ReadLocalValue(Block.PaddingProperty) != DependencyProperty.UnsetValue) l.ClearValue(Block.PaddingProperty);
            return;
        }
        var lvl = def.Level(LevelOf(l));
        double parentLeft = 0;
        for (var p = ParentList(l); p != null; p = ParentList(p)) parentLeft += p.Padding.Left + p.Margin.Left;
        var pad = Math.Max(Math.Max(12, Units.TwipsToPx(lvl.HangingTw)), Units.TwipsToPx(lvl.LeftTw) - parentLeft);
        if (Math.Abs(l.Padding.Left - pad) > 0.1) l.Padding = new Thickness(pad, 0, 0, 0);
    }

    /// <summary>Reader: a new list's explicit level (when it isn't its nesting depth) and indent.</summary>
    public static void AfterRead(List list, int level)
    {
        if (Depth(list) != level) SetLevel(list, level);
        FitPadding(list);
    }

    #endregion

    #region Presets (Home › Multilevel List gallery)

    private static LevelDef L(string fmt, string text, int left, int hanging, string font = null, string pstyle = null, bool legal = false) =>
        new() { Format = fmt, Text = text, LeftTw = left, HangingTw = hanging, Font = font, PStyle = pstyle, IsLegal = legal };

    public static ListDefinition NumberLetterRoman(string close = ".") => new()
    {
        Name = close == "." ? "1. a. i." : "1) a) i)",
        Levels = Enumerable.Range(0, 9).Select(i => L((i % 3) switch { 0 => "decimal", 1 => "lowerLetter", _ => "lowerRoman" },
                                                    $"%{i + 1}{close}", 360 * (i + 1), 360)).ToArray(),
    };

    public static ListDefinition Outline()
    {
        int[] left = { 360, 792, 1224, 1728, 2232, 2736, 3240, 3744, 4320 };
        int[] hang = { 360, 432, 504, 648, 792, 936, 1080, 1224, 1440 };
        return new ListDefinition
        {
            Name = "1. 1.1. 1.1.1.",
            MultiLevelType = "multilevel",
            Levels = Enumerable.Range(0, 9).Select(i => L("decimal", string.Concat(Enumerable.Range(1, i + 1).Select(k => $"%{k}.")), left[i], hang[i])).ToArray(),
        };
    }

    public static ListDefinition Bullets() => new()
    {
        Name = "Bullets",
        Levels = Enumerable.Range(0, 9).Select(i => (i % 3) switch
        {
            0 => L("bullet", "", 720 * (i + 1), 360, "Symbol"),
            1 => L("bullet", "o", 720 * (i + 1), 360, "Courier New"),
            _ => L("bullet", "", 720 * (i + 1), 360, "Wingdings"),
        }).ToArray(),
    };

    public static ListDefinition HeadingNumbering() => new()
    {
        Name = "1 Heading 1, 1.1 Heading 2",
        MultiLevelType = "multilevel",
        Levels = Enumerable.Range(0, 9).Select(i => L("decimal", string.Join(".", Enumerable.Range(1, i + 1).Select(k => $"%{k}")),
                                                    432 + 144 * i, 432 + 144 * i, pstyle: $"Heading{i + 1}")).ToArray(),
    };

    public static ListDefinition ArticleSection() => new()
    {
        Name = "Article I. Section 1.01 (a)",
        MultiLevelType = "multilevel",
        Levels = new[]
        {
            L("upperRoman", "Article %1.", 0, 0), L("decimalZero", "Section %1.%2", 0, 0, legal: true),
            L("lowerLetter", "(%3)", 720, 432), L("lowerRoman", "(%4)", 864, 144), L("decimal", "%5)", 1008, 432),
            L("lowerLetter", "%6)", 1152, 432), L("lowerRoman", "%7)", 1296, 288), L("lowerLetter", "%8.", 1440, 432),
            L("lowerRoman", "%9.", 1584, 144),
        },
    };

    public static IReadOnlyList<ListDefinition> Presets() =>
        new[] { NumberLetterRoman(), NumberLetterRoman(")"), Outline(), Bullets(), HeadingNumbering(), ArticleSection() };

    /// <summary>A definition matching a plain WPF list's markers (for lists made with the Bullets / Numbering buttons).</summary>
    public static ListDefinition FromMarkers(List top)
    {
        var bullet = Formatting.IsBullet(top.MarkerStyle);
        var def = bullet ? Bullets() : NumberLetterRoman();
        foreach (var l in SubLists(top))
        {
            var level = LevelOf(l);
            var lvl = def.Levels[level];
            switch (l.MarkerStyle)
            {
                case TextMarkerStyle.Disc: def.Levels[level] = L("bullet", "", lvl.LeftTw, 360, "Symbol"); break;
                case TextMarkerStyle.Circle: def.Levels[level] = L("bullet", "o", lvl.LeftTw, 360, "Courier New"); break;
                case TextMarkerStyle.Square: case TextMarkerStyle.Box: def.Levels[level] = L("bullet", "", lvl.LeftTw, 360, "Wingdings"); break;
                case TextMarkerStyle.Decimal: def.Levels[level] = L("decimal", $"%{level + 1}.", lvl.LeftTw, 360); break;
                case TextMarkerStyle.LowerLatin: def.Levels[level] = L("lowerLetter", $"%{level + 1}.", lvl.LeftTw, 360); break;
                case TextMarkerStyle.UpperLatin: def.Levels[level] = L("upperLetter", $"%{level + 1}.", lvl.LeftTw, 360); break;
                case TextMarkerStyle.LowerRoman: def.Levels[level] = L("lowerRoman", $"%{level + 1}.", lvl.LeftTw, 360); break;
                case TextMarkerStyle.UpperRoman: def.Levels[level] = L("upperRoman", $"%{level + 1}.", lvl.LeftTw, 360); break;
            }
            if (level == 0 && l.StartIndex > 1) def.Levels[0].Start = l.StartIndex;
        }
        def.Name = null;
        return def;
    }

    #endregion

    #region Operations (each one undo step)

    private static Paragraph CaretParagraph(RichTextBox rtb) => rtb.Selection.Start.Paragraph ?? rtb.CaretPosition.Paragraph;

    private static void ClearNumbering(List top)
    {
        foreach (var l in SubLists(top).ToList())
        {
            l.ClearValue(DefinitionProperty);
            l.ClearValue(Ooxml.NumIdProperty);
            l.ClearValue(StartOverrideProperty);
            l.ClearValue(GroupProperty);
        }
    }

    /// <summary>Home › Multilevel List: applies a definition to the list at the caret (making one when needed).</summary>
    public static bool ApplyDefinition(RichTextBox rtb, ListDefinition preset)
    {
        rtb.BeginChange();
        try
        {
            var top = TopListOf(CaretParagraph(rtb));
            if (top == null)
            {
                var bullet = preset.Level(0).Format == "bullet";
                (bullet ? EditingCommands.ToggleBullets : EditingCommands.ToggleNumbering).Execute(null, rtb);
                top = TopListOf(CaretParagraph(rtb));
            }
            if (top == null) return false;
            var def = preset.Clone();
            def.AbstractId = -1;
            def.NumStarts.Clear();
            ClearNumbering(top);
            SetDefinition(top, def);
            Normalize(top);
            Formatting.NormalizeListSpacing(rtb);
            return true;
        }
        finally { rtb.EndChange(); }
    }

    /// <summary>
    /// Heading numbering ("1 Heading 1, 1.1 Heading 2"): every heading paragraph of the body (outside lists and tables)
    /// becomes an item of one numbering instance at its heading level. Returns the number of headings numbered.
    /// </summary>
    public static int ApplyHeadingNumbering(RichTextBox rtb, StyleSheet sheet, ListDefinition preset)
    {
        var def = preset.Clone();
        def.AbstractId = -1;
        var group = NewGroup();
        var count = 0;
        rtb.BeginChange();
        try
        {
            foreach (var p in DocHelpers.AllParagraphs(rtb.Document.Blocks).ToList())
            {
                if (p.Parent is not (FlowDocument or Section)) continue;
                var level = sheet != null ? StyleOps.OutlineLevelOf(sheet, sheet.ParagraphStyleOf(p)) : -1;
                if (level < 0) level = Ooxml.GetOutlineLevel(p);
                if (level is < 0 or > 8) continue;
                var list = new List { MarkerStyle = TextMarkerStyle.None, Margin = new Thickness(0) };
                var siblings = p.SiblingBlocks;
                siblings.InsertBefore(p, list);
                siblings.Remove(p);
                list.ListItems.Add(new ListItem(p));
                SetDefinition(list, def);
                SetGroup(list, group);
                if (level > 0) SetLevel(list, level);
                Normalize(list);
                count++;
            }
        }
        finally { rtb.EndChange(); }
        return count;
    }

    /// <summary>Moves an item and the items after it into a new list right after the original (same numbering).</summary>
    public static List SplitListAt(List list, ListItem item)
    {
        var copy = new List { MarkerStyle = list.MarkerStyle, StartIndex = list.StartIndex };
        foreach (var dp in new[] { Ooxml.NumIdProperty, DefinitionProperty, LevelProperty, GroupProperty, Block.PaddingProperty, Block.MarginProperty })
        {
            var v = list.ReadLocalValue(dp);
            if (v != DependencyProperty.UnsetValue) copy.SetValue(dp, v);
        }
        if (list.ReadLocalValue(DefinitionProperty) == DependencyProperty.UnsetValue && DefinitionOf(list) is ListDefinition d && ParentList(list) == null)
            SetDefinition(copy, d);
        list.SiblingBlocks.InsertAfter(list, copy);
        var kept = 0;
        for (var i = list.ListItems.FirstListItem; i != null && i != item; i = i.NextListItem) kept++;
        for (var cur = item; cur != null;)
        {
            var next = cur.NextListItem;
            list.ListItems.Remove(cur);
            copy.ListItems.Add(cur);
            cur = next;
        }
        copy.StartIndex = Math.Max(1, list.StartIndex + kept); // WPF numbers each List from its StartIndex
        // Lists made here (no w:numId) stay one numbering instance when saved.
        if (ParentList(list) == null && Ooxml.GetNumId(list) == 0)
        {
            var group = GetGroup(list) > 0 ? GetGroup(list) : NewGroup();
            SetGroup(list, group);
            SetGroup(copy, group);
        }
        list.Margin = new Thickness(list.Margin.Left, list.Margin.Top, list.Margin.Right, 0);
        return copy;
    }

    /// <summary>The list that starts at the paragraph's item (splitting its list when the item isn't the first).</summary>
    private static List ListStartingAt(Paragraph p)
    {
        if (p?.Parent is not ListItem item || item.Parent is not List list) return null;
        return list.ListItems.FirstListItem == item ? list : SplitListAt(list, item);
    }

    private static int StartOf(List l) => DefinitionOf(l)?.Level(LevelOf(l)).Start ?? 1;

    /// <summary>Restart Numbering at the paragraph's item.</summary>
    public static bool Restart(RichTextBox rtb, Paragraph p) => SetValue(rtb, p, null);

    /// <summary>Set Numbering Value: the paragraph's item gets the number (null = the level's start, i.e. restart).</summary>
    public static bool SetValue(RichTextBox rtb, Paragraph p, int? value)
    {
        if (ListOf(p) == null) return false;
        rtb.BeginChange();
        try
        {
            var target = ListStartingAt(p);
            var n = Math.Max(0, value ?? StartOf(target));
            SetStartOverride(target, Math.Max(1, n));
            if (n >= 1) target.StartIndex = n;
            target.ClearValue(GroupProperty);
            return true;
        }
        finally { rtb.EndChange(); }
    }

    /// <summary>Continue Numbering: the paragraph's list continues the previous list of the same level.</summary>
    public static bool Continue(RichTextBox rtb, Paragraph p)
    {
        var list = ListOf(p);
        if (list == null) return false;
        var level = LevelOf(list);
        var all = AllLists(rtb.Document);
        var index = all.IndexOf(list);
        var prev = all.Take(Math.Max(0, index)).LastOrDefault(l => LevelOf(l) == level && TopList(l) != TopList(list) &&
                                                                  (DefinitionOf(l) != null) == (DefinitionOf(list) != null));
        if (prev == null) return false;
        var before = ComputeMarkers(rtb.Document);
        rtb.BeginChange();
        try
        {
            list.ClearValue(StartOverrideProperty);
            var top = TopList(list);
            var prevTop = TopList(prev);
            if (Ooxml.GetNumId(prev) is int numId && numId > 0)
            {
                ClearNumbering(top);
                Ooxml.SetNumId(top, numId);
                if (DefinitionOf(prev) is ListDefinition d) SetDefinition(top, d);
            }
            else
            {
                var group = GetGroup(prevTop) > 0 ? GetGroup(prevTop) : NewGroup();
                SetGroup(prevTop, group);
                ClearNumbering(top);
                SetGroup(top, group);
                if (DefinitionOf(prev) is ListDefinition d) SetDefinition(top, d);
            }
            // Native markers: WPF numbers each List from its StartIndex.
            var last = prev.ListItems.LastListItem?.Blocks.FirstBlock is Paragraph lp && before.TryGetValue(lp, out var m) && int.TryParse(new string(m.Text.Where(char.IsDigit).ToArray()), out var v)
                ? v : prev.StartIndex + prev.ListItems.Count - 1;
            list.StartIndex = Math.Max(1, last + 1);
            Normalize(top);
            return true;
        }
        finally { rtb.EndChange(); }
    }

    /// <summary>Change List Level (Tab / Shift+Tab at the start of a list item, Home › Multilevel List › Change List Level).</summary>
    public static bool ChangeLevel(RichTextBox rtb, int delta, int toLevel = -1)
    {
        var p = CaretParagraph(rtb);
        var list = ListOf(p);
        if (list == null || p.Parent is not ListItem item) return false;
        var level = LevelOf(list);
        var target = toLevel >= 0 ? toLevel : level + delta;
        if (target == level || target > 8) return false;
        var def = DefinitionOf(list);
        var first = list.ListItems.FirstListItem == item;
        // WPF nests an item under the previous one; the first item (or a chosen level) gets a list of its own instead.
        var own = target >= 0 && (toLevel >= 0 || first && def != null && (delta > 0 || GetLevel(list) > 0));
        rtb.BeginChange();
        try
        {
            if (own)
            {
                if (def == null) SetDefinition(TopList(list), def = FromMarkers(TopList(list)));
                if (!first) list = SplitListAt(list, item);
                if (item.NextListItem != null) SplitListAt(list, item.NextListItem);
                if (GetDefinition(list) == null && ParentList(list) == null) SetDefinition(list, def);
                SetLevel(list, target);
            }
            else (delta > 0 ? EditingCommands.IncreaseIndentation : EditingCommands.DecreaseIndentation).Execute(null, rtb);
            if (TopListOf(CaretParagraph(rtb)) is List top) Normalize(top);
            Formatting.NormalizeListSpacing(rtb);
            return true;
        }
        finally { rtb.EndChange(); }
    }

    /// <summary>Define New Bullet: the caret's list level gets the character (making a bulleted list when needed).</summary>
    public static bool DefineBullet(RichTextBox rtb, string symbol, string font)
    {
        if (string.IsNullOrEmpty(symbol)) return false;
        rtb.BeginChange();
        try
        {
            if (ListOf(CaretParagraph(rtb)) == null) EditingCommands.ToggleBullets.Execute(null, rtb);
            var list = ListOf(CaretParagraph(rtb));
            if (list == null) return false;
            var top = TopList(list);
            var def = (DefinitionOf(list) ?? FromMarkers(top)).Clone();
            def.AbstractId = -1;
            def.NumStarts.Clear();
            var level = LevelOf(list);
            var old = def.Level(level);
            def.Levels[level] = new LevelDef { Format = "bullet", Text = symbol, Font = font, LeftTw = old.LeftTw, HangingTw = old.HangingTw };
            ClearNumbering(top);
            SetDefinition(top, def);
            Normalize(top);
            return true;
        }
        finally { rtb.EndChange(); }
    }

    #endregion

    #region Print copies

    /// <summary>
    /// Print/PDF/preview copy (a throwaway clone, which lost the attached properties): computed markers become an inline
    /// element hanging in front of each item, since an adorner can't be printed. Lists are matched by document order.
    /// </summary>
    public static void ApplyMarkersToCopy(FlowDocument source, FlowDocument copy)
    {
        var src = AllLists(source);
        var dst = AllLists(copy);
        if (src.Count != dst.Count) return;
        var markers = ComputeMarkers(source);
        for (int i = 0; i < src.Count; i++)
        {
            if (src[i].MarkerStyle != TextMarkerStyle.None || DefinitionOf(src[i]) == null) continue;
            dst[i].MarkerStyle = TextMarkerStyle.None;
            dst[i].Padding = src[i].Padding;
            var si = src[i].ListItems.ToList();
            var di = dst[i].ListItems.ToList();
            for (int j = 0; j < Math.Min(si.Count, di.Count); j++)
            {
                if (si[j].Blocks.FirstBlock is not Paragraph sp || di[j].Blocks.FirstBlock is not Paragraph dp) continue;
                if (!markers.TryGetValue(sp, out var m) || string.IsNullOrEmpty(m.Text)) continue;
                var width = Math.Max(4, Math.Min(m.HangingPx > 0 ? m.HangingPx : m.PaddingPx, m.PaddingPx + 200));
                var tb = new TextBlock(new System.Windows.Documents.Run(m.Text))
                {
                    FontFamily = m.Font != null ? SafeFonts.Family(m.Font) : dp.FontFamily,
                    FontSize = dp.FontSize,
                    FontWeight = dp.FontWeight,
                    Foreground = dp.Foreground,
                    MinWidth = width,
                };
                var container = new InlineUIContainer(tb) { BaselineAlignment = BaselineAlignment.TextBottom };
                if (dp.Inlines.FirstInline is Inline first) dp.Inlines.InsertBefore(first, container);
                else dp.Inlines.Add(container);
                try { dp.TextIndent = -width; } catch (ArgumentException) { }
            }
        }
    }

    #endregion
}
