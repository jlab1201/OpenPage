using System.IO;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using PdfSharp.Pdf;

namespace OpenPage.Document.Pdf;

/// <summary>A PDF broke one of the safety limits (PdfLimits): refused with a friendly message instead of freezing or crashing.
/// An IOException (like DocxLimitException), so the open-error paths report its message.</summary>
public sealed class PdfLimitException : IOException
{
    public const string FriendlyMessage = "This PDF is too large or appears to be malformed and can't be opened safely.";
    public PdfLimitException(string detail = null, Exception inner = null) : base(FriendlyMessage, inner)
    {
        Detail = detail;
        if (detail != null) System.Diagnostics.Trace.WriteLine("PdfLimits: " + detail);
    }
    public string Detail { get; }
}

/*
 * Safety limits for PDFs (the counterpart of DocxLimits.cs), checked where PDFs enter (PdfReader.Analyze, PdfEditSession):
 *  - the file size (MaxFileBytes; the file is read into memory);
 *  - decompression bombs: before PdfPig / PDFsharp see the file, every "stream" in the raw bytes that starts with a zlib
 *    header is inflated into nothing through a counting loop (a second Flate stage too, for [/FlateDecode /FlateDecode]):
 *    one stream may not decode to more than MaxStreamBytes, all of them together to more than MaxTotalBytes (or 50 times
 *    the file, whichever is larger). A stream whose /Filter chain starts with ASCII stages ([/ASCII85Decode /FlateDecode],
 *    [/ASCIIHexDecode /FlateDecode] ...) is decoded through those stages first (bounded) and its Flate stages measured
 *    the same way (MeasureChain). Encrypted streams don't look like zlib / ASCII data and are skipped here; PdfTextScanner's
 *    own reads go through Unfiltered (bounded, after decryption), which refuses a chain it can't measure that has a
 *    Flate / LZW stage after the first one;
 *  - deep nesting: parsing runs on a thread with a big stack (RunWithLargeStack), so a hostile nesting depth can't end the
 *    process with a StackOverflowException (which .NET can't catch).
 */
public static class PdfLimits
{
    public const long MaxFileBytes = 1L << 30;              // the file itself
    public const long MaxStreamBytes = 512L << 20;          // one decoded stream
    public const long MaxTotalBytes = 2L << 30;             // all decoded streams (or 50 x the file size when larger)
    public const int MaxTotalRatio = 50;
    public const long MaxContentBytes = 256L << 20;         // a page's content streams (PdfTextScanner)
    public const long MaxFontFileBytes = 64L << 20;         // an embedded font read for its names
    public const long MaxCMapBytes = 16L << 20;             // an embedded CMap
    public const int StackBytes = 256 << 20;                // the parsing thread's stack

    /// <summary>Throws PdfLimitException when a file of this size may not be opened.</summary>
    public static void CheckFileSize(long length)
    {
        if (length > MaxFileBytes) throw new PdfLimitException($"file too large: {length} bytes");
    }

    /// <summary>Reads a PDF into memory (FileShare.ReadWrite: not kept open), refusing files over MaxFileBytes before reading.</summary>
    public static byte[] ReadFile(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        CheckFileSize(fs.Length);
        using var ms = new MemoryStream();
        fs.CopyTo(ms);
        return ms.ToArray();
    }

    private static readonly ConditionalWeakTable<byte[], object> Validated = new();

    /// <summary>Throws PdfLimitException when the file is too large or a stream decodes to too much (see above). Each byte
    /// array is scanned once (password retries don't scan again).</summary>
    public static void Validate(byte[] bytes)
    {
        if (bytes == null) return;
        CheckFileSize(bytes.LongLength);
        if (Validated.TryGetValue(bytes, out _)) return;
        ScanStreams(bytes, MaxStreamBytes, Math.Max(MaxTotalBytes, bytes.LongLength * MaxTotalRatio));
        Validated.AddOrUpdate(bytes, null);
    }

