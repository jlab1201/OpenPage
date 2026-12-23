using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Input;
using OpenPage.Controls;
using OpenPage.Dialogs;
using OpenPage.Document;

namespace OpenPage;

/*
 * File › Export › Create PDF (Phase 6). The printed pages (CreatePaginator: the screen's page breaks, headers/footers,
 * footnotes, list markers, revision markup) are written straight to a PDF by Document/PdfExport.cs (PDFsharp, MIT) -
 * no printer needed, real text with embedded font subsets, per-page sizes, title/author, bookmarks from headings and
 * link annotations for hyperlinks. If the direct writer fails, ExportPdf (MainWindow.xaml.cs) falls back to printing
 * to "Microsoft Print to PDF".
 */
public partial class MainWindow
{
    /// <summary>Save dialog + direct export. Returns false when the caller should fall back to the PDF printer.</summary>
    private bool ExportPdfDirect()
    {
        bool openAfter = _settings.OpenPdfAfterPublish;
        var folder = _path != null ? Path.GetDirectoryName(_path) : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        string file;
        try { file = PdfSaveDialog.Show(this, folder, DisplayName + ".pdf", ref openAfter); }
        catch (Exception ex)
        {
            Services.Log.Error("Publish as PDF dialog failed", ex);
            Alert($"The save dialog couldn't be opened.\n\n{ex.Message}", MessageBoxImage.Error);
            return true;
        }
        if (file == null) return true; // cancelled
        _settings.OpenPdfAfterPublish = openAfter;
        int pages;
        try
        {
            Mouse.OverrideCursor = Cursors.Wait;
            pages = ExportPdfTo(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Mouse.OverrideCursor = null;
            Alert($"The PDF couldn't be saved.\n\n{ex.Message}\n\nIf the file is open in a PDF viewer, close it and try again.", MessageBoxImage.Error);
            return true;
        }
        catch (Exception ex)
        {
            Mouse.OverrideCursor = null;
            Services.Log.Error("Direct PDF export failed", ex);
            return MessageBox.Show(this, $"The PDF couldn't be created directly.\n\n{ex.Message}\n\nPrint it to \"Microsoft Print to PDF\" instead?",
                       "OpenPage", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes;
        }
        finally { Mouse.OverrideCursor = null; }
        Flash($"Published {Path.GetFileName(file)} ({pages} page{(pages == 1 ? "" : "s")})");
        OpenSavedPdf(file);
        return true;
    }

    /// <summary>Self-test hook (group pdfpic): gets the file name instead of the PDF viewer.</summary>
    internal static Action<string> OpenPdfForTest;

    /// <summary>Opens a PDF just written by Create PDF, Save As or Print in the default PDF viewer, unless "Open file after
    /// publishing" (Create PDF's dialog) is off. Never fails: the file is already saved.</summary>
    private void OpenSavedPdf(string file)
    {
        if (!_settings.OpenPdfAfterPublish) return;
        if (!string.Equals(Path.GetExtension(file), ".pdf", StringComparison.OrdinalIgnoreCase)) return; // never run another file type
        if (OpenPdfForTest != null) { OpenPdfForTest(file); return; }
        if (App.TestMode) return;
        try { Process.Start(new ProcessStartInfo(Path.GetFullPath(file)) { UseShellExecute = true }); }
        catch (Exception ex)
        {
            Services.Log.Error("Opening the saved PDF failed", ex);
            Flash($"Saved {Path.GetFileName(file)}, but it couldn't be opened in a PDF viewer");
        }
    }

    /// <summary>Writes the current document to a PDF (no dialogs). Returns the number of pages.</summary>
    public int ExportPdfTo(string path)
    {
        if (_pdfEdit != null) return ExportPdfEditsTo(path); // Edit as PDF: the edited PDF itself (MainWindow.PdfEdit.cs)
        var paginator = CreatePaginator(); // repaginates first: _pages matches the printed pages
        var info = BuildPdfInfo();
        return PdfExport.Write(paginator, path, info);
    }

    /// <summary>Title/author, outline (headings) and hyperlink areas, located on the pages via the live layout.</summary>
    private PdfExportInfo BuildPdfInfo()
    {
        var info = new PdfExportInfo();
        try
        {
            var ctx = new FieldContext(this);
            info.Title = string.IsNullOrWhiteSpace(ctx.Title) ? DisplayName : ctx.Title;
            info.Author = ctx.Author;
        }
        catch (Exception) { info.Title = DisplayName; }
        if (_pages.Count == 0) return info;
        var pages = _pages;

        (int Page, Rect Rect)? Locate(Rect r)
        {
            if (r.IsEmpty || double.IsNaN(r.Top) || double.IsInfinity(r.Top)) return null;
            int i = PageIndexAt(r.Top + r.Height / 2);
            return (i, new Rect(r.X, r.Y - pages[i].Top, r.Width, r.Height));
        }
        Rect CaretRect(TextPointer p, LogicalDirection d = LogicalDirection.Forward)
        {
            try { return p?.GetCharacterRect(d) ?? Rect.Empty; }
            catch (Exception) { return Rect.Empty; }
        }

        try
        {
            foreach (var h in TocBuilder.CollectHeadings(Editor.Document, new TocOptions { MinLevel = 1, MaxLevel = 9 }))
            {
                var start = h.Paragraph.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
                if (Locate(CaretRect(start)) is { } at) info.Outline.Add(new PdfOutlineItem(h.Text, h.Level, at.Page, at.Rect.Top));
            }
        }
        catch (Exception) { info.Outline.Clear(); }

        try
        {
            foreach (var p in DocHelpers.AllParagraphs(Editor.Document.Blocks))
            {
                foreach (var link in FieldOps.FlatInlines(p.Inlines).OfType<Hyperlink>())
                {
                    var uri = link.NavigateUri;
                    if (uri == null) continue;
                    string web = null;
                    int targetPage = -1;
                    double targetY = 0;
                    if (uri.IsAbsoluteUri)
                    {
                        if (!SafeLinks.IsAllowed(uri)) continue; // only http / https / mailto become PDF link actions
                        web = uri.AbsoluteUri;
                    }
                    else if (uri.OriginalString.StartsWith('#'))
                    {
                        var b = FieldOps.FindBookmark(Editor.Document, uri.OriginalString[1..]);
                        if (b?.Start == null || Locate(CaretRect(b.Start.ElementEnd)) is not { } target) continue;
                        (targetPage, targetY) = (target.Page, target.Rect.Top);
                    }
                    else continue;
                    foreach (var line in LineRects(link.ContentStart, link.ContentEnd, CaretRect))
                        if (Locate(line) is { } at)
                            info.Links.Add(new PdfLinkArea(at.Page, at.Rect, web, targetPage, targetY));
                }
            }
        }
        catch (Exception) { info.Links.Clear(); }
        return info;
    }

    /// <summary>One rectangle per line a range covers (Editor coordinates).</summary>
    private static List<Rect> LineRects(TextPointer start, TextPointer end, Func<TextPointer, LogicalDirection, Rect> caret)
    {
        var rects = new List<Rect>();
        Rect line = Rect.Empty;
        void Add(Rect r)
        {
            if (r.IsEmpty || double.IsInfinity(r.Top)) return;
            if (!line.IsEmpty && Math.Abs(r.Top - line.Top) < 2 && Math.Abs(r.Bottom - line.Bottom) < 2 * Math.Max(1, r.Height))
            {
                line.Union(r);
                return;
            }
            if (!line.IsEmpty && line.Width > 0.5) rects.Add(line);
            line = r;
        }
        int guard = 0;
        for (var p = start.GetInsertionPosition(LogicalDirection.Forward); p != null && p.CompareTo(end) < 0 && guard++ < 5000;
             p = p.GetNextInsertionPosition(LogicalDirection.Forward))
            Add(caret(p, LogicalDirection.Forward));
        Add(caret(end.GetInsertionPosition(LogicalDirection.Backward), LogicalDirection.Backward));
        if (!line.IsEmpty && line.Width > 0.5) rects.Add(line);
        return rects;
    }

    #region Self-test

    partial void SelfTestPdf(Action<string, Func<bool>> step, string folder)
    {
        var tests = Path.GetFullPath(Path.Combine(folder, ".."));
        var log = new StringBuilder();
        foreach (var name in new[] { "sample.docx", "complex.docx", "notes.docx", "headers.docx", "fields.docx", "large.docx" })
        {
            var output = Path.Combine(folder, "pdf_" + Path.GetFileNameWithoutExtension(name) + ".pdf");
            string error = null;
            int written = -1, expected = -1;
            double ms = 0;
            List<Size> sizes = new();
            try
            {
                if (File.Exists(output)) File.Delete(output);
                OpenFile(Path.Combine(tests, name));
                RepaginateNow(true);
                var sw = Stopwatch.StartNew();
                written = ExportPdfTo(output);
                ms = sw.Elapsed.TotalMilliseconds;
                expected = _pages.Count;
                sizes = _pages.Select(p => new Size(p.Width, Math.Abs(p.Height - _page.Height) < 1 ? p.Height : _page.Height)).ToList();
            }
            catch (Exception ex) { error = ex.GetType().Name + ": " + ex.Message; }
            var bytes = File.Exists(output) ? File.ReadAllBytes(output) : Array.Empty<byte>();
            var text = Encoding.Latin1.GetString(bytes);
            var boxes = Regex.Matches(text, @"/MediaBox\s*\[\s*0\s+0\s+([\d.]+)\s+([\d.]+)\s*\]")
                             .Select(m => new Size(double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture),
                                                   double.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture))).ToList();
            int pageObjects = Regex.Matches(text, @"/Type\s*/Page(?![a-zA-Z])").Count;
            log.AppendLine($"{name}: {written} pages written, {expected} on screen, {bytes.Length / 1024} KB, {ms:F0} ms");

            step($"pdf: {name}: exported directly ({written} pages, {bytes.Length / 1024} KB, {ms:F0} ms){(error != null ? " - " + error : "")}",
                () => error == null && bytes.Length > 1000 && text.StartsWith("%PDF-1.") && text.TrimEnd().EndsWith("%%EOF")
                      && (text.Contains("trailer") || text.Contains("startxref")));
            step($"pdf: {name}: page count {pageObjects} equals Pages.Count {expected}", () => error == null && pageObjects == expected && written == expected);
            step($"pdf: {name}: page sizes match the page view", () =>
                error == null && boxes.Count == expected && boxes.Zip(sizes).All(z =>
                    Math.Abs(z.First.Width - z.Second.Width * 0.75) < 1 && Math.Abs(z.First.Height - z.Second.Height * 0.75) < 1));
            step($"pdf: {name}: fonts embedded as subsets with Unicode maps, document title set", () =>
                error == null && text.Contains("/FontFile") && text.Contains("/ToUnicode") && Regex.IsMatch(text, @"/BaseFont\s*/[A-Z]{6}\+")
                && text.Contains("/Title") && text.Contains("/Creator"));
            if (name == "sample.docx")
                step("pdf: sample.docx: web hyperlink becomes a link annotation", () =>
                    Regex.IsMatch(text, @"/Subtype\s*/Link") && Regex.IsMatch(text, @"/URI\s*\(https://example\.com/?\)"));
            if (name == "fields.docx")
                step("pdf: fields.docx: headings become bookmarks; TOC entries link inside the document", () =>
                    text.Contains("/Outlines") && Regex.IsMatch(text, @"/Count\s*-?\d") && Regex.IsMatch(text, @"/Dest\s*\[|/GoTo"));
            if (name == "large.docx")
                step($"pdf: large.docx: exported in {ms:F0} ms (< 20 s)", () => error == null && ms < 20000);
        }
        // A printer-free export must not depend on the PDF printer, and a failed export leaves no file behind.
        step("pdf: export to an unwritable path fails cleanly (no partial file)", () =>
        {
            var bad = Path.Combine(folder, "pdf_sample.pdf", "x.pdf"); // the parent "folder" is a file
            try { ExportPdfTo(bad); return false; }
            catch (Exception) { return !File.Exists(bad); }
        });
        try { File.WriteAllText(Path.Combine(folder, "pdf_export.txt"), log.ToString()); } catch (Exception) { }
    }

    #endregion
}
