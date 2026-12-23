using System.IO;
using System.Text.Json;

namespace OpenPage.Services;

/// <summary>Where the app keeps its settings and recovery files: next to the exe when writable (portable), else LocalAppData.</summary>
public static class AppData
{
    private static string _folder;

    /// <summary>Overrides the data folder (used by automated tests so they never touch real settings).</summary>
    public static void UseFolder(string folder)
    {
        Directory.CreateDirectory(folder);
        _folder = folder;
    }

    public static string Folder => _folder ??= Resolve();

    /// <summary>File the installer writes next to OpenPage.exe: an installed copy never uses a data folder next to the exe.</summary>
    internal const string InstalledMarker = "OpenPage.installed";

    /// <summary>True for an installed copy: the installer's marker file exists in appDir, or appDir is under Program Files.</summary>
    internal static bool IsInstalledCopy(string appDir)
    {
        try
        {
            if (File.Exists(Path.Combine(appDir, InstalledMarker))) return true;
            var sep = new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar };
            var full = Path.GetFullPath(appDir).TrimEnd(sep) + Path.DirectorySeparatorChar;
            foreach (var pf in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) })
                if (!string.IsNullOrEmpty(pf) && full.StartsWith(Path.GetFullPath(pf).TrimEnd(sep) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        return false;
    }

    private static string Resolve()
    {
        var portable = Path.Combine(AppContext.BaseDirectory, "OpenPage-data");
        if (IsInstalledCopy(AppContext.BaseDirectory)) return ResolveLocal();
        var portableIsNew = !Directory.Exists(portable);
        try
        {
            Directory.CreateDirectory(portable);
            var probe = Path.Combine(portable, ".write-test");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            if (portableIsNew) MigrateFrom(Path.Combine(AppContext.BaseDirectory, LegacyName + "-data"), portable);
            return portable;
        }
        catch
        {
            return ResolveLocal();
        }
    }

    private static string ResolveLocal()
    {
        var localRoot = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var local = Path.Combine(localRoot, "OpenPage");
        var localIsNew = !Directory.Exists(local);
        Directory.CreateDirectory(local);
        if (localIsNew) MigrateFrom(Path.Combine(localRoot, LegacyName), local);
        return local;
    }

    /// <summary>The app's name before 1.5.0, when its data folder was "WordClone-data" (or LocalAppData\WordClone).</summary>
    private const string LegacyName = "WordClone";

    /// <summary>
    /// One-time migration from the pre-1.5.0 data folder, run only when the new folder was just created: copies the
    /// settings and the custom dictionary. The old folder is never moved, changed or deleted.
    /// </summary>
    internal static void MigrateFrom(string oldFolder, string newFolder)
    {
        try
        {
            if (!Directory.Exists(oldFolder)) return;
            foreach (var name in new[] { "settings.json", "custom.dic" })
            {
                var src = Path.Combine(oldFolder, name);
                var dst = Path.Combine(newFolder, name);
                if (File.Exists(src) && !File.Exists(dst)) File.Copy(src, dst);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

public class AppSettings
{
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public double WindowWidth { get; set; } = 1400;
    public double WindowHeight { get; set; } = 900;
    public bool Maximized { get; set; } = true;
    public double Zoom { get; set; } = 1.0;
    public bool ShowNavigationPane { get; set; }
    public bool SpellCheck { get; set; } = true;
    public bool ShowRuler { get; set; } = true;

    /// <summary>Author name for comments and tracked changes (Word: Options › User name).</summary>
    public string UserName { get; set; } = Environment.UserName;
    public string UserInitials { get; set; }
    public int AutosaveMinutes { get; set; } = 2;

    /// <summary>Find / Replace options and recent searches (Phase 5, MainWindow.Search.cs).</summary>
    public Document.FindSettings Find { get; set; } = new();

    /// <summary>Default proofing language for new documents (Review › Language; null = Windows' language).</summary>
    public string ProofingLanguage { get; set; }
    public List<string> RecentFiles { get; set; } = new();

    /// <summary>Export › Create PDF: "Open file after publishing" check box; also applies to Save As PDF and printing to PDF (MainWindow.Export.cs).</summary>
    public bool OpenPdfAfterPublish { get; set; } = true;

    /// <summary>File › Open of a PDF: "ask" (the Edit as PDF / Convert choice, Dialogs/PdfOpenDialogs.cs), or the remembered
    /// "edit" / "convert" ("Remember my choice"; File › Options › General resets it). MainWindow.Pdf.cs.</summary>
    public string PdfOpenMode { get; set; } = "ask";

    /// <summary>Converting a PDF leaves out the watermarks found with high confidence (the open dialog's "Leave out
    /// watermarks"; Document/PdfEdit/PdfWatermarks.cs). Off by default: the user opts in for documents they own or may
    /// modify (a saved choice is kept).</summary>
    public bool PdfConvertRemoveWatermarks { get; set; } = false;

    /// <summary>Before 1.4: the conversion notice's "Don't show this message again". Kept so old settings files load; not used
    /// (the choice dialog asks again, since it offers Edit as PDF).</summary>
    public bool ShowPdfConvertNotice { get; set; } = true;

    // ---- File › Options (Phase 6, Dialogs/OptionsDialog.cs, MainWindow.Backstage.cs) ----
    /// <summary>Documents pinned on File › Home / Open (shown above the recent list).</summary>
    public List<string> PinnedFiles { get; set; } = new();
    /// <summary>How many recent documents to remember (0-50; Word: "Show this number of Recent Documents").</summary>
    public int MaxRecentFiles { get; set; } = 12;
    /// <summary>Rulers and dialogs: "auto" (Windows region), "in" or "cm".</summary>
    public string MeasurementUnits { get; set; } = "auto";
    /// <summary>AutoRecover: autosave unsaved work every AutosaveMinutes.</summary>
    public bool AutosaveEnabled { get; set; } = true;
    /// <summary>Format offered first by Save As: "docx", "rtf" or "txt".</summary>
    public string DefaultSaveFormat { get; set; } = "docx";
    /// <summary>Default local file location for Open / Save As (null = Documents).</summary>
    public string DefaultFolder { get; set; }
    /// <summary>Font and size of the Normal style of new documents.</summary>
    public string DefaultFont { get; set; } = "Calibri";
    public double DefaultFontSize { get; set; } = 11;

    /// <summary>Theme: "system" (Windows app mode, like Word), "light" or "dark" (View › Theme, Options › General; Services/Theme.cs).</summary>
    public string Theme { get; set; } = "system";
    /// <summary>Switch Modes: show the page dark while the dark theme is in effect (display only).</summary>
    public bool DarkPage { get; set; }

    /// <summary>PDF › Remove Watermark: the dialog's size, the list's share of its width (0.2-0.8) and the Item column's width
    /// (Dialogs/WatermarkDialog.cs). 0 = not set yet.</summary>
    public double WatermarkDialogWidth { get; set; }
    public double WatermarkDialogHeight { get; set; }
    public double WatermarkListFraction { get; set; }
    public double WatermarkItemColumn { get; set; }

    private int MaxRecent => Math.Clamp(MaxRecentFiles, 0, 50);
    private static string FilePath => Path.Combine(AppData.Folder, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
        }
        catch
        {
            // A damaged settings file just means defaults.
        }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // Settings are a convenience; never fail the app over them.
        }
    }

    public void AddRecent(string path)
    {
        var full = Path.GetFullPath(path);
        RecentFiles.RemoveAll(p => string.Equals(p, full, StringComparison.OrdinalIgnoreCase));
        RecentFiles.Insert(0, full);
        TrimRecent();
    }

    /// <summary>Keeps at most MaxRecentFiles recent documents.</summary>
    public void TrimRecent()
    {
        if (RecentFiles.Count > MaxRecent) RecentFiles.RemoveRange(MaxRecent, RecentFiles.Count - MaxRecent);
    }
}
