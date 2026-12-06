<#
.SYNOPSIS
  Builds OpenPage's application icon (Assets\app.ico) and the About-page emblem (Assets\logo.png) from the logo
  artwork in Assets\logo-source.png.

.DESCRIPTION
  logo-source.png is the full OpenPage logo: the emblem (pages and swoosh) above the "OpenPage" wordmark, on a
  transparent background. The white details of the artwork (text lines, page edges) are transparent holes in it, so on
  a dark taskbar they would show dark; transparent pixels enclosed by the artwork (not reachable from the image border)
  are painted white first.

  The emblem (everything above the wordmark) is then cropped and centred on square frames:
  16, 20, 24, 32, 40, 48 and 64 px as 32-bit BMP (with alpha), 256 px as PNG, which is what Windows expects.
  At 32 px and below the thin tip of the swoosh is cropped so the pages fill more of the frame.
  The same emblem is written as Assets\logo.png (MainWindow.Backstage.cs, File > About).

  Uses only System.Drawing (built into Windows / .NET Framework); no external tools.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File tools\make-icon.ps1
  powershell -ExecutionPolicy Bypass -File tools\make-icon.ps1 -PreviewDir obj\icon-preview   # also writes each frame as PNG
#>
param(
    [string]$Source = (Join-Path (Split-Path $PSScriptRoot -Parent) "Assets\logo-source.png"),
    [string]$OutFile = (Join-Path (Split-Path $PSScriptRoot -Parent) "Assets\app.ico"),
    [string]$LogoFile = (Join-Path (Split-Path $PSScriptRoot -Parent) "Assets\logo.png"),
    [string]$PreviewDir
)
$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Drawing
Add-Type -ReferencedAssemblies System.Drawing -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

public static class OpenPageIcon
{
    // Loads the artwork as 32-bit ARGB with enclosed transparent pixels composited over white.
    public static Bitmap LoadFilled(string path)
    {
        Bitmap bmp;
        using (var src = new Bitmap(path))
        {
            bmp = new Bitmap(src.Width, src.Height, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp)) g.DrawImage(src, 0, 0, src.Width, src.Height);
        }
        int w = bmp.Width, h = bmp.Height;
        var px = Pixels(bmp);
        var outside = new bool[w * h];
        var q = new Queue<int>();
        Action<int> seed = i => { if (((px[i] >> 24) & 255) < 128 && !outside[i]) { outside[i] = true; q.Enqueue(i); } };
        for (int x = 0; x < w; x++) { seed(x); seed((h - 1) * w + x); }
        for (int y = 0; y < h; y++) { seed(y * w); seed(y * w + w - 1); }
        while (q.Count > 0)
        {
            int i = q.Dequeue(), x = i % w, y = i / w;
            if (x > 0) seed(i - 1);
            if (x < w - 1) seed(i + 1);
            if (y > 0) seed(i - w);
            if (y < h - 1) seed(i + w);
        }
        for (int i = 0; i < px.Length; i++)
        {
            int a = (px[i] >> 24) & 255;
            if (outside[i] || a == 255) continue;
            int r = ((px[i] >> 16) & 255) * a / 255 + 255 - a;
            int g = ((px[i] >> 8) & 255) * a / 255 + 255 - a;
            int b = (px[i] & 255) * a / 255 + 255 - a;
            px[i] = unchecked((int)0xFF000000) | (r << 16) | (g << 8) | b;
        }
        SetPixels(bmp, px);
        return bmp;
    }

    // Bounding box of the opaque pixels in rows [y0, y1).
    public static Rectangle Bounds(Bitmap bmp, int y0, int y1)
    {
        var px = Pixels(bmp);
        int w = bmp.Width, minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
        for (int y = y0; y < y1; y++)
            for (int x = 0; x < w; x++)
                if (((px[y * w + x] >> 24) & 255) > 20)
                {
                    minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
                    minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
                }
        return maxX < 0 ? Rectangle.Empty : Rectangle.FromLTRB(minX, minY, maxX + 1, maxY + 1);
    }

    // First fully transparent row gap below the emblem: the split between the emblem and the wordmark.
    public static int SplitRow(Bitmap bmp)
    {
        var px = Pixels(bmp);
        int w = bmp.Width, h = bmp.Height;
        bool seenInk = false;
        for (int y = 0; y < h; y++)
        {
            bool ink = false;
            for (int x = 0; x < w && !ink; x++) ink = ((px[y * w + x] >> 24) & 255) > 20;
            if (ink) seenInk = true;
            else if (seenInk && y > h / 2) return y;
        }
        return h;
    }

    // Draws `crop` of `src` centred on a size x size transparent frame with `pad` pixels of margin.
    public static Bitmap Frame(Bitmap src, RectangleF crop, int size, float pad)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.CompositingQuality = CompositingQuality.HighQuality;
            float s = Math.Min((size - 2 * pad) / crop.Width, (size - 2 * pad) / crop.Height);
            float w = crop.Width * s, h = crop.Height * s;
            using (var attrs = new ImageAttributes())
            {
                attrs.SetWrapMode(WrapMode.TileFlipXY); // no dark fringe at the crop edges
                g.DrawImage(src, new[] { new PointF((size - w) / 2, (size - h) / 2), new PointF((size + w) / 2, (size - h) / 2), new PointF((size - w) / 2, (size + h) / 2) },
                            crop, GraphicsUnit.Pixel, attrs);
            }
        }
        return bmp;
    }

    public static byte[] Png(Bitmap bmp)
    {
        using (var ms = new System.IO.MemoryStream()) { bmp.Save(ms, ImageFormat.Png); return ms.ToArray(); }
    }

    // BITMAPINFOHEADER + bottom-up 32-bit BGRA rows + 1-bit AND mask (all zero: the alpha channel decides).
    public static byte[] Dib(Bitmap bmp)
    {
        int size = bmp.Width, stride = size * 4, maskStride = (size + 31) / 32 * 4;
        var px = Pixels(bmp);
        using (var ms = new System.IO.MemoryStream())
        using (var w = new System.IO.BinaryWriter(ms))
        {
            w.Write(40); w.Write(size); w.Write(size * 2); w.Write((short)1); w.Write((short)32);
            w.Write(0); w.Write(stride * size + maskStride * size); w.Write(0); w.Write(0); w.Write(0); w.Write(0);
            for (int y = size - 1; y >= 0; y--)
                for (int x = 0; x < size; x++) w.Write(px[y * size + x]);
            w.Write(new byte[maskStride * size]);
            w.Flush();
            return ms.ToArray();
        }
    }

    static int[] Pixels(Bitmap bmp)
    {
        var d = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var px = new int[bmp.Width * bmp.Height];
        Marshal.Copy(d.Scan0, px, 0, px.Length);
        bmp.UnlockBits(d);
        return px;
    }

    static void SetPixels(Bitmap bmp, int[] px)
    {
        var d = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        Marshal.Copy(px, 0, d.Scan0, px.Length);
        bmp.UnlockBits(d);
    }
}
'@

