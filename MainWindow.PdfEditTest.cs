using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using OpenPage.Dialogs;
using OpenPage.Document;
using OpenPage.Document.PdfEdit;
using PdfSharpReader = PdfSharp.Pdf.IO.PdfReader;

namespace OpenPage;

/*
 * Self-test of "Edit as PDF" (MainWindow.PdfEdit.cs, Document/PdfEdit/, Controls/PdfEditView.cs). OPENPAGE_SELFTEST_ONLY=pdfedit
 * runs only these steps. Test PDFs are generated with PDFsharp into tests/out/pdfedit_*.pdf: text in embedded fonts and in
 * the standard (non-embedded) Helvetica, a TJ with kerning, private-use (undecodable) text, a vector drawing, an image, a
 * ruled table, three pages, and an encrypted file. Edits are made through the same calls the UI uses (the document model and
 * the view), saved, and checked with PdfPig and PDFsharp: new text present, old text gone, unedited text in place
 * (±0.5 pt), paths and images unchanged, unedited pages' content streams byte-identical, graphics pixels unchanged.
 * Results and timings: tests/out/pdfedit.txt.
 */
public partial class MainWindow
{
    partial void SelfTestPdfEdit(Action<string, Func<bool>> step, string folder)
    {
        string F(string name) => Path.Combine(folder, name);
        var log = new StringBuilder();
        void Log(string s) { log.AppendLine(s); try { File.WriteAllText(F("pdfedit.txt"), log.ToString()); } catch (Exception) { } }

        bool Until(Func<bool> condition, int timeoutMs = 20000)
        {
            var sw = Stopwatch.StartNew();
            while (!condition())
            {
                if (sw.ElapsedMilliseconds > timeoutMs) return false;
                var frame = new DispatcherFrame();
                var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(15) };
                timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
                timer.Start();
                Dispatcher.PushFrame(frame);
            }
            return true;
        }
        bool AllText() => _pdfEdit != null && Until(() => Enumerable.Range(0, _pdfEdit.PageCount).All(p => _pdfEdit.HasText(p)));
        PdfTextBlock Block(int page, string start) => _pdfEdit?.Text[page]?.Blocks.FirstOrDefault(b => b.Content.Text.StartsWith(start));
        int Id(int page, string start) => Block(page, start)?.Id ?? -1;

        try { PdfEditTestFiles.Generate(folder); }
        catch (Exception ex) { step($"pdf edit: generate test PDFs - {ex.GetType().Name}: {ex.Message}", () => false); return; }
        step("pdf edit: test PDFs generated", () => new[] { "main", "encrypted" }.All(n => File.Exists(F($"pdfedit_{n}.pdf")) && new FileInfo(F($"pdfedit_{n}.pdf")).Length > 500));
        var original = F("pdfedit_main.pdf");
        var work = F("pdfedit_work.pdf");
        File.Copy(original, work, true);
        foreach (var leftover in Directory.GetFiles(folder, "~pdfedit_work.*.tmp")) File.Delete(leftover);

        // ---- Windows' renderer ----
        step("pdf edit: Windows.Data.Pdf renders a page to a non-blank bitmap of the right size", () =>
        {
            var sw = Stopwatch.StartNew();
            using var win = WinPdfDocument.Load(File.ReadAllBytes(original));
            var size = win.PageSize(0);
            var bmp = win.Render(0, 1224, 1584);
            var pixels = Pixels(bmp);
            int ink = 0;
            for (int i = 0; i < pixels.Length; i += 4) if (pixels[i] < 200 || pixels[i + 1] < 200 || pixels[i + 2] < 200) ink++;
            Log($"render: {win.PageCount} pages, page 1 {size.Width}x{size.Height} DIP, {bmp.PixelWidth}x{bmp.PixelHeight} px, {ink} ink pixels, {sw.ElapsedMilliseconds} ms");
            return WinPdfDocument.IsAvailable && win.PageCount == 3 && Math.Abs(size.Width - 816) < 0.5 && Math.Abs(size.Height - 1056) < 0.5
                   && bmp.PixelWidth == 1224 && bmp.PixelHeight == 1584 && ink > 2000;
        });

        // ---- the choice dialog and the remembered choice ----
        step("pdf edit: choice dialog defaults to Edit as PDF; \"remember my choice\" persists; Options resets it", () =>
        {
            var dlg = new PdfOpenChoiceDialog("x.pdf");
            bool defaults = dlg.Choice == PdfOpenMode.Edit && !dlg.RememberChoice;
            dlg.Choice = PdfOpenMode.Convert;
            dlg.RememberChoice = true;
            bool changed = dlg.Choice == PdfOpenMode.Convert && dlg.RememberChoice;
            RememberPdfOpenMode(PdfOpenMode.Edit);
            var json = System.Text.Json.JsonSerializer.Serialize(_settings);
            var back = System.Text.Json.JsonSerializer.Deserialize<Services.AppSettings>(json);
            bool remembered = _settings.PdfOpenMode == "edit" && back.PdfOpenMode == "edit" && RememberedPdfOpenMode == PdfOpenMode.Edit
                              && CreateOptionsDialog("General").Model.PdfOpenMode == "edit";
            var m = CreateOptionsDialog("General").Model;
            m.PdfOpenMode = "ask";
            ApplyOptions(m);
            return defaults && changed && remembered && _settings.PdfOpenMode == "ask" && RememberedPdfOpenMode == null && new Services.AppSettings().PdfOpenMode == "ask";
        });

        // ---- open in PDF mode ----
        TestPdfOpenMode = PdfOpenMode.Edit;
        var swOpen = Stopwatch.StartNew();
        step("pdf edit: a PDF opens as a PDF (PDF tab, page view, title with .pdf, Page X of Y)", () =>
        {
            OpenFile(work);
            Log($"open pdfedit_work.pdf: {swOpen.ElapsedMilliseconds} ms");
            var home = Ribbon.Items.Cast<TabItem>().First(t => t.Header as string == "Home");
            return IsPdfEditMode && !IsFromPdf && _path == work && Title == "pdfedit_work.pdf - OpenPage" && PdfTab.Visibility == Visibility.Visible
                   && Ribbon.SelectedItem == PdfTab && home.Visibility == Visibility.Collapsed && PdfView.Visibility == Visibility.Visible
                   && DocPanel.Visibility == Visibility.Collapsed && PageStatus.Text == "Page 1 of 3" && WordStatus.Visibility == Visibility.Collapsed
                   && InfoBar.Visibility == Visibility.Visible && InfoText.Text.Contains("Editing as PDF") && !_dirty;
        });
        step("pdf edit: the text of every page is found in the background", () => { var ok = AllText(); Log($"text of 3 pages: {swOpen.ElapsedMilliseconds} ms"); return ok; });
        step("pdf edit: first page renders in the view", () => Until(() => PdfView.IsLoaded) && Until(() => FirstPageShown()));

