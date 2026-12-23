# OpenPage User Guide

OpenPage is a free word processor and PDF editor for Windows. It writes .docx documents and reads, edits, converts and merges PDFs, with no account or license. This guide shows how to do the most common tasks. Press **F1** at any time to open it again.

> Tip: this guide is an ordinary OpenPage document. Use the **Navigation Pane** (View tab) to jump between topics, try things out right here, and close it without saving when you're done.

## Getting started

### Running OpenPage

OpenPage is a single file, **OpenPage.exe**. There is nothing to install: copy it anywhere (your Desktop, a folder, a USB stick) and double-click it. It runs on 64-bit Windows 10 and Windows 11 and never changes the registry or file associations.

The very first launch takes a second or two longer while Windows unpacks the app. Later launches are faster.

### The window at a glance

- The **ribbon** at the top holds the commands, grouped in tabs: File, Home, Insert, Layout, References, Review and View. Extra tabs appear when you need them: **Table Design** and **Table Layout** while the cursor is in a table, **Header & Footer** while you edit a header or footer.
- The small arrow in the corner of a ribbon group (Font, Paragraph, Styles) opens the full dialog or pane for that group.
- The **pages** in the middle show your document exactly as it will print, with margins, headers and footers.
- The **status bar** at the bottom shows the page number, the word count, the proofing language and the zoom. Click the word count for details.
- Right-click anything in the document for the most useful commands at that spot.

### Creating a document

Press **Ctrl+N** or choose **File › New** for a blank document. Just start typing: OpenPage wraps lines and adds pages for you. Press **Enter** only to start a new paragraph, and **Ctrl+Enter** to start a new page.

## Opening, saving and compatibility

### Opening documents

- **File › Open** (Ctrl+O), or **File › Open Recent** for the last 12 documents.
- Drag a .docx, .rtf, .txt or .pdf file onto the OpenPage window.
- Drag a file onto OpenPage.exe in Explorer.

OpenPage opens .docx documents (.docx, .docm, .dotx), Rich Text (.rtf), plain text (.txt) and PDF files (.pdf: edited as a PDF with its layout kept, or converted into an editable document; see below). Old Word 97-2003 files (.doc) aren't supported: save them as .docx in another program first.

### Saving

- **Ctrl+S** saves; the first time it asks for a name and folder.
- **F12** (or Ctrl+Shift+S) saves a copy under a new name or in another format (.docx, .rtf, .txt or PDF).
- When you close a document with unsaved changes, OpenPage asks whether to save it.

### Opening PDF files: two ways

Open a PDF like any other document (File › Open, Recent, or drag it onto the window). OpenPage asks how to open it:

- **Edit as PDF (keep layout)** (the default): the file stays a PDF. Pages look exactly as they do in a PDF viewer, with all pictures, lines and graphics, and you can edit the text OpenPage recognises, right on the page. Saving updates the PDF.
- **Convert to editable document**: the PDF becomes an editable document whose text reflows like any other document. Pages with many graphics or a complex layout may look different from the original.

Each choice shows only its short name; hover over (or Tab to) the round **?** next to it, or click it, to read what it means. The same **?** next to **Remember my choice** and **Leave out watermarks** explains them.

Tick **Remember my choice** to skip the question next time. To be asked again (or to change the remembered choice), use **File › Options › General › When opening a PDF**. While a PDF is open as a PDF, **PDF › Convert** converts it at any time (with your edits).

### Editing a PDF as a PDF

The ribbon shows a **PDF** tab instead of the document tabs (View stays), the status bar shows "Page X of Y", and the title bar shows the file name with ".pdf". Zoom with the status bar slider, the Zoom buttons or Ctrl+mouse wheel; the pages stay white in the dark theme.

- **Edit text**: move the mouse over the page: text you can edit gets a thin teal outline. Click it to edit it in place, in the same font, size and colour, and type as usual (Ctrl+B and Ctrl+I work on the selection); double-click to select the word under the mouse. Press **Esc** or click elsewhere to finish. When the edited text still fits its lines, only the changed lines are redrawn; otherwise the rest of the paragraph wraps again within its width. Everything else on the page, including other text, stays exactly where it was.
- **Move text**: drag a text block to another place.
- **Add text**: click **Add Text**, then click on the page where the text should go and type.
- **Delete text**: click a block, press Esc to stop typing, then press **Delete** (or PDF › Delete).
- **Font, size, bold, italic and colour**: with a block selected the PDF tab's Font group changes the whole block; while you type it changes the selected text.
- **Find and Replace**: Ctrl+F or Ctrl+H (PDF › Find / Replace) search every page; Replace and Replace All change the text of the blocks they find.
- **Undo and Redo**: Ctrl+Z and Ctrl+Y undo and redo every edit, move, deletion, new text box and format change.
- **Edit Text** (the first button) turns editing off when you only want to read.
- **Pictures**: **PDF › Picture** puts a picture (PNG, JPEG, BMP or GIF) in the middle of the page you are looking at.
- **Shapes**: **PDF › Shapes** offers a rectangle, rounded rectangle, oval, line and arrow. Choose one, then drag on the page to draw it (a click makes a standard size; Esc cancels). The **Shape** group sets the **Fill** (or No Fill), the **Outline** colour (or No Outline) and the **Weight** of the selected shape, or of the next shapes when none is selected.
- **Signature**: **PDF › Signature** inserts one of your saved signatures, or lets you draw one (see "Signatures" under Pictures).
- Working with pictures, shapes and signatures: click one to select it. Drag it, or drag its **move handle** (the teal square with a four-way arrow at its top-left corner, also shown when you point at it), to move it. Drag a corner handle to resize it: pictures keep their proportions, shapes keep them while you hold **Shift**; a line or arrow has a handle at each end. **Delete** removes it, and Ctrl+Z undoes every step. Selected text blocks show the move handle too. **Ctrl+S** writes them into the PDF, on top of the page.

