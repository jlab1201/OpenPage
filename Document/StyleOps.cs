using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace OpenPage.Document;

/*
 * Phase 5: the document's own styles (Home › Styles gallery, Styles pane, Modify / New Style).
 *
 *  - StyleSheet: every w:style of the package (or OpenPage's built-in catalog for new documents), with each style's OWN
 *    formatting (StyleProps; null = inherited) and its based-on chain. It is attached to the FlowDocument
 *    (StyleOps.SheetProperty): the reader fills it (DocxReaderStyles.cs), the writer saves it (DocxWriterStyles.cs) and
 *    the editor changes it only through StyleOps.Commit, which makes sheet changes part of the editor's undo step.
 *  - Paragraph.Tag = paragraph style id (null = the default paragraph style), Run: StyleOps.CharStyle = w:rStyle.
 *    Formatting is still applied as WPF values (the editor has no style cascade); StyleOps.ApplyParagraphStyle and
 *    ModifyStyle keep them in step with the sheet.
 *  - Built-in styles missing from a package are "latent": shown in the gallery, written only when used or modified.
 *
 * Undo: StyleOps.Commit stores an immutable SheetState in an attached property of the document's first block inside the
 * same change block as the paragraph changes. Undo/redo restore that property, whose change callback restores the
 * sheet (only for the transition the sheet is in, so stale copies of the property never act).
 */

/// <summary>Formatting a style sets (null = inherited). Indents are in px, spacing in points.</summary>
public sealed class StyleProps
{
    public string Font;
    public double? SizePt;
    public bool? Bold, Italic, Underline, Strike;
    public Color? Color;
    public TextAlignment? Align;
    public double? BeforePt, AfterPt, LineFactor, LineExactPt;
    public double? IndLeft, IndRight, IndFirst;
    public int? OutlineLvl;

    public StyleProps Clone() => (StyleProps)MemberwiseClone();

    public StyleProps Merge(StyleProps o)
    {
        if (o == null) return this;
        Font = o.Font ?? Font; SizePt = o.SizePt ?? SizePt;
        Bold = o.Bold ?? Bold; Italic = o.Italic ?? Italic; Underline = o.Underline ?? Underline; Strike = o.Strike ?? Strike;
        Color = o.Color ?? Color; Align = o.Align ?? Align;
        BeforePt = o.BeforePt ?? BeforePt; AfterPt = o.AfterPt ?? AfterPt;
        if (o.LineFactor != null || o.LineExactPt != null) { LineFactor = o.LineFactor; LineExactPt = o.LineExactPt; }
        IndLeft = o.IndLeft ?? IndLeft; IndRight = o.IndRight ?? IndRight; IndFirst = o.IndFirst ?? IndFirst;
        OutlineLvl = o.OutlineLvl ?? OutlineLvl;
        return this;
    }

    public bool SameAs(StyleProps o) =>
        o != null && string.Equals(Font, o.Font, StringComparison.OrdinalIgnoreCase) && SizePt == o.SizePt && Bold == o.Bold &&
        Italic == o.Italic && Underline == o.Underline && Strike == o.Strike && Color == o.Color && Align == o.Align &&
        BeforePt == o.BeforePt && AfterPt == o.AfterPt && LineFactor == o.LineFactor && LineExactPt == o.LineExactPt &&
        IndLeft == o.IndLeft && IndRight == o.IndRight && IndFirst == o.IndFirst && OutlineLvl == o.OutlineLvl;
}

/// <summary>One w:style.</summary>
public sealed class DocStyle
{
    public string Id, Name, Type = "paragraph", BasedOn, Next, Link;
    public bool QFormat, SemiHidden, UnhideWhenUsed, Hidden, IsDefault, Custom;
    public int? UiPriority;
    public StyleProps Props = new();
    /// <summary>Props as read from the package (saving patches only what differs).</summary>
    public StyleProps OriginalProps;
    /// <summary>Numbering a paragraph style applies (w:pPr/w:numPr), read only.</summary>
    public int? NumId;
    /// <summary>The w:style element as read; null when the package doesn't define it (new or latent).</summary>
    public string OriginalXml;
    /// <summary>Built-in style the package doesn't define: offered in the gallery, written only when used or modified.</summary>
    public bool Latent;
    /// <summary>Changed in OpenPage: written to styles.xml on save.</summary>
    public bool Dirty;

    public bool IsParagraph => Type == "paragraph";
    public bool IsCharacter => Type == "character";
    public bool IsLinked => IsParagraph && !string.IsNullOrEmpty(Link);

    /// <summary>Name as Word shows it ("heading 1" → "Heading 1").</summary>
    public string DisplayName
    {
        get
        {
            var n = string.IsNullOrEmpty(Name) ? Id : Name;
            if (string.IsNullOrEmpty(n)) return "";
            if (n.StartsWith("toc ", StringComparison.Ordinal)) return "TOC " + n[4..];
            return char.ToUpper(n[0]) + n[1..];
        }
    }

    public DocStyle Clone()
    {
        var c = (DocStyle)MemberwiseClone();
        c.Props = Props.Clone();
        return c;
    }

    /// <summary>Copies the editable settings (not identity or bookkeeping) from another style.</summary>
    public void CopySettingsFrom(DocStyle o)
    {
        Name = o.Name; BasedOn = o.BasedOn; Next = o.Next; QFormat = o.QFormat;
        Props = o.Props.Clone();
    }
}

/// <summary>Immutable copy of a sheet (undo).</summary>
public sealed class SheetState
{
    internal StyleSheet Sheet;
    internal List<DocStyle> Styles;
    internal HashSet<string> Deleted;
    internal SheetState Prev;
}

/// <summary>The document's styles.</summary>
public sealed class StyleSheet
{
    public List<DocStyle> Styles { get; private set; } = new();
    /// <summary>w:docDefaults.</summary>
    public StyleProps Defaults = new();
    /// <summary>Read from a .docx package (saving patches its styles.xml).</summary>
    public bool FromPackage;
    /// <summary>Ids of package styles deleted in OpenPage (removed from styles.xml on save).</summary>
    public HashSet<string> Deleted { get; private set; } = new(StringComparer.Ordinal);

    internal SheetState Current;

    /// <summary>Raised after a change (also after undo/redo restored the sheet).</summary>
    public event Action Changed;

    public void NotifyChanged() => Changed?.Invoke();

