using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Windows.Xps.Packaging;
using OpenPage.Controls;
using OpenPage.Document;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;

namespace OpenPage;

/*
 * Self-test group `pdfpic` (OPENPAGE_SELFTEST_ONLY=pdfpic): a picture reaches a PDF with all its pixels and no lossy
 * recompression. Every picture kind (in line, wrapped, in front, behind, rotated, flipped, in a table, header, footer) is
 * exported as JPEG and as PNG with transparency, and the pictures embedded in the PDF are compared with the source file:
 * a JPEG byte for byte, a PNG pixel for pixel with its transparency. Also: the pictures handed to a printer (XPS), and which
 * printers get a PDF written by OpenPage instead (no dialog, no printer is used). The test files stay in the output folder.
 */
public partial class MainWindow
{
    partial void SelfTestPdfPic(Action<string, Func<bool>> step, string folder)
    {
        var dir = Path.Combine(folder, "pdfpic");
        Directory.CreateDirectory(dir);
        foreach (var f in Directory.GetFiles(dir)) File.Delete(f);
        var report = new StringBuilder();
        void Pump() { Dispatcher.Invoke(DispatcherPriority.ContextIdle, new Action(() => { })); UpdateLayout(); }
        bool Check(bool ok, string what) => ok ? true : throw new InvalidOperationException(what);

        // ---- pictures: a photo-like scene (shading, edges, grain) that isn't symmetric, so flips and turns show ----
        static BitmapSource Scene(int w, int h, bool alpha)
        {
            var px = new byte[w * h * 4];
            var rnd = new Random(7);
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    double u = (double)x / w, v = (double)y / h;
                    double r = 60 + 150 * u, g = 90 + 100 * v, b = 200 - 130 * u * v;
                    if ((u - 0.25) * (u - 0.25) + (v - 0.3) * (v - 0.3) < 0.02) { r = 250; g = 220; b = 60; } // a sun, top left
                    if (v > 0.6 + 0.12 * Math.Sin(u * 9)) { r = 40; g = 110 + 40 * Math.Sin(u * 160); b = 50; }  // hills
                    if (u > 0.7 && u < 0.85 && v > 0.35 && v < 0.8) { r = 190; g = 40; b = 40; }                 // a red house, right
                    int n = rnd.Next(-14, 15), i = (y * w + x) * 4;
                    px[i] = (byte)Math.Clamp(b + n, 0, 255);
                    px[i + 1] = (byte)Math.Clamp(g + n, 0, 255);
                    px[i + 2] = (byte)Math.Clamp(r + n, 0, 255);
                    px[i + 3] = alpha ? (byte)(u < 0.1 ? 0 : Math.Clamp((u - 0.1) * 400, 0, 255)) : (byte)255;
                }
            var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, w * 4);
            bmp.Freeze();
            return bmp;
        }
        static byte[] Encode(BitmapEncoder enc, BitmapSource bmp)
        {
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using var ms = new MemoryStream();
            enc.Save(ms);
            return ms.ToArray();
        }
        static byte[] Pixels(BitmapSource bmp)
        {
            var c = new FormatConvertedBitmap(bmp, PixelFormats.Bgra32, null, 0);
            var px = new byte[c.PixelWidth * c.PixelHeight * 4];
            c.CopyPixels(px, c.PixelWidth * 4, 0);
            return px;
        }
        static byte[] Jpeg(int w, int h, int quality = 90) => Encode(new JpegBitmapEncoder { QualityLevel = quality }, new FormatConvertedBitmap(Scene(w, h, false), PixelFormats.Bgr24, null, 0));

        // ---- what a PDF really contains ----
        static List<(int Page, PdfPicture Picture)> Embedded(string pdf)
        {
            var list = new List<(int, PdfPicture)>();
            using var doc = PdfSharp.Pdf.IO.PdfReader.Open(pdf, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
            var seen = new Dictionary<PdfDictionary, PdfPicture>();
            for (int i = 0; i < doc.PageCount; i++)
            {
                var xobjects = doc.Pages[i].Elements.GetDictionary("/Resources")?.Elements.GetDictionary("/XObject");
                if (xobjects == null) continue;
                foreach (var key in xobjects.Elements.Keys.ToList())
                    if (xobjects.Elements.GetDictionary(key) is PdfDictionary d && d.Elements.GetName("/Subtype") == "/Image")
                    {
                        if (!seen.TryGetValue(d, out var pic)) seen[d] = pic = PdfPicture.Read(d);
                        list.Add((i, pic));
                    }
            }
            return list;
        }
        // Largest difference of a colour or transparency value between an embedded picture and the shown picture (BGRA).
        static int MaxDiff(PdfPicture p, byte[] bgra, int w, int h)
        {
            if (p.Width != w || p.Height != h) return -1;
            byte[] rgb = p.Rgb, a = p.Alpha;
            if (p.IsJpeg)
            {
                var shown = Pixels(DocHelpers.LoadBitmap(p.Data));
                return shown.Zip(bgra).Max(z => Math.Abs(z.First - z.Second));
            }
            int max = 0;
            for (int i = 0; i < w * h; i++)
            {
                max = Math.Max(max, Math.Abs(rgb[i * 3] - bgra[i * 4 + 2]));
                max = Math.Max(max, Math.Abs(rgb[i * 3 + 1] - bgra[i * 4 + 1]));
                max = Math.Max(max, Math.Abs(rgb[i * 3 + 2] - bgra[i * 4]));
                max = Math.Max(max, Math.Abs((a == null ? 255 : a[i]) - bgra[i * 4 + 3]));
            }
            return max;
        }

        var kinds = new[] { "in line", "wrapped", "in front", "behind", "rotated 30", "rotated 90 in front", "flipped", "table", "header", "footer" };
        const PictureWrap Line = PictureWrap.Inline;
        // One more paragraph (and picture) at the end of the document.
        void Add(string kind, byte[] bytes, string type)
        {
            if (kind is "header" or "footer")
            {
                var doc = DocHelpers.CreateDocument();
                doc.Blocks.Add(new Paragraph(new InlineUIContainer(DocHelpers.CreateImage(bytes, type, 80, 60))));
                _sections.Final.HeadersFooters[(kind == "header" ? HeaderFooterKind.Header : HeaderFooterKind.Footer, HeaderFooterType.Default)] = new HeaderFooterContent { Document = doc, IsDirty = true };
                RepaginateNow(true);
                return;
            }
            var before = PictureLayouts.Pictures(Editor.Document).ToHashSet();
            var p = new Paragraph(new Run("Picture: " + kind + ". "));
            Editor.Document.Blocks.Add(p);
            if (kind == "table")
            {
                p = new Paragraph(new Run("Cell "));
                var row = new TableRow { Cells = { new TableCell(p), new TableCell(new Paragraph(new Run("Next cell"))) } };
                Editor.Document.Blocks.Add(new Table { RowGroups = { new TableRowGroup { Rows = { row } } } });
                Editor.Document.Blocks.Add(new Paragraph());
            }
            p.Inlines.Add(new InlineUIContainer(DocHelpers.CreateImage(bytes, type, 200, 150)));
            Pump();
            var img = PictureLayouts.Pictures(Editor.Document).First(i => !before.Contains(i));
            var l = PictureLayouts.LayoutOf(img);
            var wrap = kind switch { "wrapped" => PictureWrap.Square, "in front" or "rotated 90 in front" => PictureWrap.InFrontOfText, "behind" => PictureWrap.BehindText, _ => Line };
            if (wrap != Line) l = PictureLayouts.WithWrap(l, wrap, OtherLayouts(img));
            if (l.IsOverlay) l = l with { HOffset = Units.PxToEmu(260), VOffset = Units.PxToEmu(20) };
            l = l with { Rotation = kind.StartsWith("rotated 30") ? 30 * 60000 : kind.StartsWith("rotated 90") ? 90 * 60000 : 0, FlipH = kind == "flipped" };
            if (wrap != Line || l.Rotation != 0 || l.FlipH) { SelectPicture(img); ReplacePicture(img, l, 200, 150); }
            Pump();
        }
        void Start() { NewDocument(force: true); SetZoom(1); Editor.Focus(); }

        var photo = Jpeg(1200, 900);
        var photoPixels = Pixels(DocHelpers.LoadBitmap(photo));
        var logo = Encode(new PngBitmapEncoder(), Scene(640, 480, true));
        var logoPixels = Pixels(DocHelpers.LoadBitmap(logo));

        foreach (var kind in kinds)
        {
            step($"pdfpic: {kind}: a JPEG is embedded as its own bytes", () =>
            {
                Start();
                Add(kind, photo, "image/jpeg");
                var pdf = Path.Combine(dir, $"jpeg_{kind.Replace(' ', '_')}.pdf");
                ExportPdfTo(pdf);
                var got = Embedded(pdf);
                report.AppendLine($"{kind}, JPEG: {string.Join("; ", got.Select(g => $"{g.Picture} diff {MaxDiff(g.Picture, photoPixels, 1200, 900)}"))}; file {new FileInfo(pdf).Length / 1024} KB (picture {photo.Length / 1024} KB)");
                Check(got.Count == 1, $"{got.Count} pictures in the PDF");
                Check(got[0].Picture.Width == 1200 && got[0].Picture.Height == 900, $"embedded as {got[0].Picture}");
                Check(got[0].Picture.IsJpeg && got[0].Picture.Data.SequenceEqual(photo), $"not the original JPEG: {got[0].Picture}");
                return true;
            });
            step($"pdfpic: {kind}: a PNG with transparency keeps every pixel", () =>
            {
                Start();
                Add(kind, logo, "image/png");
                var pdf = Path.Combine(dir, $"png_{kind.Replace(' ', '_')}.pdf");
                ExportPdfTo(pdf);
                var got = Embedded(pdf);
                report.AppendLine($"{kind}, PNG: {string.Join("; ", got.Select(g => $"{g.Picture} diff {MaxDiff(g.Picture, logoPixels, 640, 480)}"))}; file {new FileInfo(pdf).Length / 1024} KB (picture {logo.Length / 1024} KB)");
                Check(got.Count == 1, $"{got.Count} pictures in the PDF");
                Check(!got[0].Picture.IsJpeg && MaxDiff(got[0].Picture, logoPixels, 640, 480) == 0, $"{got[0].Picture}, largest difference {MaxDiff(got[0].Picture, logoPixels, 640, 480)}");
                return true;
            });
        }

        step("pdfpic: all kinds in one document: pictures handed to a printer (XPS) keep every pixel", () =>
        {
            Start();
            foreach (var kind in kinds) Add(kind, kind == "footer" ? logo : photo, kind == "footer" ? "image/png" : "image/jpeg");
            foreach (var kind in kinds.Take(8)) Add(kind, logo, "image/png");
            var xpsPath = Path.Combine(dir, "all.xps");
            using (var xps = new XpsDocument(xpsPath, FileAccess.ReadWrite))
                XpsDocument.CreateXpsDocumentWriter(xps).Write(CreatePaginator());
            using var zip = System.IO.Compression.ZipFile.OpenRead(xpsPath);
            var pics = new List<(string Name, BitmapSource Bitmap, long Length)>();
            foreach (var entry in zip.Entries.Where(e => Path.GetExtension(e.FullName).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".tif" or ".wdp"))
            {
                using var s = entry.Open();
                var ms = new MemoryStream();
                s.CopyTo(ms);
                pics.Add((entry.FullName, DocHelpers.LoadBitmap(ms.ToArray()), ms.Length));
            }
            foreach (var (name, bmp, length) in pics) report.AppendLine($"XPS {Path.GetFileName(name)}: {bmp.PixelWidth}x{bmp.PixelHeight} {bmp.Format}, {length / 1024} KB");
            Check(pics.Count >= 2, $"{pics.Count} pictures in the XPS");
            foreach (var (name, bmp, _) in pics)
            {
                var same = bmp.PixelWidth == 1200 ? Pixels(bmp).SequenceEqual(photoPixels) : bmp.PixelWidth == 640 && Pixels(bmp).SequenceEqual(logoPixels);
                Check(same, $"{name}: {bmp.PixelWidth}x{bmp.PixelHeight} isn't the original");
            }
            return true;
        });
        step("pdfpic: all kinds in one document: each picture is embedded once in the PDF", () =>
        {
            var pdf = Path.Combine(dir, "all.pdf");
            ExportPdfTo(pdf);
            var pictures = Embedded(pdf).Select(e => e.Picture).Distinct().ToList();
            report.AppendLine($"all kinds: {string.Join("; ", pictures)}; file {new FileInfo(pdf).Length / 1024} KB");
            return Check(pictures.Count == 2, $"{pictures.Count} pictures in the PDF");
        });
        step("pdfpic: a 12-megapixel photo", () =>
        {
            var big = Jpeg(4000, 3000);
            Start();
            Add("in line", big, "image/jpeg");
            var pdf = Path.Combine(dir, "big.pdf");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            ExportPdfTo(pdf);
            var ms = sw.ElapsedMilliseconds;
            using (var xps = new XpsDocument(Path.Combine(dir, "big.xps"), FileAccess.ReadWrite))
                XpsDocument.CreateXpsDocumentWriter(xps).Write(CreatePaginator());
            File.WriteAllBytes(Path.Combine(dir, "big.jpg"), big);
            var got = Embedded(pdf).Single().Picture;
            report.AppendLine($"12 MP: {got}, {ms} ms, file {new FileInfo(pdf).Length / 1024} KB (picture {big.Length / 1024} KB)");
            Check(got.Width == 4000 && got.Height == 3000 && got.IsJpeg && got.Data.SequenceEqual(big), $"embedded as {got}");
            return Check(new FileInfo(pdf).Length < big.Length + 200_000, "the PDF is much larger than the photo");
        });

        // ---- JPEGs a PDF viewer would show differently from the page ----
        var bgr = new FormatConvertedBitmap(Scene(400, 300, false), PixelFormats.Bgr24, null, 0);
        byte[] JpegOf(BitmapSource bmp) => Encode(new JpegBitmapEncoder { QualityLevel = 92 }, bmp);
        static byte[] Segment(byte[] jpeg, byte marker, byte[] data) // an extra segment right after the start marker
        {
            int n = data.Length + 2;
            return jpeg.Take(2).Concat(new byte[] { 0xFF, marker, (byte)(n >> 8), (byte)n }).Concat(data).Concat(jpeg.Skip(2)).ToArray();
        }
        byte[] Icc(bool swapped)
        {
            using var s = new ColorContext(PixelFormats.Bgr24).OpenProfileStream();
            var ms = new MemoryStream();
            s.CopyTo(ms);
            var icc = ms.ToArray();
            if (swapped) // red and green primaries exchanged: colours that need the profile
            {
                int At(string tag) { for (int i = 132; ; i += 12) if (Encoding.ASCII.GetString(icc, i, 4) == tag) return i + 4; }
                int r = At("rXYZ"), g = At("gXYZ");
                var t = icc[r..(r + 8)];
                Array.Copy(icc, g, icc, r, 8);
                Array.Copy(t, 0, icc, g, 8);
            }
            return Encoding.ASCII.GetBytes("ICC_PROFILE\0").Concat(new byte[] { 1, 1 }).Concat(icc).ToArray();
        }
        // Exif with only Orientation = 6 (turned): the page shows the plain pixels, and so does a PDF viewer
        var exif = Encoding.ASCII.GetBytes("Exif\0\0MM\0*").Concat(new byte[] { 0, 0, 0, 8, 0, 1, 0x01, 0x12, 0, 3, 0, 0, 0, 1, 0, 6, 0, 0, 0, 0, 0, 0 }).ToArray();
        foreach (var (name, make, own) in new (string, Func<byte[]>, bool)[]
                 {
                     ("gray", () => JpegOf(new FormatConvertedBitmap(bgr, PixelFormats.Gray8, null, 0)), true),
                     ("with a turned-photo mark (EXIF)", () => Segment(JpegOf(bgr), 0xE1, exif), true),
                     ("of a camera (Exif, no JFIF header)", () => { var j = JpegOf(bgr); return Segment(j.Take(2).Concat(j.Skip(20)).ToArray(), 0xE1, exif); }, true),
                     ("with an sRGB colour profile", () => Segment(JpegOf(bgr), 0xE2, Icc(false)), true),
                     ("with another colour profile", () => Segment(JpegOf(bgr), 0xE2, Icc(true)), false),
                     ("CMYK", () => JpegOf(new FormatConvertedBitmap(bgr, PixelFormats.Cmyk32, null, 0)), false),
                 })
            step($"pdfpic: JPEG {name}: {(own ? "its own bytes" : "lossless, as the page shows it")}", () =>
            {
                var bytes = make();
                Start();
                Add("in line", bytes, "image/jpeg");
                var pdf = Path.Combine(dir, $"special_{string.Concat(name.Where(char.IsLetter))}.pdf");
                ExportPdfTo(pdf);
                var got = Embedded(pdf).Single().Picture;
                var shown = Pixels(DocHelpers.LoadBitmap(bytes));
                var diff = MaxDiff(got, shown, 400, 300);
                report.AppendLine($"JPEG {name}: {got}, diff from the page {diff}");
                return Check(diff == 0 && got.IsJpeg == own && (!own || got.Data.SequenceEqual(bytes)), $"{got}, difference {diff}");
            });
        step("pdfpic: a picture without its original file (pasted) is lossless", () =>
        {
            Start();
            Add("in line", photo, "image/jpeg");
            var img = PictureLayouts.Pictures(Editor.Document).Single();
            var bmp = BitmapSource.Create(1200, 900, 96, 96, PixelFormats.Bgra32, null, photoPixels, 4800);
            img.Tag = null;
            img.Source = bmp;
            var pdf = Path.Combine(dir, "pasted.pdf");
            ExportPdfTo(pdf);
            var got = Embedded(pdf).Single().Picture;
            return Check(!got.IsJpeg && MaxDiff(got, photoPixels, 1200, 900) == 0, got.ToString());
        });
        step("pdfpic: resize, rotate, save as .docx and reopen keep the picture's file and pixels", () =>
        {
            Start();
            Add("rotated 30", photo, "image/jpeg");
            Add("wrapped", logo, "image/png");
            var img = PictureLayouts.Pictures(Editor.Document).First();
            SelectPicture(img);
            ReplacePicture(img, PictureLayouts.LayoutOf(img), 90, 67.5);
            Pump();
            var docx = Path.Combine(dir, "saved.docx");
            Check(SaveTo(docx), "not saved");
            OpenFile(docx);
            Pump();
            var files = PictureLayouts.Pictures(Editor.Document).Select(i => ((ImageData)i.Tag).Bytes).ToList();
            Check(files.Count == 2 && files[0].SequenceEqual(photo) && files[1].SequenceEqual(logo), "other picture files after reopening");
            var pdf = Path.Combine(dir, "saved.pdf");
            ExportPdfTo(pdf);
            var got = Embedded(pdf).Select(e => e.Picture).ToList();
            return Check(got.Count == 2 && got.Any(g => g.IsJpeg && g.Data.SequenceEqual(photo)) && got.Any(g => !g.IsJpeg && MaxDiff(g, logoPixels, 640, 480) == 0), string.Join("; ", got));
        });

        // ---- printing to the built-in PDF printer ----
        step("pdfpic: print: only the built-in PDF printer that asks for a file gets OpenPage's own PDF", () =>
            IsPdfPrinter("Microsoft Print To PDF", "PORTPROMPT:") && IsPdfPrinter("microsoft print to pdf", "PORTPROMPT:")
            && !IsPdfPrinter("Microsoft Print To PDF", @"C:\out\fixed.pdf") && !IsPdfPrinter("Microsoft XPS Document Writer v4", "PORTPROMPT:")
            && !IsPdfPrinter("HP LaserJet", "USB001") && !IsPdfPrinter("Some PDF Printer", "PORTPROMPT:") && !IsPdfPrinter(null, null));
        void ThreePages()
        {
            Start();
            Editor.Document.Blocks.Clear();
            for (int i = 1; i <= 3; i++)
            {
                var p = new Paragraph(new Run($"Page {i}. "));
                if (i > 1) DocHelpers.SetPageBreak(p, true);
                p.Inlines.Add(new InlineUIContainer(i == 2 ? DocHelpers.CreateImage(photo, "image/jpeg", 200, 150) : DocHelpers.CreateImage(logo, "image/png", 200, 150)));
                Editor.Document.Blocks.Add(p);
            }
            Pump();
            RepaginateNow(true);
            Check(_pages.Count == 3, $"{_pages.Count} pages");
        }
        int PageCount(string pdf) { using var d = PdfSharp.Pdf.IO.PdfReader.Open(pdf, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import); return d.PageCount; }
        try
        {
            step("pdfpic: print to PDF: all pages, original pictures", () =>
            {
                ThreePages();
                var pdf = Path.Combine(dir, "print_all.pdf");
                PrintPdfPathForTest = () => pdf;
                Check(PrintToPdfFile(CreatePaginator()) == PdfPrintResult.Saved, "not saved");
                var got = Embedded(pdf);
                return Check(PageCount(pdf) == 3 && got.Count == 3 && got[1].Page == 1 && got[1].Picture.IsJpeg && got[1].Picture.Data.SequenceEqual(photo), $"{PageCount(pdf)} pages, {got.Count} pictures");
            });
            step("pdfpic: File > Print to the PDF printer: a page range, its own Save dialog, the Print page closes", () =>
            {
                ShowBackstagePage("Print");
                Pump();
                var printer = _printerBox.Items.Cast<string>().FirstOrDefault(n => FindQueue(n) is { } q && IsPdfPrinter(q));
                report.AppendLine("File > Print tested with: " + (printer ?? "(no built-in PDF printer here)"));
                if (printer == null) { CloseBackstage(); return true; }
                _printerBox.SelectedItem = printer;
                _rangeBox.SelectedIndex = 2;
                _pagesBox.Text = "2-3";
                _copiesBox.Text = "2"; // a PDF is one copy
                PrintPdfPathForTest = () => null; // Cancel: nothing happens, no message
                PrintFromBackstage();
                Check(_backstage != null && BackstagePage == "Print", "Cancel closed the Print page");
                var pdf = Path.Combine(dir, "print_range.pdf");
                PrintPdfPathForTest = () => pdf;
                PrintFromBackstage();
                var got = Embedded(pdf);
                return Check(PageCount(pdf) == 2 && got.Count == 2 && got[0].Page == 0 && got[0].Picture.IsJpeg && got[0].Picture.Data.SequenceEqual(photo) && !got[1].Picture.IsJpeg,
                    $"{PageCount(pdf)} pages; {string.Join("; ", got)}");
            });
            step("pdfpic: print to PDF: a file that can't be written is a message; an exporter failure goes to the driver", () =>
            {
                PrintPdfPathForTest = () => Path.Combine(dir, "print_all.pdf", "x.pdf"); // the parent is a file
                try { PrintToPdfFile(CreatePaginator()); return false; }
                catch (InvalidOperationException ex) when (ex.Message.Contains("couldn't be saved")) { }
                PrintPdfPathForTest = () => "bad\0name.pdf";
                return PrintToPdfFile(CreatePaginator()) == PdfPrintResult.UsePrinter;
            });
            step("pdfpic: Edit as PDF: printing to PDF keeps the pictures and the page range, never over the open file", () =>
            {
                var source = Path.Combine(dir, "print_all.pdf");
                var before = File.ReadAllBytes(source);
                Check(OpenPdfForEditing(source), "not opened");
                var pdf = Path.Combine(dir, "print_edit.pdf");
                foreach (var (range, count) in new[] { ((List<int>)null, 3), (new List<int> { 1 }, 1) })
                {
                    PrintPdfPathForTest = () => pdf;
                    var paginator = CreatePaginator();
                    Check(PrintToPdfFile(paginator, range) == PdfPrintResult.Saved, "not saved");
                    (paginator as IDisposable)?.Dispose();
                    var got = Embedded(pdf);
                    Check(PageCount(pdf) == count && got.Count == count && got.Any(g => g.Picture.IsJpeg && g.Picture.Data.SequenceEqual(photo)), $"{PageCount(pdf)} pages; {string.Join("; ", got)}");
                }
                PrintPdfPathForTest = () => source;
                try { PrintToPdfFile(CreatePaginator()); return false; }
                catch (InvalidOperationException ex) when (ex.Message.Contains("is the open document")) { }
                return File.ReadAllBytes(source).SequenceEqual(before);
            });
            step("pdfpic: a saved PDF opens afterwards (Save As, print to PDF, a copy of an edited PDF), only once and only when it should", () =>
            {
                var opened = new List<string>();
                OpenPdfForTest = opened.Add;
                bool setting = _settings.OpenPdfAfterPublish;
                try
                {
                    _settings.OpenPdfAfterPublish = true;
                    string At(string name) => Path.Combine(dir, name);
                    void Expect(string what, params string[] files)
                    {
                        Check(opened.SequenceEqual(files), $"{what}: opened {string.Join(", ", opened)}");
                        opened.Clear();
                    }
                    ThreePages();
                    Check(SaveTo(At("open_saveas.pdf")), "Save As failed");
                    Expect("Save As", At("open_saveas.pdf"));
                    PrintPdfPathForTest = () => At("open_print.pdf");
                    PrintToPdfFile(CreatePaginator());
                    Expect("print", At("open_print.pdf"));
                    PrintPdfPathForTest = () => null;
                    PrintToPdfFile(CreatePaginator());
                    Expect("print, cancelled");
                    PrintPdfPathForTest = () => At("open_print.txt");
                    PrintToPdfFile(CreatePaginator());
                    Expect("not a .pdf name");
                    Check(SaveTo(At("open_word.docx")), "saving .docx failed");
                    Expect("Word document");
                    _settings.OpenPdfAfterPublish = false;
                    Check(SaveTo(At("open_off.pdf")), "Save As failed");
                    Expect("check box off");
                    _settings.OpenPdfAfterPublish = true;
                    Check(OpenPdfForEditing(At("open_saveas.pdf")), "not opened for editing");
                    Check(SaveTo(At("open_copy.pdf")), "saving a copy failed");
                    Expect("Edit as PDF, a copy", At("open_copy.pdf"));
                    Check(SaveTo(At("open_saveas.pdf")), "saving over failed");
                    Expect("Edit as PDF, over the open file");
                    return true;
                }
                finally { OpenPdfForTest = null; _settings.OpenPdfAfterPublish = setting; }
            });
        }
        finally { PrintPdfPathForTest = null; }
        NewDocument(force: true);
        File.WriteAllBytes(Path.Combine(dir, "photo.jpg"), photo);
        File.WriteAllBytes(Path.Combine(dir, "logo.png"), logo);
        try { File.WriteAllText(Path.Combine(folder, "pdfpic.txt"), report.ToString()); } catch (Exception) { }
    }

    /// <summary>A picture as it is stored in a PDF: its size, filters, stored bytes, and for a lossless one its colours and transparency.</summary>
    private sealed record PdfPicture(int Width, int Height, string Filter, byte[] Data, byte[] Rgb, byte[] Alpha)
    {
        public bool IsJpeg => Filter == "/DCTDecode";
        public override string ToString() => $"{Width}x{Height} {Filter}{(Alpha != null ? " + transparency" : "")}, {Data.Length / 1024} KB";

        public static PdfPicture Read(PdfDictionary d)
        {
            int w = d.Elements.GetInteger("/Width"), h = d.Elements.GetInteger("/Height");
            var filter = d.Elements["/Filter"] is PdfArray a ? string.Concat(a.Elements.Select(e => e.ToString())) : d.Elements.GetName("/Filter");
            byte[] rgb = null, alpha = null;
            if (!filter.Contains("DCT"))
            {
                rgb = Samples(d, w, h, 3);
                if (d.Elements.GetDictionary("/SMask") is PdfDictionary m) alpha = Samples(m, w, h, 1);
            }
            return new PdfPicture(w, h, filter, d.Stream.Value, rgb, alpha);
        }

        /// <summary>The 8-bit samples of a Flate picture, PNG predictors undone (expanded to RGB).</summary>
        private static byte[] Samples(PdfDictionary d, int w, int h, int want)
        {
            if (d.Elements.GetInteger("/BitsPerComponent") != 8) throw new InvalidOperationException("not 8 bits per component");
            using var z = new System.IO.Compression.ZLibStream(new MemoryStream(d.Stream.Value), System.IO.Compression.CompressionMode.Decompress);
            var ms = new MemoryStream();
            z.CopyTo(ms);
            var raw = ms.ToArray();
            int n = d.Elements.GetName("/ColorSpace") == "/DeviceGray" ? 1 : 3, row = w * n;
            if (d.Elements.GetDictionary("/DecodeParms")?.Elements.GetInteger("/Predictor") >= 10)
            {
                var o = new byte[row * h];
                for (int y = 0; y < h; y++)
                {
                    int type = raw[y * (row + 1)];
                    for (int x = 0; x < row; x++)
                    {
                        int left = x >= n ? o[y * row + x - n] : 0, up = y > 0 ? o[(y - 1) * row + x] : 0, ul = x >= n && y > 0 ? o[(y - 1) * row + x - n] : 0;
                        int pa = Math.Abs(up - ul), pb = Math.Abs(left - ul), pc = Math.Abs(left + up - 2 * ul);
                        int paeth = pa <= pb && pa <= pc ? left : pb <= pc ? up : ul;
                        o[y * row + x] = (byte)(raw[y * (row + 1) + 1 + x] + type switch { 1 => left, 2 => up, 3 => (left + up) / 2, 4 => paeth, _ => 0 });
                    }
                }
                raw = o;
            }
            if (n == want) return raw;
            var rgb = new byte[w * h * 3];
            for (int i = 0; i < rgb.Length; i++) rgb[i] = raw[i / 3];
            return rgb;
        }
    }
}
