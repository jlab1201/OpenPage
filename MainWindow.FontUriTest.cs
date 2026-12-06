using System.IO;
using System.IO.Compression;
using System.Text;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using OpenPage.Document;

namespace OpenPage;

/*
 * Self-test of hostile document input that could make the app reach out to a location (group `fonturi`,
 * OPENPAGE_SELFTEST_ONLY=fonturi):
 * - font names with a WPF font location ("file://host/share/#Arial", UNC) from .docx (fixture docx_font_location.docx)
 *   and RTF fall back to the default font (Document\SafeFonts.cs);
 * - XML with a DTD is refused, entities are never expanded (Document\SafeXml.cs, CoreProperties, TableStyles);
 * - the element-count cap of DocxLimits.ScanXml;
 * - only http / https / mailto links are written to saved .docx and exported PDF link actions (Document\SafeLinks.cs).
 */
public partial class MainWindow
{
    partial void SelfTestFontUri(Action<string, Func<bool>> step, string folder)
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
        // every FontFamily set on the tree (TextElements, FlowDocument, TextBlocks in UI containers)
        List<FontFamily> Fonts(DependencyObject root)
        {
            var list = new List<FontFamily>();
            void Walk(DependencyObject d)
            {
                if (d.ReadLocalValue(TextElement.FontFamilyProperty) is FontFamily f) list.Add(f);
                if (d.ReadLocalValue(System.Windows.Controls.TextBlock.FontFamilyProperty) is FontFamily g) list.Add(g);
                foreach (var c in LogicalTreeHelper.GetChildren(d)) if (c is DependencyObject dc) Walk(dc);
            }
            Walk(root);
            return list;
        }
        bool AllSafe(IEnumerable<FontFamily> fonts) => fonts.All(f => f.BaseUri == null && !f.Source.Contains('#') && !f.Source.Contains('\\') && !f.Source.Contains(':'));

        // ---- font names ----
        step("fonturi: sanitizer rejects locations, keeps plain names", () =>
            SafeFonts.IsSafeName("Arial") && SafeFonts.IsSafeName("Segoe UI, Segoe MDL2 Assets") && SafeFonts.Clean("Times New Roman") == "Times New Roman"
            && !SafeFonts.IsSafeName("file://127.0.0.1/share/#Arial") && !SafeFonts.IsSafeName(@"\\127.0.0.1\share\#Arial")
            && !SafeFonts.IsSafeName("./#Arial") && !SafeFonts.IsSafeName("Arial\u0001")
            && SafeFonts.Clean("file://127.0.0.1/share/#Arial") == DocStyles.DefaultFont
            && SafeFonts.Family(@"\\127.0.0.1\s\#X").Source == DocStyles.DefaultFont && SafeFonts.Clean(null) == null);

        step("fonturi: Sweep replaces a FontFamily with a base URI", () =>
        {
            var doc = DocHelpers.CreateDocument();
            var run = new Run("x") { FontFamily = new FontFamily(new Uri("file://127.0.0.1/openpage-fixture/"), "./#Arial") };
            doc.Blocks.Add(new Paragraph(run));
            var n = SafeFonts.Sweep(doc);
            return n == 1 && run.FontFamily.BaseUri == null && run.FontFamily.Source == DocStyles.DefaultFont;
        });

        var fixture = Find("tests", "fixtures", "docx_font_location.docx");
        step("fonturi: fixture docx_font_location.docx found", () => fixture != null);
        if (fixture != null)
        {
            step("fonturi: .docx font locations (runs, defaults, theme, bullets) fall back to the default font", () =>
            {
                var loaded = DocxReader.Load(fixture);
                var fonts = Fonts(loaded.Doc);
                var text = DocHelpers.PlainText(loaded.Doc);
                var lists = new List<List>();
                void Lists(DependencyObject d) { if (d is List l) lists.Add(l); foreach (var c in LogicalTreeHelper.GetChildren(d)) if (c is DependencyObject dc) Lists(dc); }
                Lists(loaded.Doc);
                var levelFonts = lists.Select(ListOps.DefinitionOf).Where(def => def != null)
                                      .SelectMany(def => def.Levels.Where(l => l != null).Select(l => l.Font)).Where(f => f != null).ToList();
                return text.Contains("Ascii location font") && text.Contains("Bullet location font") && fonts.Count > 0 && AllSafe(fonts)
                       && fonts.Any(f => f.Source == DocStyles.DefaultFont) && levelFonts.All(SafeFonts.IsSafeName);
            });
            step("fonturi: the hostile .docx opens in the editor with safe fonts only", () =>
            {
                try { OpenFile(fixture); } catch (InvalidOperationException) { return false; }
                RepaginateNow(true);
                return DocHelpers.PlainText(Editor.Document).Contains("UNC location font") && AllSafe(Fonts(Editor.Document));
            });
        }

