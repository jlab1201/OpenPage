using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using OpenPage.Document;

namespace OpenPage;

public partial class App : Application
{
    /// <summary>True for the automated developer switches; dialogs are suppressed.</summary>
    public static bool TestMode { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var args = e.Args;
#if !PUBLIC_RELEASE
        TestMode = args.Any(a => a is "--selftest" or "--screenshot" or "--convert" or "--perf" or "--dialogshot" or "--startup-time" or "--export-guide" or "--pdf-render-test");
#endif
        // Unhandled exceptions: recovery autosave, Logs\crash-*.txt and a friendly dialog (test mode: %TEMP%\openpage-errors.log)
        Services.CrashHandler.Install(this);
#if !PUBLIC_RELEASE
        // Developer switches used for automated testing (compiled out of public releases: -p:PublicRelease=true).
        if (args.Length == 3 && args[0] == "--convert")
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            try
            {
                var loaded = FileFormats.Load(args[1]);
                FileFormats.Save(loaded.Doc, loaded.Page, args[2], loaded.SourcePackage, loaded.Sections, loaded.Review);
                Shutdown(0);
            }
            catch (Exception ex)
            {
                File.WriteAllText(args[2] + ".error.txt", ex.ToString());
                Shutdown(1);
            }
            return;
        }

        // --pdf-render-test in.pdf out.png: renders page 1 with Windows' PDF renderer (Edit as PDF, Document/PdfEdit/WinPdf.cs) and
        // runs the text scan; a smoke test of the published single-file exe (build-release.ps1). out.png.txt has the details.
        if (args.Length == 3 && args[0] == "--pdf-render-test")
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            try
            {
                var bytes = Document.Pdf.PdfLimits.ReadFile(args[1]);
                Document.Pdf.PdfLimits.Validate(bytes);
                using var win = Document.PdfEdit.WinPdfDocument.Load(bytes);
                var size = win.PageSize(0);
                var bmp = win.Render(0, (int)Math.Round(size.Width), (int)Math.Round(size.Height));
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(bmp));
                using (var fs = File.Create(args[2])) enc.Save(fs);
                var text = Document.Pdf.PdfLimits.RunWithLargeStack(() =>
                {
                    var import = PdfSharp.Pdf.IO.PdfReader.Open(new MemoryStream(bytes), PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
                    using var pig = UglyToad.PdfPig.PdfDocument.Open(bytes);
                    return Document.PdfEdit.PdfTextBlocks.Build(pig.GetPage(1), Document.PdfEdit.PdfTextScanner.Scan(import.Pages[0]), 0, 1);
                });
                File.WriteAllText(args[2] + ".txt", $"pages={win.PageCount} size={size.Width}x{size.Height} bitmap={bmp.PixelWidth}x{bmp.PixelHeight} " +
                                                    $"blocks={text.Blocks.Count} editable={text.Blocks.Count(b => b.Editable)}" + Environment.NewLine);
                Shutdown(0);
            }
            catch (Exception ex)
            {
                File.WriteAllText(args[2] + ".error.txt", ex.ToString());
                Shutdown(1);
            }
            return;
        }
#endif

        if (TestMode)
        {
            // Tests get a throwaway settings folder with default settings.
            // One folder per exe location, so test runs from different copies of the project don't collide.
            var tag = AppContext.BaseDirectory.ToLowerInvariant().Aggregate(2166136261u, (h, c) => (h ^ c) * 16777619u); // stable FNV-1a
            var testData = Path.Combine(Path.GetTempPath(), $"OpenPage-test-data-{tag:x8}");
            try { if (Directory.Exists(testData)) Directory.Delete(testData, true); } catch { }
            Services.AppData.UseFolder(testData);
        }
        Services.Log.Init(); // Logs\openpage.log in the data folder (Phase 6)
        Services.CrashHandler.TrackActions();
        Services.CrashHandler.EmergencySave = () => Windows.OfType<MainWindow>().Count(w => w.EmergencyAutosave());

        // Theme (Services/Theme.cs) before any window exists. Tests and screenshots stay Light unless
        // "--theme dark|light|system" is passed ("--dark-page" adds Switch Modes).
        // (--theme and --dark-page are user-level switches and stay in public builds)
        var themeIndex = Array.IndexOf(args, "--theme");
        var themeArg = themeIndex >= 0 && themeIndex + 1 < args.Length ? args[themeIndex + 1] : null;
        var startSettings = Services.AppSettings.Load();
        Services.Theme.Install(themeArg ?? (TestMode ? Services.Theme.Light : startSettings.Theme),
                               args.Contains("--dark-page") || !TestMode && startSettings.DarkPage);

        var window = new MainWindow();
        MainWindow = window;
        string fileArg = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] is "--recover" or "--theme"
