using System.IO;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using OpenPage.Document.OfficeCrypto;

namespace PdfInspect;

// Copied verbatim from MainWindow.PasswordTest.cs "Test-only encryptor" / "compound file writer" regions (private there).
internal static class Enc
{
    #region Test-only encryptor ([MS-OFFCRYPTO])

    /// <summary>Agile encryption: returns the (EncryptionInfo, EncryptedPackage) streams.</summary>
    public static (byte[] Info, byte[] Package) EncryptAgile(byte[] plain, string password, string hash, int keyBits)
    {
        const int spin = 100000;
        int hashSize = OoxmlDecryptor.Hash(hash, Array.Empty<byte>()).Length;
        var keySalt = RandomNumberGenerator.GetBytes(16);
        var pwSalt = RandomNumberGenerator.GetBytes(16);
        var key = RandomNumberGenerator.GetBytes(keyBits / 8);
        var p = new OoxmlDecryptor.KeyParams(16, 16, keyBits, hashSize, "AES", "ChainingModeCBC", hash, pwSalt);
        var keyData = p with { Salt = keySalt };

        // the package: an 8-byte size, then 4096-byte segments, each AES-CBC with IV = H(keySalt + segment index)
        var package = new MemoryStream();
        var size = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(size, (ulong)plain.Length);
        package.Write(size);
        for (uint i = 0; i * 4096L < plain.Length; i++)
        {
            var chunk = Pad(plain.AsSpan((int)(i * 4096), Math.Min(4096, plain.Length - (int)(i * 4096))).ToArray(), 16);
            var iv = OoxmlDecryptor.Fit(OoxmlDecryptor.Hash(hash, OoxmlDecryptor.Concat(keySalt, OoxmlDecryptor.LittleEndian(i))), 16, 0x36);
            package.Write(OoxmlDecryptor.AesCbc(key, iv, chunk, decrypt: false));
        }
        var packageBytes = package.ToArray();

        // password key encryptor
        var pwHash = OoxmlDecryptor.AgilePasswordHash(hash, pwSalt, password, spin);
        var pwIv = OoxmlDecryptor.Fit(pwSalt, 16, 0x36);
        var verifierInput = RandomNumberGenerator.GetBytes(16);
        var encVerifierInput = OoxmlDecryptor.AesCbc(OoxmlDecryptor.AgileKey(p, pwHash, OoxmlDecryptor.BlockVerifierInput), pwIv, verifierInput, false);
        var encVerifierHash = OoxmlDecryptor.AesCbc(OoxmlDecryptor.AgileKey(p, pwHash, OoxmlDecryptor.BlockVerifierHash), pwIv,
            Pad(OoxmlDecryptor.Hash(hash, verifierInput), 16), false);
        var encKey = OoxmlDecryptor.AesCbc(OoxmlDecryptor.AgileKey(p, pwHash, OoxmlDecryptor.BlockKeyValue), pwIv, Pad(key, 16), false);

        // data integrity (HMAC of the EncryptedPackage stream), as the specification describes; the reader doesn't need it
        var hmacKey = RandomNumberGenerator.GetBytes(hashSize);
        byte[] blockHmacKey = { 0x5F, 0xB2, 0xAD, 0x01, 0x0C, 0xB9, 0xE1, 0xF6 }, blockHmacValue = { 0xA0, 0x67, 0x7F, 0x02, 0xB2, 0x2C, 0x84, 0x33 };
        byte[] Iv(byte[] block) => OoxmlDecryptor.Fit(OoxmlDecryptor.Hash(hash, OoxmlDecryptor.Concat(keySalt, block)), 16, 0x36);
        byte[] hmac = hash.ToUpperInvariant() switch
        {
            "SHA1" => HMACSHA1.HashData(hmacKey, packageBytes),
            "SHA256" => HMACSHA256.HashData(hmacKey, packageBytes),
            "SHA384" => HMACSHA384.HashData(hmacKey, packageBytes),
            _ => HMACSHA512.HashData(hmacKey, packageBytes),
        };
        var encHmacKey = OoxmlDecryptor.AesCbc(key, Iv(blockHmacKey), Pad(hmacKey, 16), false);
        var encHmacValue = OoxmlDecryptor.AesCbc(key, Iv(blockHmacValue), Pad(hmac, 16), false);

        string B(byte[] b) => Convert.ToBase64String(b);
        string Attrs(OoxmlDecryptor.KeyParams k) =>
            $"saltSize=\"16\" blockSize=\"16\" keyBits=\"{k.KeyBits}\" hashSize=\"{k.HashSize}\" cipherAlgorithm=\"AES\" cipherChaining=\"ChainingModeCBC\" hashAlgorithm=\"{k.Hash}\" saltValue=\"{B(k.Salt)}\"";
        var xml = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\r\n" +
                  "<encryption xmlns=\"http://schemas.microsoft.com/office/2006/encryption\" xmlns:p=\"http://schemas.microsoft.com/office/2006/keyEncryptor/password\">" +
                  $"<keyData {Attrs(keyData)}/>" +
                  $"<dataIntegrity encryptedHmacKey=\"{B(encHmacKey)}\" encryptedHmacValue=\"{B(encHmacValue)}\"/>" +
                  "<keyEncryptors><keyEncryptor uri=\"http://schemas.microsoft.com/office/2006/keyEncryptor/password\">" +
                  $"<p:encryptedKey spinCount=\"{spin}\" {Attrs(p)} encryptedVerifierHashInput=\"{B(encVerifierInput)}\" " +
                  $"encryptedVerifierHashValue=\"{B(encVerifierHash)}\" encryptedKeyValue=\"{B(encKey)}\"/>" +
                  "</keyEncryptor></keyEncryptors></encryption>";
        var info = new MemoryStream();
        info.Write(new byte[] { 4, 0, 4, 0, 0x40, 0, 0, 0 });
        info.Write(Encoding.UTF8.GetBytes(xml));
        return (info.ToArray(), packageBytes);
    }

