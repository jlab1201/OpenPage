using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using System.Windows.Xps.Packaging;

namespace OpenPage;

/*
 * Self-test group `savecrash` (OPENPAGE_SELFTEST_ONLY=savecrash): Save, Save As PDF, the print path and Print Preview on a
 * .docx with shapes (tests\shapes.docx), and that a failure while printing or previewing is shown as an error message
 * instead of escaping to the crash handler (a fault is injected through PaginatorFaultForTest). No printer is used: the
 * print path writes the paginator to an XPS file, as PrintDialog.PrintDocument does, and the injected fault fires before
 * any print queue is touched. OPENPAGE_SAVECRASH_FILE=<path> runs the same steps on another .docx (manual checks).
 */
public partial class MainWindow
{
    /// <summary>Self-test hook (group savecrash): when set, CreatePaginator throws the returned exception.</summary>
    internal static Func<Exception> PaginatorFaultForTest;

    partial void SelfTestSaveCrash(Action<string, Func<bool>> step, string folder)
    {
        var dir = Path.Combine(folder, "savecrash");
        Directory.CreateDirectory(dir);
        foreach (var f in Directory.GetFiles(dir)) File.Delete(f);
        string Sample(string n)
        {
            for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
                if (File.Exists(Path.Combine(d.FullName, "tests", n))) return Path.Combine(d.FullName, "tests", n);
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
        // Alert throws InvalidOperationException(message) in test mode: "surfaced as an error message"
        bool ShowsError(Action action, string expected)
        {
            try { action(); return false; }
            catch (InvalidOperationException ex) when (ex.Message.Contains(expected)) { return true; }
        }
        bool IsPdf(string path) => File.Exists(path) && File.ReadAllBytes(path).Take(5).SequenceEqual("%PDF-"u8.ToArray());

        var source = Environment.GetEnvironmentVariable("OPENPAGE_SAVECRASH_FILE") is { Length: > 0 } custom ? custom : Sample("shapes.docx");
        step("savecrash: open a .docx with shapes", () => { OpenFile(source); Pump(800); return _path == source && Editor.Document.Blocks.Count > 0; });
        step("savecrash: Save (.docx)", () =>
        {
            var target = Path.Combine(dir, "saved.docx");
            return SaveTo(target) && new FileInfo(target).Length > 0;
        });
        step("savecrash: Save As PDF", () => SavePdfCopy(Path.Combine(dir, "saved.pdf")) && IsPdf(Path.Combine(dir, "saved.pdf")));
        step("savecrash: print path (paginator to XPS)", () =>
        {
            var target = Path.Combine(dir, "printed.xps");
            using (var xps = new XpsDocument(target, FileAccess.ReadWrite))
                XpsDocument.CreateXpsDocumentWriter(xps).Write(CreatePaginator());
            return new FileInfo(target).Length > 0;
        });
        step("savecrash: File > Print preview shows the pages", () =>
        {
            ShowBackstagePage("Print");
            Pump(800);
            return _printPreview?.PageCount > 0;
        });

        var fault = new COMException("Simulated print system failure (self-test).", unchecked((int)0x80004005));
        PaginatorFaultForTest = () => fault;
        try
        {
            step("savecrash: File > Print failure shows an error message", () =>
                _printerBox?.SelectedItem is not string || ShowsError(PrintFromBackstage, "Printing failed")); // no printer installed: nothing to print to
            step("savecrash: Print Preview failure shows an error message", () => ShowsError(ShowPrintPreview, "Print Preview failed"));
            step("savecrash: Save As PDF failure shows an error message", () => ShowsError(() => SavePdfCopy(Path.Combine(dir, "fault.pdf")), "couldn't be saved"));
        }
        finally { PaginatorFaultForTest = null; }
        step("savecrash: still works after the failures", () =>
        {
            CloseBackstage();
            Pump(300);
            return SavePdfCopy(Path.Combine(dir, "after.pdf")) && IsPdf(Path.Combine(dir, "after.pdf"));
        });
    }
}
