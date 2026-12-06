using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using OpenPage.Document;
using OpenPage.Services;

namespace OpenPage;

/// <summary>Settings, recent files, autosave and crash recovery.</summary>
public partial class MainWindow
{
    private AppSettings _settings = new();
    private Recovery _recovery;
    private DispatcherTimer _autosaveTimer;
    private bool _changedSinceAutosave;

    private void InitSession()
    {
        _settings = AppSettings.Load();

        // Window placement (validated so a disconnected monitor can't hide the window).
        Width = Math.Max(MinWidth, _settings.WindowWidth);
        Height = Math.Max(MinHeight, _settings.WindowHeight);
        if (_settings.WindowLeft is double left && _settings.WindowTop is double top &&
            left > SystemParameters.VirtualScreenLeft - 50 && left < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 100 &&
            top > SystemParameters.VirtualScreenTop - 50 && top < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 100)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = left;
            Top = top;
        }
        if (_settings.Maximized) WindowState = WindowState.Maximized;

        SetZoom(_settings.Zoom);
        NavPaneCheck.IsChecked = _settings.ShowNavigationPane;
        SpellCheckBox.IsChecked = _settings.SpellCheck;
        RulerCheck.IsChecked = _settings.ShowRuler;

        ApplySessionOptions(); // measurement units, AutoRecover timer (File › Options: MainWindow.Backstage.cs)
        InitTheme(); // Theme follow-ups (MainWindow.Theme.cs; installed by App.OnStartup)
        if (App.TestMode) return;
        _recovery = new Recovery();
    }

    /// <summary>Called once the window is showing: offers to restore work left behind by a crash.</summary>
    public void OfferRecovery()
    {
        if (App.TestMode) return;
        var orphans = Recovery.FindOrphans();
        if (orphans.Count == 0) return;

        var names = string.Join("\n", orphans.Take(5).Select(o =>
            $"  • {(o.OriginalPath == null ? "Unsaved document" : Path.GetFileName(o.OriginalPath))}  (autosaved {o.SavedAt:g})"));
        var answer = MessageBox.Show(this,
            $"OpenPage didn't close properly last time. Unsaved work was recovered:\n\n{names}\n\nOpen the recovered document{(orphans.Count > 1 ? "s" : "")}?\n" +
            "(Choose No to discard the recovered copies.)",
            "Document Recovery", MessageBoxButton.YesNo, MessageBoxImage.Question);

        if (answer != MessageBoxResult.Yes)
        {
            orphans.ForEach(Recovery.Discard);
            return;
        }
        OpenRecovered(orphans[0]);
        // Any further documents open in their own windows.
        foreach (var extra in orphans.Skip(1))
        {
            try { System.Diagnostics.Process.Start(Environment.ProcessPath!, $"--recover \"{extra.InfoPath}\""); }
            catch { }
        }
    }

    public void OpenRecovered(string infoPath)
    {
        var info = Recovery.FindOrphans().FirstOrDefault(o => string.Equals(o.InfoPath, infoPath, StringComparison.OrdinalIgnoreCase));
        if (info != null) OpenRecovered(info);
    }

    private void OpenRecovered(RecoveryInfo info)
    {
        try
        {
            // The autosave was written from the original package, so it still carries headers, comments, etc.
            var loaded = FileFormats.Load(info.DocxPath);
            SetDocument(loaded, info.OriginalPath);
            _dirty = true;
            _changedSinceAutosave = true;
            Title = $"{DisplayName} (Recovered) • - OpenPage";
            Recovery.Discard(info);
            Autosave(); // keep it protected under this window's own recovery file
            Flash("Recovered unsaved work. Save it to keep it.");
        }
        catch (Exception ex)
        {
            Alert("The recovered document couldn't be opened.\n\n" + ex.Message, MessageBoxImage.Warning);
        }
    }

    /// <summary>The open document's content came out of an encrypted file (a decrypted .docx, or an encrypted PDF converted to a
    /// document): its content is never written unencrypted to the recovery folder. Set by SetDocument from
    /// <see cref="_nextEncryptedSource"/>, which the PDF conversions set just before; cleared by any other New / Open.</summary>
    private bool _encryptedSource;
    private bool _nextEncryptedSource;

    /// <summary>Autosave and the crash handler must not write this document to the recovery folder.</summary>
    private bool NoRecoveryCopy => _pdfEdit != null || _openedWithPassword || _encryptedSource;

    private void Autosave()
    {
        if (_recovery == null || !_dirty || !_changedSinceAutosave) return;
        // Edit as PDF has no autosave (the PDF is only written on Save). A document opened with its password, or converted from an
        // encrypted PDF, is never copied to disk unencrypted either: drop any recovery copy and skip (MainWindow.Password.cs).
        if (_pdfEdit != null) { if (_pdfEdit.Session.IsEncrypted) _recovery.Clear(); return; }
        if (_openedWithPassword || _encryptedSource) { _recovery.Clear(); return; }
        _recovery.Save(Editor.Document, _page, _path, _sourcePackage, _sections, _review);
        _changedSinceAutosave = false;
    }

    private void OnSaved(string path)
    {
        _recovery?.Clear();
        _changedSinceAutosave = false;
        RememberRecent(path);
    }

    private void RememberRecent(string path)
    {
        if (App.TestMode || path == null) return;
        _settings.AddRecent(path);
        _settings.Save();
    }

    private void EndSession()
    {
        _autosaveTimer?.Stop();
        _recovery?.Dispose();
        if (App.TestMode) return;
        _settings.Maximized = WindowState == WindowState.Maximized;
        var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        if (!bounds.IsEmpty)
        {
            _settings.WindowLeft = bounds.Left;
            _settings.WindowTop = bounds.Top;
            _settings.WindowWidth = bounds.Width;
            _settings.WindowHeight = bounds.Height;
        }
        _settings.Zoom = _zoom;
        _settings.ShowNavigationPane = NavPaneCheck.IsChecked == true;
        _settings.SpellCheck = SpellCheckBox.IsChecked == true;
        _settings.ShowRuler = RulerCheck.IsChecked == true;
        _settings.Save();
    }

    private MenuItem BuildRecentMenu()
    {
        var recent = new MenuItem { Header = "Open Recent", Padding = new Thickness(4, 6, 4, 6) };
        recent.Icon = new TextBlock { Text = "", FontFamily = (System.Windows.Media.FontFamily)FindResource("IconFont"), FontSize = 14 };
        var files = _settings.RecentFiles.ToList();
        if (files.Count == 0)
        {
            recent.Items.Add(new MenuItem { Header = "(No recent documents)", IsEnabled = false });
            return recent;
        }
        for (int i = 0; i < files.Count; i++)
        {
            var path = files[i];
            var item = new MenuItem
            {
                Header = $"_{(i + 1) % 10}  {Path.GetFileName(path)}",
                ToolTip = path,
                InputGestureText = ShortenFolder(Path.GetDirectoryName(path)),
            };
            item.Click += (_, _) =>
            {
                if (!File.Exists(path))
                {
                    _settings.RecentFiles.Remove(path);
                    _settings.Save();
                    Alert($"\"{path}\" can't be found. It may have been moved or deleted.", MessageBoxImage.Information);
                    return;
                }
                if (ConfirmDiscard()) OpenFile(path);
            };
            recent.Items.Add(item);
        }
        recent.Items.Add(new Separator());
        var clear = new MenuItem { Header = "Clear recent documents" };
        clear.Click += (_, _) => { _settings.RecentFiles.Clear(); _settings.Save(); };
        recent.Items.Add(clear);
        return recent;
    }

    private static string ShortenFolder(string folder)
    {
        if (string.IsNullOrEmpty(folder) || folder.Length <= 40) return folder;
        return folder[..12] + "…" + folder[^25..];
    }
}
