# Builds OpenPage and runs the automated checks:
#   1. self-test: drives every editing command (including in-place header/footer editing and undo/redo/clipboard of
#      pictures and kept Word content), saves .docx/.rtf/.txt and reopens them; MainWindow.Integration.cs runs the
#      Phase 5 features together and saves every test document after mixed edits (integ_*.docx, validated below)
#   2. round-trip: opens sample.docx, saves it twice, and validates every file against the Office schema
#   3. preserve-on-save: converts complex.docx (twice), unsupported.docx, bodylevel.docx and headers.docx (twice) and runs
#      "Validator compare"
#      (reports in tests/out/compare_*.txt); headers.docx has sections, headers/footers and page-number fields
#   4. PDF import (MainWindow.PdfTest.cs): the self-test generates tests/out/pdfin_*.pdf with PDFsharp, opens them as
#      editable documents and saves pdfin_*.docx (schema-validated below); pdfin_export.pdf (Save As PDF of a converted
#      PDF) is text-checked with "Validator pdf"; "--convert x.pdf y.docx" converts the export test PDFs and validates them
#   5. Edit as PDF (MainWindow.PdfEditTest.cs): the self-test generates tests/out/pdfedit_*.pdf, edits them in place (word,
#      paragraph, delete, add, move, format, find/replace, undo/redo), saves and checks the result with PdfPig/PDFsharp and
#      Windows' renderer (pixels); pdfedit_convert.docx (Save As .docx from PDF mode) is schema-validated, and
#      "--pdf-render-test" renders a page through Windows.Data.Pdf outside the self-test
#   6. Watermark Remover (MainWindow.WatermarkTest.cs): tests/out/wm_*.pdf with tagged, layer, annotation, picture, text and
#      vector watermarks and a control file; detection, removal (PdfPig text, rendered pixels), the dialog, Pick on Page, the
#      PDF conversion option and a .docx with a Word watermark (wm_docx_removed.docx, schema-validated below)
# Usage: powershell -ExecutionPolicy Bypass -File tests\run-tests.ps1
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
$t = $PSScriptRoot
$out = Join-Path $t "out"
New-Item -ItemType Directory -Force $out | Out-Null
Copy-Item (Join-Path $t "pic.png") $out -Force

dotnet build (Join-Path $root "OpenPage.csproj") -nologo -v q
if ($LASTEXITCODE -ne 0) { throw "Build failed" }
$exe = Join-Path $root "bin\Debug\net8.0-windows\OpenPage.exe"

function Run($argList) {
    $p = Start-Process $exe -ArgumentList $argList -PassThru
    if (-not $p.WaitForExit(900000)) { Stop-Process -Id $p.Id -Force; throw "OpenPage timed out: $argList" }
}

# headers.docx (Phase 3 sections, headers/footers) is generated once with python-docx; delete it to regenerate.
$py = if ($env:OPENPAGE_PYTHON) { $env:OPENPAGE_PYTHON } else { "python" }  # OPENPAGE_PYTHON overrides the python on PATH
if (-not (Test-Path "$t\headers.docx")) {
    Push-Location $t; & $py (Join-Path $t "make_headers.py"); Pop-Location
    if ($LASTEXITCODE -ne 0) { throw "make_headers.py failed" }
}
# notes.docx (Phase 4 footnotes/endnotes) likewise; delete it to regenerate.
if (-not (Test-Path "$t\notes.docx")) {
    Push-Location $t; & $py (Join-Path $t "make_notes.py"); Pop-Location
    if ($LASTEXITCODE -ne 0) { throw "make_notes.py failed" }
}
# revisions.docx (Phase 4 tracked changes) is generated once with python-docx; delete it to regenerate.
if (-not (Test-Path "$t\revisions.docx")) {
    Push-Location $t; & $py (Join-Path $t "make_revisions.py"); Pop-Location
    if ($LASTEXITCODE -ne 0) { throw "make_revisions.py failed" }
}

# comments.docx (Phase 4 comments: reply, resolved, formatted text, a range spanning paragraphs) is generated once; delete it to regenerate.
if (-not (Test-Path "$t\comments.docx")) {
    Push-Location $t; & $py (Join-Path $t "make_comments.py"); Pop-Location
    if ($LASTEXITCODE -ne 0) { throw "make_comments.py failed" }
}

