using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;

namespace OpenPage.Document.OfficeCrypto;

/// <summary>Which settings element a protection entry comes from.</summary>
public enum DocxProtectionKind { Document, Write }

/// <summary>One editing restriction of a .docx: an enforced w:documentProtection or a w:writeProtection, with the password
/// hash it stores (if any).</summary>
public sealed class DocxProtectionEntry
{
    public DocxProtectionKind Kind { get; init; }
    /// <summary>w:edit of a documentProtection (readOnly, comments, trackedChanges, forms, none); null for writeProtection.</summary>
    public string Edit { get; init; }
    /// <summary>The element stores a password hash: turning the restriction off needs that password.</summary>
    public bool HasPassword { get; init; }
    /// <summary>OpenPage can check a password against the stored hash (known algorithm, readable values).</summary>
    public bool Verifiable { get; init; }
    internal HashAlgorithmName Algorithm { get; init; }
    internal byte[] Hash { get; init; }
    internal byte[] Salt { get; init; }
    internal int SpinCount { get; init; }
}

/// <summary>The editing restrictions of a package (empty: none).</summary>
public sealed class DocxProtectionInfo
{
    public static readonly DocxProtectionInfo None = new(Array.Empty<DocxProtectionEntry>());
    public DocxProtectionInfo(IReadOnlyList<DocxProtectionEntry> entries) => Entries = entries;
    public IReadOnlyList<DocxProtectionEntry> Entries { get; }
    public bool IsRestricted => Entries.Count > 0;
    /// <summary>At least one restriction is guarded by a password.</summary>
    public bool NeedsPassword => Entries.Any(e => e.HasPassword);
    /// <summary>Every password-guarded restriction can be checked (false: OpenPage can never turn the protection off).</summary>
    public bool CanVerify => Entries.All(e => !e.HasPassword || e.Verifiable);
    public bool HasWriteProtection => Entries.Any(e => e.Kind == DocxProtectionKind.Write);
    public bool HasDocumentProtection => Entries.Any(e => e.Kind == DocxProtectionKind.Document);
}

/// <summary>Thrown when a restriction would be removed without its password having been verified.</summary>
public sealed class DocxProtectionPasswordException : Exception
{
    public DocxProtectionPasswordException(string message) : base(message) { }
}

/// <summary>
/// Editing restrictions of a .docx (word/settings.xml): w:documentProtection (enforced when w:enforcement is on) and
/// w:writeProtection (password to modify). OpenPage honours them: the document opens read-only until the protection
/// password is entered (MainWindow.Password.cs), a normal save keeps them, and they are removed from a saved copy only
/// after the password was verified (or when they store no password at all).
///
/// Password check, written from the public ECMA-376 / ISO/IEC 29500 description of the protection attributes
/// (cryptAlgorithmSid / hash / salt / cryptSpinCount in the transitional schema, algorithmName / hashValue / saltValue /
/// spinCount in the strict one):
///   1. the legacy key: a 32-bit value made from the (at most 15) password characters - the high word from the initial
///      code table and the bit matrix, the low word from the rotating XOR of the characters - written low byte first as
///      upper-case hex, as UTF-16LE;
///   2. H0 = hash(salt + key), Hn = hash(Hn-1 + n as 4-byte little endian) for n in 0..spinCount-1;
///   3. compare with the stored hash.
/// Writers differ slightly (hex digits with or without zero padding, or the password itself instead of the legacy
/// key), so those inputs are tried too; each still needs the right password. An unknown algorithm can't be checked:
/// such a protection is never removed.
/// </summary>
public static class DocxProtection
{
    private const string WNs = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private const int MaxSpinCount = 10_000_000;

    /// <summary>True when the package restricts editing (an enforced documentProtection, or a writeProtection).</summary>
    public static bool HasRestrictions(byte[] package) => Read(package).IsRestricted;

    /// <summary>The restrictions of a package (None when there are none or the package can't be read).</summary>
    public static DocxProtectionInfo Read(byte[] package)
    {
        if (package == null) return DocxProtectionInfo.None;
        try
        {
            using var pkg = WordprocessingDocument.Open(new MemoryStream(package, false), false);
            var root = Settings(pkg.MainDocumentPart?.DocumentSettingsPart);
            return root == null ? DocxProtectionInfo.None : Read(root);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or XmlException or OpenXmlPackageException) { return DocxProtectionInfo.None; }
    }

