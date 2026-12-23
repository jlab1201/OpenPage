# Changelog

All notable changes to OpenPage. The newest version is first. For what OpenPage does, see [README.md](README.md) and [docs/UserGuide.md](docs/UserGuide.md).

- Unreleased (after 1.8.0): **Better picture resizing and rotating.**
  - The page stays still while you drag a picture's handles, and a see-through preview follows the mouse. The new size applies when you let go, as one undo step; Esc cancels.
  - The frame, handles and resize arrows of a rotated or flipped picture turn with it, and a rotated picture is no longer cut off after resizing.
  - Pictures have side handles to stretch them and a handle to rotate them (Shift: 15° steps).
  - Resizing, rotating, deleting or undoing a large photo no longer freezes the window for seconds, and neither does the spelling check after an edit.
  - Resize handles on shapes apply the change when the mouse button is released.
- Unreleased (after 1.8.0): **Full picture quality in PDFs.**
  - Printing to Microsoft Print to PDF keeps your pictures exactly as they are. Its driver used to compress them again, which blurred fine detail and colors; OpenPage now asks for the file name and writes the PDF itself. Page ranges work as before. Other printers print as before.
  - Printing a PDF that is open for editing to Microsoft Print to PDF keeps its real text and pictures instead of turning the pages into images (not for password-protected or restricted PDFs).
  - JPEG photos go into PDFs as their original files, so Save as PDF makes much smaller files with photos (a 4 MB photo used to take about 22 MB). Other pictures are stored without quality loss, as before.
- Unreleased (after 1.8.0): **Saved PDFs open by themselves.**
  - Save As PDF and printing to Microsoft Print to PDF now open the finished PDF in your PDF viewer, as Create PDF already did. Clearing "Open file after publishing" in the Create PDF window turns this off everywhere.
