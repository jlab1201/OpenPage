using System.IO;
using System.Security.Cryptography;
using OpenPage.Dialogs;
using OpenPage.Document.Pdf;
using OpenPage.Document.PdfEdit;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using PdfSharpReader = PdfSharp.Pdf.IO.PdfReader;

namespace OpenPage;

/*
 * Self-test of Merge PDFs (MainWindow.PdfMerge.cs, Dialogs/PdfMergeDialog.cs, Document/PdfEdit/PdfMerger.cs); runs as the
 * `merge` group (OPENPAGE_SELFTEST_ONLY=merge). Uses the ready-made files in tests\fixtures (pdf_watermark_diagonal: 3 pages, pdf_form_bookmarks: 3 pages
 * with bookmarks, pdf_hidden_text: 5 pages, the last three turned 90/180/270, pdf_user_password: password "openpage").
 * Output goes to <folder>\merge_*.pdf.
 */
public partial class MainWindow
{
    partial void SelfTestPdfMerge(Action<string, Func<bool>> step, string folder)
    {
        string Fixture(string n)
        {
            for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
                if (File.Exists(Path.Combine(d.FullName, "tests", "fixtures", n))) return Path.Combine(d.FullName, "tests", "fixtures", n);
            return null;
        }
        string A = Fixture("pdf_watermark_diagonal.pdf"), B = Fixture("pdf_form_bookmarks.pdf"), C = Fixture("pdf_hidden_text.pdf"), P = Fixture("pdf_user_password.pdf");
        if (A == null || B == null || C == null || P == null) { step("merge pdfs: fixtures found in tests\\fixtures", () => false); return; }
        string Hash(string p) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p)));
        var hashes = new[] { A, B, C, P }.Select(Hash).ToArray();
        string PageText(byte[] bytes, int page)
        {
            using var doc = UglyToad.PdfPig.PdfDocument.Open(bytes);
            return doc.GetPage(page).Text;
        }
        IEnumerable<PdfOutline> Flatten(PdfOutlineCollection items)
        {
            foreach (PdfOutline o in items)
            {
                yield return o;
                if (o.HasChildren) foreach (var c in Flatten(o.Outlines)) yield return c;
            }
        }
        var inputs = new List<PdfMergeInput>
        {
            new() { Path = A, Pages = "2-3" },
            new() { Path = B },
            new() { Path = C, Pages = "3-" },
        };
        byte[] merged = null;

        step("merge pdfs: page ranges parse (1-3, 5, 8-  /  blank  /  -3) and bad input is rejected with a message", () =>
        {
            bool Ok(string s, int n, params int[] expect) =>
                PdfMerger.TryParseRanges(s, n, out var l, out var e) && e == null && l.SequenceEqual(expect.Select(x => x - 1));
            bool Bad(string s, int n, string part) =>
                !PdfMerger.TryParseRanges(s, n, out var l, out var e) && l == null && !string.IsNullOrEmpty(e) && e.Contains(part, StringComparison.OrdinalIgnoreCase);
            return Ok("1-3, 5, 8-", 10, 1, 2, 3, 5, 8, 9, 10) && Ok("", 3, 1, 2, 3) && Ok("  ", 2, 1, 2) && Ok("-3", 10, 1, 2, 3)
                   && Ok("5, 1-2", 5, 5, 1, 2) && Ok("2;4", 4, 2, 4) && Ok("3", 3, 3)
                   && Bad("0", 10, "start at 1") && Bad("4-2", 10, "backwards") && Bad("11", 10, "10 pages") && Bad("1-12", 10, "12")
                   && Bad("abc", 10, "abc") && Bad("1,,2", 10, "Empty") && Bad("1-2-3", 10, "1-2-3") && Bad("1 2", 10, "commas") && Bad("5-", 3, "doesn't exist")
                   && Bad("-", 3, "isn't a page") && Bad("99999999999", 3, "too large");
        });

        step("merge pdfs: three fixtures with ranges merge in order (8 pages, text of the pages, rotation and size kept)", () =>
        {
            merged = PdfMerger.Merge(inputs);
            using var doc = PdfSharpReader.Open(new MemoryStream(merged), PdfDocumentOpenMode.Import);
            using var src = PdfSharpReader.Open(C, PdfDocumentOpenMode.Import);
            bool order = PageText(merged, 1).Contains("page 2 of 3") && PageText(merged, 2).Contains("page 3 of 3") && PageText(merged, 3).Contains("Application form")
                         && PageText(merged, 4).Contains("Chapter 2") && PageText(merged, 5).Contains("Chapter 3");
            bool turned = doc.Pages[5].Rotate == 90 && doc.Pages[6].Rotate == 180 && doc.Pages[7].Rotate == 270;
            bool sizes = Enumerable.Range(0, 3).All(i => Math.Abs(doc.Pages[5 + i].Width.Point - src.Pages[2 + i].Width.Point) < 0.01 && Math.Abs(doc.Pages[5 + i].Height.Point - src.Pages[2 + i].Height.Point) < 0.01);
            return doc.PageCount == 8 && order && turned && sizes;
        });

        step("merge pdfs: one top-level bookmark per file (named after it, at its first page); a source's own bookmarks nest under it", () =>
        {
            using var doc = PdfSharpReader.Open(new MemoryStream(merged), PdfDocumentOpenMode.Import);
            var top = doc.Outlines.Cast<PdfOutline>().ToList();
            if (top.Count != 3) return false;
            int Index(PdfOutline o) => Enumerable.Range(0, doc.PageCount).First(i => doc.Pages[i].Internals.ObjectNumber == o.DestinationPage.Internals.ObjectNumber);
            bool names = top[0].Title == "pdf_watermark_diagonal" && top[1].Title == "pdf_form_bookmarks" && top[2].Title == "pdf_hidden_text";
            bool first = Index(top[0]) == 0 && Index(top[1]) == 2 && Index(top[2]) == 5;
            var kids = Flatten(top[1].Outlines).ToList();
            var ch2 = kids.FirstOrDefault(o => o.Title == "Chapter 2");
            bool nested = kids.Count >= 4 && kids.Any(o => o.Title == "Application form") && ch2 != null && Index(ch2) == 3 && Index(kids.First(o => o.Title == "Chapter 3")) == 4;
            return names && first && nested && top[0].Outlines.Count == 0;
        });

        step("merge pdfs: duplicate pages and a range that is out of order work; the source files are unchanged", () =>
        {
            var bytes = PdfMerger.Merge(new[] { new PdfMergeInput { Path = A, Pages = "3,1,1" } });
            bool ok = PageText(bytes, 1).Contains("page 3 of 3") && PageText(bytes, 2).Contains("page 1 of 3") && PageText(bytes, 3).Contains("page 1 of 3");
            return ok && new[] { A, B, C, P }.Select(Hash).SequenceEqual(hashes);
        });

        step("merge pdfs: a password-protected file needs its password (missing / wrong are told apart) and merges with it", () =>
        {
            bool missing = false, wrong = false;
            try { PdfMerger.PageCount(new PdfMergeInput { Path = P }); } catch (PdfPasswordException ex) { missing = !ex.WrongPassword; }
            try { PdfMerger.PageCount(new PdfMergeInput { Path = P, Password = "nope" }); } catch (PdfPasswordException ex) { wrong = ex.WrongPassword; }
            bool damaged = false;
            var junk = Path.Combine(folder, "merge_junk.pdf");
            File.WriteAllText(junk, "this is not a pdf");
            try { PdfMerger.PageCount(new PdfMergeInput { Path = junk }); } catch (InvalidDataException) { damaged = true; }
            int count = PdfMerger.PageCount(new PdfMergeInput { Path = P, Password = "openpage" });
            var bytes = PdfMerger.Merge(new[] { new PdfMergeInput { Path = A, Pages = "1" }, new PdfMergeInput { Path = P, Password = "openpage" } });
            return missing && wrong && damaged && count == 1 && PageText(bytes, 1).Contains("page 1 of 3") && PageText(bytes, 2).Contains("Secret paragraph");
        });

        step("merge pdfs: MergePdfsTo saves the result (8 pages, sources untouched) and refuses to overwrite an input", () =>
        {
            var output = Path.Combine(folder, "merge_out.pdf");
            if (File.Exists(output)) File.Delete(output);
            bool saved = MergePdfsTo(inputs, output) && File.Exists(output) && LastMergeMessage.StartsWith("Merged 8 pages from 3 files into merge_out.pdf");
            int pages;
            using (var d = PdfSharpReader.Open(output, PdfDocumentOpenMode.Import)) pages = d.PageCount;
            var copy = Path.Combine(folder, "merge_input_copy.pdf");
            File.Copy(A, copy, true);
            var before = Hash(copy);
            bool refused = !MergePdfsTo(new[] { new PdfMergeInput { Path = copy }, new PdfMergeInput { Path = B } }, copy) && Hash(copy) == before && LastMergeMessage.Contains("can't replace");
            bool sameOtherCase = !MergePdfsTo(new[] { new PdfMergeInput { Path = copy }, new PdfMergeInput { Path = B } }, copy.ToUpperInvariant().Replace("MERGE_INPUT_COPY.PDF", "merge_input_copy.pdf"));
            return saved && pages == 8 && refused && sameOtherCase && new[] { A, B, C, P }.Select(Hash).SequenceEqual(hashes);
        });

        step("merge pdfs: an unreadable input or a bad range is reported with the file name and writes nothing (no crash)", () =>
        {
            var output = Path.Combine(folder, "merge_fail.pdf");
            if (File.Exists(output)) File.Delete(output);
            var junk = Path.Combine(folder, "merge_junk.pdf");
            bool badFile = !MergePdfsTo(new[] { new PdfMergeInput { Path = A }, new PdfMergeInput { Path = junk } }, output) && LastMergeMessage.Contains("merge_junk.pdf") && !File.Exists(output);
            bool badRange = !MergePdfsTo(new[] { new PdfMergeInput { Path = A, Pages = "7" }, new PdfMergeInput { Path = B } }, output) && LastMergeMessage.Contains("pdf_watermark_diagonal.pdf") && LastMergeMessage.Contains("doesn't exist") && !File.Exists(output);
            bool noPassword = !MergePdfsTo(new[] { new PdfMergeInput { Path = A }, new PdfMergeInput { Path = P } }, output) && LastMergeMessage.Contains("needs a password") && !File.Exists(output);
            return badFile && badRange && noPassword;
        });

        step("merge pdfs: dialog lists files with page counts, validates ranges, totals the pages, enables Merge only when usable", () =>
        {
            var dlg = new PdfMergeDialog();
            bool empty = !dlg.CanMerge && dlg.Summary == "No files yet.";
            dlg.AddFiles(new[] { A });
            bool one = dlg.Entries.Count == 1 && dlg.Entries[0].PageCount == 3 && dlg.TotalPages == 3 && !dlg.CanMerge; // one file, no range: nothing to merge
            dlg.Entries[0].Pages = "2-3";
            bool oneRange = dlg.CanMerge && dlg.TotalPages == 2;
            dlg.Entries[0].Pages = "";
            dlg.AddFiles(new[] { B, C });
            bool three = dlg.Entries.Count == 3 && dlg.TotalPages == 11 && dlg.CanMerge && dlg.Summary.StartsWith("3 files, 11 pages")
                         && dlg.Entries.Select(e => e.Number).SequenceEqual(new[] { 1, 2, 3 });
            dlg.Entries[2].Pages = "9";
            bool bad = !dlg.CanMerge && dlg.Entries[2].Error != null && dlg.Entries[2].Error.Contains("5 pages") && dlg.Summary.Contains("Fix the page ranges");
            dlg.Entries[2].Pages = "1-2, 5";
            bool good = dlg.CanMerge && dlg.TotalPages == 3 + 3 + 3 && dlg.Entries[2].Error == null;
            var input = dlg.Inputs;
            return empty && one && oneRange && three && bad && good && input.Count == 3 && input[2].Pages == "1-2, 5" && input[0].Path == A;
        });

        step("merge pdfs: dialog Remove, Move up / down and reorder keep the numbering and the selection", () =>
        {
            var dlg = new PdfMergeDialog();
            dlg.AddFiles(new[] { A, B, C });
            string Order() => string.Join(",", dlg.Entries.Select(e => Path.GetFileNameWithoutExtension(e.Path).Substring(4, 4)));
            dlg.Select(2);
            dlg.MoveSelected(-1);
            bool up = dlg.Entries[1].Path == C && dlg.Entries[2].Path == B;
            dlg.Move(0, 2);
            bool drag = dlg.Entries[0].Path == C && dlg.Entries[2].Path == A && dlg.Entries.Select(e => e.Number).SequenceEqual(new[] { 1, 2, 3 });
            dlg.Select(0);
            dlg.MoveSelected(-1); // already first: nothing happens
            bool edge = dlg.Entries[0].Path == C;
            dlg.Select(1);
            dlg.RemoveSelected();
            bool removed = dlg.Entries.Count == 2 && dlg.Entries.All(e => e.Path != B) && dlg.Entries.Select(e => e.Number).SequenceEqual(new[] { 1, 2 }) && dlg.TotalPages == 8;
            return up && drag && edge && removed && Order().Length > 0;
        });

        step("merge pdfs: dialog asks for a password when a file is added; Cancel skips the file with a note; non-PDF files are skipped", () =>
        {
            var dlg = new PdfMergeDialog();
            var asked = new List<string>();
            dlg.PasswordPrompt = (name, retry) => { asked.Add(name + (retry ? "!" : "")); return null; };
            int none = dlg.AddFiles(new[] { P });
            bool cancelled = none == 0 && dlg.Entries.Count == 0 && dlg.Notes.Contains("pdf_user_password.pdf") && dlg.Notes.Contains("password wasn't entered") && asked.SequenceEqual(new[] { "pdf_user_password.pdf" });
            var answers = new Queue<string>(new[] { "wrong", "openpage" });
            asked.Clear();
            dlg.PasswordPrompt = (name, retry) => { asked.Add(name + (retry ? "!" : "")); return answers.Count > 0 ? answers.Dequeue() : null; };
            int added = dlg.AddFiles(new[] { P, Path.Combine(folder, "merge_junk.pdf"), Path.Combine(folder, "merge_out.txt"), A });
            bool retried = added == 2 && asked.SequenceEqual(new[] { "pdf_user_password.pdf", "pdf_user_password.pdf!" }) && dlg.Entries[0].Password == "openpage" && dlg.Entries[0].PageCount == 1;
            bool notes = dlg.Notes.Contains("merge_junk.pdf") && dlg.Notes.Contains("merge_out.txt") && dlg.Notes.Contains("isn't a PDF");
            var inputsWithPassword = dlg.Inputs;
            var bytes = PdfMerger.Merge(inputsWithPassword);
            return cancelled && retried && notes && PageText(bytes, 1).Contains("Secret paragraph") && PageText(bytes, 2).Contains("page 1 of 3");
        });

        step("merge pdfs: the open PDF is offered as the first file; the Merge button is in the PDF tab and File > Export", () =>
        {
            var work = Path.Combine(folder, "merge_open.pdf");
            File.Copy(A, work, true);
            TestPdfOpenMode = PdfOpenMode.Edit;
            OpenFile(work);
            bool open = IsPdfEditMode && PdfMergeButton != null && PdfTab.Visibility == System.Windows.Visibility.Visible;
            var entry = new PdfMergeEntry { Path = _path, PageCount = _pdfEdit.PageCount };
            var dlg = new PdfMergeDialog(new[] { entry });
            dlg.AddFiles(new[] { B });
            bool first = dlg.Entries.Count == 2 && dlg.Entries[0].Path == work && dlg.Entries[0].PageCount == 3 && dlg.Entries[1].Path == B && dlg.CanMerge;
            var export = BuildExportPage() as System.Windows.Controls.Panel;
            bool hasExport = export != null && FindText(export, "Merge PDFs");
            TestPdfOpenMode = null;
            NewDocument(force: true);
            return open && first && hasExport;
        });
    }

    private static bool FindText(System.Windows.DependencyObject root, string text)
    {
        if (root is System.Windows.Controls.TextBlock tb && tb.Text.Contains(text)) return true;
        if (root is System.Windows.Controls.ContentControl cc && cc.Content is string s && s.Contains(text)) return true;
        foreach (var child in System.Windows.LogicalTreeHelper.GetChildren(root))
            if (child is System.Windows.DependencyObject d && FindText(d, text)) return true;
        return false;
    }
}
