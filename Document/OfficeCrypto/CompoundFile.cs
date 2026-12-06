using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace OpenPage.Document.OfficeCrypto;

/*
 * A minimal, read-only reader of the Compound File Binary format (the public [MS-CFB] specification): the container an
 * encrypted .docx is stored in (streams "EncryptionInfo" and "EncryptedPackage", OoxmlDecryptor.cs).
 *  - header (512 bytes): signature D0 CF 11 E0 A1 B1 1A E1, version 3 (512-byte sectors) or 4 (4096-byte sectors),
 *    first directory / mini FAT / DIFAT sectors and the first 109 DIFAT entries;
 *  - FAT from the DIFAT (header entries, then the DIFAT sector chain), mini FAT (64-byte mini sectors), directory
 *    (128-byte entries in a red-black tree per storage; only the sibling links are followed, colours are ignored);
 *  - a stream smaller than the mini stream cutoff (4096) lives in the mini stream (the root entry's stream).
 * Every chain walk is bounded by the number of sectors really in the file and stops at a sector seen before (a cycle);
 * a FAT sector listed twice and a mini stream cutoff other than 4096 are refused. So a damaged or hostile file ends in
 * InvalidDataException, not a hang or gigabytes of memory.
 */
public sealed class CompoundFile
{
    private const uint EndOfChain = 0xFFFFFFFE, FreeSect = 0xFFFFFFFF, MaxRegSect = 0xFFFFFFFA, NoStream = 0xFFFFFFFF;
    private static readonly byte[] Signature = { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 };

    private sealed class Entry
    {
        public string Name;
        public byte Type; // 1 storage, 2 stream, 5 root
        public uint Left, Right, Child, Start;
        public long Size;
    }

    private readonly byte[] _data;
    private readonly int _sectorSize, _miniSectorSize;
    private readonly uint _miniCutoff;
    private readonly uint[] _fat;
    private readonly uint[] _miniFat;
    private readonly long _fileSectors; // sectors after the header that are really in the file (the last one may be short)
    private readonly List<Entry> _entries = new();
    private byte[] _miniStream;

    /// <summary>True when the bytes start with the compound file signature (an encrypted Office file, or a legacy .doc).</summary>
    public static bool IsCompoundFile(ReadOnlySpan<byte> bytes) => bytes.Length >= 512 && bytes[..8].SequenceEqual(Signature);

