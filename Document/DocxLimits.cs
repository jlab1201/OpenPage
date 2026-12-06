using System.IO;
using System.IO.Compression;
using System.Xml;
using System.Windows.Media.Imaging;

namespace OpenPage.Document;

/// <summary>
/// Safety limits for opening a .docx (zip bomb, huge entry counts, absurd XML nesting, giant bitmaps), so a hostile or
/// corrupt file is refused with a friendly message instead of freezing or crashing the app. Used by DocxReader.Load.
/// </summary>
public sealed class DocxLimitException : IOException
{
    public const string FriendlyMessage = "This file is too large or appears to be malformed and can't be opened safely.";
    public DocxLimitException(string detail = null, Exception inner = null) : base(FriendlyMessage, inner)
    {
        if (detail != null) System.Diagnostics.Trace.WriteLine("DocxLimits: " + detail);
    }
}

public static class DocxLimits
{
    public const long MaxFileBytes = 1L << 30;              // the file itself (it is read into memory)
    public const int MaxEntries = 10_000;                   // zip entries
    public const long MaxPartBytes = 200L << 20;            // uncompressed bytes of one entry
    public const long MaxTotalBytes = 1L << 30;             // uncompressed bytes of all entries
    public const long RatioMinBytes = 10L << 20;            // parts above this are checked against MaxRatio
    public const int MaxRatio = 100;                        // uncompressed : compressed
    public const int MaxXmlDepth = 500;                     // element nesting of any XML part (the Open XML SDK recurses over it)
    public const int MaxXmlElements = 4_000_000;            // elements in one XML part (a tiny, highly compressible part can expand to a huge DOM)
    public const int MaxBlockDepth = 64;                    // nested tables / content controls / inlines converted (deeper content is dropped)
    public const long MaxImagePixels = 100_000_000;         // one decoded bitmap
    public const long MaxTotalImagePixels = 500_000_000;    // all bitmaps of one document

    /// <summary>Throws DocxLimitException when the package (zip) breaks a limit. Entries are really decompressed through a counting stream: declared sizes aren't trusted.</summary>
    public static void ValidatePackage(byte[] bytes)
    {
        if (bytes.LongLength > MaxFileBytes) throw new DocxLimitException("file too large");
        try
        {
            using var zip = new ZipArchive(new MemoryStream(bytes, false), ZipArchiveMode.Read);
            var entries = zip.Entries;
            if (entries.Count > MaxEntries) throw new DocxLimitException("too many entries: " + entries.Count);
            long total = 0, declaredTotal = 0;
            foreach (var e in entries)
            {
                if (e.Length > MaxPartBytes) throw new DocxLimitException("declared part too large: " + e.FullName);
                declaredTotal += e.Length;
                if (declaredTotal > MaxTotalBytes) throw new DocxLimitException("declared total too large");
            }
            foreach (var e in entries)
            {
                if (e.FullName.EndsWith("/", StringComparison.Ordinal)) continue;
                long budget = Math.Min(MaxPartBytes, MaxTotalBytes - total);
                using var counting = new CountingStream(e.Open(), budget);
                var name = e.FullName;
                if (name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".rels", StringComparison.OrdinalIgnoreCase))
                    ScanXml(counting);
                counting.CopyTo(Stream.Null); // whatever the XML scan left (and every non-XML part)
                total += counting.Count;
                if (counting.Count >= RatioMinBytes && e.CompressedLength > 0 && counting.Count / e.CompressedLength > MaxRatio)
                    throw new DocxLimitException("compression ratio too high: " + name);
            }
        }
        catch (DocxLimitException) { throw; }
        catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException or ArgumentException or OverflowException or InvalidOperationException)
        {
            throw new DocxLimitException("unreadable package: " + ex.Message, ex);
        }
    }

    /// <summary>Streams an XML part and rejects absurd element nesting or element counts (no recursion here). A part that isn't well-formed is left to the real loader.</summary>
    internal static void ScanXml(Stream s, int maxElements = MaxXmlElements)
    {
        try
        {
            using var xr = XmlReader.Create(s, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, CloseInput = false });
            int depth = 0, elements = 0;
            while (xr.Read())
            {
                if (xr.NodeType == XmlNodeType.Element)
                {
                    if (++elements > maxElements) throw new DocxLimitException("too many XML elements in one part");
                    if (!xr.IsEmptyElement && ++depth > MaxXmlDepth) throw new DocxLimitException("XML nested too deeply");
                }
                else if (xr.NodeType == XmlNodeType.EndElement) depth--;
            }
        }
        catch (XmlException) { }
    }

    /// <summary>Pixel size of a bitmap from its header, without decoding it; 0 when unknown.</summary>
    public static long PixelCount(byte[] bytes)
    {
        try
        {
            var dec = BitmapDecoder.Create(new MemoryStream(bytes, false), BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
            var f = dec.Frames[0];
            return (long)f.PixelWidth * f.PixelHeight;
        }
        catch { return 0; }
    }

    /// <summary>Wraps a read-only stream; throws DocxLimitException once more than limit bytes were read.</summary>
    private sealed class CountingStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _limit;
        public long Count { get; private set; }
        public CountingStream(Stream inner, long limit) { _inner = inner; _limit = limit; }
        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = _inner.Read(buffer, offset, count);
            Count += n;
            if (Count > _limit) throw new DocxLimitException("uncompressed size limit exceeded");
            return n;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => Count; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) _inner.Dispose(); base.Dispose(disposing); }
    }
}