Text that OpenPage can't map back to characters is outlined with a grey dashed line and shows "This text can't be edited": symbol-font characters without real letters, text inside embedded graphics (forms), clipping or invisible text, rotated text and text on rotated pages. Clicking such text shows the reason next to the mouse. Scanned pages (pictures of text) can be viewed but not edited, and a note says so.

Saving:

- **Ctrl+S** saves your edits into the PDF itself. OpenPage writes a new file next to it and then replaces the original in one step, so the PDF is never left half-written. Pages you didn't edit are not changed at all.
- **Save As › PDF** writes a copy and keeps your document open as it is. **Save As › DOCX Document** (or .rtf / .txt) converts the edited PDF and saves the result.
- **Print** and **File › Export › Create PDF** use the edited PDF.
- A PDF with an open password keeps that password when you save, and a PDF with permission restrictions keeps them: saving changes to it needs its owner password (see "PDFs with permission restrictions"). If you opened it with its open (user) password rather than its permissions (owner) password, OpenPage rebuilds the file from its pages, so bookmarks and form fields aren't kept; a message tells you.

Limitations of editing as a PDF: new and changed text is drawn with an installed font that matches the PDF's font (embedded subset fonts such as "ABCDEF+Calibri" use the installed Calibri; a font you don't have is replaced by a similar one), so changed lines can look slightly different from the rest. Editing a block replaces its original letters, so a word inside a paragraph changes only its own line unless the text no longer fits. Text runs that share a line are one block; superscripts and table cells are separate blocks. Kerning between the new letters and character spacing effects aren't reproduced; underlines and highlights drawn as separate shapes stay where they were. There is no autosave while a PDF is edited as a PDF.

### PDFs with permission restrictions

Some PDFs have a permissions (owner) password that forbids printing, copying or changes. OpenPage respects these restrictions and never bypasses them; each forbidden action needs the owner password:

- You can always read, zoom and search such a PDF. If it has no open password it opens without asking.
- **Changes not allowed**: Edit as PDF is view-only. The message bar says so and offers **Enter owner password to edit...**; after the correct owner password you can edit, and saving keeps the passwords and the restrictions.
- **Printing not allowed**: **Print** and **Print Preview** ask for the owner password first; Cancel prints nothing.
- **Copying not allowed**: converting the PDF (**PDF › Convert**, **Convert to editable document**, or Save As .docx, .rtf or .txt) needs the owner password, and Copy and Cut don't work in the text you edit. If you open such a PDF with **Convert** and cancel the owner password, it opens as a PDF instead (view-only where its permissions say so).
- **Remove Password**, and **Remove Watermark** when the copy is saved without the password, need the owner password whenever the PDF has restrictions, also when you opened it with its open password.
- Once you've entered the correct owner password, OpenPage doesn't ask for it again until you close the PDF. A wrong one is asked again; Cancel does nothing.

### Removing watermarks

Only remove watermarks from documents you own or have permission to modify.

In a PDF opened with Edit as PDF, click **PDF › Remove Watermark**. OpenPage looks through all the pages and lists what may be a watermark:

- watermarks the PDF's creator marked as watermarks, watermark layers and watermark annotations;
- pictures, logos and drawings repeated at the same place on most pages, especially see-through or large ones;
- text that looks like a watermark: diagonal, very large, light grey, see-through or outlined, or words such as CONFIDENTIAL, DRAFT, SAMPLE or COPY, especially when it is on every page;
- stamps (such as "Approved"), unchecked: check them only if they are watermarks.

The dialog opens at once and shows "Scanning for watermarks..." with the page being checked while the PDF is scanned; search, Select all and Remove Selected are off until the scan is done, and Cancel stops it.

