using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using DocumentFormat.OpenXml;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace OpenPage.Document;

// DocxReader: content kept as OpaqueElement placeholders (see Ooxml.cs) and fields.
public partial class DocxReader
{
    private readonly Dictionary<string, string> _comments = new();
    private readonly Dictionary<string, string> _footnotes = new();
    private readonly Dictionary<string, string> _endnotes = new();
    private int _footnoteNo, _endnoteNo;

    // Open complex fields, innermost last; true while between fldChar begin and separate (the instructions).
    private readonly List<bool> _fieldStack = new();

    private bool InFieldCode => _fieldStack.Contains(true); // also the results of fields nested in another field's code (kept hidden)

    private static readonly Brush OpaqueBorder = Frozen(Color.FromRgb(0xC0, 0xC0, 0xC0));
    private static readonly Brush OpaqueFill = Frozen(Color.FromRgb(0xF4, 0xF4, 0xF4));
    private static readonly Brush LabelBrush = Frozen(Color.FromRgb(0x70, 0x70, 0x70));

    private static Brush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    /// <summary>Comment, footnote and endnote texts by id, for tooltips.</summary>
    private void ReadAnnotations()
    {
        try
        {
            foreach (var c in _main.WordprocessingCommentsPart?.Comments?.Elements<W.Comment>() ?? Enumerable.Empty<W.Comment>())
            {
                if (c.Id?.Value is not string id) continue;
                var author = c.Author?.Value;
                var text = BlockText(c);
                _comments[id] = string.IsNullOrEmpty(author) ? text : $"{author}: {text}";
            }
            foreach (var f in _main.FootnotesPart?.Footnotes?.Elements<W.Footnote>() ?? Enumerable.Empty<W.Footnote>())
                if (f.Id?.Value is long id) _footnotes[id.ToString()] = BlockText(f);
            foreach (var e in _main.EndnotesPart?.Endnotes?.Elements<W.Endnote>() ?? Enumerable.Empty<W.Endnote>())
                if (e.Id?.Value is long id) _endnotes[id.ToString()] = BlockText(e);
        }
        catch
        {
            // Tooltips are optional.
        }
    }

    /// <summary>Visible text of a block container, one line per paragraph.</summary>
    private static string BlockText(OpenXmlElement el) =>
        string.Join("\n", el.Descendants<W.Paragraph>()
            .Select(p => string.Concat(p.Descendants<W.Text>().Select(t => t.Text)).Trim())
            .Where(s => s.Length > 0));

    #region Fields

    private void TrackField(OpenXmlElement fldChar)
    {
        switch (Attr(fldChar, "fldCharType"))
        {
            case "begin": _fieldStack.Add(true); break;
            case "separate": if (_fieldStack.Count > 0) _fieldStack[^1] = false; break;
            case "end": if (_fieldStack.Count > 0) _fieldStack.RemoveAt(_fieldStack.Count - 1); break;
        }
    }

    /// <summary>Field instructions don't span paragraphs; never let a broken field hide the rest of the document.</summary>
    private void EndParagraphFields()
    {
        for (int i = 0; i < _fieldStack.Count; i++) _fieldStack[i] = false;
    }

    /// <summary>The begin/instruction/separate runs equivalent to a w:fldSimple.</summary>
    private static string SimpleFieldBegin(OpenXmlElement fldSimple)
    {
        var begin = new W.FieldChar { FieldCharType = W.FieldCharValues.Begin };
        if (Attr(fldSimple, "dirty") is "1" or "true" or "on") begin.Dirty = true;
        if (Attr(fldSimple, "fldLock") is "1" or "true" or "on") begin.FieldLock = true;
        var rPr = fldSimple.Elements<W.Run>().FirstOrDefault()?.RunProperties;
        string R(OpenXmlElement content) => RunXml(rPr, content);
        return R(begin)
               + R(new W.FieldCode(" " + (Attr(fldSimple, "instr") ?? "").Trim() + " ") { Space = SpaceProcessingModeValues.Preserve })
               + R(new W.FieldChar { FieldCharType = W.FieldCharValues.Separate });
    }

