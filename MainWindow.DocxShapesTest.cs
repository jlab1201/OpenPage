using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using OpenPage.Document;

namespace OpenPage;

/*
 * Self-test of drawn shapes from .docx files that aren't DrawingML shapes (group `docxshapes`,
 * OPENPAGE_SELFTEST_ONLY=docxshapes), fixture tests\fixtures\docx_vml_hr.docx:
 * - VML horizontal rules (w:pict / v:rect o:hr="t", Document\ReaderOpaque.cs HorizontalRule) open as lines of the right
 *   width (column / o:hrpct / paragraph indents), thickness and colour, not as "Shape" placeholder boxes;
 * - saving keeps them verbatim; PDF export draws them.
 */
public partial class MainWindow
{
    partial void SelfTestDocxShapes(Action<string, Func<bool>> step, string folder)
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
        List<OpaqueElement> Drawings(FlowDocument doc)
        {
            var list = new List<OpaqueElement>();
            void Walk(DependencyObject d)
            {
                if (d is OpaqueElement { Kind: OpaqueKind.Drawing } o) list.Add(o);
                foreach (var c in LogicalTreeHelper.GetChildren(d)) if (c is DependencyObject dc) Walk(dc);
            }
            Walk(doc);
            return list;
        }
        bool IsRule(OpaqueElement o) => o.ToolTip as string == "Horizontal line" && o.Child == null && o.Background is SolidColorBrush;
        Color ColorOf(OpaqueElement o) => ((SolidColorBrush)o.Background).Color;
        int HrCount(string docx)
        {
            using var zip = ZipFile.OpenRead(docx);
            using var r = new StreamReader(zip.GetEntry("word/document.xml").Open());
            var xml = r.ReadToEnd();
            return System.Text.RegularExpressions.Regex.Matches(xml, "<v:rect [^>]*o:hr=\"t\"").Count;
        }

        var fixture = Find("tests", "fixtures", "docx_vml_hr.docx");
        step("docxshapes: fixture docx_vml_hr.docx found", () => fixture != null);
        if (fixture == null) return;

        var gray = Color.FromRgb(0xA0, 0xA0, 0xA0);
        var blue = Color.FromRgb(0x20, 0x50, 0xC0);
        step("docxshapes: VML horizontal rules open as lines (width, thickness, colour), not Shape placeholders", () =>
        {
            var loaded = DocxReader.Load(fixture);
            var d = Drawings(loaded.Doc);
            if (d.Count != 3 || !d.All(IsRule)) return false;
            var col = loaded.Page.ContentWidth; // 8.5" - 2" = 624 px
            return Math.Abs(d[0].Width - col) <= 3 && Math.Abs(d[0].Height - Units.PtToPx(1.5)) < 0.01 && ColorOf(d[0]) == gray
                   && Math.Abs(d[1].Width - col / 2) <= 3 && Math.Abs(d[1].Height - Units.PtToPx(3)) < 0.01 && ColorOf(d[1]) == blue
                   && Math.Abs(d[1].Margin.Left - col / 4) <= 3 // centred
                   && Math.Abs(d[2].Width - (col - 96)) <= 3 && ColorOf(d[2]) == gray // 1" indent
                   && DocHelpers.PlainText(loaded.Doc).Contains("ACHIEVEMENTS");
        });

        step("docxshapes: rules survive opening in the editor and saving to .docx (written back verbatim)", () =>
        {
            OpenFile(fixture);
            RepaginateNow(true);
            if (Drawings(Editor.Document).Count(IsRule) != 3) return false;
            var path = Path.Combine(folder, "docxshapes_hr.docx");
            FileFormats.Save(Editor.Document, _page, path, _sourcePackage, _sections, _review);
            var again = DocxReader.Load(path);
            var d = Drawings(again.Doc);
            return HrCount(path) == 3 && d.Count == 3 && d.All(IsRule) && ColorOf(d[1]) == blue;
        });

        step("docxshapes: PDF export draws the rules", () =>
        {
            OpenFile(fixture);
            RepaginateNow(true);
            var pdf = Path.Combine(folder, "pdf_docxshapes.pdf");
            var pages = ExportPdfTo(pdf);
            var paginator = CreatePaginator();
            paginator.ComputePageCount();
            int grayFills = 0, blueFills = 0;
            void Walk(Visual v)
            {
                if (VisualTreeHelper.GetDrawing(v) is Drawing dr) Scan(dr);
                for (int i = 0; i < VisualTreeHelper.GetChildrenCount(v); i++) Walk((Visual)VisualTreeHelper.GetChild(v, i));
            }
            void Scan(Drawing dr)
            {
                if (dr is DrawingGroup g) { foreach (var c in g.Children) Scan(c); return; }
                if (dr is GeometryDrawing gd && gd.Brush is SolidColorBrush b && gd.Geometry.Bounds.Width > 200)
                {
                    if (b.Color == gray) grayFills++;
                    if (b.Color == blue) blueFills++;
                }
            }
            Walk(paginator.GetPage(0).Visual);
            return pages == 1 && new FileInfo(pdf).Length > 0 && grayFills >= 2 && blueFills >= 1;
        });
    }
}
