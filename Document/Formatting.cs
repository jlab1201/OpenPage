using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace OpenPage.Document;

/// <summary>Formatting commands applied to the editor's selection.</summary>
public static class Formatting
{
    /// <summary>Superscript/subscript text is drawn at this fraction of the normal size.</summary>
    public const double ScriptScale = 0.65;

    /// <summary>WPF's own Superscript alignment sits far above the line; TextTop matches Word more closely.</summary>
    public const BaselineAlignment Superscript = BaselineAlignment.TextTop;

    public static readonly double[] FontSizes = { 8, 9, 10, 10.5, 11, 12, 14, 16, 18, 20, 22, 24, 26, 28, 36, 48, 72 };

    public static object Get(RichTextBox rtb, DependencyProperty dp) => rtb.Selection.GetPropertyValue(dp);

    public static void Set(RichTextBox rtb, DependencyProperty dp, object value)
    {
        rtb.Selection.ApplyPropertyValue(dp, value);
        rtb.Focus();
    }

    public static bool HasDecoration(RichTextBox rtb, TextDecorationLocation location) =>
        Get(rtb, Inline.TextDecorationsProperty) is TextDecorationCollection c && c.Any(d => d.Location == location);

    public static void ToggleDecoration(RichTextBox rtb, TextDecorationLocation location)
    {
        var current = Get(rtb, Inline.TextDecorationsProperty) as TextDecorationCollection ?? new TextDecorationCollection();
        var on = current.Any(d => d.Location == location);
        var result = new TextDecorationCollection(current.Where(d => d.Location != location));
        if (!on)
            result.Add(location == TextDecorationLocation.Underline ? TextDecorations.Underline : TextDecorations.Strikethrough);
        Set(rtb, Inline.TextDecorationsProperty, result);
    }

    public static void ToggleScript(RichTextBox rtb, BaselineAlignment target)
    {
        var current = Get(rtb, Inline.BaselineAlignmentProperty) as BaselineAlignment? ?? BaselineAlignment.Baseline;
        var size = Get(rtb, TextElement.FontSizeProperty) is double s ? s : Units.PtToPx(DocStyles.DefaultSizePt);
        var wasScript = current is Formatting.Superscript or BaselineAlignment.Subscript;
        rtb.BeginChange();
        if (current == target)
        {
            Set(rtb, Inline.BaselineAlignmentProperty, BaselineAlignment.Baseline);
            Set(rtb, TextElement.FontSizeProperty, size / ScriptScale);
        }
        else
        {
            Set(rtb, Inline.BaselineAlignmentProperty, target);
            if (!wasScript) Set(rtb, TextElement.FontSizeProperty, size * ScriptScale);
        }
        rtb.EndChange();
    }

    public static void SetFontSizePt(RichTextBox rtb, double pt)
    {
        if (pt < 1 || pt > 1638) return;
        Set(rtb, TextElement.FontSizeProperty, Units.PtToPx(pt));
    }

    public static void StepFontSize(RichTextBox rtb, int direction)
    {
        var px = Get(rtb, TextElement.FontSizeProperty) is double s ? s : Units.PtToPx(DocStyles.DefaultSizePt);
        var pt = Math.Round(Units.PxToPt(px) * 2) / 2;
        var next = direction > 0
            ? FontSizes.Where(f => f > pt).DefaultIfEmpty(pt + 10).First()
            : FontSizes.Where(f => f < pt).DefaultIfEmpty(Math.Max(1, pt - 1)).Last();
        SetFontSizePt(rtb, next);
    }

    public static void SetHighlight(RichTextBox rtb, Color? color) =>
        Set(rtb, TextElement.BackgroundProperty, color is Color c ? new SolidColorBrush(c) : Brushes.Transparent);

    public static void ClearFormatting(RichTextBox rtb)
    {
        using (rtb.DeclareChangeBlock())
        using (RevisionOps.KeepKeys(rtb.Selection.Start, rtb.Selection.End)) // tracked changes aren't formatting (RevisionOps.cs)
            rtb.Selection.ClearAllProperties();
        rtb.Focus();
    }

    public static void ApplyStyle(RichTextBox rtb, ParaStyle style)
    {
        // The document's own definition of the style when it has one (StyleOps.cs), else the built-in values.
        var sheet = StyleOps.GetSheet(rtb.Document);
        var docStyle = sheet?.Find(style.Id) ?? sheet?.FindByName(style.Name, "paragraph");
        if (docStyle is { IsParagraph: true })
        {
            ApplyStyle(rtb, docStyle, sheet);
            return;
        }
        rtb.BeginChange();
        foreach (var p in DocHelpers.ParagraphsIn(rtb.Selection)) DocStyles.Apply(p, style);
        rtb.EndChange();
        rtb.Focus();
    }

