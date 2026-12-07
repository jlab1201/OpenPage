OpenPage {VERSION}
====================

OpenPage is a free word processor and PDF editor for Windows. It writes .docx
documents and reads, edits, converts and merges PDFs.

Built {DATE}.


How to run
----------
Double-click OpenPage.exe. There is nothing to install: copy it anywhere you
like (Desktop, a folder, a USB stick) and run it from there.

{REQUIREMENTS}

OpenPage does not install anything, does not write to the registry and does
not change your file associations. To open a document, use File > Open, drag
the file onto the OpenPage window, or drag it onto OpenPage.exe.
PDF files: OpenPage asks whether to edit the PDF itself (the layout and all
graphics stay; you edit the text on the page and Save updates the PDF) or to
convert it into an editable document (saving that makes a new .docx document
and never changes the PDF).

The first start takes a little longer while Windows unpacks the program to
your temporary folder. Later starts are faster.

Windows SmartScreen may warn that the app is unrecognized because it isn't
signed. If you got it from a source you trust, choose "More info" and then
"Run anyway".


Help
----
Press F1 in OpenPage, or open "OpenPage User Guide.docx".


Where your settings are kept
----------------------------
Settings, recent files, your custom dictionary, recovery copies of unsaved
work and logs are kept in an "OpenPage-data" folder next to OpenPage.exe, so
they travel with it. If that folder can't be created (for example on a
read-only drive or under Program Files), %LOCALAPPDATA%\OpenPage is used.
The first time it starts, OpenPage copies your settings and custom dictionary
from the data folder of the earlier version of this app, if there is one
next to it, and leaves that old folder as it was.

To reset OpenPage, delete the OpenPage-data folder. To uninstall it, delete
OpenPage.exe and that folder.


If something goes wrong
-----------------------
If OpenPage runs into a problem it saves your unsaved work (offered the next
time you start) and writes a report to OpenPage-data\Logs. Please include
that report when you report a problem.


License
-------
OpenPage is free software under the MIT License (LICENSE.txt). It uses
open-source components listed in THIRD-PARTY-NOTICES.txt.


Acceptable use
--------------
Use OpenPage only on documents you own or have permission to change.
OpenPage never cracks or bypasses passwords: a protected document or a PDF
with permission restrictions needs its password for the actions it forbids.
See ACCEPTABLE_USE.md (included next to OpenPage.exe).

OpenPage is an independent project. It is not affiliated with, endorsed by
or sponsored by Microsoft, and it contains no Microsoft Office code.
Microsoft Word is a trademark of Microsoft Corporation.
