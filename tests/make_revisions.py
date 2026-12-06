"""Builds tests/revisions.docx: tracked changes (Phase 4).

- insertions and deletions by two authors (Alice, Bob), one paragraph with both
- a deleted field (fldChar / delInstrText inside w:del) and a deletion nested in an insertion
- a formatting change (w:rPrChange) and a deleted paragraph mark (w:pPr/w:rPr/w:del)
- a table with tracked text in its cells
- settings.xml w:trackRevisions (tracking on)
Run from the tests folder: python make_revisions.py
"""
from docx import Document
from docx.oxml import parse_xml
from docx.oxml.ns import nsdecls, qn
from docx.oxml import OxmlElement

W = nsdecls("w")
A = 'w:author="Alice" w:date="2026-03-01T10:00:00Z"'
B = 'w:author="Bob" w:date="2026-03-02T11:30:00Z"'


def t(text):
    return f'<w:r><w:t xml:space="preserve">{text}</w:t></w:r>'


def ins(rid, who, text):
    return f'<w:ins w:id="{rid}" {who}>{t(text)}</w:ins>'


def dele(rid, who, text):
    return f'<w:del w:id="{rid}" {who}><w:r><w:delText xml:space="preserve">{text}</w:delText></w:r></w:del>'


def para(inner, ppr=""):
    return parse_xml(f"<w:p {W}>{ppr}{inner}</w:p>")


doc = Document()
doc.add_heading("Revisions test document", level=1)
body = doc.element.body
sect = body[-1]  # w:sectPr stays last


def add(p):
    sect.addprevious(p)


add(para(t("Alpha ") + ins(201, A, "inserted by Alice ") + t("beta ") + dele(202, B, "deleted by Bob ") + t("gamma.")))
add(para(ins(203, B, "Bob added this whole sentence.")))
add(para(t("Keep this. ") + dele(204, A, "Alice removed this sentence. ") + t("Keep that.")))
add(para(t("Field: ")
         + f'<w:del w:id="205" {B}>'
         + '<w:r><w:fldChar w:fldCharType="begin"/></w:r>'
         + '<w:r><w:delInstrText xml:space="preserve"> DATE </w:delInstrText></w:r>'
         + '<w:r><w:fldChar w:fldCharType="separate"/></w:r>'
         + '<w:r><w:delText>2026-03-02</w:delText></w:r>'
         + '<w:r><w:fldChar w:fldCharType="end"/></w:r>'
         + '</w:del>'
         + t(" and nested: ")
         + f'<w:ins w:id="206" {A}>{t("Alice wrote ")}'
         + f'<w:del w:id="207" {B}><w:r><w:delText xml:space="preserve">this, Bob deleted it </w:delText></w:r></w:del></w:ins>'
         + t("end.")))
add(para('<w:r><w:rPr><w:b/>'
         f'<w:rPrChange w:id="208" {A}><w:rPr/></w:rPrChange></w:rPr><w:t>Alice made this bold.</w:t></w:r>'))
add(para(t("This paragraph mark was deleted by Bob."),
         f'<w:pPr><w:rPr><w:del w:id="209" {B}/></w:rPr></w:pPr>'))
add(para(t("So this paragraph joins the previous one in Word.")))

table = doc.add_table(rows=1, cols=2)
table.style = "Table Grid"
c0, c1 = table.rows[0].cells
c0.paragraphs[0]._p.append(parse_xml(f"<w:r {W}><w:t xml:space=\"preserve\">Cell one </w:t></w:r>"))
c0.paragraphs[0]._p.append(parse_xml(f'<w:ins {W} w:id="210" {A}>{t("with an insertion")}</w:ins>'))
c1.paragraphs[0]._p.append(parse_xml(f"<w:r {W}><w:t xml:space=\"preserve\">Cell two </w:t></w:r>"))
c1.paragraphs[0]._p.append(parse_xml(f'<w:del {W} w:id="211" {B}><w:r><w:delText xml:space="preserve">with a deletion</w:delText></w:r></w:del>'))
sect.addprevious(table._tbl)

add(para(t("Plain paragraph for editing tests.")))

settings = doc.settings.element
track = OxmlElement("w:trackRevisions")
# schema order: trackRevisions comes after zoom/proofState... and before defaultTabStop
anchor = settings.find(qn("w:defaultTabStop"))
if anchor is not None:
    anchor.addprevious(track)
else:
    settings.append(track)

doc.save("revisions.docx")
print("revisions.docx written")
