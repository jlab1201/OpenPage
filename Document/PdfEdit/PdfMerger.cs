using System.IO;
using System.Text.RegularExpressions;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using OpenPage.Document.Pdf;
using PdfSharpReader = PdfSharp.Pdf.IO.PdfReader;

namespace OpenPage.Document.PdfEdit;

/// <summary>One file of a merge: a path (or bytes, for a PDF with unsaved edits), its open password and the pages to take
/// (blank = all; "1-3, 5, 8-").</summary>
public sealed class PdfMergeInput
{
    public string Path { get; set; }
    /// <summary>Used instead of reading Path (the open PDF with its unsaved edits).</summary>
    public byte[] Bytes { get; set; }
    public string Password { get; set; }
    /// <summary>The verified owner (permissions) password of a restricted file: merging it needs one (its restrictions can't
    /// be carried into the merged file; see NeedsOwnerPassword).</summary>
    public string OwnerPassword { get; set; }
    public string Pages { get; set; }
}

/*
 * Merge PDFs (MainWindow.PdfMerge.cs, Dialogs/PdfMergeDialog.cs). Pages are imported in order with PDFsharp (Import mode, so
 * the sources are only read and never changed): each page keeps its size, rotation and content. Every source file gets a
 * top-level bookmark named after the file that points at its first page; the source's own bookmarks (outline) go under it
 * when they point at pages that were taken. Form fields, document-level JavaScript and links to pages of other files
 * aren't kept. The result is never encrypted, so like Save and Remove Watermark, a file with permission restrictions
 * (permissions-only, or opened without its owner password) is only merged with its verified owner password
 * (PdfMergeInput.OwnerPassword; MainWindow.PdfMerge.cs asks for it), otherwise Merge refuses it.
 */
