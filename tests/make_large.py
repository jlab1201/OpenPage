# ~100 page document for load-time testing.
import docx
d = docx.Document()
text = ("The quick brown fox jumps over the lazy dog while the committee reviews the quarterly figures "
        "and drafts recommendations for the next planning cycle. ") * 4
for chapter in range(1, 21):
    d.add_heading(f"Chapter {chapter}", 1)
    for i in range(14):
        p = d.add_paragraph(text)
        if i % 5 == 0:
            p.runs[0].bold = True
    for i in range(4):
        d.add_paragraph(f"List item {i}", style="List Bullet")
    t = d.add_table(rows=5, cols=4); t.style = "Table Grid"
    for r in t.rows:
        for c in r.cells:
            c.text = "cell"
d.save("large.docx")
