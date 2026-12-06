"""Builds tests/notes.docx: footnotes and endnotes (Phase 4).

 - 18 footnotes spread over several pages (so several pages have notes at the bottom), one of them long (many lines),
   one with bold/italic formatting and a hyperlink (relationship of the footnotes part);
 - 3 endnotes, numbered in a custom format (w:endnotePr/w:numFmt = upperLetter in the section);
 - footnote numbering starts at 1 in decimal (settings.xml w:footnotePr), separators with ids -1 / 0 like Word.
Run from the tests folder: python make_notes.py
"""
import os
import docx
from docx.opc.constants import CONTENT_TYPE as CT, RELATIONSHIP_TYPE as RT
from docx.opc.packuri import PackURI
from docx.opc.part import XmlPart
from docx.oxml import parse_xml

HERE = os.path.dirname(os.path.abspath(__file__))
W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main"
R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships"
DECL = f'xmlns:w="{W}" xmlns:r="{R}"'

FILLER = ("The committee reviewed the quarterly figures in detail and drafted a set of recommendations for the board, "
          "covering budgets, staffing, the new office lease and the timetable for the annual report. ")

d = docx.Document()
body = d.element.body


def add(xml):
    el = parse_xml(xml.replace("<w:p>", f"<w:p {DECL}>", 1))
    body.sectPr.addprevious(el)


def t(text):
    return f'<w:r><w:t xml:space="preserve">{text}</w:t></w:r>'


def ref(kind, nid):
    return f'<w:r><w:rPr><w:rStyle w:val="{kind.capitalize()}Reference"/></w:rPr><w:{kind}Reference w:id="{nid}"/></w:r>'


# reference styles (Word's built-in definitions)
styles = d.styles.element
for kind in ("footnote", "endnote"):
    styles.append(parse_xml(
        f'<w:style {DECL} w:type="paragraph" w:styleId="{kind.capitalize()}Text"><w:name w:val="{kind} text"/>'
        '<w:basedOn w:val="Normal"/><w:uiPriority w:val="99"/><w:semiHidden/><w:unhideWhenUsed/>'
        '<w:pPr><w:spacing w:after="0" w:line="240" w:lineRule="auto"/></w:pPr><w:rPr><w:sz w:val="20"/><w:szCs w:val="20"/></w:rPr></w:style>'))
    styles.append(parse_xml(
        f'<w:style {DECL} w:type="character" w:styleId="{kind.capitalize()}Reference"><w:name w:val="{kind} reference"/>'
        '<w:uiPriority w:val="99"/><w:semiHidden/><w:unhideWhenUsed/><w:rPr><w:vertAlign w:val="superscript"/></w:rPr></w:style>'))

pkg = d.part.package
fn_part = XmlPart(PackURI("/word/footnotes.xml"), CT.WML_FOOTNOTES, parse_xml(f"<w:footnotes {DECL}/>"), pkg)
en_part = XmlPart(PackURI("/word/endnotes.xml"), CT.WML_ENDNOTES, parse_xml(f"<w:endnotes {DECL}/>"), pkg)
d.part.relate_to(fn_part, RT.FOOTNOTES)
d.part.relate_to(en_part, RT.ENDNOTES)
link_rid = fn_part.relate_to("https://example.com/notes", RT.HYPERLINK, is_external=True)

SEP = ('<w:{k} {decl} w:type="separator" w:id="-1"><w:p><w:pPr><w:spacing w:after="0" w:line="240" w:lineRule="auto"/></w:pPr>'
       '<w:r><w:separator/></w:r></w:p></w:{k}>')
CSEP = ('<w:{k} {decl} w:type="continuationSeparator" w:id="0"><w:p><w:pPr><w:spacing w:after="0" w:line="240" w:lineRule="auto"/></w:pPr>'
        '<w:r><w:continuationSeparator/></w:r></w:p></w:{k}>')
for part, k in ((fn_part, "footnote"), (en_part, "endnote")):
    part.element.append(parse_xml(SEP.format(k=k, decl=DECL)))
    part.element.append(parse_xml(CSEP.format(k=k, decl=DECL)))


