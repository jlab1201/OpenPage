<#
  Token-cheap wrapper around the OpenPage self-tests. Prints ONLY failed steps (with their error text), the totals, the exit
  code and, once, the path of the full log. Does not edit or replace run-tests.ps1.

  tests\run-group.ps1 <group> [-Retry] [-NoBuild]
  tests\run-group.ps1 all     [-Retry]          full run = tests\run-tests.ps1 (build, self-test, schema, round-trip, PDF checks)
  tests\run-group.ps1 -List                     group names

  Groups (OPENPAGE_SELFTEST_ONLY): shapes, pdf, pdfedit, objects, watermark, password, merge, printpreview, readmode, wmnav, atomicsave, backstagelook, inputlimits, fonturi, signature, pwsave, pdfperm, docxprotect, reviewfix, savecrash, docxshapes, picresize, pdfpic  (see docs\CODEMAP.md)
  A group runs "OpenPage.exe --selftest tests\out_<group>" only: no schema / round-trip / PDF-export checks, own output folder
  (safe next to a running full run). It builds first only when a source file is newer than bin\Debug\...\OpenPage.exe, holding
  the build lock (file $env:OPENPAGE_BUILD_LOCK, default %TEMP%\openpage-build.lock; created CreateNew, waits while younger than
  30 min, deletes a stale one). -NoBuild never builds.
  -Retry: if the only failures are the known flaky ones ("table margins: 90% and 150% zoom", CLIPBRD_E_CANT_OPEN) rerun once.
  The process started here is the only one ever stopped (on a 15 min timeout); running OpenPage windows are never touched.
  Exit code: 0 all passed, 1 failures, 2 usage / build / no log.
#>
param(
    [Parameter(Position = 0)][string]$Group = "all",
    [switch]$Retry,
    [switch]$NoBuild,
    [switch]$List
)
$ErrorActionPreference = "Stop"
$tests = $PSScriptRoot
$root = Split-Path $tests -Parent
$groups = @("shapes", "pdf", "pdfedit", "objects", "watermark", "password", "merge", "printpreview", "readmode", "wmnav", "atomicsave", "backstagelook", "inputlimits", "fonturi", "signature", "pwsave", "pdfperm", "docxprotect", "pdflimits", "reviewfix", "savecrash", "docxshapes", "picresize", "pdfpic")
if ($List) { "groups: $($groups -join ', '), all"; exit 0 }
if ($Group -ne "all" -and $groups -notcontains $Group) { "unknown group '$Group'. groups: $($groups -join ', '), all"; exit 2 }
$flaky = 'table margins: 90% and 150% zoom|CLIPBRD_E_CANT_OPEN'
$exe = Join-Path $root "bin\Debug\net8.0-windows\OpenPage.exe"
$lockPath = if ($env:OPENPAGE_BUILD_LOCK) { $env:OPENPAGE_BUILD_LOCK } else { Join-Path $env:TEMP "openpage-build.lock" }

function Get-Lock {
    for ($i = 0; $i -lt 360; $i++) {
        try { $fs = [IO.File]::Open($lockPath, [IO.FileMode]::CreateNew); $fs.Close(); return }
        catch {
            if (Test-Path $lockPath) {
                if (((Get-Date) - (Get-Item $lockPath).LastWriteTime).TotalMinutes -gt 30) { Remove-Item $lockPath -Force -ErrorAction SilentlyContinue }
                else { Start-Sleep -Seconds 5 }
            }
        }
    }
    throw "could not take the build lock $lockPath"
}

function Build-IfStale {
    if ($NoBuild) { return }
    $newest = Get-ChildItem $root -Recurse -Include *.cs, *.xaml, *.csproj, *.txt, *.md -File |
        Where-Object { $_.FullName -notmatch '\\(bin|obj|tests|dist|tools)\\' } | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ((Test-Path $exe) -and $newest.LastWriteTime -le (Get-Item $exe).LastWriteTime) { return }
    Get-Lock
    try {
        $log = & dotnet build (Join-Path $root "OpenPage.csproj") -nologo -v q 2>&1
        if ($LASTEXITCODE -ne 0) {
            "BUILD FAILED"; $log | Where-Object { $_ -match 'error ' } | Select-Object -Unique -First 15 | ForEach-Object { $_.ToString() }
            "exit code: 2"; exit 2
        }
    }
    finally { Remove-Item $lockPath -Force -ErrorAction SilentlyContinue }
}

