# Builds shapes.docx: DrawingML shapes and text boxes as Word writes them (ECMA-376 wps:wsp in wp:anchor / wp:inline),
# for the Insert > Shapes self-test (MainWindow.ShapesTest.cs):
#   - a rectangle styled only through wps:style references (theme colors: accent1 fill, accent1 shade 50% outline, lt1 text)
#   - a rounded rectangle with an adjust value, explicit fill/outline/dash, bold colored text, square wrapping
#   - an in-line text box (txBox="1") with two paragraphs, top-anchored, inside mc:AlternateContent with a VML fallback
#   - a right arrow behind the text, theme color with lumMod, rotated 30 degrees
#   - a straight connector with an arrow head, flipped horizontally
#   - a 5-point star with a gradient fill and an outer shadow
#   - a rounded-rectangle callout (three adjust values) with bottom-anchored centered text
#   - a freeform (a:custGeom)
#   - a group of two shapes (wpg:wgp) and a preset OpenPage doesn't draw (gear6): both kept untouched
# Every shape's wp:docPr descr names it; the self-test finds them by it.
# Run from the tests folder:  python make_shapes.py
import os
import docx
from docx.oxml import parse_xml

HERE = os.path.dirname(os.path.abspath(__file__))
NS = {
    "w": "http://schemas.openxmlformats.org/wordprocessingml/2006/main",
    "r": "http://schemas.openxmlformats.org/officeDocument/2006/relationships",
    "wp": "http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing",
    "a": "http://schemas.openxmlformats.org/drawingml/2006/main",
    "mc": "http://schemas.openxmlformats.org/markup-compatibility/2006",
    "wps": "http://schemas.microsoft.com/office/word/2010/wordprocessingShape",
    "wpg": "http://schemas.microsoft.com/office/word/2010/wordprocessingGroup",
    "v": "urn:schemas-microsoft-com:vml",
    "o": "urn:schemas-microsoft-com:office:office",
    "w10": "urn:schemas-microsoft-com:office:word",
}
DECL = " ".join(f'xmlns:{k}="{v}"' for k, v in NS.items())
EMU = 914400
WPS_URI = "http://schemas.microsoft.com/office/word/2010/wordprocessingShape"
WPG_URI = "http://schemas.microsoft.com/office/word/2010/wordprocessingGroup"
FILLER = ("The committee reviewed the quarterly figures and drafted recommendations for the coming year, "
          "noting that the regional offices had exceeded their targets while the central services held steady. ")
STYLE = ('<wps:style><a:lnRef idx="2"><a:schemeClr val="accent1"><a:shade val="50000"/></a:schemeClr></a:lnRef>'
         '<a:fillRef idx="1"><a:schemeClr val="accent1"/></a:fillRef><a:effectRef idx="0"><a:schemeClr val="accent1"/></a:effectRef>'
         '<a:fontRef idx="minor"><a:schemeClr val="lt1"/></a:fontRef></wps:style>')

next_id = [200]


def new_id():
    next_id[0] += 1
    return next_id[0]


def pos(axis, rel, offset=None, align=None):
    tag = "positionH" if axis == "h" else "positionV"
    inner = f"<wp:align>{align}</wp:align>" if align else f"<wp:posOffset>{offset}</wp:posOffset>"
    return f'<wp:{tag} relativeFrom="{rel}">{inner}</wp:{tag}>'


def txbx(paras, anchor="ctr"):
    body = "".join(paras)
    return f"<wps:txbx><w:txbxContent>{body}</w:txbxContent></wps:txbx>"


def para(text, jc=None, bold=False, color=None, size=None):
    ppr = f'<w:pPr><w:jc w:val="{jc}"/></w:pPr>' if jc else ""
    rpr = ""
    if bold or color or size:
        rpr = "<w:rPr>" + ("<w:b/>" if bold else "") + (f'<w:color w:val="{color}"/>' if color else "") + \
              (f'<w:sz w:val="{size}"/>' if size else "") + "</w:rPr>"
    return f'<w:p>{ppr}<w:r>{rpr}<w:t xml:space="preserve">{text}</w:t></w:r></w:p>'