$art = [OpenPageIcon]::LoadFilled($Source)
$split = [OpenPageIcon]::SplitRow($art)
$emblem = [OpenPageIcon]::Bounds($art, 0, $split)
if ($emblem.IsEmpty) { throw "No emblem found above the wordmark in $Source" }
# Small sizes: drop the thin swoosh tip (the right 12% of the emblem) so the pages read larger.
$full = New-Object Drawing.RectangleF $emblem.X, $emblem.Y, $emblem.Width, $emblem.Height
$tight = New-Object Drawing.RectangleF $emblem.X, $emblem.Y, ($emblem.Width * 0.88), $emblem.Height

$sizes = 16, 20, 24, 32, 40, 48, 64, 256
$images = @()
foreach ($size in $sizes) {
    $crop = if ($size -le 32) { $tight } else { $full }
    $pad = if ($size -le 32) { 0 } else { [Math]::Round($size / 32.0) }
    $bmp = [OpenPageIcon]::Frame($art, $crop, $size, $pad)
    $data = if ($size -ge 256) { [OpenPageIcon]::Png($bmp) } else { [OpenPageIcon]::Dib($bmp) }
    $images += , @($size, $data)
    if ($PreviewDir) {
        New-Item -ItemType Directory -Force $PreviewDir | Out-Null
        [IO.File]::WriteAllBytes((Join-Path $PreviewDir "icon-$size.png"), [OpenPageIcon]::Png($bmp))
    }
    $bmp.Dispose()
}

# ICONDIR + ICONDIRENTRY per frame + image data
$ms = New-Object IO.MemoryStream
$w = New-Object IO.BinaryWriter $ms
$w.Write([int16]0); $w.Write([int16]1); $w.Write([int16]$images.Count)
$offset = 6 + 16 * $images.Count
foreach ($img in $images) {
    $size = $img[0]; $data = $img[1]
    $dim = if ($size -ge 256) { 0 } else { $size }
    $w.Write([byte]$dim); $w.Write([byte]$dim); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([int16]1); $w.Write([int16]32); $w.Write([int]$data.Length); $w.Write([int]$offset)
    $offset += $data.Length
}
foreach ($img in $images) { $w.Write([byte[]]$img[1]) }
$w.Flush()
New-Item -ItemType Directory -Force (Split-Path $OutFile -Parent) | Out-Null
[IO.File]::WriteAllBytes($OutFile, $ms.ToArray())
Write-Host ("Wrote {0} ({1:N0} bytes, frames: {2})" -f $OutFile, $ms.Length, ($sizes -join ", "))

# About-page emblem: the cropped emblem at its source resolution.
$logo = $art.Clone($emblem, [Drawing.Imaging.PixelFormat]::Format32bppArgb)
$logo.Save($LogoFile, [Drawing.Imaging.ImageFormat]::Png)
Write-Host ("Wrote {0} ({1}x{2})" -f $LogoFile, $logo.Width, $logo.Height)
$logo.Dispose(); $art.Dispose()
