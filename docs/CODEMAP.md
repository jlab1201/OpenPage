# OpenPage code map

Read this before exploring. Paths are relative to the repo root; line counts are approximate (many `MainWindow.*.cs` files are >1000 lines, so grep a symbol and read only that range).
`MainWindow` is one `partial class` spread over `MainWindow.*.cs`. Every file starts with a `/* ... */` design comment, so read the first 40 lines of a file for its design notes.

## Tools and test assets (not shipped)
- `tests\fixtures\README.md`: sample PDFs / .docx (watermarks, headers, passwords, scans, forms, encrypted .docx). `tests\*.docx` (+ `make_*.py`): older .docx samples.
- Inspection CLI `tests\PdfInspect` (ops / text / render / diff / info / gen), commands in the fixtures README.
- `tests\run-group.ps1 <group>|all [-Retry] [-NoBuild]`: prints only failures, totals, exit code. `tests\run-tests.ps1`: full pipeline. `tests\Validator`: schema / round-trip / PdfPig checks used by run-tests.
- Self-test entry: `OpenPage.exe --selftest <folder>` -> `MainWindow.SelfTest.cs` `RunSelfTest` (writes `<folder>\selftest.log`, `Step(name, Func<bool>)`). Other CLI modes in `App.xaml.cs`: `--convert in out`, `--pdf-render-test pdf png`, `--screenshot`, `--dialogshot`, `--perf`.

