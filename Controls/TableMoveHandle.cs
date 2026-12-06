using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using OpenPage.Services;

namespace OpenPage.Controls;

/*
 * Word's table move handle (MainWindow.TableMove.cs does the hit testing, selecting and moving): the shared move handle
 * (MoveHandle.cs: an accent square with a four-way arrow) just outside the top-left corner of the table under the mouse. It lives in the editor's adorner layer
 * (Editor coordinates, so it follows the zoom and works on every page) and takes the mouse itself: press selects the
 * table, dragging moves it. Colors are theme resources (MoveHandle* in Themes/Light.xaml and Themes/Dark.xaml).
 */
public sealed class TableMoveHandle : Adorner
{
    public const double Size = MoveHandle.Size;
    private readonly VisualCollection _children;
    private readonly Border _box;
    private Point _position;

    public TableMoveHandle(UIElement editor) : base(editor)
    {
        _children = new VisualCollection(this);
        _box = MoveHandle.Create("Click to select the table; drag to move it", Size);
        _children.Add(_box);
        Visibility = Visibility.Collapsed;
    }

    /// <summary>The handle's square (receives the mouse).</summary>
    public FrameworkElement Box => _box;

    /// <summary>Top-left corner of the handle in Editor coordinates.</summary>
    public Point Position => _position;

    public bool IsShown => Visibility == Visibility.Visible;

    public void Show(Point topLeft)
    {
        if (IsShown && (topLeft - _position).Length < 0.01) return;
        _position = topLeft;
        Visibility = Visibility.Visible;
        InvalidateArrange();
    }

    public void Hide() => Visibility = Visibility.Collapsed;

    protected override int VisualChildrenCount => _children.Count;
    protected override Visual GetVisualChild(int index) => _children[index];

    protected override Size MeasureOverride(Size constraint)
    {
        _box.Measure(new Size(Size, Size));
        return new Size(0, 0);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        _box.Arrange(new Rect(_position, new Size(Size, Size)));
        return finalSize;
    }
}

/*
 * Feedback while something is dragged inside the document (table move handle, picture move): a drop caret (a vertical
 * caret at a text position, or a horizontal bar where a table will go) and a dashed outline of the dragged object.
 * Display only (no hit testing). Editor coordinates.
 */
public sealed class DragDropIndicator : Adorner
{
    private Rect? _caret, _ghost;
    private (double Y, double X0, double X1)? _bar;

    public DragDropIndicator(UIElement editor) : base(editor) => IsHitTestVisible = false;

    public Rect? Caret => _caret;
    public (double Y, double X0, double X1)? Bar => _bar;
    public Rect? Ghost => _ghost;

    /// <summary>Sets what to draw (null = nothing of that kind).</summary>
    public void Set(Rect? caret, (double Y, double X0, double X1)? bar, Rect? ghost)
    {
        _caret = caret;
        _bar = bar;
        _ghost = ghost;
        InvalidateVisual();
    }

    private static Brush CaretBrush => Theme.DarkPage ? Brushes.White : Theme.Brush("DropCaretBrush");

    protected override void OnRender(DrawingContext dc)
    {
        var brush = CaretBrush;
        if (_ghost is Rect g && !g.IsEmpty)
        {
            var pen = new Pen(brush, 1) { DashStyle = new DashStyle(new double[] { 2, 2 }, 0) };
            dc.DrawRectangle(null, pen, new Rect(Math.Round(g.X) + 0.5, Math.Round(g.Y) + 0.5, Math.Max(1, Math.Round(g.Width)), Math.Max(1, Math.Round(g.Height))));
        }
        if (_caret is Rect c && !c.IsEmpty)
            dc.DrawRectangle(brush, null, new Rect(Math.Round(c.X) - 1, c.Y, 2, Math.Max(8, c.Height)));
        if (_bar is var (y, x0, x1))
        {
            dc.DrawRectangle(brush, null, new Rect(x0, Math.Round(y) - 1, Math.Max(1, x1 - x0), 2));
            dc.DrawRectangle(brush, null, new Rect(x0, Math.Round(y) - 4, 2, 8)); // end ticks, like a text-insertion bar
            dc.DrawRectangle(brush, null, new Rect(x1 - 2, Math.Round(y) - 4, 2, 8));
        }
    }
}
