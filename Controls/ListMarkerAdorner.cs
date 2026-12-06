using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using OpenPage.Document;

namespace OpenPage.Controls;

/*
 * Draws the computed markers of multilevel list levels WPF can't draw ("1.1.", "1)", "(a)", custom bullets; see
 * Document/ListOps.cs) in front of each list item, over the editor, without touching the document. Markers are
 * recomputed after each edit (Invalidate) and only visible items are drawn.
 */
public class ListMarkerAdorner : Adorner
{
    private readonly RichTextBox _editor;
    private readonly Func<Rect> _viewport;
    private Dictionary<Paragraph, ListMarker> _markers;

    public ListMarkerAdorner(RichTextBox editor, Func<Rect> viewport) : base(editor)
    {
        _editor = editor;
        _viewport = viewport;
        IsHitTestVisible = false;
    }

    /// <summary>Markers drawn by the last render (text, rect), for the self-test.</summary>
    public List<(string Text, Rect Rect)> LastDrawn { get; } = new();

    /// <summary>The document changed: markers are recomputed at the next render.</summary>
    public void Invalidate()
    {
        _markers = null;
        InvalidateVisual();
    }

    public Dictionary<Paragraph, ListMarker> Markers => _markers ??= ListOps.ComputeMarkers(_editor.Document);

    protected override void OnRender(DrawingContext dc)
    {
        LastDrawn.Clear();
        if (_editor.Document == null || !_editor.IsLoaded) return;
        try { Draw(dc); }
        catch (InvalidOperationException) { } // layout not valid yet; the next render draws it
    }

    private void Draw(DrawingContext dc)
    {
        var view = _viewport();
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        foreach (var (p, m) in Markers)
        {
            if (!m.Custom || string.IsNullOrEmpty(m.Text) || !p.ContentStart.IsInSameDocument(_editor.Document.ContentStart)) continue;
            var rect = p.ContentStart.GetInsertionPosition(LogicalDirection.Forward).GetCharacterRect(LogicalDirection.Forward);
            if (rect.IsEmpty || double.IsInfinity(rect.Top)) continue;
            if (!view.IsEmpty && (rect.Bottom < view.Top - 50 || rect.Top > view.Bottom + 50)) continue;
            var contentLeft = rect.Left - (p.TextAlignment is TextAlignment.Left or TextAlignment.Justify ? p.TextIndent : 0);
            var face = new Typeface(m.Font != null ? new FontFamily(m.Font) : p.FontFamily, p.FontStyle, p.FontWeight, FontStretches.Normal);
            var ft = new FormattedText(m.Text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, face, p.FontSize,
                                       p.Foreground ?? Brushes.Black, dpi);
            var hanging = m.HangingPx > 0 ? m.HangingPx : m.PaddingPx;
            var x = contentLeft - hanging;
            if (x + ft.WidthIncludingTrailingWhitespace > contentLeft - 3) x = contentLeft - ft.WidthIncludingTrailingWhitespace - 4;
            var y = rect.Bottom - ft.Height;
            dc.DrawText(ft, new Point(x, y));
            LastDrawn.Add((m.Text, new Rect(x, y, ft.Width, ft.Height)));
        }
    }
}
