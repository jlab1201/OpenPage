# Builds pictures.docx: pictures with every layout OpenPage shows (picture layout / arrange options):
# in line (with alt text), square left / right, tight, top and bottom, behind text, two overlapping in-front pictures
# with different relativeHeight (one positioned relative to the page, one to the margin), and a rotated + flipped picture.
# Every picture's alt text (wp:docPr descr) names it; the self-test (MainWindow.PictureLayout.cs) finds them by it.
# Run from the tests folder:  python make_pictures.py
import os
import docx
from docx.oxml import parse_xml
from docx.shared import Inches

HERE = os.path.dirname(os.path.abspath(__file__))
NS = {
    "w": "http://schemas.openxmlformats.org/wordprocessingml/2006/main",
    "r": "http://schemas.openxmlformats.org/officeDocument/2006/relationships",
    "wp": "http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing",
    "a": "http://schemas.openxmlformats.org/drawingml/2006/main",
    "pic": "http://schemas.openxmlformats.org/drawingml/2006/picture",
}
DECL = " ".join(f'xmlns:{k}="{v}"' for k, v in NS.items())
EMU = 914400

FILLER = ("The committee reviewed the quarterly figures and drafted recommendations for the coming year, "
          "noting that the regional offices had exceeded their targets while the central services held steady. ")

doc = docx.Document()
doc.add_heading("Picture layouts", 1)

# In line picture: python-docx writes wp:inline; its relationship is reused by the floating pictures below.
p = doc.add_paragraph("An in-line picture sits in the text like a character: ")
shape = p.add_run().add_picture(os.path.join(HERE, "pic.png"), width=Inches(1.25))
shape._inline.docPr.set("descr", "Inline picture")
rid = shape._inline.graphic.graphicData.pic.blipFill.blip.embed
p.add_run(" and the line continues after it.")

next_id = [100]


def graphic(name, cx, cy, xfrm_attrs=""):
    return (f'<a:graphic><a:graphicData uri="http://schemas.openxmlformats.org/drawingml/2006/picture"><pic:pic>'
            f'<pic:nvPicPr><pic:cNvPr id="0" name="{name}"/><pic:cNvPicPr/></pic:nvPicPr>'
            f'<pic:blipFill><a:blip r:embed="{rid}"/><a:stretch><a:fillRect/></a:stretch></pic:blipFill>'
            f'<pic:spPr><a:xfrm{xfrm_attrs}><a:off x="0" y="0"/><a:ext cx="{cx}" cy="{cy}"/></a:xfrm>'
            f'<a:prstGeom prst="rect"><a:avLst/></a:prstGeom></pic:spPr></pic:pic></a:graphicData></a:graphic>')


def anchor(descr, wrap, h, v, cx, cy, z, behind=False, xfrm_attrs=""):
    next_id[0] += 1
    i = next_id[0]
    return (f'<w:r {DECL}><w:drawing><wp:anchor distT="0" distB="0" distL="114300" distR="114300" simplePos="0" '
            f'relativeHeight="{z}" behindDoc="{1 if behind else 0}" locked="0" layoutInCell="1" allowOverlap="1">'
            f'<wp:simplePos x="0" y="0"/>{h}{v}<wp:extent cx="{cx}" cy="{cy}"/><wp:effectExtent l="0" t="0" r="0" b="0"/>'
            f'{wrap}<wp:docPr id="{i}" name="Picture {i}" descr="{descr}"/><wp:cNvGraphicFramePr/>'
            f'{graphic("Picture " + str(i), cx, cy, xfrm_attrs)}</wp:anchor></w:drawing></w:r>')


def pos(axis, rel, offset=None, align=None):
    tag = "positionH" if axis == "h" else "positionV"
    inner = f"<wp:align>{align}</wp:align>" if align else f"<wp:posOffset>{offset}</wp:posOffset>"
    return f'<wp:{tag} relativeFrom="{rel}">{inner}</wp:{tag}>'


SQUARE = '<wp:wrapSquare wrapText="bothSides"/>'
TIGHT = ('<wp:wrapTight wrapText="bothSides"><wp:wrapPolygon edited="0"><wp:start x="0" y="0"/><wp:lineTo x="0" y="21600"/>'
         '<wp:lineTo x="21600" y="21600"/><wp:lineTo x="21600" y="0"/><wp:lineTo x="0" y="0"/></wp:wrapPolygon></wp:wrapTight>')


def para_with(xml, text):
    para = doc.add_paragraph()
    para._p.append(parse_xml(xml))
    para.add_run(text)
    return para


cx, cy = int(1.5 * EMU), int(0.75 * EMU)
para_with(anchor("Square left", SQUARE, pos("h", "column", 0), pos("v", "paragraph", 0), cx, cy, 251659264),
          "Square, left: " + FILLER * 3)
para_with(anchor("Square right", SQUARE, pos("h", "margin", align="right"), pos("v", "paragraph", 0), cx, cy, 251659265),
          "Square, right: " + FILLER * 3)
para_with(anchor("Tight", TIGHT, pos("h", "column", int(2.25 * EMU)), pos("v", "paragraph", 0), cx, cy, 251659266),
          "Tight, centered: " + FILLER * 3)
para_with(anchor("Top and bottom", "<wp:wrapTopAndBottom/>", pos("h", "margin", align="center"), pos("v", "paragraph", 0),
                 int(2 * EMU), int(1 * EMU), 251659267),
          "Top and bottom: " + FILLER * 2)
para_with(anchor("Behind text", "<wp:wrapNone/>", pos("h", "margin", int(0.5 * EMU)), pos("v", "paragraph", 0),
                 int(3 * EMU), int(1.5 * EMU), 251658240, behind=True),
          "Behind text: " + FILLER * 4)
doc.add_page_break()
# Two in-front pictures that overlap: the higher relativeHeight is drawn on top.
para_with(anchor("Front low", "<wp:wrapNone/>", pos("h", "page", EMU), pos("v", "margin", 2 * EMU), int(2 * EMU), EMU, 251660000),
          "In front of text (relative to the page and the margin): " + FILLER * 4)
para_with(anchor("Front high", "<wp:wrapNone/>", pos("h", "page", int(1.6 * EMU)), pos("v", "margin", int(2.4 * EMU)),
                 int(2 * EMU), EMU, 251661000),
          FILLER * 3)
para_with(anchor("Rotated", SQUARE, pos("h", "column", 0), pos("v", "paragraph", 0), cx, cy, 251659268,
                 xfrm_attrs=' rot="1800000" flipH="1"'),
          "Rotated 30 degrees and flipped: " + FILLER * 3)
doc.add_paragraph("The end.")

doc.save(os.path.join(HERE, "pictures.docx"))
print("pictures.docx written")