#if !PUBLIC_RELEASE
                or "--selftest" or "--screenshot" or "--tab" or "--scroll" or "--width" or "--perf" or "--dialogshot" or "--backstage"
                or "--startup-time" or "--export-guide"
#endif
                ) i++; // skip the switch's value
            else if (!args[i].StartsWith("--")) { fileArg = args[i]; break; }
        }
        window.Show();
        if (fileArg != null) window.OpenFile(fileArg);

#if !PUBLIC_RELEASE
        var crashTest = args.FirstOrDefault(a => a.StartsWith("--crash-test")); // --crash-test[=ui|thread|task] (Phase 6)
#endif
        var recoverIndex = Array.IndexOf(args, "--recover");
        if (recoverIndex >= 0 && recoverIndex + 1 < args.Length)
            window.OpenRecovered(args[recoverIndex + 1]);
        else if (args.Contains("--user-guide")) // F1 from a window holding a document (MainWindow.Help.cs)
            window.ShowUserGuide();
#if !PUBLIC_RELEASE
        else if (crashTest != null)
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => window.RunCrashTest(crashTest.Contains('=') ? crashTest[(crashTest.IndexOf('=') + 1)..] : "ui"));
#endif
        else if (fileArg == null)
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, window.OfferRecovery);

#if !PUBLIC_RELEASE
        // --export-guide file.docx: saves the user guide for the release zip (build-release.ps1)
        var guideIndex = Array.IndexOf(args, "--export-guide");
        if (guideIndex >= 0 && guideIndex + 1 < args.Length)
        {
            var output = args[guideIndex + 1];
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
            {
                try { window.ExportUserGuide(output); }
                catch (Exception ex) { File.WriteAllText(output + ".error.txt", ex.ToString()); }
                window.ForceClose();
            });
        }

        var testIndex = Array.IndexOf(args, "--selftest");
        if (testIndex >= 0 && testIndex + 1 < args.Length)
        {
            var folder = args[testIndex + 1];
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
            {
                File.WriteAllText(Path.Combine(folder, "selftest.log"), window.RunSelfTest(folder));
                SaveScreenshot(window, Path.Combine(folder, "selftest.png"));
                window.ForceClose();
            });
        }

        // --startup-time file: milliseconds from process start until the main window is idle (release measurements)
        var startupIndex = Array.IndexOf(args, "--startup-time");
        if (startupIndex >= 0 && startupIndex + 1 < args.Length)
        {
            var output = args[startupIndex + 1];
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
            {
                var ms = (DateTime.Now - System.Diagnostics.Process.GetCurrentProcess().StartTime).TotalMilliseconds;
                File.AppendAllText(output, $"{ms:F0}\n");
                window.ForceClose();
            });
        }

        var dialogIndex = Array.IndexOf(args, "--dialogshot");
        if (dialogIndex >= 0 && dialogIndex + 1 < args.Length)
        {
            var outFolder = args[dialogIndex + 1];
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, async () =>
            {
                foreach (var (name, dlg) in window.CreateDialogsForScreenshot())
                {
                    dlg.Owner = window;
                    dlg.Show();
                    await Task.Delay(400);
                    SaveScreenshot(dlg, Path.Combine(outFolder, $"dialog_{name}.png"));
                    if (dlg is OpenPage.Dialogs.PdfOpenChoiceDialog && FindFirst<System.Windows.Controls.Button>(dlg) is { } help)
                    {
                        await Task.Delay(600);
                        SaveScreenshot(dlg, Path.Combine(outFolder, $"dialog_{name}.png"));
                        help.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                        await Task.Delay(400);
                        if (OpenPage.Dialogs.HelpMark.LastPopup is { } pop) { pop.UpdateLayout(); SaveElementPng(pop, Path.Combine(outFolder, "dialog_pdfopen_helper_popup.png")); pop.IsOpen = false; }
                    }
                    dlg.Close();
                }
                SaveScreenshot(window, Path.Combine(outFolder, "dialog_main.png"));
                window.ForceClose();
            });
        }

        var perfIndex = Array.IndexOf(args, "--perf");
        if (perfIndex >= 0 && perfIndex + 1 < args.Length)
        {
            var output = args[perfIndex + 1];
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
            {
                File.WriteAllText(output, window.RunPerf());
                window.ForceClose();
            });
        }

        var shotIndex = Array.IndexOf(args, "--screenshot");
        if (shotIndex >= 0 && shotIndex + 1 < args.Length)
        {
            var output = args[shotIndex + 1];
            var tab = Array.IndexOf(args, "--tab") is int ti && ti >= 0 && ti + 1 < args.Length ? args[ti + 1] : null;
            if (tab != null) window.SelectRibbonTab(tab);
            // --backstage page: File backstage page (Home, New, Open, Info, SaveAs, Print, Export, About), or
            // "options" / "options:Proofing" for the Options dialog (MainWindow.Backstage.cs)
            var backstage = Array.IndexOf(args, "--backstage") is int bi && bi >= 0 && bi + 1 < args.Length ? args[bi + 1] : null;
            if (backstage != null && backstage.StartsWith("options", StringComparison.OrdinalIgnoreCase))
            {
                var category = backstage.Contains(':') ? backstage[(backstage.IndexOf(':') + 1)..] : null;
                Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, async () =>
                {
                    var dlg = window.CreateOptionsDialog(category);
                    dlg.Owner = window;
                    dlg.Show();
                    await Task.Delay(600);
                    SaveScreenshot(dlg, output);
                    dlg.Close();
                    window.ForceClose();
                });
                return;
            }
            if (backstage != null) Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => window.ShowBackstagePage(backstage));
            // --width px: a narrower (restored) window, to check how the ribbon behaves
            var widthIndex = Array.IndexOf(args, "--width");
            if (widthIndex >= 0 && widthIndex + 1 < args.Length && double.TryParse(args[widthIndex + 1], out var width))
            {
                window.WindowState = WindowState.Normal;
                window.Width = width;
            }
            var scrollIndex = Array.IndexOf(args, "--scroll");
            if (scrollIndex >= 0 && scrollIndex + 1 < args.Length && double.TryParse(args[scrollIndex + 1], out var scroll))
                Dispatcher.BeginInvoke(DispatcherPriority.Background, () => window.ScrollDocument(scroll));
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, async () =>
            {
                await Task.Delay(800);
                SaveScreenshot(window, output);
                File.WriteAllText(output + ".txt", window.Diagnostics());
                window.ForceClose();
            });
        }
