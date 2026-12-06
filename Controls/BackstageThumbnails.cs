using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace OpenPage.Controls;

/// <summary>Small drawn page previews of the starter templates (File › Home / New), 148 × 192 px.</summary>
public static class BackstageThumbnails
{
    private static readonly Brush Heading = BackstageView.Frozen(Color.FromRgb(0x0F, 0x76, 0x6E));
    private static readonly Brush TextGray = BackstageView.Frozen(Color.FromRgb(0xB4, 0xB4, 0xB4));
    private static readonly Brush Dark = BackstageView.Frozen(Color.FromRgb(0x40, 0x40, 0x40));
    private static readonly Brush Light = BackstageView.Frozen(Color.FromRgb(0xD5, 0xED, 0xEA));

    public static FrameworkElement For(string id)
    {
        var dg = new DrawingGroup();
        using (var dc = dg.Open())
        {
            dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, 148, 192));
            switch (id)
            {
                case "blank": break;
                case "single": Lines(dc, 18, 18, 22, 4.2, 112); break;
                case "letter": Letter(dc); break;
                case "report": Report(dc); break;
                case "resume": Resume(dc); break;
                case "meeting": Meeting(dc); break;
            }
        }
        dg.Freeze();
        return new Image { Source = new DrawingImage(dg), Width = 148, Height = 192, Stretch = Stretch.Fill };
    }

    private static void Bar(DrawingContext dc, Brush b, double x, double y, double w, double h = 2.4) => dc.DrawRectangle(b, null, new Rect(x, y, w, h));

    /// <summary>n gray text lines from y with the given pitch; the last of each group of 5 is shorter.</summary>
    private static double Lines(DrawingContext dc, double x, double y, int n, double pitch, double width)
    {
        for (int i = 0; i < n; i++)
        {
            Bar(dc, TextGray, x, y, (i % 5 == 4) ? width * 0.6 : width, 1.6);
            y += pitch;
        }
        return y;
    }

    private static void Letter(DrawingContext dc)
    {
        Bar(dc, Dark, 18, 18, 46, 3);
        Bar(dc, TextGray, 18, 25, 52, 1.6);
        Bar(dc, TextGray, 18, 29, 40, 1.6);
        Bar(dc, TextGray, 18, 40, 30, 1.6);
        Bar(dc, TextGray, 18, 50, 40, 1.6);
        Bar(dc, TextGray, 18, 54, 34, 1.6);
        Bar(dc, Dark, 18, 66, 38, 1.8);
        var y = Lines(dc, 18, 74, 5, 5.5, 112);
        y = Lines(dc, 18, y + 4, 4, 5.5, 112);
        Bar(dc, TextGray, 18, y + 6, 26, 1.6);
        Bar(dc, Dark, 18, y + 20, 36, 1.8);
    }

    private static void Report(DrawingContext dc)
    {
        Bar(dc, Heading, 0, 0, 148, 6);
        Bar(dc, Dark, 18, 40, 92, 7);
        Bar(dc, TextGray, 18, 52, 60, 2);
        Bar(dc, Heading, 18, 72, 34, 2.6);
        for (int i = 0; i < 5; i++)
        {
            var x = i % 2 == 1 ? 26 : 18;
            Bar(dc, TextGray, x, 81 + i * 6, 100 - (x - 18), 1.4);
        }
        Bar(dc, Heading, 18, 122, 50, 3);
        var y = Lines(dc, 18, 130, 5, 5, 112);
        Bar(dc, Heading, 18, y + 4, 40, 2.4);
        Lines(dc, 18, y + 12, 6, 5, 112);
    }

    private static void Resume(DrawingContext dc)
    {
        Bar(dc, Dark, 18, 20, 70, 7);
        Bar(dc, TextGray, 18, 32, 110, 1.6);
        double y = 44;
        foreach (var (lines, sub) in new[] { (2, false), (4, true), (3, true), (2, false) })
        {
            Bar(dc, Heading, 18, y, 44, 2.8);
            y += 8;
            if (sub) { Bar(dc, Dark, 18, y, 70, 1.8); y += 6; }
            for (int i = 0; i < lines; i++)
            {
                if (sub) dc.DrawEllipse(TextGray, null, new Point(22, y + 0.8), 1.2, 1.2);
                Bar(dc, TextGray, sub ? 27 : 18, y, sub ? 96 : 110, 1.6);
                y += 5;
            }
            y += 6;
        }
    }

    private static void Meeting(DrawingContext dc)
    {
        Bar(dc, Dark, 18, 20, 74, 6);
        Bar(dc, TextGray, 18, 30, 86, 1.6);
        double y = 42;
        Bar(dc, Heading, 18, y, 36, 2.6);
        for (int i = 0; i < 3; i++) { dc.DrawEllipse(TextGray, null, new Point(22, y + 9 + i * 5), 1.2, 1.2); Bar(dc, TextGray, 27, y + 8 + i * 5, 40, 1.6); }
        y = 70;
        Bar(dc, Heading, 18, y, 30, 2.6);
        for (int i = 0; i < 3; i++) Bar(dc, TextGray, 22, y + 8 + i * 5, 60, 1.6);
        y = 98;
        Bar(dc, Heading, 18, y, 26, 2.6);
        Lines(dc, 18, y + 8, 3, 5, 112);
        y = 128;
        Bar(dc, Heading, 18, y, 44, 2.6);
        var pen = new Pen(TextGray, 0.8);
        for (int r = 0; r <= 4; r++) dc.DrawLine(pen, new Point(18, y + 8 + r * 8), new Point(130, y + 8 + r * 8));
        foreach (var x in new[] { 18.0, 74, 106, 130 }) dc.DrawLine(pen, new Point(x, y + 8), new Point(x, y + 40));
        Bar(dc, Light, 18.4, y + 8.4, 111.2, 7.2);
    }
}
