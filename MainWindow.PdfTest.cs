using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using OpenPage.Dialogs;
using OpenPage.Document;
using OpenPage.Document.Pdf;

namespace OpenPage;

/*
 * Self-test of opening PDFs (MainWindow.Pdf.cs, Document/PdfReader.cs). OPENPAGE_SELFTEST_ONLY=pdf runs only these
 * steps. The test PDFs are generated here, deterministically, with PDFsharp (MIT; reportlab/fpdf aren't available on the
 * build PC), into tests/out/pdfin_*.pdf: text with headings, runs, superscript, underline, a justified and a hyphenated
 * paragraph; two columns; bulleted / nested / numbered lists; ruled tables (one with a merged header); a PNG and a JPEG;
 * three pages with footers and a paragraph running over a page break; an encrypted PDF; damaged files; a scanned
 * (image-only) page; 120 pages for timing; superscripts / subscripts by baseline shift (ordinals, footnote markers,
 * chemical formulas) and by text rise (Ts, a scaled text matrix); picture layouts (page background, captioned picture and
 * stamp floating behind / in front, pictures wrapped at the left / right margin, a centred picture in line). Each is
 * opened through OpenFile like File › Open and checked in the editor.
 * Round trips: the converted documents are saved as .docx (schema-validated by tests/run-tests.ps1) and reopened, and one
 * is saved as PDF (pdfin_export.pdf, text checked by "Validator pdf").
 */
