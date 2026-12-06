using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OpenPage.Dialogs;
using OpenPage.Document;
using OpenPage.Services;

namespace OpenPage;

/*
 * Self-test group `signature` (OPENPAGE_SELFTEST_ONLY=signature): stroke smoothing on a jittery mouse stroke, importing a
 * picture (fixtures signature_ink.png / signature_huge.png in tests\fixtures; background removal, ink crop, width cap, refusal
 * of oversized pictures), the store (save, reload through a new instance, delete, de-duplication, cap of 20, atomic writes)
 * and the dialogs (saved thumbnails, Import buttons). Uses a temporary folder only, never the real signatures folder.
 */
public partial class MainWindow
{
    partial void SelfTestSignature(Action<string, Func<bool>> step, string folder)
    {
        string Find(string name)
        {
            for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            {
                var p = Path.Combine(d.FullName, "tests", "fixtures", name);
                if (File.Exists(p)) return p;
            }
            return null;
        }
        static (int W, int H, byte[] Px) Pixels(byte[] png)
        {
            var f = BitmapFrame.Create(new MemoryStream(png), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            var bgra = new FormatConvertedBitmap(f, PixelFormats.Bgra32, null, 0);
            var px = new byte[bgra.PixelWidth * bgra.PixelHeight * 4];
            bgra.CopyPixels(px, bgra.PixelWidth * 4, 0);
            return (bgra.PixelWidth, bgra.PixelHeight, px);
        }
        static int Flips(IReadOnlyList<Point> p) // vertical direction changes
        {
            int n = 0, last = 0;
            for (int i = 1; i < p.Count; i++)
            {
                int s = Math.Sign(Math.Round(p[i].Y - p[i - 1].Y, 6));
                if (s == 0) continue;
                if (last != 0 && s != last) n++;
                last = s;
            }
            return n;
        }
        void Note(string t) { try { File.AppendAllText(Path.Combine(folder, "signature.txt"), t + Environment.NewLine); } catch (IOException) { } }
        var ink = Find("signature_ink.png");
        var huge = Find("signature_huge.png");
        var temp = Path.Combine(Path.GetTempPath(), "OpenPage-signature-group-" + Guid.NewGuid().ToString("N"));

        step("signature: fixtures found", () => ink != null && huge != null);
        if (ink == null || huge == null) return;

        // ---------------------------------------------------------------- smoothing
        var zig = Enumerable.Range(0, 101).Select(i => new Point(i * 3, 100 + i * 0.2 + (i % 2 == 0 ? -4 : 4))).ToList();
        step("signature smoothing: a zig-zag mouse stroke gets far fewer direction changes, less turning, and keeps its end points", () =>
        {
            var smooth = SignatureInk.Smooth(zig);
            int before = Flips(zig), after = Flips(smooth);
            double turnBefore = SignatureInk.TotalTurning(zig), turnAfter = SignatureInk.TotalTurning(smooth);
            Note($"zig-zag: flips {before} -> {after}, turning {turnBefore:F1} -> {turnAfter:F1}, points {zig.Count} -> {smooth.Count}");
            return before >= 90 && after <= before / 5 && turnAfter < turnBefore / 3 && smooth[0] == zig[0] && smooth[^1] == zig[^1];
        });
        step("signature smoothing: points closer than 1.5 px are dropped, a single tap stays a dot, geometry renders", () =>
        {
            var close = new[] { new Point(0, 0), new Point(0.5, 0.2), new Point(1, 0.4), new Point(3, 0), new Point(3.4, 0.1) };
            var s = SignatureInk.Simplify(close);
            var dot = SignatureInk.Smooth(new[] { new Point(5, 5) });
            var png = SignatureInk.RenderPng(new IReadOnlyList<Point>[] { zig, new[] { new Point(10, 10) } }, Colors.Black, 2.5, out var size);
            return s.Count == 2 && s[0] == close[0] && s[^1] == close[^1] && dot.Count == 1 && png.Length > 100 && size.Width > 250;
        });

        // ---------------------------------------------------------------- import
        step("signature import: white paper becomes transparent, the result is cropped to the ink with a margin", () =>
        {
            var src = Pixels(File.ReadAllBytes(ink));
            var png = SignatureImport.Process(File.ReadAllBytes(ink), true, out int w, out int h);
            var (pw, ph, px) = Pixels(png);
            int opaque = 0, clear = 0, soft = 0;
            for (int i = 3; i < px.Length; i += 4) { if (px[i] > 200) opaque++; else if (px[i] == 0) clear++; else soft++; }
            bool corners = px[3] == 0 && px[(pw * ph - 1) * 4 + 3] == 0 && px[((ph - 1) * pw) * 4 + 3] == 0 && px[(pw - 1) * 4 + 3] == 0;
            Note($"signature import: {src.W}x{src.H} -> {pw}x{ph} (reported {w}x{h}); opaque {opaque}, soft {soft}, transparent {clear}");
            return pw == w && ph == h && pw < src.W && ph < src.H && pw > 480 && pw < 580 && ph > 140 && ph < 260 && corners && opaque > 1500 && clear > opaque * 3;
        });
        step("signature import: 'Remove background' off keeps the paper (opaque white) but still crops", () =>
        {
            var png = SignatureImport.Process(File.ReadAllBytes(ink), false, out int w, out int h);
            var (pw, ph, px) = Pixels(png);
            return pw == w && ph == h && pw < 900 && ph < 400 && px[3] == 255;
        });
        step("signature import: a wide picture is capped to 1200 px; the same ink on a small one stays small", () =>
        {
            static byte[] Wide(int w, int h)
            {
                var px = new byte[w * h * 4];
                Array.Fill(px, (byte)255);
                for (int y = h / 3; y < h / 3 + h / 6; y++)
                    for (int x = w / 4; x < w * 3 / 4; x++) { int i = (y * w + x) * 4; px[i] = px[i + 1] = px[i + 2] = 20; }
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, w * 4)));
                using var ms = new MemoryStream();
                enc.Save(ms);
                return ms.ToArray();
            }
            var big = SignatureImport.Process(Wide(3000, 1200), true, out int bw, out int bh);
            SignatureImport.Process(Wide(600, 240), true, out int sw, out int sh);
            Note($"cap: 3000x1200 -> {bw}x{bh}; 600x240 -> {sw}x{sh}");
            return bw <= 1200 && bw > 500 && bh < 400 && sw < 600 && sw > 250;
        });
        step("signature import: an oversized picture (64 MP) and an oversized file (51 MB) are refused with the friendly message; junk is refused", () =>
        {
            string Msg(Func<object> f)
            {
                try { f(); return null; } catch (SignatureImageException ex) { return ex.Message; }
            }
            var m1 = Msg(() => SignatureImport.Process(File.ReadAllBytes(huge), true, out _, out _));
            var m2 = Msg(() => SignatureImport.Decode(new byte[51 << 20]));
            var m3 = Msg(() => SignatureImport.Decode(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }));
            var blank = new byte[200 * 100 * 4];
            Array.Fill(blank, (byte)255);
            var m4 = Msg(() => SignatureImport.Render(new SignatureImport.Decoded(200, 100, blank), true, out _, out _));
            var dlg = new SignatureImportDialog(new SignatureStore(temp));
            string m5 = null;
            try { dlg.LoadFile(huge); } catch (SignatureImageException ex) { m5 = ex.Message; }
            dlg.Close();
            return m1 == SignatureImport.TooBigMessage && m2 == SignatureImport.TooBigMessage && m3 == SignatureImport.UnreadableMessage
                   && m4 == SignatureImport.NoInkMessage && m5 == SignatureImport.TooBigMessage;
        });

        // ---------------------------------------------------------------- store
        byte[] Drawn(double thickness) => SignatureInk.RenderPng(new[] { (IReadOnlyList<Point>)zig }, Colors.Black, thickness, out _);
        step("signature store: save, reload through a new store instance, delete, gone after reload; no temp files left", () =>
        {
            var store = new SignatureStore(temp);
            var a = store.Save(Drawn(2.5), "Drawn");
            var imported = store.Save(SignatureImport.Process(File.ReadAllBytes(ink), true, out _, out _), "Imported");
            var again = new SignatureStore(temp).List();
            bool present = again.Count == 2 && again.Any(s => s.Name == "Drawn") && again.Any(s => s.Name == "Imported");
            bool bytesSame = File.ReadAllBytes(again.First(s => s.Name == "Drawn").Path).SequenceEqual(Drawn(2.5));
            bool deleted = new SignatureStore(temp).Delete(again.First(s => s.Name == "Drawn"));
            var after = new SignatureStore(temp).List();
            bool noTemp = Directory.GetFiles(temp, "~*").Length == 0 && Directory.GetFiles(temp, "*.tmp").Length == 0;
            return a != null && imported != null && present && bytesSame && deleted && after.Count == 1 && after[0].Name == "Imported" && noTemp;
        });
        step("signature store: saving the identical picture again returns the saved one (no duplicate)", () =>
        {
            var store = new SignatureStore(temp);
            var before = store.List().Count;
            var first = store.Save(Drawn(3.1), "Same");
            var second = store.Save(Drawn(3.1), "Same again");
            return first.Path == second.Path && store.List().Count == before + 1;
        });
        step("signature store: at most 20 are kept - the 21st is refused with a message, nothing is removed on its own", () =>
        {
            var store = new SignatureStore(temp);
            for (int i = 0; store.List().Count < SignatureStore.MaxSaved; i++) store.Save(Drawn(1 + i * 0.07), "n" + i);
            var all = store.List().Select(s => s.Path).ToList();
            string msg = null;
            try { store.Save(Drawn(9.9), "one too many"); } catch (InvalidOperationException ex) { msg = ex.Message; }
            var left = store.List();
            // deleting one makes room again
            store.Delete(left[^1]);
            var room = store.Save(Drawn(9.9), "fits now");
            return all.Count == 20 && msg != null && msg.Contains("20") && left.Count == 20 && left.Select(s => s.Path).SequenceEqual(all) && room != null && store.List().Count == 20;
        });
        step("signature store: a failed atomic write keeps the folder unchanged", () =>
        {
            var store = new SignatureStore(temp);
            store.Delete(store.List()[^1]);
            var before = Directory.GetFiles(temp).Length;
            AtomicFile.FailAfterTempWrite = true;
            bool threw = false;
            try { store.Save(Drawn(8.8), "fails"); } catch (IOException) { threw = true; }
            finally { AtomicFile.FailAfterTempWrite = false; }
            return threw && Directory.GetFiles(temp).Length == before;
        });

        // ---------------------------------------------------------------- dialogs
        step("signature dialogs: My Signatures shows a thumbnail per saved signature and an Import button; the draw dialog has Import too", () =>
        {
            var store = new SignatureStore(temp + "-dialogs");
            store.Save(Drawn(2.0), "One");
            store.Save(Drawn(3.0), "Two");
            var picker = new SignaturePickerDialog(store);
            var draw = new SignatureDialog(store);
            bool ok = picker.ThumbnailCount == 2 && picker.ImportButton != null && draw.ImportButton != null;
            picker.Close(); draw.Close();
            return ok;
        });
        step("signature import dialog: loads the fixture, previews with and without background removal, saves", () =>
        {
            var store = new SignatureStore(temp + "-dialogs");
            var dlg = new SignatureImportDialog(store);
            dlg.LoadFile(ink);
            var withRemoval = Pixels(dlg.PreviewPng);
            dlg.RemoveBackground = false;
            var without = Pixels(dlg.PreviewPng);
            dlg.RemoveBackground = true;
            dlg.SignatureName = "From file";
            var saved = dlg.Save();
            dlg.Close();
            return withRemoval.Px[3] == 0 && without.Px[3] == 255 && saved != null && new SignatureStore(temp + "-dialogs").List().Any(s => s.Name == "From file");
        });

        step("signature: cleanup", () =>
        {
            foreach (var d in new[] { temp, temp + "-dialogs" })
                try { if (Directory.Exists(d)) Directory.Delete(d, true); } catch (IOException) { }
            return true;
        });
    }
}