        // ---- blocks ----
        step("pdf edit: blocks found with their text, bounds and fonts", () =>
        {
            var t = _pdfEdit.Text[0];
            foreach (var b in t.Blocks) Log($"  block #{b.Id} {(b.Editable ? "" : "LOCKED ")}{b.Align} L{b.Lines.Count} {b.Content.FirstStyle.Family} {b.Content.FirstStyle.Size} {b.Bounds:F1} | {b.Content.Text} {b.Reason}");
            var heading = Block(0, "Edit Test Document");
            var para = Block(0, "This paragraph is replaced");
            var fox = Block(0, "The quick brown fox");
            var std = Block(0, "Standard font text");
            var kern = Block(0, "Kerning test line.");
            var cell = Block(0, "Cell A1");
            return heading is { Editable: true } && heading.Content.FirstStyle is { Family: "Arial", Size: 18, Bold: false }
                   && Math.Abs(heading.Lines[0].Baseline - (792 - 72)) < 0.6 && Math.Abs(heading.Left - 72) < 0.6
                   && para is { Editable: true } && para.Lines.Count == 3 && para.Content.Text.Contains("so they are detected as one paragraph.")
                   && para.Content.FirstStyle.Family == "Times New Roman" && Math.Abs(para.Pitch - 14) < 0.3
                   && fox is { Editable: true, Lines.Count: 1 } && fox.Content.Text == "The quick brown fox jumps over the lazy dog."
                   && std is { Editable: true } && std.Content.FirstStyle.Family == "Arial" && std.Content.Text == "Standard font text here."
                   && kern is { Editable: true } && cell is { Editable: true } && cell.Content.Text == "Cell A1"
                   && Block(0, "Cell B1") != null && Block(0, "Cell A2") != null && t.GlyphCount > 200;
        });
        step("pdf edit: undecodable (private-use) text is locked with \"can't be edited\"", () =>
        {
            var locked = _pdfEdit.Text[0].Blocks.FirstOrDefault(b => !b.Editable);
            if (locked == null) return false;
            PdfView.BeginEdit(locked.Id);
            return locked.Reason?.Contains("private-use") == true && !PdfView.IsEditing && !_pdfEdit.IsEditable(locked.Id);
        });

        // ---- edits ----
        HashSet<int> removedPage0 = null;
        int foxId = Id(0, "The quick brown fox"), paraId = Id(0, "This paragraph is replaced"), deleteId = Id(0, "Delete me please."),
            moveId = Id(0, "Move me."), stdId = Id(0, "Standard font text"), headingId = Id(0, "Edit Test Document");
        int editSteps = 0;
        step("pdf edit: edit one word in the middle of a line", () =>
        {
            var c = _pdfEdit.Content(foxId);
            int at = c.Text.IndexOf("brown");
            var ok = _pdfEdit.Apply("Typing", _pdfEdit.Edit(foxId) with { Content = c.Replace(at, 5, "red") });
            editSteps++;
            var layout = _pdfEdit.Layout(foxId);
            return ok && _pdfEdit.Content(foxId).Text == "The quick red fox jumps over the lazy dog." && layout.Lines.Count == 1 && layout.Removed.Count > 30
                   && _dirty && Title.Contains("•");
        });
        step("pdf edit: replace a whole paragraph block (reflows within its width)", () =>
        {
            var style = _pdfEdit.Content(paraId).FirstStyle;
            var text = "A completely new paragraph replaces the old one, long enough to wrap onto a second line inside the same block width.";
            var ok = _pdfEdit.Apply("Typing", _pdfEdit.Edit(paraId) with { Content = TextContent.Plain(text, style) });
            editSteps++;
            var layout = _pdfEdit.Layout(paraId);
            var block = _pdfEdit.Block(paraId);
            Log($"  paragraph: {layout.Lines.Count} lines drawn, widths {string.Join(", ", layout.Lines.Select(l => (l.Right - l.Left).ToString("F1")))} (block {block.WrapWidth:F1})");
            return ok && layout.Lines.Count >= 2 && layout.Kept.Count == 0 && layout.Lines.All(l => l.Right - l.Left <= block.WrapWidth + 1)
                   && Math.Abs(layout.Lines[0].Baseline - block.Lines[0].Baseline) < 0.01 && Math.Abs(layout.Lines[0].Baseline - layout.Lines[1].Baseline - 14) < 0.5;
        });
        step("pdf edit: delete a block", () =>
        {
            PdfView.Select(deleteId);
            var ok = PdfView.DeleteSelected();
            editSteps++;
            return ok && _pdfEdit.IsDeleted(deleteId) && _pdfEdit.Bounds(deleteId).IsEmpty && PdfView.SelectedBlock < 0;
        });
        step("pdf edit: add a text box (page 2)", () =>
        {
            var box = _pdfEdit.NewTextBox(1, 72, 600, TextContent.Plain("Added text box", new RunStyle("Arial", 14, true, false, Colors.DarkGreen)));
            var ok = _pdfEdit.Apply("Add Text", box);
            editSteps++;
            return ok && _pdfEdit.BlockIds(1).Contains(box.Id) && _pdfEdit.Layout(box.Id).Lines.Count == 1;
        });
        step("pdf edit: move a block (drag)", () =>
        {
            PdfView.MoveBlock(moveId, 20, -30);
            editSteps++;
            var st = _pdfEdit.State(moveId);
            return st is { Dx: 20, Dy: -30 } && Math.Abs(_pdfEdit.Bounds(moveId).Left - (_pdfEdit.Block(moveId).Left + 20)) < 1;
        });
        step("pdf edit: in-place editor (standard font text) commits as one step", () =>
        {
            PdfView.BeginEdit(stdId);
            if (!PdfView.IsEditing || !Until(() => PdfView.Editor.IsLoaded)) return false;
            var editor = PdfView.Editor;
            var fontOk = editor.Document.Blocks.FirstBlock is Paragraph p && p.Inlines.FirstInline is Run r && r.FontFamily.Source == "Arial" && Math.Abs(r.FontSize - 16) < 0.01;
            var range = new TextRange(editor.Document.ContentStart, editor.Document.ContentEnd);
            editor.Selection.Select(range.Start, range.End);
            editor.Selection.Text = "Standard font edited.";
            SaveWindowShot(F("pdfedit_editing.png"));
            PdfView.EndEdit(commit: true);
            editSteps++;
            return fontOk && !PdfView.IsEditing && _pdfEdit.Content(stdId).Text == "Standard font edited." && _pdfEdit.Content(stdId).FirstStyle.Family == "Arial";
        });
        step("pdf edit: ribbon formatting of the selected block (colour, bold)", () =>
        {
            PdfView.Select(headingId);
            PdfSetColor(Color.FromRgb(0, 0x40, 0xC0));
            PdfToggleBold();
            editSteps += 2;
            var s = _pdfEdit.Content(headingId).FirstStyle;
            return s.Color == Color.FromRgb(0, 0x40, 0xC0) && s.Bold && PdfBoldButton.IsChecked == true;
        });
        step("pdf edit: find and replace (Replace edits the block)", () =>
        {
            PdfView.ShowFind(true);
            var found = PdfView.FindAll("fox", false).Count;
            PdfView.FindText = "jumps";
            PdfView.ReplaceText = "leaps";
            var replaced = PdfView.ReplaceAll();
            editSteps++;
            PdfView.HideFind();
            return found == 1 && replaced == 1 && _pdfEdit.Content(foxId).Text == "The quick red fox leaps over the lazy dog."
                   && PdfView.FindAll("Cell", true).Count == 4;
        });
        step("pdf edit: undo / redo restore every state", () =>
        {
            var before = Snapshot();
            for (int i = 0; i < editSteps; i++) _pdfEdit.Undo();
            bool clean = !_pdfEdit.IsDirty && !_dirty && !Title.Contains("•") && _pdfEdit.Content(foxId).Text.Contains("brown") && !_pdfEdit.IsDeleted(deleteId)
                         && _pdfEdit.State(moveId) == null && !_pdfEdit.CanUndo;
            for (int i = 0; i < editSteps; i++) _pdfEdit.Redo();
            Log($"  undo/redo: {editSteps} steps");
            return clean && Snapshot() == before && _pdfEdit.IsDirty && _dirty;
        });
        step("pdf edit: the page preview (edited one-page PDF) renders", () =>
        {
            int version = _pdfEdit.Versions[0];
            bool arrived = false;
            void OnRendered(int p, int v) { if (p == 0 && v == version) arrived = true; }
            PdfView.RenderedPage += OnRendered;
            PdfView.ScrollToPage(0, Rect.Empty);
            PdfView.Refresh();
            var ok = Until(() => arrived);
            PdfView.RenderedPage -= OnRendered;
            SaveWindowShot(F("pdfedit_view.png"));
            return ok;
        });
        step("pdf edit: print paginator gives the edited pages", () =>
        {
            var paginator = CreatePaginator();
            var page = paginator.GetPage(0);
            return paginator.PageCount == 3 && Math.Abs(page.Size.Width - 816) < 1 && _pdfEdit != null;
        });

