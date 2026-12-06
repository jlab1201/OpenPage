using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media.Imaging;
using OpenPage.Document;
using OpenPage.Services;

namespace OpenPage;

/*
 * Self-test group `reviewfix` (OPENPAGE_SELFTEST_ONLY=reviewfix): review fixes of the release review.
 * - AtomicFile keeps a user's own "<name>.bak" file; FileFormats.Save refuses .docm / .dotx / unknown extensions;
 * - pasted rich text in the in-place shape text editor loses font locations; ShapeText cleans font names;
 * - images with an external source (file / UNC / http) are dropped by SafeImages (RTF load, pasted XAML);
 * - AppData.IsInstalledCopy (installer marker file / Program Files) picks %LOCALAPPDATA%\OpenPage.
 */
public partial class MainWindow
{
    partial void SelfTestReviewFix(Action<string, Func<bool>> step, string folder)
    {
        void Pump() => Dispatcher.Invoke(System.Windows.Threading.DispatcherPriority.ContextIdle, new Action(() => { }));
        var dir = Path.Combine(folder, "reviewfix");
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        Directory.CreateDirectory(dir);

        // ---- 1. AtomicFile never touches a user's own .bak ----
        step("reviewfix: a user's x.docx.bak survives Save (twice), no temp file is left", () =>
        {
            var docx = Path.Combine(dir, "x.docx");
            var bak = docx + ".bak";
            File.WriteAllText(bak, "my own backup");
            FileFormats.Save(Editor.Document, _page, docx, null, _sections, _review);
            FileFormats.Save(Editor.Document, _page, docx, null, _sections, _review);
            var txt = Path.Combine(dir, "y.txt");
            File.WriteAllText(txt + ".bak", "mine too");
            File.WriteAllText(txt, "old");
            FileFormats.Save(Editor.Document, _page, txt);
            return File.ReadAllText(bak) == "my own backup" && File.ReadAllText(txt + ".bak") == "mine too" && File.Exists(docx)
                   && Directory.GetFiles(dir, "~*").Length == 0;
        });

        // ---- 2. save formats ----
        step("reviewfix: Save refuses .docm, .dotx and unknown extensions (writes nothing); .doc message is neutral", () =>
        {
            int refused = 0;
            foreach (var ext in new[] { ".docm", ".dotx", ".md", ".xyz", "" })
            {
                var p = Path.Combine(dir, "refuse" + ext);
                try { FileFormats.Save(Editor.Document, _page, p, null, _sections, _review); }
                catch (NotSupportedException) { refused++; }
                if (File.Exists(p)) return false;
            }
            string doc = null;
            try { FileFormats.Load(Path.Combine(dir, "old.doc")); } catch (NotSupportedException ex) { doc = ex.Message; }
            return refused == 5 && doc != null && !doc.Contains("Word") && !FileFormats.CanSave("a.docm") && FileFormats.CanSave("a.docx");
        });

        // ---- 3. shape text editor ----
        step("reviewfix: pasting RTF with a font location into shape text yields a clean font", () =>
        {
            NewDocument(force: true);
            Editor.Focus();
            Editor.Selection.Text = "Shape host paragraph.";
            RepaginateNow(true);
            Pump();
            var s = InsertShape(Document.Shapes.ShapeDefaults.New("rect"), new Rect(new Point(_page.Margins.Left + 100, _pages[0].ContentTop + 60), new Size(200, 100)));
            Pump(); RefreshFloatingPictures();
            if (!BeginShapeTextEdit(s) || _shapeBox == null) return false;
            const string rtf = @"{\rtf1\ansi\deff0{\fonttbl{\f0 Arial;}{\f1 file://127.0.0.1/openpage-fixture/#Arial;}}\pard\f1 Hostile\par}";
            var data = new DataObject();
            data.SetData(DataFormats.Rtf, rtf);
            var args = new DataObjectPastingEventArgs(data, false, DataFormats.Rtf);
            _shapeBox.RaiseEvent(args);
            var pasted = new FlowDocument();
            var value = args.DataObject.GetData(args.FormatToApply);
            var stream = value is Stream st ? st : new MemoryStream(Encoding.UTF8.GetBytes((string)value));
            stream.Position = 0;
            new TextRange(pasted.ContentStart, pasted.ContentEnd).Load(stream, args.FormatToApply);
            var text = Document.Shapes.ShapeText.FromFlowDocument(pasted);
            var fonts = text.Paragraphs.SelectMany(p => p.Runs).Select(r => r.Font).ToList();
            EndShapeTextEdit(select: false);
            return args.FormatToApply == DataFormats.XamlPackage && fonts.Count > 0 && fonts.All(SafeFonts.IsSafeName);
        });
        step("reviewfix: ShapeText.FromFlowDocument cleans a hostile FontFamily set directly", () =>
        {
            var d = new FlowDocument(new Paragraph(new Run("x") { FontFamily = new System.Windows.Media.FontFamily("file://127.0.0.1/openpage-fixture/#Arial") }));
            var fonts = Document.Shapes.ShapeText.FromFlowDocument(d).Paragraphs.SelectMany(p => p.Runs).Select(r => r.Font).ToList();
            return fonts.Count > 0 && fonts.All(SafeFonts.IsSafeName);
        });

        // ---- 4. images with an external source ----
        const string ImgXaml = "<Section xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\"><Paragraph>Before <InlineUIContainer><Image Width=\"20\" Height=\"20\" Source=\"SRC\"/></InlineUIContainer> after</Paragraph></Section>";
        List<Image> ImagesOf(DependencyObject root)
        {
            var list = new List<Image>();
            void Walk(object o) { if (o is Image im) list.Add(im); if (o is DependencyObject d) foreach (var c in LogicalTreeHelper.GetChildren(d)) Walk(c); }
            Walk(root);
            return list;
        }
        FlowDocument PastedDoc(string format, object content)
        {
            var data = new DataObject();
            data.SetData(format, content);
            data.SetData(DataFormats.UnicodeText, "plain");
            var args = new DataObjectPastingEventArgs(data, false, format);
            Editor.RaiseEvent(args);
            var d = new FlowDocument();
            var value = args.DataObject.GetData(args.FormatToApply);
            var stream = value is Stream st ? st : new MemoryStream(Encoding.UTF8.GetBytes((string)value));
            stream.Position = 0;
            new TextRange(d.ContentStart, d.ContentEnd).Load(stream, args.FormatToApply);
            return d;
        }
        step("reviewfix: RTF INCLUDEPICTURE field makes no picture (UNC path stays plain text)", () =>
        {
            const string rtf = @"{\rtf1\ansi{\field{\*\fldinst INCLUDEPICTURE ""\\127.0.0.1\openpage-fixture\x.png""}{\fldrslt Pic}}\par}";
            var d = new FlowDocument();
            new TextRange(d.ContentStart, d.ContentEnd).Load(new MemoryStream(Encoding.Latin1.GetBytes(rtf)), DataFormats.Rtf);
            return ImagesOf(d).Count == 0;
        });
        step("reviewfix: pasted XAML with an http / https / UNC / file picture source keeps no external source", () =>
        {
            foreach (var src in new[] { "http://127.0.0.1:9/x.png", "https://127.0.0.1:9/x.png", @"\127.0.0.1\openpage-fixture\x.png", "file://127.0.0.1/openpage-fixture/x.png" })
            {
                var d = PastedDoc(DataFormats.Xaml, ImgXaml.Replace("SRC", src));
                if (SafeImages.Sweep(d) != 0 || ImagesOf(d).Any(i => SafeImages.ExternalUri(i.Source) != null)) return false;
                if (!DocHelpers.PlainText(d).Contains("Before")) return false;
            }
            return true;
        });
        step("reviewfix: SafeImages strips location sources in XAML text and in a XamlPackage; embedded content is left alone", () =>
        {
            var xaml = ImgXaml.Replace("SRC", "http://127.0.0.1:9/x.png");
            var s1 = SafeImages.StripExternalSources(xaml, out int n1);
            var plain = SafeImages.StripExternalSources("<Image Source=\"/Xaml/Resources/img1.png\"/>", out int n2);
            var ms = new MemoryStream();
            using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
            {
                using var w = new StreamWriter(zip.CreateEntry("Xaml/Document.xaml").Open());
                w.Write(xaml);
            }
            var fixedPkg = SafeImages.StripExternalSources(ms, out int n3);
            string inner = null;
            if (fixedPkg != null)
                using (var zip = new System.IO.Compression.ZipArchive(fixedPkg, System.IO.Compression.ZipArchiveMode.Read, leaveOpen: true))
                using (var r = new StreamReader(zip.GetEntry("Xaml/Document.xaml").Open())) inner = r.ReadToEnd();
            return n1 == 1 && !s1.Contains("127.0.0.1") && n2 == 0 && plain.Contains("img1.png") && n3 == 1 && inner != null && !inner.Contains("127.0.0.1");
        });
        step("reviewfix: an embedded picture is left as it is by the sweep", () =>
        {
            var bmp = new WriteableBitmap(4, 4, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null);
            var d = new FlowDocument(new Paragraph(new InlineUIContainer(new Image { Source = bmp, Width = 4, Height = 4 })));
            return SafeImages.Sweep(d) == 0 && ImagesOf(d)[0].Source == bmp;
        });

        // ---- 6. data folder ----
        step("reviewfix: AppData.IsInstalledCopy - marker file or Program Files means installed; a plain folder is portable", () =>
        {
            var app = Path.Combine(dir, "app");
            Directory.CreateDirectory(app);
            var portable = !AppData.IsInstalledCopy(app);
            File.WriteAllText(Path.Combine(app, AppData.InstalledMarker), "x");
            var marked = AppData.IsInstalledCopy(app);
            var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var inPf = AppData.IsInstalledCopy(Path.Combine(pf, "OpenPage")) && AppData.IsInstalledCopy(Path.Combine(pf, "OpenPage") + "\\");
            var similar = !AppData.IsInstalledCopy(pf + "-not-really");
            return portable && marked && inPf && similar;
        });

        NewDocument(force: true);
        _dirty = false;
    }
}
