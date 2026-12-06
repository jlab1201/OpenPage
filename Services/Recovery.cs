using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows.Documents;
using OpenPage.Document;

namespace OpenPage.Services;

/// <summary>Information about an autosaved copy left behind by an OpenPage window that didn't close normally.</summary>
public record RecoveryInfo(string OriginalPath, DateTime SavedAt, string DocxPath, string InfoPath);

/// <summary>
/// Autosaves unsaved work to the data folder. Each running window holds a lock file, so a copy whose lock
/// can be opened belongs to a window that crashed or was killed, and is offered for recovery.
/// </summary>
public sealed class Recovery : IDisposable
{
    private record Info(string OriginalPath, DateTime SavedAt);

    private static string Folder => Path.Combine(AppData.Folder, "Recovery");

    private readonly string _id = $"{Environment.ProcessId}-{Guid.NewGuid():N}"[..20];
    private FileStream _lock;

    private string DocxPath => Path.Combine(Folder, $"recovery-{_id}.docx");
    private string InfoPath => Path.Combine(Folder, $"recovery-{_id}.json");
    private string LockPath => Path.Combine(Folder, $"recovery-{_id}.lock");

    public Recovery()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            _lock = new FileStream(LockPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch
        {
            _lock = null; // recovery is best-effort
        }
    }

    /// <param name="sourcePackage">Original .docx bytes, so the autosave keeps headers, comments, etc.</param>
    /// <returns>True when the copy was written (Phase 6: the crash dialog only promises what was saved).</returns>
    public bool Save(FlowDocument doc, PageSetup page, string originalPath, byte[] sourcePackage = null, DocumentSections sections = null,
                     DocumentReview review = null)
    {
        if (_lock == null) return false;
        try
        {
            var temp = DocxPath + ".tmp";
            DocxWriter.Save(doc, page, temp, sourcePackage, sections, review);
            File.Move(temp, DocxPath, overwrite: true);
            File.WriteAllText(InfoPath, JsonSerializer.Serialize(new Info(originalPath, DateTime.Now)));
            return true;
        }
        catch (Exception ex)
        {
            try { File.Delete(DocxPath + ".tmp"); } catch (Exception) { }
            Log.Warn("Autosave failed: " + ex.Message);
            return false;
        }
    }

    /// <summary>This window has an autosave on disk (self-test).</summary>
    public bool HasCopy => File.Exists(DocxPath) || File.Exists(InfoPath);

    /// <summary>Removes this window's autosave (after a successful save or a clean close).</summary>
    public void Clear()
    {
        TryDelete(DocxPath);
        TryDelete(InfoPath);
    }

    public void Dispose()
    {
        Clear();
        _lock?.Dispose();
        _lock = null;
    }

    /// <summary>Autosaves whose owning window is no longer running.</summary>
    public static List<RecoveryInfo> FindOrphans()
    {
        var result = new List<RecoveryInfo>();
        if (!Directory.Exists(Folder)) return result;
        foreach (var infoPath in Directory.GetFiles(Folder, "recovery-*.json"))
        {
            var docx = Path.ChangeExtension(infoPath, ".docx");
            var lockPath = Path.ChangeExtension(infoPath, ".lock");
            if (!File.Exists(docx) || IsLocked(lockPath)) continue;
            try
            {
                var info = JsonSerializer.Deserialize<Info>(File.ReadAllText(infoPath));
                result.Add(new RecoveryInfo(info?.OriginalPath, info?.SavedAt ?? File.GetLastWriteTime(docx), docx, infoPath));
            }
            catch
            {
                result.Add(new RecoveryInfo(null, File.GetLastWriteTime(docx), docx, infoPath));
            }
        }
        return result.OrderByDescending(r => r.SavedAt).ToList();
    }

    public static void Discard(RecoveryInfo info)
    {
        TryDelete(info.DocxPath);
        TryDelete(info.InfoPath);
        TryDelete(Path.ChangeExtension(info.InfoPath, ".lock"));
    }

    private static bool IsLocked(string path)
    {
        if (!File.Exists(path)) return false;
        try
        {
            using var _ = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
