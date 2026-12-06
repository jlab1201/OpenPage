using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace OpenPage.Document.OfficeCrypto;

/// <summary>An encrypted document needs a password (WrongPassword: the one given didn't match).</summary>
public sealed class DocumentPasswordException : Exception
{
    public bool WrongPassword { get; }
    public DocumentPasswordException(bool wrongPassword)
        : base(wrongPassword ? "The password is incorrect." : "This document is protected by a password.") => WrongPassword = wrongPassword;
}

/*
 * Opens a password-protected .docx (OOXML encryption, the public [MS-OFFCRYPTO] specification) with the password the user
 * types. Nothing is guessed or bypassed: without the right password the verifier check fails and nothing is decrypted.
 * The file is a compound file (CompoundFile.cs) with "EncryptionInfo" and "EncryptedPackage" (an 8-byte size, then the
 * encrypted zip package). Only System.Security.Cryptography is used.
 *  - Agile encryption (EncryptionInfo version 4.4, an XML descriptor; current Office versions): the password key is
 *    H(salt + password), re-hashed spinCount times as H(iterator + hash), then H(hash + block key) cut / padded with 0x36
 *    to the key size, for three fixed block keys (verifier input, verifier hash, key value). AES-CBC with the password
 *    salt as IV decrypts the verifier input and its hash (a mismatch means a wrong password) and the package key; the
 *    package is decrypted in 4096-byte segments, segment i with IV = H(keyData salt + i). Hashes: SHA-1 / 256 / 384 / 512.
 *  - Standard encryption (versions 2.2, 3.2, 4.2 with the AES flag; Office 2007): key = SHA-1(salt + password), 50000
 *    times SHA-1(iterator + hash), SHA-1(hash + block 0), widened with the 0x36 / 0x5C pads; AES-ECB verifier and
 *    package.
 * Other kinds (RC4 CryptoAPI, extensible encryption, rights-management protection) are reported as unsupported.
 */
public static class OoxmlDecryptor
{
    private const int SegmentLength = 4096;
    internal static readonly byte[] BlockVerifierInput = { 0xFE, 0xA7, 0xD2, 0x76, 0x3B, 0x4B, 0x9E, 0x79 };
    internal static readonly byte[] BlockVerifierHash = { 0xD7, 0xAA, 0x0F, 0x6D, 0x30, 0x61, 0x34, 0x4E };
    internal static readonly byte[] BlockKeyValue = { 0x14, 0x6E, 0x0B, 0xE7, 0xAB, 0xAC, 0xD0, 0xD6 };
    private const string EncNs = "http://schemas.microsoft.com/office/2006/encryption";
    private const string PasswordNs = "http://schemas.microsoft.com/office/2006/keyEncryptor/password";
    internal static readonly byte[] BlockHmacKey = { 0x5F, 0xB2, 0xAD, 0x01, 0x0C, 0xB9, 0xE1, 0xF6 };
    internal static readonly byte[] BlockHmacValue = { 0xA0, 0x67, 0x7F, 0x02, 0xB2, 0x2C, 0x84, 0x33 };
    /// <summary>Highest password-hash iteration count accepted (Office writes 100000): more is refused rather than spinning for minutes.</summary>
    public const int MaxSpinCount = 1_000_000;
    public const string TamperedMessage = "The encrypted document has been altered or is damaged: its integrity check failed.";

    /// <summary>Decrypt on a worker thread (the password hash and the package decryption take a while): await it from the UI.</summary>
    public static Task<byte[]> DecryptAsync(CompoundFile cf, string password) => Task.Run(() => Decrypt(cf, password));

    /// <summary>True when the compound file holds an encrypted OOXML package.</summary>
    public static bool IsEncryptedPackage(CompoundFile cf) => cf.HasStream("EncryptionInfo") && cf.HasStream("EncryptedPackage");

