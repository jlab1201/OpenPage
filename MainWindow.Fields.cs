using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using OpenPage.Controls;
using OpenPage.Dialogs;
using OpenPage.Document;

namespace OpenPage;

/*
 * Fields, table of contents, captions, cross-references and bookmarks (model: Document/FieldOps.cs).
 *  - F9 updates the fields in the selection (the field at the caret), Ctrl+A F9 all of them; Shift+F9 toggles the codes
 *    of the field at the caret, Alt+F9 of all fields (display only: FieldShadingAdorner). The field holding the caret
 *    is shaded gray, typing inside a field result goes next to the field, and Delete/Backspace first select the
 *    whole field (a second press deletes it), like Word.
 *  - References › Table of Contents ▾ / Add Text ▾ / Update Table, Insert Caption, Cross-reference; Insert ›
 *    Bookmark, Quick Parts › Field..., Date & Time (with "Update automatically").
 *  - Page numbers (PAGE, NUMPAGES, PAGEREF, TOC entries) come from the page view after a forced repagination.
 *  - Every command is one undo step (BeginChange/EndChange around the whole operation).
 */
public partial class MainWindow
{
    private FieldShadingAdorner _fieldAdorner;
    private bool _allFieldCodes;
    private readonly HashSet<TextElement> _toggledCodes = new();
    private double _leaderWidth;

    private void InitFields()
    {
        Editor.PreviewTextInput += Fields_PreviewTextInput;
        Editor.PreviewKeyDown += Fields_PreviewKeyDown;
        Editor.SelectionChanged += (_, _) => RefreshFieldDisplay();
        Editor.TextChanged += (_, _) =>
        {
            if (_applyingPads) return;
            Dispatcher.BeginInvoke(DispatcherPriority.Background, RefreshFieldDisplay);
        };
        PagesChanged += () =>
        {
            if (Math.Abs(_leaderWidth - _page.ContentWidth) > 0.5)
            {
                _leaderWidth = _page.ContentWidth;
                TocBuilder.LayoutLeaders(Editor.Document, _page.ContentWidth); // display widths only (no undo, not an edit)
            }
            if (_fieldAdorner?.HasContent == true) _fieldAdorner.InvalidateVisual();
        };
    }

    #region Field context

    /// <summary>The page number shown on the page holding a position (1 before the first pagination).</summary>
    public int PageNumberAt(TextPointer p)
    {
        if (_pages.Count == 0 || p == null) return 1;
        var r = p.GetCharacterRect(LogicalDirection.Forward);
        if (r.IsEmpty || double.IsInfinity(r.Top)) r = p.GetInsertionPosition(LogicalDirection.Forward)?.GetCharacterRect(LogicalDirection.Forward) ?? Rect.Empty;
        if (r.IsEmpty || double.IsInfinity(r.Top)) return 1;
        return _pages[PageIndexAt(r.Top + r.Height / 2)].PageNumber;
    }

    private sealed class FieldContext : IFieldContext
    {
        private readonly MainWindow _w;
        private readonly string _creator, _title;
        private readonly DateTime? _created, _saved, _printed;

        public FieldContext(MainWindow w)
        {
            _w = w;
            if (w._sourcePackage != null)
            {
                try
                {
                    using var pkg = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(new MemoryStream(w._sourcePackage, false), false);
                    var props = pkg.PackageProperties;
                    (_creator, _title, _created, _saved, _printed) = (props.Creator, props.Title, props.Created, props.Modified, props.LastPrinted);
                }
                catch (Exception) { }
            }
            _created ??= DateTime.Now;
            if (w._path != null && File.Exists(w._path)) _saved ??= File.GetLastWriteTime(w._path);
        }

        public int PageOf(TextPointer position) => _w.PageNumberAt(position);
        public int PageCount => Math.Max(1, _w._pages.Count);
        public int SectionPages(TextPointer position)
        {
            if (_w._pages.Count == 0) return 1;
            var r = position.GetCharacterRect(LogicalDirection.Forward);
            var page = r.IsEmpty ? _w._pages[0] : _w._pages[_w.PageIndexAt(r.Top + r.Height / 2)];
            return _w._pages.Count(p => p.SectionIndex == page.SectionIndex);
        }
        public string FileName(bool fullPath) => _w._path == null ? _w.DisplayName : fullPath ? _w._path : Path.GetFileName(_w._path);
        public string Author => string.IsNullOrWhiteSpace(_creator) ? _w.CommentAuthor : _creator;
        public string Title => _title ?? "";
        public DateTime? Created => _created;
        public DateTime? Saved => _saved;
        public DateTime? Printed => _printed;
    }

    #endregion

    #region Inserting and updating fields

    private static Run PlainRunLike(Run template, string text)
    {
        var run = FieldOps.RunLike(template, text);
        run.ClearValue(Ooxml.OriginalPropsProperty);
        run.ClearValue(Ooxml.SnapshotProperty);
        return run;
    }

    /// <summary>Inserts a field at the caret (replacing the selection) and calculates its result. One undo step.</summary>
    public FieldInfo InsertFieldAtCaret(string instruction)
    {
        FieldInfo field = null;
        Editor.BeginChange();
        try
        {
            if (!Editor.Selection.IsEmpty) Editor.Selection.Text = "";
            var pos = Editor.CaretPosition.GetInsertionPosition(LogicalDirection.Forward);
            if (FieldOps.FieldAt(pos, includeToc: false) is FieldInfo around) pos = around.EndPointer; // never inside another result
            var template = pos.Parent as Run ?? pos.GetAdjacentElement(LogicalDirection.Backward) as Run;
            var span = new Span(FieldOps.MarkerInline(FieldOps.CodeXml(instruction)), pos);
            span.Inlines.Add(PlainRunLike(template, " "));
            span.Inlines.Add(FieldOps.MarkerInline(FieldOps.EndXml()));
            field = FieldOps.AsField(span);
            var ctx = new FieldContext(this);
            FieldUpdater.Update(Editor.Document, new[] { field }, ctx, pages: false);
            if (FieldUpdater.IsPageDependent(field.Name))
            {
                RepaginateNow(true);
                FieldUpdater.Update(Editor.Document, new[] { field }, ctx, pages: true);
            }
            Editor.CaretPosition = span.ElementEnd;
        }
        finally { Editor.EndChange(); }
        return field;
    }

    /// <summary>Recalculates fields (TOCs too). One undo step; returns the number of results that changed.</summary>
    public int UpdateFields(IReadOnlyCollection<FieldInfo> fields, bool askToc)
    {
        if (fields.Count == 0) return 0;
        var tocs = fields.Where(f => f.IsToc).Select(f => f.Section).Distinct().ToList();
        bool entire = true;
        if (tocs.Count > 0 && askToc)
        {
            var dlg = new UpdateTocDialog { Owner = this };
            if (dlg.ShowDialog() != true) tocs.Clear();
            else entire = dlg.Entire;
        }
        var inline = fields.Where(f => !f.IsToc && !tocs.Any(t => FieldOps.TocAt(f.Start) == t)).ToList();
        int changed = 0;
        Editor.BeginChange();
        try
        {
            var ctx = new FieldContext(this);
            changed += FieldUpdater.Update(Editor.Document, inline, ctx, pages: false);
            foreach (var toc in tocs) { UpdateTocCore(toc, entire); changed++; }
            RepaginateNow(true);
            changed += FieldUpdater.Update(Editor.Document, inline, ctx, pages: true);
        }
        finally { Editor.EndChange(); }
        RefreshFieldDisplay();
        return changed;
    }

