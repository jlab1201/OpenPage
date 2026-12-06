using System.Globalization;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using OpenPage.Document.Shapes;

namespace OpenPage.Document;

/*
 * DocxReader: DrawingML shapes and text boxes (wps:wsp in wp:inline / wp:anchor, usually inside mc:AlternateContent with
 * a VML fallback) become ShapeElements (Document/Shapes): preset or custom geometry with adjust values, fill, outline,
 * effects, text (w:txbxContent) and body properties; the layout comes from the same anchor reader as pictures. Colors are
 * resolved like Word does: explicit spPr values first, then the wps:style references (fillRef / lnRef / fontRef) against
 * the document's theme, with lumMod / lumOff / shade / tint / alpha. The original run is kept in ShapeData so an
 * untouched shape is written back unchanged.
 *
 * Kept as placeholders (written back untouched): groups (wpg), drawing canvases (wpc), linked text boxes, shapes in
 * headers, footers, notes and comments, VML-only shapes, charts, SmartArt and OLE objects.
 */
public partial class DocxReader
{
    private const string WpsUri = "http://schemas.microsoft.com/office/word/2010/wordprocessingShape";
    private readonly Dictionary<string, Color> _themeColors = new(StringComparer.Ordinal);
    private bool _keptTextBoxes, _keptShapes;

    /// <summary>Theme color scheme (dk1, lt1, dk2, lt2, accent1-6, hlink, folHlink), from ReadTheme.</summary>
    private void ReadThemeColors(OpenXmlElement theme)
    {
        var scheme = theme?.Descendants().FirstOrDefault(e => e.LocalName == "clrScheme");
        if (scheme == null) return;
        foreach (var c in scheme.ChildElements)
        {
            var v = c.ChildElements.FirstOrDefault();
            if (v == null) continue;
            var hex = v.LocalName == "sysClr" ? Attr(v, "lastClr") : Attr(v, "val");
            if (HexColor(hex) is Color color) _themeColors[c.LocalName] = color;
        }
    }

    private Color Theme(string name)
    {
        name = name switch { "tx1" => "dk1", "bg1" => "lt1", "tx2" => "dk2", "bg2" => "lt2", _ => name };
        if (_themeColors.TryGetValue(name, out var c)) return c;
        return name switch
        {
            "dk1" => Colors.Black, "lt1" => Colors.White, "dk2" => Color.FromRgb(0x44, 0x54, 0x6A), "lt2" => Color.FromRgb(0xE7, 0xE6, 0xE6),
            "accent1" => Color.FromRgb(0x44, 0x72, 0xC4), "accent2" => Color.FromRgb(0xED, 0x7D, 0x31), "accent3" => Color.FromRgb(0xA5, 0xA5, 0xA5),
            "accent4" => Color.FromRgb(0xFF, 0xC0, 0x00), "accent5" => Color.FromRgb(0x5B, 0x9B, 0xD5), "accent6" => Color.FromRgb(0x70, 0xAD, 0x47),
            "hlink" => Color.FromRgb(0x05, 0x63, 0xC1), _ => Colors.Black,
        };
    }

    /// <summary>A DrawingML color element (srgbClr, schemeClr, prstClr, sysClr, scrgbClr, hslClr) with its transforms.</summary>
    private Color? DmlColor(OpenXmlElement el, Color? placeholder = null)
    {
        if (el == null) return null;
        Color c;
        switch (el.LocalName)
        {
            case "srgbClr": c = HexColor(Attr(el, "val")) ?? Colors.Black; break;
            case "sysClr": c = HexColor(Attr(el, "lastClr")) ?? (Attr(el, "val") == "window" ? Colors.White : Colors.Black); break;
            case "schemeClr": c = Attr(el, "val") == "phClr" ? placeholder ?? Colors.Black : Theme(Attr(el, "val")); break;
            case "prstClr":
                try { c = (Color)ColorConverter.ConvertFromString(Attr(el, "val") ?? "black"); } catch { c = Colors.Black; }
                break;
            case "scrgbClr":
                c = Color.FromScRgb(1, (float)((Num(Attr(el, "r")) ?? 0) / 100000), (float)((Num(Attr(el, "g")) ?? 0) / 100000), (float)((Num(Attr(el, "b")) ?? 0) / 100000));
                break;
            default: return null;
        }
        return ShapeColors.Apply(c, el.ChildElements.Select(t => (t.LocalName, Num(Attr(t, "val")) ?? 0)));
    }