# fields.docx (Phase 5 fields, TOC, captions, cross-references) likewise; delete it to regenerate.
if (-not (Test-Path "$t\fields.docx")) {
    Push-Location $t; & $py (Join-Path $t "make_fields.py"); Pop-Location
    if ($LASTEXITCODE -ne 0) { throw "make_fields.py failed" }
}

# styles.docx (Phase 5 styles and multilevel lists) is generated once with python-docx; delete it to regenerate.
if (-not (Test-Path "$t\styles.docx")) {
    Push-Location $t; & $py (Join-Path $t "make_styles.py"); Pop-Location
    if ($LASTEXITCODE -ne 0) { throw "make_styles.py failed" }
}

# tables.docx (Phase 5 table tools: styles + tblLook, merges, nested table, header row, borderless, shading) likewise.
if (-not (Test-Path "$t\tables.docx")) {
    Push-Location $t; & $py (Join-Path $t "make_tables.py"); Pop-Location
    if ($LASTEXITCODE -ne 0) { throw "make_tables.py failed" }
}

# pictures.docx (picture layouts: wrap styles, behind / in front, z-order, rotation, alt text) likewise.
if (-not (Test-Path "$t\pictures.docx")) {
    Push-Location $t; & $py (Join-Path $t "make_pictures.py"); Pop-Location
    if ($LASTEXITCODE -ne 0) { throw "make_pictures.py failed" }
}

# shapes.docx (Insert > Shapes: preset shapes, text boxes, theme styles, groups) likewise.
if (-not (Test-Path "$t\shapes.docx")) {
    Push-Location $t; & $py (Join-Path $t "make_shapes.py"); Pop-Location
    if ($LASTEXITCODE -ne 0) { throw "make_shapes.py failed" }
}

# Edit as PDF also checks PDFs from other producers, made here when the producer is on this PC (offline; skipped otherwise):
# Microsoft Edge headless "print to PDF" (Chromium/Skia: TrueType Identity-H subsets, and Type 3 fonts + synthetic italic for
# a variable font) from tests\pdfedit_edge*.html, and the "Microsoft Print to PDF" printer (make_printtopdf.ps1). PDF import
# converts tests\pdfin_script_edge.html (<sup> / <sub>) printed the same way.
$edge = @("${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe", "$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
foreach ($name in @("pdfedit_edge", "pdfedit_edge_type3", "pdfin_script_edge")) {
    $pdf = Join-Path $out "$name.pdf"
    Remove-Item $pdf -ErrorAction SilentlyContinue
    if (-not $edge) { continue }
    $edgeProfile = Join-Path $out "edge-profile"
    $p = Start-Process $edge -ArgumentList @("--headless=new", "--disable-gpu", "--no-first-run", "--disable-sync", "--disable-extensions",
        "--disable-background-networking", "--disable-component-update", "--user-data-dir=`"$edgeProfile`"", "--no-pdf-header-footer",
        "--print-to-pdf=`"$pdf`"", "`"$(Join-Path $t "$name.html")`"") -PassThru -WindowStyle Hidden
    if (-not $p.WaitForExit(60000)) { Stop-Process -Id $p.Id -Force }
    for ($i = 0; $i -lt 50 -and -not (Test-Path $pdf); $i++) { Start-Sleep -Milliseconds 100 }
}
Remove-Item (Join-Path $out "edge-profile") -Recurse -Force -ErrorAction SilentlyContinue
& powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $t "make_printtopdf.ps1")

