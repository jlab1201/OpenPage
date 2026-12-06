using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Threading;
using OpenPage.Document;

namespace OpenPage;

/*
 * Undo/redo repair of embedded elements (pictures, opaque OOXML placeholders) in every editor; the mechanism is
 * Document/EmbeddedRepair.cs. Body: keys are given in SetDocument (Stamp) and to added content (Attach, repairs run as a
 * page-layout change: no undo unit, no dirty flag). Header/footer, note and comment boxes are stamped and attached
 * where they are created (MainWindow.HeaderFooter.cs, MainWindow.Notes.cs, Controls/CommentsPane.cs).
 * Saving repairs whatever is still pending first; anything the writer still had to skip is reported in the status bar.
 * Copies: Editor_Copying (MainWindow.Pages.cs) marks the body's XamlPackage, the other editors' Attach does it for them;
 * print/PDF copies are marked and restored in CreatePagedPaginator.
 */
public partial class MainWindow
{
    private void InitUndoRepair()
    {
        EmbeddedRepair.Attach(Editor, WithPageLayoutChange, copyHandler: false); // Editor_Copying marks copies (MainWindow.Pages.cs)
        EmbeddedRepair.Repaired += (box, _) =>
        {
            if (box == Editor) SchedulePagination();
        };
    }

    /// <summary>Applies pending repairs in every open editor and re-checks the whole body (before saving).</summary>
    private void RepairEmbeddedNow()
    {
        CommitShapeTextEdit(); // text typed into a shape goes into the document first (MainWindow.Shapes.cs)
        foreach (var box in new[] { Editor, _hfBox, _noteBox, _commentBox })
            EmbeddedRepair.Flush(box);
        EmbeddedRepair.RepairAll(Editor.Document, WithPageLayoutChange);
        if (_hfBox != null) EmbeddedRepair.RepairAll(_hfBox.Document);
        if (_noteBox != null) EmbeddedRepair.RepairAll(_noteBox.Document);
        if (_commentBox != null) EmbeddedRepair.RepairAll(_commentBox.Document);
    }

    /// <summary>Status bar warning when the writer had to leave out elements it couldn't restore.</summary>
    private void WarnSkippedEmbedded()
    {
        var n = EmbeddedRepair.SkippedOnSave;
        if (n == 0) return;
        Flash($"Saved, but {n} embedded item{(n == 1 ? "" : "s")} (picture or kept document content) couldn't be restored after Undo and {(n == 1 ? "was" : "were")} left out.");
    }

    #region Self-test