    /// <summary>Applies one of the document's styles: a paragraph style to the selected paragraphs, a character style to the selection.</summary>
    public static void ApplyStyle(RichTextBox rtb, DocStyle style, StyleSheet sheet)
    {
        if (style == null || sheet == null) return;
        if (style.IsCharacter) StyleOps.ApplyCharacterStyle(rtb, style, sheet);
        else
        {
            rtb.BeginChange();
            foreach (var p in DocHelpers.ParagraphsIn(rtb.Selection)) StyleOps.ApplyParagraphStyle(p, style, sheet);
            rtb.EndChange();
        }
        rtb.Focus();
    }

    public static void SetLineSpacing(RichTextBox rtb, double factor)
    {
        rtb.BeginChange();
        foreach (var p in DocHelpers.ParagraphsIn(rtb.Selection))
        {
            p.ClearValue(Block.LineStackingStrategyProperty);
            if (factor <= 1.0) p.ClearValue(Paragraph.LineHeightProperty);
            else p.LineHeight = factor * p.FontSize * DocStyles.SingleLineRatio;
        }
        rtb.EndChange();
        rtb.Focus();
    }

    public static void SetSpaceAfter(RichTextBox rtb, double pt)
    {
        rtb.BeginChange();
        foreach (var p in DocHelpers.ParagraphsIn(rtb.Selection))
            p.Margin = new Thickness(p.Margin.Left, p.Margin.Top, p.Margin.Right, Units.PtToPx(pt));
        rtb.EndChange();
        rtb.Focus();
    }

    public static void SetListMarker(RichTextBox rtb, TextMarkerStyle marker)
    {
        var list = DocHelpers.FindAncestor<List>(rtb.Selection.Start.Paragraph);
        if (list == null)
        {
            if (IsBullet(marker)) EditingCommands.ToggleBullets.Execute(null, rtb);
            else EditingCommands.ToggleNumbering.Execute(null, rtb);
            list = DocHelpers.FindAncestor<List>(rtb.Selection.Start.Paragraph);
        }
        if (list != null && list.MarkerStyle != marker)
        {
            list.MarkerStyle = marker;
            list.ClearValue(Ooxml.NumIdProperty); // no longer matches the original numbering definition
        }
        NormalizeListSpacing(rtb);
        rtb.Focus();
    }

    /// <summary>
    /// Word keeps list items tight (contextual spacing) with normal spacing after the whole list.
    /// Call after list commands so the caret's list, or the paragraph that just left a list, looks right.
    /// </summary>
    public static void NormalizeListSpacing(RichTextBox rtb)
    {
        var after = Units.PtToPx(DocStyles.Normal.SpaceAfterPt);
        foreach (var p in DocHelpers.ParagraphsIn(rtb.Selection))
        {
            List outer = null;
            for (var l = DocHelpers.FindAncestor<List>(p); l != null; l = DocHelpers.FindAncestor<List>(l.Parent))
                outer = l;

            if (outer == null)
            {
                if (p.Margin.Bottom == 0 && p.Tag == null)
                    p.Margin = new Thickness(p.Margin.Left, p.Margin.Top, p.Margin.Right, after);
                continue;
            }
            outer.Margin = new Thickness(0, 0, 0, after);
            foreach (var item in outer.ListItems)
                foreach (var ip in DocHelpers.AllParagraphs(item.Blocks))
                    ip.Margin = new Thickness(ip.Margin.Left, ip.Margin.Top, ip.Margin.Right, 0);
        }
    }

    public static bool IsBullet(TextMarkerStyle m) =>
        m is TextMarkerStyle.Disc or TextMarkerStyle.Circle or TextMarkerStyle.Square or TextMarkerStyle.Box;

    /// <summary>
    /// Sets indents (pixels) on every paragraph in the selection as one undo step; null keeps a value.
    /// left = Margin.Left, firstLine = TextIndent (negative = hanging, never past the left edge), right = Margin.Right.
    /// </summary>
    public static void SetIndents(RichTextBox rtb, double? left, double? firstLine, double? right)
    {
        rtb.BeginChange();
        try
        {
            foreach (var p in DocHelpers.ParagraphsIn(rtb.Selection))
            {
                var m = p.Margin;
                if (left is double l) m.Left = Math.Max(0, l);
                if (right is double r) m.Right = Math.Max(0, r);
                if (m != p.Margin) p.Margin = m;
                var indent = Math.Max(firstLine ?? p.TextIndent, -m.Left);
                if (Math.Abs(indent - p.TextIndent) > 0.01)
                {
                    try { p.TextIndent = indent; } catch (ArgumentException) { }
                }
            }
        }
        finally
        {
            rtb.EndChange();
        }
    }