def wsp(geom, sppr_rest="", text="", body='<wps:bodyPr rot="0" vert="horz" wrap="square" lIns="91440" tIns="45720" rIns="91440" bIns="45720" anchor="ctr" anchorCtr="0"/>',
        style=STYLE, cx=EMU, cy=EMU, xfrm="", txbox=False):
    cnv = '<wps:cNvSpPr txBox="1"/>' if txbox else "<wps:cNvSpPr/>"
    return (f'<wps:wsp>{cnv}<wps:spPr><a:xfrm{xfrm}><a:off x="0" y="0"/><a:ext cx="{cx}" cy="{cy}"/></a:xfrm>{geom}{sppr_rest}</wps:spPr>'
            f'{style}{text}{body}</wps:wsp>')


def prst(name, adj=None):
    gds = "".join(f'<a:gd name="{k}" fmla="val {v}"/>' for k, v in (adj or {}).items())
    return f'<a:prstGeom prst="{name}"><a:avLst>{gds}</a:avLst></a:prstGeom>'


def graphic(content, uri=WPS_URI):
    return f'<a:graphic><a:graphicData uri="{uri}">{content}</a:graphicData></a:graphic>'


def anchor(descr, wrap, h, v, cx, cy, z, content, behind=False):
    i = new_id()
    return (f'<wp:anchor distT="0" distB="0" distL="114300" distR="114300" simplePos="0" relativeHeight="{z}" behindDoc="{1 if behind else 0}" '
            f'locked="0" layoutInCell="1" allowOverlap="1"><wp:simplePos x="0" y="0"/>{h}{v}<wp:extent cx="{cx}" cy="{cy}"/>'
            f'<wp:effectExtent l="0" t="0" r="0" b="0"/>{wrap}<wp:docPr id="{i}" name="Shape {i}" descr="{descr}"/><wp:cNvGraphicFramePr/>'
            f'{content}</wp:anchor>')


def inline(descr, cx, cy, content):
    i = new_id()
    return (f'<wp:inline distT="0" distB="0" distL="0" distR="0"><wp:extent cx="{cx}" cy="{cy}"/><wp:effectExtent l="0" t="0" r="0" b="0"/>'
            f'<wp:docPr id="{i}" name="Shape {i}" descr="{descr}"/><wp:cNvGraphicFramePr/>{content}</wp:inline>')


def run(frame, fallback=None):
    drawing = f"<w:drawing>{frame}</w:drawing>"
    if fallback:
        drawing = (f'<mc:AlternateContent><mc:Choice Requires="wps">{drawing}</mc:Choice>'
                   f'<mc:Fallback><w:pict>{fallback}</w:pict></mc:Fallback></mc:AlternateContent>')
    return f"<w:r {DECL}>{drawing}</w:r>"


doc = docx.Document()
doc.add_heading("Shapes", 1)


def para_with(xml, text):
    p = doc.add_paragraph()
    p._p.append(parse_xml(xml))
    p.add_run(text)
    return p


NONE = "<wp:wrapNone/>"
SQUARE = '<wp:wrapSquare wrapText="bothSides"/>'

# 1. Theme-styled rectangle in front of the text (fill / line / text color come from wps:style).
para_with(run(anchor("Theme rectangle", NONE, pos("h", "column", int(4 * EMU)), pos("v", "paragraph", 0), int(1.5 * EMU), int(0.75 * EMU), 251660000,
                     graphic(wsp(prst("rect"), "", txbx([para("Theme rectangle", jc="center")]), cx=int(1.5 * EMU), cy=int(0.75 * EMU))))),
          "A rectangle styled by the theme floats in front of this text. " + FILLER * 2)

