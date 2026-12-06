using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using OpenPage.Dialogs;
using OpenPage.Document.PdfEdit;

namespace OpenPage;

/*
 * Self-test group "wmnav": the Remove Watermark dialog's page navigation (first, previous, next, last), the mouse wheel moving from
 * page to page at the edge of the preview, Home / End / PageUp / PageDown. Fixture: tests\fixtures\pdf_watermark_diagonal.pdf (3 pages).
 * A picture of the nav bar goes to OPENPAGE_WMNAV_SHOTS when set.
 */
public partial class MainWindow
{
    partial void SelfTestWmNav(Action<string, Func<bool>> step, string folder)
    {
        void Wait(int ms)
        {
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(ms) };
            timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
            timer.Start();
            Dispatcher.PushFrame(frame);
        }
        step("watermark dialog navigation: first / previous / next / last buttons and their enabled states, wheel, Home / End / PageUp / PageDown", () =>
        {
            string path = null;
            for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null && path == null; d = d.Parent)
                if (File.Exists(Path.Combine(d.FullName, "tests", "fixtures", "pdf_watermark_diagonal.pdf"))) path = Path.Combine(d.FullName, "tests", "fixtures", "pdf_watermark_diagonal.pdf");
            if (path == null) return false;
            var bytes = File.ReadAllBytes(path);
            var scan = PdfWatermarks.Detect(bytes, null);
            using var previewer = new WatermarkPreviewer(bytes, null);
            var dlg = new WatermarkDialog(scan, "nav.pdf", previewer.Render) { ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -4000, Top = 100 };
            dlg.Show();
            try
            {
                Wait(400);
                int n = scan.PageCount;
                if (n < 3) return false;
                dlg.GoToPage(0);
                Wait(200);
                bool Enabled(bool f, bool p, bool nx, bool l) => dlg.FirstPageButton.IsEnabled == f && dlg.PrevPageButton.IsEnabled == p && dlg.NextPageButton.IsEnabled == nx && dlg.LastPageButton.IsEnabled == l;
                void Click(Button b) => b.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                bool ok = dlg.PreviewPage == 0 && Enabled(false, false, true, true) && dlg.FirstPageButton.ToolTip as string == "First page" && dlg.LastPageButton.ToolTip as string == "Last page";
                Click(dlg.LastPageButton);
                ok &= dlg.PreviewPage == n - 1 && Enabled(true, true, false, false) && dlg.PageLabelText == $"Page {n} of {n}";
                Click(dlg.NextPageButton); // at the end: no wrap
                ok &= dlg.PreviewPage == n - 1;
                Click(dlg.PrevPageButton);
                ok &= dlg.PreviewPage == n - 2 && Enabled(true, true, true, true);
                Click(dlg.FirstPageButton);
                ok &= dlg.PreviewPage == 0 && Enabled(false, false, true, true);
                if (!ok) return false;
                // wheel: down = next page, one flick = one page, stops at the end; up = previous, stops at the start
                Wait(450);
                dlg.RaiseWheel(false, -120);
                bool w1 = dlg.PreviewPage == 1;
                dlg.RaiseWheel(false, -120); // within the debounce time: still the same page
                w1 &= dlg.PreviewPage == 1;
                Wait(450);
                dlg.RaiseWheel(true, -120); // the After pane works too
                w1 &= dlg.PreviewPage == 2;
                Wait(450);
                dlg.RaiseWheel(false, -120); // at the last page: stays
                w1 &= dlg.PreviewPage == n - 1;
                Wait(450);
                dlg.RaiseWheel(false, 120);
                w1 &= dlg.PreviewPage == n - 2;
                for (int i = 0; i < n + 1; i++) { Wait(450); dlg.RaiseWheel(false, 120); }
                w1 &= dlg.PreviewPage == 0;
                if (!w1) return false;
                // zoomed in: the wheel scrolls inside the page first; going back lands at the bottom of the previous page
                dlg.ZoomIn(); dlg.ZoomIn(); dlg.ZoomIn(); dlg.ZoomIn();
                Wait(500);
                if (dlg.BeforeScroller.ScrollableHeight > 1)
                {
                    Wait(450);
                    dlg.RaiseWheel(false, -120); // not at the bottom: the page does not change
                    bool stay = dlg.PreviewPage == 0;
                    dlg.BeforeScroller.ScrollToBottom();
                    Wait(400);
                    dlg.RaiseWheel(false, -120);
                    Wait(600);
                    bool top = dlg.PreviewPage == 1 && dlg.BeforeScroller.VerticalOffset < 1;
                    Wait(450);
                    dlg.BeforeScroller.ScrollToTop();
                    Wait(400);
                    dlg.RaiseWheel(false, 120);
                    Wait(700);
                    bool bottom = dlg.PreviewPage == 0 && dlg.BeforeScroller.VerticalOffset > dlg.BeforeScroller.ScrollableHeight - 2;
                    if (!(stay && top && bottom)) return false;
                }
                dlg.ZoomFit();
                Wait(300);
                // keys
                dlg.RaiseNavKey(Key.End);
                bool k = dlg.PreviewPage == n - 1;
                dlg.RaiseNavKey(Key.PageUp);
                k &= dlg.PreviewPage == n - 2;
                dlg.RaiseNavKey(Key.PageDown);
                k &= dlg.PreviewPage == n - 1;
                dlg.RaiseNavKey(Key.PageDown);
                k &= dlg.PreviewPage == n - 1;
                dlg.RaiseNavKey(Key.Home);
                k &= dlg.PreviewPage == 0;
                dlg.RaiseNavKey(Key.PageUp);
                k &= dlg.PreviewPage == 0;
                dlg.RaiseNavKey(Key.End);
                Wait(400);
                k &= dlg.BeforeImage != null && dlg.AfterImage != null && dlg.PageLabelText == $"Page {n} of {n}";
                var dir = Environment.GetEnvironmentVariable("OPENPAGE_WMNAV_SHOTS");
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                    var bar = dlg.NavBar;
                    bar.UpdateLayout();
                    int w = (int)Math.Ceiling(bar.ActualWidth) + 40, h = (int)Math.Ceiling(bar.ActualHeight) + 16;
                    var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
                    var dv = new DrawingVisual();
                    using (var dc = dv.RenderOpen())
                    {
                        dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, w, h));
                        dc.DrawRectangle(new VisualBrush(bar), null, new Rect(20, 8, bar.ActualWidth, bar.ActualHeight));
                    }
                    rtb.Render(dv);
                    var enc = new PngBitmapEncoder();
                    enc.Frames.Add(BitmapFrame.Create(rtb));
                    using var fs = File.Create(Path.Combine(dir, "navbar-last-page.png"));
                    enc.Save(fs);
                }
                return k;
            }
            finally { dlg.Close(); }
        });
    }
}
