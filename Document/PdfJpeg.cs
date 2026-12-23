using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;

namespace OpenPage.Document;

/// <summary>
/// Decides whether a JPEG file can go into a PDF as it is (DCTDecode: no recompression, and the PDF stays small). A PDF
/// viewer decodes the plain samples: it ignores the file's EXIF data and colour profile, and treats CMYK and unusual
/// colour codings differently from Windows. So the file must be an ordinary 8-bit gray or YCbCr JPEG whose plain samples are
/// what the document shows; any other JPEG is embedded lossless from the shown bitmap.
/// </summary>
internal static class PdfJpeg
{
    /// <summary>Rounding of a colour conversion that changes nothing (an sRGB profile: up to 3); a real one differs far more.</summary>
    private const int Tolerance = 4;

    public static bool CanEmbed(byte[] file, BitmapSource shown) => IsPlain(file) && SamplesMatch(file, shown);

    /// <summary>PDFsharp only takes a JPEG as one when it starts with a JFIF header (a camera's starts with Exif): this adds one,
    /// and RestoreOriginals puts the untouched file back before the PDF is saved. The same array when it isn't needed.</summary>
    public static byte[] WithJfif(byte[] file)
    {
        if (file.AsSpan(2).StartsWith(new byte[] { 0xFF, 0xE0 }) && file.AsSpan(6).StartsWith("JFIF"u8)) return file;
        var result = new byte[file.Length + Jfif.Length];
        file.AsSpan(0, 2).CopyTo(result);
        Jfif.CopyTo(result, 2);
        file.AsSpan(2).CopyTo(result.AsSpan(2 + Jfif.Length));
        return result;
    }

    // APP0: "JFIF", version 1.1, no density, no thumbnail
    private static readonly byte[] Jfif = { 0xFF, 0xE0, 0, 16, 0x4A, 0x46, 0x49, 0x46, 0, 1, 1, 0, 0, 1, 0, 1, 0, 0 };

    /// <summary>Replaces the pictures that were given a header by WithJfif with their original files.</summary>
    public static void RestoreOriginals(PdfDocument doc, IReadOnlyCollection<byte[]> originals)
    {
        if (originals.Count == 0) return;
        foreach (var picture in doc.Internals.GetAllObjects().OfType<PdfImage>())
        {
            if (picture.Elements.GetName("/Filter") != "/DCTDecode" || picture.Stream?.Value is not byte[] data) continue;
            foreach (var file in originals)
                if (data.Length == file.Length + Jfif.Length && data.AsSpan(2 + Jfif.Length).SequenceEqual(file.AsSpan(2)))
                {
                    picture.Stream.Value = file;
                    break;
                }
        }
    }

    /// <summary>Baseline / extended / progressive Huffman JPEG, 8 bits, 1 component or 3 in YCbCr.</summary>
    internal static bool IsPlain(byte[] b)
    {
        if (b == null || b.Length < 4 || b[0] != 0xFF || b[1] != 0xD8) return false;
        int adobe = -1, components = 0;
        bool rgbIds = false, jfif = false;
        for (int i = 2; i + 4 <= b.Length;)
        {
            if (b[i] != 0xFF) return false;
            int marker = b[i + 1];
            if (marker == 0xFF) { i++; continue; } // fill byte
            int length = (b[i + 2] << 8) | b[i + 3];
            if (length < 2 || i + 2 + length > b.Length) return false;
            if (marker == 0xDA) break; // the picture data
            if (marker == 0xE0 && length >= 7 && b[i + 4] == 'J' && b[i + 5] == 'F' && b[i + 6] == 'I' && b[i + 7] == 'F') jfif = true;
            if (marker == 0xEE && length >= 14 && b[i + 4] == 'A' && b[i + 5] == 'd' && b[i + 6] == 'o' && b[i + 7] == 'b' && b[i + 8] == 'e') adobe = b[i + 15];
            if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
            {
                if (marker > 0xC2 || components != 0 || length < 8 || b[i + 4] != 8) return false;
                components = b[i + 9];
                if (length < 8 + 3 * components) return false;
                rgbIds = components == 3 && b[i + 10] == 'R' && b[i + 13] == 'G' && b[i + 16] == 'B';
            }
            i += 2 + length;
        }
        return components == 1 || components == 3 && adobe is -1 or 1 && (jfif || adobe == 1 || !rgbIds);
    }

    /// <summary>The file decoded without its colour profile equals the bitmap the document shows (compared in strips).</summary>
    private static bool SamplesMatch(byte[] file, BitmapSource shown)
    {
        var decoder = BitmapDecoder.Create(new MemoryStream(file, false), BitmapCreateOptions.IgnoreColorProfile | BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        BitmapSource plain = decoder.Frames[0];
        int w = plain.PixelWidth, h = plain.PixelHeight;
        if (w != shown.PixelWidth || h != shown.PixelHeight) return false;
        if (plain.Format != PixelFormats.Bgr32) plain = new FormatConvertedBitmap(plain, PixelFormats.Bgr32, null, 0);
        if (shown.Format != PixelFormats.Bgr32) shown = new FormatConvertedBitmap(shown, PixelFormats.Bgr32, null, 0);
        const int strip = 128;
        int stride = w * 4;
        byte[] a = new byte[stride * strip], b = new byte[stride * strip];
        for (int y = 0; y < h; y += strip)
        {
            int rows = Math.Min(strip, h - y), n = rows * stride;
            var rect = new Int32Rect(0, y, w, rows);
            plain.CopyPixels(rect, a, stride, 0);
            shown.CopyPixels(rect, b, stride, 0);
            if (a.AsSpan(0, n).SequenceEqual(b.AsSpan(0, n))) continue;
            for (int i = 0; i < n; i++)
                if ((i & 3) != 3 && Math.Abs(a[i] - b[i]) > Tolerance) return false;
        }
        return true;
    }
}
