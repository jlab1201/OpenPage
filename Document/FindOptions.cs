using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace OpenPage.Document;

/*
 * Find & Replace options (Phase 5, like Word's Find and Replace dialog "More >>" options).
 *
 * The search runs over a plain-text index of the document (DocSearch). The index uses Word's own control characters:
 *   '\r' paragraph mark (^p, ^13)     '\v' manual line break (^l, ^11)     '\f' page break (^m, ^12)
 *   '\t' tab (^t)                     '\u0001' picture / object (^g)     '\u0002' footnote mark (^f)  '\u0003' endnote mark (^e)
 * Hidden markers (bookmarks, field codes, comment ranges) are not in the index, so text on both sides of a marker
 * matches as one word. Tracked deletions are left out of the index used by Find / Replace / counts (Word: deleted text
 * is not "in" the document), so Replace All never re-replaces deleted text.
 */

public enum FindScope { MainDocument, Selection }

public enum FindDirection { All, Down, Up }

/// <summary>What to search for (text + options + optional formatting).</summary>
public sealed class FindOptions
{
    public string Text { get; set; } = "";
    public bool MatchCase { get; set; }
    public bool WholeWord { get; set; }
    public bool UseWildcards { get; set; }
    public bool MatchPrefix { get; set; }
    public bool MatchSuffix { get; set; }
    public bool IgnorePunctuation { get; set; }
    public bool IgnoreWhiteSpace { get; set; }
    public FindDirection Direction { get; set; } = FindDirection.All;

    /// <summary>Formatting the found text must have (null or empty = any).</summary>
    public FormatSpec Format { get; set; }

    public bool HasFormat => Format is { IsEmpty: false };

    /// <summary>True when there is something to look for (text and/or formatting).</summary>
    public bool IsValid => !string.IsNullOrEmpty(Text) || HasFormat;

    public FindOptions Clone()
    {
        var c = (FindOptions)MemberwiseClone();
        c.Format = Format?.Clone();
        return c;
    }

    public static FindOptions Simple(string text, bool matchCase = false) => new() { Text = text ?? "", MatchCase = matchCase };
}

/// <summary>
/// Character/paragraph formatting used by Find (must match) and Replace (applied). Null members = "not specified"
/// (Word: the property is left out of the Format: line).
/// </summary>
public sealed class FormatSpec
{
    public string FontFamily { get; set; }
    public double? SizePt { get; set; }
    public bool? Bold { get; set; }
    public bool? Italic { get; set; }
    public bool? Underline { get; set; }
    public bool? Strikethrough { get; set; }
    public bool? Superscript { get; set; }
    public bool? Subscript { get; set; }
    public Color? Color { get; set; }
    /// <summary>Find: text has (true) / has no (false) highlight. Replace: apply <see cref="HighlightColor"/> / remove it.</summary>
    public bool? Highlight { get; set; }
    public Color HighlightColor { get; set; } = Colors.Yellow;
    /// <summary>Paragraph style id (Paragraph.Tag; null in the editor means Normal).</summary>
    public string StyleId { get; set; }
    public string StyleName { get; set; }
    public TextAlignment? Alignment { get; set; }

    public bool IsEmpty => FontFamily == null && SizePt == null && Bold == null && Italic == null && Underline == null && Strikethrough == null
                           && Superscript == null && Subscript == null && Color == null && Highlight == null && StyleId == null && Alignment == null;

    public bool HasCharacterFormat => FontFamily != null || SizePt != null || Bold != null || Italic != null || Underline != null
                                      || Strikethrough != null || Superscript != null || Subscript != null || Color != null || Highlight != null;

    public bool HasParagraphFormat => StyleId != null || Alignment != null;

    public FormatSpec Clone() => (FormatSpec)MemberwiseClone();