    /// <summary>F9: the fields in the selection, or the field at the caret.</summary>
    public int UpdateSelectedFields(bool askToc = true)
    {
        var sel = Editor.Selection;
        List<FieldInfo> fields;
        if (sel.IsEmpty)
        {
            var f = FieldOps.FieldAt(Editor.CaretPosition);
            fields = f == null ? new List<FieldInfo>() : new List<FieldInfo> { f };
        }
        else
        {
            fields = FieldOps.Fields(Editor.Document)
                .Where(f => f.EndPointer.CompareTo(sel.Start) > 0 && f.Start.CompareTo(sel.End) < 0).ToList();
        }
        if (fields.Count == 0) { Flash("There are no fields to update here."); return 0; }
        var n = UpdateFields(fields, askToc);
        Flash(n == 1 ? "1 field updated" : $"{n} fields updated");
        return n;
    }

    /// <summary>Edit Field...: the field dialog with the field's code; the code marker is rebuilt and the field updated.</summary>
    private void EditField(FieldInfo f)
    {
        if (f == null) return;
        if (f.IsToc) { CustomToc(); return; }
        var dlg = new FieldDialog(BookmarkNames(), f.Instruction) { Owner = this };
        if (dlg.ShowDialog() != true) return;
        Editor.BeginChange();
        try
        {
            FieldOps.SetInstruction(f, dlg.Instruction);
            if (FieldOps.AsField(f.Span) is FieldInfo updated) UpdateFields(new[] { updated }, false);
        }
        finally { Editor.EndChange(); }
    }

    private List<string> BookmarkNames() => FieldOps.Bookmarks(Editor.Document).Where(b => !b.IsHidden).Select(b => b.Name).Distinct().ToList();

    #endregion

    #region Table of contents

    private static Block TopBlock(TextPointer p)
    {
        TextElement e = p?.Parent as TextElement;
        while (e != null && e.Parent is not FlowDocument) e = e.Parent as TextElement;
        return e as Block;
    }

    private static BlockCollection BlocksOf(Block b) => b.Parent switch
    {
        FlowDocument d => d.Blocks,
        Section s => s.Blocks,
        ListItem li => li.Blocks,
        TableCell c => c.Blocks,
        _ => b.SiblingBlocks,
    };

    private Paragraph TocHeadingParagraph(string text) => new(new Run(text))
    {
        Tag = "TOCHeading",
        FontFamily = new FontFamily("Calibri Light"),
        FontSize = Units.PtToPx(16),
        Foreground = new SolidColorBrush(Color.FromRgb(0x2F, 0x54, 0x96)),
        Margin = new Thickness(0, Units.PtToPx(12), 0, Units.PtToPx(4)),
    };

    /// <summary>Inserts a table of contents before the block at the caret (or rebuilds the TOC the caret is in). One undo step.</summary>
    public Section InsertToc(TocOptions o, string heading)
    {
        var existing = FieldOps.TocAt(Editor.CaretPosition);
        Editor.BeginChange();
        try
        {
            Section section;
            if (existing != null)
            {
                section = existing;
                RebuildToc(section, o, null, null);
                TocBuilder.SetInstruction(section, o.Instruction());
            }
            else
            {
                var anchor = TopBlock(Editor.CaretPosition) ?? Editor.Document.Blocks.FirstBlock;
                section = new Section { Margin = new Thickness(0) };
                FieldOps.SetToc(section, true);
                TocBuilder.SetInstruction(section, o.Instruction());
                RebuildToc(section, o, null, null);
                if (anchor == null) Editor.Document.Blocks.Add(section);
                else BlocksOf(anchor).InsertBefore(anchor, section);
                if (heading != null) BlocksOf(section).InsertBefore(section, TocHeadingParagraph(heading));
            }
            RepaginateNow(true);
            TocPageNumbers(section);
            TocBuilder.LayoutLeaders(section, _page.ContentWidth);
            return section;
        }
        finally
        {
            Editor.EndChange();
            RefreshFieldDisplay();
        }
    }

    /// <summary>Replaces the TOC's paragraphs by entries for the current headings (keeps the given markers' XML).</summary>
    private void RebuildToc(Section section, TocOptions o, string codeXml, string endXml)
    {
        var doc = Editor.Document;
        var headings = TocBuilder.CollectHeadings(doc, o);
        var entries = headings.Select(h => (h, TocBuilder.EnsureBookmark(doc, h.Paragraph), 0)).ToList();
        var paragraphs = TocBuilder.BuildParagraphs(doc, o, entries, codeXml, endXml);
        section.Blocks.Clear();
        foreach (var p in paragraphs) section.Blocks.Add(p);
    }

    private void UpdateTocCore(Section section, bool entire)
    {
        var info = FieldOps.AsToc(section);
        if (info == null) return;
        if (entire)
        {
            var o = TocOptions.FromInstruction(info.Instruction);
            var leader = EmbeddedRepair.Containers(Editor.Document).Select(EmbeddedRepair.ChildOf).OfType<OpaqueElement>()
                .FirstOrDefault(oe => FieldOps.IsLeader(oe) && FieldOps.TocAt(((FrameworkElement)oe).Parent is InlineUIContainer c ? c.ContentStart : null) == section);
            if (leader != null) o.Leader = FieldOps.LeaderKind(leader);
            RebuildToc(section, o, info.Code != null ? FieldOps.MarkerXml(info.Code) : null, info.End != null ? FieldOps.MarkerXml(info.End) : null);
        }
        RepaginateNow(true);
        TocPageNumbers(section);
        TocBuilder.LayoutLeaders(section, _page.ContentWidth);
    }

    /// <summary>Update Table: page numbers only or the entire table (one undo step).</summary>
    public void UpdateToc(Section section, bool entire)
    {
        Editor.BeginChange();
        try { UpdateTocCore(section, entire); }
        finally { Editor.EndChange(); }
        RefreshFieldDisplay();
    }

    /// <summary>The page numbers of a TOC: PAGEREF fields, or the text after the leader of entries without them.</summary>
    private void TocPageNumbers(Section section)
    {
        var doc = Editor.Document;
        var ctx = new FieldContext(this);
        foreach (var p in DocHelpers.AllParagraphs(section.Blocks).ToList())
        {
            var pagerefs = FieldOps.InlineFields(p.Inlines).Where(f => f.Name == "PAGEREF").ToList();
            if (pagerefs.Count > 0) { FieldUpdater.Update(doc, pagerefs, ctx, pages: true); continue; }
            var flat = FieldOps.FlatInlinesDeep(p.Inlines).ToList();
            var leader = flat.FindIndex(FieldOps.IsLeader);
            var link = FieldOps.FlatInlines(p.Inlines).OfType<Hyperlink>().FirstOrDefault(h => h.NavigateUri?.OriginalString.StartsWith('#') == true);
            if (leader < 0 || link == null) continue;
            var b = FieldOps.FindBookmark(doc, link.NavigateUri.OriginalString[1..]);
            var numbers = flat.Skip(leader + 1).OfType<Run>().Where(r => r.Text.Trim().Length > 0).ToList();
            if (b != null && numbers.Count == 1) numbers[0].Text = ctx.PageOf(b.Start.ElementEnd).ToString();
        }
    }