    private Color? FirstColor(OpenXmlElement container, Color? placeholder = null) =>
        container?.ChildElements.Select(e => DmlColor(e, placeholder)).FirstOrDefault(x => x != null);

    /// <summary>True when the run's graphic is a single DrawingML shape OpenPage can edit.</summary>
    private static OpenXmlElement EditableShape(OpenXmlElement c)
    {
        var data = c.Descendants().FirstOrDefault(e => e.LocalName == "graphicData");
        if (data == null || Attr(data, "uri") != WpsUri) return null;
        var wsp = data.ChildElements.FirstOrDefault(e => e.LocalName == "wsp");
        if (wsp == null || wsp.Descendants().Any(e => e.LocalName is "linkedTxbx" or "wgp" or "wpc")) return null;
        return wsp;
    }

    /// <summary>A wps:wsp shape as a ShapeElement; null to keep it as a placeholder.</summary>
    private Inline ConvertShape(OpenXmlElement c, string runXml, double w, double h)
    {
        if (_part != _main || _inHeaderFooter) return null;
        var wsp = EditableShape(c);
        if (wsp == null) return null;
        var frame = wsp.Ancestors().FirstOrDefault(e => e.LocalName is "inline" or "anchor");
        if (frame == null) return null;
        var spPr = Child(wsp, "spPr");
        var style = Child(wsp, "style");
        var info = new ShapeInfo { IsTextBox = Attr(Child(wsp, "cNvSpPr"), "txBox") is "1" or "true" };

        // Geometry.
        if (Child(spPr, "prstGeom") is OpenXmlElement prst)
        {
            var name = Attr(prst, "prst") ?? "rect";
            if (!PresetGeometry.Exists(name)) return null; // a preset OpenPage can't draw: keep the original
            var adj = new Dictionary<string, double>();
            foreach (var gd in Child(prst, "avLst")?.ChildElements ?? Enumerable.Empty<OpenXmlElement>())
            {
                var f = (Attr(gd, "fmla") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (f.Length == 2 && f[0] == "val" && Num(f[1]) is double v && Attr(gd, "name") is string n) adj[n] = v;
            }
            info = info with { Preset = name, Adjust = ShapeInfo.FormatAdjust(adj) };
        }
        else if (Child(spPr, "custGeom") is OpenXmlElement cust)
            info = info with { Preset = "custom", CustomGeometry = PlainXml(cust) };
        else info = info with { Preset = "rect" };

        // Fill: spPr, else the style's fillRef (idx 0 = none).
        var fillRefColor = FirstColor(Child(style, "fillRef"));
        var fillRef = Num(Attr(Child(style, "fillRef"), "idx")) ?? 0;
        info = info with { Fill = ReadFill(spPr, fillRefColor) ?? (style != null && fillRef > 0 && fillRefColor is Color fc ? ShapeFill.Solid(fc) : ShapeFill.NoFill) };

        // Outline: a:ln, completed by the style's lnRef (idx 1..3: theme widths 0.5 / 1 / 1.5 pt).
        var ln = Child(spPr, "ln");
        var lnRef = Child(style, "lnRef");
        var lnIdx = Num(Attr(lnRef, "idx")) ?? 0;
        var lnRefColor = FirstColor(lnRef);
        long width = (long)(Num(Attr(ln, "w")) ?? (lnIdx switch { 1 => 6350, 2 => 12700, >= 3 => 19050, _ => 9525 }));
        ShapeLine line;
        if (Child(ln, "noFill") != null) line = ShapeLine.NoLine;
        else if (FirstColor(Child(ln, "solidFill")) is Color lc) line = new ShapeLine(false, lc, width);
        else if (Child(ln, "gradFill") is OpenXmlElement lg && LastStop(lg) is Color gc) line = new ShapeLine(false, gc, width);
        else if (style != null && lnIdx > 0 && lnRefColor is Color rc) line = new ShapeLine(false, rc, width);
        else line = ShapeLine.NoLine;
        if (!line.None && ln != null)
            line = line with
            {
                Dash = Attr(Child(ln, "prstDash"), "val") ?? "solid",
                Head = Attr(Child(ln, "headEnd"), "type") ?? "none",
                Tail = Attr(Child(ln, "tailEnd"), "type") ?? "none",
                Cap = Attr(ln, "cap") is "rnd" or "sq" ? Attr(ln, "cap") : "flat",
                Join = Child(ln, "round") != null ? "round" : Child(ln, "bevel") != null ? "bevel" : "miter",
            };
        info = info with { Line = line };

        // Effects (spPr only: the Office theme's effect styles are empty).
        if (Child(spPr, "effectLst") is OpenXmlElement fx)
        {
            var glow = Child(fx, "glow");
            info = info with
            {
                Effects = new ShapeEffects(
                    Child(fx, "outerShdw") != null || Child(fx, "prstShdw") != null,
                    glow != null ? Units.EmuToPx((long)(Num(Attr(glow, "rad")) ?? 0)) : 0,
                    glow != null && FirstColor(glow) is Color gc ? Color.FromRgb(gc.R, gc.G, gc.B) : default, // the glow's transparency is drawn by the renderer
                    Units.EmuToPx((long)(Num(Attr(Child(fx, "softEdge"), "rad")) ?? 0))),
            };
        }

        // Body properties.
        var body = Child(wsp, "bodyPr");
        long Ins(string n, long d) => (long)(Num(Attr(body, n)) ?? d);
        info = info with
        {
            Anchor = Attr(body, "anchor") ?? "t",
            LIns = Ins("lIns", 91440), TIns = Ins("tIns", 45720), RIns = Ins("rIns", 91440), BIns = Ins("bIns", 45720),
            Vert = Attr(body, "vert") ?? "horz",
            Wrap = Attr(body, "wrap") != "none",
        };

        // Text: defaults from the style's fontRef (lt1 = white on Office shapes), otherwise the document's.
        var fontColor = FirstColor(Child(style, "fontRef")) ?? Colors.Black;
        var defaults = new ShapeRun("", _minorFont ?? "Calibri", _defaults.SizePt ?? 11, Color: fontColor);
        info = info with { TextDefaults = defaults };
        var content = Child(Child(wsp, "txbx"), "txbxContent");
        if (content != null) info = info with { Text = ReadShapeText(content, defaults) };

        var el = ShapeElement.Create(info, Math.Max(1, w), Math.Max(1, h), runXml);
        ReadPictureLayout(frame, el); // wrap, position, z-order, rotation, flips, alt text (DocxReaderPictures.cs)
        return new InlineUIContainer(el) { BaselineAlignment = BaselineAlignment.Bottom };
    }

    private Color? LastStop(OpenXmlElement grad) =>
        FirstColor(Child(grad, "gsLst")?.ChildElements.LastOrDefault());

    private ShapeFill ReadFill(OpenXmlElement spPr, Color? placeholder)
    {
        if (spPr == null) return null;
        foreach (var f in spPr.ChildElements)
        {
            switch (f.LocalName)
            {
                case "noFill": return ShapeFill.NoFill;
                case "solidFill": return FirstColor(f, placeholder) is Color c ? ShapeFill.Solid(c) : null;
                case "gradFill":
                {
                    var stops = Child(f, "gsLst")?.ChildElements.ToList() ?? new List<OpenXmlElement>();
                    if (stops.Count == 0) return null;
                    var a = FirstColor(stops[0], placeholder) ?? Colors.White;
                    var b = FirstColor(stops[^1], placeholder) ?? a;
                    var ang = (Num(Attr(Child(f, "lin"), "ang")) ?? 5400000) / 60000;
                    return new ShapeFill(ShapeFillKind.Gradient, a, b, ang);
                }
                case "pattFill": return FirstColor(Child(f, "fgClr"), placeholder) is Color p ? ShapeFill.Solid(p) : null;
                case "blipFill": return ShapeFill.Solid(Color.FromRgb(0xD9, 0xD9, 0xD9));
            }
        }
        return null;
    }

    /// <summary>The paragraphs of a w:txbxContent (formatting resolved through the document's styles).</summary>
    private ShapeText ReadShapeText(OpenXmlElement content, ShapeRun defaults)
    {
        var paras = new List<ShapeParagraph>();
        foreach (var p in content.Descendants().Where(e => e.LocalName == "p" && e.Ancestors().First(a => a.LocalName is "p" or "txbxContent").LocalName == "txbxContent"))
        {
            var pPr = Child(p, "pPr");
            var pFmt = new Fmt { Font = defaults.Font, SizePt = defaults.SizePt };
            var styleId = Attr(Child(pPr, "pStyle"), "val") ?? _defaultParaStyle;
            foreach (var s in StyleChain(styleId)) { pFmt.Merge(s.Para); pFmt.Merge(s.Run); }
            ReadParaProps(pPr, pFmt);
            var runs = new List<ShapeRun>();
            foreach (var r in p.Descendants().Where(e => e.LocalName == "r"))
            {
                if (r.Ancestors().TakeWhile(a => a != p).Any(a => a.LocalName is "del" or "moveFrom" or "drawing" or "pict")) continue;
                var rPr = Child(r, "rPr");
                var f = pFmt.Clone();
                foreach (var s in StyleChain(Attr(Child(rPr, "rStyle"), "val"))) f.Merge(s.Run);
                ReadRunProps(rPr, f);
                var text = new System.Text.StringBuilder();
                foreach (var t in r.ChildElements)
                {
                    if (t.LocalName == "t") text.Append(t.InnerText);
                    else if (t.LocalName == "tab") text.Append('\t');
                    else if (t.LocalName is "br" or "cr") text.Append('\v');
                }
                if (text.Length == 0) continue;
                runs.Add(new ShapeRun(text.ToString(), f.Font ?? defaults.Font, f.SizePt ?? defaults.SizePt, f.Bold == true, f.Italic == true,
                    f.Underline == true, f.Color ?? defaults.Color));
            }
            paras.Add(new ShapeParagraph(pFmt.Align ?? TextAlignment.Left, runs));
        }
        return new ShapeText(paras);
    }

    /// <summary>The XML of an element with its namespace prefixes declared (custGeom).</summary>
    private static string PlainXml(OpenXmlElement el)
    {
        var x = el.OuterXml;
        try { SafeXml.ParseElement(x); return x; }
        catch (System.Xml.XmlException)
        {
            return SafeXml.ParseElement($"<r xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\">{x}</r>").Elements().First().ToString(SaveOptions.DisableFormatting);
        }
    }
}

/// <summary>DrawingML color transforms (ECMA-376 20.1.2.3): luminance in HSL, shade / tint in linear RGB like Word.</summary>
public static class ShapeColors
{
    public static Color Apply(Color c, IEnumerable<(string Name, double Val)> transforms)
    {
        double a = c.A / 255.0;
        foreach (var (name, v) in transforms)
        {
            double f = v / 100000;
            switch (name)
            {
                case "alpha": a = f; break;
                case "lumMod": c = Hsl(c, (h, s, l) => (h, s, l * f)); break;
                case "lumOff": c = Hsl(c, (h, s, l) => (h, s, l + f)); break;
                case "satMod": c = Hsl(c, (h, s, l) => (h, s * f, l)); break;
                case "shade": c = Linear(c, x => x * f); break;
                case "tint": c = Linear(c, x => x * f + (1 - f)); break;
            }
        }
        return Color.FromArgb((byte)Math.Round(Math.Clamp(a, 0, 1) * 255), c.R, c.G, c.B);
    }

