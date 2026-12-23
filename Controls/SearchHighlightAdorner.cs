using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace OpenPage.Controls;

/// <summary>Draws a highlight behind every search match without touching the document.</summary>
public class SearchHighlightAdorner : Adorner
{
    private readonly RichTextBox _editor;
    private IReadOnlyList<TextRange> _ranges = Array.Empty<TextRange>();
    private static readonly Brush Fill = new SolidColorBrush(Color.FromArgb(0x70, 0xFF, 0xD7, 0x00));

    public SearchHighlightAdorner(RichTextBox editor) : base(editor)
    {
        _editor = editor;
        IsHitTestVisible = false;
    }

    public void SetRanges(IReadOnlyList<TextRange> ranges)
    {
        _ranges = ranges ?? Array.Empty<TextRange>();
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        foreach (var range in _ranges)
        {
            // Union the character boxes line by line so matches that wrap are covered too.
            Rect? line = null;
            for (var p = range.Start; p != null && p.CompareTo(range.End) < 0; p = p.GetNextInsertionPosition(LogicalDirection.Forward))
            {
                var next = p.GetNextInsertionPosition(LogicalDirection.Forward);
                if (next == null) break;
                var a = p.GetCharacterRect(LogicalDirection.Forward);
                var b = next.GetCharacterRect(LogicalDirection.Backward);
                if (a.IsEmpty || b.IsEmpty) continue;
                var box = new Rect(new Point(a.Left, a.Top), new Point(Math.Max(a.Left, b.Left), Math.Max(a.Bottom, b.Bottom)));
                if (line is Rect l && Math.Abs(l.Top - box.Top) < 2) line = Rect.Union(l, box);
                else
                {
                    if (line is Rect done) dc.DrawRectangle(Fill, null, done);
                    line = box;
                }
            }
            if (line is Rect last) dc.DrawRectangle(Fill, null, last);
        }
    }
}
