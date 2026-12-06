using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

namespace OpenPage.Document;

/// <summary>Unit conversions between WPF device-independent pixels (1/96 in) and Word units.</summary>
public static class Units
{
    public const double PxPerPt = 96.0 / 72.0;
    public static double PtToPx(double pt) => pt * PxPerPt;
    public static double PxToPt(double px) => px / PxPerPt;
    public static double TwipsToPx(double twips) => twips / 15.0;
    public static int PxToTwips(double px) => (int)Math.Round(px * 15.0);
    public static double EmuToPx(long emu) => emu / 9525.0;
    public static long PxToEmu(double px) => (long)Math.Round(px * 9525.0);
}

/// <summary>Page size and margins, in pixels.</summary>
public class PageSetup
{
    public double Width { get; set; } = 816;     // 8.5in
    public double Height { get; set; } = 1056;   // 11in
    public Thickness Margins { get; set; } = new(96);

    public double ContentWidth => Math.Max(96, Width - Margins.Left - Margins.Right);
    public bool IsLandscape => Width > Height;

    public PageSetup Clone() => new() { Width = Width, Height = Height, Margins = Margins };
}

/// <summary>A paragraph style known to the editor; written to every saved .docx.</summary>
public class ParaStyle
{
    public string Id { get; init; }
    public string Name { get; init; }
    public string Font { get; init; } = DocStyles.DefaultFont;
    public double SizePt { get; init; } = DocStyles.DefaultSizePt;
    public bool Bold { get; init; }
    public bool Italic { get; init; }
    public Color Color { get; init; } = Colors.Black;
    public double SpaceBeforePt { get; init; }
    public double SpaceAfterPt { get; init; } = 8;
    public TextAlignment Alignment { get; init; } = TextAlignment.Left;
    public int OutlineLevel { get; init; } = -1;
    /// <summary>w:uiPriority: order in the Styles gallery (Word's order).</summary>
    public int UiPriority { get; init; } = 10;
}

/// <summary>A character style known to the editor (Home › Styles gallery of new documents; see Document/StyleOps.cs).</summary>
public class CharStyleDef
{
    public string Id { get; init; }
    public string Name { get; init; }
    public bool? Bold { get; init; }
    public bool? Italic { get; init; }
    public bool Underline { get; init; }
    public Color? Color { get; init; }
    public int UiPriority { get; init; } = 99;
    public bool QuickStyle { get; init; } = true;
}

public static class DocStyles
{
    public const string DefaultFont = "Calibri";
    public const double DefaultSizePt = 11;
    /// <summary>Line height of "single" spacing relative to font size (approximates Word).</summary>
    public const double SingleLineRatio = 1.15;

    public static readonly ParaStyle Normal = new() { Id = "Normal", Name = "Normal", UiPriority = 0 };

    public static readonly ParaStyle[] All =
    {
        Normal,
        new() { Id = "NoSpacing", Name = "No Spacing", SpaceAfterPt = 0, UiPriority = 1 },
        new() { Id = "Title", Name = "Title", Font = "Calibri Light", SizePt = 28, SpaceAfterPt = 0, UiPriority = 10 },
        new() { Id = "Subtitle", Name = "Subtitle", SizePt = 11, Color = Color.FromRgb(0x5A, 0x5A, 0x5A), UiPriority = 11 },
        new() { Id = "Heading1", Name = "heading 1", Font = "Calibri Light", SizePt = 16, Color = Color.FromRgb(0x2F, 0x54, 0x96), SpaceBeforePt = 12, SpaceAfterPt = 0, OutlineLevel = 0, UiPriority = 9 },
        new() { Id = "Heading2", Name = "heading 2", Font = "Calibri Light", SizePt = 13, Color = Color.FromRgb(0x2F, 0x54, 0x96), SpaceBeforePt = 2, SpaceAfterPt = 0, OutlineLevel = 1, UiPriority = 9 },
        new() { Id = "Heading3", Name = "heading 3", Font = "Calibri Light", SizePt = 12, Color = Color.FromRgb(0x1F, 0x37, 0x63), SpaceBeforePt = 2, SpaceAfterPt = 0, OutlineLevel = 2, UiPriority = 9 },
        new() { Id = "Quote", Name = "Quote", Italic = true, Color = Color.FromRgb(0x40, 0x40, 0x40), SpaceBeforePt = 10, Alignment = TextAlignment.Center, UiPriority = 29 },
        new() { Id = "IntenseQuote", Name = "Intense Quote", Italic = true, Color = Color.FromRgb(0x44, 0x72, 0xC4), SpaceBeforePt = 18, SpaceAfterPt = 18, Alignment = TextAlignment.Center, UiPriority = 30 },
    };

