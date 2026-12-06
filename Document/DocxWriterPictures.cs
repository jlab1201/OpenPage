using System.Globalization;
using System.Windows.Controls;
using System.Windows.Documents;
using DocumentFormat.OpenXml;
using A = DocumentFormat.OpenXml.Drawing;
using DW = DocumentFormat.OpenXml.Drawing.Wordprocessing;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace OpenPage.Document;

/*
 * DocxWriter: picture layout (PictureLayout.cs). The picture's run (original or newly written) is read back with
 * DocxReader.ReadPictureLayout and compared to the picture's PictureLayoutInfo; only what differs is rewritten:
 * wp:inline <-> wp:anchor (children moved, schema order kept), the wrap element and behindDoc, relativeHeight,
 * positionH / positionV (simplePos switched off when the position changes), distT/B/L/R, layoutInCell / allowOverlap /
 * locked, a:xfrm rot / flipH / flipV and wp:docPr descr / title. An untouched picture is returned as it is (byte for
 * byte). VML pictures (w:pict) are not changed.
 */
public partial class DocxWriter
{
    private const string WpNs = "http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing";

    /// <summary>A Figure holding a wrapped picture (MainWindow.PictureLayout.cs); other anchored blocks write nothing.</summary>
    private void WriteAnchoredPicture(AnchoredBlock block, OpenXmlCompositeElement target)
    {
        if (block.Blocks.FirstBlock is not BlockUIContainer bui) return;
        if (bui.Child is Image img)
        {
            if (Picture(img) is OpenXmlElement pic) target.Append(pic);
        }
        else if (EmbeddedRepair.IsPlaceholder(bui.Child)) EmbeddedRepair.ReportSkipped(bui);
    }

    /// <summary>Applies the picture's layout to its run (see above). Returns the run.</summary>
    private OpenXmlElement WithPictureLayout(Image img, OpenXmlElement run)
    {
        var layout = PictureLayouts.GetLayout(img);
        if (run == null || layout == null) return run;
        try
        {
            var frame = run.Descendants().FirstOrDefault(e => e.NamespaceUri == WpNs && e.LocalName is "inline" or "anchor");
            if (frame == null || DocxReader.ReadPictureLayout(frame) is not PictureLayoutInfo current || current == layout) return run;
            ApplyPictureLayout(frame, current, layout);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine("DocxWriter: picture layout not written: " + ex.Message);
        }
        return run;
    }

    private static void ApplyPictureLayout(OpenXmlElement frame, PictureLayoutInfo cur, PictureLayoutInfo l)
    {
        static string B(bool v) => v ? "1" : "0";
        static string N(long v) => v.ToString(CultureInfo.InvariantCulture);

        // In line <-> floating.
        if (l.IsFloating && frame.LocalName == "inline")
        {
            frame = ToAnchor(frame, l);
            cur = DocxReader.ReadPictureLayout(frame);
        }
        else if (!l.IsFloating && frame.LocalName == "anchor")
        {
            frame = ToInline(frame);
            cur = DocxReader.ReadPictureLayout(frame);
        }

        if (cur.DistT != l.DistT) PicSetAttr(frame, "distT", N(l.DistT));
        if (cur.DistB != l.DistB) PicSetAttr(frame, "distB", N(l.DistB));
        if (cur.DistL != l.DistL) PicSetAttr(frame, "distL", N(l.DistL));
        if (cur.DistR != l.DistR) PicSetAttr(frame, "distR", N(l.DistR));

        if (frame.LocalName == "anchor")
        {
            if (cur.RelativeHeight != l.RelativeHeight) PicSetAttr(frame, "relativeHeight", l.RelativeHeight.ToString(CultureInfo.InvariantCulture));
            if ((cur.Wrap == PictureWrap.BehindText) != (l.Wrap == PictureWrap.BehindText)) PicSetAttr(frame, "behindDoc", B(l.Wrap == PictureWrap.BehindText));
            if (cur.LayoutInCell != l.LayoutInCell) PicSetAttr(frame, "layoutInCell", B(l.LayoutInCell));
            if (cur.AllowOverlap != l.AllowOverlap) PicSetAttr(frame, "allowOverlap", B(l.AllowOverlap));
            if (cur.Locked != l.Locked) PicSetAttr(frame, "locked", B(l.Locked));
            if (cur.Wrap != l.Wrap || cur.WrapText != l.WrapText && l.Wrap is PictureWrap.Square or PictureWrap.Tight or PictureWrap.Through)
                ReplaceWrap(frame, l);
            bool hChanged = cur.HRelative != l.HRelative || cur.HAlign != l.HAlign || cur.HAlign == null && cur.HOffset != l.HOffset;
            bool vChanged = cur.VRelative != l.VRelative || cur.VAlign != l.VAlign || cur.VAlign == null && cur.VOffset != l.VOffset;
            if (hChanged || vChanged)
            {
                if (PicAttr(frame, "simplePos") is "1" or "true" or "on")
                {
                    // The position came from simplePos: write both axes as positionH / positionV from now on.
                    PicSetAttr(frame, "simplePos", "0");
                    hChanged = vChanged = true;
                }
                if (hChanged) ReplacePosition(frame, "positionH", l.HRelative, l.HAlign, l.HOffset);
                if (vChanged) ReplacePosition(frame, "positionV", l.VRelative, l.VAlign, l.VOffset);
            }
        }

        if (cur.Rotation != l.Rotation || cur.FlipH != l.FlipH || cur.FlipV != l.FlipV)
        {
            var xfrm = frame.Descendants().FirstOrDefault(e => e.LocalName == "xfrm" && e.Parent?.LocalName == "spPr");
            if (xfrm != null)
            {
                if (cur.Rotation != l.Rotation) PicSetAttr(xfrm, "rot", l.Rotation == 0 ? null : l.Rotation.ToString(CultureInfo.InvariantCulture));
                if (cur.FlipH != l.FlipH) PicSetAttr(xfrm, "flipH", l.FlipH ? "1" : null);
                if (cur.FlipV != l.FlipV) PicSetAttr(xfrm, "flipV", l.FlipV ? "1" : null);
            }
        }
        if (cur.Descr != l.Descr || cur.Title != l.Title)
        {
            var docPr = frame.Elements().FirstOrDefault(e => e.LocalName == "docPr");
            if (docPr != null)
            {
                if (cur.Descr != l.Descr) PicSetAttr(docPr, "descr", string.IsNullOrEmpty(l.Descr) ? null : l.Descr);
                if (cur.Title != l.Title) PicSetAttr(docPr, "title", string.IsNullOrEmpty(l.Title) ? null : l.Title);
            }
        }
    }

