# Builds complex.docx: a document full of features OpenPage does not model, used by the
# Phase 2 "don't lose anything on save" round-trip check (Validator compare).
# Requires python-docx >= 1.2 (for comments). Run from the tests folder:
#   python make_complex.py
# shape.emf is a small metafile generated once with System.Drawing (see run-tests.ps1 / README notes).
import os
import docx
from docx.enum.section import WD_ORIENT, WD_SECTION
from docx.enum.style import WD_STYLE_TYPE
from docx.opc.constants import CONTENT_TYPE as CT, RELATIONSHIP_TYPE as RT
from docx.opc.packuri import PackURI
from docx.opc.part import Part, XmlPart
from docx.oxml import parse_xml
from docx.shared import Pt, Inches, RGBColor
from docx.text.paragraph import Paragraph

HERE = os.path.dirname(os.path.abspath(__file__))
NS = {
    "w": "http://schemas.openxmlformats.org/wordprocessingml/2006/main",
    "r": "http://schemas.openxmlformats.org/officeDocument/2006/relationships",
    "wp": "http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing",
    "a": "http://schemas.openxmlformats.org/drawingml/2006/main",
    "pic": "http://schemas.openxmlformats.org/drawingml/2006/picture",
    "m": "http://schemas.openxmlformats.org/officeDocument/2006/math",
    "mc": "http://schemas.openxmlformats.org/markup-compatibility/2006",
    "wps": "http://schemas.microsoft.com/office/word/2010/wordprocessingShape",
    "v": "urn:schemas-microsoft-com:vml",
    "o": "urn:schemas-microsoft-com:office:office",
    "w10": "urn:schemas-microsoft-com:office:word",
}
DECL = " ".join(f'xmlns:{k}="{v}"' for k, v in NS.items())


def X(xml):
    """Parse an XML fragment whose root element gets every namespace above declared."""
    head, sep, rest = xml.partition(">")
    if head.endswith("/"):
        return parse_xml(f"{head[:-1]} {DECL}/>{rest}")
    return parse_xml(f"{head} {DECL}>{rest}")


d = docx.Document()
body = d.element.body


def add(xml):
    el = X(xml)
    body.sectPr.addprevious(el)
    return el


def para(xml):
    return Paragraph(add(xml), d._body)


def t(text):
    return f'<w:r><w:t xml:space="preserve">{text}</w:t></w:r>'


# ---------- styles ----------
q = d.styles.add_style("MyQuote", WD_STYLE_TYPE.PARAGRAPH)
q.base_style = d.styles["Normal"]
q.font.italic = True
q.paragraph_format.left_indent = Inches(0.5)
q.paragraph_format.right_indent = Inches(0.5)
_ppr = q.element.get_or_add_pPr()
_ppr.insert_element_before(X('<w:shd w:val="clear" w:color="auto" w:fill="EDEDED"/>'), "w:tabs", "w:suppressAutoHyphens", "w:spacing", "w:ind", "w:jc", "w:outlineLvl", "w:rPr")
h = d.styles.add_style("Highlighted Term", WD_STYLE_TYPE.CHARACTER)
h.font.bold = True
h.font.color.rgb = RGBColor(0xC0, 0x50, 0x4D)

# ---------- header / footer (section 1, different first page) ----------
sec = d.sections[0]
sec.different_first_page_header_footer = True
sec.first_page_header.paragraphs[0].text = "First page header - OpenPage complex test"
sec.header.paragraphs[0].text = "Running header - Company Confidential"
fp = sec.footer.paragraphs[0]
fp._p.append(X(t("Page ")))
fp._p.append(X('<w:r><w:fldChar w:fldCharType="begin"/></w:r>'))
fp._p.append(X('<w:r><w:instrText xml:space="preserve"> PAGE </w:instrText></w:r>'))
fp._p.append(X('<w:r><w:fldChar w:fldCharType="separate"/></w:r>'))
fp._p.append(X('<w:r><w:rPr><w:noProof/></w:rPr><w:t>1</w:t></w:r>'))
fp._p.append(X('<w:r><w:fldChar w:fldCharType="end"/></w:r>'))
fp._p.append(X(t(" of ")))
fp._p.append(X('<w:fldSimple w:instr=" NUMPAGES "><w:r><w:t>2</w:t></w:r></w:fldSimple>'))
sec.first_page_footer.paragraphs[0].text = "First page footer"