    private static DocxProtectionInfo Read(XElement root)
    {
        XNamespace w = WNs;
        var list = new List<DocxProtectionEntry>();
        foreach (var dp in root.Elements(w + "documentProtection"))
            if (IsOn((string)dp.Attribute(w + "enforcement")))
                list.Add(Entry(dp, DocxProtectionKind.Document));
        foreach (var wp in root.Elements(w + "writeProtection"))
            list.Add(Entry(wp, DocxProtectionKind.Write));
        return list.Count == 0 ? DocxProtectionInfo.None : new DocxProtectionInfo(list);
    }

    private static bool IsOn(string v) => v is "1" or "true" or "on";

    private static DocxProtectionEntry Entry(XElement e, DocxProtectionKind kind)
    {
        XNamespace w = WNs;
        string A(string name) => (string)e.Attribute(w + name);
        var edit = kind == DocxProtectionKind.Document ? A("edit") ?? "none" : null;
        // strict form first, then the transitional one
        var hashText = A("hashValue") ?? A("hash");
        var saltText = A("saltValue") ?? A("salt");
        var spinText = A("spinCount") ?? A("cryptSpinCount");
        var algName = A("algorithmName");
        var sid = A("cryptAlgorithmSid");
        if (string.IsNullOrEmpty(hashText))
            return new DocxProtectionEntry { Kind = kind, Edit = edit, HasPassword = false, Verifiable = true };

        HashAlgorithmName? alg = algName != null ? AlgorithmFromName(algName) : sid != null ? AlgorithmFromSid(sid) : null;
        // a hash without any algorithm attribute is the transitional default (SHA-1)
        if (algName == null && sid == null) alg = HashAlgorithmName.SHA1;
        byte[] hash = FromBase64(hashText), salt = saltText == null ? Array.Empty<byte>() : FromBase64(saltText);
        var spin = 0;
        var spinOk = spinText == null || int.TryParse(spinText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out spin);
        var verifiable = alg != null && hash is { Length: > 0 } && salt != null && spinOk && spin >= 0 && spin <= MaxSpinCount
                         && hash.Length == HashLength(alg.Value);
        return new DocxProtectionEntry
        {
            Kind = kind, Edit = edit, HasPassword = true, Verifiable = verifiable,
            Algorithm = alg ?? default, Hash = hash, Salt = salt, SpinCount = spin,
        };
    }

    private static byte[] FromBase64(string s)
    {
        try { return Convert.FromBase64String(s.Trim()); }
        catch (FormatException) { return null; }
    }

    private static HashAlgorithmName? AlgorithmFromName(string name) => name.Trim().ToUpperInvariant() switch
    {
        "SHA-1" or "SHA1" => HashAlgorithmName.SHA1,
        "SHA-256" or "SHA256" => HashAlgorithmName.SHA256,
        "SHA-384" or "SHA384" => HashAlgorithmName.SHA384,
        "SHA-512" or "SHA512" => HashAlgorithmName.SHA512,
        "MD5" => HashAlgorithmName.MD5,
        _ => null, // MD2, MD4, RIPEMD, WHIRLPOOL...: not checkable here
    };

    // cryptAlgorithmSid values of the transitional schema
    private static HashAlgorithmName? AlgorithmFromSid(string sid) => sid.Trim() switch
    {
        "3" => HashAlgorithmName.MD5,
        "4" => HashAlgorithmName.SHA1,
        "12" => HashAlgorithmName.SHA256,
        "13" => HashAlgorithmName.SHA384,
        "14" => HashAlgorithmName.SHA512,
        _ => null, // 1 = MD2, 2 = MD4 and unknown values
    };

    private static int HashLength(HashAlgorithmName a) =>
        a == HashAlgorithmName.MD5 ? 16 : a == HashAlgorithmName.SHA1 ? 20 : a == HashAlgorithmName.SHA256 ? 32 : a == HashAlgorithmName.SHA384 ? 48 : 64;