        step("fonturi: RTF font table with a location falls back to the default font", () =>
        {
            var path = Path.Combine(folder, "fonturi_font.rtf");
            File.WriteAllText(path, @"{\rtf1\ansi\deff0{\fonttbl{\f0 Arial;}{\f1 file://127.0.0.1/openpage-fixture/#Arial;}{\f2 \\\\127.0.0.1\\openpage-fixture\\#Evil;}}" +
                                     @"\pard\f1 Location one\par\pard\f2 Location two\par\pard\f0 Plain\par}", Encoding.ASCII);
            var loaded = FileFormats.Load(path);
            var fonts = Fonts(loaded.Doc);
            return DocHelpers.PlainText(loaded.Doc).Contains("Location one") && AllSafe(fonts);
        });

        // ---- DTDs ----
        const string Laughs = "<?xml version=\"1.0\"?><!DOCTYPE lolz [<!ENTITY lol \"lol\"><!ENTITY lol2 \"&lol;&lol;&lol;&lol;&lol;&lol;&lol;&lol;&lol;&lol;\">" +
                              "<!ENTITY lol3 \"&lol2;&lol2;&lol2;&lol2;&lol2;&lol2;&lol2;&lol2;&lol2;&lol2;\">]>";
        step("fonturi: SafeXml refuses a DTD (no entity expansion)", () =>
        {
            bool Refused(Func<object> f) { try { f(); return false; } catch (System.Xml.XmlException) { return true; } }
            return Refused(() => SafeXml.Parse(Laughs + "<x>&lol3;</x>"))
                   && Refused(() => SafeXml.Load(new MemoryStream(Encoding.UTF8.GetBytes(Laughs + "<x>&lol3;</x>"))))
                   && Refused(() => SafeXml.ParseElement(Laughs + "<x>&lol3;</x>"))
                   && SafeXml.Parse("<x a=\"1\"><y/></x>").Root.Element("y") != null;
        });
        byte[] Package(params (string Name, string Xml)[] parts)
        {
            var ms = new MemoryStream();
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
                foreach (var (name, xml) in parts)
                    using (var s = zip.CreateEntry(name).Open()) s.Write(Encoding.UTF8.GetBytes(xml));
            return ms.ToArray();
        }
        step("fonturi: core properties with a DTD are not read (no expansion, no crash)", () =>
        {
            var pkg = Package(("_rels/.rels", "<?xml version=\"1.0\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                                              "<Relationship Id=\"r1\" Type=\"http://schemas.openxmlformats.org/package/2006/relationships/metadata/core-properties\" Target=\"docProps/core.xml\"/></Relationships>"),
                              ("docProps/core.xml", Laughs + "<cp:coreProperties xmlns:cp=\"http://schemas.openxmlformats.org/package/2006/metadata/core-properties\" " +
                                                    "xmlns:dc=\"http://purl.org/dc/elements/1.1/\"><dc:title>&lol3;</dc:title></cp:coreProperties>"));
            var props = CoreProperties.Read(pkg);
            return props != null && !props.FromPackage;
        });
        step("fonturi: table styles with a DTD are not read", () =>
        {
            TableStyles.SetPackage(Package(("word/styles.xml", Laughs + "<w:styles xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"/>")));
            var ok = TableStyles.PackageStyles == null;
            TableStyles.SetPackage(null);
            return ok;
        });

        // ---- element cap ----
        step("fonturi: XML element cap rejects a part with too many elements", () =>
        {
            Stream Elements(int n)
            {
                var ms = new MemoryStream();
                ms.Write(Encoding.ASCII.GetBytes("<r>"));
                var one = Encoding.ASCII.GetBytes("<a/>");
                for (int i = 0; i < n; i++) ms.Write(one);
                ms.Write(Encoding.ASCII.GetBytes("</r>"));
                ms.Position = 0;
                return ms;
            }
            bool Rejected(Stream s, int cap) { try { DocxLimits.ScanXml(s, cap); return false; } catch (DocxLimitException) { return true; } }
            return !Rejected(Elements(1000), DocxLimits.MaxXmlElements) && Rejected(Elements(1000), 500)
                   && Rejected(Elements(DocxLimits.MaxXmlElements), DocxLimits.MaxXmlElements); // root + n elements > cap
        });

        // ---- link schemes ----
        FlowDocument LinkDoc()
        {
            var doc = DocHelpers.CreateDocument();
            foreach (var (text, uri) in new[] { ("WebLink", "https://example.com/a"), ("MailLink", "mailto:someone@example.com"), ("FileLink", "file://127.0.0.1/share/x.exe"),
                                                ("UncLink", @"\\127.0.0.1\share\y.exe"), ("ScriptLink", "javascript:alert(1)") })
            {
                var p = new Paragraph();
                p.Inlines.Add(new Run("Before " + text + " "));
                p.Inlines.Add(new Hyperlink(new Run(text)) { NavigateUri = new Uri(uri, UriKind.Absolute) });
                doc.Blocks.Add(p);
            }
            return doc;
        }
        bool Allowed(string uri) => uri.StartsWith("https:", StringComparison.OrdinalIgnoreCase) || uri.StartsWith("http:", StringComparison.OrdinalIgnoreCase) || uri.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase);
        step("fonturi: SafeLinks allows only http / https / mailto", () =>
            SafeLinks.IsAllowed(new Uri("https://example.com")) && SafeLinks.IsAllowed(new Uri("http://example.com")) && SafeLinks.IsAllowed(new Uri("mailto:a@example.com"))
            && !SafeLinks.IsAllowed(new Uri("file:///C:/x.exe")) && !SafeLinks.IsAllowed(new Uri(@"\\127.0.0.1\s\x")) && !SafeLinks.IsAllowed(new Uri("javascript:alert(1)"))
            && !SafeLinks.IsAllowed(new Uri("#bm", UriKind.Relative)));
        step("fonturi: saved .docx keeps only http / https / mailto links, all link text stays", () =>
        {
            var path = Path.Combine(folder, "fonturi_links.docx");
            DocxWriter.Save(LinkDoc(), new PageSetup(), path);
            using var pkg = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(path, false);
            var rels = pkg.MainDocumentPart.HyperlinkRelationships.Select(r => r.Uri.OriginalString).ToList();
            var text = pkg.MainDocumentPart.Document.Body.InnerText;
            return rels.Count == 2 && rels.All(Allowed) && new[] { "WebLink", "MailLink", "FileLink", "UncLink", "ScriptLink" }.All(text.Contains);
        });
        step("fonturi: exported PDF link actions are only http / https / mailto", () =>
        {
            SetDocument(LinkDoc(), new PageSetup(), null);
            RepaginateNow(true);
            var info = BuildPdfInfo();
            var web = info.Links.Where(l => l.Uri != null).Select(l => l.Uri).ToList();
            return web.Count >= 2 && web.All(Allowed) && web.Any(u => u.StartsWith("https:")) && web.Any(u => u.StartsWith("mailto:"));
        });

        // ---- PDF font names, pasted rich text, link clicks ----
        step("fonturi: PDF font names with a location map to a plain installed family", () =>
        {
            var names = new[] { "file://127.0.0.1/openpage-fixture/#Arial", @"\\127.0.0.1\s\#Evil", "ABCDEF+./#Arial,Bold", "Arial" };
            return names.All(n => SafeFonts.IsSafeName(Document.Pdf.PdfFontMap.Map(n, false, false).Family))
                   && Document.Pdf.PdfFontMap.Map("Arial", false, false).Family == "Arial";
        });
        // what the editor would paste after the pasting handlers ran: (format, the document it loads into)
        (string Format, FlowDocument Doc) Pasted(System.Windows.Controls.RichTextBox box, string format, string content)
        {
            var data = new DataObject();
            data.SetData(format, content);
            data.SetData(DataFormats.UnicodeText, "plain");
            var args = new DataObjectPastingEventArgs(data, false, format);
            box.RaiseEvent(args);
            var doc = new FlowDocument();
            var value = args.DataObject.GetData(args.FormatToApply);
            var stream = value is Stream st ? st : new MemoryStream(Encoding.UTF8.GetBytes((string)value));
            stream.Position = 0;
            new TextRange(doc.ContentStart, doc.ContentEnd).Load(stream, args.FormatToApply);
            return (args.FormatToApply, doc);
        }
        bool NamesSafe(FlowDocument d) => Fonts(d).All(f => SafeFonts.IsSafeName(f.Source));
        List<Hyperlink> Links(DependencyObject root)
        {
            var list = new List<Hyperlink>();
            void Walk(DependencyObject d) { if (d is Hyperlink h) list.Add(h); foreach (var c in LogicalTreeHelper.GetChildren(d)) if (c is DependencyObject dc) Walk(dc); }
            Walk(root);
            return list;
        }
        const string HostileRtf = @"{\rtf1\ansi\deff0{\fonttbl{\f0 Arial;}{\f1 file://127.0.0.1/openpage-fixture/#Arial;}{\f2 \\\\127.0.0.1\\openpage-fixture\\#Evil;}}" +
                                  @"\pard\f1 Location one\par\pard\f2 Location two\par\pard\f0 Plain\par}";
        step("fonturi: pasted RTF with font locations is pasted with the default font (body editor)", () =>
        {
            NewDocument(force: true);
            var (format, doc) = Pasted(Editor, DataFormats.Rtf, HostileRtf);
            return format == DataFormats.XamlPackage && DocHelpers.PlainText(doc).Contains("Location two") && NamesSafe(doc);
        });
        const string LinkXaml = "<Section xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\"><Paragraph>" +
                                "<Hyperlink NavigateUri=\"https://example.com/\">Web</Hyperlink> <Hyperlink NavigateUri=\"file:///C:/Windows/notepad.exe\">File</Hyperlink> " +
                                "<Hyperlink NavigateUri=\"#bm\">Mark</Hyperlink> <Run FontFamily=\"file://127.0.0.1/openpage-fixture/#Arial\">Font</Run></Paragraph></Section>";
        step("fonturi: pasted XAML loses file: links and font locations, keeps https and #bookmark links", () =>
        {
            var (format, doc) = Pasted(Editor, DataFormats.Xaml, LinkXaml);
            var links = Links(doc);
            var text = DocHelpers.PlainText(doc);
            return format == DataFormats.XamlPackage && links.Count == 3 && new[] { "Web", "File", "Mark", "Font" }.All(text.Contains)
                   && links.Count(l => l.NavigateUri != null) == 2 && links.All(l => SafeLinks.IsAllowedInDocument(l.NavigateUri)) && NamesSafe(doc);
        });
        step("fonturi: safe pasted rich text is left as it is", () =>
        {
            var data = new DataObject();
            data.SetData(DataFormats.Rtf, @"{\rtf1\ansi{\fonttbl{\f0 Arial;}}\pard\f0 Plain\par}");
            var args = new DataObjectPastingEventArgs(data, false, DataFormats.Rtf);
            Editor.RaiseEvent(args);
            return ReferenceEquals(args.DataObject, data) && args.FormatToApply == DataFormats.Rtf;
        });
        step("fonturi: link checks for clicks - only http / https / mailto open; #bookmark stays in the document", () =>
            SafeLinks.IsAllowedInDocument(new Uri("#bm", UriKind.Relative)) && !SafeLinks.IsAllowedInDocument(new Uri("file:///C:/x.exe"))
            && !SafeLinks.IsAllowedInDocument(new Uri("ms-settings:privacy")) && !SafeLinks.IsAllowed(new Uri("ms-settings:privacy")));

        NewDocument(force: true);
        _dirty = false;
    }
}