    #endregion

    #region Opaque elements

    /// <summary>A complete w:r holding the original run properties and one piece of content.</summary>
    private static string RunXml(OpenXmlElement rPr, OpenXmlElement content)
    {
        var run = new W.Run();
        if (rPr != null) run.Append(rPr.CloneNode(true));
        run.Append(content.CloneNode(true));
        // mc:Choice Requires="wps" / mc:Ignorable="w14" name prefixes in attribute values; declare them so the
        // fragment stays valid on its own.
        foreach (var e in content.Descendants().Prepend(content))
        {
            foreach (var a in e.GetAttributes())
            {
                if (a.LocalName is not ("Requires" or "Ignorable") || a.Value == null) continue;
                foreach (var prefix in a.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    var uri = e.LookupNamespace(prefix);
                    if (uri != null && run.LookupNamespace(prefix) == null) run.AddNamespaceDeclaration(prefix, uri);
                }
            }
        }
        return run.OuterXml;
    }

    private static OpaqueElement CreateHidden(string xml) => new(xml, OpaqueKind.Hidden)
    {
        Width = 0,
        Height = 0,
        IsHitTestVisible = false,
    };

    private static Inline HiddenOpaque(string xml) =>
        new InlineUIContainer(CreateHidden(xml)) { BaselineAlignment = BaselineAlignment.Baseline };

    private static TextBlock Label(string text, double size, Brush foreground = null) => new()
    {
        Text = text,
        FontSize = size,
        Foreground = foreground ?? LabelBrush,
        FontFamily = new FontFamily("Segoe UI"),
        TextWrapping = TextWrapping.Wrap,
    };

