<#
.SYNOPSIS
  Builds the installer's logo (installer\logo.png: Assets\logo.png centred on a square transparent canvas, as the
  wizard's image areas are square). Rerun after changing the logo.
#>
$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Drawing
$root = Split-Path $PSScriptRoot -Parent
$logo = [Drawing.Image]::FromFile((Join-Path $root "Assets\logo.png"))

$size = 256
$scale = [Math]::Min($size / $logo.Width, $size / $logo.Height)
$w = [int]($logo.Width * $scale); $h = [int]($logo.Height * $scale)
$bmp = New-Object Drawing.Bitmap $size, $size, ([Drawing.Imaging.PixelFormat]::Format32bppArgb)
$g = [Drawing.Graphics]::FromImage($bmp)
$g.Clear([Drawing.Color]::Transparent)
$g.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
$g.DrawImage($logo, [int](($size - $w) / 2), [int](($size - $h) / 2), $w, $h)
$g.Dispose()
$bmp.Save((Join-Path $root "installer\logo.png"), [Drawing.Imaging.ImageFormat]::Png)
$bmp.Dispose()
$logo.Dispose()
