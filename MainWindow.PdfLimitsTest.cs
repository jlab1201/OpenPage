using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Windows.Media.Imaging;
using OpenPage.Controls;
using OpenPage.Document;
using OpenPage.Document.OfficeCrypto;
using OpenPage.Document.Pdf;
using OpenPage.Document.PdfEdit;
using PdfSharpReader = PdfSharp.Pdf.IO.PdfReader;

namespace OpenPage;

/*
 * Self-test of the PDF and decryption limits (group `pdflimits`, OPENPAGE_SELFTEST_ONLY=pdflimits): Document\Pdf\PdfLimits.cs
 * (file size, decompression bombs, large-stack parsing), PdfTextScanner (/W widths cap, linear CMap scan, bounded stream
 * reads), PdfPageAnalyzer / DocHelpers (declared image size), PdfEditView / PdfEditSession (render size clamp),
 * CompoundFile (chain cycles, duplicate FAT sectors) and OoxmlDecryptor (hashSize, spinCount, data integrity HMAC, header
 * size overflow); also the PDF session's cancellation on close and failed reloads, and drops ignored during a wait frame.
 * Uses the hostile fixtures pdf_flate_bomb / pdf_flate_bomb_ascii85 / pdf_huge_image / pdf_hostile_fonts / pdf_extreme_page / pdf_deep_nesting,
 * docx_cfb_loop / docx_encrypted_tampered / _bad_hashsize / _huge_spin and a few normal fixtures (tests\fixtures).
 */