# ---------- footnotes / endnotes parts ----------
SEP = ('<w:{k} w:type="separator" w:id="-1"><w:p><w:pPr><w:spacing w:after="0" w:line="240" w:lineRule="auto"/></w:pPr>'
       '<w:r><w:separator/></w:r></w:p></w:{k}>'
       '<w:{k} w:type="continuationSeparator" w:id="0"><w:p><w:pPr><w:spacing w:after="0" w:line="240" w:lineRule="auto"/></w:pPr>'
       '<w:r><w:continuationSeparator/></w:r></w:p></w:{k}>')


def note(kind, nid, text):
    return (f'<w:{kind} w:id="{nid}"><w:p><w:r><w:rPr><w:vertAlign w:val="superscript"/></w:rPr><w:{kind}Ref/></w:r>'
            f'<w:r><w:t xml:space="preserve"> {text}</w:t></w:r></w:p></w:{kind}>')


fn_xml = (f'<w:footnotes {DECL}>' + SEP.format(k="footnote") + note("footnote", 1, "First footnote text.")
          + note("footnote", 2, "Second footnote, with more detail.") + "</w:footnotes>")
en_xml = (f'<w:endnotes {DECL}>' + SEP.format(k="endnote") + note("endnote", 1, "The only endnote.") + "</w:endnotes>")
pkg = d.part.package
fn_part = XmlPart(PackURI("/word/footnotes.xml"), CT.WML_FOOTNOTES, parse_xml(fn_xml), pkg)
en_part = XmlPart(PackURI("/word/endnotes.xml"), CT.WML_ENDNOTES, parse_xml(en_xml), pkg)
d.part.relate_to(fn_part, RT.FOOTNOTES)
d.part.relate_to(en_part, RT.ENDNOTES)

# ---------- images ----------
png_rid, _ = d.part.get_or_add_image(os.path.join(HERE, "pic.png"))
with open(os.path.join(HERE, "shape.emf"), "rb") as f:
    emf_part = Part(PackURI("/word/media/shape1.emf"), "image/x-emf", f.read(), pkg)
emf_rid = d.part.relate_to(emf_part, RT.IMAGE)


def pic_graphic(rid, pid, name, cx, cy):
    return (f'<a:graphic><a:graphicData uri="http://schemas.openxmlformats.org/drawingml/2006/picture"><pic:pic>'
            f'<pic:nvPicPr><pic:cNvPr id="{pid}" name="{name}"/><pic:cNvPicPr/></pic:nvPicPr>'
            f'<pic:blipFill><a:blip r:embed="{rid}"/><a:stretch><a:fillRect/></a:stretch></pic:blipFill>'
            f'<pic:spPr><a:xfrm><a:off x="0" y="0"/><a:ext cx="{cx}" cy="{cy}"/></a:xfrm><a:prstGeom prst="rect"><a:avLst/></a:prstGeom></pic:spPr>'
            f'</pic:pic></a:graphicData></a:graphic>')


def inline_pic(rid, pid, name, cx, cy):
    return (f'<w:r><w:drawing><wp:inline distT="0" distB="0" distL="0" distR="0"><wp:extent cx="{cx}" cy="{cy}"/>'
            f'<wp:effectExtent l="0" t="0" r="0" b="0"/><wp:docPr id="{pid}" name="{name}"/>'
            f'<wp:cNvGraphicFramePr><a:graphicFrameLocks noChangeAspect="1"/></wp:cNvGraphicFramePr>'
            + pic_graphic(rid, pid, name, cx, cy) + '</wp:inline></w:drawing></w:r>')


