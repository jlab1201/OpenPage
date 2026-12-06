"""Builds tests/styles.docx: the document's own styles and multilevel lists (Phase 5).

- custom paragraph styles in a based-on chain (MyBase <- MyBody <- MyQuote), all quick styles
- a custom character style (Highlighted), built-in character styles (Strong, Emphasis), a linked style pair
  (MyLinked / MyLinkedChar), a custom style to delete (Obsolete)
- a MyBody paragraph whose run has direct formatting (14 pt) that a style change must keep
- a multilevel "1. 1.1. 1.1.1." list, and a second list restarting it (w:lvlOverride/w:startOverride)
- heading numbering ("1 Heading 1, 1.1 Heading 2") linked through the Heading 1/2 styles' w:numPr
Run from the tests folder: python make_styles.py
"""
from docx import Document
from docx.oxml import parse_xml
from docx.oxml.ns import nsdecls, qn

W = nsdecls("w")

doc = Document()
styles = doc.styles.element


def add_style(xml):
    styles.append(parse_xml(xml))


add_style(f'<w:style {W} w:type="paragraph" w:customStyle="1" w:styleId="MyBase"><w:name w:val="My Base"/>'
          '<w:basedOn w:val="Normal"/><w:uiPriority w:val="40"/><w:qFormat/>'
          '<w:rPr><w:rFonts w:ascii="Georgia" w:hAnsi="Georgia"/><w:sz w:val="24"/><w:szCs w:val="24"/></w:rPr></w:style>')
add_style(f'<w:style {W} w:type="paragraph" w:customStyle="1" w:styleId="MyBody"><w:name w:val="My Body"/>'
          '<w:basedOn w:val="MyBase"/><w:next w:val="MyBody"/><w:uiPriority w:val="41"/><w:qFormat/>'
          '<w:pPr><w:spacing w:after="120"/></w:pPr><w:rPr><w:color w:val="1F4E79"/></w:rPr></w:style>')
add_style(f'<w:style {W} w:type="paragraph" w:customStyle="1" w:styleId="MyQuote"><w:name w:val="My Quote"/>'
          '<w:basedOn w:val="MyBody"/><w:uiPriority w:val="42"/><w:qFormat/>'
          '<w:pPr><w:ind w:left="720"/></w:pPr><w:rPr><w:i/></w:rPr></w:style>')
add_style(f'<w:style {W} w:type="paragraph" w:customStyle="1" w:styleId="Obsolete"><w:name w:val="Obsolete"/>'
          '<w:basedOn w:val="Normal"/><w:uiPriority w:val="43"/><w:qFormat/><w:rPr><w:color w:val="FF0000"/></w:rPr></w:style>')
add_style(f'<w:style {W} w:type="character" w:customStyle="1" w:styleId="Highlighted"><w:name w:val="Highlighted"/>'
          '<w:uiPriority w:val="44"/><w:qFormat/><w:rPr><w:b/><w:color w:val="C00000"/></w:rPr></w:style>')
add_style(f'<w:style {W} w:type="paragraph" w:customStyle="1" w:styleId="MyLinked"><w:name w:val="My Linked"/>'
          '<w:basedOn w:val="Normal"/><w:link w:val="MyLinkedChar"/><w:uiPriority w:val="45"/><w:qFormat/>'
          '<w:rPr><w:smallCaps/><w:color w:val="7030A0"/></w:rPr></w:style>')
add_style(f'<w:style {W} w:type="character" w:customStyle="1" w:styleId="MyLinkedChar"><w:name w:val="My Linked Char"/>'
          '<w:link w:val="MyLinked"/><w:uiPriority w:val="45"/><w:rPr><w:smallCaps/><w:color w:val="7030A0"/></w:rPr></w:style>')

# Heading numbering through the heading styles (Word's "1 Heading 1, 1.1 Heading 2").
for sid, lvl in (("Heading1", 0), ("Heading2", 1)):
    st = styles.find(f'{qn("w:style")}[@{qn("w:styleId")}="{sid}"]')
    ppr = st.find(qn("w:pPr"))
    numpr = parse_xml(f'<w:numPr {W}><w:ilvl w:val="{lvl}"/><w:numId w:val="12"/></w:numPr>')
    # schema order: keepNext, keepLines, pageBreakBefore, framePr, widowControl, numPr, ...
    anchor = None
    for child in ppr:
        if child.tag in (qn("w:pBdr"), qn("w:shd"), qn("w:tabs"), qn("w:spacing"), qn("w:ind"), qn("w:jc"), qn("w:outlineLvl")):
            anchor = child
            break
    if anchor is not None:
        anchor.addprevious(numpr)
    else:
        ppr.append(numpr)


