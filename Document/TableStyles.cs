using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Xml.Linq;

namespace OpenPage.Document;

/// <summary>Text formatting a table style gives a cell (bold / italic / color; null = not set by the style).</summary>
public sealed record CellText(bool Bold, bool Italic, Color? Color)
{
    public static readonly CellText Plain = new(false, false, null);
}

/*
 * Table styles (w:style w:type="table"): the gallery's built-in styles (Word's names and ids, written to styles.xml
 * when a document uses one it doesn't define) and the resolution of a style for display.
 *
 * One definition serves both: a style is OOXML (the built-in XML below, or the document's own w:style from
 * styles.xml), parsed here into whole-table + conditional formats (tblStylePr firstRow, lastRow, firstCol, lastCol,
 * band1/2Horz, band1/2Vert, corner cells) and resolved per cell in Word's order (ECMA-376 17.7.6): whole table <
 * vertical bands < horizontal bands < first/last column < first/last row < corners, then the cell's direct
 * formatting. Render applies the result to the WPF cells (borders, shading, padding) and text (bold, italic, color),
 * so what is shown is what Word shows for the saved w:tblStyle + w:tblLook + direct properties.
 *
 * Borders: each cell draws its top and left edge (the stronger of its own side and its neighbour's, see
 * BorderSpec.Stronger) plus its bottom/right edge on the table's outside, so shared edges aren't doubled. WPF has one
 * border brush per cell: when a cell's edges have different colors the left edge's color is used (limitation).
 *
 * Style text formatting is applied as local values on the cell's paragraphs and runs. CellText (attached to the cell)
 * remembers what the style applied, so a later style change only updates text that still shows the old style value
 * (text the user formatted keeps its formatting). The Phase 2 snapshots of such text are updated with it: the change
 * comes from the style, not from the text, so preserve mode keeps the text's original w:rPr.
 */
public static class TableStyles
{
    private const string WNs = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace w = WNs;

    #region Built-in catalog

    public sealed record BuiltIn(string Id, string Name, int Priority, string Xml);

    private const string Accent1 = "4472C4", A1T60 = "8EAADB", A1T40 = "B4C6E7", A1T20 = "D9E2F3", A1Dark = "2F5496";
    private const string Accent2 = "ED7D31", A2T60 = "F4B083", A2T20 = "FBE4D5";
    private const string Accent6 = "70AD47", A6T60 = "A8D08D", A6T20 = "E2EFD9";

    private static string B(string side, string color, int sz = 4, string val = "single") =>
        $"<w:{side} w:val=\"{val}\" w:sz=\"{sz}\" w:space=\"0\" w:color=\"{color}\"/>";
    private static string Nil(string side) => $"<w:{side} w:val=\"nil\"/>";
    private static string AllSix(string color, int sz = 4) =>
        B("top", color, sz) + B("left", color, sz) + B("bottom", color, sz) + B("right", color, sz) + B("insideH", color, sz) + B("insideV", color, sz);
    private static string Shd(string fill) => $"<w:shd w:val=\"clear\" w:color=\"auto\" w:fill=\"{fill}\"/>";
    private const string Bold = "<w:b/><w:bCs/>";
    private static string Cond(string type, string rPr = null, string tcBorders = null, string shd = null) =>
        $"<w:tblStylePr w:type=\"{type}\">" + (rPr != null ? $"<w:rPr>{rPr}</w:rPr>" : "") +
        (tcBorders != null || shd != null ? "<w:tcPr>" + (tcBorders != null ? $"<w:tcBorders>{tcBorders}</w:tcBorders>" : "") + (shd ?? "") + "</w:tcPr>" : "") +
        "</w:tblStylePr>";

    private static string Style(string id, string name, int priority, string tblBorders, string conds, string rPr = null, string tcPr = null) =>
        $"<w:style xmlns:w=\"{WNs}\" w:type=\"table\" w:styleId=\"{id}\">" +
        $"<w:name w:val=\"{name}\"/><w:basedOn w:val=\"TableNormal\"/><w:uiPriority w:val=\"{priority}\"/>" +
        "<w:pPr><w:spacing w:after=\"0\" w:line=\"240\" w:lineRule=\"auto\"/></w:pPr>" +
        (rPr != null ? $"<w:rPr>{rPr}</w:rPr>" : "") +
        "<w:tblPr>" + (priority >= 40 && id != "TableGrid" ? "<w:tblStyleRowBandSize w:val=\"1\"/><w:tblStyleColBandSize w:val=\"1\"/>" : "") +
        (tblBorders != null ? $"<w:tblBorders>{tblBorders}</w:tblBorders>" : "") + "</w:tblPr>" +
        (tcPr != null ? $"<w:tcPr>{tcPr}</w:tcPr>" : "") + conds + "</w:style>";

