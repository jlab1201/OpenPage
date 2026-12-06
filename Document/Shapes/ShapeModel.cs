using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace OpenPage.Document.Shapes;

/*
 * Shapes (Insert › Shapes, Shape Format tab). A shape is a floating object like a picture:
 *  - ShapeElement derives from Image, so every picture mechanism applies unchanged: the layout model
 *    (PictureLayoutInfo: wrap, position, z-order, rotation, flips, alt text), Figures for wrapped shapes, the
 *    FloatingPictureLayer for behind / in-front shapes, dragging, Position / Wrap / Arrange / Align / Rotate commands,
 *    the Layout dialog, EmbeddedRepair (undo/redo, clipboard, print copies), the writer's anchor rewriting.
 *    Its Source stays null (WPF's XamlPackage writer only serializes bitmap pictures; the copy marks swap a shape for a
 *    placeholder and put a copy back, see EmbeddedRepair); it draws itself with ShapeRenderer.
 *  - What it is: an immutable ShapeInfo (Shape property): preset geometry name + adjust values (or a custom geometry),
 *    fill, outline, effects, text and text body properties, all in DrawingML terms so they round-trip with Word.
 *  - Tag is a ShapeData (an ImageData): the original w:r XML and ShapeInfo read from the file, so an untouched shape is
 *    written back byte for byte (DocxWriterShapes.cs).
 * Every change replaces the shape's container with a copy holding the new ShapeInfo (MainWindow.ReplacePicture), one undo
 * step, exactly like picture layout changes.
 */

public enum ShapeFillKind { None, Solid, Gradient }

public sealed record ShapeFill(ShapeFillKind Kind, Color Color, Color Color2 = default, double Angle = 90)
{
    public static readonly ShapeFill NoFill = new(ShapeFillKind.None, Colors.Transparent);
    public static ShapeFill Solid(Color c) => new(ShapeFillKind.Solid, c);
}

/// <summary>
/// Outline: width in EMU, preset dash (solid, dash, sysDot, sysDash, dashDot, lgDash, lgDashDot), arrow ends, a:ln cap
/// (flat / rnd / sq) and join (miter / round / bevel).
/// </summary>
public sealed record ShapeLine(bool None, Color Color, long Width = 12700, string Dash = "solid", string Head = "none", string Tail = "none",
                               string Cap = "flat", string Join = "miter")
{
    public static readonly ShapeLine NoLine = new(true, Colors.Transparent);
}

public sealed record ShapeEffects(bool Shadow = false, double GlowRadius = 0, Color GlowColor = default, double SoftEdge = 0)
{
    public static readonly ShapeEffects None = new();
    public bool Any => Shadow || GlowRadius > 0 || SoftEdge > 0;
}

public sealed record ShapeRun(string Text, string Font = "Calibri", double SizePt = 11, bool Bold = false, bool Italic = false,
                              bool Underline = false, Color Color = default);

public sealed class ShapeParagraph : IEquatable<ShapeParagraph>
{
    public TextAlignment Alignment { get; }
    public IReadOnlyList<ShapeRun> Runs { get; }

    public ShapeParagraph(TextAlignment alignment, IEnumerable<ShapeRun> runs)
    {
        Alignment = alignment;
        Runs = runs.ToArray();
    }

    public string Text => string.Concat(Runs.Select(r => r.Text));
    public bool Equals(ShapeParagraph o) => o != null && o.Alignment == Alignment && o.Runs.SequenceEqual(Runs);
    public override bool Equals(object obj) => Equals(obj as ShapeParagraph);
    public override int GetHashCode() => HashCode.Combine(Alignment, Runs.Count, Text);
}

/// <summary>The text inside a shape (or text box): paragraphs of formatted runs.</summary>
public sealed class ShapeText : IEquatable<ShapeText>
{
    public static readonly ShapeText Empty = new(Array.Empty<ShapeParagraph>());
    public IReadOnlyList<ShapeParagraph> Paragraphs { get; }

