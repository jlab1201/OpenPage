# Developing OpenPage

Build, test and reference notes, plus the full feature list. For a short overview see the [README](../README.md); for using the app see the [user guide](UserGuide.md).

![OpenPage editing a document](screenshots/editor-light.png)

## Free forever

- **No account, no sign-in, no ads, no tracking, no subscriptions.**
- **Works offline.** OpenPage never connects to the internet.
- **Open source (MIT).** Read it, build it, change it.
- **Portable or installed.** Run the single `OpenPage.exe` from anywhere (a USB stick works), or use the optional installer.

## Highlights

### Edit PDFs directly

Open a PDF and choose **Edit as PDF**: the pages stay exactly as they are, and you click the text you want to change, drag it to move it, add text, pictures, shapes and signatures, then save the PDF. Prefer a normal document? **Convert to editable document** turns the PDF into text that reflows, with its lists, tables, pictures and shapes.

![A PDF open for editing](screenshots/pdf-edit.png)

### Remove watermarks (from documents you own or have the right to modify)

**PDF › Remove Watermark** scans every page and lists what looks like a watermark: marked watermark layers, repeated logos and pictures, diagonal or see-through text such as CONFIDENTIAL or DRAFT, and more. You tick what to remove and see before and after previews. The same detection can leave watermarks out when you convert a PDF.

![Watermark removal dialog with before and after previews](screenshots/watermark-removal.png)

### More for PDFs

- **PDF viewer**: read pages at any zoom, search the text, and use full-screen **Read Mode** (F11).
- **Headers and footers**: running headers, footers and page numbers are recognised, so they stay out of your text when you convert a PDF.
- **Password-protected and restricted PDFs**: open them with the password. A PDF's permission restrictions (printing, copying, changes) are respected: each forbidden action, and saving a copy without the protection, needs the owner password. Saving a protected PDF keeps it protected (AES-256).
- **Forms and scanned PDFs**: form fields and bookmarks survive editing, and scanned pages are kept as pictures.
- **Merge PDFs**: combine files, pick page ranges, reorder by dragging; you get one PDF with a bookmark per file.

### A full document editor

- **Opens and saves `.docx`** and keeps everything it does not edit (styles, comments, tracked changes, equations, charts) exactly as it was. Also opens `.rtf` and `.txt`.
- Ribbon, real pages with rulers, styles, lists, tables, pictures, shapes, headers and footers, footnotes, table of contents, fields, comments, track changes, find and replace, spelling and Print Preview.
- **Password-protected `.docx`** files open with their password, and you can save a copy without it. A `.docx` with an editing restriction opens read-only until its protection password is entered.
- **Signatures**: draw one or import it from an image, and it is saved for next time.

![The same document in the dark theme](screenshots/editor-dark.png)

### Comfortable and safe

- **Light and dark theme**, or follow Windows.
- **Crash recovery**: unsaved work is saved every 2 minutes, and OpenPage offers it back after a crash. Recovery copies of password-protected documents are never written unencrypted.
- **Hardened against hostile files**: size and decompression limits and safe parsing for PDFs and `.docx` files (see the [changelog](../CHANGELOG.md)).

