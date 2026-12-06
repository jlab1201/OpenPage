# complex.docx + bookmarks sitting directly in the body (between paragraphs) -> bodylevel.docx
import zipfile, re
src, dst = "complex.docx", "bodylevel.docx"
with zipfile.ZipFile(src) as zin, zipfile.ZipFile(dst, "w", zipfile.ZIP_DEFLATED) as zout:
    for item in zin.infolist():
        data = zin.read(item.filename)
        if item.filename == "word/document.xml":
            xml = data.decode("utf-8")
            paras = [m.start() for m in re.finditer(r"<w:p[ >]", xml)]
            # bookmark starts before the 5th top-level-ish paragraph, ends before the 8th
            xml = xml[:paras[7]] + '<w:bookmarkEnd w:id="901"/>' + xml[paras[7]:]
            xml = xml[:paras[4]] + '<w:bookmarkStart w:id="901" w:name="BodyLevelMark"/>' + xml[paras[4]:]
            data = xml.encode("utf-8")
        zout.writestr(item, data)
print("ok")