## Self-tests (each is `partial void SelfTestX(step, folder)`)
`OPENPAGE_SELFTEST_ONLY=<group>` runs only: `shapes`, `pdf`, `pdfedit`, `pdfperm` (`MainWindow.PdfPermTest.cs`: PDF permission flags need the verified owner password - Remove password, convert, print, view-only Edit as PDF; `PdfEditSession.CanModify/CanPrint/CanExtract`, `PdfAnalyzer.EnsureMayExtract`), `docxprotect` (`MainWindow.DocxProtectTest.cs`: .docx editing restrictions honoured - read-only until the protection password is verified, Remove password only with it), `objects`, `watermark`, `password`, `merge`, `readmode`, `atomicsave`, `inputlimits` (`MainWindow.InputLimitsTest.cs`: hostile .docx fixtures vs `DocumentDocxLimits.cs`), `fonturi` (`MainWindow.FontUriTest.cs`: font-location names -> `Document\SafeFonts.cs`, DTDs -> `Document\SafeXml.cs`, XML element cap, link schemes -> `Document\SafeLinks.cs`), `pwsave` (`MainWindow.PwSaveTest.cs`: encrypted PDFs are never autosaved; Edit as PDF saves keep the open / owner passwords, `Document\PdfEdit\PdfUserPassword.cs`), `pdflimits` (`MainWindow.PdfLimitsTest.cs`: hostile PDFs / encrypted .docx vs `Document\Pdf\PdfLimits.cs`, CompoundFile, OoxmlDecryptor). `reviewfix` (`MainWindow.ReviewFixTest.cs`: AtomicFile keeps user .bak, FileFormats.Save refusals, shape text paste fonts, `Document\SafeImages.cs`, `AppData.IsInstalledCopy` in `Services\AppSettings.cs`). `docxshapes` (`MainWindow.DocxShapesTest.cs`: VML horizontal rules `v:rect o:hr` from .docx drawn as lines by `ReaderOpaque.cs` `HorizontalRule`, saved verbatim, PDF export; fixture `docx_vml_hr.docx`). `picresize` (`MainWindow.PicResizeTest.cs`: resize / rotate handles of pictures). Everything else runs only in the full run (called in this order from `MainWindow.SelfTest.cs` ~L426-455).
| File | Hook | Group | Covers |
|---|---|---|---|
| MainWindow.SelfTest.cs | RunSelfTest | full | typing, formatting, lists, save/reopen, recovery orphans (core editing) |
| MainWindow.PdfTest.cs | SelfTestPdfImport | `pdf` | PDF -> editable document (PDFsharp-made `pdfin_*.pdf`: Text/Columns/Lists/Table/Images/Multipage/Encrypted/Scanned/Vectors/Ragged/Script/Layout/Large) |
| MainWindow.PdfEditTest.cs | SelfTestPdfEdit | `pdfedit` | Edit as PDF: `PdfEditTestFiles` (MainPdf, EncryptedPdf, Scanned) |
| MainWindow.WatermarkTest.cs | SelfTestWatermark | `watermark` | Watermark Remover; `WatermarkTestFiles` (Mixed, Search, Running, TaggedFooter, Docx) |
| MainWindow.PasswordTest.cs | SelfTestPassword | `password` | PDF / .docx passwords; `PasswordTestFiles` (test-only OOXML encryptor, CFB writer) |
| MainWindow.DocxProtectTest.cs | SelfTestDocxProtect | `docxprotect` | .docx editing restrictions: hash check, read-only lock, Enter Password, Remove password only with the password (fixtures `docx_protected*.docx`, `docx_writeprotect_pw.docx`) |
| MainWindow.PdfMergeTest.cs | SelfTestPdfMerge | `merge` | Merge PDFs: range parsing, merge order / rotation / bookmarks, passwords, dialog logic (uses `testsixtures`) |
| MainWindow.SaveCrashTest.cs | SelfTestSaveCrash | `savecrash` | Save / Save As PDF / print path (XPS) / File > Print preview on `tests\shapes.docx`; injected print/preview failures (`PaginatorFaultForTest`) must show an error message, not reach the crash handler |
| MainWindow.ObjectsTest.cs | SelfTestObjects | `objects` | move handles, PDF Insert Picture/Shapes/Signature, signature store |
| MainWindow.SignatureTest.cs | SelfTestSignature | `signature` | stroke smoothing, signature import (`Document\SignatureImport.cs`), signature store, dialogs |
| MainWindow.PicResizeTest.cs | SelfTestPicResize | `picresize` | picture handles (in line, wrapped, in front, behind) at rotations / flips / zooms: preview, no reflow, cursors, margins, cancel, undo, read-only, .docx; also the in-text picture drag steps |
| MainWindow.PdfPicTest.cs | SelfTestPdfPic | `pdfpic` | pictures in PDFs keep all pixels: JPEG bytes / PNG pixels + transparency for every picture kind, ICC / CMYK / turned photos, XPS handed to printers, Print to the built-in PDF printer (routing, page range, cancel, errors), Edit as PDF |
| MainWindow.ShapesTest.cs | SelfTestShapes | `shapes` | Insert > Shapes, Shape Format, shapes in files / PDF export |
| MainWindow.Integration.cs | SelfTestIntegration | full | Phase 5 features together, writes `integ_*.docx` |
| MainWindow.Export.cs | SelfTestPdf | full | direct PDF export checks (`pdf_*.pdf`) |
| Pages / Sections / Ruler / Comments / Revisions / Notes / HeaderFooter / UndoRepair / Styles / Tables / Fields / Proofing / Backstage / Help(Release) / Fixes / PictureLayout / Theme / TableMove | SelfTestPages ... | full | tests live at the bottom of the same-named `MainWindow.<Feature>.cs` |