- 1.8.0: **Word horizontal lines and safer printing.**
  - Horizontal lines from Word documents (the older "horizontal line" kind, from Word's Horizontal Line command or pasted HTML) now open as lines instead of gray "Shape" boxes, and are kept on save and PDF export.
  - Printing, Print Preview, Publish as PDF and Save As PDF show an error message instead of closing OpenPage when the printer or driver reports an error.
  - Cancelling a PDF printer's save prompt no longer says "Printing failed".
  - Save, print and export errors are written to OpenPage-data\Logs\openpage.log.
- 1.7.9: **Respecting document protections.**
  - PDFs with permission restrictions are view-only for the actions they forbid until you enter the owner password: editing, printing, converting and copying text. Reading, zooming and searching always work.
  - Remove Password on a restricted PDF, or on a protected Word document, requires its password.
  - A Word document that restricts editing opens read-only until you enter its protection password.
  - Watermark removal is never automatic by default ("Leave out watermarks" is now off), and it always shows the ownership notice.
  - New Acceptable Use policy (ACCEPTABLE_USE.md, included in the download and linked from File › About): use OpenPage only on documents you own or have permission to change; it never cracks or bypasses passwords.
  - Fixed: Remove Password could drop the restrictions of a PDF opened with only its open password.
- 1.7.8: **Security hardening.**
  - Hostile font names in documents and PDFs (names that point at a file or network location) can no longer make OpenPage load fonts from anywhere; they fall back to the default font.
  - XML is read with DTD processing off, so documents cannot pull in external entities.
  - Links are filtered by scheme: only safe kinds (such as web, mail and in-document links) are followed; others are ignored.
  - Size and decompression limits for PDFs and .docx files: zip bombs, huge images and endless streams are refused with a message instead of exhausting memory.
  - Deeply nested PDF and document structures are handled on a large-stack thread or capped, so they can no longer cause a stack overflow.
  - Encrypted .docx files are checked for tampering (the integrity check of the encrypted package) before they open.
  - No plaintext recovery copies are written for encrypted documents.
  - Saving a password-protected PDF, or a PDF with restrictions, keeps them with AES-256 encryption.
  - The uninstaller fix: uninstalling now removes what the installer registered and only offers to delete your settings, never your documents. Installed copies (including per-user installs) keep their data in `%LOCALAPPDATA%\OpenPage`, and the uninstaller cleans it up when you choose to remove settings.
  - Safer saving: saving never deletes your own `.bak` file next to the document. Saving to .docm, .dotx or an unknown extension no longer silently writes plain text; you get a clear error instead.
  - Pasting into shape text is sanitized, and pasted content can no longer load images from the internet or network shares.
  - The PDF bomb check also covers ASCII85 and ASCIIHex filter chains.
  - Merging restricted PDFs requires the owner password.
  - No more hang when closing the window during a PDF operation, and files dropped onto the window are ignored while a PDF operation runs.
  - A failed reload after saving no longer reports the save itself as failed.
  - Neutral wording in a few messages.
- 1.7.7: **Smoother signatures, import from an image, and signatures that are kept.**
  - Drawn signatures are smoothed automatically (jitter and corners from mouse input are rounded off) while you draw and in the saved picture.
  - New **Import from image…** in the signature windows: PNG, JPG, BMP, GIF or TIFF, with the paper made transparent (optional), cropped to the ink, scaled down if very wide and previewed first. Pictures over 50 MB or 50 megapixels are refused with a message.
  - Signatures (drawn or imported) are saved automatically in `OpenPage-data\signatures` (`%LOCALAPPDATA%\OpenPage\signatures` when installed), written safely, up to 20, identical pictures kept once, and stay until you delete them (with a confirmation) in My Signatures. Saved signatures from earlier versions are kept as they are. The uninstaller's "remove settings" option deletes them with the rest of the data folder.
- 1.7.6: **OpenPage look for the File screen, safer uninstall and oversized Word files.**
  - The File screen has OpenPage's own look: a neutral side menu with a teal accent, in light and dark.
  - The uninstaller offers to remove settings and recovery files (default No) and never touches documents. The installer shows the MIT license and has full copyright details.
  - Word files that are oversized, decompression bombs, extremely nested or that contain gigantic images are refused, or opened with placeholders, with a clear message instead of freezing or crashing.
- 1.7.5: **Safer saving and README cleanup.**
  - Documents are now saved safely: the file is written to a temporary copy first, so a crash or full disk can't corrupt the original (.docx, .rtf, .txt).
  - Test-only command-line options are removed from release builds.
  - README cleanup.
- 1.7.4: **Faster Print Preview for PDFs.**
  - Print Preview of a PDF open for editing opens instantly. Pages are drawn in the background as you scroll, instead of all at print quality up front, which could freeze the app for minutes on large PDFs. Printing still uses full quality. Same for the File > Print preview.
  - Remove Watermark preview: the mouse wheel moves between pages (it scrolls within a zoomed page first), new « and » buttons go to the first and last page, Home/End/PageUp/PageDown work, and the buttons no longer wrap around.
- 1.7.3: **Read Mode.**
  - New **Read Mode**: a full-screen reading view with the ribbon and panes hidden and a top bar that fades in. Open it from the View tab > Read Mode, the status-bar icon or F11. Esc or F11 exits.
  - Fixed: Print Preview (and File > Print preview) on a PDF open for editing failed with an "out of bounds" error.
- 1.7.2: **Merge PDFs.**
  - New **Merge PDFs** command (PDF tab > Merge, and File > Export > Merge PDFs): combine PDF files into one new PDF. Add files
    (or drag them in from Explorer), reorder them (Move up / Move down, or drag a row), and type the pages to take from each
    file (such as 1-3, 5, 8-; blank = all). Wrong ranges are flagged in the row, the total page count is shown, and a password-protected
    file asks for its password (cancelling skips it). The open PDF is the first file. Pages keep their size and rotation, each file
    gets a bookmark named after it (its own bookmarks nest under it), the source files are never changed or overwritten, and
    the merge runs in the background with progress. Afterwards you can open the merged PDF.
- 1.7.1: **Watermark Remover and saving without a password.**
  - Open PDF prompt: much shorter. Each choice, "Remember my choice" and "Leave out watermarks" keep just a short label; the longer explanations moved into a round "?" next to each (tooltip on hover or keyboard focus, click for a small popup).
  - Watermark Remover: headers and footers are found across the whole document (tagged ones, or text that recurs in the
    top or bottom band of the pages) and listed once each, unticked. Far fewer per-page items: body items must repeat on
    at least 60% of the pages or look like a watermark, low-confidence items are hidden with a count, and there are at
    most 100 uncertain items. Fewer false positives on body headings. The list is split into four collapsible categories
    (Headers, Footers, Body, Graphics; an empty one shows "None found"), each with its own tick box and count, aligned
    with its items indented underneath; a category holding a ticked item starts open. Each item is one line (its title),
    with a round "?" for its kind, pages and signals. There is a three-state Select all tick box, an "X of Y selected"
    count and a fast virtualized list. The dialog opens at once with a progress indicator while the PDF is scanned in the
    background. A search box searches all text in the PDF and shows only its results (the categories return when the
    search is cleared), each full line once with its pages (ticks stay across searches); graphics with their text count
    as one item; the button is now "Remove Selected". Click an entry (or a search result) to preview it outlined in Before and removed in After; the preview zooms (Fit to 400%, Ctrl+wheel, drag to move), the list and preview split and the Item / Pages columns are resizable and remembered.
  - Watermark Remover, later in 1.7.1: nothing is ticked when the list opens (the likely watermarks are listed first and
    say "likely watermark"; Body starts open; Remove Selected stays off until something is ticked). Pick on Page is
    gone. Search results are the categories' own items (the same rows: one tick, no duplicates, counts always agree);
    text no listed item draws is grouped like the categories group text and added to its category ("found by
    search"); each result has a Header / Footer / Body / Graphic tag and the same signals as other items. Items that
    can't be seen say "Hidden from view" first in their "?" (white on white or the colour of the box behind, render
    mode 3/7, fully transparent, under 1.5 pt, outside the crop box). The red outline in Before fits the text's ink
    (font cap height / x-height / descent) and follows the crop box and /Rotate 90/180/270.
  - Watermark Remover hover box: pointing at text in Before boxes the line under the pointer as its turned quad (a diagonal
    only on its letters; the smallest item wins where they overlap), including hidden text (purple box with a "hidden"
    tag). Clicking it shows its row in the list, opened, scrolled to and highlighted but not ticked ("picked from
    preview" when no listed item draws it); a short code that changes per page at the same spot becomes one item for all
    its pages ("Similar text at the same spot on N pages").
  - Watermark Remover lists everything the hover box can find when it opens (unticked, ordered by score): hidden text even
    on one page (also text in the colour of the plain box or white page behind it, told from the content; over pictures
    the rendered pages are checked in the background), per-page codes as one row each, and text, graphics, form XObjects
    and /FreeText annotations repeated on 2+ pages ("less likely" after the rest). Only visible one-page body text is
    left out.
  - Save without a password: File › Info › Remove Password, and a "Remove password" checkbox in Save As, for protected
    PDFs and Word documents. A PDF that only restricts permissions needs its owner password. Password-protected .docx
    files can now be opened (Agile and Standard AES encryption) and are saved without the password; editing restrictions
    are removed along with the protection. Protected documents are never written to AutoRecover.
- 1.7.0: **Watermark Remover**, mainly for PDFs. In Edit as PDF, **PDF › Remove Watermark** finds watermark
  candidates across the pages - marked content the creator tagged as a watermark (`/Artifact /Watermark`), watermark
  layers (optional content groups named "Watermark" or with `/Watermark` usage), `/Watermark` annotations (stamps are
  offered separately, unchecked), pictures, forms and see-through vector drawings repeated at the same place, and text
  that is diagonal, large, light, see-through or outlined, or says CONFIDENTIAL / DRAFT / SAMPLE / COPY... - and lists
  them with the pages they are on, why they look like watermarks and a before / after preview; the confident ones are
  checked, running headers, footers and logos aren't. **Pick on Page** chooses one by clicking it (the same item is
  found on the other pages); all pages or a page range. The chosen items are neutralised in the page content (text
  becomes pen moves, XObjects and paths go, graphics state kept), watermark annotations are removed and a removed
  layer is switched off; the result is saved as a new file ("name (no watermark).pdf"; writing over the original asks
  first), opened and checked again. **Converting a PDF** leaves the detected watermarks out ("Leave out watermarks" in the
  open dialog, on by default; the message bar names them). **Layout › Watermark › Remove Watermark** removes Word's
  watermark (VML/DrawingML `PowerPlusWaterMarkObject` / `WordPictureWatermark`, or a large picture behind the text) from
  the headers of a .docx. The dialog notes: only remove watermarks from documents you own or have permission to modify.
- 1.6.0: **PDF conversion**: superscripts and subscripts (x², 1st, footnote markers, H₂O, text rise) stay on
  their line in their paragraph, without extra spaces, and are saved as `w:vertAlign` with the text's own size; pictures
  keep their layout: page backgrounds and pictures with text on them float behind the text, stamps in front, pictures
  with text beside them are wrapped (Square, left / right) at their place, standalone ones are in line and aligned. A
  reopened .docx keeps floating pictures wider than the margins at their size, and behind-text pictures show in the page
  margins too. **Move handle**: the selected (or hovered) picture, shape or text box shows a teal square with a four-way
  arrow outside its top-left corner, the same handle tables use (now teal too, `Controls/MoveHandle.cs`); dragging it
  moves the object (one undo step), and floating objects show the move cursor. **Edit as PDF**: Insert **Picture** (PNG,
  JPEG, BMP, GIF), **Shapes** (rectangle, rounded rectangle, oval, line, arrow; Shape group: fill, outline, weight) and
  **Signature** on the PDF tab; they can be selected, moved (also with the move handle), resized from their corners (a
  line from its ends), deleted and undone, and Save writes them into the PDF (images with transparency, vector shapes).
  **Signatures** (Insert › Signature, also on the PDF tab): draw with the mouse, a pen or a finger; strokes are smoothed
  automatically (duplicate points dropped, 1-2-1 averaging, Chaikin, Catmull-Rom Béziers with round caps); each
  signature is saved when it is created as a transparent 3× PNG in `OpenPage-data\signatures` (optional name) and
  inserted from **My Signatures** (delete asks first); in a document it goes in front of the text at the cursor, so it
  can be dragged onto a signature line.
- 1.5.0: renamed from WordClone to OpenPage; settings.json and custom.dic are copied once from an old `WordClone-data` folder.
  The exe is now OpenPage.exe and its data folder `OpenPage-data` (the old folder next to the exe is left untouched). New
  OpenPage logo as the app icon and on File › About (`Assets/logo-source.png`; `tools/make-icon.ps1` builds
  `Assets/app.ico` and `Assets/logo.png` from it) and a teal accent colour; dialog texts, file type names
  ("DOCX Document") and PDF commands ("Convert to editable document") use neutral wording.
- 1.4.1 fixes **Edit as PDF on PDFs printed by Chrome/Edge**: text drawn with Type 3 fonts (how Chromium prints web and
  variable fonts) was locked, so clicking it only selected it; it is now editable, in the font named in the PDF, and
  slanted (synthetic italic) text too. A click on locked text now says why at the mouse instead of selecting it; a
  double-click opens the editor with the word selected; the editor and the preview patches take the page's own colour
  (light text on a dark page stays readable); lines broken on purpose (a heading set on several lines) stay broken while
  editing; new text wraps at the width the replacement font needs. Text detection: "ll", "ee"... are no longer mistaken
  for fake-bold duplicates, word spaces are found next to kerned or letter-spaced text, bullets drawn as shapes start a
  new block, and fonts with generic names ("CIDFont+F1" from Microsoft Print to PDF) use the embedded font's own name.
  The self-test drives editing with real Win32 mouse/keyboard messages and checks PDFs made by Edge and Microsoft Print to
  PDF when they are on the PC.
- New in 1.4.0: **Edit as PDF (keep layout)**. Opening a PDF offers a choice (Edit as PDF, the default, or Convert to
  editable document) with "Remember my choice", which replaces the old conversion notice; File › Options › General ›
  "When opening a PDF" resets it. In PDF mode a **PDF** ribbon tab (Edit Text, Add Text, Delete, font/size/B/I/colour,
  Find/Replace, Zoom, Convert, Save) replaces the document tabs; pages render with Windows' built-in PDF
  renderer (Windows.Data.Pdf), the recognisable text is edited in place, and Save rewrites only the text operators of
  the edited text in the PDF's content stream and draws the new text with an embedded font subset. Save As › PDF writes
  a copy, Save As › .docx converts the edited PDF; print and export use the edited PDF. See "Editing PDFs".
- Also new in 1.4.0 (made after 1.3.0 was packaged, first released now): in **converted PDFs**, vector graphics come
  along as editable floating shapes (lines, rectangles, rounded rectangles, ovals and freeforms with their colours,
  widths, dashes, caps and joins) and charts or diagrams made of many paths as one picture; page margins are inferred
  from the dominant text edges (balanced when the PDF's are, snapped to common values such as 1"). Shape outlines keep
  a line cap and join (`a:ln cap`, `a:round` / `a:bevel`) when read from and saved to Word files.
- New in 1.3.0: **open PDF files** and edit them: the PDF is converted into paragraphs, headings,
  lists, tables and pictures; Save goes to Save As with DOCX Document first, and Save As has a **PDF** type. Encrypted
  PDFs ask for their password; scanned pages come in as pictures. Reading uses PdfPig (Apache-2.0), now bundled.
- New: **Insert › Shapes** and the **Shape Format** tab (see Shapes above); shapes and text boxes in Word files are now
  editable.
- New: the **Picture Format** tab with text wrapping, positions, z-order, alignment, rotation, size and alt text, and
  floating pictures from Word files (see Pictures above); the **light/dark theme** with Switch Modes.
- Tables inserted in a list item or a table cell fit the space there instead of running past the margin or the cell;
  saved tables record the full text width (the column widths add up to it), so they reopen identical.
- New tables start exactly on the left margin and end exactly on the right margin (they never take the indents of the
  paragraph they are inserted at); the table move handle; a paragraph is always kept after a table; Split Table with
  Ctrl+Shift+Enter; dragging in-line and wrapped pictures.
- The color bars of Text Highlight Color, Font Color, Shading and Pen Color sit under their icons instead of covering
  them.
- The vertical ruler follows the page in view (it used to stay on the cursor's page after scrolling away).
- Ribbon tabs switch on the first click.