public partial class MainWindow
{
    partial void SelfTestPdfLimits(Action<string, Func<bool>> step, string folder)
    {
        string Find(params string[] rel)
        {
            for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            {
                var p = Path.Combine(new[] { d.FullName }.Concat(rel).ToArray());
                if (File.Exists(p)) return p;
            }
            return null;
        }
        var names = new[]
        {
            "pdf_flate_bomb.pdf", "pdf_flate_bomb_ascii85.pdf", "pdf_huge_image.pdf", "pdf_hostile_fonts.pdf", "pdf_extreme_page.pdf", "pdf_deep_nesting.pdf",
            "docx_cfb_loop.docx", "docx_encrypted_tampered.docx", "docx_encrypted_bad_hashsize.docx", "docx_encrypted_huge_spin.docx",
            "docx_encrypted_agile.docx", "docx_encrypted_standard.docx", "docx_huge_image.docx", "pdf_split_text.pdf", "pdf_header_footer_logo.pdf",
        };
        var f = names.ToDictionary(n => n, n => Find("tests", "fixtures", n));
        step("pdf limits: fixtures found", () => f.Values.All(p => p != null));
        if (f.Values.Any(p => p == null)) return;

        bool Throws<T>(Action a, Func<T, bool> check = null) where T : Exception
        {
            try { a(); return false; }
            catch (T ex) { return check == null || check(ex); }
            catch (AggregateException ag) when (ag.InnerException is T ex) { return check == null || check(ex); }
        }
        bool Fast(Func<bool> test, double seconds)
        {
            var sw = Stopwatch.StartNew();
            var ok = test();
            return ok && sw.Elapsed < TimeSpan.FromSeconds(seconds);
        }
        PdfEditSession OpenSession(string path) =>
            PdfEditSession.OpenAsync(path, File.ReadAllBytes(path), null, Dispatcher).GetAwaiter().GetResult();

        // ---- 1. size and decompression limits ----
        step("pdf limits: file size cap", () =>
            Throws<PdfLimitException>(() => PdfLimits.CheckFileSize(PdfLimits.MaxFileBytes + 1)) && Fast(() => { PdfLimits.CheckFileSize(1000); return true; }, 1));

        step("pdf limits: flate bomb (two Flate stages) is refused by conversion, quickly", () => Fast(() =>
            Throws<PdfLimitException>(() => PdfReader.Analyze(f["pdf_flate_bomb.pdf"], null), ex => ex.Message == PdfLimitException.FriendlyMessage), 15));

        step("pdf limits: flate bomb is refused by Edit as PDF (session open faults)", () => Fast(() =>
            Throws<PdfLimitException>(() => OpenSession(f["pdf_flate_bomb.pdf"]).Dispose()), 15));

        step("pdf limits: a bomb behind an ASCII85 stage ([/ASCII85Decode /FlateDecode /FlateDecode]) is refused by conversion and Edit as PDF", () => Fast(() =>
            Throws<PdfLimitException>(() => PdfReader.Analyze(f["pdf_flate_bomb_ascii85.pdf"], null), ex => ex.Message == PdfLimitException.FriendlyMessage)
            && Throws<PdfLimitException>(() => OpenSession(f["pdf_flate_bomb_ascii85.pdf"]).Dispose())
            && Throws<InvalidDataException>(() => PdfMerger.PageCount(new PdfMergeInput { Path = f["pdf_flate_bomb_ascii85.pdf"] }), ex => ex.Message == PdfLimitException.FriendlyMessage), 15));

        step("pdf limits: Flate after ASCIIHex / ASCII85 is measured (raw scan and Unfiltered); a Flate stage that can't be measured is refused", () => PdfLimits.RunWithLargeStack(() =>
        {
            byte[] Zlib(int mb)
            {
                var ms = new MemoryStream();
                using (var z = new ZLibStream(ms, CompressionLevel.SmallestSize, true))
                {
                    var chunk = new byte[1 << 20];
                    Array.Fill(chunk, (byte)' ');
                    for (int i = 0; i < mb; i++) z.Write(chunk);
                }
                return ms.ToArray();
            }
            var packed = Zlib(4); // 4 MB of spaces
            var hex = System.Text.Encoding.ASCII.GetBytes(Convert.ToHexString(packed) + ">");
            byte[] Raw(string filter, byte[] data) => System.Text.Encoding.ASCII.GetBytes($"%PDF-1.4\n1 0 obj\n<< /Length {data.Length} /Filter {filter} >>\nstream\n")
                .Concat(data).Concat(System.Text.Encoding.ASCII.GetBytes("\nendstream\nendobj\n")).ToArray();
            var rawHex = Raw("[/ASCIIHexDecode /FlateDecode]", hex);
            var rawOk = Throws<PdfLimitException>(() => PdfLimits.ScanStreams(rawHex, 1 << 20, long.MaxValue))
                        && Throws<PdfLimitException>(() => PdfLimits.ScanStreams(rawHex, long.MaxValue, 1 << 20))
                        && !Throws<Exception>(() => PdfLimits.ScanStreams(rawHex, 8 << 20, long.MaxValue))
                        && !Throws<Exception>(() => PdfLimits.ScanStreams(Raw("[/ASCIIHexDecode /FlateDecode]", System.Text.Encoding.ASCII.GetBytes("zz garbage")), 1 << 20, long.MaxValue));
            // the ASCII85 decoder agrees with PDFsharp's (round trip through the fixture's own stream)
            var bomb = PdfSharpReader.Open(f["pdf_flate_bomb_ascii85.pdf"], PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
            var content = bomb.Internals.GetAllObjects().OfType<PdfSharp.Pdf.PdfDictionary>().First(d => d.Stream != null && d.Elements["/Filter"] is PdfSharp.Pdf.PdfArray);
            var unfilteredBomb = Throws<PdfLimitException>(() => PdfLimits.Unfiltered(content, 64L << 20));

            var doc = new PdfSharp.Pdf.PdfDocument();
            PdfSharp.Pdf.PdfDictionary Dict(byte[] data, params string[] filters)
            {
                var d = new PdfSharp.Pdf.PdfDictionary(doc);
                d.CreateStream(data);
                var arr = new PdfSharp.Pdf.PdfArray(doc);
                foreach (var name in filters) arr.Elements.Add(new PdfSharp.Pdf.PdfName(name));
                d.Elements["/Filter"] = arr;
                return d;
            }
            var hexDict = Dict(hex, "/ASCIIHexDecode", "/FlateDecode");
            var small = Dict(System.Text.Encoding.ASCII.GetBytes(Convert.ToHexString(new byte[] { 0x78, 0x9C, 0x4B, 0x4C, 0x4A, 0x06, 0x00, 0x02, 0x4D, 0x01, 0x27 }) + ">"), "/AHx", "/Fl"); // zlib("abc")
            var unmeasurable = Dict(packed, "/DCTDecode", "/FlateDecode");
            var unfilteredOk = Throws<PdfLimitException>(() => PdfLimits.Unfiltered(hexDict, 1 << 20))
                               && PdfLimits.Unfiltered(hexDict, 8 << 20)?.Length == 4 << 20
                               && System.Text.Encoding.ASCII.GetString(PdfLimits.Unfiltered(small, 1 << 20) ?? Array.Empty<byte>()) == "abc"
                               && Throws<PdfLimitException>(() => PdfLimits.Unfiltered(unmeasurable, 64L << 20));
            var a85In = System.Text.Encoding.ASCII.GetBytes("<~87cURD]i,\"Ebo7~>");
            var a85 = PdfLimits.Ascii85Decode(a85In, 0, a85In.Length, 100);
            var a85Ok = System.Text.Encoding.ASCII.GetString(a85) == "Hello World";
            return rawOk && unfilteredBomb && unfilteredOk && a85Ok;
        }));

        step("pdf limits: the raw stream scan measures a single Flate stage (small limit)", () =>
        {
            var bytes = File.ReadAllBytes(f["pdf_huge_image.pdf"]); // an 18 MB decoded image stream
            return Throws<PdfLimitException>(() => PdfLimits.ScanStreams(bytes, 1 << 20, long.MaxValue))
                   && Throws<PdfLimitException>(() => PdfLimits.ScanStreams(bytes, long.MaxValue, 1 << 20))
                   && !Throws<Exception>(() => PdfLimits.Validate(bytes));
        });

        step("pdf limits: bounded stream decoding (PdfLimits.Unfiltered)", () => PdfLimits.RunWithLargeStack(() =>
        {
            var doc = PdfSharpReader.Open(f["pdf_huge_image.pdf"], PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
            var image = doc.Internals.GetAllObjects().OfType<PdfSharp.Pdf.PdfDictionary>().First(d => d.Elements.GetName("/Subtype") == "/Image");
            return Throws<PdfLimitException>(() => PdfLimits.Unfiltered(image, 1 << 20)) && PdfLimits.Unfiltered(image, 64L << 20)?.Length == 1500 * 12000;
        }));

        step("pdf limits: a huge declared image is skipped, the text converts", () => Fast(() =>
        {
            var model = PdfReader.Analyze(f["pdf_huge_image.pdf"], null, null, false);
            var text = DocHelpers.PlainText(PdfReader.Build(model).Doc);
            return model.SkippedImages >= 1 && model.ImagePixels == 0 && text.Contains("Before the huge picture") && text.Contains("After the huge picture");
        }, 15));

        step("pdf limits: LoadBitmap decodes an over-limit picture smaller", () =>
        {
            byte[] png;
            using (var zip = ZipFile.OpenRead(f["docx_huge_image.docx"]))
            using (var s = zip.GetEntry("word/media/huge.png").Open())
            using (var ms = new MemoryStream()) { s.CopyTo(ms); png = ms.ToArray(); }
            var bmp = DocHelpers.LoadBitmap(png);
            return (long)bmp.PixelWidth * bmp.PixelHeight <= DocxLimits.MaxImagePixels && bmp.PixelWidth > 1000 && Math.Abs(bmp.PixelWidth - bmp.PixelHeight) <= 1;
        });

        // ---- 2. CPU / memory exhaustion ----
        step("pdf limits: hostile /W and CMap fonts scan quickly, widths capped", () => Fast(() => PdfLimits.RunWithLargeStack(() =>
        {
            var doc = PdfSharpReader.Open(f["pdf_hostile_fonts.pdf"], PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
            var map = PdfTextScanner.Scan(doc.Pages[0]);
            var fonts = map.Glyphs.Select(g => g.Font).Distinct().ToList();
            var w = fonts.FirstOrDefault(x => x.BaseFont == "Hostile-W");
            var c = fonts.FirstOrDefault(x => x.BaseFont == "Hostile-CMap");
            return w != null && w.Widths != null && w.Widths.Count <= 65536 && w.Widths.TryGetValue(0x41, out var aw) && aw == 500
                   && c != null && c.Unsupported;
        }), 5));

        step("pdf limits: CMap codespace scan is linear and still correct", () =>
        {
            var hostile = System.Text.Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("1 begincodespacerange <00> ", 200_000)));
            var sw = Stopwatch.StartNew();
            var none = PdfTextScanner.CodeSpaceRanges(hostile);
            var fast = sw.Elapsed < TimeSpan.FromSeconds(1);
            var good = PdfTextScanner.CodeSpaceRanges(System.Text.Encoding.ASCII.GetBytes(
                "2 begincodespacerange\n<00> <80>\n<8140> <9FFC>\nendcodespacerange\n1 begincodespacerange <A0> <DF> endcodespacerange"));
            return fast && none.Count == 0 && good.Count == 3 && good[0] == (1, 0u, 0x80u) && good[1] == (2, 0x8140u, 0x9FFCu) && good[2] == (1, 0xA0u, 0xDFu);
        });

        step("pdf limits: render size clamp for extreme pages", () =>
        {
            bool Ok((int W, int H) s) => s.W >= 16 && s.H >= 16 && s.W <= PdfEditView.MaxRenderSide && s.H <= PdfEditView.MaxRenderSide && (long)s.W * s.H <= PdfEditView.MaxRenderPixels;
            var normal = PdfEditView.RenderPixelSize(816, 1056, 1.5);
            return Ok(PdfEditView.RenderPixelSize(4, 19200, 8)) && Ok(PdfEditView.RenderPixelSize(19200, 4, 8)) && Ok(PdfEditView.RenderPixelSize(19200, 19200, 8))
                   && Ok(PdfEditView.RenderPixelSize(0, double.NaN, double.PositiveInfinity)) && normal == (1224, 1584);
        });

        step("pdf limits: an extreme 3 x 14400 pt page renders within the limits", () => Fast(() =>
        {
            using var session = OpenSession(f["pdf_extreme_page.pdf"]);
            var size = session.PageSizes[0];
            var (w, h) = PdfEditView.RenderPixelSize(size.Width, size.Height, 8);
            var a = session.RenderNow(0, w, h, 0, null);
            var b = session.RenderNow(0, 40000, 300, 0, null); // the session clamps whatever it's asked
            return a != null && (long)a.PixelWidth * a.PixelHeight <= PdfEditView.MaxRenderPixels && a.PixelHeight <= PdfEditView.MaxRenderSide
                   && b != null && b.PixelWidth <= PdfEditView.MaxRenderSide;
        }, 20));

        step("pdf limits: closing the PDF session cancels its queued jobs (no wait hangs); later jobs are cancelled at once", () =>
        {
            var session = OpenSession(f["pdf_header_footer_logo.pdf"]);
            var busy = session.Invoke(() => { Thread.Sleep(300); return 1; });
            var queued = session.Invoke(() => 2, PdfEditSession.PriorityBackground);
            var reload = session.ReloadAsync(session.Bytes, session.Path);
            session.Dispose();
            var ended = ((IAsyncResult)queued).AsyncWaitHandle.WaitOne(5000) && ((IAsyncResult)reload).AsyncWaitHandle.WaitOne(5000);
            var later = session.Invoke(() => 3);
            bool frameCancelled;
            try { WaitWithFrame(session.Invoke(() => 4), "test"); frameCancelled = false; }
            catch (OperationCanceledException) { frameCancelled = true; }
            ((IAsyncResult)busy).AsyncWaitHandle.WaitOne(5000);
            return ended && queued.IsCanceled && reload.IsCanceled && later.IsCanceled && frameCancelled && session.RenderNow(0, 100, 100, 0, null) == null && !_pdfBusy;
        });

        step("pdf limits: a failed reload keeps the session's previous file (bomb, garbage)", () =>
        {
            using var session = OpenSession(f["pdf_header_footer_logo.pdf"]);
            var bytes = session.Bytes;
            var path = session.Path;
            var bombFails = Throws<PdfLimitException>(() => session.ReloadAsync(File.ReadAllBytes(f["pdf_flate_bomb_ascii85.pdf"]), "x.pdf").GetAwaiter().GetResult());
            var garbageFails = Throws<Exception>(() => session.ReloadAsync(System.Text.Encoding.ASCII.GetBytes("%PDF-1.4\nnot really a PDF\n"), "y.pdf", withoutPassword: true).GetAwaiter().GetResult());
            var bmp = session.RenderNow(0, 300, 388, 0, null);
            return bombFails && garbageFails && ReferenceEquals(session.Bytes, bytes) && session.Path == path && session.PageCount == 3 && bmp != null;
        });

        step("pdf limits: a drop during a PDF wait frame is ignored (also when it arrives in the deferred callback)", () =>
        {
            var docx = Path.Combine(folder, "pdflimits_drop.docx");
            var pdf = Path.Combine(folder, "pdflimits_drop.pdf");
            File.Copy(f["docx_huge_image.docx"], docx, true);
            File.Copy(f["pdf_split_text.pdf"], pdf, true);
            System.Windows.DragEventArgs Drop(string file)
            {
                var data = new System.Windows.DataObject(System.Windows.DataFormats.FileDrop, new[] { file });
                var args = (System.Windows.DragEventArgs)Activator.CreateInstance(typeof(System.Windows.DragEventArgs), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance, null,
                    new object[] { data, System.Windows.DragDropKeyStates.None, System.Windows.DragDropEffects.Copy, this, new System.Windows.Point() }, null);
                args.RoutedEvent = System.Windows.DragDrop.PreviewDropEvent;
                return args;
            }
            NewDocument(force: true);
            var wasBusy = _pdfBusy;
            bool ok;
            try
            {
                _pdfBusy = true;
                var a = Drop(docx);
                Window_PreviewDrop(this, a);
                var ignored = a.Handled && _path == null;
                _pdfBusy = false;
                var b = Drop(pdf);
                Window_PreviewDrop(this, b); // a PDF opens from a deferred callback...
                _pdfBusy = true;             // ...which finds a wait frame running by then
                Dispatcher.Invoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() => { }));
                ok = ignored && b.Handled && _path == null && !IsPdfEditMode;
            }
            finally { _pdfBusy = wasBusy; }
            return ok;
        });

