using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Shape = System.Windows.Shapes.Shape;
using System.Windows.Threading;

namespace OpenPage;

/*
 * Self-test group "backstagelook": opens File > Home in the light and dark themes, saves PNGs (folder from OPENPAGE_BACKSTAGE_SHOTS,
 * default %TEMP%\openpage-backstage) and checks that no brush in the backstage is Word's blue (#2F5496 or #2B579A).
 */
public partial class MainWindow
{
    partial void SelfTestBackstageLook(Action<string, Func<bool>> step, string folder)
    {
        void Wait(int ms)
        {
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(ms) };
            timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
            timer.Start();
            Dispatcher.PushFrame(frame);
        }
        var shots = Environment.GetEnvironmentVariable("OPENPAGE_BACKSTAGE_SHOTS");
        if (string.IsNullOrEmpty(shots)) shots = Path.Combine(Path.GetTempPath(), "openpage-backstage");
        Directory.CreateDirectory(shots);

        static bool IsWordBlue(Brush b) => b is SolidColorBrush s && s.Color.A > 0 && s.Color.R == 0x2F && s.Color.G == 0x54 && s.Color.B == 0x96
            || b is SolidColorBrush s2 && s2.Color.A > 0 && s2.Color.R == 0x2B && s2.Color.G == 0x57 && s2.Color.B == 0x9A;

        int Audit(DependencyObject root)
        {
            int bad = 0;
            void Check(Brush b) { if (b != null && IsWordBlue(b)) bad++; }
            void Drawing(System.Windows.Media.Drawing d)
            {
                if (d is DrawingGroup g) { foreach (var c in g.Children) Drawing(c); }
                else if (d is GeometryDrawing gd) { Check(gd.Brush); Check(gd.Pen?.Brush); }
            }
            void Walk(DependencyObject o)
            {
                switch (o)
                {
                    case Control c: Check(c.Background); Check(c.Foreground); Check(c.BorderBrush); break;
                    case Border b: Check(b.Background); Check(b.BorderBrush); break;
                    case TextBlock t: Check(t.Foreground); Check(t.Background); break;
                    case Shape s: Check(s.Fill); Check(s.Stroke); break;
                    case Panel p: Check(p.Background); break;
                    case Image im when im.Source is DrawingImage di: Drawing(di.Drawing); break;
                }
                if (o is Border bb) { Check(bb.Background); Check(bb.BorderBrush); }
                if (o is Panel pp) Check(pp.Background);
                if (o is Image img && img.Source is DrawingImage di2) Drawing(di2.Drawing);
                int n = (o is Visual || o is System.Windows.Media.Media3D.Visual3D) ? VisualTreeHelper.GetChildrenCount(o) : 0;
                for (int i = 0; i < n; i++) Walk(VisualTreeHelper.GetChild(o, i));
            }
            Walk(root);
            foreach (var key in new[] { "BackstageBackground", "BackstageNavBackground", "BackstageNavHover", "BackstageNavSelected", "BackstageNavText", "BackstageNavBar", "BackstageNavRule", "BackstageHover", "BackstagePressed", "BackstageSelectedRow", "BackstageTip", "AccentBrush", "AccentFillBrush" })
                Check(Controls.BackstageView.Frozen(OpenPage.Services.Theme.Color(key)));
            return bad;
        }

        foreach (var (name, setting) in new[] { ("light", OpenPage.Services.Theme.Light), ("dark", OpenPage.Services.Theme.Dark) })
        {
            step($"backstage look ({name}): File screen renders, no Word blue (#2F5496 / #2B579A) in any brush, PNG saved", () =>
            {
                SetTheme(setting);
                Wait(200);
                ShowBackstage("Home");
                Wait(500);
                _backstage.UpdateLayout();
                int w = (int)_backstage.ActualWidth, h = (int)_backstage.ActualHeight;
                if (w < 300 || h < 200) return false;
                var bmp = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
                bmp.Render(_backstage);
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(bmp));
                using (var fs = File.Create(Path.Combine(shots, $"backstage-{name}.png"))) enc.Save(fs);
                bool ok = Audit(_backstage) == 0;
                CloseBackstage();
                return ok;
            });
        }
    }
}
