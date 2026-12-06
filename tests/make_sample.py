# Builds tests/sample.docx with the features OpenPage should read.
import docx
from docx.shared import Pt, RGBColor, Inches
from docx.enum.text import WD_ALIGN_PARAGRAPH, WD_BREAK, WD_COLOR_INDEX
from docx.oxml.ns import qn
from docx.oxml import OxmlElement

d = docx.Document()
d.add_heading("OpenPage Sample Document", 0)
d.add_heading("1. Text formatting", 1)
p = d.add_paragraph("This paragraph has ")
p.add_run("bold").bold = True
p.add_run(", ")
p.add_run("italic").italic = True
p.add_run(", ")
p.add_run("underlined").underline = True
p.add_run(", ")
r = p.add_run("red 14pt"); r.font.color.rgb = RGBColor(0xC0, 0, 0); r.font.size = Pt(14)
p.add_run(", ")
r = p.add_run("highlighted"); r.font.highlight_color = WD_COLOR_INDEX.YELLOW
p.add_run(", ")
r = p.add_run("struck"); r.font.strike = True
p.add_run(", H")
r = p.add_run("2"); r.font.subscript = True
p.add_run("O and E=mc")
r = p.add_run("2"); r.font.superscript = True
p.add_run(" and ")
r = p.add_run("Courier New text"); r.font.name = "Courier New"
p.add_run(".")

c = d.add_paragraph("Centered paragraph."); c.alignment = WD_ALIGN_PARAGRAPH.CENTER
c = d.add_paragraph("Right aligned paragraph."); c.alignment = WD_ALIGN_PARAGRAPH.RIGHT
j = d.add_paragraph("Justified paragraph. " * 12); j.alignment = WD_ALIGN_PARAGRAPH.JUSTIFY
ind = d.add_paragraph("Indented paragraph with first line indent. " * 4)
ind.paragraph_format.left_indent = Inches(0.5); ind.paragraph_format.first_line_indent = Inches(0.3)
dbl = d.add_paragraph("Double spaced paragraph. " * 8); dbl.paragraph_format.line_spacing = 2.0

d.add_heading("2. Lists", 1)
d.add_paragraph("First bullet", style="List Bullet")
d.add_paragraph("Second bullet", style="List Bullet")
d.add_paragraph("Nested bullet", style="List Bullet 2")
d.add_paragraph("Third bullet", style="List Bullet")
d.add_paragraph("Step one", style="List Number")
d.add_paragraph("Step two", style="List Number")
d.add_paragraph("Step three", style="List Number")

d.add_heading("3. Table", 1)
t = d.add_table(rows=4, cols=3); t.style = "Table Grid"
hdr = ["Name", "Role", "Score"]
for i, h in enumerate(hdr):
    t.rows[0].cells[i].text = h
    t.rows[0].cells[i].paragraphs[0].runs[0].bold = True
data = [["Ada", "Engineer", "98"], ["Linus", "Maintainer", "95"], ["Grace", "Admiral", "99"]]
for r_i, row in enumerate(data, 1):
    for c_i, v in enumerate(row):
        t.rows[r_i].cells[c_i].text = v
a = t.cell(2, 2).merge(t.cell(3, 2)); a.text = "merged"
d.add_paragraph()

d.add_heading("4. Picture and link", 1)
d.add_picture("pic.png", width=Inches(2.5))
lp = d.add_paragraph("Visit ")
rel = d.part.relate_to("https://example.com", docx.opc.constants.RELATIONSHIP_TYPE.HYPERLINK, is_external=True)
h = OxmlElement("w:hyperlink"); h.set(qn("r:id"), rel)
nr = OxmlElement("w:r"); rpr = OxmlElement("w:rPr"); st = OxmlElement("w:rStyle"); st.set(qn("w:val"), "Hyperlink"); rpr.append(st); nr.append(rpr)
tx = OxmlElement("w:t"); tx.text = "example.com"; nr.append(tx); h.append(nr); lp._p.append(h)
lp.add_run(" for more.")

pb = d.add_paragraph("Text before page break.")
pb.add_run().add_break(WD_BREAK.PAGE)
d.add_heading("5. Second page", 1)
d.add_paragraph("This heading should start on a new page.")
d.save("sample.docx")
print("ok")