        step("pdf limits: a Standard encryption header size near int.MaxValue is refused (no overflow)", () =>
        {
            var bytes = File.ReadAllBytes(f["docx_encrypted_standard.docx"]);
            int at = -1;
            for (int i = 0; i + 12 <= bytes.Length && at < 0; i++)
                if ((bytes[i] is 3 or 4) && bytes[i + 1] == 0 && bytes[i + 2] == 2 && bytes[i + 3] == 0 && (bytes[i + 4] & 0x24) == 0x24 && bytes[i + 5] == 0 && bytes[i + 6] == 0 && bytes[i + 7] == 0)
                    at = i;
            if (at < 0) return false;
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(at + 8), int.MaxValue - 40);
            return Throws<InvalidDataException>(() => OoxmlDecryptor.Decrypt(new CompoundFile(bytes), "openpage"), ex => ex.Message.Contains("header"));
        });

        step("pdf limits: compound file with a sector chain cycle is refused", () => Fast(() =>
            Throws<InvalidDataException>(() => OoxmlDecryptor.Decrypt(new CompoundFile(File.ReadAllBytes(f["docx_cfb_loop.docx"])), "openpage")), 2));

        step("pdf limits: compound file listing a FAT sector twice / a bad mini cutoff is refused", () =>
        {
            var good = File.ReadAllBytes(f["docx_encrypted_agile.docx"]);
            var dup = (byte[])good.Clone();
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(dup.AsSpan(0x2C), 2);  // two FAT sectors...
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(dup.AsSpan(0x50), System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(dup.AsSpan(0x4C))); // ...the same one
            var cutoff = (byte[])good.Clone();
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(cutoff.AsSpan(0x38), 0x7FFFFFFF);
            return Throws<InvalidDataException>(() => new CompoundFile(dup), ex => ex.Message.Contains("twice"))
                   && Throws<InvalidDataException>(() => new CompoundFile(cutoff)) && !Throws<Exception>(() => new CompoundFile(good));
        });

        // ---- 3. deep nesting: parsed on the large stack (a StackOverflowException would end this process) ----
        step("pdf limits: deeply nested arrays don't overflow the stack (convert)", () =>
        {
            try { PdfReader.Analyze(f["pdf_deep_nesting.pdf"], null); return true; }
            catch (InvalidDataException) { return true; }
        });
        step("pdf limits: deeply nested arrays don't overflow the stack (Edit as PDF)", () =>
        {
            try { OpenSession(f["pdf_deep_nesting.pdf"]).Dispose(); return true; }
            catch (Exception ex) when (ex is InvalidDataException or System.Runtime.InteropServices.COMException) { return true; }
        });

        // ---- 4. OOXML decryption ----
        CompoundFile Cf(string n) => new(File.ReadAllBytes(f[n]));
        step("pdf limits: tampered encrypted package fails the HMAC check", () =>
            Throws<InvalidDataException>(() => OoxmlDecryptor.Decrypt(Cf("docx_encrypted_tampered.docx"), "openpage"), ex => ex.Message == OoxmlDecryptor.TamperedMessage));
        step("pdf limits: a hashSize that isn't the hash's length is refused", () =>
            Throws<InvalidDataException>(() => OoxmlDecryptor.Decrypt(Cf("docx_encrypted_bad_hashsize.docx"), "openpage"), ex => ex.Message.Contains("hashSize")));
        step("pdf limits: a spinCount over the cap is refused at once", () => Fast(() =>
            Throws<NotSupportedException>(() => OoxmlDecryptor.Decrypt(Cf("docx_encrypted_huge_spin.docx"), "openpage")), 10)); // the typed refusal is the real check; 10 s only catches a derivation that actually ran (billions of hashes), and tolerates a cold or loaded machine
        step("pdf limits: valid Agile (HMAC checked) and Standard files still decrypt, off the UI thread", () =>
        {
            var agile = OoxmlDecryptor.DecryptAsync(Cf("docx_encrypted_agile.docx"), "openpage").GetAwaiter().GetResult();
            var standard = OoxmlDecryptor.DecryptAsync(Cf("docx_encrypted_standard.docx"), "openpage").GetAwaiter().GetResult();
            bool Zip(byte[] b) => b.Length > 4 && b[0] == 'P' && b[1] == 'K';
            return Zip(agile) && Zip(standard)
                   && Throws<DocumentPasswordException>(() => OoxmlDecryptor.Decrypt(Cf("docx_encrypted_agile.docx"), "wrong"), ex => ex.WrongPassword);
        });

        step("pdf limits: an encrypted .docx is decrypted off the UI thread; a wrong password asks again, Cancel opens nothing", () =>
        {
            var work = Path.Combine(folder, "pdflimits_enc.docx");
            File.Copy(f["docx_encrypted_agile.docx"], work, true);
            NewDocument(force: true);
            TestDocumentPasswords.Clear();
            var prompts = DocumentPasswordPrompts;
            OpenFile(work); // no password queued: Cancel
            var cancelled = DocumentPasswordPrompts == prompts + 1 && _path == null && !_openedWithPassword;
            TestDocumentPasswords.Enqueue("wrong");
            TestDocumentPasswords.Enqueue("openpage");
            prompts = DocumentPasswordPrompts;
            OpenFile(work);
            var opened = DocumentPasswordPrompts == prompts + 2 && _path == work && _openedWithPassword && DocHelpers.PlainText(Editor.Document).Trim().Length > 0;
            TestDocumentPasswords.Clear();
            NewDocument(force: true);
            return cancelled && opened;
        });

        // ---- the other PDF entry points: merge, watermark scan, encryption check ----
        step("pdf limits: Merge PDFs refuses a flate bomb input with the friendly message, quickly", () => Fast(() =>
            Throws<InvalidDataException>(() => PdfMerger.PageCount(new PdfMergeInput { Path = f["pdf_flate_bomb.pdf"] }), ex => ex.Message == PdfLimitException.FriendlyMessage)
            && !MergePdfsTo(new[] { new PdfMergeInput { Path = f["pdf_flate_bomb.pdf"] } }, Path.Combine(folder, "pdflimits_merged.pdf"))
            && LastMergeMessage.Contains(PdfLimitException.FriendlyMessage), 15));
        step("pdf limits: Merge PDFs of deeply nested input doesn't overflow the stack", () =>
        {
            try { PdfMerger.PageCount(new PdfMergeInput { Path = f["pdf_deep_nesting.pdf"] }); } catch (Exception ex) when (ex is InvalidDataException or PdfPasswordException) { }
            return true;
        });
        step("pdf limits: the encryption check before conversion refuses a flate bomb quickly (treated as encrypted)", () => Fast(() =>
            IsPdfFileEncrypted(f["pdf_flate_bomb.pdf"]) && !IsPdfFileEncrypted(f["pdf_split_text.pdf"]), 15));

        // ---- normal files are unaffected ----
        step("pdf limits: every normal fixture passes Validate", () =>
            Directory.GetFiles(Path.GetDirectoryName(f["pdf_split_text.pdf"]), "pdf_*.pdf")
                .Where(p => !Path.GetFileName(p).StartsWith("pdf_flate_bomb", StringComparison.OrdinalIgnoreCase))
                .All(p => !Throws<PdfLimitException>(() => PdfLimits.Validate(File.ReadAllBytes(p)))));
        step("pdf limits: normal PDFs still convert and open for editing", () =>
        {
            var split = DocHelpers.PlainText(PdfReader.Build(PdfReader.Analyze(f["pdf_split_text.pdf"], null)).Doc);
            var logo = PdfReader.Analyze(f["pdf_header_footer_logo.pdf"], null, null, false);
            using var session = OpenSession(f["pdf_header_footer_logo.pdf"]);
            var bmp = session.RenderNow(0, 300, 388, 0, null);
            return split.Trim().Length > 20 && logo.Pages == 3 && session.PageCount == 3 && bmp != null;
        });
        _dirty = false;
    }
}