    /// <summary>True when password matches the entry (always true for an entry without a password hash; always false for
    /// one OpenPage can't check).</summary>
    public static bool Verify(DocxProtectionEntry entry, string password)
    {
        if (entry == null) return false;
        if (!entry.HasPassword) return true;
        if (!entry.Verifiable || password == null) return false;
        foreach (var input in CandidateInputs(password))
            if (CryptographicOperations.FixedTimeEquals(SpinHash(entry.Algorithm, entry.Salt, input, entry.SpinCount), entry.Hash))
                return true;
        return false;
    }

    /// <summary>The byte strings that are hashed with the salt: the legacy key as hex (padded / unpadded) and the
    /// password itself, all UTF-16LE.</summary>
    private static IEnumerable<byte[]> CandidateInputs(string password)
    {
        var key = LegacyKey(password);
        var bytes = new[] { (byte)key, (byte)(key >> 8), (byte)(key >> 16), (byte)(key >> 24) }; // low byte first
        var padded = string.Concat(bytes.Select(b => b.ToString("X2")));
        var unpadded = string.Concat(bytes.Select(b => b.ToString("X")));
        yield return Encoding.Unicode.GetBytes(padded);
        if (unpadded != padded) yield return Encoding.Unicode.GetBytes(unpadded);
        yield return Encoding.Unicode.GetBytes(password);
    }

    private static readonly ushort[] InitialCode =
        { 0xE1F0, 0x1D0F, 0xCC9C, 0x84C0, 0x110C, 0x0E10, 0xF1CE, 0x313E, 0x1872, 0xE139, 0xD40F, 0x84F9, 0x280C, 0xA96A, 0x4EC3 };

    private static readonly ushort[,] XorMatrix =
    {
        { 0xAEFC, 0x4DD9, 0x9BB2, 0x2745, 0x4E8A, 0x9D14, 0x2A09 },
        { 0x7B61, 0xF6C2, 0xFDA5, 0xEB6B, 0xC6F7, 0x9DCF, 0x2BBF },
        { 0x4563, 0x8AC6, 0x05AD, 0x0B5A, 0x16B4, 0x2D68, 0x5AD0 },
        { 0x0375, 0x06EA, 0x0DD4, 0x1BA8, 0x3750, 0x6EA0, 0xDD40 },
        { 0xD849, 0xA0B3, 0x5147, 0xA28E, 0x553D, 0xAA7A, 0x44D5 },
        { 0x6F45, 0xDE8A, 0xAD35, 0x4A4B, 0x9496, 0x390D, 0x721A },
        { 0xEB23, 0xC667, 0x9CEF, 0x29FF, 0x53FE, 0xA7FC, 0x5FD9 },
        { 0x47D3, 0x8FA6, 0x0F6D, 0x1EDA, 0x3DB4, 0x7B68, 0xF6D0 },
        { 0xB861, 0x60E3, 0xC1C6, 0x93AD, 0x377B, 0x6EF6, 0xDDEC },
        { 0x45A0, 0x8B40, 0x06A1, 0x0D42, 0x1A84, 0x3508, 0x6A10 },
        { 0xAA51, 0x4483, 0x8906, 0x022D, 0x045A, 0x08B4, 0x1168 },
        { 0x76B4, 0xED68, 0xCAF1, 0x85C3, 0x1BA7, 0x374E, 0x6E9C },
        { 0x3730, 0x6E60, 0xDCC0, 0xA9A1, 0x4363, 0x86C6, 0x1DAD },
        { 0x3331, 0x6662, 0xCCC4, 0x89A9, 0x0373, 0x06E6, 0x0DCC },
        { 0x1021, 0x2042, 0x4084, 0x8108, 0x1231, 0x2462, 0x48C4 },
    };

    /// <summary>The legacy 32-bit password key (high word: code table + bit matrix; low word: rotating XOR). 0 for an
    /// empty password.</summary>
    internal static uint LegacyKey(string password)
    {
        if (string.IsNullOrEmpty(password)) return 0;
        var chars = password.Length > 15 ? password[..15] : password;
        var b = new byte[chars.Length];
        for (int i = 0; i < chars.Length; i++)
        {
            int c = chars[i];
            b[i] = (byte)(c & 0xFF);
            if (b[i] == 0) b[i] = (byte)(c >> 8);
        }
        int high = InitialCode[b.Length - 1];
        for (int i = 0; i < b.Length; i++)
        {
            var row = 15 - b.Length + i;
            for (int bit = 0; bit < 7; bit++)
                if ((b[i] & (1 << bit)) != 0) high ^= XorMatrix[row, bit];
        }
        int low = 0;
        for (int i = b.Length - 1; i >= 0; i--)
            low = (((low >> 14) & 1) | ((low << 1) & 0x7FFF)) ^ b[i];
        low = (((low >> 14) & 1) | ((low << 1) & 0x7FFF)) ^ b.Length ^ 0xCE4B;
        return ((uint)high << 16) | (uint)(low & 0xFFFF);
    }

