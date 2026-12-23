using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using OpenPage.Dialogs;
using OpenPage.Document;

namespace OpenPage;

/// <summary>Developer self-test (OpenPage.exe --selftest &lt;folder&gt;): drives editing commands and saves the result.</summary>
public partial class MainWindow
{
    public string RunSelfTest(string folder)
    {
        var log = new StringBuilder();
        int passed = 0, failed = 0;
        void Step(string name, Func<bool> action)
        {
            try
            {
                var ok = action();
                log.AppendLine($"{(ok ? "PASS" : "FAIL")}  {name}");
                if (ok) passed++; else failed++;
            }
            catch (Exception ex)
            {
                failed++;
                log.AppendLine($"FAIL  {name}: {ex.GetType().Name}: {ex.Message}");
            }
            File.WriteAllText(Path.Combine(folder, "selftest.log"), log.ToString());
        }
        void Type(string text)
        {
            Editor.Selection.Text = text;
            Editor.CaretPosition = Editor.Selection.End;
        }
        void NewParagraph()
        {
            Editor.CaretPosition = Editor.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
            EditingCommands.EnterParagraphBreak.Execute(null, Editor);
        }
        TextRange Find(string text) => new DocSearch(Editor.Document).FindAll(text, true).FirstOrDefault();
        void Select(string text) { var r = Find(text); Editor.Selection.Select(r.Start, r.End); }

        NewDocument(force: true);
        Editor.Focus();

        // Developer shortcut: OPENPAGE_SELFTEST_ONLY=shapes (or pdf: opening PDFs; pdfedit: Edit as PDF; objects: move handles,
        // PDF pictures / shapes / signatures; watermark: the Watermark Remover; password: saving without a password) runs just one area's steps.
        var only = Environment.GetEnvironmentVariable("OPENPAGE_SELFTEST_ONLY");
        if (only is "shapes" or "pdf" or "pdfedit" or "objects" or "watermark" or "password" or "merge" or "printpreview" or "readmode" or "wmnav" or "atomicsave" or "backstagelook" or "inputlimits" or "fonturi" or "signature" or "pwsave" or "pdfperm" or "docxprotect" or "pdflimits" or "reviewfix" or "savecrash" or "docxshapes" or "picresize" or "pdfpic")
        {
            if (only == "pwsave") SelfTestPwSave(Step, folder); else
            if (only == "pdfperm") SelfTestPdfPerm(Step, folder); else
            if (only == "docxprotect") SelfTestDocxProtect(Step, folder); else
            if (only == "shapes") SelfTestShapes(Step, folder);
            else if (only == "objects") SelfTestObjects(Step, folder);
            else if (only == "watermark") SelfTestWatermark(Step, folder);
            else if (only == "password") SelfTestPassword(Step, folder);
            else if (only == "pdfedit") SelfTestPdfEdit(Step, folder);
            else if (only == "merge") SelfTestPdfMerge(Step, folder);
            else if (only == "printpreview") SelfTestPrintPreview(Step, folder);
            else if (only == "readmode") SelfTestReadMode(Step, folder);
            else if (only == "wmnav") SelfTestWmNav(Step, folder);
            else if (only == "backstagelook") SelfTestBackstageLook(Step, folder);
            else if (only == "atomicsave") SelfTestAtomicSave(Step, folder);
            else if (only == "inputlimits") SelfTestInputLimits(Step, folder);
            else if (only == "signature") SelfTestSignature(Step, folder);
            else if (only == "fonturi") SelfTestFontUri(Step, folder);
            else if (only == "pdflimits") SelfTestPdfLimits(Step, folder);
            else if (only == "reviewfix") SelfTestReviewFix(Step, folder);
            else if (only == "docxshapes") SelfTestDocxShapes(Step, folder);
            else if (only == "picresize") SelfTestPicResize(Step, folder);
            else if (only == "pdfpic") SelfTestPdfPic(Step, folder);
            else if (only == "savecrash") SelfTestSaveCrash(Step, folder);
            else SelfTestPdfImport(Step, folder);
            log.AppendLine($"\n{passed} passed, {failed} failed");
            _dirty = false;
            return log.ToString();
        }

        Step("type title", () => { Type("Quarterly Report"); return DocHelpers.PlainText(Editor.Document).Contains("Quarterly"); });
        Step("heading 1 style", () => { Formatting.ApplyStyle(Editor, DocStyles.Find("Heading1")); return Editor.CaretPosition.Paragraph?.Tag as string == "Heading1"; });

        NewParagraph();
        Step("normal style for next paragraph", () => { Formatting.ApplyStyle(Editor, DocStyles.Normal); return Editor.CaretPosition.Paragraph?.Tag == null; });
        Step("type body", () => { Type("Hello world, this is bold and italic and colored text."); return true; });
        Step("bold", () => { Select("bold"); Bold_Click(null, null); return BoldButton.IsChecked == true; });
        Step("italic", () => { Select("italic"); Italic_Click(null, null); return ItalicButton.IsChecked == true; });
        Step("underline + strike", () =>
        {
            Select("this");
            Underline_Click(null, null);
            Strike_Click(null, null);
            return Formatting.HasDecoration(Editor, TextDecorationLocation.Underline) && Formatting.HasDecoration(Editor, TextDecorationLocation.Strikethrough);
        });
        Step("font color + highlight", () =>
        {
            Select("colored");
            Formatting.Set(Editor, TextElement.ForegroundProperty, new SolidColorBrush(Colors.Red));
            Formatting.SetHighlight(Editor, Colors.Yellow);
            return Formatting.Get(Editor, TextElement.ForegroundProperty) is SolidColorBrush b && b.Color == Colors.Red;
        });
        Step("font family + size", () =>
        {
            Select("Hello");
            Formatting.Set(Editor, TextElement.FontFamilyProperty, new FontFamily("Arial"));
            Formatting.SetFontSizePt(Editor, 16);
            Formatting.StepFontSize(Editor, 1);
            return Formatting.Get(Editor, TextElement.FontSizeProperty) is double px && Math.Abs(Units.PxToPt(px) - 18) < 0.1;
        });
        Step("superscript toggle", () =>
        {
            Select("text");
            Formatting.ToggleScript(Editor, Formatting.Superscript);
            var on = Formatting.Get(Editor, Inline.BaselineAlignmentProperty) is Formatting.Superscript;
            Formatting.ToggleScript(Editor, Formatting.Superscript);
            Formatting.ToggleScript(Editor, BaselineAlignment.Subscript);
            return on && Formatting.Get(Editor, Inline.BaselineAlignmentProperty) is BaselineAlignment.Subscript;
        });
        Step("format painter", () =>
        {
            Select("bold");
            var fmt = Formatting.CaptureFormat(Editor);
            Select("world");
            Formatting.PasteFormat(Editor, fmt);
            return Formatting.Get(Editor, TextElement.FontWeightProperty) is FontWeight w && w == FontWeights.Bold;
        });
        Step("center + line spacing", () =>
        {
            Select("Hello");
            EditingCommands.AlignCenter.Execute(null, Editor);
            Formatting.SetLineSpacing(Editor, 2.0);
            var p = Editor.Selection.Start.Paragraph;
            return p.TextAlignment == TextAlignment.Center && !double.IsNaN(p.LineHeight);
        });

        NewParagraph();
        Step("bullets", () =>
        {
            EditingCommands.AlignLeft.Execute(null, Editor);
            Formatting.SetLineSpacing(Editor, 1.0);
            Type("First bullet");
            Bullets_Click(null, null);
            EditingCommands.EnterParagraphBreak.Execute(null, Editor);
            Type("Second bullet");
            EditingCommands.EnterParagraphBreak.Execute(null, Editor);
            Type("Nested bullet");
            EditingCommands.IncreaseIndentation.Execute(null, Editor);
            return DocHelpers.FindAncestor<List>(Editor.CaretPosition.Paragraph) is List l && l.Parent is ListItem;
        });
        Step("list items stay tight", () =>
        {
            var list = Editor.Document.Blocks.OfType<List>().First();
            return list.ListItems.SelectMany(i => DocHelpers.AllParagraphs(i.Blocks)).All(p => p.Margin.Bottom == 0) && list.Margin.Bottom > 0;
        });
        Step("numbering (roman)", () =>
        {
            NewParagraph();
            EditingCommands.DecreaseIndentation.Execute(null, Editor);
            EditingCommands.DecreaseIndentation.Execute(null, Editor);
            Type("Numbered item");
            Formatting.SetListMarker(Editor, TextMarkerStyle.LowerRoman);
            return DocHelpers.FindAncestor<List>(Editor.CaretPosition.Paragraph)?.MarkerStyle == TextMarkerStyle.LowerRoman;
        });

        NewParagraph();
        Step("leave list", () =>
        {
            while (DocHelpers.FindAncestor<List>(Editor.CaretPosition.Paragraph) != null)
                EditingCommands.DecreaseIndentation.Execute(null, Editor);
            if (DocHelpers.FindAncestor<List>(Editor.CaretPosition.Paragraph) != null) Numbering_Click(null, null);
            Type("Paragraph before table.");
            return DocHelpers.FindAncestor<List>(Editor.CaretPosition.Paragraph) == null;
        });
        Step("insert table 3x3", () =>
        {
            Formatting.InsertTable(Editor, 3, 3, _page.ContentWidth);
            Type("Cell A1");
            return Formatting.CurrentCell(Editor) != null;
        });
        Step("table: add/delete rows & columns", () =>
        {
            Formatting.InsertRow(Editor, below: true);
            Formatting.InsertColumn(Editor, right: true);
            Formatting.DeleteColumn(Editor);
            var table = DocHelpers.FindAncestor<Table>(Formatting.CurrentCell(Editor));
            return table.RowGroups[0].Rows.Count == 4 && table.Columns.Count == 3;
        });
        Step("tab moves to next cell", () =>
        {
            var before = Formatting.CurrentCell(Editor);
            MoveToCell(before, 1);
            Type("B1");
            return Formatting.CurrentCell(Editor) != before;
        });

        Editor.CaretPosition = Editor.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
        Step("insert picture", () =>
        {
            var pic = Path.Combine(folder, "pic.png");
            if (!File.Exists(pic)) return false;
            Type("Picture: ");
            InsertPictureFile(pic);
            return DocHelpers.ImagesIn(new TextRange(Editor.Document.ContentStart, Editor.Document.ContentEnd)).Any();
        });
        Step("resize picture", () =>
        {
            var img = DocHelpers.ImagesIn(new TextRange(Editor.Document.ContentStart, Editor.Document.ContentEnd)).First();
            var w = img.Width;
            var container = (InlineUIContainer)img.Parent;
            Editor.Selection.Select(container.ElementStart, container.ElementEnd);
            Formatting.ResizeImages(Editor, 1.1);
            return img.Width > w;
        });
        NewParagraph();
        Step("hyperlink", () =>
        {
            Type("See ");
            Formatting.InsertHyperlink(Editor, "example", new Uri("https://example.com/"));
            return DocHelpers.AllParagraphs(Editor.Document.Blocks).Any(p => p.Inlines.OfType<Hyperlink>().Any());
        });
        Step("page break", () =>
        {
            Editor.CaretPosition = Editor.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
            Formatting.InsertPageBreak(Editor);
            Type("Second page text with world word.");
            return Editor.CaretPosition.Paragraph?.BreakPageBefore == true;
        });
        Step("symbol + date", () => { Type(" © "); Formatting.InsertText(Editor, DateTime.Now.ToString("yyyy-MM-dd")); return true; });
        Step("find & replace all", () =>
        {
            var matches = new DocSearch(Editor.Document).FindAll("world", false);
            Editor.BeginChange();
            for (int i = matches.Count - 1; i >= 0; i--) matches[i].Text = "planet";
            Editor.EndChange();
            return matches.Count == 2 && !DocHelpers.PlainText(Editor.Document).Contains("world");
        });
        Step("find next wraps", () =>
        {
            var s = new DocSearch(Editor.Document);
            var r = s.FindNext("planet", Editor.Document.ContentEnd, false, true, out var wrapped);
            var back = s.FindNext("planet", Editor.Document.ContentEnd, false, false, out _);
            return r != null && wrapped && back != null;
        });
        Step("undo", () =>
        {
            var before = DocHelpers.PlainText(Editor.Document);
            Editor.Undo();
            return DocHelpers.PlainText(Editor.Document) != before;
        });
        Step("redo", () => { Editor.Redo(); return !DocHelpers.PlainText(Editor.Document).Contains("world"); });
        Step("landscape + margins", () =>
        {
            SetPage(p => { (p.Width, p.Height) = (p.Height, p.Width); p.Margins = new Thickness(48); });
            return _page.IsLandscape && Editor.Width == _page.Width;
        });
        Step("navigation pane", () => { NavPaneCheck.IsChecked = true; RefreshNavigation(); return NavList.Items.Count == 1; });
        Step("zoom", () => { SetZoom(1.5); var ok = ZoomTransform.ScaleX == 1.5; SetZoom(1); return ok; });
        Step("stats", () => { UpdateStats(); return WordStatus.Text.EndsWith("words"); });
        Step("pagination for print", () => CreatePaginator() is DocumentPaginator dp && ComputePages(dp) >= 2);

        // ---- Phase 1 features ----
        Step("picture click shows resize handles", () =>
        {
            var img = DocHelpers.ImagesIn(new TextRange(Editor.Document.ContentStart, Editor.Document.ContentEnd)).First();
            var container = (InlineUIContainer)img.Parent;
            Editor.Selection.Select(container.ElementStart, container.ElementEnd);
            UpdateLayout();
            UpdatePictureChrome();
            var shown = _shapeLayer.Selection is { IsPicture: true } && _shapeLayer.PictureHandles.Count > 0;
            Editor.CaretPosition = Editor.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
            return shown && _shapeLayer.Selection == null;
        });
        Step("picture original size", () =>
        {
            var img = DocHelpers.ImagesIn(new TextRange(Editor.Document.ContentStart, Editor.Document.ContentEnd)).First();
            var container = (InlineUIContainer)img.Parent;
            Editor.Selection.Select(container.ElementStart, container.ElementEnd);
            Formatting.ResetImageSize(Editor, _page.ContentWidth);
            return Math.Abs(img.Width - ((System.Windows.Media.ImageSource)img.Source).Width) < 1;
        });
        Step("context menu builds", () =>
        {
            Editor_ContextMenuOpening(Editor, null);
            return Editor.ContextMenu.Items.OfType<System.Windows.Controls.MenuItem>().Any(i => i.Header as string == "Paragraph...");
        });
        Step("highlight all matches", () => HighlightMatches("planet", false) == 2 && HighlightMatches("", false) == 0);
        Step("remove link", () =>
        {
            var link = DocHelpers.AllParagraphs(Editor.Document.Blocks).SelectMany(p => p.Inlines.OfType<Hyperlink>()).First();
            Formatting.RemoveHyperlink(Editor, link);
            var text = DocHelpers.PlainText(Editor.Document);
            var ok = !DocHelpers.AllParagraphs(Editor.Document.Blocks).Any(p => p.Inlines.OfType<Hyperlink>().Any()) && text.Contains("See example");
            Editor.Undo();
            return ok && DocHelpers.AllParagraphs(Editor.Document.Blocks).Any(p => p.Inlines.OfType<Hyperlink>().Any());
        });
        Step("paste as text", () =>
        {
            string saved;
            try
            {
                saved = Formatting.RetryClipboard(() => System.Windows.Clipboard.ContainsText() ? System.Windows.Clipboard.GetText() : null);
                // SetDataObject without copy skips OleFlushClipboard, which clipboard-history tools often make fail.
                Formatting.RetryClipboard(() => { System.Windows.Clipboard.SetDataObject("pasted one\r\npasted two", false); return true; });
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                // Another program kept the clipboard locked for seconds; insert the text so later steps still see it.
                Editor.CaretPosition = Editor.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
                Type("pasted one pasted two");
                log.AppendLine("NOTE  paste as text: clipboard locked by another program, step skipped");
                return true;
            }
            try
            {
                Editor.CaretPosition = Editor.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
                Formatting.PasteAsText(Editor);
                var text = DocHelpers.PlainText(Editor.Document);
                return text.Contains("pasted one") && text.Contains("pasted two");
            }
            finally
            {
                try
                {
                    Formatting.RetryClipboard(() =>
                    {
                        if (saved != null) System.Windows.Clipboard.SetText(saved); else System.Windows.Clipboard.Clear();
                        return true;
                    });
                }
                catch (System.Runtime.InteropServices.COMException) { }
            }
        });
        Step("exact line spacing round-trips", () =>
        {
            var p = Editor.CaretPosition.Paragraph;
            p.LineHeight = Units.PtToPx(18);
            p.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
            var tmp = Path.Combine(folder, "linespacing.docx");
            FileFormats.Save(Editor.Document, _page, tmp);
            var back = DocHelpers.AllParagraphs(FileFormats.Load(tmp).Doc.Blocks)
                .FirstOrDefault(x => x.LineStackingStrategy == LineStackingStrategy.BlockLineHeight);
            File.Delete(tmp);
            return back != null && Math.Abs(back.LineHeight - Units.PtToPx(18)) < 0.5;
        });
        Step("font & paragraph dialogs construct", () =>
        {
            var fd = new FontDialog(Editor);
            fd.Apply(Editor); // nothing changed: must be a no-op
            var pd = new ParagraphDialog(Editor.CaretPosition.Paragraph);
            pd.Apply(Editor);
            return true;
        });
        Step("settings save/load + recent files", () =>
        {
            var s = new Services.AppSettings { Zoom = 1.3 };
            s.AddRecent(Path.Combine(folder, "a.docx"));
            s.AddRecent(Path.Combine(folder, "b.docx"));
            s.AddRecent(Path.Combine(folder, "a.docx"));
            s.Save();
            var back = Services.AppSettings.Load();
            return back.Zoom == 1.3 && back.RecentFiles.Count == 2 && back.RecentFiles[0].EndsWith("a.docx");
        });
        Step("autosave + crash recovery", () =>
        {
            // Start clean: an earlier interrupted run may have left autosaves in the test data folder.
            var staleDir = Path.Combine(Services.AppData.Folder, "Recovery");
            if (Directory.Exists(staleDir))
                foreach (var f in Directory.GetFiles(staleDir)) try { File.Delete(f); } catch (IOException) { }
            using var live = new Services.Recovery();
            live.Save(Editor.Document, _page, Path.Combine(folder, "original.docx"));
            // A running window's autosave is locked, so it must not be offered for recovery.
            if (Services.Recovery.FindOrphans().Count != 0) return false;

            // Simulate a crashed window: copy the autosave without a lock file.
            var recoveryDir = Path.Combine(Services.AppData.Folder, "Recovery");
            var src = Directory.GetFiles(recoveryDir, "recovery-*.docx").First();
            File.Copy(src, Path.Combine(recoveryDir, "recovery-crashed.docx"), true);
            File.Copy(Path.ChangeExtension(src, ".json"), Path.Combine(recoveryDir, "recovery-crashed.json"), true);
            var orphans = Services.Recovery.FindOrphans();
            if (orphans.Count != 1 || !orphans[0].OriginalPath.EndsWith("original.docx")) return false;

            OpenRecovered(orphans[0]);
            var text = DocHelpers.PlainText(Editor.Document);
            return text.Contains("Quarterly Report") && text.Contains("pasted two") && _dirty && Services.Recovery.FindOrphans().Count == 0;
        });

        var docx = Path.Combine(folder, "selftest.docx");
        Step("save docx", () => { FileFormats.Save(Editor.Document, _page, docx); return new FileInfo(docx).Length > 1000; });
        Step("save rtf", () => { FileFormats.Save(Editor.Document, _page, Path.Combine(folder, "selftest.rtf")); return true; });
        Step("save txt", () => { FileFormats.Save(Editor.Document, _page, Path.Combine(folder, "selftest.txt")); return true; });
        var reopened = FileFormats.Load(docx);
        var reText = DocHelpers.PlainText(reopened.Doc);
        Step("reopen docx: text", () => reText.Contains("Quarterly Report") && reText.Contains("B1") && reText.Contains("Numbered item"));
        Step("reopen docx: landscape", () => reopened.Page.IsLandscape);
        Step("reopen docx: table", () => reopened.Doc.Blocks.OfType<Table>().Any());
        Step("reopen docx: page break", () => DocHelpers.AllParagraphs(reopened.Doc.Blocks).Any(p => p.BreakPageBefore));
        Step("reopen docx: lists", () => reopened.Doc.Blocks.OfType<List>().Any());
        Step("reopen docx: heading", () => DocHelpers.AllParagraphs(reopened.Doc.Blocks).Any(p => p.Tag as string == "Heading1"));
        Step("clone keeps page break", () => DocHelpers.AllParagraphs(DocHelpers.Clone(Editor.Document).Blocks).Any(p => p.BreakPageBefore));
        Step("reopen rtf", () => DocHelpers.PlainText(FileFormats.Load(Path.Combine(folder, "selftest.rtf")).Doc).Contains("Quarterly"));

        // ---- Phase 2: edit a real-world document and save it in preserve mode ----
        var complex = Path.GetFullPath(Path.Combine(folder, "..", "complex.docx"));
        if (File.Exists(complex))
        {
            Step("preserve mode: edit + save keeps headers, comments, notes", () =>
            {
                var loaded = FileFormats.Load(complex);
                SetDocument(loaded, complex);
                // Typical edits: bold a word, add text, restyle a paragraph, delete a paragraph.
                Select("plain text");
                Bold_Click(null, null);
                Editor.CaretPosition = Editor.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
                Type(" Added by self-test.");
                Editor.CaretPosition = Find("Term B").Start;
                Formatting.ApplyStyle(Editor, DocStyles.Find("Heading2"));
                var victim = Find("Start of the glossary").Start.Paragraph;
                victim.SiblingBlocks.Remove(victim);

                var output = Path.Combine(folder, "complex_edited.docx");
                FileFormats.Save(Editor.Document, _page, output, _sourcePackage, _sections, _review);
                using var pkg = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(output, false);
                var main = pkg.MainDocumentPart;
                var body = main.Document.Body;
                var xml = body.OuterXml;
                return main.HeaderParts.Any() && main.FooterParts.Any()
                       && main.WordprocessingCommentsPart != null && main.FootnotesPart != null
                       && xml.Contains("commentReference") && xml.Contains("footnoteReference") && xml.Contains("oMath")
                       && xml.Contains("Added by self-test.") && !xml.Contains("Start of the glossary")
                       && xml.Contains("w:val=\"Heading2\"") && (xml.Contains("<w:b />") || xml.Contains("<w:b/>"));
            });
            Step("preserve mode: edited file reopens", () =>
            {
                var back = FileFormats.Load(Path.Combine(folder, "complex_edited.docx"));
                var text = DocHelpers.PlainText(back.Doc);
                return text.Contains("Added by self-test.") && back.Review?.Comments.Count == 2 && !back.PreservedContent.Contains("comments"); // comments are editable (Phase 4)
            });
        }

        // ---- Phase 3: each area adds its steps in its own file (partial methods; missing ones are skipped) ----
        SelfTestPages(Step, folder);
        SelfTestSections(Step, folder);
        SelfTestRuler(Step, folder);
        // ---- Phase 4 ----
        SelfTestComments(Step, folder);
        SelfTestRevisions(Step, folder);
        SelfTestNotes(Step, folder);
        SelfTestHeaderEditing(Step, folder);
        SelfTestUndoRepair(Step, folder); // embedded elements after undo/redo (MainWindow.UndoRepair.cs)
        // ---- Phase 5 ----
        SelfTestStyles(Step, folder);
        SelfTestTables(Step, folder);
        SelfTestFields(Step, folder);
        SelfTestProofing(Step, folder);
        SelfTestIntegration(Step, folder); // the Phase 5 features together (MainWindow.Integration.cs)
        // ---- Phase 6 ----
        SelfTestPdf(Step, folder);
        SelfTestBackstage(Step, folder);
        SelfTestRelease(Step, folder);
        // ---- post-1.0 fixes ----
        SelfTestFixes(Step, folder);
        SelfTestPictureLayout(Step, folder);
        SelfTestTheme(Step, folder);         // light/dark theme (MainWindow.Theme.cs)
        SelfTestTableMove(Step, folder);     // table margins, move handle, trailing paragraph, picture drag (MainWindow.TableMove.cs)
        SelfTestShapes(Step, folder);        // Insert › Shapes, Shape Format, shapes in files / PDF (MainWindow.ShapesTest.cs)
        SelfTestPdfImport(Step, folder);     // opening PDFs as editable documents (MainWindow.PdfTest.cs)
        SelfTestPdfEdit(Step, folder);       // Edit as PDF: the file stays a PDF (MainWindow.PdfEditTest.cs)
        SelfTestPdfMerge(Step, folder);      // Merge PDFs (MainWindow.PdfMergeTest.cs)
        SelfTestObjects(Step, folder);       // move handles, PDF Insert Picture / Shapes / Signature, signatures (MainWindow.ObjectsTest.cs)
        SelfTestWatermark(Step, folder);     // Watermark Remover: PDFs, the PDF conversion, Word documents (MainWindow.WatermarkTest.cs)
        SelfTestPassword(Step, folder);      // saving without a password: PDFs, encrypted .docx, editing restrictions (MainWindow.PasswordTest.cs)

        log.AppendLine($"\n{passed} passed, {failed} failed");
        _dirty = false;
        return log.ToString();
    }

