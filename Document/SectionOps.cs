using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace OpenPage.Document;

/*
 * Editing operations on sections and headers/footers (model: Sections.cs), used by the UI.
 *
 * Section breaks behave like Word's:
 *  - The SectionInfo on a paragraph describes the section that ENDS there; its Start says how that section began.
 *    The break label ("Section Break (Next Page)") therefore shows the Start of the FOLLOWING section.
 *  - Enter: WPF copies a paragraph's local values to both halves when it splits it, so both carry the SectionInfo;
 *    Enumerate counts only the last one, i.e. the break stays at the end of the section. Normalize then removes the
 *    duplicate (and its break decoration).
 *  - Delete / Backspace across a paragraph mark: WPF keeps the FIRST paragraph's local values, Word keeps the mark of
 *    the SECOND paragraph (the section break is that mark). PrepareMerge/FinishMerge fix this up: after the merge the
 *    surviving paragraph carries what the removed one carried, so deleting a break merges the section into the next
 *    one, and deleting the paragraph mark before a break keeps the break.
 */
public static class SectionOps
{
    private const double LabelHeight = 13;

    #region Section break decoration

    /// <summary>1 = label only (the paragraph had a bottom border), 2 = label and bottom line added here.</summary>
    private static readonly DependencyProperty BreakDecorProperty =
        DependencyProperty.RegisterAttached("BreakDecor", typeof(int), typeof(SectionOps),
            new PropertyMetadata(0, (d, _) => LayoutPadding.Refresh(d))); // labeled breaks stay visible in the page view

    /// <summary>True when the paragraph shows a "Section Break (…)" label (kept visible in the page view).</summary>
    public static bool IsBreakDecorated(DependencyObject p) => (int)p.GetValue(BreakDecorProperty) != 0;

    private static readonly Dictionary<SectionStart, Brush> LabelBrushes = new();

    /// <summary>Word's formatting-mark text for a break followed by a section that starts this way.</summary>
    public static string BreakLabel(SectionStart nextStart) => nextStart switch
    {
        SectionStart.Continuous => "Section Break (Continuous)",
        SectionStart.EvenPage => "Section Break (Even Page)",
        SectionStart.OddPage => "Section Break (Odd Page)",
        _ => "Section Break (Next Page)",
    };

