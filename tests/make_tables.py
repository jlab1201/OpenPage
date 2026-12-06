"""Builds tests/tables.docx (Phase 5 table tools): styled tables with tblLook, horizontal and vertical merges, a nested
table, a repeated header row, a borderless table, fixed widths, cell shading and vertical alignment.
Run with python-docx >= 1.1:  python make_tables.py"""
import copy
from docx import Document
from docx.enum.table import WD_TABLE_ALIGNMENT, WD_CELL_VERTICAL_ALIGNMENT
from docx.oxml import parse_xml
from docx.oxml.ns import nsdecls, qn
from docx.shared import Inches, Pt

W = nsdecls("w")
doc = Document()
doc.add_heading("Table tools test", level=1)


def set_look(table, first_row=True, last_row=False, first_col=True, last_col=False, no_hband=False, no_vband=True):
    tblPr = table._tbl.tblPr
    for old in tblPr.findall(qn("w:tblLook")):
        tblPr.remove(old)
    val = (0x20 if first_row else 0) | (0x40 if last_row else 0) | (0x80 if first_col else 0) | (0x100 if last_col else 0) \
        | (0x200 if no_hband else 0) | (0x400 if no_vband else 0)
    tblPr.append(parse_xml(
        f'<w:tblLook {W} w:val="{val:04X}" w:firstRow="{int(first_row)}" w:lastRow="{int(last_row)}" w:firstColumn="{int(first_col)}" '
        f'w:lastColumn="{int(last_col)}" w:noHBand="{int(no_hband)}" w:noVBand="{int(no_vband)}"/>'))


def shade(cell, fill):
    tcPr = cell._tc.get_or_add_tcPr()
    tcPr.append(parse_xml(f'<w:shd {W} w:val="clear" w:color="auto" w:fill="{fill}"/>'))


def fill_table(table, rows):
    for r, row in enumerate(rows):
        for c, text in enumerate(row):
            table.cell(r, c).text = text


# 1. A Word 2013+ built-in style the template lacks (defined here in styles.xml, as Word writes it).
styles = doc.styles.element
styles.append(parse_xml(
    f'<w:style {W} w:type="table" w:styleId="GridTable4-Accent1"><w:name w:val="Grid Table 4 Accent 1"/><w:basedOn w:val="TableNormal"/>'
    '<w:uiPriority w:val="49"/><w:pPr><w:spacing w:after="0" w:line="240" w:lineRule="auto"/></w:pPr>'
    '<w:tblPr><w:tblStyleRowBandSize w:val="1"/><w:tblStyleColBandSize w:val="1"/><w:tblBorders>'
    '<w:top w:val="single" w:sz="4" w:space="0" w:color="8EAADB"/><w:left w:val="single" w:sz="4" w:space="0" w:color="8EAADB"/>'
    '<w:bottom w:val="single" w:sz="4" w:space="0" w:color="8EAADB"/><w:right w:val="single" w:sz="4" w:space="0" w:color="8EAADB"/>'
    '<w:insideH w:val="single" w:sz="4" w:space="0" w:color="8EAADB"/><w:insideV w:val="single" w:sz="4" w:space="0" w:color="8EAADB"/>'
    '</w:tblBorders></w:tblPr>'
    '<w:tblStylePr w:type="firstRow"><w:rPr><w:b/><w:bCs/><w:color w:val="FFFFFF"/></w:rPr><w:tcPr><w:tcBorders>'
    '<w:top w:val="single" w:sz="4" w:space="0" w:color="4472C4"/><w:left w:val="single" w:sz="4" w:space="0" w:color="4472C4"/>'
    '<w:bottom w:val="single" w:sz="4" w:space="0" w:color="4472C4"/><w:right w:val="single" w:sz="4" w:space="0" w:color="4472C4"/>'
    '<w:insideH w:val="nil"/><w:insideV w:val="nil"/></w:tcBorders><w:shd w:val="clear" w:color="auto" w:fill="4472C4"/></w:tcPr></w:tblStylePr>'
    '<w:tblStylePr w:type="lastRow"><w:rPr><w:b/><w:bCs/></w:rPr><w:tcPr><w:tcBorders><w:top w:val="double" w:sz="4" w:space="0" w:color="4472C4"/></w:tcBorders></w:tcPr></w:tblStylePr>'
    '<w:tblStylePr w:type="firstCol"><w:rPr><w:b/><w:bCs/></w:rPr></w:tblStylePr>'
    '<w:tblStylePr w:type="lastCol"><w:rPr><w:b/><w:bCs/></w:rPr></w:tblStylePr>'
    '<w:tblStylePr w:type="band1Vert"><w:tcPr><w:shd w:val="clear" w:color="auto" w:fill="D9E2F3"/></w:tcPr></w:tblStylePr>'
    '<w:tblStylePr w:type="band1Horz"><w:tcPr><w:shd w:val="clear" w:color="auto" w:fill="D9E2F3"/></w:tcPr></w:tblStylePr>'
    '</w:style>'))

