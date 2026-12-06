using System.Globalization;
using System.Security;
using System.Text;
using System.Windows;
using System.Windows.Media;
using DocumentFormat.OpenXml;
using OpenPage.Document.Shapes;
using DW = DocumentFormat.OpenXml.Drawing.Wordprocessing;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace OpenPage.Document;

/*
 * DocxWriter: shapes (Document/Shapes). Like Word writes them: a w:r holding mc:AlternateContent with
 *  - mc:Choice Requires="wps": w:drawing > wp:inline / wp:anchor > a:graphic > wps:wsp (cNvSpPr, spPr with a:xfrm,
 *    a:prstGeom + avLst (or the a:custGeom), fill, a:ln, a:effectLst; wps:style; wps:txbx > w:txbxContent; wps:bodyPr);
 *  - mc:Fallback: a VML v:shape with the same outline as a path, colors, position and text (for readers without wps).
 * The anchor (wrap, position, z-order, rotation, flips, alt text) is written by the picture layout code
 * (DocxWriterPictures.cs) from the shape's PictureLayoutInfo.
 * Preserve mode: a shape whose ShapeInfo didn't change since it was read keeps its original run (only its size and layout
 * are patched, like a picture); a changed shape is written anew, keeping its docPr id and name.
 */
public partial class DocxWriter
{
    private static string F(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);
    private static string L(long v) => v.ToString(CultureInfo.InvariantCulture);
    private static string X(string s) => SecurityElement.Escape(s ?? "");

    private OpenXmlElement Shape(ShapeElement shape)
    {
        try
        {
            if (shape.Shape == null) return null;
            if (_preserve && PreservedShape(shape) is OpenXmlElement kept) return kept;
            var run = ParseFragment(NewShapeXml(shape)).FirstOrDefault();
            if (run == null) return null;
            // mc:Choice Requires="wps" needs the prefix in scope; declare it on the run unless the document root does.
            var root = (OpenXmlElement)_nsRoot ?? _main.Document;
            foreach (var (prefix, uri) in new[] { ("wps", "http://schemas.microsoft.com/office/word/2010/wordprocessingShape"), ("mc", "http://schemas.openxmlformats.org/markup-compatibility/2006") })
                if (root?.LookupNamespace(prefix) != uri && run.LookupNamespace(prefix) == null) run.AddNamespaceDeclaration(prefix, uri);
            RenumberDrawings(run);
            return run;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine("DocxWriter: shape not written: " + ex);
            return null;
        }
    }

    /// <summary>The original run of an unchanged shape (resized / re-laid-out as needed); null when it must be rewritten.</summary>
    private OpenXmlElement PreservedShape(ShapeElement shape)
    {
        if (shape.Tag is not ShapeData { OriginalXml: { Length: > 0 } xml } data || data.OriginalShape != shape.Shape) return null;
        if (ParseFragment(xml).FirstOrDefault() is not W.Run run || _part != _main && !RelationshipsResolve(run)) return null;
        var (w, h) = ImageSize(shape);
        if (Math.Abs(w - data.OriginalWidth) >= 0.5 || Math.Abs(h - data.OriginalHeight) >= 0.5)
        {
            long cx = Units.PxToEmu(w), cy = Units.PxToEmu(h);
            foreach (var e in run.Descendants<DW.Extent>()) { e.Cx = cx; e.Cy = cy; }
            foreach (var ext in run.Descendants().Where(e => e.LocalName == "ext" && e.Parent?.LocalName == "xfrm" && e.Parent.Parent?.LocalName == "spPr"))
            {
                ext.SetAttribute(new OpenXmlAttribute("cx", "", L(cx)));
                ext.SetAttribute(new OpenXmlAttribute("cy", "", L(cy)));
            }
            foreach (var v in run.Descendants().Where(e => e.NamespaceUri == "urn:schemas-microsoft-com:vml" && e.LocalName is "shape" or "rect" or "roundrect" or "oval"))
            {
                var style = v.GetAttributes().FirstOrDefault(a => a.LocalName == "style" && string.IsNullOrEmpty(a.NamespaceUri)).Value;
                if (style != null) v.SetAttribute(new OpenXmlAttribute("style", "", SetCss(SetCss(style, "width", w), "height", h)));
            }
        }
        WithPictureLayout(shape, run); // wrap, position, z-order, rotation (DocxWriterPictures.cs)
        RenumberDrawings(run);
        return run;
    }

