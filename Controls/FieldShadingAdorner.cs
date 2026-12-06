using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace OpenPage.Controls;

/// <summary>
/// Display-only field decorations on the body editor (MainWindow.Fields.cs): Word's gray shading of the field that holds
/// the caret, and field codes ("{ PAGE \* MERGEFORMAT }") drawn over a field's result while codes are shown. Nothing in
/// the document changes (the code marker only gets a display width so the code text has room).
/// </summary>
public sealed class FieldShadingAdorner : Adorner
{
    public sealed record CodeView(TextPointer Start, TextPointer End, string Text, FontFamily Font, double FontSize, bool Shaded);

    private static readonly Brush Shade = Frozen(Color.FromArgb(0x55, 0xA6, 0xA6, 0xA6));
    private static readonly Brush CodeShade = Frozen(Color.FromRgb(0xE4, 0xE4, 0xE4));
    private static readonly Brush Paper = Brushes.White;

    private readonly RichTextBox _editor;
    private IReadOnlyList<(TextPointer Start, TextPointer End)> _shaded = Array.Empty<(TextPointer, TextPointer)>();
    private IReadOnlyList<CodeView> _codes = Array.Empty<CodeView>();

    public FieldShadingAdorner(RichTextBox editor) : base(editor)
    {
        _editor = editor;
        IsHitTestVisible = false;
    }

    private static Brush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    public bool HasContent => _shaded.Count > 0 || _codes.Count > 0;

    public void Set(IReadOnlyList<(TextPointer Start, TextPointer End)> shaded, IReadOnlyList<CodeView> codes)
    {
        _shaded = shaded ?? Array.Empty<(TextPointer, TextPointer)>();
        _codes = codes ?? Array.Empty<CodeView>();
        InvalidateVisual();
    }

    /// <summary>Line boxes covering a range (character rectangles united per line).</summary>
    public static List<Rect> LineRects(TextPointer start, TextPointer end)
    {
        var lines = new List<Rect>();
        if (start == null || end == null) return lines;
        Rect? line = null;
        for (var p = start; p != null && p.CompareTo(end) < 0; p = p.GetNextInsertionPosition(LogicalDirection.Forward))
        {
            var next = p.GetNextInsertionPosition(LogicalDirection.Forward);
            if (next == null) break;
            if (next.CompareTo(end) > 0) next = end;
            var a = p.GetCharacterRect(LogicalDirection.Forward);
            var b = next.GetCharacterRect(LogicalDirection.Backward);
            if (a.IsEmpty || b.IsEmpty || double.IsInfinity(a.Top)) continue;
            if (b.Top > a.Bottom - 1) b = new Rect(a.Right, a.Top, 0, a.Height); // the next position starts a new line
            var box = new Rect(new Point(a.Left, a.Top), new Point(Math.Max(a.Left, b.Left), Math.Max(a.Bottom, b.Bottom)));
            if (line is Rect l && Math.Abs(l.Top - box.Top) < 2) line = Rect.Union(l, box);
            else
            {
                if (line is Rect done) lines.Add(done);
                line = box;
            }
        }
        if (line is Rect last) lines.Add(last);
        if (lines.Count == 0)
        {
            var r = start.GetCharacterRect(LogicalDirection.Forward);
            if (!r.IsEmpty && !double.IsInfinity(r.Top)) lines.Add(new Rect(r.Left, r.Top, 0, r.Height));
        }
        return lines;
    }

    protected override void OnRender(DrawingContext dc)
    {
        foreach (var (start, end) in _shaded)
            foreach (var r in LineRects(start, end))
                if (r.Width > 0) dc.DrawRectangle(Shade, null, r);

        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        foreach (var code in _codes)
        {
            var rects = LineRects(code.Start, code.End);
            if (rects.Count == 0) continue;
            var text = new FormattedText(code.Text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface(code.Font ?? new FontFamily("Calibri"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
                Math.Max(1, code.FontSize), Brushes.Black, dpi);
            foreach (var r in rects) dc.DrawRectangle(Paper, null, new Rect(r.Left, r.Top, Math.Max(r.Width, 0), r.Height));
            var first = rects[0];
            var box = new Rect(first.Left, first.Top, Math.Max(first.Width, text.WidthIncludingTrailingWhitespace), first.Height);
            dc.DrawRectangle(code.Shaded ? CodeShade : Paper, null, box);
            dc.DrawText(text, new Point(first.Left, first.Top + Math.Max(0, (first.Height - text.Height) / 2)));
        }
    }
}