        // ---- save ----
        step("pdf edit: Save (Ctrl+S) writes over the PDF and reloads it", () =>
        {
            removedPage0 = _pdfEdit.EditsFor(0).Removed;
            var sw = Stopwatch.StartNew();
            var ok = Save();
            Log($"save: {sw.ElapsedMilliseconds} ms, warning: {LastPdfSaveWarning ?? "none"}");
            return ok && IsPdfEditMode && !_dirty && !_pdfEdit.IsDirty && !_pdfEdit.CanUndo && Title == "pdfedit_work.pdf - OpenPage"
                   && !File.Exists(work + ".bak") && Directory.GetFiles(folder, "~pdfedit_work.*.tmp").Length == 0 && AllText()
                   && Block(0, "The quick red fox leaps") is { Editable: true };
        });
        step("pdf edit: saved PDF has the new text and not the old (PdfPig)", () =>
        {
            using var pdf = UglyToad.PdfPig.PdfDocument.Open(work);
            var t1 = pdf.GetPage(1).Text;
            var t2 = pdf.GetPage(2).Text;
            Log($"  saved page 1 text: {t1}");
            return Norm(t1).Contains("redfox") && Norm(t1).Contains("leapsover") && Norm(t1).Contains("Acompletelynewparagraph") && Norm(t1).Contains("Standardfontedited")
                   && Norm(t2).Contains("Addedtextbox") && !t1.Contains("brown") && !t1.Contains("jumps") && !Norm(t1).Contains("Deleteme")
                   && !Norm(t1).Contains("Thisparagraphisreplaced") && !Norm(t1).Contains("texthere") && Norm(t1).Contains("Kerningtestline")
                   && Norm(t1).Contains("CellA1") && Norm(pdf.GetPage(3).Text).Contains("Thirdpagestaysuntouched");
        });
        step("pdf edit: unedited text keeps its position (±0.5 pt); the moved block moved", () =>
        {
            using var before = UglyToad.PdfPig.PdfDocument.Open(original);
            using var after = UglyToad.PdfPig.PdfDocument.Open(work);
            var b = before.GetPage(1).Letters;
            var a = after.GetPage(1).Letters.ToList();
            int checkedCount = 0, moved = 0;
            for (int i = 0; i < b.Count; i++)
            {
                if (removedPage0.Contains(i) || string.IsNullOrWhiteSpace(b[i].Value)) continue;
                checkedCount++;
                var l = b[i];
                if (!a.Any(x => x.Value == l.Value && Math.Abs(x.StartBaseLine.X - l.StartBaseLine.X) <= 0.5 && Math.Abs(x.StartBaseLine.Y - l.StartBaseLine.Y) <= 0.5))
                {
                    moved++;
                    if (moved <= 5) Log($"  moved: '{l.Value}' at {l.StartBaseLine}");
                }
            }
            var m0 = b.First(l => l.Value == "M" && l.FontName.Contains("Arial") && Math.Abs(l.StartBaseLine.Y - (792 - 230)) < 1);
            bool movedBlock = a.Any(x => x.Value == "M" && Math.Abs(x.StartBaseLine.X - (m0.StartBaseLine.X + 20)) < 1 && Math.Abs(x.StartBaseLine.Y - (m0.StartBaseLine.Y - 30)) < 1);
            Log($"  unedited letters checked: {checkedCount}, moved: {moved}; moved block in place: {movedBlock}");
            return checkedCount > 30 && moved == 0 && movedBlock;
        });
        step("pdf edit: graphics unchanged (paths' geometry and count, image count and bytes)", () =>
        {
            using var before = UglyToad.PdfPig.PdfDocument.Open(original);
            using var after = UglyToad.PdfPig.PdfDocument.Open(work);
            var pb = before.GetPage(1);
            var pa = after.GetPage(1);
            string Paths(UglyToad.PdfPig.Content.Page p) => string.Join(";", p.Paths.Select(x => $"{x.IsFilled}{x.IsStroked}:{x.GetBoundingRectangle()}"));
            var ib = pb.GetImages().ToList();
            var ia = pa.GetImages().ToList();
            bool images = ib.Count == 1 && ia.Count == ib.Count && ib.Zip(ia).All(z => z.First.RawBytes.ToArray().SequenceEqual(z.Second.RawBytes.ToArray()) && z.First.Bounds.ToString() == z.Second.Bounds.ToString());
            Log($"  paths before {pb.Paths.Count} after {pa.Paths.Count}; images {ib.Count}/{ia.Count}");
            return pb.Paths.Count >= 8 && Paths(pb) == Paths(pa) && images;
        });
        step("pdf edit: unedited page's content stream is byte-identical", () =>
        {
            var before = PdfSharpReader.Open(original, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
            var after = PdfSharpReader.Open(work, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
            byte[] Raw(PdfPage p) => p.Contents.Elements.Select(e => (PdfTextScanner.Resolve(e) as PdfDictionary)?.Stream?.Value ?? Array.Empty<byte>()).SelectMany(x => x).ToArray();
            return PdfTextScanner.PageContent(before.Pages[2]).SequenceEqual(PdfTextScanner.PageContent(after.Pages[2])) && Raw(before.Pages[2]).SequenceEqual(Raw(after.Pages[2]))
                   && !PdfTextScanner.PageContent(before.Pages[0]).SequenceEqual(PdfTextScanner.PageContent(after.Pages[0]));
        });
        step("pdf edit: graphics region pixels identical before and after (Windows renderer)", () =>
        {
            using var before = WinPdfDocument.Load(File.ReadAllBytes(original));
            using var after = WinPdfDocument.Load(File.ReadAllBytes(work));
            var b = Pixels(before.Render(0, 1632, 2112));
            var a = Pixels(after.Render(0, 1632, 2112));
            double k = 96.0 / 72 * 2; // pixels per point at 2x
            int diff = 0, total = 0, maxDelta = 0;
            foreach (var (x0, y0, x1, y1) in new[] { PdfEditTestFiles.VectorArea, PdfEditTestFiles.ImageArea })
                for (int y = (int)(y0 * k); y < (int)(y1 * k); y++)
                    for (int x = (int)(x0 * k); x < (int)(x1 * k); x++)
                    {
                        int i = (y * 1632 + x) * 4;
                        int d = Math.Max(Math.Abs(a[i] - b[i]), Math.Max(Math.Abs(a[i + 1] - b[i + 1]), Math.Abs(a[i + 2] - b[i + 2])));
                        total++;
                        if (d > 0) diff++;
                        maxDelta = Math.Max(maxDelta, d);
                    }
            Log($"  pixel compare: {diff} of {total} pixels differ, max delta {maxDelta}");
            return total > 50000 && diff <= total / 1000 && maxDelta <= 16;
        });
        step("pdf edit: the saved file reopens (Windows renderer, PDFsharp, the app)", () =>
        {
            using var win = WinPdfDocument.Load(File.ReadAllBytes(work));
            var doc = PdfSharpReader.Open(work, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Modify);
            NewDocument(force: true);
            OpenFile(work);
            return win.PageCount == 3 && doc.PageCount == 3 && IsPdfEditMode && AllText() && Block(1, "Added text box") != null;
        });

        // ---- Save As PDF (a copy) ----
        step("pdf edit: Save As PDF writes a copy; the document stays", () =>
        {
            var copy = F("pdfedit_copy.pdf");
            if (File.Exists(copy)) File.Delete(copy);
            var id = Id(0, "Kerning test line.");
            _pdfEdit.Apply("Delete", _pdfEdit.Edit(id) with { Deleted = true });
            var ok = SaveTo(copy);
            using var pdf = UglyToad.PdfPig.PdfDocument.Open(copy);
            return ok && File.Exists(copy) && !Norm(pdf.GetPage(1).Text).Contains("Kerningtestline") && _path == work && _dirty && IsPdfEditMode;
        });

        // ---- switching ----
        step("pdf edit: Convert to Word Document (with the unsaved edit)", () =>
        {
            var ok = ConvertPdfModeToWord();
            var plain = DocHelpers.PlainText(Editor.Document);
            var home = Ribbon.Items.Cast<TabItem>().First(t => t.Header as string == "Home");
            return ok && !IsPdfEditMode && IsFromPdf && plain.Contains("The quick red fox leaps") && !plain.Contains("Kerning test line")
                   && PdfTab.Visibility == Visibility.Collapsed && home.Visibility == Visibility.Visible && DocPanel.Visibility == Visibility.Visible
                   && PdfView.Visibility == Visibility.Collapsed && WordStatus.Visibility == Visibility.Visible && Title.StartsWith("pdfedit_work - ");
        });
        step("pdf edit: Save As .docx from PDF mode converts and saves a Word document", () =>
        {
            NewDocument(force: true);
            OpenFile(work);
            if (!IsPdfEditMode) return false;
            var docx = F("pdfedit_convert.docx");
            if (File.Exists(docx)) File.Delete(docx);
            var ok = SaveTo(docx);
            return ok && File.Exists(docx) && !IsPdfEditMode && _path == docx && FileFormats.CanSave(_path)
                   && DocHelpers.PlainText(FileFormats.Load(docx).Doc).Contains("Added text box");
        });
        step("pdf edit: leaving PDF mode (New) restores the Word ribbon and editor", () =>
        {
            OpenFile(work);
            var was = IsPdfEditMode;
            NewDocument(force: true);
            var home = Ribbon.Items.Cast<TabItem>().First(t => t.Header as string == "Home");
            return was && !IsPdfEditMode && PdfTab.Visibility == Visibility.Collapsed && home.Visibility == Visibility.Visible && Ribbon.SelectedItem == home
                   && QatUndoButton.CommandTarget == Editor && NavPaneCheck.IsEnabled && Title == "Document1 - OpenPage";
        });

        // ---- encrypted ----
        step("pdf edit: encrypted PDF: open with the password, edit, save, reopen (still protected)", () =>
        {
            var enc = F("pdfedit_encrypted_work.pdf");
            File.Copy(F("pdfedit_encrypted.pdf"), enc, true);
            TestPdfPassword = PdfEditTestFiles.Password;
            var prompts = PdfPasswordPrompts;
            OpenFile(enc);
            if (!IsPdfEditMode || PdfPasswordPrompts != prompts + 1 || !AllText()) return false;
            var id = Id(0, "Secret paragraph");
            if (id < 0) return false;
            _pdfEdit.Apply("Typing", _pdfEdit.Edit(id) with { Content = _pdfEdit.Content(id).Replace(0, 6, "Edited") });
            var ok = Save();
            Log($"encrypted save warning: {LastPdfSaveWarning ?? "none"}");
            bool locked;
            try { using var _ = UglyToad.PdfPig.PdfDocument.Open(enc); locked = false; } catch (Exception) { locked = true; }
            using var pdf = UglyToad.PdfPig.PdfDocument.Open(enc, new UglyToad.PdfPig.ParsingOptions { Password = PdfEditTestFiles.Password });
            var text = Norm(pdf.GetPage(1).Text);
            bool winOk;
            // Save writes AES-256, which Windows' renderer can't open by itself: the app shows it through LoadForView (an
            // in-memory render copy), and the saved file opens again in Edit as PDF with its password
            try { using var w = WinPdfDocument.LoadForView(File.ReadAllBytes(enc), PdfEditTestFiles.Password); winOk = w.PageCount == 1; } catch (Exception) { winOk = false; }
            NewDocument(force: true);
            prompts = PdfPasswordPrompts;
            OpenFile(enc);
            var reopened = IsPdfEditMode && PdfPasswordPrompts == prompts + 1 && _pdfEdit.Session.IsEncrypted && AllText() && Id(0, "Edited") >= 0;
            if (!reopened) Log($"encrypted reopen: mode={IsPdfEditMode} prompts={PdfPasswordPrompts - prompts}");
            winOk &= reopened;
            NewDocument(force: true);
            TestPdfPassword = null;
            return ok && locked && text.Contains("Editedparagraph") && !text.Contains("Secretparagraph") && winOk;
        });

        // ---- view-only cases and a large file ----
        step("pdf edit: a scanned (image-only) page is view-only with a message", () =>
        {
            var scanned = F("pdfin_scanned.pdf");
            if (!File.Exists(scanned)) PdfEditTestFiles.Scanned(scanned);
            OpenFile(scanned);
            var ok = IsPdfEditMode && AllText() && _pdfEdit.Text[0].Blocks.Count == 0 && _pdfEdit.Text[0].Message?.Contains("scanned") == true;
            NewDocument(force: true);
            return ok;
        });
        step("pdf edit: a 120-page PDF opens quickly and renders a far page", () =>
        {
            var large = F("pdfin_large.pdf");
            if (!File.Exists(large)) return true; // generated by the PDF import test (MainWindow.PdfTest.cs) in the full run
            var sw = Stopwatch.StartNew();
            OpenFile(large);
            var opened = sw.ElapsedMilliseconds;
            bool arrived = false;
            void OnRendered(int p, int v) { if (p == 99) arrived = true; }
            PdfView.RenderedPage += OnRendered;
            PdfView.ScrollToPage(99, Rect.Empty);
            var ok = IsPdfEditMode && _pdfEdit.PageCount == 120 && Until(() => arrived, 15000);
            PdfView.RenderedPage -= OnRendered;
            Log($"large: open {opened} ms, page 100 rendered after {sw.ElapsedMilliseconds} ms, status {PageStatus.Text}");
            var status = PageStatus.Text;
            NewDocument(force: true);
            return ok && opened < 8000 && status.EndsWith("of 120");
        });
        step("pdf edit: dark theme keeps the page white", () =>
        {
            OpenFile(work);
            SetTheme(Services.Theme.Dark);
            var canvas = PdfView.Children.OfType<ScrollViewer>().First().Background as SolidColorBrush;
            var dark = canvas != null && canvas.Color.R < 128;
            SetTheme(Services.Theme.Light);
            NewDocument(force: true);
            return dark;
        });

        // ---- real input: Win32 mouse/keyboard messages to the window, through WPF's own input path (1.4.1) ----
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        // Real input when this window is the one under the point: the cursor is put there (WPF reads the mouse position from
        // it) and WM_MOUSEMOVE / WM_LBUTTONDOWN / WM_LBUTTONUP / WM_CHAR / WM_KEYDOWN are posted to this window - WPF's
        // HwndSource input path, as with hardware input, click counts from Windows' timing. Nothing is sent to the screen.
        // WPF ignores mouse messages for a point where another window is on top (someone working while the tests run), so
        // then the same mouse events (with ClickCount 1 / 2) and text input go through WPF's InputManager to the hit-tested
        // element, with the view's TestPointer standing in for the cursor. inputLog records which path ran.
        var inputLog = new List<string>();
        var clickCountSetter = typeof(MouseButtonEventArgs).GetProperty("ClickCount")?.GetSetMethod(true);
        bool win32 = false;
        void PostMouse(Point screen, int clicks)
        {
            var under = GetAncestor(WindowFromPoint(new NativePoint { X = (int)Math.Round(screen.X), Y = (int)Math.Round(screen.Y) }), 2);
            win32 = under == hwnd;
            inputLog.Add(win32 ? "Win32 messages" : "InputManager (window covered)");
            GetCursorPos(out var old);
            var pt = new NativePoint { X = (int)Math.Round(screen.X), Y = (int)Math.Round(screen.Y) };
            SetCursorPos(pt.X, pt.Y);
            if (win32)
            {
                ScreenToClient(hwnd, ref pt);
                var l = (IntPtr)((pt.Y << 16) | (pt.X & 0xFFFF));
                PostMessage(hwnd, 0x0200, IntPtr.Zero, l); // WM_MOUSEMOVE
                for (int i = 0; i < clicks; i++)
                {
                    PostMessage(hwnd, 0x0201, (IntPtr)1, l); // WM_LBUTTONDOWN
                    PostMessage(hwnd, 0x0202, IntPtr.Zero, l); // WM_LBUTTONUP
                }
                Until(() => false, 250);
            }
            else
            {
                PdfView.TestPointer = screen;
                for (int i = 1; i <= clicks; i++)
                {
                    foreach (var ev in new[] { Mouse.PreviewMouseDownEvent, Mouse.MouseDownEvent, Mouse.PreviewMouseUpEvent, Mouse.MouseUpEvent })
                    {
                        var target = PdfView.InputHitTest(PdfView.PointFromScreen(screen)) as UIElement ?? PdfView;
                        var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = ev, Source = target };
                        clickCountSetter?.Invoke(args, new object[] { i });
                        target.RaiseEvent(args);
                    }
                    Until(() => false, 60);
                }
                Until(() => false, 200);
                PdfView.TestPointer = null;
            }
            SetCursorPos(old.X, old.Y);
        }
        void PostText(string text)
        {
            if (win32) foreach (var ch in text) PostMessage(hwnd, 0x0102, (IntPtr)ch, (IntPtr)1); // WM_CHAR
            else if (PdfView.Editor != null) TextCompositionManager.StartComposition(new TextComposition(InputManager.Current, PdfView.Editor, text));
            Until(() => false, 150);
        }
        void PostKey(int vk)
        {
            if (win32)
            {
                PostMessage(hwnd, 0x0100, (IntPtr)vk, (IntPtr)1); // WM_KEYDOWN
                PostMessage(hwnd, 0x0101, (IntPtr)vk, unchecked((IntPtr)0xC0000001)); // WM_KEYUP
            }
            else if (PdfView.Editor != null && PresentationSource.FromVisual(this) is PresentationSource src)
                PdfView.Editor.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, src, Environment.TickCount, KeyInterop.KeyFromVirtualKey(vk)) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            Until(() => false, 150);
        }
        double Fraction(PdfTextBlock b, string word)
        {
            var line = b.Lines[0];
            int i = line.Content.Text.IndexOf(word, StringComparison.Ordinal);
            return ((line.CharLeft[i] + line.CharRight[i + word.Length - 1]) / 2 - line.Left) / Math.Max(1, line.Right - line.Left);
        }
        bool EditorOverBlock(int id)
        {
            var r = PdfView.EditorScreenRect;
            var p = PdfView.BlockScreenPoint(id, 0.5);
            return !r.IsEmpty && p is Point c && r.Contains(c) && (PdfView.Editor.IsKeyboardFocusWithin || !win32 && PdfView.Editor.IsFocused) && PdfView.Editor.IsVisible;
        }
        // in front for the real-input steps (z-order only: the clicks are posted to this window, never sent to the screen)
        var wasTopmost = Topmost;
        Topmost = true;
        Activate();
        Until(() => false, 300);
        var inputPdf = F("pdfedit_input.pdf");
        File.Copy(original, inputPdf, true);
        step("pdf edit (real input): a single click opens the editor over the block; typed characters go in", () =>
        {
            NewDocument(force: true);
            TestPdfOpenMode = PdfOpenMode.Edit;
            OpenFile(inputPdf);
            Activate();
            if (!IsPdfEditMode || !AllText() || !Until(() => FirstPageShown())) return false;
            var fox = Block(0, "The quick brown fox");
            var at = PdfView.BlockScreenPoint(fox.Id, Fraction(fox, "quick"));
            if (at == null) return false;
            PostMouse(at.Value, 1);
            var opened = Until(() => PdfView.IsEditing && PdfView.Editor.IsLoaded && (PdfView.Editor.IsKeyboardFocusWithin || !win32 && PdfView.Editor.IsFocused), 5000) && PdfView.EditingBlock == fox.Id;
            var over = opened && EditorOverBlock(fox.Id);
            SaveWindowShot(F("pdfedit_input_click.png"));
            PostText("Zed");
            var typed = PdfView.IsEditing && new TextRange(PdfView.Editor.Document.ContentStart, PdfView.Editor.Document.ContentEnd).Text.Contains("Zed");
            SaveWindowShot(F("pdfedit_input_typed.png"));
            PostKey(0x1B); // Esc commits
            var committed = Until(() => !PdfView.IsEditing, 3000) && _pdfEdit.Content(fox.Id).Text.Contains("Zed") && _dirty;
            Log($"real click: opened {opened}, over block {over}, typed {typed}, committed {committed}: \"{_pdfEdit.Content(fox.Id).Text}\"");
            return opened && over && typed && committed;
        });
        step("pdf edit (real input): a double-click opens the editor with the word selected; typing replaces it", () =>
        {
            var cell = Block(0, "Delete me please.");
            var at = PdfView.BlockScreenPoint(cell.Id, Fraction(cell, "please"));
            if (at == null) return false;
            PostMouse(at.Value, 2);
            var opened = Until(() => PdfView.IsEditing && PdfView.Editor.IsLoaded, 5000) && PdfView.EditingBlock == cell.Id;
            Until(() => PdfView.Editor?.Selection.Text.Trim() == "please", 2000);
            var selected = opened && PdfView.Editor.Selection.Text.Trim() == "please";
            SaveWindowShot(F("pdfedit_input_doubleclick.png"));
            PostText("now ");
            PostKey(0x1B);
            var text = _pdfEdit.Content(cell.Id).Text;
            Log($"real double-click: opened {opened}, word selected {selected}, result \"{text}\"");
            return opened && selected && !PdfView.IsEditing && text.StartsWith("Delete me now") && !text.Contains("please");
        });
        step("pdf edit (real input): clicking locked text says so at the mouse and doesn't select it", () =>
        {
            var locked = _pdfEdit.Text[0].Blocks.First(b => !b.Editable);
            var at = PdfView.BlockScreenPoint(locked.Id, 0.5);
            if (at == null) return false;
            PostMouse(at.Value, 1);
            var tip = PdfView.LockedTipText;
            return !PdfView.IsEditing && PdfView.SelectedBlock < 0 && tip?.Contains("can't be edited") == true;
        });
        step("pdf edit (real input): the typed text is in the saved PDF", () =>
        {
            var ok = Save();
            using var pdf = UglyToad.PdfPig.PdfDocument.Open(inputPdf);
            var t = Norm(pdf.GetPage(1).Text);
            NewDocument(force: true);
            return ok && t.Contains("Zed") && t.Contains("Deletemenow") && !t.Contains("please");
        });