    public void RemoveToc()
    {
        var section = FieldOps.TocAt(Editor.CaretPosition) ?? TocBuilder.TocSections(Editor.Document.Blocks).FirstOrDefault();
        if (section == null) { Flash("This document has no table of contents."); return; }
        Editor.BeginChange();
        try
        {
            var blocks = BlocksOf(section);
            if (section.PreviousBlock is Paragraph { Tag: "TOCHeading" } heading) blocks.Remove(heading);
            blocks.Remove(section);
        }
        finally { Editor.EndChange(); }
    }

    private void CustomToc()
    {
        var current = FieldOps.TocAt(Editor.CaretPosition) is Section s ? TocOptions.FromInstruction(FieldOps.AsToc(s).Instruction) : new TocOptions();
        var dlg = new TocDialog(current) { Owner = this };
        if (dlg.ShowDialog() == true) InsertToc(dlg.Options, null);
    }

    /// <summary>Add Text: Do Not Show in Table of Contents (0) or Level 1..3 (applies Heading n).</summary>
    public void SetTocLevel(int level)
    {
        var p = Editor.CaretPosition.Paragraph;
        if (p == null) return;
        if (level <= 0)
        {
            Formatting.ApplyStyle(Editor, DocStyles.Normal);
            Ooxml.SetOutlineLevel(p, -1);
        }
        else Formatting.ApplyStyle(Editor, DocStyles.Find("Heading" + level));
    }

    private void TocMenu_Click(object sender, RoutedEventArgs e) => ShowMenu((FrameworkElement)sender,
        ("Automatic Table 1  (Contents)", () => InsertToc(new TocOptions(), "Contents")),
        ("Automatic Table 2  (Table of Contents)", () => InsertToc(new TocOptions(), "Table of Contents")),
        (null, null),
        ("Custom Table of Contents...", CustomToc),
        ("Remove Table of Contents", RemoveToc));

    private void AddText_Click(object sender, RoutedEventArgs e) => ShowMenu((FrameworkElement)sender,
        ("Do Not Show in Table of Contents", () => SetTocLevel(0)),
        ("Level 1", () => SetTocLevel(1)),
        ("Level 2", () => SetTocLevel(2)),
        ("Level 3", () => SetTocLevel(3)));

    private void UpdateTable_Click(object sender, RoutedEventArgs e)
    {
        var section = FieldOps.TocAt(Editor.CaretPosition) ?? TocBuilder.TocSections(Editor.Document.Blocks).FirstOrDefault();
        if (section == null) { Flash("This document has no table of contents."); return; }
        var dlg = new UpdateTocDialog { Owner = this };
        if (dlg.ShowDialog() == true) UpdateToc(section, dlg.Entire);
    }

    #endregion

    #region Captions and cross-references

    private static readonly string[] DefaultLabels = { "Figure", "Table", "Equation" };

    private List<string> CaptionLabels() => DefaultLabels.Concat(FieldOps.Fields(Editor.Document)
        .Select(f => FieldCode.Parse(f.Instruction)).Where(c => c.Name == "SEQ" && c.Args.Count > 0).Select(c => c.Args[0]))
        .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private int NextCaptionNumber(string label) => 1 + FieldOps.Fields(Editor.Document).Count(f =>
        FieldCode.Parse(f.Instruction) is { Name: "SEQ" } c && c.Args.Count > 0 && c.Args[0].Equals(label, StringComparison.OrdinalIgnoreCase)
        && f.Start.CompareTo(Editor.CaretPosition) < 0);

    /// <summary>Inserts a caption paragraph (label + SEQ field + text) below/above the selected picture, table or paragraph. One undo step.</summary>
    public Paragraph InsertCaption(string label, bool above, string text, bool excludeLabel = false, string numberFormat = "ARABIC")
    {
        label = string.IsNullOrWhiteSpace(label) ? "Figure" : label.Trim().Replace(' ', '_');
        Block target = null;
        if (DocHelpers.ImagesIn(Editor.Selection).FirstOrDefault() is Image img)
            target = DocHelpers.FindAncestor<Block>(img.Parent as DependencyObject) as Block ?? (img.Parent as BlockUIContainer);
        target ??= DocHelpers.FindAncestor<Table>(Editor.CaretPosition.Paragraph);
        target ??= Editor.CaretPosition.Paragraph;
        if (target == null) return null;
        var p = new Paragraph
        {
            Tag = "Caption",
            FontFamily = Editor.Document.FontFamily,
            FontStyle = FontStyles.Italic,
            FontSize = Units.PtToPx(9),
            Foreground = new SolidColorBrush(Color.FromRgb(0x44, 0x54, 0x6A)),
            Margin = new Thickness(0, 0, 0, Units.PtToPx(10)),
        };
        if (!excludeLabel) p.Inlines.Add(new Run(label + " "));
        p.Inlines.Add(FieldOps.CreateField($"SEQ {label} \\* {numberFormat}", "1"));
        if (!string.IsNullOrEmpty(text)) p.Inlines.Add(new Run(text));
        Editor.BeginChange();
        try
        {
            var blocks = BlocksOf(target);
            if (above) blocks.InsertBefore(target, p); else blocks.InsertAfter(target, p);
            var seq = FieldOps.Fields(Editor.Document).Where(f => f.Name == "SEQ").ToList();
            FieldUpdater.Update(Editor.Document, seq, new FieldContext(this), pages: false);
            Editor.CaretPosition = p.ContentEnd;
        }
        finally { Editor.EndChange(); }
        return p;
    }

