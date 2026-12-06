<#
.SYNOPSIS
  Builds an OpenPage release: runs the tests, publishes the portable single-file exe and packages it.

.DESCRIPTION
  Produces, in dist\:
    OpenPage.exe                                  portable self-contained exe (no .NET needed)
    OpenPage-<version>-win-x64.zip                exe + README.txt + LICENSE.txt + THIRD-PARTY-NOTICES.txt
                                                   + ACCEPTABLE_USE.md
                                                   + "OpenPage User Guide.docx"
    OpenPage-<version>-win-x64-framework-dependent.zip   (only with -FrameworkDependent) a small exe that needs
                                                   the .NET 8 Desktop Runtime installed
    OpenPage-<version>-setup.exe                   installer (installer\OpenPage.iss; skipped without Inno Setup 6
                                                   or with -NoInstaller)
    SHA256SUMS.txt                                 SHA-256 of every file above
  The version comes from <Version> in OpenPage.csproj.

  Publish settings (OpenPage.csproj), measured on the development PC. "first" = first start after download (native
  WPF libraries are unpacked to %TEMP%\.net\OpenPage), "warm" = median later start, process start to main window idle:
    option                                              exe       first    warm
    self-contained, compressed, Windows Forms removed   57.7 MB   2.2 s    1.16 s   <- chosen
    same, Windows Forms kept (SDK default)              65.0 MB   2.2 s    1.18 s
    + ReadyToRun                                        67.2 MB   3.4 s    1.21 s
    uncompressed                                        124.5 MB  1.9 s    1.03 s
    uncompressed + ReadyToRun                           155.6 MB  3.5 s    0.93 s
    framework-dependent (needs .NET 8 Desktop Runtime)  ~2.5 MB zip

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File build-release.ps1
  powershell -ExecutionPolicy Bypass -File build-release.ps1 -SkipTests -FrameworkDependent
#>
param(
    [switch]$SkipTests,          # don't run tests\run-tests.ps1 first
    [switch]$FrameworkDependent, # also build the small exe that needs the .NET 8 Desktop Runtime
    [switch]$NoInstaller         # don't build OpenPage-<version>-setup.exe
)
$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
$proj = Join-Path $root "OpenPage.csproj"
$dist = Join-Path $root "dist"
$stage = Join-Path $root "obj\release-stage"

[xml]$csproj = Get-Content $proj
$version = ($csproj.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ } | Select-Object -First 1)
if (-not $version) { throw "No <Version> in OpenPage.csproj" }
$date = (Get-Date).ToString("yyyy-MM-dd")
Write-Host "OpenPage $version release ($date)" -ForegroundColor Cyan

# 1. Tests
if (-not $SkipTests) {
    Write-Host "`n== Tests ==" -ForegroundColor Cyan
    & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $root "tests\run-tests.ps1")
    if ($LASTEXITCODE -ne 0) { throw "Tests failed; no release was built (use -SkipTests to skip them)." }
}

# 2. Publish (settings in OpenPage.csproj's Release group)
# Two publishes: a tools build WITH the developer switches (--export-guide, --pdf-render-test; used only by this script, never
# shipped) and the public build (-p:PublicRelease=true compiles those switches out; this is what gets packaged).
Write-Host "`n== Publish (tools build, not shipped) ==" -ForegroundColor Cyan
$toolsDir = Join-Path $root "obj\release-tools"
if (Test-Path $toolsDir) { Remove-Item -Recurse -Force $toolsDir }
dotnet publish $proj -c Release -o $toolsDir -nologo -v q
if ($LASTEXITCODE -ne 0) { throw "dotnet publish (tools build) failed" }
$toolsExe = Join-Path $toolsDir "OpenPage.exe"
if (-not (Test-Path $toolsExe)) { throw "Tools exe not found: $toolsExe" }

Write-Host "`n== Publish (self-contained single file, public) ==" -ForegroundColor Cyan
dotnet publish $proj -c Release -p:PublicRelease=true -nologo -v q
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }
$publishDir = Join-Path $root "bin\Release\net8.0-windows\win-x64\publish"
$exe = Join-Path $publishDir "OpenPage.exe"
if (-not (Test-Path $exe)) { throw "Published exe not found: $exe" }

# 2b. Smoke test of the published single-file exe: Windows' PDF renderer (Edit as PDF) and the text scan work in it
$smokePdf = Join-Path $root "tests\out\pdfedit_main.pdf"
if (Test-Path $smokePdf) {
    $smokePng = Join-Path ([IO.Path]::GetTempPath()) "openpage-smoke-$PID.png"
    $p = Start-Process $toolsExe -ArgumentList "--pdf-render-test `"$smokePdf`" `"$smokePng`"" -PassThru
    if (-not $p.WaitForExit(120000)) { Stop-Process -Id $p.Id -Force; throw "The published exe timed out rendering a PDF" }
    if ($p.ExitCode -ne 0 -or -not (Test-Path $smokePng)) {
        if (Test-Path "$smokePng.error.txt") { Get-Content "$smokePng.error.txt" }
        throw "The published exe couldn't render a PDF page"
    }
    Write-Host ("Published exe renders PDFs: " + (Get-Content "$smokePng.txt"))
    Remove-Item $smokePng, "$smokePng.txt" -ErrorAction SilentlyContinue
} else { Write-Host "No tests\out\pdfedit_main.pdf (run the tests first) - PDF smoke test skipped" -ForegroundColor Yellow }