    /// <summary>Standard encryption (AES-128, SHA-1, EncryptionInfo version 3.2).</summary>
    public static (byte[] Info, byte[] Package) EncryptStandard(byte[] plain, string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var key = OoxmlDecryptor.StandardKey(salt, password, 128);
        var verifier = RandomNumberGenerator.GetBytes(16);
        var encVerifier = OoxmlDecryptor.AesEcb(key, verifier, false);
        var encVerifierHash = OoxmlDecryptor.AesEcb(key, Pad(SHA1.HashData(verifier), 16), false);

        var csp = Encoding.Unicode.GetBytes("OpenPage test provider\0");
        var header = new MemoryStream();
        void U32(MemoryStream m, uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); m.Write(b); }
        U32(header, 0x24); // flags: fCryptoAPI | fAES
        U32(header, 0);    // size extra
        U32(header, 0x660E); // AES-128
        U32(header, 0x8004); // SHA-1
        U32(header, 128);
        U32(header, 0x18); // AES provider type
        U32(header, 0);
        U32(header, 0);
        header.Write(csp);
        var info = new MemoryStream();
        info.Write(new byte[] { 3, 0, 2, 0 });
        U32(info, 0x24);
        U32(info, (uint)header.Length);
        info.Write(header.ToArray());
        U32(info, 16);
        info.Write(salt);
        info.Write(encVerifier);
        U32(info, 20);
        info.Write(encVerifierHash);