    public static void InsertPageBreak(RichTextBox rtb)
    {
        rtb.BeginChange();
        if (!rtb.Selection.IsEmpty) rtb.Selection.Text = "";
        var pos = rtb.CaretPosition.InsertParagraphBreak();
        if (pos.Paragraph != null)
        {
            DocHelpers.SetPageBreak(pos.Paragraph, true);
            rtb.CaretPosition = pos;
        }
        rtb.EndChange();
        rtb.Focus();
    }

    public static void InsertText(RichTextBox rtb, string text)
    {
        rtb.Selection.Text = text;
        rtb.CaretPosition = rtb.Selection.End;
        rtb.Focus();
    }

    public static void InsertImage(RichTextBox rtb, byte[] bytes, string contentType, double maxWidth)
    {
        var bmp = DocHelpers.LoadBitmap(bytes);
        double w = bmp.Width, h = bmp.Height;
        if (w > maxWidth) { h *= maxWidth / w; w = maxWidth; }
        var img = DocHelpers.CreateImage(bytes, contentType, w, h);
        rtb.BeginChange();
        if (!rtb.Selection.IsEmpty) rtb.Selection.Text = "";
        var container = new InlineUIContainer(img, rtb.CaretPosition.GetInsertionPosition(LogicalDirection.Forward))
        {
            BaselineAlignment = BaselineAlignment.Bottom
        };
        rtb.CaretPosition = container.ElementEnd;
        rtb.EndChange();
        rtb.Focus();
    }

    public static bool ResizeImages(RichTextBox rtb, double factor)
    {
        var images = DocHelpers.ImagesIn(rtb.Selection).ToList();
        foreach (var img in images)
        {
            img.Width = Math.Max(8, img.Width * factor);
            img.Height = Math.Max(8, img.Height * factor);
        }
        return images.Count > 0;
    }

    public static void InsertHyperlink(RichTextBox rtb, string text, Uri uri)
    {
        rtb.BeginChange();
        var sel = rtb.Selection;
        if (sel.IsEmpty || sel.Text != text)
        {
            sel.Text = text;
        }
        var start = sel.Start.GetInsertionPosition(LogicalDirection.Forward);
        var end = sel.End.GetInsertionPosition(LogicalDirection.Backward);
        if (start.Paragraph != null && start.Paragraph == end.Paragraph)
        {
            var link = new Hyperlink(start, end) { NavigateUri = uri };
            rtb.CaretPosition = link.ElementEnd.GetNextInsertionPosition(LogicalDirection.Forward) ?? link.ElementEnd;
        }
        rtb.EndChange();
        rtb.Focus();
    }

    /// <summary>Turns a link back into ordinary text.</summary>
    public static void RemoveHyperlink(RichTextBox rtb, Hyperlink link)
    {
        rtb.BeginChange();
        var siblings = link.SiblingInlines;
        foreach (var inline in link.Inlines.ToList())
        {
            link.Inlines.Remove(inline);
            // Link colors/underline set when the file was read would otherwise linger.
            inline.ClearValue(TextElement.ForegroundProperty);
            inline.ClearValue(Inline.TextDecorationsProperty);
            siblings.InsertBefore(link, inline);
        }
        siblings.Remove(link);
        rtb.EndChange();
        rtb.Focus();
    }