    partial void SelfTestPages(Action<string, Func<bool>> step, string folder);     // MainWindow.Pages.cs
    partial void SelfTestSections(Action<string, Func<bool>> step, string folder);  // MainWindow.Sections.cs
    partial void SelfTestRuler(Action<string, Func<bool>> step, string folder);     // MainWindow.Ruler.cs
    partial void SelfTestComments(Action<string, Func<bool>> step, string folder);  // MainWindow.Comments.cs
    partial void SelfTestRevisions(Action<string, Func<bool>> step, string folder); // MainWindow.Revisions.cs
    partial void SelfTestNotes(Action<string, Func<bool>> step, string folder);     // MainWindow.Notes.cs
    partial void SelfTestHeaderEditing(Action<string, Func<bool>> step, string folder); // MainWindow.HeaderFooter.cs
    partial void SelfTestUndoRepair(Action<string, Func<bool>> step, string folder);    // MainWindow.UndoRepair.cs
    partial void SelfTestStyles(Action<string, Func<bool>> step, string folder);        // MainWindow.Styles.cs
    partial void SelfTestTables(Action<string, Func<bool>> step, string folder);        // MainWindow.Tables.cs
    partial void SelfTestFields(Action<string, Func<bool>> step, string folder);        // MainWindow.Fields.cs
    partial void SelfTestProofing(Action<string, Func<bool>> step, string folder);      // MainWindow.Proofing.cs
    partial void SelfTestIntegration(Action<string, Func<bool>> step, string folder);   // MainWindow.Integration.cs
    partial void SelfTestPdf(Action<string, Func<bool>> step, string folder);           // MainWindow.Export.cs
    partial void SelfTestBackstage(Action<string, Func<bool>> step, string folder);     // MainWindow.Backstage.cs
    partial void SelfTestRelease(Action<string, Func<bool>> step, string folder);       // MainWindow.Help.cs
    partial void SelfTestFixes(Action<string, Func<bool>> step, string folder);         // MainWindow.Fixes.cs
    partial void SelfTestPictureLayout(Action<string, Func<bool>> step, string folder); // MainWindow.PictureLayout.cs
    partial void SelfTestTheme(Action<string, Func<bool>> step, string folder);
    partial void SelfTestTableMove(Action<string, Func<bool>> step, string folder);     // MainWindow.TableMove.cs         // MainWindow.Theme.cs
    partial void SelfTestShapes(Action<string, Func<bool>> step, string folder);        // MainWindow.ShapesTest.cs
    partial void SelfTestPdfImport(Action<string, Func<bool>> step, string folder);     // MainWindow.PdfTest.cs
    partial void SelfTestPdfEdit(Action<string, Func<bool>> step, string folder);       // MainWindow.PdfEditTest.cs
    partial void SelfTestPrintPreview(Action<string, Func<bool>> step, string folder);  // MainWindow.PrintPreviewTest.cs (group printpreview)
    partial void SelfTestPdfMerge(Action<string, Func<bool>> step, string folder);      // MainWindow.PdfMergeTest.cs (group merge)
    partial void SelfTestObjects(Action<string, Func<bool>> step, string folder);       // MainWindow.ObjectsTest.cs
    partial void SelfTestWatermark(Action<string, Func<bool>> step, string folder);     // MainWindow.WatermarkTest.cs
    partial void SelfTestPassword(Action<string, Func<bool>> step, string folder);      // MainWindow.PasswordTest.cs
    partial void SelfTestPwSave(Action<string, Func<bool>> step, string folder);        // MainWindow.PwSaveTest.cs (group pwsave only)
    partial void SelfTestPdfPerm(Action<string, Func<bool>> step, string folder);       // MainWindow.PdfPermTest.cs (group pdfperm only)
    partial void SelfTestDocxProtect(Action<string, Func<bool>> step, string folder);   // MainWindow.DocxProtectTest.cs (group docxprotect only)
    partial void SelfTestReadMode(Action<string, Func<bool>> step, string folder);      // MainWindow.ReadMode.cs (group readmode)
    partial void SelfTestWmNav(Action<string, Func<bool>> step, string folder);         // MainWindow.WmNavTest.cs (group wmnav)
    partial void SelfTestBackstageLook(Action<string, Func<bool>> step, string folder); // MainWindow.BackstageLookTest.cs (group backstagelook)
    partial void SelfTestSaveCrash(Action<string, Func<bool>> step, string folder);   // MainWindow.SaveCrashTest.cs (group savecrash)
    partial void SelfTestAtomicSave(Action<string, Func<bool>> step, string folder);  // MainWindow.AtomicSaveTest.cs (group atomicsave)
    partial void SelfTestInputLimits(Action<string, Func<bool>> step, string folder);  // MainWindow.InputLimitsTest.cs (group inputlimits)
    partial void SelfTestReviewFix(Action<string, Func<bool>> step, string folder);  // MainWindow.ReviewFixTest.cs (group reviewfix)
    partial void SelfTestFontUri(Action<string, Func<bool>> step, string folder);  // MainWindow.FontUriTest.cs (group fonturi)
    partial void SelfTestDocxShapes(Action<string, Func<bool>> step, string folder);  // MainWindow.DocxShapesTest.cs (group docxshapes)
    partial void SelfTestPicResize(Action<string, Func<bool>> step, string folder);   // MainWindow.PicResizeTest.cs (group picresize)
    partial void SelfTestPdfPic(Action<string, Func<bool>> step, string folder);      // MainWindow.PdfPicTest.cs (group pdfpic)
    partial void SelfTestSignature(Action<string, Func<bool>> step, string folder);  // MainWindow.SignatureTest.cs (group signature)
    partial void SelfTestPdfLimits(Action<string, Func<bool>> step, string folder);  // MainWindow.PdfLimitsTest.cs (group pdflimits)

