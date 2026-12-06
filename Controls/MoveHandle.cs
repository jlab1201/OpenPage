using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using OpenPage.Services;

namespace OpenPage.Controls;

/*
 * The move handle shared by tables (TableMoveHandle), pictures and shapes (FloatingPictureLayer) and the objects of Edit as
 * PDF (PdfEditView): a small rounded square in the theme's accent with a four-way arrow, the SizeAll cursor and a tool tip.
 * Drawn as vector geometry (crisp at every zoom); colors are the MoveHandle* keys of Themes/Light.xaml and Dark.xaml.
 * The owner places the square and handles its mouse: press selects the object, drag moves it (one undo step).
 */
public static class MoveHandle
{
    /// <summary>Side of the square in DIPs (unzoomed).</summary>
    public const double Size = 18;

    /// <summary>Gap between the square and the object's corner (clear of a corner resize handle; tables use 3).</summary>
    public const double Gap = 6;

    /// <summary>Four-way arrow (a cross with arrowheads) in a 12 × 12 box.</summary>
    public static readonly Geometry Arrow = Frozen(Geometry.Parse(
        "M6,0 L8.7,2.9 L6.8,2.9 L6.8,5.2 L9.1,5.2 L9.1,3.3 L12,6 L9.1,8.7 L9.1,6.8 L6.8,6.8 L6.8,9.1 L8.7,9.1 L6,12 " +
        "L3.3,9.1 L5.2,9.1 L5.2,6.8 L2.9,6.8 L2.9,8.7 L0,6 L2.9,3.3 L2.9,5.2 L5.2,5.2 L5.2,2.9 L3.3,2.9 Z"));

    /// <summary>A new handle (a Border holding the arrow) of the given side; it takes the mouse itself.</summary>
    public static Border Create(string toolTip, double size = Size)
    {
        var arrow = new Path
        {
            Data = Arrow,
            Stretch = Stretch.Uniform,
            Width = size * 0.68,
            Height = size * 0.68,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        }.Bind(Shape.FillProperty, "MoveHandleGlyph");
        return new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(size * 0.22),
            BorderThickness = new Thickness(Math.Max(0.5, size / 16)),
            Cursor = Cursors.SizeAll,
            ToolTip = toolTip,
            Focusable = false,
            SnapsToDevicePixels = true,
            Child = arrow,
        }.Bind(Border.BackgroundProperty, "MoveHandleBackground").Bind(Border.BorderBrushProperty, "MoveHandleBorder");
    }

    /// <summary>Resizes a handle made by Create (Edit as PDF keeps it the same size on screen at every zoom).</summary>
    public static void SetSize(Border handle, double size)
    {
        if (Math.Abs(handle.Width - size) < 1e-6) return;
        handle.Width = handle.Height = size;
        handle.CornerRadius = new CornerRadius(size * 0.22);
        handle.BorderThickness = new Thickness(Math.Max(0.05, size / 16));
        if (handle.Child is Path p) p.Width = p.Height = size * 0.68;
    }

    /// <summary>Where the handle goes for an object's bounding box: just outside its top-left corner.</summary>
    public static Point PositionFor(Rect bounds, double size = Size, double gap = Gap) => new(bounds.Left - size - gap, bounds.Top - size - gap);

    private static Geometry Frozen(Geometry g) { g.Freeze(); return g; }
}