Remove Watermark then lists what it found in four categories, always in this order: **Headers** and **Footers** (everything in the top or bottom band of the pages); **Body** (other text that may be a watermark, such as diagonal or see-through text); **Graphics** (pictures, drawings, shapes and stamps, including text drawn over or inside them, such as a logo with its name; removed together). Each item is in exactly one category. A category with nothing in it is dimmed and says "None found". Nothing is ticked when the list opens: the likely watermarks are listed first and say "likely watermark" in their **?**, and **Remove Selected** stays off until you tick something. **Body** starts open; the others start closed. Tick a category's box to tick all its items, even while it is closed, or use the three-state **Select all** tick box. Each category heading shows its tick box, its name and "n of m selected"; its items are indented underneath, one line each. To remove any text, type it in the search box and press Enter. The search covers all text in the PDF (also invisible text) and lists the items that contain it: the same items as in the categories, not copies, so a tick in the search results is the same tick in its category and the counts always agree. Text that isn't in any listed item is grouped the way the categories group text and added to its category, marked "found by search" (if you don't tick it, it goes again when the search is cleared). Each search result has a small tag saying where it is: **Header**, **Footer**, **Body** or **Graphic** (mixed, for example "Header 12 · Body 1"). While a search is shown, the list holds only the search results, under the line "Search results for ... — n items". Clear the search with the ✕ button (or search for nothing) to bring the categories back; the categories holding a ticked result open, so you can see your ticks there. Then click **Remove Selected**; it removes everything that is ticked.

Each item shows its text (or a short name for a graphic) on one line, with a small round **?** after it: hover over it, or tab to it and press Enter, to see the full text, the kind of item, the pages it is on (and, for a search result, where it is) and why it looks like a watermark. Text you can't see on the page starts with **Hidden from view**: white text on a white page or text in the same colour as the box behind it, invisible text (render mode 3, such as an OCR layer), fully transparent text, tiny text (under 1.5 pt) or text outside the visible page. The list already holds everything you could find by pointing at the page: hidden text (even on one page only; many hidden lines of one kind, such as an OCR layer, are one item), text or graphics repeated on two or more pages, short codes that change per page at the same spot, form XObjects drawn on several pages, and text box annotations repeated across pages. Those OpenPage is less sure of are listed after the others, in their category, with "less likely" as their tag; hidden ones are tagged "hidden". Only visible, ordinary text on a single page is left out (search for it); the number left out is shown at the bottom of the list. Text drawn in the colour of what is behind it is found when the list opens, also over pictures (OpenPage checks the rendered pages in the background, so the dialog doesn't wait). The dialog shows "X of Y selected". The **Before** and **After** pictures show a page with the ticked items removed (◀ ▶ change the page). **Remove from** takes all pages or a list such as `1-3, 5`.