def anchor_open(pid, name, x, cx, cy, z):
    return (f'<wp:anchor distT="0" distB="0" distL="114300" distR="114300" simplePos="0" relativeHeight="{z}" behindDoc="0" '
            f'locked="0" layoutInCell="1" allowOverlap="1"><wp:simplePos x="0" y="0"/>'
            f'<wp:positionH relativeFrom="column"><wp:posOffset>{x}</wp:posOffset></wp:positionH>'
            f'<wp:positionV relativeFrom="paragraph"><wp:posOffset>0</wp:posOffset></wp:positionV>'
            f'<wp:extent cx="{cx}" cy="{cy}"/><wp:effectExtent l="0" t="0" r="0" b="0"/><wp:wrapSquare wrapText="bothSides"/>'
            f'<wp:docPr id="{pid}" name="{name}"/><wp:cNvGraphicFramePr/>')


# ---------- body ----------
d.add_paragraph("OpenPage Complex Round-trip Document", style="Title")

# TOC complex field with two result paragraphs (hyperlinks to heading bookmarks)
add('<w:p><w:r><w:fldChar w:fldCharType="begin"/></w:r>'
    '<w:r><w:instrText xml:space="preserve"> TOC \\o "1-3" \\h \\z \\u </w:instrText></w:r>'
    '<w:r><w:fldChar w:fldCharType="separate"/></w:r>'
    '<w:hyperlink w:anchor="_Toc0001" w:history="1">' + t("1 Introduction") + '<w:r><w:tab/></w:r>' + t("1") + '</w:hyperlink></w:p>')
add('<w:p><w:pPr><w:ind w:left="220"/></w:pPr><w:hyperlink w:anchor="_Toc0002" w:history="1">' + t("1.1 Details")
    + '<w:r><w:tab/></w:r>' + t("1") + '</w:hyperlink><w:r><w:fldChar w:fldCharType="end"/></w:r></w:p>')

add('<w:p><w:pPr><w:pStyle w:val="Heading1"/></w:pPr><w:bookmarkStart w:id="1" w:name="_Toc0001"/>'
    + t("Introduction") + '<w:bookmarkEnd w:id="1"/></w:p>')

# comments (python-docx builds commentRangeStart/End, commentReference and comments.xml)
p = d.add_paragraph()
r1 = p.add_run("This sentence carries the first comment.")
p.add_run(" Some plain text in between. ")
r2 = p.add_run("And this one the second comment.")
d.add_comment(r1, text="Please double-check this claim.", author="Reviewer One", initials="R1")
d.add_comment(r2, text="Second remark about wording.", author="Reviewer Two", initials="R2")

# footnotes + endnote references
add('<w:p>' + t("Footnotes are important") + '<w:r><w:rPr><w:vertAlign w:val="superscript"/></w:rPr><w:footnoteReference w:id="1"/></w:r>'
    + t(" and so is a second one") + '<w:r><w:rPr><w:vertAlign w:val="superscript"/></w:rPr><w:footnoteReference w:id="2"/></w:r>'
    + t(", plus an endnote") + '<w:r><w:rPr><w:vertAlign w:val="superscript"/></w:rPr><w:endnoteReference w:id="1"/></w:r>' + t(".") + '</w:p>')

add('<w:p><w:pPr><w:pStyle w:val="Heading2"/></w:pPr><w:bookmarkStart w:id="2" w:name="_Toc0002"/>'
    + t("Details") + '<w:bookmarkEnd w:id="2"/></w:p>')

# bookmark spanning text across two paragraphs, a point bookmark, internal hyperlink + fldSimple
add('<w:p>' + t("Start of the glossary range: ") + '<w:bookmarkStart w:id="3" w:name="Glossary"/>'
    + t("Term A means something.") + '<w:bookmarkStart w:id="4" w:name="PointMark"/><w:bookmarkEnd w:id="4"/></w:p>')