def lvl_xml(i, fmt, text, left, hanging, pstyle=None):
    ps = f'<w:pStyle w:val="{pstyle}"/>' if pstyle else ""
    return (f'<w:lvl w:ilvl="{i}"><w:start w:val="1"/><w:numFmt w:val="{fmt}"/>{ps}<w:lvlText w:val="{text}"/>'
            f'<w:lvlJc w:val="left"/><w:pPr><w:ind w:left="{left}" w:hanging="{hanging}"/></w:pPr></w:lvl>')


outline = "".join(lvl_xml(i, "decimal", "".join(f"%{k}." for k in range(1, i + 2)), 360 + 432 * i, 360 + 72 * i) for i in range(9))
heading = "".join(lvl_xml(i, "decimal", ".".join(f"%{k}" for k in range(1, i + 2)), 432 + 144 * i, 432 + 144 * i, f"Heading{i + 1}") for i in range(9))
numbering = doc.part.numbering_part.element
first_num = numbering.find(qn("w:num"))
for xml in (f'<w:abstractNum {W} w:abstractNumId="10"><w:multiLevelType w:val="multilevel"/>{outline}</w:abstractNum>',
            f'<w:abstractNum {W} w:abstractNumId="11"><w:multiLevelType w:val="multilevel"/>{heading}</w:abstractNum>'):
    el = parse_xml(xml)
    if first_num is not None:
        first_num.addprevious(el)
    else:
        numbering.append(el)
numbering.append(parse_xml(f'<w:num {W} w:numId="10"><w:abstractNumId w:val="10"/></w:num>'))
numbering.append(parse_xml(f'<w:num {W} w:numId="11"><w:abstractNumId w:val="10"/>'
                           '<w:lvlOverride w:ilvl="0"><w:startOverride w:val="1"/></w:lvlOverride></w:num>'))
numbering.append(parse_xml(f'<w:num {W} w:numId="12"><w:abstractNumId w:val="11"/></w:num>'))

body = doc.element.body
sect = body[-1]


def para(inner, style=None, num=None):
    ppr = ""
    if style or num:
        ppr = "<w:pPr>" + (f'<w:pStyle w:val="{style}"/>' if style else "")
        if num:
            ppr += f'<w:numPr><w:ilvl w:val="{num[1]}"/><w:numId w:val="{num[0]}"/></w:numPr>'
        ppr += "</w:pPr>"
    sect.addprevious(parse_xml(f"<w:p {W}>{ppr}{inner}</w:p>"))


def r(text, rpr=""):
    return f'<w:r>{"<w:rPr>" + rpr + "</w:rPr>" if rpr else ""}<w:t xml:space="preserve">{text}</w:t></w:r>'


para(r("Styles test document"), "Title")
para(r("Introduction"), "Heading1")
para(r("First body paragraph in My Body."), "MyBody")
para(r("Second body paragraph in My Body."), "MyBody")
para(r("Body with direct size: ") + r("Direct size run", '<w:sz w:val="28"/><w:szCs w:val="28"/>'), "MyBody")
para(r("A quotation in My Quote, based on My Body."), "MyQuote")
para(r("Character styles: ") + r("important", '<w:rStyle w:val="Highlighted"/>') + r(" and ")
     + r("strong words", '<w:rStyle w:val="Strong"/>') + r(" and ") + r("emphasis", '<w:rStyle w:val="Emphasis"/>') + r("."))
para(r("Linked style paragraph."), "MyLinked")
para(r("This paragraph uses the Obsolete style."), "Obsolete")
para(r("Scope"), "Heading2")
for text, lvl in (("Outline one", 0), ("Outline one point one", 1), ("Outline one point two", 1),
                  ("Outline one point two point one", 2), ("Outline two", 0)):
    para(r(text), None, (10, lvl))
para(r("Between the lists."))
for text, lvl in (("Restarted one", 0), ("Restarted two", 0)):
    para(r(text), None, (11, lvl))
para(r("Details"), "Heading2")
para(r("Second chapter"), "Heading1")
para(r("Plain paragraph for editing."))

doc.save("styles.docx")
print("styles.docx written")
