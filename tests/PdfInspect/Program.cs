using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DocumentFormat.OpenXml.Packaging;
using OpenPage.Document.OfficeCrypto;
using OpenPage.Document.PdfEdit;
using PdfSharp.Pdf.Content;
using PdfSharp.Pdf.Content.Objects;
using PdfSharp.Pdf.IO;
using UglyToad.PdfPig;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace OpenPage.Document.Pdf
{
    // stub for the one type WinPdf.cs needs from Document\Pdf\PdfModel.cs
    public sealed class PdfPasswordException : Exception
    {
        public bool WrongPassword { get; }
        public PdfPasswordException(bool wrongPassword) : base(wrongPassword ? "wrong password" : "password needed") => WrongPassword = wrongPassword;
    }
}

namespace PdfInspect
{
    internal static class Program
    {
        const string Usage = @"pdfinspect (tests\PdfInspect) - terse PDF / docx inspection. Options: -p <password> (default: auto-tries the fixture password 'openpage')
  ops    <pdf> <page> [--from N] [--max N] [--op Tj,TJ]   content-stream operators with index (page 1-based; default max 150)
  text   <pdf> [page] [--max N]                            text runs: page, x, baseline y (PDF units, origin bottom-left), font, size, text (default max 60)
  render <pdf> <page> <out.png> [dpi]                      Windows' PDF renderer (the app's own), default 72 dpi
  diff   <a.png|a.pdf[:page]> <b.png|b.pdf[:page]> [--out d.png] [--tol 16]   changed pixel count + bounding box
  info   <pdf|docx>                                        pages, encryption, permissions, fonts, images, protection
  gen    <folder>                                          regenerate the fixtures (tests\fixtures)";

        static string Password;
        static bool PasswordGiven;