    /// <summary>Word's "Format:" line under the Find what / Replace with box.</summary>
    public string Describe()
    {
        var font = new List<string>();
        if (FontFamily != null) font.Add(FontFamily);
        if (SizePt is double s) font.Add($"{s:0.#} pt");
        if (Bold is bool b) font.Add(b ? "Bold" : "Not Bold");
        if (Italic is bool i) font.Add(i ? "Italic" : "Not Italic");
        if (Underline is bool u) font.Add(u ? "Underline" : "No underline");
        if (Strikethrough is bool st) font.Add(st ? "Strikethrough" : "Not Strikethrough");
        if (Superscript == true) font.Add("Superscript");
        if (Subscript == true) font.Add("Subscript");
        if (Superscript == false && Subscript == false) font.Add("Not Superscript/ Subscript");
        if (Color is Color c) font.Add($"Font color: {ColorName(c)}");
        var parts = new List<string>();
        if (font.Count > 0) parts.Add("Font: " + string.Join(", ", font));
        if (Alignment is TextAlignment a) parts.Add(a switch { TextAlignment.Center => "Centered", TextAlignment.Right => "Right", TextAlignment.Justify => "Justified", _ => "Left" });
        if (Highlight is bool h) parts.Add(h ? "Highlight" : "Not Highlight");
        if (StyleId != null || StyleName != null) parts.Add("Style: " + (StyleName ?? StyleId));
        return string.Join(", ", parts);
    }

    private static string ColorName(Color c)
    {
        foreach (var p in typeof(Colors).GetProperties())
            if (p.GetValue(null) is Color k && k == c) return p.Name;
        return $"#{c.R:X2}{c.G:X2}{c.B:X2}";
    }

    #region Matching

    private static bool IsBold(Run r) => r.FontWeight.ToOpenTypeWeight() >= 600;
    private static bool IsItalic(Run r) => r.FontStyle != FontStyles.Normal;

    /// <summary>Decorations of a run, including those of its enclosing spans/hyperlinks (they render on the run too).</summary>
    public static bool HasDecoration(TextElement el, TextDecorationLocation location)
    {
        for (DependencyObject o = el; o is Inline inline; o = inline.Parent)
            if (inline.TextDecorations?.Any(d => d.Location == location) == true) return true;
        return false;
    }

    /// <summary>Highlight (background) of a run or its enclosing spans.</summary>
    public static Color? HighlightOf(TextElement el)
    {
        for (DependencyObject o = el; o is Inline inline; o = inline.Parent)
            if (inline.Background is SolidColorBrush b && b.Color.A > 0) return b.Color;
        return null;
    }

    public static string StyleIdOf(Paragraph p) => p?.Tag as string ?? DocStyles.Normal.Id;

    public bool MatchesParagraph(Paragraph p)
    {
        if (p == null) return !HasParagraphFormat;
        if (StyleId != null && !string.Equals(StyleIdOf(p), StyleId, StringComparison.OrdinalIgnoreCase)) return false;
        if (Alignment is TextAlignment a && p.TextAlignment != a) return false;
        return true;
    }

    public bool MatchesRun(Run r)
    {
        if (FontFamily != null && !r.FontFamily.Source.Split(',')[0].Trim().Equals(FontFamily, StringComparison.OrdinalIgnoreCase)) return false;
        if (SizePt is double pt && Math.Abs(Units.PxToPt(r.FontSize) - pt) > 0.26) return false;
        if (Bold is bool b && IsBold(r) != b) return false;
        if (Italic is bool i && IsItalic(r) != i) return false;
        if (Underline is bool u && HasDecoration(r, TextDecorationLocation.Underline) != u) return false;
        if (Strikethrough is bool s && HasDecoration(r, TextDecorationLocation.Strikethrough) != s) return false;
        var baseline = r.BaselineAlignment;
        if (Superscript is bool sup && (baseline is BaselineAlignment.Superscript || baseline == Formatting.Superscript) != sup) return false;
        if (Subscript is bool sub && (baseline == BaselineAlignment.Subscript) != sub) return false;
        if (Color is Color c && !(r.Foreground is SolidColorBrush fg && fg.Color == c)) return false;
        if (Highlight is bool h && (HighlightOf(r) != null) != h) return false;
        return true;
    }

    #endregion

    #region Applying

