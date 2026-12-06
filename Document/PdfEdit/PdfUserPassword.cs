using System.Security.Cryptography;
using System.Text;
using UglyToad.PdfPig.Tokens;

namespace OpenPage.Document.PdfEdit;

/*
 * Tells whether a password is a PDF's user (open) password, independently of the owner password (PDFsharp and PdfPig
 * accept either and don't say which matched). Standard security handler, the public PDF specification (ISO 32000-2,
 * 7.6.4.4): revisions 2-4 (RC4 / AES-128, algorithms 2, 4 and 5) and 5-6 (AES-256, algorithm 2.A / 2.B).
 * Used by PdfEditWriter: a file opened with a password that is both its user and its owner password keeps it as both
 * on save (only owner passwords the program invents must differ from the user password).
 */
internal static class PdfUserPassword
{
    private static readonly byte[] Pad =
    {
        0x28, 0xBF, 0x4E, 0x5E, 0x4E, 0x75, 0x8A, 0x41, 0x64, 0x00, 0x4E, 0x56, 0xFF, 0xFA, 0x01, 0x08,
        0x2E, 0x2E, 0x00, 0xB6, 0xD0, 0x68, 0x3E, 0x80, 0x2F, 0x0C, 0xA9, 0xFE, 0x64, 0x53, 0x69, 0x7A,
    };

    /// <summary>True when password is the PDF's user password (false: not encrypted, unreadable, or another handler).</summary>
    public static bool Matches(byte[] bytes, string password)
    {
        if (string.IsNullOrEmpty(password)) return false;
        try
        {
            var options = new UglyToad.PdfPig.ParsingOptions { UseLenientParsing = true, SkipMissingFonts = true, Password = password };
            using var doc = UglyToad.PdfPig.PdfDocument.Open(bytes, options);
            var trailer = doc.Structure.Trailer;
            var token = trailer.EncryptionToken;
            if (token is IndirectReferenceToken r) token = doc.Structure.GetObject(r.Data)?.Data;
            if (token is not DictionaryToken enc) return false;
            if (!enc.TryGet(NameToken.Create("Filter"), out NameToken filter) || filter.Data != "Standard") return false;
            int R = Int(enc, "R"), P = Int(enc, "P"), lengthBits = enc.ContainsKey(NameToken.Create("Length")) ? Int(enc, "Length") : 40;
            var U = Bytes(enc, "U");
            var O = Bytes(enc, "O");
            if (U == null || O == null) return false;
            if (R >= 5)
            {
                if (U.Length < 48) return false;
                var pw = Encoding.UTF8.GetBytes(password);
                if (pw.Length > 127) pw = pw[..127];
                var salt = U[32..40];
                var hash = R == 5 ? SHA256.HashData(Concat(pw, salt)) : Hash2B(pw, salt, Array.Empty<byte>());
                return hash.AsSpan(0, 32).SequenceEqual(U.AsSpan(0, 32));
            }
            var id0 = trailer.Identifier is { Count: > 0 } ids ? TokenBytes(ids[0] as IToken) ?? Array.Empty<byte>() : Array.Empty<byte>();
            bool encryptMetadata = !(enc.TryGet(NameToken.Create("EncryptMetadata"), out BooleanToken em) && !em.Data);
            var key = Key(password, O, P, id0, R, R == 2 ? 5 : Math.Clamp(lengthBits / 8, 5, 16), encryptMetadata);
            if (R == 2) return Rc4(key, Pad).AsSpan().SequenceEqual(U.AsSpan(0, Math.Min(32, U.Length)));
            var x = Rc4(key, MD5.HashData(Concat(Pad, id0)));
            for (int i = 1; i <= 19; i++)
            {
                var k = key.Select(b => (byte)(b ^ i)).ToArray();
                x = Rc4(k, x);
            }
            return U.Length >= 16 && x.AsSpan(0, 16).SequenceEqual(U.AsSpan(0, 16));
        }
        catch (Exception) { return false; }
    }

    private static int Int(DictionaryToken d, string name) => d.TryGet(NameToken.Create(name), out NumericToken n) ? n.Int : 0;

    private static byte[] Bytes(DictionaryToken d, string name) => d.TryGet(NameToken.Create(name), out IToken t) ? TokenBytes(t) : null;

    private static byte[] TokenBytes(IToken t) => t switch
    {
        HexToken h => Convert.FromHexString(h.GetHexString()),
        StringToken s => s.GetBytes(),
        _ => null,
    };

    /// <summary>Algorithm 2: the file key from a (user) password, revisions 2-4.</summary>
    private static byte[] Key(string password, byte[] O, int P, byte[] id0, int R, int n, bool encryptMetadata)
    {
        var pw = Encoding.Latin1.GetBytes(password);
        var padded = new byte[32];
        int len = Math.Min(32, pw.Length);
        Array.Copy(pw, padded, len);
        Array.Copy(Pad, 0, padded, len, 32 - len);
        var input = new List<byte>(padded);
        input.AddRange(O.Take(32));
        input.AddRange(BitConverter.GetBytes(P)); // little-endian
        input.AddRange(id0);
        if (R >= 4 && !encryptMetadata) input.AddRange(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF });
        var hash = MD5.HashData(input.ToArray());
        if (R >= 3)
            for (int i = 0; i < 50; i++) hash = MD5.HashData(hash.AsSpan(0, n));
        return hash[..n];
    }

    /// <summary>Algorithm 2.B (revision 6).</summary>
    private static byte[] Hash2B(byte[] pw, byte[] salt, byte[] udata)
    {
        var k = SHA256.HashData(Concat(Concat(pw, salt), udata));
        using var aes = Aes.Create();
        for (int round = 0; ; round++)
        {
            var one = Concat(Concat(pw, k), udata);
            var k1 = new byte[one.Length * 64];
            for (int i = 0; i < 64; i++) one.CopyTo(k1, i * one.Length);
            aes.Key = k[..16];
            var e = aes.EncryptCbc(k1, k.AsSpan(16, 16), PaddingMode.None);
            int mod = 0;
            for (int i = 0; i < 16; i++) mod += e[i];
            k = (mod % 3) switch { 0 => SHA256.HashData(e), 1 => SHA384.HashData(e), _ => SHA512.HashData(e) };
            if (round >= 63 && e[^1] <= round + 1 - 32) break;
        }
        return k[..32];
    }

    private static byte[] Rc4(byte[] key, byte[] data)
    {
        var s = new byte[256];
        for (int i = 0; i < 256; i++) s[i] = (byte)i;
        for (int i = 0, j = 0; i < 256; i++)
        {
            j = (j + s[i] + key[i % key.Length]) & 0xFF;
            (s[i], s[j]) = (s[j], s[i]);
        }
        var output = new byte[data.Length];
        for (int n = 0, i = 0, j = 0; n < data.Length; n++)
        {
            i = (i + 1) & 0xFF;
            j = (j + s[i]) & 0xFF;
            (s[i], s[j]) = (s[j], s[i]);
            output[n] = (byte)(data[n] ^ s[(s[i] + s[j]) & 0xFF]);
        }
        return output;
    }

    private static byte[] Concat(byte[] a, byte[] b)
    {
        var r = new byte[a.Length + b.Length];
        a.CopyTo(r, 0);
        b.CopyTo(r, a.Length);
        return r;
    }
}
