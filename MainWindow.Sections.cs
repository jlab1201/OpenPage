using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using OpenPage.Document;

namespace OpenPage;

/// <summary>Layout › Breaks, and keeping section breaks consistent while editing (see SectionOps).</summary>
public partial class MainWindow
{
    private void InitSections()
    {
        Editor.PreviewKeyDown += Sections_PreviewKeyDown;
    }

    #region Breaks

    private void Breaks_Click(object sender, RoutedEventArgs e) => ShowMenu((FrameworkElement)sender,
        ("Page", () => { Formatting.InsertPageBreak(Editor); MarkDirty(); }),
        (null, null),
        ("Section Break: Next Page", () => InsertSectionBreak(SectionStart.NextPage)),
        ("Section Break: Continuous", () => InsertSectionBreak(SectionStart.Continuous)),
        ("Section Break: Even Page", () => InsertSectionBreak(SectionStart.EvenPage)),
        ("Section Break: Odd Page", () => InsertSectionBreak(SectionStart.OddPage)));

    private void InsertSectionBreak(SectionStart start)
    {
        if (SectionOps.InsertSectionBreak(Editor, _sections, start)) MarkDirty();
        else Flash("A section break can't be inserted inside a table.");
        Editor.Focus();
    }

    #endregion

    #region Editing around section breaks