Run "--selftest `"$out`""
$selftest = Get-Content (Join-Path $out "selftest.log")
$selftest
if (-not ($selftest -match ", 0 failed")) { throw "Self-test failed" }

Run "--convert `"$t\sample.docx`" `"$out\roundtrip.docx`""
Run "--convert `"$out\roundtrip.docx`" `"$out\roundtrip2.docx`""
dotnet run --project (Join-Path $t "Validator") -v q -- "$t\sample.docx" "$out\roundtrip.docx" "$out\roundtrip2.docx" "$out\selftest.docx" `
    "$out\headers_edited.docx" "$out\sections_new.docx" "$out\headers_hfedit.docx" "$out\hf_new.docx" `
    "$t\notes.docx" "$out\notes_edited.docx" "$out\notes_new.docx" "$out\notes_typed.docx" "$out\complex_notes_edited.docx" `
    "$t\comments.docx" "$out\comments_edited.docx" "$out\comments_edited2.docx" "$out\comments_none.docx" "$out\comments_new.docx" `
    "$out\complex_comment.docx" "$out\complex_bodyedit.docx" `
    "$t\revisions.docx" "$out\revisions_edited.docx" "$out\revisions_new.docx" "$out\revisions_off.docx" "$out\revisions_typed.docx" `
    "$out\undo_pictures.docx" "$out\undo_hf.docx" "$out\undo_skipped.docx" "$out\clip_cut.docx" "$out\clip_copy.docx" "$out\clip_foreign.docx" `
    "$t\fields.docx" "$out\fields_new.docx" "$out\fields_updated.docx" "$out\fields_updated2.docx" "$out\complex_toc.docx" `
    "$t\styles.docx" "$out\styles_edited.docx" "$out\styles_new.docx" "$out\styles_untouched.docx" "$out\styles_newdoc.docx" `
    "$t\tables.docx" "$out\tables_new.docx" "$out\tables_untouched.docx" "$out\tables_edited.docx" `
    "$out\integ_styles_toc.docx" "$out\integ_complex_replace.docx" "$out\integ_tables_fields_new.docx" "$out\integ_cell_list.docx" `
    "$out\integ_sample.docx" "$out\integ_complex.docx" "$out\integ_headers.docx" "$out\integ_comments.docx" "$out\integ_notes.docx" `
    "$out\integ_revisions.docx" "$out\integ_fields.docx" "$out\integ_styles.docx" "$out\integ_tables.docx" `
    "$out\integ_undo_before.docx" "$out\integ_undo_after.docx" `
    "$out\template_letter.docx" "$out\template_report.docx" "$out\template_resume.docx" "$out\template_meeting.docx" `
    "$out\options_font.docx" "$out\info_props.docx" "$out\info_new.docx" `
    "$out\userguide.docx" `
    "$t\pictures.docx" "$out\pictures_edited.docx" "$out\pictures_new.docx" "$out\pictures_new_behind.docx" `
    "$t\shapes.docx" "$out\shapes_new.docx" "$out\shapes_resaved.docx" "$out\shapes_untouched.docx" "$out\shapes_edited.docx" `
    "$out\shapes_complex.docx" "$out\shapes_darkpage.docx" `
    "$out\pdfin_text.docx" "$out\pdfin_columns.docx" "$out\pdfin_lists.docx" "$out\pdfin_table.docx" "$out\pdfin_images.docx" `
    "$out\pdfin_multipage.docx" "$out\pdfin_vectors.docx" "$out\pdfin_script.docx" "$out\pdfin_layout.docx" "$out\pdfedit_convert.docx" `
    "$out\wm_docx_removed.docx"
if ($LASTEXITCODE -ne 0) { throw "Schema validation failed" }

# ---- Edit as PDF: Windows' PDF renderer outside the self-test (page 1 of the edit test PDF to PNG + text blocks) ----
$renderPng = Join-Path $out "pdfedit_render.png"
Remove-Item $renderPng, "$renderPng.txt", "$renderPng.error.txt" -ErrorAction SilentlyContinue
$p = Start-Process $exe -ArgumentList "--pdf-render-test `"$out\pdfedit_main.pdf`" `"$renderPng`"" -PassThru
if (-not $p.WaitForExit(120000)) { Stop-Process -Id $p.Id -Force; throw "OpenPage timed out rendering a PDF" }
if ($p.ExitCode -ne 0 -or -not (Test-Path $renderPng)) { if (Test-Path "$renderPng.error.txt") { Get-Content "$renderPng.error.txt" }; throw "PDF render test failed" }
Get-Content "$renderPng.txt"