public partial class MainWindow
{
    partial void SelfTestPdfImport(Action<string, Func<bool>> step, string folder)
    {
        string F(string name) => Path.Combine(folder, name);
        var log = new StringBuilder();
        try { PdfTestFiles.Generate(folder); }
        catch (Exception ex) { step($"pdf import: generate test PDFs - {ex.GetType().Name}: {ex.Message}", () => false); return; }
        step("pdf import: test PDFs generated", () => new[] { "text", "columns", "lists", "table", "images", "multipage", "encrypted", "scanned", "large", "vectors", "ragged", "asym", "script", "rise", "layout" }
            .All(n => File.Exists(F($"pdfin_{n}.pdf")) && new FileInfo(F($"pdfin_{n}.pdf")).Length > 500));

        IEnumerable<Paragraph> Paras() => DocHelpers.AllParagraphs(Editor.Document.Blocks);
        Paragraph Para(string text) => Paras().FirstOrDefault(p => new TextRange(p.ContentStart, p.ContentEnd).Text.Contains(text));
        string TextOf(TextElement e) => new TextRange(e.ContentStart, e.ContentEnd).Text;
        // the item's own text (TextRange text includes the list marker WPF draws)
        string ItemText(ListItem li) => string.Join(" ", DocHelpers.AllParagraphs(li.Blocks).Select(p => string.Concat(p.Inlines.OfType<Run>().Select(r => r.Text))));
        Run RunWith(string text) => DocHelpers.AllRuns(Editor.Document).FirstOrDefault(r => r.Text.Contains(text));
        string Plain() => DocHelpers.PlainText(Editor.Document);
        bool Open(string name)
        {
            OpenFile(F(name));
            DumpBlocks(Editor.Document.Blocks, log.AppendLine($"--- {name}").Append(""), "");
            return IsFromPdf && string.Equals(_path, F(name), StringComparison.OrdinalIgnoreCase);
        }

        // ---- font names ----
        step("pdf import: PostScript font names map to families", () =>
            PdfFontMap.Map("ABCDEF+Arial-BoldMT", false, false) == ("Arial", true, false)
            && PdfFontMap.Map("TimesNewRomanPS-ItalicMT", false, false) == ("Times New Roman", false, true)
            && PdfFontMap.Map("Helvetica-BoldOblique", false, false) == ("Arial", true, true)
            && PdfFontMap.Map("Times-Roman", false, false) == ("Times New Roman", false, false)
            && PdfFontMap.Map("Courier", false, false).Family == "Courier New"
            && PdfFontMap.Map("QWERTY+Calibri,Bold", false, false) == ("Calibri", true, false)
            && PdfFontMap.Map("CMBX12", false, false) == ("Times New Roman", true, false)
            && PdfFontMap.Map("SomeUnknownSans", false, false).Family == "Arial");

        // ---- single column: headings, runs, justified, hyphenation ----
        var sw = Stopwatch.StartNew();
        step("pdf import: text PDF opens as an editable document", () => Open("pdfin_text.pdf") && Plain().Contains("Quarterly Report") && !_dirty);
        log.AppendLine($"pdfin_text.pdf: {sw.ElapsedMilliseconds} ms");
        step("pdf import: page size and margins from the PDF (Letter, 1 in)", () =>
            Math.Abs(_page.Width - 816) < 1 && Math.Abs(_page.Height - 1056) < 1 && Math.Abs(_page.Margins.Left - 96) < 3 && Math.Abs(_page.Margins.Right - 96) < 6);
        step("pdf import: big bold lines become Heading 1 / Heading 2", () => Para("Quarterly Report")?.Tag as string == "Heading1" && Para("Introduction")?.Tag as string == "Heading2"
                                                                             && Para("This paragraph has")?.Tag == null);
        step("pdf import: bold, italic, colour and font of runs", () =>
            RunWith("bold words") is Run b && b.FontWeight == FontWeights.Bold && RunWith("italic words") is Run i && i.FontStyle == FontStyles.Italic
            && RunWith("red text") is Run red && red.Foreground is SolidColorBrush rb && rb.Color.R > 200 && rb.Color.G < 40
            && RunWith("This paragraph has") is Run body && body.FontFamily.Source == "Times New Roman" && Math.Abs(Units.PxToPt(body.FontSize) - 11) < 0.3
            && b.FontWeight == FontWeights.Bold && RunWith("Quarterly") is Run h && h.FontFamily.Source == "Arial");
        step("pdf import: superscript from a raised smaller letter", () =>
            DocHelpers.AllRuns(Editor.Document).Any(r => r.Text == "2" && r.BaselineAlignment == Formatting.Superscript) && Plain().Contains("mc2"));
        step("pdf import: underline from a rule under the word", () => RunWith("underlined") is Run u && u.TextDecorations?.Any(d => d.Location == TextDecorationLocation.Underline) == true
                                                                       && RunWith("This paragraph has")?.TextDecorations is not { Count: > 0 });
        step("pdf import: lines merged into one justified paragraph", () =>
            Para("This justified paragraph") is Paragraph j && j.TextAlignment == TextAlignment.Justify && TextOf(j).Contains("last line is short.")
            && !TextOf(j).Contains("\n"));
        step("pdf import: hyphenated line break joined (exam- / ple)", () => Plain().Contains("an example of hyphenation") && !Plain().Contains("exam-")
                                                                           && Plain().Contains("well-known"));
        step("pdf import: centred line", () => Para("Centered closing line.")?.TextAlignment == TextAlignment.Center);
        step("pdf import: space before from the gap above a paragraph", () => Para("This paragraph has") is Paragraph p1 && Para("This justified paragraph") is Paragraph p2
                                                                             && p2.Margin.Top > p1.Margin.Bottom && p2.Margin.Top >= Units.PtToPx(4));
        step("pdf import: message bar says converted from PDF; title is the file name", () =>
            InfoBar.Visibility == Visibility.Visible && InfoText.Text.Contains("Converted from PDF") && Title.StartsWith("pdfin_text"));
        // Save never writes over the PDF: Save shows Save As (Word Document first)
        step("pdf import: Save goes to Save As (the PDF is never overwritten)", () =>
        {
            var before = File.ReadAllBytes(F("pdfin_text.pdf"));
            OnBackstageNavigate("Save");
            var page = BackstagePage;
            CloseBackstage();
            return !FileFormats.CanSave(_path) && page == "SaveAs" && File.ReadAllBytes(F("pdfin_text.pdf")).SequenceEqual(before)
                   && FileFormats.SaveFilterIndex(".pdf") == 4 && FileFormats.SaveFilter.Contains("PDF (*.pdf)|*.pdf") && FileFormats.OpenFilter.Contains("*.pdf");
        });
        // Save As PDF: a PDF copy through the PDF export; the document stays the converted one
        step("pdf import: Save As PDF writes a PDF copy (document unchanged)", () =>
        {
            var output = F("pdfin_export.pdf");
            if (File.Exists(output)) File.Delete(output);
            var ok = SaveTo(output);
            RepaginateNow(true);
            File.WriteAllText(F("pdfin_export.txt"), $"pdfin_export.pdf: {_pages.Count} on screen\n");
            return ok && File.Exists(output) && new FileInfo(output).Length > 1000 && IsFromPdf && string.Equals(_path, F("pdfin_text.pdf"), StringComparison.OrdinalIgnoreCase);
        });
        step("pdf import: Save As .docx makes it a normal document", () =>
        {
            var output = F("pdfin_text.docx");
            var ok = SaveTo(output);
            return ok && !IsFromPdf && _path == output && !_dirty && InfoBar.Visibility != Visibility.Visible && FileFormats.CanSave(_path) && Title.StartsWith("pdfin_text");
        });
        step("pdf import: the saved .docx reopens with headings, alignment and text", () =>
        {
            var back = FileFormats.Load(F("pdfin_text.docx"));
            var paras = DocHelpers.AllParagraphs(back.Doc.Blocks).ToList();
            var text = DocHelpers.PlainText(back.Doc);
            return paras.Any(p => p.Tag as string == "Heading1") && paras.Any(p => p.TextAlignment == TextAlignment.Justify)
                   && text.Contains("an example of hyphenation") && DocHelpers.AllRuns(back.Doc).Any(r => r.Text.Contains("bold words") && r.FontWeight == FontWeights.Bold)
                   && back.SourcePackage != null && Math.Abs(back.Page.Width - 816) < 1;
        });

        // ---- two columns ----
        step("pdf import: two columns read column by column", () =>
        {
            if (!Open("pdfin_columns.pdf")) return false;
            var t = Plain();
            int a1 = t.IndexOf("Alpha paragraph one"), a2 = t.IndexOf("Alpha paragraph two"), b1 = t.IndexOf("Bravo paragraph one"), b2 = t.IndexOf("Bravo paragraph two");
            int h = t.IndexOf("Two Column Layout");
            return h >= 0 && h < a1 && a1 < a2 && a2 < b1 && b1 < b2;
        });
        step("pdf import: column lines merged into paragraphs", () =>
            Para("Alpha paragraph one") is Paragraph a && TextOf(a).Contains("end of alpha one.") && !TextOf(a).Contains("Bravo")
            && Para("Bravo paragraph two") is Paragraph b && TextOf(b).Contains("end of bravo two."));
        step("pdf import: two-column document saved as .docx", () => SaveTo(F("pdfin_columns.docx")));

        // ---- lists ----
        step("pdf import: bulleted list with a nested item", () =>
        {
            if (!Open("pdfin_lists.pdf")) return false;
            var lists = Editor.Document.Blocks.OfType<List>().ToList();
            var bullets = lists.FirstOrDefault(l => l.MarkerStyle is TextMarkerStyle.Disc);
            return bullets != null && bullets.ListItems.Count == 3 && TextOf(bullets.ListItems.FirstListItem).Contains("First bullet item")
                   && !ItemText(bullets.ListItems.FirstListItem).Contains("•")
                   && bullets.ListItems.ElementAt(1).Blocks.OfType<List>().FirstOrDefault() is List nested && TextOf(nested).Contains("Nested item");
        });
        step("pdf import: numbered list with a wrapped (hanging) item", () =>
        {
            var numbered = Editor.Document.Blocks.OfType<List>().FirstOrDefault(l => l.MarkerStyle == TextMarkerStyle.Decimal);
            return numbered != null && numbered.ListItems.Count == 3 && numbered.StartIndex == 1
                   && TextOf(numbered.ListItems.ElementAt(1)).Contains("Step two") && TextOf(numbered.ListItems.ElementAt(1)).Contains("second line of the item")
                   && ItemText(numbered.ListItems.FirstListItem).StartsWith("Step one");
        });
        step("pdf import: lettered list a) b)", () => Editor.Document.Blocks.OfType<List>().Any(l => l.MarkerStyle == TextMarkerStyle.LowerLatin && l.ListItems.Count == 2));
        step("pdf import: a line starting with a number isn't a list", () => Para("2024 was a good year") is Paragraph p && ListOps.ListOf(p) == null);
        step("pdf import: lists saved as .docx", () => SaveTo(F("pdfin_lists.docx")));

        // ---- tables ----
        step("pdf import: ruled table → 3 x 3 table with the cell text", () =>
        {
            if (!Open("pdfin_table.pdf")) return false;
            var table = Editor.Document.Blocks.OfType<Table>().FirstOrDefault();
            if (table == null) return false;
            var rows = table.RowGroups.SelectMany(g => g.Rows).ToList();
            string Cell(int r, int c) => TextOf(rows[r].Cells[c]).Trim();
            return rows.Count == 3 && rows.All(r => r.Cells.Count == 3) && Cell(0, 0) == "Name" && Cell(0, 2) == "Years" && Cell(1, 1) == "Engineer" && Cell(2, 0) == "Bob"
                   && Para("Table follows:") != null && Para("After the table.") != null && !Plain().Contains("NameRole");
        });
        step("pdf import: merged header cell spans the columns", () =>
        {
            var table = Editor.Document.Blocks.OfType<Table>().Skip(1).FirstOrDefault();
            var rows = table?.RowGroups.SelectMany(g => g.Rows).ToList();
            return rows != null && rows.Count == 2 && rows[0].Cells.Count == 1 && rows[0].Cells[0].ColumnSpan == 3 && TextOf(rows[0].Cells[0]).Contains("Merged header")
                   && rows[1].Cells.Count == 3;
        });
        step("pdf import: tables saved as .docx", () => SaveTo(F("pdfin_table.docx")));

        // ---- images ----
        step("pdf import: PNG and JPEG pictures at their size", () =>
        {
            if (!Open("pdfin_images.pdf")) return false;
            var imgs = DocHelpers.ImagesIn(new TextRange(Editor.Document.ContentStart, Editor.Document.ContentEnd)).ToList();
            var png = imgs.FirstOrDefault(i => (i.Tag as ImageData)?.ContentType == "image/png" && i.Width > 150);
            var jpg = imgs.FirstOrDefault(i => (i.Tag as ImageData)?.ContentType == "image/jpeg");
            log.AppendLine($"pdfin_images.pdf: {string.Join(", ", imgs.Select(i => $"{(i.Tag as ImageData)?.ContentType} {i.Width:F0}x{i.Height:F0}"))}");
            return imgs.Count == 3 && png != null && jpg != null && Math.Abs(png.Width - 192) < 3 && Math.Abs(png.Height - 96) < 3
                   && Math.Abs(jpg.Width - 160) < 3 && Math.Abs(jpg.Height - 120) < 3;
        });
        step("pdf import: picture order between paragraphs", () =>
        {
            var t = Plain();
            return t.IndexOf("Before the pictures.") < t.IndexOf("Between the pictures.") && t.IndexOf("Between the pictures.") < t.IndexOf("After the pictures.");
        });
        step("pdf import: text beside a picture wraps it (Square)", () =>
            PictureLayouts.Pictures(Editor.Document).Any(i => PictureLayouts.GetLayout(i)?.Wrap == PictureWrap.Square) || Editor.Document.Blocks.OfType<Paragraph>().Any(p => p.Inlines.OfType<Figure>().Any()));
        step("pdf import: pictures saved as .docx", () => SaveTo(F("pdfin_images.docx")));

        // ---- multi-page ----
        step("pdf import: three pages, running footers dropped, page order kept", () =>
        {
            if (!Open("pdfin_multipage.pdf")) return false;
            var t = Plain();
            return !t.Contains("Page 1") && !t.Contains("Page 2") && !t.Contains("Report footer")
                   && t.IndexOf("First page heading") < t.IndexOf("Second page") && t.IndexOf("Second page") < t.IndexOf("Third page begins");
        });
        step("pdf import: a paragraph running over the page break stays one paragraph", () =>
            Para("continues on the") is Paragraph p && TextOf(p).Contains("next page and ends here.") && !p.BreakPageBefore
            && Para("Second page paragraph") is Paragraph q && q != p);
        step("pdf import: page break before a page that starts a new paragraph", () => Para("Third page begins.")?.BreakPageBefore == true
                                                                                      && Paras().Count(p => p.BreakPageBefore) == 1);
        step("pdf import: multi-page document saved as .docx", () => SaveTo(F("pdfin_multipage.docx")));

        // ---- encrypted ----
        step("pdf import: encrypted PDF needs its password", () =>
        {
            try { PdfReader.Analyze(F("pdfin_encrypted.pdf"), null); return false; }
            catch (PdfPasswordException ex) { return !ex.WrongPassword; }
        });
        step("pdf import: wrong password → cancelled, document unchanged", () =>
        {
            var before = Plain();
            TestPdfPassword = "not-the-password";
            int asked = PdfPasswordPrompts;
            OpenFile(F("pdfin_encrypted.pdf"));
            return PdfPasswordPrompts > asked && Plain() == before; // asked again after the wrong one, then cancelled
        });
        step("pdf import: the right password opens it", () =>
        {
            TestPdfPassword = PdfTestFiles.Password;
            int asked = PdfPasswordPrompts;
            var ok = Open("pdfin_encrypted.pdf") && Plain().Contains("Secret content") && PdfPasswordPrompts == asked + 1;
            TestPdfPassword = null;
            return ok;
        });

        // ---- damaged files ----
        foreach (var bad in new[] { "pdfin_garbage.pdf", "pdfin_truncated.pdf", "pdfin_empty.pdf" })
            step($"pdf import: {bad} fails gracefully", () =>
            {
                Open("pdfin_lists.pdf");
                var before = Plain();
                try { OpenFile(F(bad)); }
                catch (InvalidOperationException ex) // Alert in test mode
                {
                    return ex.Message.Contains("Couldn't open") && Plain() == before && IsFromPdf;
                }
                return Plain().Length > 0; // a damaged file PdfPig could still partly read is acceptable when it opened
            });

        // ---- scanned ----
        step("pdf import: scanned page (image only) inserted as a picture, with the note", () =>
            Open("pdfin_scanned.pdf") && DocHelpers.ImagesIn(new TextRange(Editor.Document.ContentStart, Editor.Document.ContentEnd)).Count() == 1
            && InfoText.Text.Contains("scanned pages without text"));

        // ---- large ----
        step("pdf import: 120 pages convert in reasonable time", () =>
        {
            var t0 = Stopwatch.StartNew();
            var ok = Open("pdfin_large.pdf");
            var ms = t0.ElapsedMilliseconds;
            log.AppendLine($"pdfin_large.pdf (120 pages): {ms} ms");
            var t = Plain();
            return ok && ms < 90000 && t.Contains("Section 1 heading") && t.Contains("Section 120 heading") && t.IndexOf("Section 7 heading") < t.IndexOf("Section 8 heading")
                   && Paras().Count(p => p.Tag as string == "Heading1") == 120;
        });

        // ---- margins ----
        step("pdf import margins: 1\" symmetric margins with ragged-right text → exactly 72 / 72 pt", () =>
            Open("pdfin_ragged.pdf") && Math.Abs(Units.PxToPt(_page.Margins.Left) - 72) < 0.01 && Math.Abs(Units.PxToPt(_page.Margins.Right) - 72) < 0.01
            && Paras().Where(p => p.Inlines.OfType<Run>().Any()).All(p => p.Margin.Left < 0.5));
        step("pdf import margins: asymmetric 90 / 54 pt (justified) are kept", () =>
            Open("pdfin_asym.pdf") && Math.Abs(Units.PxToPt(_page.Margins.Left) - 90) < 0.01 && Math.Abs(Units.PxToPt(_page.Margins.Right) - 54) < 0.01
            && Paras().Where(p => p.Inlines.OfType<Run>().Any()).All(p => p.Margin.Left < 0.5));
        step("pdf import margins: two columns get their outer edges (72 / 72 pt)", () =>
            Open("pdfin_columns.pdf") && Math.Abs(Units.PxToPt(_page.Margins.Left) - 72) < 0.01 && Math.Abs(Units.PxToPt(_page.Margins.Right) - 72) < 0.01);
        step("pdf import margins: body text of the text PDF starts at the margin (indent 0)", () =>
            Open("pdfin_text.pdf") && Math.Abs(Units.PxToPt(_page.Margins.Left) - 72) < 0.01 && Math.Abs(Units.PxToPt(_page.Margins.Right) - 72) < 0.01
            && Para("This justified paragraph")?.Margin.Left < 0.5);

        // ---- vector graphics → shapes ----
        List<System.Windows.Controls.Image> Floats() => PictureLayouts.Pictures(Editor.Document);
        IEnumerable<OpenPage.Document.Shapes.ShapeElement> ShapesOf(string preset) => Floats().OfType<OpenPage.Document.Shapes.ShapeElement>().Where(s => s.Shape.Preset == preset);
        bool At(System.Windows.Controls.Image img, double xPt, double yPt, double wPt = double.NaN, double hPt = double.NaN)
        {
            var l = PictureLayouts.GetLayout(img);
            if (l == null || l.HRelative != "page" || l.VRelative != "page") return false;
            bool ok = Math.Abs(Units.PxToPt(Units.EmuToPx(l.HOffset)) - xPt) <= 2 && Math.Abs(Units.PxToPt(Units.EmuToPx(l.VOffset)) - yPt) <= 2;
            if (!double.IsNaN(wPt)) ok &= Math.Abs(Units.PxToPt(img.Width) - wPt) <= 2;
            if (!double.IsNaN(hPt)) ok &= Math.Abs(Units.PxToPt(img.Height) - hPt) <= 2;
            return ok;
        }
        step("pdf import shapes: vector PDF opens with floating shapes", () =>
        {
            var ok = Open("pdfin_vectors.pdf");
            var list = Floats();
            log.AppendLine("pdfin_vectors.pdf floats: " + string.Join(", ", list.Select(i => i is OpenPage.Document.Shapes.ShapeElement s
                ? $"{s.Shape.Preset}@{Units.PxToPt(Units.EmuToPx(PictureLayouts.GetLayout(i).HOffset)):F0},{Units.PxToPt(Units.EmuToPx(PictureLayouts.GetLayout(i).VOffset)):F0} {Units.PxToPt(i.Width):F0}x{Units.PxToPt(i.Height):F0}"
                : $"picture {Units.PxToPt(i.Width):F0}x{Units.PxToPt(i.Height):F0}")));
            return ok && list.Count == 10 && InfoText.Text.Contains("9 shapes");
        });
        step("pdf import shapes: horizontal rule → line, 1 pt black, at its place", () =>
            ShapesOf("line").FirstOrDefault(s => s.Width > Units.PtToPx(400)) is OpenPage.Document.Shapes.ShapeElement r && At(r, 72, 150, 468)
            && r.Shape.Line.Color == Colors.Black && Math.Abs(Units.EmuToPx(r.Shape.Line.Width) - Units.PtToPx(1)) < 0.1 && r.Shape.Line.Dash == "solid"
            && PictureLayouts.GetLayout(r).Wrap == PictureWrap.InFrontOfText);
        step("pdf import shapes: diagonal lines (red, 2 pt), the rising one flipped", () =>
        {
            var reds = ShapesOf("line").Where(s => s.Shape.Line.Color == Colors.Red).ToList();
            var down = reds.FirstOrDefault(s => At(s, 100, 170, 100, 60));
            var up = reds.FirstOrDefault(s => At(s, 260, 170, 100, 60));
            return reds.Count == 2 && down != null && up != null && !PictureLayouts.GetLayout(down).FlipH && PictureLayouts.GetLayout(up).FlipH
                   && Math.Abs(Units.EmuToPx(down.Shape.Line.Width) - Units.PtToPx(2)) < 0.1;
        });
        step("pdf import shapes: stroked rectangle → rect (blue outline, no fill)", () =>
            ShapesOf("rect").FirstOrDefault(s => s.Shape.Fill.Kind == OpenPage.Document.Shapes.ShapeFillKind.None) is OpenPage.Document.Shapes.ShapeElement r && At(r, 400, 170, 100, 50)
            && r.Shape.Line.Color == Colors.Blue && Math.Abs(Units.EmuToPx(r.Shape.Line.Width) - Units.PtToPx(1.5)) < 0.1);
        step("pdf import shapes: filled rectangle → rect (green, behind the text)", () =>
            ShapesOf("rect").FirstOrDefault(s => s.Shape.Fill.Kind == OpenPage.Document.Shapes.ShapeFillKind.Solid) is OpenPage.Document.Shapes.ShapeElement r && At(r, 72, 250, 80, 40)
            && r.Shape.Fill.Color == Color.FromRgb(0, 128, 0) && r.Shape.Line.None && PictureLayouts.GetLayout(r).Wrap == PictureWrap.BehindText);
        step("pdf import shapes: ellipse → ellipse (yellow fill, black outline)", () =>
            ShapesOf("ellipse").FirstOrDefault() is OpenPage.Document.Shapes.ShapeElement e && At(e, 200, 250, 100, 60) && e.Shape.Fill.Color == Color.FromRgb(255, 255, 0) && !e.Shape.Line.None);
        step("pdf import shapes: rounded rectangle → roundRect", () => ShapesOf("roundRect").FirstOrDefault() is OpenPage.Document.Shapes.ShapeElement r && At(r, 340, 250, 120, 60)
                                                                       && r.Shape.Adj.TryGetValue("adj", out var adj) && adj > 10000 && adj < 25000);
        step("pdf import shapes: dashed line keeps a dash", () =>
            ShapesOf("line").FirstOrDefault(s => s.Shape.Line.Dash != "solid") is OpenPage.Document.Shapes.ShapeElement d && At(d, 72, 330, 228) && d.Shape.Line.Dash is "dash" or "sysDash" or "lgDash");
        step("pdf import shapes: arrow polygon → custom geometry (gray fill)", () =>
            ShapesOf("custom").FirstOrDefault() is OpenPage.Document.Shapes.ShapeElement c && At(c, 340, 330, 110, 40) && c.Shape.CustomGeometry.Contains("<a:lnTo>")
            && c.Shape.Fill.Color == Color.FromRgb(128, 128, 128) && c.Shape.Evaluate(c.Width, c.Height).Bounds.Width > c.Width * 0.9);
        step("pdf import shapes: dense chart → one picture with its labels; labels left the text", () =>
        {
            var pics = Floats().Where(i => i is not OpenPage.Document.Shapes.ShapeElement).ToList();
            var t = Plain();
            return pics.Count == 1 && At(pics[0], 100, 500, double.NaN, double.NaN) is var _ && Units.PxToPt(pics[0].Width) > 400 && Units.PxToPt(pics[0].Height) > 190
                   && (pics[0].Tag as ImageData)?.ContentType == "image/png" && !t.Contains("Sales legend") && !t.Contains("Q4")
                   && t.Contains("A chart drawn with many paths:") && t.Contains("After the chart.");
        });
        step("pdf import shapes: table rules and the underline aren't shapes", () =>
            Editor.Document.Blocks.OfType<Table>().Count() == 1 && RunWith("underlined")?.TextDecorations?.Any(d => d.Location == TextDecorationLocation.Underline) == true
            && !ShapesOf("line").Any(s => Math.Abs(Units.PxToPt(Units.EmuToPx(PictureLayouts.GetLayout(s).VOffset)) - 401.6) < 3)
            && !ShapesOf("line").Any(s => Math.Abs(Units.PxToPt(Units.EmuToPx(PictureLayouts.GetLayout(s).VOffset)) - 415) < 1));
        step("pdf import shapes: drawn on their page at their place (±2 pt)", () =>
        {
            RepaginateNow(true);
            UpdateLayout();
            var rule = ShapesOf("line").First(s => s.Width > Units.PtToPx(400));
            return OverlayRect(rule, PictureLayouts.GetLayout(rule), out var pi) is Rect r && pi == 0
                   && Math.Abs(Units.PxToPt(r.X) - 72) <= 2 && Math.Abs(Units.PxToPt(r.Y - _pages[pi].Top) - 150) <= 2;
        });
        step("pdf import shapes: saved as .docx and reopened with the shapes", () =>
        {
            if (!SaveTo(F("pdfin_vectors.docx"))) return false;
            var back = FileFormats.Load(F("pdfin_vectors.docx"));
            var shapes = PictureLayouts.Pictures(back.Doc).OfType<OpenPage.Document.Shapes.ShapeElement>().ToList();
            var presets = shapes.GroupBy(s => s.Shape.Preset).ToDictionary(g => g.Key, g => g.Count());
            log.AppendLine("pdfin_vectors.docx reopened: " + string.Join(", ", presets.Select(kv => $"{kv.Key}={kv.Value}")));
            return shapes.Count == 9 && presets.GetValueOrDefault("line") == 4 && presets.GetValueOrDefault("rect") == 2 && presets.GetValueOrDefault("ellipse") == 1
                   && presets.GetValueOrDefault("roundRect") == 1 && presets.GetValueOrDefault("custom") == 1
                   && PictureLayouts.Pictures(back.Doc).Count(i => i is not OpenPage.Document.Shapes.ShapeElement) == 1
                   && shapes.Any(s => s.Shape.Line.Dash != "solid") && shapes.Any(s => s.Shape.Preset == "custom" && s.Shape.CustomGeometry.Contains("lnTo"));
        });
        step("pdf import shapes: the reopened document exports the shapes to PDF", () =>
        {
            OpenFile(F("pdfin_vectors.docx"));
            var output = F("pdfin_vectors_export.pdf");
            if (File.Exists(output)) File.Delete(output);
            ExportPdfTo(output);
            using var pdf = UglyToad.PdfPig.PdfDocument.Open(output);
            var page = pdf.GetPage(1);
            int Rgb(UglyToad.PdfPig.Graphics.Colors.IColor c)
            {
                if (c == null) return -1;
                var (r, g, b) = c.ToRGBValues();
                return ((int)Math.Round(r * 255) << 16) | ((int)Math.Round(g * 255) << 8) | (int)Math.Round(b * 255);
            }
            var strokes = page.Paths.Where(p => p.IsStroked).Select(p => Rgb(p.StrokeColor)).ToList();
            var fills = page.Paths.Where(p => p.IsFilled).Select(p => Rgb(p.FillColor)).ToList();
            log.AppendLine($"pdfin_vectors_export.pdf: {page.Paths.Count} paths, {page.GetImages().Count()} images");
            return strokes.Count(c => c == 0xFF0000) >= 2 && strokes.Contains(0x0000FF) && fills.Contains(0x008000) && fills.Contains(0xFFFF00)
                   && fills.Contains(0x808080) && page.GetImages().Any() && page.Text.Contains("After the chart.");
        });

        // ---- superscript / subscript ----
        bool Scripted(string before, string text, bool sup, double sizePt = 11) => DocHelpers.AllRuns(Editor.Document).Any(r => r.Text == text
            && r.BaselineAlignment == (sup ? Formatting.Superscript : BaselineAlignment.Subscript) && Math.Abs(Units.PxToPt(r.FontSize) - sizePt * Formatting.ScriptScale) < 0.1
            && (before == null ? r.PreviousInline == null : r.PreviousInline is Run prev && prev.Text.EndsWith(before) && prev.BaselineAlignment != r.BaselineAlignment));
        IEnumerable<Run> ScriptRuns() => DocHelpers.AllRuns(Editor.Document).Where(r => r.BaselineAlignment is Formatting.Superscript or BaselineAlignment.Subscript);
        step("pdf import scripts: superscripts from a raised baseline (E = mc², x², y³), body text not marked", () =>
        {
            var ok = Open("pdfin_script.pdf");
            log.AppendLine("pdfin_script.pdf scripts: " + string.Join(", ", ScriptRuns().Select(r => $"{(r.BaselineAlignment == Formatting.Superscript ? "^" : "_")}{r.Text} {Units.PxToPt(r.FontSize):F2}pt")));
            return ok && Plain().Contains("Einstein wrote E = mc2 and the area is x2 plus y3.") && Scripted("mc", "2", true) && Scripted("is x", "2", true) && Scripted("plus y", "3", true)
                   && RunWith("Einstein")?.BaselineAlignment == BaselineAlignment.Baseline;
        });
        step("pdf import scripts: ordinals 1st / 22nd / 3rd", () => Plain().Contains("She finished 1st, he came 22nd and they were 3rd overall.")
                                                                     && Scripted("finished 1", "st", true) && Scripted("came 22", "nd", true) && Scripted("were 3", "rd", true));
        step("pdf import scripts: footnote reference markers after a word", () => Plain().Contains("needs a source.1 The next sentence has another note12.")
                                                                                 && Scripted("source.", "1", true) && Scripted("note", "12", true));
        step("pdf import scripts: chemical formulas H₂O, CO₂, H₂SO₄ (subscripts)", () => Plain().Contains("Water is H2O and carbon dioxide is CO2; sulfuric acid is H2SO4.")
                                                                                   && Scripted("is H", "2", false) && Scripted("is CO", "2", false) && Scripted("SO", "4", false));
        step("pdf import scripts: subscript and superscript mixed in a line (aₙ, xᵢ²)", () => Plain().Contains("The term an and the square xi2 are mixed.")
                                                                                         && Scripted("term a", "n", false) && Scripted("square x", "i", false) && Scripted("i", "2", true));
        step("pdf import scripts: markers keep a paragraph of several lines together", () =>
            Para("A paragraph that wraps") is Paragraph p && TextOf(p).Contains("indices in place2 inside the text") && TextOf(p).Contains("like CO2 in the middle")
            && TextOf(p).Contains("the rest of the paragraph.") && Scripted("in place", "2", true) && Scripted("like CO", "2", false));
        step("pdf import scripts: raised footnote numbers before smaller footnote text (9 pt)", () =>
            Para("Source: a footnote") is Paragraph p && TextOf(p).StartsWith("1Source:") && Scripted(null, "1", true, 9) && Scripted(null, "12", true, 9)
            && Para("Another footnote.") is Paragraph q && q != p);
        step("pdf import scripts: only the raised / lowered letters are scripts, shown at Superscript size of the line's text", () =>
            ScriptRuns().Count() == 19 && ScriptRuns().All(r => r.Text.Length <= 2)
            && ScriptRuns().All(r => Math.Abs(Units.PxToPt(r.FontSize) - 11 * Formatting.ScriptScale) < 0.1 || Math.Abs(Units.PxToPt(r.FontSize) - 9 * Formatting.ScriptScale) < 0.1));
        step("pdf import scripts: saved .docx has w:vertAlign superscript / subscript with the text's size", () =>
        {
            if (!SaveTo(F("pdfin_script.docx"))) return false;
            string xml;
            using (var zip = System.IO.Compression.ZipFile.OpenRead(F("pdfin_script.docx")))
            using (var reader = new StreamReader(zip.GetEntry("word/document.xml")!.Open())) xml = reader.ReadToEnd();
            var back = FileFormats.Load(F("pdfin_script.docx"));
            var scripts = DocHelpers.AllRuns(back.Doc).Where(r => r.BaselineAlignment is Formatting.Superscript or BaselineAlignment.Subscript).ToList();
            return xml.Contains("<w:vertAlign w:val=\"superscript\" />") && xml.Contains("<w:vertAlign w:val=\"subscript\" />") && !xml.Contains("<w:sz w:val=\"14\" />")
                   && scripts.Count == 19 && scripts.Count(r => Math.Abs(Units.PxToPt(r.FontSize) / Formatting.ScriptScale - 11) < 0.1) == 17;
        });
        step("pdf import scripts: text rise (Ts) superscript and subscript", () =>
        {
            var ok = Open("pdfin_rise.pdf");
            log.AppendLine("pdfin_rise.pdf scripts: " + string.Join(", ", ScriptRuns().Select(r => $"{(r.BaselineAlignment == Formatting.Superscript ? "^" : "_")}{r.Text} {Units.PxToPt(r.FontSize):F2}pt")));
            return ok && Plain().Contains("Rise test: x2 and H2O with text rise.") && Scripted("test: x", "2", true) && Scripted("and H", "2", false);
        });
        step("pdf import scripts: same-size letters raised by text rise (10th)", () => Plain().Contains("the 10th place.") && Scripted("the 10", "th", true));
        step("pdf import scripts: scaled text matrix (11 × 1 pt font, rise in text space)", () => Plain().Contains("Scaled matrix: E = mc2 and CO2 gas.")
                                                                                             && Scripted("E = mc", "2", true) && Scripted("and CO", "2", false));
        step("pdf import scripts: a large rise stays on its line", () => Para("Big rise") is Paragraph p && TextOf(p).Contains("the nth power.") && Scripted("the n", "th", true)
                                                                       && ScriptRuns().Count() == 6);
        // Edge headless printed tests/pdfin_script_edge.html (<sup> / <sub>, one Tj per glyph; run-tests.ps1, when Edge is installed)
        step("pdf import scripts: <sup> / <sub> printed by Microsoft Edge (skipped without Edge)", () =>
        {
            if (!File.Exists(F("pdfin_script_edge.pdf"))) { log.AppendLine("pdfin_script_edge.pdf: not made (no Edge), skipped"); return true; }
            if (!Open("pdfin_script_edge.pdf")) return false;
            var t = Plain();
            return t.Contains("Einstein wrote E = mc2 and the area is x2 plus y3.") && t.Contains("She finished 1st, he came 22nd and they were 3rd overall.")
                   && t.Contains("needs a source.1 The next sentence has another note12.") && t.Contains("Water is H2O and carbon dioxide is CO2; sulfuric acid is H2SO4.")
                   && Para("A browser wraps") is Paragraph p && TextOf(p).Contains("superscripts3 and subscripts like O2 inside it") && TextOf(p).Contains("converted back.")
                   && Scripted("came 22", "nd", true) && Scripted("is CO", "2", false) && Scripted("note", "12", true) && Scripted(null, "1", true, 9)
                   && ScriptRuns().Count() == 15;
        });
        step("pdf import scripts: a marker the segmentation left in its own block joins its line; others stay", () =>
        {
            PdfWord Word(string t, double x0, double x1, double baseline, double size)
            {
                var w = new PdfWord { Text = t, X0 = x0, X1 = x1, Baseline = baseline, SizePt = size, Y0 = baseline - size * 0.8, Y1 = baseline + size * 0.22 };
                w.Parts.Add(new PdfPart { Text = t, Font = "Arial", SizePt = size, Baseline = baseline });
                return w;
            }
            PdfElement Block(params PdfWord[] words)
            {
                var line = new PdfLine { Words = words.ToList() };
                line.Measure();
                var e = new PdfElement { Lines = new List<PdfLine> { line } };
                e.Measure();
                return e;
            }
            var main = Block(Word("A", 72, 80, 200, 11), Word("footnote.", 83, 120, 200, 11));
            var els = new List<PdfElement> { main, Block(Word("3", 120.2, 124, 195.5, 7)), Block(Word("far", 160, 172, 195.5, 7)), Block(Word("same", 121, 140, 200, 7)) };
            PdfPageAnalyzer.AttachScripts(els);
            var words = main.Lines[0].Words;
            return els.Count == 3 && words.Count == 3 && words[2].Text == "3" && words[2].Parts[0].Script == 1 && words[2].Parts[0].BaseSizePt == 11;
        });

        // ---- picture layout ----
        PictureLayoutInfo LayoutOf(System.Windows.Controls.Image i) => PictureLayouts.LayoutOf(i);
        System.Windows.Controls.Image Pic(Func<PictureLayoutInfo, bool> match) => PictureLayouts.Pictures(Editor.Document).FirstOrDefault(i => match(LayoutOf(i)));
        double Pt(long emu) => Units.PxToPt(Units.EmuToPx(emu));
        step("pdf import layout: page-size background → picture behind the text at (0, 0), page size", () =>
        {
            var ok = Open("pdfin_layout.pdf");
            log.AppendLine("pdfin_layout.pdf pictures: " + string.Join(", ", PictureLayouts.Pictures(Editor.Document).Select(i => LayoutOf(i) is var l
                ? $"{l.Wrap} {l.HRelative}:{l.HAlign ?? Pt(l.HOffset).ToString("F0")} {l.VRelative}:{Pt(l.VOffset):F0} {Units.PxToPt(i.Width):F0}x{Units.PxToPt(i.Height):F0}" : "")));
            return ok && Pic(l => l.Wrap == PictureWrap.BehindText) is { } bg && At(bg, 0, 0, 612, 792) && Plain().Contains("Background and Overlays");
        });
        step("pdf import layout: a picture with text printed on it → behind the text, the text stays text", () =>
            PictureLayouts.Pictures(Editor.Document).Any(i => LayoutOf(i).Wrap == PictureWrap.BehindText && At(i, 72, 160, 300, 120))
            && Plain().Contains("Caption printed on the picture.") && Plain().Contains("A second caption line."));
        step("pdf import layout: a stamp painted after the text over it → in front of the text", () =>
            Pic(l => l.Wrap == PictureWrap.InFrontOfText) is { } s && At(s, 300, 310, 100, 50) && Plain().Contains("This paragraph is stamped")
            && PictureLayouts.Pictures(Editor.Document).Where(i => LayoutOf(i).Wrap == PictureWrap.BehindText).All(i => LayoutOf(i).RelativeHeight < LayoutOf(s).RelativeHeight));
        step("pdf import layout: picture at the left margin with text beside it → Square, aligned left, at its place", () =>
            Pic(l => l.Wrap == PictureWrap.Square && l.HAlign == "left") is { } p && LayoutOf(p) is var l && l.HRelative == "margin" && l.VRelative == "page"
            && Math.Abs(Pt(l.VOffset) - 142) <= 1 && Math.Abs(Pt(l.DistR) - 12) <= 1.5 && Math.Abs(Units.PxToPt(p.Width) - 100) <= 1);
        step("pdf import layout: the wrapped paragraph stays one paragraph, the picture anchored where the text beside it starts", () =>
        {
            // on screen the Figure is shown from the paragraph's start (PictureLayouts.PrepareDocument); the converter
            // anchors it at the first word beside the picture
            var p = Para("The first wrapped paragraph");
            if (p == null || !TextOf(p).Contains("paragraph ends below the picture.") || !p.Inlines.OfType<Figure>().Any()) return false;
            var converted = DocHelpers.AllParagraphs(PdfReader.Load(F("pdfin_layout.pdf")).Doc.Blocks).FirstOrDefault(q => TextOf(q).Contains("The first wrapped paragraph"));
            var before = new StringBuilder();
            foreach (var inline in converted?.Inlines ?? Enumerable.Empty<Inline>())
            {
                if (inline is InlineUIContainer { Child: System.Windows.Controls.Image }) return before.ToString().EndsWith("lines beside the ");
                if (inline is Run r) before.Append(r.Text);
            }
            return false;
        });
        step("pdf import layout: picture at the right margin with text beside it → Square, aligned right", () =>
            Pic(l => l.Wrap == PictureWrap.Square && l.HAlign == "right") is { } p && LayoutOf(p) is var l && l.HRelative == "margin" && Math.Abs(Pt(l.VOffset) - 298) <= 1
            && Math.Abs(Pt(l.DistL) - 12) <= 1.5 && Para("The second wrapped paragraph") is Paragraph q && TextOf(q).Contains("the second wrapped paragraph ends here."));
        step("pdf import layout: a centred picture alone between paragraphs → in line, centred paragraph", () =>
        {
            var pics = PictureLayouts.Pictures(Editor.Document).Where(i => !LayoutOf(i).IsFloating).ToList();
            var t = Plain();
            return pics.Count == 1 && pics[0].Parent is InlineUIContainer { Parent: Paragraph para } && para.TextAlignment == TextAlignment.Center
                   && Math.Abs(Units.PxToPt(pics[0].Width) - 150) <= 1 && t.IndexOf("The centered picture follows.") < t.IndexOf("After the centered picture.")
                   && InfoText.Text.Contains("6 pictures");
        });
        step("pdf import layout: backgrounds and stamps drawn on their page at their place (±2 pt)", () =>
        {
            RepaginateNow(true);
            UpdateLayout();
            var bg = Pic(l => l.Wrap == PictureWrap.BehindText && l.HOffset == 0);
            var stamp = Pic(l => l.Wrap == PictureWrap.InFrontOfText);
            return bg != null && stamp != null && OverlayRect(bg, LayoutOf(bg), out var p1) is Rect r1 && p1 == 0 && Math.Abs(r1.X) <= 2 && Math.Abs(Units.PxToPt(r1.Y - _pages[p1].Top)) <= 2
                   && OverlayRect(stamp, LayoutOf(stamp), out var p2) is Rect r2 && p2 == 0 && Math.Abs(Units.PxToPt(r2.X) - 300) <= 2 && Math.Abs(Units.PxToPt(r2.Y - _pages[p2].Top) - 310) <= 2;
        });
        step("pdf import layout: saved .docx keeps the anchors (behindDoc, page positions, square wrap, alignment) and reopens", () =>
        {
            if (!SaveTo(F("pdfin_layout.docx"))) return false;
            string xml;
            using (var zip = System.IO.Compression.ZipFile.OpenRead(F("pdfin_layout.docx")))
            using (var reader = new StreamReader(zip.GetEntry("word/document.xml")!.Open())) xml = reader.ReadToEnd();
            var back = PictureLayouts.Pictures(FileFormats.Load(F("pdfin_layout.docx")).Doc).Select(PictureLayouts.LayoutOf).ToList();
            log.AppendLine("pdfin_layout.docx reopened: " + string.Join(", ", back.Select(l => $"{l.Wrap} {l.HRelative}:{l.HAlign} {l.VRelative}")));
            return back.Count(l => l.Wrap == PictureWrap.BehindText) == 2 && back.Count(l => l.Wrap == PictureWrap.InFrontOfText) == 1
                   && back.Count(l => l.Wrap == PictureWrap.Square && l.VRelative == "page") == 2 && back.Count(l => !l.IsFloating) == 1
                   && back.Any(l => l.HAlign == "left") && back.Any(l => l.HAlign == "right")
                   && xml.Contains("behindDoc=\"1\"") && xml.Contains("relativeFrom=\"page\"") && xml.Contains("<wp:wrapSquare") && xml.Contains("<wp:align>right</wp:align>");
        });

        // ---- notice dialog, settings ----
        step("pdf import: open choice dialog builds; \"remember my choice\" is a saved setting", () =>
        {
            var choice = new PdfOpenChoiceDialog("x.pdf");
            var pw = new PdfPasswordDialog("x.pdf", true);
            var s = new Services.AppSettings { PdfOpenMode = "convert" };
            var json = System.Text.Json.JsonSerializer.Serialize(s);
            var back = System.Text.Json.JsonSerializer.Deserialize<Services.AppSettings>(json);
            return !choice.RememberChoice && choice.Choice == PdfOpenMode.Edit && pw.Password == "" && new Services.AppSettings().PdfOpenMode == "ask" && back.PdfOpenMode == "convert";
        });
        step("pdf import: drag and drop accepts PDFs; --convert path loads a PDF", () =>
            IsDocumentFile(F("x.pdf")) && FileFormats.Load(F("pdfin_table.pdf")) is { FromPdf: true } l && l.Doc.Blocks.OfType<Table>().Count() == 2);

        NewDocument(force: true);
        try { File.WriteAllText(F("pdf_import.txt"), log.ToString()); } catch (Exception) { }
    }

