using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace OpenPage.Document;

/// <summary>A picture can't be used as a signature (too big, not an image, no ink). The message is shown to the user as is.</summary>
public sealed class SignatureImageException : Exception
{
    public SignatureImageException(string message, Exception inner = null) : base(message, inner) { }
}

/*
 * Import a signature from a picture file (Dialogs/SignatureDialog.cs "Import from image..."): PNG, JPG, BMP, GIF or TIFF.
 *  - Hostile-input limits: files over 50 MB and pictures over 50 megapixels are refused with a friendly message before they
 *    are decoded (the size is read from the header). Pictures wider than 1200 px are decoded at 1200 px wide.
 *  - Remove background: the paper is made transparent from each pixel's lightness. Lighter than PaperLevel = fully
 *    transparent, darker than InkLevel = solid, in between a soft ramp (the colour is un-blended from white so edges
 *    don't get a pale halo). Already transparent pixels stay transparent.
 *  - The result is cropped to the ink (pixels that aren't paper) plus a small margin and saved as a PNG.
 */
public static class SignatureImport
{
    public const long MaxFileBytes = 50L << 20;
    public const long MaxPixels = 50_000_000;
    public const int MaxWidth = 1200;
    public const int Margin = 6;
    public const double PaperLevel = 232, InkLevel = 150;
    public const string TooBigMessage = "This picture is too large to use as a signature (over 50 MB or 50 megapixels). Choose a smaller picture, or a photo of just the signature.";
    public const string UnreadableMessage = "This file couldn't be read as a picture. Choose a PNG, JPG, BMP, GIF or TIFF file.";
    public const string NoInkMessage = "No signature was found in this picture. Choose a picture with dark ink on a light background.";

    /// <summary>A decoded picture (straight alpha, BGRA, at most MaxWidth wide).</summary>
    public sealed record Decoded(int Width, int Height, byte[] Bgra);

    public static Decoded Decode(byte[] file)
    {
        if (file == null || file.Length == 0) throw new SignatureImageException(UnreadableMessage);
        if (file.LongLength > MaxFileBytes) throw new SignatureImageException(TooBigMessage);
        try
        {
            var probe = BitmapDecoder.Create(new MemoryStream(file, false), BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
            var first = probe.Frames[0];
            long w = first.PixelWidth, h = first.PixelHeight;
            if (w < 1 || h < 1) throw new SignatureImageException(UnreadableMessage);
            if (w * h > MaxPixels) throw new SignatureImageException(TooBigMessage);

            var img = new BitmapImage();
            img.BeginInit();
            img.CacheOption = BitmapCacheOption.OnLoad;
            img.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            if (w > MaxWidth) img.DecodePixelWidth = MaxWidth;
            img.StreamSource = new MemoryStream(file, false);
            img.EndInit();
            img.Freeze();
            var bgra = new FormatConvertedBitmap(img, PixelFormats.Bgra32, null, 0);
            int dw = bgra.PixelWidth, dh = bgra.PixelHeight;
            var px = new byte[dw * dh * 4];
            bgra.CopyPixels(px, dw * 4, 0);
            return new Decoded(dw, dh, px);
        }
        catch (SignatureImageException) { throw; }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException or InvalidOperationException or ArgumentException or IOException or OutOfMemoryException)
        {
            throw new SignatureImageException(UnreadableMessage, ex);
        }
    }

    /// <summary>The cropped transparent signature as PNG bytes (w x h = its size in pixels). removeBackground = false keeps the picture's own pixels (still cropped).</summary>
    public static byte[] Render(Decoded d, bool removeBackground, out int w, out int h)
    {
        int dw = d.Width, dh = d.Height;
        var src = d.Bgra;
        var px = new byte[src.Length];
        int minX = dw, minY = dh, maxX = -1, maxY = -1;
        for (int y = 0; y < dh; y++)
        {
            for (int x = 0; x < dw; x++)
            {
                int i = (y * dw + x) * 4;
                byte b = src[i], g = src[i + 1], r = src[i + 2], a0 = src[i + 3];
                double lum = 0.299 * r + 0.587 * g + 0.114 * b;
                // the pixel's own alpha counts: a transparent pixel is paper whatever its colour
                double ink = a0 / 255.0 * Math.Clamp((PaperLevel - lum) / (PaperLevel - InkLevel), 0, 1);
                if (removeBackground)
                {
                    if (ink > 0)
                    {
                        double a = ink; // un-blend from white so soft edges keep the ink colour
                        px[i] = Unblend(b, a); px[i + 1] = Unblend(g, a); px[i + 2] = Unblend(r, a);
                        px[i + 3] = (byte)Math.Round(a * 255);
                    }
                }
                else { px[i] = b; px[i + 1] = g; px[i + 2] = r; px[i + 3] = a0; }
                if (ink > 0.08)
                {
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
        }
        if (maxX < 0) throw new SignatureImageException(NoInkMessage);
        minX = Math.Max(0, minX - Margin); minY = Math.Max(0, minY - Margin);
        maxX = Math.Min(dw - 1, maxX + Margin); maxY = Math.Min(dh - 1, maxY + Margin);
        w = maxX - minX + 1; h = maxY - minY + 1;
        var bmp = BitmapSource.Create(dw, dh, 288, 288, PixelFormats.Bgra32, null, px, dw * 4);
        var crop = new CroppedBitmap(bmp, new Int32Rect(minX, minY, w, h));
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(crop));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    private static byte Unblend(byte c, double alpha) => (byte)Math.Clamp(Math.Round((c - 255 * (1 - alpha)) / alpha), 0, 255);

    /// <summary>Decode + render in one go.</summary>
    public static byte[] Process(byte[] file, bool removeBackground, out int w, out int h) => Render(Decode(file), removeBackground, out w, out h);
}
