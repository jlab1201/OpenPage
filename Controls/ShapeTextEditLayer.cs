using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace OpenPage.Controls;

/// <summary>
/// In front of the page layers: hosts the RichTextBox editing the text of a shape or text box in place (positioned and
/// rotated with the shape by MainWindow.Shapes.cs, Editor coordinates) and the dashed frame Word shows around a shape
/// whose text is being edited. Only the hosted editor takes mouse input.
/// </summary>
public sealed class ShapeTextEditLayer : Canvas
{
    private static readonly Pen Frame = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0x0F, 0x76, 0x6E)), 1)
    {
        DashStyle = new DashStyle(new double[] { 3, 2 }, 0),
    });

    private Rect _frame = Rect.Empty;
    private double _angle;

    /// <summary>Draws the dashed frame of the shape being edited (layer coordinates, unrotated box + angle); Rect.Empty hides it.</summary>
    public void SetFrame(Rect rect, double angle)
    {
        if (rect == _frame && angle == _angle) return;
        _frame = rect;
        _angle = angle;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (_frame.IsEmpty) return;
        var c = new Point(_frame.X + _frame.Width / 2, _frame.Y + _frame.Height / 2);
        dc.PushTransform(new RotateTransform(_angle, c.X, c.Y));
        dc.DrawRectangle(null, Frame, _frame);
        dc.Pop();
    }

    /// <summary>The layer itself is transparent to the mouse; its children (the editor) are not.</summary>
    protected override HitTestResult HitTestCore(PointHitTestParameters hitTestParameters) => null;

    private static Pen Freeze(Pen p) { p.Freeze(); return p; }
}
