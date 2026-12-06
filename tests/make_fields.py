# Builds fields.docx: Word-style fields for the Phase 5 fields/TOC/captions tests (Validator compare + self-test).
#  - a TOC complex field (TOC \o "1-3" \h \z \u) whose entries are hyperlinks with PAGEREF fields, like Word writes it,
#    with TOC 1..3 styles (right tab with dot leader) and _Toc bookmarks on the headings
#  - DATE with a format picture, PAGE / NUMPAGES in the body (complex field and fldSimple)
#  - SEQ captions Figure 1, Figure 2, Table 1 (Caption style) with _Ref bookmarks, REF / PAGEREF cross-references
#  - a plain bookmark, an unknown field (MERGEFIELD) and a nested field (IF with a nested MERGEFIELD), both kept as-is
# Run from the tests folder (python-docx >= 1.1):  python make_fields.py
import os
import docx
from docx.oxml import parse_xml

HERE = os.path.dirname(os.path.abspath(__file__))
W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main"
DECL = f'xmlns:w="{W}"'


def X(xml):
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


def t(text, rpr=""):
    return f'<w:r>{rpr}<w:t xml:space="preserve">{text}</w:t></w:r>'


def fld(instr, result, rpr=""):
    """A complex field: begin / instrText / separate / result / end, each in its own run (as Word writes them)."""
    return (f'<w:r>{rpr}<w:fldChar w:fldCharType="begin"/></w:r>'
            f'<w:r>{rpr}<w:instrText xml:space="preserve"> {instr} </w:instrText></w:r>'
            f'<w:r>{rpr}<w:fldChar w:fldCharType="separate"/></w:r>'
            + t(result, rpr) +
            f'<w:r>{rpr}<w:fldChar w:fldCharType="end"/></w:r>')


# ---------- TOC styles (Word adds these when a TOC is inserted) ----------
styles = d.styles.element
for n, left in ((1, 0), (2, 220), (3, 440)):
    ind = f'<w:ind w:left="{left}"/>' if left else ""
    styles.append(X(f'<w:style w:type="paragraph" w:styleId="TOC{n}"><w:name w:val="toc {n}"/><w:basedOn w:val="Normal"/>'
                    f'<w:next w:val="Normal"/><w:autoRedefine/><w:uiPriority w:val="39"/><w:unhideWhenUsed/>'
                    f'<w:pPr><w:tabs><w:tab w:val="right" w:leader="dot" w:pos="8630"/></w:tabs><w:spacing w:after="100"/>{ind}</w:pPr></w:style>'))
styles.append(X('<w:style w:type="character" w:styleId="Hyperlink"><w:name w:val="Hyperlink"/><w:uiPriority w:val="99"/>'
                '<w:unhideWhenUsed/><w:rPr><w:color w:val="0563C1"/><w:u w:val="single"/></w:rPr></w:style>'))

# ---------- body ----------
d.add_paragraph("Fields Test Document", style="Title")
add('<w:p><w:pPr><w:pStyle w:val="TOCHeading"/></w:pPr>' + t("Contents") + '</w:p>')

entries = [(1, "Introduction", "_Toc100000001", "1"), (2, "Background", "_Toc100000002", "1"),
           (1, "Results", "_Toc100000003", "2"), (2, "Figures and tables", "_Toc100000004", "2")]
NP = '<w:rPr><w:noProof/><w:webHidden/></w:rPr>'
for i, (lvl, text, bm, page) in enumerate(entries):
    begin = ''
    if i == 0:
        begin = ('<w:r><w:fldChar w:fldCharType="begin"/></w:r>'
                 '<w:r><w:instrText xml:space="preserve"> TOC \\o "1-3" \\h \\z \\u </w:instrText></w:r>'
                 '<w:r><w:fldChar w:fldCharType="separate"/></w:r>')
    add(f'<w:p><w:pPr><w:pStyle w:val="TOC{lvl}"/><w:tabs><w:tab w:val="right" w:leader="dot" w:pos="9350"/></w:tabs>'
        f'<w:rPr><w:noProof/></w:rPr></w:pPr>{begin}'
        f'<w:hyperlink w:anchor="{bm}" w:history="1">'
        f'<w:r><w:rPr><w:rStyle w:val="Hyperlink"/><w:noProof/></w:rPr><w:t>{text}</w:t></w:r>'
        f'<w:r>{NP}<w:tab/></w:r>'
        + fld(f"PAGEREF {bm} \\h", page, NP) +
        '</w:hyperlink></w:p>')