    private static Brush LabelBrush(SectionStart nextStart)
    {
        if (LabelBrushes.TryGetValue(nextStart, out var cached)) return cached;
        var text = new FormattedText(BreakLabel(nextStart), CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface("Segoe UI"), 9, Brushes.Gray, 1.0);
        var group = new DrawingGroup();
        group.Children.Add(new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, text.Width + 4, LabelHeight))));
        group.Children.Add(new GeometryDrawing(DocHelpers.PageBreakBrush, null, text.BuildGeometry(new Point(2, 0))));
        var brush = new DrawingBrush(group) { Stretch = Stretch.None, AlignmentX = AlignmentX.Right, AlignmentY = AlignmentY.Bottom };
        brush.Freeze();
        LabelBrushes[nextStart] = brush;
        return brush;
    }

    private static bool IsLabelBrush(Brush b) => b != null && LabelBrushes.ContainsValue(b);

    /// <summary>Gray line under the paragraph with a small "Section Break (...)" label (on-screen only; never saved).</summary>
    public static void DecorateBreak(Paragraph p, SectionStart nextStart)
    {
        if ((int)p.GetValue(BreakDecorProperty) == 0)
        {
            var addLine = p.BorderThickness.Bottom == 0;
            if (addLine)
            {
                if (p.BorderBrush == null) p.BorderBrush = DocHelpers.PageBreakBrush;
                var t = p.BorderThickness;
                p.BorderThickness = new Thickness(t.Left, t.Top, t.Right, 1);
            }
            var pad = p.Padding;
            p.Padding = new Thickness(pad.Left, pad.Top, pad.Right, pad.Bottom + LabelHeight);
            p.SetValue(BreakDecorProperty, addLine ? 2 : 1);
        }
        if (p.Background == null || IsLabelBrush(p.Background)) p.Background = LabelBrush(nextStart);
    }

    /// <summary>Removes what DecorateBreak added.</summary>
    public static void UndecorateBreak(Paragraph p)
    {
        var flag = (int)p.GetValue(BreakDecorProperty);
        if (flag == 0) return;
        if (IsLabelBrush(p.Background)) p.ClearValue(TextElement.BackgroundProperty);
        var pad = p.Padding;
        p.Padding = new Thickness(pad.Left, pad.Top, pad.Right, Math.Max(0, pad.Bottom - LabelHeight));
        if (flag == 2)
        {
            var t = p.BorderThickness;
            p.BorderThickness = new Thickness(t.Left, t.Top, t.Right, 0);
        }
        p.ClearValue(BreakDecorProperty);
    }

    /// <summary>
    /// Removes section-break decorations from a document copy made for printing/paging (DocHelpers.Clone goes through
    /// XAML, which keeps the label brush but not the marker property, so this recognizes the decoration by its look).
    /// </summary>
    public static void StripBreakDecorations(FlowDocument doc)
    {
        foreach (var p in DocHelpers.AllParagraphs(doc.Blocks))
        {
            if ((int)p.GetValue(BreakDecorProperty) != 0) { UndecorateBreak(p); continue; }
            if (p.Background is not DrawingBrush) continue;
            p.ClearValue(TextElement.BackgroundProperty);
            var pad = p.Padding;
            p.Padding = new Thickness(pad.Left, pad.Top, pad.Right, Math.Max(0, pad.Bottom - LabelHeight));
            var t = p.BorderThickness;
            if (t.Bottom == 1 && p.BorderBrush is SolidColorBrush b && b.Color == ((SolidColorBrush)DocHelpers.PageBreakBrush).Color)
                p.BorderThickness = new Thickness(t.Left, t.Top, t.Right, 0);
        }
    }

    /// <summary>
    /// Makes the document consistent after editing: a SectionInfo stays only on the last paragraph carrying it (Enter
    /// copies it), Final is never on a paragraph, and exactly the section-ending paragraphs show a break label.
    /// </summary>
    public static void Normalize(DocumentSections sections, FlowDocument doc)
    {
        if (sections == null || doc == null) return;
        var paragraphs = DocHelpers.AllParagraphs(doc.Blocks).ToList();
        var last = new Dictionary<SectionInfo, Paragraph>();
        foreach (var p in paragraphs)
        {
            if (DocumentSections.GetSection(p) is not SectionInfo s) continue;
            if (ReferenceEquals(s, sections.Final)) { p.ClearValue(DocumentSections.SectionProperty); continue; }
            if (last.TryGetValue(s, out var earlier)) earlier.ClearValue(DocumentSections.SectionProperty);
            last[s] = p;
        }
        var ordered = sections.Enumerate(doc);
        var nextStart = new Dictionary<Paragraph, SectionStart>();
        for (int i = 0; i < ordered.Count - 1; i++) nextStart[ordered[i].End] = ordered[i + 1].Section.Start;
        foreach (var p in paragraphs)
        {
            if (nextStart.TryGetValue(p, out var next)) DecorateBreak(p, next);
            else UndecorateBreak(p);
        }
    }

    #endregion

    #region Sections

    /// <summary>The section containing a position of the main document, with its index in document order.</summary>
    public static (int Index, SectionInfo Section) GetSectionAt(DocumentSections sections, FlowDocument doc, TextPointer position)
    {
        var ordered = sections.Enumerate(doc);
        if (position != null && position.IsInSameDocument(doc.ContentStart))
        {
            for (int i = 0; i < ordered.Count - 1; i++)
                if (position.CompareTo(ordered[i].End.ContentEnd) <= 0) return (i, ordered[i].Section);
        }
        return (ordered.Count - 1, ordered[^1].Section);
    }

    /// <summary>
    /// Insert › Breaks › Section Break at the caret, like Word: the text before the caret becomes a new section that takes
    /// over the current section's settings, headers/footers and page-number restart; the current section continues after
    /// the break and starts as requested. Both sections show the same header/footer CONTENT INSTANCES (editing one edits
    /// both, like Word's "Same as Previous"); the current section keeps its own references rather than losing them, so an
    /// Undo of the break (which WPF can't extend to this model) never leaves it without headers. False inside a table.
    /// </summary>
    public static bool InsertSectionBreak(RichTextBox rtb, DocumentSections sections, SectionStart start)
    {
        var doc = rtb.Document;
        var para = rtb.Selection.Start.Paragraph;
        if (para == null || DocHelpers.FindAncestor<TableCell>(para) != null) return false;
        rtb.BeginChange();
        try
        {
            if (!rtb.Selection.IsEmpty) rtb.Selection.Text = "";
            var (_, current) = GetSectionAt(sections, doc, rtb.CaretPosition);
            var after = rtb.CaretPosition.InsertParagraphBreak();
            var before = after.Paragraph?.ContentStart.GetNextInsertionPosition(LogicalDirection.Backward)?.Paragraph;
            if (before == null) return false;

            var created = new SectionInfo
            {
                Page = current.Page.Clone(),
                Start = current.Start,
                DifferentFirstPage = current.DifferentFirstPage,
                HeaderDistance = current.HeaderDistance,
                FooterDistance = current.FooterDistance,
                PageNumberStart = current.PageNumberStart,
                OriginalXml = current.OriginalXml, // columns, borders, line numbers... are kept for the new section too
            };
            foreach (var kv in current.HeadersFooters) created.HeadersFooters[kv.Key] = kv.Value;
            current.PageNumberStart = null;
            current.Start = start;

            DocumentSections.SetSection(before, created);
            Normalize(sections, doc);
            rtb.CaretPosition = after;
            return true;
        }
        finally
        {
            rtb.EndChange();
        }
    }

    public static void SetDifferentFirstPage(SectionInfo section, bool on) => section.DifferentFirstPage = on;

    public static void SetDifferentOddEven(DocumentSections sections, bool on)
    {
        if (sections.DifferentOddEven == on) return;
        sections.DifferentOddEven = on;
        sections.IsDirty = true;
    }

    #endregion

    #region Merging paragraphs (Delete / Backspace)

    /// <summary>What a pending Delete/Backspace may merge; see PrepareMerge.</summary>
    public sealed class PendingMerge
    {
        internal Paragraph First, Last;
        internal SectionInfo LastSection;
    }

    /// <summary>
    /// Call before a key that may merge paragraphs (Delete, Backspace, or anything replacing a multi-paragraph selection);
    /// then FinishMerge after the edit. Null when no section break is involved.
    /// </summary>
    /// <param name="forward">Delete (true) or Backspace (false); only used when the selection is empty.</param>
    public static PendingMerge PrepareMerge(RichTextBox rtb, bool forward)
    {
        Paragraph first, last;
        if (!rtb.Selection.IsEmpty)
        {
            first = rtb.Selection.Start.Paragraph;
            last = rtb.Selection.End.Paragraph;
        }
        else if (forward)
        {
            first = rtb.CaretPosition.Paragraph;
            last = first?.ContentEnd.GetNextInsertionPosition(LogicalDirection.Forward)?.Paragraph;
        }
        else
        {
            last = rtb.CaretPosition.Paragraph;
            first = last?.ContentStart.GetNextInsertionPosition(LogicalDirection.Backward)?.Paragraph;
        }
        if (first == null || last == null || first == last) return null;
        if (DocumentSections.GetSection(first) == null && DocumentSections.GetSection(last) == null) return null;
        return new PendingMerge { First = first, Last = last, LastSection = DocumentSections.GetSection(last) };
    }

    /// <summary>When the edit merged the two paragraphs, the survivor gets the removed paragraph's section (Word keeps the second mark).</summary>
    public static void FinishMerge(DocumentSections sections, FlowDocument doc, PendingMerge pending)
    {
        if (pending == null) return;
        static bool InDoc(Paragraph p, FlowDocument d) => p.Parent != null && p.ContentStart.IsInSameDocument(d.ContentStart);
        if (InDoc(pending.Last, doc) || !InDoc(pending.First, doc)) return;
        if (pending.LastSection != null) DocumentSections.SetSection(pending.First, pending.LastSection);
        else pending.First.ClearValue(DocumentSections.SectionProperty);
        Normalize(sections, doc);
    }

    #endregion

    #region Headers and footers

    /// <summary>
    /// The header/footer a section defines itself, creating it if needed. A new one starts as a copy of the inherited
    /// one (Word's unlinking from "Same as Previous"), or empty.
    /// </summary>
    public static HeaderFooterContent GetOrCreateHeaderFooter(DocumentSections sections, FlowDocument body, int sectionIndex,
                                                              HeaderFooterKind kind, HeaderFooterType type)
    {
        var ordered = sections.Ordered(body);
        sectionIndex = Math.Clamp(sectionIndex, 0, ordered.Count - 1);
        var section = ordered[sectionIndex];
        if (section.HeadersFooters.TryGetValue((kind, type), out var existing)) return existing;
        HeaderFooterContent inherited = null;
        for (int i = sectionIndex - 1; i >= 0 && inherited == null; i--)
            ordered[i].HeadersFooters.TryGetValue((kind, type), out inherited);
        var content = new HeaderFooterContent
        {
            Document = inherited != null ? CloneDocument(inherited.Document) : CreateDefaultHeaderFooterDocument(body),
            IsDirty = true,
        };
        section.HeadersFooters[(kind, type)] = content;
        return content;
    }

    /// <summary>Removes a header/footer from the section (it then inherits again); the writer drops the reference.</summary>
    public static bool RemoveHeaderFooter(SectionInfo section, HeaderFooterKind kind, HeaderFooterType type) =>
        section.HeadersFooters.Remove((kind, type));

    /// <summary>An empty header/footer document: the body's default font and no paragraph spacing.</summary>
    public static FlowDocument CreateDefaultHeaderFooterDocument(FlowDocument body = null)
    {
        var doc = DocHelpers.CreateDocument();
        doc.Resources[typeof(Paragraph)] = new Style(typeof(Paragraph)) { Setters = { new Setter(Block.MarginProperty, new Thickness(0)) } };
        if (body != null)
        {
            doc.FontFamily = body.FontFamily;
            doc.FontSize = body.FontSize;
        }
        doc.Blocks.Add(new Paragraph());
        return doc;
    }

    /// <summary>Inserts a PAGE or NUMPAGES field (a Run with FieldCode and text "1") at the caret of a header/footer editor.</summary>
    public static Run InsertPageNumberField(RichTextBox rtb, string fieldCode)
    {
        rtb.BeginChange();
        try
        {
            if (!rtb.Selection.IsEmpty) rtb.Selection.Text = "";
            var pos = rtb.CaretPosition.GetInsertionPosition(LogicalDirection.Forward);
            var neighbor = pos.Parent as Run;
            var run = new Run("1", pos);
            if (neighbor != null)
            {
                // Same look as the text around it.
                foreach (var dp in new[] { TextElement.FontFamilyProperty, TextElement.FontSizeProperty, TextElement.FontWeightProperty,
                                           TextElement.FontStyleProperty, TextElement.ForegroundProperty })
                    if (neighbor.ReadLocalValue(dp) is var nv && nv != DependencyProperty.UnsetValue) run.SetValue(dp, nv);
            }
            DocumentSections.SetFieldCode(run, fieldCode);
            // Text typed right after a Run goes into it; give the caret a plain run of its own after the field.
            var next = new Run("", run.ElementEnd);
            foreach (var dp in new[] { TextElement.FontFamilyProperty, TextElement.FontSizeProperty, TextElement.FontWeightProperty,
                                       TextElement.FontStyleProperty, TextElement.ForegroundProperty })
                if (run.ReadLocalValue(dp) is var v && v != DependencyProperty.UnsetValue) next.SetValue(dp, v);
            rtb.CaretPosition = next.ContentStart.GetPositionAtOffset(0, LogicalDirection.Forward); // forward gravity: stays in "next"
            return run;
        }
        finally
        {
            rtb.EndChange();
        }
    }

    #endregion

    #region Cloning

    /// <summary>
    /// Deep copy of a (header/footer) document that keeps every local value, including attached properties such as
    /// FieldCode and the Ooxml snapshots (DocHelpers.Clone goes through XAML, which drops them).
    /// </summary>
    public static FlowDocument CloneDocument(FlowDocument source)
    {
        var copy = DocHelpers.CreateDocument();
        foreach (var key in source.Resources.Keys) copy.Resources[key] = source.Resources[key];
        CopyLocals(source, copy);
        foreach (var b in source.Blocks.ToList())
            if (CloneBlock(b) is Block c) copy.Blocks.Add(c);
        if (copy.Blocks.Count == 0) copy.Blocks.Add(new Paragraph());
        return copy;
    }

    private static T CopyLocals<T>(DependencyObject from, T to) where T : DependencyObject
    {
        var e = from.GetLocalValueEnumerator();
        while (e.MoveNext())
        {
            var entry = e.Current;
            if (entry.Property.ReadOnly) continue;
            try { to.SetValue(entry.Property, entry.Value); } catch (ArgumentException) { }
        }
        return to;
    }

    private static Block CloneBlock(Block block)
    {
        switch (block)
        {
            case Paragraph p:
                var para = CopyLocals(p, new Paragraph());
                foreach (var i in p.Inlines.ToList())
                    if (CloneInline(i) is Inline c) para.Inlines.Add(c);
                return para;
            case List l:
                var list = CopyLocals(l, new List());
                foreach (var item in l.ListItems.ToList())
                {
                    var li = CopyLocals(item, new ListItem());
                    foreach (var b in item.Blocks.ToList()) if (CloneBlock(b) is Block c) li.Blocks.Add(c);
                    list.ListItems.Add(li);
                }
                return list;
            case Table t:
                var table = CopyLocals(t, new Table());
                foreach (var col in t.Columns) table.Columns.Add(CopyLocals(col, new TableColumn()));
                foreach (var g in t.RowGroups)
                {
                    var group = CopyLocals(g, new TableRowGroup());
                    foreach (var r in g.Rows)
                    {
                        var row = CopyLocals(r, new TableRow());
                        foreach (var cell in r.Cells)
                        {
                            var nc = CopyLocals(cell, new TableCell());
                            foreach (var b in cell.Blocks.ToList()) if (CloneBlock(b) is Block c) nc.Blocks.Add(c);
                            row.Cells.Add(nc);
                        }
                        group.Rows.Add(row);
                    }
                    table.RowGroups.Add(group);
                }
                return table;
            case Section s:
                var section = CopyLocals(s, new Section());
                foreach (var b in s.Blocks.ToList()) if (CloneBlock(b) is Block c) section.Blocks.Add(c);
                return section;
            case BlockUIContainer bui when CloneElement(bui.Child) is UIElement child:
                return CopyLocals(bui, new BlockUIContainer(child));
            default:
                return null;
        }
    }

    private static Inline CloneInline(Inline inline)
    {
        switch (inline)
        {
            case Run r:
                return CopyLocals(r, new Run(r.Text));
            case LineBreak lb:
                return CopyLocals(lb, new LineBreak());
            case Span s:
                var span = (Span)Activator.CreateInstance(s.GetType());
                CopyLocals(s, span);
                foreach (var i in s.Inlines.ToList())
                    if (CloneInline(i) is Inline c) span.Inlines.Add(c);
                return span;
            case InlineUIContainer iui when CloneElement(iui.Child) is UIElement child:
                return CopyLocals(iui, new InlineUIContainer(child));
            default:
                return null;
        }
    }

    private static UIElement CloneElement(UIElement element) => element switch
    {
        Image img => new Image { Source = img.Source, Stretch = img.Stretch, Width = img.Width, Height = img.Height, Tag = img.Tag },
        OpaqueElement oe => new OpaqueElement(oe.Xml, oe.Kind)
        {
            Width = oe.Width,
            Height = oe.Height,
            IsHitTestVisible = oe.IsHitTestVisible,
            Background = oe.Background,
            BorderBrush = oe.BorderBrush,
            BorderThickness = oe.BorderThickness,
            Padding = oe.Padding,
            ToolTip = oe.ToolTip as string,
            Child = oe.Child is TextBlock tb
                ? new TextBlock { Text = tb.Text, FontFamily = tb.FontFamily, FontSize = tb.FontSize, FontStyle = tb.FontStyle, Foreground = tb.Foreground }
                : null,
        },
        _ => null,
    };

    #endregion
}