doc.add_paragraph("Styled table (Grid Table 4 Accent 1, header row + first column + banded rows):")
t1 = doc.add_table(rows=5, cols=4)
t1.style = doc.styles["Grid Table 4 Accent 1"]
fill_table(t1, [["Region", "Q1", "Q2", "Total"], ["North", "12", "15", "27"], ["South", "9", "11", "20"],
                ["East", "14", "10", "24"], ["West", "8", "13", "21"]])
set_look(t1)
hdr = t1.rows[0]._tr.get_or_add_trPr()
hdr.append(parse_xml(f'<w:tblHeader {W}/>'))

# 2. Merged cells: horizontal (gridSpan) and vertical (vMerge), cell shading, vertical alignment, row height.
doc.add_paragraph("Merged cells, shading and vertical alignment:")
t2 = doc.add_table(rows=4, cols=3)
t2.style = doc.styles["Table Grid"]
fill_table(t2, [["Merged across", "", "C1"], ["Down", "B2", "C2"], ["", "B3", "C3"], ["A4", "B4", "Centered"]])
a = t2.cell(0, 0).merge(t2.cell(0, 1))
a.text = "Merged across"
b = t2.cell(1, 0).merge(t2.cell(2, 0))
b.text = "Merged down"
shade(t2.cell(1, 1), "FFF2CC")
shade(t2.cell(3, 0), "E2EFD9")
t2.cell(3, 2).vertical_alignment = WD_CELL_VERTICAL_ALIGNMENT.CENTER
t2.cell(3, 1).vertical_alignment = WD_CELL_VERTICAL_ALIGNMENT.BOTTOM
t2.rows[3].height = Inches(0.6)

# 3. Nested table inside a cell.
doc.add_paragraph("Nested table:")
t3 = doc.add_table(rows=2, cols=2)
t3.style = doc.styles["Table Grid"]
fill_table(t3, [["Outer A1", "Outer B1"], ["Outer A2", ""]])
inner = t3.cell(1, 1).add_table(rows=2, cols=2)
inner.style = doc.styles["Table Grid"]
fill_table(inner, [["in1", "in2"], ["in3", "in4"]])

# 4. Borderless table with fixed column widths, centered.
doc.add_paragraph("Borderless table with fixed widths:")
t4 = doc.add_table(rows=2, cols=3)
fill_table(t4, [["Name", "Role", "Ext."], ["Ada", "Engineer", "101"]])
t4.autofit = False
t4.alignment = WD_TABLE_ALIGNMENT.CENTER
for row in t4.rows:
    for c, wd in zip(row.cells, (Inches(1.5), Inches(2.0), Inches(0.8))):
        c.width = wd
tblPr = t4._tbl.tblPr
borders = (parse_xml(f'<w:tblBorders {W}><w:top w:val="nil"/><w:left w:val="nil"/><w:bottom w:val="nil"/><w:right w:val="nil"/>'
                       '<w:insideH w:val="nil"/><w:insideV w:val="nil"/></w:tblBorders>'))
after = [e for e in tblPr if e.tag in (qn("w:shd"), qn("w:tblLayout"), qn("w:tblCellMar"), qn("w:tblLook"))]
if after: after[0].addprevious(borders)
else: tblPr.append(borders)
set_look(t4, first_row=False, first_col=False)

# 5. A table to sort and convert (numbers), with an older built-in style from the template.
doc.add_paragraph("Sortable table:")
t5 = doc.add_table(rows=5, cols=2)
t5.style = doc.styles["Light Grid Accent 1"]
fill_table(t5, [["Item", "Count"], ["pears", "30"], ["apples", "5"], ["figs", "120"], ["dates", "17"]])
set_look(t5, last_row=False)

doc.add_paragraph("Tab separated text to convert:")
doc.add_paragraph("alpha\tbeta\tgamma")
doc.add_paragraph("one\ttwo\tthree")
doc.add_paragraph("End of document.")
doc.save("tables.docx")
print("tables.docx written")