    public DocStyle Find(string id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        return Styles.FirstOrDefault(s => s.Id == id) ?? Styles.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    public DocStyle FindByName(string name, string type = null) =>
        string.IsNullOrEmpty(name) ? null :
        Styles.FirstOrDefault(s => (type == null || s.Type == type) &&
                                   (string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase) || string.Equals(s.DisplayName, name, StringComparison.OrdinalIgnoreCase)));

    public DocStyle DefaultParagraph =>
        Styles.FirstOrDefault(s => s.IsDefault && s.IsParagraph) ?? Find("Normal") ?? Styles.FirstOrDefault(s => s.IsParagraph);

    /// <summary>The paragraph's style (its Tag, or the default paragraph style).</summary>
    public DocStyle ParagraphStyleOf(Paragraph p) => (p?.Tag is string id ? Find(id) : null) ?? DefaultParagraph;

    /// <summary>The style and its based-on ancestors, base first.</summary>
    public List<DocStyle> Chain(DocStyle s)
    {
        var chain = new List<DocStyle>();
        while (s != null && !chain.Contains(s))
        {
            chain.Insert(0, s);
            s = s.BasedOn == null ? null : Find(s.BasedOn);
        }
        return chain;
    }

    /// <summary>Effective formatting of a paragraph style (document defaults + chain); of a character style: its chain only.</summary>
    public StyleProps Resolve(DocStyle s)
    {
        var p = s == null || s.IsCharacter ? new StyleProps() : Defaults.Clone();
        foreach (var c in Chain(s)) p.Merge(c.Props);
        return p;
    }

    /// <summary>True when s is style or based (directly or not) on it.</summary>
    public bool DerivesFrom(DocStyle s, DocStyle style) => Chain(s).Contains(style);

    /// <summary>Styles for the Home tab gallery, in Word's order (w:uiPriority, then document order).</summary>
    public List<DocStyle> QuickStyles(ISet<string> inUse = null)
    {
        var linkedChars = new HashSet<string>(Styles.Where(s => s.IsLinked && s.QFormat).Select(s => s.Link), StringComparer.Ordinal);
        return Styles.Select((s, i) => (s, i))
            .Where(x => x.s.QFormat && !x.s.Hidden && (x.s.IsParagraph || x.s.IsCharacter) && !(x.s.IsCharacter && linkedChars.Contains(x.s.Id)) &&
                        (!x.s.SemiHidden || inUse?.Contains(x.s.Id) == true))
            .OrderBy(x => Priority(x.s)).ThenBy(x => x.i).Select(x => x.s).ToList();
    }

    /// <summary>Gallery order: w:uiPriority (none = 99; the default paragraph style first).</summary>
    public int Priority(DocStyle s) => s.UiPriority ?? (s.IsDefault && s.IsParagraph ? 0 : 99);

    /// <summary>Styles for the Styles pane: quick styles, styles in use and custom styles (not hidden ones).</summary>
    public List<DocStyle> PaneStyles(ISet<string> inUse)
    {
        var linkedChars = new HashSet<string>(Styles.Where(s => s.IsLinked).Select(s => s.Link), StringComparer.Ordinal);
        return Styles.Select((s, i) => (s, i))
            .Where(x => (x.s.IsParagraph || x.s.IsCharacter) && !(x.s.IsCharacter && linkedChars.Contains(x.s.Id)) &&
                        (inUse.Contains(x.s.Id) || !x.s.Hidden && !x.s.SemiHidden && (x.s.QFormat || x.s.Custom)))
            .OrderBy(x => Priority(x.s)).ThenBy(x => x.i).Select(x => x.s).ToList();
    }

    /// <summary>A style id derived from a name, unique in the sheet.</summary>
    public string UniqueId(string name)
    {
        var baseId = new string((name ?? "").Where(char.IsLetterOrDigit).ToArray());
        if (baseId.Length == 0) baseId = "Style";
        var id = baseId;
        for (int n = 1; Find(id) != null || Deleted.Contains(id); n++) id = baseId + n;
        return id;
    }

    internal SheetState Capture(SheetState prev) => new()
    {
        Sheet = this,
        Styles = Styles.Select(s => s.Clone()).ToList(),
        Deleted = new HashSet<string>(Deleted, StringComparer.Ordinal),
        Prev = prev,
    };

    internal void Restore(SheetState s)
    {
        Styles = s.Styles.Select(x => x.Clone()).ToList();
        Deleted = new HashSet<string>(s.Deleted, StringComparer.Ordinal);
        Current = s;
    }
}

/// <summary>Resolved WPF values of a style (what the reader would apply to a paragraph or run of that style).</summary>
public readonly record struct StyleLook(
    string Font, double SizePx, FontWeight Weight, FontStyle Style, Color Foreground, bool Underline, bool Strike,
    TextAlignment Align, double Top, double Bottom, double Left, double Right, double TextIndent, double LineHeight, bool ExactLine);

public static class StyleOps
{
    #region Attached properties

    /// <summary>The document's StyleSheet (on the FlowDocument).</summary>
    public static readonly DependencyProperty SheetProperty =
        DependencyProperty.RegisterAttached("Sheet", typeof(StyleSheet), typeof(StyleOps), new PropertyMetadata(null));

    public static StyleSheet GetSheet(DependencyObject d) => d == null ? null : (StyleSheet)d.GetValue(SheetProperty);
    public static void SetSheet(DependencyObject d, StyleSheet value) => d.SetValue(SheetProperty, value);

    /// <summary>Character style id of a run (w:rStyle).</summary>
    public static readonly DependencyProperty CharStyleProperty =
        DependencyProperty.RegisterAttached("CharStyle", typeof(string), typeof(StyleOps), new PropertyMetadata(null));

    public static string GetCharStyle(DependencyObject d) => (string)d.GetValue(CharStyleProperty);
    public static void SetCharStyle(DependencyObject d, string value) => d.SetValue(CharStyleProperty, value);