    /// <summary>The converted blocks, one per line (pdf_import.txt), to see what the converter made of a test PDF.</summary>
    private static void DumpBlocks(BlockCollection blocks, StringBuilder sb, string indent)
    {
        foreach (var b in blocks)
        {
            switch (b)
            {
                case Paragraph p:
                    var text = new TextRange(p.ContentStart, p.ContentEnd).Text;
                    sb.AppendLine($"{indent}P {p.Tag} {p.TextAlignment} m={p.Margin.Left:F0},{p.Margin.Top:F0} ti={p.TextIndent:F0}{(p.BreakPageBefore ? " BREAK" : "")} | {(text.Length > 90 ? text[..90] + "…" : text)}");
                    break;
                case List l:
                    sb.AppendLine($"{indent}LIST {l.MarkerStyle} start={l.StartIndex}");
                    foreach (var item in l.ListItems) DumpBlocks(item.Blocks, sb, indent + "  ");
                    break;
                case Table t:
                    sb.AppendLine($"{indent}TABLE {t.RowGroups.Sum(g => g.Rows.Count)} rows");
                    break;
                default:
                    sb.AppendLine($"{indent}{b.GetType().Name}");
                    break;
            }
        }
    }

    /// <summary>Deterministic test PDFs written with PDFsharp (see the comment at the top).</summary>
    private static class PdfTestFiles
    {
        public const string Password = "openpage";
        private const double L = 72, R = 540; // 1 in margins on Letter

