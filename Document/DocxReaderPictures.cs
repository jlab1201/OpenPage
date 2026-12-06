using System.Globalization;
using DocumentFormat.OpenXml;

namespace OpenPage.Document;

// DocxReader: picture layout (wp:inline / wp:anchor) into PictureLayoutInfo (PictureLayout.cs).
public partial class DocxReader
{
    /// <summary>Reads the layout of a DrawingML picture onto its Image (Layout + OriginalLayout). VML pictures keep none.</summary>
    private static void ReadPictureLayout(OpenXmlElement container, System.Windows.Controls.Image img)
    {
        try
        {
            if (ReadPictureLayout(container) is PictureLayoutInfo layout)
            {
                PictureLayouts.SetLayout(img, layout);
                PictureLayouts.SetOriginalLayout(img, layout);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine("DocxReader: picture layout ignored: " + ex.Message);
        }
    }

    /// <summary>The layout of the first wp:inline / wp:anchor in a w:drawing (or mc:AlternateContent); null when none.</summary>
    public static PictureLayoutInfo ReadPictureLayout(OpenXmlElement container)
    {
        const string Wp = "http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing";
        var frame = container.LocalName is "inline" or "anchor" && container.NamespaceUri == Wp ? container
            : container.Descendants().FirstOrDefault(e => e.NamespaceUri == Wp && e.LocalName is "inline" or "anchor");
        if (frame == null) return null;
        var l = PictureLayoutInfo.Default;
        long Emu(OpenXmlElement e, string name, long fallback) => long.TryParse(Attr(e, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : fallback;
        bool Flag(OpenXmlElement e, string name, bool fallback) => Attr(e, name) is string s ? s is "1" or "true" or "on" : fallback;
        l = l with
        {
            DistT = Emu(frame, "distT", 0), DistB = Emu(frame, "distB", 0),
            DistL = Emu(frame, "distL", 0), DistR = Emu(frame, "distR", 0),
        };
        var docPr = frame.Elements().FirstOrDefault(e => e.LocalName == "docPr");
        if (docPr != null) l = l with { Descr = Attr(docPr, "descr"), Title = Attr(docPr, "title") };
        var xfrm = frame.Descendants().FirstOrDefault(e => e.LocalName == "xfrm" && e.Parent?.LocalName == "spPr");
        if (xfrm != null)
            l = l with
            {
                Rotation = int.TryParse(Attr(xfrm, "rot"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var rot) ? rot : 0,
                FlipH = Flag(xfrm, "flipH", false),
                FlipV = Flag(xfrm, "flipV", false),
            };
        if (frame.LocalName == "inline") return l;

        var behind = Flag(frame, "behindDoc", false);
        l = l with
        {
            RelativeHeight = uint.TryParse(Attr(frame, "relativeHeight"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var rh) ? rh : 0,
            LayoutInCell = Flag(frame, "layoutInCell", true),
            AllowOverlap = Flag(frame, "allowOverlap", true),
            Locked = Flag(frame, "locked", false),
        };
        var wrap = frame.Elements().FirstOrDefault(e => e.LocalName.StartsWith("wrap", StringComparison.Ordinal));
        l = l with
        {
            Wrap = wrap?.LocalName switch
            {
                "wrapSquare" => PictureWrap.Square,
                "wrapTight" => PictureWrap.Tight,
                "wrapThrough" => PictureWrap.Through,
                "wrapTopAndBottom" => PictureWrap.TopAndBottom,
                _ => behind ? PictureWrap.BehindText : PictureWrap.InFrontOfText,
            },
            WrapText = Attr(wrap, "wrapText") ?? "bothSides",
        };

        if (Flag(frame, "simplePos", false) && frame.Elements().FirstOrDefault(e => e.LocalName == "simplePos") is OpenXmlElement sp)
        {
            // simplePos: the picture's top-left corner relative to the page.
            l = l with { HRelative = "page", HAlign = null, HOffset = Emu(sp, "x", 0), VRelative = "page", VAlign = null, VOffset = Emu(sp, "y", 0) };
            return l;
        }
        foreach (var pos in frame.Elements().Where(e => e.LocalName is "positionH" or "positionV"))
        {
            var rel = Attr(pos, "relativeFrom");
            var align = pos.Elements().FirstOrDefault(e => e.LocalName == "align")?.InnerText?.Trim();
            var off = pos.Elements().FirstOrDefault(e => e.LocalName == "posOffset")?.InnerText?.Trim();
            long.TryParse(off, NumberStyles.Integer, CultureInfo.InvariantCulture, out var offset);
            if (pos.LocalName == "positionH")
                l = l with { HRelative = rel ?? "column", HAlign = string.IsNullOrEmpty(align) ? null : align, HOffset = offset };
            else
                l = l with { VRelative = rel ?? "paragraph", VAlign = string.IsNullOrEmpty(align) ? null : align, VOffset = offset };
        }
        return l;
    }
}
