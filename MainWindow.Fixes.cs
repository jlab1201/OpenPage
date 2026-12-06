using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using OpenPage.Dialogs;
using OpenPage.Document;
using WP = DocumentFormat.OpenXml.Packaging;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace OpenPage;

/*
 * Post-1.0 user-reported fixes and their self-test steps.
 *  - Tables inserted in a list item or a table cell were made as wide as the whole text column, so they ran past the
 *    right margin (or the cell) and their right border was cut off. Formatting.InsertTable, Convert Text to Table,
 *    AutoFit Window and Insert Columns now use TableOps.AvailableWidth (text width minus list/section indents, or the
 *    cell's content width). Top-level tables: border box from the left margin to the right margin (exactly the text
 *    width; the cell borders are drawn inside the columns, so nothing is clipped; MainWindow.TableMove.cs), saved full
 *    width (gridCol/tcW sum = the text width, rounded cumulatively to whole twips, like Word) and reopened identical.
 *  - Color-bar ribbon icons (Text Highlight Color, Font Color, Table Design › Shading, Pen Color): the color bar is the
 *    Grid's first child in its own row below the glyph, so the glyph is never covered (it was drawn over the
 *    highlighter's tip and the bucket).
 *  - Vertical ruler: shows the page in view (MainWindow.Pages.cs RulerPageIndex): the caret's (or edited header/footer's)
 *    page while visible, else the page at the viewport's centre; it used to follow the caret's page only, so after
 *    scrolling away from it the ruler showed a page outside the viewport (an empty strip).
 */
public partial class MainWindow
{
    /// <summary>Text width of an editor for new tables: the page's, or a narrower header/footer/note/comment box's.</summary>
    private double TextWidthOf(RichTextBox box)
    {
        if (box == Editor || box?.Document == null || !(box.ActualWidth > 0)) return _page.ContentWidth;
        var inner = box.ActualWidth - box.Padding.Left - box.Padding.Right - box.BorderThickness.Left - box.BorderThickness.Right
                    - box.Document.PagePadding.Left - box.Document.PagePadding.Right;
        return double.IsNaN(inner) ? _page.ContentWidth : Math.Max(48, Math.Min(_page.ContentWidth, inner));
    }