    /// <summary>Pastes clipboard text without its formatting.</summary>
    public static void PasteAsText(RichTextBox rtb)
    {
        var text = RetryClipboard(() => Clipboard.ContainsText() ? Clipboard.GetText() : null)?.Replace("\r\n", "\n");
        if (text == null) return;
        rtb.BeginChange();
        var lines = text.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            if (i > 0)
            {
                if (!rtb.Selection.IsEmpty) rtb.Selection.Text = "";
                rtb.CaretPosition = rtb.CaretPosition.InsertParagraphBreak();
            }
            rtb.Selection.Text = lines[i];
            rtb.CaretPosition = rtb.Selection.End;
        }
        rtb.EndChange();
        rtb.Focus();
    }

    /// <summary>Another program can hold the clipboard for a moment; retry briefly instead of failing.</summary>
    public static T RetryClipboard<T>(Func<T> action)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { return action(); }
            catch (System.Runtime.InteropServices.COMException) when (attempt < 40)
            {
                Thread.Sleep(50);
            }
        }
    }

    /// <summary>Restores pictures to their natural size (limited to the text width).</summary>
    public static bool ResetImageSize(RichTextBox rtb, double maxWidth)
    {
        var images = DocHelpers.ImagesIn(rtb.Selection).ToList();
        foreach (var img in images)
        {
            if (img.Source is not ImageSource src) continue;
            double w = src.Width, h = src.Height;
            if (w > maxWidth) { h *= maxWidth / w; w = maxWidth; }
            img.Width = w;
            img.Height = h;
        }
        return images.Count > 0;
    }

    #region Format painter

    private static readonly DependencyProperty[] PainterProps =
    {
        TextElement.FontFamilyProperty, TextElement.FontSizeProperty, TextElement.FontWeightProperty,
        TextElement.FontStyleProperty, TextElement.ForegroundProperty, TextElement.BackgroundProperty,
        Inline.TextDecorationsProperty, Inline.BaselineAlignmentProperty,
    };

    public static Dictionary<DependencyProperty, object> CaptureFormat(RichTextBox rtb)
    {
        var range = rtb.Selection.IsEmpty
            ? new TextRange(rtb.CaretPosition, rtb.CaretPosition)
            : new TextRange(rtb.Selection.Start, rtb.Selection.Start.GetPositionAtOffset(1) ?? rtb.Selection.End);
        return PainterProps.ToDictionary(p => p, p => range.GetPropertyValue(p));
    }

    public static void PasteFormat(RichTextBox rtb, Dictionary<DependencyProperty, object> format)
    {
        rtb.BeginChange();
        foreach (var (dp, value) in format)
        {
            if (value == DependencyProperty.UnsetValue) continue;
            if (value == null && dp == Inline.TextDecorationsProperty)
                rtb.Selection.ApplyPropertyValue(dp, new TextDecorationCollection());
            else if (value != null)
                rtb.Selection.ApplyPropertyValue(dp, value);
        }
        rtb.EndChange();
    }

    #endregion

    #region Tables

    // Table commands live in TableOps.cs (Phase 5 table model); these keep the older entry points.

    public static Table CreateTable(int rows, int cols, double width) => TableOps.CreateTable(rows, cols, width);

    public static void InsertTable(RichTextBox rtb, int rows, int cols, double width)
    {
        rtb.BeginChange();
        var para = rtb.CaretPosition.Paragraph;
        // The table goes next to the caret's paragraph: in a list item or a table cell it gets the room left there (as in
        // Word), not the whole text width, or its right edge would run past the margin / the cell. A table is a block of
        // its own: it never takes the paragraph's indents (its left border is on the container's left edge) and its
        // border box is exactly the available width, so the right border lands on the right margin.
        var table = CreateTable(rows, cols, TableOps.AvailableWidth(para?.Parent, width));
        if (para == null)
        {
            rtb.Document.Blocks.Add(table);
        }
        else
        {
            // Like Word: in an empty paragraph (or with the caret at the start of one) the table takes the paragraph's
            // place and the paragraph (with its section break, if any) follows it; otherwise the table follows it.
            var isEmpty = new TextRange(para.ContentStart, para.ContentEnd).IsEmpty;
            var atStart = rtb.Selection.IsEmpty && rtb.CaretPosition.CompareTo(para.ContentStart.GetInsertionPosition(LogicalDirection.Forward)) <= 0;
            if (isEmpty || atStart) para.SiblingBlocks.InsertBefore(para, table);
            else para.SiblingBlocks.InsertAfter(para, table);
        }
        TableOps.EnsureParagraphAfter(table); // Word always keeps a paragraph after a table
        if (table.PreviousBlock is Table previous) TableOps.EnsureParagraphAfter(previous);
        var first = table.RowGroups[0].Rows[0].Cells[0].Blocks.FirstBlock;
        rtb.CaretPosition = first.ContentStart;
        rtb.EndChange();
        TableOps.RaiseChanged(rtb);
        rtb.Focus();
    }

    public static TableCell CurrentCell(RichTextBox rtb) => DocHelpers.FindAncestor<TableCell>(rtb.CaretPosition.Paragraph);

    public static void InsertRow(RichTextBox rtb, bool below) { TableOps.InsertRows(rtb, below); rtb.Focus(); }

    public static void InsertColumn(RichTextBox rtb, bool right) { TableOps.InsertColumns(rtb, right); rtb.Focus(); }

    public static void DeleteRow(RichTextBox rtb) { TableOps.DeleteRows(rtb); rtb.Focus(); }

    public static void DeleteColumn(RichTextBox rtb) { TableOps.DeleteColumns(rtb); rtb.Focus(); }

    public static void DeleteTable(RichTextBox rtb) { TableOps.DeleteTable(rtb); rtb.Focus(); }

    #endregion
}
