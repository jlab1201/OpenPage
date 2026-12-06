# Runs the inspection tool (tests\PdfInspect): pdfi.ps1 ops|text|render|diff|info|gen ...   (no args: usage)
# Builds it first only when a source file is newer than the exe (own project and output folder; never touches OpenPage's bin\obj).
$ErrorActionPreference = "Stop"
$dir = Join-Path $PSScriptRoot "PdfInspect"
$exe = Join-Path $dir "bin\out\pdfinspect.exe"
$src = Get-ChildItem (Join-Path $dir "*") -Include *.cs, *.csproj -File | Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not (Test-Path $exe) -or $src.LastWriteTime -gt (Get-Item $exe).LastWriteTime -or
    (Get-Item (Join-Path $PSScriptRoot "..\Document\PdfEdit\WinPdf.cs")).LastWriteTime -gt (Get-Item $exe).LastWriteTime) {
    $log = & dotnet build (Join-Path $dir "PdfInspect.csproj") -nologo -v q -o (Join-Path $dir "bin\out") 2>&1
    if ($LASTEXITCODE -ne 0) { $log | Where-Object { $_ -match 'error ' } | Select-Object -Unique -First 10; exit 2 }
}
& $exe @args
exit $LASTEXITCODE