## docx read / write
- `Document\DocxReader.cs` (+ `DocxReader{Comments,Fields,Notes,Pictures,Revisions,Sections,Shapes,Styles,Tables}.cs`, `ReaderOpaque.cs`, `ReaderMetafile.cs`): `DocxReader.Load(path[, password, out encrypted])` -> `LoadedDocument` (FlowDocument + `PageSetup`).
- `Document\DocxWriter.cs` (+ `DocxWriter{Comments,Fields,Notes,Pictures,Revisions,Sections,Shapes,Styles,Tables}.cs`): `DocxWriter.Save(FlowDocument, PageSetup, path, sourcePackage, ...)`.
- `Document\DocxPreserver.cs` (partial `DocxWriter`): `SavePreserving`, keeps untouched parts of the source package byte-identical. `EmbeddedRepair.cs`: re-attaches embedded elements after undo/redo. `Ooxml.cs`: snapshots / opaque elements.
- `Document\FileFormats.cs`: `Load` / `Save` dispatch by extension (.docx .rtf .txt .pdf), `LoadedDocument`. `Templates.cs`: New-document templates. `CoreProperties.cs`: File > Info properties.
- Feature models: `StyleOps.cs`/`DocStyles.cs`/`TableStyles.cs`, `TableOps.cs`, `ListOps.cs`, `FieldOps.cs`/`TocBuilder.cs`, `NoteOps.cs`, `RevisionOps.cs`/`Review.cs`, `CommentOps.cs`, `SectionOps.cs`/`Sections.cs`, `PictureLayout.cs`, `Shapes\` (`ShapeModel`, `PresetGeometry`, `ShapeRenderer`), `DocSearch.cs`/`FindOptions.cs`/`WordPattern.cs`, `Formatting.cs`, `DocHelpers.cs`.

## Layout / page view
- `MainWindow.Pages.cs`: "Print Layout": one RichTextBox, pages are drawn around it; `RepaginateNow`, `RefreshHeadersFooters`, `CaretPageGeometry`. `Document\DocHelpers.cs` `LayoutPadding` pushes text past page boundaries.
- `MainWindow.ReadMode.cs`: Read Mode (View > Read Mode, F11, status bar button): `EnterReadMode` / `ExitReadMode` (save and restore window state, visibilities, pane widths, zoom, scroll), `ReadModeKey` (called first in `Window_PreviewKeyDown`), fading top bar, self-test group `readmode` (`SelfTestReadMode`). `PdfEditView.ReadOnly` blocks PDF editing.
- `Controls\PageLayer.cs`: `PageInfo`, `PageBackLayer`, `PageFrontLayer` (pages, margins, headers/footers, gaps). `MainWindow.Sections.cs` + `Document\SectionOps.cs`: sections, columns, orientation. `MainWindow.HeaderFooter.cs` + `Controls\HeaderFooterEditLayer.cs`: header/footer editing.
- `MainWindow.PictureLayout.cs` (+`Controls\FloatingPictureLayer.cs`, `FloatingPicturePaginator`): wrapped / floating pictures. Frame, resize and rotation handles of every selected picture: `Controls\ShapeEditLayer.cs` (`ResizePicture`, `PicturePreview`), fed by `UpdatePictureChrome` / `UpdateShapeChrome`, applied by `ApplyPictureRect` / `RotatePictureTo`. `MainWindow.Tables.cs` / `TableMove.cs`: tables. `MainWindow.Ruler.cs` + `Controls\Ruler.cs`. `MainWindow.Notes.cs`: footnotes. `MainWindow.Theme.cs` + `Services\Theme.cs`: light/dark.

## PDF import (PDF -> editable Word-style document)
- `MainWindow.Pdf.cs`: open mode choice (`Dialogs\PdfOpenDialogs.cs`: `PdfOpenChoiceDialog`, `PdfPasswordDialog`, `PdfOpenMode`).
- `Document\PdfReader.cs`: `PdfReader.Load(path, password)`, `Analyze`, `Build`, `WithoutWatermarks`. `Document\Pdf\`: `PdfAnalyzer` (document level), `PdfPageAnalyzer` (page elements, lines, columns, lists, tables, header/footer detection), `PdfFontMap`, `PdfShapes`/`PdfVectors` (vector drawing), `PdfModel` (`PdfPasswordException`, runs, styles). `PdfLimits` (file size, decompression-bomb scan `Validate`, bounded `Unfiltered`, `RunWithLargeStack`; `PdfLimitException`). Uses PdfPig for text and PDFsharp for objects.

## Merge PDFs
- `Document\SafePaste.cs`: `SafePaste.Attach(box)` / `OnPasting` cleans pasted RTF/XAML (font locations via `SafeFonts`, link schemes via `SafeLinks`); attached by `EmbeddedRepair.Attach` and `PdfEditView`. `Document\PdfEdit\PdfUserPassword.cs`: `Matches(bytes, password)` tells whether a password is the PDF user (open) password, used by `PdfEditWriter` to keep it on save.
- `Document\PdfEdit\PdfMerger.cs`: `PdfMergeInput`, `PdfMerger.TryParseRanges` ("1-3, 5, 8-"), `PageCount` (throws `PdfPasswordException`), `Merge` (PDFsharp Import; per-file bookmark + source outline nested).
- `Dialogs\PdfMergeDialog.cs`: `PdfMergeDialog` (list, add / remove / move / drag, drag files in, passwords), `PdfMergeEntry`.
- `MainWindow.PdfMerge.cs`: `MergePdfsInteractive` (PDF tab Merge button `PdfMergeButton`, File > Export > Merge PDFs in `MainWindow.Backstage.cs`), `MergePdfsTo` (worker thread, Save As rule: never overwrite an input).

## PDF export
- `Document\PdfExport.cs`: `PdfExport.Write(DocumentPaginator, path, PdfExportInfo)` (PDFsharp; outline, links, font embedding); `MainWindow.Export.cs` (Save as PDF, `Dialogs\PdfSaveDialog.cs`). `Document\PdfJpeg.cs`: when a JPEG goes in as its own bytes (`DocHelpers.OriginalBytes`). `MainWindow.PrintPdf.cs`: printing to the built-in PDF printer (`IsPdfPrinter`) writes the PDF with this exporter, its driver recompresses pictures.

## PDF edit session / writer ("Edit as PDF": the file stays a PDF)
- `MainWindow.PdfEdit.cs` (UI commands, `ConvertPdfModeToWord`, `PdfPagePaginator`, shapes/colors), `Controls\PdfEditView.cs` (1950 lines: page view, selection, text editing, objects, signatures).
- `Document\PdfEdit\PdfEditSession.cs`: `OpenAsync`, `ReloadAsync`, `RenderNow`, `RequestText`, `BuildEditedAsync`, `VerifyOwnerPasswordAsync`; worker thread owning the Windows renderer (`WinPdf.cs`: `WinPdfDocument.Load/Render/PageSize`, Windows.Data.Pdf over COM).
- `PdfEditDocument.cs` (blocks + states + layout per block), `PdfEditModel.cs` (`TextContent`, `PdfTextLine`, styles), `PdfTextBlocks.cs` (lines -> paragraphs/blocks), `PdfTextScanner.cs` (glyph map from content streams; `PdfFontInfo`, `GlyphRef`), `PdfContentLexer.cs` (`ContentOp`, tokenizer; reuse it before writing a new parser).
- `PdfEditWriter.cs`: `BuildDocument(original, password, edits)`, `RemoveProtection`, `IsEncrypted`, `VerifyOwnerPassword`, `OpenForChanges`, `SaveUnprotected`; `PdfPageEdits` = per-page edit list.

## Watermarks
- `Document\PdfEdit\PdfWatermarks.cs` (1400 lines): `WatermarkScan.Detect(bytes, password)` -> candidates (kinds: tagged artifact, layer (OCG), annotation, picture, text, vector; `WatermarkCategory`, score), `Search`, `LinesOn`/`HitTest`/`Pick` (preview hover box and click to pick: per-line turned quads, per-page code groups), `ListLineGroups` (Detect lists hidden / repeated / per-page-code lines no candidate covers, "less likely"), `ListSampledLine` (dialog's background white-on-white sampling), `Remove(bytes, password, selected)`, `PreviewPage`, `ParsePages`.
- `MainWindow.Watermark.cs`: PDF Remove Watermark flow, `WatermarkPreviewer`, `RemoveDocxWatermarks` (Word VML `PowerPlusWaterMarkObject` in headers), Design > Watermark insert. `Dialogs\WatermarkDialog.cs`: `WatermarkDialog`, `WatermarkRow`, `WatermarkDialogOutcome`. `PdfReader.WithoutWatermarks`: removal option in PDF import.

## Passwords / OfficeCrypto
- `Document\OfficeCrypto\`: `CompoundFile` (CFB reader), `OoxmlDecryptor` (`IsEncryptedPackage`, `Decrypt(cf, password)`, Agile + Standard, dataIntegrity HMAC checked, `DecryptAsync`; throws `DocumentPasswordException`), `DocxProtection` (`Read` -> `DocxProtectionInfo`, `Verify` against the stored hash (legacy key + salted spin hash, transitional and strict attributes), `RemoveRestrictions(package, verifiedPasswords)` for w:documentProtection / writeProtection; window side: `IsEditLocked`, `UnlockProtection`, `ApplyEditLock` in `MainWindow.Password.cs`). The encryptor exists only in tests (`PasswordTestFiles`, copied to `tests\PdfInspect\Enc.cs`).
- `MainWindow.Password.cs`: opening encrypted files, `StartRemovePassword`, `_openedWithPassword`, `_editRestricted`. PDF passwords: `PdfEditWriter` + `PdfPasswordDialog`; File > Info "Protected" row in `MainWindow.Backstage.cs`.

## Backstage (File menu)
- `MainWindow.Backstage.cs` (1630 lines): `ShowBackstage`, `OnBackstageNavigate`, `BuildHomePage/NewPage/OpenPage/InfoPage/SaveAsPage`, `SaveFormats`, `SaveCoreProperties`, `SelfTestBackstage`. `Controls\BackstageView.cs` (shell), `BackstagePrint.cs` (print pane, `SubsetPaginator`), `BackstageThumbnails.cs`. `Dialogs\OptionsDialog.cs`: Options.

## AutoRecover / session / settings
- `Services\Recovery.cs`: `Recovery` (writes the AutoRecover copy), `FindOrphans`, `Discard`. `MainWindow.Session.cs`: `InitSession`, `OfferRecovery`, `OpenRecovered`, `Autosave`, `OnSaved`, `RememberRecent`, `EndSession`. Autosave timer: `MainWindow.Backstage.cs` ~L1230-1260 (`AutosaveMinutes`).
- `Services\AppSettings.cs` (`AppSettings.Load/Save/AddRecent`, `UseFolder`; data in `OpenPage-data` next to the exe), `Services\CrashHandler.cs`, `Services\Log.cs`, `Services\SignatureStore.cs`.

## Dialogs (`Dialogs\`)
`FontDialog`, `ParagraphDialog`, `StyleDialog`, `TableDialogs`, `FieldDialogs` (Field/Toc/Caption...), `FindReplaceWindow` + `FindFormatDialogs`, `LinkDialog`, `InputDialog`, `Pickers` (colors, table grid, symbols), `PictureLayoutDialog`, `FormatShapeDialog`, `SignatureDialog`, `WatermarkDialog`, `PdfOpenDialogs`, `PdfSaveDialog`, `OptionsDialog`, `WordCountDialog`(+Language), `SpellingPane`, `PrintPreviewWindow`.

## Other feature files
`MainWindow.xaml(.cs)` (ribbon, shell, open/save commands), `MainWindow.Editing.cs` (RibbonCommands), `Lists`, `Fields`, `Comments` + `Controls\CommentsPane.cs`, `Revisions`, `Proofing` (spelling), `Search` (navigation pane), `Styles` + `Controls\StylesPane.cs`, `Shapes` + `Controls\ShapeEditLayer.cs`, `Signature` (+ `Document\SignatureInk.cs`), `PictureDrag`, `Help` (User Guide viewer, release checks), `Fixes`, `UndoRepair`.

## Build / release
`OpenPage.csproj` (`tests\**` excluded from compile; packages: Open XML SDK, PDFsharp-WPF, PdfPig, System.Drawing.Common), `build-release.ps1` (zip = exe + README.txt + LICENSE + THIRD-PARTY-NOTICES only, so `tests\` and `docs\CODEMAP.md` are never shipped).