    private Inline CommentOpaque(string xml, string id)
    {
        var tip = id != null && _comments.TryGetValue(id, out var text) ? text : "Comment";
        var marker = new OpaqueElement(xml, OpaqueKind.Comment)
        {
            Width = 14,
            Height = 13,
            Margin = new Thickness(1, 0, 1, 0),
            CornerRadius = new CornerRadius(2),
            Background = Frozen(Color.FromRgb(0xFF, 0xE2, 0x6E)),
            BorderBrush = Frozen(Color.FromRgb(0xD9, 0xB1, 0x00)),
            BorderThickness = new Thickness(0.5),
            ToolTip = tip,
            Child = new TextBlock
            {
                Text = "",
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = 8,
                Foreground = Frozen(Color.FromRgb(0x6B, 0x55, 0x00)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        return new InlineUIContainer(marker) { BaselineAlignment = BaselineAlignment.Center };
    }

    private Inline NoteOpaque(string xml, OpenXmlElement reference, Fmt fmt)
    {
        var endnote = reference.LocalName == "endnoteReference";
        var custom = Attr(reference, "customMarkFollows") is "1" or "true" or "on";
        var id = Attr(reference, "id");
        string mark;
        if (custom) mark = "";
        else if (endnote) mark = Roman(++_endnoteNo);
        else mark = (++_footnoteNo).ToString();
        var tip = id != null && (endnote ? _endnotes : _footnotes).TryGetValue(id, out var text) && text.Length > 0
            ? text
            : endnote ? "Endnote" : "Footnote";
        var box = new OpaqueElement(xml, OpaqueKind.Note)
        {
            ToolTip = tip,
            Background = Brushes.Transparent,
            MinWidth = custom ? 4 : 0,
            Child = new TextBlock
            {
                Text = mark,
                FontFamily = new FontFamily(fmt.Font ?? DocStyles.DefaultFont),
                FontSize = Math.Max(1, Units.PtToPx(fmt.SizePt ?? 10) * Formatting.ScriptScale),
                Foreground = new SolidColorBrush(fmt.Color ?? Colors.Black),
            },
        };
        return new InlineUIContainer(box) { BaselineAlignment = Formatting.Superscript };
    }

    private static string Roman(int n)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var (v, s) in new[] { (1000, "m"), (900, "cm"), (500, "d"), (400, "cd"), (100, "c"), (90, "xc"),
                                       (50, "l"), (40, "xl"), (10, "x"), (9, "ix"), (5, "v"), (4, "iv"), (1, "i") })
            while (n >= v) { sb.Append(s); n -= v; }
        return sb.ToString();
    }

    private Inline DeletedOpaque(OpenXmlElement el, Fmt fmt)
    {
        var text = string.Concat(el.Descendants().Where(d => d.LocalName is "delText" or "t").Select(d => d.InnerText));
        var author = Attr(el, "author");
        var verb = el.LocalName == "moveFrom" ? "Moved" : "Deleted";
        var block = new TextBlock
        {
            Text = text.Length > 0 ? text : "[deleted]",
            FontFamily = new FontFamily(fmt.Font ?? DocStyles.DefaultFont),
            FontSize = Math.Max(1, Units.PtToPx(fmt.SizePt ?? 10)),
            Foreground = Frozen(Color.FromRgb(0xC0, 0x00, 0x00)),
            TextDecorations = TextDecorations.Strikethrough,
        };
        var box = new OpaqueElement(el.CloneNode(true).OuterXml, OpaqueKind.Deleted)
        {
            Child = block,
            ToolTip = string.IsNullOrEmpty(author) ? verb : $"{verb} by {author}",
        };
        return new InlineUIContainer(box) { BaselineAlignment = BaselineAlignment.Center };
    }

    private Inline EquationOpaque(OpenXmlElement el, Fmt fmt)
    {
        var text = string.Concat(el.Descendants().Where(d => d.LocalName == "t").Select(d => d.InnerText));
        var box = new OpaqueElement(el.CloneNode(true).OuterXml, OpaqueKind.Equation)
        {
            Background = Frozen(Color.FromRgb(0xEE, 0xEE, 0xEE)),
            Padding = new Thickness(3, 0, 3, 0),
            ToolTip = "Equation (edit in a desktop word processor)",
            Child = new TextBlock
            {
                Text = text.Length > 0 ? text : "[equation]",
                FontFamily = new FontFamily("Cambria Math"),
                FontStyle = FontStyles.Italic,
                FontSize = Math.Max(1, Units.PtToPx(fmt.SizePt ?? 10)),
                Foreground = Brushes.Black,
            },
        };
        return new InlineUIContainer(box) { BaselineAlignment = BaselineAlignment.Center };
    }

    #endregion

    #region Drawings

    /// <summary>w:drawing / w:pict / w:object / mc:AlternateContent: a picture, or a placeholder box for other graphics.</summary>
    private Inline ConvertGraphic(OpenXmlElement c, string runXml)
    {
        var names = new HashSet<string>(c.Descendants().Select(e => e.LocalName));
        var kind = GraphicKind(names);
        var (w, h) = GraphicSize(c);
        if (kind is "Shape" or "Text box")
        {
            // A DrawingML shape or text box of the body: editable (DocxReaderShapes.cs).
            try
            {
                if (ConvertShape(c, runXml, w, h) is Inline shape) return shape;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.WriteLine("DocxReader: shape kept as a placeholder: " + ex.Message);
            }
        }
        if (kind == null)
        {
            try
            {
                if (ConvertPicture(c, runXml, w, h) is Inline pic) return pic;
            }
            catch
            {
                // Fall through to a placeholder.
            }
            kind = "Picture";
        }
        return DrawingBox(c, runXml, kind, w, h, names);
    }

    /// <summary>Placeholder label for non-picture graphics; null for a plain picture.</summary>
    private static string GraphicKind(HashSet<string> names)
    {
        if (names.Contains("OLEObject")) return "Object";
        if (names.Contains("chart")) return "Chart";
        if (names.Contains("relIds")) return "SmartArt";
        if (names.Contains("txbxContent")) return "Text box";
        if (names.Contains("wsp") || names.Contains("wgp") || names.Contains("wpc")) return "Shape";
        if (names.Contains("blip") || names.Contains("imagedata")) return null;
        if (names.Overlaps(new[] { "shape", "rect", "roundrect", "oval", "line", "polyline", "arc", "curve", "group" })) return "Shape";
        return "Object";
    }

    /// <summary>Displayed size from wp:extent (EMU) or the VML style; 0 when unknown.</summary>
    private static (double W, double H) GraphicSize(OpenXmlElement c)
    {
        var extent = c.Descendants().FirstOrDefault(e => e.LocalName == "extent");
        if (extent != null && Num(Attr(extent, "cx")) is double cx && Num(Attr(extent, "cy")) is double cy)
            return (Units.EmuToPx((long)cx), Units.EmuToPx((long)cy));
        foreach (var e in c.Descendants())
        {
            if (Attr(e, "style") is not string style || !style.Contains("width")) continue;
            var w = CssLength(style, "width");
            var h = CssLength(style, "height");
            if (w > 0 && h > 0) return (w, h);
        }
        return (0, 0);
    }

    private Inline DrawingBox(OpenXmlElement c, string runXml, string kind, double w, double h, HashSet<string> names)
    {
        if (w <= 0 || h <= 0) { w = 120; h = 60; }
        var maxW = Page.ContentWidth;
        if (w > maxW) { h *= maxW / w; w = maxW; }
        h = Math.Min(h, Math.Max(60, Page.Height - Page.Margins.Top - Page.Margins.Bottom));
        w = Math.Max(w, 24);
        h = Math.Max(h, 16);

        if (kind == "Text box" && !_inHeaderFooter) _keptTextBoxes = true;
        else if (kind == "Shape" && !_inHeaderFooter) _keptShapes = true;
        UIElement content;
        var preview = kind is "Object" or "Picture" ? PreviewImage(c, w, h) : null;
        if (preview != null) content = preview;
        else
        {
            var panel = new StackPanel();
            panel.Children.Add(Label(kind, 10));
            if (names.Contains("txbxContent"))
            {
                var box = c.Descendants().First(e => e.LocalName == "txbxContent");
                var text = BlockText(box);
                if (text.Length > 0) panel.Children.Add(Label(text, 11, Brushes.Black));
            }
            content = panel;
        }
        var border = new OpaqueElement(runXml, OpaqueKind.Drawing)
        {
            Width = w,
            Height = h,
            BorderBrush = OpaqueBorder,
            BorderThickness = new Thickness(1),
            Background = preview != null ? Brushes.Transparent : OpaqueFill,
            Padding = new Thickness(preview != null ? 0 : 4),
            ClipToBounds = true,
            ToolTip = kind + " (edit in a desktop word processor)",
            Child = content,
        };
        return new InlineUIContainer(border) { BaselineAlignment = BaselineAlignment.Bottom };
    }

    /// <summary>Preview picture of an embedded object (e.g. the WMF of an OLE equation), when one can be decoded.</summary>
    private UIElement PreviewImage(OpenXmlElement c, double w, double h)
    {
        try
        {
            var relId = Attr(c.Descendants().FirstOrDefault(e => e.LocalName == "blip"), "embed")
                        ?? Attr(c.Descendants().FirstOrDefault(e => e.LocalName == "imagedata"), "id");
            if (relId == null || _part.GetPartById(relId) is not DocumentFormat.OpenXml.Packaging.ImagePart part) return null;
            var src = LoadImageSource(PartBytes(part), part.ContentType, ref w, ref h);
            return src == null ? null : new Image { Source = src, Stretch = Stretch.Uniform };
        }
        catch
        {
            return null;
        }
    }

    #endregion
}