    public CompoundFile(byte[] data)
    {
        _data = data ?? throw new ArgumentNullException(nameof(data));
        if (!IsCompoundFile(data)) throw new InvalidDataException("The file isn't a compound file.");
        var h = data.AsSpan(0, 512);
        if (BinaryPrimitives.ReadUInt16LittleEndian(h[0x1C..]) != 0xFFFE) throw new InvalidDataException("The compound file has an unknown byte order.");
        int shift = BinaryPrimitives.ReadUInt16LittleEndian(h[0x1E..]);
        if (shift != 9 && shift != 12) throw new InvalidDataException("The compound file has an unsupported sector size.");
        _sectorSize = 1 << shift;
        int miniShift = BinaryPrimitives.ReadUInt16LittleEndian(h[0x20..]);
        if (miniShift != 6) throw new InvalidDataException("The compound file has an unsupported mini sector size.");
        _miniSectorSize = 1 << miniShift;
        uint fatSectors = BinaryPrimitives.ReadUInt32LittleEndian(h[0x2C..]);
        uint firstDir = BinaryPrimitives.ReadUInt32LittleEndian(h[0x30..]);
        _miniCutoff = BinaryPrimitives.ReadUInt32LittleEndian(h[0x38..]);
        if (_miniCutoff == 0) _miniCutoff = 4096;
        if (_miniCutoff != 4096) throw new InvalidDataException("The compound file header is damaged (mini stream cutoff)."); // [MS-CFB] 2.2: must be 4096
        uint firstMiniFat = BinaryPrimitives.ReadUInt32LittleEndian(h[0x3C..]);
        uint firstDifat = BinaryPrimitives.ReadUInt32LittleEndian(h[0x44..]);
        uint difatSectors = BinaryPrimitives.ReadUInt32LittleEndian(h[0x48..]);

        long maxSectors = Math.Max(0, (data.Length - (long)_sectorSize + _sectorSize - 1) / _sectorSize);
        _fileSectors = maxSectors;
        if (fatSectors > maxSectors || difatSectors > maxSectors) throw new InvalidDataException("The compound file header is damaged.");

        // DIFAT: the FAT's own sector numbers
        var fatSectorList = new List<uint>();
        for (int i = 0; i < 109 && fatSectorList.Count < fatSectors; i++)
        {
            var s = BinaryPrimitives.ReadUInt32LittleEndian(h[(0x4C + i * 4)..]);
            if (s <= MaxRegSect) fatSectorList.Add(s);
        }
        var difat = firstDifat;
        int perDifat = _sectorSize / 4 - 1;
        for (uint n = 0; difat <= MaxRegSect && fatSectorList.Count < fatSectors; n++)
        {
            if (n > difatSectors) throw new InvalidDataException("The compound file's DIFAT is damaged.");
            var sec = Sector(difat);
            for (int i = 0; i < perDifat && fatSectorList.Count < fatSectors; i++)
            {
                var s = BinaryPrimitives.ReadUInt32LittleEndian(sec[(i * 4)..]);
                if (s <= MaxRegSect) fatSectorList.Add(s);
            }
            difat = BinaryPrimitives.ReadUInt32LittleEndian(sec[(perDifat * 4)..]);
        }
        // each FAT sector once, and inside the file: a FAT sector listed many times would make a FAT far larger than the file
        if (fatSectorList.Distinct().Count() != fatSectorList.Count) throw new InvalidDataException("The compound file's FAT lists a sector twice.");
        if (fatSectorList.Any(x => x >= maxSectors)) throw new InvalidDataException("The compound file refers to a sector outside the file.");
        _fat = new uint[fatSectorList.Count * (_sectorSize / 4)];
        for (int f = 0; f < fatSectorList.Count; f++)
        {
            var sec = Sector(fatSectorList[f]);
            for (int i = 0; i < _sectorSize / 4; i++) _fat[f * (_sectorSize / 4) + i] = BinaryPrimitives.ReadUInt32LittleEndian(sec[(i * 4)..]);
        }

        // directory
        var dir = ReadChain(firstDir, -1);
        for (int off = 0; off + 128 <= dir.Length; off += 128)
        {
            var e = dir.AsSpan(off, 128);
            int nameLen = BinaryPrimitives.ReadUInt16LittleEndian(e[0x40..]);
            nameLen = Math.Clamp(nameLen, 0, 64);
            var name = nameLen >= 2 ? Encoding.Unicode.GetString(e[..(nameLen - 2)]) : "";
            long size = (long)BinaryPrimitives.ReadUInt64LittleEndian(e[0x78..]);
            if (_sectorSize == 512) size &= 0xFFFFFFFF; // version 3: the high half may hold garbage
            _entries.Add(new Entry
            {
                Name = name,
                Type = e[0x42],
                Left = BinaryPrimitives.ReadUInt32LittleEndian(e[0x44..]),
                Right = BinaryPrimitives.ReadUInt32LittleEndian(e[0x48..]),
                Child = BinaryPrimitives.ReadUInt32LittleEndian(e[0x4C..]),
                Start = BinaryPrimitives.ReadUInt32LittleEndian(e[0x74..]),
                Size = size,
            });
        }
        if (_entries.Count == 0 || _entries[0].Type != 5) throw new InvalidDataException("The compound file has no root entry.");

        // mini FAT and the mini stream (the root entry's stream)
        var miniFatBytes = firstMiniFat <= MaxRegSect ? ReadChain(firstMiniFat, -1) : Array.Empty<byte>();
        _miniFat = new uint[miniFatBytes.Length / 4];
        for (int i = 0; i < _miniFat.Length; i++) _miniFat[i] = BinaryPrimitives.ReadUInt32LittleEndian(miniFatBytes.AsSpan(i * 4));
    }

    /// <summary>The names of the streams and storages directly in the root storage.</summary>
    public IReadOnlyList<string> RootNames => Children(_entries[0]).Select(e => e.Name).ToList();

    /// <summary>True when the root storage has a stream of this name (case-insensitive, as in the specification).</summary>
    public bool HasStream(string name) => Find(name) is { Type: 2 };