    /// <summary>The decrypted package (zip bytes). DocumentPasswordException when the password is missing or wrong;
    /// NotSupportedException for encryption kinds this doesn't handle; InvalidDataException for damaged files.</summary>
    public static byte[] Decrypt(CompoundFile cf, string password)
    {
        if (!IsEncryptedPackage(cf))
        {
            if (cf.RootNames.Any(n => string.Equals(n, "WordDocument", StringComparison.OrdinalIgnoreCase)))
                throw new NotSupportedException("This is a .doc (97-2003) document. Open it in another program and save it as .docx first.");
            throw new InvalidDataException("The file isn't a DOCX document.");
        }
        var info = cf.ReadStream("EncryptionInfo");
        var package = cf.ReadStream("EncryptedPackage");
        if (info == null || info.Length < 8 || package == null || package.Length < 8) throw new InvalidDataException("The encrypted document is damaged.");
        if (string.IsNullOrEmpty(password)) throw new DocumentPasswordException(false);
        int major = BinaryPrimitives.ReadUInt16LittleEndian(info), minor = BinaryPrimitives.ReadUInt16LittleEndian(info.AsSpan(2));
        if (major == 4 && minor == 4) return DecryptAgile(info, package, password);
        if (major is 2 or 3 or 4 && minor == 2) return DecryptStandard(info, package, password);
        if (major is 3 or 4 && minor == 3) throw new NotSupportedException("The document uses extensible encryption, which OpenPage can't open.");
        throw new NotSupportedException($"The document uses an encryption OpenPage doesn't know (version {major}.{minor}).");
    }

    /// <summary>The package's declared size (the first 8 bytes of EncryptedPackage), checked against the data.</summary>
    private static int PackageSize(byte[] package)
    {
        var size = BinaryPrimitives.ReadUInt64LittleEndian(package);
        if (size > (ulong)(package.Length - 8) || size > int.MaxValue) throw new InvalidDataException("The encrypted document is damaged.");
        return (int)size;
    }

    #region Agile

    internal sealed record KeyParams(int SaltSize, int BlockSize, int KeyBits, int HashSize, string Cipher, string Chaining, string Hash, byte[] Salt);

    internal static KeyParams Params(XElement e)
    {
        string A(string name) => (string)e.Attribute(name) ?? throw new InvalidDataException($"The encryption description has no {name}.");
        int I(string name) => int.TryParse(A(name), out var v) && v > 0 && v <= 65536 ? v : throw new InvalidDataException($"The encryption description has a bad {name}.");
        return new KeyParams(I("saltSize"), I("blockSize"), I("keyBits"), I("hashSize"), A("cipherAlgorithm"), A("cipherChaining"), A("hashAlgorithm"),
            Convert.FromBase64String(A("saltValue")));
    }

