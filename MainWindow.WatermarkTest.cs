using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DocumentFormat.OpenXml.Packaging;
using OpenPage.Dialogs;
using OpenPage.Document;
using OpenPage.Document.PdfEdit;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace OpenPage;

/*
 * Self-test of the Watermark Remover (MainWindow.Watermark.cs, Document/PdfEdit/PdfWatermarks.cs, Dialogs/WatermarkDialog.cs).
 * Test PDFs (PDFsharp, deterministic, three pages each, tests/out/wm_*.pdf): a creator-tagged watermark (/Artifact /Watermark),
 * a watermark layer (OCG "Watermark"), /Watermark annotations (and one /Stamp), a semi-transparent picture on every page, a
 * diagonal grey "CONFIDENTIAL" drawn with XGraphics, a see-through diagonal band of paths, and a control file with a running
 * header and its rule, a "Company Confidential" footer and a small logo on every page that must not be checked by default
 * (the header and footer are one Header / footer candidate each); also a 30-page report (wm_running.pdf: a running header
 * whose section title changes per page, a page-number footer, big black body headings like "Sample Results" that must not
 * be listed; removing the header / footer leaves the rest of every page pixel-identical), a one-page PDF with a tagged
 * /Artifact /Pagination header and footer (wm_tagfoot.pdf) and the dialog's bulk selection with 5000 rows (virtualized);
 * the dialog's categories (wm_mixed.pdf: a light box with its text is one Graphics item, removed together; "SAMPLE PAGE"
 * is Body), the Select all and category tick boxes (collapsed too), and Search (wm_search.pdf: a line drawn by
 * several operators is one row with its full text and pages; ticks kept across searches; a line sharing one TJ with
 * other text is removed glyph by glyph; everything else pixel-identical).
 * For each: detection, removal, PdfPig text
 * (watermark gone, body intact), Windows' renderer (the watermark area is white afterwards; wm_*_before/after.png), then
 * the dialog (nothing ticked on open, search = the category rows, hidden text, the outline against the ink), a page range, the PDF conversion option and Layout › Watermark › Remove Watermark of a .docx
 * with a Word (VML PowerPlusWaterMarkObject) watermark. OPENPAGE_SELFTEST_ONLY=watermark runs only these steps.
 * Report: tests/out/watermark.txt.
 */
