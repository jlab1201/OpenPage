using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace OpenPage.Services;

/// <summary>
/// Last line of defence for unhandled exceptions (Phase 6). On any unhandled exception it saves open work to the
/// recovery folder, writes Logs\crash-*.txt and shows a friendly dialog. UI-thread exceptions are survivable (the user
/// can continue); exceptions on other threads end the process, but the recovery copy is offered on the next start.
/// In test mode nothing is shown: the exception goes to %TEMP%\openpage-errors.log as before.
/// </summary>
public static class CrashHandler
{
    /// <summary>Saves every open window's unsaved work to the recovery folder; returns how many documents were saved.</summary>
    public static Func<int> EmergencySave { get; set; }

    private static bool _installed;
    private static bool _dialogOpen;
    private static readonly Queue<DateTime> RecentUiErrors = new();
    private static readonly DateTime Started = DateTime.Now;
    private const int MaxCrashLogs = 20;

    public static void Install(Application app)
    {
        if (_installed) return;
        _installed = true;
        app.DispatcherUnhandledException += OnDispatcherException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTask;
    }

    /// <summary>Remembers the last commands and buttons used (names only, never document text) for crash logs.</summary>
    public static void TrackActions()
    {
        EventManager.RegisterClassHandler(typeof(ButtonBase), ButtonBase.ClickEvent, new RoutedEventHandler((s, e) =>
        {
            if (ReferenceEquals(s, e.OriginalSource)) Log.Action("click " + NameOf(s as FrameworkElement));
        }), true);
        EventManager.RegisterClassHandler(typeof(MenuItem), MenuItem.ClickEvent, new RoutedEventHandler((s, e) =>
        {
            if (ReferenceEquals(s, e.OriginalSource)) Log.Action("menu " + NameOf(s as FrameworkElement));
        }), true);
        EventManager.RegisterClassHandler(typeof(UIElement), CommandManager.ExecutedEvent, new ExecutedRoutedEventHandler((s, e) =>
        {
            if (ReferenceEquals(s, e.OriginalSource) && e.Command is RoutedCommand rc) Log.Action("command " + rc.Name);
        }), true);
    }

    private static string NameOf(FrameworkElement el)
    {
        if (el == null) return "?";
        if (!string.IsNullOrEmpty(el.Name)) return el.Name;
        string Clean(object o) => o is string s && s.Trim().Length > 0 ? s.Split('\n')[0].Trim() : null;
        var text = el switch
        {
            MenuItem m => Clean(m.Header),
            ContentControl c => Clean(c.Content) ?? Clean(c.ToolTip),
            _ => Clean(el.ToolTip),
        };
        if (text == null && el is ContentControl { Content: FrameworkElement inner })
            text = Clean((inner as TextBlock)?.Text) ?? LogicalTreeHelper.GetChildren(inner).OfType<TextBlock>().Select(t => Clean(t.Text)).FirstOrDefault(t => t != null);
        text ??= Clean(el.ToolTip);
        return text == null ? el.GetType().Name : $"\"{(text.Length > 60 ? text[..60] : text)}\"";
    }

