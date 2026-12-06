using System.Diagnostics;
using System.IO;
using System.Windows.Controls;
using System.Windows.Documents;
using OpenPage.Document;

namespace OpenPage;

/*
 * Self-test of the .docx input limits (group `inputlimits`, OPENPAGE_SELFTEST_ONLY=inputlimits; limits in Document\DocxLimits.cs).
 * Uses the hostile fixtures docx_bomb / docx_deep_xml / docx_deep_tables / docx_huge_image (tests\fixtures) and a normal .docx:
 * each must be refused with the friendly message or open degraded, within 10 seconds, and the app stays alive.
 * (In test mode Alert throws, so OpenFile's open-error path surfaces as an InvalidOperationException with the message.)
 */
public partial class MainWindow
{
    partial void SelfTestInputLimits(Action<string, Func<bool>> step, string folder)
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
        // opens the file; returns the error message shown by the open-error path (null: it opened) and the time taken
        (string Error, TimeSpan Time) Open(string path)
        {
            var sw = Stopwatch.StartNew();
            try { OpenFile(path); return (null, sw.Elapsed); }
            catch (InvalidOperationException ex) { return (ex.Message, sw.Elapsed); }
        }
        bool Alive()
        {
            var ran = false;
            Dispatcher.Invoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() => ran = true));
            return ran && IsLoaded && Editor.Document != null;
        }
        string Text() => DocHelpers.PlainText(Editor.Document);

        var names = new[] { "docx_bomb.docx", "docx_deep_xml.docx", "docx_deep_tables.docx", "docx_huge_image.docx" };
        var files = names.ToDictionary(n => n, n => Find("tests", "fixtures", n));
        var normal = Find("tests", "complex.docx");
        step("input limits: fixtures found", () => files.Values.All(f => f != null) && normal != null);
        if (files.Values.Any(f => f == null) || normal == null) return;

        NewDocument(force: true);
        var before = Editor.Document;

        foreach (var n in new[] { "docx_bomb.docx", "docx_deep_xml.docx" })
        {
            step($"input limits: {n} is refused with the friendly message", () =>
            {
                var (err, time) = Open(files[n]);
                return err != null && err.Contains(DocxLimitException.FriendlyMessage) && time < TimeSpan.FromSeconds(10)
                       && Editor.Document == before && _path == null && Alive();
            });
        }
        step("input limits: DocxReader.Load throws DocxLimitException for the bomb", () =>
        {
            try { DocxReader.Load(files["docx_bomb.docx"]); return false; }
            catch (DocxLimitException) { return true; }
        });

        step("input limits: deeply nested tables open, content past 64 levels is dropped", () =>
        {
            var (err, time) = Open(files["docx_deep_tables.docx"]);
            var text = Text();
            return err == null && time < TimeSpan.FromSeconds(10) && text.Contains("Level 0") && text.Contains("Level 10") && text.Contains("After tables")
                   && !text.Contains("Level 80") && !text.Contains("Innermost") && Alive();
        });

        step("input limits: a huge picture becomes a placeholder, the document opens", () =>
        {
            var (err, time) = Open(files["docx_huge_image.docx"]);
            var text = Text();
            var bigBitmap = false;
            void Walk(object o)
            {
                if (o is Image { Source: System.Windows.Media.Imaging.BitmapSource bs } && (long)bs.PixelWidth * bs.PixelHeight > DocxLimits.MaxImagePixels) bigBitmap = true;
                if (o is System.Windows.DependencyObject d) foreach (var c in System.Windows.LogicalTreeHelper.GetChildren(d)) Walk(c);
            }
            Walk(Editor.Document);
            return err == null && time < TimeSpan.FromSeconds(10) && text.Contains("Before picture") && text.Contains("After picture") && !bigBitmap && Alive();
        });

        step("input limits: a normal .docx still opens", () =>
        {
            var (err, time) = Open(normal);
            return err == null && time < TimeSpan.FromSeconds(10) && Text().Trim().Length > 20 && _path == normal && Alive();
        });
        step("input limits: the app is still alive after all of it", () => Alive());
        _dirty = false;
    }
}
