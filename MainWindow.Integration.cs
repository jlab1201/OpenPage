using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml.Linq;
using OpenPage.Document;
using WP = DocumentFormat.OpenXml.Packaging;

namespace OpenPage;

/*
 * Phase 5 integration self-test: the four Phase 5 features (styles + multilevel lists, table tools, fields/TOC/captions/
 * cross-references, Find & Replace + proofing) were built separately; these steps exercise them together.
 * Decisions checked here:
 *  - Tab in a table cell always moves to the next/previous cell (Word); Ctrl+Tab inserts a tab character in a cell, and
 *    Alt+Shift+Right/Left (Word's Demote/Promote) change the list level anywhere, including in table cells.
 *  - Formatting is never tracked (Phase 4), so applying a table style while Track Changes is on adds no revision.
 *  - Replace inside a field result edits the cached result (like Word); the field code and structure stay, and the next
 *    F9 recalculates it.
 */
public partial class MainWindow
{
    partial void SelfTestIntegration(Action<string, Func<bool>> step, string folder)
    {
        var tests = Path.GetFullPath(Path.Combine(folder, ".."));
        void Pump() => Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
        string Text() => DocHelpers.PlainText(Editor.Document);
        string ParaText(Paragraph p) => FieldOps.PlainText(p.ContentStart, p.ContentEnd).Trim();
        Paragraph Para(string text) => DocHelpers.AllParagraphs(Editor.Document.Blocks)
            .FirstOrDefault(p => FieldOps.TocAt(p.ContentStart) == null && ParaText(p).Contains(text));
        void Caret(TextPointer p) { Editor.Focus(); p = p.GetInsertionPosition(LogicalDirection.Forward); Editor.Selection.Select(p, p); }
        Section Toc() => TocBuilder.TocSections(Editor.Document.Blocks).FirstOrDefault();
        List<Paragraph> Entries() => Toc() is Section s ? DocHelpers.AllParagraphs(s.Blocks).ToList() : new List<Paragraph>();
        void Save(string path) => FileFormats.Save(Editor.Document, _page, path, _sourcePackage, _sections, _review);
        static string BodyXml(string path)
        {
            using var pkg = WP.WordprocessingDocument.Open(path, false);
            return pkg.MainDocumentPart.Document.Body.OuterXml;
        }
        bool Bold(TableCell c) => DocHelpers.AllParagraphs(c.Blocks).First().FontWeight.ToOpenTypeWeight() >= 600
                                  || StyleOps.RunsOf(DocHelpers.AllParagraphs(c.Blocks).First()).All(r => r.FontWeight.ToOpenTypeWeight() >= 600);
        Color? Fore(TableCell c) => (StyleOps.RunsOf(DocHelpers.AllParagraphs(c.Blocks).First()).FirstOrDefault()?.Foreground as SolidColorBrush)?.Color;
        string CellText(TableCell c) => new TextRange(c.ContentStart, c.ContentEnd).Text.Trim();
        int Replace(string find, string with) => DocSearch.ReplaceAll(Editor, FindOptions.Simple(find), with, null, CurrentReplaceTracking());
        Table NewStyledTable(string[,] text, string styleId)
        {
            Formatting.InsertTable(Editor, text.GetLength(0), text.GetLength(1), _page.ContentWidth);
            var t = TableStyles.AllTables(Editor.Document.Blocks).First(x => TableOps.CurrentTable(Editor) == x);
            var map = new TableMap(t);
            for (int r = 0; r < text.GetLength(0); r++)
                for (int c = 0; c < text.GetLength(1); c++)
                    ((Paragraph)map.At(r, c).Blocks.FirstBlock).Inlines.Add(new Run(text[r, c]));
            Caret(map.At(1, 0).ContentStart);
            if (styleId != null) ApplyTableStyle(styleId);
            return t;
        }

        // ---- 1. TOC on styles.docx (heading numbering through the heading styles), Modify Heading 1 ----
        var stylesDoc = Path.Combine(tests, "styles.docx");
        if (File.Exists(stylesDoc))
        {
            SetDocument(FileFormats.Load(stylesDoc), stylesDoc);
            RepaginateNow(true);
            step("integration: TOC on styles.docx lists the numbered headings at their levels", () =>
            {
                Caret(Editor.Document.ContentStart);
                InsertToc(new TocOptions(), "Contents");
                var e = Entries();
                var texts = e.Select(ParaText).ToList();
                return e.Count == 4 && e.Select(p => p.Tag as string).SequenceEqual(new[] { "TOC1", "TOC2", "TOC2", "TOC1" })
                       && texts[0].Contains("Introduction") && texts[1].Contains("Scope") && texts[3].Contains("Second chapter");
            });
            step("integration: Modify Heading 1 style, then Update entire table keeps the entries", () =>
            {
                var sheet = CurrentSheet;
                var h1 = sheet.Find("Heading1");
                var edited = h1.Clone();
                edited.Props.Color = Colors.DarkRed;
                edited.Props.SizePt = 20;
                StyleOps.ModifyStyle(Editor, sheet, h1, edited);
                var red = (Para("Second chapter").Foreground as SolidColorBrush)?.Color == Colors.DarkRed
                          || StyleOps.RunsOf(Para("Second chapter")).All(r => (r.Foreground as SolidColorBrush)?.Color == Colors.DarkRed);
                UpdateToc(Toc(), entire: true);
                var e = Entries();
                return red && e.Count == 4 && e.Select(p => p.Tag as string).SequenceEqual(new[] { "TOC1", "TOC2", "TOC2", "TOC1" })
                       && Entries().All(p => (p.Foreground as SolidColorBrush)?.Color != Colors.DarkRed); // TOC entries don't take the heading look
            });
            step("integration: a new style based on Heading 1 is a TOC heading (outline level through the style sheet)", () =>
            {
                var sheet = CurrentSheet;
                var p = Para("Details");
                var style = new DocStyle { Id = "ChapterX", Name = "Chapter X", Type = "paragraph", BasedOn = "Heading1", QFormat = true };
                StyleOps.AddStyle(Editor, sheet, style, () => StyleOps.ApplyParagraphStyle(p, style, sheet));
                UpdateToc(Toc(), entire: true);
                var e = Entries();
                return e.Count == 4 && e[2].Tag as string == "TOC1" && ParaText(e[2]).Contains("Details");
            });
            step("integration: styles.docx with TOC + modified style saves schema-valid input and reopens", () =>
            {
                var path = Path.Combine(folder, "integ_styles_toc.docx");
                Save(path);
                var back = FileFormats.Load(path);
                return TocBuilder.TocSections(back.Doc.Blocks).Count() == 1 && FieldOps.Fields(back.Doc).Count(f => f.Name == "PAGEREF") == 4;
            });
        }

        // ---- 2. Find & Replace across a TOC result, a styled table, a tracked deletion and a comment range ----
        var complexDoc = Path.Combine(tests, "complex.docx");
        if (File.Exists(complexDoc))
        {
            SetDocument(FileFormats.Load(complexDoc), complexDoc);
            RepaginateNow(true);
            Table table = null;
            int comments = 0, revisions = 0, fields = 0;
            string deleted = null;
            step("integration: complex.docx + a styled table: setup", () =>
            {
                comments = _review.Comments.Count;
                revisions = RevisionOps.All(Editor.Document).Count;
                deleted = string.Join("|", RevisionOps.All(Editor.Document).Where(r => r.Info.Kind == RevisionKind.Delete).Select(r => r.Text));
                Caret(Editor.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward));
                EditingCommands.EnterParagraphBreak.Execute(null, Editor);
                table = NewStyledTable(new[,] { { "Name", "Details" }, { "Introduction", "something" }, { "Term", "Details here" } }, "GridTable4-Accent1");
                fields = FieldOps.Fields(Editor.Document).Count;
                var m = new TableMap(table);
                return comments == 2 && revisions >= 2 && Bold(m.At(0, 0)) && Fore(m.At(0, 0)) == Colors.White && Toc() != null;
            });
            step("integration: Replace All across TOC result, styled table, tracked deletion and comment ranges", () =>
            {
                var n = Replace("Details", "Particulars");
                var m = new TableMap(table);
                var toc = Toc();
                var nowDeleted = string.Join("|", RevisionOps.All(Editor.Document).Where(r => r.Info.Kind == RevisionKind.Delete).Select(r => r.Text));
                var ok = n >= 3 && toc != null && FieldOps.AsToc(toc)?.Code != null && Entries().Any(p => ParaText(p).Contains("Particulars"))
                         && FieldOps.Fields(Editor.Document).Count == fields
                         && CellText(m.At(0, 1)) == "Particulars" && Bold(m.At(0, 1)) && Fore(m.At(0, 1)) == Colors.White // header cell keeps the style look
                         && CellText(m.At(2, 1)) == "Particulars here" && !Bold(m.At(2, 1))
                         && nowDeleted == deleted && _review.Comments.Count == comments;
                if (!ok) throw new Exception($"n={n} fields {fields}->{FieldOps.Fields(Editor.Document).Count} del '{deleted}'->'{nowDeleted}' cell='{CellText(m.At(0, 1))}' bold={Bold(m.At(0, 1))} fore={Fore(m.At(0, 1))}");
                return true;
            });
            step("integration: replace inside a comment range keeps the range; F9 on the TOC restores entry text from the headings", () =>
            {
                var n = Replace("first comment", "1st comment");
                var path = Path.Combine(folder, "integ_complex_replace.docx");
                Save(path);
                var xml = BodyXml(path);
                var rangeOk = System.Text.RegularExpressions.Regex.Matches(xml, "commentRangeStart").Count == 2
                              && System.Text.RegularExpressions.Regex.Matches(xml, "commentRangeEnd").Count == 2 && xml.Contains("1st comment");
                // the TOC entries now quote the heading as renamed
                UpdateToc(Toc(), entire: true);
                var back = FileFormats.Load(path);
                return n == 1 && rangeOk && back.Review.Comments.Count == comments && RevisionOps.All(back.Doc).Count == revisions
                       && Entries().Any(p => ParaText(p).StartsWith("Particulars") || ParaText(p).Contains(" Particulars"));
            });
            step("integration: Replace in a field result edits the cached result, keeps the field; F9 recalculates", () =>
            {
                Caret(Editor.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward));
                EditingCommands.EnterParagraphBreak.Execute(null, Editor);
                var f = InsertFieldAtCaret("DATE \\@ \"yyyy\"");
                var year = DateTime.Now.ToString("yyyy");
                var before = FieldOps.Fields(Editor.Document).Count;
                var n = DocSearch.ReplaceAll(Editor, FindOptions.Simple(year), "1999", null, null, f.Span.ElementStart, f.Span.ElementEnd);
                var field = FieldOps.Fields(Editor.Document).LastOrDefault(x => x.Name == "DATE");
                var replaced = n == 1 && field?.ResultText == "1999" && FieldOps.Fields(Editor.Document).Count == before && field.Instruction.Contains("yyyy");
                UpdateFields(new[] { field }, false);
                return replaced && FieldOps.Fields(Editor.Document).Last(x => x.Name == "DATE").ResultText == year;
            });
        }

        // ---- 3. Table style while tracking; caption below a table; cross-reference renumbers after F9 ----
        NewDocument(force: true);
        Editor.Focus();
        Editor.Selection.Text = "Intro paragraph.";
        Caret(Editor.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward));
        EditingCommands.EnterParagraphBreak.Execute(null, Editor);
        Table tracked = null;
        FieldInfo xref = null;
        step("integration: table style applied while Track Changes is on (formatting is not tracked, one undo)", () =>
        {
            tracked = NewStyledTable(new[,] { { "Item", "Qty" }, { "pears", "3" } }, null);
            SetTrackRevisions(true);
            try
            {
                var revs = RevisionOps.All(Editor.Document).Count;
                Caret(new TableMap(tracked).At(1, 1).ContentStart);
                ApplyTableStyle("GridTable4-Accent1");
                var applied = TableOps.GetProps(tracked).StyleId == "GridTable4-Accent1" && Bold(new TableMap(tracked).At(0, 0));
                var noRevision = RevisionOps.All(Editor.Document).Count == revs;
                Editor.Undo();
                var undone = TableOps.GetProps(TableStyles.AllTables(Editor.Document.Blocks).First()).StyleId != "GridTable4-Accent1";
                Editor.Redo();
                tracked = TableStyles.AllTables(Editor.Document.Blocks).First();
                return applied && noRevision && undone && TableOps.GetProps(tracked).StyleId == "GridTable4-Accent1";
            }
            finally { SetTrackRevisions(false); }
        });
        step("integration: caption below the table, cross-reference to it", () =>
        {
            Caret(new TableMap(tracked).At(1, 0).ContentStart);
            var cap = InsertCaption("Table", false, ": Fruit");
            var below = tracked.NextBlock == cap && ParaText(cap) == "Table 1: Fruit";
            Caret(Editor.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward));
            EditingCommands.EnterParagraphBreak.Execute(null, Editor);
            Editor.Selection.Text = "See ";
            Editor.CaretPosition = Editor.Selection.End;
            xref = InsertCrossReference("Table", cap, "labelnumber", true);
            return below && xref?.ResultText == "Table 1";
        });
        step("integration: insert a captioned table before it, F9 renumbers the cross-reference", () =>
        {
            Caret(Para("Intro paragraph.").ContentEnd);
            EditingCommands.EnterParagraphBreak.Execute(null, Editor);
            var first = NewStyledTable(new[,] { { "A", "B" }, { "1", "2" } }, "TableGrid");
            Caret(new TableMap(first).At(0, 0).ContentStart);
            InsertCaption("Table", false, ": Letters");
            var captions = DocHelpers.AllParagraphs(Editor.Document.Blocks).Where(p => p.Tag as string == "Caption").Select(ParaText).ToList();
            Editor.SelectAll();
            UpdateSelectedFields(askToc: false);
            var r = FieldOps.Fields(Editor.Document).FirstOrDefault(f => f.Name == "REF");
            return captions.SequenceEqual(new[] { "Table 1: Letters", "Table 2: Fruit" }) && r?.ResultText == "Table 2";
        });
        step("integration: tracked table + captions + cross-reference save as a new file and reopen", () =>
        {
            var path = Path.Combine(folder, "integ_tables_fields_new.docx");
            FileFormats.Save(Editor.Document, _page, path, null, _sections, _review);
            var back = FileFormats.Load(path);
            return TableStyles.AllTables(back.Doc.Blocks).Count() == 2 && FieldOps.Fields(back.Doc).Count(f => f.Name == "SEQ") == 2
                   && FieldOps.Fields(back.Doc).First(f => f.Name == "REF").ResultText == "Table 2";
        });

        // ---- 4. Spelling pane vs field codes view; Word Count excludes field codes and tracked deletions ----
        NewDocument(force: true);
        Editor.Focus();
        Editor.Document.Blocks.Clear();
        Editor.Document.Blocks.Add(new Paragraph(new Run("Thiss line has a field: ")));
        Caret(Editor.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward));
        InsertFieldAtCaret("DATE \\@ \"yyyy\" \\* MERGEFORMAT");
        Editor.CaretPosition = Editor.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
        Editor.Selection.Text = " and removed words here.";
        Caret(Editor.Document.ContentStart); // no selection: Word Count counts the whole document
        step("integration: Word Count ignores field codes (shown or not) and tracked deletions", () =>
        {
            var plain = CountWords(false).Words; // Thiss line has a field: 2026 and removed words here. = 10
            ToggleAllFieldCodes();
            var withCodes = CountWords(false).Words;
            ToggleAllFieldCodes();
            var idx = new DocSearch(Editor.Document, includeDeleted: false);
            var r = idx.RangeOf(idx.FindAll(FindOptions.Simple("removed ")).First());
            using (Editor.DeclareChangeBlock())
                RevisionOps.TrackDelete(r.Start, r.End, "Tester", RevisionStore.KeyOf(new RevisionInfo(RevisionKind.Delete, "Tester", DateTime.Now)));
            var afterDelete = CountWords(false).Words;
            if (!(plain == 10 && withCodes == 10 && afterDelete == 9)) throw new Exception($"words {plain}/{withCodes}/{afterDelete}: '{Text()}'");
            return true;
        });
        step("integration: spelling pane with field codes shown checks the text, not the codes", () =>
        {
            ToggleAllFieldCodes();
            var codesShown = FieldCodesShown;
            SpellCheckBox.IsChecked = true;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (Editor.GetNextSpellingErrorPosition(Editor.Document.ContentStart, LogicalDirection.Forward) == null && sw.ElapsedMilliseconds < 8000) Pump();
            WaitForSpeller(300);
            Editor.CaretPosition = Editor.Document.ContentStart;
            ShowSpellingPane();
            var words = new List<string>();
            for (int guard = 0; guard < 10 && _proofIssue != null; guard++)
            {
                words.Add(_proofIssue.Word);
                _spellingPane.Click("Ignore Once");
            }
            CloseSpellingPane();
            var stillShown = FieldCodesShown == codesShown;
            ToggleAllFieldCodes();
            return codesShown == 1 && stillShown && FieldCodesShown == 0 && words.Contains("Thiss")
                   && !words.Any(w => w.Contains("MERGEFORMAT", StringComparison.OrdinalIgnoreCase) || w == "yyyy")
                   && FieldOps.Fields(Editor.Document).Count == 1;
        });

        // ---- 5. Multilevel list inside a table cell; Tab moves cells; Alt+Shift+Right demotes ----
        NewDocument(force: true);
        Editor.Focus();
        Formatting.InsertTable(Editor, 2, 2, _page.ContentWidth);
        var listTable = TableStyles.AllTables(Editor.Document.Blocks).First();
        step("integration: multilevel list inside a table cell (1. / 1.1.)", () =>
        {
            Caret(new TableMap(listTable).At(0, 0).ContentStart);
            Editor.Selection.Text = "Cell one";
            Editor.CaretPosition = Editor.Selection.End;
            ApplyMultilevel(ListOps.Outline());
            EditingCommands.EnterParagraphBreak.Execute(null, Editor);
            Editor.Selection.Text = "Cell nested";
            Editor.CaretPosition = Editor.Selection.End;
            Caret(Para("Cell nested").ContentStart);
            var tabIsList = ListTabApplies(); // false: Tab in a cell moves to the next cell (Word)
            ChangeListLevel(1);               // what Alt+Shift+Right / Increase Indent do
            var markers = ListOps.ComputeMarkers(Editor.Document);
            string M(string t) => markers.TryGetValue(Para(t), out var m) ? m.Text : null;
            return !tabIsList && M("Cell one") == "1." && M("Cell nested") == "1.1." && DocHelpers.FindAncestor<TableCell>(Para("Cell nested")) != null;
        });
        step("integration: Tab in a cell list item moves to the next cell; Ctrl+Tab inserts a tab", () =>
        {
            var cell = new TableMap(listTable).At(0, 0);
            Caret(Para("Cell nested").ContentStart);
            MoveToCell(cell, 1);
            var moved = Formatting.CurrentCell(Editor) == new TableMap(listTable).At(0, 1);
            Editor.Selection.Text = "\t"; // the Ctrl+Tab action
            return moved && CellText(new TableMap(listTable).At(0, 1)) == "" && new TextRange(new TableMap(listTable).At(0, 1).ContentStart, new TableMap(listTable).At(0, 1).ContentEnd).Text.Contains('\t');
        });
        step("integration: list in a table cell saves and reopens (new file)", () =>
        {
            var path = Path.Combine(folder, "integ_cell_list.docx");
            FileFormats.Save(Editor.Document, _page, path, null, _sections, _review);
            var back = FileFormats.Load(path);
            var cellParas = DocHelpers.AllParagraphs(back.Doc.Blocks).Where(p => DocHelpers.FindAncestor<TableCell>(p) != null && ListOps.ListOf(p) != null).ToList();
            var markers = ListOps.ComputeMarkers(back.Doc);
            return cellParas.Count == 2 && cellParas.Select(p => markers.TryGetValue(p, out var m) ? m.Text : null).SequenceEqual(new[] { "1.", "1.1." });
        });

        // ---- 6. Every test document: mixed edits in preserve mode, save, reopen without loss ----
        foreach (var name in new[] { "sample", "complex", "headers", "comments", "notes", "revisions", "fields", "styles", "tables" })
        {
            var src = Path.Combine(tests, name + ".docx");
            if (!File.Exists(src)) continue;
            step($"integration: {name}.docx mixed edits (style, table, TOC, replace) save preserve-mode and reopen", () =>
            {
                var loaded = FileFormats.Load(src);
                SetDocument(loaded, src);
                RepaginateNow(true);
                var counts = (_review.Comments.Count, _review.Footnotes.Count, _review.Endnotes.Count, RevisionOps.All(Editor.Document).Count);
                // style change: Heading 2 on the last plain paragraph outside tables/lists/TOC
                var target = DocHelpers.AllParagraphs(Editor.Document.Blocks).LastOrDefault(p => p.Parent is FlowDocument or Section && FieldOps.TocAt(p.ContentStart) == null
                                                                                              && ParaText(p).Length > 3 && p.Tag == null && RevisionOps.All(Editor.Document).All(r => r.Start.Paragraph != p));
                if (target != null) StyleOps.ApplyParagraphStyle(target, CurrentSheet.Find("Heading2") ?? CurrentSheet.DefaultParagraph, CurrentSheet);
                // table edit: a row below the first row of the first table
                if (TableStyles.AllTables(Editor.Document.Blocks).FirstOrDefault() is Table t)
                {
                    Caret(new TableMap(t).At(0, 0).ContentStart);
                    TableOps.InsertRows(Editor, below: true);
                }
                if (Toc() is Section toc) UpdateToc(toc, entire: true);
                Replace("the", "the"); // a no-op replace must not disturb anything
                Replace("and", "&");
                // revisions.docx has Track Changes on, so the replace adds tracked changes: compare with the edited document
                var orig = counts;
                counts = (_review.Comments.Count, _review.Footnotes.Count, _review.Endnotes.Count, RevisionOps.All(Editor.Document).Count);
                if (!_review.TrackRevisions && counts != orig) throw new Exception($"edits changed counts {orig} -> {counts}");
                var path = Path.Combine(folder, $"integ_{name}.docx");
                Save(path);
                var back = FileFormats.Load(path);
                var after = (back.Review.Comments.Count, back.Review.Footnotes.Count, back.Review.Endnotes.Count, RevisionOps.All(back.Doc).Count);
                if (after != counts) throw new Exception($"counts {counts} -> {after}");
                return !DocHelpers.PlainText(back.Doc).Contains(" and ") || DocHelpers.PlainText(back.Doc).Contains(" & ");
            });
        }

        // ---- 7. Undo stress: 10 mixed operations, undo all, redo all ----
        var sampleDoc = Path.Combine(tests, "sample.docx");
        if (File.Exists(sampleDoc))
        {
            step("integration: 10 mixed operations, undo all -> same text and body XML; redo all -> same result", () =>
            {
                SetDocument(FileFormats.Load(sampleDoc), sampleDoc);
                RepaginateNow(true);
                var before = Path.Combine(folder, "integ_undo_before.docx");
                Save(before);
                var originalText = Text();
                var paras = DocHelpers.AllParagraphs(Editor.Document.Blocks).Where(p => p.Parent is FlowDocument && ParaText(p).Length > 10).ToList();
                var ops = new List<(string Name, Action Do)>
                {
                    ("type", () => { Caret(paras[0].ContentStart); Editor.Selection.Text = "Typed. "; Editor.CaretPosition = Editor.Selection.End; }),
                    ("bold", () => { var p = paras[1]; Editor.Selection.Select(p.ContentStart.GetInsertionPosition(LogicalDirection.Forward), p.ContentEnd.GetInsertionPosition(LogicalDirection.Backward)); Bold_Click(null, null); }),
                    ("heading", () => { Caret(paras[1].ContentStart); ApplyDocStyle(CurrentSheet.Find("Heading2")); }),
                    ("table", () => { Caret(Editor.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward)); Formatting.InsertTable(Editor, 2, 2, _page.ContentWidth); }),
                    ("table style", () => ApplyTableStyle("GridTable4-Accent1")),
                    ("caption", () => InsertCaption("Table", false, ": Undo")),
                    ("field", () => InsertFieldAtCaret("DATE")),
                    ("replace", () => Replace("Typed", "TYPED")), // the text typed by the first operation: always a hit
                    ("toc", () => { Caret(Editor.Document.ContentStart); InsertToc(new TocOptions(), "Contents"); }),
                    ("modify style", () => { var h2 = CurrentSheet.Find("Heading2"); var e = h2.Clone(); e.Props.Color = Colors.Green; StyleOps.ModifyStyle(Editor, CurrentSheet, h2, e); }),
                };
                var texts = new List<string> { originalText };
                var units = new List<int> { UndoSwitch.Count(Editor.Document) };
                foreach (var op in ops) { op.Do(); EmbeddedRepair.Flush(Editor); texts.Add(Text()); units.Add(UndoSwitch.Count(Editor.Document)); }
                var unitLog = string.Join(",", units);
                var finalText = Text();
                var log = new List<string>();
                for (int i = ops.Count - 1; i >= 0; i--)
                {
                    Editor.Undo();
                    EmbeddedRepair.Flush(Editor);
                    if (Text() != texts[i]) log.Add($"undo of '{ops[i].Name}' doesn't restore the text ({Text().Length} vs {texts[i].Length}, units {UndoSwitch.Count(Editor.Document)})");
                }
                var after = Path.Combine(folder, "integ_undo_after.docx");
                Save(after);
                var same = XNode.DeepEquals(XElement.Parse(BodyXml(before)), XElement.Parse(BodyXml(after)));
                if (!same) log.Add("body XML differs after undo");
                for (int i = 0; i < ops.Count; i++) { Editor.Redo(); EmbeddedRepair.Flush(Editor); }
                if (Text() != finalText) log.Add("redo all doesn't restore the final text");
                if (log.Count > 0) throw new Exception("units " + unitLog + ": " + string.Join("; ", log));
                return true;
            });
        }
        step("ribbon tabs are clickable (nothing covers the tab headers)", () =>
        {
            NewDocument(force: true);
            UpdateLayout();
            var blocked = new List<string>();
            foreach (var tab in Ribbon.Items.OfType<TabItem>().Where(t => t.IsVisible))
            {
                var center = tab.TranslatePoint(new Point(tab.ActualWidth / 2, tab.ActualHeight / 2), this);
                var hit = InputHitTest(center) as DependencyObject;
                var owner = hit;
                while (owner != null && owner != tab) owner = VisualTreeHelper.GetParent(owner) ?? LogicalTreeHelper.GetParent(owner);
                if (owner != tab) blocked.Add($"{tab.Header} covered by {hit?.GetType().Name ?? "nothing"} ({(hit as FrameworkElement)?.Name})");
            }
            // A real click: TabItem selects itself on MouseLeftButtonDown; the selection must survive the follow-up work.
            foreach (var tab in Ribbon.Items.OfType<TabItem>().Where(t => t.IsVisible).ToList())
            {
                tab.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left)
                    { RoutedEvent = System.Windows.Input.Mouse.PreviewMouseDownEvent, Source = tab });
                tab.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left)
                    { RoutedEvent = UIElement.MouseLeftButtonDownEvent, Source = tab });
                Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                UpdateLayout();
                Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                if (Ribbon.SelectedItem != tab) blocked.Add($"click on {tab.Header} selected {(Ribbon.SelectedItem as TabItem)?.Header}");
            }
            Ribbon.SelectedIndex = 0;
            if (blocked.Count > 0) throw new Exception(string.Join("; ", blocked));
            return true;
        });
        step("bullets without a list definition keep their glyphs after save + reopen", () =>
        {
            NewDocument(force: true);
            Editor.Selection.Text = "Disc bullet";
            Formatting.SetListMarker(Editor, TextMarkerStyle.Disc);
            var path = Path.Combine(folder, "integ_bullets.docx");
            FileFormats.Save(Editor.Document, _page, path);
            using (var pkg = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(path, false))
            {
                var texts = pkg.MainDocumentPart.NumberingDefinitionsPart.Numbering
                    .Descendants<DocumentFormat.OpenXml.Wordprocessing.LevelText>().Select(t => t.Val?.Value).ToList();
                if (texts.Count == 0 || texts.Any(string.IsNullOrEmpty)) return false; // empty lvlText = invisible bullets in Word
            }
            var back = FileFormats.Load(path).Doc.Blocks.OfType<List>().FirstOrDefault();
            return back != null && back.MarkerStyle == TextMarkerStyle.Disc;
        });
        _dirty = false;
    }
}