    private static void OnDispatcherException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true; // UI exceptions are survivable: the user decides whether to continue
        Handle(e.Exception, "UI thread", canContinue: true);
    }

    private static void OnDomainException(object sender, UnhandledExceptionEventArgs e)
    {
        var ex = e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString() ?? "Unknown error");
        Handle(ex, e.IsTerminating ? "background thread (fatal)" : "background thread", canContinue: false);
    }

    private static void OnUnobservedTask(object sender, UnobservedTaskExceptionEventArgs e)
    {
        e.SetObserved(); // a forgotten Task's error must not take the app down; just keep a record
        Log.Error("Unobserved task exception", e.Exception);
        if (App.TestMode) AppendTestLog(e.Exception);
    }

    private static void Handle(Exception ex, string where, bool canContinue)
    {
        Log.Error($"Unhandled exception ({where})", ex);
        if (App.TestMode)
        {
            AppendTestLog(ex);
            return;
        }

        var app = Application.Current;
        var onUi = app?.Dispatcher.CheckAccess() == true;

        // A storm of UI exceptions (e.g. one thrown on every layout pass) gets one dialog, not dozens.
        if (onUi && canContinue)
        {
            if (_dialogOpen) return;
            var now = DateTime.Now;
            RecentUiErrors.Enqueue(now);
            while (RecentUiErrors.Count > 0 && now - RecentUiErrors.Peek() > TimeSpan.FromSeconds(10)) RecentUiErrors.Dequeue();
            if (RecentUiErrors.Count > 3) canContinue = false; // repeating: continuing is unlikely to help
        }

        var saved = TrySave(app, onUi);
        var logPath = WriteCrashLog(ex, where, saved);

        if (onUi)
        {
            var close = ShowDialog(ex, logPath, saved, canContinue);
            if (close) Environment.Exit(1); // skip normal shutdown so the recovery copy stays for the next start
        }
        else
        {
            // Not on the UI thread (which may be busy or blocked): show the dialog on its own thread and wait for it.
            var t = new Thread(() => ShowDialog(ex, logPath, saved, canContinue: false));
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            t.Join();
        }
    }

    private static int TrySave(Application app, bool onUi)
    {
        if (EmergencySave == null || app == null) return 0;
        try
        {
            if (onUi) return EmergencySave();
            // The UI thread owns the documents; give it a few seconds, then give up rather than hang.
            int n = 0;
            app.Dispatcher.Invoke(() => n = EmergencySave(), DispatcherPriority.Send, CancellationToken.None, TimeSpan.FromSeconds(5));
            return n;
        }
        catch (Exception saveError)
        {
            Log.Error("Emergency autosave failed", saveError);
            return 0;
        }
    }

    /// <summary>Writes Logs\crash-yyyyMMdd-HHmmss-fff.txt (keeps the newest 20); returns its path, or null if it couldn't be written.</summary>
    public static string WriteCrashLog(Exception ex, string where, int savedDocuments)
    {
        try
        {
            Directory.CreateDirectory(Log.Folder);
            var path = Path.Combine(Log.Folder, $"crash-{DateTime.Now:yyyyMMdd-HHmmss-fff}.txt");
            File.WriteAllText(path, Describe(ex, where, savedDocuments), Encoding.UTF8);
            foreach (var old in Directory.GetFiles(Log.Folder, "crash-*.txt").OrderByDescending(f => f, StringComparer.Ordinal).Skip(MaxCrashLogs))
                try { File.Delete(old); } catch { }
            return path;
        }
        catch
        {
            try
            {
                var fallback = Path.Combine(Path.GetTempPath(), $"OpenPage-crash-{DateTime.Now:yyyyMMdd-HHmmss-fff}.txt");
                File.WriteAllText(fallback, Describe(ex, where, savedDocuments), Encoding.UTF8);
                return fallback;
            }
            catch
            {
                return null;
            }
        }
    }

    public static string Describe(Exception ex, string where, int savedDocuments)
    {
        var sb = new StringBuilder();
        sb.AppendLine("OpenPage crash report");
        sb.AppendLine("======================");
        sb.AppendLine($"Time:        {DateTime.Now:yyyy-MM-dd HH:mm:ss zzz} (running {DateTime.Now - Started:hh\\:mm\\:ss})");
        sb.AppendLine($"Version:     {Log.Version}");
        sb.AppendLine($"Where:       {where}");
        sb.AppendLine($"Recovery:    {(savedDocuments > 0 ? $"{savedDocuments} unsaved document(s) saved for recovery" : "nothing unsaved to save (or saving failed)")}");
        sb.AppendLine($"OS:          {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})");
        sb.AppendLine($".NET:        {RuntimeInformation.FrameworkDescription} ({RuntimeInformation.ProcessArchitecture})");
        sb.AppendLine($"Culture:     {Thread.CurrentThread.CurrentCulture.Name} / UI {Thread.CurrentThread.CurrentUICulture.Name}");
        try
        {
            using var p = Process.GetCurrentProcess();
            sb.AppendLine($"Memory:      {p.WorkingSet64 / (1024 * 1024)} MB working set, {GC.GetTotalMemory(false) / (1024 * 1024)} MB managed");
        }
        catch { }
        sb.AppendLine($"Executable:  {Environment.ProcessPath}");
        try { sb.AppendLine($"Data folder: {AppData.Folder}"); } catch { }
        sb.AppendLine();
        sb.AppendLine("Exception");
        sb.AppendLine("---------");
        sb.AppendLine(ex?.ToString() ?? "(none)");
        var actions = Log.RecentActions();
        if (actions.Length > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Recent actions (oldest first)");
            sb.AppendLine("-----------------------------");
            foreach (var a in actions) sb.AppendLine(a);
        }
        return sb.ToString();
    }

    private static void AppendTestLog(Exception ex)
    {
        try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "openpage-errors.log"), ex + "\n\n"); } catch { }
    }

    /// <summary>Shows the crash dialog; returns true if the user chose to close OpenPage.</summary>
    private static bool ShowDialog(Exception ex, string logPath, int saved, bool canContinue)
    {
        try
        {
            _dialogOpen = true;
            var dlg = CreateDialog(ex, logPath, saved, canContinue);
            var owner = Application.Current?.Dispatcher.CheckAccess() == true
                ? Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive) ?? Application.Current.MainWindow
                : null;
            if (owner != null && owner != dlg && owner.IsVisible) dlg.Owner = owner;
            else dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            dlg.ShowDialog();
            return dlg.Tag as string != "continue";
        }
        catch (Exception dialogError)
        {
            Log.Error("Crash dialog failed", dialogError);
            // The dialog itself failed (out of memory, broken UI thread...): fall back to a plain message box.
            try
            {
                MessageBox.Show(Message(saved) + (logPath != null ? "\n\nDetails: " + logPath : ""), "OpenPage", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            catch { }
            return !canContinue;
        }
        finally
        {
            _dialogOpen = false;
        }
    }

    private static string Message(int saved) => saved > 0
        ? "OpenPage ran into a problem. Your work was saved and will be offered next time you start."
        : "OpenPage ran into a problem. Nothing unsaved was lost.";

    /// <summary>The crash dialog (public for the self-test screenshot).</summary>
    public static Window CreateDialog(Exception ex, string logPath, int saved, bool canContinue)
    {
        var onUi = Application.Current?.Dispatcher.CheckAccess() == true; // false: the dialog runs on its own thread
        var dlg = new Window
        {
            Title = "OpenPage",
            Width = 520,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = !onUi || Application.Current.MainWindow == null,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Brushes.White,
            FontFamily = new FontFamily("Segoe UI"),
            FontSize = 13,
            Topmost = !canContinue,
        };
        var details = ex?.ToString() ?? "";
        var root = new StackPanel { Margin = new Thickness(24, 20, 24, 16) };

        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        var icon = new TextBlock
        {
            Text = "\uE783", // Segoe MDL2 "Error"
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = 30,
            Foreground = new SolidColorBrush(Color.FromRgb(0xC4, 0x2B, 0x1C)),
            Margin = new Thickness(0, 2, 16, 0),
            VerticalAlignment = VerticalAlignment.Top,
        };
        header.Children.Add(icon);
        var text = new StackPanel();
        text.Children.Add(new TextBlock { Text = "Something went wrong", FontSize = 18, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromRgb(0x0F, 0x76, 0x6E)) });
        text.Children.Add(new TextBlock { Text = Message(saved), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) });
        text.Children.Add(new TextBlock
        {
            Text = canContinue
                ? "You can keep working, but it's a good idea to save your documents now (under a new name if you're unsure)."
                : "OpenPage needs to close.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0),
            Foreground = new SolidColorBrush(Color.FromRgb(0x50, 0x50, 0x50)),
        });
        header.Children.Add(text);
        root.Children.Add(header);

        var box = new TextBox
        {
            Text = details,
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            MaxHeight = 160,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 11.5,
            Padding = new Thickness(4),
            Background = new SolidColorBrush(Color.FromRgb(0xF6, 0xF6, 0xF6)),
        };
        root.Children.Add(new TextBlock
        {
            Text = $"Error: {ex?.Message}",
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxHeight = 54,
            Margin = new Thickness(46, 0, 0, 8),
            Foreground = new SolidColorBrush(Color.FromRgb(0x70, 0x70, 0x70)),
            FontSize = 12,
        });
        root.Children.Add(new Expander { Header = "Technical details", Content = box, Margin = new Thickness(46, 0, 0, 16) });

        var buttons = new DockPanel { LastChildFill = false };
        Button Make(string label, bool primary = false)
        {
            var b = new Button { Content = label, MinWidth = 96, Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(8, 0, 0, 0), IsDefault = primary };
            return b;
        }
        var copy = Make("Copy details");
        copy.Margin = new Thickness(0);
        copy.Click += (_, _) =>
        {
            try { Clipboard.SetText(logPath != null && File.Exists(logPath) ? File.ReadAllText(logPath) : details); copy.Content = "Copied"; }
            catch { }
        };
        var folder = Make("Open log folder");
        folder.IsEnabled = logPath != null;
        folder.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{logPath}\"") { UseShellExecute = true }); }
            catch { }
        };
        DockPanel.SetDock(copy, Dock.Left);
        DockPanel.SetDock(folder, Dock.Left);
        buttons.Children.Add(copy);
        buttons.Children.Add(folder);

        var closeButton = Make("Close OpenPage", primary: !canContinue);
        closeButton.Click += (_, _) => { dlg.Tag = "close"; dlg.Close(); };
        DockPanel.SetDock(closeButton, Dock.Right);
        buttons.Children.Add(closeButton);
        if (canContinue)
        {
            var cont = Make("Continue", primary: true);
            cont.Click += (_, _) => { dlg.Tag = "continue"; dlg.Close(); };
            DockPanel.SetDock(cont, Dock.Right);
            buttons.Children.Add(cont);
        }
        root.Children.Add(buttons);
        dlg.Content = root;
        dlg.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && canContinue) { dlg.Tag = "continue"; dlg.Close(); }
        };
        // Closing with the title-bar X means "continue" when continuing is possible.
        dlg.Closing += (_, _) => { if (dlg.Tag == null && canContinue) dlg.Tag = "continue"; };
        return dlg;
    }
}
