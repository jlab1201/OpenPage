using System.IO;
using SD = System.Drawing;

namespace OpenPage.Document;

/// <summary>Renders EMF/WMF pictures (which WPF can't decode) to PNG previews.</summary>
internal static class ReaderMetafile
{
    private const int MaxPixels = 2000;

    public static bool IsMetafile(string contentType, byte[] bytes)
    {
        var ct = contentType?.ToLowerInvariant() ?? "";
        if (ct.Contains("emf") || ct.Contains("wmf")) return true;
        if (bytes == null || bytes.Length < 44) return false;
        if (bytes[0] == 0xD7 && bytes[1] == 0xCD && bytes[2] == 0xC6 && bytes[3] == 0x9A) return true; // placeable WMF
        return bytes[0] == 1 && bytes[1] == 0 && bytes[2] == 0 && bytes[3] == 0 &&
               bytes[40] == 0x20 && bytes[41] == 0x45 && bytes[42] == 0x4D && bytes[43] == 0x46; // EMF " EMF"
    }

    /// <summary>PNG of the metafile at twice the display size (capped). w/h (px at 96 dpi) are filled in when unknown.</summary>
    public static byte[] RenderPng(byte[] bytes, ref double w, ref double h)
    {
        using var input = new MemoryStream(bytes);
        using var mf = new SD.Imaging.Metafile(input);
        if (w <= 0 || h <= 0)
        {
            var header = mf.GetMetafileHeader();
            var dpiX = header.DpiX > 0 ? header.DpiX : 96;
            var dpiY = header.DpiY > 0 ? header.DpiY : 96;
            w = header.Bounds.Width * 96.0 / dpiX;
            h = header.Bounds.Height * 96.0 / dpiY;
            if (w <= 0 || h <= 0) { w = mf.Width; h = mf.Height; }
        }
        var scale = Math.Min(2.0, MaxPixels / Math.Max(1, Math.Max(w, h)));
        var pw = Math.Max(1, (int)Math.Round(w * scale));
        var ph = Math.Max(1, (int)Math.Round(h * scale));

        using var bmp = new SD.Bitmap(pw, ph, SD.Imaging.PixelFormat.Format32bppArgb);
        using (var g = SD.Graphics.FromImage(bmp))
        {
            g.Clear(SD.Color.Transparent);
            g.SmoothingMode = SD.Drawing2D.SmoothingMode.AntiAlias;
            g.InterpolationMode = SD.Drawing2D.InterpolationMode.HighQualityBicubic;
            g.TextRenderingHint = SD.Text.TextRenderingHint.AntiAlias;
            g.DrawImage(mf, new SD.Rectangle(0, 0, pw, ph));
        }
        using var output = new MemoryStream();
        bmp.Save(output, SD.Imaging.ImageFormat.Png);
        return output.ToArray();
    }
}