    partial void SelfTestFixes(Action<string, Func<bool>> step, string folder)
    {
        void Pump() => Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
        var tests = System.IO.Path.GetFullPath(System.IO.Path.Combine(folder, ".."));
        var report = new StringBuilder();
        var root = (FrameworkElement)Content;

        RenderTargetBitmap RenderRoot(double scale)
        {
            root.UpdateLayout();
            var bmp = new RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth * scale), (int)Math.Ceiling(root.ActualHeight * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
            bmp.Render(root);
            return bmp;
        }

        // ---- Tables: rendered border edges vs the margins ----
        // Left/right edge (Editor coordinates) of the dark border pixels across the table's first row, scanning outward
        // from the margins (right: from well past the right margin inward, so anything past it is found).
        (double Left, double Right) TableEdges(Table t)
        {
            UpdateLayout();
            var first = t.RowGroups[0].Rows[0].Cells[0];
            var r = first.ContentStart.GetInsertionPosition(LogicalDirection.Forward).GetCharacterRect(LogicalDirection.Forward);
            var yEditor = r.Top + r.Height / 2;
            var at = Editor.TranslatePoint(new Point(_page.Margins.Left, yEditor), DocScroller);
            DocScroller.ScrollToVerticalOffset(DocScroller.VerticalOffset + at.Y - 100);
            DocScroller.ScrollToHorizontalOffset(DocScroller.HorizontalOffset + at.X - 60);
            var bmp = RenderRoot(1);
            int w = bmp.PixelWidth;
            var y = (int)Editor.TranslatePoint(new Point(0, yEditor), root).Y;
            var row = new byte[w * 4];
            bmp.CopyPixels(new Int32Rect(0, y, w, 1), row, w * 4, 0);
            bool Dark(int x) => x >= 0 && x < w && row[x * 4] + row[x * 4 + 1] + row[x * 4 + 2] < 3 * 110 && row[x * 4 + 3] > 200;
            double marginL = Editor.TranslatePoint(new Point(_page.Margins.Left, yEditor), root).X;
            double marginR = Editor.TranslatePoint(new Point(_page.Margins.Left + _page.ContentWidth, yEditor), root).X;
            int span = (int)(30 * _zoom), right = -1, left = -1;
            for (int x = (int)marginR + 10 * span; x >= (int)marginR - span; x--) if (Dark(x)) { right = x + 1; break; }
            for (int x = (int)marginL - span; x <= (int)marginL + 10 * span; x++) if (Dark(x)) { left = x; break; }
            double ToEditor(int px) => root.TranslatePoint(new Point(px, y), Editor).X;
            return (left < 0 ? double.NaN : ToEditor(left), right < 0 ? double.NaN : ToEditor(right));
        }
        double MarginR() => _page.Margins.Left + _page.ContentWidth;
        bool Inside(double l, double r, bool atLeftMargin) =>
            r <= MarginR() + 0.5 / _zoom + 0.01 && r >= MarginR() - 3 && (!atLeftMargin || Math.Abs(l - _page.Margins.Left) <= 1.0);
        void NewDocWithText()
        {
            NewDocument(force: true);
            Editor.Selection.Text = "Before";
            Editor.CaretPosition = Editor.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
        }
        Table CaretTable() => DocHelpers.FindAncestor<Table>(Editor.CaretPosition.Paragraph);

        var setups = new (string Name, double Width, double Height, Thickness Margins)[]
        {
            ("Letter", 816, 1056, new Thickness(96)),
            ("A4", 793.7, 1122.5, new Thickness(96)),
            ("Letter landscape", 1056, 816, new Thickness(96)),
            ("custom margins", 816, 1056, new Thickness(54, 72, 151.3, 72)),
        };
        bool gridOk = true, docxOk = true;
        foreach (var setup in setups)
            foreach (var zoom in new[] { 1.0, 1.5 })
                foreach (var cols in new[] { 1, 3, 5, 10 })
                {
                    NewDocWithText();
                    SetPage(p => { p.Width = setup.Width; p.Height = setup.Height; p.Margins = setup.Margins; });
                    SetZoom(zoom);
                    Formatting.InsertTable(Editor, 2, cols, TextWidthOf(Editor)); // the grid picker's call
                    Pump();
                    var (l, r) = TableEdges(CaretTable());
                    var ok = Inside(l, r, true);
                    gridOk &= ok;
                    report.AppendLine($"{(ok ? "ok " : "BAD")} grid picker, {setup.Name}, zoom {zoom}, {cols} cols: left {l:0.##} (margin {_page.Margins.Left:0.##}) right {r:0.##} (margin {MarginR():0.##})");
                    if (zoom != 1.0 || cols == 1) continue;
                    // Saved like Word: gridCol and each row's tcW sum to the text width; reopens with the same widths.
                    var path = System.IO.Path.Combine(folder, $"fix_table_{setup.Name.Replace(' ', '_')}_{cols}.docx");
                    var before = CaretTable().Columns.Select(c => c.Width.Value).ToList();
                    FileFormats.Save(Editor.Document, _page, path, _sourcePackage, _sections, _review);
                    var textTwips = Units.PxToTwips(_page.ContentWidth);
                    using (var pkg = WP.WordprocessingDocument.Open(path, false))
                    {
                        var tbl = pkg.MainDocumentPart.Document.Body.Elements<W.Table>().First();
                        var grid = tbl.GetFirstChild<W.TableGrid>().Elements<W.GridColumn>().Sum(g => int.Parse(g.Width.Value));
                        var rowsOk = tbl.Elements<W.TableRow>().All(tr => tr.Elements<W.TableCell>().Sum(tc => int.Parse(tc.TableCellProperties.TableCellWidth.Width.Value)) == textTwips);
                        var tblW = tbl.GetFirstChild<W.TableProperties>()?.TableWidth;
                        var wOk = tblW == null || tblW.Type?.Value == W.TableWidthUnitValues.Auto || tblW.Type?.Value == W.TableWidthUnitValues.Dxa && int.Parse(tblW.Width.Value) == textTwips;
                        var ok2 = grid == textTwips && rowsOk && wOk;
                        docxOk &= ok2;
                        report.AppendLine($"{(ok2 ? "ok " : "BAD")} saved {setup.Name} {cols} cols: gridCol sum {grid}, text width {textTwips}, tcW rows {rowsOk}, tblW {tblW?.Type?.Value}");
                    }
                    var back = FileFormats.Load(path);
                    var after = back.Doc.Blocks.OfType<Table>().First().Columns.Select(c => c.Width.Value).ToList();
                    var same = after.Count == before.Count && after.Zip(before).All(p => Math.Abs(p.First - p.Second) < 0.1);
                    docxOk &= same;
                    if (!same) report.AppendLine($"BAD reopened widths {string.Join(",", after.Select(a => a.ToString("0.##")))} vs {string.Join(",", before.Select(a => a.ToString("0.##")))}");
                }
        SetZoom(1);
        step("fixes: inserted tables end at the right margin (Letter/A4/landscape/custom margins, 1/3/5/10 columns, 100%/150%)", () => gridOk);
        step("fixes: saved tables: gridCol and tcW sum to the text width (as Word writes); reopen with the same widths", () => docxOk);

        // Insert Table dialog (its rows/columns into the same call), then AutoFit Window.
        step("fixes: Insert Table dialog table and AutoFit Window stay inside the margins", () =>
        {
            NewDocWithText();
            SetPage(p => { p.Width = 793.7; p.Height = 1122.5; p.Margins = new Thickness(72, 96, 120, 96); });
            var dlg = new InsertTableDialog();
            Formatting.InsertTable(Editor, dlg.Rows, dlg.Columns, TextWidthOf(Editor));
            Pump();
            var (l1, r1) = TableEdges(CaretTable());
            TableOps.AutoFit(Editor, TableOps.AutoFitMode.Window);
            Pump();
            var (l2, r2) = TableEdges(CaretTable());
            report.AppendLine($"dialog: {l1:0.##}..{r1:0.##}, AutoFit Window: {l2:0.##}..{r2:0.##} (margins {_page.Margins.Left:0.##}..{MarginR():0.##})");
            return CaretTable().Columns.Count == 5 && Inside(l1, r1, true) && Inside(l2, r2, true);
        });

        // Where the user hit it: a table inserted in a bulleted list item ran past the right margin; in a cell, past the cell.
        step("fixes: table inserted in a list item fits between the list indent and the right margin", () =>
        {
            NewDocWithText();
            Bullets_Click(null, null);
            Formatting.InsertTable(Editor, 2, 3, TextWidthOf(Editor));
            Pump();
            var t = CaretTable();
            var (l, r) = TableEdges(t);
            report.AppendLine($"list: {l:0.##}..{r:0.##}");
            return t.Parent is ListItem && l > _page.Margins.Left + 10 && r <= MarginR() + 0.5 && r >= MarginR() - 3;
        });
        step("fixes: nested table inserted in a cell fits the cell", () =>
        {
            NewDocWithText();
            Formatting.InsertTable(Editor, 1, 2, TextWidthOf(Editor));
            Pump();
            var outer = CaretTable();
            var cell = DocHelpers.FindAncestor<TableCell>(Editor.CaretPosition.Paragraph);
            Formatting.InsertTable(Editor, 2, 3, TextWidthOf(Editor));
            Pump();
            var inner = CaretTable();
            var room = outer.Columns[0].Width.Value - cell.Padding.Left - cell.Padding.Right - cell.BorderThickness.Left - cell.BorderThickness.Right;
            var used = inner.Columns.Sum(c => c.Width.Value);
            report.AppendLine($"nested: {used:0.##} in a cell with {room:0.##}");
            return inner != outer && used <= room && used >= room - 3;
        });
        step("fixes: Convert Text to Table in a list item fits inside the right margin", () =>
        {
            NewDocWithText();
            Editor.Selection.Text = "a\tb\tc";
            Bullets_Click(null, null);
            var p = Editor.CaretPosition.Paragraph;
            Editor.Selection.Select(p.ContentStart, p.ContentEnd);
            var t = TableOps.ConvertTextToTable(Editor, "\t");
            Pump();
            var (l, r) = TableEdges(t);
            report.AppendLine($"convert in list: {l:0.##}..{r:0.##}");
            return t != null && r <= MarginR() + 0.5 && r >= MarginR() - 3;
        });

        // ---- Color-bar icons: bar beneath the glyph, in its own row ----
        var icons = new (string Name, Grid Icon, Rectangle Bar)[]
        {
            ("highlight", HighlightIcon, HighlightSwatch), ("fontcolor", FontColorIcon, FontColorSwatch),
            ("shading", TableShadingIcon, TableShadingSwatch), ("pencolor", PenColorIcon, PenColorSwatch),
        };
        NewDocument(force: true);
        Formatting.InsertTable(Editor, 2, 2, TextWidthOf(Editor));
        Pump();
        step("fixes: color-bar icons draw the bar first and below the glyph's ink", () =>
        {
            var ok = true;
            foreach (var (name, icon, bar) in icons)
            {
                Ribbon.SelectedItem = name is "shading" or "pencolor" ? TableDesignTab : Ribbon.Items[0];
                UpdateLayout();
                var barTop = bar.TranslatePoint(new Point(), icon).Y;
                var first = icon.Children.IndexOf(bar) == 0;
                var inkBottom = icon.Children.OfType<System.Windows.Shapes.Path>().Max(p =>
                {
                    var pen = p.Stroke != null ? new Pen(p.Stroke, p.StrokeThickness) : null;
                    var b = p.RenderedGeometry.GetRenderBounds(pen);
                    return p.TranslatePoint(new Point(0, b.Bottom), icon).Y;
                });
                var textGlyph = icon.Children.OfType<TextBlock>().Any(); // font glyphs have unknown ink bounds
                report.AppendLine($"icon {name}: bar first {first}, bar top {barTop:0.##}, glyph ink bottom {inkBottom:0.##}");
                ok &= first && !textGlyph && inkBottom <= barTop + 0.01 && bar.ActualHeight >= 3;
            }
            return ok;
        });
        step("fixes: icon screenshots at 100% and 150% (tests/out/fix_icons_*.png)", () =>
        {
            foreach (var scale in new[] { 1.0, 1.5 })
                foreach (var (tab, names) in new[] { (Ribbon.Items[0], new[] { "highlight", "fontcolor" }), ((object)TableDesignTab, new[] { "shading", "pencolor" }) })
                {
                    Ribbon.SelectedItem = tab;
                    var bmp = RenderRoot(scale);
                    foreach (var (name, icon, _) in icons.Where(i => names.Contains(i.Name)))
                    {
                        FrameworkElement button = icon;
                        for (DependencyObject d = icon; d != null; d = VisualTreeHelper.GetParent(d))
                            if (d is Button b) { button = b; break; }
                        var pos = button.TranslatePoint(new Point(-4, -4), root);
                        var rect = new Int32Rect((int)(pos.X * scale), (int)(pos.Y * scale), (int)((button.ActualWidth + 8) * scale), (int)((button.ActualHeight + 8) * scale));
                        var enc = new PngBitmapEncoder();
                        enc.Frames.Add(BitmapFrame.Create(new CroppedBitmap(bmp, rect)));
                        using var fs = File.Create(System.IO.Path.Combine(folder, $"fix_icons_{name}_{scale * 100}.png"));
                        enc.Save(fs);
                    }
                }
            Ribbon.SelectedItem = Ribbon.Items[0];
            return true;
        });

        // ---- Vertical ruler: the page in view ----
        OpenFile(System.IO.Path.Combine(tests, "large.docx"));
        RulerCheck.IsChecked = true;
        RepaginateNow(true);
        bool RulerOn(int page, string what)
        {
            Pump();
            var expect = Editor.TranslatePoint(new Point(0, _pages[page].Top), VRuler).Y;
            var bottom = Editor.TranslatePoint(new Point(0, _pages[page].Top + _pages[page].Height), VRuler).Y;
            var ok = Math.Abs(VRuler.Origin - expect) < 1 && Math.Abs(VRuler.PageLength - _pages[page].Height) < 0.5 && Math.Abs(VRuler.Scale - _zoom) < 1e-6
                     && bottom > 0 && expect < VRuler.ActualHeight;
            report.AppendLine($"{(ok ? "ok " : "BAD")} ruler {what}: page {page + 1}, origin {VRuler.Origin:0.#} expected {expect:0.#}");
            return ok;
        }
        void ScrollToPage(int page)
        {
            UpdateLayout();
            var y = Editor.TranslatePoint(new Point(0, _pages[page].Top + _pages[page].Height / 2), DocScroller).Y;
            DocScroller.ScrollToVerticalOffset(DocScroller.VerticalOffset + y - DocScroller.ViewportHeight / 2);
        }
        step("fixes: vertical ruler follows the caret's page (2, 5, last)", () =>
        {
            var ok = _pages.Count >= 6;
            foreach (var n in new[] { 2, 5, _pages.Count }) { GoToPageNumber(n); ok &= RulerOn(n - 1, "caret"); }
            return ok;
        });
        step("fixes: vertical ruler shows the scrolled-to page when the caret's page is out of view", () =>
        {
            GoToPageNumber(1);
            ScrollToPage(4);
            var ok = RulerOn(4, "scrolled, caret on page 1");
            ScrollToPage(0);
            return ok & RulerOn(0, "scrolled back");
        });
        step("fixes: vertical ruler at 150% zoom (caret page, then scrolled)", () =>
        {
            SetZoom(1.5);
            GoToPageNumber(3);
            var ok = RulerOn(2, "150% caret");
            ScrollToPage(5);
            ok &= RulerOn(5, "150% scrolled");
            SetZoom(1);
            return ok;
        });
        step("fixes: vertical ruler in header/footer editing shows the edited page", () =>
        {
            GoToPageNumber(1);
            BeginHeaderFooterEdit(3, HeaderFooterKind.Header);
            var ok = IsEditingHeaderFooter && RulerOn(3, "header page 4");
            EndHeaderFooterEdit();
            return ok;
        });

        File.WriteAllText(System.IO.Path.Combine(folder, "fixes.txt"), report.ToString());
        NewDocument(force: true);
    }
}