add('<w:p><w:r><w:rPr><w:b/><w:bCs/><w:noProof/></w:rPr><w:fldChar w:fldCharType="end"/></w:r></w:p>')


def heading(lvl, text, bm, bid):
    add(f'<w:p><w:pPr><w:pStyle w:val="Heading{lvl}"/></w:pPr><w:bookmarkStart w:id="{bid}" w:name="{bm}"/>'
        + t(text) + f'<w:bookmarkEnd w:id="{bid}"/></w:p>')


heading(1, "Introduction", "_Toc100000001", 1)
add('<w:p>' + t("Today is ") + fld('DATE \\@ "MMMM d, yyyy"', "October 4, 2026") + t(". This is page ")
    + fld("PAGE", "1") + t(" of ") + '<w:fldSimple w:instr=" NUMPAGES \\* MERGEFORMAT "><w:r><w:t>2</w:t></w:r></w:fldSimple>'
    + t(".") + '</w:p>')
add('<w:p>' + t("A ") + '<w:bookmarkStart w:id="20" w:name="MyMark"/>' + t("bookmarked phrase")
    + '<w:bookmarkEnd w:id="20"/>' + t(" sits here.") + '</w:p>')
heading(2, "Background", "_Toc100000002", 2)
add('<w:p>' + t("Dear ") + fld("MERGEFIELD FirstName \\* MERGEFORMAT", "«FirstName»") + t(", greetings.") + '</w:p>')
# nested field: { IF { MERGEFIELD Gender } = "F" "Ms." "Mr." }
add('<w:p>' + t("Salutation: ")
    + '<w:r><w:fldChar w:fldCharType="begin"/></w:r><w:r><w:instrText xml:space="preserve"> IF </w:instrText></w:r>'
    + fld("MERGEFIELD Gender", "«Gender»")
    + '<w:r><w:instrText xml:space="preserve"> = "F" "Ms." "Mr." </w:instrText></w:r>'
    + '<w:r><w:fldChar w:fldCharType="separate"/></w:r>' + t("Mr.") + '<w:r><w:fldChar w:fldCharType="end"/></w:r>'
    + t(" Smith") + '</w:p>')
for i in range(6):
    add('<w:p>' + t("Filler paragraph to push the results onto the next page. " * 6) + '</w:p>')
add('<w:p><w:r><w:br w:type="page"/></w:r></w:p>')
heading(1, "Results", "_Toc100000003", 3)
heading(2, "Figures and tables", "_Toc100000004", 4)


def caption(label, number, text, bm, bid):
    add(f'<w:p><w:pPr><w:pStyle w:val="Caption"/></w:pPr><w:bookmarkStart w:id="{bid}" w:name="{bm}"/>' + t(label + " ")
        + fld(f"SEQ {label} \\* ARABIC", number) + f'<w:bookmarkEnd w:id="{bid}"/>' + t(": " + text) + '</w:p>')


add('<w:p>' + t("[chart placeholder]") + '</w:p>')
caption("Figure", "1", "Sales by region", "_Ref100000011", 11)
add('<w:p>' + t("[map placeholder]") + '</w:p>')
caption("Figure", "2", "Store locations", "_Ref100000012", 12)
caption("Table", "1", "Quarterly totals", "_Ref100000013", 13)
add('<w:p>' + t("As shown in ") + fld("REF _Ref100000011 \\h", "Figure 1") + t(" on page ")
    + fld("PAGEREF _Ref100000011 \\h", "2") + t(", and in ") + fld("REF _Ref100000013 \\h", "Table 1") + t(".") + '</w:p>')

d.save(os.path.join(HERE, "fields.docx"))
print("fields.docx written")
