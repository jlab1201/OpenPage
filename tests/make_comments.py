# Builds comments.docx: comments with a reply, a resolved comment, formatted comment text (bold, italic, link),
# a comment with two paragraphs and a comment spanning two paragraphs. Used by the Phase 4 comments tests
# (self-test steps in MainWindow.Comments.cs and the round-trip compares in run-tests.ps1).
# Requires python-docx >= 1.2 (comments). Run from the tests folder:
#   python make_comments.py
# python-docx writes comments.xml and the body markers; commentsExtended.xml (replies, done) and commentsIds.xml are
# added here by hand, like Word writes them (w14:paraId on each comment's last paragraph).
import os
import docx
from docx.opc.constants import RELATIONSHIP_TYPE as RT
from docx.opc.packuri import PackURI
from docx.opc.part import XmlPart
from docx.oxml import parse_xml
from docx.oxml.ns import qn

HERE = os.path.dirname(os.path.abspath(__file__))
W14 = "http://schemas.microsoft.com/office/word/2010/wordml"
W15 = "http://schemas.microsoft.com/office/word/2012/wordml"
W16CID = "http://schemas.microsoft.com/office/word/2016/wordml/cid"

d = docx.Document()
d.add_paragraph("Comments Test Document", style="Title")

p1 = d.add_paragraph("The first paragraph has ")
r_simple = p1.add_run("a simple comment")
p1.add_run(" with a reply from another reviewer.")

p2 = d.add_paragraph("The second paragraph contains ")
r_done = p2.add_run("a resolved remark")
p2.add_run(" that was already handled.")

p3 = d.add_paragraph("Here the comment text itself is ")
r_fmt = p3.add_run("formatted")
p3.add_run(" with bold, italic and a link.")

p4 = d.add_paragraph("This comment starts in the fourth paragraph ")
r_span1 = p4.add_run("right here")
p5 = d.add_paragraph("and ends in the fifth one")
r_span2 = p5.add_run(" at this point.")
p5.add_run(" The rest is not commented.")

d.add_paragraph("A closing paragraph without comments.")

c0 = d.add_comment(r_simple, text="Is this claim correct?", author="Alice Smith", initials="AS")
c1 = d.add_comment(r_simple, text="Yes, I checked the source.", author="Bob Jones", initials="BJ")
c2 = d.add_comment(r_done, text="Fixed the wording here.", author="Bob Jones", initials="BJ")
c3 = d.add_comment(r_fmt, text="", author="Carol White", initials="CW")
c4 = d.add_comment([r_span1, r_span2], text="This remark spans two paragraphs.", author="Alice Smith", initials="AS")

# Formatted comment text: plain, bold, italic, and a hyperlink (relationship of the comments part).
cp = c3.paragraphs[0]
cp.add_run("Please make this ")
cp.add_run("bold").bold = True
cp.add_run(" and this ")
cp.add_run("italic").italic = True
cp.add_run(", see ")
comments_part = d.part._comments_part
rid = comments_part.relate_to("https://example.com/style-guide", RT.HYPERLINK, is_external=True)
cp._p.append(parse_xml(
    f'<w:hyperlink xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main" '
    f'xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships" r:id="{rid}" w:history="1">'
    f'<w:r><w:rPr><w:color w:val="0563C1"/><w:u w:val="single"/></w:rPr><w:t>the style guide</w:t></w:r></w:hyperlink>'))
cp.add_run(".")
c4.add_paragraph("Second paragraph of this comment.")

dates = ["2026-09-28T09:00:00Z", "2026-09-28T11:30:00Z", "2026-09-29T14:00:00Z", "2026-09-30T08:45:00Z", "2026-10-01T16:20:00Z"]
para_ids = ["1A2B3C01", "1A2B3C02", "1A2B3C03", "1A2B3C04", "1A2B3C05"]
comments = [c0, c1, c2, c3, c4]
for c, date, pid in zip(comments, dates, para_ids):
    c._comment_elm.set(qn("w:date"), date)
    c._comment_elm.findall(qn("w:p"))[-1].set("{%s}paraId" % W14, pid)

root = comments_part.element
ext_xml = (f'<w15:commentsEx xmlns:w15="{W15}">'
           f'<w15:commentEx w15:paraId="{para_ids[0]}" w15:done="0"/>'
           f'<w15:commentEx w15:paraId="{para_ids[1]}" w15:paraIdParent="{para_ids[0]}" w15:done="0"/>'
           f'<w15:commentEx w15:paraId="{para_ids[2]}" w15:done="1"/>'
           f'<w15:commentEx w15:paraId="{para_ids[3]}" w15:done="0"/>'
           f'<w15:commentEx w15:paraId="{para_ids[4]}" w15:done="0"/>'
           '</w15:commentsEx>')
ids_xml = (f'<w16cid:commentsIds xmlns:w16cid="{W16CID}">'
           + "".join(f'<w16cid:commentId w16cid:paraId="{pid}" w16cid:durableId="{i + 0x10203040:08X}"/>' for i, pid in enumerate(para_ids))
           + '</w16cid:commentsIds>')
pkg = d.part.package
ext_part = XmlPart(PackURI("/word/commentsExtended.xml"),
                   "application/vnd.openxmlformats-officedocument.wordprocessingml.commentsExtended+xml", parse_xml(ext_xml), pkg)
ids_part = XmlPart(PackURI("/word/commentsIds.xml"),
                   "application/vnd.openxmlformats-officedocument.wordprocessingml.commentsIds+xml", parse_xml(ids_xml), pkg)
d.part.relate_to(ext_part, "http://schemas.microsoft.com/office/2011/relationships/commentsExtended")
d.part.relate_to(ids_part, "http://schemas.microsoft.com/office/2016/09/relationships/commentsIds")

d.save(os.path.join(HERE, "comments.docx"))
print("wrote comments.docx")
