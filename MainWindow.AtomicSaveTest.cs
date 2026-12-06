using System.IO;
using System.IO.Compression;
using OpenPage.Document;

namespace OpenPage;

/*
 * Self-test group `atomicsave` (OPENPAGE_SELFTEST_ONLY=atomicsave): document saves are one atomic write (Document/AtomicFile.cs).
 * Checks .docx/.txt output, core properties after a single save, and that a simulated write failure leaves the original byte-identical
 * with no temp file behind.
 */
public partial class MainWindow
{
    partial void SelfTestAtomicSave(Action<string, Func<bool>> step, string folder)
    {
        var dir = Path.Combine(folder, "atomicsave");
        Directory.CreateDirectory(dir);
        foreach (var f in Directory.GetFiles(dir)) File.Delete(f);
        var docx = Path.Combine(dir, "a.docx");
        var txt = Path.Combine(dir, "a.txt");
        string Core(string path)
        {
            using var zip = ZipFile.OpenRead(path);
            using var r = new StreamReader(zip.GetEntry("docProps/core.xml").Open());
            return r.ReadToEnd();
        }
        bool NoTemp() => Directory.GetFiles(dir, "~*.tmp").Length == 0 && Directory.GetFiles(dir, "*.bak").Length == 0;

        step("atomicsave: docx saved once with core properties", () =>
        {
            _coreProps.Set("Title", "Atomic Title");
            FileFormats.Save(Editor.Document, _page, docx, null, _sections, _review, CorePropertiesFinisher());
            using var zip = ZipFile.OpenRead(docx);
            return zip.GetEntry("word/document.xml") != null && Core(docx).Contains("Atomic Title") && NoTemp();
        });
        step("atomicsave: txt saved", () =>
        {
            FileFormats.Save(Editor.Document, _page, txt);
            return new FileInfo(txt).Length > 0 && NoTemp();
        });
        step("atomicsave: failed write keeps originals intact", () =>
        {
            var d0 = File.ReadAllBytes(docx);
            var t0 = File.ReadAllBytes(txt);
            var threw = 0;
            AtomicFile.FailAfterTempWrite = true;
            try
            {
                try { FileFormats.Save(Editor.Document, _page, docx, null, _sections, _review, CorePropertiesFinisher()); } catch (IOException) { threw++; }
                try { FileFormats.Save(Editor.Document, _page, txt); } catch (IOException) { threw++; }
                try { FileFormats.Save(Editor.Document, _page, Path.Combine(dir, "new.docx")); } catch (IOException) { threw++; }
            }
            finally { AtomicFile.FailAfterTempWrite = false; }
            return threw == 3 && File.ReadAllBytes(docx).SequenceEqual(d0) && File.ReadAllBytes(txt).SequenceEqual(t0)
                && !File.Exists(Path.Combine(dir, "new.docx")) && NoTemp();
        });
    }
}