#endif
    }

    private static T FindFirst<T>(DependencyObject o) where T : DependencyObject
    {
        if (o is T t && o is System.Windows.Controls.Button b && b.ToolTip != null) return t;
        foreach (var c in LogicalTreeHelper.GetChildren(o).OfType<DependencyObject>())
            if (FindFirst<T>(c) is { } f) return f;
        return null;
    }

    private static void SaveElementPng(FrameworkElement e, string path)
    {
        var bmp = new RenderTargetBitmap(Math.Max(1, (int)e.ActualWidth), Math.Max(1, (int)e.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bmp.Render(e);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(path);
        enc.Save(fs);
    }

    private static void SaveScreenshot(Window window, string path)
    {
        var root = (FrameworkElement)window.Content;
        root.UpdateLayout();
        var dpi = VisualTreeHelper.GetDpi(root);
        // the content's own margin is part of the picture (a root with a Margin otherwise loses it at the right and bottom)
        double w = root.ActualWidth + root.Margin.Left + root.Margin.Right, h = root.ActualHeight + root.Margin.Top + root.Margin.Bottom;
        var bmp = new RenderTargetBitmap((int)(w * dpi.DpiScaleX), (int)(h * dpi.DpiScaleY),
            dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        // The window's own background first (dialogs paint it there, not in their content; it follows the theme).
        var background = new DrawingVisual();
        using (var dc = background.RenderOpen()) dc.DrawRectangle(window.Background, null, new Rect(0, 0, w, h));
        bmp.Render(background);
        var content = new DrawingVisual();
        using (var dc = content.RenderOpen()) dc.DrawRectangle(new VisualBrush(root), null, new Rect(root.Margin.Left, root.Margin.Top, root.ActualWidth, root.ActualHeight));
        bmp.Render(content);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(path);
        enc.Save(fs);
    }
}