    private static string FirstLast(string topLastColor, string lastVal = "double", int lastSz = 4) =>
        Cond("lastRow", Bold, B("top", topLastColor, lastSz, lastVal)) + Cond("firstCol", Bold) + Cond("lastCol", Bold);

    private static string Bands(string fill) => Cond("band1Vert", shd: Shd(fill)) + Cond("band1Horz", shd: Shd(fill));

    private static BuiltIn GridTable4(string id, string name, string accent, string t60, string t20) => new(id, name, 49, Style(id, name, 49, AllSix(t60),
        Cond("firstRow", Bold + "<w:color w:val=\"FFFFFF\"/>",
             B("top", accent) + B("left", accent) + B("bottom", accent) + B("right", accent) + Nil("insideH") + Nil("insideV"), Shd(accent)) +
        FirstLast(accent) + Bands(t20)));

    /// <summary>The gallery, in display order (Word's built-in names; colors of the Office 2013–2022 theme).</summary>
    public static readonly BuiltIn[] Catalog =
    {
        new("TableGrid", "Table Grid", 39, Style("TableGrid", "Table Grid", 39, AllSix("auto"), "")),
        new("PlainTable1", "Plain Table 1", 41, Style("PlainTable1", "Plain Table 1", 41, AllSix("BFBFBF"),
            Cond("firstRow", Bold) + FirstLast("BFBFBF") + Bands("F2F2F2"))),
        new("GridTable1Light", "Grid Table 1 Light", 46, Style("GridTable1Light", "Grid Table 1 Light", 46, AllSix("999999"),
            Cond("firstRow", Bold, B("bottom", "666666", 12)) + FirstLast("666666", "double", 2))),
        GridTable4("GridTable4", "Grid Table 4", "000000", "666666", "CCCCCC"),
        GridTable4("GridTable4-Accent1", "Grid Table 4 Accent 1", Accent1, A1T60, A1T20),
        GridTable4("GridTable4-Accent2", "Grid Table 4 Accent 2", Accent2, A2T60, A2T20),
        GridTable4("GridTable4-Accent6", "Grid Table 4 Accent 6", Accent6, A6T60, A6T20),
        new("GridTable5Dark-Accent1", "Grid Table 5 Dark Accent 1", 50, Style("GridTable5Dark-Accent1", "Grid Table 5 Dark Accent 1", 50, AllSix("FFFFFF"),
            Cond("firstRow", Bold + "<w:color w:val=\"FFFFFF\"/>", B("top", "FFFFFF") + B("left", "FFFFFF") + B("right", "FFFFFF") + Nil("insideH") + Nil("insideV"), Shd(Accent1)) +
            Cond("lastRow", Bold + "<w:color w:val=\"FFFFFF\"/>", B("left", "FFFFFF") + B("bottom", "FFFFFF") + B("right", "FFFFFF") + Nil("insideH") + Nil("insideV"), Shd(Accent1)) +
            Cond("firstCol", Bold + "<w:color w:val=\"FFFFFF\"/>", shd: Shd(Accent1)) + Cond("lastCol", Bold + "<w:color w:val=\"FFFFFF\"/>", shd: Shd(Accent1)) +
            Bands(A1T40), tcPr: Shd(A1T20))),
        new("GridTable6Colorful-Accent1", "Grid Table 6 Colorful Accent 1", 51, Style("GridTable6Colorful-Accent1", "Grid Table 6 Colorful Accent 1", 51, AllSix(A1T60),
            Cond("firstRow", Bold, B("bottom", A1T60, 12)) + FirstLast(A1T60) + Bands(A1T20), rPr: $"<w:color w:val=\"{A1Dark}\"/>")),
        new("ListTable1Light-Accent1", "List Table 1 Light Accent 1", 46, Style("ListTable1Light-Accent1", "List Table 1 Light Accent 1", 46, null,
            Cond("firstRow", Bold, B("bottom", A1T60)) + Cond("lastRow", Bold, B("top", A1T60)) + Cond("firstCol", Bold) + Cond("lastCol", Bold) + Bands(A1T20))),
        new("ListTable2-Accent1", "List Table 2 Accent 1", 47, Style("ListTable2-Accent1", "List Table 2 Accent 1", 47,
            B("top", A1T60) + B("bottom", A1T60) + B("insideH", A1T60),
            Cond("firstRow", Bold) + FirstLast(A1T60) + Bands(A1T20))),
        new("ListTable4-Accent1", "List Table 4 Accent 1", 49, Style("ListTable4-Accent1", "List Table 4 Accent 1", 49,
            B("top", A1T60) + B("left", A1T60) + B("bottom", A1T60) + B("right", A1T60) + B("insideH", A1T60),
            Cond("firstRow", Bold + "<w:color w:val=\"FFFFFF\"/>", B("top", Accent1) + B("left", Accent1) + B("bottom", Accent1) + B("right", Accent1) + Nil("insideH"), Shd(Accent1)) +
            FirstLast(A1T60) + Bands(A1T20))),
    };