    partial void SelfTestUndoRepair(Action<string, Func<bool>> step, string folder)
    {
        var tests = Path.GetFullPath(Path.Combine(folder, ".."));
        void Pump() => Dispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
        TextRange Find(string text) => new DocSearch(Editor.Document).FindAll(text, true).FirstOrDefault();
        static int Count(string xml, string token) => Regex.Matches(xml, Regex.Escape(token)).Count;
        static string PartsXml(string path, bool headers)
        {
            using var pkg = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(path, false);
            var main = pkg.MainDocumentPart;
            return headers ? string.Concat(main.HeaderParts.Select(h => h.Header.OuterXml)) : main.Document.Body.OuterXml;
        }
        string SaveXml(string name, bool headers = false)
        {
            var p = Path.Combine(folder, name);
            FileFormats.Save(Editor.Document, _page, p, _sourcePackage, _sections, _review);
            return PartsXml(p, headers);
        }
        bool SameCounts(string a, string b, string[] tokens) => tokens.All(t => Count(a, t) == Count(b, t) && Count(a, t) > 0);

        // Deletes a range, undoes (optionally redo + undo again), saves, and compares element counts with the baseline.
        string baseline = null, baseText = null;
        bool DeleteUndo(string name, TextPointer start, TextPointer end, string[] tokens, bool redo = false)
        {
            Editor.Focus();
            Editor.Selection.Select(start, end);
            EditingCommands.Delete.Execute(null, Editor);
            Pump();
            var deleted = SaveXml($"undo_{name}_deleted.docx");
            var removed = tokens.All(t => Count(deleted, t) < Count(baseline, t));
            Editor.Undo();
            Pump();
            if (redo)
            {
                Editor.Redo();
                Pump();
                var redone = SaveXml($"undo_{name}_redone.docx");
                removed &= tokens.All(t => Count(redone, t) < Count(baseline, t));
                Editor.Undo();
                Pump();
            }
            var after = SaveXml($"undo_{name}.docx");
            return removed && SameCounts(baseline, after, tokens) && DocHelpers.PlainText(Editor.Document) == baseText;
        }

        var complex = Path.Combine(tests, "complex.docx");
        if (File.Exists(complex))
        {
            step("undo repair: complex.docx baseline", () =>
            {
                OpenFile(complex);
                baseline = SaveXml("undo_baseline.docx");
                baseText = DocHelpers.PlainText(Editor.Document);
                return baseline.Contains("m:oMath") && baseline.Contains("w:bookmarkStart");
            });
            step("undo repair: bookmarks + fields come back after delete/undo", () =>
            {
                var start = Find("Start of the glossary range").End;
                var end = Find("pages, printed").End.Paragraph.ContentEnd;
                return DeleteUndo("bookmarks", start, end, new[] { "w:bookmarkStart", "w:bookmarkEnd", "w:fldChar", "w:instrText" });
            });
            step("undo repair: equations come back after delete/undo", () =>
            {
                var start = Find("Inline equation").Start;
                var end = ((Paragraph)Find("in a sentence").End.Paragraph.NextBlock).ContentEnd;
                return DeleteUndo("equation", start, end, new[] { "m:oMath" });
            });
            step("undo repair: text box + shape placeholders come back after delete/undo", () =>
            {
                // The text box is an editable shape since Insert › Shapes (MainWindow.Shapes.cs): a square-wrapped shape is shown
                // (in a Figure) at the start of its paragraph, like a wrapped picture, so the whole paragraph is deleted.
                var r = Find("A text box floats");
                return DeleteUndo("drawing", r.Start.Paragraph.ContentStart, r.Start.Paragraph.ContentEnd, new[] { "wps:wsp", "w:txbxContent", "v:oval" });
            });
            step("undo repair: pictures (inline + floating) come back after delete/undo", () =>
            {
                var start = Find("EMF picture").Start;
                var end = ((Paragraph)start.Paragraph.NextBlock).ContentEnd;
                return DeleteUndo("pictures", start, end, new[] { "pic:pic", "a:blip", "wp:anchor" })
                       && DocHelpers.ImagesIn(new TextRange(Editor.Document.ContentStart, Editor.Document.ContentEnd)).All(i => i.Tag is ImageData);
            });
            step("undo repair: redo deletes again, undo restores again (equation)", () =>
            {
                var start = Find("Inline equation").Start;
                var end = Find("in a sentence").End;
                return DeleteUndo("redo", start, end, new[] { "m:oMath" }, redo: true);
            });
            step("undo repair: picture inserted in a table cell: undo/redo of the insert, delete/undo of the cell", () =>
            {
                var pic = Path.Combine(folder, "pic.png");
                var cell = DocHelpers.FindAncestor<TableCell>(Find("B3").Start.Paragraph);
                Editor.Focus();
                Editor.CaretPosition = Find("B3").End;
                InsertPictureFile(pic);
                Pump();
                Image Pic() => DocHelpers.ImagesIn(new TextRange(cell.ContentStart, cell.ContentEnd)).FirstOrDefault();
                var inserted = Pic() != null;
                Editor.Undo();
                Pump();
                var undone = Pic() == null;
                Editor.Redo();
                Pump();
                var redone = Pic() is { Tag: ImageData };
                var withPic = SaveXml("undo_cellpic_base.docx");
                var savedBaseline = (baseline, baseText);
                (baseline, baseText) = (withPic, DocHelpers.PlainText(Editor.Document));
                var ok = DeleteUndo("cellpic", cell.ContentStart, cell.ContentEnd, new[] { "pic:pic" }) && Pic() is { Tag: ImageData d } && d.Bytes.SequenceEqual(File.ReadAllBytes(pic));
                (baseline, baseText) = savedBaseline;
                Editor.Undo(); // the inserted picture
                Pump();
                return inserted && undone && redone && ok && Pic() == null;
            });
        }

        if (File.Exists(complex))
        {
            // Copy/cut/paste the way WPF does it (data object, Copying event, Pasting event, XamlPackage insert), without
            // the system clipboard, which other programs may hold.
            DataObject Copy(TextPointer s, TextPointer e)
            {
                Editor.Selection.Select(s, e); // what Copy/Cut/drag serialize
                var data = new DataObject();
                var ms = new MemoryStream();
                new TextRange(s, e).Save(ms, DataFormats.XamlPackage);
                ms.Position = 0;
                data.SetData(DataFormats.XamlPackage, ms);
                Editor.RaiseEvent(new DataObjectCopyingEventArgs(data, false));
                return data;
            }
            void Paste(DataObject data, TextPointer at)
            {
                Editor.RaiseEvent(new DataObjectPastingEventArgs(data, false, DataFormats.XamlPackage));
                var ms = (Stream)data.GetData(DataFormats.XamlPackage);
                ms.Position = 0;
                Editor.BeginChange();
                new TextRange(at, at).Load(ms, DataFormats.XamlPackage);
                Editor.EndChange();
                Pump();
            }
            TextPointer End() => Editor.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
            bool AllPicturesKeepData() => DocHelpers.ImagesIn(new TextRange(Editor.Document.ContentStart, Editor.Document.ContentEnd)).All(i => i.Tag is ImageData);

            step("undo repair: cut + paste moves bookmarks and field codes (none lost, none duplicated)", () =>
            {
                OpenFile(complex);
                var before = SaveXml("clip_base.docx");
                var start = Find("Start of the glossary range").End;
                var end = Find("pages, printed").End.Paragraph.ContentEnd;
                var data = Copy(start, end);
                var marked = data.GetDataPresent(EmbeddedRepair.ClipFormat);
                Editor.Selection.Select(start, end);
                EditingCommands.Delete.Execute(null, Editor); // the cut's delete
                Pump();
                Paste(data, End());
                var after = SaveXml("clip_cut.docx");
                return marked && SameCounts(before, after, new[] { "w:bookmarkStart", "w:bookmarkEnd", "w:fldChar", "w:instrText" })
                       && DocHelpers.PlainText(Editor.Document).Contains("Term A means something.");
            });
            step("undo repair: copy + paste duplicates equations, drawings and pictures (with their data), not bookmarks", () =>
            {
                OpenFile(complex);
                var before = SaveXml("clip_base.docx");
                var eq = Find("Inline equation").Start;
                var eqData = Copy(eq, Find("A text box floats").Start.Paragraph.ContentEnd);
                var pics = Find("EMF picture").Start;
                var picData = Copy(pics, pics.Paragraph.ContentEnd);
                var bm = Copy(Find("Start of the glossary range").End, Find("pages, printed").End.Paragraph.ContentEnd);
                Paste(eqData, End());
                Paste(picData, End());
                Paste(bm, End());
                var after = SaveXml("clip_copy.docx");
                bool Twice(string t) => Count(after, t) == 2 * Count(before, t) && Count(before, t) > 0;
                return Twice("<m:oMath") && Twice("<wps:wsp") && Count(after, "<pic:pic") == Count(before, "<pic:pic") + 2
                       && SameCounts(before, after, new[] { "w:bookmarkStart", "w:bookmarkEnd" }) && AllPicturesKeepData();
            });
            step("undo repair: Ctrl+X / Ctrl+V through the system clipboard moves an equation and a picture", () =>
            {
                OpenFile(complex);
                var before = SaveXml("clip_base.docx");
                // The system clipboard is shared with every other program: retry while it is busy or was overwritten.
                for (int attempt = 0; attempt < 10; attempt++)
                {
                    Editor.Focus();
                    Editor.Selection.Select(Find("Inline equation").Start, Find("PNG picture").End.Paragraph.ContentEnd);
                    var text = DocHelpers.PlainText(Editor.Document);
                    try { ApplicationCommands.Cut.Execute(null, Editor); }
                    catch (System.Runtime.InteropServices.ExternalException) { }
                    bool ours;
                    try { ours = Clipboard.ContainsData(EmbeddedRepair.ClipFormat); }
                    catch (System.Runtime.InteropServices.ExternalException) { ours = false; }
                    if (!ours)
                    {
                        if (DocHelpers.PlainText(Editor.Document) != text) Editor.Undo();
                        System.Threading.Thread.Sleep(150);
                        continue;
                    }
                    Editor.CaretPosition = End();
                    ApplicationCommands.Paste.Execute(null, Editor);
                    Pump();
                    var after = SaveXml("clip_system.docx");
                    return SameCounts(before, after, new[] { "<m:oMath", "<wps:wsp", "<pic:pic", "w:txbxContent" }) && AllPicturesKeepData()
                           && DocHelpers.PlainText(Editor.Document).Contains("Inline equation");
                }
                File.WriteAllText(Path.Combine(folder, "undo_clipboard_skipped.txt"), "The system clipboard stayed locked; the simulated clipboard steps cover the same path.");
                return true;
            });
            step("undo repair: undo of a paste, redo of the paste (pasted equation survives)", () =>
            {
                var before = SaveXml("clip_paste_base.docx");
                var eq = Find("Inline equation").Start;
                Paste(Copy(eq, Find("in a sentence").End), End());
                var pasted = Count(SaveXml("clip_pasted.docx"), "<m:oMath");
                Editor.Undo();
                Pump();
                var undone = Count(SaveXml("clip_unpasted.docx"), "<m:oMath");
                Editor.Redo();
                Pump();
                var redone = Count(SaveXml("clip_repasted.docx"), "<m:oMath");
                var n = Count(before, "<m:oMath");
                return pasted == n + 1 && undone == n && redone == n + 1;
            });
            step("undo repair: the copy marks leave the document unchanged; another process's paste keeps pictures, drops placeholders", () =>
            {
                OpenFile(complex);
                var before = SaveXml("clip_base.docx");
                var data = Copy(Editor.Document.ContentStart, Editor.Document.ContentEnd);
                var unchanged = SaveXml("clip_after_copy.docx") == before && !_dirty
                                && DocHelpers.ImagesIn(new TextRange(Editor.Document.ContentStart, Editor.Document.ContentEnd)).All(i => double.IsPositiveInfinity(i.MaxHeight));
                data.SetData(EmbeddedRepair.ClipFormat, "another process");
                var at = Find("Landscape section").Start;
                Paste(data, at);
                var after = SaveXml("clip_foreign.docx");
                var images = DocHelpers.ImagesIn(new TextRange(Editor.Document.ContentStart, Editor.Document.ContentEnd)).ToList();
                return unchanged && Count(after, "<pic:pic") == 2 * Count(before, "<pic:pic") && Count(after, "<m:oMath") == Count(before, "<m:oMath")
                       && images.All(i => double.IsPositiveInfinity(i.MaxHeight) && i.Width > 1);
            });
            step("undo repair: print copy shows equations, drawings and pictures", () =>
            {
                OpenFile(complex);
                var source = EmbeddedRepair.Containers(Editor.Document).Select(EmbeddedRepair.ChildOf).Where(c => c is OpaqueElement { Kind: OpaqueKind.Equation or OpaqueKind.Drawing } or Image).Count();
                FlowDocument copy;
                string token;
                using (EmbeddedRepair.MarkForCopy(Editor.Document, Editor.Document.ContentStart, Editor.Document.ContentEnd, WithPageLayoutChange, null, out token))
                    copy = DocHelpers.Clone(Editor.Document);
                EmbeddedRepair.RestoreMarks(copy, token);
                var printed = EmbeddedRepair.Containers(copy).Select(EmbeddedRepair.ChildOf).Where(c => c is OpaqueElement { Kind: OpaqueKind.Equation or OpaqueKind.Drawing } or Image { Tag: ImageData }).Count();
                return source >= 7 && printed == source && CreatePaginator() is DocumentPaginator dp && ComputePages(dp) >= 2;
            });
        }

        step("undo repair: save skips (and reports) an element that was never repaired", () =>
        {
            NewDocument(force: true);
            var p = (Paragraph)Editor.Document.Blocks.FirstBlock;
            p.Inlines.Add(new Run("Lost element: "));
            p.Inlines.Add(new InlineUIContainer(new Grid()));
            Pump();
            var path = Path.Combine(folder, "undo_skipped.docx");
            var saved = SaveTo(path);
            var xml = PartsXml(path, false);
            return saved && EmbeddedRepair.SkippedOnSave == 1 && MessageStatus.Text.Contains("left out") && xml.Contains("Lost element")
                   && FileFormats.Load(path).Doc != null;
        });

        step("undo repair: block-level picture (BlockUIContainer) comes back after delete/undo", () =>
        {
            NewDocument(force: true);
            Editor.Focus();
            var bytes = File.ReadAllBytes(Path.Combine(folder, "pic.png"));
            var doc = Editor.Document;
            ((Paragraph)doc.Blocks.FirstBlock).Inlines.Add(new Run("Before the block picture."));
            doc.Blocks.Add(new BlockUIContainer(DocHelpers.CreateImage(bytes, "image/png", 40, 40)));
            doc.Blocks.Add(new Paragraph(new Run("After the block picture.")));
            Pump();
            Editor.Selection.Select(Find("the block picture").End, Find("After the").End);
            EditingCommands.Delete.Execute(null, Editor);
            Pump();
            var gone = !doc.Blocks.OfType<BlockUIContainer>().Any();
            Editor.Undo();
            Pump();
            var path = Path.Combine(folder, "undo_block.docx");
            FileFormats.Save(doc, _page, path);
            return gone && doc.Blocks.OfType<BlockUIContainer>().SingleOrDefault()?.Child is Image { Tag: ImageData d } && d.Bytes.SequenceEqual(bytes)
                   && Count(PartsXml(path, false), "<pic:pic") == 1;
        });

        var headers = Path.Combine(tests, "headers.docx");
        if (File.Exists(headers))
        {
            step("undo repair: header editor: picture comes back after delete/undo", () =>
            {
                OpenFile(headers);
                const string Filler = "Undo repair filler text that makes the first section long enough to span several pages. ";
                Editor.CaretPosition = Editor.Document.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
                Editor.Selection.Text = string.Join(Environment.NewLine, Enumerable.Range(1, 24).Select(i => $"Filler {i}: " + string.Concat(Enumerable.Repeat(Filler, 9))));
                RepaginateNow(true);
                var before = SaveXml("undo_hf_base.docx", headers: true);
                var page = _pages.FindIndex(p => p.Header?.Document is FlowDocument d && DocHelpers.ImagesIn(new TextRange(d.ContentStart, d.ContentEnd)).Any());
                if (page < 0) return false;
                BeginHeaderFooterEdit(page, HeaderFooterKind.Header);
                var box = _hfBox;
                box.SelectAll();
                EditingCommands.Delete.Execute(null, box);
                Pump();
                var gone = !DocHelpers.ImagesIn(new TextRange(box.Document.ContentStart, box.Document.ContentEnd)).Any();
                box.Undo();
                Pump();
                var back = DocHelpers.ImagesIn(new TextRange(box.Document.ContentStart, box.Document.ContentEnd)).FirstOrDefault() is { Tag: ImageData };
                EndHeaderFooterEdit();
                var after = SaveXml("undo_hf.docx", headers: true);
                return gone && back && SameCounts(before, after, new[] { "pic:pic", "a:blip" });
            });
        }
    }

    #endregion
}