    /// <summary>Undo carrier (see the file comment).</summary>
    private static readonly DependencyProperty StateProperty =
        DependencyProperty.RegisterAttached("SheetStateCarrier", typeof(object), typeof(StyleOps), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnStateChanged));

    private static bool _committing;

    /// <summary>
    /// WPF's undo records only properties that affect rendering, so Paragraph.Tag (the style id) isn't restored by undo.
    /// This render-affecting copy is: its change callback puts the Tag back (see SetStyleTag).
    /// </summary>
    private static readonly DependencyProperty StyleTagProperty =
        DependencyProperty.RegisterAttached("StyleTagCarrier", typeof(TagBox), typeof(StyleOps),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnStyleTagChanged));

    private sealed record TagBox(string Id);

    private static void OnStyleTagChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is Paragraph p && e.NewValue is TagBox b && !Equals(p.Tag as string, b.Id)) p.Tag = b.Id;
    }

    /// <summary>Sets a paragraph's style id (Tag) so that undo/redo restore it.</summary>
    public static void SetStyleTag(Paragraph p, string id)
    {
        if (p.ReadLocalValue(StyleTagProperty) == DependencyProperty.UnsetValue) p.SetValue(StyleTagProperty, new TagBox(p.Tag as string));
        p.Tag = id;
        p.SetValue(StyleTagProperty, new TagBox(id));
    }

    private static void OnStateChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (_committing) return;
        if (e.NewValue is not SheetState s || e.OldValue is not SheetState o || s.Sheet != o.Sheet) return;
        var sheet = s.Sheet;
        if (sheet.Current != o || (o.Prev != s && s.Prev != o)) return;
        sheet.Restore(s);
        // Undo is in progress: let it finish before the UI reads the document.
        Application.Current?.Dispatcher.BeginInvoke(sheet.NotifyChanged);
    }

    /// <summary>The document's sheet, created from the built-in catalog when it has none (new, .rtf, .txt documents).</summary>
    public static StyleSheet SheetFor(FlowDocument doc)
    {
        if (doc == null) return null;
        var sheet = GetSheet(doc);
        if (sheet == null) SetSheet(doc, sheet = CatalogSheet());
        return sheet;
    }

    #endregion

    #region Catalog

    /// <summary>A sheet with OpenPage's built-in styles (what DocxWriter writes to new documents).</summary>
    public static StyleSheet CatalogSheet()
    {
        var sheet = new StyleSheet
        {
            Defaults = new StyleProps { Font = DocStyles.DefaultFont, SizePt = DocStyles.DefaultSizePt, AfterPt = 8, LineFactor = 259 / 240.0 },
        };
        foreach (var s in DocStyles.All) sheet.Styles.Add(FromCatalog(s));
        foreach (var c in CatalogCharacterStyles()) sheet.Styles.Add(c);
        sheet.Styles.Add(new DocStyle
        {
            Id = "ListParagraph", Name = "List Paragraph", BasedOn = "Normal", QFormat = true, UiPriority = 34,
            Props = new StyleProps { IndLeft = Units.TwipsToPx(720) },
        });
        sheet.Styles.Add(new DocStyle
        {
            Id = "Hyperlink", Name = "Hyperlink", Type = "character", UiPriority = 99, UnhideWhenUsed = true,
            Props = new StyleProps { Color = Color.FromRgb(0x05, 0x63, 0xC1), Underline = true },
        });
        return sheet;
    }

    /// <summary>Catalog paragraph style as a sheet entry (own formatting relative to Normal / the document defaults).</summary>
    public static DocStyle FromCatalog(ParaStyle s)
    {
        var normal = s == DocStyles.Normal;
        var p = new StyleProps();
        if (s.Font != DocStyles.DefaultFont) p.Font = s.Font;
        if (s.SizePt != DocStyles.DefaultSizePt) p.SizePt = s.SizePt;
        if (s.Bold) p.Bold = true;
        if (s.Italic) p.Italic = true;
        if (s.Color != Colors.Black) p.Color = s.Color;
        if (!normal) { p.BeforePt = s.SpaceBeforePt; p.AfterPt = s.SpaceAfterPt; }
        if (s.Alignment == TextAlignment.Center) p.Align = TextAlignment.Center;
        if (s.OutlineLevel >= 0) p.OutlineLvl = s.OutlineLevel;
        return new DocStyle
        {
            Id = s.Id, Name = s.Name, IsDefault = normal, BasedOn = normal ? null : "Normal", Next = normal ? null : "Normal",
            QFormat = true, UiPriority = s.UiPriority, Props = p,
        };
    }

    public static IEnumerable<DocStyle> CatalogCharacterStyles() => DocStyles.Characters.Select(c => new DocStyle
    {
        Id = c.Id, Name = c.Name, Type = "character", QFormat = c.QuickStyle, UiPriority = c.UiPriority,
        Props = new StyleProps { Bold = c.Bold, Italic = c.Italic, Color = c.Color, Underline = c.Underline ? true : null },
    });

    #endregion

    #region Looks

    private static string First(FontFamily f) => f?.Source?.Split(',')[0].Trim();

    /// <summary>The WPF values the reader applies for resolved props (see DocxReader.ConvertParagraph / ApplyRunFormatting).</summary>
    public static StyleLook LookOf(StyleProps p, bool inList)
    {
        var size = Units.PtToPx(p.SizePt ?? 10);
        var left = inList ? 0 : Math.Max(0, p.IndLeft ?? 0);
        var indent = !inList && p.IndFirst is double f && f != 0 ? Math.Max(f, -left) : 0;
        double line = double.NaN;
        var exact = false;
        if (p.LineExactPt is double ex) { line = Math.Max(1, Units.PtToPx(ex)); exact = true; }
        else if (p.LineFactor is double factor && factor > 1.12) line = factor * size * DocStyles.SingleLineRatio;
        return new StyleLook(
            p.Font ?? DocStyles.DefaultFont, size, p.Bold == true ? FontWeights.Bold : FontWeights.Normal,
            p.Italic == true ? FontStyles.Italic : FontStyles.Normal, p.Color ?? Colors.Black, p.Underline == true, p.Strike == true,
            p.Align ?? TextAlignment.Left, Units.PtToPx(p.BeforePt ?? 0), Units.PtToPx(p.AfterPt ?? 0), left, Math.Max(0, p.IndRight ?? 0),
            indent, line, exact);
    }

    /// <summary>Resolved formatting of a run: its paragraph style plus its character style.</summary>
    public static StyleProps RunProps(StyleSheet sheet, DocStyle paraStyle, DocStyle charStyle)
    {
        var p = sheet.Resolve(paraStyle);
        if (charStyle != null) p.Merge(sheet.Resolve(charStyle));
        return p;
    }

    private static bool InList(Paragraph p) => p.Parent is ListItem;

    private static void SetLook(Paragraph p, StyleLook look, bool keepLeft)
    {
        p.FontFamily = new FontFamily(look.Font);
        p.FontSize = Math.Max(1, look.SizePx);
        p.FontWeight = look.Weight;
        p.FontStyle = look.Style;
        p.Foreground = new SolidColorBrush(look.Foreground);
        var deco = new TextDecorationCollection();
        if (look.Underline) deco.Add(TextDecorations.Underline);
        if (look.Strike) deco.Add(TextDecorations.Strikethrough);
        if (deco.Count > 0) p.TextDecorations = deco; else p.ClearValue(Paragraph.TextDecorationsProperty);
        p.TextAlignment = look.Align;
        p.Margin = new Thickness(keepLeft ? p.Margin.Left : look.Left, look.Top, look.Right, look.Bottom);
        try { p.TextIndent = keepLeft ? 0 : look.TextIndent; } catch (ArgumentException) { }
        if (double.IsNaN(look.LineHeight))
        {
            p.ClearValue(Paragraph.LineHeightProperty);
            p.ClearValue(Block.LineStackingStrategyProperty);
        }
        else
        {
            p.LineHeight = look.LineHeight;
            if (look.ExactLine) p.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
            else p.ClearValue(Block.LineStackingStrategyProperty);
        }
    }

    /// <summary>Heading level (0-based) of a style: w:outlineLvl through the chain, or a "heading N" name; -1 otherwise.</summary>
    public static int OutlineLevelOf(StyleSheet sheet, DocStyle s)
    {
        if (s == null) return -1;
        if (sheet.Resolve(s).OutlineLvl is int lvl) return lvl is >= 0 and < 9 ? lvl : -1;
        foreach (var c in sheet.Chain(s).AsEnumerable().Reverse())
        {
            var m = Regex.Match(c.Name ?? "", @"^heading\s*([1-9])$", RegexOptions.IgnoreCase);
            if (m.Success) return m.Groups[1].Value[0] - '1';
        }
        return -1;
    }

    #endregion

    #region Applying styles

    /// <summary>Applies a paragraph style: Tag, resolved formatting; direct run formatting is removed, character styles stay.</summary>
    public static void ApplyParagraphStyle(Paragraph p, DocStyle s, StyleSheet sheet)
    {
        if (s == null || !s.IsParagraph) return;
        using (RevisionOps.KeepKeys(p.ContentStart, p.ContentEnd)) // tracked changes aren't formatting (RevisionOps.cs)
            new TextRange(p.ContentStart, p.ContentEnd).ClearAllProperties();
        SetStyleTag(p, s.IsDefault || s == sheet.DefaultParagraph ? null : s.Id);
        SetLook(p, LookOf(sheet.Resolve(s), InList(p)), InList(p));
        Ooxml.SetOutlineLevel(p, OutlineLevelOf(sheet, s));
        foreach (var run in RunsOf(p))
            if (GetCharStyle(run) is string cs && sheet.Find(cs) is DocStyle c && c.IsCharacter) SetRunLook(run, sheet.Resolve(c));
    }

    /// <summary>Sets the properties a character style defines on a run (others inherit from the paragraph).</summary>
    private static void SetRunLook(Run run, StyleProps cs)
    {
        if (cs.Font != null) run.FontFamily = new FontFamily(cs.Font);
        if (cs.SizePt is double pt) run.FontSize = Units.PtToPx(pt) * (IsScript(run) ? Formatting.ScriptScale : 1);
        if (cs.Bold != null) run.FontWeight = cs.Bold.Value ? FontWeights.Bold : FontWeights.Normal;
        if (cs.Italic != null) run.FontStyle = cs.Italic.Value ? FontStyles.Italic : FontStyles.Normal;
        if (cs.Color is Color c) run.Foreground = new SolidColorBrush(c);
        if (cs.Underline != null || cs.Strike != null)
        {
            var deco = new TextDecorationCollection((run.TextDecorations ?? new TextDecorationCollection())
                .Where(d => !(cs.Underline != null && d.Location == TextDecorationLocation.Underline) &&
                            !(cs.Strike != null && d.Location == TextDecorationLocation.Strikethrough)));
            if (cs.Underline == true) deco.Add(TextDecorations.Underline);
            if (cs.Strike == true) deco.Add(TextDecorations.Strikethrough);
            run.TextDecorations = deco;
        }
    }

    private static bool IsScript(Run r) => r.BaselineAlignment is Formatting.Superscript or BaselineAlignment.Subscript;

    /// <summary>Removes what a character style set on a run (the paragraph's values show through again).</summary>
    private static void ClearRunLook(Run run, StyleProps cs)
    {
        if (cs.Font != null) run.ClearValue(TextElement.FontFamilyProperty);
        if (cs.SizePt != null && !IsScript(run)) run.ClearValue(TextElement.FontSizeProperty);
        if (cs.Bold != null) run.ClearValue(TextElement.FontWeightProperty);
        if (cs.Italic != null) run.ClearValue(TextElement.FontStyleProperty);
        if (cs.Color != null) run.ClearValue(TextElement.ForegroundProperty);
        if (cs.Underline != null || cs.Strike != null)
        {
            var deco = new TextDecorationCollection((run.TextDecorations ?? new TextDecorationCollection())
                .Where(d => !(cs.Underline != null && d.Location == TextDecorationLocation.Underline) &&
                            !(cs.Strike != null && d.Location == TextDecorationLocation.Strikethrough)));
            run.TextDecorations = deco;
        }
    }

    public static IEnumerable<Run> RunsOf(Paragraph p) => RunsIn(p.Inlines);

    private static IEnumerable<Run> RunsIn(InlineCollection inlines)
    {
        foreach (var i in inlines)
        {
            if (i is Run r) yield return r;
            else if (i is Span s) foreach (var x in RunsIn(s.Inlines)) yield return x;
        }
    }

    /// <summary>The range a character style applies to: the selection, or the word at the caret.</summary>
    public static TextRange CharacterRange(RichTextBox rtb)
    {
        var sel = rtb.Selection;
        if (!sel.IsEmpty) return new TextRange(sel.Start, sel.End);
        var caret = rtb.CaretPosition;
        bool IsWord(char ch) => char.IsLetterOrDigit(ch) || ch is '\'' or '_' or '-';
        var start = caret;
        while (start.GetPointerContext(LogicalDirection.Backward) == TextPointerContext.Text)
        {
            var t = start.GetTextInRun(LogicalDirection.Backward);
            if (t.Length == 0 || !IsWord(t[^1])) break;
            start = start.GetPositionAtOffset(-1);
        }
        var end = caret;
        while (end.GetPointerContext(LogicalDirection.Forward) == TextPointerContext.Text)
        {
            var t = end.GetTextInRun(LogicalDirection.Forward);
            if (t.Length == 0 || !IsWord(t[0])) break;
            end = end.GetPositionAtOffset(1);
        }
        return new TextRange(start, end);
    }

    /// <summary>Applies (or with null removes) a character style on the selection / the word at the caret, as one undo step.</summary>
    public static bool ApplyCharacterStyle(RichTextBox rtb, DocStyle cs, StyleSheet sheet)
    {
        var range = CharacterRange(rtb);
        if (range.IsEmpty) return false;
        var props = cs == null ? new StyleProps() : sheet.Resolve(cs);
        rtb.BeginChange();
        try
        {
            // Splits runs at the range ends (setting a value on a whole run doesn't split anything else).
            var start = range.Start.GetInsertionPosition(LogicalDirection.Forward);
            var end = range.End.GetInsertionPosition(LogicalDirection.Backward);
            var split = new TextRange(start, end);
            if (props.Bold != null) split.ApplyPropertyValue(TextElement.FontWeightProperty, props.Bold.Value ? FontWeights.Bold : FontWeights.Normal);
            else if (props.Italic != null) split.ApplyPropertyValue(TextElement.FontStyleProperty, props.Italic.Value ? FontStyles.Italic : FontStyles.Normal);
            else if (props.Color is Color c0) split.ApplyPropertyValue(TextElement.ForegroundProperty, new SolidColorBrush(c0));
            else if (split.GetPropertyValue(TextElement.FontWeightProperty) is FontWeight fw) split.ApplyPropertyValue(TextElement.FontWeightProperty, fw);
            else if (split.GetPropertyValue(TextElement.FontFamilyProperty) is FontFamily ff) split.ApplyPropertyValue(TextElement.FontFamilyProperty, ff);

            foreach (var run in RunsInRange(split))
            {
                if (GetCharStyle(run) is string old && sheet.Find(old) is DocStyle oldStyle && oldStyle.IsCharacter)
                    ClearRunLook(run, sheet.Resolve(oldStyle));
                if (cs == null) { run.ClearValue(CharStyleProperty); continue; }
                SetRunLook(run, props);
                SetCharStyle(run, cs.Id);
            }
        }
        finally { rtb.EndChange(); }
        return true;
    }

    /// <summary>Runs lying completely inside a range.</summary>
    public static List<Run> RunsInRange(TextRange range)
    {
        var result = new List<Run>();
        foreach (var p in DocHelpers.ParagraphsIn(range))
            foreach (var r in RunsOf(p))
                if (r.ContentStart.CompareTo(range.Start) >= 0 && r.ContentEnd.CompareTo(range.End) <= 0 && r.Text.Length > 0)
                    result.Add(r);
        return result;
    }

    #endregion

    #region Commit (undo)

    /// <summary>Changes the sheet (and the document) as one undo step of the editor.</summary>
    public static void Commit(RichTextBox rtb, StyleSheet sheet, Action change)
    {
        var doc = rtb.Document;
        rtb.BeginChange();
        try
        {
            var before = sheet.Current ??= sheet.Capture(null);
            change();
            var after = sheet.Capture(before);
            sheet.Current = after;
            if (doc.Blocks.FirstBlock is Block anchor)
            {
                _committing = true;
                try
                {
                    if (!ReferenceEquals(anchor.ReadLocalValue(StateProperty), before)) anchor.SetValue(StateProperty, before);
                    anchor.SetValue(StateProperty, after);
                }
                finally { _committing = false; }
            }
        }
        finally { rtb.EndChange(); }
        sheet.NotifyChanged();
    }

    #endregion

    #region Modify / new / delete

    private static readonly Regex Explicit = new(@"<w:(\w+)[\s/>]", RegexOptions.Compiled);

    /// <summary>Element names in an original property XML string.</summary>
    private static HashSet<string> Names(string xml) =>
        xml == null ? new HashSet<string>() : Explicit.Matches(xml).Select(m => m.Groups[1].Value).ToHashSet();

    private static bool Has(string xml, string attr) => xml != null && Regex.IsMatch(xml, @"\sw:" + attr + "=");

    private static bool SameFont(string a, string b) => string.Equals(a?.Split(',')[0].Trim(), b?.Split(',')[0].Trim(), StringComparison.OrdinalIgnoreCase);
    private static bool Near(double a, double b) => double.IsNaN(a) ? double.IsNaN(b) : !double.IsNaN(b) && Math.Abs(a - b) < 0.05;
    private static Color ColorOf(Brush b) => (b as SolidColorBrush)?.Color ?? Colors.Black;

    /// <summary>
    /// Applies new settings to a style and updates every paragraph and run of the main document that uses it (or a style
    /// based on it): a value is changed only where it still equals the old style value, so differing direct formatting
    /// stays. Values that came from the style in the original file keep coming from it (their snapshot follows), so
    /// saving doesn't turn them into direct formatting. One undo step.
    /// </summary>
    public static void ModifyStyle(RichTextBox rtb, StyleSheet sheet, DocStyle style, DocStyle edited)
    {
        Commit(rtb, sheet, () =>
        {
            var affected = sheet.Styles.Where(s => sheet.DerivesFrom(s, style)).ToList();
            var oldResolved = sheet.Styles.ToDictionary(s => s, s => sheet.Resolve(s));
            var oldOutline = affected.ToDictionary(s => s, s => OutlineLevelOf(sheet, s));
            style.CopySettingsFrom(edited);
            style.Dirty = true;
            if (style.Latent) style.Latent = false;
            UpdateDocument(rtb.Document, sheet, affected, oldResolved, oldOutline);
        });
    }

    private static void UpdateDocument(FlowDocument doc, StyleSheet sheet, List<DocStyle> affected,
                                       Dictionary<DocStyle, StyleProps> oldResolved, Dictionary<DocStyle, int> oldOutline)
    {
        var set = affected.ToHashSet();
        foreach (var p in DocHelpers.AllParagraphs(doc.Blocks))
        {
            var ps = sheet.ParagraphStyleOf(p);
            var paraAffected = ps != null && set.Contains(ps);
            // Runs first: while the paragraph still has its old values, inherited run values still equal the old ones.
            foreach (var run in RunsOf(p).ToList())
            {
                var cs = GetCharStyle(run) is string id ? sheet.Find(id) : null;
                if (cs != null && !cs.IsCharacter) cs = null;
                if (!paraAffected && (cs == null || !set.Contains(cs))) continue;
                var oldProps = oldResolved[ps].Clone();
                if (cs != null) oldProps.Merge(oldResolved[cs]);
                UpdateRun(run, LookOf(oldProps, false), LookOf(RunProps(sheet, ps, cs), false), cs?.Id);
            }
            if (paraAffected)
            {
                var inList = InList(p);
                UpdateParagraph(p, LookOf(oldResolved[ps], inList), LookOf(sheet.Resolve(ps), inList));
                if (oldOutline.TryGetValue(ps, out var oldLevel) && Ooxml.GetOutlineLevel(p) == oldLevel)
                    Ooxml.SetOutlineLevel(p, OutlineLevelOf(sheet, ps));
            }
        }
    }

    private static void UpdateParagraph(Paragraph p, StyleLook old, StyleLook now)
    {
        var snap = Ooxml.GetSnapshot(p) as ParagraphSnapshot;
        if (snap != null && !string.Equals(snap.StyleId, p.Tag as string, StringComparison.Ordinal)) snap = null; // restyled since loading
        var xml = Ooxml.GetOriginalProps(p);
        var names = Names(xml);
        var newSnap = snap;

        if (SameFont(First(p.FontFamily), old.Font) && !SameFont(old.Font, now.Font))
        {
            p.FontFamily = new FontFamily(now.Font);
            if (snap != null && SameFont(snap.Font, old.Font)) newSnap = newSnap with { Font = now.Font };
        }
        if (Near(p.FontSize, old.SizePx) && !Near(old.SizePx, now.SizePx))
        {
            p.FontSize = now.SizePx;
            if (snap != null && Near(snap.Size, old.SizePx)) newSnap = newSnap with { Size = now.SizePx };
        }
        if (p.FontWeight == old.Weight && old.Weight != now.Weight)
        {
            p.FontWeight = now.Weight;
            if (snap != null && snap.Weight == old.Weight) newSnap = newSnap with { Weight = now.Weight };
        }
        if (p.FontStyle == old.Style && old.Style != now.Style)
        {
            p.FontStyle = now.Style;
            if (snap != null && snap.Style == old.Style) newSnap = newSnap with { Style = now.Style };
        }
        if (ColorOf(p.Foreground) == old.Foreground && old.Foreground != now.Foreground)
        {
            p.Foreground = new SolidColorBrush(now.Foreground);
            if (snap != null && snap.Foreground == old.Foreground) newSnap = newSnap with { Foreground = now.Foreground };
        }
        if (old.Underline != now.Underline || old.Strike != now.Strike)
        {
            var deco = new TextDecorationCollection();
            if (now.Underline) deco.Add(TextDecorations.Underline);
            if (now.Strike) deco.Add(TextDecorations.Strikethrough);
            if (deco.Count > 0) p.TextDecorations = deco; else p.ClearValue(Paragraph.TextDecorationsProperty);
        }
        if (p.TextAlignment == old.Align && old.Align != now.Align && !names.Contains("jc"))
        {
            p.TextAlignment = now.Align;
            if (snap != null && snap.Alignment == old.Align) newSnap = newSnap with { Alignment = now.Align };
        }

        var m = p.Margin;
        var sm = snap?.Margin ?? default;
        if (Near(m.Top, old.Top) && !Near(old.Top, now.Top) && !Has(xml, "before") && !Has(xml, "beforeLines") && !Has(xml, "beforeAutospacing"))
        { m.Top = now.Top; if (snap != null && Near(sm.Top, old.Top)) sm.Top = now.Top; }
        if (Near(m.Bottom, old.Bottom) && !Near(old.Bottom, now.Bottom) && !Has(xml, "after") && !Has(xml, "afterLines") && !Has(xml, "afterAutospacing"))
        { m.Bottom = now.Bottom; if (snap != null && Near(sm.Bottom, old.Bottom)) sm.Bottom = now.Bottom; }
        if (Near(m.Left, old.Left) && !Near(old.Left, now.Left) && !Has(xml, "left") && !Has(xml, "start"))
        { m.Left = now.Left; if (snap != null && Near(sm.Left, old.Left)) sm.Left = now.Left; }
        if (Near(m.Right, old.Right) && !Near(old.Right, now.Right) && !Has(xml, "right") && !Has(xml, "end"))
        { m.Right = now.Right; if (snap != null && Near(sm.Right, old.Right)) sm.Right = now.Right; }
        if (m != p.Margin) p.Margin = m;
        if (snap != null && sm != snap.Margin) newSnap = newSnap with { Margin = sm };

        if (Near(p.TextIndent, old.TextIndent) && !Near(old.TextIndent, now.TextIndent) && !Has(xml, "firstLine") && !Has(xml, "hanging"))
        {
            try { p.TextIndent = Math.Max(now.TextIndent, -p.Margin.Left); } catch (ArgumentException) { }
            if (snap != null && Near(snap.TextIndent, old.TextIndent)) newSnap = newSnap with { TextIndent = p.TextIndent };
        }
        if (Near(p.LineHeight, old.LineHeight) && (!Near(old.LineHeight, now.LineHeight) || old.ExactLine != now.ExactLine) && !Has(xml, "line"))
        {
            if (double.IsNaN(now.LineHeight)) { p.ClearValue(Paragraph.LineHeightProperty); p.ClearValue(Block.LineStackingStrategyProperty); }
            else
            {
                p.LineHeight = now.LineHeight;
                if (now.ExactLine) p.LineStackingStrategy = LineStackingStrategy.BlockLineHeight; else p.ClearValue(Block.LineStackingStrategyProperty);
            }
            if (snap != null && Near(snap.LineHeight, old.LineHeight)) newSnap = newSnap with { LineHeight = p.LineHeight, LineStacking = p.LineStackingStrategy };
        }
        if (snap != null && newSnap != snap) Ooxml.SetSnapshot(p, newSnap);
    }

    private static void UpdateRun(Run run, StyleLook old, StyleLook now, string charStyle)
    {
        var snap = Ooxml.GetSnapshot(run) as RunSnapshot;
        var xml = Ooxml.GetOriginalProps(run);
        if (snap != null)
        {
            var m = xml == null ? null : Regex.Match(xml, "<w:rStyle w:val=\"([^\"]*)\"");
            var original = m is { Success: true } ? m.Groups[1].Value : null;
            if (!string.Equals(original, charStyle, StringComparison.Ordinal)) snap = null; // restyled since loading
        }
        var names = Names(xml);
        var newSnap = snap;
        var scale = IsScript(run) ? Formatting.ScriptScale : 1;

        // A value is updated where it equals the old style value and the original run didn't set it directly.
        // Inherited values follow the paragraph; character-styled runs carry their own.
        bool Local(DependencyProperty dp) => charStyle != null || run.ReadLocalValue(dp) != DependencyProperty.UnsetValue;
        if (!names.Contains("rFonts") && SameFont(First(run.FontFamily), old.Font) && !SameFont(old.Font, now.Font))
        {
            if (Local(TextElement.FontFamilyProperty)) run.FontFamily = new FontFamily(now.Font);
            if (snap != null && SameFont(snap.Font, old.Font)) newSnap = newSnap with { Font = now.Font };
        }
        if (!names.Contains("sz") && Near(run.FontSize, old.SizePx * scale) && !Near(old.SizePx, now.SizePx))
        {
            if (Local(TextElement.FontSizeProperty)) run.FontSize = now.SizePx * scale;
            if (snap != null && Near(snap.Size, old.SizePx * scale)) newSnap = newSnap with { Size = now.SizePx * scale };
        }
        if (!names.Contains("b") && run.FontWeight == old.Weight && old.Weight != now.Weight)
        {
            if (Local(TextElement.FontWeightProperty)) run.FontWeight = now.Weight;
            if (snap != null && snap.Weight == old.Weight) newSnap = newSnap with { Weight = now.Weight };
        }
        if (!names.Contains("i") && run.FontStyle == old.Style && old.Style != now.Style)
        {
            if (Local(TextElement.FontStyleProperty)) run.FontStyle = now.Style;
            if (snap != null && snap.Style == old.Style) newSnap = newSnap with { Style = now.Style };
        }
        if (!names.Contains("color") && ColorOf(run.Foreground) == old.Foreground && old.Foreground != now.Foreground)
        {
            if (Local(TextElement.ForegroundProperty)) run.Foreground = new SolidColorBrush(now.Foreground);
            if (snap != null && snap.Foreground == old.Foreground) newSnap = newSnap with { Foreground = now.Foreground };
        }
        var deco = run.TextDecorations;
        var underline = deco?.Any(d => d.Location == TextDecorationLocation.Underline) == true;
        var strike = deco?.Any(d => d.Location == TextDecorationLocation.Strikethrough) == true;
        if ((!names.Contains("u") && underline == old.Underline && old.Underline != now.Underline) ||
            (!names.Contains("strike") && !names.Contains("dstrike") && strike == old.Strike && old.Strike != now.Strike))
        {
            var u = !names.Contains("u") && underline == old.Underline ? now.Underline : underline;
            var s = !names.Contains("strike") && strike == old.Strike ? now.Strike : strike;
            var nd = new TextDecorationCollection();
            if (u) nd.Add(TextDecorations.Underline);
            if (s) nd.Add(TextDecorations.Strikethrough);
            run.TextDecorations = nd;
            if (snap != null) newSnap = newSnap with { Underline = u, Strike = s };
        }
        if (snap != null && newSnap != snap) Ooxml.SetSnapshot(run, newSnap);
    }

    /// <summary>Adds a new style (and applies it to the given paragraphs or runs). One undo step.</summary>
    public static void AddStyle(RichTextBox rtb, StyleSheet sheet, DocStyle style, Action applyAfter = null)
    {
        Commit(rtb, sheet, () =>
        {
            style.Id ??= sheet.UniqueId(style.Name);
            style.Custom = true;
            style.Dirty = true;
            style.OriginalXml = null;
            sheet.Styles.Add(style);
            applyAfter?.Invoke();
        });
    }

    /// <summary>Deletes a custom style: its paragraphs get the default style, its runs lose it; styles based on it are rebased.</summary>
    public static void DeleteStyle(RichTextBox rtb, StyleSheet sheet, DocStyle style)
    {
        if (style == null || style.IsDefault) return;
        Commit(rtb, sheet, () =>
        {
            var normal = sheet.DefaultParagraph;
            foreach (var p in DocHelpers.AllParagraphs(rtb.Document.Blocks).ToList())
            {
                if (style.IsParagraph && sheet.ParagraphStyleOf(p) == style) ApplyParagraphStyle(p, normal, sheet);
                foreach (var run in RunsOf(p))
                    if (GetCharStyle(run) == style.Id)
                    {
                        ClearRunLook(run, sheet.Resolve(style));
                        run.ClearValue(CharStyleProperty);
                    }
            }
            foreach (var s in sheet.Styles.Where(s => s.BasedOn == style.Id).ToList())
            {
                s.BasedOn = style.BasedOn;
                s.Dirty = true;
            }
            foreach (var s in sheet.Styles.Where(s => s.Next == style.Id).ToList())
            {
                s.Next = null;
                s.Dirty = true;
            }
            sheet.Styles.Remove(style);
            if (style.OriginalXml != null) sheet.Deleted.Add(style.Id);
        });
    }

    /// <summary>Own formatting that makes a style look like the given paragraph (and its first run), relative to its base style.</summary>
    public static StyleProps PropsFromParagraph(StyleSheet sheet, DocStyle style, Paragraph p, TextElement run)
    {
        var baseProps = style.BasedOn != null && sheet.Find(style.BasedOn) is DocStyle b ? sheet.Resolve(b) :
                        style.IsCharacter ? new StyleProps() : sheet.Defaults.Clone();
        var el = run ?? (TextElement)p;
        var cur = new StyleProps
        {
            Font = First(el.FontFamily),
            SizePt = Math.Round(Units.PxToPt(el.FontSize / (run is Run r && IsScript(r) ? Formatting.ScriptScale : 1)) * 2) / 2,
            Bold = el.FontWeight.ToOpenTypeWeight() >= 600,
            Italic = el.FontStyle != FontStyles.Normal,
            Color = ColorOf(el.Foreground),
        };
        var deco = run is Inline inl ? inl.TextDecorations : p.TextDecorations;
        cur.Underline = deco?.Any(d => d.Location == TextDecorationLocation.Underline) == true;
        cur.Strike = deco?.Any(d => d.Location == TextDecorationLocation.Strikethrough) == true;
        if (style.IsParagraph)
        {
            cur.Align = p.TextAlignment;
            cur.BeforePt = Math.Round(Units.PxToPt(p.Margin.Top) * 2) / 2;
            cur.AfterPt = Math.Round(Units.PxToPt(p.Margin.Bottom) * 2) / 2;
            if (!InList(p))
            {
                cur.IndLeft = p.Margin.Left;
                cur.IndFirst = p.TextIndent;
            }
            cur.IndRight = p.Margin.Right;
            if (!double.IsNaN(p.LineHeight))
            {
                if (p.LineStackingStrategy == LineStackingStrategy.BlockLineHeight) cur.LineExactPt = Math.Round(Units.PxToPt(p.LineHeight) * 2) / 2;
                else cur.LineFactor = Math.Round(p.LineHeight / (p.FontSize * DocStyles.SingleLineRatio) * 100) / 100;
            }
        }
        // Keep only what differs from the base (plus what the style already set and still matches).
        var own = new StyleProps();
        var basis = LookOf(baseProps, false);
        var curLook = LookOf(baseProps.Clone().Merge(cur), false);
        if (!SameFont(curLook.Font, basis.Font) || style.Props.Font != null) own.Font = cur.Font;
        if (!Near(curLook.SizePx, basis.SizePx) || style.Props.SizePt != null) own.SizePt = cur.SizePt;
        if (curLook.Weight != basis.Weight || style.Props.Bold != null) own.Bold = cur.Bold;
        if (curLook.Style != basis.Style || style.Props.Italic != null) own.Italic = cur.Italic;
        if (curLook.Foreground != basis.Foreground || style.Props.Color != null) own.Color = cur.Color;
        if (curLook.Underline != basis.Underline || style.Props.Underline != null) own.Underline = cur.Underline;
        if (curLook.Strike != basis.Strike || style.Props.Strike != null) own.Strike = cur.Strike;
        if (style.IsParagraph)
        {
            if (curLook.Align != basis.Align || style.Props.Align != null) own.Align = cur.Align;
            if (!Near(curLook.Top, basis.Top) || style.Props.BeforePt != null) own.BeforePt = cur.BeforePt;
            if (!Near(curLook.Bottom, basis.Bottom) || style.Props.AfterPt != null) own.AfterPt = cur.AfterPt;
            if (cur.IndLeft != null && (!Near(curLook.Left, basis.Left) || style.Props.IndLeft != null)) own.IndLeft = cur.IndLeft;
            if (!Near(curLook.Right, basis.Right) || style.Props.IndRight != null) own.IndRight = cur.IndRight;
            if (cur.IndFirst != null && (!Near(curLook.TextIndent, basis.TextIndent) || style.Props.IndFirst != null)) own.IndFirst = cur.IndFirst;
            if (!Near(curLook.LineHeight, basis.LineHeight) || style.Props.LineFactor != null || style.Props.LineExactPt != null)
            {
                own.LineFactor = cur.LineFactor ?? (cur.LineExactPt == null ? 1.0 : null);
                own.LineExactPt = cur.LineExactPt;
            }
            own.OutlineLvl = style.Props.OutlineLvl;
        }
        return own;
    }

    #endregion

    #region Queries

    /// <summary>Ids of the styles the main document uses (paragraph styles and character styles).</summary>
    public static HashSet<string> StylesInUse(FlowDocument doc, StyleSheet sheet)
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in DocHelpers.AllParagraphs(doc.Blocks))
        {
            if (sheet.ParagraphStyleOf(p) is DocStyle ps) used.Add(ps.Id);
            foreach (var r in RunsOf(p))
                if (GetCharStyle(r) is string cs) used.Add(cs);
        }
        return used;
    }

    /// <summary>Paragraphs (paragraph styles) or runs (character styles) of the main document using a style.</summary>
    public static List<TextElement> Instances(FlowDocument doc, StyleSheet sheet, DocStyle style)
    {
        var list = new List<TextElement>();
        foreach (var p in DocHelpers.AllParagraphs(doc.Blocks))
        {
            if (style.IsParagraph && sheet.ParagraphStyleOf(p) == style) { list.Add(p); continue; }
            if (style.IsCharacter || style.IsLinked)
                list.AddRange(RunsOf(p).Where(r => GetCharStyle(r) == style.Id || style.IsLinked && GetCharStyle(r) == style.Link));
        }
        return list;
    }

    /// <summary>A one-line description of a style, like Word's (Modify Style dialog, tooltips).</summary>
    public static string Describe(StyleSheet sheet, DocStyle s)
    {
        var p = s.Props;
        var parts = new List<string>();
        if (p.Font != null) parts.Add("Font: " + p.Font);
        if (p.SizePt is double sz) parts.Add($"{sz:0.#} pt");
        if (p.Bold != null) parts.Add(p.Bold.Value ? "Bold" : "Not Bold");
        if (p.Italic != null) parts.Add(p.Italic.Value ? "Italic" : "Not Italic");
        if (p.Underline == true) parts.Add("Underline");
        if (p.Color is Color c) parts.Add($"Font color: #{c.R:X2}{c.G:X2}{c.B:X2}");
        if (p.Align is TextAlignment a) parts.Add(a switch { TextAlignment.Center => "Centered", TextAlignment.Right => "Right", TextAlignment.Justify => "Justified", _ => "Left" });
        if (p.IndLeft is double il) parts.Add($"Indent: Left: {il / 96:0.##}\"");
        if (p.IndFirst is double fi && Math.Abs(fi) > 0.5) parts.Add(fi > 0 ? $"First line: {fi / 96:0.##}\"" : $"Hanging: {-fi / 96:0.##}\"");
        if (p.LineExactPt is double le) parts.Add($"Line spacing: Exactly {le:0.#} pt");
        else if (p.LineFactor is double lf) parts.Add(Math.Abs(lf - 1) < 0.01 ? "Line spacing: single" : $"Line spacing: Multiple {lf:0.##} li");
        if (p.BeforePt is double b) parts.Add($"Space Before: {b:0.#} pt");
        if (p.AfterPt is double af) parts.Add($"After: {af:0.#} pt");
        if (p.OutlineLvl is int ol) parts.Add($"Level {ol + 1}");
        if (s.IsLinked) parts.Add("Style: Linked");
        if (s.QFormat) parts.Add("Show in the Styles gallery");
        if (s.UiPriority is int pr) parts.Add($"Priority: {pr}");
        if (s.BasedOn != null) parts.Add("Based on: " + (sheet.Find(s.BasedOn)?.DisplayName ?? s.BasedOn));
        if (s.Next != null) parts.Add("Following style: " + (sheet.Find(s.Next)?.DisplayName ?? s.Next));
        return string.Join(", ", parts);
    }

    #endregion
}