    /// <summary>A new w:r for the shape (namespace prefixes as declared by FragmentNs).</summary>
    private string NewShapeXml(ShapeElement shape)
    {
        var s = shape.Shape;
        var layout = PictureLayouts.LayoutOf(shape);
        var (w, h) = ImageSize(shape);
        long cx = Units.PxToEmu(w), cy = Units.PxToEmu(h);
        // Keep the docPr id / name of a shape read from the file.
        uint id = 0;
        string name = null;
        if (shape.Tag is ShapeData { OriginalXml: { Length: > 0 } orig })
        {
            var m = System.Text.RegularExpressions.Regex.Match(orig, @"<wp:docPr\b[^>]*\bid=""(\d+)""[^>]*\bname=""([^""]*)""");
            if (m.Success && uint.TryParse(m.Groups[1].Value, out var oid) && !_usedDocPr.Contains(oid)) { id = oid; name = System.Net.WebUtility.HtmlDecode(m.Groups[2].Value); }
        }
        if (id == 0) { id = _drawingId++; while (_usedDocPr.Contains(id)) id = _drawingId++; }
        _usedDocPr.Add(id);
        name ??= (s.IsTextBox ? "Text Box " : s.IsLine ? "Straight Connector " : "Shape ") + id;

        var sp = new StringBuilder();
        // spPr
        sp.Append("<wps:spPr><a:xfrm><a:off x=\"0\" y=\"0\"/><a:ext cx=\"").Append(L(cx)).Append("\" cy=\"").Append(L(cy)).Append("\"/></a:xfrm>");
        if (s.CustomGeometry != null) sp.Append(CustomGeometryXml(s.CustomGeometry));
        else
        {
            sp.Append("<a:prstGeom prst=\"").Append(X(s.Preset)).Append("\"><a:avLst>");
            foreach (var kv in s.NonDefaultAdjust().OrderBy(k => k.Key, StringComparer.Ordinal))
                sp.Append("<a:gd name=\"").Append(X(kv.Key)).Append("\" fmla=\"val ").Append(L((long)Math.Round(kv.Value))).Append("\"/>");
            sp.Append("</a:avLst></a:prstGeom>");
        }
        sp.Append(FillXml(s.Fill));
        sp.Append(LineXml(s.Line));
        sp.Append(EffectsXml(s.Effects));
        sp.Append("</wps:spPr>");
        if (!s.IsTextBox)
            sp.Append("<wps:style><a:lnRef idx=\"2\"><a:schemeClr val=\"accent1\"><a:shade val=\"50000\"/></a:schemeClr></a:lnRef>")
              .Append("<a:fillRef idx=\"1\"><a:schemeClr val=\"accent1\"/></a:fillRef><a:effectRef idx=\"0\"><a:schemeClr val=\"accent1\"/></a:effectRef>")
              .Append("<a:fontRef idx=\"minor\"><a:schemeClr val=\"lt1\"/></a:fontRef></wps:style>");
        var hasText = !s.Text.IsEmpty || s.IsTextBox;
        var content = hasText ? TxbxContentXml(s) : null;
        if (hasText) sp.Append("<wps:txbx><w:txbxContent>").Append(content).Append("</w:txbxContent></wps:txbx>");
        sp.Append("<wps:bodyPr rot=\"0\" vert=\"").Append(X(s.Vert)).Append("\" wrap=\"").Append(s.Wrap ? "square" : "none").Append('"')
          .Append(" lIns=\"").Append(L(s.LIns)).Append("\" tIns=\"").Append(L(s.TIns)).Append("\" rIns=\"").Append(L(s.RIns)).Append("\" bIns=\"").Append(L(s.BIns)).Append('"')
          .Append(" anchor=\"").Append(X(s.Anchor)).Append("\" anchorCtr=\"0\">").Append(s.IsTextBox ? "<a:noAutofit/>" : "").Append("</wps:bodyPr>");

        // The frame starts in line; the layout code turns it into the anchor the layout asks for.
        var drawing = new StringBuilder();
        drawing.Append("<w:drawing><wp:inline distT=\"0\" distB=\"0\" distL=\"0\" distR=\"0\"><wp:extent cx=\"").Append(L(cx)).Append("\" cy=\"").Append(L(cy)).Append("\"/>")
               .Append("<wp:effectExtent l=\"0\" t=\"0\" r=\"0\" b=\"0\"/><wp:docPr id=\"").Append(id).Append("\" name=\"").Append(X(name)).Append("\"/><wp:cNvGraphicFramePr/>")
               .Append("<a:graphic><a:graphicData uri=\"http://schemas.microsoft.com/office/word/2010/wordprocessingShape\"><wps:wsp><wps:cNvSpPr")
               .Append(s.IsTextBox ? " txBox=\"1\"" : "").Append("/>").Append(sp).Append("</wps:wsp></a:graphicData></a:graphic></wp:inline></w:drawing>");
        var run = ParseFragment("<w:r>" + drawing + "</w:r>").FirstOrDefault();
        if (run == null) return null;
        WithPictureLayout(shape, run);
        var choice = run.FirstChild.OuterXml; // the w:drawing with its anchor
        choice = System.Text.RegularExpressions.Regex.Replace(choice, @" xmlns:\w+=""[^""]*""", "");
        var fallback = VmlFallback(shape, s, layout, w, h, id, content);
        return "<w:r><mc:AlternateContent><mc:Choice Requires=\"wps\">" + choice + "</mc:Choice><mc:Fallback><w:pict>" + fallback + "</w:pict></mc:Fallback></mc:AlternateContent></w:r>";
    }

