"""Builds tests/headers.docx: sections with headers and footers (Phase 3).

Section 1: portrait; different first page; even/odd headers (settings evenAndOddHeaders); default header with a
           picture; footer "Page X of Y" with complex PAGE / NUMPAGES fields; even footer with a fldSimple PAGE field.
Section 2: next page, landscape, page numbering restarts at 1, no header/footer references (inherits section 1).
Section 3: continuous, landscape, its own default header.
Run from the tests folder (needs pic.png): python make_headers.py
"""
from docx import Document
from docx.enum.section import WD_ORIENT, WD_SECTION
from docx.oxml import OxmlElement
from docx.oxml.ns import qn
from docx.shared import Inches


def complex_field(paragraph, instr, result):
    def run_with(child):
        r = paragraph.add_run()._r
        r.append(child)
        return r

    begin = OxmlElement("w:fldChar")
    begin.set(qn("w:fldCharType"), "begin")
    run_with(begin)
    code = OxmlElement("w:instrText")
    code.set(qn("xml:space"), "preserve")
    code.text = f" {instr} "
    run_with(code)
    sep = OxmlElement("w:fldChar")
    sep.set(qn("w:fldCharType"), "separate")
    run_with(sep)
    paragraph.add_run(result)
    end = OxmlElement("w:fldChar")
    end.set(qn("w:fldCharType"), "end")
    run_with(end)


def simple_field(paragraph, instr, result):
    fld = OxmlElement("w:fldSimple")
    fld.set(qn("w:instr"), instr)
    r = OxmlElement("w:r")
    t = OxmlElement("w:t")
    t.text = result
    r.append(t)
    fld.append(r)
    paragraph._p.append(fld)


doc = Document()
doc.settings.odd_and_even_pages_header_footer = True

s1 = doc.sections[0]
s1.different_first_page_header_footer = True
s1.first_page_header.paragraphs[0].text = "First page header"
hdr = s1.header.paragraphs[0]
hdr.add_run("Default header S1 ")
hdr.add_run().add_picture("pic.png", width=Inches(0.3))
s1.even_page_header.paragraphs[0].text = "Even header S1"
ftr = s1.footer.paragraphs[0]
ftr.add_run("Page ")
complex_field(ftr, "PAGE \\* MERGEFORMAT", "1")
ftr.add_run(" of ")
complex_field(ftr, "NUMPAGES", "3")
even_ftr = s1.even_page_footer.paragraphs[0]
even_ftr.add_run("Even footer page ")
simple_field(even_ftr, " PAGE ", "2")

doc.add_heading("Section one", 1)
doc.add_paragraph("Body of section 1. " * 20)
doc.add_paragraph("Second paragraph of section 1.")

s2 = doc.add_section(WD_SECTION.NEW_PAGE)
s2.orientation = WD_ORIENT.LANDSCAPE
s2.page_width, s2.page_height = s2.page_height, s2.page_width
for part in (s2.header, s2.footer, s2.first_page_header, s2.first_page_footer, s2.even_page_header, s2.even_page_footer):
    part.is_linked_to_previous = True
pg = OxmlElement("w:pgNumType")
pg.set(qn("w:start"), "1")
s2._sectPr.append(pg)  # moved to its schema position below
doc.add_heading("Section two", 1)
doc.add_paragraph("Body of section 2 (landscape, numbering restarts).")

s3 = doc.add_section(WD_SECTION.CONTINUOUS)
for num in s3._sectPr.findall(qn("w:pgNumType")):
    s3._sectPr.remove(num)  # cloned from section 2: section 3 continues the numbering
s3.different_first_page_header_footer = False
s3.header.is_linked_to_previous = False
s3.header.paragraphs[0].text = "Header S3"
doc.add_heading("Section three", 1)
doc.add_paragraph("Body of section 3 (continuous).")

# Keep w:pgNumType in schema order (before w:cols / w:titlePg / w:docGrid).
for sect in doc.element.body.iter(qn("w:sectPr")):
    for num in sect.findall(qn("w:pgNumType")):
        sect.remove(num)
        anchor = next((c for c in sect if c.tag in (qn("w:cols"), qn("w:formProt"), qn("w:vAlign"), qn("w:noEndnote"),
                                                     qn("w:titlePg"), qn("w:textDirection"), qn("w:bidi"),
                                                     qn("w:rtlGutter"), qn("w:docGrid"))), None)
        if anchor is not None:
            anchor.addprevious(num)
        else:
            sect.append(num)

doc.save("headers.docx")
print("headers.docx written")