# 2. Rounded rectangle, explicit colors, dash, adjust value, square wrapping, bold red text.
rr = wsp(prst("roundRect", {"adj": 30000}),
         '<a:solidFill><a:srgbClr val="70AD47"/></a:solidFill><a:ln w="25400"><a:solidFill><a:srgbClr val="375623"/></a:solidFill><a:prstDash val="dash"/></a:ln>',
         txbx([para("Rounded", jc="center", bold=True, color="C00000", size=28)]), cx=int(1.6 * EMU), cy=int(0.9 * EMU))
para_with(run(anchor("Rounded", SQUARE, pos("h", "column", 0), pos("v", "paragraph", 0), int(1.6 * EMU), int(0.9 * EMU), 251660001, graphic(rr))),
          "Square wrapping around a rounded rectangle: " + FILLER * 3)

# 3. In-line text box (mc:AlternateContent with a VML fallback), two paragraphs, top anchor.
tb = wsp(prst("rect"), '<a:solidFill><a:schemeClr val="lt1"/></a:solidFill><a:ln w="6350"><a:solidFill><a:prstClr val="black"/></a:solidFill></a:ln>',
         txbx([para("Text box line one"), para("Second paragraph of the text box")]),
         body='<wps:bodyPr rot="0" vert="horz" wrap="square" lIns="91440" tIns="45720" rIns="91440" bIns="45720" anchor="t" anchorCtr="0"><a:noAutofit/></wps:bodyPr>',
         style="", cx=int(2.2 * EMU), cy=int(0.8 * EMU), txbox=True)
vml = ('<v:shape id="Text Box 3" o:spid="_x0000_s1030" type="#_x0000_t202" style="width:158.4pt;height:57.6pt" fillcolor="white" strokeweight=".5pt">'
       '<v:textbox><w:txbxContent><w:p><w:r><w:t>Text box line one</w:t></w:r></w:p><w:p><w:r><w:t>Second paragraph of the text box</w:t></w:r></w:p>'
       '</w:txbxContent></v:textbox></v:shape>')
para_with(run(inline("Text box", int(2.2 * EMU), int(0.8 * EMU), graphic(tb)), vml), " An in-line text box sits in this line.")

# 4. Right arrow behind the text: theme color with lumMod, rotated 30 degrees.
ar = wsp(prst("rightArrow", {"adj1": 40000, "adj2": 60000}),
         '<a:solidFill><a:schemeClr val="accent2"><a:lumMod val="75000"/></a:schemeClr></a:solidFill><a:ln><a:noFill/></a:ln>',
         cx=int(2 * EMU), cy=int(0.8 * EMU), xfrm=' rot="1800000"')
para_with(run(anchor("Arrow behind", NONE, pos("h", "margin", align="center"), pos("v", "paragraph", int(0.2 * EMU)), int(2 * EMU), int(0.8 * EMU),
                     251658000, graphic(ar), behind=True)),
          "Behind text: " + FILLER * 3)

doc.add_page_break()

# 5. Straight connector with an arrow head, flipped horizontally.
ln = wsp(prst("straightConnector1"), '<a:ln w="19050"><a:solidFill><a:srgbClr val="FF0000"/></a:solidFill><a:tailEnd type="triangle"/></a:ln>',
         body='<wps:bodyPr/>', cx=int(1.5 * EMU), cy=int(0.5 * EMU), xfrm=' flipH="1"')
para_with(run(anchor("Arrow line", NONE, pos("h", "page", int(1.2 * EMU)), pos("v", "page", int(1.4 * EMU)), int(1.5 * EMU), int(0.5 * EMU), 251660010, graphic(ln))),
          "A red arrow line positioned relative to the page. " + FILLER)

# 6. Star with a gradient fill and an outer shadow.
star = wsp(prst("star5"),
           '<a:gradFill rotWithShape="1"><a:gsLst><a:gs pos="0"><a:srgbClr val="FFC000"/></a:gs><a:gs pos="100000"><a:srgbClr val="C55A11"/></a:gs></a:gsLst>'
           '<a:lin ang="5400000" scaled="0"/></a:gradFill>'
           '<a:effectLst><a:outerShdw blurRad="50800" dist="38100" dir="2700000" algn="tl" rotWithShape="0"><a:prstClr val="black"><a:alpha val="40000"/></a:prstClr></a:outerShdw></a:effectLst>',
           cx=int(1.1 * EMU), cy=int(1.1 * EMU))
