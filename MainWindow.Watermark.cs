using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using OpenPage.Dialogs;
using OpenPage.Document;
using OpenPage.Document.Pdf;
using OpenPage.Document.PdfEdit;
using OpenPage.Document.Shapes;
using PdfSharpReader = PdfSharp.Pdf.IO.PdfReader;

namespace OpenPage;

/*
 * Watermark Remover.
 *  - PDF (Edit as PDF › PDF tab › Remove Watermark): the PDF as it is now (with unsaved edits) is scanned on a worker
 *    (Document/PdfEdit/PdfWatermarks.cs Detect), the candidates are shown in Dialogs/WatermarkDialog.cs with a before /
 *    after preview of a page (WatermarkPreviewer: Windows' renderer; the "after" is a one-page PDF with the chosen items
 *    removed), and the ticked ones (nothing is ticked when it opens) are removed from all pages or a page range
 *    (PdfWatermarks.Remove). The previewer also samples the rendered page under an item's text (Contrast): text that
 *    can't be told from what is behind it is flagged "Hidden from view". The result is never written over the open file
 *    silently: Save As suggests "<name> (no watermark).pdf" (writing over the original asks first); the saved file then
 *    becomes the open PDF (reloaded and rendered again) and is scanned once more to report anything still found.
 *  - PDF conversion: "Leave out watermarks" of the open dialog (MainWindow.Pdf.cs, Document/PdfReader.cs).
 *  - Word documents (Layout › Watermark › Remove Watermark): Word puts its watermarks in the headers as a VML or DrawingML
 *    shape (ids like PowerPlusWaterMarkObject / WordPictureWatermark, or a name with "Watermark"), or as a large picture
 *    behind the text; those are taken out of every header (which is then written again on save), like Remove Page Numbers.
 * Self-test: MainWindow.WatermarkTest.cs.
 */
public partial class MainWindow
{
    /// <summary>Self-test: where Remove Watermark saves in test mode (null = the suggested name next to the PDF).</summary>
    public string TestWatermarkSavePath { get; set; }
    /// <summary>Self-test: the last scan and what the removal reported.</summary>
    public WatermarkScan LastWatermarkScan { get; private set; }
    public string LastWatermarkMessage { get; private set; }

    private void PdfRemoveWatermark_Click(object sender, RoutedEventArgs e) => RemovePdfWatermarksInteractive();

    /// <summary>Scans the open PDF (with its unsaved edits) for watermarks. Null when not in PDF mode.</summary>
    public (WatermarkScan Scan, byte[] Bytes) ScanPdfWatermarks()
    {
        if (_pdfEdit == null) return (null, null);
        var (bytes, _) = BuildEditedPdf();
        var password = _pdfEdit.Session.Password;
        var scan = WaitWithFrame(Task.Run(() => { PdfLimits.Validate(bytes); return PdfLimits.RunWithLargeStack(() => PdfWatermarks.Detect(bytes, password)); }), "Looking for watermarks...");
        LastWatermarkScan = scan;
        return (scan, bytes);
    }

    /// <summary>The Remove Watermark dialog: scans the PDF (with its unsaved edits) while it is open, then removes the ticked items.</summary>
    private void RemovePdfWatermarksInteractive()
    {
        if (_pdfEdit == null) return;
        var password = _pdfEdit.Session.Password;
        byte[] bytes;
        try { (bytes, _) = BuildEditedPdf(); }
        catch (Exception ex)
        {
            Alert("The PDF couldn't be checked for watermarks.\n\n" + ex.Message, MessageBoxImage.Warning);
            return;
        }
        // the dialog opens at once with a progress indicator; the scan runs on a background thread (Cancel stops it)
        Func<Action<int, int>, System.Threading.CancellationToken, WatermarkScan> scanner = (progress, cancel) =>
        {
            PdfLimits.Validate(bytes); // size / decompression bombs: PdfLimitException's friendly message (the dialog shows it)
            return PdfLimits.RunWithLargeStack(() => PdfWatermarks.Detect(bytes, password, progress, cancel));
        };
        WatermarkDialog dlg;
        using (var previewer = new WatermarkPreviewer(bytes, password))
        {
            dlg = new WatermarkDialog(null, Path.GetFileName(_path ?? "PDF"), previewer.Render, -1, scanner, _settings, previewer.Contrast) { Owner = this };
            dlg.ShowDialog();
        }
        var scan = dlg.Scan;
        if (scan == null) return; // cancelled during the scan, or it failed (the dialog said why)
        LastWatermarkScan = scan;
        if (dlg.Outcome == WatermarkDialogOutcome.Remove) RemovePdfWatermarks(bytes, scan, dlg.Chosen, dlg.PageScope, null);
    }