def note(part, kind, nid, runs_xml, extra_paras=""):
    part.element.append(parse_xml(
        f'<w:{kind} {DECL} w:id="{nid}"><w:p><w:pPr><w:pStyle w:val="{kind.capitalize()}Text"/></w:pPr>'
        f'<w:r><w:rPr><w:rStyle w:val="{kind.capitalize()}Reference"/></w:rPr><w:{kind}Ref/></w:r>'
        f'{t(" ")}{runs_xml}</w:p>{extra_paras}</w:{kind}>'))


LONG = ("This is the long footnote. It goes on for several lines to check that the space reserved at the bottom of the "
        "page grows with the note: " + FILLER * 3)

fid = 0
add(f'<w:p><w:pPr><w:pStyle w:val="Title"/></w:pPr>{t("Footnotes and endnotes")}</w:p>')
for i in range(1, 25):
    runs = t(f"Paragraph {i}. " + FILLER)
    if i % 3 != 0:  # most paragraphs carry a footnote, some two
        fid += 1
        runs += ref("footnote", fid)
        if fid == 3:
            note(fn_part, "footnote", fid,
                 '<w:r><w:rPr><w:b/></w:rPr><w:t xml:space="preserve">Bold source</w:t></w:r>'
                 '<w:r><w:t xml:space="preserve">, </w:t></w:r>'
                 '<w:r><w:rPr><w:i/></w:rPr><w:t xml:space="preserve">italic title</w:t></w:r>'
                 '<w:r><w:t xml:space="preserve"> and a link: </w:t></w:r>'
                 f'<w:hyperlink r:id="{link_rid}" w:history="1"><w:r><w:rPr><w:color w:val="0563C1"/><w:u w:val="single"/></w:rPr>'
                 '<w:t>example.com/notes</w:t></w:r></w:hyperlink>')
        elif fid == 7:
            note(fn_part, "footnote", fid, t(LONG),
                 f'<w:p><w:pPr><w:pStyle w:val="FootnoteText"/></w:pPr>{t("A second paragraph in the same footnote.")}</w:p>')
        else:
            note(fn_part, "footnote", fid, t(f"Footnote {fid}: a short explanatory note."))
        runs += t(" " + FILLER[:80])
    if i in (5, 11, 20):
        eid = {5: 1, 11: 2, 20: 3}[i]
        runs += ref("endnote", eid) + t(" More text after the endnote reference.")
        note(en_part, "endnote", eid, t(f"Endnote {eid}, collected at the end of the document."))
    if i % 8 == 4 and fid < 16:
        fid += 1
        runs += t(" A second note in this paragraph") + ref("footnote", fid) + t(".")
        note(fn_part, "footnote", fid, t(f"Footnote {fid}: the second note of paragraph {i}."))
    add(f"<w:p>{runs}</w:p>")
add(f"<w:p>{t('The end of the body text; the endnotes follow.')}</w:p>")

# numbering formats: footnotes decimal from 1 (settings), endnotes upper-case letters (section)
settings = d.settings.element
fpr = parse_xml(f'<w:footnotePr {DECL}><w:numFmt w:val="decimal"/><w:numStart w:val="1"/><w:footnote w:id="-1"/><w:footnote w:id="0"/></w:footnotePr>')
AFTER = {"compat", "docVars", "rsids", "mathPr", "attachedSchema", "themeFontLang", "clrSchemeMapping", "doNotIncludeSubdocsInStats",
         "doNotAutoCompressPictures", "forceUpgrade", "captions", "readModeInkLockDown", "smartTagType", "schemaLibrary",
         "shapeDefaults", "doNotEmbedSmartTags", "decimalSymbol", "listSeparator"}
anchor = next((c for c in settings if c.tag.split("}")[-1] in AFTER), None)
if anchor is not None:
    anchor.addprevious(fpr)
else:
    settings.append(fpr)
sect = body.sectPr
sect.insert(0, parse_xml(f'<w:endnotePr {DECL}><w:numFmt w:val="upperLetter"/></w:endnotePr>'))

d.save(os.path.join(HERE, "notes.docx"))
print("notes.docx:", fid, "footnotes, 3 endnotes")
