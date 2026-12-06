using System.IO;
using System.Windows;
using System.Windows.Documents;

namespace OpenPage.Document;

/// <param name="Unsupported">Content in the original file that won't survive a save (e.g. "comments").</param>
public record LoadedDocument(FlowDocument Doc, PageSetup Page, IReadOnlyList<string> Unsupported)
{
    /// <summary>Original .docx bytes; saving to .docx edits a copy of this package in place (see Ooxml.cs).</summary>
    public byte[] SourcePackage { get; init; }

    /// <summary>Content that is kept on save but can't be edited here (e.g. "headers and footers").</summary>
    public IReadOnlyList<string> PreservedContent { get; init; } = Array.Empty<string>();

    /// <summary>Sections with their headers/footers (see Sections.cs); null means one section using Page.</summary>
    public DocumentSections Sections { get; init; }

    /// <summary>Comments, footnotes/endnotes and track-changes settings (see Review.cs); null means none.</summary>
    public DocumentReview Review { get; init; }

    /// <summary>Converted from a PDF (Document/PdfReader.cs): Save goes to Save As, nothing of the PDF is kept.</summary>
    public bool FromPdf { get; init; }

    /// <summary>PDF conversion notes for the message bar ("some graphics could not be converted", ...).</summary>
    public IReadOnlyList<string> PdfNotes { get; init; } = Array.Empty<string>();

    /// <summary>PDF conversion summary for the status bar ("3 pages, 1 table, 2 pictures").</summary>
    public string PdfStats { get; init; }

    public void Deconstruct(out FlowDocument doc, out PageSetup page)
    {
        doc = Doc;
        page = Page;
    }
}

/// <summary>Loads and saves documents by file extension.</summary>
public static class FileFormats
{
    public const string OpenFilter =
        "All supported documents|*.docx;*.docm;*.dotx;*.rtf;*.txt;*.pdf|DOCX Document (*.docx)|*.docx;*.docm|DOCX Template (*.dotx)|*.dotx|Rich Text Format (*.rtf)|*.rtf|Plain Text (*.txt)|*.txt|PDF Files (*.pdf)|*.pdf";

    /// <summary>Save As types; the PDF entry (index 4) is written by MainWindow's PDF export, not by Save.</summary>
    public const string SaveFilter =
        "DOCX Document (*.docx)|*.docx|Rich Text Format (*.rtf)|*.rtf|Plain Text (*.txt)|*.txt|PDF (*.pdf)|*.pdf";

    /// <summary>1-based Save As filter index of an extension (Word Document for anything else).</summary>
    public static int SaveFilterIndex(string ext) => (ext ?? "").ToLowerInvariant() switch { ".rtf" => 2, ".txt" => 3, ".pdf" => 4, _ => 1 };

    public static bool CanSave(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".docx" or ".rtf" or ".txt";

    public static LoadedDocument Load(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        switch (ext)
        {
            case ".docx":
            case ".docm":
            case ".dotx":
                return DocxReader.Load(path);
            case ".pdf":
                return PdfReader.Load(path); // converted to an editable document (PDF Reflow)
            case ".doc":
                throw new NotSupportedException(
                    "Legacy binary .doc files are not supported.\nOpen it in another program and save it as .docx first.");
            case ".rtf":
            case ".txt":
            default:
                var doc = DocHelpers.CreateDocument();
                var range = new TextRange(doc.ContentStart, doc.ContentEnd);
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    if (ext == ".rtf")
                    {
                        range.Load(fs, DataFormats.Rtf);
                        SafeFonts.Sweep(doc); // RTF font table names may carry "location#Family"
                    }
                    else
                    {
                        using var reader = new StreamReader(fs, detectEncodingFromByteOrderMarks: true);
                        range.Text = reader.ReadToEnd();
                    }
                }
                if (doc.Blocks.Count == 0) doc.Blocks.Add(new Paragraph());
                return new LoadedDocument(doc, new PageSetup(), Array.Empty<string>());
        }
    }

    /// <param name="sourcePackage">Original .docx bytes when the document came from a .docx (enables preserve mode).</param>
    /// <param name="sections">Sections and headers/footers (null = one section using page).</param>
    public static void Save(FlowDocument doc, PageSetup page, string path, byte[] sourcePackage = null, DocumentSections sections = null,
                            DocumentReview review = null, Func<byte[], bool, byte[]> finishDocx = null)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".pdf") throw new NotSupportedException("PDF files are written by the PDF export (File › Export or Save As PDF).");
        if (ext is ".docm" or ".dotx")
            throw new NotSupportedException("Macro-enabled documents (.docm) and templates (.dotx) can be opened but not saved, because their macros and template settings would be lost.\nSave it as a .docx file instead.");
        if (ext != ".docx" && ext != ".rtf" && ext != ".txt")
            throw new NotSupportedException($"Files of type \"{ext}\" can't be saved. Use .docx, .rtf or .txt.");
        if (ext == ".docx")
        {
            DocxWriter.Save(doc, page, path, sourcePackage, sections, review, finishDocx);
            return;
        }
        var range = new TextRange(doc.ContentStart, doc.ContentEnd);
        using var ms = new MemoryStream();
        if (ext == ".rtf") range.Save(ms, DataFormats.Rtf);
        else
        {
            using var writer = new StreamWriter(ms, new System.Text.UTF8Encoding(true), leaveOpen: true);
            writer.Write(range.Text);
        }
        AtomicFile.Write(path, ms.ToArray());
    }
}