    /// <summary>Character styles of Word's default gallery (written to new documents; added to others when used).</summary>
    public static readonly CharStyleDef[] Characters =
    {
        new() { Id = "SubtleEmphasis", Name = "Subtle Emphasis", Italic = true, Color = Color.FromRgb(0x40, 0x40, 0x40), UiPriority = 19 },
        new() { Id = "Emphasis", Name = "Emphasis", Italic = true, UiPriority = 20 },
        new() { Id = "IntenseEmphasis", Name = "Intense Emphasis", Italic = true, Color = Color.FromRgb(0x44, 0x72, 0xC4), UiPriority = 21 },
        new() { Id = "Strong", Name = "Strong", Bold = true, UiPriority = 22 },
        new() { Id = "SubtleReference", Name = "Subtle Reference", Color = Color.FromRgb(0x5A, 0x5A, 0x5A), UiPriority = 31 },
        new() { Id = "IntenseReference", Name = "Intense Reference", Bold = true, Color = Color.FromRgb(0x44, 0x72, 0xC4), UiPriority = 32 },
        new() { Id = "BookTitle", Name = "Book Title", Bold = true, Italic = true, UiPriority = 33 },
    };

    public static CharStyleDef FindChar(string id) =>
        id == null ? null : Characters.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));

    public static ParaStyle Find(string id) =>
        id == null ? null : All.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>Maps a Word style id or name (e.g. "heading 1", "Heading1") to a known style.</summary>
    public static ParaStyle Match(string styleId, string styleName)
    {
        var byId = Find(styleId);
        if (byId != null) return byId;
        if (styleName == null) return null;
        return All.FirstOrDefault(s => string.Equals(s.Name, styleName, StringComparison.OrdinalIgnoreCase))
               ?? Find(styleName.Replace(" ", ""));
    }

    public static ParaStyle Of(Paragraph p) => Find(p.Tag as string) ?? Normal;

    /// <summary>Applies a style to a paragraph, replacing its direct formatting (the document's own styles: StyleOps.ApplyParagraphStyle).</summary>
    public static void Apply(Paragraph p, ParaStyle s)
    {
        using (RevisionOps.KeepKeys(p.ContentStart, p.ContentEnd)) // tracked changes aren't formatting (RevisionOps.cs)
            new TextRange(p.ContentStart, p.ContentEnd).ClearAllProperties();
        StyleOps.SetStyleTag(p, s == Normal ? null : s.Id); // undoable (StyleOps.cs)
        p.FontFamily = new FontFamily(s.Font);
        p.FontSize = Units.PtToPx(s.SizePt);
        p.FontWeight = s.Bold ? FontWeights.Bold : FontWeights.Normal;
        p.FontStyle = s.Italic ? FontStyles.Italic : FontStyles.Normal;
        p.Foreground = new SolidColorBrush(s.Color);
        p.TextAlignment = s.Alignment;
        p.Margin = new Thickness(p.Margin.Left, Units.PtToPx(s.SpaceBeforePt), p.Margin.Right, Units.PtToPx(s.SpaceAfterPt));
    }
}