        Log($"real input paths: {string.Join(", ", inputLog.Distinct())}; window in front: {GetForegroundWindow() == hwnd}");

        // ---- PDFs from other producers (Microsoft Edge / Chromium-Skia, generated by tests\run-tests.ps1 when Edge is installed) ----
        foreach (var (file, what) in new[] { ("pdfedit_edge.pdf", "Edge (TrueType Identity-H)"), ("pdfedit_edge_type3.pdf", "Edge variable font (Type 3, synthetic italic)"), ("pdfedit_mspdf.pdf", "Microsoft Print to PDF (CIDFont+F1 names)") })
        {
            var path = F(file);
            if (!File.Exists(path)) { Log($"{file}: not generated (producer not on this PC) - skipped"); continue; }
            var copy = F(Path.GetFileNameWithoutExtension(file) + "_work.pdf");
            File.Copy(path, copy, true);
            step($"pdf edit: {what}: text is editable, a real click edits it and Save keeps everything else in place", () =>
            {
                TestPdfOpenMode = PdfOpenMode.Edit;
                OpenFile(copy);
                Activate();
                if (!IsPdfEditMode || !AllText() || !Until(() => FirstPageShown())) return false;
                var blocks = _pdfEdit.Text.SelectMany(t => t.Blocks).ToList();
                int editable = blocks.Count(b => b.Editable);
                Log($"{file}: {blocks.Count} blocks, {editable} editable, {blocks.Count - editable} locked: {string.Join(" | ", blocks.Where(b => !b.Editable).Select(b => b.Reason))}");
                var target = blocks.Where(b => b.Editable && b.Lines.Count == 1 && b.Content.Text.Contains(' ')).OrderByDescending(b => b.Content.Length).First();
                var word = target.Content.Text.Split(' ').First(w => w.Length >= 3);
                var at = PdfView.BlockScreenPoint(target.Id, Fraction(target, word));
                if (at == null) return false;
                PostMouse(at.Value, 2);
                var opened = Until(() => PdfView.IsEditing && PdfView.Editor.IsLoaded, 5000);
                Until(() => PdfView.Editor?.Selection.Text.Trim() == word, 2000);
                PostText("Edited ");
                PostKey(0x1B);
                if (!opened || PdfView.IsEditing || !_pdfEdit.Content(target.Id).Text.Contains("Edited")) return false;
                var removed = _pdfEdit.EditsFor(target.Page).Removed;
                var before = File.ReadAllBytes(copy);
                if (!Save()) return false;
                using var b0 = UglyToad.PdfPig.PdfDocument.Open(before);
                using var b1 = UglyToad.PdfPig.PdfDocument.Open(copy);
                var l0 = b0.GetPage(target.Page + 1).Letters;
                var l1 = b1.GetPage(target.Page + 1).Letters.ToList();
                int moved = 0, n = 0;
                for (int i = 0; i < l0.Count; i++)
                {
                    if (removed.Contains(i) || string.IsNullOrWhiteSpace(l0[i].Value)) continue;
                    n++;
                    if (!l1.Any(x => x.Value == l0[i].Value && Math.Abs(x.StartBaseLine.X - l0[i].StartBaseLine.X) <= 0.5 && Math.Abs(x.StartBaseLine.Y - l0[i].StartBaseLine.Y) <= 0.5)) moved++;
                }
                var paths = b0.GetPage(target.Page + 1).Paths.Count == b1.GetPage(target.Page + 1).Paths.Count;
                var text = Norm(b1.GetPage(target.Page + 1).Text);
                Log($"{file}: edited \"{word}\" in \"{target.Content.Text}\"; unedited letters {n}, moved {moved}; paths same {paths}");
                NewDocument(force: true);
                return editable >= blocks.Count * 0.9 && moved == 0 && paths && text.Contains("Edited") && n > 20;
            });
        }