function Show-Result($lines, $logPath, [int]$code) {
    $fails = @($lines | Where-Object { $_ -match '^\s*FAIL\b' -or $_ -match 'error CS\d+|Build failed|Self-test failed|Schema validation failed|Round-trip preservation failed|PDF check failed|PDF export missing|PDF convert failed|PDF render test failed|timed out|Convert failed|^.*Exception:' } | Select-Object -Unique)
    $totals = @($lines | Where-Object { $_ -match '\d+ passed, \d+ failed|All tests passed' })
    foreach ($f in ($fails | Select-Object -First 40)) { $f.ToString().Trim() }
    if ($fails.Count -gt 40) { "... $($fails.Count - 40) more failures" }
    if ($fails.Count -eq 0) { "no failed steps" }
    foreach ($t in $totals) { $t.ToString().Trim() }
    "exit code: $code"
    "full log: $logPath"
}

if ($Group -eq "all") {
    $logPath = Join-Path $tests "out\run-group-all.log"
    New-Item -ItemType Directory -Force (Split-Path $logPath) | Out-Null
    for ($attempt = 1; $attempt -le 2; $attempt++) {
        $lines = & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $tests "run-tests.ps1") 2>&1 | ForEach-Object { $_.ToString() }
        $code = $LASTEXITCODE
        $lines | Set-Content $logPath -Encoding UTF8
        $bad = @($lines | Where-Object { $_ -match '^\s*FAIL\b|failed' -and $_ -notmatch ', 0 failed' })
        if ($code -eq 0 -or -not $Retry -or $attempt -eq 2) { break }
        if (@($bad | Where-Object { $_ -notmatch $flaky }).Count -gt 0 -or $bad.Count -eq 0) { break }
        "(retrying once: only known flaky steps failed)"
    }
    Show-Result $lines $logPath $(if ($code -eq 0) { 0 } else { 1 })
    exit $(if ($code -eq 0) { 0 } else { 1 })
}

Build-IfStale
$out = Join-Path $tests "out_$Group"
$logPath = Join-Path $out "selftest.log"
for ($attempt = 1; $attempt -le 2; $attempt++) {
    New-Item -ItemType Directory -Force $out | Out-Null
    Copy-Item (Join-Path $tests "pic.png") $out -Force
    Remove-Item $logPath -ErrorAction SilentlyContinue
    $env:OPENPAGE_SELFTEST_ONLY = $Group
    try {
        $p = Start-Process $exe -ArgumentList "--selftest `"$out`"" -PassThru
        if (-not $p.WaitForExit(900000)) { Stop-Process -Id $p.Id -Force; "timed out after 15 min (log: $logPath)"; "exit code: 1"; exit 1 }
    }
    finally { Remove-Item Env:\OPENPAGE_SELFTEST_ONLY -ErrorAction SilentlyContinue }
    if (-not (Test-Path $logPath)) { "no selftest.log produced (exe exit $($p.ExitCode))"; "exit code: 2"; exit 2 }
    $lines = Get-Content $logPath
    $failed = @($lines | Where-Object { $_ -match '^FAIL\b' })
    if ($failed.Count -eq 0 -or -not $Retry -or $attempt -eq 2) { break }
    if (@($failed | Where-Object { $_ -notmatch $flaky }).Count -gt 0) { break }
    "(retrying once: only known flaky steps failed)"
}
$ok = ($lines -match ', 0 failed').Count -gt 0 -and $failed.Count -eq 0
Show-Result $lines $logPath $(if ($ok) { 0 } else { 1 })
exit $(if ($ok) { 0 } else { 1 })