add('<w:p>' + t("Term B means something else.") + '<w:bookmarkEnd w:id="3"/>' + t(" (end of range)") + '</w:p>')
add('<w:p>' + t("See the ") + '<w:hyperlink w:anchor="Glossary" w:history="1"><w:r><w:rPr><w:color w:val="0563C1" w:themeColor="hyperlink"/>'
    '<w:u w:val="single"/></w:rPr><w:t>glossary</w:t></w:r></w:hyperlink>' + t(". This document has ")
    + '<w:fldSimple w:instr=" NUMPAGES \\* MERGEFORMAT "><w:r><w:t>2</w:t></w:r></w:fldSimple>' + t(" pages, printed ")
    + '<w:fldSimple w:instr=" DATE \\@ &quot;yyyy-MM-dd&quot; "><w:r><w:t>2026-10-04</w:t></w:r></w:fldSimple>' + t(".") + '</w:p>')

add('<w:p><w:pPr><w:pStyle w:val="Heading3"/></w:pPr>' + t("Styles and theme") + '</w:p>')
add('<w:p><w:pPr><w:pStyle w:val="MyQuote"/></w:pPr>' + t("A quotation in the custom MyQuote style.") + '</w:p>')
add('<w:p>' + t("Normal text with a ") + '<w:r><w:rPr><w:rStyle w:val="HighlightedTerm"/></w:rPr><w:t>highlighted term</w:t></w:r>'
    + t(", ") + '<w:r><w:rPr><w:color w:val="4F81BD" w:themeColor="accent1"/></w:rPr><w:t>accent1 theme colour</w:t></w:r>'
    + t(" and ") + '<w:r><w:rPr><w:rFonts w:asciiTheme="majorHAnsi" w:hAnsiTheme="majorHAnsi"/><w:color w:val="943634" w:themeColor="accent2" w:themeShade="BF"/></w:rPr>'
    '<w:t>major theme font</w:t></w:r>' + t(".") + '</w:p>')

# lists (bullets + numbers, nested)
bul = d.styles["List Bullet"].element.xpath(".//w:numId/@w:val")[0]
num = d.styles["List Number"].element.xpath(".//w:numId/@w:val")[0]
for style, nid, lvl, text in [("ListBullet", bul, 0, "Bullet one"), ("ListBullet", bul, 1, "Nested bullet"),
                              ("ListBullet", bul, 0, "Bullet two"), ("ListNumber", num, 0, "Step one"),
                              ("ListNumber", num, 1, "Sub-step a"), ("ListNumber", num, 0, "Step two")]:
    add(f'<w:p><w:pPr><w:pStyle w:val="{style}"/><w:numPr><w:ilvl w:val="{lvl}"/><w:numId w:val="{nid}"/></w:numPr></w:pPr>' + t(text) + '</w:p>')

# tracked changes
add('<w:p>' + t("Tracked: ")
    + '<w:ins w:id="101" w:author="Editor" w:date="2026-01-01T00:00:00Z">' + t("inserted words ") + '</w:ins>'
    + '<w:del w:id="102" w:author="Editor" w:date="2026-01-01T00:00:00Z"><w:r><w:delText xml:space="preserve">deleted words </w:delText></w:r></w:del>'
    + t("end.") + '</w:p>')

# equations
add('<w:p>' + t("Inline equation ") + '<m:oMath><m:r><m:t>E=m</m:t></m:r><m:sSup><m:e><m:r><m:t>c</m:t></m:r></m:e>'
    '<m:sup><m:r><m:t>2</m:t></m:r></m:sup></m:sSup></m:oMath>' + t(" in a sentence.") + '</w:p>')
add('<w:p><m:oMathPara><m:oMath><m:r><m:t>x=</m:t></m:r><m:f><m:num><m:r><m:t>-b±</m:t></m:r><m:rad><m:radPr><m:degHide m:val="1"/></m:radPr>'
    '<m:deg/><m:e><m:r><m:t>D</m:t></m:r></m:e></m:rad></m:num><m:den><m:r><m:t>2a</m:t></m:r></m:den></m:f></m:oMath></m:oMathPara></w:p>')