    /// <summary>Average time for a keystroke-sized edit plus relayout, in the middle of the current document.</summary>
    public string RunPerf()
    {
        Editor.Focus();
        var middle = DocHelpers.AllParagraphs(Editor.Document.Blocks).ElementAt(DocHelpers.AllParagraphs(Editor.Document.Blocks).Count() / 2);
        Editor.CaretPosition = middle.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
        UpdateLayout();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        const int n = 30;
        for (int i = 0; i < n; i++)
        {
            Editor.CaretPosition.InsertTextInRun("x");
            UpdateLayout();
        }
        var typing = sw.Elapsed.TotalMilliseconds / n;
        sw.Restart();
        UpdateStats();
        var stats = sw.Elapsed.TotalMilliseconds;
        return $"pages≈{PageStatus.Text}; avg edit+layout: {typing:F1} ms; stats refresh: {stats:F1} ms";
    }

    /// <summary>Dialogs to capture for visual review (--dialogshot). Also selects the first picture so its handles show.</summary>
    public IEnumerable<(string Name, Window Dialog)> CreateDialogsForScreenshot()
    {
        var img = DocHelpers.ImagesIn(new TextRange(Editor.Document.ContentStart, Editor.Document.ContentEnd)).FirstOrDefault();
        if (img?.Parent is InlineUIContainer c)
        {
            Editor.Focus();
            Editor.Selection.Select(c.ElementStart, c.ElementEnd);
            ScrollIntoView(c.ElementStart, alwaysToTop: true);
        }
        yield return ("font", new FontDialog(Editor));
        yield return ("paragraph", new ParagraphDialog(Editor.Selection.Start.Paragraph ?? Editor.CaretPosition.Paragraph));
        // Phase 5 (MainWindow.Search.cs / MainWindow.Proofing.cs): Find and Replace with More options, Go To, Word Count, Language.
        var find = new FindReplaceWindow(this);
        find.Loaded += (_, _) =>
        {
            find.ShowTab(FindTab.Replace, "the");
            find.ReplaceText = "a";
            find.SetOption("MatchCase", true);
            find.FindFormat = new FormatSpec { Bold = true };
            if (!find.MoreOptionsShown) typeof(FindReplaceWindow).GetMethod("SetMoreOptions", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)?.Invoke(find, new object[] { true });
        };
        yield return ("find", find);
        var goTo = new FindReplaceWindow(this);
        goTo.Loaded += (_, _) => { goTo.ShowTab(FindTab.GoTo, null); goTo.SetGoTo(GoToTarget.Page, ""); };
        yield return ("goto", goTo);
        Editor.CaretPosition = Editor.Document.ContentStart; // whole document, not the selected picture
        yield return ("wordcount", new WordCountDialog(CountWords, true, false));
        // Insert › Signature (MainWindow.Signature.cs): the drawing pad with a sample signature, and My Signatures
        var signature = new SignatureDialog(Signatures);
        var wave = Enumerable.Range(0, 160).Select(i => new Point(40 + i * 2.4, 120 + Math.Sin(i / 9.0) * 28 - i * 0.15)).ToList();
        signature.Pad.AddStroke(wave);
        signature.Pad.AddStroke(new[] { new Point(90, 160), new Point(250, 150), new Point(420, 156) });
        signature.SignatureName = "Work";
        yield return ("signature", signature);
        yield return ("signatures", new SignaturePickerDialog(Signatures));
        yield return ("language", new LanguageDialog(new[] { ("en-US", "English (United States)", true), ("en-GB", "English (United Kingdom)", true), ("fr-FR", "French (France)", true), ("de-DE", "German (Germany)", true) }, "en-US", false, false));
        yield return ("pdfopen", new PdfOpenChoiceDialog("Quarterly report.pdf"));
    }

    private static int ComputePages(DocumentPaginator paginator)
    {
        paginator.ComputePageCount();
        return paginator.PageCount;
    }
}
