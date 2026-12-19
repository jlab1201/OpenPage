# Test fixtures and inspection tool

Open and edit these by hand (OpenPage, or the CLI below) instead of writing new samples. All are small (<140 KB), deterministic, and use only test passwords.
Passwords: user / open password `openpage`; owner password `owner-openpage`.
The self-tests do NOT use these files (they generate their own in `tests\out`). Older .docx samples: `tests\*.docx` (generators `tests\make_*.py`).

## Files (all 612x792 pt unless noted)
| File | Contents | Password | Exercises |
|---|---|---|---|
| pdf_watermark_diagonal.pdf | 3 pages, body text, big red transparent diagonal "CONFIDENTIAL" (ExtGState alpha, rotated text) | none | Watermark Remover (text watermark), Edit as PDF |
| pdf_header_footer_logo.pdf | 3 pages, header "Acme Quarterly Report - Confidential" + logo image + rule, footer "Page n of 3" | none | header/footer detection on import, running-header removal |
| pdf_30pages_sections.pdf | 30 pages, header section title changes every 5 pages (Section 1: Overview ...), 28 pt bold centred headings, footer "Page n of 30" | none | header vs big body heading discrimination, repeated-text detection, large doc speed |
| pdf_tagged_pagination.pdf | 1 page, header + diagonal "DRAFT COPY" in `/Artifact /HF0 BDC` (Pagination), footer in `/Artifact <</Subtype /Footer>> BDC`, unembedded Helvetica | none | tagged-artifact watermark / header / footer detection |
| pdf_stamp_logo.pdf | 2 pages, red rotated "APPROVED" boxed stamp (vector + text), logo image, "Acme Corp" text | none | stamp/logo graphic with text as watermark, picture + vector detection |
| pdf_hidden_text.pdf | 5 pages, a visible "Marker ..." line each; p1 white-on-white, grey-on-same-grey-box, 1 pt and `3 Tr` (invisible) text; p2 `/CropBox [60 60 552 732]` with text outside it; p3-5 `/Rotate` 90/180/270 | none | Watermark Remover "Hidden from view" signals, preview outline on cropped / rotated pages |
| pdf_page_codes.pdf | 4 pages, body text, see-through red diagonal "CONFIDENTIAL" and, under it at the same spot, a 9 pt code that changes per page (QXK-7341, MWP-2208, BNV-5917, RTG-0462) | none | Watermark Remover hover box (smallest item under the pointer), click to pick, per-page code grouping |
| pdf_xobject_annots.pdf | 3 pages, body text, a plain form XObject `/Fm0` drawn at (380, 600) on every page with dark upright 10 pt "Archive set B" (scores low), and a `/FreeText` annotation "Checked by records office" (appearance stream) at [380 300 560 330] on every page | none | Watermark Remover listing of form XObjects and repeated text box annotations ("less likely"), their removal |
| pdf_user_password.pdf | 1 page "Secret paragraph to edit.", RC4/AES per PDFsharp default | open: `openpage`, owner: `owner-openpage` | password prompt, wrong password, Remove password |
| pdf_owner_permissions.pdf | 1 page "Restricted but readable."; print / modify / extract / annotate denied | owner only: `owner-openpage` (opens without a password) | permissions-only PDF, owner-password prompt |
| pdf_user_password_restricted.pdf | 1 page "Secret and restricted paragraph."; print / modify / extract / annotate denied | open: `openpage`, owner: `owner-openpage` | open password AND restrictions: view-only Edit as PDF, Remove password / Convert / Print need the owner password (`pdfperm` group) |
| pdf_split_text.pdf | 1 page, unembedded Helvetica, sentences split across many Tj / TJ ops (kerning, Td moves, one word per op, two BT blocks, per-char TJ) | none | `PdfTextScanner` / block detection, find & replace across ops |
| pdf_scanned.pdf | 1 page, a single grayscale image of ruled "text" bars, no text layer | none | scanned PDF handling (import choice, no-text messages) |
| pdf_form_bookmarks.pdf | 3 pages; AcroForm text field `full_name`, checkbox `subscribe`, combo `country` (no appearance streams, NeedAppearances); outline: Application form, Chapter 2 (+ child), Chapter 3 | none | forms and bookmarks survive edit/convert |
| docx_encrypted_agile.docx | 6 paragraphs, OOXML Agile encryption (AES-256, SHA-512, version 4.4) | `openpage` | Open with password, Remove password |
| docx_encrypted_standard.docx | same text, Standard encryption (AES-128, version 3.2) | `openpage` | same, Standard path |
| docx_protected.docx | 6 paragraphs, `w:documentProtection` (edit=readOnly, enforced) + `w:writeProtection` | none | protection without a password: opens read-only, Edit Document / Remove password need no password |
| docx_protected_pw.docx | 6 paragraphs, `w:documentProtection` readOnly, enforced, transitional hash (cryptAlgorithmSid 14 = SHA-512, 100000 spins) | `openpage` (protection password) | read-only until the password is entered; Remove password only with it (`docxprotect`) |
| docx_writeprotect_pw.docx | 6 paragraphs, `w:writeProtection` (password to modify), strict-form hash (algorithmName SHA-256, 50000 spins) | `openpage` (password to modify) | same, password to modify |
| docx_protected_unknown.docx | 6 paragraphs, `w:documentProtection` forms, enforced, MD2 hash (cryptAlgorithmSid 1) | none that can be checked | unverifiable protection: stays read-only, never removed |
| docx_bomb.docx | 1 paragraph, but `word/document.xml` is 40 MB of whitespace (about 40 KB zipped, ratio far over 100:1) | none | zip bomb: refused with the "too large or malformed" message (`DocxLimits`) |
| docx_deep_tables.docx | 100 tables nested in each other's cells, then an "After tables" paragraph | none | nesting guard (64 levels): opens, deeper content dropped |
| docx_deep_xml.docx | 3000 nested content controls (`w:sdt`) around one paragraph | none | XML depth limit (500): refused, no stack overflow |
| docx_font_location.docx | font names with a WPF font location (`file://127.0.0.1/...#Arial`, `\\127.0.0.1\...#Evil Sans`) in run rFonts, docDefaults, theme major/minor fonts and a bullet level | none | `fonturi` group: every font falls back to the default, no FontFamily with a location / base URI |
| docx_vml_hr.docx | 4 text paragraphs with VML horizontal rules between them (`w:pict/v:rect o:hr="t"`): full-width gray 1.5pt, 50% centred blue 3pt (`o:hrpct="500"`), full-width in a 1" indented paragraph | none | `docxshapes` group: rules drawn as lines (not "Shape" placeholders), saved back verbatim, exported to PDF |
| docx_huge_image.docx | "Before picture", a valid 12000 x 12000 1-bit PNG (144 MP, about 2 KB zipped), "After picture" | none | image pixel cap (100 MP): picture becomes a placeholder, the document opens |
| signature_ink.png | 900 x 400 px, white paper with faint grey noise, dark-blue pen strokes (loop + wavy underline) in x 200..700, y about 150..330 | none | signature import: background removal, ink crop, size cap (`signature` group) |
| signature_huge.png | valid 8000 x 8000 1-bit PNG (64 MP, a few KB) | none | signature import refuses over 50 MP (`signature` group) |
| pdf_flate_bomb.pdf | 1 page; its content stream is 600 MB of spaces compressed twice (`[/FlateDecode /FlateDecode]`), 1.6 KB on disk. Don't open it with `pdfi text` | none | decompression bomb: refused by `PdfLimits.Validate` (convert and Edit as PDF), `pdflimits` group |
| pdf_flate_bomb_ascii85.pdf | `pdf_flate_bomb`, but the twice-compressed data is ASCII85-encoded on top (`[/ASCII85Decode /FlateDecode /FlateDecode]`: Flate isn't the first stage), a few KB. Don't open it with `pdfi text` | none | the bomb check decodes the ASCII stage, then measures the Flate stages (`PdfLimits.Validate` / `Unfiltered`), `pdflimits` group |
| pdf_huge_image.pdf | 1 page, "Before/After the huge picture" text around a 12000 x 12000 1-bit image XObject (144 MP, 18 MB decoded) | none | declared image size checked before decoding: picture skipped, text converts; bounded `PdfLimits.Unfiltered` |
| pdf_hostile_fonts.pdf | 1 page, Type0 `/Hostile-W` (Identity-H, /W with 4000 overlapping 0..65535 ranges) and `/Hostile-CMap` (embedded CMap with 6000 unclosed `begincodespacerange`) | none | `PdfTextScanner` /W cap and linear CMap scan |
| pdf_extreme_page.pdf | 1 page of 3 x 14400 pt (4800:1) with one blue line | none | render bitmap clamp (`PdfEditView.RenderPixelSize`, session render) |
| pdf_deep_nesting.pdf | 1 page whose /Resources hold an array nested 50000 levels deep | none | parsing on the large-stack thread (no StackOverflow) |
| docx_cfb_loop.docx | `docx_encrypted_agile`, but the directory's FAT chain points at itself | `openpage` | `CompoundFile` chain cycle refused |
| docx_encrypted_tampered.docx | Agile (SHA-512), one byte of EncryptedPackage flipped | `openpage` | dataIntegrity HMAC check refuses it |
| docx_encrypted_bad_hashsize.docx | Agile with `hashSize="4096"` (SHA-512 is 64) | `openpage` | invalid hashSize refused |
| docx_encrypted_huge_spin.docx | Agile with `spinCount="5000000"` | `openpage` | spinCount cap (1,000,000) refused at once |

## Inspection CLI (tests\PdfInspect; terse, capped output)
Run through the wrapper (builds itself only when stale, own output folder, never touches OpenPage's bin): `powershell -File tests\pdfi.ps1 <cmd> ...`
Option `-p <password>` anywhere; without it the fixture password `openpage` is tried automatically when a file needs one.
- `ops <pdf> <page> [--from N] [--max N] [--op Tj,TJ]` content-stream operators with index (default max 150, then "truncated" hint).
- `text <pdf> [page] [--max N]` text runs: `p1 x= y= font size "text"` (PDF units, y up, default max 60; runs split at font/size/baseline changes, not at Tj boundaries).
- `render <pdf> <page> <out.png> [dpi]` Windows' PDF renderer, the one the app uses (default 72 dpi). Open the PNG with the Read tool.
- `diff <a.png|a.pdf[:page]> <b...> [--out d.png] [--tol 16]` changed pixel count + bbox (PDFs render at 72 dpi); exit 1 if different.
- `info <pdf|docx>` pages, encryption, permissions, fonts, images, annotations, bookmarks, form fields; docx: counts, fonts, `documentProtection`; encrypted docx reports Agile/Standard and inspects the decrypted package.
- `gen [folder]` regenerates every file above.

Regenerate: `powershell -File tests\pdfi.ps1 gen tests\fixtures`   (generator: `tests\PdfInspect\Fixtures.cs`; PDFsharp + Open XML SDK + copy of the test-only encryptor in `Enc.cs`).
Direct exe after a build: `tests\PdfInspect\bin\out\pdfinspect.exe <cmd> ...`. To add a fixture: add a method + one `Save(...)` line in `Fixtures.Generate`, rerun gen, add a row here.
Not part of the release: `OpenPage.csproj` excludes `tests\**` and `build-release.ps1` zips only the exe and text files.