    /// <summary>
    /// Enter copies a section break to both halves of the paragraph, and merging paragraphs keeps the wrong one's
    /// section; fix both up right after the key has been handled (see SectionOps).
    /// </summary>
    private void Sections_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Handled) return;
        SectionOps.PendingMerge pending = null;
        var normalize = false;
        switch (e.Key)
        {
            case Key.Delete:
                pending = SectionOps.PrepareMerge(Editor, true);
                break;
            case Key.Back:
                pending = SectionOps.PrepareMerge(Editor, false);
                break;
            case Key.Enter:
                normalize = Editor.Selection.Start.Paragraph is Paragraph p && DocumentSections.GetSection(p) != null;
                if (!Editor.Selection.IsEmpty) pending = SectionOps.PrepareMerge(Editor, true);
                break;
            default:
                // Typing, cutting or pasting over a selection that spans a section break.
                if (!Editor.Selection.IsEmpty) pending = SectionOps.PrepareMerge(Editor, true);
                break;
        }
        if (pending == null && !normalize) return;
        var doc = Editor.Document;
        if (Keyboard.Modifiers == ModifierKeys.None && e.Key is Key.Delete or Key.Back or Key.Enter)
        {
            // Run the edit here so the fix-up lands in the same undo unit (one Ctrl+Z undoes both).
            e.Handled = true;
            Editor.BeginChange();
            try
            {
                var command = e.Key switch { Key.Delete => EditingCommands.Delete, Key.Back => EditingCommands.Backspace, _ => EditingCommands.EnterParagraphBreak };
                command.Execute(null, Editor);
                if (pending != null) SectionOps.FinishMerge(_sections, doc, pending);
                if (normalize) SectionOps.Normalize(_sections, doc);
            }
            finally
            {
                Editor.EndChange();
            }
            return;
        }
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (Editor.Document != doc) return;
            if (pending != null) SectionOps.FinishMerge(_sections, doc, pending);
            if (normalize) SectionOps.Normalize(_sections, doc);
        });
    }

    #endregion

    #region Self-test

    private static int SchemaErrors(string path)
    {
        using var pkg = WordprocessingDocument.Open(path, false);
        return new OpenXmlValidator(FileFormatVersions.Office2019).Validate(pkg).Count();
    }

    private static string Text(HeaderFooterContent c) => c == null ? "" : DocHelpers.PlainText(c.Document);

    private static List<Run> FieldRuns(FlowDocument doc) =>
        DocHelpers.AllParagraphs(doc.Blocks).SelectMany(p => p.Inlines).SelectMany(Runs)
            .Where(r => DocumentSections.GetFieldCode(r) != null).ToList();

    private static IEnumerable<Run> Runs(Inline i) => i switch
    {
        Run r => new[] { r },
        Span s => s.Inlines.SelectMany(Runs),
        _ => Enumerable.Empty<Run>(),
    };

    partial void SelfTestSections(Action<string, Func<bool>> step, string folder)
    {
        const HeaderFooterKind H = HeaderFooterKind.Header, F = HeaderFooterKind.Footer;
        TextPointer Find(string text) => new DocSearch(Editor.Document).FindAll(text, true).FirstOrDefault()?.Start;

        var headers = Path.GetFullPath(Path.Combine(folder, "..", "headers.docx"));
        if (File.Exists(headers))
        {
            List<SectionInfo> ordered = null;
            step("sections: load headers.docx (3 sections)", () =>
            {
                var loaded = FileFormats.Load(headers);
                SetDocument(loaded, headers);
                ordered = _sections.Ordered(Editor.Document);
                return ordered.Count == 3 && ReferenceEquals(_sections.Final.Page, _page) && ReferenceEquals(loaded.Sections.Final.Page, loaded.Page)
                       && !_preserved.Any(s => s.Contains("header") || s.Contains("section"));
            });
            step("sections: page setup, starts, numbering, title page, even/odd", () =>
                !ordered[0].Page.IsLandscape && ordered[1].Page.IsLandscape && ordered[2].Page.IsLandscape
                && ordered[1].Start == SectionStart.NextPage && ordered[2].Start == SectionStart.Continuous
                && ordered[1].PageNumberStart == 1 && ordered[2].PageNumberStart == null
                && ordered[0].DifferentFirstPage && !ordered[2].DifferentFirstPage && _sections.DifferentOddEven
                && ordered[0].HeadersFooters.Count == 5 && ordered[1].HeadersFooters.Count == 0 && ordered[2].HeadersFooters.Count == 1
                && Math.Abs(ordered[0].HeaderDistance - 48) < 0.01 && ordered[0].OriginalXml?.Contains("titlePg") == true);
            step("sections: header text and picture", () =>
            {
                var hdr = ordered[0].HeadersFooters[(H, HeaderFooterType.Default)];
                return Text(hdr).Contains("Default header S1") && hdr.RelationshipId != null
                       && DocHelpers.ImagesIn(new TextRange(hdr.Document.ContentStart, hdr.Document.ContentEnd)).Any();
            });
            step("sections: PAGE / NUMPAGES fields become field runs", () =>
            {
                var footer = ordered[0].HeadersFooters[(F, HeaderFooterType.Default)];
                var even = ordered[0].HeadersFooters[(F, HeaderFooterType.Even)];
                var codes = FieldRuns(footer.Document).Select(DocumentSections.GetFieldCode).ToList();
                return codes.SequenceEqual(new[] { "PAGE", "NUMPAGES" }) && Text(footer).Contains("Page 1 of 3")
                       && FieldRuns(even.Document).Select(DocumentSections.GetFieldCode).SequenceEqual(new[] { "PAGE" })
                       && FieldRuns(footer.Document).All(r => DocumentSections.GetFieldXml(r) != null);
            });
            step("sections: resolve rules (first page, even, inherited, own)", () =>
            {
                string R(int section, bool first, int page) => Text(_sections.Resolve(ordered, section, H, first, page));
                return R(0, true, 1).Contains("First page header") && R(0, false, 2).Contains("Even header S1")
                       && R(0, false, 3).Contains("Default header S1")
                       && ReferenceEquals(_sections.Resolve(ordered, 1, H, false, 3), ordered[0].HeadersFooters[(H, HeaderFooterType.Default)])
                       && R(1, true, 1).Contains("First page header") // section 2 has a title page and inherits the first-page header
                       && R(2, false, 5).Contains("Header S3") && R(2, false, 4).Contains("Even header S1");
            });
            step("sections: section breaks are labeled", () =>
            {
                var ends = _sections.Enumerate(Editor.Document).Where(s => s.End != null).Select(s => s.End).ToList();
                var printCopy = DocHelpers.Clone(Editor.Document);
                SectionOps.StripBreakDecorations(printCopy);
                return ends.Count == 2 && ends.All(p => p.Background is DrawingBrush && p.BorderThickness.Bottom > 0)
                       && !DocHelpers.AllParagraphs(printCopy.Blocks).Any(p => p.Background is DrawingBrush);
            });
            step("sections: unlinking copies the inherited header/footer", () =>
            {
                var copy = SectionOps.GetOrCreateHeaderFooter(_sections, Editor.Document, 1, F, HeaderFooterType.Default);
                var source = ordered[0].HeadersFooters[(F, HeaderFooterType.Default)];
                var ok = copy != source && copy.RelationshipId == null && copy.IsDirty && Text(copy) == Text(source)
                         && FieldRuns(copy.Document).Count == 2
                         && SectionOps.GetOrCreateHeaderFooter(_sections, Editor.Document, 1, F, HeaderFooterType.Default) == copy;
                return SectionOps.RemoveHeaderFooter(ordered[1], F, HeaderFooterType.Default) && ok && ordered[1].HeadersFooters.Count == 0;
            });

            var edited = Path.Combine(folder, "headers_edited.docx");
            step("sections: edit header + insert section break + title page, save", () =>
            {
                var hdr = ordered[0].HeadersFooters[(H, HeaderFooterType.Default)];
                ((Paragraph)hdr.Document.Blocks.FirstBlock).Inlines.Add(new Run("edited"));
                hdr.IsDirty = true;
                Editor.CaretPosition = Find("Second paragraph of section 1.");
                if (!SectionOps.InsertSectionBreak(Editor, _sections, SectionStart.Continuous)) return false;
                SectionOps.SetDifferentFirstPage(_sections.Final, true);
                FileFormats.Save(Editor.Document, _page, edited, _sourcePackage, _sections);
                return _sections.Ordered(Editor.Document).Count == 4 && SchemaErrors(edited) == 0;
            });
            step("sections: edited file reopens with the changes", () =>
            {
                var back = FileFormats.Load(edited);
                var o = back.Sections.Ordered(back.Doc);
                var hdr = o[0].HeadersFooters.GetValueOrDefault((H, HeaderFooterType.Default));
                using var pkg = WordprocessingDocument.Open(edited, false);
                return o.Count == 4 && Text(hdr).Contains("edited")
                       && DocHelpers.ImagesIn(new TextRange(hdr.Document.ContentStart, hdr.Document.ContentEnd)).Any()
                       && o[0].HeadersFooters.Count == 5 && o[0].DifferentFirstPage && o[0].Start == SectionStart.NextPage
                       && o[1].HeadersFooters.Count == 5 && o[1].Start == SectionStart.Continuous
                       && ReferenceEquals(o[1].HeadersFooters[(H, HeaderFooterType.Default)], hdr)
                       && o[2].Page.IsLandscape && o[2].PageNumberStart == 1 && back.Sections.Final.DifferentFirstPage
                       && FieldRuns(o[0].HeadersFooters[(F, HeaderFooterType.Default)].Document).Count == 2
                       && pkg.MainDocumentPart.HeaderParts.Count() == 4 && pkg.MainDocumentPart.FooterParts.Count() == 2
                       && DocHelpers.PlainText(back.Doc).Contains("Second paragraph of section 1.");
            });

            void Press(Key key)
            {
                var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(Editor), 0, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
                Sections_PreviewKeyDown(Editor, args);
                if (!args.Handled) throw new InvalidOperationException($"{key} was not handled by the section key handler");
            }
            step("sections: Enter at the end of a section keeps the break at its end (one undo step)", () =>
            {
                var before = _sections.Enumerate(Editor.Document);
                var end = before[0].End;
                var paragraphs = DocHelpers.AllParagraphs(Editor.Document.Blocks).Count();
                Editor.CaretPosition = end.ContentEnd;
                Press(Key.Enter);
                var after = _sections.Enumerate(Editor.Document);
                var newEnd = after[0].End;
                var ok = after.Count == before.Count && newEnd != end && ReferenceEquals(after[0].Section, before[0].Section)
                         && DocumentSections.GetSection(end) == null && end.Background is not DrawingBrush && newEnd.Background is DrawingBrush;
                Editor.Undo();
                var undone = DocHelpers.AllParagraphs(Editor.Document.Blocks).Count() == paragraphs
                             && _sections.Enumerate(Editor.Document)[0].End.Background is DrawingBrush;
                Editor.Redo();
                SectionOps.Normalize(_sections, Editor.Document);
                return ok && undone && _sections.Enumerate(Editor.Document).Count == before.Count;
            });
            step("sections: Backspace before a break keeps it; Delete of the break merges sections", () =>
            {
                var list = _sections.Enumerate(Editor.Document);
                var end = list[0].End; // the empty paragraph made by the previous step
                Editor.CaretPosition = end.ContentStart;
                Press(Key.Back);
                var kept = _sections.Enumerate(Editor.Document);
                if (kept.Count != list.Count || !ReferenceEquals(kept[0].Section, list[0].Section) || kept[0].End.Background is not DrawingBrush) return false;

                Editor.CaretPosition = kept[0].End.ContentEnd;
                Press(Key.Delete);
                var merged = _sections.Enumerate(Editor.Document);
                return merged.Count == list.Count - 1 && !merged.Any(s => ReferenceEquals(s.Section, list[0].Section))
                       && DocHelpers.AllParagraphs(Editor.Document.Blocks).Count(p => p.Background is DrawingBrush) == merged.Count - 1;
            });
        }

        var fresh = Path.Combine(folder, "sections_new.docx");
        step("sections: new document with footer page numbers saved as .docx", () =>
        {
            NewDocument(force: true);
            Editor.Selection.Text = "Body text.";
            Editor.CaretPosition = Editor.Selection.End;
            var footer = SectionOps.GetOrCreateHeaderFooter(_sections, Editor.Document, 0, HeaderFooterKind.Footer, HeaderFooterType.Default);
            var rtb = new RichTextBox { Document = footer.Document };
            rtb.CaretPosition = footer.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
            void TypeIn(string text) { rtb.Selection.Text = text; rtb.CaretPosition = rtb.Selection.End; }
            TypeIn("Page ");
            SectionOps.InsertPageNumberField(rtb, "PAGE");
            TypeIn(" of ");
            SectionOps.InsertPageNumberField(rtb, "NUMPAGES");
            var cover = SectionOps.GetOrCreateHeaderFooter(_sections, Editor.Document, 0, HeaderFooterKind.Header, HeaderFooterType.First);
            ((Paragraph)cover.Document.Blocks.FirstBlock).Inlines.Add(new Run("Cover header"));
            SectionOps.SetDifferentFirstPage(_sections.Final, true);
            SectionOps.SetDifferentOddEven(_sections, true);
            if (!SectionOps.InsertSectionBreak(Editor, _sections, SectionStart.OddPage)) return false;
            Editor.Selection.Text = "Second section.";
            Editor.CaretPosition = Editor.Selection.End;
            FileFormats.Save(Editor.Document, _page, fresh, null, _sections);
            return SchemaErrors(fresh) == 0 && FieldRuns(footer.Document).All(r => r.Text == "1");
        });
        step("sections: new document reopens with footer fields", () =>
        {
            var back = FileFormats.Load(fresh);
            var o = back.Sections.Ordered(back.Doc);
            var footer = o[0].HeadersFooters.GetValueOrDefault((HeaderFooterKind.Footer, HeaderFooterType.Default));
            return o.Count == 2 && footer != null && Text(footer).Contains("Page 1 of 1")
                   && FieldRuns(footer.Document).Select(DocumentSections.GetFieldCode).SequenceEqual(new[] { "PAGE", "NUMPAGES" })
                   && Text(_sections.Resolve(o, 0, HeaderFooterKind.Header, true, 1)).Contains("Cover header")
                   && o[0].DifferentFirstPage && back.Sections.DifferentOddEven && back.Sections.Final.Start == SectionStart.OddPage
                   && o[1].HeadersFooters.Count == 2 && o[1].HeadersFooters.Values.All(c => o[0].HeadersFooters.ContainsValue(c));
        });
    }

    #endregion
}