    private static double ToLinear(byte v) { var x = v / 255.0; return x <= 0.04045 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4); }
    private static byte ToSrgb(double x) { x = Math.Clamp(x, 0, 1); var s = x <= 0.0031308 ? x * 12.92 : 1.055 * Math.Pow(x, 1 / 2.4) - 0.055; return (byte)Math.Round(s * 255); }

    private static Color Linear(Color c, Func<double, double> f) => Color.FromArgb(c.A, ToSrgb(f(ToLinear(c.R))), ToSrgb(f(ToLinear(c.G))), ToSrgb(f(ToLinear(c.B))));

    private static Color Hsl(Color c, Func<double, double, double, (double, double, double)> f)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
        double h = 0, s = 0, l = (max + min) / 2;
        if (max > min)
        {
            var d = max - min;
            s = l > 0.5 ? d / (2 - max - min) : d / (max + min);
            h = max == r ? (g - b) / d + (g < b ? 6 : 0) : max == g ? (b - r) / d + 2 : (r - g) / d + 4;
            h /= 6;
        }
        (h, s, l) = f(h, s, l);
        s = Math.Clamp(s, 0, 1); l = Math.Clamp(l, 0, 1);
        double Hue(double p, double q, double t)
        {
            if (t < 0) t += 1;
            if (t > 1) t -= 1;
            if (t < 1.0 / 6) return p + (q - p) * 6 * t;
            if (t < 0.5) return q;
            if (t < 2.0 / 3) return p + (q - p) * (2.0 / 3 - t) * 6;
            return p;
        }
        double rr, gg, bb;
        if (s == 0) rr = gg = bb = l;
        else
        {
            var q = l < 0.5 ? l * (1 + s) : l + s - l * s;
            var p = 2 * l - q;
            rr = Hue(p, q, h + 1.0 / 3); gg = Hue(p, q, h); bb = Hue(p, q, h - 1.0 / 3);
        }
        return Color.FromArgb(c.A, (byte)Math.Round(rr * 255), (byte)Math.Round(gg * 255), (byte)Math.Round(bb * 255));
    }
}
