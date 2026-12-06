# Writes tests\out\pdfedit_mspdf.pdf with Windows' "Microsoft Print to PDF" printer (no dialog: PrintToFile), a PDF from a
# real Windows producer for the Edit-as-PDF self-test (MainWindow.PdfEditTest.cs). Skipped when the printer isn't installed.
param([string]$Out = (Join-Path $PSScriptRoot "out\pdfedit_mspdf.pdf"))
Add-Type -AssemblyName System.Drawing
$printer = "Microsoft Print to PDF"
if (-not ([System.Drawing.Printing.PrinterSettings]::InstalledPrinters -contains $printer)) { Write-Host "No '$printer' - skipped"; exit 0 }
if (Test-Path $Out) { Remove-Item $Out -Force }
$doc = New-Object System.Drawing.Printing.PrintDocument
$doc.PrinterSettings.PrinterName = $printer
$doc.PrinterSettings.PrintToFile = $true
$doc.PrinterSettings.PrintFileName = $Out
$doc.DocumentName = "OpenPage Edit as PDF test"
$doc.add_PrintPage({
    param($s, $e)
    $g = $e.Graphics
    $g.PageUnit = [System.Drawing.GraphicsUnit]::Point
    $title = New-Object System.Drawing.Font("Calibri", 20, [System.Drawing.FontStyle]::Bold)
    $body = New-Object System.Drawing.Font("Calibri", 11)
    $serif = New-Object System.Drawing.Font("Cambria", 11, [System.Drawing.FontStyle]::Italic)
    $g.DrawString("Printed with Microsoft Print to PDF", $title, [System.Drawing.Brushes]::DarkBlue, 72, 72)
    $g.DrawString("This paragraph was drawn by GDI+ and printed through the Windows PDF printer driver.", $body, [System.Drawing.Brushes]::Black, 72, 110)
    $g.DrawString("The quick brown fox jumps over the lazy dog.", $body, [System.Drawing.Brushes]::Black, 72, 130)
    $g.DrawString("An italic serif line in Cambria.", $serif, [System.Drawing.Brushes]::DarkRed, 72, 150)
    $g.FillRectangle([System.Drawing.Brushes]::SeaGreen, 72, 190, 120, 50)
    $g.DrawEllipse((New-Object System.Drawing.Pen([System.Drawing.Color]::Orange, 2)), 220, 190, 100, 50)
    $e.HasMorePages = $false
})
$doc.Print()
for ($i = 0; $i -lt 100 -and -not (Test-Path $Out); $i++) { Start-Sleep -Milliseconds 100 }
Start-Sleep -Milliseconds 500
if (Test-Path $Out) { Write-Host "Wrote $Out" } else { Write-Host "Microsoft Print to PDF didn't write the file - skipped" }