    private void InsertCaption_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new CaptionDialog(CaptionLabels(), "Figure", NextCaptionNumber) { Owner = this };
        if (dlg.ShowDialog() == true) InsertCaption(dlg.CaptionLabel, dlg.Above, dlg.CaptionText, dlg.ExcludeLabel, dlg.NumberFormat);
    }

    /// <summary>Caption paragraphs of a label (paragraphs holding a SEQ field with that identifier).</summary>
    private List<(Paragraph Paragraph, FieldInfo Seq)> Captions(string label) =>
        FieldOps.Fields(Editor.Document).Where(f => FieldCode.Parse(f.Instruction) is { Name: "SEQ" } c && c.Args.Count > 0
                                                    && c.Args[0].Equals(label, StringComparison.OrdinalIgnoreCase) && f.Start.Paragraph != null)
            .Select(f => (f.Start.Paragraph, f)).ToList();

    private IReadOnlyList<CrossRefItem> CrossRefItems(string type)
    {
        var doc = Editor.Document;
        switch (type)
        {
            case "Heading":
                return TocBuilder.CollectHeadings(doc, new TocOptions { MinLevel = 1, MaxLevel = 9 })
                    .Select(h => new CrossRefItem(new string(' ', 3 * (h.Level - 1)) + h.Text, h.Paragraph)).ToList();
            case "Bookmark":
                return FieldOps.Bookmarks(doc).Where(b => !b.IsHidden).Select(b => new CrossRefItem(b.Name, b.Name)).ToList();
            default:
                return Captions(type).Select(c => new CrossRefItem(FieldOps.PlainText(c.Paragraph.ContentStart, c.Paragraph.ContentEnd).Trim(), c.Paragraph)).ToList();
        }
    }

    /// <summary>A hidden bookmark around a range; an existing bookmark starting at start and ending at end is reused.</summary>
    private string RangeBookmark(Paragraph p, TextPointer start, TextPointer end, string prefix)
    {
        var doc = Editor.Document;
        foreach (var b in FieldOps.Bookmarks(doc))
        {
            if (!b.IsHidden || b.Start.ElementStart.Paragraph != p) continue;
            var s = FieldOps.PlainText(start, b.Start.ElementStart).Trim();
            var e = FieldOps.PlainText(b.End.ElementEnd, end).Trim();
            var inside = FieldOps.PlainText(b.Start.ElementEnd, b.End.ElementStart).Trim();
            if (s.Length == 0 && e.Length == 0 && inside.Length > 0) return b.Name;
        }
        var name = FieldOps.NewHiddenName(doc, prefix);
        FieldOps.AddBookmark(doc, name, start, end);
        return name;
    }

    /// <summary>Inserts a REF / PAGEREF field to a heading, bookmark or caption (adding the bookmark it needs). One undo step.</summary>
    public FieldInfo InsertCrossReference(string type, object target, string referTo, bool hyperlink)
    {
        Editor.BeginChange();
        try
        {
            string name;
            if (target is string bookmark) name = bookmark;
            else if (target is Paragraph p && type == "Heading")
                name = RangeBookmark(p, p.ContentStart, p.ContentEnd, "_Ref");
            else if (target is Paragraph cap)
            {
                var seq = FieldOps.InlineFields(cap.Inlines).FirstOrDefault(f => f.Name == "SEQ");
                if (seq == null) return null;
                name = referTo switch
                {
                    "labelnumber" => RangeBookmark(cap, cap.ContentStart, seq.EndPointer, "_Ref"),
                    "captiontext" => RangeBookmark(cap, seq.EndPointer, cap.ContentEnd, "_Ref"),
                    _ => RangeBookmark(cap, cap.ContentStart, cap.ContentEnd, "_Ref"),
                };
            }
            else return null;
            var instruction = (referTo == "page" ? "PAGEREF " : "REF ") + name + (hyperlink ? " \\h" : "");
            return InsertFieldAtCaret(instruction);
        }
        finally { Editor.EndChange(); }
    }

    private void CrossReference_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new CrossReferenceDialog(CrossRefItems) { Owner = this };
        if (dlg.ShowDialog() == true && dlg.Item != null)
            InsertCrossReference(dlg.ReferenceType, dlg.Item.Target, dlg.ReferTo, dlg.Hyperlink);
    }

    #endregion

    #region Bookmarks, Quick Parts, Date & Time

    private sealed class BookmarkHost : IBookmarkHost
    {
        private readonly MainWindow _w;
        public BookmarkHost(MainWindow w) => _w = w;

        public IReadOnlyList<BookmarkInfo> ListBookmarks() => FieldOps.Bookmarks(_w.Editor.Document);

        public bool AddBookmark(string name)
        {
            var doc = _w.Editor.Document;
            _w.Editor.BeginChange();
            try
            {
                FieldOps.DeleteBookmark(doc, name); // Word moves an existing bookmark of that name
                FieldOps.AddBookmark(doc, name, _w.Editor.Selection.Start, _w.Editor.Selection.End);
            }
            finally { _w.Editor.EndChange(); }
            return FieldOps.FindBookmark(doc, name) != null;
        }

        public bool DeleteBookmark(string name)
        {
            _w.Editor.BeginChange();
            try { return FieldOps.DeleteBookmark(_w.Editor.Document, name); }
            finally { _w.Editor.EndChange(); }
        }

        public void GoToBookmark(string name)
        {
            var b = FieldOps.FindBookmark(_w.Editor.Document, name);
            if (b == null) { _w.Flash($"Bookmark \"{name}\" wasn't found."); return; }
            _w.Editor.Focus();
            _w.Editor.Selection.Select(b.Start.ElementEnd, b.End == b.Start ? b.Start.ElementEnd : b.End.ElementStart);
            _w.ScrollIntoView(b.Start.ElementEnd, alwaysToTop: true);
        }
    }

    private void Bookmark_Click(object sender, RoutedEventArgs e)
    {
        if (ActiveEditor != Editor) return;
        new BookmarkDialog(new BookmarkHost(this)) { Owner = this }.ShowDialog();
    }

    private void QuickParts_Click(object sender, RoutedEventArgs e) => ShowMenu((FrameworkElement)sender,
        ("Field...", InsertFieldDialog),
        ("Document Property: Author", () => InsertFieldAtCaret("AUTHOR \\* MERGEFORMAT")),
        ("Document Property: Title", () => InsertFieldAtCaret("TITLE \\* MERGEFORMAT")),
        ("Document Property: File Name", () => InsertFieldAtCaret("FILENAME \\* MERGEFORMAT")));

    private void InsertFieldDialog()
    {
        if (ActiveEditor != Editor) return;
        var dlg = new FieldDialog(BookmarkNames()) { Owner = this };
        if (dlg.ShowDialog() == true) InsertFieldAtCaret(dlg.Instruction);
    }

    private void InsertDateTime_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new DateTimeDialog { Owner = this };
        if (dlg.ShowDialog() != true) return;
        if (dlg.UpdateAutomatically && ActiveEditor == Editor) InsertFieldAtCaret($"DATE \\@ \"{dlg.Picture}\" \\* MERGEFORMAT");
        else Formatting.InsertText(ActiveEditor, dlg.Text);
    }

    #endregion

    #region Keyboard, typing, context menu

    /// <summary>F9 / Shift+F9 / Alt+F9 (called from Window_PreviewKeyDown). True when handled.</summary>
    private bool HandleFieldKey(Key key, ModifierKeys mods)
    {
        if (key != Key.F9 || ActiveEditor != Editor || IsEditingHeaderFooter) return false;
        if (mods == ModifierKeys.None) UpdateSelectedFields();
        else if (mods == ModifierKeys.Shift) ToggleFieldCodes(FieldOps.FieldAt(Editor.CaretPosition));
        else if (mods == ModifierKeys.Alt) ToggleAllFieldCodes();
        else return false;
        return true;
    }

    /// <summary>Typing inside a field result: the text goes right before or after the field. True when redirected.</summary>
    public bool RedirectTyping(string text)
    {
        if (string.IsNullOrEmpty(text) || !Editor.Selection.IsEmpty) return false;
        var f = FieldOps.FieldAt(Editor.CaretPosition, includeToc: false);
        if (f == null) return false;
        var before = Editor.CaretPosition.CompareTo(f.ResultStart) <= 0 && FieldOps.PlainText(f.Span.ContentStart, Editor.CaretPosition).Length == 0;
        Editor.BeginChange();
        try
        {
            var neighbor = (before ? f.Span.PreviousInline : f.Span.NextInline) as Run;
            if (neighbor != null && neighbor.Text.Length > 0)
            {
                if (before)
                {
                    neighbor.ContentEnd.InsertTextInRun(text);
                    Editor.CaretPosition = neighbor.ContentEnd;
                }
                else
                {
                    neighbor.ContentStart.InsertTextInRun(text);
                    Editor.CaretPosition = neighbor.ContentStart.GetPositionAtOffset(text.Length) ?? neighbor.ContentEnd;
                }
            }
            else
            {
                var template = FieldOps.ResultInlines(f).OfType<Run>().FirstOrDefault();
                var run = PlainRunLike(template, text);
                var siblings = FieldOps.Siblings(f.Span);
                if (before) siblings.InsertBefore(f.Span, run); else siblings.InsertAfter(f.Span, run);
                Editor.CaretPosition = run.ContentEnd;
            }
        }
        finally { Editor.EndChange(); }
        return true;
    }

    private void Fields_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (e.Handled || Editor.IsReadOnly) return;
        if (RedirectTyping(e.Text)) e.Handled = true;
    }

    /// <summary>Delete/Backspace next to or inside a field: the first press selects the whole field. True when it did.</summary>
    public bool SelectFieldForDelete(bool forward)
    {
        if (!Editor.Selection.IsEmpty) return false;
        var p = Editor.CaretPosition;
        var f = FieldOps.FieldAt(p, includeToc: false);
        if (f == null)
        {
            var probe = p.GetNextInsertionPosition(forward ? LogicalDirection.Forward : LogicalDirection.Backward);
            f = probe != null ? FieldOps.FieldAt(probe, includeToc: false) : null;
            if (f != null && (forward ? f.Start.CompareTo(p) < 0 : f.EndPointer.CompareTo(p) > 0)) f = null;
        }
        if (f == null) return false;
        Editor.Selection.Select(f.Start, f.EndPointer);
        return true;
    }

    /// <summary>The selection is exactly one field: it is deleted as a unit. True when it was.</summary>
    public bool DeleteSelectedField()
    {
        var sel = Editor.Selection;
        if (sel.IsEmpty) return false;
        var f = FieldOps.FieldAt(sel.Start, includeToc: false) ?? FieldOps.FieldAt(sel.Start.GetNextInsertionPosition(LogicalDirection.Forward), includeToc: false);
        if (f == null || f.Span == null) return false;
        if (FieldOps.PlainText(f.Start, sel.Start).Trim().Length > 0 || FieldOps.PlainText(sel.End, f.EndPointer).Trim().Length > 0) return false;
        if (FieldOps.PlainText(sel.Start, sel.End) != FieldOps.PlainText(f.Start, f.EndPointer)) return false;
        Editor.BeginChange();
        try
        {
            new TextRange(f.Span.ElementStart, f.Span.ElementEnd).Text = "";
            if (f.Span.Parent != null) FieldOps.Siblings(f.Span).Remove(f.Span); // an empty shell left by the deletion
        }
        finally { Editor.EndChange(); }
        return true;
    }

    private void Fields_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Handled || e.Key is not (Key.Delete or Key.Back) || Keyboard.Modifiers != ModifierKeys.None || Editor.IsReadOnly) return;
        if (DeleteSelectedField() || SelectFieldForDelete(e.Key == Key.Delete)) e.Handled = true;
    }

    /// <summary>Right-click entries for the field at the caret (MainWindow.Editing.cs).</summary>
    private void AddFieldMenuItems(ContextMenu menu)
    {
        var f = FieldOps.FieldAt(Editor.CaretPosition);
        if (f == null) return;
        void Add(string header, string gesture, Action action)
        {
            var mi = new MenuItem { Header = header, InputGestureText = gesture ?? "" };
            mi.Click += (_, _) => action();
            menu.Items.Add(mi);
        }
        Add(f.IsToc ? "Update Table..." : "Update Field", "F9", () => UpdateFields(new[] { f }, askToc: true));
        Add(f.IsToc ? "Edit Table of Contents..." : "Edit Field...", null, () => EditField(f));
        Add("Toggle Field Codes", "Shift+F9", () => ToggleFieldCodes(f));
        menu.Items.Add(new Separator());
    }

    #endregion

    #region Field shading and field codes (display only)

    public void ToggleFieldCodes(FieldInfo f)
    {
        if (f == null) return;
        if (!_toggledCodes.Remove(f.Element)) _toggledCodes.Add(f.Element);
        RefreshFieldDisplay();
    }

    public void ToggleAllFieldCodes()
    {
        _allFieldCodes = !_allFieldCodes;
        _toggledCodes.Clear();
        RefreshFieldDisplay();
    }

    private bool CodesShown(FieldInfo f) => _allFieldCodes ^ _toggledCodes.Contains(f.Element);

    /// <summary>Codes shown on screen right now (tests).</summary>
    public int FieldCodesShown => _fieldCodeViews;
    private int _fieldCodeViews;

    private void RefreshFieldDisplay()
    {
        if (Editor.Document == null) return;
        var caretField = Editor.Selection.IsEmpty || FieldOps.FieldAt(Editor.Selection.Start) is not null ? FieldOps.FieldAt(Editor.CaretPosition) : null;
        var shaded = new List<(TextPointer, TextPointer)>();
        var codes = new List<FieldShadingAdorner.CodeView>();
        if (_allFieldCodes || _toggledCodes.Count > 0)
        {
            foreach (var f in FieldOps.Fields(Editor.Document))
            {
                var spacer = (f.Code?.Child as OpaqueElement);
                if (!CodesShown(f) || FieldOps.TocAt(f.Start) is Section s && !f.IsToc && CodesShown(FieldOps.AsToc(s)))
                {
                    if (spacer != null && spacer.Width > 0 && !f.IsToc) spacer.Width = 0;
                    continue;
                }
                var run = FieldOps.FlatInlinesDeep(f.IsToc ? f.Section.Blocks.FirstBlock is Paragraph fp ? fp.Inlines : null : f.Span.Inlines).OfType<Run>().FirstOrDefault();
                var font = run?.FontFamily ?? Editor.Document.FontFamily;
                var size = run?.FontSize ?? Editor.Document.FontSize;
                var text = "{ " + f.Instruction.Trim() + " }";
                if (!f.IsToc && spacer != null)
                {
                    var codeWidth = new FormattedText(text, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                        new Typeface(font, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), size, Brushes.Black, null, TextFormattingMode.Ideal, 1.0).WidthIncludingTrailingWhitespace;
                    var result = string.IsNullOrEmpty(f.ResultText) ? 0 : new FormattedText(f.ResultText, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                        new Typeface(font, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), size, Brushes.Black, null, TextFormattingMode.Ideal, 1.0).WidthIncludingTrailingWhitespace;
                    var w = Math.Ceiling(Math.Max(0, codeWidth - result) + 2);
                    if (Math.Abs(spacer.Width - w) > 0.5) spacer.Width = w;
                }
                var start = f.IsToc ? f.Section.ContentStart : f.Code.ElementStart;
                var end = f.IsToc ? f.Section.ContentEnd : f.ResultEnd;
                codes.Add(new FieldShadingAdorner.CodeView(start, end, text, font, size, caretField?.Element == f.Element));
            }
        }
        else if (_fieldCodeViews > 0)
        {
            foreach (var f in FieldOps.Fields(Editor.Document))
                if (f.Code?.Child is OpaqueElement oe && oe.Width > 0 && !f.IsToc) oe.Width = 0;
        }
        _fieldCodeViews = codes.Count;
        if (caretField != null && !codes.Any(c => c.Shaded))
            shaded.Add(caretField.IsToc ? (caretField.Section.ContentStart, caretField.Section.ContentEnd) : (caretField.ResultStart, caretField.ResultEnd));
        if (_fieldAdorner == null)
        {
            if (shaded.Count == 0 && codes.Count == 0) return;
            var layer = System.Windows.Documents.AdornerLayer.GetAdornerLayer(Editor);
            if (layer == null) return;
            _fieldAdorner = new FieldShadingAdorner(Editor);
            layer.Add(_fieldAdorner);
        }
        _fieldAdorner.Set(shaded, codes);
    }

    #endregion

    #region Self-test

    partial void SelfTestFields(Action<string, Func<bool>> step, string folder)
    {
        void Type(string text)
        {
            Editor.Selection.Text = text;
            Editor.CaretPosition = Editor.Selection.End;
        }
        void Para(string text, string style)
        {
            Editor.CaretPosition = Editor.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
            EditingCommands.EnterParagraphBreak.Execute(null, Editor);
            Type(text);
            Formatting.ApplyStyle(Editor, style == null ? DocStyles.Normal : DocStyles.Find(style));
        }
        Section Toc() => TocBuilder.TocSections(Editor.Document.Blocks).FirstOrDefault();
        List<Paragraph> Entries() => DocHelpers.AllParagraphs(Toc().Blocks).ToList();
        string EntryText(Paragraph p) => FieldOps.PlainText(p.ContentStart, p.ContentEnd).Trim();
        Paragraph Find(string text) => DocHelpers.AllParagraphs(Editor.Document.Blocks).FirstOrDefault(p => FieldOps.TocAt(p.ContentStart) == null && EntryText(p).Contains(text));
        bool PagesMatch() => Entries().All(e =>
        {
            var flat = FieldOps.FlatInlinesDeep(e.Inlines).OfType<Run>().ToList();
            var heading = Find(flat.First().Text);
            return heading != null && flat.Last().Text == PageNumberAt(heading.ContentStart).ToString();
        });

        NewDocument(force: true);
        Editor.Focus();
        Type("Report title");
        Para("Alpha", "Heading1");
        Para("Some text about alpha.", null);
        Para("Alpha detail", "Heading2");
        Para("More text.", null);
        Para("Beta", "Heading1");
        Formatting.InsertPageBreak(Editor);
        Para("Body of beta.", null);
        var beta = Find("Beta");
        if (beta != null) beta.BreakPageBefore = true;
        Editor.CaretPosition = Editor.Document.Blocks.FirstBlock.ContentEnd;
        EditingCommands.EnterParagraphBreak.Execute(null, Editor);
        Formatting.ApplyStyle(Editor, DocStyles.Normal);
        RepaginateNow(true);

        step("fields: insert TOC (Automatic Table 1)", () =>
        {
            var section = InsertToc(new TocOptions(), "Contents");
            var e = Entries();
            return section != null && e.Count == 3 && e.Select(p => p.Tag as string).SequenceEqual(new[] { "TOC1", "TOC2", "TOC1" })
                   && EntryText(e[0]).StartsWith("Alpha") && PagesMatch()
                   && e.All(p => FieldOps.FlatInlinesDeep(p.Inlines).Any(i => FieldOps.IsLeader(i) && ((FrameworkElement)((InlineUIContainer)i).Child).Width > 20));
        });
        step("fields: TOC entries have page numbers from the page view (Beta on page 2)", () =>
            FieldOps.FlatInlinesDeep(Entries()[2].Inlines).OfType<Run>().Last().Text == "2" && PagesMatch());
        RepaginateNow(true);
        Directory.CreateDirectory(folder);
        SaveScreenshotOfToc(Path.Combine(folder, "fields_toc.png"));
        step("fields: undo of insert TOC is one step (redo brings it back)", () =>
        {
            Editor.Undo();
            var gone = Toc() == null && Find("Contents") == null;
            Editor.Redo();
            EmbeddedRepair.Flush(Editor);
            return gone && Toc() != null && Entries().Count == 3;
        });
        step("fields: add a heading + Update entire table", () =>
        {
            Para("Gamma", "Heading1");
            Para("Text of gamma.", null);
            UpdateToc(Toc(), entire: true);
            var e = Entries();
            return e.Count == 4 && EntryText(e[3]).StartsWith("Gamma") && PagesMatch() && FieldOps.AsToc(Toc()).Code != null;
        });
        step("fields: Add Text sets the outline level (Level 2, Do Not Show)", () =>
        {
            Editor.CaretPosition = Find("Text of gamma.").ContentStart;
            SetTocLevel(2);
            UpdateToc(Toc(), true);
            var with = Entries().Count == 5;
            Editor.CaretPosition = Find("Text of gamma.").ContentStart;
            SetTocLevel(0);
            UpdateToc(Toc(), true);
            return with && Entries().Count == 4;
        });

        // captions
        step("fields: captions number themselves (SEQ), above inserts renumber", () =>
        {
            Para("[chart one]", null);
            InsertCaption("Figure", false, ": First chart");
            Para("[chart two]", null);
            InsertCaption("Figure", false, ": Second chart");
            InsertCaption("Table", false, ": Totals");
            Editor.CaretPosition = Find("[chart one]").ContentStart;
            InsertCaption("Figure", true, ": Before");
            var texts = DocHelpers.AllParagraphs(Editor.Document.Blocks).Where(p => p.Tag as string == "Caption").Select(EntryText).ToList();
            return texts.SequenceEqual(new[] { "Figure 1: Before", "Figure 2: First chart", "Figure 3: Second chart", "Table 1: Totals" });
        });
        step("fields: undo of insert caption is one step", () =>
        {
            var before = DocHelpers.AllParagraphs(Editor.Document.Blocks).Count(p => p.Tag as string == "Caption");
            Editor.CaretPosition = Find("Body of beta.").ContentEnd;
            InsertCaption("Equation", false, "");
            var added = DocHelpers.AllParagraphs(Editor.Document.Blocks).Count(p => p.Tag as string == "Caption") == before + 1;
            Editor.Undo();
            return added && DocHelpers.AllParagraphs(Editor.Document.Blocks).Count(p => p.Tag as string == "Caption") == before;
        });
        FieldInfo pageRef = null, textRef = null;
        step("fields: cross-reference (label and number, page number, heading)", () =>
        {
            Para("See ", null);
            var cap = Captions("Figure")[1].Paragraph;
            textRef = InsertCrossReference("Figure", cap, "labelnumber", true);
            Type(" on page ");
            pageRef = InsertCrossReference("Figure", cap, "page", true);
            Type(", and ");
            var headingRef = InsertCrossReference("Heading", Find("Gamma"), "text", true);
            return textRef?.ResultText == "Figure 2" && pageRef?.ResultText == PageNumberAt(cap.ContentStart).ToString() && headingRef?.ResultText == "Gamma";
        });
        step("fields: cross-reference dialog lists captions", () =>
        {
            var dlg = new CrossReferenceDialog(CrossRefItems);
            return dlg.Choose("Figure", "page", "Second chart") && dlg.Item.Target is Paragraph && dlg.ReferTo == "page";
        });

        FieldInfo pageField = null, dateField = null;
        step("fields: insert PAGE / NUMPAGES / DATE with a format", () =>
        {
            Para("Page ", null);
            pageField = InsertFieldAtCaret("PAGE \\* MERGEFORMAT");
            Type(" of ");
            var numPages = InsertFieldAtCaret("NUMPAGES");
            Type(", printed ");
            dateField = InsertFieldAtCaret("DATE \\@ \"yyyy-MM-dd\"");
            return pageField.ResultText == PageNumberAt(pageField.Start).ToString() && numPages.ResultText == _pages.Count.ToString()
                   && dateField.ResultText == DateTime.Now.ToString("yyyy-MM-dd");
        });
        step("fields: F9 recalculates PAGE, DATE, SEQ and REF", () =>
        {
            FieldOps.SetResult(FieldOps.AsField(pageField.Span), "99");
            FieldOps.SetResult(FieldOps.AsField(dateField.Span), "old");
            var seq = Captions("Figure")[0].Seq;
            FieldOps.SetResult(seq, "7");
            Editor.SelectAll();
            UpdateSelectedFields(askToc: false);
            Editor.CaretPosition = Editor.Document.ContentEnd;
            return FieldOps.AsField(pageField.Span).ResultText == PageNumberAt(pageField.Start).ToString()
                   && FieldOps.AsField(dateField.Span).ResultText == DateTime.Now.ToString("yyyy-MM-dd")
                   && FieldOps.AsField(seq.Span).ResultText == "1" && FieldOps.AsField(textRef.Span).ResultText == "Figure 2";
        });
        step("fields: date pictures convert like Word's", () =>
            FieldOps.FormatDate(new DateTime(2026, 3, 5, 14, 7, 0), "dddd, MMMM d, yyyy") == new DateTime(2026, 3, 5).ToString("dddd, MMMM d, yyyy")
            && FieldOps.FormatDate(new DateTime(2026, 3, 5, 14, 7, 0), "M/d/yy h:mm am/pm").EndsWith("pm")
            && FieldOps.FormatDate(new DateTime(2026, 3, 5), "d") == "5"
            && FieldOps.FormatNumber(4, new[] { "ROMAN" }) == "IV" && FieldOps.FormatNumber(28, new[] { "alphabetic" }) == "bb");
        step("fields: typing inside a result goes next to the field; Delete selects then deletes it", () =>
        {
            var f = FieldOps.AsField(pageField.Span);
            Editor.CaretPosition = f.Span.Inlines.OfType<Run>().First().ContentStart.GetPositionAtOffset(1) ?? f.ResultEnd;
            var redirected = RedirectTyping("X") && FieldOps.AsField(pageField.Span).ResultText == PageNumberAt(pageField.Start).ToString();
            Editor.CaretPosition = pageField.Span.ElementStart.GetInsertionPosition(LogicalDirection.Backward);
            var selected = SelectFieldForDelete(forward: true);
            EmbeddedRepair.Flush(Editor); // the UI keys new markers between keystrokes (dispatcher); the test does it here
            var undoBefore = UndoSwitch.Count(Editor.Document);
            var deleted = DeleteSelectedField() && FieldOps.Fields(Editor.Document).All(x => x.Name != "PAGE");
            var undoAfter = UndoSwitch.Count(Editor.Document);
            Editor.Undo();
            EmbeddedRepair.Flush(Editor);
            pageField = FieldOps.Fields(Editor.Document).FirstOrDefault(x => x.Name == "PAGE"); // undo re-creates the span
            if (!(redirected && selected && deleted && pageField != null))
                throw new Exception($"undo {undoBefore}->{undoAfter} redirected={redirected} selected={selected} deleted={deleted} found={pageField != null} names={string.Join(",", FieldOps.Fields(Editor.Document).Select(x => x.Name))}");
            return true;
        });
        step("fields: Alt+F9 shows codes in place (display only), again hides them", () =>
        {
            var undo = UndoSwitch.Count(Editor.Document);
            var dirty = _dirty;
            ToggleAllFieldCodes();
            var shown = FieldCodesShown;
            var spacer = ((OpaqueElement)FieldOps.AsField(pageField.Span).Code.Child).Width;
            var shot = Path.Combine(folder, "fields_codes.png");
            SaveScreenshotOfToc(shot);
            ToggleAllFieldCodes();
            var fieldCount = FieldOps.Fields(Editor.Document).Count(f => FieldOps.TocAt(f.Start) == null || f.IsToc);
            return shown == fieldCount && spacer > 10 && FieldCodesShown == 0
                   && ((OpaqueElement)FieldOps.AsField(pageField.Span).Code.Child).Width == 0 && UndoSwitch.Count(Editor.Document) == undo && _dirty == dirty;
        });
        step("fields: Shift+F9 toggles one field", () =>
        {
            Editor.CaretPosition = dateField.ResultStart;
            ToggleFieldCodes(FieldOps.FieldAt(Editor.CaretPosition));
            var one = FieldCodesShown == 1;
            ToggleFieldCodes(FieldOps.FieldAt(Editor.CaretPosition));
            return one && FieldCodesShown == 0 && _fieldAdorner != null;
        });
        step("fields: bookmark dialog adds, lists, goes to and deletes", () =>
        {
            var host = new BookmarkHost(this);
            var p = Find("Body of beta.");
            Editor.Selection.Select(p.ContentStart.GetPositionAtOffset(1), p.ContentStart.GetPositionAtOffset(5));
            var dlg = new BookmarkDialog(host);
            var added = dlg.Add("BetaBody") && !dlg.Add("1bad") && dlg.Shown.Contains("BetaBody") && !dlg.Shown.Any(n => n.StartsWith("_"));
            dlg.ShowHidden = true;
            var hidden = dlg.Shown.Any(n => n.StartsWith("_Toc"));
            Editor.CaretPosition = Editor.Document.ContentStart;
            host.GoToBookmark("BetaBody");
            var went = Editor.Selection.Text == "Body";
            var deleted = dlg.Delete("BetaBody") && FieldOps.FindBookmark(Editor.Document, "BetaBody") == null;
            return added && hidden && went && deleted;
        });
        step("fields: field dialog builds instructions", () =>
        {
            var dlg = new FieldDialog(new[] { "Mark" });
            return dlg.Build("FileName") == "FILENAME \\* MERGEFORMAT" && dlg.Build("Seq", "Table").StartsWith("SEQ Table")
                   && dlg.Build("Page", "i, ii, iii, ...") == "PAGE \\* roman \\* MERGEFORMAT";
        });

        // save as a new file and reopen
        var fresh = Path.Combine(folder, "fields_new.docx");
        step("fields: new file keeps TOC, captions, cross-references and styles", () =>
        {
            FileFormats.Save(Editor.Document, _page, fresh, null, _sections, _review);
            using (var pkg = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(fresh, false))
            {
                var xml = pkg.MainDocumentPart.Document.Body.OuterXml;
                var styles = pkg.MainDocumentPart.StyleDefinitionsPart.Styles.OuterXml;
                if (!(xml.Contains("TOC \\o &quot;1-3&quot; \\h \\z \\u") || xml.Contains("TOC \\o \"1-3\" \\h \\z \\u"))) return false;
                if (!xml.Contains("PAGEREF _Toc") || !xml.Contains("SEQ Figure") || !xml.Contains("REF _Ref") || !xml.Contains("w:leader=\"dot\"")) return false;
                if (!styles.Contains("w:styleId=\"TOC1\"") || !styles.Contains("w:styleId=\"Caption\"") || !xml.Contains("w:val=\"TOC2\"")) return false;
            }
            var back = FileFormats.Load(fresh);
            var tocs = TocBuilder.TocSections(back.Doc.Blocks).ToList();
            return tocs.Count == 1 && DocHelpers.AllParagraphs(tocs[0].Blocks).Count() == 4
                   && FieldOps.Fields(back.Doc).Count(f => f.Name == "SEQ") == 4 && FieldOps.Fields(back.Doc).Any(f => f.Name == "DATE");
        });

        // preserve mode: fields.docx
        var fieldsDoc = Path.GetFullPath(Path.Combine(folder, "..", "fields.docx"));
        if (File.Exists(fieldsDoc))
        {
            var updated = Path.Combine(folder, "fields_updated.docx");
            var updated2 = Path.Combine(folder, "fields_updated2.docx");
            step("fields: fields.docx loads fields, TOC, bookmarks", () =>
            {
                SetDocument(FileFormats.Load(fieldsDoc), fieldsDoc);
                RepaginateNow(true);
                var names = FieldOps.Fields(Editor.Document).Select(f => f.Name).ToList();
                return Toc() != null && Entries().Count >= 4 && names.Contains("TOC") && names.Contains("MERGEFIELD") && names.Contains("IF")
                       && names.Count(n => n == "SEQ") == 3 && FieldOps.Bookmarks(Editor.Document).Any(b => b.Name == "MyMark");
            });
            step("fields: update all in fields.docx (TOC entire, DATE, PAGE, REF/PAGEREF)", () =>
            {
                var all = FieldOps.Fields(Editor.Document);
                var dateF = all.First(f => f.Name == "DATE");
                FieldOps.SetResult(dateF, "stale");
                UpdateFields(all, askToc: false);
                var now = FieldOps.Fields(Editor.Document);
                var res = now.First(f => f.Name == "DATE").ResultText;
                return res == DateTime.Now.ToString("MMMM d, yyyy") && Entries().Count == 4 && PagesMatch()
                       && now.First(f => f.Name == "REF").ResultText == "Figure 1"
                       && now.First(f => f.Name == "MERGEFIELD").ResultText == "«FirstName»";
            });
            step("fields: preserve save keeps unknown/nested fields and instrText exactly", () =>
            {
                FileFormats.Save(Editor.Document, _page, updated, _sourcePackage, _sections, _review);
                System.Xml.Linq.XElement Para(string path, string text)
                {
                    using var pkg = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(path, false);
                    var p = pkg.MainDocumentPart.Document.Body.Elements<DocumentFormat.OpenXml.Wordprocessing.Paragraph>().First(x => x.InnerText.Contains(text));
                    return System.Xml.Linq.XElement.Parse(p.OuterXml);
                }
                var same = System.Xml.Linq.XNode.DeepEquals(Para(fieldsDoc, "Dear"), Para(updated, "Dear"))
                           && System.Xml.Linq.XNode.DeepEquals(Para(fieldsDoc, "Salutation"), Para(updated, "Salutation"));
                using var doc = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(updated, false);
                var body = doc.MainDocumentPart.Document.Body;
                var instr = body.Descendants<DocumentFormat.OpenXml.Wordprocessing.FieldCode>().Select(c => c.Text).ToList();
                return same && instr.Contains(" DATE \\@ \"MMMM d, yyyy\" ") && instr.Contains(" TOC \\o \"1-3\" \\h \\z \\u ")
                       && body.InnerText.Contains(DateTime.Now.ToString("MMMM d, yyyy"));
            });
            step("fields: second generation is stable", () =>
            {
                var loaded = FileFormats.Load(updated);
                FileFormats.Save(loaded.Doc, loaded.Page, updated2, loaded.SourcePackage, loaded.Sections, loaded.Review);
                using var a = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(updated, false);
                using var b = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(updated2, false);
                return System.Xml.Linq.XNode.DeepEquals(System.Xml.Linq.XElement.Parse(a.MainDocumentPart.Document.Body.OuterXml),
                                                        System.Xml.Linq.XElement.Parse(b.MainDocumentPart.Document.Body.OuterXml));
            });
        }

        var complexDoc = Path.GetFullPath(Path.Combine(folder, "..", "complex.docx"));
        if (File.Exists(complexDoc))
        {
            step("fields: update the TOC of complex.docx and save (preserve)", () =>
            {
                SetDocument(FileFormats.Load(complexDoc), complexDoc);
                RepaginateNow(true);
                if (Toc() == null) return false;
                UpdateToc(Toc(), entire: true);
                var texts = Entries().Select(EntryText).ToList();
                var output = Path.Combine(folder, "complex_toc.docx");
                FileFormats.Save(Editor.Document, _page, output, _sourcePackage, _sections, _review);
                using var pkg = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(output, false);
                var instr = pkg.MainDocumentPart.Document.Body.Descendants<DocumentFormat.OpenXml.Wordprocessing.FieldCode>().Select(c => c.Text).ToList();
                return texts.Any(t => t.StartsWith("Introduction")) && texts.Any(t => t.StartsWith("Details")) && texts.Any(t => t.StartsWith("Styles and theme"))
                       && PagesMatch() && instr.Contains(" TOC \\o \"1-3\" \\h \\z \\u ");
            });
        }
    }

    /// <summary>Screenshot of the top of the document (self-test review image).</summary>
    private void SaveScreenshotOfToc(string path)
    {
        try
        {
            DocScroller.ScrollToTop();
            UpdateLayout();
            Dispatcher.Invoke(DispatcherPriority.Render, new Action(() => { }));
            var target = DocScroller;
            var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap((int)Math.Max(1, target.ActualWidth), (int)Math.Max(1, Math.Min(target.ActualHeight, 900)), 96, 96, PixelFormats.Pbgra32);
            bmp.Render(target);
            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
            using var fs = File.Create(path);
            enc.Save(fs);
        }
        catch (Exception) { }
    }

    #endregion
}