    private static byte[] DecryptAgile(byte[] info, byte[] package, string password)
    {
        XDocument xml;
        try
        {
            using var reader = XmlReader.Create(new MemoryStream(info, 8, info.Length - 8), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            xml = XDocument.Load(reader);
        }
        catch (XmlException ex) { throw new InvalidDataException("The encryption description is damaged: " + ex.Message); }
        XNamespace enc = EncNs, pw = PasswordNs;
        var root = xml.Root;
        if (root == null || root.Name != enc + "encryption") throw new InvalidDataException("The encryption description is damaged.");
        var keyData = Params(root.Element(enc + "keyData") ?? throw new InvalidDataException("The encryption description has no keyData."));
        var encryptedKey = root.Element(enc + "keyEncryptors")?.Elements(enc + "keyEncryptor")
            .FirstOrDefault(k => (string)k.Attribute("uri") == PasswordNs)?.Element(pw + "encryptedKey");
        if (encryptedKey == null)
            throw new NotSupportedException("The document is protected with a certificate or rights management, not a password; OpenPage can't open it.");
        var p = Params(encryptedKey);
        Check(p);
        Check(keyData);
        if (!int.TryParse((string)encryptedKey.Attribute("spinCount"), out var spin) || spin < 0)
            throw new InvalidDataException("The encryption description has a bad spinCount.");
        if (spin > MaxSpinCount)
            throw new NotSupportedException($"The document's password protection is set to an unusually high cost ({spin:N0} iterations); OpenPage opens up to {MaxSpinCount:N0}.");
        byte[] B(string name) => Convert.FromBase64String((string)encryptedKey.Attribute(name) ?? throw new InvalidDataException($"The encryption description has no {name}."));

        var hash = AgilePasswordHash(p.Hash, p.Salt, password, spin);
        var iv = Fit(p.Salt, p.BlockSize, 0x36);
        var verifierInput = AesCbc(AgileKey(p, hash, BlockVerifierInput), iv, B("encryptedVerifierHashInput"), decrypt: true);
        var verifierHash = AesCbc(AgileKey(p, hash, BlockVerifierHash), iv, B("encryptedVerifierHashValue"), decrypt: true);
        var expected = Hash(p.Hash, verifierInput.AsSpan(0, Math.Min(p.SaltSize, verifierInput.Length)).ToArray());
        if (verifierHash.Length < p.HashSize || !CryptographicOperations.FixedTimeEquals(expected.AsSpan(0, p.HashSize), verifierHash.AsSpan(0, p.HashSize)))
            throw new DocumentPasswordException(true);
        var keyValue = AesCbc(AgileKey(p, hash, BlockKeyValue), iv, B("encryptedKeyValue"), decrypt: true);
        if (keyValue.Length < keyData.KeyBits / 8) throw new InvalidDataException("The encryption description is damaged.");
        var key = keyValue.AsSpan(0, keyData.KeyBits / 8).ToArray();
        VerifyIntegrity(root.Element(enc + "dataIntegrity"), keyData, key, package);

        int size = PackageSize(package);
        var result = new byte[size];
        int pos = 0;
        for (uint segment = 0; pos < size; segment++)
        {
            int offset = 8 + (int)segment * SegmentLength;
            int length = Math.Min(SegmentLength, package.Length - offset);
            length -= length % keyData.BlockSize; // the data is padded to whole blocks
            if (length <= 0) throw new InvalidDataException("The encrypted document is damaged.");
            var segIv = Fit(Hash(keyData.Hash, Concat(keyData.Salt, LittleEndian(segment))), keyData.BlockSize, 0x36);
            var plain = AesCbc(key, segIv, package.AsSpan(offset, length).ToArray(), decrypt: true);
            int n = Math.Min(plain.Length, size - pos);
            Array.Copy(plain, 0, result, pos, n);
            pos += n;
        }
        return result;
    }

    /// <summary>
    /// [MS-OFFCRYPTO] 2.3.4.14 data integrity: the HMAC key and value are decrypted with the package key (IVs from the keyData
    /// salt and two fixed block keys), and the HMAC of the whole EncryptedPackage stream must match: a tampered or damaged
    /// package is refused (InvalidDataException) instead of being opened.
    /// </summary>
    private static void VerifyIntegrity(XElement integrity, KeyParams keyData, byte[] key, byte[] package)
    {
        if (integrity == null)
        {
            // Deliberate: the element is required by the spec, but some third-party writers leave it out, and refusing those
            // files would lock users out of their own documents. The password still had to be right (the verifier check in
            // DecryptAgile), and the decrypted package is then read with the usual zip / XML limits (DocxLimits). What is lost
            // is only the tamper check, so it is logged (no UI change).
            const string note = "Encrypted document without <dataIntegrity>: opened without the package integrity (HMAC) check.";
#if PDFINSPECT
            System.Diagnostics.Trace.TraceWarning(note);
#else
            Services.Log.Warn(note);
#endif
            return;
        }
        byte[] Attr(string name)
        {
            try { return Convert.FromBase64String((string)integrity.Attribute(name) ?? throw new InvalidDataException(TamperedMessage)); }
            catch (FormatException) { throw new InvalidDataException(TamperedMessage); }
        }
        byte[] Iv(byte[] block) => Fit(Hash(keyData.Hash, Concat(keyData.Salt, block)), keyData.BlockSize, 0x36);
        var hmacKey = AesCbc(key, Iv(BlockHmacKey), Attr("encryptedHmacKey"), decrypt: true);
        var hmacValue = AesCbc(key, Iv(BlockHmacValue), Attr("encryptedHmacValue"), decrypt: true);
        if (hmacKey.Length < keyData.HashSize || hmacValue.Length < keyData.HashSize) throw new InvalidDataException(TamperedMessage);
        using var hmac = IncrementalHash.CreateHMAC(HashName(keyData.Hash), hmacKey.AsSpan(0, keyData.HashSize));
        hmac.AppendData(package);
        var actual = hmac.GetHashAndReset();
        if (actual.Length != keyData.HashSize || !CryptographicOperations.FixedTimeEquals(actual, hmacValue.AsSpan(0, keyData.HashSize)))
            throw new InvalidDataException(TamperedMessage);
    }

    private static HashAlgorithmName HashName(string name) => name?.ToUpperInvariant() switch
    {
        "SHA1" or "SHA-1" => HashAlgorithmName.SHA1,
        "SHA256" or "SHA-256" => HashAlgorithmName.SHA256,
        "SHA384" or "SHA-384" => HashAlgorithmName.SHA384,
        "SHA512" or "SHA-512" => HashAlgorithmName.SHA512,
        _ => throw new NotSupportedException($"The document uses the {name} hash, which OpenPage can't open."),
    };

    private static void Check(KeyParams p)
    {
        if (!string.Equals(p.Cipher, "AES", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException($"The document is encrypted with {p.Cipher}, which OpenPage can't open (only AES is supported).");
        if (!string.Equals(p.Chaining, "ChainingModeCBC", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException($"The document uses {p.Chaining}, which OpenPage can't open.");
        if (p.KeyBits is not (128 or 192 or 256) || p.BlockSize != 16) throw new InvalidDataException("The encryption description has a bad key size.");
        using var h = HashAlgorithmFor(p.Hash); // throws NotSupportedException for unknown hashes
        // hashSize must be the algorithm's real output length (it sizes the verifier comparison and the HMAC)
        if (p.HashSize != h.HashSize / 8) throw new InvalidDataException("The encryption description has a bad hashSize.");
        if (p.Salt.Length != p.SaltSize || p.SaltSize > 256) throw new InvalidDataException("The encryption description has a bad saltSize.");
    }

    /// <summary>H0 = H(salt + password), then H(iterator + previous) spinCount times (iterator: 32-bit little-endian).</summary>
    internal static byte[] AgilePasswordHash(string algorithm, byte[] salt, string password, int spinCount)
    {
        using var h = HashAlgorithmFor(algorithm);
        var hash = h.ComputeHash(Concat(salt, Encoding.Unicode.GetBytes(password)));
        var buffer = new byte[4 + hash.Length];
        for (int i = 0; i < spinCount; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(buffer, i);
            hash.CopyTo(buffer, 4);
            if (!h.TryComputeHash(buffer, hash, out _)) hash = h.ComputeHash(buffer);
        }
        return hash;
    }

    internal static byte[] AgileKey(KeyParams p, byte[] passwordHash, byte[] blockKey) =>
        Fit(Hash(p.Hash, Concat(passwordHash, blockKey)), p.KeyBits / 8, 0x36);

    #endregion

    #region Standard

    private static byte[] DecryptStandard(byte[] info, byte[] package, string password)
    {
        var s = info.AsSpan();
        uint flags = BinaryPrimitives.ReadUInt32LittleEndian(s[4..]);
        const uint FCryptoApi = 0x04, FAes = 0x20, FExternal = 0x10;
        if ((flags & FExternal) != 0) throw new NotSupportedException("The document uses extensible encryption, which OpenPage can't open.");
        if ((flags & FCryptoApi) == 0 || (flags & FAes) == 0)
            throw new NotSupportedException("The document uses RC4 encryption, which OpenPage can't open (only AES is supported).");
        int headerSize = BinaryPrimitives.ReadInt32LittleEndian(s[8..]);
        // compared in long: a huge headerSize must not wrap 12 + headerSize + 72 around to a small (or negative) int
        if (headerSize < 32 || 12L + headerSize + 4 + 16 + 16 + 4 + 32 > info.Length) throw new InvalidDataException("The encryption header is damaged.");
        var header = s.Slice(12, headerSize);
        uint algId = BinaryPrimitives.ReadUInt32LittleEndian(header[8..]);
        uint algIdHash = BinaryPrimitives.ReadUInt32LittleEndian(header[12..]);
        int keyBits = BinaryPrimitives.ReadInt32LittleEndian(header[16..]);
        if (algId is not (0x660E or 0x660F or 0x6610 or 0)) throw new NotSupportedException("The document is encrypted with an algorithm OpenPage can't open (only AES is supported).");
        if (algIdHash is not (0x8004 or 0)) throw new NotSupportedException("The document uses a hash OpenPage doesn't know.");
        if (keyBits == 0) keyBits = algId switch { 0x660F => 192, 0x6610 => 256, _ => 128 };
        if (keyBits is not (128 or 192 or 256)) throw new InvalidDataException("The encryption header has a bad key size.");

        var v = s[(12 + headerSize)..];
        int saltSize = BinaryPrimitives.ReadInt32LittleEndian(v);
        if (saltSize != 16) throw new InvalidDataException("The encryption verifier is damaged.");
        var salt = v.Slice(4, 16).ToArray();
        var encryptedVerifier = v.Slice(20, 16).ToArray();
        int verifierHashSize = BinaryPrimitives.ReadInt32LittleEndian(v[36..]);
        var encryptedVerifierHash = v.Slice(40, 32).ToArray();

        var key = StandardKey(salt, password, keyBits);
        var verifier = AesEcb(key, encryptedVerifier, decrypt: true);
        var verifierHash = AesEcb(key, encryptedVerifierHash, decrypt: true);
        var expected = SHA1.HashData(verifier);
        if (verifierHashSize != 20 || !CryptographicOperations.FixedTimeEquals(expected, verifierHash.AsSpan(0, 20)))
            throw new DocumentPasswordException(true);

        int size = PackageSize(package);
        int length = package.Length - 8;
        length -= length % 16;
        var plain = AesEcb(key, package.AsSpan(8, length).ToArray(), decrypt: true);
        if (plain.Length < size) throw new InvalidDataException("The encrypted document is damaged.");
        Array.Resize(ref plain, size);
        return plain;
    }

    /// <summary>[MS-OFFCRYPTO] 2.3.4.7: SHA-1 key derivation with 50000 iterations and the 0x36 / 0x5C widening.</summary>
    internal static byte[] StandardKey(byte[] salt, string password, int keyBits)
    {
        var hash = SHA1.HashData(Concat(salt, Encoding.Unicode.GetBytes(password)));
        var buffer = new byte[24];
        for (int i = 0; i < 50000; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(buffer, i);
            hash.CopyTo(buffer, 4);
            hash = SHA1.HashData(buffer);
        }
        var final = SHA1.HashData(Concat(hash, new byte[4]));
        var b1 = Enumerable.Repeat((byte)0x36, 64).ToArray();
        var b2 = Enumerable.Repeat((byte)0x5C, 64).ToArray();
        for (int i = 0; i < final.Length; i++) { b1[i] ^= final[i]; b2[i] ^= final[i]; }
        var derived = Concat(SHA1.HashData(b1), SHA1.HashData(b2));
        return derived.AsSpan(0, keyBits / 8).ToArray();
    }

    #endregion

    #region Helpers

    internal static HashAlgorithm HashAlgorithmFor(string name) => name?.ToUpperInvariant() switch
    {
        "SHA1" or "SHA-1" => SHA1.Create(),
        "SHA256" or "SHA-256" => SHA256.Create(),
        "SHA384" or "SHA-384" => SHA384.Create(),
        "SHA512" or "SHA-512" => SHA512.Create(),
        _ => throw new NotSupportedException($"The document uses the {name} hash, which OpenPage can't open."),
    };

    internal static byte[] Hash(string algorithm, byte[] data)
    {
        using var h = HashAlgorithmFor(algorithm);
        return h.ComputeHash(data);
    }

    /// <summary>Cut to length, or padded with pad bytes (the specification's rule for keys and IVs).</summary>
    internal static byte[] Fit(byte[] value, int length, byte pad)
    {
        var r = new byte[length];
        if (value.Length >= length) Array.Copy(value, r, length);
        else
        {
            Array.Copy(value, r, value.Length);
            for (int i = value.Length; i < length; i++) r[i] = pad;
        }
        return r;
    }

    internal static byte[] Concat(byte[] a, byte[] b)
    {
        var r = new byte[a.Length + b.Length];
        a.CopyTo(r, 0);
        b.CopyTo(r, a.Length);
        return r;
    }

    internal static byte[] LittleEndian(uint value)
    {
        var r = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(r, value);
        return r;
    }

    internal static byte[] AesCbc(byte[] key, byte[] iv, byte[] data, bool decrypt)
    {
        if (data.Length % 16 != 0) throw new InvalidDataException("The encrypted data isn't a whole number of blocks.");
        using var aes = Aes.Create();
        aes.Key = key;
        return decrypt ? aes.DecryptCbc(data, iv, PaddingMode.None) : aes.EncryptCbc(data, iv, PaddingMode.None);
    }

    internal static byte[] AesEcb(byte[] key, byte[] data, bool decrypt)
    {
        if (data.Length % 16 != 0) throw new InvalidDataException("The encrypted data isn't a whole number of blocks.");
        using var aes = Aes.Create();
        aes.Key = key;
        return decrypt ? aes.DecryptEcb(data, PaddingMode.None) : aes.EncryptEcb(data, PaddingMode.None);
    }

    #endregion
}