    private static string PicAttr(OpenXmlElement el, string name) =>
        el?.GetAttributes().FirstOrDefault(a => a.LocalName == name && string.IsNullOrEmpty(a.NamespaceUri)).Value;

    /// <summary>Sets (or removes, value null) an unqualified attribute.</summary>
    private static void PicSetAttr(OpenXmlElement el, string name, string value)
    {
        if (value == null)
        {
            if (PicAttr(el, name) != null) el.RemoveAttribute(name, "");
        }
        else el.SetAttribute(new OpenXmlAttribute(name, "", value));
    }

    /// <summary>wp:inline -> wp:anchor in place (children kept, schema order). Returns the new element.</summary>
    private static OpenXmlElement ToAnchor(OpenXmlElement inline, PictureLayoutInfo l)
    {
        static string B(bool v) => v ? "1" : "0";
        var anchor = new DW.Anchor();
        // Attribute order as Word writes it.
        PicSetAttr(anchor, "distT", l.DistT.ToString(CultureInfo.InvariantCulture));
        PicSetAttr(anchor, "distB", l.DistB.ToString(CultureInfo.InvariantCulture));
        PicSetAttr(anchor, "distL", l.DistL.ToString(CultureInfo.InvariantCulture));
        PicSetAttr(anchor, "distR", l.DistR.ToString(CultureInfo.InvariantCulture));
        PicSetAttr(anchor, "simplePos", "0");
        PicSetAttr(anchor, "relativeHeight", l.RelativeHeight.ToString(CultureInfo.InvariantCulture));
        PicSetAttr(anchor, "behindDoc", B(l.Wrap == PictureWrap.BehindText));
        PicSetAttr(anchor, "locked", B(l.Locked));
        PicSetAttr(anchor, "layoutInCell", B(l.LayoutInCell));
        PicSetAttr(anchor, "allowOverlap", B(l.AllowOverlap));
        foreach (var a in inline.GetAttributes().Where(a => !string.IsNullOrEmpty(a.NamespaceUri))) anchor.SetAttribute(a); // wp14:anchorId / editId
        foreach (var ns in inline.NamespaceDeclarations) anchor.AddNamespaceDeclaration(ns.Key, ns.Value);

        anchor.Append(new DW.SimplePosition { X = 0L, Y = 0L });
        anchor.Append(Position("positionH", l.HRelative, l.HAlign, l.HOffset));
        anchor.Append(Position("positionV", l.VRelative, l.VAlign, l.VOffset));
        var kids = inline.ChildElements.ToList();
        foreach (var k in kids) k.Remove();
        void Move(string name) { foreach (var k in kids.Where(k => k.LocalName == name)) anchor.Append(k); }
        Move("extent");
        Move("effectExtent");
        anchor.Append(WrapElement(l));
        Move("docPr");
        Move("cNvGraphicFramePr");
        Move("graphic");
        foreach (var k in kids.Where(k => k.Parent == null && k.LocalName is not ("extent" or "effectExtent" or "docPr" or "cNvGraphicFramePr" or "graphic")))
            anchor.Append(k);
        inline.InsertAfterSelf(anchor);
        inline.Remove();
        return anchor;
    }