Click an entry (or a search result), not its tick box, to focus it: the preview jumps to its first page, **Before** outlines it with a red box (also on cropped and rotated pages) and **After** shows the page without it ("After (if removed)" when it isn't ticked); Up and Down move through the list and Space ticks the focused item. Focusing never changes the ticks. Under the preview, **−**, **+** and **Fit** zoom both pictures together (Fit to 400%; Ctrl + mouse wheel zooms at the pointer, drag to move); the pictures are drawn again at the zoomed size. Drag the divider between the list and the preview, and the divider between the **Item** and **Pages** headings, to resize them; both and the dialog's size are remembered. The Pages column shows how many pages an item is on, and a long title ends in "…" with its **?** still visible.

**Point at text in Before** to find text that is hard to see: a dashed box follows the pointer around the line of text under it, turned to the text's angle, so a diagonal watermark is boxed only when the pointer is on its letters, not anywhere in the big square around it. Text you can't see (white on white, the colour of the box behind it, invisible render mode, fully transparent, tiny or off the page) gets a purple box with a small **hidden** tag. Where items overlap, the smallest one under the pointer wins, so a small code under a diagonal watermark can still be pointed at. **Click** the boxed text to show it in the list: its category opens, the list scrolls to it and highlights it, and the preview outlines it in red; a search that would hide it is cleared. It is **not ticked**: tick it yourself to remove it. Anything watermark-like is already listed, so a click just finds its row; only ordinary text on a single page is added when clicked, marked "picked from preview" (like "found by search", it goes again when a search is run or cleared unless you tick it). A short code or number that changes on every page but sits at the same spot (same place, size and angle on most pages) is one item for all those pages from the start, and its **?** says "Similar text at the same spot on N pages", so one tick removes every page's code.

If the watermark isn't in the list, search for its text.

**Remove Selected** saves the result as a new PDF named "*name* (no watermark).pdf" (you can choose another name; saving over the original asks first), opens it in place of the original and checks it again; the status bar says how many items were removed. Your unsaved edits are included. Everything else on the pages stays exactly as it was.

When you **convert** a PDF into an editable document, **Leave out watermarks** in the open dialog (off by default; watermarks are never removed automatically unless you tick it) removes the watermarks OpenPage is sure about first, so they don't turn into text or pictures; the message bar names them.

In a Word document, **Layout › Watermark › Remove Watermark** removes the watermark (such as CONFIDENTIAL or DRAFT, or a picture behind the text) from every header. It asks you to confirm first and reminds you to only remove watermarks from documents you own or have permission to modify. In a protected Word document it is turned off until you enter the protection password (see "Protected Word documents").

Limitations: a watermark that is part of a scanned page image can't be removed, and neither can a watermark merged into one picture with the page's content. OpenPage can't add watermarks.

### Merging PDFs

**Merge PDFs** combines several PDF files into one new PDF. Find it on the **PDF** tab (Merge group) while a PDF is open for editing, or at any time under **File > Export > Merge PDFs**.

- **Add files...** picks one or more PDFs; you can also drag PDF files from Explorer onto the list. If a PDF is open, it is the first file (with its unsaved edits).
- Use **Move up** / **Move down**, or drag a row, to set the order. **Remove** (or Delete) takes a file out of the list. The same file can be added more than once.
- Each row shows the page count and a **Pages** box. Leave it blank for all pages, or type pages and ranges such as `1-3, 5, 8-` (`8-` means page 8 to the end). Wrong entries are explained under the row, and **Merge** stays off until every range is valid. One file is enough if you give it a range (this extracts those pages).
- A password-protected PDF asks for its password when you add it. If you cancel, that file is skipped and a note says so.
- **Merge** asks where to save (suggested name "Merged.pdf", next to the first file). It will not replace one of the files being merged. The merge runs in the background while the status bar shows its progress, and afterwards you can choose to open the result.

Pages keep their size and rotation. The merged PDF gets one bookmark per file, named after the file and pointing at its first page; a file's own bookmarks are kept under it when they point at pages you took. The source files are never changed.

Limitations: form fields and links that point to pages of other files are not kept, and the merged PDF is saved without a password (even if some of the sources had one).

### Removing a password

OpenPage can save a copy of a protected PDF or Word document without its password, but only when you know the password. Only remove passwords or restrictions from documents you own or have permission to modify. OpenPage never removes a protection without its password.

- Open the document (a password-protected .docx asks for its password; a PDF that only restricts printing, copying or changes opens without asking, view-only for what it forbids).
- Choose **File › Info › Remove Password**. This opens Save As with the name "*name* (no password)" and **Remove password** ticked. You can also tick **Remove password** in any Save As.
- Whenever a PDF has restrictions (printing, copying or changes), OpenPage asks for its owner password first and does not continue if it is wrong.
- A Word document that restricts editing keeps the restriction unless you enter its protection password (see "Protected Word documents"). A restriction without a password is removed without asking.

### Protected Word documents

A .docx can restrict editing (Restrict Editing: read-only, comments, tracked changes or forms only) or have a password to modify. OpenPage honours these protections:

- The document opens read-only. The message bar says "This document is protected. Enter the password to edit." Click **Enter Password...** (or **File › Info › Enter Password**) and type the protection password. If it is right, you can edit the document for this session.
- OpenPage keeps it simple: any kind of restriction makes the whole document read-only until the password is entered, even where the original app would allow some changes (for example comments or form fields).
- While it is read-only, the ribbon's editing tabs, headers and footers, notes, comments, Replace, **Inspect Document › Remove All** and **Remove Watermark** are turned off. Saving writes the file exactly as it was opened, with its protection; saving it as .rtf or .txt isn't possible until the password is entered. A PDF copy can still be saved or printed.
- After you enter the password, saving still keeps the protection. To save a copy without it, use **Remove Password** (see above); it doesn't ask again if you've already entered the password.
- A protection without a password shows **Edit Document** instead, which allows editing without asking.
- If the protection uses a password format OpenPage can't check, the document stays read-only and the protection can't be removed.

A password-protected .docx can be opened with its password, but OpenPage always saves .docx files without a password. Protected documents are never written to AutoRecover, so no unprotected copy is left in the data folder.

### Converting a PDF into an editable document

With **Convert to editable document** the conversion runs with a busy cursor and the progress in the status bar; a message bar then says the document was converted from a PDF. With **Leave out watermarks** (off by default) the watermarks OpenPage is sure about are left out (see "Removing watermarks").

What is converted:

- Text in paragraphs, read column by column on multi-column pages, with words hyphenated at line ends joined again.
- Fonts (or a similar installed font), sizes, bold, italic, colours, underline, strikethrough, superscript and subscript.
- Alignment, indents and spacing; larger or bold standalone lines become Heading 1, 2 or 3.
- Bulleted and numbered lists, and tables drawn with lines (including merged cells).
- Pictures, laid out as on the page: a picture alone between paragraphs stays in line with the text (left, centred or right like in the PDF); a picture with text flowing beside it gets Square text wrapping on its side; a page background or a picture with text printed on it goes Behind Text, and a stamp or signature drawn over the text goes In Front of Text, at its place on the page. Change any of them with Layout Options.
- Superscripts and subscripts (x², 1st, footnote numbers, H₂O) stay in their line; their font size is the size of the text around them, shown smaller.
- Lines, rectangles, rounded rectangles, circles and other drawn shapes, as shapes you can move, resize, rotate and recolour (Shape Format tab). They float at their place on the page and don't push the text around.
- Charts and diagrams drawn with many lines, as one picture (with their labels).
- The page size and margins (balanced when the PDF's margins are, and rounded to common values such as 1"), and a page break between the PDF's pages unless a paragraph runs on to the next page.

Saving: **Ctrl+S never changes the PDF.** It opens Save As with DOCX Document (.docx) selected; from then on the document is a normal .docx file. To get a PDF again, choose **PDF (*.pdf)** in Save As (or File › Export › Create PDF): this writes a PDF and leaves your document as it is.

If the PDF is protected with a password, OpenPage asks for it. If its permissions don't allow copying its content, converting it also needs its owner password (see "PDFs with permission restrictions"). Scanned pages that contain no text are inserted as pictures (OpenPage can't recognise the text in them). A damaged file shows a message and nothing changes.

Limitations: the converted document is made for editing, not for an exact copy of the look. Shapes stay at their place on the page while the text moves when you edit, so they can end up next to different text. A chart converted as a picture can't be edited piece by piece. Gradients, patterns and transparency in drawings come out as plain colours or are left out, and page backgrounds are left out. Text boxes, sidebars, forms, footnotes and tables without lines come in as ordinary paragraphs, sometimes in a different order. Running headers and footers and page numbers are left out. Rotated text is added as plain paragraphs. Fonts you don't have are replaced by similar ones.

### Your .docx files stay intact

When you save a .docx you opened, OpenPage changes only what you edited. Everything else (styles, headers, comments, tracked changes, equations, charts and so on) is written back exactly as it was saved. Content that OpenPage can show but not edit, such as equations, text boxes and charts, appears as a gray box and is kept when you save.

If a document contains something that saving would change, a yellow bar says so, and saving over the original asks first, with an option to save a copy instead. A teal bar only tells you about content that is kept but can't be edited here.

### Autosave and recovery

OpenPage saves a recovery copy of unsaved work every 2 minutes. If OpenPage or Windows stops unexpectedly, the next start offers to open the recovered document. Save it to keep it.

## Formatting text

### Characters

Select text, then use the **Home** tab:

| Format | Shortcut |
|---|---|
| Bold, italic, underline | Ctrl+B, Ctrl+I, Ctrl+U |
| Strikethrough | Ctrl+Shift+X |
| Subscript, superscript | Ctrl+=, Ctrl+Shift+= |
| Bigger or smaller text | Ctrl+Shift+> and Ctrl+Shift+< (or Ctrl+] and Ctrl+[) |
| Font dialog | Ctrl+D |
| Remove character formatting | Ctrl+Space |

The font and size boxes, **Text Highlight Color** and **Font Color** are next to these buttons. **Format Painter** copies the look of the selected text to the next text you select (Esc cancels it).

### Paragraphs

- Alignment: **Ctrl+L** left, **Ctrl+E** center, **Ctrl+R** right, **Ctrl+J** justify.
- **Line and Paragraph Spacing** sets the line spacing and the space before and after paragraphs.
- **Increase Indent** and **Decrease Indent** move the paragraph; for exact values, drag the markers on the ruler (View › Ruler) or open the Paragraph dialog from the corner of the Paragraph group.

### Pasting

**Ctrl+V** pastes with formatting. **Ctrl+Shift+V** (or Paste › Keep Text Only) pastes plain text that takes the formatting of where you paste it.

## Styles

Styles give headings and other text a consistent look, and they power the Navigation Pane and the table of contents.

- Put the cursor in a paragraph and click a style in the **Styles** gallery on the Home tab. Shortcuts: **Ctrl+Alt+1**, **2**, **3** for Heading 1 to 3 and **Ctrl+Shift+N** for Normal.
- Open the **Styles pane** (Ctrl+Alt+Shift+S or the corner arrow of the Styles group) for every style in the document.
- Right-click a style to **Modify** it: every paragraph using the style changes at once. **Update to Match Selection** copies the look of the selected text into the style, and **New Style** creates a style from the selection.

## Lists

- **Ctrl+Shift+L** or the **Bullets** button starts a bulleted list; **Numbering** starts a numbered one. The small arrows next to them open the bullet and number libraries.
- Press **Tab** at the start of a list item to move it one level down and **Shift+Tab** to move it up (Alt+Shift+Right and Alt+Shift+Left work anywhere in the item).
- **Multilevel List** applies outline numbering such as 1. / 1.1. / 1.1.1., or numbering linked to the heading styles.
- Right-click a numbered item for **Restart Numbering**, **Continue Numbering** and **Set Numbering Value**.
- Click **Bullets** or **Numbering** again to turn the list off for the current paragraph.

## Tables

1. Choose **Insert › Table** and move the mouse over the grid to pick the number of rows and columns, then click.
2. Type in the cells. **Tab** moves to the next cell (in the last cell it adds a row), **Shift+Tab** to the previous one. **Ctrl+Tab** types a tab character.
3. While the cursor is in a table, use the **Table Design** tab for table styles, shading and borders, and the **Table Layout** tab to insert or delete rows and columns, merge and split cells, set sizes, align cell text, sort, repeat header rows or convert the table to text.

Drag a column border to change its width. Right-click a table for the most common table commands.

Point at a table to show the **move handle** (a small teal square with a four-way arrow) outside its top-left corner. Click it to select the whole table, or drag it to move the table to another place. There is always a paragraph after a table, so you can click below it and type. **Ctrl+Shift+Enter** splits a table at the cursor's row.

## Pictures

- **Insert › Pictures** adds a picture from a file at the cursor. You can also paste a picture or drag one in from Explorer.
- Click a picture to select it, then drag a corner handle to resize it (the proportions are kept) or a side handle to stretch it. Drag the **round arrow** to rotate it (Shift: 15° steps). A see-through copy shows the result while you drag; the text moves when you let go, and **Esc** cancels. A picture in the text never gets wider than the text. The right-click menu and Insert tab can also make it larger or smaller.
- Drag a picture to move it: an in-line picture moves to the place in the text where you drop it, and a picture with text wrapping moves to the paragraph you drop it on, to its left, center or right.
- The **move handle**, a teal square with a four-way arrow, appears outside the top-left corner of the selected picture, shape or text box, and of one you point at. Drag it to move the object; the pointer shows a four-way arrow over it and over pictures in front of or behind the text.
- **References › Insert Caption** adds a numbered caption such as "Figure 1" above or below it.

### Signatures

**Insert › Signature** (also on the PDF tab when you edit a PDF) adds your handwritten signature.

1. The first time, the **Draw Signature** window opens. Sign in the white box with the mouse, a pen or your finger. The strokes are **smoothed automatically** as you draw (small hand jitters and corners are rounded off, so a mouse signature looks smooth). Choose a **black** or **blue** pen and a **Fine**, **Medium** or **Bold** line; **Undo Stroke** (Ctrl+Z) removes the last stroke and **Clear** starts again. You can give the signature a name.
2. **Save and Insert** saves the signature on this PC and inserts it. In a document it goes **in front of the text** at the cursor, 2 inches wide, so you can drag it (or its move handle) onto a signature line and resize it from a corner. In a PDF it goes in the middle of the page.
3. **Import from image…** (in the Draw Signature window and in My Signatures) uses a picture of your signature instead, for example a photo or scan of it signed on paper. Choose a PNG, JPG, BMP, GIF or TIFF file. The preview shows the signature with the paper made transparent and cropped to the ink; untick **Remove background** to keep the picture as it is. Very large pictures are scaled down, and pictures over 50 MB or 50 megapixels are refused.
4. Next time, **My Signatures** shows your saved signatures as thumbnails: click one to insert it, click **+ New signature** to draw another, **Import from image…** to add a picture, or click **×** on a signature to delete it (OpenPage asks first; documents it is already in keep their copy).

Drawn and imported signatures are saved automatically and stay until you delete them in My Signatures. They are kept as transparent PNG pictures in the **signatures** folder inside OpenPage-data (`%LOCALAPPDATA%\OpenPage` when OpenPage is installed), up to 20; saving the same picture twice keeps one copy, and when 20 are saved you delete one to add another. They never leave your PC.

## Shapes

**Insert › Shapes** opens a gallery of ready-made shapes, grouped into Lines, Rectangles, Basic Shapes (including the **Text Box**), Block Arrows, Equation Shapes, Flowchart, Stars and Banners, and Callouts.

1. Click a shape in the gallery. The pointer becomes a crosshair.
2. Drag on the page to draw the shape, or just click to insert a shape 1 inch wide and high. Hold **Shift** while dragging to draw a square, circle or regular shape, or a line at 15° steps. Press **Esc** to cancel.
3. The new shape floats **In Front of Text**, filled blue with a darker outline, and the **Shape Format** tab opens.

Working with a shape:
- **Select** it with a click. **Drag** it to move it (the pointer shows a four-way arrow), or nudge it with the arrow keys (**Ctrl+arrow** moves it by one pixel). **Delete** removes it.
- Drag one of the **eight white handles** to resize it (Shift on a corner keeps its proportions); a line has a handle at each end instead. Drag the **round arrow** above the shape to rotate it (Shift: 15° steps).
- Drag a **yellow handle** to change the shape's own proportions: the corner radius of a rounded rectangle, the size of an arrow head, where a callout points, and so on.
- **Text**: double-click the shape, just start typing while it is selected, or right-click › **Add Text** / **Edit Text**. All the Home tab formatting works in the shape. Press **Esc** or click outside to finish.
- Every change can be undone with **Ctrl+Z**, and shapes survive copy, cut and paste.

The **Shape Format** tab:
- **Insert Shapes**: more shapes, **Edit Shape › Change Shape** (keeps the formatting and text) and **Text Box**.
- **Shape Styles**: ready-made theme styles; **Shape Fill** (a color, no fill or a gradient); **Shape Outline** (a color, no outline, weight, dashes and arrows); **Shape Effects** (shadow and glow).
- **Text**: **Text Direction** (horizontal or rotated 90° / 270°), **Align Text** (top, middle or bottom of the shape), **Edit Text**.
- **Arrange**: **Position**, **Wrap Text** (also behind or in front of the text), **Bring Forward**, **Send Backward**, **Align** and **Rotate**, as for pictures. The **Layout Options** button next to a selected shape offers the wrapping styles at once.
- **Size**: height and width, and **Format Shape...** for all the settings in one dialog (fill and line, effects, text box margins and alignment, size and rotation).

Shapes and text boxes from .docx documents can be edited the same way and are saved so that other word processors show them unchanged. Groups of shapes, charts and SmartArt are kept exactly as they are but can't be edited here.

## Pages, sections, headers and footers

### Page setup

On the **Layout** tab, set the **Margins**, **Orientation** (portrait or landscape) and **Size** (Letter, Legal, A4, A5, Executive).

### Page and section breaks

- **Ctrl+Enter** (or Layout › Breaks › Page) starts a new page.
- **Layout › Breaks** also inserts section breaks (Next Page, Continuous, Even Page, Odd Page). Each section can have its own headers, footers and page numbering.

### Headers, footers and page numbers

1. Double-click the top or bottom margin of a page, or choose **Insert › Header** or **Insert › Footer**.
2. Type in the header or footer. All Home tab formatting works, and so do pictures, links and Date & Time.
3. **Insert › Page Number** (or the Page Number menu on the Header & Footer tab) adds a page number, for example "Page X of Y".
4. Press **Esc**, double-click the body text, or click **Close Header and Footer** to go back.

On the **Header & Footer** tab, **Different First Page** gives the first page of a section its own header (or none), **Different Odd & Even Pages** gives even pages their own, and **Link to Previous** decides whether a section reuses the previous section's header.

## References

### Table of contents

1. Format your headings with the Heading 1, Heading 2 and Heading 3 styles.
2. Put the cursor where the table should go and choose **References › Table of Contents › Automatic Table 1**.
3. When headings or page numbers change, click **Update Table** (or click in the table and press **F9**).

Each entry is a link: Ctrl+click it to jump to the heading.

### Footnotes and endnotes

- **References › Insert Footnote** (Ctrl+Alt+F) adds a note at the bottom of the page; **Insert Endnote** (Ctrl+Alt+D) adds one at the end of the document. Type the note, then press **Esc** to return to the text.
- Numbers update automatically. Double-click a number to jump between the note and the text, or hover it to read the note.
- Deleting the number in the text deletes the note.

### Captions, bookmarks and cross-references

- **Insert Caption** numbers figures, tables and equations automatically.
- **Insert › Bookmark** names a place in the document.
- **Cross-reference** inserts a reference to a heading, bookmark, figure or table (its text, number or page). Press **F9** to update references after editing.

### Fields

Fields such as page numbers, dates and the table of contents calculate their own text. **F9** updates the field at the cursor (select everything with Ctrl+A first to update all). **Shift+F9** shows the field's code and **Alt+F9** shows all codes. **Insert › Fields › Field** inserts any field.

## Review

### Spelling

OpenPage underlines misspelled words in red as you type. Right-click one for suggestions or **Add to Dictionary**. **F7** opens the Spelling pane to go through the whole document. **Review › Language** sets the language used for checking (it uses the spelling dictionaries that come with Windows). **Word Count** counts pages, words, characters, paragraphs and lines.

### Comments

1. Select text and choose **Review › New Comment** (Ctrl+Alt+M).
2. Type the comment in the card that opens to the right of the page.
3. Use **Reply**, **Resolve** and **Delete** on the card, and **Previous** and **Next** on the Review tab to go through comments.

Comments carry your name. Set it with **Review › User Name**.

### Track changes

Turn on **Review › Track Changes** (Ctrl+Shift+E) before editing someone else's document. Insertions are underlined and deletions struck through in your color, with a bar in the margin. Hover a change to see who made it and when.

To finish a review, use **Accept** or **Reject** (this change, all changes, or the change and move to the next one), or right-click a change. **All Markup** shows every change; **Simple Markup** shows only the margin bars.

## Find and replace

- **Ctrl+F** searches in the Navigation Pane: every match is highlighted and listed in the **Results** tab with its context.
- **Ctrl+H** opens Find and Replace. Click **More >>** for Match case, whole words, wildcards, formatting and special characters (such as ^p for a paragraph mark or ^t for a tab).
- **Replace All** is a single step that **Ctrl+Z** undoes.
- **Ctrl+G** goes to a page, section, line, bookmark, comment, footnote, table, picture or heading.

## Read Mode

Read Mode shows only the pages, full screen, with no ribbon, status bar, rulers or side panes. It works for documents and for PDFs opened with Edit as PDF, and nothing can be edited while it is on.

- **Start:** View › Read Mode, the full-screen button in the status bar, or **F11**.
- **Move:** mouse wheel, Page Up, Page Down, Space (Shift+Space goes back), the arrow keys, Home and End.
- **Zoom:** Ctrl+mouse wheel, Ctrl+plus, Ctrl+minus, or the buttons in the top bar.
- **Top bar:** move the mouse to the top edge to show it: "Page X of Y", zoom out, zoom in, Fit width and Exit Read Mode. It hides again after about two seconds.
- **Exit:** Esc, F11 or the Exit Read Mode button. The window, ribbon, panes, zoom and reading position come back as they were.

## Printing and PDF

- **File › Print** (Ctrl+P) prints the document. **Print Preview** shows the pages first.
- **File › Export as PDF** (or Save As › PDF) saves the document as a PDF file.

Printouts and PDFs use the same page breaks you see on screen, including headers, footers, footnotes and tracked changes.

A PDF opens in your PDF viewer as soon as it is saved, from Create PDF, Save As or printing to Microsoft Print to PDF. To turn this off, clear **Open file after publishing** in the File › Export › Create PDF save window; the choice is remembered for all three.

Pictures keep all their pixels in a PDF: an ordinary JPEG photo goes in as its original file, other pictures without quality loss. When you print to **Microsoft Print to PDF**, OpenPage asks where to save and writes the PDF itself, because that printer's driver recompresses pictures (a PDF always gets one copy). Password-protected and restricted PDFs still go through the driver.

## Keyboard shortcuts

| Shortcut | Action |
|---|---|
| Ctrl+N, Ctrl+O, Ctrl+S | New, Open, Save |
| F12 or Ctrl+Shift+S | Save As |
| Ctrl+P | Print |
| Ctrl+Z, Ctrl+Y | Undo, Redo |
| Ctrl+X, Ctrl+C, Ctrl+V | Cut, Copy, Paste |
| Ctrl+Shift+V | Paste text only |
| Ctrl+A | Select all |
| Ctrl+F, Ctrl+H, Ctrl+G | Search, Replace, Go To |
| Ctrl+B, Ctrl+I, Ctrl+U | Bold, Italic, Underline |
| Ctrl+D | Font dialog |
| Ctrl+Space | Clear character formatting |
| Ctrl+L, Ctrl+E, Ctrl+R, Ctrl+J | Align left, center, right, justify |
| Ctrl+Shift+L | Bullets |
| Ctrl+Alt+1, 2, 3 | Heading 1, 2, 3 |
| Ctrl+Shift+N | Normal style |
| Ctrl+Alt+Shift+S | Styles pane |
| Ctrl+K | Insert link |
| Ctrl+Enter | Page break |
| Ctrl+Alt+F, Ctrl+Alt+D | Footnote, Endnote |
| Ctrl+Alt+M | New comment |
| Ctrl+Shift+E | Track Changes on or off |
| F1 | This user guide |
| F11 | Read Mode on or off |
| F7 | Spelling pane |
| F9, Shift+F9, Alt+F9 | Update field, show field code, show all codes |
| Tab, Shift+Tab | List level, or next and previous table cell |
| Esc | Leave a header, footer or note; stop Format Painter; finish editing text in a PDF |
| Delete | Delete the selected text block (PDF edited as a PDF) |
| Ctrl+mouse wheel | Zoom |

## Portable use and the data folder

OpenPage keeps its settings (window size, zoom, recent files, your user name), your custom dictionary, your saved signatures, recovery copies and logs in a folder named **OpenPage-data** next to OpenPage.exe, so they travel with it on a USB stick.

An installed copy (made by the installer, either for all users or for your account only) always uses **%LOCALAPPDATA%\OpenPage** instead; the installer marks it with a small OpenPage.installed file next to OpenPage.exe, and a copy inside Program Files counts as installed too. If the OpenPage-data folder can't be written, for example on a read-only drive or on a locked USB stick, OpenPage also uses **%LOCALAPPDATA%\OpenPage**.

To reset OpenPage to its defaults, close it and delete the OpenPage-data folder. To remove OpenPage completely, delete OpenPage.exe and that folder; nothing else is left behind except a small unpacked runtime cache in your temporary folder.

## Acceptable use

Use OpenPage only on documents you own or have permission to change. OpenPage never cracks, guesses or bypasses passwords: a protection is lifted only when you give its password. See the [Acceptable Use policy](https://github.com/jlab1201/OpenPage/blob/main/ACCEPTABLE_USE.md), also included as ACCEPTABLE_USE.md next to OpenPage.exe and linked from **File › About**.

## Troubleshooting and limitations

### If something goes wrong

- If OpenPage runs into a problem, it saves your unsaved work, writes a report to the **Logs** folder in the data folder and shows a message. Choose **Continue** to keep working (saving your documents soon is a good idea) or **Close OpenPage**. The next start offers the saved copy.
- Errors while saving, printing or exporting are also written to **openpage.log** in the Logs folder of the data folder.
- A document that won't open may be damaged or in an unsupported format. Try opening it in another program and saving it again as .docx.
- If the window opens off screen or looks wrong, delete **settings.json** in the data folder.
- Windows SmartScreen may warn about an unknown app the first time. Choose **More info › Run anyway** if you got OpenPage from a source you trust.

### Known limitations

- Pages break between whole paragraphs and table rows: a paragraph never splits across two pages, and there is no widow and orphan control.
- The whole document is shown and printed with one page size and set of margins (those of the last section); each section still keeps its own settings in the file.
- Equations, groups of shapes, charts and SmartArt are kept but shown as gray boxes and can't be edited; so are shapes and text boxes in headers, footers, footnotes and comments.
- Shapes: the text wraps around a shape's rectangle (not its outline), a shape's text can't hold tables or pictures, and shapes can't be grouped.
- There is no grammar checker; spelling uses the dictionaries installed with Windows.
- Content controls (form fields) become plain text when saved.
- Formatting changes, paragraph marks and header and footer edits aren't tracked by Track Changes.
- Old .doc files can't be opened.
- PDF files edited as PDFs: only recognisable text can be edited (not symbol text, text in forms or on rotated pages); changed text uses installed fonts; scanned pages can't be edited (no text recognition).
- PDF files converted for editing: drawings become floating shapes (charts become pictures), complex layouts become plain paragraphs, and scanned pages stay pictures (no text recognition).

OpenPage is an independent project. It is not affiliated with, endorsed by or sponsored by Microsoft, and it contains no Microsoft Office code. Microsoft Word is a trademark of Microsoft Corporation.
