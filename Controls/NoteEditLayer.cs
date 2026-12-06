using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace OpenPage.Controls;

/// <summary>
/// In front of the page layers: hosts the RichTextBox of the footnote/endnote being edited in place (positioned by
/// MainWindow.Notes.cs in Editor coordinates) and a faint outline around it. Only the hosted editor takes mouse input.
/// </summary>
public sealed class NoteEditLayer : Canvas
{
    private static readonly Pen Outline = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(0x60, 0x6F, 0x95, 0xD0)), 1)
    {
        DashStyle = new DashStyle(new double[] { 2, 2 }, 0),
    });

    private Rect _outline = Rect.Empty;

    /// <summary>Draws the outline around the note being edited (layer coordinates); Rect.Empty hides it.</summary>
    public void SetOutline(Rect rect)
    {
        if (rect == _outline) return;
        _outline = rect;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (_outline.IsEmpty) return;
        var r = new Rect(Math.Round(_outline.X) - 2.5, Math.Round(_outline.Y) - 1.5, Math.Round(_outline.Width) + 5, Math.Round(_outline.Height) + 3);
        dc.DrawRectangle(null, Outline, r);
    }

    /// <summary>The layer itself is transparent to the mouse; its children (the editor) are not.</summary>
    protected override HitTestResult HitTestCore(PointHitTestParameters hitTestParameters) => null;

    private static Pen Freeze(Pen p) { p.Freeze(); return p; }
}