More detail: the [user guide](UserGuide.md), the [feature list](#features) below and the [changelog](../CHANGELOG.md).

## Download and install

Get the latest release from the [Releases](https://github.com/jlab1201/OpenPage/releases) page:

- **Portable zip** (`OpenPage-<version>-win-x64.zip`): unzip anywhere and run `OpenPage.exe`. It is one self-contained file (about 61 MB) that needs nothing else on 64-bit Windows 10 or 11. It never writes to the registry, and your settings, recent files and recovery copies live in an `OpenPage-data` folder next to it (or in `%LOCALAPPDATA%\OpenPage` if that folder is not writable).
- **Setup** (`OpenPage-<version>-setup.exe`): installs to Program Files (one administrator prompt), adds OpenPage to "Open with" and Default apps for documents and PDFs, and uninstalls cleanly.

**Verify your download.** Each release has a `SHA256SUMS` file. Compare it with `Get-FileHash <file>` in PowerShell before you run anything.

**Unsigned.** OpenPage is not code-signed, so Windows SmartScreen may warn the first time you run it: click **More info**, then **Run anyway**. The first launch takes a second or two longer while OpenPage unpacks its native libraries to `%TEMP%\.net\OpenPage`.

A smaller framework-dependent zip needs the [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0) installed.

Ways to open a document:
- **File › Open** (Ctrl+O)
- Drag a `.docx`, `.rtf`, `.txt` or `.pdf` file onto the window (for a PDF you choose between editing it as a PDF and converting it)
- Drag a file onto `OpenPage.exe`, or run `OpenPage.exe "C:\path\file.docx"`

## Build from source

You need the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) (`winget install Microsoft.DotNet.SDK.8`) on Windows.

```powershell
powershell -ExecutionPolicy Bypass -File build-release.ps1 -SkipTests
```

This writes `dist\OpenPage.exe`, `dist\OpenPage-<version>-win-x64.zip` and `SHA256SUMS.txt`. See [Build from source (detailed)](#build-from-source-1) below for more options.

## Tests

Self-tests are grouped by feature. Run one group (for example the watermark tests) with:

```powershell
powershell -ExecutionPolicy Bypass -File tests\run-group.ps1 watermark
```

`tests\run-group.ps1 -List` shows the groups, and `tests\run-tests.ps1` runs everything. Ready-made test PDFs and documents are described in [tests/fixtures/README.md](../tests/fixtures/README.md).

---

# Reference

## System requirements

- 64-bit Windows 10 or 11.
- No .NET install needed for the self-contained build (`dist\OpenPage.exe`). Only the framework-dependent zip needs the .NET 8 Desktop Runtime.

## Features

| Tab | What's there |
|---|---|
| **File** | Opens the full-window **backstage** (Alt+F): **Home** / **New** (Blank document and templates: Single spaced, Letter, Report, Résumé, Meeting notes), pinned and recent files, **Open**, **Info** (document properties, Inspect Document), **Save** / **Save As**, **Print** (printer, copies, page ranges such as "1-3,5", orientation, live preview), **Export** (Create PDF, Change File Type), **Close**, **Options**, **About**, **Help**. Esc or the back arrow returns to the document |
| **Home** | Paste (and Keep Text Only)/Cut/Copy, Format Painter, font and size, grow/shrink, bold/italic/underline/strikethrough, subscript/superscript, highlight and font colors, clear formatting, bullets and numbering (with styles), **Multilevel List** gallery (1. 1.1. 1.1.1., heading numbering, Define New Bullet), indent, alignment, line spacing, the **Styles** gallery with the document's own styles (live previews) and the **Styles pane** (Modify, New Style, Update to Match Selection, Select All instances, Delete, Clear All), Find (the navigation pane's search box; its ▾ menu has Advanced Find, Replace and Go To), Replace, Select All. The small arrows in the Font, Paragraph and Styles group corners open the **Font** and **Paragraph** dialogs and the Styles pane |
| **Insert** | Page break, tables (hover grid picker), pictures (with resize), **Shapes** (a gallery of about 150 shapes grouped by kind: lines and arrows, rectangles, basic shapes and the text box, block arrows, equation shapes, flowchart, stars and banners, callouts), links, **Bookmark**, **Cross-reference**, **Header / Footer** (edit, remove), **Page Number** (top or bottom of page left/center/right, "Page X of Y", at the cursor, remove), **Quick Parts › Field...** (PAGE, NUMPAGES, DATE, TIME, FILENAME, AUTHOR, SEQ, REF, PAGEREF... or any field code), **Date & Time** (with "Update automatically", which inserts a DATE field), symbols |
| **Layout** | Margins, orientation, page size (Letter, Legal, A4, A5, Executive), **Breaks** (page break; section breaks Next Page, Continuous, Even Page, Odd Page), paragraph spacing |
| **References** | **Table of Contents** ▾ (Automatic Table 1/2, Custom Table of Contents, Remove), **Add Text** ▾ (heading level of a paragraph), **Update Table** (page numbers only or entire table); **Insert Footnote**, **Insert Endnote**, **Next Footnote** ▾ (next/previous footnote or endnote), **Show Notes**; **Insert Caption** (Figure / Table / Equation or your own label, above or below), **Cross-reference** (to a heading, bookmark, figure or table: its text, label and number, or page number) |
| **Review** | **Spelling & Grammar** (F7: the Spelling pane), **Word Count**, **Language** ▾ (Set Proofing Language); **New Comment**, Delete ▾ (this comment or all), Previous / Next comment, **User Name**, **Show Comments**, **Track Changes**, display (All Markup / Simple Markup), **Accept** ▾ / **Reject** ▾ (this change, all changes, and move to next), Previous / Next change |
| **View** | Print Preview, **Ruler**, **Navigation Pane** (Headings, Pages and search Results tabs), spell check toggle, zoom, **Theme** ▾ (Light, Dark, Use system setting) and **Switch Modes** (dark page) |
| **Table Design** | Shown (tinted) while the cursor is in a table: **Table Style Options** (Header Row, Total Row, Banded Rows, First Column, Last Column, Banded Columns), the **Table Styles** gallery (built-in styles and the document's own), **Shading**, border style / width / **Pen Color**, **Borders** ▾, **Borders and Shading** |
| **Table Layout** | Also shown in a table: Select ▾, View Gridlines, **Properties**; Delete ▾, Insert Above / Below / Left / Right; **Merge Cells**, **Split Cells**, **Split Table**; **AutoFit** ▾, row height and column width, Distribute Rows / Columns; cell **Alignment** (9 positions), **Cell Margins**; **Sort**, **Repeat Header Rows**, **Convert to Text** |
| **Picture Format** | Shown (tinted) while a picture is selected: Reset Picture, **Alt Text**, **Position** ▾ (in line or 9 positions with square wrapping), **Wrap Text** ▾ (In Line with Text, Square, Tight, Through, Top and Bottom, Behind Text, In Front of Text; Move with Text / Fix Position on Page), **Bring Forward** ▾ / **Send Backward** ▾ (forward, to front, in front of text; backward, to back, behind text), **Align** ▾ (to the page or the margins), **Rotate** ▾ (90° left/right, flip vertical/horizontal), Layout..., height and width, Size... (the **Layout** dialog: position, text wrapping, size and rotation) |
| **Shape Format** | Shown (tinted) while a shape is selected: Insert Shapes (common shapes, the full gallery, **Edit Shape › Change Shape**, Text Box), **Shape Styles** (theme quick styles), **Shape Fill** (colors, No Fill, gradients), **Shape Outline** (colors, No Outline, weight, dashes, arrows), **Shape Effects** (shadow, glow), **Text Direction**, **Align Text** (top / middle / bottom), Edit Text, the same **Arrange** commands as pictures (Position, Wrap Text, Bring Forward / Send Backward, Align, Rotate, Layout...), height and width, **Format Shape...** (fill and line, effects, text box margins, size and rotation) |
| **Header & Footer** | Shown (tinted) only while a header or footer is being edited: Header / Footer / Page Number menus, Date & Time, Pictures, Go to Header / Go to Footer, Previous / Next section, **Link to Previous**, **Different First Page**, **Different Odd & Even Pages**, Header from Top / Footer from Bottom, Close Header and Footer |

You also get:
- **Real pages**: the document is shown page by page with its margins, headers and
  footers, and the status bar shows the real page count. Page breaks and section breaks start new pages (an Odd/Even
  Page section break adds a blank page when needed), and printing, PDF and Print Preview use exactly the same page
  breaks.
- **Headers and footers, edited in place**: double-click the top or bottom margin of a page (or use Insert › Header /
  Footer). The body is dimmed and the header or footer becomes editable right on the page, with a label such as
  "First Page Header -Section 2-" and "Same as Previous" when the section reuses the previous section's header. All
  Home tab formatting, paste, pictures, links, symbols and date & time work there, with its own undo. Page numbers
  (PAGE / NUMPAGES fields) show the right number on every page. Press Esc, double-click the body, or click **Close
  Header and Footer** to go back to the text. A section uses the previous section's headers until you turn
  off **Link to Previous**, the first page of a section can have its own header (**Different First Page**) and even
  pages can have their own (**Different Odd & Even Pages**, whole document).
- **Comments** (Review › New Comment, Ctrl+Alt+M): comments the selection (or the word at the cursor) and opens a
  card in the comments pane to the right of the pages. Each card holds a thread (the comment and its replies), sits
  next to its text and is linked to it by a highlight; click a card to select the text, or put the cursor in the text
  to activate its card. Type in the card with all Home tab formatting; **Reply**, **Resolve** / **Reopen** (a resolved
  thread is dimmed) and **Delete** are on the card; Delete ▾ (this comment or all) and Previous / Next are on the Review
  tab. Comments carry your name and initials (from Windows; change them with Review › **User Name**, which Track
  Changes uses too). Turn off Review › Show Comments to hide the pane; a small icon then marks each comment. Deleting
  the commented text hides its comment, and Undo brings it back.
- **Footnotes and endnotes**: References › Insert Footnote (Ctrl+Alt+F) / Insert Endnote (Ctrl+Alt+D) puts a
  superscript number at the cursor and moves the cursor into the new note. Footnotes are shown at the bottom of the page
  that holds their number, under a short line and above the footer (the page's text makes room for them, so a paragraph
  whose note doesn't fit moves to the next page together with its note); endnotes follow the end of the text. Numbers
  update by themselves (1, 2, 3… for footnotes, i, ii, iii… for endnotes, or the document's own number format). Click a
  note to edit it in place with all Home tab formatting, links and its own undo; press Esc or click the text to go back.
  Double-click a number in the text to open its note, or the number of a note to go back to the text; hover a number to
  read the note. Deleting the number deletes the note (Undo brings both back). Printing and PDF show the notes too.
- **Rulers** (View › Ruler): the horizontal ruler shows the margins and the indents of the paragraph at the cursor
  (also inside table cells, lists and headers/footers); drag the markers to change indents or margins. The vertical
  ruler shows the top and bottom margins of the current page. Inches or centimeters follow your Windows region.
- **Track Changes** (Review tab, Ctrl+Shift+E): while it's on, what you type is marked as inserted and what you
  delete stays in place, struck through, until someone accepts or rejects it. Inserted text is
  underlined and deleted text struck through in each author's color, with a change bar in the left margin (**All
  Markup**; **Simple Markup** shows only the bars). Hover a change to see who made it and when. **Accept** / **Reject**
  (this change, all changes, or the change and move to the next one) and **Previous** / **Next** are on the Review tab;
  Accept Change / Reject Change are also on the right-click menu. Changes carry your name (from Windows, or Review ›
  User Name). Tracked changes in Word files are kept when you save, and printing shows them as marked.
- **Styles** (Home › Styles, Ctrl+Alt+Shift+S for the Styles pane): the gallery and the pane show the document's own
  styles, including custom paragraph, character and linked styles; the current style follows the cursor. **Modify
  Style** changes every paragraph using the style (direct formatting is kept), **New Style** creates one from the
  selection, **Update to Match Selection** copies the selection's look into the style, **Select All N Instance(s)**
  selects every use of a style. Each of these is one undo step, style sheet included.
- **Multilevel lists**: numbered and bulleted lists keep their list definitions (1. / 1.1. / 1.1.1., a) i), custom
  bullets, numbering linked to heading styles), drawn in front of each item. Tab / Shift+Tab at the start of a list item
  change its level (Alt+Shift+→ / ← work anywhere, also in table cells); **Restart Numbering**, **Continue Numbering** and
  **Set Numbering Value** are on the right-click menu.
- **Tables**: the Table Design and Table Layout tabs appear while the cursor is in a table. Table styles
  render with header row, banding, first column and total row options, cells can be merged and split, rows get a height
  and repeat as header rows, cell text can be aligned vertically, columns resized by dragging their borders, and a
  table sorted or converted to text and back. Tab / Shift+Tab move between cells (Tab in the last cell adds a row),
  also in a list inside a cell; Ctrl+Tab types a tab character in a cell. Hovering over a table shows a
  **move handle** outside its top-left corner: click it to select the table, drag it to move the table before or after
  another paragraph (one undo step). A table always has a paragraph after it to type into (also at the end of the
  document); Enter at the start of a table that begins the document adds a paragraph above it, and **Ctrl+Shift+Enter**
  splits the table (Split Table).
- **Fields, table of contents, captions and cross-references**: fields from Word files (PAGE, NUMPAGES, DATE, SEQ,
  REF, PAGEREF, TOC...) show their result, can be updated (**F9** for the field at the cursor, Ctrl+A then F9 for all;
  updating a table of contents asks for page numbers only or the entire table) and deleted like one character (the
  first Delete selects the field). **Shift+F9** shows the code of the field at the cursor, **Alt+F9** all codes; the
  field holding the cursor is shaded gray. References › Table of Contents builds a TOC from the headings (also custom
  heading styles) with dot leaders and links; captions number themselves; cross-references and bookmarks update with F9.
- **Find & Replace** (Ctrl+H, Ctrl+G for Go To): **More >>** has Match case, Find whole words only, Use wildcards
  (Word-compatible syntax: `?`, `*`, `[a-z]`, `<`, `>`, `{n,m}`, `@`, `\(...\)` with `\1` in Replace), match prefix/suffix,
  ignore punctuation and white space, **Format** (font, paragraph, style, highlight; for Find and for Replace) and
  **Special** (^p, ^t, ^l, ^m, ^g, ^f, ^& ...). Replace All is one undo step and tracked when Track Changes is on.
  **Ctrl+F** opens the search box of the navigation pane: every match is highlighted and listed with its context in
  the **Results** tab (▲ ▼ step through them); the **Pages** tab lists the pages. Go To jumps to a page, section,
  line, bookmark, comment, footnote, endnote, field, table, graphic, equation or heading.
- **Proofing**: **F7** opens the Spelling pane (Not in Dictionary / Repeated Word; Ignore Once, Ignore All, Add to
  the dictionary, Change, Change All, Delete). Added words go to a custom dictionary in `OpenPage-data`. The status
  bar shows a proofing icon and the language; Review › Language marks text as another language or as "do not check".
  **Word Count** (Review tab or a click on the status bar's word count) counts pages, words, characters, paragraphs and
  lines, optionally with text boxes, footnotes and endnotes; tracked deletions and field codes don't count.
- **Right-click menu**: spelling suggestions (and Add to Dictionary), accept/reject a tracked change, cut/copy/paste,
  edit/open/remove links, update / edit field and toggle field codes, list numbering commands, table commands (insert,
  delete, merge/split, properties), picture size, Font, Paragraph and Styles.
- **Pictures with text wrapping** (Picture Format tab): click a picture to select it, then drag its corner handles to
  resize it (proportions are kept). The **Layout Options** button next to a selected picture offers the wrap styles at
  once. Square / Tight / Through / Top and Bottom pictures sit at the left, center or right with text
  flowing around them; **Behind Text** and **In Front of Text** pictures float over the page and can be dragged to a new
  place (the anchor moves to the paragraph under it). A behind-text picture is selected by clicking where
  there is no text, or with **Ctrl+click** anywhere on it. In-line pictures can be dragged to another place in the text
  (a drop caret follows the mouse), and Square / Tight / Through / Top and Bottom pictures can be dragged to another
  paragraph and to the left, center or right of the column. Floating pictures in Word files now float instead of sitting
  in the text, keep their position, wrapping and order when saved, and print and export to PDF where they are on screen.
  The right-click menu has Wrap Text, Bring to Front, Send to Back, Size and Position and Edit Alt Text.
- **Shapes** (Insert › Shapes): pick a shape, then drag on the page with the crosshair (Shift: square / 15°
  lines, Esc cancels) or click for a 1" × 1" shape. New shapes float In Front of Text with the default document theme style (blue
  fill #4472C4, 1 pt #2F528F outline, white text). Select with a click, drag to move (four-way arrow), resize with the 8
  handles (a line has 2 end handles), rotate with the rotation handle, change a shape's proportions with its yellow
  adjust handles (corner radius, arrow heads, callout pointer...), nudge with the arrow keys, Delete to remove; each change
  is one undo step. Double-click, type, or right-click › Add Text to edit the text in place with all Home tab formatting,
  top / middle / bottom alignment and internal margins. Wrapping, z-order, position, alignment, rotation, the Layout
  Options button, dragging and the right-click menu are shared with pictures. The geometry of every shape comes from the
  standard's preset formulas (ECMA-376 presetShapeDefinitions: guides, adjust values, handles, text rectangle) evaluated
  by a small engine, so shapes and their adjust values round-trip with Word; shapes and text boxes made in Word open
  editable, and print and export to PDF where they are on screen (behind or in front of the text).
- **Light and dark theme** (View › Theme › **Theme** ▾, or File › Options › General): **Light**, **Dark**
  or **Use system setting** (the default: follows Windows' "Choose your default app mode" and switches as
  soon as you change it there). The theme applies at once, without a restart, and is remembered. Dark turns the ribbon,
  File backstage, status bar, panes, rulers, dialogs, menus, combo boxes, scroll bars and tool tips dark; the page stays
  white, as it prints. **Switch Modes** (Dark theme only) shows the page dark with light text instead. It only changes
  the screen: the document's colors, saving, printing, PDF and undo are not affected.
- **PDF export without a printer** (File › Export › Create PDF): the PDF is written directly (PDFsharp), with
  selectable, searchable text and the fonts embedded (only the characters used), bookmarks from the headings and
  clickable links, using the same page breaks as the screen. "Open file after publishing" opens it when done. If the
  direct export fails, OpenPage offers to print to Windows' "Microsoft Print to PDF" instead.
- **Editing PDFs as PDFs** (new in 1.4.0): opening a PDF asks "Edit as PDF (keep layout)" (the default) or "Convert to
  editable document", with "Remember my choice". Edit as PDF shows the real pages (Windows' own PDF renderer) with every
  picture, line and graphic intact; click recognisable text to edit it in place in its font, size and colour, drag
  text to move it, add text boxes, delete blocks, change font/size/bold/italic/colour, Find and Replace, undo/redo.
  Ctrl+S writes the edits into the PDF (only the edited text changes; everything else stays byte-for-byte the same).
  See "Editing PDFs" below.
- **Converting PDF files** (new in 1.3.0): the other choice converts a PDF into an
  editable document: paragraphs, headings, fonts, bold/italic, sizes, colours, alignment,
  indents, lists, ruled tables, pictures, page size, margins and page breaks. Save makes a new `.docx` (the PDF is never
  overwritten); Save As also offers PDF. Lines, boxes, circles and other drawings become editable shapes, and dense
  drawings such as charts become pictures. See "Converting PDF files" below.
- **Watermark Remover** (new in 1.7.0): PDF › Remove Watermark lists the watermarks found in a PDF (tagged watermarks,
  watermark layers and annotations, repeated see-through pictures and drawings, diagonal / light / CONFIDENTIAL-style
  text) with a before / after preview, or picks one by clicking it, and saves the cleaned PDF as a new file; converting a
  PDF leaves detected watermarks out; Layout › Watermark › Remove Watermark cleans Word documents. See "Editing PDFs".
- **Templates** (File › New): Blank document, Single spaced, Letter, Report, Résumé and Meeting notes, each with a
  drawn preview; they open as a new untitled document.
- **Options** (File › Options): user name and initials, Theme, ruler and measurement units, spelling as you type, default
  proofing language, custom dictionaries, AutoRecover on/off and interval, default save format and folder, number of
  recent files, default font and size. **About** shows the version, the data folder and the third-party notices.
- **Built-in user guide**: **F1** opens the guide as an untitled document (in a new window if the current one holds a
  document); its headings appear in the Navigation Pane, and it can be searched, printed or saved like any document.
- **Autosave and crash recovery**: unsaved work is autosaved every 2 minutes (AutoRecover, adjustable in Options). If
  OpenPage hits an unexpected error, it first saves the unsaved work of every window for recovery, writes a crash
  report to `OpenPage-data\Logs\crash-<time>.txt` (version, Windows version and the last 40 command names, never
  document text) and shows a dialog with Copy details, Open log folder, Continue and Close. If OpenPage or Windows
  crashes outright, the next launch offers to restore the work. Warnings go to `Logs\openpage.log` (kept under 1 MB).
- **Remembers** window size and position, zoom, navigation pane, spell check, Theme and Switch Modes, pinned files and recent files (12 by
  default, set in Options).
- Unlimited undo/redo (pictures and the Word content OpenPage keeps, such as equations, fields and bookmarks, come
  back too), Ctrl+click to follow links, word and character count, page indicator, Ctrl+mouse wheel zoom, and an
  unsaved-changes prompt.

Earlier changes: see [CHANGELOG.md](../CHANGELOG.md).

### Keyboard shortcuts

| Shortcut | Action | Shortcut | Action |
|---|---|---|---|
| Ctrl+N / O / S | New / Open / Save | F12, Ctrl+Shift+S | Save As |
| Alt+F | File backstage | Ctrl+P | File › Print (settings and live preview) |
| F1 | User guide | Ctrl+F | Search in the navigation pane |
| Ctrl+H | Find and Replace | Ctrl+G | Go To (page, section, line, bookmark, heading...) |
| Ctrl+B / I / U | Bold / Italic / Underline | Ctrl+Shift+X | Strikethrough |
| Ctrl+= / Ctrl+Shift+= | Subscript / Superscript | Ctrl+Space | Clear formatting |
| Ctrl+] / Ctrl+[ | Font size ±1 pt | Ctrl+Shift+> / < | Next / previous font size |
| Ctrl+L / E / R / J | Align left / center / right / justify | Ctrl+Shift+L | Bullets |
| Ctrl+Alt+1 / 2 / 3 | Heading 1 / 2 / 3 | Ctrl+Shift+N | Normal style |
| Ctrl+K | Insert link | Ctrl+Enter | Page break |
| Ctrl+Z / Ctrl+Y | Undo / Redo | F3 | Find next (in Find window) |
| Ctrl+D | Font dialog | Ctrl+Alt+Shift+S | Styles pane |
| Ctrl+Shift+V | Paste as text only | Esc | Cancel Format Painter; close the header/footer or note |
| Ctrl+Alt+F | Insert footnote | Ctrl+Alt+D | Insert endnote |
| Ctrl+Shift+E | Track Changes on/off | Ctrl+Alt+M | New comment |
| F7 | Spelling pane | F9 | Update fields (selection, or the field at the cursor) |
| Shift+F9 | Show/hide the code of the field at the cursor | Alt+F9 | Show/hide all field codes |
| Tab / Shift+Tab | List level down/up at the start of a list item; next/previous table cell | Alt+Shift+→ / ← | List level down/up (also in table cells) |
| Ctrl+Tab | Tab character in a table cell | Ctrl+Shift+Enter | Split Table (in a table) |

## File formats

| Format | Open | Save |
|---|---|---|
| DOCX document `.docx` (also `.docm`, `.dotx`) | ✅ | ✅ `.docx` |
| Rich Text `.rtf` | ✅ | ✅ |
| Plain text `.txt` | ✅ | ✅ |
| PDF `.pdf` | ✅ edited as a PDF with its layout kept, or converted into an editable document (you choose; see below) | ✅ Edit as PDF: Save writes the edited PDF, Save As › PDF a copy. Other documents: File › Export › Create PDF or Save As › PDF (direct export, no printer needed; "Microsoft Print to PDF" as a fallback) |
| Legacy Word 97–2003 `.doc` | ❌ save it as `.docx` in another program first | – |

### Editing PDFs

Opening a PDF (File › Open, Recent, drag and drop, the command line) asks how to open it (`Dialogs/PdfOpenDialogs.cs`):
**Edit as PDF (keep layout)**, the default, or **Convert to editable document** (see "Converting PDF files" below), with
**Remember my choice** (stored as `PdfOpenMode` in `settings.json`; File › Options › General › "When opening a PDF" sets
it back to "Ask every time" or to either choice). In PDF mode **Convert** on the PDF tab switches at any
time, carrying the edits along.

How it works (`MainWindow.PdfEdit.cs`, `Document/PdfEdit/`, `Controls/PdfEditView.cs`):

- **Rendering**: pages are drawn by Windows' own PDF renderer (`Windows.Data.Pdf`, part of Windows 10/11, offline),
  called through its COM ABI (`WinPdf.cs`) so the app stays on `net8.0-windows` without the 25 MB C#/WinRT projection.
  A worker thread renders the visible pages at the zoom × monitor DPI (re-rendered 250 ms after the zoom stops
  changing), keeps only the pages near the view, and analyses the text in the background, so 120+ page files open in
  about a second and scroll smoothly. Pages sit on the canvas with gaps and a shadow; the page
  stays white in the dark theme.
- **Text blocks**: PdfPig's letters are paired with the glyphs found by interpreting the page's content stream
  (`PdfTextScanner.cs`: BT/ET, Tf, Tm, Td, TD, T*, TL, Tc, Tw, Tz, Ts, Tr, q/Q, cm, Tj, TJ, ', ", Form XObjects; codes split
  by the font's encoding), then grouped into lines and paragraph blocks (same font, size and colour, aligned, steady
  line pitch, not across table rules or list markers; `PdfTextBlocks.cs`). Fonts map to installed families
  (`Pdf/PdfFontMap.cs`). Text that doesn't decode to real characters (private-use / control / replacement characters,
  mostly symbols), text inside forms, clipping or invisible text, rotated text and rotated pages are locked:
  a grey dashed outline and "This text can't be edited". Scanned (image-only) pages show a note.
- **Editing**: hover outlines a block; a click edits it in place in a RichTextBox with the block's font, size, colour
  and line pitch, positioned on the original baseline (bold/italic/colour per selection). Drag moves a block, Add Text
  places a new text box, Delete removes the selected block, the Font group formats the selected block (or the
  selection while typing), Find/Replace (Ctrl+F / Ctrl+H) searches all pages and Replace edits the blocks. Every change
  is one undo step (Ctrl+Z / Ctrl+Y). After a change the page is shown from an in-memory one-page PDF with the edits,
  rendered by the same renderer, so the preview is exactly what Save writes.
- **Pictures, shapes and signatures** (PDF tab › Insert): an inserted object is a new block whose state holds a
  `PdfObject` (picture bytes or shape kind, rectangle in user space, fill, outline, weight), so selection, the move
  handle, Delete and undo/redo work as for text. The view draws the objects over the page preview; Save draws them
  on top of the page with PDFsharp (pictures as image XObjects, a PNG's alpha as a soft mask; shapes as paths).
  Objects can't be added to rotated pages.
- **Layout of edited text**: lines whose text didn't change keep their original glyphs; when the edited text still fits
  the same lines only the changed lines are redrawn on their baselines (alignment and justification kept); otherwise
  the rest of the paragraph wraps again within the block's width. Single-line blocks grow to the right.
- **Saving** (`PdfEditWriter.cs`): the file is opened with PDFsharp in Modify mode; for each edited page every
  text-showing operator that drew a removed glyph is rewritten as a TJ that keeps the other glyphs and replaces the
  removed ones with the exact negative-kerning advance (glyph widths from the font's /Widths or /W, PdfPig's advances for
  fonts without a width table), so no other text moves. Every other byte of the content stream (paths, images,
  shadings, XObjects, inline images) is copied unchanged; the new text is drawn on top with the mapped installed font,
  embedded as a Unicode subset (searchable). Pages without edits aren't touched. The result goes to a temporary file
  that atomically replaces the PDF (a `.bak` exists only during the swap) and is reloaded. An encrypted PDF is saved
  with the same password. A file with permission restrictions opened without its owner password can't be saved until
  the owner password is given (it is then opened with it, so the restrictions and everything else are kept); an
  unrestricted file that needs its owner password to be modified is rebuilt from its pages (bookmarks and forms aren't
  kept, and a message says so).
- **Ctrl+S** writes the PDF; **Save As › PDF** writes a copy (the open document stays); **Save As › Word / RTF / text**
  converts the edited PDF; **Print**, print preview and **Export › Create PDF** use the edited PDF. The title bar shows
  "name.pdf - OpenPage" with the unsaved-changes dot and the close prompt; the status bar shows "Page X of Y".

- **Remove Watermark** (PDF tab; `MainWindow.Watermark.cs`, `Document/PdfEdit/PdfWatermarks.cs`,
  `Dialogs/WatermarkDialog.cs`): the PDF as it is now (with unsaved edits) is scanned on a worker: tagged watermark
  sections (`BDC /Artifact <</Subtype /Watermark>>` ... `EMC`), watermark layers (`BDC /OC`, XObjects and annotations
  with `/OC`), `/Watermark` and `/Stamp` annotations, XObjects grouped by stream hash and position, runs of vector paths
  grouped by their operators' hash and position, and runs of text (one BT..ET, same angle, size, colour, opacity and
  render mode) grouped by text, angle and size. Groups are scored (diagonal, see-through ExtGState `/ca` `/CA`, light
  colour, large, outlined, centred, watermark words, on most pages) and listed from a threshold; only those with a
  feature ordinary content rarely has are marked "likely watermark" and listed first (nothing is ticked by default).
  Search returns the listed candidate that draws a matching line, or a group of the unlisted lines (same text grouping
  rules), with its place (inside a header / footer / graphic item, else the band) and "Hidden from view" flags (Tr 3/7,
  opacity ~0, < 1.5 pt, outside the crop box; the dialog samples the rendered page for text with no contrast). Outlines
  use per-glyph ink boxes mapped through the crop box and /Rotate (`WatermarkScan.ToView`). Removal rewrites only the affected pages' content: a text-showing
  operator becomes a TJ of the same advance (later text doesn't move), a Do or inline image is dropped, painting
  operators in a watermark section become `n`; q/Q, BT/ET, cm, colours and marked content stay, so nothing else
  changes. Then the result is saved like Save (PDFsharp, password kept) under a new name, reloaded and scanned again.

Limitations: changed and new text uses installed fonts (the PDF's embedded subset can't type new letters), so a redrawn
line can differ slightly from its neighbours; kerning and character-spacing effects of the original aren't reproduced
for redrawn text; underlines, highlights and strike lines drawn as separate shapes stay where they were; superscripts
and table cells are separate blocks; locked text (see above) can't be edited; there is no autosave in PDF mode; a PDF
opened with only its user password loses its outline and forms when saved (a restricted one needs its owner password
to be saved at all, and then keeps everything).

### Converting PDF files

With **Convert to editable document**, a PDF is converted into an editable document, the
conversion runs in the background with the progress in the status bar. `Document/PdfReader.cs` and `Document/Pdf/` use
PdfPig (Apache-2.0) to read the file and its layout analysis (nearest-neighbour words, Docstrum blocks, with a
recursive X-Y cut as fallback), then:

- **Pages**: the most common page size becomes the document's. Margins come from the body text of all pages: the
  left one from the most common line start (indents, list markers and centred lines don't count), the right one from
  the ends of full lines (justified lines, lines that aren't the last of their paragraph); multi-column pages use their
  outer columns. Margins that are nearly equal, or a ragged right edge next to a clear left one, are made equal, and
  values within 3 pt of a common margin (1", 0.75", 1.25", 2 cm, 2.5 cm...) snap to it, so body text has no indent and
  still starts where it did. The running headers' and footers' positions become the header and footer distances. A page
  break separates PDF pages, except where a paragraph clearly runs on (no sentence end, same style, full last line).
  Running headers and footers repeated on most pages, and bare page numbers, are left out.
- **Watermarks**: with "Leave out watermarks" (open dialog, off by default, `PdfConvertRemoveWatermarks` in
  `settings.json`), the watermarks the Watermark Remover finds with high confidence (see "Editing PDFs") are taken out of
  a copy of the file before the analysis, so they don't become text or pictures; the message bar names them.
- **Text**: lines are joined into paragraphs (line spacing, indents, font changes, short last lines); multi-column pages
  are read column by column; words hyphenated at a line end are joined ("exam-" + "ple"), conservatively; alignment
  (left, centre, right, justified), left and first-line indents, space before and line spacing are detected.
- **Runs**: font (PostScript names such as `ABCDEF+Arial-BoldMT`, `TimesNewRomanPSMT`, Helvetica, Times-Roman,
  Courier, Calibri, Cambria map to installed families, with a similar font as fallback), size, bold, italic, colour,
  superscript/subscript (smaller text raised or lowered against the line's main baseline, by a moved text matrix or by
  text rise `Ts`, also a few letters of the same size raised by text rise; they keep the size of the line's text, so
  `w:sz` is the body size and the run is shown smaller), underline and strikethrough (from rules drawn under or through
  words). Markers the block segmentation put in a block of their own, and line pieces it cut apart around them, are
  joined back into their line.
- **Headings**: short standalone lines clearly larger than the body text get Heading 1-3 (by size), bold lines at body
  size the next level; the PDF's own look is kept as direct formatting.
- **Lists**: bullets (• ◦ ▪ - * ...) and 1. / a) / i. / (a) markers with a hanging indent or a neighbour item become
  lists, nested by marker position.
- **Tables**: ruled tables (lines or thin rectangles forming a grid with its outer border drawn) become tables with the
  text in the cells, merged cells and cell shading; anything uncertain stays as paragraphs.
- **Pictures**: PNG and JPEG images at their displayed size, laid out as they sit on the page: alone between paragraphs
  → in line, its paragraph aligned left / centre / right like the picture; text flowing beside it → Square wrapping,
  aligned to the margin it touches (or at its offset from the page edge), at its height on the page, with the gap to the
  text as wrap distance and anchored where the text beside it starts (the paragraph around it stays one paragraph);
  words on it or a page-size picture → floating at its place relative to the page, Behind Text (a background, a
  picture with a printed caption) or, when the PDF paints it after those words (a stamp, a signature), In Front of
  Text. A scan under its own invisible OCR text is left out. Tiny images, image masks, JBIG2/JPEG 2000 and undecodable
  colour spaces are skipped.
- **Drawings**: every other vector path becomes an editable floating shape at its place on the page (positions relative
  to the page, anchored to the nearest paragraph of that page; filled shapes behind the text, outlines in front; they
  never move the text): a straight segment → a Line (flipped for its direction), a rectangle → Rectangle, a rectangle
  with arcs at the corners → Rounded Rectangle, four arcs → Oval, anything else (polylines, polygons, curves, arrows) →
  a freeform with the path's own geometry (`a:custGeom`). Stroke colour and width, dash (the nearest preset dash), cap,
  join and fill come along. Groups of 40 or more touching paths (charts, diagrams) become one picture rendered at 200 dpi
  together with the words inside them; page backgrounds and white-only paths are left out. On pages with drawings the
  paragraphs keep their vertical gaps so the text stays next to its graphics. Only pictures that can't be decoded
  produce the "Some graphics could not be converted" note.
- **Encrypted** PDFs: OpenPage asks for the open password when there is one. A PDF whose permissions deny copying its
  content is converted only with its owner password (`PdfAnalyzer.EnsureMayExtract`, `PdfPermissionException`); File ›
  Open with Convert falls back to view-only Edit as PDF when it isn't given. Watermarks are left out only when the user
  turned the option on (`PdfReader.Load` / `--convert` never do), and not from a file that denies changes without its
  owner password. **Scanned** pages
  without text are inserted as pictures (there is no OCR). A damaged file gives a friendly error. Rotated text is added
  as plain paragraphs. 120 pages convert in about 4 seconds on the development PC.

Save never writes over the PDF: it opens Save As with DOCX Document (.docx) first, and after that the document is a
normal `.docx` document. Save As › PDF writes a PDF with the PDF export and, leaves the document as it was.
Nothing of the original PDF is kept beyond what was converted. Limitations: the result is optimised for editing, so
complex layouts (text boxes, sidebars, forms, footnotes, overlapping text, tables without rules) can come out as plain
paragraphs in a different order; fonts that aren't installed are replaced. Shapes stay where they were on the page while
the text reflows, so after edits (or when a page's text needs more room than in the PDF) they can end up beside different
text; a dense drawing is a picture (its parts can't be edited); arrowheads drawn as separate triangles stay separate
freeform shapes; gradients, patterns, transparency, clipping and the even-odd fill rule of PDF paths aren't converted.

### Saving keeps your .docx file intact

When you save a `.docx` that you opened, OpenPage edits **your original file in place**. Only the main text
is rewritten, and paragraphs and text you didn't touch keep their original formatting XML. Everything else
stays exactly as Word wrote it.

**Kept and editable:** text formatting, paragraph formatting, the document's own styles (including custom styles,
with their names), lists, tables, pictures, links (including table-of-contents links), page breaks, page size,
orientation and margins, **sections** (each with its own page setup, start type, page-number restart and title
page) and **headers and footers** (default, first-page and even-page ones, including pictures and PAGE / NUMPAGES
page-number fields, the different first page / odd & even settings and the header/footer distances), **footnotes and
endnotes** (their text, formatting, links and number format; notes you don't change are written back byte for byte),
**comments** (text, formatting, replies, resolved state; when you change no comment they are written back byte for
byte; a deleted comment is removed with its markers) and **tracked insertions and deletions** (see below). Layout ›
Breaks inserts page and section breaks (Next Page, Continuous, Even Page, Odd Page). **Styles and lists**: `styles.xml`
and `numbering.xml` are patched minimally: only the styles you modified are rewritten (and in them only the properties
you changed), new styles are appended, and both parts stay byte for byte as they were when no style or list definition
changed. **Fields** keep their codes exactly (only the result is rewritten when you update a field), and a table of
contents keeps its field code and switches. **Tables** write only the table, row and cell properties you changed
(style, style options, borders, shading, merges, heights...); an untouched table is written back as it was read. A
header or footer you don't
change is written back byte for byte; one you change is rewritten, keeping the formatting of what you didn't touch.
A header or footer you only looked at (double-clicked an empty one and left) is not added to the file. Section settings OpenPage doesn't model (columns, page borders, line numbers...)
are kept.

**Kept but not editable here** (shown in the editor, written back unchanged):

| Content | How it shows in OpenPage |
|---|---|
| Fields OpenPage can't calculate (MERGEFIELD, IF, INDEX...) | Their last result is shown; F9 leaves it as it is |
| Complex fields spanning several paragraphs (other than a table of contents), holding pictures, notes or comments, or inside tracked changes | Their result is shown as normal text; the field code is kept |
| Equations | Gray box with the equation text |
| Groups of shapes, drawing canvases, linked text boxes, presets OpenPage doesn't draw, charts, SmartArt | Gray box with a label (text boxes show their text) |
| Tracked moves | Green text (moved from: struck through, moved to: double underline) |
| Tracked formatting changes, paragraph-mark and table row/cell revisions | A change bar in the margin (paragraph-mark and formatting changes) |
| EMF/WMF pictures | Picture preview; the original picture is saved |
| Shapes and text boxes in headers/footers, notes and comments | Gray box with a label |
| Bookmarks, paragraph borders and shading, tab stops, character spacing, all caps, etc. | Kept |

When a document has any of these, a teal bar says so. Fields OpenPage calculates (PAGE, NUMPAGES, SECTIONPAGES,
DATE, TIME, CREATEDATE, SAVEDATE, PRINTDATE, FILENAME, AUTHOR, TITLE, SEQ, REF, PAGEREF and tables of contents) are
editable and updatable, so they aren't listed.

Tracked insertions and deletions are kept *and* editable (see Track Changes above): unchanged ones are written back
with their original author, date and id, and the document's Track Changes setting is kept.

**What changes on save:** content controls (form fields) are flattened to plain text. A yellow bar warns about this, and
saving over the original asks first, with an option to save a copy instead. Documents you create in OpenPage,
or open from `.rtf`/`.txt`, are saved as new, clean `.docx` files; `.rtf` and `.txt` files can't hold comments, notes
or the kept Word content above (their markers are left out). In the unlikely case that a kept item or picture couldn't
be restored after Undo, it is left out of the saved file and the status bar says so.

### Known limitations

- PDF edits have no automatic recovery copy, so save often (Ctrl+S) while editing a PDF.
- Page breaking works on whole paragraphs and table rows: a paragraph that doesn't fit at the bottom of a page moves
  to the next page as a whole (no splitting a paragraph across pages, no widow/orphan control, "keep with next" is
  kept in the file but not applied). A single paragraph, picture or row taller than a page makes that page taller on
  screen instead of being cut; the printout then continues it on the next sheet.
- The whole document uses one page size, orientation and set of margins (taken from the last section) for display
  and printing. Sections with different layouts are still saved correctly, each with its own settings.
- The space reserved for headers and footers is the same on every page: the body starts below the tallest header and
  ends above the tallest footer of the whole document (or at the margins when those are larger).
- Section breaks show as a gray line labeled "Section Break (Next Page)" etc. under the last paragraph of the
  section; deleting that paragraph mark merges the section into the next one.
- Header/footer editing: the header and footer text flows inside the page's left/right margins; shapes and text
  boxes in headers stay placeholders, and only PAGE and NUMPAGES fields are live (other header fields keep their
  last result). Page Number › Top/Bottom of Page adds a numbered line to the existing header or footer instead of
  replacing it with a gallery design. Header from Top / Footer from Bottom apply to the current section.
- Custom tab stops are kept in the file, but the editor lays out tabs at default positions.
- Track Changes: inserted/deleted text keeps its own color on screen (the underline, strike line and change bar are in
  the author's color); there is no "No Markup" view (Simple Markup shows only change bars). Paragraph marks aren't
  tracked (deleting one merges the paragraphs; Enter splits normally), formatting changes are applied untracked, and
  header/footer edits, drag and drop and the Insert tab's commands aren't tracked. While tracking, each keystroke is its
  own undo step. Deleting another author's insertion marks it as your deletion. Moves and formatting/table revisions
  from Word are kept but can't be accepted or rejected here. `.rtf`/`.txt` exports contain deleted text as plain text.
- Comments: replies to a reply are shown flat in the thread (one level);
  Resolve / Reopen can't be undone with Ctrl+Z; OpenPage doesn't write `people.xml` (Word's author accounts), so new
  comments carry only the name and initials. Comments aren't printed.
- Footnotes and endnotes: a footnote always stays whole on the page of its number (a very long footnote is not continued on the next page); a page whose paragraph and notes don't fit on one page grows instead. Paragraph-level
  breaking applies: the paragraph holding a footnote number moves to the next page as a whole. Numbering restarts per
  section or per page aren't applied (continuous numbering; the setting is kept in the file), and the footnote position
  "below text" is shown as "bottom of page". Copying a footnote number and pasting it pastes the number as superscript
  text (the note itself isn't duplicated). Notes can't contain further notes, and notes can't be inserted in headers or
  footers. `.rtf` exports drop the note references.
- Proofing: there is no grammar checker (only spelling and repeated words, with the spelling dictionaries Windows has).
  The proofing language you set is used for checking but isn't saved in the `.docx`.
- Styles and lists: Modify Style updates the main text only (headers, footers, notes and comments keep their look);
  character styles are lost when text is copied and pasted inside OpenPage (the formatting stays); computed list
  markers are simplified.
- Tables: a cell has one border color for all four sides; exact row heights are shown as "at least"; header rows
  repeat on printed pages in Word but aren't repeated on screen here; there are no table formulas (`=SUM(ABOVE)`).
- Fields: copying a field pastes its result only; the TOC switches `\t` (custom styles), `\b` (bookmark range) and
  `\n` (levels without page numbers) are kept in the code but ignored when the table is rebuilt; field codes (Alt+F9)
  are drawn over the text rather than reflowing it. Header/footer fields other than PAGE / NUMPAGES keep their last
  result.
- Search: Find, Replace, the navigation pane and the spelling check work in the active editor only (the main text, or
  the header/footer or note being edited), not the whole document at once.
- Copy and paste inside OpenPage keep pictures (original data), equations, text boxes and shapes; Cut or drag moves
  bookmarks and field codes too, but Copy doesn't duplicate them (or comment marks). Other programs get the text and
  pictures only.
- Pictures: a wrapped (Square, Tight, Through, Top and Bottom) picture starts at the line of its anchor paragraph; its
  vertical offset is kept in the file but not shown, and its horizontal position is snapped to left, center or right.
  Tight and Through wrap like Square (text doesn't follow the picture's outline). There is no cropping; layouts of old
  VML pictures aren't read (they stay in line), pictures in headers and footers are shown in line (their layout is kept
  in the file), and the alt text title can't be edited (only the description).
- Theme: comment cards stay light in the Dark theme (their text is document content, like the page), and so do
  the previews of styles, tables, lists and templates and the Print Preview window's toolbar. Windows message boxes and
  the Open / Save dialogs follow Windows' own theme. Switch Modes also darkens pictures that sit in the text (floating
  pictures keep their colors), because it is applied to how the page is drawn.
- Shapes: text wraps around a shape's rectangle, not its outline (Tight / Through act like Square, as for pictures); shape
  text holds formatted paragraphs (font, size, bold, italic, underline, color, alignment) but no tables, pictures or
  fields (a Word text box holding them keeps them until its text is edited here); shapes can't be grouped, and Word
  groups (wpg) are kept but not editable; freehand drawing is limited to Scribble (no Curve / Freeform polygon tool);
  3-D, reflection, soft edges, picture and pattern fills are kept in untouched shapes but not drawn (a pattern fill shows
  its foreground color), and the shadow is drawn without blur; connectors don't stick to other shapes; shapes in headers,
  footers, notes and comments stay placeholders; editing a shape's text happens unrotated for vertical text.
- PDF export: equations appear as their placeholder boxes, the whole PDF uses one page size (like the screen), and
  links in headers, footers and notes are shown but not clickable in the PDF.
- Watermark Remover: it works on the PDF's structure, so a watermark that is part of a scanned page image (or merged
  into one picture with the content) can't be removed; text inside a form is removed only with its whole form, and a
  watermark drawn inside a form that holds the whole page isn't found on its own; a
  watermark whose pieces differ from page to page is found per page (search for it, or a lower-scored candidate);
  invisible (OCR) text isn't listed as a watermark (search finds it, marked "Hidden from view"); the colour check samples
  at most 40 pages per search; the preview leaves out
  annotation changes in some files. Word documents: only removal (no Insert Watermark), from headers and footers.
- The exe isn't code-signed, so SmartScreen may ask for confirmation the first time (More info › Run anyway).

## Build from source

Needs the .NET 8 SDK (`winget install Microsoft.DotNet.SDK.8`).

```bash
dotnet build
```

```bash
dotnet publish -c Release
```

The portable exe is written to `bin\Release\net8.0-windows\win-x64\publish\OpenPage.exe`. Its version comes from `<Version>` in `OpenPage.csproj`
(shown in Explorer › Properties › Details), has a per-monitor (PerMonitorV2) DPI manifest, and leaves the Windows Forms
assemblies out of the self-contained runtime, which keeps it at about 61 MB.

To build a full release (runs the tests, publishes and packages):

```bash
powershell -ExecutionPolicy Bypass -File build-release.ps1 [-SkipTests] [-FrameworkDependent]
```

It writes to `dist\`: `OpenPage.exe`, `OpenPage-<version>-win-x64.zip` (exe, `README.txt`, `LICENSE.txt`,
`THIRD-PARTY-NOTICES.txt`, "OpenPage User Guide.docx") and `SHA256SUMS.txt`. `-FrameworkDependent` also builds
`OpenPage-<version>-win-x64-framework-dependent.zip`, a small exe that needs the .NET 8 Desktop Runtime installed;
`-SkipTests` skips `tests\run-tests.ps1`. The version comes from `<Version>` in `OpenPage.csproj`.

Developer switches (on top of `--selftest <folder>`): `--startup-time <file>` (writes the milliseconds until the window
is idle), `--export-guide <file>` (saves the user guide as `.docx`), `--user-guide` (starts with the guide open),
`--crash-test[=ui|thread|task]` (fails on purpose to try the crash handler), `--backstage <page>` (starts on a File
page), `--width <px>` (window width), `--screenshot <png> [--tab <tab>]` (saves a picture of the window, e.g. with
`--tab "Picture Format"` or `--tab "Shape Format"`), `--dialogshot <folder>` (pictures of the main dialogs), `--pdf-render-test <in.pdf> <out.png>` (renders page 1 with
Windows' PDF renderer and finds its text blocks; a smoke test of the published exe) and `--theme light|dark|system`
(screenshots and tests are Light unless this is given; `--dark-page` adds Switch Modes).

### Tests

```bash
powershell -ExecutionPolicy Bypass -File tests\run-tests.ps1
```

The test script runs a self-test that drives every editing command, then saves, reopens and checks the result.
It also round-trips `tests\sample.docx` and checks every output file against the official Office Open XML schema.
The self-test also covers the page view (screen vs. print page counts, undo/dirty/clipboard staying free of the
layout padding), the rulers, sections and in-place header/footer editing (it saves screenshots such as
`tests\out\hf_header.png` and `hf_footer.png`), and undo/redo, cut/copy/paste and printing of pictures and kept Word
content (bookmarks, fields, equations, text boxes, pictures in table cells and headers) on `complex.docx`.

Comments, footnotes/endnotes and tracked changes each have a generated test document that is edited, saved, reopened,
schema-checked and round-tripped by `Validator compare` (untouched parts must stay byte-identical):
`tests\comments.docx` (`make_comments.py`: a reply, a resolved comment, formatted text with a link, a two-paragraph
comment, a comment spanning two paragraphs), `tests\notes.docx` (`make_notes.py`: 18 footnotes over several pages,
one long and one formatted with a link, 3 endnotes in a custom number format) and `tests\revisions.docx`
(`make_revisions.py`: insertions and deletions by two authors, a deleted field, a nested deletion, a formatting change,
a deleted paragraph mark, tracked text in a table, tracking switched on).

Sections and headers/footers are checked with `tests\headers.docx`, generated by `tests\make_headers.py`: three
sections (portrait, landscape with page numbering restarting, continuous), first-page and even-page headers, a
"Page X of Y" footer and a header picture. It is opened, edited (header text and bold, a new first-page footer with
page numbers, odd/even turned off, header distance changed), saved and reopened, and round-tripped by `Validator
compare` like `complex.docx`.

Phase 5 has three more generated documents, edited, saved, reopened, schema-checked and round-tripped the same way:
`tests\styles.docx` (`make_styles.py`: custom paragraph, character and linked styles with based-on chains, multilevel
lists with restarts, heading numbering through the heading styles), `tests\tables.docx` (`make_tables.py`: table styles
with style options, merged cells, a nested table, a header row, a borderless table, shading) and `tests\fields.docx`
(`make_fields.py`: a TOC with PAGEREF entries, DATE / PAGE / NUMPAGES, SEQ captions with bookmarks, REF / PAGEREF
cross-references, an unknown and a nested field). The integration steps (`MainWindow.Integration.cs`) then use the
Phase 5 features together: a TOC on custom heading styles, Replace across TOC results, styled tables, tracked deletions
and comment ranges, a table style while tracking, captions and cross-references renumbered by F9, spelling with field
codes shown, a multilevel list in a table cell. They also save every test document after a round of mixed edits
(schema-checked and reopened with the same comments, notes and revisions) and undo ten mixed operations to compare the
saved body XML with the original.

Phase 6 adds PDF checks: the self-test exports test documents to `tests\out\pdf_*.pdf` with the direct PDF export,
and `tests\Validator pdf` (using PdfPig, Apache-2.0) checks that each PDF has the same page
count as the screen and that its text extracts with the expected phrases. The self-test also covers the backstage,
templates, Options, the user guide and the crash dialog.

PDF import (`MainWindow.PdfTest.cs`, `OPENPAGE_SELFTEST_ONLY=pdf` runs only these steps) generates its test PDFs
deterministically with PDFsharp (`tests\out\pdfin_*.pdf`: headings, runs, superscript, underline, justified and
hyphenated text; two columns; bulleted, nested, numbered and lettered lists; ruled tables with a merged cell; a PNG, a
JPEG and a wrapped picture; three pages with footers and a paragraph over a page break; an encrypted file; damaged and
empty files; a scanned page; 120 pages for timing; vector graphics with a rule, diagonals, rectangles, an oval, a rounded
rectangle, a dashed line, an arrow, an underline, a ruled table and a dense chart; ragged-right text with 1" margins;
asymmetric 90 / 54 pt margins), opens each one like File › Open and checks the result: shape kinds, positions (±2 pt),
colours and widths, the chart as one picture, rules and underlines not duplicated as shapes, and the margins. The vector
document is saved as `.docx`, reopened with its shapes and exported to PDF again (its shapes are checked as PDF paths with
PdfPig). The converted
documents are saved as `.docx` and schema-checked, one is saved as PDF again and checked with `Validator pdf`, and
`--convert` turns the PDFs written by the export tests back into `.docx` files that are schema-checked too.

Edit as PDF (`MainWindow.PdfEditTest.cs`, `OPENPAGE_SELFTEST_ONLY=pdfedit`) generates `tests\out\pdfedit_*.pdf` with
PDFsharp: text in embedded fonts and in the standard (non-embedded) Helvetica, a TJ with kerning, private-use symbol
text, a vector drawing, an image, a ruled table, three pages, and an encrypted file. It checks that Windows' renderer
gives a non-blank page of the right size, the choice dialog (Edit as PDF by default, "Remember my choice" saved, reset
from Options), the PDF mode UI (PDF tab, title "name.pdf - OpenPage", "Page X of Y"), the blocks (text, bounds, font
mapping, locked undecodable text), then edits through the same calls as the UI: one word in the middle of a line, a
whole paragraph (reflowed), a deletion, a new text box, a move, the in-place editor, ribbon colour/bold, Replace All,
and undo/redo of all of them. After Save it checks with PdfPig and PDFsharp that the new text is there and the old text
gone, that every unedited letter is where it was (±0.5 pt) and the moved block moved, that the paths (count and
geometry) and the image (count and bytes) are unchanged, that the unedited page's content stream is byte-identical,
that the graphics areas render pixel-identical in Windows' renderer, and that the file reopens. It also saves a PDF
copy, converts to an editable document (with an unsaved edit), saves `.docx` from PDF mode (`pdfedit_convert.docx`,
schema-checked), edits and saves the encrypted file (still protected), opens a scanned page (view-only note) and the
120-page PDF (open time and a far page's render, in `tests\out\pdfedit.txt`), and checks the dark theme.
Since 1.4.1 it also edits through real input: Win32 mouse and keyboard messages posted to the window (WPF's own input
path; nothing is sent to the screen) click a block (the editor must open over it, focused, with the caret at the click),
double-click a word (selected, then replaced by typing), click locked text (a message, no selection), press Esc and
save; if another window covers the test window, the same events go through WPF's InputManager instead (logged in
`pdfedit.txt`). Screenshots: `pdfedit_input_click.png`, `pdfedit_input_typed.png`, `pdfedit_input_doubleclick.png`.
`run-tests.ps1` makes PDFs with other producers when they are installed (Microsoft Edge headless print-to-PDF from
`tests\pdfedit_edge*.html`, one with a variable font that Chromium writes as Type 3 fonts with synthetic italic, and the
"Microsoft Print to PDF" printer via `make_printtopdf.ps1`); the self-test requires at least 90 % of their blocks to be
editable, edits one with a real double-click and checks that no other letter moved. `run-tests.ps1` also runs
`--pdf-render-test` outside the self-test.

After 1.0, `tests\pictures.docx` (`make_pictures.py`: pictures with every wrap style, positions, z-order, rotation and
alt text) checks the Picture Format commands, saving and reopening floating pictures, dragging, and printing them on the
right pages. The Theme steps (`MainWindow.Theme.cs`) switch to Dark and back and check the ribbon, canvas, status
bar and pane colors, that the setting is saved and that "Use system setting" follows Windows, that Switch Modes leaves
the saved body XML and the printed pages identical (and the undo stack untouched), that every text/background pair has
a contrast of at least 4.5:1 in both themes, and render every ribbon tab, backstage page, the panes, the right-click menu,
Options and the main dialogs in Dark to `tests\out\theme_dark_*.png` for review. The self-test now runs 687 steps (39 of them for shapes, 64 for converting PDFs, 41 for Edit as PDF, 33 for the Watermark Remover).

Shapes are checked with `tests\shapes.docx` (`make_shapes.py`: a rectangle styled only by theme references, a rounded
rectangle with an adjust value, dash and square wrapping, an in-line text box with a VML fallback, a rotated arrow behind
the text, a flipped arrow line, a gradient star with a shadow, a callout, a freeform, a group and an undrawable preset).
`MainWindow.ShapesTest.cs` checks the geometry of every gallery shape, inserts every group, moves, resizes, rotates and
adjusts with undo/redo, edits text, applies the format commands, wrap and z-order, copy/cut/paste, saves and reopens
(new and preserve mode), reads the fixture, exports `pdf_shapes.pdf` (checked by `Validator pdf` and `Validator pdffill`
for the shapes' text and vector fills), and saves screenshots (`shapes_gallery.png`, `shapes_page.png`,
`shapes_selected.png`, `shapes_format_tab.png`, `theme_dark_shapeformat.png`, `shapes_presets.png`). `shapes.docx` is also
round-tripped by `Validator compare`. Set `OPENPAGE_SELFTEST_ONLY=shapes` to run only the shapes steps.

`MainWindow.ObjectsTest.cs` (`OPENPAGE_SELFTEST_ONLY=objects`) checks the move handle of an in-line picture, a hovered
picture, an in-front shape and a table (placement, look, press and drag with undo), Insert › Signature in a document
(in front of the text, saved and reopened), and in Edit as PDF inserts a picture, five shapes and a signature, moves
them with the move handle, resizes them, saves, and checks the saved PDF with PdfPig (images and paths in place) and
Windows' renderer (shape colours, the signature's transparency). Signature smoothing (end points kept, much less
turning) and the signature store (save, list, delete only its own files) run in a temporary folder. Screenshots:
`objects_*.png`.

`MainWindow.WatermarkTest.cs` (`OPENPAGE_SELFTEST_ONLY=watermark`) generates three-page PDFs with PDFsharp
(`tests\out\wm_*.pdf`): a creator-tagged watermark (`/Artifact /Watermark`), a watermark layer (OCG "Watermark"),
`/Watermark` annotations plus a stamp, a semi-transparent picture, a diagonal grey "CONFIDENTIAL" drawn with XGraphics, a
see-through diagonal band of paths, and a control file (running header with its rule, a "Company Confidential" footer,
a small logo on every page). Each watermark must be found on all pages and checked, removed (PdfPig: the watermark text
gone, the body text intact; Windows' renderer: the watermark area white, the body pixels unchanged;
`wm_*_before.png` / `wm_*_after.png`), and the control file must have nothing checked; every other test PDF in
`tests\out` must have nothing checked either. It also checks the layer switched off, the stamp kept, a page range,
the dialog (checkboxes, permission note, before / after preview, `wm_dialog.png`), Remove in Edit as PDF (a new
"(no watermark)" file opened, the original unchanged), nothing ticked on open, search results being the category rows
(and the tick count after a search), hidden text (`wm_hidden.pdf`), the red outline against the rendered ink on cropped
and rotated pages, the conversion option, and Layout ›
Watermark › Remove Watermark on a generated .docx with Word's VML watermark (`wm_docx_removed.docx`, schema-checked).

Preservation is checked with `tests\complex.docx`, generated by `tests\make_complex.py`. It contains headers and
footers, comments, footnotes, endnotes, fields, bookmarks, custom styles, theme colors, a section break, tracked
changes, a text box and a shape (both editable now), equations, a styled table, and EMF, PNG and floating pictures (which float since the
picture layout work, making it 3 pages). `Validator compare`
saves it, checks every part and element count against the original, then saves a second time to confirm the
result doesn't change.

## Project layout

| Path | Purpose |
|---|---|
| **Window and editing** | |
| `MainWindow.xaml(.cs)` | Ribbon, page view, status bar, keyboard shortcuts and most commands |
| `MainWindow.Session.cs` | Settings, recent files, autosave and crash recovery |
| `MainWindow.Editing.cs` | Right-click menu, picture resizing, Font/Paragraph dialogs |
| `MainWindow.Pages.cs` | Page view: pagination (layout padding pushes text onto the next page), headers/footers on screen and in print |
| `MainWindow.HeaderFooter.cs` | In-place header/footer editing, the Header & Footer tab, page numbers, `ActiveEditor` command routing |
| `MainWindow.Sections.cs` | Layout › Breaks and keeping section breaks consistent while editing |
| `MainWindow.Ruler.cs` | Horizontal/vertical rulers: indents and margins, dragging |
| `MainWindow.UndoRepair.cs` | Keeps pictures and kept Word content through undo/redo, clipboard and print copies (editor wiring) |
| `Services/` | Settings storage and the recovery service |
| `Themes/Ribbon.xaml` | Ribbon look: ribbon, buttons, icons (colors come from the theme dictionaries) |
| `Themes/Light.xaml`, `Themes/Dark.xaml` | Theme colors (the same keys in both); Dark also overrides the system colors and styles the standard controls (buttons, check boxes, combo boxes, text boxes, scroll bars, menus, tool tips, tabs) |
| `Services/Theme.cs` | Switching themes at runtime (Light / Dark / Windows app mode), dark title bars, the Switch Modes page effect, contrast helpers |
| `MainWindow.Theme.cs` | View › Theme commands, Switch Modes, refreshing code-drawn parts on a theme change, the theme self-test |
| `MainWindow.Fixes.cs` | Post-1.0 fixes (table widths in lists and cells, color-bar icons, the vertical ruler) and their self-test steps |
| `Controls/PageLayer.cs` | Page layers (white pages, margins, gaps), page info, header/footer rendering and the print paginator |
| `Controls/HeaderFooterEditLayer.cs`, `Controls/Ruler.cs` | Hosts the header/footer editor on the page; the ruler control |
| `Controls/` (other) | Picture resize handles |
| **Comments, notes, tracked changes** | |
| `MainWindow.Comments.cs`, `Controls/CommentsPane.cs` | Comments: pane and cards, New Comment / Reply / Resolve / Delete, highlights, User Name |
| `MainWindow.Notes.cs`, `Controls/NoteEditLayer.cs` | Footnotes/endnotes: References tab, numbering, notes on the pages and in print, in-place note editor |
| `MainWindow.Revisions.cs`, `Controls/RevisionMarkupAdorner.cs` | Track Changes: tracked typing/deleting, Accept/Reject, Review tab; drawing the markup without touching the text |
| `Document/Review.cs` | Comments, notes and tracked changes model (comment markers, note references) |
| `Document/CommentOps.cs`, `DocxReaderComments.cs`, `DocxWriterComments.cs` | Comment operations; reading and writing comments (`comments.xml`, replies, resolved state) |
| `Document/NoteOps.cs`, `DocxReaderNotes.cs`, `DocxWriterNotes.cs` | Note operations and numbering; reading and writing `footnotes.xml` / `endnotes.xml` |
| `Document/RevisionOps.cs`, `DocxReaderRevisions.cs`, `DocxWriterRevisions.cs` | Tracked changes: storage, accept/reject; reading and writing `w:ins` / `w:del` |
| **Styles and lists** | |
| `MainWindow.Styles.cs` | Home › Styles gallery with live previews, Styles pane, Modify / New Style, Update to Match, Select All instances, Clear All |
| `MainWindow.Lists.cs` | Multilevel List gallery, Change List Level (Tab / Shift+Tab, Alt+Shift+arrows), Restart / Continue / Set Numbering Value, Define New Bullet |
| `Controls/StylesPane.cs` | The Styles task pane (current style highlighted, ▾ menu per style) |
| `Controls/ListMarkerAdorner.cs` | Draws computed list markers ("1.1.", "(a)", custom bullets) in front of list items, outside the text |
| `Dialogs/StyleDialog.cs` | Modify Style / Create New Style from Formatting dialog |
| `Document/StyleOps.cs` | Style sheet model (every `w:style` with its own formatting and based-on chain), applying and modifying styles as one undo step |
| `Document/ListOps.cs` | List definitions (`w:abstractNum` levels), levels, restarts, computed markers, list presets |
| `Document/DocxReaderStyles.cs`, `DocxWriterStyles.cs` | Reading the style sheet and `numbering.xml`; writing them (new files: typed elements; preserve mode: minimal text patches of `styles.xml`) |
| **Tables** | |
| `MainWindow.Tables.cs` | Table Design / Table Layout tabs, cell alignment and row heights after layout, column border dragging |
| `Document/TableOps.cs` | Table model (table/row/cell property records on WPF's table elements, column grid) and every table command (insert/delete, merge/split, borders, sort, convert...) |
| `Document/TableStyles.cs` | Built-in table styles (Word's ids and XML) and resolving a style per cell (header row, banding, first/last column...) |
| `Document/DocxReaderTables.cs`, `DocxWriterTables.cs` | `w:tblPr` / `w:trPr` / `w:tcPr` to the model and back (preserve mode rewrites only changed properties) |
| `Dialogs/TableDialogs.cs` | Table Properties, Borders and Shading, Insert Table, Split Cells, Delete Cells, Sort, Convert dialogs |
| `Controls/TableResizeAdorner.cs` | The dashed guide line shown while a column border is dragged |
| **Shapes** | |
| `MainWindow.Shapes.cs` | Insert › Shapes gallery, drawing tool, shape handles (resize / rotate / adjust / line ends), nudging, in-place text editing, the Shape Format tab, its menus and the right-click items |
| `MainWindow.ShapesTest.cs` | Shapes self-test (geometry, every gallery group, editing with undo/redo, text, format commands, wrap/z-order, clipboard, save/reopen, fixture, PDF, screenshots, dark theme) |
| `Document/Shapes/PresetGeometry.cs`, `PresetShapes.txt` | Geometry engine: DrawingML guide formulas, adjust values, handles, text rectangle, paths (presets transcribed from the ECMA-376 definitions; custGeom read from documents; the standard's XML file can be loaded too); handle drags solved numerically |
| `Document/Shapes/ShapeModel.cs` | Shape model (`ShapeInfo`: preset + adjust values, fill, outline, effects, text, body properties), the gallery catalog, default document-theme styles |
| `Document/Shapes/ShapeRenderer.cs` | `ShapeElement` (an Image subclass, so shapes are floating objects like pictures) and drawing a shape: fills, outlines, arrow heads, shadow, glow, text |
| `Document/DocxReaderShapes.cs`, `DocxWriterShapes.cs` | Reading `wps:wsp` (theme colors and style references, text boxes, custom geometry); writing them with `mc:AlternateContent` and a VML fallback (untouched shapes keep their original XML) |
| `Controls/ShapeEditLayer.cs`, `ShapeTextEditLayer.cs` | Selection handles and the drawing tool; the host of the in-place shape text editor |
| `Dialogs/FormatShapeDialog.cs` | Format Shape (fill and line, effects, text box, size) |
| **Pictures** | |
| `MainWindow.PictureLayout.cs` | Picture Format tab, Layout Options button, selecting / dragging / resizing floating pictures, wrapped pictures in the text, printing them |
| `Document/PictureLayout.cs` | Picture layout model (wrap style, position, z-order, rotation, alt text) and placing wrapped pictures |
| `Document/DocxReaderPictures.cs`, `DocxWriterPictures.cs` | Reading `wp:anchor` layouts; writing anchors (preserve mode keeps what wasn't changed) |
| `Controls/FloatingPictureLayer.cs` | Behind-text / in-front-of-text pictures on the pages, the selection chrome and the picture command icons |
| `Dialogs/PictureLayoutDialog.cs` | The Layout dialog (Position, Text Wrapping, Size) |
| `Controls/MoveHandle.cs` | The shared move handle (teal square, four-way arrow) of pictures, shapes, tables and PDF objects; hover and handle drags in `MainWindow.PictureDrag.cs` |
| **Signatures** | |
| `MainWindow.Signature.cs` | Insert › Signature in the document (in front of the text at the cursor) and on the PDF tab |
| `Dialogs/SignatureDialog.cs` | The drawing pad (mouse, pen, touch), the Draw Signature dialog and My Signatures |
| `Document/SignatureInk.cs` | Stroke smoothing (simplify, 1-2-1 average, Chaikin, Catmull-Rom Béziers) and the transparent 3× PNG |
| `Services/SignatureStore.cs` | Saved signatures in `OpenPage-data\signatures` (PNG + name, atomic writes, max 20, de-duplicated), list and delete |
| `Document/SignatureImport.cs` | Import a signature from a picture: size limits, background removal, ink crop, 1200 px cap |
| `MainWindow.SignatureTest.cs` | Smoothing, import, store and dialogs (`OPENPAGE_SELFTEST_ONLY=signature`) |
| **Fields** | |
| `MainWindow.Fields.cs` | F9 / Shift+F9 / Alt+F9, Table of Contents, captions, cross-references, bookmarks, Quick Parts › Field, Date & Time, field typing/deleting rules |
| `Document/FieldOps.cs` | Field model (a field is a Span: code marker, result, end marker; a TOC is a Section), field code parsing, result formats, bookmarks, F9 calculation |
| `Document/TocBuilder.cs` | Table of contents options, collecting headings, building and updating TOC entries with leaders and page numbers |
| `Document/DocxReaderFields.cs`, `DocxWriterFields.cs` | Grouping field characters into fields and TOC sections (and the info bar's locked fields); writing fields, TOC entries and their styles |
| `Dialogs/FieldDialogs.cs` | Field, Custom Table of Contents, Caption, Cross-reference, Bookmark and Update Table of Contents dialogs |
| `Controls/FieldShadingAdorner.cs` | Gray shading of the field at the cursor and field codes drawn over results (display only) |
| **Find, navigation and proofing** | |
| `MainWindow.Search.cs` | Navigation pane search (Results / Pages tabs), Find and Replace dialog wiring, Go To |
| `MainWindow.Proofing.cs` | Spelling pane walk, custom dictionary, proofing language, Word Count, status bar proofing icon |
| `Document/DocSearch.cs` | Plain-text search index over the document, find/replace across formatting boundaries, statistics |
| `Document/FindOptions.cs`, `WordPattern.cs` | Find options and format specs; Word's wildcard and ^-code syntax translated to .NET regular expressions |
| `Dialogs/FindReplaceWindow.cs`, `FindFormatDialogs.cs` | Find and Replace dialog (Find / Replace / Go To, More options); Find/Replace Font, Paragraph, Style and Find Options dialogs |
| `Dialogs/SpellingPane.cs`, `WordCountDialog.cs` | The Spelling task pane; Word Count and Language dialogs |
| `Controls/NavigationPaneHighlights.cs` | Highlights search results in the visible part of the document without touching it |
| **Reading and writing files** | |
| `Document/DocxReader.cs` | `.docx` → editor document (styles, themes, lists, tables, pictures) and the info bar's kept/changed content |
| `Document/DocxWriter.cs` | Editor document → `.docx` (new files) |
| `Document/DocxPreserver.cs` | Saves into the original package in place (keeps headers, comments, styles…) |
| `Document/Ooxml.cs` | Reader/writer contract: original XML, change snapshots, locked placeholders |
| `Document/Sections.cs`, `SectionOps.cs` | Sections and headers/footers model and editing operations (section breaks, link/unlink, page number fields) |
| `Document/DocxReaderSections.cs`, `DocxWriterSections.cs` | Reading and writing sections, header/footer parts and page-number fields |
| `Document/ReaderOpaque.cs`, `ReaderMetafile.cs` | Placeholders for equations, drawings and other kept content; EMF/WMF previews |
| `Document/EmbeddedRepair.cs` | Restores pictures and placeholders that WPF undo/redo, the clipboard and copies would drop |
| `Document/Formatting.cs` | Formatting, list, table and picture operations |
| `Dialogs/` (other) | Link dialog, print preview, Font/Paragraph dialogs, color, table and symbol pickers |
| **PDF export** | |
| `Document/PdfExport.cs` | Direct PDF writer (PDFsharp): draws the paginated pages with selectable text and embedded subset fonts, bookmarks from headings, link annotations |
| `MainWindow.Export.cs` | Create PDF command, "Open file after publishing", fallback to "Microsoft Print to PDF" |
| `Dialogs/PdfSaveDialog.cs` | "Publish as PDF" save dialog: the Windows Save dialog with an "Open file after publishing" check box |
| **File backstage, Options, help** | |
| `MainWindow.Backstage.cs` | File backstage pages: Home/New, Open, Info, Save/Save As, Print, Export, Close, Options, About, Help; Alt+F / Ctrl+P |
| `Controls/BackstageView.cs` | The full-window backstage control (navigation column with the back arrow, page area) |
| `Controls/BackstageThumbnails.cs` | Drawn page previews of the starter templates |
| `Controls/BackstagePrint.cs` | Print page ranges ("1-3,5"), printing a subset of pages, the live print preview pane |
| `Document/Templates.cs` | Starter templates: Blank, Single spaced, Letter, Report, Résumé, Meeting notes |
| `Document/CoreProperties.cs` | Document properties (`docProps/core.xml`: title, author, dates...) for File › Info and Inspect Document |
| `Dialogs/OptionsDialog.cs` | File › Options (General, Display, Proofing, Save, Advanced settings) |
| `MainWindow.Pdf.cs`, `Dialogs/PdfOpenDialogs.cs` | Opening PDFs: the Edit as PDF / Convert choice ("Remember my choice"), background conversion, password prompt, Save / Save As PDF rules of converted PDFs |
| `MainWindow.PdfEdit.cs` | Edit as PDF: entering/leaving PDF mode (PDF ribbon tab, view, status bar), Save / Save As / convert / print of the edited PDF, keys |
| `MainWindow.Watermark.cs`, `Dialogs/WatermarkDialog.cs` | Watermark Remover: PDF › Remove Watermark (scan, dialog with before / after preview and search, save as "(no watermark)" and reopen), Layout › Watermark › Remove Watermark for Word documents |
| `Controls/PdfEditView.cs` | The PDF page view: virtualized page bitmaps, hover/selection outlines, in-place editor, drag to move, Add Text, patches until the preview render arrives, Find / Replace bar |
| `Document/PdfEdit/` | Edit as PDF engine: `WinPdf.cs` (Windows.Data.Pdf through its COM ABI), `PdfEditSession.cs` (worker thread: renders, text analysis, previews), `PdfContentLexer.cs` + `PdfTextScanner.cs` (content stream tokens with byte spans, text state, glyphs), `PdfTextBlocks.cs` (lines and paragraph blocks, what can be edited), `PdfEditModel.cs` + `PdfEditDocument.cs` (styled text, block states, layout of edited text, undo/redo), `PdfEditWriter.cs` (TJ rewrite, new text with PDFsharp, atomic save), `PdfWatermarks.cs` (watermark detection and removal) |
| `Document/PdfReader.cs`, `Document/Pdf/` | PDF → editable document: page analysis (words, rules, tables, images, reading order), paragraphs, lists, headings, margins, font names; vector paths (`PdfVectors.cs`) → shapes and drawing pictures (`PdfShapes.cs`); building the FlowDocument |
| `MainWindow.Help.cs` | F1 user guide (built from the embedded `docs/UserGuide.md`), `--export-guide`, `--crash-test`, emergency save for the crash handler |
| `Services/CrashHandler.cs`, `Services/Log.cs` | Unhandled-error handling (recovery save, crash report, friendly dialog); the warnings log with a 1 MB cap |
| **Packaging** | |
| `OpenPage.csproj`, `app.manifest` | Version and file details, single-file self-contained publish without Windows Forms; PerMonitorV2 DPI manifest |
| `build-release.ps1` | Release build: tests, publish, zips and SHA-256 sums in `dist\` |
| `docs/README.txt`, `docs/UserGuide.md` | Readme shipped in the release zip; the user guide source (embedded in the exe, exported as `.docx` for the zip) |
| `LICENSE.txt`, `THIRD-PARTY-NOTICES.txt` | OpenPage's MIT license; licenses of the bundled third-party components |
| **Tests** | |
| `MainWindow.SelfTest.cs` | Automated self-test (`--selftest <folder>`); each area adds its steps in its own file |
| `MainWindow.PdfTest.cs` | PDF import steps and the PDFsharp generator of the test PDFs |
| `MainWindow.PdfEditTest.cs` | Edit as PDF steps (`OPENPAGE_SELFTEST_ONLY=pdfedit`) and their test PDFs |
| `MainWindow.ObjectsTest.cs` | Move handles, PDF Insert Picture / Shapes / Signature (saved and rendered), signature smoothing and store (`OPENPAGE_SELFTEST_ONLY=objects`) |
| `MainWindow.WatermarkTest.cs` | Watermark Remover steps and their test PDFs / .docx (`OPENPAGE_SELFTEST_ONLY=watermark`) |
| `MainWindow.Integration.cs` | Phase 5 integration steps: the four Phase 5 features together, mixed edits on every test document, undo stress |
| `tests/Validator/` | Schema check, `compare` (round-trip preservation) and `pdf` (PdfPig page count and text checks) |

## Security notes

- The binaries are not code-signed, so Windows SmartScreen may warn when you first run them. Check the download against `SHA256SUMS` (`Get-FileHash OpenPage-<version>-win-x64.zip`) before running it.
- Don't run the portable `OpenPage.exe` from a shared or writable-by-others folder (a shared network drive, a public share): DLLs or the `OpenPage-data` folder next to it could be replaced by someone else. Keep it in a folder only you can write to, or use the installer.
- Documents opened with a password (and encrypted PDFs converted to documents) are never copied unencrypted to the recovery folder.

## Reporting problems

Report problems and ideas on the [Issues](https://github.com/jlab1201/OpenPage/issues) page.

## License

OpenPage is released under the MIT license (`LICENSE.txt`). It is built on WPF, Microsoft's open-source Open XML SDK
and PDFsharp (all MIT), and PdfPig (Apache-2.0) for opening PDF files; their notices are in `THIRD-PARTY-NOTICES.txt`
and on File › About.

OpenPage is an independent project. It is not affiliated with, endorsed by or sponsored by Microsoft, and it contains no
Microsoft Office code. Microsoft Word is a trademark of Microsoft Corporation.