    public ShapeText(IEnumerable<ShapeParagraph> paragraphs) => Paragraphs = paragraphs.ToArray();

    public string PlainText => string.Join("\n", Paragraphs.Select(p => p.Text));
    public bool IsEmpty => Paragraphs.All(p => p.Text.Length == 0);
    public bool Equals(ShapeText o) => o != null && o.Paragraphs.SequenceEqual(Paragraphs);
    public override bool Equals(object obj) => Equals(obj as ShapeText);
    public override int GetHashCode() => PlainText.GetHashCode();

    public static ShapeText FromPlain(string text, ShapeRun format, TextAlignment align) =>
        new(text.Replace("\r\n", "\n").Split('\n').Select(line => new ShapeParagraph(align, line.Length == 0 ? Array.Empty<ShapeRun>() : new[] { format with { Text = line } })));

    /// <summary>A FlowDocument for editing (ShapeTextEditLayer): one Paragraph per paragraph, one Run per run.</summary>
    public FlowDocument ToFlowDocument(ShapeRun defaults, TextAlignment defaultAlign)
    {
        var doc = new FlowDocument { PagePadding = new Thickness(0), FontFamily = new FontFamily(defaults.Font), FontSize = Units.PtToPx(defaults.SizePt), Foreground = new SolidColorBrush(defaults.Color) };
        var paras = Paragraphs.Count == 0 ? new[] { new ShapeParagraph(defaultAlign, Array.Empty<ShapeRun>()) } : Paragraphs;
        foreach (var p in paras)
        {
            var para = new Paragraph { Margin = new Thickness(0), TextAlignment = p.Alignment };
            if (p.Runs.Count == 0)
            {
                // Empty paragraph: keep the default formatting for what is typed there.
                para.FontFamily = new FontFamily(defaults.Font);
                para.FontSize = Units.PtToPx(defaults.SizePt);
                para.Foreground = new SolidColorBrush(defaults.Color);
            }
            foreach (var r in p.Runs) para.Inlines.Add(ToRun(r));
            doc.Blocks.Add(para);
        }
        return doc;
    }

    public static Run ToRun(ShapeRun r)
    {
        var run = new Run(r.Text)
        {
            FontFamily = SafeFonts.Family(r.Font),
            FontSize = Units.PtToPx(r.SizePt),
            FontWeight = r.Bold ? FontWeights.Bold : FontWeights.Normal,
            FontStyle = r.Italic ? FontStyles.Italic : FontStyles.Normal,
            Foreground = new SolidColorBrush(r.Color),
        };
        if (r.Underline) run.TextDecorations = TextDecorations.Underline;
        return run;
    }

    /// <summary>Reads an edited FlowDocument back (effective formatting of every run).</summary>
    public static ShapeText FromFlowDocument(FlowDocument doc)
    {
        var paras = new List<ShapeParagraph>();
        foreach (var block in doc.Blocks)
        {
            if (block is not Paragraph p) continue;
            var runs = new List<ShapeRun>();
            void Walk(InlineCollection inlines)
            {
                foreach (var i in inlines)
                {
                    if (i is Run r && r.Text.Length > 0) runs.Add(FromRun(r, r.Text));
                    else if (i is LineBreak lb) runs.Add(FromRun(lb, "\v"));
                    else if (i is Span s) Walk(s.Inlines);
                }
            }
            Walk(p.Inlines);
            // Merge neighbours with the same formatting.
            var merged = new List<ShapeRun>();
            foreach (var r in runs)
            {
                if (merged.Count > 0 && merged[^1] with { Text = "" } == r with { Text = "" }) merged[^1] = merged[^1] with { Text = merged[^1].Text + r.Text };
                else merged.Add(r);
            }
            paras.Add(new ShapeParagraph(p.TextAlignment, merged));
        }
        while (paras.Count > 1 && paras[^1].Runs.Count == 0 && paras[^2].Runs.Count == 0) paras.RemoveAt(paras.Count - 1);
        return new ShapeText(paras);
    }