    private static string ColorXml(Color c, string extra = "")
    {
        var alpha = c.A < 255 ? $"<a:alpha val=\"{(int)Math.Round(c.A / 255.0 * 100000)}\"/>" : "";
        return $"<a:srgbClr val=\"{c.R:X2}{c.G:X2}{c.B:X2}\">{alpha}{extra}</a:srgbClr>".Replace("\"></a:srgbClr>", "\"/>");
    }

    private static string FillXml(ShapeFill f) => f.Kind switch
    {
        ShapeFillKind.Solid => "<a:solidFill>" + ColorXml(f.Color) + "</a:solidFill>",
        ShapeFillKind.Gradient => "<a:gradFill rotWithShape=\"1\"><a:gsLst><a:gs pos=\"0\">" + ColorXml(f.Color) + "</a:gs><a:gs pos=\"100000\">" + ColorXml(f.Color2) +
                                  $"</a:gs></a:gsLst><a:lin ang=\"{(long)Math.Round(f.Angle * 60000)}\" scaled=\"0\"/></a:gradFill>",
        _ => "<a:noFill/>",
    };

    private static string LineXml(ShapeLine l)
    {
        if (l.None) return "<a:ln><a:noFill/></a:ln>";
        var cap = l.Cap is "rnd" or "sq" ? $" cap=\"{l.Cap}\"" : "";
        var sb = new StringBuilder($"<a:ln w=\"{L(l.Width)}\"{cap}><a:solidFill>{ColorXml(l.Color)}</a:solidFill>");
        if (l.Dash != "solid") sb.Append($"<a:prstDash val=\"{X(l.Dash)}\"/>");
        if (l.Join is "round" or "bevel") sb.Append($"<a:{l.Join}/>"); // CT_LineProperties: after the dash, before the line ends
        if (l.Head != "none") sb.Append($"<a:headEnd type=\"{X(l.Head)}\"/>");
        if (l.Tail != "none") sb.Append($"<a:tailEnd type=\"{X(l.Tail)}\"/>");
        return sb.Append("</a:ln>").ToString();
    }

