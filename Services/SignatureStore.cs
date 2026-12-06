using System.IO;
using System.Text.Json;
using OpenPage.Document;

namespace OpenPage.Services;

/// <summary>A signature saved in the signatures folder: its picture file, optional name and when it was made.</summary>
public sealed record SavedSignature(string Path, string Name, DateTime Created)
{
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? $"Signature of {Created:d}" : Name;
}

/*
 * The user's signatures, drawn or imported from a picture (Insert › Signature, Dialogs/SignatureDialog.cs): each one is saved when it is accepted,
 * as a transparent PNG (Document/SignatureInk.cs) named signature-<date>-<time>.png in OpenPage-data\signatures (the
 * portable data folder, AppData.Folder) with a small .json beside it holding the optional name. Nothing leaves the PC.
 * Delete removes only those two files, and only for a file of this folder with the signature- prefix; the dialogs ask
 * for confirmation first. Files are written atomically (Document/AtomicFile.cs). Saving the very same picture again returns
 * the signature already saved, and at most MaxSaved are kept: a signature goes away only when the user deletes it (the store
 * never removes old ones to make room; Save then throws and the dialog asks the user to delete one). The self-test passes
 * its own folder.
 */
public sealed class SignatureStore
{
    private const string Prefix = "signature-";

    /// <summary>The most signatures kept; saving another needs a delete first.</summary>
    public const int MaxSaved = 20;

    public string Folder { get; }

    public SignatureStore(string folder = null) => Folder = folder ?? System.IO.Path.Combine(AppData.Folder, "signatures");

    private sealed class Meta
    {
        public string Name { get; set; }
        public DateTime Created { get; set; }
    }

    /// <summary>The saved signatures, newest first (files that can't be read are skipped).</summary>
    public IReadOnlyList<SavedSignature> List()
    {
        var result = new List<SavedSignature>();
        if (!Directory.Exists(Folder)) return result;
        foreach (var png in Directory.GetFiles(Folder, Prefix + "*.png"))
        {
            string name = null;
            var created = File.GetCreationTime(png);
            try
            {
                var json = System.IO.Path.ChangeExtension(png, ".json");
                if (File.Exists(json) && JsonSerializer.Deserialize<Meta>(File.ReadAllText(json)) is Meta m)
                {
                    name = m.Name;
                    if (m.Created != default) created = m.Created;
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
            result.Add(new SavedSignature(png, name, created));
        }
        return result.OrderByDescending(s => s.Created).ThenByDescending(s => s.Path, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Saves a new signature picture (PNG bytes) with an optional name; returns it (or the saved copy of the identical picture). Throws InvalidOperationException when MaxSaved are already kept.</summary>
    public SavedSignature Save(byte[] png, string name)
    {
        if (png == null || png.Length == 0) throw new ArgumentException("The signature is empty.", nameof(png));
        var existing = List();
        foreach (var e in existing)
        {
            try { if (new FileInfo(e.Path).Length == png.Length && File.ReadAllBytes(e.Path).AsSpan().SequenceEqual(png)) return e; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        if (existing.Count >= MaxSaved)
            throw new InvalidOperationException($"You can keep up to {MaxSaved} saved signatures. Delete one you no longer use in My Signatures, then try again.");
        Directory.CreateDirectory(Folder);
        var now = DateTime.Now;
        string path;
        int n = 0;
        do path = System.IO.Path.Combine(Folder, $"{Prefix}{now:yyyyMMdd-HHmmss}{(n == 0 ? "" : "-" + n)}.png");
        while (File.Exists(path) && ++n < 1000);
        AtomicFile.Write(path, png);
        name = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        AtomicFile.Write(System.IO.Path.ChangeExtension(path, ".json"), System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new Meta { Name = name, Created = now })));
        return new SavedSignature(path, name, now);
    }

    /// <summary>Deletes a saved signature (its picture and name file). Only files of this folder made by Save are touched.</summary>
    public bool Delete(SavedSignature s)
    {
        if (s?.Path == null || !IsOwn(s.Path)) return false;
        try
        {
            File.Delete(s.Path);
            var json = System.IO.Path.ChangeExtension(s.Path, ".json");
            if (File.Exists(json)) File.Delete(json);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn("signature delete: " + ex.Message);
            return false;
        }
    }

    private bool IsOwn(string path)
    {
        var full = System.IO.Path.GetFullPath(path);
        var dir = System.IO.Path.GetDirectoryName(full);
        var file = System.IO.Path.GetFileName(full);
        return string.Equals(dir, System.IO.Path.GetFullPath(Folder).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)
               && file.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) && file.EndsWith(".png", StringComparison.OrdinalIgnoreCase) && File.Exists(full);
    }
}