    /// <summary>wp:anchor -> wp:inline in place (position, wrap and sizeRel children dropped).</summary>
    private static OpenXmlElement ToInline(OpenXmlElement anchor)
    {
        var inline = new DW.Inline();
        foreach (var name in new[] { "distT", "distB", "distL", "distR" })
            PicSetAttr(inline, name, PicAttr(anchor, name) ?? "0");
        foreach (var a in anchor.GetAttributes().Where(a => !string.IsNullOrEmpty(a.NamespaceUri))) inline.SetAttribute(a);
        foreach (var ns in anchor.NamespaceDeclarations) inline.AddNamespaceDeclaration(ns.Key, ns.Value);
        var kids = anchor.ChildElements.ToList();
        foreach (var k in kids) k.Remove();
        foreach (var name in new[] { "extent", "effectExtent", "docPr", "cNvGraphicFramePr", "graphic" })
            foreach (var k in kids.Where(k => k.LocalName == name)) inline.Append(k);
        anchor.InsertAfterSelf(inline);
        anchor.Remove();
        return inline;
    }

    private static OpenXmlElement Position(string name, string relativeFrom, string align, long offset)
    {
        OpenXmlCompositeElement pos = name == "positionH" ? new DW.HorizontalPosition() : new DW.VerticalPosition();
        PicSetAttr(pos, "relativeFrom", relativeFrom);
        if (align != null)
            pos.Append(name == "positionH" ? new DW.HorizontalAlignment(align) : new DW.VerticalAlignment(align));
        else
            pos.Append(new DW.PositionOffset(offset.ToString(CultureInfo.InvariantCulture)));
        return pos;
    }

    private static void ReplacePosition(OpenXmlElement frame, string name, string relativeFrom, string align, long offset)
    {
        var fresh = Position(name, relativeFrom, align, offset);
        var old = frame.Elements().FirstOrDefault(e => e.LocalName == name);
        if (old != null)
        {
            old.InsertAfterSelf(fresh);
            old.Remove();
            return;
        }
        // Missing (unusual): positionH goes after simplePos, positionV after positionH.
        var after = frame.Elements().LastOrDefault(e => e.LocalName is "simplePos" || name == "positionV" && e.LocalName == "positionH");
        if (after != null) after.InsertAfterSelf(fresh);
        else frame.InsertAt(fresh, 0);
    }

    private static OpenXmlElement WrapElement(PictureLayoutInfo l)
    {
        static DW.WrapPolygon Polygon() => new(
            new DW.StartPoint { X = 0L, Y = 0L }, new DW.LineTo { X = 0L, Y = 21600L }, new DW.LineTo { X = 21600L, Y = 21600L },
            new DW.LineTo { X = 21600L, Y = 0L }, new DW.LineTo { X = 0L, Y = 0L }) { Edited = false };
        var side = l.WrapText is "bothSides" or "left" or "right" or "largest" ? l.WrapText : "bothSides";
        OpenXmlElement wrap = l.Wrap switch
        {
            PictureWrap.Square => new DW.WrapSquare(),
            PictureWrap.Tight => new DW.WrapTight(Polygon()),
            PictureWrap.Through => new DW.WrapThrough(Polygon()),
            PictureWrap.TopAndBottom => new DW.WrapTopBottom(),
            _ => new DW.WrapNone(),
        };
        if (l.Wrap is PictureWrap.Square or PictureWrap.Tight or PictureWrap.Through) PicSetAttr(wrap, "wrapText", side);
        return wrap;
    }

    private static void ReplaceWrap(OpenXmlElement frame, PictureLayoutInfo l)
    {
        var fresh = WrapElement(l);
        var old = frame.Elements().FirstOrDefault(e => e.LocalName.StartsWith("wrap", StringComparison.Ordinal));
        if (old != null)
        {
            // Keep a polygon the user edited in Word when switching between Tight and Through.
            if (old.LocalName is "wrapTight" or "wrapThrough" && fresh is DW.WrapTight or DW.WrapThrough
                && old.Elements().FirstOrDefault(e => e.LocalName == "wrapPolygon") is OpenXmlElement poly)
            {
                fresh.RemoveAllChildren();
                fresh.AppendChild(poly.CloneNode(true));
            }
            old.InsertAfterSelf(fresh);
            old.Remove();
            return;
        }
        var after = frame.Elements().LastOrDefault(e => e.LocalName is "extent" or "effectExtent");
        if (after != null) after.InsertAfterSelf(fresh);
        else frame.Append(fresh);
    }
}