# text box (wps + VML fallback) and a simple shape
add('<w:p>' + t("A text box floats here. ") + '<w:r><mc:AlternateContent><mc:Choice Requires="wps"><w:drawing>'
    + anchor_open(20, "Text Box 20", 3200400, 1828800, 685800, 251659264)
    + '<a:graphic><a:graphicData uri="http://schemas.microsoft.com/office/word/2010/wordprocessingShape"><wps:wsp><wps:cNvSpPr txBox="1"/>'
    '<wps:spPr><a:xfrm><a:off x="0" y="0"/><a:ext cx="1828800" cy="685800"/></a:xfrm><a:prstGeom prst="rect"><a:avLst/></a:prstGeom>'
    '<a:solidFill><a:schemeClr val="lt1"/></a:solidFill><a:ln w="6350"><a:solidFill><a:prstClr val="black"/></a:solidFill></a:ln></wps:spPr>'
    '<wps:txbx><w:txbxContent><w:p><w:r><w:t>Text box content</w:t></w:r></w:p></w:txbxContent></wps:txbx>'
    '<wps:bodyPr rot="0" vert="horz" wrap="square" lIns="91440" tIns="45720" rIns="91440" bIns="45720" anchor="t" anchorCtr="0"><a:noAutofit/></wps:bodyPr>'
    '</wps:wsp></a:graphicData></a:graphic></wp:anchor></w:drawing></mc:Choice><mc:Fallback><w:pict>'
    '<v:shapetype id="_x0000_t202" coordsize="21600,21600" o:spt="202" path="m,l,21600r21600,l21600,xe"><v:stroke joinstyle="miter"/>'
    '<v:path gradientshapeok="t" o:connecttype="rect"/></v:shapetype>'
    '<v:shape id="Text Box 20" o:spid="_x0000_s1026" type="#_x0000_t202" style="position:absolute;margin-left:252pt;margin-top:0;'
    'width:144pt;height:54pt;z-index:251659264" fillcolor="white" strokeweight=".5pt"><v:textbox>'
    '<w:txbxContent><w:p><w:r><w:t>Text box content</w:t></w:r></w:p></w:txbxContent></v:textbox><w10:wrap type="square"/></v:shape>'
    '</w:pict></mc:Fallback></mc:AlternateContent></w:r>'
    + t("And a shape: ") + '<w:r><mc:AlternateContent><mc:Choice Requires="wps"><w:drawing>'
    '<wp:inline distT="0" distB="0" distL="0" distR="0"><wp:extent cx="457200" cy="457200"/><wp:effectExtent l="0" t="0" r="0" b="0"/>'
    '<wp:docPr id="21" name="Oval 21"/><wp:cNvGraphicFramePr/><a:graphic><a:graphicData uri="http://schemas.microsoft.com/office/word/2010/wordprocessingShape">'
    '<wps:wsp><wps:cNvSpPr/><wps:spPr><a:xfrm><a:off x="0" y="0"/><a:ext cx="457200" cy="457200"/></a:xfrm><a:prstGeom prst="ellipse"><a:avLst/></a:prstGeom>'
    '<a:solidFill><a:schemeClr val="accent1"/></a:solidFill></wps:spPr><wps:bodyPr rot="0" vert="horz" anchor="ctr"/></wps:wsp>'
    '</a:graphicData></a:graphic></wp:inline></w:drawing></mc:Choice><mc:Fallback><w:pict>'
    '<v:oval id="Oval 21" o:spid="_x0000_s1027" style="width:36pt;height:36pt" fillcolor="#4f81bd"/></w:pict></mc:Fallback></mc:AlternateContent></w:r></w:p>')

# table: built-in style, tblLook firstRow, gridSpan, vMerge, shaded cell
def tc(text, w=2880, extra=""):
    return f'<w:tc><w:tcPr><w:tcW w:w="{w}" w:type="dxa"/>{extra}</w:tcPr><w:p>{t(text) if text else ""}</w:p></w:tc>'