New-Item -ItemType Directory -Force $dist | Out-Null
if (Test-Path $stage) { Remove-Item -Recurse -Force $stage }
New-Item -ItemType Directory -Force $stage | Out-Null

# 3. The user guide, generated by the published exe from the embedded docs\UserGuide.md
Write-Host "`n== User guide ==" -ForegroundColor Cyan
$guide = Join-Path $stage "OpenPage User Guide.docx"
$p = Start-Process $toolsExe -ArgumentList "--export-guide `"$guide`"" -PassThru
if (-not $p.WaitForExit(120000)) { Stop-Process -Id $p.Id -Force; throw "Timed out generating the user guide" }
if (Test-Path "$guide.error.txt") { Get-Content "$guide.error.txt"; throw "Generating the user guide failed" }
if (-not (Test-Path $guide)) { throw "The user guide wasn't generated" }

function New-Readme($path, $requirements) {
    $text = (Get-Content (Join-Path $root "docs\README.txt") -Raw).Replace("{VERSION}", $version).Replace("{DATE}", $date).Replace("{REQUIREMENTS}", $requirements)
    [IO.File]::WriteAllText($path, ($text -replace "`r?`n", "`r`n"), (New-Object Text.UTF8Encoding $false))
}

function New-Package($zipName, $exePath, $requirements) {
    $dir = Join-Path $stage ([IO.Path]::GetFileNameWithoutExtension($zipName))
    New-Item -ItemType Directory -Force $dir | Out-Null
    Copy-Item $exePath (Join-Path $dir "OpenPage.exe")
    Copy-Item $guide $dir
    Copy-Item (Join-Path $root "LICENSE.txt"), (Join-Path $root "THIRD-PARTY-NOTICES.txt"), (Join-Path $root "ACCEPTABLE_USE.md") $dir
    New-Readme (Join-Path $dir "README.txt") $requirements
    $zip = Join-Path $dist $zipName
    if (Test-Path $zip) { Remove-Item -Force $zip }
    Compress-Archive -Path (Join-Path $dir "*") -DestinationPath $zip -CompressionLevel Optimal
    return $zip
}

# 4. Package
Write-Host "`n== Package ==" -ForegroundColor Cyan
Copy-Item $exe (Join-Path $dist "OpenPage.exe") -Force
$outputs = @((Join-Path $dist "OpenPage.exe"))
$outputs += New-Package "OpenPage-$version-win-x64.zip" $exe `
    "It runs on 64-bit Windows 10 and Windows 11 with nothing else installed: the`r`nexe contains everything it needs, including .NET."

# 5. Optional: framework-dependent build (small, but needs the .NET 8 Desktop Runtime)
if ($FrameworkDependent) {
    Write-Host "`n== Publish (framework-dependent, needs the .NET 8 Desktop Runtime) ==" -ForegroundColor Cyan
    $fddDir = Join-Path $root "bin\Release\net8.0-windows\win-x64\publish-framework-dependent"
    dotnet publish $proj -c Release -p:SelfContained=false -p:PublicRelease=true -o $fddDir -nologo -v q
    if ($LASTEXITCODE -ne 0) { throw "framework-dependent publish failed" }
    $outputs += New-Package "OpenPage-$version-win-x64-framework-dependent.zip" (Join-Path $fddDir "OpenPage.exe") `
        ("THIS IS THE SMALL FRAMEWORK-DEPENDENT BUILD. It needs the Microsoft .NET 8`r`n" +
         "Desktop Runtime (x64) installed on the computer:`r`n" +
         "https://dotnet.microsoft.com/download/dotnet/8.0 (choose Desktop Runtime x64).`r`n" +
         "If you don't know whether you have it, use the regular OpenPage download,`r`n" +
         "which needs nothing installed.")
}

# 5b. Installer (installer\OpenPage.iss, needs Inno Setup 6): per-user install with file associations
$iscc = @("${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
          "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
if ($NoInstaller) {
} elseif ($iscc) {
    Write-Host "`n== Installer ==" -ForegroundColor Cyan
    & $iscc /Q "/DAppVersion=$version" "/DSourceExe=$exe" "/DOutputDir=$dist" (Join-Path $root "installer\OpenPage.iss")
    if ($LASTEXITCODE -ne 0) { throw "The installer build failed" }
    $outputs += Join-Path $dist "OpenPage-$version-setup.exe"
} else { Write-Host "Inno Setup 6 not found - installer skipped (winget install JRSoftware.InnoSetup)" -ForegroundColor Yellow }

# 6. Report
Write-Host "`n== Release files ==" -ForegroundColor Cyan
$sums = @()
foreach ($f in $outputs) {
    $item = Get-Item $f
    $hash = (Get-FileHash $f -Algorithm SHA256).Hash.ToLowerInvariant()
    $sums += "$hash  $($item.Name)"
    "{0,-58} {1,8:N1} MB  SHA-256 {2}" -f $item.Name, ($item.Length / 1MB), $hash
}
[IO.File]::WriteAllLines((Join-Path $dist "SHA256SUMS.txt"), $sums)
Write-Host "`nDone: $dist" -ForegroundColor Green