    private static ShapeRun FromRun(TextElement r, string text)
    {
        var deco = r is Inline inline ? (inline.TextDecorations ?? (inline.Parent as Inline)?.TextDecorations) : null;
        return new ShapeRun(text, SafeFonts.Clean(r.FontFamily?.Source?.Split(',')[0].Trim()) ?? "Calibri", Math.Round(Units.PxToPt(r.FontSize) * 2) / 2,
            r.FontWeight.ToOpenTypeWeight() >= 600, r.FontStyle != FontStyles.Normal,
            deco?.Any(d => d.Location == TextDecorationLocation.Underline) == true,
            r.Foreground is SolidColorBrush b ? b.Color : Colors.Black);
    }
}

/// <summary>Everything about a shape except its place in the document (PictureLayoutInfo) and size.</summary>
public sealed record ShapeInfo
{
    public string Preset { get; init; } = "rect";
    /// <summary>Adjust values "name=value;name=value" (only those that differ from the preset's defaults are written).</summary>
    public string Adjust { get; init; } = "";
    /// <summary>An a:custGeom (freeform, scribble, or one read from a document); null = Preset.</summary>
    public string CustomGeometry { get; init; }
    public bool IsTextBox { get; init; }
    public ShapeFill Fill { get; init; } = ShapeFill.Solid(ShapeDefaults.Accent);
    public ShapeLine Line { get; init; } = new(false, ShapeDefaults.Outline);
    public ShapeEffects Effects { get; init; } = ShapeEffects.None;
    public ShapeText Text { get; init; } = ShapeText.Empty;
    public string Anchor { get; init; } = "ctr";              // bodyPr anchor: t / ctr / b
    public long LIns { get; init; } = 91440;
    public long TIns { get; init; } = 45720;
    public long RIns { get; init; } = 91440;
    public long BIns { get; init; } = 45720;
    public string Vert { get; init; } = "horz";               // horz / vert / vert270
    public bool Wrap { get; init; } = true;
    /// <summary>Default run formatting for new text (from wps:style fontRef: white on the Office theme).</summary>
    public ShapeRun TextDefaults { get; init; } = new("", Color: Colors.White);

    public bool IsLine => ShapeCatalog.IsLine(Preset) && CustomGeometry == null;

    public IReadOnlyDictionary<string, double> Adj => ParseAdjust(Adjust);

    public static IReadOnlyDictionary<string, double> ParseAdjust(string s)
    {
        var d = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var part in (s ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = part.Split('=');
            if (kv.Length == 2 && double.TryParse(kv[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) d[kv[0]] = v;
        }
        return d;
    }

    public static string FormatAdjust(IEnumerable<KeyValuePair<string, double>> values) =>
        string.Join(";", values.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Key + "=" + Math.Round(kv.Value).ToString(CultureInfo.InvariantCulture)));

    /// <summary>Adjust values that differ from the preset's defaults (what the file needs).</summary>
    public IReadOnlyDictionary<string, double> NonDefaultAdjust()
    {
        var def = PresetGeometry.Get(Preset);
        var adj = Adj;
        if (def == null) return adj;
        var defaults = def.Defaults(PresetGeometry.Get).ToDictionary(x => x.Name, x => x.Value);
        return adj.Where(kv => !defaults.TryGetValue(kv.Key, out var dv) || Math.Abs(dv - kv.Value) > 0.5).ToDictionary(kv => kv.Key, kv => kv.Value);
    }

    public GeometryDef Geometry()
    {
        if (CustomGeometry != null) return ShapeGeometryCache.Custom(CustomGeometry);
        return PresetGeometry.Get(Preset) ?? PresetGeometry.Get("rect");
    }

    public EvaluatedGeometry Evaluate(double w, double h) => PresetGeometry.Evaluate(Geometry(), w, h, Adj);
}

internal static class ShapeGeometryCache
{
    private static readonly Dictionary<string, GeometryDef> Cache = new();