    private static byte[] SpinHash(HashAlgorithmName alg, byte[] salt, byte[] input, int spinCount)
    {
        using var h = IncrementalHash.CreateHash(alg);
        h.AppendData(salt);
        h.AppendData(input);
        var cur = h.GetHashAndReset();
        var counter = new byte[4];
        for (int i = 0; i < spinCount; i++)
        {
            counter[0] = (byte)i; counter[1] = (byte)(i >> 8); counter[2] = (byte)(i >> 16); counter[3] = (byte)(i >> 24);
            h.AppendData(cur);
            h.AppendData(counter);
            cur = h.GetHashAndReset();
        }
        return cur;
    }

    /// <summary>Test fixtures: the stored hash for a password (legacy key as zero-padded hex, iterator appended).</summary>
    public static (string Hash, string Salt) ComputeHash(string password, byte[] salt, int spinCount, HashAlgorithmName alg)
    {
        var key = LegacyKey(password);
        var input = Encoding.Unicode.GetBytes(string.Concat(new[] { (byte)key, (byte)(key >> 8), (byte)(key >> 16), (byte)(key >> 24) }.Select(b => b.ToString("X2"))));
        return (Convert.ToBase64String(SpinHash(alg, salt, input, spinCount)), Convert.ToBase64String(salt));
    }

    /// <summary>
    /// The package without its restrictions (enforced w:documentProtection and w:writeProtection; the same bytes when
    /// there are none). Each one that stores a password hash must match one of the given passwords, otherwise nothing is
    /// removed and <see cref="DocxProtectionPasswordException"/> is thrown. A documentProtection that isn't enforced is
    /// not a restriction and stays.
    /// </summary>
    public static byte[] RemoveRestrictions(byte[] package, IEnumerable<string> verifiedPasswords)
    {
        if (package == null) return null;
        var passwords = verifiedPasswords?.Where(p => p != null).ToList() ?? new List<string>();
        using var ms = new MemoryStream();
        ms.Write(package, 0, package.Length);
        ms.Position = 0;
        var changed = false;
        using (var pkg = WordprocessingDocument.Open(ms, true))
        {
            var part = pkg.MainDocumentPart?.DocumentSettingsPart;
            var root = Settings(part);
            if (root != null)
            {
                XNamespace w = WNs;
                var found = root.Elements(w + "documentProtection").Where(e => IsOn((string)e.Attribute(w + "enforcement")))
                    .Concat(root.Elements(w + "writeProtection")).ToList();
                foreach (var e in found)
                {
                    var entry = Entry(e, e.Name.LocalName == "writeProtection" ? DocxProtectionKind.Write : DocxProtectionKind.Document);
                    if (entry.HasPassword && !passwords.Any(p => Verify(entry, p)))
                        throw new DocxProtectionPasswordException(entry.Verifiable
                            ? "The protection password hasn't been entered."
                            : "OpenPage can't check this document's protection password, so it can't remove the protection.");
                }
                if (found.Count > 0)
                {
                    foreach (var e in found) e.Remove();
                    using var stream = part.GetStream(FileMode.Create, FileAccess.Write);
                    using var writer = XmlWriter.Create(stream, new XmlWriterSettings { Encoding = new UTF8Encoding(false) });
                    root.Document.Save(writer);
                    changed = true;
                }
            }
        }
        return changed ? ms.ToArray() : package;
    }

    private static XElement Settings(DocumentSettingsPart part)
    {
        if (part == null) return null;
        using var s = part.GetStream(FileMode.Open, FileAccess.Read);
        using var r = XmlReader.Create(s, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        return XDocument.Load(r).Root;
    }
}
