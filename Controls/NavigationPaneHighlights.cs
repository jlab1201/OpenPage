using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace OpenPage.Controls;

/// <summary>
/// Highlights search results (navigation pane search, Find › Reading Highlight) without touching the document.
/// Only the matches inside the visible part of the document are measured and drawn (binary search over the
/// document-ordered matches), so thousands of results in a long document stay cheap to render.
/// </summary>
public class SearchResultsAdorner : Adorner
{
    private readonly RichTextBox _editor;
    private readonly Func<Rect> _viewport;
    private IReadOnlyList<(TextPointer Start, TextPointer End)> _ranges = Array.Empty<(TextPointer, TextPointer)>();
    private static readonly Brush Fill = Freeze(new SolidColorBrush(Color.FromArgb(0x80, 0xFF, 0xE0, 0x3D)));
    private static readonly Brush CurrentFill = Freeze(new SolidColorBrush(Color.FromArgb(0x90, 0xFF, 0xA5, 0x00)));

    private static Brush Freeze(Brush b) { b.Freeze(); return b; }

    /// <summary>Index of the "current" result (drawn darker); -1 for none.</summary>
    public int Current { get; private set; } = -1;

    public int Count => _ranges.Count;

    public SearchResultsAdorner(RichTextBox editor, Func<Rect> viewport) : base(editor)
    {
        _editor = editor;
        _viewport = viewport;
        IsHitTestVisible = false;
    }

    public void SetRanges(IReadOnlyList<(TextPointer Start, TextPointer End)> ranges, int current = -1)
    {
        _ranges = ranges ?? Array.Empty<(TextPointer, TextPointer)>();
        Current = current;
        InvalidateVisual();
    }

    public void SetCurrent(int index)
    {
        Current = index;
        InvalidateVisual();
    }

    private static Rect StartRect(TextPointer p)
    {
        try { return p.GetCharacterRect(LogicalDirection.Forward); }
        catch (InvalidOperationException) { return Rect.Empty; } // pointer from a replaced document
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (_ranges.Count == 0 || _editor.Document == null) return;
        var view = _viewport?.Invoke() ?? Rect.Empty;
        if (view.IsEmpty) view = new Rect(0, 0, _editor.ActualWidth, _editor.ActualHeight);
        // First match whose line could reach the viewport (matches are in document order, so their tops increase).
        int lo = 0, hi = _ranges.Count - 1, first = _ranges.Count;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            var r = StartRect(_ranges[mid].Start);
            if (r.IsEmpty || r.Bottom >= view.Top - 40) { first = mid; hi = mid - 1; }
            else lo = mid + 1;
        }
        for (int i = Math.Max(0, first - 1); i < _ranges.Count; i++)
        {
            var (start, end) = _ranges[i];
            if (!start.IsInSameDocument(_editor.Document.ContentStart)) return;
            var a = StartRect(start);
            if (a.IsEmpty) continue;
            if (a.Top > view.Bottom + 40) break;
            Draw(dc, start, end, i == Current ? CurrentFill : Fill);
        }
    }

    private static void Draw(DrawingContext dc, TextPointer start, TextPointer end, Brush fill)
    {
        var a = start.GetCharacterRect(LogicalDirection.Forward);
        var b = end.GetCharacterRect(LogicalDirection.Backward);
        if (!a.IsEmpty && !b.IsEmpty && Math.Abs(a.Top - b.Top) < 2 && b.Left >= a.Left)
        {
            dc.DrawRectangle(fill, null, new Rect(new Point(a.Left, a.Top), new Point(Math.Max(a.Left + 2, b.Left), Math.Max(a.Bottom, b.Bottom))));
            return;
        }
        // Wraps over lines: union the character boxes line by line.
        Rect? line = null;
        int guard = 0;
        for (var p = start; p != null && p.CompareTo(end) < 0 && guard++ < 2000; p = p.GetNextInsertionPosition(LogicalDirection.Forward))
        {
            var next = p.GetNextInsertionPosition(LogicalDirection.Forward);
            if (next == null) break;
            var ca = p.GetCharacterRect(LogicalDirection.Forward);
            var cb = next.GetCharacterRect(LogicalDirection.Backward);
            if (ca.IsEmpty || cb.IsEmpty) continue;
            var box = new Rect(new Point(ca.Left, ca.Top), new Point(Math.Max(ca.Left, cb.Left), Math.Max(ca.Bottom, cb.Bottom)));
            if (line is Rect l && Math.Abs(l.Top - box.Top) < 2) line = Rect.Union(l, box);
            else
            {
                if (line is Rect done) dc.DrawRectangle(fill, null, done);
                line = box;
            }
        }
        if (line is Rect last) dc.DrawRectangle(fill, null, last);
    }
}