# ---- Phase 6: direct PDF export. The self-test wrote tests/out/pdf_*.pdf (MainWindow.Export.cs) and pdf_export.txt with the
#      page counts shown on screen; "Validator pdf" (PdfPig) checks the page count and that the text extracts with key phrases.
$pdfScreen = @{}
foreach ($l in Get-Content (Join-Path $out "pdf_export.txt")) {
    if ($l -match '^(\w+)\.docx: .* (\d+) on screen') { $pdfScreen[$Matches[1]] = $Matches[2] }
}
$pdfChecks = [ordered]@{
    sample  = @("OpenPage Sample Document", "Visit example.com for more.", "Engineer", "Maintainer", "merged")
    complex = @("OpenPage Complex Round-trip Document", "First footnote text.", "Second footnote, with more detail.",
                "First page header - OpenPage complex test", "Running header - Company Confidential", "Spans two columns",
                "Shaded", "Page 2 of 3", "inserted words", "The only endnote.")
    notes   = @("Footnotes and endnotes", "Footnote 1: a short explanatory note.", "A second paragraph in the same footnote.",
                "example.com/notes", "Paragraph 24.")
    headers = @("First page header", "Section one", "Body of section 2 (landscape, numbering restarts).", "Section three")
    fields  = @("Contents", "Introduction", "Figures and tables")
    large   = @("Chapter 1", "Chapter 20", "List item 3", "the committee reviews the quarterly figures")
}
foreach ($name in $pdfChecks.Keys) {
    $pdf = Join-Path $out "pdf_$name.pdf"
    if (-not (Test-Path $pdf) -or -not $pdfScreen.Contains($name)) { throw "PDF export missing: $pdf" }
    dotnet run --project (Join-Path $t "Validator") -v q -- pdf $pdf $pdfScreen[$name] @($pdfChecks[$name])
    if ($LASTEXITCODE -ne 0) { throw "PDF check failed: $pdf" }
}
# Shapes (MainWindow.ShapesTest.cs wrote pdf_shapes.pdf and pdf_shapes.txt): their text extracts and their fills are
# vector paths in the shapes' colors (theme accent1 rectangle, green rounded rectangle, purple freeform).
$shapesPdf = Join-Path $out "pdf_shapes.pdf"
if (-not (Test-Path $shapesPdf) -or -not ((Get-Content (Join-Path $out "pdf_shapes.txt")) -match '(\d+) on screen')) { throw "PDF export missing: $shapesPdf" }
dotnet run --project (Join-Path $t "Validator") -v q -- pdf $shapesPdf $Matches[1] "Theme rectangle" "Rounded" "Text box line one" "Second paragraph of the text box" "Callout text"
if ($LASTEXITCODE -ne 0) { throw "PDF check failed: $shapesPdf" }
dotnet run --project (Join-Path $t "Validator") -v q -- pdffill $shapesPdf 4F81BD 70AD47 7030A0
if ($LASTEXITCODE -ne 0) { throw "PDF shape check failed: $shapesPdf" }

# ---- PDF import: a converted PDF saved as PDF again keeps its text; PDFs written by the export convert back to valid .docx ----
$importPdf = Join-Path $out "pdfin_export.pdf"
if (-not (Test-Path $importPdf) -or -not ((Get-Content (Join-Path $out "pdfin_export.txt")) -match '(\d+) on screen')) { throw "PDF import export missing: $importPdf" }
dotnet run --project (Join-Path $t "Validator") -v q -- pdf $importPdf $Matches[1] "Quarterly Report" "Introduction" "an example of hyphenation" "Centered closing line."
if ($LASTEXITCODE -ne 0) { throw "PDF check failed: $importPdf" }
$fromPdf = @()
foreach ($name in @("sample", "complex", "headers", "fields", "large", "shapes")) {
    $src = Join-Path $out "pdf_$name.pdf"
    $dst = Join-Path $out "frompdf_$name.docx"
    Remove-Item $dst, "$dst.error.txt" -ErrorAction SilentlyContinue
    $p = Start-Process $exe -ArgumentList "--convert `"$src`" `"$dst`"" -PassThru
    if (-not $p.WaitForExit(120000)) { Stop-Process -Id $p.Id -Force; throw "OpenPage timed out converting $src" }
    if ($p.ExitCode -ne 0 -or -not (Test-Path $dst)) { if (Test-Path "$dst.error.txt") { Get-Content "$dst.error.txt" }; throw "PDF convert failed: $src" }
    $fromPdf += $dst
}
dotnet run --project (Join-Path $t "Validator") -v q -- @fromPdf
if ($LASTEXITCODE -ne 0) { throw "Schema validation failed (converted PDFs)" }