    public static GeometryDef Custom(string xml)
    {
        lock (Cache)
        {
            if (Cache.TryGetValue(xml, out var d)) return d;
            try { d = PresetGeometry.LoadXml(SafeXml.ParseElement(xml)); }
            catch (Exception) { d = PresetGeometry.Get("rect"); }
            if (Cache.Count > 200) Cache.Clear();
            return Cache[xml] = d;
        }
    }
}

/// <summary>The file data of a shape: original run XML and model (an ImageData, so picture code treats it the same).</summary>
public sealed record ShapeData(string OriginalXml, ShapeInfo OriginalShape, double Width, double Height)
    : ImageData(Array.Empty<byte>(), ShapeData.ContentTypeName, OriginalXml, Width, Height)
{
    public const string ContentTypeName = "application/x-openpage-shape";
}

public static class ShapeDefaults
{
    // Office theme (2013+): accent1, accent1 shade 50% (computed in linear RGB as Word does), lt1 text.
    public static readonly Color Accent = Color.FromRgb(0x44, 0x72, 0xC4);
    public static readonly Color Outline = Color.FromRgb(0x2F, 0x52, 0x8F);

    /// <summary>A new shape as Word inserts it (Office theme style: filled accent1, darker 1 pt outline, white text).</summary>
    public static ShapeInfo New(string preset, bool textBox = false)
    {
        if (textBox)
            return new ShapeInfo
            {
                Preset = "rect", IsTextBox = true, Fill = ShapeFill.Solid(Colors.White), Line = new ShapeLine(false, Colors.Black, 6350),
                Anchor = "t", TextDefaults = new ShapeRun("", Color: Colors.Black),
            };
        if (ShapeCatalog.IsLine(preset))
            return new ShapeInfo { Preset = preset, Fill = ShapeFill.NoFill, Line = new ShapeLine(false, Accent, 6350) };
        if (ShapeCatalog.IsOutlineOnly(preset))
            return new ShapeInfo { Preset = preset, Fill = ShapeFill.NoFill, Line = new ShapeLine(false, Accent, 6350) };
        return new ShapeInfo { Preset = preset };
    }
}

/// <summary>An entry of the Shapes gallery: preset, display name and line variant (arrows).</summary>
public sealed record ShapeItem(string Key, string Preset, string Name, string Head = "none", string Tail = "none", bool TextBox = false);

/// <summary>The Insert › Shapes gallery, grouped like Word's.</summary>
public static class ShapeCatalog
{
    private static readonly HashSet<string> Lines = new() { "line", "straightConnector1", "bentConnector2", "bentConnector3", "curvedConnector3" };
    private static readonly HashSet<string> OutlineOnly = new() { "arc", "leftBracket", "rightBracket", "leftBrace", "rightBrace", "bracketPair", "bracePair" };

    public static bool IsLine(string preset) => preset != null && Lines.Contains(preset);
    public static bool IsOutlineOnly(string preset) => preset != null && OutlineOnly.Contains(preset);