        Topmost = wasTopmost;
        TestPdfOpenMode = null;
        _settings.PdfOpenMode = "ask";
        NewDocument(force: true);

        string Snapshot() => string.Join("|", new[] { foxId, paraId, deleteId, moveId, stdId, headingId }.Select(i => $"{_pdfEdit.Content(i).Text}/{_pdfEdit.IsDeleted(i)}/{_pdfEdit.State(i)?.Dx}/{_pdfEdit.Content(i).FirstStyle}"))
                            + _pdfEdit.BlockIds(1).Count();
    }

    private struct NativePoint { public int X, Y; }
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool ScreenToClient(IntPtr hwnd, ref NativePoint p);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool GetCursorPos(out NativePoint p);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(NativePoint p);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();

    private bool FirstPageShown()
    {
        var image = FindVisual<Image>(PdfView);
        return image?.Source is BitmapSource;
    }

    private static T FindVisual<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var c = VisualTreeHelper.GetChild(root, i);
            if (c is T t) return t;
            if (FindVisual<T>(c) is T found) return found;
        }
        return null;
    }

    private void SaveWindowShot(string path)
    {
        try
        {
            var root = (FrameworkElement)Content;
            root.UpdateLayout();
            var bmp = new RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            var bg = new DrawingVisual();
            using (var dc = bg.RenderOpen()) dc.DrawRectangle(Background, null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
            bmp.Render(bg);
            bmp.Render(root);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using var fs = File.Create(path);
            enc.Save(fs);
        }
        catch (Exception) { }
    }

    private static string Norm(string s) => new(s.Where(c => !char.IsWhiteSpace(c)).ToArray());

    private static byte[] Pixels(BitmapSource bmp)
    {
        var src = bmp.Format == PixelFormats.Bgr32 || bmp.Format == PixelFormats.Bgra32 ? bmp : new FormatConvertedBitmap(bmp, PixelFormats.Bgr32, null, 0);
        var pixels = new byte[src.PixelWidth * src.PixelHeight * 4];
        src.CopyPixels(pixels, src.PixelWidth * 4, 0);
        return pixels;
    }

    /// <summary>The Edit-as-PDF test files (deterministic, PDFsharp).</summary>
    private static class PdfEditTestFiles
    {
        public const string Password = "openpage";
        /// <summary>Areas (points, top-left origin) with only graphics on page 1: the vector drawing and the image.</summary>
        public static readonly (double, double, double, double) VectorArea = (395, 555, 525, 695), ImageArea = (382, 382, 498, 458);

        public static void Generate(string folder)
        {
            MainPdf(Path.Combine(folder, "pdfedit_main.pdf"));
            EncryptedPdf(Path.Combine(folder, "pdfedit_encrypted.pdf"));
        }

        private static PdfDocument NewDoc()
        {
            var doc = new PdfDocument();
            doc.Info.Title = "OpenPage Edit as PDF test";
            doc.Info.CreationDate = new DateTime(2026, 1, 1);
            doc.Info.ModificationDate = new DateTime(2026, 1, 1);
            return doc;
        }

        private static PdfPage NewPage(PdfDocument doc)
        {
            var page = doc.AddPage();
            page.Width = XUnit.FromPoint(612);
            page.Height = XUnit.FromPoint(792);
            return page;
        }

        private static void Text(XGraphics g, string s, XFont f, double x, double y, XBrush b = null) => g.DrawString(s, f, b ?? XBrushes.Black, x, y, XStringFormats.BaseLineLeft);

        private static void MainPdf(string path)
        {
            var doc = NewDoc();
            var page = NewPage(doc);
            var times = new XFont("Times New Roman", 11);
            var arial12 = new XFont("Arial", 12);
            using (var g = XGraphics.FromPdfPage(page))
            {
                Text(g, "Edit Test Document", new XFont("Arial", 18), 72, 72);
                Text(g, "This paragraph is replaced as a whole block by the test,", times, 72, 110);
                Text(g, "and it has three lines that share the same font, size", times, 72, 124);
                Text(g, "and colour, so they are detected as one paragraph.", times, 72, 138);
                Text(g, "The quick brown fox jumps over the lazy dog.", times, 72, 170);
                Text(g, "Delete me please.", times, 72, 200);
                Text(g, "Move me.", arial12, 72, 230);
                // undecodable: private-use characters of a symbol font
                Text(g, "", new XFont("Wingdings", 12, XFontStyleEx.Regular, new XPdfFontOptions(PdfFontEncoding.Unicode)), 300, 230);
                // a ruled table
                var pen = new XPen(XColors.Black, 0.75);
                foreach (var y in new[] { 380.0, 410, 440 }) g.DrawLine(pen, 72, y, 372, y);
                foreach (var x in new[] { 72.0, 222, 372 }) g.DrawLine(pen, x, 380, x, 440);
                Text(g, "Cell A1", times, 80, 400);
                Text(g, "Cell B1", times, 230, 400);
                Text(g, "Cell A2", times, 80, 430);
                Text(g, "Cell B2", times, 230, 430);
                // an image and a vector drawing (areas with no text: the pixel comparison)
                using (var img = XImage.FromStream(new MemoryStream(Bitmap(120, 76)))) g.DrawImage(img, 380, 380, 120, 80);
                g.DrawRectangle(new XSolidBrush(XColor.FromArgb(40, 90, 200)), 400, 560, 120, 50);
                g.DrawEllipse(new XPen(XColors.Red, 2), 400, 625, 120, 60);
                g.DrawLine(new XPen(XColors.DarkGreen, 1.5), 400, 690, 520, 620);
                var poly = new[] { new XPoint(470, 565), new XPoint(515, 600), new XPoint(440, 605) };
                g.DrawPolygon(new XPen(XColors.Black, 1), new XSolidBrush(XColor.FromArgb(255, 200, 0)), poly, XFillMode.Winding);
            }
            // the standard Helvetica (not embedded, no /Widths) and a TJ with kerning, written as raw operators
            var helv = new PdfDictionary(doc);
            helv.Elements["/Type"] = new PdfName("/Font");
            helv.Elements["/Subtype"] = new PdfName("/Type1");
            helv.Elements["/BaseFont"] = new PdfName("/Helvetica");
            helv.Elements["/Encoding"] = new PdfName("/WinAnsiEncoding");
            doc.Internals.AddObject(helv);
            var fonts = page.Resources.Elements.GetDictionary("/Font");
            if (fonts == null) { fonts = new PdfDictionary(doc); page.Resources.Elements["/Font"] = fonts; }
            fonts.Elements["/WCHelv"] = helv.Reference;
            var raw = new PdfContent(doc);
            raw.CreateStream(Encoding.ASCII.GetBytes("BT /WCHelv 12 Tf 0 0 0 rg 72 522 Td (Standard font text here.) Tj ET\nBT /WCHelv 12 Tf 72 472 Td [(Ke) 120 (rning) -250 (test line.)] TJ ET\n"));
            doc.Internals.AddObject(raw);
            page.Contents.Elements.Add(raw.Reference);

            var page2 = NewPage(doc);
            using (var g = XGraphics.FromPdfPage(page2))
            {
                Text(g, "Second page heading", new XFont("Arial", 16), 72, 72);
                Text(g, "Second page paragraph text.", times, 72, 110);
            }
            var page3 = NewPage(doc);
            using (var g = XGraphics.FromPdfPage(page3))
            {
                Text(g, "Third page stays untouched.", times, 72, 72);
                g.DrawLine(new XPen(XColors.Gray, 1), 72, 90, 540, 90);
            }
            doc.Save(path);
        }

        private static void EncryptedPdf(string path)
        {
            var doc = NewDoc();
            var page = NewPage(doc);
            using (var g = XGraphics.FromPdfPage(page)) Text(g, "Secret paragraph to edit.", new XFont("Times New Roman", 11), 72, 100);
            doc.SecuritySettings.UserPassword = Password;
            doc.SecuritySettings.OwnerPassword = "owner-" + Password;
            doc.Save(path);
        }

        public static void Scanned(string path)
        {
            var doc = NewDoc();
            var page = NewPage(doc);
            using (var g = XGraphics.FromPdfPage(page))
            using (var img = XImage.FromStream(new MemoryStream(Bitmap(400, 500)))) g.DrawImage(img, 56, 56, 500, 625);
            doc.Save(path);
        }

        private static byte[] Bitmap(int w, int h)
        {
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, w, h));
                dc.DrawRectangle(new LinearGradientBrush(Colors.SteelBlue, Colors.Orange, 0), null, new Rect(3, 3, w - 6, h - 6));
                dc.DrawEllipse(Brushes.DarkGreen, null, new Point(w / 2.0, h / 2.0), w / 5.0, h / 5.0);
            }
            var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(new FormatConvertedBitmap(rtb, PixelFormats.Bgr24, null, 0)));
            using var ms = new MemoryStream();
            enc.Save(ms);
            return ms.ToArray();
        }
    }
}
