using System.IO;
using System.Windows.Threading;
using OpenPage.Controls;
using OpenPage.Dialogs;

namespace OpenPage;

/*
 * Self-test of View › Print Preview and File › Print's preview on PDFs (group `printpreview`, OPENPAGE_SELFTEST_ONLY=printpreview).
 * Uses tests\fixtures: pdf_tagged_pagination (1 page), pdf_watermark_diagonal (3 pages), pdf_hidden_text (5 pages, cropped / rotated).
 */
public partial class MainWindow
{
    partial void SelfTestPrintPreview(Action<string, Func<bool>> step, string folder)
    {
        string Fixture(string n)
        {
            for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
                if (File.Exists(Path.Combine(d.FullName, "tests", "fixtures", n))) return Path.Combine(d.FullName, "tests", "fixtures", n);
            return null;
        }
        void Pump(int ms)
        {
            var end = DateTime.UtcNow.AddMilliseconds(ms);
            while (DateTime.UtcNow < end)
            {
                var frame = new DispatcherFrame();
                var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(15) };
                timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
                timer.Start();
                Dispatcher.PushFrame(frame);
            }
        }
        // opens the window like ShowPrintPreview (non-modal so the test can close it) and returns its page text; throws on errors
        bool WindowShows(int pages)
        {
            var paginator = CreatePaginator();
            var win = new PrintPreviewWindow(paginator, DisplayName) { Owner = this };
            win.Show();
            Pump(300);
            var viewer = FindVisuals<System.Windows.Controls.DocumentViewer>(win).FirstOrDefault();
            int count = (viewer?.Document as System.Windows.Documents.IDocumentPaginatorSource)?.DocumentPaginator.PageCount ?? -1;
            win.Close();
            return paginator.PageCount > 0 && (pages < 0 || paginator.PageCount == pages) && count == paginator.PageCount;
        }
        bool PaneShows(int pages)
        {
            var pane = new PrintPreviewPane();
            pane.SetPaginator(CreatePaginator(), 0);
            int n = pane.PageCount;
            pane.Show(n + 3); // out of range clamps
            return n > 0 && (pages < 0 || n == pages) && pane.CurrentPage == n;
        }
        bool BackstageShows(int pages)
        {
            var page = BuildPrintPage();
            Pump(400);
            return _printPreview != null && _printPreview.PageCount > 0 && (pages < 0 || _printPreview.PageCount == pages);
        }
        bool Check(string file, int pages, bool clickPath)
        {
            var src = Fixture(file);
            if (src == null) return false;
            var work = Path.Combine(folder, "pp_" + file);
            File.Copy(src, work, true);
            TestPdfOpenMode = clickPath ? PdfOpenMode.Edit : PdfOpenMode.Convert;
            try
            {
                OpenFile(work);
                if (clickPath != IsPdfEditMode) return false;
                return WindowShows(pages) && PaneShows(pages) && BackstageShows(pages);
            }
            finally { TestPdfOpenMode = null; NewDocument(force: true); }
        }
        step("print preview: 1-page PDF in PDF (edit) mode", () => Check("pdf_tagged_pagination.pdf", 1, true));
        step("print preview: 3-page PDF in PDF (edit) mode", () => Check("pdf_watermark_diagonal.pdf", 3, true));
        step("print preview: 5-page PDF with cropped / rotated pages in PDF (edit) mode", () => Check("pdf_hidden_text.pdf", 5, true));
        step("print preview: 30-page PDF in edit mode opens within ~2 s, first and last page render", () =>
        {
            var src = Fixture("pdf_30pages_sections.pdf");
            if (src == null) return false;
            var work = Path.Combine(folder, "pp_30.pdf");
            File.Copy(src, work, true);
            TestPdfOpenMode = PdfOpenMode.Edit;
            try
            {
                OpenFile(work);
                if (!IsPdfEditMode) return false;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var paginator = CreatePaginator();
                var win = new PrintPreviewWindow(paginator, DisplayName) { Owner = this };
                win.Show();
                var shown = sw.ElapsedMilliseconds;
                try
                {
                    if (shown > 2000 || paginator.PageCount != 30) return false;
                    var viewer = FindVisuals<System.Windows.Controls.DocumentViewer>(win).FirstOrDefault();
                    if (viewer == null) return false;
                    Pump(800);
                    // page 1 is rendered in the background; the last page when the viewer goes there
                    bool first = FindVisuals<LazyPageView>(win).Any(v => v.HasImage);
                    viewer.LastPage();
                    var end = DateTime.UtcNow.AddSeconds(10);
                    bool last = false;
                    while (!last && DateTime.UtcNow < end) { Pump(100); last = FindVisuals<LazyPageView>(win).Any(v => v.HasImage && v.Height > 0 && v.PageIndex == 29); }
                    // the backstage pane: last page then first, from the same lazy path
                    var pane = new PrintPreviewPane();
                    var host = new System.Windows.Window { Content = pane, Width = 600, Height = 700, Owner = this };
                    host.Show();
                    pane.SetPaginator(CreatePaginator(), 0);
                    pane.Show(29);
                    Pump(800);
                    bool paneLast = pane.CurrentPage == 30 && FindVisuals<LazyPageView>(pane).Any(v => v.HasImage && v.PageIndex == 29);
                    pane.Release();
                    host.Close();
                    var old = System.Diagnostics.Stopwatch.StartNew(); // what the window used to do up front: every page at 200 dpi
                    for (int i = 0; i < paginator.PageCount; i++) paginator.GetPage(i);
                    File.WriteAllText(Path.Combine(folder, "pp_timing.txt"), $"window shown in {shown} ms; old up-front render of all pages {old.ElapsedMilliseconds} ms; first={first} last={last} pane={paneLast}");
                    return first && last && paneLast;
                }
                finally { win.Close(); }
            }
            finally { TestPdfOpenMode = null; NewDocument(force: true); }
        });
        step("print preview: heavy (~150 page, images) PDF in edit mode: timing", () =>
        {
            var names = new[] { "pdf_30pages_sections.pdf", "pdf_header_footer_logo.pdf", "pdf_scanned.pdf", "pdf_stamp_logo.pdf" };
            var inputs = new List<OpenPage.Document.PdfEdit.PdfMergeInput>();
            for (int r = 0; r < 4; r++)
                foreach (var n in names)
                {
                    var f = Fixture(n);
                    if (f == null) return false;
                    inputs.Add(new OpenPage.Document.PdfEdit.PdfMergeInput { Path = f, Bytes = File.ReadAllBytes(f) });
                }
            var work = Path.Combine(folder, "pp_heavy.pdf");
            File.WriteAllBytes(work, OpenPage.Document.PdfEdit.PdfMerger.Merge(inputs));
            TestPdfOpenMode = PdfOpenMode.Edit;
            try
            {
                OpenFile(work);
                if (!IsPdfEditMode) return false;
                var doc = _pdfEdit; // one edit on the first page: the edited PDF has to be written out
                doc.Apply("test", doc.NewObject(0, new OpenPage.Document.PdfEdit.PdfObject { Rect = new System.Windows.Rect(50, 50, 100, 60), Shape = OpenPage.Document.PdfEdit.PdfShapeKind.Rectangle, Fill = System.Windows.Media.Colors.Red }));
                var sw = System.Diagnostics.Stopwatch.StartNew();
                BuildEditedPdf();
                long build = sw.ElapsedMilliseconds;
                sw.Restart();
                var paginator = CreatePaginator();
                long create = sw.ElapsedMilliseconds;
                sw.Restart();
                var win = new PrintPreviewWindow(paginator, DisplayName) { Owner = this };
                win.Show();
                long shown = sw.ElapsedMilliseconds;
                Pump(1500);
                win.Close();
                var old = System.Diagnostics.Stopwatch.StartNew(); // the old up-front cost: every page at 200 dpi
                for (int i = 0; i < paginator.PageCount; i++) paginator.GetPage(i);
                File.WriteAllText(Path.Combine(folder, "pp_heavy_timing.txt"), $"old up-front render {old.ElapsedMilliseconds} ms; pages={paginator.PageCount} BuildEditedPdf {build} ms; CreatePaginator total {create} ms; window ctor+Show {shown} ms");
                return true;
            }
            finally { TestPdfOpenMode = null; NewDocument(force: true); }
        });
        step("print preview: PDF converted to a document", () => Check("pdf_watermark_diagonal.pdf", -1, false));
    }
}