        var package = new MemoryStream();
        var size = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(size, (ulong)plain.Length);
        package.Write(size);
        package.Write(OoxmlDecryptor.AesEcb(key, Pad(plain, 16), false));
        return (info.ToArray(), package.ToArray());
    }

    private static byte[] Pad(byte[] data, int block)
    {
        if (data.Length % block == 0) return data;
        var r = new byte[(data.Length / block + 1) * block];
        data.CopyTo(r, 0);
        return r;
    }

    #endregion

    #region Test-only compound file writer ([MS-CFB])

    /// <summary>A compound file with the two streams at the root. shift 9: version 3 (512-byte sectors), 12: version 4.
    /// Streams under 4096 bytes go to the mini stream, as the specification requires.</summary>
    public static byte[] CompoundFile((byte[] Info, byte[] Package) streams, int shift)
    {
        const uint End = 0xFFFFFFFE, Free = 0xFFFFFFFF, FatSect = 0xFFFFFFFD, NoStream = 0xFFFFFFFF;
        int sector = 1 << shift, perFat = sector / 4;
        var named = new[] { ("EncryptionInfo", streams.Info), ("EncryptedPackage", streams.Package) };

        // mini stream: small streams in 64-byte mini sectors
        var mini = new MemoryStream();
        var miniFat = new List<uint>();
        var starts = new uint[named.Length];
        for (int i = 0; i < named.Length; i++)
        {
            var data = named[i].Item2;
            if (data.Length >= 4096) continue;
            starts[i] = (uint)miniFat.Count;
            int count = (data.Length + 63) / 64;
            for (int k = 0; k < count; k++) miniFat.Add(k == count - 1 ? End : (uint)(miniFat.Count + 1));
            mini.Write(data);
            mini.Write(new byte[count * 64 - data.Length]);
        }
        int Sectors(long bytes) => (int)((bytes + sector - 1) / sector);
        int dirSectors = Sectors((named.Length + 1) * 128L);
        int miniFatSectors = Sectors(miniFat.Count * 4L);
        int miniSectors = Sectors(mini.Length);
        var bigSectors = named.Select(n => n.Item2.Length >= 4096 ? Sectors(n.Item2.Length) : 0).ToArray();
        int dataSectors = dirSectors + miniFatSectors + miniSectors + bigSectors.Sum();
        int fatSectors = 1;
        while (fatSectors * perFat < dataSectors + fatSectors) fatSectors++;
        if (fatSectors > 109) throw new InvalidOperationException("Test file too large for the header DIFAT.");

        var fat = Enumerable.Repeat(Free, fatSectors * perFat).ToArray();
        int next = 0;
        uint Chain(int count)
        {
            if (count == 0) return End;
            var first = (uint)next;
            for (int k = 0; k < count; k++, next++) fat[next] = k == count - 1 ? End : (uint)(next + 1);
            return first;
        }
        for (int k = 0; k < fatSectors; k++) fat[next++] = FatSect;
        uint dirStart = Chain(dirSectors), miniFatStart = Chain(miniFatSectors), miniStart = Chain(miniSectors);
        var bigStarts = bigSectors.Select(Chain).ToArray();

        var file = new MemoryStream();
        var header = new byte[sector];
        new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 }.CopyTo(header, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(0x18), 0x3E);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(0x1A), (ushort)(shift == 9 ? 3 : 4));
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(0x1C), 0xFFFE);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(0x1E), (ushort)shift);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(0x20), 6);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x28), shift == 9 ? 0 : (uint)dirSectors);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x2C), (uint)fatSectors);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x30), dirStart);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x38), 4096);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x3C), miniFatSectors == 0 ? End : miniFatStart);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x40), (uint)miniFatSectors);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x44), End);
        for (int k = 0; k < 109; k++) BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x4C + k * 4), k < fatSectors ? (uint)k : Free);
        file.Write(header);
        var fatBytes = new byte[fat.Length * 4];
        for (int k = 0; k < fat.Length; k++) BinaryPrimitives.WriteUInt32LittleEndian(fatBytes.AsSpan(k * 4), fat[k]);
        file.Write(fatBytes);

        // directory: root, then the streams as a chain of right siblings
        var dir = new byte[dirSectors * sector];
        void Entry(int index, string name, byte type, uint right, uint child, uint start, long size)
        {
            var e = dir.AsSpan(index * 128, 128);
            var n = Encoding.Unicode.GetBytes(name + "\0");
            n.CopyTo(e);
            BinaryPrimitives.WriteUInt16LittleEndian(e[0x40..], (ushort)n.Length);
            e[0x42] = type;
            e[0x43] = 1; // black
            BinaryPrimitives.WriteUInt32LittleEndian(e[0x44..], NoStream);
            BinaryPrimitives.WriteUInt32LittleEndian(e[0x48..], right);
            BinaryPrimitives.WriteUInt32LittleEndian(e[0x4C..], child);
            BinaryPrimitives.WriteUInt32LittleEndian(e[0x74..], start);
            BinaryPrimitives.WriteUInt64LittleEndian(e[0x78..], (ulong)size);
        }
        for (int k = named.Length + 1; k < dir.Length / 128; k++)
        {
            var e = dir.AsSpan(k * 128, 128);
            BinaryPrimitives.WriteUInt32LittleEndian(e[0x44..], NoStream);
            BinaryPrimitives.WriteUInt32LittleEndian(e[0x48..], NoStream);
            BinaryPrimitives.WriteUInt32LittleEndian(e[0x4C..], NoStream);
        }
        Entry(0, "Root Entry", 5, NoStream, 1, mini.Length == 0 ? End : miniStart, mini.Length);
        for (int i = 0; i < named.Length; i++)
        {
            var data = named[i].Item2;
            Entry(i + 1, named[i].Item1, 2, i + 1 < named.Length ? (uint)(i + 2) : NoStream, NoStream,
                  data.Length >= 4096 ? bigStarts[i] : starts[i], data.Length);
        }
        file.Write(dir);
        var mf = new byte[miniFatSectors * sector];
        for (int k = 0; k < mf.Length / 4; k++) BinaryPrimitives.WriteUInt32LittleEndian(mf.AsSpan(k * 4), k < miniFat.Count ? miniFat[k] : Free);
        file.Write(mf);
        var ministream = new byte[miniSectors * sector];
        mini.ToArray().CopyTo(ministream, 0);
        file.Write(ministream);
        for (int i = 0; i < named.Length; i++)
        {
            if (bigSectors[i] == 0) continue;
            var block = new byte[bigSectors[i] * sector];
            named[i].Item2.CopyTo(block, 0);
            file.Write(block);
        }
        return file.ToArray();
    }

    #endregion
}