public partial class MainWindow
{
    partial void SelfTestWatermark(Action<string, Func<bool>> step, string folder)
    {
        string F(string name) => Path.Combine(folder, name);
        var report = new StringBuilder();
        void Log(string s) { report.AppendLine(s); try { File.WriteAllText(F("watermark.txt"), report.ToString()); } catch (Exception) { } }
        bool Until(Func<bool> condition, int timeoutMs = 20000)
        {
            var sw = Stopwatch.StartNew();
            while (!condition())
            {
                if (sw.ElapsedMilliseconds > timeoutMs) return false;
                var frame = new DispatcherFrame();
                var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(15) };
                timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
                timer.Start();
                Dispatcher.PushFrame(frame);
            }
            return true;
        }
        // a picture of a shown dialog (off-screen) into OPENPAGE_WM_SHOTS
        // (tipRow: its "?" tooltip is drawn under its icon, as it shows when the icon is clicked)
        void ShotDialog(WatermarkDialog d, string name, WatermarkRow tipRow = null, string dirVariable = "OPENPAGE_WM_SHOTS")
        {
            var dir = Environment.GetEnvironmentVariable(dirVariable);
            if (string.IsNullOrEmpty(dir)) return;
            try
            {
                Directory.CreateDirectory(dir);
                Until(() => false, 500);
                d.UpdateLayout();
                var content = (FrameworkElement)d.Content;
                int w = (int)Math.Ceiling(d.ActualWidth), h = (int)Math.Ceiling(d.ActualHeight);
                var inner = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
                inner.Render(content);
                RenderTargetBitmap tipImage = null;
                var tipAt = new Point(40, 160);
                if (tipRow?.Tip != null)
                {
                    var tb = new TextBlock { Text = tipRow.Tip, TextWrapping = TextWrapping.Wrap, MaxWidth = 480, FontFamily = new FontFamily("Segoe UI"), FontSize = 12, Foreground = Brushes.Black };
                    var tip = new Border { Child = tb, Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xFF, 0xF4)), BorderBrush = Brushes.Gray, BorderThickness = new Thickness(1), Padding = new Thickness(8, 6, 8, 6) };
                    tip.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    tip.Arrange(new Rect(tip.DesiredSize));
                    tipImage = new RenderTargetBitmap((int)Math.Ceiling(tip.DesiredSize.Width), (int)Math.Ceiling(tip.DesiredSize.Height), 96, 96, PixelFormats.Pbgra32);
                    tipImage.Render(tip);
                    void FindIcon(DependencyObject o)
                    {
                        if (o is Button { Tag: "info" } b && b.DataContext == tipRow && b.IsVisible) tipAt = b.TransformToAncestor(content).Transform(new Point(0, b.ActualHeight + 2));
                        for (int k = 0; k < VisualTreeHelper.GetChildrenCount(o); k++) FindIcon(VisualTreeHelper.GetChild(o, k));
                    }
                    FindIcon(content);
                }
                var dv = new DrawingVisual();
                using (var dc = dv.RenderOpen())
                {
                    dc.DrawRectangle(d.Background, null, new Rect(0, 0, w, h));
                    dc.DrawImage(inner, new Rect(0, 0, w, h));
                    if (tipImage != null) dc.DrawImage(tipImage, new Rect(Math.Min(tipAt.X, w - tipImage.Width), Math.Min(tipAt.Y, h - tipImage.Height), tipImage.Width, tipImage.Height));
                }
                var full = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
                full.Render(dv);
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(full));
                using var fs = File.Create(Path.Combine(dir, name));
                enc.Save(fs);
            }
            catch (Exception ex) { Log("shot " + name + ": " + ex.Message); }
        }
        string PigText(string path, int page)
        {
            using var pig = UglyToad.PdfPig.PdfDocument.Open(path);
            return Norm(string.Concat(pig.GetPage(page + 1).Letters.Select(l => l.Value)));
        }
        int PigPages(string path) { using var pig = UglyToad.PdfPig.PdfDocument.Open(path); return pig.NumberOfPages; }
        // ink pixels (any channel below 235) in an area given in points from the top-left, page rendered at 1 px per point
        (int Ink, BitmapSource Bmp) Ink(byte[] pdf, int page, Int32Rect area)
        {
            using var win = WinPdfDocument.Load(pdf);
            var bmp = win.Render(page, 612, 792);
            var px = Pixels(bmp);
            int ink = 0;
            for (int y = area.Y; y < area.Y + area.Height; y++)
                for (int x = area.X; x < area.X + area.Width; x++)
                {
                    int i = (y * bmp.PixelWidth + x) * 4;
                    if (px[i] < 235 || px[i + 1] < 235 || px[i + 2] < 235) ink++;
                }
            return (ink, bmp);
        }
        void Png(BitmapSource bmp, string name)
        {
            try
            {
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(bmp));
                using var fs = File.Create(F(name));
                enc.Save(fs);
            }
            catch (Exception) { }
        }
        var middle = new Int32Rect(90, 215, 432, 400);   // where the test watermarks are (no body text there)
        var top = new Int32Rect(60, 50, 500, 120);       // the body text

        try { WatermarkTestFiles.Generate(folder); }
        catch (Exception ex) { step($"watermark: generate test PDFs - {ex.GetType().Name}: {ex.Message}", () => false); return; }
        step("watermark: test PDFs generated (tagged, layer, annotation, picture, text, vector, control) and readable by PdfPig",
            () => WatermarkTestFiles.Names.All(n => File.Exists(F($"wm_{n}.pdf")) && PigPages(F($"wm_{n}.pdf")) == 3));

        // ---------------------------------------------------------------- detection and removal per kind
        var expect = new (string Name, WatermarkKind Kind, string Text)[]
        {
            ("tagged", WatermarkKind.Tagged, "TAGGED MARK"),
            ("layer", WatermarkKind.Layer, "LAYER MARK"),
            ("annot", WatermarkKind.Annotation, null),
            ("image", WatermarkKind.Picture, null),
            ("text", WatermarkKind.Text, "CONFIDENTIAL"),
            ("vector", WatermarkKind.Drawing, null),
        };
        foreach (var (name, kind, text) in expect)
        {
            var src = F($"wm_{name}.pdf");
            var clean = F($"wm_{name}_clean.pdf");
            WatermarkScan scan = null;
            step($"watermark ({name}): detected as {kind} on all 3 pages, the one likely watermark (says so in its signals); nothing is ticked", () =>
            {
                scan = PdfWatermarks.Detect(File.ReadAllBytes(src), null);
                foreach (var c in scan.Candidates) Log($"{name}: {c}");
                var rec = scan.Recommended.ToList();
                return rec.Count == 1 && rec[0].Kind == kind && rec[0].Pages.SetEquals(new[] { 0, 1, 2 }) && !rec[0].Selected && rec[0].Reasons.StartsWith("likely watermark")
                       && scan.Candidates.All(c => !c.Selected)
                       && (text == null || rec[0].Text.Contains(text) || rec[0].Description.Contains(text));
            });
            step($"watermark ({name}): removed - PdfPig reads the file, the watermark text is gone, the body text is intact", () =>
            {
                if (scan == null) return false;
                var bytes = PdfWatermarks.Remove(File.ReadAllBytes(src), null, scan.Recommended.ToList(), null, out var count, out var warning);
                File.WriteAllBytes(clean, bytes);
                bool ok = PigPages(clean) == 3 && count >= 3 && warning == null;
                for (int p = 0; p < 3; p++)
                {
                    var before = PigText(src, p);
                    var after = PigText(clean, p);
                    ok &= after.Contains(Norm($"Body text of page {p + 1}")) && after.Contains(Norm("second line of the body")) && (text == null || !after.Contains(text.Replace(" ", "")) && !after.Contains(text));
                    if (text != null) ok &= before.Replace(" ", "").Contains(text.Replace(" ", ""));
                }
                var again = PdfWatermarks.Detect(bytes, null);
                Log($"{name}: removed {count} items; after: {again.Candidates.Count} candidates, {again.Recommended.Count()} recommended");
                return ok && !again.Recommended.Any();
            });
            step($"watermark ({name}): rendered, the watermark area is white afterwards and the body text looks the same", () =>
            {
                if (!File.Exists(clean)) return false;
                var b = Ink(File.ReadAllBytes(src), 0, middle);
                var a = Ink(File.ReadAllBytes(clean), 0, middle);
                var bt = Ink(File.ReadAllBytes(src), 0, top);
                var at = Ink(File.ReadAllBytes(clean), 0, top);
                Png(b.Bmp, $"wm_{name}_before.png");
                Png(a.Bmp, $"wm_{name}_after.png");
                Log($"{name}: watermark area ink {b.Ink} -> {a.Ink}; body area ink {bt.Ink} -> {at.Ink}");
                return b.Ink > 300 && a.Ink < 10 && bt.Ink > 300 && Math.Abs(bt.Ink - at.Ink) <= bt.Ink * 0.02;
            });
        }
        step("watermark (layer): the layer is switched off in the default configuration after removal from all pages", () =>
        {
            var doc = PdfSharp.Pdf.IO.PdfReader.Open(F("wm_layer_clean.pdf"), PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
            var oc = PdfTextScanner.Resolve(doc.Internals.Catalog.Elements["/OCProperties"]) as PdfDictionary;
            var d = PdfTextScanner.Resolve(oc?.Elements["/D"]) as PdfDictionary;
            var off = PdfTextScanner.Resolve(d?.Elements["/OFF"]) as PdfArray;
            var on = PdfTextScanner.Resolve(d?.Elements["/ON"]) as PdfArray;
            return off?.Elements.Count == 1 && (on == null || on.Elements.Count == 0);
        });
        step("watermark (annot): the watermark annotations are gone, the stamp is listed unchecked and stays", () =>
        {
            var scan = PdfWatermarks.Detect(File.ReadAllBytes(F("wm_annot.pdf")), null);
            var stamp = scan.Candidates.FirstOrDefault(c => c.Kind == WatermarkKind.Stamp);
            var doc = PdfSharp.Pdf.IO.PdfReader.Open(F("wm_annot_clean.pdf"), PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
            var subtypes = Enumerable.Range(0, 3).SelectMany(p => (PdfTextScanner.Resolve(doc.Pages[p].Elements["/Annots"]) as PdfArray)?.Elements
                .Select(a => (PdfTextScanner.Resolve(a) as PdfDictionary)?.Elements.GetName("/Subtype")) ?? Enumerable.Empty<string>()).ToList();
            Log($"annot: stamp {stamp}; annotations left: {string.Join(", ", subtypes)}");
            return stamp is { Recommended: false, Selected: false } && subtypes.SequenceEqual(new[] { "/Stamp" });
        });

        // ---------------------------------------------------------------- control file: headers, footers and a logo
        WatermarkScan control = null;
        step("watermark (control): the running header and the \"Company Confidential\" footer are one Header / footer candidate each, unchecked; nothing recommended; the logo, the rule and the repeated body lines are listed only as \"less likely\" (after them)", () =>
        {
            control = PdfWatermarks.Detect(File.ReadAllBytes(F("wm_control.pdf")), null);
            foreach (var c in control.Candidates) Log($"control: {c} - {c.Reasons}");
            var hf = control.Candidates.Where(c => c.Kind == WatermarkKind.HeaderFooter).ToList();
            var header = hf.Where(c => c.Description.StartsWith("Header")).ToList();
            var footer = hf.Where(c => c.Description.StartsWith("Footer")).ToList();
            return !control.Recommended.Any() && control.Candidates.All(c => !c.Selected) && hf.Count == 2
                   && header.Count == 1 && header[0].Text.Contains("ACME") && header[0].Pages.SetEquals(new[] { 0, 1, 2 })
                   && footer.Count == 1 && footer[0].Text.Contains("Company Confidential") && footer[0].Description.Contains("Page # of #") && footer[0].Pages.SetEquals(new[] { 0, 1, 2 })
                   && !control.Candidates.Any(c => c.Kind != WatermarkKind.HeaderFooter && (c.Text.Contains("ACME") || c.Text.Contains("Company Confidential")))
                   && control.Candidates.Take(2).All(c => c.Kind == WatermarkKind.HeaderFooter)
                   && control.Candidates.Where(c => c.Kind != WatermarkKind.HeaderFooter).All(c => c.LessLikely && !c.Recommended && c.Reasons.StartsWith("less likely"))
                   && control.Candidates.Count(c => c.Kind is WatermarkKind.Drawing or WatermarkKind.Picture) == 2;
        });
        step("watermark (control): the conversion (Leave out watermarks on) keeps the logo and leaves nothing out", () =>
        {
            var left = new List<string>();
            var bytes = File.ReadAllBytes(F("wm_control.pdf"));
            return ReferenceEquals(PdfReader.WithoutWatermarks(bytes, null, left), bytes) && left.Count == 0;
        });

        // ---------------------------------------------------------------- headers and footers in a long report
        var running = F("wm_running.pdf");
        WatermarkScan runScan = null;
        step("watermark (30-page report): the running header (section title changes per page) is ONE candidate, the footer one more; big black headings like \"Sample Results\" are listed only as \"less likely\" (after them, one row each)", () =>
        {
            WatermarkTestFiles.Running(running);
            var sw = Stopwatch.StartNew();
            runScan = PdfWatermarks.Detect(File.ReadAllBytes(running), null);
            foreach (var c in runScan.Candidates) Log($"running: {c} - {c.Reasons}");
            Log($"running: {runScan.Candidates.Count} listed, {runScan.Hidden} hidden, {runScan.All.Count} groups, {sw.ElapsedMilliseconds} ms");
            var all = Enumerable.Range(0, 30);
            var header = runScan.Candidates.Where(c => c.Kind == WatermarkKind.HeaderFooter && c.Description.StartsWith("Header")).ToList();
            var footer = runScan.Candidates.Where(c => c.Kind == WatermarkKind.HeaderFooter && c.Description.StartsWith("Footer")).ToList();
            return header.Count == 1 && header[0].Pages.SetEquals(all) && header[0].Text.Contains("Annual Report 2026") && header[0].Reasons.Contains("changes from page to page")
                   && footer.Count == 1 && footer[0].Pages.SetEquals(all) && footer[0].Description.Contains("Page # of #")
                   && runScan.Candidates.Take(2).All(c => c.Kind == WatermarkKind.HeaderFooter)
                   && new[] { "Sample Results", "Draft Plan", "Copy of the Methods" }.All(h => runScan.Candidates.Count(c => c.Text == h) == 1 && runScan.Candidates.Single(c => c.Text == h) is { LessLikely: true, Recommended: false } x && x.Pages.Count == 5)
                   && runScan.Candidates.Where(c => c.Kind != WatermarkKind.HeaderFooter).All(c => c.LessLikely)
                   && runScan.Candidates.Count <= 12 && !runScan.Recommended.Any() && runScan.Candidates.All(c => !c.Selected);
        });
        step("watermark (30-page report): removing the header and footer takes them off every page; the rest of each page is pixel-identical", () =>
        {
            if (runScan == null) return false;
            var chosen = runScan.Candidates.Where(c => c.Kind == WatermarkKind.HeaderFooter).ToList();
            var src = File.ReadAllBytes(running);
            var bytes = PdfWatermarks.Remove(src, null, chosen, null, out var count, out var warning);
            var clean = F("wm_running_clean.pdf");
            File.WriteAllBytes(clean, bytes);
            bool ok = count >= 60 && warning == null && PigPages(clean) == 30;
            for (int p = 0; p < 30; p++)
            {
                var t = PigText(clean, p);
                ok &= !t.Contains("AnnualReport2026") && !t.Contains(Norm($"Page {p + 1} of 30")) && t.Contains(Norm($"Paragraph 1 of page {p + 1}"));
            }
            using var winBefore = WinPdfDocument.Load(src);
            using var winAfter = WinPdfDocument.Load(bytes);
            int bandInkBefore = 0, bandInkAfter = 0, bodyDiffer = 0;
            foreach (var p in new[] { 0, 7, 15, 29 })
            {
                var b = winBefore.Render(p, 612, 792);
                var a = winAfter.Render(p, 612, 792);
                var pb = Pixels(b);
                var pa = Pixels(a);
                int stride = b.PixelWidth * 4;
                for (int y = 0; y < b.PixelHeight; y++)
                {
                    bool bandRow = y < 90 || y >= 702;
                    for (int x = 0; x < stride; x++)
                    {
                        int i = y * stride + x;
                        if (bandRow) { if (x % 4 < 3) { if (pb[i] < 235) bandInkBefore++; if (pa[i] < 235) bandInkAfter++; } }
                        else if (pb[i] != pa[i]) bodyDiffer++;
                    }
                }
                if (p == 0) { Png(b, "wm_running_before.png"); Png(a, "wm_running_after.png"); }
            }
            var again = PdfWatermarks.Detect(bytes, null);
            Log($"running: removed {count}; band ink {bandInkBefore} -> {bandInkAfter}; body pixels differing {bodyDiffer}; after: {again.Candidates.Count} candidates");
            return ok && bandInkBefore > 500 && bandInkAfter == 0 && bodyDiffer == 0 && !again.Candidates.Any(c => c.Kind == WatermarkKind.HeaderFooter);
        });
        step("watermark (tagged /Artifact /Pagination): a one-page PDF's tagged header and footer are Header / footer candidates, unchecked; a watermark inside the header section stays a recommended watermark", () =>
        {
            var path = F("wm_tagfoot.pdf");
            WatermarkTestFiles.TaggedFooter(path);
            var scan = PdfWatermarks.Detect(File.ReadAllBytes(path), null);
            foreach (var c in scan.Candidates) Log($"tagfoot: {c} - {c.Reasons}");
            var hf = scan.Candidates.Where(c => c.Kind == WatermarkKind.HeaderFooter).ToList();
            var header = hf.FirstOrDefault(c => c.Description.StartsWith("Header"));
            var footer = hf.FirstOrDefault(c => c.Description.StartsWith("Footer"));
            var rec = scan.Recommended.ToList();
            return hf.Count == 2 && header != null && header.Text.Contains("Tagged report title") && footer != null && footer.Text.Contains("Page 1")
                   && hf.All(c => !c.Selected && !c.Recommended && c.Reasons.Contains("marked as a page"))
                   && rec.Count == 1 && rec[0].Kind == WatermarkKind.Text && rec[0].Text.Contains("DRAFT COPY")
                   && !scan.Candidates.Any(c => c.Kind == WatermarkKind.Tagged);
        });
        step("watermark dialog: sections, Select all / Deselect all, the \"X of Y selected\" count; Remove is off when nothing is checked", () =>
        {
            if (runScan == null || control == null) return false;
            var dlg = new WatermarkDialog(runScan, "wm_running.pdf", null);
            int n = runScan.Candidates.Count;
            bool start = dlg.Rows.Count == n && n > 2 && dlg.Sections.SequenceEqual(new[] { "Headers", "Footers", "Body", "Graphics" }) && dlg.CountText == $"0 of {n} selected" && !dlg.CanRemove;
            dlg.SelectAll();
            bool all = dlg.Rows.All(r => r.IsChecked) && dlg.Chosen.Count == n && dlg.CountText == $"{n} of {n} selected" && dlg.CanRemove;
            dlg.DeselectAll();
            bool none = dlg.Rows.All(r => !r.IsChecked) && dlg.Chosen.Count == 0 && dlg.CountText == $"0 of {n} selected" && !dlg.CanRemove;
            dlg.Rows[1].IsChecked = true;
            bool one = dlg.CountText == $"1 of {n} selected" && dlg.CanRemove && dlg.Chosen.Single() == dlg.Rows[1].Candidate;
            dlg.DeselectAll();
            bool rec = dlg.Rows.All(r => !r.IsChecked) && !dlg.CanRemove && !LogicalText(dlg).Contains("ecommend");
            dlg.Close();
            runScan.Candidates.ForEach(c => c.Selected = false);
            Log($"dialog bulk: start {start}, all {all}, none {none}, one {one}, recommended {rec}");
            return start && all && none && one && rec;
        });
        step("watermark dialog: 5000 candidates - the list is virtualized, Select all / Deselect all are fast and refresh the preview once", () =>
        {
            var big = new WatermarkScan { PageCount = 30 };
            for (int i = 0; i < 5000; i++)
            {
                var c = new WatermarkCandidate { Key = "test:" + i, Kind = i % 10 == 0 ? WatermarkKind.HeaderFooter : WatermarkKind.Text, Description = $"Text \"Item {i}\"", Score = 5, Recommended = i < 3, Selected = i < 3 };
                c.Hits.Add(new WatermarkHit { Page = i % 30 });
                big.Candidates.Add(c);
            }
            int previews = 0;
            var sw = Stopwatch.StartNew();
            var dlg = new WatermarkDialog(big, "big.pdf", (_, _, _) => { previews++; return (null, null); });
            var build = sw.ElapsedMilliseconds;
            int realized = 0;
            try
            {
                dlg.ShowActivated = false;
                dlg.WindowStartupLocation = WindowStartupLocation.Manual;
                dlg.Left = Left + 40;
                dlg.Top = Top + 40;
                dlg.Show();
                dlg.UpdateLayout();
                void Count(DependencyObject o) { if (o is CheckBox) realized++; for (int k = 0; k < VisualTreeHelper.GetChildrenCount(o); k++) Count(VisualTreeHelper.GetChild(o, k)); }
                Count(dlg);
                bool defOk = dlg.CountText == "0 of 5000 selected" && dlg.Chosen.Count == 0 && dlg.Sections.Count == 4 && !dlg.CanRemove; // nothing ticked on open
                int before = previews;
                sw.Restart();
                dlg.SelectAll();
                var selectMs = sw.ElapsedMilliseconds;
                bool allOk = dlg.CountText == "5000 of 5000 selected" && dlg.CanRemove;
                Until(() => previews > before, 3000);
                Until(() => false, 600); // any further refresh would come within this pause
                int afterSelect = previews - before;
                before = previews;
                sw.Restart();
                dlg.DeselectAll();
                var deselectMs = sw.ElapsedMilliseconds;
                bool noneOk = dlg.CountText == "0 of 5000 selected" && !dlg.CanRemove && big.Candidates.All(c => !c.Selected);
                Until(() => previews > before, 3000);
                Until(() => false, 600);
                int afterDeselect = previews - before;
                bool recOk = defOk;
                Log($"dialog 5000: built in {build} ms, {realized} checkboxes realized, select all {selectMs} ms ({afterSelect} previews), deselect all {deselectMs} ms ({afterDeselect} previews)");
                return realized > 0 && realized < 200 && build < 5000 && selectMs < 1500 && deselectMs < 1500 && allOk && noneOk && recOk && afterSelect == 1 && afterDeselect == 1;
            }
            finally { dlg.Close(); }
        });

        // ---------------------------------------------------------------- categories, tick boxes, search
        step("watermark categories: control / 30-page report / tagged fixtures - header in Headers, footer in Footers, the strong DRAFT COPY watermark in Body; every item in exactly one", () =>
        {
            if (runScan == null || control == null) return false;
            var tag = PdfWatermarks.Detect(File.ReadAllBytes(F("wm_tagfoot.pdf")), null);
            var image = PdfWatermarks.Detect(File.ReadAllBytes(F("wm_image.pdf")), null);
            WatermarkCategory Cat(WatermarkScan s, WatermarkCandidate c) => PdfWatermarks.Category(s, c);
            bool ok = true;
            foreach (var s in new[] { control, runScan, tag })
            {
                ok &= s.Candidates.Where(c => c.Description.StartsWith("Header")).All(c => Cat(s, c) == WatermarkCategory.Headers);
                ok &= s.Candidates.Where(c => c.Description.StartsWith("Footer")).All(c => Cat(s, c) == WatermarkCategory.Footers);
                ok &= s.Candidates.Count(c => c.Description.StartsWith("Header")) == 1 && s.Candidates.Count(c => c.Description.StartsWith("Footer")) == 1;
                var dlg = new WatermarkDialog(s, "x.pdf", null);
                ok &= dlg.Rows.Count == s.Candidates.Count && dlg.Rows.Select(r => r.Candidate).Distinct().Count() == s.Candidates.Count;
                dlg.Close();
            }
            ok &= tag.Candidates.Where(c => c.Text.Contains("DRAFT COPY")).All(c => Cat(tag, c) == WatermarkCategory.Body);
            ok &= image.Recommended.All(c => Cat(image, c) is WatermarkCategory.Graphics or WatermarkCategory.Body);
            ok &= !Enum.GetNames<WatermarkCategory>().Contains("Recommended");
            var tagDlg = new WatermarkDialog(tag, "x.pdf", null);
            ok &= tagDlg.Sections.SequenceEqual(new[] { "Headers", "Footers", "Body", "Graphics" });
            tagDlg.Close();
            Log($"categories: control {string.Join(", ", control.Candidates.Select(c => Cat(control, c)))}; tagged {string.Join(", ", tag.Candidates.Select(c => Cat(tag, c)))}");
            return ok;
        });
        var mixed = F("wm_mixed.pdf");
        WatermarkScan mixedScan = null;
        step("watermark categories: a light box with \"APPROVED BY QA\" inside is ONE Graphics item (drawing + its text); \"SAMPLE PAGE\" is Body", () =>
        {
            WatermarkTestFiles.Mixed(mixed);
            mixedScan = PdfWatermarks.Detect(File.ReadAllBytes(mixed), null);
            foreach (var c in mixedScan.Candidates) Log($"mixed: {c} - {PdfWatermarks.Category(mixedScan, c)} - {c.Reasons}");
            var graphics = mixedScan.Candidates.Where(c => PdfWatermarks.Category(mixedScan, c) == WatermarkCategory.Graphics).ToList();
            var body = mixedScan.Candidates.Where(c => PdfWatermarks.Category(mixedScan, c) == WatermarkCategory.Body).ToList();
            return graphics.Count == 1 && graphics[0].Kind == WatermarkKind.Drawing && graphics[0].Text.Contains("APPROVED BY QA") && graphics[0].Pages.SetEquals(new[] { 0, 1, 2 })
                   && !mixedScan.Candidates.Any(c => c != graphics[0] && c.Text.Contains("APPROVED"))
                   && body.Any(c => c.Text.Contains("SAMPLE PAGE")) && !mixedScan.Recommended.Any();
        });
        step("watermark categories: removing the graphic item removes the box AND its text on every page; the rest stays", () =>
        {
            if (mixedScan == null) return false;
            var g = mixedScan.Candidates.First(c => PdfWatermarks.Category(mixedScan, c) == WatermarkCategory.Graphics);
            var src = File.ReadAllBytes(mixed);
            var bytes = PdfWatermarks.Remove(src, null, new[] { g }, null, out var count, out var warning);
            var clean = F("wm_mixed_clean.pdf");
            File.WriteAllBytes(clean, bytes);
            bool ok = warning == null && count >= 6;
            for (int p = 0; p < 3; p++)
            {
                var t = PigText(clean, p);
                ok &= !t.Contains("APPROVEDBYQA") && t.Contains("SAMPLEPAGE") && t.Contains(Norm($"Body text of page {p + 1}"));
            }
            var boxArea = new Int32Rect(206, 300, 200, 60);
            var b = Ink(src, 1, boxArea);
            var a = Ink(bytes, 1, boxArea);
            Log($"mixed: removed {count}; box ink {b.Ink} -> {a.Ink}");
            return ok && b.Ink > 300 && a.Ink == 0;
        });
        step("watermark dialog categories: nothing ticked, only Body starts open, an empty one is a dimmed \"None found\" heading without an arrow, no search results before a search; a collapsed category's tick box ticks all its items without opening it", () =>
        {
            if (mixedScan == null || control == null) return false;
            var dlg = new WatermarkDialog(mixedScan, "wm_mixed.pdf", null);
            var gh = dlg.SectionRow(WatermarkCategory.Graphics);
            var bh = dlg.SectionRow(WatermarkCategory.Body);
            bool defaults = gh != null && bh != null && !gh.IsExpanded && bh.IsExpanded && !dlg.IsSearching && dlg.Rows.All(r => !r.IsChecked) && !dlg.CanRemove
                            && dlg.VisibleItems.Contains(gh) && !dlg.VisibleItems.Any(r => r.Section == gh) && dlg.VisibleItems.Count(r => r.Section == bh) == bh.Items.Count
                            && !dlg.Sections.Contains("Search results") && dlg.SearchRows.Count == 0;
            gh.SectionChecked = true; // as a click on the collapsed heading's tick box does
            bool ticked = dlg.RowsIn(WatermarkCategory.Graphics).All(r => r.IsChecked) && !gh.IsExpanded && gh.SectionChecked == true
                          && gh.SectionCount == $"{gh.Items.Count} of {gh.Items.Count} selected" && dlg.RowsIn(WatermarkCategory.Body).All(r => !r.IsChecked)
                          && !dlg.VisibleItems.Any(r => r.Section == gh) && dlg.CanRemove;
            bool partial = dlg.SelectAllBox.IsChecked == null;
            dlg.SetExpanded(WatermarkCategory.Graphics, true);
            bool opened = dlg.VisibleItems.Any(r => r.Section == gh);
            gh.SectionChecked = false;
            bool cleared = dlg.RowsIn(WatermarkCategory.Graphics).All(r => !r.IsChecked) && gh.SectionChecked == false;
            dlg.Close();
            var tag = PdfWatermarks.Detect(File.ReadAllBytes(F("wm_tagfoot.pdf")), null);
            var d2 = new WatermarkDialog(tag, "x.pdf", null);
            var rec = d2.SectionRow(WatermarkCategory.Body);
            var none = d2.SectionRow(WatermarkCategory.Graphics);
            bool recOpen = rec != null && rec.IsExpanded && rec.SectionChecked == false && rec.Items.All(r => !r.IsChecked) && !d2.CanRemove && !d2.SectionRow(WatermarkCategory.Headers).IsExpanded && !d2.SectionRow(WatermarkCategory.Footers).IsExpanded
                           && d2.VisibleItems.Count(r => r.Candidate != null) == rec.Items.Count
                           && none != null && !none.HasItems && none.SectionCount == "None found" && !none.IsExpanded && d2.VisibleItems.Contains(none)
                           && d2.VisibleItems.Where(r => r.Candidate == null).Select(r => r.Header).SequenceEqual(new[] { "Headers", "Footers", "Body", "Graphics" });
            d2.Close();
            mixedScan.Candidates.ForEach(c => c.Selected = c.Recommended);
            Log($"dialog categories: defaults {defaults}, ticked collapsed {ticked}, partial {partial}, opened {opened}, cleared {cleared}, recommended open {recOpen}");
            return defaults && ticked && partial && opened && cleared && recOpen;
        });
        step("watermark dialog: the Select all tick box ticks / clears everything (collapsed categories too) and is filled when only some are ticked", () =>
        {
            if (mixedScan == null) return false;
            var dlg = new WatermarkDialog(mixedScan, "wm_mixed.pdf", null);
            int total = dlg.Rows.Count;
            bool start = dlg.SelectAllBox.IsChecked == false && total >= 2;
            dlg.SelectAllBox.IsChecked = true;
            bool all = dlg.Rows.All(r => r.IsChecked) && dlg.CountText == $"{total} of {total} selected" && dlg.Sections.All(s => true)
                       && dlg.SectionRow(WatermarkCategory.Graphics).SectionChecked == true && dlg.SectionRow(WatermarkCategory.Body).SectionChecked == true;
            dlg.SelectAllBox.IsChecked = false;
            bool none = dlg.Rows.All(r => !r.IsChecked) && !dlg.CanRemove && dlg.SectionRow(WatermarkCategory.Body).SectionChecked == false;
            dlg.Rows[0].IsChecked = true;
            bool some = dlg.SelectAllBox.IsChecked == null && dlg.CountText == $"1 of {total} selected";
            // clicking the filled box clears all (and an automation toggle does the same as a click)
            var peer = new System.Windows.Automation.Peers.CheckBoxAutomationPeer(dlg.SelectAllBox);
            ((System.Windows.Automation.Provider.IToggleProvider)peer).Toggle();
            bool afterClick = dlg.Rows.All(r => !r.IsChecked) && dlg.SelectAllBox.IsChecked == false;
            ((System.Windows.Automation.Provider.IToggleProvider)peer).Toggle();
            bool clickAll = dlg.Rows.All(r => r.IsChecked) && dlg.SelectAllBox.IsChecked == true;
            dlg.Close();
            mixedScan.Candidates.ForEach(c => c.Selected = c.Recommended);
            Log($"dialog select all box: start {start}, all {all}, none {none}, some {some}, click from some {afterClick}, click again {clickAll}");
            return start && all && none && some && afterClick && clickAll;
        });
        var searchPdf = F("wm_search.pdf");
        WatermarkScan searchScan = null;
        step("watermark search: text drawn by several operators / text objects is ONE row with the whole line; across pages one row with its pages", () =>
        {
            WatermarkTestFiles.Search(searchPdf);
            searchScan = PdfWatermarks.Detect(File.ReadAllBytes(searchPdf), null);
            foreach (var l in searchScan.Lines.Where(l => l.Page == 0)) Log($"search line p1: \"{l.Text}\" ops {string.Join(",", l.Ops)}");
            var found = searchScan.Search("phoenix", out int total);
            var upper = searchScan.Search("PROJECT PHOENIX", out _);
            var jane = searchScan.Search("jane", out _);
            Log($"search: phoenix {string.Join(" | ", found.Select(c => c.Text + " " + c.PagesText))}; jane {string.Join(" | ", jane.Select(c => c.Text + " " + c.PagesText))}");
            return found.Count == 1 && total == 1 && found[0].Text == "Project Phoenix - internal only" && found[0].Pages.SetEquals(new[] { 0, 1, 2 })
                   && found[0].Hits.All(h => h.Ops.Count >= 3) && upper.Count == 1 && upper[0].Key == found[0].Key
                   && jane.Count == 1 && jane[0].Text == "Prepared by Jane Example" && jane[0].Pages.SetEquals(new[] { 0, 2 })
                   && !searchScan.Lines.Any(l => l.Text.Contains("Phoenix") && l.Text.Contains("Ref 77"));
        });
        step("watermark dialog: a search replaces the list with its results (categories hidden, \"Search results for ... - n lines\" above), category ticks are kept while hidden, clearing (X or an empty search) brings the categories back", () =>
        {
            var s2 = PdfWatermarks.Detect(File.ReadAllBytes(searchPdf), null);
            var dlg = new WatermarkDialog(s2, "wm_search.pdf", null);
            int cats = dlg.Rows.Count;
            bool all4 = dlg.VisibleItems.Count(r => r.Candidate == null) == 4 && dlg.ResultsLine == "" && !dlg.IsSearching;
            if (cats > 0) dlg.SetCategory(dlg.Rows[0].Category, true);
            int tickedBefore = dlg.Rows.Count(r => r.IsChecked);
            dlg.SearchText = "phoenix";
            dlg.RunSearch();
            bool only = dlg.IsSearching && dlg.VisibleItems.Count == 1 && dlg.VisibleItems.All(r => r.Candidate != null && r.ShownInSearch && dlg.Rows.Contains(r))
                        && dlg.ResultsLine == "Search results for \"phoenix\" — 1 item";
            bool kept = dlg.Rows.Count(r => r.IsChecked) == tickedBefore;
            bool wasTicked = dlg.VisibleItems[0].IsChecked;
            dlg.VisibleItems[0].IsChecked = true;
            int want = tickedBefore + (wasTicked ? 0 : 1);
            bool count = dlg.CountText == $"{want} of {dlg.Rows.Count} selected" && dlg.Chosen.Count == want;
            dlg.SearchText = "xyzzy-not-there";
            dlg.RunSearch();
            bool none = dlg.IsSearching && dlg.SearchStatus.StartsWith("No matches") && dlg.ResultsLine.EndsWith("0 items") && dlg.VisibleItems.Count == 0;
            dlg.ClearSearch();
            bool back = !dlg.IsSearching && dlg.ResultsLine == "" && dlg.VisibleItems.Count(r => r.Candidate == null) == 4 && dlg.SearchText == "" && dlg.Chosen.Count == want;
            dlg.SearchText = "jane";
            dlg.RunSearch();
            bool again = dlg.IsSearching && dlg.VisibleItems.All(r => r.ShownInSearch);
            dlg.SearchText = "";
            dlg.RunSearch(); // an empty search
            bool empty = !dlg.IsSearching && dlg.VisibleItems.Count(r => r.Candidate == null) == 4;
            dlg.SearchText = "jane";
            dlg.RunSearch();
            dlg.SearchText = ""; // an emptied box
            bool erased = !dlg.IsSearching && dlg.VisibleItems.Count(r => r.Candidate == null) == 4 && dlg.CanRemove;
            dlg.Close();
            Log($"dialog search-only: 4 headings {all4}, only results {only}, ticks kept {kept}, count {count}, no matches {none}, restored {back}, again {again}, empty search {empty}, erased {erased}");
            return all4 && only && kept && count && none && back && again && empty && erased;
        });
        step("watermark dialog: there is no Recommended category or button; the categories are Headers, Footers, Body, Graphics in that order, an empty one is a dimmed \"None found\" heading", () =>
        {
            if (mixedScan == null) return false;
            var dlg = new WatermarkDialog(mixedScan, "wm_mixed.pdf", null);
            var names = new[] { "Headers", "Footers", "Body", "Graphics" };
            bool order = dlg.Sections.SequenceEqual(names) && dlg.VisibleItems.Where(r => r.Candidate == null).Select(r => r.Header).SequenceEqual(names);
            bool noRec = !Enum.GetNames<WatermarkCategory>().Any(n => n.Contains("Recommend")) && !LogicalText(dlg).Contains("ecommend")
                         && FindLogical<Button>(dlg, b => b.Content is string t && t.Contains("ecommend")) == null;
            var h = dlg.SectionRow(WatermarkCategory.Headers);
            bool empty = !h.HasItems && h.SectionCount == "None found" && h.HeaderOpacity < 1 && !h.IsExpanded;
            var body = dlg.SectionRow(WatermarkCategory.Body);
            bool full = body.HasItems && body.SectionCount.EndsWith("selected") && body.HeaderOpacity == 1;
            dlg.Close();
            Log($"dialog categories: order {order}, no recommended {noRec}, empty {empty}, full {full}");
            return order && noRec && empty && full;
        });
        step("watermark dialog (loading): opens at once with \"Scanning for watermarks...\" and progress, search / Select all / Remove stay off, then fills in; closing during the scan cancels it", () =>
        {
            if (mixedScan == null) return false;
            using var gate = new System.Threading.ManualResetEventSlim();
            bool started = false, cancelled = false;
            WatermarkDialog Open(Func<Action<int, int>, System.Threading.CancellationToken, WatermarkScan> scanner)
            {
                var d = new WatermarkDialog(null, "wm_mixed.pdf", null, -1, scanner) { ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -4000, Top = 100 };
                d.Show();
                return d;
            }
            var dlg = Open((progress, ct) =>
            {
                started = true;
                progress(1, 2);
                gate.Wait(ct);
                progress(2, 2);
                return mixedScan;
            });
            bool shown = Until(() => started && dlg.LoadingProgressText == "Page 1 of 2", 10000);
            bool loading = dlg.IsLoading && dlg.LoadingShown && dlg.LoadingText.StartsWith("Scanning for watermarks") && dlg.Rows.Count == 0 && dlg.Scan == null
                           && !dlg.CanRemove && dlg.LockedControls.Count >= 4 && dlg.LockedControls.All(c => !c.IsEnabled) && !dlg.LoadingBar.IsIndeterminate;
            ShotDialog(dlg, "05-loading.png");
            gate.Set();
            bool done = Until(() => !dlg.IsLoading, 10000);
            bool filled = done && !dlg.LoadingShown && dlg.Rows.Count == mixedScan.Candidates.Count && dlg.Scan == mixedScan && dlg.LockedControls.All(c => c.IsEnabled)
                          && dlg.Sections.Count == 4 && dlg.CountText.EndsWith($" of {mixedScan.Candidates.Count} selected");
            // each item row is only its title plus a round "?" with the details (kind, pages, signals) as its tooltip
            foreach (var c in new[] { WatermarkCategory.Body, WatermarkCategory.Graphics, WatermarkCategory.Headers, WatermarkCategory.Footers }) dlg.SetExpanded(c, true);
            Until(() => false, 500);
            dlg.UpdateLayout();
            var infos = new List<Button>();
            var rowTexts = new List<string>();
            void Walk(DependencyObject o)
            {
                if (o is Button { Tag: "info", IsVisible: true } ib) infos.Add(ib);
                if (o is CheckBox && o is not null && VisualTreeHelper.GetChildrenCount(o) > 0) rowTexts.Add(string.Join("|", FindTexts(o)));
                for (int k = 0; k < VisualTreeHelper.GetChildrenCount(o); k++) Walk(VisualTreeHelper.GetChild(o, k));
            }
            List<string> FindTexts(DependencyObject o)
            {
                var l = new List<string>();
                void W(DependencyObject x) { if (x is TextBlock t) l.Add(t.Text); for (int k = 0; k < VisualTreeHelper.GetChildrenCount(x); k++) W(VisualTreeHelper.GetChild(x, k)); }
                W(o);
                return l;
            }
            Walk(dlg);
            int items = dlg.Rows.Count;
            bool icons = infos.Count > 0 && infos.Count == dlg.VisibleItems.Count(r => r.Candidate != null)
                         && infos.All(i => (System.Windows.Automation.AutomationProperties.GetName(i) ?? "").StartsWith("Details of ") && i.ToolTip is string tip && tip.Contains("Kind: ") && tip.Contains("Pages: "))
                         && dlg.Rows.All(r => !r.Tip.Contains(" · ")) && rowTexts.All(t => !t.Contains("·"));
            ShotDialog(dlg, "06-all-open.png");
            filled &= icons;
            Log($"dialog item icons: {infos.Count} of {items} rows, {icons}");
            dlg.Close();
            // closing during the scan stops it
            gate.Reset();
            started = false;
            var d2 = Open((progress, ct) =>
            {
                started = true;
                using var reg = ct.Register(() => cancelled = true);
                gate.Wait(ct);
                return mixedScan;
            });
            Until(() => started, 10000);
            d2.Close();
            bool stopped = Until(() => cancelled, 10000) && d2.Scan == null;
            gate.Set();
            Log($"dialog loading: shown {shown}, loading state {loading}, filled {filled}, cancelled {stopped}");
            return shown && loading && done && filled && stopped;
        });
        step("watermark dialog: pictures of the dialog (only when OPENPAGE_WM_SHOTS is set): collapsed, one category open, search", () =>
        {
            var dir = Environment.GetEnvironmentVariable("OPENPAGE_WM_SHOTS");
            if (string.IsNullOrEmpty(dir)) return true;
            string Fixture(string n)
            {
                for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
                    if (File.Exists(Path.Combine(d.FullName, "tests", "fixtures", n))) return Path.Combine(d.FullName, "tests", "fixtures", n);
                return null;
            }
            var fx = Fixture("pdf_header_footer_logo.pdf");
            if (fx == null) return false;
            var bytes = File.ReadAllBytes(fx);
            var scan = PdfWatermarks.Detect(bytes, null);
            using var previewer = new WatermarkPreviewer(bytes, null);
            var dlg = new WatermarkDialog(scan, "sample.pdf", previewer.Render) { ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -4000, Top = 100 };
            dlg.Show();
            ShotDialog(dlg, "01-collapsed.png");
            var first = new[] { WatermarkCategory.Headers, WatermarkCategory.Footers, WatermarkCategory.Body, WatermarkCategory.Graphics }.Select(c => dlg.SectionRow(c)).FirstOrDefault(r => r.HasItems);
            if (first != null) dlg.SetExpanded(first.Category, true);
            ShotDialog(dlg, "02-expanded.png");
            var word = scan.Lines.Select(l => l.Text.Split(' ').FirstOrDefault(w => w.Length >= 4)).FirstOrDefault(w => w != null) ?? "the";
            dlg.SearchText = word;
            dlg.RunSearch();
            ShotDialog(dlg, "03-search.png");
            dlg.Close();
            {
                // the 1.7.1 layout: Item | Pages columns, focused row, zoom, a narrow Item column
                var ub = File.ReadAllBytes(fx);
                var us = PdfWatermarks.Detect(ub, null);
                using var up = new WatermarkPreviewer(ub, null);
                var ud = new WatermarkDialog(us, "sample.pdf", up.Render) { ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -4000, Top = 100 };
                ud.Show();
                foreach (var cat in new[] { WatermarkCategory.Headers, WatermarkCategory.Footers, WatermarkCategory.Body, WatermarkCategory.Graphics })
                    if (ud.SectionRow(cat).HasItems) ud.SetExpanded(cat, true);
                Until(() => false, 400);
                ShotDialog(ud, "ui-01-default.png");
                ud.SearchText = "Page";
                ud.RunSearch();
                var hit = ud.RowsIn(WatermarkCategory.Search).FirstOrDefault(r => r.Candidate.Hits.Any(h => !h.Bounds.IsEmpty));
                if (hit != null) ud.FocusRow(hit);
                Until(() => false, 400);
                ShotDialog(ud, "ui-03-focused-search.png");
                ud.SetZoomPercent(250);
                if (hit != null) ud.FocusRow(hit);
                Until(() => ud.RenderedWidth >= 1000, 4000);
                Until(() => false, 600);
                ShotDialog(ud, "ui-02-zoomed.png");
                ud.ZoomFit();
                ud.ItemColumnWidth = 190;
                Until(() => false, 600);
                ShotDialog(ud, "ui-04-narrow-item.png");
                ud.Close();
                var reset = Services.AppSettings.Load();
                reset.WatermarkDialogWidth = 0; reset.WatermarkDialogHeight = 0; reset.WatermarkItemColumn = 0; reset.WatermarkListFraction = 0;
                reset.Save();
            }
            var fd = Fixture("pdf_watermark_diagonal.pdf");
            if (fd != null)
            {
                var b2 = File.ReadAllBytes(fd);
                var s2 = PdfWatermarks.Detect(b2, null);
                using var p2 = new WatermarkPreviewer(b2, null);
                var d2 = new WatermarkDialog(s2, "watermark_diagonal.pdf", p2.Render) { ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -4000, Top = 100 };
                d2.Show();
                ShotDialog(d2, "04-diagonal-nothing-ticked.png");
                d2.Close();
            }
            return true;
        });
        step("watermark dialog (click to preview): focusing a row (category or search result) jumps the preview, outlines it in Before, shows After without it (\"After (if removed)\") and changes no tick; Up / Down / Space; a click on the text focuses, on the tick box ticks", () =>
        {
            string path = null;
            for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null && path == null; d = d.Parent)
                if (File.Exists(Path.Combine(d.FullName, "tests", "fixtures", "pdf_header_footer_logo.pdf"))) path = Path.Combine(d.FullName, "tests", "fixtures", "pdf_header_footer_logo.pdf");
            if (path == null) return false;
            var bytes = File.ReadAllBytes(path);
            var scan = PdfWatermarks.Detect(bytes, null);
            using var previewer = new WatermarkPreviewer(bytes, null);
            var dlg = new WatermarkDialog(scan, "sample.pdf", previewer.Render) { ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -4000, Top = 100 };
            dlg.Show();
            foreach (var cat in new[] { WatermarkCategory.Headers, WatermarkCategory.Footers, WatermarkCategory.Body, WatermarkCategory.Graphics })
                if (dlg.SectionRow(cat).HasItems) dlg.SetExpanded(cat, true);
            Until(() => false, 300);
            int ticks = dlg.Chosen.Count;
            bool noneFocused = dlg.FocusedRow == null && dlg.HighlightRects.Count == 0 && dlg.AfterCaption == "After";
            // a category item
            var item = dlg.Rows.FirstOrDefault(r => r.Category != WatermarkCategory.Search && r.Candidate.Hits.Any(h => !h.Bounds.IsEmpty));
            if (item == null) { dlg.Close(); return false; }
            bool wasTicked = item.IsChecked;
            dlg.FocusRow(item);
            Until(() => false, 200);
            int itemPage = item.Candidate.Hits.Min(h => h.Page);
            bool focus1 = dlg.FocusedRow == item && item.IsFocusedRow && dlg.PreviewPage == (item.Candidate.Hits.Any(h => h.Page == 0) ? 0 : itemPage)
                          && item.IsChecked == wasTicked && dlg.Chosen.Count == ticks + (wasTicked ? 0 : 0);
            bool outline = dlg.HighlightRects.Count > 0 && dlg.HighlightRects.All(r => r.Width > 4 && r.Height > 4 && r.X >= -3 && r.Y >= -3
                                  && r.Right <= dlg.PageViewSize.Width + 3 && r.Bottom <= dlg.PageViewSize.Height + 3);
            var pb = Pixels((BitmapSource)dlg.BeforeImage);
            var pa = Pixels((BitmapSource)dlg.AfterImage);
            bool differs = !pb.SequenceEqual(pa);
            bool caption = dlg.AfterCaption == (wasTicked ? "After" : "After (if removed)");
            // ticking it: the caption is plain "After" and the ticks follow
            item.IsChecked = !wasTicked;
            Until(() => dlg.AfterCaption == (wasTicked ? "After (if removed)" : "After"), 3000);
            bool tickedChanged = dlg.Chosen.Count == ticks + (wasTicked ? -1 : 1);
            item.IsChecked = wasTicked;
            Until(() => false, 300);

            // a search result on a later page
            dlg.SearchText = "Page 3 of 3";
            dlg.RunSearch();
            var res = dlg.RowsIn(WatermarkCategory.Search).FirstOrDefault(r => r.Candidate.Hits.Count > 0);
            bool searchOk = false, jumped = false, searchTicksSame = false, searchCaption = false;
            if (res != null)
            {
                int ticksBefore = dlg.Chosen.Count;
                int want = res.Candidate.Hits.Min(h => h.Page);
                Until(() => false, 200);
                dlg.FocusRow(res);
                Until(() => false, 200);
                jumped = want != 0 ? dlg.PreviewPage == want : dlg.PreviewPage == 0;
                searchTicksSame = !res.IsChecked && dlg.Chosen.Count == ticksBefore;
                searchCaption = dlg.AfterCaption == "After (if removed)";
                searchOk = dlg.FocusedRow == res && dlg.HighlightRects.Count > 0 && !Pixels((BitmapSource)dlg.BeforeImage).SequenceEqual(Pixels((BitmapSource)dlg.AfterImage));
            }

            // Up / Down move the focus (headings skipped), Space ticks the focused row
            var list = dlg.List;
            void Key(System.Windows.Input.Key k)
            {
                var src = PresentationSource.FromVisual(dlg);
                var e = new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice, src, 0, k) { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent, Source = list };
                list.RaiseEvent(e);
            }
            dlg.ClearSearch();
            Until(() => false, 200);
            dlg.SetExpanded(WatermarkCategory.Headers, true);
            var shown = dlg.VisibleItems.Where(r => r.Candidate != null).ToList();
            bool keys = true;
            if (shown.Count >= 2)
            {
                dlg.FocusRow(shown[0]);
                Key(System.Windows.Input.Key.Down);
                keys = dlg.FocusedRow == shown[1] && shown[1].IsFocusedRow && !shown[0].IsFocusedRow;
                bool before = shown[1].IsChecked;
                Key(System.Windows.Input.Key.Up);
                keys &= dlg.FocusedRow == shown[0];
                // Space only with the list itself focused
                var sp = new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice, PresentationSource.FromVisual(dlg), 0, System.Windows.Input.Key.Space) { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent, Source = list };
                bool t0 = shown[0].IsChecked;
                list.RaiseEvent(sp);
                keys &= shown[0].IsChecked == !t0 && shown[1].IsChecked == before;
                shown[0].IsChecked = t0;
            }

            // mouse: a click on the title text focuses the row; a click on the tick box doesn't (it ticks)
            dlg.UpdateLayout();
            Until(() => false, 200);
            IEnumerable<T> Down<T>(DependencyObject o) where T : DependencyObject
            {
                for (int i = 0; i < VisualTreeHelper.GetChildrenCount(o); i++)
                {
                    var c = VisualTreeHelper.GetChild(o, i);
                    if (c is T t) yield return t;
                    foreach (var x in Down<T>(c)) yield return x;
                }
            }
            bool mouse = true;
            var target = dlg.VisibleItems.FirstOrDefault(r => r.Candidate != null && r != dlg.FocusedRow);
            if (target != null)
            {
                var tb = Down<TextBlock>(list).FirstOrDefault(t => t.DataContext == target && t.Text == target.Title);
                var cb = Down<CheckBox>(list).FirstOrDefault(c => c.DataContext == target);
                if (tb == null || cb == null) { mouse = false; Log("mouse: tb " + (tb != null) + ", cb " + (cb != null)); }
                else
                {
                    System.Windows.Input.MouseButtonEventArgs Down1(UIElement src) => new(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left) { RoutedEvent = System.Windows.Input.Mouse.PreviewMouseDownEvent, Source = src };
                    var prevFocus = dlg.FocusedRow;
                    cb.RaiseEvent(Down1(cb));
                    mouse &= dlg.FocusedRow == prevFocus; // the tick box doesn't focus the row
                    tb.RaiseEvent(Down1(tb));
                    mouse &= dlg.FocusedRow == target && target.IsFocusedRow;
                }
            }
            dlg.Close();
            Log($"click to preview: ticks {ticks}, none {noneFocused}, focus {focus1}, outline {outline}, differs {differs}, caption {caption}, tick {tickedChanged}, search {searchOk}/{jumped}/{searchTicksSame}/{searchCaption}, keys {keys}, mouse {mouse}");
            return noneFocused && focus1 && outline && differs && caption && tickedChanged && res != null && searchOk && jumped && searchTicksSame && searchCaption && keys && mouse;
        });
        step("watermark dialog (zoom): +, - and Fit change the shown size and re-render at the zoomed width (at most 2400 px); the panes scroll together; Ctrl+wheel; the focused item is scrolled into view", () =>
        {
            string path = null;
            for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null && path == null; d = d.Parent)
                if (File.Exists(Path.Combine(d.FullName, "tests", "fixtures", "pdf_header_footer_logo.pdf"))) path = Path.Combine(d.FullName, "tests", "fixtures", "pdf_header_footer_logo.pdf");
            if (path == null) return false;
            var bytes = File.ReadAllBytes(path);
            var scan = PdfWatermarks.Detect(bytes, null);
            int renders = 0;
            var widths = new List<int>();
            using var previewer = new WatermarkPreviewer(bytes, null);
            var dlg = new WatermarkDialog(scan, "sample.pdf", (p, c, w) => { renders++; widths.Add(w); return previewer.Render(p, c, w); })
                { ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -4000, Top = 100 };
            dlg.Show();
            Until(() => false, 600);
            bool fit0 = dlg.IsFit && dlg.ZoomPercent > 0 && dlg.ZoomPercent < 100;
            int fitPct = dlg.ZoomPercent, fitW = dlg.RenderedWidth;
            var fitSize = dlg.PageViewSize;
            for (int z = 0; z < 5; z++) dlg.ZoomIn();
            bool grew = !dlg.IsFit && dlg.ZoomPercent > fitPct && dlg.PageViewSize.Width > fitSize.Width * 1.4 && dlg.ZoomText == dlg.ZoomPercent + "%";
            // the debounced re-render at the new width
            bool rendered = Until(() => dlg.RenderedWidth > fitW, 5000) && dlg.RenderedWidth <= 2400 && widths.Last() == dlg.RenderedWidth
                            && ((BitmapSource)dlg.BeforeImage).PixelWidth == dlg.RenderedWidth;
            dlg.ZoomOut();
            bool shrank = dlg.PageViewSize.Width < fitSize.Width * 3.2 && dlg.PageViewSize.Width > fitSize.Width * 1.5;
            dlg.SetZoomPercent(400);
            bool max = dlg.ZoomPercent == 400 && dlg.PageViewSize.Width > 3000;
            bool capped = Until(() => dlg.RenderedWidth == 2400, 6000) && widths.All(w => w <= 2400);
            dlg.SetZoomPercent(9999);
            bool clamped = dlg.ZoomPercent == 400;
            // the panes scroll together
            Until(() => dlg.BeforeScroller.ScrollableWidth > 100 && dlg.AfterScroller.ScrollableWidth > 100, 3000);
            Until(() => false, 300); // (the scroll back to the top, queued by the zoom, has run)
            dlg.BeforeScroller.ScrollToHorizontalOffset(120);
            dlg.BeforeScroller.ScrollToVerticalOffset(200);
            bool sync1 = Until(() => Math.Abs(dlg.AfterOffset.Horizontal - 120) < 1 && Math.Abs(dlg.AfterOffset.Vertical - 200) < 1, 3000);
            dlg.AfterScroller.ScrollToHorizontalOffset(60);
            bool sync2 = Until(() => Math.Abs(dlg.BeforeOffset.Horizontal - 60) < 1, 3000);
            // Ctrl + wheel zooms at the pointer
            dlg.ZoomFit();
            Until(() => false, 200);
            int pct0 = dlg.ZoomPercent;
            var wheel = new System.Windows.Input.MouseWheelEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, 120) { RoutedEvent = UIElement.PreviewMouseWheelEvent, Source = dlg.BeforeScroller };
            bool wheelZoom = false;
            // (no Ctrl pressed here: a plain wheel must not zoom)
            dlg.BeforeScroller.RaiseEvent(wheel);
            wheelZoom = dlg.ZoomPercent == pct0;
            // Fit again
            dlg.SetZoomPercent(300);
            dlg.ZoomFit();
            bool fit1 = dlg.IsFit && dlg.ZoomPercent == fitPct;
            // the focused item is scrolled into view when zoomed
            var item = dlg.Rows.FirstOrDefault(r => r.Candidate.Hits.Any(h => !h.Bounds.IsEmpty && h.Page == 0));
            bool intoView = item != null;
            if (item != null)
            {
                dlg.SetExpanded(item.Category, true);
                dlg.SetZoomPercent(300);
                Until(() => dlg.BeforeScroller.ScrollableWidth > 10 || dlg.BeforeScroller.ScrollableHeight > 10, 3000);
                dlg.BeforeScroller.ScrollToVerticalOffset(dlg.BeforeScroller.ScrollableHeight); // far from the item
                dlg.BeforeScroller.ScrollToHorizontalOffset(dlg.BeforeScroller.ScrollableWidth);
                Until(() => false, 200);
                dlg.FocusRow(item);
                var sv = dlg.BeforeScroller;
                intoView = Until(() =>
                {
                    var u = dlg.HighlightRects.Count == 0 ? Rect.Empty : dlg.HighlightRects.Aggregate(Rect.Empty, (a, r) => { a.Union(r); return a; });
                    if (u.IsEmpty) return false;
                    bool x = sv.ScrollableWidth <= 0 || (u.X + u.Width / 2 >= sv.HorizontalOffset - 1 && u.X + u.Width / 2 <= sv.HorizontalOffset + sv.ViewportWidth + 1);
                    bool y = sv.ScrollableHeight <= 0 || (u.Y + u.Height / 2 >= sv.VerticalOffset - 1 && u.Y + u.Height / 2 <= sv.VerticalOffset + sv.ViewportHeight + 1);
                    return x && y;
                }, 4000) && Math.Abs(dlg.AfterOffset.Vertical - dlg.BeforeOffset.Vertical) < 1;
            }
            { var sv0 = dlg.BeforeScroller; var u0 = dlg.HighlightRects.Count == 0 ? Rect.Empty : dlg.HighlightRects[0]; Log($"zoom view: rect {u0}, offset {sv0.HorizontalOffset:0}/{sv0.VerticalOffset:0}, viewport {sv0.ViewportWidth:0}x{sv0.ViewportHeight:0}, extent {sv0.ExtentWidth:0}x{sv0.ExtentHeight:0}, after {dlg.AfterOffset}"); }
            dlg.Close();
            Log($"zoom: fit {fit0} ({fitPct}%), grew {grew}, rendered {rendered} (width {dlg.RenderedWidth}), shrank {shrank}, max {max}, capped {capped}, clamped {clamped}, sync {sync1}/{sync2}, plain wheel {wheelZoom}, fit again {fit1}, into view {intoView}; {renders} renders");
            return fit0 && grew && rendered && shrank && max && capped && clamped && sync1 && sync2 && wheelZoom && fit1 && intoView;
        });
        step("watermark dialog (columns and split): the Item column width applies to every row (min 120) and shows the page count; the list / preview split, the column and the dialog size persist in the settings", () =>
        {
            var s = new WatermarkScan();
            for (int i = 0; i < 40; i++)
            {
                var c = new WatermarkCandidate { Key = "col:" + i, Kind = WatermarkKind.Text, Description = $"Text \"A very long watermark title number {i} that has to be cut\"", Score = 5 };
                for (int p = 0; p < (i == 0 ? 1092 : i + 1); p++) { c.Hits.Add(new WatermarkHit { Page = p }); }
                s.Candidates.Add(c);
            }
            var dlg = new WatermarkDialog(s, "cols.pdf", null) { ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -4000, Top = 100 };
            dlg.Show();
            foreach (var cat in new[] { WatermarkCategory.Headers, WatermarkCategory.Footers, WatermarkCategory.Body, WatermarkCategory.Graphics })
                if (dlg.SectionRow(cat).HasItems) dlg.SetExpanded(cat, true);
            dlg.UpdateLayout();
            Until(() => false, 300);
            IEnumerable<T> Down<T>(DependencyObject o) where T : DependencyObject
            {
                for (int i = 0; i < VisualTreeHelper.GetChildrenCount(o); i++)
                {
                    var ch = VisualTreeHelper.GetChild(o, i);
                    if (ch is T t) yield return t;
                    foreach (var x in Down<T>(ch)) yield return x;
                }
            }
            // each realized item row: first column = the Item column
            List<double> ItemColumns() => Down<Grid>(dlg.List).Where(g => g.ColumnDefinitions.Count == 2 && g.ColumnDefinitions[1].Width.Value == 64 && g.DataContext is WatermarkRow { Candidate: not null })
                                              .Select(g => g.ColumnDefinitions[0].Width.Value).ToList();
            var before = ItemColumns();
            bool rowsFound = before.Count >= 3;
            dlg.ItemColumnWidth = 200;
            dlg.UpdateLayout();
            var after = ItemColumns();
            bool applied = after.Count >= 3 && after.All(w => Math.Abs(w - 200) < 0.5) && Math.Abs(dlg.ItemColumnEffectiveWidth - 200) < 0.5;
            dlg.ItemColumnWidth = 30;
            dlg.UpdateLayout();
            bool minimum = dlg.ItemColumnWidth == 120 && ItemColumns().All(w => Math.Abs(w - 120) < 0.5);
            // the Pages column: the number of pages with thousands separators
            var first = dlg.Rows.First(r => r.Candidate.Key == "col:0");
            var texts = Down<TextBlock>(dlg.List).Where(t => t.DataContext is WatermarkRow { Candidate: not null } r && t.Text == r.PagesCount).ToList();
            bool pages = first.PagesCount == 1092.ToString("N0") && dlg.Rows.All(r => r.PagesCount == r.Candidate.Pages.Count.ToString("N0")) && texts.Count >= 3;
            // a long title ends in "..." while the "?" stays visible, right after the text
            var title = Down<TextBlock>(dlg.List).FirstOrDefault(t => t.DataContext is WatermarkRow { Candidate: not null } && t.Text.StartsWith("Text \"A very long"));
            bool trimmed = title != null && title.ActualWidth > 20 && title.ActualWidth < title.DesiredSize.Width + 0.5;
            if (title != null)
            {
                var panel = (TrimThenIcon)VisualTreeHelper.GetParent(title);
                var icon = panel.Children[1];
                var iconBox = icon.TransformToAncestor(panel).TransformBounds(new Rect(icon.RenderSize));
                var titleBox = title.TransformToAncestor(panel).TransformBounds(new Rect(title.RenderSize));
                trimmed &= iconBox.Left >= titleBox.Right - 0.5 && iconBox.Left - titleBox.Right < 12 && iconBox.Right <= panel.ActualWidth + 0.5;
            }
            // persistence
            dlg.ItemColumnWidth = 233;
            dlg.ListFraction = 0.4;
            dlg.UpdateLayout();
            dlg.SaveLayout();
            var saved = Services.AppSettings.Load();
            bool stored = saved.WatermarkItemColumn == 233 && Math.Abs(saved.WatermarkListFraction - 0.4) < 0.02 && saved.WatermarkDialogWidth >= 680 && saved.WatermarkDialogHeight >= 480;
            double width = dlg.ActualWidth;
            dlg.Close();
            var d2 = new WatermarkDialog(s, "cols.pdf", null) { ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -4000, Top = 100 };
            d2.Show();
            d2.UpdateLayout();
            bool restored = d2.ItemColumnWidth == 233 && Math.Abs(d2.ListFraction - 0.4) < 0.02 && Math.Abs(d2.ActualWidth - width) < 2;
            d2.Close();
            // the splitter keeps both sides at their minimum widths
            var d3 = new WatermarkDialog(s, "cols.pdf", null) { ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -4000, Top = 100 };
            d3.ListFraction = 0.2;
            d3.Show();
            d3.UpdateLayout();
            bool minLeft = d3.ListFraction > 0.2 && Down<System.Windows.Controls.Primitives.Thumb>(d3).Any();
            d3.Close();
            // back to the defaults for the other steps
            var reset = Services.AppSettings.Load();
            reset.WatermarkDialogWidth = 0; reset.WatermarkDialogHeight = 0; reset.WatermarkItemColumn = 0; reset.WatermarkListFraction = 0;
            reset.Save();
            Log($"columns: rows {rowsFound}, applied {applied}, min {minimum}, pages {pages}, trimmed {trimmed}, stored {stored}, restored {restored}, split min {minLeft}");
            return rowsFound && applied && minimum && pages && trimmed && stored && restored && minLeft;
        });
        step("watermark search (dialog): tick a result, search another term (the earlier tick stays in its category), tick it, Remove Selected takes both off every page; the rest of every page is pixel-identical; \"No matches\" for nothing", () =>
        {
            if (searchScan == null) return false;
            int previews = 0;
            var dlg = new WatermarkDialog(searchScan, "wm_search.pdf", (_, _, _) => { previews++; return (null, null); });
            dlg.SearchText = "phoenix";
            dlg.RunSearch();
            bool first = dlg.IsSearching && dlg.SearchRows.Count == 1 && dlg.VisibleItems.All(r => r.ShownInSearch && r.Candidate != null);
            var phoenix = dlg.SearchRows[0];
            phoenix.IsChecked = true;
            dlg.SearchText = "Jane";
            dlg.RunSearch();
            var rows = dlg.SearchRows;
            bool second = rows.Count == 1 && !rows[0].IsChecked && rows[0].Candidate.Text.Contains("Jane") && phoenix.IsChecked && dlg.Rows.Contains(phoenix);
            rows[0].IsChecked = true;
            dlg.SearchText = "xyzzy-not-there";
            dlg.RunSearch();
            bool nomatch = dlg.SearchStatus.StartsWith("No matches") && dlg.Rows.Count(r => r.IsChecked) == 2 && dlg.Chosen.Count == 2;
            dlg.SearchText = "phoenix";
            dlg.RunSearch();
            bool kept = dlg.SearchRows.Count == 1 && dlg.SearchRows[0] == phoenix && phoenix.IsChecked; // the same row, still ticked
            var chosen = dlg.Chosen;
            dlg.ClearSearch();
            bool cleared = dlg.SearchText == "" && dlg.SearchRows.Count == 0 && dlg.Rows.Count(r => r.IsChecked) == 2 && dlg.VisibleItems.Count(r => r.IsChecked) == 2;
            dlg.Close();
            bool keptForPick = true;
            var src = File.ReadAllBytes(searchPdf);
            var bytes = PdfWatermarks.Remove(src, null, chosen, null, out var count, out var warning);
            var clean = F("wm_search_clean.pdf");
            File.WriteAllBytes(clean, bytes);
            bool text = warning == null && count == 5;
            for (int p = 0; p < 3; p++)
            {
                var t = PigText(clean, p);
                text &= !t.Contains("ProjectPhoenix") && !t.Contains("Internalonly".ToLowerInvariant()) && !t.Contains("JaneExample")
                        && t.Contains("Ref77") && t.Contains(Norm($"Body text of page {p + 1}")) && t.Contains("AlphaBravo") && t.Contains("ZuluYankee");
            }
            // pixels: identical outside the removed lines
            using var wb = WinPdfDocument.Load(src);
            using var wa = WinPdfDocument.Load(bytes);
            int outside = 0, inside = 0;
            for (int p = 0; p < 3; p++)
            {
                var pb = Pixels(wb.Render(p, 612, 792));
                var pa = Pixels(wa.Render(p, 612, 792));
                var areas = chosen.SelectMany(c => c.Hits).Where(h => h.Page == p).Select(h => { var r = h.Bounds; r.Inflate(4, 4); return new Rect(r.X, 792 - r.Bottom, r.Width, r.Height); }).ToList();
                for (int y = 0; y < 792; y++)
                    for (int x = 0; x < 612; x++)
                    {
                        int i = (y * 612 + x) * 4;
                        bool differ = pb[i] != pa[i] || pb[i + 1] != pa[i + 1] || pb[i + 2] != pa[i + 2];
                        if (!differ) continue;
                        if (areas.Any(r => r.Contains(x + 0.5, y + 0.5))) inside++; else outside++;
                    }
            }
            Log($"search dialog: first {first}, second {second}, no match {nomatch} (\"{dlg.SearchStatus}\"), kept {kept}, cleared {cleared}; removed {count}; pixels changed inside {inside}, outside {outside}");
            return first && second && nomatch && kept && cleared && keptForPick && text && inside > 200 && outside == 0 && previews > 0;
        });
        step("watermark search: a line that shares one TJ operator with other text further along - only that line's glyphs are removed", () =>
        {
            if (searchScan == null) return false;
            var zulu = searchScan.Search("zulu", out _);
            if (zulu.Count != 1 || zulu[0].Text != "Zulu Yankee") { Log($"zulu: {string.Join(" | ", zulu.Select(c => c.Text))}"); return false; }
            var src = File.ReadAllBytes(searchPdf);
            var bytes = PdfWatermarks.Remove(src, null, zulu, null, out var count, out _);
            var clean = F("wm_search_zulu.pdf");
            File.WriteAllBytes(clean, bytes);
            bool ok = count == 3;
            for (int p = 0; p < 3; p++)
            {
                var t = PigText(clean, p);
                ok &= !t.Contains("ZuluYankee") && t.Contains("AlphaBravo") && t.Contains("ProjectPhoenix");
            }
            var left = Ink(src, 0, new Int32Rect(70, 330, 80, 16));
            var leftAfter = Ink(bytes, 0, new Int32Rect(70, 330, 80, 16));
            Log($"zulu: removed {count}; Alpha Bravo ink {left.Ink} -> {leftAfter.Ink}");
            return ok && left.Ink > 50 && Math.Abs(left.Ink - leftAfter.Ink) <= left.Ink * 0.03; // the kept glyphs are drawn by a rewritten TJ: anti-aliasing may differ by a pixel or two
        });

        // ---------------------------------------------------------------- search = the listing; counts; hidden text; outlines
        step("watermark search = listing: the search results are the category rows themselves - exactly the rows whose item draws a matching line (same objects, same count, no duplicates)", () =>
        {
            if (mixedScan == null || searchScan == null || control == null) return false;
            bool ok = true;
            foreach (var (s, q) in new[] { (mixedScan, "page"), (mixedScan, "e"), (searchScan, "phoenix"), (searchScan, "a"), (control, "Confidential") })
            {
                var dlg = new WatermarkDialog(s, "x.pdf", null);
                dlg.SearchText = q;
                dlg.RunSearch();
                bool Matches(WatermarkTextLine l) => l.Text.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0
                                                     || l.Text.Replace(" ", "").IndexOf(q.Replace(" ", ""), StringComparison.OrdinalIgnoreCase) >= 0;
                var expected = dlg.Rows.Where(r => s.LinesOf(r.Candidate).Any(Matches)).ToList();
                var got = dlg.SearchRows.ToList();
                var listed = s.Candidates.Where(c => !c.IsSearchResult && s.LinesOf(c).Any(Matches)).ToList();
                bool same = got.Count > 0 && got.Count == expected.Count && got.Distinct().Count() == got.Count && got.All(r => dlg.Rows.Contains(r))
                            && new HashSet<WatermarkRow>(got).SetEquals(expected) && dlg.Rows.Select(r => r.Candidate).Distinct().Count() == dlg.Rows.Count
                            && dlg.VisibleItems.Count == got.Count && listed.All(c => got.Count(r => r.Candidate == c) == 1);
                Log($"search = listing \"{q}\": {got.Count} rows ({string.Join(" | ", got.Select(r => r.Title + " [" + r.LocationTag + "]"))}), expected {expected.Count}, listed items {listed.Count}: {same}");
                ok &= same;
                dlg.Close();
            }
            return ok;
        });
        step("watermark dialog (count): search, tick 3 results (one of them a listed category item), clear the search - the 3 ticked rows are visible in their categories, every count says 3, Remove takes those 3", () =>
        {
            var countPdf = F("wm_count.pdf");
            WatermarkTestFiles.Hidden(countPdf); // its marker lines are on one page each: found by search only
            var s = PdfWatermarks.Detect(File.ReadAllBytes(countPdf), null);
            var dlg = new WatermarkDialog(s, "wm_count.pdf", null);
            int listedRows = dlg.Rows.Count;
            dlg.SearchText = "e";
            dlg.RunSearch();
            var listedRow = dlg.SearchRows.FirstOrDefault(r => !r.Candidate.IsSearchResult);
            var others = dlg.SearchRows.Where(r => r.Candidate.IsSearchResult).Take(2).ToList();
            if (listedRow == null || others.Count < 2) { Log($"count: listed {listedRow != null}, groups {others.Count}"); dlg.Close(); return false; }
            listedRow.IsChecked = true;
            foreach (var r in others) r.IsChecked = true;
            bool during = dlg.CountText.StartsWith("3 of ") && dlg.Chosen.Count == 3 && dlg.CanRemove;
            dlg.ClearSearch();
            int Ticked(WatermarkRow h) => h.SectionCount.EndsWith(" selected") ? int.Parse(h.SectionCount.Split(' ')[0]) : 0;
            var visibleTicked = dlg.VisibleItems.Where(r => r.Candidate != null && r.IsChecked).ToList();
            int sections = new[] { WatermarkCategory.Headers, WatermarkCategory.Footers, WatermarkCategory.Body, WatermarkCategory.Graphics }.Sum(c => Ticked(dlg.SectionRow(c)));
            bool after = visibleTicked.Count == 3 && visibleTicked.Contains(listedRow) && others.All(visibleTicked.Contains) && dlg.Rows.Count(r => r.IsChecked) == 3
                         && dlg.CountText == $"3 of {dlg.Rows.Count} selected" && sections == 3 && dlg.Chosen.Count == 3 && dlg.CanRemove
                         && dlg.Rows.Count == listedRows + 2 && others.All(r => r.LocationTag == "found by search") && listedRow.LocationTag != "found by search";
            // searching again shows the same rows, still ticked
            dlg.SearchText = "e";
            dlg.RunSearch();
            bool again = dlg.SearchRows.Contains(listedRow) && others.All(dlg.SearchRows.Contains) && dlg.SearchRows.Count(r => r.IsChecked) == 3 && dlg.CountText.StartsWith("3 of ");
            dlg.ClearSearch();
            var chosen = dlg.Chosen;
            dlg.Close();
            PdfWatermarks.Remove(File.ReadAllBytes(countPdf), null, chosen, null, out var count, out _);
            int hits = chosen.SelectMany(c => c.Hits).Select(h => h.Key).Distinct().Count();
            Log($"count: during {during} ({dlg.CountText}), after {after} ({visibleTicked.Count} visible ticked, sections {sections}), again {again}; chosen {chosen.Count}, removed {count} of {hits} hits");
            return during && after && again && chosen.Count == 3 && count == hits;
        });
        var hiddenPdf = F("wm_hidden.pdf");
        step("watermark hidden text: white on white, grey on the same grey, 3 Tr, 1 pt and outside-the-crop-box text say \"Hidden from view: ...\" first in their \"?\"; a search result's \"?\" has its real signals and its place as a tag (Header / Footer / Body)", () =>
        {
            WatermarkTestFiles.Hidden(hiddenPdf);
            var bytes = File.ReadAllBytes(hiddenPdf);
            var s = PdfWatermarks.Detect(bytes, null);
            using var pv = new WatermarkPreviewer(bytes, null);
            var dlg = new WatermarkDialog(s, "wm_hidden.pdf", pv.Render, -1, null, null, pv.Contrast);
            string TipOf(string q)
            {
                dlg.SearchText = q;
                dlg.RunSearch();
                var r = dlg.SearchRows.FirstOrDefault();
                Log($"hidden \"{q}\": {r?.Tip?.Replace("\n", " | ")} [tag {r?.LocationTag}]");
                return r?.Tip ?? "";
            }
            bool white = TipOf("WHITE SECRET").StartsWith("Hidden from view: same colour");
            bool boxed = TipOf("BOXED HIDDEN").StartsWith("Hidden from view: same colour");
            bool tr3 = TipOf("INVISIBLE LAYER").StartsWith("Hidden from view: invisible text (render mode 3)");
            bool tinyText = TipOf("TINY HIDDEN").StartsWith("Hidden from view: tiny text");
            bool off = TipOf("OUTSIDE CROP").StartsWith("Hidden from view: outside the visible page");
            var vis = TipOf(WatermarkTestFiles.HiddenMarkers[0]);
            bool visible = !vis.Contains("Hidden from view") && vis.Contains("Signals: ") && vis.Contains("14 pt") && vis.Contains("Where: Body")
                           && dlg.SearchRows.Count == 1 && dlg.SearchRows[0].LocationTag == "Body";
            dlg.Close();
            var hf = PdfWatermarks.Detect(File.ReadAllBytes(F("wm_control.pdf")), null);
            var d2 = new WatermarkDialog(hf, "wm_control.pdf", null);
            d2.SearchText = "Company Confidential";
            d2.RunSearch();
            bool footer = d2.SearchRows.Count > 0 && d2.SearchRows.All(r => r.LocationTag.StartsWith("Footer"));
            d2.SearchText = "ACME";
            d2.RunSearch();
            bool header = d2.SearchRows.Any(r => r.LocationTag.StartsWith("Header"));
            d2.Close();
            var wt = PdfWatermarks.Detect(File.ReadAllBytes(F("wm_text.pdf")), null);
            var d3 = new WatermarkDialog(wt, "wm_text.pdf", null);
            d3.SearchText = "confidential";
            d3.RunSearch();
            var cr = d3.SearchRows.FirstOrDefault();
            bool signals = cr != null && !cr.Candidate.IsSearchResult && cr.Tip.Contains("Signals: likely watermark, diagonal") && cr.LocationTag.Length > 0 && cr.Tip.Contains("Matches: \"confidential\"");
            Log($"hidden: white {white}, boxed {boxed}, 3 Tr {tr3}, tiny {tinyText}, off page {off}, visible {visible}; footer tag {footer}, header tag {header}; watermark signals {signals} ({cr?.Tip?.Replace("\n", " | ")})");
            d3.Close();
            return white && boxed && tr3 && tinyText && off && visible && footer && header && signals;
        });
        step("watermark preview outline: the red box of a focused item holds its rendered ink and is at most ~15% larger - also on a cropped page and on pages turned by 90, 180 and 270 degrees", () =>
        {
            if (!File.Exists(hiddenPdf)) return false;
            var bytes = File.ReadAllBytes(hiddenPdf);
            var s = PdfWatermarks.Detect(bytes, null);
            using var pv = new WatermarkPreviewer(bytes, null);
            var dlg = new WatermarkDialog(s, "wm_hidden.pdf", pv.Render, -1, null, null, pv.Contrast) { ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -4000, Top = 100 };
            dlg.Show();
            bool ok = true;
            for (int p = 0; p < 5; p++)
            {
                dlg.SearchText = WatermarkTestFiles.HiddenMarkers[p];
                dlg.RunSearch();
                var row = dlg.SearchRows.FirstOrDefault();
                if (row == null) { ok = false; Log($"outline p{p + 1}: not found"); continue; }
                dlg.FocusRow(row);
                dlg.SetZoomPercent(200);
                Until(() => dlg.PreviewPage == p && dlg.RenderedWidth >= 1500 && dlg.HighlightRects.Count > 0 && dlg.BeforeImage is BitmapSource b0 && b0.PixelWidth == dlg.RenderedWidth, 8000);
                Until(() => false, 300);
                if (dlg.BeforeImage is not BitmapSource bi || dlg.AfterImage is not BitmapSource ai) { ok = false; continue; }
                var pb = Pixels(bi);
                var pa = Pixels(ai);
                int W = bi.PixelWidth, H = bi.PixelHeight, minX = W, minY = H, maxX = -1, maxY = -1;
                if (pa.Length == pb.Length)
                    for (int y = 0; y < H; y++)
                        for (int x = 0; x < W; x++)
                        {
                            int i = (y * W + x) * 4;
                            if (Math.Abs(pb[i] - pa[i]) <= 40 && Math.Abs(pb[i + 1] - pa[i + 1]) <= 40 && Math.Abs(pb[i + 2] - pa[i + 2]) <= 40) continue;
                            minX = Math.Min(minX, x); maxX = Math.Max(maxX, x); minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
                        }
                if (maxX < 0) { ok = false; Log($"outline p{p + 1}: no ink removed"); continue; }
                double sx = dlg.PageViewSize.Width / W, sy = dlg.PageViewSize.Height / H;
                var ink = new Rect(minX * sx, minY * sy, (maxX + 1 - minX) * sx, (maxY + 1 - minY) * sy);
                var u = dlg.HighlightRects.Aggregate(Rect.Empty, (a, r) => { a.Union(r); return a; });
                bool holds = u.Left <= ink.Left + 1 && u.Top <= ink.Top + 1 && u.Right >= ink.Right - 1 && u.Bottom >= ink.Bottom - 1;
                bool tight = u.Width <= ink.Width * 1.15 + 6 && u.Height <= ink.Height * 1.15 + 6;
                Log($"outline p{p + 1} (rotate {s.Rotation(p)}, view box {s.ViewBox(p)}): ink {ink}, box {u}, holds {holds}, tight {tight} ({u.Width / Math.Max(1, ink.Width):0.00} x {u.Height / Math.Max(1, ink.Height):0.00})");
                ok &= holds && tight;
            }
            dlg.Close();
            var reset = Services.AppSettings.Load();
            reset.WatermarkDialogWidth = 0; reset.WatermarkDialogHeight = 0; reset.WatermarkItemColumn = 0; reset.WatermarkListFraction = 0;
            reset.Save();
            return ok;
        });
        step("watermark dialog: pictures for review (only when OPENPAGE_WM_SHOTS is set): nothing ticked, search tags, a hidden item's \"?\", the red box on a page, a cropped page and turned pages", () =>
        {
            var dir = Environment.GetEnvironmentVariable("OPENPAGE_WM_SHOTS");
            if (string.IsNullOrEmpty(dir) || !File.Exists(hiddenPdf)) return true;
            WatermarkDialog Open(byte[] b, WatermarkPreviewer pv, string name) { var d = new WatermarkDialog(PdfWatermarks.Detect(b, null), name, pv.Render, -1, null, null, pv.Contrast) { ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -4000, Top = 100 }; d.Show(); return d; }
            string fx = null;
            for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null && fx == null; d = d.Parent)
                if (File.Exists(Path.Combine(d.FullName, "tests", "fixtures", "pdf_header_footer_logo.pdf"))) fx = Path.Combine(d.FullName, "tests", "fixtures", "pdf_header_footer_logo.pdf");
            var hb = fx != null ? File.ReadAllBytes(fx) : File.ReadAllBytes(F("wm_control.pdf"));
            using (var pv = new WatermarkPreviewer(hb, null))
            {
                var d = Open(hb, pv, "sample.pdf");
                ShotDialog(d, "ui3-01-default-nothing-ticked.png");
                d.SearchText = "e";
                d.RunSearch();
                if (d.SearchRows.FirstOrDefault(r => r.LocationTag.StartsWith("Footer")) is { } foot) d.FocusRow(foot);
                ShotDialog(d, "ui3-02-search-tags.png");
                d.Close();
            }
            var bytes = File.ReadAllBytes(hiddenPdf);
            using (var pv = new WatermarkPreviewer(bytes, null))
            {
                var d = Open(bytes, pv, "wm_hidden.pdf");
                d.SearchText = "WHITE SECRET";
                d.RunSearch();
                var white = d.SearchRows.FirstOrDefault();
                if (white != null) d.FocusRow(white);
                ShotDialog(d, "ui3-03-hidden-tip.png", white);
                string[] names = { "ui3-04-redbox-page.png", "ui3-05-redbox-cropbox.png", "ui3-06-redbox-rotate90.png", "ui3-07-redbox-rotate180.png", "ui3-08-redbox-rotate270.png" };
                for (int p = 0; p < 5; p++)
                {
                    d.SearchText = WatermarkTestFiles.HiddenMarkers[p];
                    d.RunSearch();
                    if (d.SearchRows.FirstOrDefault() is not { } row) continue;
                    d.FocusRow(row);
                    d.ZoomFit();
                    Until(() => d.PreviewPage == p && d.HighlightRects.Count > 0, 4000);
                    ShotDialog(d, names[p]);
                }
                d.Close();
            }
            var reset = Services.AppSettings.Load();
            reset.WatermarkDialogWidth = 0; reset.WatermarkDialogHeight = 0; reset.WatermarkItemColumn = 0; reset.WatermarkListFraction = 0;
            reset.Save();
            return true;
        });

        step("watermark: no false alarms - nothing is checked by default in the other test PDFs (exports, imports, Edit as PDF, other producers)", () =>
        {
            var files = Directory.GetFiles(folder, "*.pdf").Where(f => Path.GetFileName(f) is var n && !n.StartsWith("wm_") && !n.Contains("encrypted")).OrderBy(f => f).ToList();
            var alarms = new List<string>();
            foreach (var file in files)
            {
                try
                {
                    var scan = PdfWatermarks.Detect(File.ReadAllBytes(file), null);
                    foreach (var c in scan.Candidates) Log($"other {Path.GetFileName(file)}: {c}");
                    alarms.AddRange(scan.Recommended.Select(c => $"{Path.GetFileName(file)}: {c.Description}"));
                }
                catch (Exception ex) { Log($"other {Path.GetFileName(file)}: {ex.Message}"); }
            }
            Log($"other PDFs: {files.Count} scanned, {alarms.Count} checked by default {string.Join("; ", alarms)}");
            return (files.Count > 0 || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("OPENPAGE_SELFTEST_ONLY"))) && alarms.Count == 0; // a single group has no other PDFs
        });

        // ---------------------------------------------------------------- page range
        step("watermark: a page range removes the watermark from those pages only", () =>
        {
            var src = F("wm_text.pdf");
            var scan = PdfWatermarks.Detect(File.ReadAllBytes(src), null);
            var pages = PdfWatermarks.ParsePages("2", 3);
            var bytes = PdfWatermarks.Remove(File.ReadAllBytes(src), null, scan.Recommended.ToList(), pages, out var count, out _);
            var path = F("wm_text_page2.pdf");
            File.WriteAllBytes(path, bytes);
            return count == 1 && PigText(path, 0).Contains("CONFIDENTIAL") && !PigText(path, 1).Contains("CONFIDENTIAL") && PigText(path, 2).Contains("CONFIDENTIAL")
                   && PdfWatermarks.ParsePages("1-3", 3).SetEquals(new[] { 0, 1, 2 }) && PdfWatermarks.ParsePages("4", 3) == null
                   && PdfWatermarks.ParsePages("x", 3) == null && PdfWatermarks.PageList(new[] { 0, 1, 2, 4 }) == "pages 1-3, 5";
        });

        // ---------------------------------------------------------------- Edit as PDF: dialog, remove
        var wasMode = TestPdfOpenMode;
        TestPdfOpenMode = PdfOpenMode.Edit;
        var work = F("wm_text_work.pdf");
        File.Copy(F("wm_text.pdf"), work, true);
        var saved = F("wm_text_work (no watermark).pdf");
        if (File.Exists(saved)) File.Delete(saved);
        WatermarkScan editScan = null;
        byte[] editBytes = null;
        step("watermark (Edit as PDF): the PDF tab has Remove Watermark; the scan finds CONFIDENTIAL", () =>
        {
            OpenFile(work);
            if (!IsPdfEditMode || !Until(() => Enumerable.Range(0, _pdfEdit.PageCount).All(p => _pdfEdit.HasText(p)))) return false;
            (editScan, editBytes) = ScanPdfWatermarks();
            return PdfTab.Visibility == Visibility.Visible && PdfRemoveWatermarkButton.IsEnabled
                   && editScan.Recommended.Count() == 1 && editScan.Recommended.First().Text.Contains("CONFIDENTIAL");
        });
        step("watermark dialog: a checkbox per candidate (none ticked, the likely one first and saying so, no Pick on Page button), the permission note, a before / after preview that differs once ticked", () =>
        {
            if (editScan == null) return false;
            using var previewer = new WatermarkPreviewer(editBytes, null);
            var dlg = new WatermarkDialog(editScan, "wm_text_work.pdf", previewer.Render);
            bool boxes = dlg.Rows.Count == editScan.Candidates.Count && dlg.Rows.Count(b => b.IsChecked) == 0 && !dlg.CanRemove && dlg.Chosen.Count == 0
                         && dlg.Rows[0].Candidate.Text.Contains("CONFIDENTIAL") && dlg.Rows[0].Tip.Contains("Signals: likely watermark")
                         && dlg.SectionRow(WatermarkCategory.Body).IsExpanded && dlg.SectionRow(WatermarkCategory.Body).Items.Contains(dlg.Rows[0])
                         && FindLogical<Button>(dlg, b => b.Content is string t && t.Contains("Pick")) == null && !LogicalText(dlg).Contains("Pick on Page");
            bool note = LogicalText(dlg).Contains(WatermarkDialog.PermissionNote) && WatermarkDialog.PermissionNote == "Only remove watermarks from documents you own or have permission to modify.";
            dlg.Rows[0].IsChecked = true;
            dlg.UpdatePreview();
            boxes &= dlg.CanRemove;
            var before = Pixels((BitmapSource)dlg.BeforeImage);
            var after = Pixels((BitmapSource)dlg.AfterImage);
            int differ = 0;
            for (int i = 0; i < Math.Min(before.Length, after.Length); i += 4) if (Math.Abs(before[i] - after[i]) > 30) differ++;
            dlg.Rows[0].IsChecked = false;
            dlg.UpdatePreview();
            bool same = ReferenceEquals(dlg.BeforeImage, dlg.AfterImage) && dlg.Chosen.Count == 0;
            dlg.PageRange = "2-3";
            var scope = dlg.PageScope;
            dlg.PageRange = "9";
            bool bad = dlg.PageScope == null;
            dlg.Rows[0].IsChecked = true;
            dlg.PageRange = "";
            Log($"dialog: {dlg.Rows.Count} boxes, preview {dlg.BeforeImage?.Width}x{dlg.BeforeImage?.Height}, {differ} pixels differ");
            try
            {
                // a picture of the dialog (not activated, so it doesn't take the focus)
                dlg.ShowActivated = false;
                dlg.WindowStartupLocation = WindowStartupLocation.Manual;
                dlg.Left = Left + 40;
                dlg.Top = Top + 40;
                dlg.Show();
                dlg.UpdatePreview();
                dlg.UpdateLayout();
                var root = (FrameworkElement)dlg.Content;
                var rtb = new RenderTargetBitmap((int)root.ActualWidth + 32, (int)root.ActualHeight + 32, 96, 96, PixelFormats.Pbgra32);
                var bg = new DrawingVisual();
                using (var dc = bg.RenderOpen()) dc.DrawRectangle(dlg.Background, null, new Rect(0, 0, rtb.Width, rtb.Height));
                rtb.Render(bg);
                rtb.Render(dlg.Content as Visual);
                Png(rtb, "wm_dialog.png");
            }
            catch (Exception ex) { Log("dialog picture: " + ex.Message); }
            dlg.Close();
            return boxes && note && differ > 200 && same && scope != null && scope.SetEquals(new[] { 1, 2 }) && bad && dlg.Chosen.Count == 1;
        });
        step("watermark (Edit as PDF): Remove saves \"(no watermark)\" as a new file, opens it, the original is unchanged", () =>
        {
            if (editScan == null) return false;
            var originalHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(work)));
            TestWatermarkSavePath = null;
            var ok = RemovePdfWatermarks(editBytes, editScan, editScan.Recommended.ToList(), null, null);
            var sameOriginal = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(work))) == originalHash;
            Log($"edit: {LastWatermarkMessage}; now {_path}");
            return ok && File.Exists(saved) && _path == saved && IsPdfEditMode && !_dirty && sameOriginal && Title.StartsWith("wm_text_work (no watermark).pdf")
                   && LastWatermarkMessage.StartsWith("Removed 3 watermark items") && !LastWatermarkMessage.Contains("still found")
                   && !PigText(saved, 0).Contains("CONFIDENTIAL") && PigText(saved, 0).Contains(Norm("Body text of page 1"))
                   && Until(() => Enumerable.Range(0, _pdfEdit.PageCount).All(p => _pdfEdit.HasText(p)))
                   && !_pdfEdit.Text[0].Blocks.Any(b => b.Content.Text.Contains("CONFIDENTIAL")) && _pdfEdit.Text[0].Blocks.Any(b => b.Content.Text.Contains("Body text of page 1"));
        });
        TestPdfOpenMode = wasMode;
        NewDocument(force: true);

        // ---------------------------------------------------------------- PDF conversion: Leave out watermarks
        var keep = _settings.PdfConvertRemoveWatermarks;
        step("watermark: converting a PDF leaves the detected watermark out (info bar says so); the option off keeps it", () =>
        {
            TestPdfOpenMode = PdfOpenMode.Convert;
            _settings.PdfConvertRemoveWatermarks = true;
            OpenFile(F("wm_text.pdf"));
            var withOut = DocHelpers.PlainText(Editor.Document);
            var info = InfoText.Text;
            _settings.PdfConvertRemoveWatermarks = false;
            OpenFile(F("wm_text.pdf"));
            var with = DocHelpers.PlainText(Editor.Document);
            _settings.PdfConvertRemoveWatermarks = true; // the option is off by default: turned on to check the picture watermark is left out
            OpenFile(F("wm_image.pdf"));
            var images = PictureLayouts.Pictures(Editor.Document).Count();
            _settings.PdfConvertRemoveWatermarks = keep;
            Log($"convert: info \"{info}\"; pictures in the converted picture-watermark PDF: {images}");
            return !withOut.Contains("CONFIDENTIAL") && withOut.Contains("Body text of page 2") && info.Contains("Watermark left out")
                   && with.Contains("CONFIDENTIAL") && images == 0;
        });
        step("watermark: the open dialog offers \"Leave out watermarks\" (off by default, only for Convert)", () =>
        {
            var dlg = new PdfOpenChoiceDialog("x.pdf");
            bool defaults = !dlg.RemoveWatermarks && dlg.Choice == PdfOpenMode.Edit;
            var box = FindLogical<CheckBox>(dlg, c => c.Content is AccessText t && t.Text.Contains("watermarks"));
            bool disabled = box != null && !box.IsEnabled;
            dlg.Choice = PdfOpenMode.Convert;
            bool enabled = box != null && box.IsEnabled;
            dlg.Close();
            return defaults && disabled && enabled;
        });
        _settings.PdfConvertRemoveWatermarks = keep;
        TestPdfOpenMode = wasMode;
        NewDocument(force: true);

        // ---------------------------------------------------------------- the hover box and click to pick (Before)
        string HoverFixture(string n)
        {
            for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
                if (File.Exists(Path.Combine(d.FullName, "tests", "fixtures", n))) return Path.Combine(d.FullName, "tests", "fixtures", n);
            return null;
        }
        WatermarkDialog OpenHover(byte[] b, WatermarkScan s, WatermarkPreviewer pv, string name)
        {
            var d = new WatermarkDialog(s, name, pv.Render, -1, null, null, pv.Contrast) { ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -4000, Top = 100 };
            d.Show();
            Until(() => d.BeforeImage != null && d.PageViewSize.Width > 0, 8000);
            return d;
        }
        Point Mid(WatermarkQuad q) => q.Origin + q.U * (q.Length / 2) + q.N * (q.Height / 2);
        step("watermark hover: a point on the diagonal's band hits it (the box is its turned quad), a point in its upright box but off the band doesn't; a click shows its listed row, focused, not ticked", () =>
        {
            var path = HoverFixture("pdf_watermark_diagonal.pdf") ?? F("wm_text.pdf");
            var bytes = File.ReadAllBytes(path);
            var s = PdfWatermarks.Detect(bytes, null);
            var diag = s.LinesOn(0).FirstOrDefault(l => l.Text.Replace(" ", "").Contains("CONFIDENTIAL"));
            if (diag?.Quad == null) { Log("hover diagonal: no line"); return false; }
            var q = diag.Quad;
            var b = diag.Bounds;
            var on = Mid(q);
            var off = new Point(b.X + b.Width * 0.12, b.Y + b.Height * 0.88); // the upright box's upper-left corner: off the band
            bool hitOn = s.HitTest(0, on) == diag, inBox = b.Contains(off), missOff = s.HitTest(0, off) != diag;
            bool thin = q.Area < b.Width * b.Height * 0.5;
            using var pv = new WatermarkPreviewer(bytes, null);
            var dlg = OpenHover(bytes, s, pv, Path.GetFileName(path));
            var size = dlg.PageViewSize;
            int rowsBefore = dlg.Rows.Count;
            var vOn = s.ToView(0, on, size.Width, size.Height);
            var vOff = s.ToView(0, off, size.Width, size.Height);
            bool hover = dlg.HoverAt(vOn) == diag && dlg.HoverPolygon.Count == 4 && !dlg.HoveredHidden;
            var poly = dlg.HoverPolygon.ToList();
            bool turned = Math.Abs(poly[0].Y - poly[1].Y) > 5 && Math.Abs(poly[0].X - poly[1].X) > 5;
            ShotDialog(dlg, "hover-diagonal.png", null, "OPENPAGE_WM_HOVER_SHOTS");
            bool offNone = dlg.HoverAt(vOff) != diag;
            dlg.ClearHover();
            bool cleared = dlg.HoveredLine == null && dlg.HoverPolygon.Count == 0;
            var owner = s.OwnerOf(diag);
            var row = dlg.PickAt(vOn);
            bool picked = row != null && row.Candidate == owner && !owner.IsSearchResult && !row.IsChecked && row.IsFocusedRow && dlg.FocusedRow == row
                          && dlg.Rows.Count == rowsBefore && dlg.VisibleItems.Contains(row) && dlg.Chosen.Count == 0 && dlg.CountText == $"0 of {rowsBefore} selected";
            Log($"hover diagonal: on {hitOn}, off box {inBox} miss {missOff}, thin {thin} (quad {q.Area:0} vs box {b.Width * b.Height:0}), dialog hover {hover} turned {turned}, off {offNone}, cleared {cleared}, picked {picked} ({row?.Title}; {dlg.CountText})");
            dlg.Close();
            return hitOn && inBox && missOff && thin && hover && turned && offNone && cleared && picked;
        });
        step("watermark hover: hidden text (white on white, 3 Tr, 1 pt) is hoverable and flagged hidden, visible text isn't; its row is listed on open (\"hidden\", not ticked); a click shows that row, clears a search that hides it, and Search then gives the same row", () =>
        {
            var path = HoverFixture("pdf_hidden_text.pdf") ?? hiddenPdf;
            if (!File.Exists(path)) return false;
            var bytes = File.ReadAllBytes(path);
            var s = PdfWatermarks.Detect(bytes, null);
            using var pv = new WatermarkPreviewer(bytes, null);
            var dlg = OpenHover(bytes, s, pv, Path.GetFileName(path));
            dlg.GoToPage(0);
            var size = dlg.PageViewSize;
            WatermarkTextLine LineOf(string t) => s.LinesOn(0).FirstOrDefault(l => l.Text.Contains(t));
            bool Hover(string t, bool hidden)
            {
                var l = LineOf(t);
                if (l?.Quad == null) { Log($"hover hidden: no line \"{t}\""); return false; }
                var got = dlg.HoverAt(s.ToView(0, Mid(l.Quad), size.Width, size.Height));
                Log($"hover hidden \"{t}\": got \"{got?.Text}\", hidden {dlg.HoveredHidden} ({l.Hidden})");
                return got == l && dlg.HoveredHidden == hidden && dlg.HoverPolygon.Count == 4;
            }
            bool ok = dlg.PreviewPage == 0 && dlg.HitLines.Count > 0;
            ok &= Hover("INVISIBLE LAYER TEXT", true);
            ok &= Hover("TINY HIDDEN TEXT", true);
            ok &= Hover(WatermarkTestFiles.HiddenMarkers[0], false);
            ok &= Hover("WHITE SECRET TEXT", true);
            ShotDialog(dlg, "hover-hidden.png", null, "OPENPAGE_WM_HOVER_SHOTS");
            int rowsBefore = dlg.Rows.Count;
            var white = LineOf("WHITE SECRET TEXT");
            var listedRow = dlg.Rows.FirstOrDefault(r => r.Candidate == s.OwnerOf(white));
            dlg.SearchText = "Marker";
            dlg.RunSearch();
            bool searching = dlg.IsSearching;
            var row = dlg.PickAt(s.ToView(0, Mid(white.Quad), size.Width, size.Height));
            bool added = listedRow != null && row == listedRow && !dlg.IsSearching && dlg.Rows.Count == rowsBefore && !row.IsChecked && row.IsFocusedRow && dlg.VisibleItems.Contains(row)
                         && row.Section?.IsExpanded == true && row.LocationTag == "hidden" && row.Tip.StartsWith("Hidden from view:") && !row.Tip.Contains("picked from preview")
                         && dlg.CountText == $"0 of {rowsBefore} selected";
            var again = dlg.PickAt(s.ToView(0, Mid(white.Quad), size.Width, size.Height));
            bool same = again == row && dlg.Rows.Count == rowsBefore;
            dlg.SearchText = "WHITE SECRET";
            dlg.RunSearch();
            bool searchSame = dlg.SearchRows.Count == 1 && dlg.SearchRows[0].Candidate == row.Candidate && dlg.Rows.Count == rowsBefore;
            row = dlg.SearchRows.FirstOrDefault() ?? row;
            row.IsChecked = true;
            dlg.ClearSearch();
            bool kept = dlg.Rows.Contains(row) && row.IsChecked && dlg.Chosen.Count == 1;
            Log($"hover hidden: ok {ok}, searching {searching}, added {added} ({row?.Tip?.Replace("\n", " | ")}), same {same}, search same {searchSame}, kept {kept}; {dlg.CountText}");
            dlg.Close();
            return ok && searching && added && same && searchSame && kept;
        });
        var codesPdf = F("wm_codes.pdf");
        step("watermark pick: a short code that changes per page at the same spot (under a diagonal) is hoverable over the diagonal and listed on open as one row for all pages (\"Similar text at the same spot on 4 pages\", less likely), not ticked; a click shows that row; ticking it removes every page's code", () =>
        {
            WatermarkTestFiles.Codes(codesPdf);
            var bytes = File.ReadAllBytes(codesPdf);
            var s = PdfWatermarks.Detect(bytes, null);
            var code = s.LinesOn(0).FirstOrDefault(l => l.Text.Contains(WatermarkTestFiles.PageCodes[0]));
            var diag = s.LinesOn(0).FirstOrDefault(l => l.Text.Replace(" ", "").Contains("CONFIDENTIAL"));
            if (code?.Quad == null || diag?.Quad == null) { Log("codes: lines missing"); return false; }
            var at = Mid(code.Quad);
            bool overlap = diag.Quad.Contains(at) && s.HitTest(0, at) == code;
            using var pv = new WatermarkPreviewer(bytes, null);
            var dlg = OpenHover(bytes, s, pv, "wm_codes.pdf");
            var size = dlg.PageViewSize;
            int rowsBefore = dlg.Rows.Count;
            var listedRow = dlg.Rows.FirstOrDefault(r => r.Candidate == s.OwnerOf(code));
            var v = s.ToView(0, at, size.Width, size.Height);
            bool hovered = dlg.HoverAt(v) == code;
            var row = dlg.PickAt(v);
            var c = row?.Candidate;
            bool grouped = c != null && row == listedRow && c.Pages.SetEquals(new[] { 0, 1, 2, 3 }) && c.Hits.Count == 4 && row.Tip.Contains("Similar text at the same spot on 4 pages")
                           && row.LocationTag == "less likely" && !c.PickedFromPreview && !row.IsChecked && dlg.Rows.Count == rowsBefore && dlg.CountText == $"0 of {rowsBefore} selected";
            dlg.SearchText = WatermarkTestFiles.PageCodes[3];
            dlg.RunSearch();
            bool oneObject = dlg.SearchRows.Count == 1 && dlg.SearchRows[0].Candidate == c && dlg.Rows.Count == rowsBefore;
            if (dlg.SearchRows.FirstOrDefault() is { } found) found.IsChecked = true; // a ticked pick stays when the search is cleared
            dlg.ClearSearch();
            // the diagonal over it is still its own item, and a body line isn't grouped as a code
            bool diagSeparate = s.OwnerOf(diag) != c;
            row = dlg.Rows.FirstOrDefault(r => r.Candidate == c);
            bool removedAll = false;
            if (row != null && row.IsChecked)
            {
                var cleaned = PdfWatermarks.Remove(bytes, null, dlg.Chosen, null, out int removed, out _);
                var outPath = F("wm_codes_clean.pdf");
                File.WriteAllBytes(outPath, cleaned);
                removedAll = Enumerable.Range(0, 4).All(p => !PigText(outPath, p).Contains(Norm(WatermarkTestFiles.PageCodes[p])) && PigText(outPath, p).Contains(Norm("Body text of page")) && PigText(outPath, p).Contains(Norm("CONFIDENTIAL")));
                Log($"codes: removed {removed}");
            }
            Log($"codes: overlap {overlap}, hovered {hovered}, grouped {grouped} ({row?.Tip?.Replace("\n", " | ")}), one object {oneObject}, diagonal separate {diagSeparate}, removed all {removedAll}");
            dlg.Close();
            return overlap && hovered && grouped && oneObject && diagSeparate && removedAll;
        });
        step("watermark pick: an ordinary line (not a code) isn't grouped with other pages' lines at the same spot", () =>
        {
            var s = PdfWatermarks.Detect(File.ReadAllBytes(codesPdf), null);
            var body = s.LinesOn(0).FirstOrDefault(l => l.Text.StartsWith("This is the second line"));
            var before = s.OwnerOf(body);
            var c = s.Pick(body);
            Log($"codes body: {c?.Description} pages {c?.PagesText}, same object {c == before}");
            return c != null && c == before && !c.Reasons.Contains("Similar text");
        });

        // ---------------------------------------------------------------- the listing on open has everything hover can find
        string FixtureOrMade(string name, Action<string> make)
        {
            var fx = HoverFixture(name);
            if (fx != null) return fx;
            var made = F(name);
            make(made);
            return made;
        }
        var formsPdf = FixtureOrMade("pdf_xobject_annots.pdf", WatermarkTestFiles.FormsAnnots);
        step("watermark consistency: on each watermark fixture, every watermark-like line the hover box finds (hidden, repeated on 2+ pages, a per-page code, diagonal or see-through) already has a row on open - no click needed; nothing is ticked; a visible line on one page only isn't listed from its lines", () =>
        {
            var names = new[] { "pdf_watermark_diagonal.pdf", "pdf_header_footer_logo.pdf", "pdf_30pages_sections.pdf", "pdf_tagged_pagination.pdf", "pdf_stamp_logo.pdf", "pdf_hidden_text.pdf", "pdf_page_codes.pdf", "pdf_xobject_annots.pdf" };
            var made = new Dictionary<string, Action<string>>
            {
                ["pdf_watermark_diagonal.pdf"] = p => File.Copy(F("wm_text.pdf"), p, true), ["pdf_header_footer_logo.pdf"] = p => File.Copy(F("wm_control.pdf"), p, true),
                ["pdf_30pages_sections.pdf"] = WatermarkTestFiles.Running, ["pdf_tagged_pagination.pdf"] = WatermarkTestFiles.TaggedFooter, ["pdf_stamp_logo.pdf"] = WatermarkTestFiles.Mixed,
                ["pdf_hidden_text.pdf"] = WatermarkTestFiles.Hidden, ["pdf_page_codes.pdf"] = WatermarkTestFiles.Codes, ["pdf_xobject_annots.pdf"] = WatermarkTestFiles.FormsAnnots,
            };
            static string Key(string t) => System.Text.RegularExpressions.Regex.Replace(System.Text.RegularExpressions.Regex.Replace(t.ToUpperInvariant(), @"\d+", "#"), @"\s+", " ").Trim();
            static bool Code(string t) => t.Trim().Length is > 0 and <= 24 && t.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 3 && System.Text.RegularExpressions.Regex.IsMatch(t, @"\d");
            bool ok = true;
            foreach (var name in names)
            {
                var path = FixtureOrMade(name, made[name]);
                var bytes = File.ReadAllBytes(path);
                var sw = Stopwatch.StartNew();
                var s = PdfWatermarks.Detect(bytes, null);
                var detectMs = sw.ElapsedMilliseconds;
                using var pv = new WatermarkPreviewer(bytes, null);
                sw.Restart();
                var dlg = OpenHover(bytes, s, pv, name);
                var openMs = sw.ElapsedMilliseconds;
                Until(() => dlg.SamplingDone, 15000);
                var rowsOf = dlg.Rows.ToDictionary(r => r.Candidate);
                var all = Enumerable.Range(0, s.PageCount).SelectMany(p => s.LinesOn(p)).ToList();
                var pagesOfKey = all.GroupBy(l => Key(l.Text)).ToDictionary(g => g.Key, g => g.Select(l => l.Page).Distinct().Count());
                int need = Math.Max(2, (int)Math.Ceiling(s.PageCount * 0.6));
                var misses = new List<string>();
                int checkedLines = 0;
                foreach (var l in all)
                {
                    bool hidden = l.Hidden != WatermarkHidden.None;
                    bool repeated = pagesOfKey[Key(l.Text)] >= 2;
                    var mid = l.Bounds.Y + l.Bounds.Height / 2;
                    bool perPage = s.PageCount >= 2 && Code(l.Text) && all.Where(o => Code(o.Text) && Math.Abs(o.Size - l.Size) < 0.5 && Math.Abs(o.Bounds.Y + o.Bounds.Height / 2 - mid) < 6
                                                                                   && Math.Abs(o.Bounds.Left - l.Bounds.Left) < 15).Select(o => o.Page).Distinct().Count() >= need;
                    bool look = Math.Abs(Math.Abs(((l.Angle % 180) + 180) % 180) - 45) < 30 || l.Alpha < 0.95;
                    if (!(hidden || repeated || perPage || look)) continue;
                    checkedLines++;
                    var owner = s.OwnerOf(l);
                    if (owner == null || !rowsOf.TryGetValue(owner, out var row)) { misses.Add($"p{l.Page + 1} \"{l.Text}\" (no row; owner {owner?.Description})"); continue; }
                    if (hidden && !row.Tip.StartsWith("Hidden from view:") && owner.Kind == WatermarkKind.Text) misses.Add($"p{l.Page + 1} \"{l.Text}\" (hidden, row not flagged)");
                    if (perPage && !repeated && owner.Pages.Count < need) misses.Add($"p{l.Page + 1} \"{l.Text}\" (code not grouped: {owner.PagesText})");
                    // hovering it and clicking adds nothing: it shows the row already there
                    if (l.Page == dlg.PreviewPage && l.Quad != null)
                    {
                        var size = dlg.PageViewSize;
                        int before = dlg.Rows.Count;
                        var at = s.ToView(l.Page, Mid(l.Quad), size.Width, size.Height);
                        if (dlg.HoverAt(at) == l && (dlg.PickAt(at) is not { } picked || picked != row || dlg.Rows.Count != before))
                            misses.Add($"p{l.Page + 1} \"{l.Text}\" (a click added or showed another row)");
                    }
                }
                // a visible line on one page only (not watermark-like) isn't listed from its lines
                var stray = s.Candidates.Where(c => c.FromLines && c.Hidden == WatermarkHidden.None && !c.Key.StartsWith("pc:") && c.Pages.Count < 2
                                                    && s.LinesOf(c).All(l => Math.Abs(l.Angle) < 3 && l.Alpha >= 0.95)).ToList();
                bool none = dlg.Rows.All(r => !r.IsChecked) && dlg.Chosen.Count == 0;
                Log($"consistency {name}: {s.Candidates.Count} rows, {checkedLines} watermark-like lines checked, detect {detectMs} ms, open {openMs} ms; misses {misses.Count}: {string.Join("; ", misses.Take(6))}; stray {stray.Count}; unticked {none}");
                ok &= misses.Count == 0 && stray.Count == 0 && none && checkedLines > 0;
                dlg.Close();
            }
            return ok;
        });
        step("watermark form XObject + text box annotations: a plain form drawn on every page and a /FreeText repeated on every page are listed on open (unticked, \"less likely\"); removing them takes the form's text and the annotations off every page, the body stays", () =>
        {
            var bytes = File.ReadAllBytes(formsPdf);
            var s = PdfWatermarks.Detect(bytes, null);
            foreach (var c in s.Candidates) Log($"forms: {c} - {PdfWatermarks.Category(s, c)} - {c.Reasons}");
            var form = s.Candidates.FirstOrDefault(c => c.Kind == WatermarkKind.Picture && c.Text.Contains(WatermarkTestFiles.FormText));
            var box = s.Candidates.FirstOrDefault(c => c.Kind == WatermarkKind.TextBox && c.Text.Contains(WatermarkTestFiles.BoxText));
            bool listed = form != null && box != null && form.Pages.SetEquals(new[] { 0, 1, 2 }) && box.Pages.SetEquals(new[] { 0, 1, 2 })
                          && !form.Selected && !box.Selected && !form.Recommended && !box.Recommended && box.LessLikely && box.Reasons.StartsWith("less likely")
                          && PdfWatermarks.Category(s, box) == WatermarkCategory.Graphics;
            if (!listed) { Log($"forms: form {form}, box {box}"); return false; }
            var cleaned = PdfWatermarks.Remove(bytes, null, new[] { form, box }, null, out int removed, out var warning);
            var outPath = F("wm_forms_clean.pdf");
            File.WriteAllBytes(outPath, cleaned);
            var doc = PdfSharp.Pdf.IO.PdfReader.Open(outPath, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
            int annotsLeft = Enumerable.Range(0, 3).Sum(p => (PdfTextScanner.Resolve(doc.Pages[p].Elements["/Annots"]) as PdfArray)?.Elements.Count ?? 0);
            bool before = PigText(formsPdf, 0).Contains(Norm(WatermarkTestFiles.FormText));
            bool gone = Enumerable.Range(0, 3).All(p => !PigText(outPath, p).Contains(Norm(WatermarkTestFiles.FormText)) && PigText(outPath, p).Contains(Norm($"Body text of page {p + 1}")));
            var again = PdfWatermarks.Detect(cleaned, null);
            bool noneLeft = !again.Candidates.Any(c => c.Kind == WatermarkKind.TextBox || c.Text.Contains(WatermarkTestFiles.FormText));
            Log($"forms: removed {removed}, warning {warning}, annotations left {annotsLeft}, text before {before}, gone {gone}, none left {noneLeft}");
            return removed == 6 && warning == null && annotsLeft == 0 && before && gone && noneLeft;
        });

        // ---------------------------------------------------------------- Word documents
        var docx = F("wm_docx.docx");
        var docxOut = F("wm_docx_removed.docx");
        step("watermark (docx): Layout › Watermark › Remove Watermark removes Word's header watermark and keeps the header text", () =>
        {
            WatermarkTestFiles.Docx(docx);
            OpenFile(docx);
            int removed = RemoveDocxWatermarks();
            int again = RemoveDocxWatermarks();
            if (!SaveTo(docxOut)) return false;
            using var zip = ZipFile.OpenRead(docxOut);
            var headers = zip.Entries.Where(e => e.FullName.StartsWith("word/header")).Select(e => { using var r = new StreamReader(e.Open()); return r.ReadToEnd(); }).ToList();
            var body = new StreamReader(zip.GetEntry("word/document.xml")!.Open()).ReadToEnd();
            Log($"docx: removed {removed}, again {again}; headers: {string.Join(" | ", headers.Select(h => h.Length))}");
            return removed == 1 && again == 0 && headers.Count >= 1 && headers.All(h => !h.Contains("PowerPlusWaterMarkObject") && !h.Contains("CONFIDENTIAL"))
                   && headers.Any(h => h.Contains("Header text stays")) && body.Contains("Body text of the watermark test.") && SchemaErrors(docxOut) == 0;
        });
        NewDocument(force: true);
    }

    /// <summary>All the text of a window's TextBlocks / AccessTexts (logical tree).</summary>
    private static string LogicalText(DependencyObject root)
    {
        var sb = new StringBuilder();
        void Walk(object o)
        {
            if (o is TextBlock t) sb.Append(t.Text).Append('\n');
            if (o is DependencyObject d) foreach (var c in LogicalTreeHelper.GetChildren(d)) Walk(c);
        }
        Walk(root);
        return sb.ToString();
    }

    private static T FindLogical<T>(DependencyObject root, Func<T, bool> match) where T : DependencyObject
    {
        foreach (var c in LogicalTreeHelper.GetChildren(root))
        {
            if (c is T t && match(t)) return t;
            if (c is DependencyObject d && FindLogical(d, match) is T found) return found;
        }
        return null;
    }

    /// <summary>The watermark test files (deterministic, PDFsharp / Open XML SDK).</summary>
    private static class WatermarkTestFiles
    {
        public static readonly string[] Names = { "tagged", "layer", "annot", "image", "text", "vector", "control" };

        public static void Generate(string folder)
        {
            foreach (var name in Names)
            {
                var doc = new PdfDocument();
                doc.Info.Title = "OpenPage watermark test: " + name;
                doc.Info.CreationDate = new DateTime(2026, 1, 1);
                doc.Info.ModificationDate = new DateTime(2026, 1, 1);
                var helv = new PdfDictionary(doc);
                helv.Elements["/Type"] = new PdfName("/Font");
                helv.Elements["/Subtype"] = new PdfName("/Type1");
                helv.Elements["/BaseFont"] = new PdfName("/Helvetica");
                helv.Elements["/Encoding"] = new PdfName("/WinAnsiEncoding");
                doc.Internals.AddObject(helv);
                PdfDictionary shared = null; // the XObject / layer / ExtGState every page uses
                PdfDictionary shared2 = null;
                for (int p = 0; p < 3; p++)
                {
                    var page = doc.AddPage();
                    page.Width = XUnit.FromPoint(612);
                    page.Height = XUnit.FromPoint(792);
                    using (var g = XGraphics.FromPdfPage(page))
                    {
                        var times = new XFont("Times New Roman", 12);
                        g.DrawString($"Body text of page {p + 1} of the test document.", times, XBrushes.Black, 72, 100, XStringFormats.BaseLineLeft);
                        g.DrawString("This is the second line of the body, which must stay.", times, XBrushes.Black, 72, 118, XStringFormats.BaseLineLeft);
                        g.DrawString("Closing body line at the bottom of the page.", times, XBrushes.Black, 72, 700, XStringFormats.BaseLineLeft);
                        if (name == "text")
                        {
                            var state = g.Save();
                            g.RotateAtTransform(-45, new XPoint(306, 396));
                            g.DrawString("CONFIDENTIAL", new XFont("Arial", 64, XFontStyleEx.Bold), new XSolidBrush(XColor.FromArgb(190, 190, 190)),
                                         new XRect(0, 0, 612, 792), XStringFormats.Center);
                            g.Restore(state);
                        }
                        if (name == "control")
                        {
                            var small = new XFont("Arial", 9);
                            g.DrawString("ACME Corporation - Quarterly Report", small, XBrushes.Black, 300, 44, XStringFormats.BaseLineLeft);
                            g.DrawString($"Company Confidential - Page {p + 1} of 3", new XFont("Arial", 8), XBrushes.Black, 72, 760, XStringFormats.BaseLineLeft);
                            using var logo = XImage.FromStream(new MemoryStream(Logo()));
                            g.DrawImage(logo, 40, 30, 40, 40);
                        }
                    }
                    var fonts = Dict(doc, page.Resources, "/Font");
                    fonts.Elements["/WmF"] = helv.Reference;
                    switch (name)
                    {
                        case "tagged":
                            Raw(doc, page, "/Artifact <</Type /Pagination /Subtype /Watermark>> BDC q 0.6 g BT /WmF 60 Tf 0.7071 0.7071 -0.7071 0.7071 170 260 Tm (TAGGED MARK) Tj ET Q EMC\n");
                            break;
                        case "layer":
                            if (shared == null)
                            {
                                shared = new PdfDictionary(doc);
                                shared.Elements["/Type"] = new PdfName("/OCG");
                                shared.Elements["/Name"] = new PdfString("Watermark");
                                doc.Internals.AddObject(shared);
                                var oc = new PdfDictionary(doc);
                                var ocgs = new PdfArray(doc);
                                ocgs.Elements.Add(shared.Reference);
                                oc.Elements["/OCGs"] = ocgs;
                                var d = new PdfDictionary(doc);
                                var on = new PdfArray(doc);
                                on.Elements.Add(shared.Reference);
                                d.Elements["/ON"] = on;
                                var order = new PdfArray(doc);
                                order.Elements.Add(shared.Reference);
                                d.Elements["/Order"] = order;
                                oc.Elements["/D"] = d;
                                doc.Internals.Catalog.Elements["/OCProperties"] = oc;
                            }
                            Dict(doc, page.Resources, "/Properties").Elements["/MC0"] = shared.Reference;
                            Raw(doc, page, "/OC /MC0 BDC q 0.55 g BT /WmF 54 Tf 1 0 0 1 130 420 Tm (LAYER MARK) Tj ET Q EMC\n");
                            break;
                        case "annot":
                        {
                            if (shared == null)
                            {
                                shared = Form(doc, "q 0.6 g BT /WmF 40 Tf 20 80 Td (ANNOT MARK) Tj ET Q", 400, 200, helv);
                                shared2 = Form(doc, "q 0.8 0 0 RG 3 w 2 2 116 46 re S BT 0.8 0 0 rg /WmF 20 Tf 14 18 Td (APPROVED) Tj ET Q", 120, 50, helv);
                            }
                            var annots = new PdfArray(doc);
                            annots.Elements.Add(Annot(doc, "/Watermark", new[] { 106.0, 300, 506, 500 }, shared, null).Reference);
                            if (p == 0) annots.Elements.Add(Annot(doc, "/Stamp", new[] { 440.0, 720, 560, 770 }, shared2, "/Approved").Reference);
                            page.Elements["/Annots"] = annots;
                            break;
                        }
                        case "image":
                            if (shared == null)
                            {
                                shared = new PdfDictionary(doc);
                                shared.Elements["/Type"] = new PdfName("/XObject");
                                shared.Elements["/Subtype"] = new PdfName("/Image");
                                shared.Elements["/Width"] = new PdfInteger(2);
                                shared.Elements["/Height"] = new PdfInteger(2);
                                shared.Elements["/ColorSpace"] = new PdfName("/DeviceRGB");
                                shared.Elements["/BitsPerComponent"] = new PdfInteger(8);
                                shared.CreateStream(new byte[] { 40, 90, 200, 40, 90, 200, 40, 90, 200, 40, 90, 200 });
                                doc.Internals.AddObject(shared);
                                shared2 = new PdfDictionary(doc);
                                shared2.Elements["/Type"] = new PdfName("/ExtGState");
                                shared2.Elements["/ca"] = new PdfReal(0.3);
                                shared2.Elements["/CA"] = new PdfReal(0.3);
                                doc.Internals.AddObject(shared2);
                            }
                            Dict(doc, page.Resources, "/XObject").Elements["/WmImg"] = shared.Reference;
                            Dict(doc, page.Resources, "/ExtGState").Elements["/WmGs"] = shared2.Reference;
                            Raw(doc, page, "q /WmGs gs 300 0 0 300 156 216 cm /WmImg Do Q\n");
                            break;
                        case "vector":
                            if (shared2 == null)
                            {
                                shared2 = new PdfDictionary(doc);
                                shared2.Elements["/Type"] = new PdfName("/ExtGState");
                                shared2.Elements["/ca"] = new PdfReal(0.35);
                                doc.Internals.AddObject(shared2);
                            }
                            Dict(doc, page.Resources, "/ExtGState").Elements["/WmGs"] = shared2.Reference;
                            // a diagonal band of shapes drawn as outlines (text converted to paths looks like this), semi-transparent
                            Raw(doc, page, "q /WmGs gs 0.5 g 0.7071 0.7071 -0.7071 0.7071 306 410 cm -190 -28 70 56 re -110 -28 70 56 re -30 -28 70 56 re 50 -28 70 56 re 130 -28 60 56 re f Q\n");
                            break;
                        case "control":
                            // a black rule under the running header on every page (must not be a watermark)
                            Raw(doc, page, "q 0 G 0.75 w 72 742 m 540 742 l S Q\n");
                            break;
                    }
                }
                doc.Save(Path.Combine(folder, $"wm_{name}.pdf"));
            }
        }

        /// <summary>A 30-page report: a running header (fixed title on the left, a different section title on the right of each
        /// page), a "Page n of 30" footer, and big black centred headings in the body ("Sample Results", "Draft Plan", ...)
        /// followed by body text - none of the headings is a watermark.</summary>
        public static void Running(string path)
        {
            var doc = new PdfDocument();
            doc.Info.Title = "OpenPage watermark test: running header";
            doc.Info.CreationDate = new DateTime(2026, 1, 1);
            doc.Info.ModificationDate = new DateTime(2026, 1, 1);
            string[] sections = { "Executive Summary", "Market Overview", "Operations", "Financial Statements", "Risk Factors", "Outlook", "Appendix" };
            string[] headings = { "Sample Results", "Draft Plan", "Introduction", "Copy of the Methods", "Preview of Findings", "Discussion" };
            var small = new XFont("Arial", 9);
            var heading = new XFont("Arial", 28, XFontStyleEx.Bold);
            var times = new XFont("Times New Roman", 11);
            for (int p = 0; p < 30; p++)
            {
                var page = doc.AddPage();
                page.Width = XUnit.FromPoint(612);
                page.Height = XUnit.FromPoint(792);
                using var g = XGraphics.FromPdfPage(page);
                g.DrawString("Annual Report 2026", small, XBrushes.Black, 72, 40, XStringFormats.BaseLineLeft);
                var title = $"Section {p / 3 + 1}: {sections[p / 3 % sections.Length]}";
                g.DrawString(title, small, XBrushes.Black, 540 - g.MeasureString(title, small).Width, 40, XStringFormats.BaseLineLeft);
                var h = headings[p % headings.Length];
                g.DrawString(h, heading, XBrushes.Black, 306 - g.MeasureString(h, heading).Width / 2, 140, XStringFormats.BaseLineLeft);
                for (int k = 0; k < 12; k++)
                    g.DrawString($"Paragraph {k + 1} of page {p + 1}: the figures for this part of the report follow.", times, XBrushes.Black, 72, 175 + k * 15, XStringFormats.BaseLineLeft);
                var foot = $"Page {p + 1} of 30";
                g.DrawString(foot, small, XBrushes.Black, 306 - g.MeasureString(foot, small).Width / 2, 765, XStringFormats.BaseLineLeft);
            }
            doc.Save(path);
        }

        /// <summary>A one-page PDF whose header (/Artifact with a named /Type /Pagination property list) and footer (/Artifact
        /// /Pagination /Subtype /Footer) are tagged; the header section also draws a diagonal light "DRAFT COPY" watermark (as
        /// word processors do with a watermark placed in the header).</summary>
        public static void TaggedFooter(string path)
        {
            var doc = new PdfDocument();
            doc.Info.Title = "OpenPage watermark test: tagged header and footer";
            doc.Info.CreationDate = new DateTime(2026, 1, 1);
            doc.Info.ModificationDate = new DateTime(2026, 1, 1);
            var helv = new PdfDictionary(doc);
            helv.Elements["/Type"] = new PdfName("/Font");
            helv.Elements["/Subtype"] = new PdfName("/Type1");
            helv.Elements["/BaseFont"] = new PdfName("/Helvetica");
            helv.Elements["/Encoding"] = new PdfName("/WinAnsiEncoding");
            doc.Internals.AddObject(helv);
            var page = doc.AddPage();
            page.Width = XUnit.FromPoint(612);
            page.Height = XUnit.FromPoint(792);
            using (var g = XGraphics.FromPdfPage(page))
            {
                var times = new XFont("Times New Roman", 12);
                g.DrawString("Body text of page 1 of the test document.", times, XBrushes.Black, 72, 100, XStringFormats.BaseLineLeft);
                g.DrawString("This is the second line of the body, which must stay.", times, XBrushes.Black, 72, 118, XStringFormats.BaseLineLeft);
            }
            Dict(doc, page.Resources, "/Font").Elements["/WmF"] = helv.Reference;
            var props = new PdfDictionary(doc);
            props.Elements["/Type"] = new PdfName("/Pagination");
            Dict(doc, page.Resources, "/Properties").Elements["/HF0"] = props;
            Raw(doc, page, "/Artifact /HF0 BDC q 0 g BT /WmF 9 Tf 1 0 0 1 72 750 Tm (Tagged report title) Tj ET " +
                           "0.75 g BT /WmF 60 Tf 0.7071 0.7071 -0.7071 0.7071 170 260 Tm (DRAFT COPY) Tj ET Q EMC\n" +
                           "/Artifact <</Type /Pagination /Subtype /Footer>> BDC q 0 g BT /WmF 9 Tf 1 0 0 1 290 30 Tm (Page 1) Tj ET Q EMC\n");
            doc.Save(path);
        }

        private static PdfDocument NewDoc(string title)
        {
            var doc = new PdfDocument();
            doc.Info.Title = "OpenPage watermark test: " + title;
            doc.Info.CreationDate = new DateTime(2026, 1, 1);
            doc.Info.ModificationDate = new DateTime(2026, 1, 1);
            return doc;
        }

        private static void BodyLines(XGraphics g, int p)
        {
            var times = new XFont("Times New Roman", 12);
            g.DrawString($"Body text of page {p + 1} of the test document.", times, XBrushes.Black, 72, 100, XStringFormats.BaseLineLeft);
            g.DrawString("This is the second line of the body, which must stay.", times, XBrushes.Black, 72, 118, XStringFormats.BaseLineLeft);
            g.DrawString("Closing body line at the bottom of the page.", times, XBrushes.Black, 72, 700, XStringFormats.BaseLineLeft);
        }

        /// <summary>Three pages, each with a light grey box (a drawing) with "APPROVED BY QA" inside it - one Graphics item -
        /// and a big black "SAMPLE PAGE" lower down (Body, listed but not recommended).</summary>
        public static void Mixed(string path)
        {
            var doc = NewDoc("graphics and body text");
            var arial = new XFont("Arial", 12);
            var big = new XFont("Arial", 30, XFontStyleEx.Bold);
            for (int p = 0; p < 3; p++)
            {
                var page = doc.AddPage();
                page.Width = XUnit.FromPoint(612);
                page.Height = XUnit.FromPoint(792);
                using var g = XGraphics.FromPdfPage(page);
                BodyLines(g, p);
                g.DrawRectangle(new XSolidBrush(XColor.FromArgb(230, 230, 230)), 206, 300, 200, 60);
                g.DrawString("APPROVED BY QA", arial, XBrushes.Black, 306 - g.MeasureString("APPROVED BY QA", arial).Width / 2, 335, XStringFormats.BaseLineLeft);
                g.DrawString("SAMPLE PAGE", big, XBrushes.Black, 306 - g.MeasureString("SAMPLE PAGE", big).Width / 2, 560, XStringFormats.BaseLineLeft);
            }
            doc.Save(path);
        }

        /// <summary>The visible marker line of each page of Hidden (unique words, with ascenders and descenders).</summary>
        public static readonly string[] HiddenMarkers = { "Marker alpha typography", "Marker bravo quickly", "Marker charlie yearly", "Marker delta happy", "Marker echo jumping" };

        /// <summary>Five pages of text that can't be seen, and pages Windows shows cropped or turned (tests\fixtures\
        /// pdf_hidden_text.pdf is the same): page 1 white text on the white page, grey text on a box of the same grey, 1 pt
        /// text, invisible (3 Tr) text, a body line; page 2 a /CropBox (60 60 552 732) and text outside it; pages 3-5
        /// /Rotate 90, 180, 270. Each page has a visible Arial marker line (HiddenMarkers) at 100, 200 (from the top).</summary>
        public static void Hidden(string path)
        {
            var doc = NewDoc("hidden text, crop box, rotated pages");
            var helv = new PdfDictionary(doc);
            helv.Elements["/Type"] = new PdfName("/Font");
            helv.Elements["/Subtype"] = new PdfName("/Type1");
            helv.Elements["/BaseFont"] = new PdfName("/Helvetica");
            helv.Elements["/Encoding"] = new PdfName("/WinAnsiEncoding");
            doc.Internals.AddObject(helv);
            var arial = new XFont("Arial", 14);
            var tiny = new XFont("Arial", 1);
            for (int p = 0; p < 5; p++)
            {
                var page = doc.AddPage();
                page.Width = XUnit.FromPoint(612);
                page.Height = XUnit.FromPoint(792);
                using (var g = XGraphics.FromPdfPage(page))
                {
                    g.DrawString(HiddenMarkers[p], arial, XBrushes.Black, 100, 200, XStringFormats.BaseLineLeft);
                    g.DrawString($"Body text of hidden test page {p + 1}.", arial, XBrushes.Black, 100, 480, XStringFormats.BaseLineLeft);
                    if (p == 0)
                    {
                        g.DrawString("WHITE SECRET TEXT", arial, XBrushes.White, 100, 300, XStringFormats.BaseLineLeft);
                        var grey = XColor.FromArgb(128, 128, 128);
                        g.DrawRectangle(new XSolidBrush(grey), 90, 335, 300, 40);
                        g.DrawString("BOXED HIDDEN TEXT", arial, new XSolidBrush(grey), 100, 360, XStringFormats.BaseLineLeft);
                        g.DrawString("TINY HIDDEN TEXT", tiny, XBrushes.Black, 100, 420, XStringFormats.BaseLineLeft);
                    }
                    if (p == 1) g.DrawString("OUTSIDE CROP TEXT", arial, XBrushes.Black, 20, 775, XStringFormats.BaseLineLeft);
                }
                if (p == 0)
                {
                    Dict(doc, page.Resources, "/Font").Elements["/HvF"] = helv.Reference;
                    Raw(doc, page, "q BT /HvF 12 Tf 3 Tr 1 0 0 1 100 540 Tm (INVISIBLE LAYER TEXT) Tj ET Q\n");
                }
                if (p == 1) page.Elements["/CropBox"] = new PdfArray(doc, new PdfInteger(60), new PdfInteger(60), new PdfInteger(552), new PdfInteger(732));
                if (p >= 2) page.Elements["/Rotate"] = new PdfInteger(90 * (p - 1));
            }
            doc.Save(path);
        }

        /// <summary>The code drawn on each page of Codes (different letters and digits on every page).</summary>
        public static readonly string[] PageCodes = { "QXK-7341", "MWP-2208", "BNV-5917", "RTG-0462" };

        /// <summary>Four pages (tests\fixtures\pdf_page_codes.pdf is the same): body lines, a big see-through red diagonal
        /// "CONFIDENTIAL" through the middle and, under it at the same spot on every page (288, 400 from the top), a 9 pt
        /// code that changes per page (PageCodes).</summary>
        public static void Codes(string path)
        {
            var doc = NewDoc("per-page codes under a diagonal watermark");
            var big = new XFont("Arial", 72, XFontStyleEx.Bold);
            var small = new XFont("Arial", 9);
            for (int p = 0; p < 4; p++)
            {
                var page = doc.AddPage();
                page.Width = XUnit.FromPoint(612);
                page.Height = XUnit.FromPoint(792);
                using var g = XGraphics.FromPdfPage(page);
                BodyLines(g, p);
                var state = g.Save();
                g.RotateAtTransform(-45, new XPoint(306, 396));
                var w = g.MeasureString("CONFIDENTIAL", big).Width;
                g.DrawString("CONFIDENTIAL", big, new XSolidBrush(XColor.FromArgb(70, 200, 0, 0)), 306 - w / 2, 430, XStringFormats.BaseLineLeft);
                g.Restore(state);
                g.DrawString(PageCodes[p], small, XBrushes.Black, 288, 400, XStringFormats.BaseLineLeft);
            }
            doc.Save(path);
        }

        /// <summary>The text of FormsAnnots' form XObject and of its text box annotation.</summary>
        public const string FormText = "Archive set B", BoxText = "Checked by records office";

        /// <summary>Three pages (tests\fixtures\pdf_xobject_annots.pdf is the same): body lines, a plain form XObject drawn at
        /// the same place on every page that draws dark upright 10 pt text (FormText; it scores low), and a /FreeText
        /// annotation with the same text (BoxText) and appearance on every page.</summary>
        public static void FormsAnnots(string path)
        {
            var doc = NewDoc("form XObject and text box annotations");
            var helv = new PdfDictionary(doc);
            helv.Elements["/Type"] = new PdfName("/Font");
            helv.Elements["/Subtype"] = new PdfName("/Type1");
            helv.Elements["/BaseFont"] = new PdfName("/Helvetica");
            helv.Elements["/Encoding"] = new PdfName("/WinAnsiEncoding");
            doc.Internals.AddObject(helv);
            var form = Form(doc, "q 0.2 g BT /WmF 10 Tf 4 10 Td (" + FormText + ") Tj ET Q", 200, 30, helv);
            var look = Form(doc, "q 0 0 0.6 rg BT /WmF 9 Tf 4 10 Td (" + BoxText + ") Tj ET Q", 180, 30, helv);
            for (int p = 0; p < 3; p++)
            {
                var page = doc.AddPage();
                page.Width = XUnit.FromPoint(612);
                page.Height = XUnit.FromPoint(792);
                using (var g = XGraphics.FromPdfPage(page)) BodyLines(g, p);
                Dict(doc, page.Resources, "/XObject").Elements["/Fm0"] = form.Reference;
                Raw(doc, page, "q 1 0 0 1 380 600 cm /Fm0 Do Q\n");
                var a = Annot(doc, "/FreeText", new[] { 380.0, 300, 560, 330 }, look, null);
                a.Elements["/Contents"] = new PdfString(BoxText);
                a.Elements["/DA"] = new PdfString("/Helv 9 Tf 0 0 0.6 rg");
                var annots = new PdfArray(doc);
                annots.Elements.Add(a.Reference);
                page.Elements["/Annots"] = annots;
            }
            doc.Save(path);
        }

        /// <summary>Three pages for Search: "Project Phoenix - internal only" drawn as three separate strings on one baseline
        /// (with "Ref 77" far along the same baseline), "Prepared by Jane Example" on pages 1 and 3, and one TJ that draws
        /// "Alpha Bravo" and, 240 pt further along, "Zulu Yankee" (two lines in one operator).</summary>
        public static void Search(string path)
        {
            var doc = NewDoc("search");
            var helv = new PdfDictionary(doc);
            helv.Elements["/Type"] = new PdfName("/Font");
            helv.Elements["/Subtype"] = new PdfName("/Type1");
            helv.Elements["/BaseFont"] = new PdfName("/Helvetica");
            helv.Elements["/Encoding"] = new PdfName("/WinAnsiEncoding");
            doc.Internals.AddObject(helv);
            var arial = new XFont("Arial", 12);
            for (int p = 0; p < 3; p++)
            {
                var page = doc.AddPage();
                page.Width = XUnit.FromPoint(612);
                page.Height = XUnit.FromPoint(792);
                using (var g = XGraphics.FromPdfPage(page))
                {
                    BodyLines(g, p);
                    double x = 72;
                    g.DrawString("Project", arial, XBrushes.Black, x, 300, XStringFormats.BaseLineLeft);
                    x += g.MeasureString("Project", arial).Width + 3.4;
                    g.DrawString("Phoenix", arial, XBrushes.Black, x, 300, XStringFormats.BaseLineLeft);
                    x += g.MeasureString("Phoenix", arial).Width + 3.4;
                    g.DrawString("- internal only", arial, XBrushes.Black, x, 300, XStringFormats.BaseLineLeft);
                    g.DrawString("Ref 77", arial, XBrushes.Black, 450, 300, XStringFormats.BaseLineLeft);
                    if (p != 1) g.DrawString("Prepared by Jane Example", arial, XBrushes.Black, 72, 650, XStringFormats.BaseLineLeft);
                }
                Dict(doc, page.Resources, "/Font").Elements["/WmF"] = helv.Reference;
                Raw(doc, page, "q 0 g BT /WmF 12 Tf 1 0 0 1 72 450 Tm [(Alpha Bravo) -20000 (Zulu Yankee)] TJ ET Q\n");
            }
            doc.Save(path);
        }

        private static void Raw(PdfDocument doc, PdfPage page, string content)
        {
            var raw = new PdfContent(doc);
            raw.CreateStream(Encoding.ASCII.GetBytes(content));
            doc.Internals.AddObject(raw);
            page.Contents.Elements.Add(raw.Reference);
        }

        private static PdfDictionary Dict(PdfDocument doc, PdfDictionary parent, string key)
        {
            if (PdfTextScanner.Resolve(parent.Elements[key]) is PdfDictionary d) return d;
            d = new PdfDictionary(doc);
            parent.Elements[key] = d;
            return d;
        }

        private static PdfDictionary Form(PdfDocument doc, string content, double w, double h, PdfDictionary font)
        {
            var form = new PdfDictionary(doc);
            form.Elements["/Type"] = new PdfName("/XObject");
            form.Elements["/Subtype"] = new PdfName("/Form");
            var bbox = new PdfArray(doc);
            foreach (var v in new[] { 0, 0, w, h }) bbox.Elements.Add(new PdfReal(v));
            form.Elements["/BBox"] = bbox;
            var res = new PdfDictionary(doc);
            var fonts = new PdfDictionary(doc);
            fonts.Elements["/WmF"] = font.Reference;
            res.Elements["/Font"] = fonts;
            form.Elements["/Resources"] = res;
            form.CreateStream(Encoding.ASCII.GetBytes(content));
            doc.Internals.AddObject(form);
            return form;
        }

        private static PdfDictionary Annot(PdfDocument doc, string subtype, double[] rect, PdfDictionary appearance, string name)
        {
            var a = new PdfDictionary(doc);
            a.Elements["/Type"] = new PdfName("/Annot");
            a.Elements["/Subtype"] = new PdfName(subtype);
            var r = new PdfArray(doc);
            foreach (var v in rect) r.Elements.Add(new PdfReal(v));
            a.Elements["/Rect"] = r;
            a.Elements["/F"] = new PdfInteger(4);
            if (name != null) a.Elements["/Name"] = new PdfName(name);
            var ap = new PdfDictionary(doc);
            ap.Elements["/N"] = appearance.Reference;
            a.Elements["/AP"] = ap;
            doc.Internals.AddObject(a);
            return a;
        }

        private static byte[] Logo()
        {
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x1F, 0x4E, 0x79)), null, new Rect(0, 0, 40, 40));
                dc.DrawEllipse(Brushes.Orange, null, new Point(20, 20), 12, 12);
            }
            var rtb = new RenderTargetBitmap(40, 40, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(new FormatConvertedBitmap(rtb, PixelFormats.Bgr24, null, 0)));
            using var ms = new MemoryStream();
            enc.Save(ms);
            return ms.ToArray();
        }

        /// <summary>A .docx with Word's text watermark (VML PowerPlusWaterMarkObject) in its header.</summary>
        public static void Docx(string path)
        {
            if (File.Exists(path)) File.Delete(path);
            using var pkg = WordprocessingDocument.Create(path, DocumentFormat.OpenXml.WordprocessingDocumentType.Document);
            var main = pkg.AddMainDocumentPart();
            var header = main.AddNewPart<HeaderPart>();
            const string xml =
                "<w:hdr xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\" xmlns:v=\"urn:schemas-microsoft-com:vml\" " +
                "xmlns:o=\"urn:schemas-microsoft-com:office:office\" xmlns:w10=\"urn:schemas-microsoft-com:office:word\">" +
                "<w:p><w:r><w:t>Header text stays</w:t></w:r></w:p>" +
                "<w:p><w:r><w:pict>" +
                "<v:shapetype id=\"_x0000_t136\" coordsize=\"21600,21600\" o:spt=\"136\" adj=\"10800\" path=\"m@7,l@8,m@5,21600l@6,21600e\">" +
                "<v:path textpathok=\"t\" o:connecttype=\"custom\"/><v:textpath on=\"t\" fitshape=\"t\"/></v:shapetype>" +
                "<v:shape id=\"PowerPlusWaterMarkObject357831064\" o:spid=\"_x0000_s2049\" type=\"#_x0000_t136\" " +
                "style=\"position:absolute;margin-left:0;margin-top:0;width:468pt;height:117pt;rotation:315;z-index:-251657216;" +
                "mso-position-horizontal:center;mso-position-horizontal-relative:margin;mso-position-vertical:center;mso-position-vertical-relative:margin\" " +
                "o:allowincell=\"f\" fillcolor=\"silver\" stroked=\"f\"><v:fill opacity=\".5\"/>" +
                "<v:textpath style=\"font-family:&quot;Calibri&quot;;font-size:1pt\" string=\"CONFIDENTIAL\"/><w10:wrap anchorx=\"margin\" anchory=\"margin\"/></v:shape>" +
                "</w:pict></w:r></w:p></w:hdr>";
            using (var s = new MemoryStream(Encoding.UTF8.GetBytes(xml))) header.FeedData(s);
            main.Document = new W.Document(new W.Body(
                new W.Paragraph(new W.Run(new W.Text("Body text of the watermark test."))),
                new W.SectionProperties(
                    new W.HeaderReference { Type = W.HeaderFooterValues.Default, Id = main.GetIdOfPart(header) },
                    new W.PageSize { Width = 12240, Height = 15840 },
                    new W.PageMargin { Top = 1440, Right = 1440, Bottom = 1440, Left = 1440, Header = 720, Footer = 720, Gutter = 0 })));
            main.Document.Save();
        }
    }
}