    /// <summary>Removes the chosen watermarks from the PDF bytes, saves the result as a new file (savePath, or Save As with
    /// " (no watermark)") and opens it in place of the current PDF. False when cancelled or failed.</summary>
    /// <param name="removePassword">The copy is saved without the PDF's password (null: asked when the PDF has one).</param>
    public bool RemovePdfWatermarks(byte[] bytes, WatermarkScan scan, IReadOnlyCollection<WatermarkCandidate> chosen, ICollection<int> pages, string savePath,
                                    bool? removePassword = null)
    {
        if (_pdfEdit == null || chosen.Count == 0) return false;
        var password = _pdfEdit.Session.Password;
        var strip = removePassword ?? (_pdfEdit.Session.IsEncrypted && !App.TestMode &&
            MessageBox.Show(this, "This PDF is password-protected. Save the version without watermarks without the password too?",
                "Remove Watermark", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes);
        strip &= _pdfEdit.Session.IsEncrypted;
        string ownerPassword = _pdfEdit.Session.OwnerPassword; // verified earlier in this session, else null
        // Like Remove Password: saving a restricted PDF without its protection needs its owner password (permissions-only, or
        // opened with only the open password); it's asked and checked, Cancel removes nothing.
        if (strip && !_pdfEdit.Session.HasOwnerRights
            && (_pdfEdit.Session.IsPermissionsOnly || WaitWithFrame(Task.Run(() => PdfLimits.RunWithLargeStack(() => PdfEditWriter.HasRestrictions(bytes, password))), "Checking the PDF's permissions..."))
            && !AskVerifiedOwnerPassword(out ownerPassword)) return false; // MainWindow.Password.cs
        // Like Save: a copy that keeps the password must keep a restricted file's permissions too, which needs its owner password
        // (asked and checked; Cancel removes nothing). PdfWatermarks.Remove then writes AES-256 with the same permission flags.
        if (!strip && _pdfEdit.Session.IsEncrypted && !_pdfEdit.Session.HasOwnerRights
            && WaitWithFrame(Task.Run(() => PdfLimits.RunWithLargeStack(() => PdfEditWriter.RequiresOwnerPasswordToSave(bytes, password))), "Checking the PDF's permissions...")
            && !AskVerifiedOwnerPassword(out ownerPassword, forSave: true)) return false;
        try
        {
            var (result, count, warning) = WaitWithFrame(Task.Run(() => PdfLimits.RunWithLargeStack(() =>
            {
                PdfLimits.Validate(bytes);
                var r = PdfWatermarks.Remove(bytes, password, chosen, pages, out var n, out var w, ownerPassword);
                if (strip && n > 0) r = PdfEditWriter.RemoveProtection(r, ownerPassword ?? password, out _); // saved without the password
                return (r, n, w);
            })), "Removing watermarks...");
            if (count == 0) { Flash("Nothing was removed: the chosen items aren't on the pages you chose."); return false; }
            var path = savePath ?? AskWatermarkSavePath();
            if (path == null) return false;
            Mouse.OverrideCursor = Cursors.Wait;
            PdfEditWriter.SaveAtomically(result, path);
            // the new file becomes the open PDF (pages rendered again); a new scan reports anything still found
            WaitWithFrame(_pdfEdit.Session.ReloadAsync(PdfEditWriter.ViewCopyOf(result), path, withoutPassword: strip), "Reloading..."); // AES-256: the AES-128 working copy
            if (strip) password = null;
            _pdfEdit.Reset();
            PdfView.Reload();
            _path = path;
            _dirty = false;
            OnSaved(path);
            UpdateTitle();
            var after = WaitWithFrame(Task.Run(() => PdfLimits.RunWithLargeStack(() => PdfWatermarks.Detect(result, password))), "Checking the result...");
            var left = chosen.Where(c => after.All.Any(a => a.Key == c.Key && a.Hits.Any(h => pages == null || pages.Contains(h.Page)))).ToList();
            LastWatermarkScan = after;
            LastWatermarkMessage = $"Removed {count} watermark item{(count == 1 ? "" : "s")} and saved {Path.GetFileName(path)}"
                                   + (left.Count == 0 ? "" : $"; {left.Count} of the chosen item{(left.Count == 1 ? " is" : "s are")} still found");
            Flash(LastWatermarkMessage);
            if (warning != null && !App.TestMode) MessageBox.Show(this, "The PDF was saved.\n\n" + warning, "OpenPage", MessageBoxButton.OK, MessageBoxImage.Information);
            return true;
        }
        catch (Exception ex)
        {
            Mouse.OverrideCursor = null;
            Alert($"The watermarks couldn't be removed.\n\n{ex.Message}", MessageBoxImage.Error);
            return false;
        }
        finally { Mouse.OverrideCursor = null; }
    }

    /// <summary>Save As for the cleaned PDF: "<name> (no watermark).pdf" next to it; writing over the open file asks first.</summary>
    private string AskWatermarkSavePath()
    {
        var dir = Path.GetDirectoryName(_path ?? "") is { Length: > 0 } d ? d : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var name = Path.GetFileNameWithoutExtension(_path ?? "Document") + " (no watermark).pdf";
        if (App.TestMode) return TestWatermarkSavePath ?? Path.Combine(dir, name);
        var dlg = new Microsoft.Win32.SaveFileDialog { Title = "Save the PDF without watermarks", Filter = "PDF (*.pdf)|*.pdf", FileName = name, InitialDirectory = dir, AddExtension = true, DefaultExt = ".pdf" };
        if (dlg.ShowDialog(this) != true) return null;
        if (_path != null && string.Equals(Path.GetFullPath(dlg.FileName), Path.GetFullPath(_path), StringComparison.OrdinalIgnoreCase)
            && MessageBox.Show(this, $"Replace the original \"{Path.GetFileName(_path)}\" with the version without watermarks?\n\nThe original can't be recovered afterwards.",
                               "Remove Watermark", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return null;
        return dlg.FileName;
    }

    /// <summary>The dialog's before / after images of a page (Windows' renderer, at the width the dialog asks for: its zoom;
    /// the "before" renders are cached by page and width).</summary>
    private sealed class WatermarkPreviewer : IDisposable
    {
        private readonly WinPdfDocument _win;
        private readonly PdfSharp.Pdf.PdfDocument _import;
        private readonly Dictionary<(int Page, int Width), ImageSource> _before = new();

        public WatermarkPreviewer(byte[] bytes, string password)
        {
            try { _win = WinPdfDocument.LoadForView(bytes, password); } catch (Exception) { _win = null; }
            try
            {
                PdfLimits.Validate(bytes);
                _import = PdfLimits.RunWithLargeStack(() => PdfSharpReader.Open(new MemoryStream(bytes), password, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import));
            }
            catch (Exception) { _import = null; }
        }

        public (ImageSource Before, ImageSource After) Render(int page, IReadOnlyList<WatermarkCandidate> chosen, int width)
        {
            if (_win == null || page < 0 || page >= _win.PageCount) return (null, null);
            var size = _win.PageSize(page);
            int w = Math.Clamp(width, 120, 2400), h = Math.Max(1, (int)Math.Round((double)w * size.Height / Math.Max(1, size.Width)));
            if (!_before.TryGetValue((page, w), out var before))
            {
                if (_before.Count >= 12) _before.Clear(); // big renders: keep only a few
                _before[(page, w)] = before = _win.Render(page, w, h);
            }
            if (_import == null || !chosen.Any(c => c.Hits.Any(x => x.Page == page))) return (before, before);
            using var one = WinPdfDocument.Load(PdfLimits.RunWithLargeStack(() => PdfWatermarks.PreviewPage(_import, page, chosen)));
            return (before, one.Render(0, w, h));
        }

        // the page rendered for Contrast (one at a time; the dialog asks page by page)
        private int _samplePage = -1, _sampleW, _sampleH;
        private byte[] _sample;

        /// <summary>The contrast of the rendered page in an area (fractions of the shown page from its top-left): the ratio of
        /// the lightest to the darkest relative luminance there ((L1 + 0.05) / (L2 + 0.05), 98th / 2nd percentile), about 1 when
        /// it is all one colour - text drawn in the colour of what is behind it. NaN when it can't be told.</summary>
        public double Contrast(int page, Rect area)
        {
            if (_win == null || page < 0 || page >= _win.PageCount || area.IsEmpty) return double.NaN;
            if (_samplePage != page || _sample == null)
            {
                var size = _win.PageSize(page);
                _sampleW = 1000;
                _sampleH = Math.Max(1, (int)Math.Round(_sampleW * size.Height / Math.Max(1, size.Width)));
                var bmp = new System.Windows.Media.Imaging.FormatConvertedBitmap(_win.Render(page, _sampleW, _sampleH), PixelFormats.Bgra32, null, 0);
                _sampleW = bmp.PixelWidth;
                _sampleH = bmp.PixelHeight;
                _sample = new byte[_sampleW * _sampleH * 4];
                bmp.CopyPixels(_sample, _sampleW * 4, 0);
                _samplePage = page;
            }
            int x0 = (int)Math.Floor(Math.Clamp(area.Left, 0, 1) * _sampleW), x1 = (int)Math.Ceiling(Math.Clamp(area.Right, 0, 1) * _sampleW);
            int y0 = (int)Math.Floor(Math.Clamp(area.Top, 0, 1) * _sampleH), y1 = (int)Math.Ceiling(Math.Clamp(area.Bottom, 0, 1) * _sampleH);
            if (x1 - x0 < 2 || y1 - y0 < 2) return double.NaN;
            static double Lin(byte v) { double c = v / 255.0; return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4); }
            var lums = new List<double>((x1 - x0) * (y1 - y0));
            for (int y = y0; y < y1; y++)
                for (int x = x0; x < x1; x++)
                {
                    int i = (y * _sampleW + x) * 4;
                    lums.Add(0.0722 * Lin(_sample[i]) + 0.7152 * Lin(_sample[i + 1]) + 0.2126 * Lin(_sample[i + 2]));
                }
            lums.Sort();
            double lo = lums[(int)(lums.Count * 0.02)], hi = lums[Math.Min(lums.Count - 1, (int)(lums.Count * 0.98))];
            return (hi + 0.05) / (lo + 0.05);
        }

        public void Dispose() => _win?.Dispose();
    }

    #region Word documents

    private static readonly Regex WordWatermark = new(@"PowerPlus\w*WaterMark|WordPictureWatermark|\b(id|name|alt|title)=""[^""]*water\s*mark", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex BehindText = new(@"behindDoc=""(1|true)""|z-index:\s*-", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private void Watermark_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = (UIElement)sender, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        var remove = new MenuItem
        {
            Header = "_Remove Watermark",
            ToolTip = "Remove the watermark (text or picture behind the text) from every header.\n" +
                      "Only remove watermarks from documents you own or have permission to modify.",
            IsEnabled = !IsEditLocked, // a protected document: not until its password is entered (MainWindow.Password.cs)
        };
        remove.Click += (_, _) =>
        {
            if (MessageBox.Show(this, "Only remove watermarks from documents you own or have permission to modify.\n\n" +
                                      "Remove the watermark from every header of this document?",
                    "Remove Watermark", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
                RemoveDocxWatermarks();
        };
        menu.Items.Add(remove);
        menu.IsOpen = true;
    }

    /// <summary>Layout › Watermark › Remove Watermark: removes Word-style watermarks from every header/footer. Returns how many.</summary>
    public int RemoveDocxWatermarks()
    {
        if (IsPdfEditMode) { RemovePdfWatermarksInteractive(); return 0; }
        if (RefuseWhileLocked()) return 0; // a protected .docx (MainWindow.Password.cs)
        var contents = _sections.Ordered(Editor.Document).SelectMany(s => s.HeadersFooters.Values).Where(c => c?.Document != null).Distinct().ToList();
        int removed = 0;
        foreach (var c in contents)
        {
            var inBox = _hfBox != null && _hfBox.Document == c.Document;
            if (inBox) _hfBox.BeginChange();
            try
            {
                var found = WatermarkElements(c.Document).ToList();
                foreach (var el in found)
                {
                    if (el is Inline inline) inline.SiblingInlines?.Remove(inline);
                    else if (el is Block block) block.SiblingBlocks?.Remove(block);
                }
                if (found.Count > 0) { c.IsDirty = true; removed += found.Count; }
            }
            finally
            {
                if (inBox) _hfBox.EndChange();
            }
        }
        if (removed == 0) { Flash("This document has no watermark to remove."); return 0; }
        MarkDirty();
        RefreshHeadersFooters();
        Flash(removed == 1 ? "Removed the watermark" : $"Removed {removed} watermarks");
        return removed;
    }

    /// <summary>The watermark containers of a header/footer: Word's watermark shapes, and large pictures / shapes behind the text.</summary>
    private IEnumerable<TextElement> WatermarkElements(FlowDocument doc)
    {
        foreach (var p in DocHelpers.AllParagraphs(doc.Blocks))
            foreach (var c in Containers(p.Inlines))
                if (IsWordWatermark(c.Child)) yield return c;
        foreach (var b in AllBlockContainers(doc.Blocks))
            if (IsWordWatermark(b.Child)) yield return b;
    }

    private static IEnumerable<InlineUIContainer> Containers(InlineCollection inlines)
    {
        foreach (var i in inlines.ToList())
        {
            if (i is InlineUIContainer c) yield return c;
            else if (i is Span s) foreach (var inner in Containers(s.Inlines)) yield return inner;
        }
    }

    private static IEnumerable<BlockUIContainer> AllBlockContainers(BlockCollection blocks)
    {
        foreach (var b in blocks.ToList())
        {
            if (b is BlockUIContainer c) yield return c;
            else if (b is Section s) foreach (var inner in AllBlockContainers(s.Blocks)) yield return inner;
            else if (b is Table t)
                foreach (var cell in t.RowGroups.SelectMany(g => g.Rows).SelectMany(r => r.Cells))
                    foreach (var inner in AllBlockContainers(cell.Blocks)) yield return inner;
        }
    }

    private bool IsWordWatermark(UIElement child)
    {
        var xml = child switch
        {
            OpaqueElement o => o.Xml,
            ShapeElement { Tag: ShapeData d } => d.OriginalXml,
            Image { Tag: ImageData d } => d.OriginalRunXml,
            _ => null,
        };
        if (string.IsNullOrEmpty(xml)) return false;
        if (WordWatermark.IsMatch(xml)) return true;
        // a large picture or shape behind the text (a watermark inserted another way)
        var width = child is FrameworkElement fe ? (double.IsNaN(fe.Width) ? fe.ActualWidth : fe.Width) : 0;
        return BehindText.IsMatch(xml) && width >= _page.Width * 0.4;
    }

    #endregion
}