# ---- Phase 2: "don't lose anything on save" (preserve-on-save round trips) ----
# complex.docx is generated once (python-docx >= 1.2) and then reused; delete it to regenerate.
$py = if ($env:OPENPAGE_PYTHON) { $env:OPENPAGE_PYTHON } else { "python" }  # OPENPAGE_PYTHON overrides the python on PATH
$complex = Join-Path $t "complex.docx"
if (-not (Test-Path $complex)) {
    $emf = Join-Path $t "shape.emf"
    if (-not (Test-Path $emf)) {
        Add-Type -AssemblyName System.Drawing
        $bmp = New-Object System.Drawing.Bitmap 10, 10
        $g0 = [System.Drawing.Graphics]::FromImage($bmp); $hdc = $g0.GetHdc()
        $mf = New-Object System.Drawing.Imaging.Metafile($emf, $hdc, (New-Object System.Drawing.Rectangle 0, 0, 200, 100),
            [System.Drawing.Imaging.MetafileFrameUnit]::Pixel, [System.Drawing.Imaging.EmfType]::EmfOnly)
        $g0.ReleaseHdc($hdc)
        $g = [System.Drawing.Graphics]::FromImage($mf)
        $g.FillRectangle([System.Drawing.Brushes]::LightSteelBlue, 0, 0, 200, 100)
        $g.DrawEllipse((New-Object System.Drawing.Pen ([System.Drawing.Color]::DarkRed), 3), 10, 10, 80, 80)
        $g.DrawString("EMF", (New-Object System.Drawing.Font "Arial", 16), [System.Drawing.Brushes]::Black, 30, 38)
        $g.Dispose(); $mf.Dispose(); $g0.Dispose(); $bmp.Dispose()
    }
    $py = if ($env:OPENPAGE_PYTHON) { $env:OPENPAGE_PYTHON } else { "python" }  # OPENPAGE_PYTHON overrides the python on PATH
    & $py (Join-Path $t "make_complex.py")
    if ($LASTEXITCODE -ne 0) { throw "make_complex.py failed" }
}

function Convert-Docx($src, $dst) {
    Remove-Item "$dst.error.txt" -ErrorAction SilentlyContinue
    $p = Start-Process $exe -ArgumentList "--convert `"$src`" `"$dst`"" -PassThru
    if (-not $p.WaitForExit(90000)) { Stop-Process -Id $p.Id -Force; throw "OpenPage timed out converting $src" }
    if ($p.ExitCode -ne 0 -or -not (Test-Path $dst)) {
        if (Test-Path "$dst.error.txt") { Get-Content "$dst.error.txt" }
        throw "Convert failed: $src -> $dst"
    }
}

$failures = @()
function Compare-Docx($a, $b) {
    $report = Join-Path $out ("compare_" + [IO.Path]::GetFileNameWithoutExtension($b) + ".txt")
    $lines = dotnet run --project (Join-Path $t "Validator") -v q -- compare $a $b
    $lines | Out-File -FilePath $report -Encoding utf8
    $lines | Write-Host
    if ($LASTEXITCODE -ne 0) { $script:failures += "$a -> $b" }
}