    /// <summary>The scan of Validate with explicit limits (self-tests use small ones).</summary>
    internal static void ScanStreams(byte[] bytes, long maxStream, long maxTotal)
    {
        long total = 0;
        var buffer = new byte[1 << 16];
        ReadOnlySpan<byte> keyword = "stream"u8;
        var span = bytes.AsSpan();
        int at = 0;
        while (true)
        {
            int i = span[at..].IndexOf(keyword);
            if (i < 0) break;
            i += at;
            at = i + keyword.Length;
            if (i >= 3 && span[(i - 3)..i].SequenceEqual("end"u8)) continue; // endstream
            int data = at;
            if (data < span.Length && span[data] == '\r') data++;
            if (data < span.Length && span[data] == '\n') data++;
            if (data == at || data + 2 > span.Length) continue;
            if (!ZlibHeader(span[data], span[data + 1]))
            {
                // a chain that starts with ASCII stages ([/ASCII85Decode /FlateDecode] ...): decode those, then measure
                var names = RawFilterNames(span, i);
                if (names.Count < 2 || !IsAscii(names[0]) || !names.Any(IsExpanding)) continue;
                int end = span[data..].IndexOf("endstream"u8);
                int length = end < 0 ? span.Length - data : end;
                total += MeasureChain(names, bytes, data, length, maxStream, strict: false);
                if (total > maxTotal) throw new PdfLimitException($"the streams decode to more than {maxTotal} bytes");
                continue;
            }
            long n = InflatedLength(bytes, data, bytes.Length - data, maxStream, buffer, out var head, out var headLength);
            if (n > maxStream) throw new PdfLimitException($"a stream at byte {i} decodes to more than {maxStream} bytes");
            total += n;
            // a second Flate stage ([/FlateDecode /FlateDecode]): measured too when the first one is small
            if (head != null && headLength >= 2 && ZlibHeader(head[0], head[1]))
            {
                long n2 = InflatedLength(head, 0, headLength, maxStream, buffer, out _, out _);
                if (n2 > maxStream) throw new PdfLimitException($"a stream at byte {i} decodes (twice) to more than {maxStream} bytes");
                total += n2;
            }
            if (total > maxTotal) throw new PdfLimitException($"the streams decode to more than {maxTotal} bytes");
        }
    }

    private static bool ZlibHeader(byte cmf, byte flg) => (cmf & 0x0F) == 8 && (cmf >> 4) <= 7 && ((cmf << 8) | flg) % 31 == 0 && (flg & 0x20) == 0;

    private const int HeadKeep = 32 << 20; // first-stage output kept for the second-stage check