    public static readonly (string Group, ShapeItem[] Items)[] Groups =
    {
        ("Lines", new[]
        {
            new ShapeItem("line", "line", "Line"),
            new ShapeItem("arrow", "straightConnector1", "Line Arrow", Tail: "triangle"),
            new ShapeItem("doubleArrow", "straightConnector1", "Line Arrow: Double", Head: "triangle", Tail: "triangle"),
            new ShapeItem("elbow", "bentConnector3", "Connector: Elbow"),
            new ShapeItem("elbowArrow", "bentConnector3", "Connector: Elbow Arrow", Tail: "triangle"),
            new ShapeItem("curved", "curvedConnector3", "Connector: Curved"),
            new ShapeItem("curvedArrow", "curvedConnector3", "Connector: Curved Arrow", Tail: "triangle"),
            new ShapeItem("scribble", "scribble", "Scribble"),
        }),
        ("Rectangles", Items("rect:Rectangle", "roundRect:Rectangle: Rounded Corners", "snip1Rect:Rectangle: Single Corner Snipped",
            "snip2SameRect:Rectangle: Top Corners Snipped", "snip2DiagRect:Rectangle: Diagonal Corners Snipped",
            "snipRoundRect:Rectangle: Top Corners One Rounded and One Snipped", "round1Rect:Rectangle: Single Corner Rounded",
            "round2SameRect:Rectangle: Top Corners Rounded", "round2DiagRect:Rectangle: Diagonal Corners Rounded")),
        ("Basic Shapes", new[] { new ShapeItem("textBox", "rect", "Text Box", TextBox: true) }.Concat(Items(
            "ellipse:Oval", "triangle:Isosceles Triangle", "rtTriangle:Right Triangle", "parallelogram:Parallelogram", "trapezoid:Trapezoid",
            "diamond:Diamond", "pentagon:Regular Pentagon", "hexagon:Hexagon", "heptagon:Heptagon", "octagon:Octagon", "decagon:Decagon",
            "dodecagon:Dodecagon", "pie:Partial Circle", "chord:Chord", "teardrop:Teardrop", "frame:Frame", "halfFrame:Half Frame",
            "corner:L-Shape", "diagStripe:Diagonal Stripe", "plus:Cross", "plaque:Plaque", "can:Cylinder", "cube:Cube", "bevel:Bevel",
            "donut:Donut", "noSmoking:\"No\" Symbol", "blockArc:Block Arc", "foldedCorner:Folded Corner", "smileyFace:Smiley Face",
            "heart:Heart", "lightningBolt:Lightning Bolt", "sun:Sun", "moon:Moon", "cloud:Cloud", "arc:Arc", "bracketPair:Double Bracket",
            "bracePair:Double Brace", "leftBracket:Left Bracket", "rightBracket:Right Bracket", "leftBrace:Left Brace",
            "rightBrace:Right Brace")).ToArray()),
        ("Block Arrows", Items("rightArrow:Arrow: Right", "leftArrow:Arrow: Left", "upArrow:Arrow: Up", "downArrow:Arrow: Down",
            "leftRightArrow:Arrow: Left-Right", "upDownArrow:Arrow: Up-Down", "quadArrow:Arrow: Quad", "leftRightUpArrow:Arrow: Left-Right-Up",
            "bentArrow:Arrow: Bent", "uturnArrow:Arrow: U-Turn", "bentUpArrow:Arrow: Bent-Up", "curvedRightArrow:Arrow: Curved Right",
            "curvedLeftArrow:Arrow: Curved Left", "curvedUpArrow:Arrow: Curved Up", "curvedDownArrow:Arrow: Curved Down",
            "stripedRightArrow:Arrow: Striped Right", "notchedRightArrow:Arrow: Notched Right", "homePlate:Arrow: Pentagon",
            "chevron:Arrow: Chevron", "rightArrowCallout:Callout: Right Arrow", "downArrowCallout:Callout: Down Arrow",
            "leftArrowCallout:Callout: Left Arrow", "upArrowCallout:Callout: Up Arrow")),
        ("Equation Shapes", Items("mathPlus:Plus Sign", "mathMinus:Minus Sign", "mathMultiply:Multiplication Sign", "mathDivide:Division Sign",
            "mathEqual:Equals", "mathNotEqual:Not Equal")),
        ("Flowchart", Items("flowChartProcess:Flowchart: Process", "flowChartAlternateProcess:Flowchart: Alternate Process",
            "flowChartDecision:Flowchart: Decision", "flowChartInputOutput:Flowchart: Data", "flowChartPredefinedProcess:Flowchart: Predefined Process",
            "flowChartInternalStorage:Flowchart: Internal Storage", "flowChartDocument:Flowchart: Document", "flowChartMultidocument:Flowchart: Multidocument",
            "flowChartTerminator:Flowchart: Terminator", "flowChartPreparation:Flowchart: Preparation", "flowChartManualInput:Flowchart: Manual Input",
            "flowChartManualOperation:Flowchart: Manual Operation", "flowChartConnector:Flowchart: Connector", "flowChartOffpageConnector:Flowchart: Off-page Connector",
            "flowChartPunchedCard:Flowchart: Card", "flowChartPunchedTape:Flowchart: Punched Tape", "flowChartSummingJunction:Flowchart: Summing Junction",
            "flowChartOr:Flowchart: Or", "flowChartCollate:Flowchart: Collate", "flowChartSort:Flowchart: Sort", "flowChartExtract:Flowchart: Extract",
            "flowChartMerge:Flowchart: Merge", "flowChartOnlineStorage:Flowchart: Stored Data", "flowChartDelay:Flowchart: Delay",
            "flowChartMagneticTape:Flowchart: Sequential Access Storage", "flowChartMagneticDisk:Flowchart: Magnetic Disk",
            "flowChartMagneticDrum:Flowchart: Direct Access Storage", "flowChartDisplay:Flowchart: Display", "flowChartOfflineStorage:Flowchart: Offline Storage")),
        ("Stars and Banners", Items("irregularSeal1:Explosion: 8 Points", "irregularSeal2:Explosion: 14 Points", "star4:Star: 4 Points",
            "star5:Star: 5 Points", "star6:Star: 6 Points", "star7:Star: 7 Points", "star8:Star: 8 Points", "star10:Star: 10 Points",
            "star12:Star: 12 Points", "star16:Star: 16 Points", "star24:Star: 24 Points", "star32:Star: 32 Points", "ribbon2:Ribbon: Tilted Up",
            "ribbon:Ribbon: Tilted Down", "verticalScroll:Scroll: Vertical", "horizontalScroll:Scroll: Horizontal", "wave:Wave", "doubleWave:Double Wave")),
        ("Callouts", Items("wedgeRectCallout:Speech Bubble: Rectangle", "wedgeRoundRectCallout:Speech Bubble: Rectangle with Corners Rounded",
            "wedgeEllipseCallout:Speech Bubble: Oval", "cloudCallout:Thought Bubble: Cloud", "borderCallout1:Callout: Line",
            "borderCallout2:Callout: Bent Line", "borderCallout3:Callout: Double Bent Line", "accentCallout1:Callout: Line with Accent Bar",
            "callout1:Callout: Line with No Border", "accentBorderCallout1:Callout: Line with Border and Accent Bar")),
    };

    private static ShapeItem[] Items(params string[] specs) =>
        specs.Select(s => { var i = s.IndexOf(':'); return new ShapeItem(s[..i], s[..i], s[(i + 1)..]); }).ToArray();

    public static IEnumerable<ShapeItem> All => Groups.SelectMany(g => g.Items);

    public static ShapeItem Find(string key) => All.FirstOrDefault(i => i.Key == key);

    /// <summary>The model for a new shape from a gallery item.</summary>
    public static ShapeInfo NewShape(ShapeItem item)
    {
        if (item.TextBox) return ShapeDefaults.New("rect", textBox: true);
        if (item.Preset == "scribble") return ShapeDefaults.New("line") with { Preset = "custom" };
        var s = ShapeDefaults.New(item.Preset);
        if (item.Head != "none" || item.Tail != "none") s = s with { Line = s.Line with { Head = item.Head, Tail = item.Tail } };
        return s;
    }

    /// <summary>A display name for a preset (gallery name, else the preset name).</summary>
    public static string NameOf(string preset) => All.FirstOrDefault(i => i.Preset == preset && !i.TextBox)?.Name ?? preset;
}