    public static BuiltIn FindBuiltIn(string id) =>
        id == null ? null : Catalog.FirstOrDefault(b => string.Equals(b.Id, id, StringComparison.OrdinalIgnoreCase));

    public static BuiltIn FindBuiltInByName(string name) =>
        name == null ? null : Catalog.FirstOrDefault(b => string.Equals(b.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>XML of Word's "Normal Table" (the base of every table style).</summary>
    public const string TableNormalXml =
        "<w:style xmlns:w=\"" + WNs + "\" w:type=\"table\" w:default=\"1\" w:styleId=\"TableNormal\"><w:name w:val=\"Normal Table\"/>" +
        "<w:uiPriority w:val=\"99\"/><w:semiHidden/><w:unhideWhenUsed/><w:tblPr><w:tblInd w:w=\"0\" w:type=\"dxa\"/><w:tblCellMar>" +
        "<w:top w:w=\"0\" w:type=\"dxa\"/><w:left w:w=\"108\" w:type=\"dxa\"/><w:bottom w:w=\"0\" w:type=\"dxa\"/><w:right w:w=\"108\" w:type=\"dxa\"/>" +
        "</w:tblCellMar></w:tblPr></w:style>";

    #endregion

    #region Parsed definitions

    public sealed class Format
    {
        public Borders Borders;  // tcBorders (conditional) or tblBorders (whole table)
        public Color? Fill;
        public bool? Bold, Italic;
        public Color? Color;

        public Format Merge(Format o)
        {
            if (o == null) return this;
            Borders = Borders == null ? o.Borders : Borders.Overlay(o.Borders);
            Fill = o.Fill ?? Fill;
            Bold = o.Bold ?? Bold;
            Italic = o.Italic ?? Italic;
            Color = o.Color ?? Color;
            return this;
        }

        public Format Clone() => (Format)MemberwiseClone();
    }

    public sealed class Definition
    {
        public string Id, Name;
        public Borders TableBorders = Borders.Empty; // style w:tblPr/w:tblBorders
        public Format Whole = new();                 // style w:rPr + w:tcPr (shading, tcBorders)
        public readonly Dictionary<string, Format> Conds = new();
        public int RowBand = 1, ColBand = 1;
        public Thickness? CellMargins;               // px
    }

    /// <summary>The document's table styles (id → w:style), set when a document is shown; null = none.</summary>
    public static IReadOnlyDictionary<string, XElement> PackageStyles { get; private set; }

    private static readonly Dictionary<string, Definition> BuiltInCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Reads the table styles of a .docx package (null clears).</summary>
    public static void SetPackage(byte[] package)
    {
        PackageStyles = null;
        if (package == null) return;
        try
        {
            using var zip = new ZipArchive(new MemoryStream(package, false), ZipArchiveMode.Read);
            var entry = zip.Entries.FirstOrDefault(e => e.FullName.Equals("word/styles.xml", StringComparison.OrdinalIgnoreCase));
            if (entry == null) return;
            using var s = entry.Open();
            PackageStyles = ParseStyles(SafeXml.Load(s));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Xml.XmlException)
        {
            PackageStyles = null;
        }
    }

    /// <summary>id → w:style element for the table styles of a styles.xml document.</summary>
    public static Dictionary<string, XElement> ParseStyles(XDocument styles)
    {
        var map = new Dictionary<string, XElement>(StringComparer.Ordinal);
        if (styles?.Root == null) return map;
        foreach (var s in styles.Root.Elements(w + "style"))
            if ((string)s.Attribute(w + "type") == "table" && (string)s.Attribute(w + "styleId") is string id)
                map[id] = s;
        return map;
    }

    /// <summary>The style used for display: the document's own definition when it has one, else the built-in one.</summary>
    public static Definition Resolve(string id, IReadOnlyDictionary<string, XElement> package = null)
    {
        if (string.IsNullOrEmpty(id)) return null;
        package ??= PackageStyles;
        if (package != null && package.ContainsKey(id)) return FromChain(id, package);
        if (FindBuiltIn(id) is BuiltIn b)
        {
            lock (BuiltInCache)
            {
                if (!BuiltInCache.TryGetValue(b.Id, out var def))
                    BuiltInCache[b.Id] = def = FromChain(b.Id, new Dictionary<string, XElement> { [b.Id] = XElement.Parse(b.Xml) });
                return def;
            }
        }
        return null;
    }

    /// <summary>Display name of a style id (the document's name, else the built-in name, else the id).</summary>
    public static string DisplayName(string id) =>
        id == null ? "(none)" : PackageStyles != null && PackageStyles.TryGetValue(id, out var s) && (string)s.Element(w + "name")?.Attribute(w + "val") is string n ? n
        : FindBuiltIn(id)?.Name ?? id;

    private static Definition FromChain(string id, IReadOnlyDictionary<string, XElement> package)
    {
        var chain = new List<XElement>();
        for (var cur = id; cur != null && chain.Count < 20;)
        {
            XElement s = package.TryGetValue(cur, out var found) ? found : FindBuiltIn(cur) is BuiltIn b ? XElement.Parse(b.Xml) : null;
            if (s == null || chain.Contains(s)) break;
            chain.Insert(0, s);
            cur = (string)s.Element(w + "basedOn")?.Attribute(w + "val");
        }
        var def = new Definition { Id = id };
        foreach (var s in chain)
        {
            def.Name = (string)s.Element(w + "name")?.Attribute(w + "val") ?? def.Name;
            var tblPr = s.Element(w + "tblPr");
            if (tblPr != null)
            {
                def.TableBorders = def.TableBorders.Overlay(ParseBorders(tblPr.Element(w + "tblBorders")));
                if (Int(tblPr.Element(w + "tblStyleRowBandSize")?.Attribute(w + "val")) is int rb && rb > 0) def.RowBand = rb;
                if (Int(tblPr.Element(w + "tblStyleColBandSize")?.Attribute(w + "val")) is int cb && cb > 0) def.ColBand = cb;
                if (ParseMargins(tblPr.Element(w + "tblCellMar")) is Thickness m) def.CellMargins = MergeMargins(def.CellMargins, m, tblPr.Element(w + "tblCellMar"));
            }
            def.Whole.Merge(ParseFormat(s.Element(w + "rPr"), s.Element(w + "tcPr")));
            foreach (var cond in s.Elements(w + "tblStylePr"))
            {
                var type = (string)cond.Attribute(w + "type");
                if (type == null) continue;
                var f = ParseFormat(cond.Element(w + "rPr"), cond.Element(w + "tcPr"));
                def.Conds[type] = def.Conds.TryGetValue(type, out var old) ? old.Merge(f) : f;
            }
        }
        return def;
    }

    private static Thickness MergeMargins(Thickness? old, Thickness m, XElement mar)
    {
        var o = old ?? new Thickness(Units.TwipsToPx(108), 0, Units.TwipsToPx(108), 0);
        bool Has(params string[] names) => names.Any(n => mar.Element(w + n) != null);
        return new Thickness(Has("left", "start") ? m.Left : o.Left, Has("top") ? m.Top : o.Top, Has("right", "end") ? m.Right : o.Right, Has("bottom") ? m.Bottom : o.Bottom);
    }

    private static int? Int(XAttribute a) => int.TryParse((string)a, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;

    private static bool OnOff(XElement e)
    {
        var v = (string)e.Attribute(w + "val");
        return v == null || v is "1" or "true" or "on";
    }

    public static Color? HexColor(string hex)
    {
        if (string.IsNullOrEmpty(hex) || hex == "auto" || hex.Length != 6) return null;
        return int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb)
            ? Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb) : null;
    }

    private static Format ParseFormat(XElement rPr, XElement tcPr)
    {
        var f = new Format();
        if (rPr != null)
        {
            if (rPr.Element(w + "b") is XElement b) f.Bold = OnOff(b);
            if (rPr.Element(w + "i") is XElement i) f.Italic = OnOff(i);
            if (rPr.Element(w + "color") is XElement c) f.Color = HexColor((string)c.Attribute(w + "val")) ?? (((string)c.Attribute(w + "val")) == "auto" ? Colors.Black : null);
        }
        if (tcPr != null)
        {
            f.Borders = ParseBorders(tcPr.Element(w + "tcBorders"));
            if (tcPr.Element(w + "shd") is XElement shd) f.Fill = ShadingFill(shd);
        }
        return f;
    }

    /// <summary>The visible color of a w:shd (fill; a solid pattern shows its color).</summary>
    public static Color? ShadingFill(XElement shd)
    {
        var val = (string)shd.Attribute(w + "val");
        if (val is "nil") return null;
        if (val is "solid") return HexColor((string)shd.Attribute(w + "color")) ?? Colors.Black;
        return HexColor((string)shd.Attribute(w + "fill"));
    }

    public static BorderSpec ParseBorder(XElement e)
    {
        if (e == null) return null;
        var val = (string)e.Attribute(w + "val") ?? "nil";
        if (val is "nil" or "none") return BorderSpec.None;
        return new BorderSpec(val, Int(e.Attribute(w + "sz")) ?? 4, HexColor((string)e.Attribute(w + "color")), Int(e.Attribute(w + "space")) ?? 0);
    }

    public static Borders ParseBorders(XElement b)
    {
        if (b == null) return Borders.Empty;
        BorderSpec P(params string[] names) => names.Select(n => ParseBorder(b.Element(w + n))).FirstOrDefault(x => x != null);
        return new Borders(P("top"), P("left", "start"), P("bottom"), P("right", "end"), P("insideH"), P("insideV"));
    }

    public static Thickness? ParseMargins(XElement mar)
    {
        if (mar == null) return null;
        double M(double def, params string[] names)
        {
            foreach (var n in names)
                if (mar.Element(w + n) is XElement e && (string)e.Attribute(w + "type") is null or "dxa" && double.TryParse((string)e.Attribute(w + "w"), NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
                    return Units.TwipsToPx(v);
            return def;
        }
        var lr = Units.TwipsToPx(108);
        return new Thickness(M(lr, "left", "start"), M(0, "top"), M(lr, "right", "end"), M(0, "bottom"));
    }

    #endregion

    #region Resolution per cell

    private static readonly string[] Order = { "band1Vert", "band2Vert", "band1Horz", "band2Horz", "firstCol", "lastCol", "firstRow", "lastRow", "neCell", "nwCell", "seCell", "swCell" };

    /// <summary>Conditional formats that apply to a cell, lowest priority first.</summary>
    public static List<string> CondsFor(TableLook look, Definition def, int rows, int cols, CellPos p)
    {
        var list = new List<string>();
        bool first = look.FirstRow && p.Row == 0, last = look.LastRow && p.LastRow == rows - 1 && rows > 1;
        bool fcol = look.FirstColumn && p.Col == 0, lcol = look.LastColumn && p.LastCol == cols - 1 && cols > 1;
        if (look.BandedColumns)
        {
            var i = p.Col - (look.FirstColumn ? 1 : 0);
            if (i >= 0 && !(look.LastColumn && p.LastCol == cols - 1)) list.Add(i / Math.Max(1, def?.ColBand ?? 1) % 2 == 0 ? "band1Vert" : "band2Vert");
        }
        if (look.BandedRows)
        {
            var i = p.Row - (look.FirstRow ? 1 : 0);
            if (i >= 0 && !(look.LastRow && p.LastRow == rows - 1)) list.Add(i / Math.Max(1, def?.RowBand ?? 1) % 2 == 0 ? "band1Horz" : "band2Horz");
        }
        if (fcol) list.Add("firstCol");
        if (lcol) list.Add("lastCol");
        if (first) list.Add("firstRow");
        if (last) list.Add("lastRow");
        if (first && lcol) list.Add("neCell");
        if (first && fcol) list.Add("nwCell");
        if (last && lcol) list.Add("seCell");
        if (last && fcol) list.Add("swCell");
        return list.OrderBy(c => Array.IndexOf(Order, c)).ToList();
    }

    public sealed record CellLook(BorderSpec Top, BorderSpec Left, BorderSpec Bottom, BorderSpec Right, Color? Fill, CellText Text);

    /// <summary>The formatting Word gives one cell (before resolving shared edges with its neighbours).</summary>
    public static CellLook ResolveCell(TableProps props, Definition def, TableMap map, TableCell cell)
    {
        var p = map.Pos[cell];
        int rows = map.RowCount, cols = map.ColCount;
        bool onTop = p.Row == 0, onBottom = p.LastRow == rows - 1, onLeft = p.Col == 0, onRight = p.LastCol == cols - 1;

        // Table borders: the style's, then the table's own; outside edges use top/left/bottom/right, inside ones insideH/V.
        var tb = (def?.TableBorders ?? Borders.Empty).Overlay(props.Borders);
        BorderSpec top = onTop ? tb.Top : tb.InsideH, bottom = onBottom ? tb.Bottom : tb.InsideH;
        BorderSpec left = onLeft ? tb.Left : tb.InsideV, right = onRight ? tb.Right : tb.InsideV;
        Color? fill = null;
        bool bold = false, italic = false;
        Color? color = null;

        void Layer(Format f, bool rowRegion, bool colRegion)
        {
            if (f == null) return;
            if (f.Borders is Borders b && !b.IsEmpty)
            {
                // Region perimeter: a row region spans the whole row, a column region the whole column.
                bool pt = rowRegion || onTop, pb = rowRegion || onBottom, pl = colRegion || onLeft, pr = colRegion || onRight;
                if (rowRegion && colRegion) pt = pb = pl = pr = true;
                top = (pt ? b.Top : b.InsideH) ?? top;
                bottom = (pb ? b.Bottom : b.InsideH) ?? bottom;
                left = (pl ? b.Left : b.InsideV) ?? left;
                right = (pr ? b.Right : b.InsideV) ?? right;
            }
            fill = f.Fill ?? fill;
            bold = f.Bold ?? bold;
            italic = f.Italic ?? italic;
            color = f.Color ?? color;
        }

        if (def != null)
        {
            Layer(def.Whole, false, false);
            foreach (var c in CondsFor(props.Look, def, rows, cols, p))
            {
                if (!def.Conds.TryGetValue(c, out var f)) continue;
                var rowRegion = c is "firstRow" or "lastRow" or "band1Horz" or "band2Horz";
                var colRegion = c is "firstCol" or "lastCol" or "band1Vert" or "band2Vert";
                if (c.EndsWith("Cell")) rowRegion = colRegion = true;
                Layer(f, rowRegion, colRegion);
            }
        }
        var cp = TableOps.CellOf(cell);
        top = cp.Borders.Top ?? top;
        left = cp.Borders.Left ?? left;
        bottom = cp.Borders.Bottom ?? bottom;
        right = cp.Borders.Right ?? right;
        fill = cp.Fill ?? fill;
        return new CellLook(top, left, bottom, right, fill, new CellText(bold, italic, color));
    }

    #endregion

    #region Render

    /// <summary>View Gridlines: borderless cells show dashed light-blue gridlines (display only).</summary>
    public static bool ShowGridlines { get; set; }

    private static readonly Brush GridlineBrush = CreateGridlineBrush();

    private static Brush CreateGridlineBrush()
    {
        var b = new DrawingBrush(new GeometryDrawing(new SolidColorBrush(Color.FromRgb(0x9D, 0xC3, 0xE6)), null, new RectangleGeometry(new Rect(0, 0, 2, 2))))
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, 4, 4),
            ViewportUnits = BrushMappingMode.Absolute,
            Viewbox = new Rect(0, 0, 4, 4),
            ViewboxUnits = BrushMappingMode.Absolute,
        };
        b.Freeze();
        return b;
    }

    private static readonly Dictionary<Color, SolidColorBrush> Brushes = new();

    private static SolidColorBrush BrushOf(Color c)
    {
        lock (Brushes)
        {
            if (!Brushes.TryGetValue(c, out var b)) { b = new SolidColorBrush(c); b.Freeze(); Brushes[c] = b; }
            return b;
        }
    }

    public static readonly DependencyProperty AppliedTextProperty =
        DependencyProperty.RegisterAttached("AppliedText", typeof(CellText), typeof(TableStyles),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static CellText GetAppliedText(DependencyObject c) => (CellText)c.GetValue(AppliedTextProperty);
    public static void SetAppliedText(DependencyObject c, CellText v) => c.SetValue(AppliedTextProperty, v);

    /// <summary>Base cell padding (px) from the cell's / table's / style's margins (Word's default 0.08" left and right).</summary>
    public static Thickness BasePadding(TableCell cell, TableProps props, Definition def)
    {
        var m = TableOps.CellOf(cell).Margins ?? props?.CellMargins ?? def?.CellMargins ?? new Thickness(Units.TwipsToPx(108), 0, Units.TwipsToPx(108), 0);
        return new Thickness(m.Left, m.Top + 1, m.Right, m.Bottom + 1);
    }

    /// <summary>Shows a table as Word would: borders, shading, padding, alignment and the style's text formatting.</summary>
    /// <param name="readTime">The reader's first render: the text formatting the reader applied is the baseline.</param>
    public static void Render(Table table, IReadOnlyDictionary<string, XElement> package = null, CellText readerFirstRow = null, CellText readerWhole = null, bool readTime = false)
    {
        var props = TableOps.GetProps(table);
        if (props == null) return;
        var def = Resolve(props.StyleId, package);
        var map = new TableMap(table);
        var looks = new Dictionary<TableCell, CellLook>();
        foreach (var cell in map.Cells) looks[cell] = ResolveCell(props, def, map, cell);

        BorderSpec Edge(BorderSpec mine, IEnumerable<BorderSpec> theirs) => theirs.Aggregate(mine, BorderSpec.Stronger);
        foreach (var cell in map.Cells)
        {
            var p = map.Pos[cell];
            var look = looks[cell];
            var above = Enumerable.Range(p.Col, p.ColSpan).Select(c => map.At(p.Row - 1, c)).Where(n => n != null && n != cell).Distinct().Select(n => looks[n].Bottom).ToList();
            var leftOf = Enumerable.Range(p.Row, p.RowSpan).Select(r => map.At(r, p.Col - 1)).Where(n => n != null && n != cell).Distinct().Select(n => looks[n].Right).ToList();
            var below = Enumerable.Range(p.Col, p.ColSpan).Select(c => map.At(p.LastRow + 1, c)).Where(n => n != null).ToList();
            var rightOf = Enumerable.Range(p.Row, p.RowSpan).Select(r => map.At(r, p.LastCol + 1)).Where(n => n != null).ToList();
            var top = Edge(look.Top, above);
            var left = Edge(look.Left, leftOf);
            var bottom = below.Count == 0 ? look.Bottom : null; // drawn by the cell below otherwise
            var right = rightOf.Count == 0 ? look.Right : null;
            double Px(BorderSpec b) => b?.DisplayPx ?? 0;
            var thickness = new Thickness(Px(left), Px(top), Px(right), Px(bottom));
            var colored = new[] { left, top, right, bottom }.FirstOrDefault(b => b != null && !b.IsNone);
            Brush brush = colored != null ? BrushOf(colored.Color ?? Colors.Black) : null;
            if (colored == null && ShowGridlines)
            {
                brush = GridlineBrush;
                thickness = new Thickness(1, 1, rightOf.Count == 0 ? 1 : 0, below.Count == 0 ? 1 : 0);
            }
            if (cell.BorderThickness != thickness) cell.BorderThickness = thickness;
            if (brush == null) { if (cell.ReadLocalValue(TableCell.BorderBrushProperty) != DependencyProperty.UnsetValue) cell.ClearValue(TableCell.BorderBrushProperty); }
            else if (!Equals(cell.BorderBrush, brush)) cell.BorderBrush = brush;

            if (look.Fill is Color f) { if ((cell.Background as SolidColorBrush)?.Color != f) cell.Background = BrushOf(f); }
            else if (cell.ReadLocalValue(TextElement.BackgroundProperty) != DependencyProperty.UnsetValue) cell.ClearValue(TextElement.BackgroundProperty);

            var basePad = BasePadding(cell, props, def);
            var pad = cell.Padding;
            if (Math.Abs(pad.Left - basePad.Left) > 0.01 || Math.Abs(pad.Right - basePad.Right) > 0.01 || pad.Top < basePad.Top - 0.01 || pad.Bottom < basePad.Bottom - 0.01)
                cell.Padding = new Thickness(basePad.Left, Math.Max(basePad.Top, pad.Top), basePad.Right, Math.Max(basePad.Bottom, pad.Bottom));

            // Text: what the style applied before (reader: whole-table + first-row formatting) → what it applies now.
            var old = GetAppliedText(cell);
            if (old == null && readTime)
            {
                var w0 = readerWhole ?? CellText.Plain;
                old = p.Row == 0 && readerFirstRow != null
                    ? new CellText(readerFirstRow.Bold || w0.Bold, readerFirstRow.Italic || w0.Italic, readerFirstRow.Color ?? w0.Color) : w0;
            }
            ApplyText(cell, old ?? CellText.Plain, look.Text);
        }
        if (table.BorderThickness != new Thickness(0)) table.BorderThickness = new Thickness(0);
        ApplyTableAlignment(table, props, map);
    }

    private static void ApplyTableAlignment(Table table, TableProps props, TableMap map)
    {
        var width = TableOps.Widths(table, map.ColCount, TableOps.ContentWidth()).Sum();
        var available = TableOps.ContentWidth();
        var left = props.Align switch
        {
            "center" => Math.Max(0, (available - width) / 2),
            "right" or "end" => Math.Max(0, available - width - 1),
            _ => Math.Max(0, props.Indent),
        };
        var m = table.Margin;
        var hasLocal = table.ReadLocalValue(Block.MarginProperty) != DependencyProperty.UnsetValue;
        if (!hasLocal && left < 0.5) return;
        if (Math.Abs(m.Left - left) > 0.01) table.Margin = new Thickness(left, m.Top, m.Right, m.Bottom);
    }

    private static readonly Regex BoldTag = new(@"<w:b[\s/>]"), ItalicTag = new(@"<w:i[\s/>]"), ColorTag = new(@"<w:color[\s/>]");

    /// <summary>Moves a cell's text from the style formatting `old` to `now`, leaving text the user formatted alone.</summary>
    private static void ApplyText(TableCell cell, CellText old, CellText now)
    {
        if (old == now) { if (GetAppliedText(cell) != now) SetAppliedText(cell, now); return; }
        var oldColor = old.Color ?? Colors.Black;
        var newColor = now.Color ?? Colors.Black;
        foreach (var el in TextElements(cell))
        {
            var xml = Ooxml.GetOriginalProps(el) ?? "";
            var weight = el.FontWeight.ToOpenTypeWeight() >= 600;
            if (old.Bold != now.Bold && weight == old.Bold && !BoldTag.IsMatch(xml))
            {
                el.FontWeight = now.Bold ? FontWeights.Bold : FontWeights.Normal;
                UpdateSnapshot(el, s => s with { Weight = el.FontWeight }, s => s with { Weight = el.FontWeight });
            }
            var italic = el.FontStyle != FontStyles.Normal;
            if (old.Italic != now.Italic && italic == old.Italic && !ItalicTag.IsMatch(xml))
            {
                el.FontStyle = now.Italic ? FontStyles.Italic : FontStyles.Normal;
                UpdateSnapshot(el, s => s with { Style = el.FontStyle }, s => s with { Style = el.FontStyle });
            }
            var fg = (el.Foreground as SolidColorBrush)?.Color ?? Colors.Black;
            if (oldColor != newColor && fg == oldColor && !ColorTag.IsMatch(xml))
            {
                el.Foreground = BrushOf(newColor);
                UpdateSnapshot(el, s => s with { Foreground = newColor }, s => s with { Foreground = newColor });
            }
        }
        SetAppliedText(cell, now);
    }

    private static void UpdateSnapshot(TextElement el, Func<RunSnapshot, RunSnapshot> run, Func<ParagraphSnapshot, ParagraphSnapshot> para)
    {
        switch (Ooxml.GetSnapshot(el))
        {
            case RunSnapshot rs: Ooxml.SetSnapshot(el, run(rs)); break;
            case ParagraphSnapshot ps: Ooxml.SetSnapshot(el, para(ps)); break;
        }
    }

    /// <summary>The cell's paragraphs and their runs (not those of nested tables), paragraph first.</summary>
    private static IEnumerable<TextElement> TextElements(TableCell cell)
    {
        static IEnumerable<Paragraph> Paras(BlockCollection blocks)
        {
            foreach (var b in blocks)
            {
                if (b is Paragraph p) yield return p;
                else if (b is Section s) foreach (var x in Paras(s.Blocks)) yield return x;
                else if (b is List l) foreach (var li in l.ListItems) foreach (var x in Paras(li.Blocks)) yield return x;
            }
        }
        static IEnumerable<TextElement> Inl(InlineCollection inlines)
        {
            foreach (var i in inlines)
            {
                if (i is Run r) yield return r;
                else if (i is Span s && s is not Hyperlink) { yield return s; foreach (var x in Inl(s.Inlines)) yield return x; }
            }
        }
        foreach (var p in Paras(cell.Blocks).ToList())
        {
            yield return p;
            foreach (var x in Inl(p.Inlines).ToList()) yield return x;
        }
    }

    /// <summary>Re-renders every table of a document (e.g. after View Gridlines changed).</summary>
    public static void RenderAll(FlowDocument doc)
    {
        foreach (var t in AllTables(doc.Blocks).ToList()) Render(t);
    }

    public static IEnumerable<Table> AllTables(BlockCollection blocks)
    {
        foreach (var b in blocks)
        {
            switch (b)
            {
                case Table t:
                    yield return t;
                    foreach (var c in t.RowGroups.SelectMany(g => g.Rows).SelectMany(r => r.Cells))
                        foreach (var x in AllTables(c.Blocks)) yield return x;
                    break;
                case Section s:
                    foreach (var x in AllTables(s.Blocks)) yield return x;
                    break;
                case List l:
                    foreach (var li in l.ListItems) foreach (var x in AllTables(li.Blocks)) yield return x;
                    break;
            }
        }
    }

    #endregion
}
