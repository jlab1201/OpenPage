using System.IO;

namespace OpenPage.Document;

/// <summary>
/// Crash-safe file writing for user documents: the bytes go to a temporary file in the same folder, which then replaces the
/// original in one step (File.Replace, or File.Move when the target doesn't exist). A failure at any point leaves the original
/// untouched and removes the temporary file.
/// </summary>
public static class AtomicFile
{
    /// <summary>Test hook (self-test group atomicsave): when set, the write throws after the temp file was written, before the swap.</summary>
    public static bool FailAfterTempWrite;

    public static void Write(string path, byte[] bytes)
    {
        var full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full) ?? ".";
        var temp = Path.Combine(dir, $"~{Path.GetFileNameWithoutExtension(full)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(temp, bytes);
            if (FailAfterTempWrite) throw new IOException("Simulated write failure (self-test).");
            if (File.Exists(full))
            {
                // The backup name must be unique: "<name>.bak" could be the user's own file, which File.Replace overwrites.
                var backup = Path.Combine(dir, $"~{Path.GetFileNameWithoutExtension(full)}.{Guid.NewGuid():N}.bak.tmp");
                File.Replace(temp, full, backup, ignoreMetadataErrors: true);
                try { File.Delete(backup); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
            else File.Move(temp, full);
        }
        catch
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch (Exception) { }
            throw;
        }
    }
}
