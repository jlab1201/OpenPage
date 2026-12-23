using System.IO;
using System.Printing;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Input;
using Microsoft.Win32;
using OpenPage.Controls;
using OpenPage.Document;
using OpenPage.Document.PdfEdit;

namespace OpenPage;

/*
 * Printing to Windows' built-in PDF printer (File > Print and the Print dialog). Its driver decodes every picture and stores
 * the ones without transparency again as JPEG with halved colour resolution, and a PDF open for editing reaches it as page
 * bitmaps. So OpenPage asks for the file name and writes the PDF with its own exporter (Document\PdfExport.cs; Edit as PDF:
 * the edited PDF itself). Every other printer gets the pages through the print system, which receives all pixels.
 * Still sent to the driver: a password-protected or restricted PDF (a printout never carried its protection, and a copy of
 * the file would either lose it or need its owner password), a PDF printer that was given a fixed output port, and
 * anything the exporter fails on.
 */
public partial class MainWindow
{
    private enum PdfPrintResult { UsePrinter, Saved, NotSaved }

    /// <summary>Self-test hook (group pdfpic): the file name instead of the Save dialog; returns null for Cancel.</summary>
    internal static Func<string> PrintPdfPathForTest;

    private static bool IsPdfPrinter(PrintQueue queue)
    {
        try { return IsPdfPrinter(queue?.QueueDriver?.Name, queue?.QueuePort?.Name); }
        catch (Exception ex) when (ex is PrintSystemException or InvalidOperationException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>By driver, so a renamed printer counts too; PORTPROMPT: is the port that asks for a file name.</summary>
    internal static bool IsPdfPrinter(string driver, string port) =>
        string.Equals(driver?.Trim(), "Microsoft Print To PDF", StringComparison.OrdinalIgnoreCase)
        && port?.Trim().StartsWith("PORTPROMPT:", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>Asks for a file name and writes the pages to it. pages: 0-based, null = all. NotSaved: cancelled, or the
    /// user was told why; UsePrinter: send the pages to the printer driver instead.</summary>
    private PdfPrintResult PrintToPdfFile(DocumentPaginator paginator, List<int> pages = null)
    {
        if (_pdfEdit?.Session.IsEncrypted == true) return PdfPrintResult.UsePrinter;
        if (!paginator.IsPageCountValid) paginator.ComputePageCount();
        if (pages != null && pages.SequenceEqual(Enumerable.Range(0, paginator.PageCount))) pages = null;
        Mouse.OverrideCursor = null;
        var file = AskPrintPdfPath();
        if (file == null) return PdfPrintResult.NotSaved;
        try
        {
            if (_path != null && string.Equals(Path.GetFullPath(file), Path.GetFullPath(_path), StringComparison.OrdinalIgnoreCase))
            {
                Alert($"\"{Path.GetFileName(file)}\" is the open document. Choose another name for the printout.", MessageBoxImage.Information);
                return PdfPrintResult.NotSaved;
            }
            Mouse.OverrideCursor = Cursors.Wait;
            string warning = null;
            if (_pdfEdit != null) warning = WritePdfEditPages(file, pages);
            else PdfExport.Write(pages == null ? paginator : new SubsetPaginator(paginator, pages), file, PrintedPdfInfo(pages));
            var count = pages?.Count ?? paginator.PageCount;
            Flash($"Saved {count} page{(count == 1 ? "" : "s")} to {Path.GetFileName(file)}" + (warning != null ? ". " + warning : ""));
            OpenSavedPdf(file); // MainWindow.Export.cs
            return PdfPrintResult.Saved;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Mouse.OverrideCursor = null;
            Services.Log.Error("Printing to a PDF file failed", ex);
            Alert($"The PDF couldn't be saved.\n\n{ex.Message}\n\nIf the file is open in a PDF viewer, close it and try again.", MessageBoxImage.Error);
            return PdfPrintResult.NotSaved;
        }
        catch (Exception ex) when (!(App.TestMode && ex is InvalidOperationException)) // (a self-test's Alert)
        {
            Services.Log.Error("Printing to a PDF file failed; using the printer driver", ex);
            return PdfPrintResult.UsePrinter;
        }
        finally { Mouse.OverrideCursor = null; }
    }

    private string AskPrintPdfPath()
    {
        if (PrintPdfPathForTest != null) return PrintPdfPathForTest();
        if (App.TestMode) throw new InvalidOperationException("Self-tests show no dialogs.");
        var dlg = new SaveFileDialog
        {
            Title = "Save Print Output As",
            Filter = "PDF (*.pdf)|*.pdf",
            DefaultExt = ".pdf",
            AddExtension = true,
            OverwritePrompt = true,
            FileName = DisplayName + ".pdf",
        };
        var folder = _path != null ? Path.GetDirectoryName(_path) : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (Directory.Exists(folder)) dlg.InitialDirectory = folder;
        return dlg.ShowDialog(this) == true ? dlg.FileName : null;
    }

    /// <summary>Title, bookmarks and links of the printed pages (BuildPdfInfo's page numbers mapped to a page range).</summary>
    private PdfExportInfo PrintedPdfInfo(List<int> pages)
    {
        var info = BuildPdfInfo();
        if (pages == null) return info;
        var map = new Dictionary<int, int>();
        for (int i = 0; i < pages.Count; i++) map.TryAdd(pages[i], i);
        var outline = info.Outline.Where(o => map.ContainsKey(o.PageIndex)).Select(o => o with { PageIndex = map[o.PageIndex] }).ToList();
        var links = info.Links.Where(l => map.ContainsKey(l.PageIndex) && (l.Uri != null || map.ContainsKey(l.TargetPage)))
            .Select(l => l with { PageIndex = map[l.PageIndex], TargetPage = l.Uri != null ? l.TargetPage : map[l.TargetPage] }).ToList();
        info.Outline.Clear();
        info.Outline.AddRange(outline);
        info.Links.Clear();
        info.Links.AddRange(links);
        return info;
    }

    /// <summary>Edit as PDF: the edited PDF, or some of its pages, with its text and pictures as they are. Returns the writer's warning.</summary>
    private string WritePdfEditPages(string file, List<int> pages)
    {
        var (bytes, warning) = BuildEditedPdf();
        if (pages != null)
            bytes = PdfMerger.Merge(new[] { new PdfMergeInput { Path = _path, Bytes = bytes, Pages = string.Join(",", pages.Select(p => p + 1)) } });
        PdfEditWriter.SaveAtomically(bytes, file);
        return warning;
    }
}