para_with(run(anchor("Star", NONE, pos("h", "margin", align="right"), pos("v", "paragraph", 0), int(1.1 * EMU), int(1.1 * EMU), 251660011, graphic(star))),
          "A star with a gradient and a shadow sits at the right margin. " + FILLER * 2)

# 7. Callout with three adjust values and bottom-anchored text.
co = wsp(prst("wedgeRoundRectCallout", {"adj1": -30000, "adj2": 80000, "adj3": 16667}), "",
         txbx([para("Callout text", jc="center")]),
         body='<wps:bodyPr rot="0" vert="horz" wrap="square" lIns="91440" tIns="45720" rIns="91440" bIns="45720" anchor="b" anchorCtr="0"/>',
         cx=int(1.8 * EMU), cy=int(0.7 * EMU))
para_with(run(anchor("Callout", NONE, pos("h", "column", int(1 * EMU)), pos("v", "paragraph", int(0.3 * EMU)), int(1.8 * EMU), int(0.7 * EMU), 251660012, graphic(co))),
          "A speech bubble points at this paragraph. " + FILLER * 2)

# 8. Freeform (custom geometry).
cust = ('<a:custGeom><a:avLst/><a:gdLst/><a:ahLst/><a:cxnLst/><a:rect l="l" t="t" r="r" b="b"/><a:pathLst><a:path w="100" h="100">'
        '<a:moveTo><a:pt x="0" y="100"/></a:moveTo><a:lnTo><a:pt x="50" y="0"/></a:lnTo><a:lnTo><a:pt x="100" y="100"/></a:lnTo>'
        '<a:lnTo><a:pt x="50" y="70"/></a:lnTo><a:close/></a:path></a:pathLst></a:custGeom>')
ff = wsp(cust, '<a:solidFill><a:srgbClr val="7030A0"/></a:solidFill>', cx=int(0.9 * EMU), cy=int(0.9 * EMU))
para_with(run(inline("Freeform", int(0.9 * EMU), int(0.9 * EMU), graphic(ff))), " A freeform drawn with a custom geometry.")

# 9. A group of two shapes (kept untouched) and a preset OpenPage doesn't draw (kept untouched).
grp = ('<wpg:wgp><wpg:cNvGrpSpPr/><wpg:grpSpPr><a:xfrm><a:off x="0" y="0"/><a:ext cx="1371600" cy="457200"/><a:chOff x="0" y="0"/><a:chExt cx="1371600" cy="457200"/></a:xfrm></wpg:grpSpPr>'
       '<wps:wsp><wps:cNvPr id="1" name="Group oval"/><wps:cNvSpPr/><wps:spPr><a:xfrm><a:off x="0" y="0"/><a:ext cx="457200" cy="457200"/></a:xfrm>' + prst("ellipse") +
       '</wps:spPr>' + STYLE + '<wps:bodyPr/></wps:wsp>'
       '<wps:wsp><wps:cNvPr id="2" name="Group square"/><wps:cNvSpPr/><wps:spPr><a:xfrm><a:off x="914400" y="0"/><a:ext cx="457200" cy="457200"/></a:xfrm>' + prst("rect") +
       '</wps:spPr>' + STYLE + '<wps:bodyPr/></wps:wsp></wpg:wgp>')
para_with(run(inline("Group", 1371600, 457200, graphic(grp, WPG_URI))), " A group of shapes. ")
gear = wsp(prst("gear6"), cx=int(0.6 * EMU), cy=int(0.6 * EMU))
para_with(run(inline("Gear", int(0.6 * EMU), int(0.6 * EMU), graphic(gear))), " A gear.")
doc.add_paragraph("The end.")

doc.save(os.path.join(HERE, "shapes.docx"))
print("shapes.docx written")