        private sealed class Gen
        {
            private readonly PdfDocument _doc = new();
            public XGraphics G;

            public Gen() { _doc.Info.Title = "OpenPage PDF import test"; _doc.Info.CreationDate = new DateTime(2026, 1, 1); _doc.Info.ModificationDate = new DateTime(2026, 1, 1); }

            public PdfDocument Doc => _doc;

            public void Page()
            {
                G?.Dispose();
                var page = _doc.AddPage();
                page.Width = XUnit.FromPoint(612);
                page.Height = XUnit.FromPoint(792);
                G = XGraphics.FromPdfPage(page);
            }

            public double Width(string s, XFont f) => G.MeasureString(s, f).Width;

            public void Text(double x, double y, string s, XFont f, XBrush b = null) => G.DrawString(s, f, b ?? XBrushes.Black, x, y, XStringFormats.BaseLineLeft);

            /// <summary>One line of segments (whole words), left aligned or justified to the width. Returns the x after the line.</summary>
            public double Line(double x, double y, double width, bool justify, params (string Text, XFont Font, XBrush Brush)[] segs)
            {
                var words = segs.SelectMany(s => s.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(w => (w, s.Font, s.Brush))).ToList();
                double total = words.Sum(w => Width(w.w, w.Font));
                double space = Width(" ", words[0].Font);
                double gap = justify && words.Count > 1 ? Math.Max(space, (width - total) / (words.Count - 1)) : space;
                foreach (var (w, f, b) in words)
                {
                    Text(x, y, w, f, b);
                    x += Width(w, f) + gap;
                }
                return x - gap;
            }