    private static string EffectsXml(ShapeEffects e)
    {
        if (!e.Any) return "";
        var sb = new StringBuilder("<a:effectLst>");
        if (e.GlowRadius > 0) sb.Append($"<a:glow rad=\"{L(Units.PxToEmu(e.GlowRadius))}\">{ColorXml(Color.FromArgb(0x66, e.GlowColor.R, e.GlowColor.G, e.GlowColor.B))}</a:glow>");
        if (e.Shadow) sb.Append("<a:outerShdw blurRad=\"50800\" dist=\"38100\" dir=\"2700000\" algn=\"tl\" rotWithShape=\"0\"><a:prstClr val=\"black\"><a:alpha val=\"40000\"/></a:prstClr></a:outerShdw>");
        if (e.SoftEdge > 0) sb.Append($"<a:softEdge rad=\"{L(Units.PxToEmu(e.SoftEdge))}\"/>");
        return sb.Append("</a:effectLst>").ToString();
    }

    /// <summary>The a:custGeom with the a: prefix (the stored XML may use any prefix or a default namespace).</summary>
    private static string CustomGeometryXml(string xml)
    {
        try
        {
            var el = SafeXml.ParseElement(xml);
            var sb = new StringBuilder();
            void Write(System.Xml.Linq.XElement e)
            {
                sb.Append("<a:").Append(e.Name.LocalName);
                foreach (var a in e.Attributes().Where(a => !a.IsNamespaceDeclaration)) sb.Append(' ').Append(a.Name.LocalName).Append("=\"").Append(X(a.Value)).Append('"');
                if (!e.HasElements) { sb.Append("/>"); return; }
                sb.Append('>');
                foreach (var c in e.Elements()) Write(c);
                sb.Append("</a:").Append(e.Name.LocalName).Append('>');
            }
            Write(el);
            return sb.ToString();
        }
        catch (Exception) { return "<a:prstGeom prst=\"rect\"><a:avLst/></a:prstGeom>"; }
    }

    private static string TxbxContentXml(ShapeInfo s)
    {
        var sb = new StringBuilder();
        var paras = s.Text.Paragraphs.Count > 0 ? s.Text.Paragraphs : new[] { new ShapeParagraph(s.IsTextBox ? TextAlignment.Left : TextAlignment.Center, Array.Empty<ShapeRun>()) };
        foreach (var p in paras)
        {
            sb.Append("<w:p><w:pPr><w:spacing w:after=\"0\" w:line=\"240\" w:lineRule=\"auto\"/>");
            if (p.Alignment != TextAlignment.Left)
                sb.Append("<w:jc w:val=\"").Append(p.Alignment switch { TextAlignment.Center => "center", TextAlignment.Right => "right", _ => "both" }).Append("\"/>");
            sb.Append("<w:rPr>").Append(RunPropsXml(p.Runs.FirstOrDefault() ?? s.TextDefaults)).Append("</w:rPr></w:pPr>");
            foreach (var r in p.Runs)
            {
                var props = RunPropsXml(r);
                var parts = r.Text.Split('\v');
                for (int i = 0; i < parts.Length; i++)
                {
                    sb.Append("<w:r><w:rPr>").Append(props).Append("</w:rPr>");
                    if (i > 0) sb.Append("<w:br/>");
                    var tabs = parts[i].Split('\t');
                    for (int j = 0; j < tabs.Length; j++)
                    {
                        if (j > 0) sb.Append("<w:tab/>");
                        if (tabs[j].Length > 0) sb.Append("<w:t xml:space=\"preserve\">").Append(X(tabs[j])).Append("</w:t>");
                    }
                    sb.Append("</w:r>");
                }
            }
            sb.Append("</w:p>");
        }
        return sb.ToString();
    }