add('<w:tbl><w:tblPr><w:tblStyle w:val="LightGrid-Accent1"/><w:tblW w:w="0" w:type="auto"/>'
    '<w:tblLook w:val="04A0" w:firstRow="1" w:lastRow="0" w:firstColumn="1" w:lastColumn="0" w:noHBand="0" w:noVBand="1"/></w:tblPr>'
    '<w:tblGrid><w:gridCol w:w="2880"/><w:gridCol w:w="2880"/><w:gridCol w:w="2880"/></w:tblGrid>'
    '<w:tr>' + tc("Header A") + tc("Header B") + tc("Header C") + '</w:tr>'
    '<w:tr>' + tc("Spans two columns", 5760, '<w:gridSpan w:val="2"/>') + tc("C2") + '</w:tr>'
    '<w:tr>' + tc("Merged vertically", 2880, '<w:vMerge w:val="restart"/>') + tc("B3") + tc("Shaded", 2880, '<w:shd w:val="clear" w:color="auto" w:fill="FFC000"/>') + '</w:tr>'
    '<w:tr>' + tc("", 2880, '<w:vMerge/>') + tc("B4") + tc("C4") + '</w:tr></w:tbl>')

# pictures: inline EMF, inline PNG, anchored PNG
add('<w:p>' + t("EMF picture: ") + inline_pic(emf_rid, 30, "shape1.emf", 1828800, 914400) + t(" PNG picture: ")
    + inline_pic(png_rid, 31, "pic.png", 914400, 914400) + '</w:p>')
add('<w:p>' + t("A floating picture is anchored to this paragraph and text wraps around it. ")
    + '<w:r><w:drawing>' + anchor_open(32, "Floating pic", 4114800, 914400, 914400, 251660288)
    + pic_graphic(png_rid, 32, "Floating pic", 914400, 914400) + '</wp:anchor></w:drawing></w:r>' + t("More text after the anchor.") + '</w:p>')

# paragraph border + shading, custom tab stops, unmodelled paragraph/run properties
add('<w:p><w:pPr><w:pBdr><w:top w:val="single" w:sz="8" w:space="1" w:color="4F81BD"/><w:left w:val="single" w:sz="8" w:space="4" w:color="4F81BD"/>'
    '<w:bottom w:val="double" w:sz="6" w:space="1" w:color="4F81BD"/><w:right w:val="single" w:sz="8" w:space="4" w:color="4F81BD"/></w:pBdr>'
    '<w:shd w:val="clear" w:color="auto" w:fill="DBE5F1"/></w:pPr>' + t("A bordered and shaded paragraph.") + '</w:p>')
add('<w:p><w:pPr><w:tabs><w:tab w:val="left" w:pos="2160"/><w:tab w:val="center" w:pos="4680"/><w:tab w:val="right" w:leader="dot" w:pos="9000"/></w:tabs></w:pPr>'
    + t("Left") + '<w:r><w:tab/></w:r>' + t("Center") + '<w:r><w:tab/></w:r>' + t("Right") + '</w:p>')
add('<w:p><w:pPr><w:keepNext/><w:keepLines/><w:widowControl w:val="0"/></w:pPr>'
    + '<w:r><w:rPr><w:caps/><w:lang w:val="en-GB"/></w:rPr><w:t xml:space="preserve">All caps British. </w:t></w:r>'
    + '<w:r><w:rPr><w:smallCaps/><w:spacing w:val="20"/><w:lang w:val="fr-FR"/></w:rPr><w:t xml:space="preserve">Petites capitales espacées. </w:t></w:r>'
    + '<w:r><w:rPr><w:spacing w:val="-10"/><w:lang w:val="de-DE" w:eastAsia="ja-JP"/></w:rPr><w:t>Condensed German text.</w:t></w:r></w:p>')

# section break: second section is landscape
d.add_section(WD_SECTION.NEW_PAGE)
s2 = d.sections[1]
s2.orientation = WD_ORIENT.LANDSCAPE
s2.page_width, s2.page_height = s2.page_height, s2.page_width
d.add_paragraph("Landscape section", style="Heading 1")
d.add_paragraph("This second section is landscape and inherits the header and footer from section one.")

d.core_properties.title = "OpenPage complex test"
d.core_properties.author = "OpenPage tests"
d.save(os.path.join(HERE, "complex.docx"))
print("wrote complex.docx")