Convert-Docx "$t\complex.docx" "$out\complex_rt.docx"
Convert-Docx "$out\complex_rt.docx" "$out\complex_rt2.docx"
Convert-Docx "$t\unsupported.docx" "$out\unsupported_rt.docx"
# bookmarks sitting between paragraphs (built from complex.docx)
if (-not (Test-Path "$t\bodylevel.docx")) {
    Push-Location $t; & $py (Join-Path $t "make_bodylevel.py"); Pop-Location
    if ($LASTEXITCODE -ne 0) { throw "make_bodylevel.py failed" }
}
Convert-Docx "$t\bodylevel.docx" "$out\bodylevel_rt.docx"
Compare-Docx "$t\bodylevel.docx" "$out\bodylevel_rt.docx"
Compare-Docx "$t\complex.docx" "$out\complex_rt.docx"
Compare-Docx "$out\complex_rt.docx" "$out\complex_rt2.docx"   # second generation must be fully stable
Compare-Docx "$t\unsupported.docx" "$out\unsupported_rt.docx"
# sections, headers/footers with pictures and PAGE/NUMPAGES fields (Phase 3)
Convert-Docx "$t\headers.docx" "$out\headers_rt.docx"
Convert-Docx "$out\headers_rt.docx" "$out\headers_rt2.docx"
Compare-Docx "$t\headers.docx" "$out\headers_rt.docx"
Compare-Docx "$out\headers_rt.docx" "$out\headers_rt2.docx"   # second generation must be fully stable
# comments (Phase 4): untouched comment parts stay byte-identical; second generation fully stable
Convert-Docx "$t\comments.docx" "$out\comments_rt.docx"
Convert-Docx "$out\comments_rt.docx" "$out\comments_rt2.docx"
Compare-Docx "$t\comments.docx" "$out\comments_rt.docx"
Compare-Docx "$out\comments_rt.docx" "$out\comments_rt2.docx"
# footnotes and endnotes (Phase 4): untouched notes parts must stay byte-identical
Convert-Docx "$t\notes.docx" "$out\notes_rt.docx"
Convert-Docx "$out\notes_rt.docx" "$out\notes_rt2.docx"
Compare-Docx "$t\notes.docx" "$out\notes_rt.docx"
Compare-Docx "$out\notes_rt.docx" "$out\notes_rt2.docx"   # second generation must be fully stable
# tracked changes: insertions/deletions by two authors, deleted field, nested deletion, rPrChange, paragraph-mark deletion,
# revisions in a table (Phase 4)
Convert-Docx "$t\revisions.docx" "$out\revisions_rt.docx"
Convert-Docx "$out\revisions_rt.docx" "$out\revisions_rt2.docx"
Compare-Docx "$t\revisions.docx" "$out\revisions_rt.docx"
Compare-Docx "$out\revisions_rt.docx" "$out\revisions_rt2.docx"   # second generation must be fully stable
# fields (Phase 5): TOC with PAGEREF entries, DATE/PAGE/NUMPAGES, SEQ captions, REF/PAGEREF, bookmarks, unknown and nested fields
Convert-Docx "$t\fields.docx" "$out\fields_rt.docx"
Convert-Docx "$out\fields_rt.docx" "$out\fields_rt2.docx"
Compare-Docx "$t\fields.docx" "$out\fields_rt.docx"
Compare-Docx "$out\fields_rt.docx" "$out\fields_rt2.docx"   # second generation must be fully stable
# styles and multilevel lists (Phase 5): untouched styles.xml / numbering.xml stay byte-identical
Convert-Docx "$t\styles.docx" "$out\styles_rt.docx"
Convert-Docx "$out\styles_rt.docx" "$out\styles_rt2.docx"
Compare-Docx "$t\styles.docx" "$out\styles_rt.docx"
Compare-Docx "$out\styles_rt.docx" "$out\styles_rt2.docx"   # second generation must be fully stable
# tables (Phase 5): styled/merged/nested tables keep their table, row and cell properties; second generation stable
Convert-Docx "$t\tables.docx" "$out\tables_rt.docx"
Convert-Docx "$out\tables_rt.docx" "$out\tables_rt2.docx"
Compare-Docx "$t\tables.docx" "$out\tables_rt.docx"
Compare-Docx "$out\tables_rt.docx" "$out\tables_rt2.docx"   # second generation must be fully stable
# picture layouts: floating pictures keep their wp:anchor drawings; second generation stable; schema-valid
Convert-Docx "$t\pictures.docx" "$out\pictures_rt.docx"
Convert-Docx "$out\pictures_rt.docx" "$out\pictures_rt2.docx"
Compare-Docx "$t\pictures.docx" "$out\pictures_rt.docx"
Compare-Docx "$out\pictures_rt.docx" "$out\pictures_rt2.docx"   # second generation must be fully stable
dotnet run --project (Join-Path $t "Validator") -v q -- "$out\pictures_rt.docx" "$out\pictures_rt2.docx"
if ($LASTEXITCODE -ne 0) { throw "Schema validation failed (pictures)" }
# shapes: Word-style shapes, text boxes and groups keep their drawings; second generation stable; schema-valid
Convert-Docx "$t\shapes.docx" "$out\shapes_rt.docx"
Convert-Docx "$out\shapes_rt.docx" "$out\shapes_rt2.docx"
Compare-Docx "$t\shapes.docx" "$out\shapes_rt.docx"
Compare-Docx "$out\shapes_rt.docx" "$out\shapes_rt2.docx"   # second generation must be fully stable
dotnet run --project (Join-Path $t "Validator") -v q -- "$out\shapes_rt.docx" "$out\shapes_rt2.docx"
if ($LASTEXITCODE -ne 0) { throw "Schema validation failed (shapes)" }
if ($failures.Count -gt 0) { throw "Round-trip preservation failed: $($failures -join '; ')" }
Write-Host "All tests passed"
