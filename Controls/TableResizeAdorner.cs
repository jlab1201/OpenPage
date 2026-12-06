using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

namespace OpenPage.Controls;

/// <summary>
/// The dashed guide line shown while a table column border is dragged (MainWindow.Tables.cs does the hit testing and
/// applies the new widths as one undo step on release). Display only: it never takes mouse input.
/// </summary>
public class TableResizeAdorner : Adorner
{
    private static readonly Pen GuidePen = CreatePen(Color.FromRgb(0x0F, 0x76, 0x6E));
    private static readonly Pen DarkPagePen = CreatePen(Color.FromRgb(0x8D, 0xB6, 0xF2)); // Switch Modes: visible on the dark page
    private double _x, _top, _bottom;

    public TableResizeAdorner(UIElement editor) : base(editor) => IsHitTestVisible = false;

    private static Pen CreatePen(Color color)
    {
        var pen = new Pen(new SolidColorBrush(color), 1) { DashStyle = new DashStyle(new double[] { 3, 2 }, 0) };
        pen.Freeze();
        return pen;
    }

    /// <summary>Moves the guide (editor coordinates).</summary>
    public void SetLine(double x, double top, double bottom)
    {
        _x = x;
        _top = top;
        _bottom = bottom;
        InvalidateVisual();
    }

    public double X => _x;

    protected override void OnRender(DrawingContext dc)
    {
        var x = Math.Round(_x) + 0.5;
        dc.DrawLine(Services.Theme.DarkPage ? DarkPagePen : GuidePen, new Point(x, _top), new Point(x, _bottom));
    }
}
