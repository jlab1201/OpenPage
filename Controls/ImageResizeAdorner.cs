using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace OpenPage.Controls;

/// <summary>Corner handles that resize a picture in the document, keeping its proportions.</summary>
public class ImageResizeAdorner : Adorner
{
    private readonly Image _image;
    private readonly VisualCollection _visuals;
    private readonly Thumb[] _thumbs = new Thumb[4];
    private readonly double _maxWidth;
    private double _ratio;

    /// <summary>Raised after the user finishes dragging a handle.</summary>
    public event Action Resized;

    public ImageResizeAdorner(Image image, double maxWidth) : base(image)
    {
        _image = image;
        _maxWidth = maxWidth;
        _visuals = new VisualCollection(this);
        var cursors = new[] { Cursors.SizeNWSE, Cursors.SizeNESW, Cursors.SizeNESW, Cursors.SizeNWSE };
        for (int i = 0; i < 4; i++)
        {
            int corner = i; // 0 top-left, 1 top-right, 2 bottom-left, 3 bottom-right
            var thumb = new Thumb { Width = 9, Height = 9, Cursor = cursors[i], Template = HandleTemplate() };
            thumb.DragStarted += (_, _) => _ratio = _image.ActualHeight / Math.Max(1, _image.ActualWidth);
            thumb.DragDelta += (_, e) => Drag(corner, e.HorizontalChange);
            thumb.DragCompleted += (_, _) => Resized?.Invoke();
            _thumbs[i] = thumb;
            _visuals.Add(thumb);
        }
    }

    private void Drag(int corner, double dx)
    {
        // Pictures sit inline, so their left edge stays put: dragging a left handle outward grows the picture.
        var sign = corner is 1 or 3 ? 1 : -1;
        var width = Math.Clamp(_image.ActualWidth + sign * dx, 16, _maxWidth);
        _image.Width = width;
        _image.Height = Math.Max(8, width * _ratio);
    }

    private static ControlTemplate _template;

    private static ControlTemplate HandleTemplate()
    {
        if (_template != null) return _template;
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.BackgroundProperty, Brushes.White);
        border.SetValue(Border.BorderBrushProperty, new SolidColorBrush(Color.FromRgb(0x0F, 0x76, 0x6E)));
        border.SetValue(Border.BorderThicknessProperty, new Thickness(1.2));
        _template = new ControlTemplate(typeof(Thumb)) { VisualTree = border };
        return _template;
    }

    protected override int VisualChildrenCount => _visuals.Count;
    protected override Visual GetVisualChild(int index) => _visuals[index];

    protected override Size ArrangeOverride(Size finalSize)
    {
        double w = _image.ActualWidth, h = _image.ActualHeight, s = 4.5;
        _thumbs[0].Arrange(new Rect(-s, -s, 9, 9));
        _thumbs[1].Arrange(new Rect(w - s, -s, 9, 9));
        _thumbs[2].Arrange(new Rect(-s, h - s, 9, 9));
        _thumbs[3].Arrange(new Rect(w - s, h - s, 9, 9));
        return finalSize;
    }

    protected override void OnRender(DrawingContext dc)
    {
        var pen = new Pen(new SolidColorBrush(Color.FromRgb(0x0F, 0x76, 0x6E)), 1);
        dc.DrawRectangle(null, pen, new Rect(0, 0, _image.ActualWidth, _image.ActualHeight));
    }
}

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