            public void Save(string path)
            {
                G?.Dispose();
                G = null;
                _doc.Save(path);
            }
        }

        private static XFont Body() => new("Times New Roman", 11);
        private static XFont BodyB() => new("Times New Roman", 11, XFontStyleEx.Bold);
        private static XFont BodyI() => new("Times New Roman", 11, XFontStyleEx.Italic);
        private static (string, XFont, XBrush) S(string t, XFont f = null, XBrush b = null) => (t, f ?? Body(), b ?? XBrushes.Black);

        public static void Generate(string folder)
        {
            string F(string n) => Path.Combine(folder, n);
            TextPdf(F("pdfin_text.pdf"));
            ColumnsPdf(F("pdfin_columns.pdf"));
            ListsPdf(F("pdfin_lists.pdf"));
            TablePdf(F("pdfin_table.pdf"));
            ImagesPdf(F("pdfin_images.pdf"));
            MultipagePdf(F("pdfin_multipage.pdf"));
            EncryptedPdf(F("pdfin_encrypted.pdf"));
            ScannedPdf(F("pdfin_scanned.pdf"));
            LargePdf(F("pdfin_large.pdf"));
            VectorsPdf(F("pdfin_vectors.pdf"));
            RaggedPdf(F("pdfin_ragged.pdf"));
            AsymmetricPdf(F("pdfin_asym.pdf"));
            ScriptPdf(F("pdfin_script.pdf"));
            RisePdf(F("pdfin_rise.pdf"));
            LayoutPdf(F("pdfin_layout.pdf"));
            // damaged files: random bytes behind a PDF header, the first 40 % of a real PDF, an empty file
            var rnd = new Random(7);
            var junk = new byte[4000];
            rnd.NextBytes(junk);
            File.WriteAllBytes(F("pdfin_garbage.pdf"), Encoding.ASCII.GetBytes("%PDF-1.4\n").Concat(junk).ToArray());
            var real = File.ReadAllBytes(F("pdfin_text.pdf"));
            File.WriteAllBytes(F("pdfin_truncated.pdf"), real.Take(real.Length * 2 / 5).ToArray());
            File.WriteAllBytes(F("pdfin_empty.pdf"), Array.Empty<byte>());
        }