    private static string RunPropsXml(ShapeRun r)
    {
        var sb = new StringBuilder();
        sb.Append("<w:rFonts w:ascii=\"").Append(X(r.Font)).Append("\" w:hAnsi=\"").Append(X(r.Font)).Append("\"/>");
        if (r.Bold) sb.Append("<w:b/>");
        if (r.Italic) sb.Append("<w:i/>");
        sb.Append($"<w:color w:val=\"{r.Color.R:X2}{r.Color.G:X2}{r.Color.B:X2}\"/>");
        var half = (int)Math.Round(r.SizePt * 2);
        sb.Append($"<w:sz w:val=\"{half}\"/><w:szCs w:val=\"{half}\"/>");
        if (r.Underline) sb.Append("<w:u w:val=\"single\"/>");
        return sb.ToString();
    }

    /// <summary>VML v:stroke dashstyle for a DrawingML preset dash.</summary>
    private static string VmlDash(string dash) => dash switch
    {
        "sysDot" => "1 1", "sysDash" => "3 1", "dot" => "dot", "dash" => "dash", "dashDot" => "dashDot", "lgDash" => "longDash",
        "lgDashDot" => "longDashDot", "lgDashDotDot" => "longDashDotDot", _ => "solid",
    };

    /// <summary>The VML fallback: a v:shape with the shape's outline as a path, its colors, position and text.</summary>
    private static string VmlFallback(ShapeElement shape, ShapeInfo s, PictureLayoutInfo l, double w, double h, uint id, string content)
    {
        var geo = s.Evaluate(w, h);
        int cw = Math.Max(1, (int)Math.Round(w * 10)), ch = Math.Max(1, (int)Math.Round(h * 10));
        var path = new StringBuilder();
        string P(Point p) => $"{(int)Math.Round(p.X * 10)},{(int)Math.Round(p.Y * 10)}";
        foreach (var gp in geo?.Paths ?? new List<GeometryPath>())
        {
            foreach (var fig in gp.Geometry.Figures)
            {
                path.Append('m').Append(P(fig.StartPoint));
                foreach (var seg in fig.Segments)
                {
                    if (seg is LineSegment ls) path.Append('l').Append(P(ls.Point));
                    else if (seg is BezierSegment bz) path.Append('c').Append(P(bz.Point1)).Append(',').Append(P(bz.Point2)).Append(',').Append(P(bz.Point3));
                }
                if (fig.IsClosed) path.Append('x');
                if (gp.Fill == "none") path.Append("nf");
                if (!gp.Stroke) path.Append("ns");
            }
        }
        path.Append('e');
        var style = new StringBuilder();
        if (l.IsFloating)
        {
            style.Append("position:absolute;");
            style.Append("margin-left:").Append(F(Units.PxToPt(l.HAlign == null ? Units.EmuToPx(l.HOffset) : 0))).Append("pt;");
            style.Append("margin-top:").Append(F(Units.PxToPt(l.VAlign == null ? Units.EmuToPx(l.VOffset) : 0))).Append("pt;");
        }
        style.Append("width:").Append(F(Units.PxToPt(w))).Append("pt;height:").Append(F(Units.PxToPt(h))).Append("pt");
        if (l.IsFloating)
        {
            style.Append(";z-index:").Append(l.Wrap == PictureWrap.BehindText ? "-" : "").Append(l.RelativeHeight);
            if (l.HAlign != null) style.Append(";mso-position-horizontal:").Append(l.HAlign);
            style.Append(";mso-position-horizontal-relative:").Append(l.HRelative switch
            {
                "page" => "page", "margin" => "margin", "character" => "char", "leftMargin" => "left-margin-area", "rightMargin" => "right-margin-area", _ => "text",
            });
            if (l.VAlign != null) style.Append(";mso-position-vertical:").Append(l.VAlign);
            style.Append(";mso-position-vertical-relative:").Append(l.VRelative switch
            {
                "page" => "page", "margin" => "margin", "line" => "line", "topMargin" => "top-margin-area", "bottomMargin" => "bottom-margin-area", _ => "text",
            });
        }
        if (l.Rotation != 0) style.Append(";rotation:").Append(F(l.RotationDegrees));
        if (l.FlipH || l.FlipV) style.Append(";flip:").Append(string.Join(" ", new[] { l.FlipH ? "x" : null, l.FlipV ? "y" : null }.Where(x => x != null)));
        var sb = new StringBuilder();
        sb.Append("<v:shape id=\"").Append(X(s.IsTextBox ? "Text Box " + id : "Shape " + id)).Append("\" o:spid=\"_x0000_s").Append(1024 + id).Append('"')
          .Append(" style=\"").Append(X(style.ToString())).Append("\" coordsize=\"").Append(cw).Append(',').Append(ch).Append("\" path=\"").Append(path).Append('"');
        if (s.Fill.Kind == ShapeFillKind.None) sb.Append(" filled=\"f\"");
        else sb.Append($" fillcolor=\"#{s.Fill.Color.R:x2}{s.Fill.Color.G:x2}{s.Fill.Color.B:x2}\"");
        if (s.Line.None) sb.Append(" stroked=\"f\"");
        else sb.Append($" strokecolor=\"#{s.Line.Color.R:x2}{s.Line.Color.G:x2}{s.Line.Color.B:x2}\" strokeweight=\"{F(Units.PxToPt(Units.EmuToPx(s.Line.Width)))}pt\"");
        sb.Append('>');
        if (s.Fill.Kind == ShapeFillKind.Gradient)
            sb.Append($"<v:fill type=\"gradient\" color2=\"#{s.Fill.Color2.R:x2}{s.Fill.Color2.G:x2}{s.Fill.Color2.B:x2}\"/>");
        if (!s.Line.None && (s.Line.Head != "none" || s.Line.Tail != "none" || s.Line.Dash != "solid" || s.Line.Cap != "flat" || s.Line.Join != "miter"))
            sb.Append("<v:stroke").Append(s.Line.Head != "none" ? " startarrow=\"block\"" : "").Append(s.Line.Tail != "none" ? " endarrow=\"block\"" : "")
              .Append(s.Line.Dash != "solid" ? $" dashstyle=\"{VmlDash(s.Line.Dash)}\"" : "")
              .Append(s.Line.Cap switch { "rnd" => " endcap=\"round\"", "sq" => " endcap=\"square\"", _ => "" })
              .Append(s.Line.Join is "round" or "bevel" ? $" joinstyle=\"{s.Line.Join}\"" : "").Append("/>");
        if (content != null)
        {
            sb.Append("<v:textbox inset=\"").Append(F(Units.PxToPt(Units.EmuToPx(s.LIns)))).Append("pt,").Append(F(Units.PxToPt(Units.EmuToPx(s.TIns)))).Append("pt,")
              .Append(F(Units.PxToPt(Units.EmuToPx(s.RIns)))).Append("pt,").Append(F(Units.PxToPt(Units.EmuToPx(s.BIns)))).Append("pt\"><w:txbxContent>").Append(content).Append("</w:txbxContent></v:textbox>");
        }
        var wrap = l.Wrap switch
        {
            PictureWrap.Square => "square", PictureWrap.Tight => "tight", PictureWrap.Through => "through", PictureWrap.TopAndBottom => "topAndBottom", _ => null,
        };
        if (wrap != null) sb.Append("<w10:wrap type=\"").Append(wrap).Append("\"/>");
        sb.Append("</v:shape>");
        return sb.ToString();
    }
}