        [STAThread]
        static int Main(string[] argv)
        {
            var args = new List<string>(argv);
            Password = TakeOpt(args, "-p");
            PasswordGiven = Password != null;
            Password ??= "openpage";
            try
            {
                if (args.Count == 0) { Console.WriteLine(Usage); return 2; }
                var cmd = args[0];
                args.RemoveAt(0);
                switch (cmd)
                {
                    case "ops": return Ops(args);
                    case "text": return Text(args);
                    case "render": return Render(args);
                    case "diff": return Diff(args);
                    case "info": return Info(args);
                    case "gen": return Fixtures.Generate(args.Count > 0 ? args[0] : Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "fixtures"));
                    default: Console.WriteLine(Usage); return 2;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"error: {ex.GetType().Name}: {ex.Message}");
                return 1;
            }
        }

        static string TakeOpt(List<string> args, string name)
        {
            int i = args.IndexOf(name);
            if (i < 0 || i + 1 >= args.Count) return null;
            var v = args[i + 1];
            args.RemoveRange(i, 2);
            return v;
        }

        static int IntOpt(List<string> args, string name, int def) => int.TryParse(TakeOpt(args, name), out var v) ? v : def;

        // ---- PDFsharp open: tries no password (owner-only files), the given one, then the fixture password ----
        static PdfSharp.Pdf.PdfDocument OpenSharp(string path, out string note)
        {
            note = null;
            foreach (var pw in new[] { "", Password })
            {
                try
                {
                    var d = PdfReader.Open(path, pw, PdfDocumentOpenMode.Import);
                    if (pw != "") note = PasswordGiven ? null : "opened with fixture password 'openpage'";
                    return d;
                }
                catch (PdfReaderException) { }
            }
            throw new InvalidOperationException("password needed or wrong (use -p)");
        }

        static PdfDocument OpenPig(string path)
        {
            try { return PdfDocument.Open(path); }
            catch (Exception) { return PdfDocument.Open(path, new ParsingOptions { Password = Password }); }
        }

        // ---------------------------------------------------------------- ops
        static int Ops(List<string> a)
        {
            int from = IntOpt(a, "--from", 0), max = IntOpt(a, "--max", 150);
            var only = TakeOpt(a, "--op")?.Split(',').ToHashSet();
            if (a.Count < 2) { Console.WriteLine(Usage); return 2; }
            var doc = OpenSharp(a[0], out var note);
            int pageNo = int.Parse(a[1]);
            var seq = ContentReader.ReadContent(doc.Pages[pageNo - 1]);
            if (note != null) Console.WriteLine("# " + note);
            int shown = 0, i = -1;
            foreach (var o in seq)
            {
                i++;
                if (i < from) continue;
                if (o is COperator op && only != null && !only.Contains(op.OpCode.Name)) continue;
                if (shown++ >= max) { Console.WriteLine($"... truncated at index {i} of {seq.Count} (use --from {i} --max N)"); break; }
                Console.WriteLine($"{i} {Fmt(o)}");
            }
            if (shown < max) Console.WriteLine($"# {seq.Count} objects");
            return 0;
        }

        static string Fmt(CObject o)
        {
            switch (o)
            {
                case COperator op:
                    var s = string.Join(" ", op.Operands.Select(Fmt));
                    return (s.Length > 0 ? s + " " : "") + op.OpCode.Name;
                case CInteger n: return n.Value.ToString(CultureInfo.InvariantCulture);
                case CReal r: return r.Value.ToString("0.###", CultureInfo.InvariantCulture);
                case CString t:
                    var v = t.Value;
                    return "(" + (v.Length > 40 ? v[..40] + "..." : v) + ")";
                case CName nm: return nm.Name;
                case CArray arr: return "[" + string.Join(" ", arr.Select(Fmt)) + "]";
                default: return o.ToString();
            }
        }

        // ---------------------------------------------------------------- text
        static int Text(List<string> a)
        {
            int max = IntOpt(a, "--max", 60);
            if (a.Count < 1) { Console.WriteLine(Usage); return 2; }
            using var pdf = OpenPig(a[0]);
            int only = a.Count > 1 ? int.Parse(a[1]) : 0;
            int lines = 0;
            for (int pn = 1; pn <= pdf.NumberOfPages; pn++)
            {
                if (only != 0 && pn != only) continue;
                var page = pdf.GetPage(pn);
                var runs = new List<(double x, double y, string font, double size, StringBuilder t, double end)>();
                foreach (var l in page.Letters)
                {
                    var f = (l.FontName ?? "?");
                    f = f.Contains('+') ? f[(f.IndexOf('+') + 1)..] : f;
                    double x = l.StartBaseLine.X, y = l.StartBaseLine.Y, size = Math.Round(l.PointSize, 1);
                    if (runs.Count > 0)
                    {
                        var r = runs[^1];
                        if (r.font == f && Math.Abs(r.size - size) < 0.05 && Math.Abs(r.y - y) < 1 && x - r.end < size * 0.9 && x - r.end > -size)
                        {
                            r.t.Append(l.Value);
                            runs[^1] = (r.x, r.y, r.font, r.size, r.t, l.EndBaseLine.X);
                            continue;
                        }
                    }
                    runs.Add((x, y, f, size, new StringBuilder(l.Value), l.EndBaseLine.X));
                }
                foreach (var r in runs.OrderByDescending(r => Math.Round(r.y)).ThenBy(r => r.x))
                {
                    if (lines++ >= max) { Console.WriteLine($"... truncated at {max} runs (use --max N or a page number)"); return 0; }
                    var t = r.t.ToString();
                    Console.WriteLine($"p{pn} x={r.x:0.#} y={r.y:0.#} {r.font} {r.size:0.#} \"{(t.Length > 100 ? t[..100] + "..." : t)}\"");
                }
            }
            if (lines == 0) Console.WriteLine("# no text (image-only or empty page?)");
            return 0;
        }

        // ---------------------------------------------------------------- render
        static BitmapSource RenderPage(string pdfPath, int page, double dpi)
        {
            var bytes = File.ReadAllBytes(pdfPath);
            WinPdfDocument d;
            try { d = WinPdfDocument.Load(bytes, PasswordGiven ? Password : null); }
            catch (OpenPage.Document.Pdf.PdfPasswordException) { d = WinPdfDocument.Load(bytes, Password); }
            using (d)
            {
                if (page < 1 || page > d.PageCount) throw new ArgumentOutOfRangeException(nameof(page), $"{d.PageCount} pages");
                var size = d.PageSize(page - 1); // DIPs
                int w = Math.Max(1, (int)Math.Round(size.Width * dpi / 96)), h = Math.Max(1, (int)Math.Round(size.Height * dpi / 96));
                return d.Render(page - 1, w, h, dpi);
            }
        }

        static void SavePng(BitmapSource bmp, string path)
        {
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
            using var fs = File.Create(path);
            enc.Save(fs);
        }

        static int Render(List<string> a)
        {
            if (a.Count < 3) { Console.WriteLine(Usage); return 2; }
            double dpi = a.Count > 3 ? double.Parse(a[3], CultureInfo.InvariantCulture) : 72;
            var bmp = RenderPage(a[0], int.Parse(a[1]), dpi);
            SavePng(bmp, a[2]);
            Console.WriteLine($"{a[2]} {bmp.PixelWidth}x{bmp.PixelHeight} @{dpi:0}dpi");
            return 0;
        }

        // ---------------------------------------------------------------- diff
        static (byte[] px, int w, int h) LoadPixels(string spec)
        {
            BitmapSource bmp;
            int colon = spec.LastIndexOf(':');
            var path = spec; int page = 1;
            if (colon > 1 && int.TryParse(spec[(colon + 1)..], out var pg)) { path = spec[..colon]; page = pg; }
            if (path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) bmp = RenderPage(path, page, 72);
            else
            {
                var dec = BitmapDecoder.Create(new Uri(Path.GetFullPath(path)), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                bmp = dec.Frames[0];
            }
            var conv = new FormatConvertedBitmap(bmp, PixelFormats.Bgra32, null, 0);
            var px = new byte[conv.PixelWidth * conv.PixelHeight * 4];
            conv.CopyPixels(px, conv.PixelWidth * 4, 0);
            return (px, conv.PixelWidth, conv.PixelHeight);
        }

        static int Diff(List<string> a)
        {
            var outPath = TakeOpt(a, "--out");
            int tol = IntOpt(a, "--tol", 16);
            if (a.Count < 2) { Console.WriteLine(Usage); return 2; }
            var (pa, wa, ha) = LoadPixels(a[0]);
            var (pb, wb, hb) = LoadPixels(a[1]);
            if (wa != wb || ha != hb) { Console.WriteLine($"size differs: {wa}x{ha} vs {wb}x{hb}"); return 1; }
            int n = 0, x0 = int.MaxValue, y0 = int.MaxValue, x1 = -1, y1 = -1;
            var mark = outPath == null ? null : new byte[pa.Length];
            for (int y = 0; y < ha; y++)
                for (int x = 0; x < wa; x++)
                {
                    int i = (y * wa + x) * 4;
                    bool ch = Math.Abs(pa[i] - pb[i]) > tol || Math.Abs(pa[i + 1] - pb[i + 1]) > tol || Math.Abs(pa[i + 2] - pb[i + 2]) > tol;
                    if (mark != null)
                    {
                        byte g = (byte)(255 - (255 - pb[i + 1]) / 4);
                        mark[i] = ch ? (byte)0 : g; mark[i + 1] = ch ? (byte)0 : g; mark[i + 2] = ch ? (byte)255 : g; mark[i + 3] = 255;
                    }
                    if (!ch) continue;
                    n++;
                    if (x < x0) x0 = x; if (x > x1) x1 = x; if (y < y0) y0 = y; if (y > y1) y1 = y;
                }
            Console.WriteLine(n == 0 ? $"identical ({wa}x{ha}, tol {tol})"
                : $"changed={n} of {wa * ha} ({100.0 * n / (wa * ha):0.##}%) bbox={x0},{y0}-{x1},{y1} size={wa}x{ha}");
            if (mark != null) SavePng(BitmapSource.Create(wa, ha, 96, 96, PixelFormats.Bgra32, null, mark, wa * 4), outPath);
            return n == 0 ? 0 : 1;
        }

        // ---------------------------------------------------------------- info
        static int Info(List<string> a)
        {
            if (a.Count < 1) { Console.WriteLine(Usage); return 2; }
            var path = a[0];
            Console.WriteLine($"{Path.GetFileName(path)} {new FileInfo(path).Length / 1024.0:0.0} KB");
            var head = new byte[8];
            using (var fs = File.OpenRead(path)) fs.ReadExactly(head, 0, (int)Math.Min(8, fs.Length));
            if (head[0] == '%' && head[1] == 'P') return PdfInfo(path);
            if (head[0] == 'P' && head[1] == 'K') { DocxInfo(File.ReadAllBytes(path)); return 0; }
            if (CompoundFile.IsCompoundFile(head.Concat(new byte[512]).ToArray()))
            {
                var bytes = File.ReadAllBytes(path);
                var cf = new CompoundFile(bytes);
                if (!OoxmlDecryptor.IsEncryptedPackage(cf)) { Console.WriteLine("compound file (not an encrypted OOXML package)"); return 0; }
                var ei = cf.ReadStream("EncryptionInfo");
                Console.WriteLine($"encrypted OOXML: {(ei[0] == 4 && ei[1] == 0 && ei[2] == 4 ? "Agile (4.4)" : $"Standard ({ei[0]}.{ei[2]})")}");
                try
                {
                    var plain = OoxmlDecryptor.Decrypt(cf, Password);
                    Console.WriteLine($"decrypted with {(PasswordGiven ? "given password" : "fixture password 'openpage'")}:");
                    DocxInfo(plain);
                }
                catch (DocumentPasswordException) { Console.WriteLine("password wrong or missing (use -p)"); }
                return 0;
            }
            Console.WriteLine("unknown format");
            return 1;
        }

        static int PdfInfo(string path)
        {
            try
            {
                var d = OpenSharp(path, out var note);
                var sec = d.SecuritySettings;
                bool enc = false;
                try { using var pg = OpenPig(path); enc = pg.IsEncrypted; } catch (Exception) { enc = true; }
                Console.WriteLine($"pages={d.PageCount} pdf1.{d.Version % 10} encrypted={(enc ? "yes" : "no")}");
                if (note != null) Console.WriteLine("note: " + note);
                if (enc)
                    Console.WriteLine($"permissions: print={sec.PermitPrint} modify={sec.PermitModifyDocument} extract={sec.PermitExtractContent} annotate={sec.PermitAnnotations} fillForm={sec.PermitFormsFill} assemble={sec.PermitAssembleDocument}");
                Console.WriteLine($"title=\"{d.Info.Title}\" producer=\"{d.Info.Producer}\"");
            }
            catch (Exception ex) { Console.WriteLine("pdfsharp: " + ex.Message); }
            try
            {
                using var pdf = OpenPig(path);
                var fonts = new Dictionary<string, int>();
                int images = 0, annots = 0, letters = 0;
                var p1 = pdf.GetPage(1);
                for (int i = 1; i <= pdf.NumberOfPages; i++)
                {
                    var p = pdf.GetPage(i);
                    foreach (var l in p.Letters) { var f = l.FontName ?? "?"; fonts[f] = fonts.GetValueOrDefault(f) + 1; }
                    letters += p.Letters.Count;
                    images += p.GetImages().Count();
                    annots += p.GetAnnotations().Count();
                }
                Console.WriteLine($"page1 {p1.Width:0.#}x{p1.Height:0.#}pt rotation={p1.Rotation.Value} letters={letters} images={images} annotations={annots}");
                Console.WriteLine("fonts: " + (fonts.Count == 0 ? "(none)" : string.Join(", ", fonts.OrderByDescending(f => f.Value).Take(8).Select(f => $"{f.Key}({f.Value})"))));
                if (pdf.TryGetBookmarks(out var bm)) Console.WriteLine($"bookmarks={bm.GetNodes().Count()} top-level: " + string.Join(" | ", bm.Roots.Take(6).Select(n => n.Title)));
                if (pdf.TryGetForm(out var form)) Console.WriteLine($"form fields={form.Fields.Count}: " + string.Join(", ", form.Fields.Take(8).Select(f => f.Information.PartialName ?? "?")));
            }
            catch (Exception ex) { Console.WriteLine("pdfpig: " + ex.Message); }
            return 0;
        }

        static void DocxInfo(byte[] bytes)
        {
            using var ms = new MemoryStream(bytes);
            using var doc = WordprocessingDocument.Open(ms, false);
            var main = doc.MainDocumentPart;
            var body = main.Document.Body;
            Console.WriteLine($"docx: paragraphs={body.Descendants<W.Paragraph>().Count()} tables={body.Descendants<W.Table>().Count()} pictures={body.Descendants<W.Drawing>().Count()} " +
                              $"sections={body.Descendants<W.SectionProperties>().Count()} headers={main.HeaderParts.Count()} footers={main.FooterParts.Count()} " +
                              $"comments={main.WordprocessingCommentsPart?.Comments.Count() ?? 0} footnotes={main.FootnotesPart?.Footnotes.Count() ?? 0}");
            var fonts = body.Descendants<W.RunFonts>().Select(f => f.Ascii?.Value).Where(f => f != null).Distinct().Take(8);
            Console.WriteLine("fonts: " + (fonts.Any() ? string.Join(", ", fonts) : "(defaults)"));
            var s = main.DocumentSettingsPart?.Settings;
            var dp = s?.GetFirstChild<W.DocumentProtection>();
            Console.WriteLine("documentProtection: " + (dp == null ? "none" : $"edit={dp.GetAttribute("edit", "http://schemas.openxmlformats.org/wordprocessingml/2006/main").Value} enforcement={dp.GetAttribute("enforcement", "http://schemas.openxmlformats.org/wordprocessingml/2006/main").Value}")
                              + (s?.GetFirstChild<W.WriteProtection>() != null ? " writeProtection=yes" : ""));
        }
    }
}