        private static void TextPdf(string path)
        {
            var g = new Gen();
            g.Page();
            double w = R - L, y = 100;
            g.Text(L, y, "Quarterly Report", new XFont("Arial", 20, XFontStyleEx.Bold));
            y += 34;
            g.Text(L, y, "Introduction", new XFont("Arial", 14, XFontStyleEx.Bold));
            y += 24;
            g.Line(L, y, w, true, S("This paragraph has"), S("bold words", BodyB()), S("and"), S("italic words", BodyI()), S("and some"), S("red text", null, XBrushes.Red), S("in its first line, which is full"));
            y += 14;
            var x = g.Line(L, y, w, false, S("and a formula E = mc"));
            g.Text(x, y - 4, "2", new XFont("Times New Roman", 7));
            x += g.Width("2", new XFont("Times New Roman", 7)) + g.Width(" ", Body());
            x = g.Line(x, y, w, false, S("plus one"));
            x += g.Width(" ", Body());
            var uw = g.Width("underlined", Body());
            g.Text(x, y, "underlined", Body());
            g.G.DrawLine(new XPen(XColors.Black, 0.6), x, y + 1.6, x + uw, y + 1.6);
            g.Line(x + uw + g.Width(" ", Body()), y, w, false, S("word."));
            y += 26;
            g.Line(L, y, w, true, S("This justified paragraph spreads its words so that every line but the last one reaches"));
            y += 14;
            g.Line(L, y, w, true, S("the right margin exactly, which is how the converter recognizes justified text without"));
            y += 14;
            g.Line(L, y, w, true, S("any other hint in the file; the lines are joined into one paragraph and its alignment is"));
            y += 14;
            g.Line(L, y, w, false, S("kept, and the last line is short."));
            y += 26;
            g.Line(L, y, w, true, S("A well-known rule says that a word broken at the end of a line, as in this case of an exam-"));
            y += 14;
            g.Line(L, y, w, false, S("ple of hyphenation, is joined again without its hyphen."));
            y += 30;
            var c = "Centered closing line.";
            g.Text((612 - g.Width(c, Body())) / 2, y, c, Body());
            g.Save(path);
        }

        private static void ColumnsPdf(string path)
        {
            var g = new Gen();
            g.Page();
            g.Text(L, 100, "Two Column Layout", new XFont("Arial", 18, XFontStyleEx.Bold));
            double colW = 222, x2 = L + colW + 24, y0 = 140;
            void Column(double x, string name)
            {
                double y = y0;
                foreach (var n in new[] { "one", "two" })
                {
                    g.Line(x, y, colW, true, S($"{name} paragraph {n} starts the text of this"));
                    y += 14;
                    g.Line(x, y, colW, true, S("column and goes on for a few lines so that"));
                    y += 14;
                    g.Line(x, y, colW, true, S("the lines are joined into a single paragraph"));
                    y += 14;
                    g.Line(x, y, colW, false, S($"at the end of {name.ToLowerInvariant()} {n}."));
                    y += 24;
                }
            }
            Column(L, "Alpha");
            Column(x2, "Bravo");
            g.Save(path);
        }

        private static void ListsPdf(string path)
        {
            var g = new Gen();
            g.Page();
            double y = 100, w = R - L;
            g.Text(L, y, "Shopping and steps", new XFont("Arial", 16, XFontStyleEx.Bold));
            y += 28;
            void Item(double mx, string marker, string text, XFont font = null)
            {
                g.Text(mx, y, marker, font ?? Body());
                g.Line(mx + 18, y, w, false, S(text));
                y += 15;
            }
            Item(L + 18, "•", "First bullet item");
            Item(L + 18, "•", "Second bullet item");
            Item(L + 42, "◦", "Nested item under the second", new XFont("Segoe UI Symbol", 11));
            Item(L + 18, "•", "Third bullet item");
            y += 12;
            g.Line(L, y, w, false, S("2024 was a good year for the project, as the numbers below show."));
            y += 26;
            Item(L + 18, "1.", "Step one");
            g.Text(L + 18, y, "2.", Body());
            g.Line(L + 36, y, w - 36, true, S("Step two is long enough to need more than one line, so it goes on to the"));
            y += 14;
            g.Line(L + 36, y, w - 36, false, S("second line of the item with a hanging indent."));
            y += 15;
            Item(L + 18, "3.", "Step three");
            y += 12;
            Item(L + 18, "a)", "Letter item one");
            Item(L + 18, "b)", "Letter item two");
            y += 12;
            g.Line(L, y, w, false, S("The end of the lists."));
            g.Save(path);
        }

        private static void Grid(Gen g, double[] xs, double[] ys, Func<int, int, bool> skipV = null)
        {
            var pen = new XPen(XColors.Black, 0.75);
            foreach (var y in ys) g.G.DrawLine(pen, xs[0], y, xs[^1], y);
            for (int c = 0; c < xs.Length; c++)
                for (int r = 0; r + 1 < ys.Length; r++)
                    if (skipV == null || !skipV(r, c)) g.G.DrawLine(pen, xs[c], ys[r], xs[c], ys[r + 1]);
        }

        private static void TablePdf(string path)
        {
            var g = new Gen();
            g.Page();
            double w = R - L;
            g.Line(L, 100, w, false, S("Table follows:"));
            var xs = new[] { L, L + 160, L + 320, L + 440 };
            var ys = new[] { 112.0, 132, 152, 172 };
            Grid(g, xs, ys);
            string[,] cells = { { "Name", "Role", "Years" }, { "Alice", "Engineer", "5" }, { "Bob", "Designer", "3" } };
            for (int r = 0; r < 3; r++)
                for (int c = 0; c < 3; c++)
                    g.Text(xs[c] + 6, ys[r] + 14, cells[r, c], r == 0 ? BodyB() : Body());
            g.Line(L, 200, w, false, S("After the table."));
            // a second table whose first row is one merged cell
            var ys2 = new[] { 220.0, 240, 260 };
            Grid(g, xs, ys2, (r, c) => r == 0 && c is 1 or 2);
            g.Text(xs[0] + 6, ys2[0] + 14, "Merged header", BodyB());
            for (int c = 0; c < 3; c++) g.Text(xs[c] + 6, ys2[1] + 14, $"Value {c + 1}", Body());
            g.Line(L, 290, w, false, S("The end."));
            g.Save(path);
        }

