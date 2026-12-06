# Document with content OpenPage can't edit, to exercise the warning bar.
import docx
from docx.oxml import OxmlElement
from docx.oxml.ns import qn
d = docx.Document()
d.sections[0].header.paragraphs[0].text = "Company Confidential"
d.sections[0].footer.paragraphs[0].text = "Page footer"
p = d.add_paragraph("A paragraph with a comment.")
d.add_comment(p.runs, text="Please review", author="Reviewer")
p2 = d.add_paragraph("Tracked: ")
ins = OxmlElement("w:ins"); ins.set(qn("w:id"), "1"); ins.set(qn("w:author"), "A"); ins.set(qn("w:date"), "2026-01-01T00:00:00Z")
r = OxmlElement("w:r"); t = OxmlElement("w:t"); t.text = "inserted text"; r.append(t); ins.append(r); p2._p.append(ins)
d.save("unsupported.docx")