    /// <summary>How many bytes the zlib data at offset inflates to, counting up to limit + 1 (stops there). Damaged data
    /// counts what came out before the error. head: the output itself when it is at most HeadKeep bytes.</summary>
    private static long InflatedLength(byte[] src, int offset, int count, long limit, byte[] buffer, out byte[] head, out int headLength,
                                       bool keepAny = false)
    {
        long n = 0;
        MemoryStream keep = new();
        try
        {
            using var z = new ZLibStream(new MemoryStream(src, offset, count, false), CompressionMode.Decompress);
            int r;
            while ((r = z.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (n == 0 && !keepAny && (r < 2 || !ZlibHeader(buffer[0], buffer[1]))) keep = null; // only zlib output is kept
                n += r;
                if (keep != null)
                {
                    if (n <= HeadKeep) keep.Write(buffer, 0, r);
                    else keep = null;
                }
                if (n > limit) break;
            }
        }
        catch (InvalidDataException) { }
        catch (IOException) { }
        head = keep?.GetBuffer();
        headLength = keep != null ? (int)keep.Length : 0;
        return n;
    }

    /// <summary>
    /// A PDFsharp stream's decoded bytes (its UnfilteredValue, null when it has no stream), or PdfLimitException when they
    /// would be more than max bytes. A Flate first (and second) stage is measured through a counting inflater before PDFsharp
    /// decodes the stream, since UnfilteredValue has no limit. Decoding errors are PDFsharp's, as before.
    /// </summary>
    public static byte[] Unfiltered(PdfDictionary d, long max)
    {
        var stream = d?.Stream;
        if (stream == null) return null;
        var raw = stream.Value ?? Array.Empty<byte>();
        var filter = ResolveItem(d.Elements["/Filter"]);
        var names = new List<string>();
        if (filter is PdfName single) names.Add(single.Value);
        else if (filter is PdfArray arr)
            foreach (var item in arr.Elements) names.Add((ResolveItem(item) as PdfName)?.Value ?? "?");
        if (names.Count == 0 && raw.LongLength > max) throw new PdfLimitException($"a stream of {raw.LongLength} bytes (limit {max})");
        MeasureChain(names, raw, 0, raw.Length, max, strict: true);
        var result = stream.UnfilteredValue;
        if (result != null && result.LongLength > max) throw new PdfLimitException($"a stream decodes to {result.LongLength} bytes (limit {max})");
        return result;
    }

    private static bool IsAscii(string name) => name is "/ASCIIHexDecode" or "/AHx" or "/ASCII85Decode" or "/A85";
    private static bool IsFlate(string name) => name is "/FlateDecode" or "/Fl";
    private static bool IsLzwLike(string name) => name is "/LZWDecode" or "/LZW" or "/RunLengthDecode" or "/RL";
    private static bool IsExpanding(string name) => IsFlate(name) || IsLzwLike(name);

    /// <summary>
    /// Follows a /Filter chain over raw[offset..offset+count] stage by stage: ASCII stages are decoded (bounded by max), Flate
    /// stages measured through the counting inflater (their output kept for the next stage, up to HeadKeep), LZW / run-length
    /// allowed while their input can't expand past max (about 4096 x). Throws PdfLimitException when a stage decodes to more
    /// than max, and (strict) when a Flate / LZW stage after the first can't be measured (the stage before it is an image
    /// codec, too large to keep, LZW, not zlib data ...). Not strict (the raw scan, which can't tell encrypted data): such
    /// chains are left to the later, strict check. Returns the bytes the Flate stages decode to (for the total).
    /// </summary>
    internal static long MeasureChain(IReadOnlyList<string> names, byte[] raw, int offset, int count, long max, bool strict)
    {
        long total = 0;
        byte[] cur = raw;
        int curOffset = offset, curLength = count;
        bool known = true; // cur holds the previous stage's whole output
        byte[] buffer = null;
        for (int s = 0; s < names.Count; s++)
        {
            var name = names[s];
            bool leading = s == 0;
            if (name is "/Crypt") continue; // an identity crypt filter (the stream is already decrypted here)
            if (IsAscii(name))
            {
                if (!known) continue;
                cur = name is "/ASCIIHexDecode" or "/AHx" ? AsciiHexDecode(cur, curOffset, curLength, max) : Ascii85Decode(cur, curOffset, curLength, max);
                curOffset = 0;
                curLength = cur.Length;
            }
            else if (IsFlate(name))
            {
                if (!known || curLength < 2 || !ZlibHeader(cur[curOffset], cur[curOffset + 1]))
                {
                    if (!leading && strict) throw new PdfLimitException($"a {name} stage after {names[s - 1]} that can't be measured");
                    if (!strict && !leading) return total;
                    known = false; // a leading stage that isn't zlib data: PDFsharp's decoder and the final length check decide
                    continue;
                }
                buffer ??= new byte[1 << 16];
                bool more = s + 1 < names.Count;
                long n = InflatedLength(cur, curOffset, curLength, max, buffer, out var head, out var headLength, keepAny: more);
                if (n > max) throw new PdfLimitException(leading ? $"a stream decodes to more than {max} bytes" : $"a stream decodes (stage {s + 1}, {name}) to more than {max} bytes");
                total += n;
                if (more && head != null) { cur = head; curOffset = 0; curLength = headLength; }
                else known = false;
            }
            else if (IsLzwLike(name))
            {
                if (!known)
                {
                    if (!leading && strict) throw new PdfLimitException($"a {name} stage after {names[s - 1]} that can't be measured");
                    if (!strict) return total;
                    continue;
                }
                // no counting decoder for these: allowed while they can't expand past max (LZW: at most about 4096 x, run-length 128 x)
                if (curLength > max / 4096) throw new PdfLimitException($"an {name} stream of {curLength} bytes (limit {max / 4096})");
                known = false;
            }
            else known = false; // an image codec (DCT, JPX, CCITT, JBIG2) or unknown: its output isn't measured
        }
        return total;
    }

    private static bool PdfWhite(byte b) => b is (byte)' ' or (byte)'\n' or (byte)'\r' or (byte)'\t' or (byte)'\f' or 0;

    /// <summary>ASCIIHexDecode, refusing output over max (it can't be: half the input; checked anyway).</summary>
    internal static byte[] AsciiHexDecode(byte[] src, int offset, int count, long max)
    {
        var ms = new MemoryStream(Math.Min(count / 2 + 1, 1 << 20));
        int hi = -1;
        for (int k = offset; k < offset + count; k++)
        {
            byte b = src[k];
            if (b == '>') break;
            int v = b >= '0' && b <= '9' ? b - '0' : b >= 'a' && b <= 'f' ? b - 'a' + 10 : b >= 'A' && b <= 'F' ? b - 'A' + 10 : -1;
            if (v < 0) { if (PdfWhite(b)) continue; break; } // damaged: what came before
            if (hi < 0) hi = v;
            else { ms.WriteByte((byte)(hi << 4 | v)); hi = -1; }
        }
        if (hi >= 0) ms.WriteByte((byte)(hi << 4));
        if (ms.Length > max) throw new PdfLimitException($"an ASCIIHex stage decodes to more than {max} bytes");
        return ms.ToArray();
    }

    private static readonly byte[] Zero4 = new byte[4];

    /// <summary>ASCII85Decode, refusing output over max ('z' expands one byte to four).</summary>
    internal static byte[] Ascii85Decode(byte[] src, int offset, int count, long max)
    {
        var ms = new MemoryStream(Math.Min(count, 1 << 20));
        int k = offset, end = offset + count;
        while (k < end && PdfWhite(src[k])) k++;
        if (k + 1 < end && src[k] == '<' && src[k + 1] == '~') k += 2;
        uint value = 0;
        int n = 0;
        for (; k < end; k++)
        {
            byte b = src[k];
            if (b == '~') break;
            if (PdfWhite(b)) continue;
            if (b == 'z' && n == 0) { ms.Write(Zero4, 0, 4); }
            else if (b >= '!' && b <= 'u')
            {
                value = value * 85 + (uint)(b - '!');
                if (++n == 5)
                {
                    ms.WriteByte((byte)(value >> 24)); ms.WriteByte((byte)(value >> 16)); ms.WriteByte((byte)(value >> 8)); ms.WriteByte((byte)value);
                    value = 0;
                    n = 0;
                }
            }
            else break; // damaged: what came before
            if (ms.Length > max) throw new PdfLimitException($"an ASCII85 stage decodes to more than {max} bytes");
        }
        if (n > 1)
        {
            for (int pad = n; pad < 5; pad++) value = value * 85 + 84;
            for (int j = 0; j < n - 1; j++) ms.WriteByte((byte)(value >> (24 - 8 * j)));
        }
        if (ms.Length > max) throw new PdfLimitException($"an ASCII85 stage decodes to more than {max} bytes");
        return ms.ToArray();
    }

    /// <summary>The /Filter names of the stream dictionary that ends at the "stream" keyword at streamAt, read from the raw
    /// bytes (the last /Filter after the object's "obj"); empty when there is none or it isn't a direct name / array.</summary>
    private static List<string> RawFilterNames(ReadOnlySpan<byte> span, int streamAt)
    {
        var names = new List<string>();
        int from = Math.Max(0, streamAt - 65536);
        var window = span[from..streamAt];
        int obj = window.LastIndexOf("obj"u8);
        int at = window.LastIndexOf("/Filter"u8);
        if (at < 0 || at < obj) return names;
        int k = at + "/Filter".Length;
        if (k < window.Length && !PdfWhite(window[k]) && window[k] != '/' && window[k] != '[') return names; // e.g. /FilterX
        while (k < window.Length && PdfWhite(window[k])) k++;
        bool array = k < window.Length && window[k] == '[';
        if (array) k++;
        while (k < window.Length)
        {
            while (k < window.Length && PdfWhite(window[k])) k++;
            if (k >= window.Length || window[k] != '/') break;
            int start = k++;
            while (k < window.Length && !PdfWhite(window[k]) && window[k] is not ((byte)'/' or (byte)'[' or (byte)']' or (byte)'<' or (byte)'>' or (byte)'(' or (byte)')'))
                k++;
            names.Add(System.Text.Encoding.ASCII.GetString(window[start..k]));
            if (!array) break;
        }
        return names;
    }

    private static PdfSharp.Pdf.PdfItem ResolveItem(PdfSharp.Pdf.PdfItem item) => item is PdfSharp.Pdf.Advanced.PdfReference r ? r.Value : item;

    /// <summary>
    /// Runs work on a new thread with a large stack (StackBytes) and waits for it, rethrowing its exception as is. PDF parsing
    /// (PdfPig, PDFsharp, the analysis) recurses over nested arrays, dictionaries and forms; a hostile depth then can't
    /// overflow the small default stack (a StackOverflowException ends the process).
    /// </summary>
    public static T RunWithLargeStack<T>(Func<T> work, string name = "OpenPage PDF parse")
    {
        T result = default;
        ExceptionDispatchInfo error = null;
        var thread = new Thread(() =>
        {
            try { result = work(); }
            catch (Exception ex) { error = ExceptionDispatchInfo.Capture(ex); }
        }, StackBytes) { IsBackground = true, Name = name };
        thread.Start();
        thread.Join();
        error?.Throw();
        return result;
    }
}