    /// <summary>A stream of the root storage ("EncryptionInfo"), or a nested one ("storage/stream"). Null when missing.</summary>
    public byte[] ReadStream(string path)
    {
        var e = Find(path);
        if (e == null || e.Type != 2) return null;
        if (e.Size > _data.Length && e.Size >= _miniCutoff) throw new InvalidDataException($"The stream \"{e.Name}\" is damaged.");
        if (e.Size < _miniCutoff)
        {
            _miniStream ??= ReadChain(_entries[0].Start, _entries[0].Size);
            return ReadMiniChain(e.Start, e.Size);
        }
        return ReadChain(e.Start, e.Size);
    }

    private Entry Find(string path)
    {
        var node = _entries[0];
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            node = Children(node).FirstOrDefault(c => string.Equals(c.Name, part, StringComparison.OrdinalIgnoreCase));
            if (node == null) return null;
        }
        return node;
    }

    /// <summary>The entries of a storage: its child and everything reachable through left / right sibling links.</summary>
    private IEnumerable<Entry> Children(Entry storage)
    {
        var result = new List<Entry>();
        var seen = new HashSet<uint>();
        var stack = new Stack<uint>();
        if (storage.Child != NoStream) stack.Push(storage.Child);
        while (stack.Count > 0)
        {
            var id = stack.Pop();
            if (id >= _entries.Count || !seen.Add(id)) continue;
            var e = _entries[(int)id];
            result.Add(e);
            if (e.Left != NoStream) stack.Push(e.Left);
            if (e.Right != NoStream) stack.Push(e.Right);
        }
        return result;
    }

    private ReadOnlySpan<byte> Sector(uint n)
    {
        long off = (n + 1L) * _sectorSize;
        if (n > MaxRegSect || off + _sectorSize > _data.Length)
        {
            // the last sector of a file may be cut short; anything else is damage
            if (n <= MaxRegSect && off < _data.Length)
            {
                var padded = new byte[_sectorSize];
                Array.Copy(_data, off, padded, 0, _data.Length - off);
                return padded;
            }
            throw new InvalidDataException("The compound file refers to a sector outside the file.");
        }
        return _data.AsSpan((int)off, _sectorSize);
    }

    /// <summary>A FAT chain's bytes (size -1: the whole chain).</summary>
    private byte[] ReadChain(uint start, long size)
    {
        using var ms = new MemoryStream();
        var s = start;
        // a chain can't be longer than the sectors in the file, and can't visit a sector twice (a cycle)
        long limit = Math.Min(_fat.Length, _fileSectors);
        var seen = new System.Collections.BitArray((int)Math.Max(1, limit));
        while (s <= MaxRegSect && (size < 0 || ms.Length < size))
        {
            if (s >= limit || seen[(int)s]) throw new InvalidDataException("The compound file's sector chain is damaged.");
            seen[(int)s] = true;
            var sec = Sector(s);
            ms.Write(sec);
            s = _fat[s];
        }
        var bytes = ms.ToArray();
        if (size >= 0)
        {
            if (bytes.Length < size) throw new InvalidDataException("A stream of the compound file is shorter than it says.");
            Array.Resize(ref bytes, (int)size);
        }
        return bytes;
    }

    private byte[] ReadMiniChain(uint start, long size)
    {
        if (size < 0 || size > _miniCutoff || size > (long)_miniFat.Length * _miniSectorSize) throw new InvalidDataException("The compound file's mini stream is damaged.");
        var result = new byte[size];
        long pos = 0;
        var s = start;
        var seen = new System.Collections.BitArray(Math.Max(1, _miniFat.Length));
        while (pos < size)
        {
            if (s > MaxRegSect || s >= _miniFat.Length || seen[(int)s]) throw new InvalidDataException("The compound file's mini stream is damaged.");
            seen[(int)s] = true;
            long off = (long)s * _miniSectorSize;
            if (off + _miniSectorSize > _miniStream.Length && off + Math.Min(_miniSectorSize, size - pos) > _miniStream.Length)
                throw new InvalidDataException("The compound file's mini stream is damaged.");
            int n = (int)Math.Min(_miniSectorSize, size - pos);
            Array.Copy(_miniStream, off, result, pos, n);
            pos += n;
            s = _miniFat[s];
        }
        return result;
    }
}