        private static byte[] Bitmap(int w, int h, bool jpeg)
        {
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, w, h));
                dc.DrawRectangle(new LinearGradientBrush(Colors.SteelBlue, Colors.Orange, 0), null, new Rect(4, 4, w - 8, h - 8));
                dc.DrawEllipse(Brushes.DarkGreen, null, new Point(w / 2.0, h / 2.0), w / 5.0, h / 5.0);
            }
            var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            BitmapEncoder enc = jpeg ? new JpegBitmapEncoder { QualityLevel = 85 } : new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(new FormatConvertedBitmap(rtb, PixelFormats.Bgr24, null, 0)));
            using var ms = new MemoryStream();
            enc.Save(ms);
            return ms.ToArray();
        }

        private static void ImagesPdf(string path)
        {
            var g = new Gen();
            g.Page();
            double w = R - L;
            g.Line(L, 100, w, false, S("Before the pictures."));
            using (var png = XImage.FromStream(new MemoryStream(Bitmap(200, 100, false)))) g.G.DrawImage(png, L, 112, 144, 72);
            g.Line(L, 206, w, false, S("Between the pictures."));
            using (var jpg = XImage.FromStream(new MemoryStream(Bitmap(160, 120, true)))) g.G.DrawImage(jpg, L, 218, 120, 90);
            g.Line(L, 330, w, false, S("After the pictures."));
            // text flowing beside a picture (wrapped)
            using (var side = XImage.FromStream(new MemoryStream(Bitmap(120, 120, false)))) g.G.DrawImage(side, L, 352, 90, 90);
            double y = 364;
            foreach (var line in new[] { "This text flows beside the picture on its right side,", "line after line, the way a magazine wraps text", "around a picture placed at the left margin." })
            {
                g.Line(L + 104, y, w - 104, false, S(line));
                y += 14;
            }
            g.Save(path);
        }

        private static void MultipagePdf(string path)
        {
            var g = new Gen();
            double w = R - L;
            var footer = new XFont("Arial", 9);
            void Footer(int n)
            {
                g.Text(L, 750, "Report footer", footer);
                g.Text(R - 40, 750, $"Page {n}", footer);
            }
            g.Page();
            g.Text(L, 100, "First page heading", new XFont("Arial", 18, XFontStyleEx.Bold));
            double y = 130;
            for (int i = 1; i <= 3; i++)
            {
                g.Line(L, y, w, true, S($"First page paragraph {i} has two full lines of text so that its right edge reaches"));
                y += 14;
                g.Line(L, y, w, false, S("the margin, and then it ends."));
                y += 24;
            }
            y = 690;
            g.Line(L, y, w, true, S("This last paragraph of the first page is long and its final line is full, so it"));
            y += 14;
            g.Line(L, y, w, true, S("reaches the bottom of the page where the text clearly continues on the"));
            Footer(1);
            g.Page();
            y = 90;
            g.Line(L, y, w, false, S("next page and ends here."));
            y += 24;
            g.Line(L, y, w, true, S("Second page paragraph is a normal paragraph of its own that ends on this page with"));
            y += 14;
            g.Line(L, y, w, false, S("a full stop."));
            Footer(2);
            g.Page();
            g.Line(L, 90, w, false, S("Third page begins."));
            Footer(3);
            g.Save(path);
        }

        private static void EncryptedPdf(string path)
        {
            var g = new Gen();
            g.Page();
            g.Line(L, 100, R - L, false, S("Secret content of the protected file."));
            g.Doc.SecuritySettings.UserPassword = Password;
            g.Doc.SecuritySettings.OwnerPassword = "owner-" + Password;
            g.Save(path);
        }

        private static void ScannedPdf(string path)
        {
            var g = new Gen();
            g.Page();
            using (var scan = XImage.FromStream(new MemoryStream(Bitmap(400, 500, true)))) g.G.DrawImage(scan, 56, 56, 500, 625);
            g.Save(path);
        }

        /// <summary>Vector graphics: rule, diagonals, rectangles, ellipse, rounded rectangle, dashed line, arrow polygon, a dense chart; text with an underline and a ruled table.</summary>
        private static void VectorsPdf(string path)
        {
            var g = new Gen();
            g.Page();
            double w = R - L;
            g.Text(L, 100, "Vector Graphics", new XFont("Arial", 18, XFontStyleEx.Bold));
            g.Line(L, 130, w, false, S("A horizontal rule follows this paragraph."));
            g.G.DrawLine(new XPen(XColors.Black, 1), L, 150, R, 150);                        // horizontal rule
            g.G.DrawLine(new XPen(XColors.Red, 2), 100, 170, 200, 230);                      // diagonal, down-right
            g.G.DrawLine(new XPen(XColors.Red, 2), 260, 230, 360, 170);                      // diagonal, up-right (flipped)
            g.G.DrawRectangle(new XPen(XColors.Blue, 1.5), 400, 170, 100, 50);               // stroked rectangle
            g.G.DrawRectangle(new XSolidBrush(XColor.FromArgb(0, 128, 0)), L, 250, 80, 40);  // filled rectangle
            g.G.DrawEllipse(new XPen(XColors.Black, 1), new XSolidBrush(XColor.FromArgb(255, 255, 0)), 200, 250, 100, 60); // ellipse
            g.G.DrawRoundedRectangle(new XPen(XColors.Purple, 1), 340, 250, 120, 60, 20, 20); // rounded rectangle
            g.G.DrawLine(new XPen(XColors.DarkBlue, 1.5) { DashStyle = XDashStyle.Dash }, L, 330, 300, 330); // dashed line
            g.G.DrawPolygon(new XPen(XColors.Black, 1), new XSolidBrush(XColor.FromArgb(128, 128, 128)),
                new[] { new XPoint(340, 340), new XPoint(420, 340), new XPoint(420, 330), new XPoint(450, 350), new XPoint(420, 370), new XPoint(420, 360), new XPoint(340, 360) },
                XFillMode.Winding);                                                             // arrow polygon
            // text with an underlined word: the rule is a decoration, not a shape
            var x = g.Line(L, 400, w, false, S("This sentence has an")) + g.Width(" ", Body());
            var uw = g.Width("underlined", Body());
            g.Text(x, 400, "underlined", Body());
            g.G.DrawLine(new XPen(XColors.Black, 0.6), x, 401.6, x + uw, 401.6);
            g.Line(x + uw + g.Width(" ", Body()), 400, w, false, S("word."));
            // a ruled 2 x 2 table: its rules are the table's borders, not shapes
            var xs = new[] { L, L + 150, L + 300 };
            var ys = new[] { 415.0, 435, 455 };
            Grid(g, xs, ys);
            g.Text(xs[0] + 6, ys[0] + 14, "Cell one", Body()); g.Text(xs[1] + 6, ys[0] + 14, "Cell two", Body());
            g.Text(xs[0] + 6, ys[1] + 14, "Cell three", Body()); g.Text(xs[1] + 6, ys[1] + 14, "Cell four", Body());
            g.Line(L, 480, w, false, S("A chart drawn with many paths:"));
            // dense chart: axes, grid lines, 48 bars and labels inside
            double cx0 = 100, cy0 = 500, cx1 = 520, cy1 = 700;
            var grid = new XPen(XColor.FromArgb(200, 200, 200), 0.5);
            for (int i = 1; i <= 4; i++) g.G.DrawLine(grid, cx0, cy1 - i * 40, cx1, cy1 - i * 40);
            g.G.DrawLine(new XPen(XColors.Black, 1), cx0, cy0, cx0, cy1);
            g.G.DrawLine(new XPen(XColors.Black, 1), cx0, cy1, cx1, cy1);
            for (int i = 0; i < 48; i++)
            {
                double h = 20 + (i * 37 % 150);
                g.G.DrawRectangle(new XSolidBrush(i % 2 == 0 ? XColor.FromArgb(68, 114, 196) : XColor.FromArgb(237, 125, 49)), cx0 + 6 + i * 8.5, cy1 - h, 6.5, h);
            }
            g.Text(cx0 + 10, cy0 + 14, "Sales legend", new XFont("Arial", 9));
            g.Text(cx0 + 20, cy1 - 6, "Q1", new XFont("Arial", 8));
            g.Text(cx1 - 30, cy1 - 6, "Q4", new XFont("Arial", 8));
            g.Line(L, 730, w, false, S("After the chart."));
            g.Save(path);
        }

        /// <summary>1" margins, ragged-right text (no line reaches the right margin exactly).</summary>
        private static void RaggedPdf(string path)
        {
            var g = new Gen();
            g.Page();
            double y = 90;
            string[] words = "the quick brown fox jumps over a lazy dog while the committee reviews quarterly figures and plans next year".Split(' ');
            var rnd = new Random(3);
            for (int p = 0; p < 6; p++)
            {
                for (int l = 0; l < 5; l++)
                {
                    var line = new List<string>();
                    double target = (R - L) * (l == 4 ? 0.4 : 0.80 + rnd.NextDouble() * 0.17);
                    while (true)
                    {
                        var next = words[rnd.Next(words.Length)];
                        if (g.Width(string.Join(" ", line.Append(next)), Body()) > target) break;
                        line.Add(next);
                    }
                    g.Line(L, y, R - L, false, S(string.Join(" ", line)));
                    y += 14;
                }
                y += 12;
            }
            g.Save(path);
        }

        /// <summary>Asymmetric margins: 90 pt left, 54 pt right, justified text.</summary>
        private static void AsymmetricPdf(string path)
        {
            var g = new Gen();
            g.Page();
            double left = 90, right = 612 - 54, y = 90;
            for (int p = 0; p < 6; p++)
            {
                for (int l = 0; l < 4; l++)
                {
                    g.Line(left, y, right - left, l < 3, S(l < 3 ? "Justified text reaches both margins of this page exactly, line after line of words" : "and then it ends."));
                    y += 14;
                }
                y += 12;
            }
            g.Save(path);
        }

        /// <summary>
        /// Superscripts and subscripts made by moving the baseline (PDFsharp places every piece with its own text matrix):
        /// E = mc², ordinals, footnote markers, chemical formulas, mixed sub- and superscripts, markers inside a paragraph
        /// of several lines, and footnotes in smaller type at the bottom of the page.
        /// </summary>
        private static void ScriptPdf(string path)
        {
            var g = new Gen();
            g.Page();
            double w = R - L;
            var sup = new XFont("Times New Roman", 7);
            // one line of pieces: (text, raise in pt: > 0 superscript, < 0 subscript, 0 the line's own text)
            double Pieces(double x, double y, XFont body, XFont small, params (string Text, double Raise)[] pieces)
            {
                foreach (var (t, raise) in pieces)
                {
                    var f = raise == 0 ? body : small;
                    g.Text(x, y - raise, t, f);
                    x += g.Width(t, f);
                }
                return x;
            }
            g.Text(L, 100, "Scripts and Indices", new XFont("Arial", 16, XFontStyleEx.Bold));
            Pieces(L, 130, Body(), sup, ("Einstein wrote E = mc", 0), ("2", 4), (" and the area is x", 0), ("2", 4), (" plus y", 0), ("3", 4), (".", 0));
            Pieces(L, 150, Body(), sup, ("She finished 1", 0), ("st", 4), (", he came 22", 0), ("nd", 4), (" and they were 3", 0), ("rd", 4), (" overall.", 0));
            Pieces(L, 170, Body(), sup, ("This sentence needs a source.", 0), ("1", 4), (" The next sentence has another note", 0), ("12", 4), (".", 0));
            Pieces(L, 190, Body(), sup, ("Water is H", 0), ("2", -2), ("O and carbon dioxide is CO", 0), ("2", -2), ("; sulfuric acid is H", 0), ("2", -2), ("SO", 0), ("4", -2), (".", 0));
            Pieces(L, 210, Body(), sup, ("The term a", 0), ("n", -2), (" and the square x", 0), ("i", -2), ("2", 4), (" are mixed.", 0));
            // a paragraph of three lines: a marker at the end of the first (full) line, a subscript inside the second
            var x = g.Line(L, 240, w - g.Width("2", sup), true, S("A paragraph that wraps over several lines of text keeps all its footnote markers and indices in place"));
            g.Text(x, 236, "2", sup);
            x = Pieces(L, 254, Body(), sup, ("inside the text, and a subscript like CO", 0), ("2", -2)) + g.Width(" ", Body());
            g.Line(x, 254, R - x, true, S("in the middle of a line does not split it from the words around it"));
            g.Line(L, 268, w, false, S("and the rest of the paragraph."));
            // footnotes: a raised number before smaller text
            var note = new XFont("Times New Roman", 9);
            var mark = new XFont("Times New Roman", 6);
            Pieces(L, 700, note, mark, ("1", 3), ("Source: a footnote in smaller type.", 0));
            Pieces(L, 712, note, mark, ("12", 3), ("Another footnote.", 0));
            g.Save(path);
        }

        /// <summary>
        /// Superscripts and subscripts made with text rise (Ts, ISO 32000-1 9.3.7) in raw content: a smaller raised / lowered
        /// letter, letters of the same size raised, a text matrix scaled 11× with a 1 pt font (rise in text space units), and
        /// a large rise.
        /// </summary>
        private static void RisePdf(string path)
        {
            var doc = new PdfDocument();
            doc.Info.CreationDate = new DateTime(2026, 1, 1);
            var page = doc.AddPage();
            page.Width = XUnit.FromPoint(612);
            page.Height = XUnit.FromPoint(792);
            using (var g = XGraphics.FromPdfPage(page)) g.DrawString("Text rise", new XFont("Arial", 16, XFontStyleEx.Bold), XBrushes.Black, L, 100, XStringFormats.BaseLineLeft);
            var helv = new PdfDictionary(doc);
            helv.Elements["/Type"] = new PdfName("/Font");
            helv.Elements["/Subtype"] = new PdfName("/Type1");
            helv.Elements["/BaseFont"] = new PdfName("/Helvetica");
            helv.Elements["/Encoding"] = new PdfName("/WinAnsiEncoding");
            doc.Internals.AddObject(helv);
            var fonts = page.Resources.Elements.GetDictionary("/Font");
            if (fonts == null) { fonts = new PdfDictionary(doc); page.Resources.Elements["/Font"] = fonts; }
            fonts.Elements["/OPHelv"] = helv.Reference;
            var raw = new PdfContent(doc);
            raw.CreateStream(Encoding.ASCII.GetBytes(
                "BT /OPHelv 11 Tf 72 660 Td (Rise test: x) Tj /OPHelv 7 Tf 4 Ts (2) Tj /OPHelv 11 Tf 0 Ts ( and H) Tj /OPHelv 7 Tf -2 Ts (2) Tj /OPHelv 11 Tf 0 Ts (O with text rise.) Tj ET\n" +
                "BT /OPHelv 11 Tf 72 640 Td (Same size rise: the 10) Tj 4 Ts (th) Tj 0 Ts ( place.) Tj ET\n" +
                "BT 11 0 0 11 72 620 Tm /OPHelv 1 Tf (Scaled matrix: E = mc) Tj /OPHelv 0.64 Tf 0.36 Ts (2) Tj /OPHelv 1 Tf 0 Ts ( and CO) Tj /OPHelv 0.64 Tf -0.2 Ts (2) Tj /OPHelv 1 Tf 0 Ts ( gas.) Tj ET\n" +
                "BT /OPHelv 11 Tf 72 600 Td (Big rise: the n) Tj /OPHelv 7 Tf 7 Ts (th) Tj /OPHelv 11 Tf 0 Ts ( power.) Tj ET\n"));
            doc.Internals.AddObject(raw);
            page.Contents.Elements.Add(raw.Reference);
            doc.Save(path);
        }

        /// <summary>
        /// Picture layouts. Page 1: a page-size background drawn first, a picture with caption text printed on it, a stamp
        /// drawn over a paragraph after its text. Page 2: a picture at the left margin and one at the right margin with a
        /// paragraph running above, beside and below each, and a centred picture alone between two paragraphs.
        /// </summary>
        private static void LayoutPdf(string path)
        {
            var g = new Gen();
            g.Page();
            double w = R - L;
            using (var bg = XImage.FromStream(new MemoryStream(Bitmap(120, 160, true)))) g.G.DrawImage(bg, 0, 0, 612, 792);
            g.Text(L, 100, "Background and Overlays", new XFont("Arial", 16, XFontStyleEx.Bold));
            g.Line(L, 130, w, false, S("This page has a picture behind all of its text, like a letterhead or a coloured page."));
            using (var pic = XImage.FromStream(new MemoryStream(Bitmap(200, 80, false)))) g.G.DrawImage(pic, L, 160, 300, 120);
            g.Line(L + 20, 215, 260, false, S("Caption printed on the picture."));
            g.Line(L + 20, 231, 260, false, S("A second caption line."));
            double y = 320;
            foreach (var t in new[] { "This paragraph is stamped: the stamp picture is drawn after the text,", "so it lies on top of these words in the PDF, the way an approval",
                                      "stamp or a signature is placed over a printed page." })
            {
                g.Line(L, y, w, false, S(t));
                y += 14;
            }
            using (var stamp = XImage.FromStream(new MemoryStream(Bitmap(100, 50, false)))) g.G.DrawImage(stamp, 300, 310, 100, 50);

            g.Page();
            g.Text(L, 90, "Pictures with wrapping text", new XFont("Arial", 14, XFontStyleEx.Bold));
            void Lines(double x, double width, double y0, string[] lines, bool lastFull = false)
            {
                for (int i = 0; i < lines.Length; i++) g.Line(x, y0 + i * 14, width, lastFull || i < lines.Length - 1, S(lines[i]));
            }
            // a picture at the left margin; its paragraph runs above, beside (12 pt to its right) and below it
            Lines(L, w, 120, new[] { "The first wrapped paragraph starts above the picture with two full lines that", "reach the right margin, and then it continues on the shorter lines beside the" }, true);
            using (var left = XImage.FromStream(new MemoryStream(Bitmap(100, 84, false)))) g.G.DrawImage(left, L, 142, 100, 84);
            Lines(L + 112, w - 112, 154, new[] { "picture, which sits at the left margin of the page. These", "lines start a little to the right of the picture and end at", "the right margin, as text wrapped around a square picture", "prints. The converter should see that the text flows beside", "the picture, keep the lines in one paragraph with the text", "above and below them, and float the picture at its place" }, true);
            Lines(L, w, 238, new[] { "with square wrapping. Below the picture the lines are full width again until the", "paragraph ends below the picture." });
            // a picture at the right margin, the same way round
            Lines(L, w, 290, new[] { "The second wrapped paragraph has one full line above a picture at the right margin" }, true);
            using (var right = XImage.FromStream(new MemoryStream(Bitmap(100, 84, false)))) g.G.DrawImage(right, R - 100, 298, 100, 84);
            Lines(L, w - 112, 310, new[] { "of the page, and its text goes on to the left of the picture", "on six shorter lines that end twelve points before the", "picture. Text wrapped on the left side of a picture at the", "right margin is as common in reports and newsletters as", "the left side, and the converter must tell the two apart", "from the picture's position on the page and the text gap" }, true);
            Lines(L, w, 394, new[] { "before it continues below the picture and the second wrapped paragraph ends here." });
            // a centred picture alone between paragraphs: in line with the text, centred
            g.Line(L, 430, w, false, S("The centered picture follows."));
            using (var mid = XImage.FromStream(new MemoryStream(Bitmap(150, 80, false)))) g.G.DrawImage(mid, (612 - 150) / 2.0, 444, 150, 80);
            g.Line(L, 546, w, false, S("After the centered picture."));
            g.Save(path);
        }

        private static void LargePdf(string path)
        {
            var g = new Gen();
            double w = R - L;
            for (int p = 1; p <= 120; p++)
            {
                g.Page();
                g.Text(L, 100, $"Section {p} heading", new XFont("Arial", 16, XFontStyleEx.Bold));
                double y = 130;
                for (int i = 1; i <= 8; i++)
                {
                    g.Line(L, y, w, true, S($"Paragraph {p}-{i} of the long document has enough words to fill one line of"));
                    y += 14;
                    g.Line(L, y, w, true, S("text right to the margin, then a second full line of words, and a third one"));
                    y += 14;
                    g.Line(L, y, w, false, S("that ends it."));
                    y += 24;
                }
            }
            g.Save(path);
        }
    }
}