    /// <summary>Applies the specified formatting to a range (Replace with formatting). Tracked-change keys are kept.</summary>
    public void Apply(TextRange range)
    {
        if (range == null) return;
        if (HasCharacterFormat && !range.IsEmpty)
        {
            if (FontFamily != null) range.ApplyPropertyValue(TextElement.FontFamilyProperty, new FontFamily(FontFamily));
            if (SizePt is double pt) range.ApplyPropertyValue(TextElement.FontSizeProperty, Units.PtToPx(pt));
            if (Bold is bool b) range.ApplyPropertyValue(TextElement.FontWeightProperty, b ? FontWeights.Bold : FontWeights.Normal);
            if (Italic is bool i) range.ApplyPropertyValue(TextElement.FontStyleProperty, i ? FontStyles.Italic : FontStyles.Normal);
            if (Underline != null || Strikethrough != null)
            {
                var first = range.Start.Parent as TextElement;
                var under = Underline ?? (first != null && HasDecoration(first, TextDecorationLocation.Underline));
                var strike = Strikethrough ?? (first != null && HasDecoration(first, TextDecorationLocation.Strikethrough));
                var decorations = new TextDecorationCollection();
                if (under) foreach (var d in TextDecorations.Underline) decorations.Add(d);
                if (strike) foreach (var d in TextDecorations.Strikethrough) decorations.Add(d);
                range.ApplyPropertyValue(Inline.TextDecorationsProperty, decorations);
            }
            if (Superscript == true) range.ApplyPropertyValue(Inline.BaselineAlignmentProperty, Formatting.Superscript);
            else if (Subscript == true) range.ApplyPropertyValue(Inline.BaselineAlignmentProperty, BaselineAlignment.Subscript);
            else if (Superscript == false || Subscript == false) range.ApplyPropertyValue(Inline.BaselineAlignmentProperty, BaselineAlignment.Baseline);
            if (Color is Color c) range.ApplyPropertyValue(TextElement.ForegroundProperty, new SolidColorBrush(c));
            if (Highlight is bool h) range.ApplyPropertyValue(TextElement.BackgroundProperty, h ? new SolidColorBrush(HighlightColor) : Brushes.Transparent);
        }
        if (HasParagraphFormat)
        {
            foreach (var p in DocHelpers.ParagraphsIn(range))
            {
                if (StyleId != null && DocStyles.Find(StyleId) is ParaStyle style) DocStyles.Apply(p, style);
                if (Alignment is TextAlignment a) p.TextAlignment = a;
            }
        }
    }

    #endregion
}

/// <summary>Find options remembered between sessions (AppSettings.Find).</summary>
public sealed class FindSettings
{
    public bool MatchCase { get; set; }
    public bool WholeWord { get; set; }
    public bool UseWildcards { get; set; }
    public bool MatchPrefix { get; set; }
    public bool MatchSuffix { get; set; }
    public bool IgnorePunctuation { get; set; }
    public bool IgnoreWhiteSpace { get; set; }
    public bool MoreOptions { get; set; }
    /// <summary>Navigation pane: highlight all results / search while typing (Find Options dialog).</summary>
    public bool HighlightAll { get; set; } = true;
    public bool Incremental { get; set; } = true;
    public FindDirection Direction { get; set; } = FindDirection.All;
    public List<string> RecentFind { get; set; } = new();
    public List<string> RecentReplace { get; set; } = new();

    public void Remember(List<string> list, string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        list.Remove(text);
        list.Insert(0, text);
        if (list.Count > 10) list.RemoveRange(10, list.Count - 10);
    }

    public void CopyTo(FindOptions o)
    {
        o.MatchCase = MatchCase; o.WholeWord = WholeWord; o.UseWildcards = UseWildcards; o.MatchPrefix = MatchPrefix;
        o.MatchSuffix = MatchSuffix; o.IgnorePunctuation = IgnorePunctuation; o.IgnoreWhiteSpace = IgnoreWhiteSpace; o.Direction = Direction;
    }

    public void CopyFrom(FindOptions o)
    {
        MatchCase = o.MatchCase; WholeWord = o.WholeWord; UseWildcards = o.UseWildcards; MatchPrefix = o.MatchPrefix;
        MatchSuffix = o.MatchSuffix; IgnorePunctuation = o.IgnorePunctuation; IgnoreWhiteSpace = o.IgnoreWhiteSpace; Direction = o.Direction;
    }
}

/// <summary>How Replace marks its edits while Track Changes is on (null context = untracked).</summary>
public sealed class ReplaceTracking
{
    public string Author { get; init; }
    public Func<int> InsertKey { get; init; }
    public Func<int> DeleteKey { get; init; }
}
