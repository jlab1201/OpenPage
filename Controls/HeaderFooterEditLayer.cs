using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace OpenPage.Controls;

/// <summary>
/// In front of the page layers while a header/footer is edited in place: hosts the header/footer RichTextBox
/// (positioned by MainWindow.HeaderFooter.cs, Editor coordinates) and draws Word's dashed boundary with its blue
/// tab labels ("First Page Header -Section 2-" on the left, "Same as Previous" on the right). Only the hosted editor
/// takes mouse input; everything else falls through to the page layers and the body.
/// </summary>
public sealed class HeaderFooterEditLayer : Canvas
{
    private static readonly Brush LineBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x6F, 0x95, 0xD0)));
    private static readonly Brush TabFill = Freeze(new SolidColorBrush(Color.FromRgb(0xDE, 0xE8, 0xF6)));
    private static readonly Brush TabText = Freeze(new SolidColorBrush(Color.FromRgb(0x0F, 0x76, 0x6E)));
    private static readonly Pen DashPen = FreezePen(new Pen(LineBrush, 1) { DashStyle = new DashStyle(new double[] { 3, 2 }, 0) });
    private static readonly Pen TabPen = FreezePen(new Pen(LineBrush, 1));
    private static readonly Typeface Face = new("Segoe UI");

    private bool _show;
    private double _lineY, _pageWidth, _left, _right;
    private string _label, _rightLabel;
    private bool _footer;

    /// <summary>Shows the boundary at lineY (Editor coordinates) across the page; tabs hang on the body side of the line.</summary>
    public void SetMarker(double lineY, double pageWidth, double left, double right, string label, string rightLabel, bool footer)
    {
        (_show, _lineY, _pageWidth, _left, _right, _label, _rightLabel, _footer) = (true, lineY, pageWidth, left, right, label, rightLabel, footer);
        InvalidateVisual();
    }

    public void ClearMarker()
    {
        _show = false;
        InvalidateVisual();
    }

    /// <summary>Text of the tabs (tests).</summary>
    public string MarkerText => _show ? (_label + (string.IsNullOrEmpty(_rightLabel) ? "" : " | " + _rightLabel)) : "";

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (!_show) return;
        double y = Math.Round(_lineY) + 0.5;
        dc.DrawLine(DashPen, new Point(0, y), new Point(_pageWidth, y));
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        void Tab(string text, double x, bool alignRight)
        {
            if (string.IsNullOrEmpty(text)) return;
            var ft = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Face, 11, TabText, dpi);
            double w = ft.Width + 10, h = ft.Height + 3;
            if (alignRight) x -= w;
            var rect = new Rect(Math.Round(x) + 0.5, _footer ? y - h : y, Math.Round(w), Math.Round(h));
            dc.DrawRectangle(TabFill, TabPen, rect);
            dc.DrawText(ft, new Point(rect.X + 5, rect.Y + 1));
        }
        Tab(_label, Math.Max(2, _left - 40), false);
        Tab(_rightLabel, Math.Min(_pageWidth - 2, _pageWidth - _right + 40), true);
    }

    /// <summary>The layer itself is transparent to the mouse; its children (the editor) are not.</summary>
    protected override HitTestResult HitTestCore(PointHitTestParameters hitTestParameters) => null;

    private static Brush Freeze(Brush b) { b.Freeze(); return b; }
    private static Pen FreezePen(Pen p) { p.Freeze(); return p; }
}