public static class PdfMerger
{
    /// <summary>Page ranges such as "1-3, 5, 8-" (also "-3" = 1-3) to 0-based page indexes in the order typed. Blank = every page.
    /// False with a short message (what is wrong) for anything else.</summary>
    public static bool TryParseRanges(string text, int pageCount, out List<int> pages, out string error)
    {
        pages = new List<int>();
        error = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            for (int i = 0; i < pageCount; i++) pages.Add(i);
            return true;
        }
        foreach (var raw in text.Split(new[] { ',', ';' }, StringSplitOptions.None))
        {
            if (Regex.IsMatch(raw, @"\d\s+\d")) { error = $"\"{raw.Trim()}\": separate pages with commas."; pages = null; return false; }
            var part = Regex.Replace(raw, @"\s+", "");
            if (part.Length == 0) { error = "Empty entry. Use ranges such as 1-3, 5, 8-."; pages = null; return false; }
            var m = Regex.Match(part, @"^(\d*)(-?)(\d*)$");
            if (!m.Success || (m.Groups[1].Length == 0 && m.Groups[3].Length == 0))
            {
                error = $"\"{raw.Trim()}\" isn't a page or range. Use numbers such as 1-3, 5, 8-.";
                pages = null;
                return false;
            }
            bool dash = m.Groups[2].Length > 0;
            if (!int.TryParse(m.Groups[1].Length > 0 ? m.Groups[1].Value : "1", out var from) ||
                !int.TryParse(m.Groups[3].Length > 0 ? m.Groups[3].Value : (dash ? pageCount.ToString() : m.Groups[1].Value), out var to))
            {
                error = $"\"{raw.Trim()}\" is too large.";
                pages = null;
                return false;
            }
            if (!dash) to = from;
            if (from < 1 || to < 1) { error = "Pages start at 1."; pages = null; return false; }
            if (from > pageCount || to > pageCount)
            {
                error = $"Page {Math.Max(from, to)} doesn't exist: the file has {pageCount} page{(pageCount == 1 ? "" : "s")}.";
                pages = null;
                return false;
            }
            if (from > to) { error = $"\"{raw.Trim()}\" goes backwards. Write it as {to}-{from}."; pages = null; return false; }
            for (int p = from; p <= to; p++) pages.Add(p - 1);
        }
        return true;
    }

    /// <summary>Opens a PDF for reading and returns its page count. Throws PdfPasswordException (needs / wrong password) or
    /// InvalidDataException (not a readable PDF).</summary>
    public static int PageCount(PdfMergeInput input)
    {
        using var doc = Open(input);
        return doc.PageCount;
    }

    /// <summary>True when the input has permission restrictions that the (unencrypted) merged file would drop and its
    /// password isn't the owner password: merging it needs the owner password (VerifyOwnerPassword). Throws
    /// InvalidDataException for files that can't be read (Merge reports those).</summary>
    public static bool NeedsOwnerPassword(PdfMergeInput input)
    {
        var bytes = ReadChecked(input);
        return PdfLimits.RunWithLargeStack(() => PdfEditWriter.RequiresOwnerPasswordToSave(bytes, string.IsNullOrEmpty(input.Password) ? null : input.Password));
    }

    /// <summary>True when ownerPassword is the input's owner (permissions) password.</summary>
    public static bool VerifyOwnerPassword(PdfMergeInput input, string ownerPassword)
    {
        var bytes = ReadChecked(input);
        return PdfLimits.RunWithLargeStack(() => PdfEditWriter.VerifyOwnerPassword(bytes, ownerPassword));
    }

    /// <summary>The input's bytes, checked against the size / decompression limits (PdfLimits.cs).</summary>
    private static byte[] ReadChecked(PdfMergeInput input)
    {
        try
        {
            var bytes = input.Bytes ?? PdfLimits.ReadFile(input.Path);
            PdfLimits.Validate(bytes);
            return bytes;
        }
        catch (PdfLimitException ex) { throw new InvalidDataException(PdfLimitException.FriendlyMessage, ex); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new InvalidDataException(ex.Message, ex); }
    }

    /// <summary>Opens one input (size / decompression limits first: PdfLimits.cs; parsed on a large-stack thread).</summary>
    private static PdfDocument Open(PdfMergeInput input) => Open(input, out _);

    private static PdfDocument Open(PdfMergeInput input, out byte[] bytes)
    {
        var data = ReadChecked(input);
        bytes = data;
        return PdfLimits.RunWithLargeStack(() => OpenParsed(input, data));
    }

    private static PdfDocument OpenParsed(PdfMergeInput input, byte[] bytes)
    {
        try
        {
            var doc = PdfSharpReader.Open(new MemoryStream(bytes), string.IsNullOrEmpty(input.Password) ? null : input.Password, PdfDocumentOpenMode.Import);
            if (doc.PageCount == 0) throw new InvalidDataException("The PDF has no pages.");
            return doc;
        }
        catch (InvalidDataException) { throw; }
        catch (Exception ex)
        {
            // PdfPig tells an encrypted file that needs a (another) password from one that is simply damaged
            try
            {
                var options = new UglyToad.PdfPig.ParsingOptions { UseLenientParsing = true, SkipMissingFonts = true };
                if (!string.IsNullOrEmpty(input.Password)) options.Password = input.Password;
                using var pig = UglyToad.PdfPig.PdfDocument.Open(bytes, options);
            }
            catch (UglyToad.PdfPig.Exceptions.PdfDocumentEncryptedException) { throw new PdfPasswordException(!string.IsNullOrEmpty(input.Password)); }
            catch (Exception) { }
            if (ex.Message.Contains("password", StringComparison.OrdinalIgnoreCase)) throw new PdfPasswordException(!string.IsNullOrEmpty(input.Password));
            throw new InvalidDataException("This file isn't a PDF that OpenPage can read.", ex);
        }
    }

    /// <summary>Merges the inputs into one PDF (bytes). progress(done, total) counts pages. Throws InvalidDataException with a
    /// message naming the file for anything that can't be merged.</summary>
    public static byte[] Merge(IReadOnlyList<PdfMergeInput> inputs, Action<int, int> progress = null, CancellationToken cancel = default)
    {
        if (inputs == null || inputs.Count == 0) throw new InvalidDataException("There are no files to merge.");
        var opened = new List<(PdfMergeInput Input, PdfDocument Doc, List<int> Pages)>();
        try
        {
            int total = 0;
            foreach (var input in inputs)
            {
                var name = input.Path == null ? "PDF" : System.IO.Path.GetFileName(input.Path);
                PdfDocument doc;
                byte[] bytes;
                try { doc = Open(input, out bytes); }
                catch (PdfPasswordException) { throw new InvalidDataException($"\"{name}\" needs a password."); }
                catch (InvalidDataException ex) { throw new InvalidDataException($"\"{name}\": {ex.Message}", ex); }
                // its restrictions can't be kept in the merged file: only with the file's owner password (as Save does)
                var password = string.IsNullOrEmpty(input.Password) ? null : input.Password;
                if (PdfEditWriter.RequiresOwnerPasswordToSave(bytes, password) && !PdfEditWriter.VerifyOwnerPassword(bytes, input.OwnerPassword))
                {
                    doc.Dispose();
                    throw new InvalidDataException($"\"{name}\" has permission restrictions; merging it needs its owner password.");
                }
                if (!TryParseRanges(input.Pages, doc.PageCount, out var pages, out var error))
                {
                    doc.Dispose();
                    throw new InvalidDataException($"\"{name}\": {error}");
                }
                opened.Add((input, doc, pages));
                total += pages.Count;
            }

            var merged = new PdfDocument();
            merged.Info.Creator = "OpenPage";
            int done = 0;
            foreach (var (input, doc, pages) in opened)
            {
                cancel.ThrowIfCancellationRequested();
                var imported = new Dictionary<int, PdfPage>(); // source page index -> page in the merged file (first copy)
                foreach (var index in pages)
                {
                    cancel.ThrowIfCancellationRequested();
                    var page = merged.AddPage(doc.Pages[index]);
                    imported.TryAdd(index, page);
                    done++;
                    progress?.Invoke(done, total);
                }
                var title = input.Path != null ? System.IO.Path.GetFileNameWithoutExtension(input.Path) : "PDF";
                var top = merged.Outlines.Add(title, merged.Pages[done - pages.Count], true);
                try { CopyOutline(doc, imported, top.Outlines); }
                catch (Exception) { } // the file bookmark is enough when a source's outline can't be read
            }
            if (merged.Outlines.Count > 0) merged.PageMode = PdfPageMode.UseOutlines;
            using var ms = new MemoryStream();
            merged.Save(ms, false);
            return ms.ToArray();
        }
        finally { foreach (var o in opened) o.Doc.Dispose(); }
    }

    private static void CopyOutline(PdfDocument source, Dictionary<int, PdfPage> imported, PdfOutlineCollection target)
    {
        var byObject = new Dictionary<int, int>(); // source page object number -> index
        for (int i = 0; i < source.PageCount; i++) byObject[source.Pages[i].Internals.ObjectNumber] = i;
        void Walk(PdfOutlineCollection items, PdfOutlineCollection into)
        {
            foreach (PdfOutline item in items)
            {
                PdfOutlineCollection children = into;
                var dest = item.DestinationPage;
                if (dest != null && byObject.TryGetValue(dest.Internals.ObjectNumber, out var index) && imported.TryGetValue(index, out var page))
                    children = into.Add(item.Title, page, item.Opened).Outlines; // an entry that points at a page that was taken
                if (item.HasChildren) Walk(item.Outlines, children);
            }
        }
        if (source.Outlines != null && source.Outlines.Count > 0) Walk(source.Outlines, target);
    }
}
