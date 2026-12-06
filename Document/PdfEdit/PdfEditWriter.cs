using System.IO;
using System.Text;
using System.Windows;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;
using PdfSharpReader = PdfSharp.Pdf.IO.PdfReader;

namespace OpenPage.Document.PdfEdit;

/*
 * Writes text edits into a PDF (Save, Save As PDF, print/export of the edited PDF and the page previews):
 *  1. the page's content streams are scanned (PdfTextScanner.cs); every text-showing operator that drew a removed glyph is
 *     rewritten as a TJ that keeps the other glyphs (as hex strings) and puts a negative-kerning number of exactly the
 *     removed glyphs' advance where they were - -1000 × (w0 + (Tc + Tw) / Tfs) per glyph - so no other text moves.
 *     Every other byte of the stream - paths, images, shadings, XObjects, marked content, inline images - is copied as is;
 *     Tj, ' and " become TJ (' and " keep their T* / Tw / Tc effects explicitly);
 *  2. the new text is drawn on top with PDFsharp (XGraphics, Append): the mapped installed font, embedded as a subset with
 *     Unicode (Identity-H + ToUnicode, so the text stays searchable), same size, colour and baseline;
 *  3. inserted pictures and shapes (PdfObject) are drawn on top with PDFsharp too: pictures as image XObjects (a PNG's
 *     transparency becomes a soft mask, so a signature lets the page show through), shapes as vector paths;
 *  4. pages without edits aren't touched. The file opens in Modify mode with the password; a file that needs its owner
 *     password for that is rebuilt from its pages instead (outline and forms aren't kept; Warning says so). An encrypted
 *     file is saved encrypted again with AES-256 (open password kept, owner password the typed one, or the open password when the original had it as both, else a random one; a restricted file needs its owner password to save, RequiresOwnerPasswordToSave; the session then works on an AES-128 copy because Windows' renderer can't open AES-256: ViewCopyOf), unless it is saved without the password
 *     (removePassword: SaveUnprotected; a permissions-only file needs its owner password for that, VerifyOwnerPassword).
 * PDFsharp's XGraphics maps its y down from MediaBox height minus the box's lower edge (x minus its left edge): ToXg.
 */
public sealed class PdfPageEdits
{
    public int Page;
    public HashSet<int> Removed = new();
    public List<DrawnLine> Lines = new();
    /// <summary>Glyph count of the original page (a check that the page is the one the blocks were found on).</summary>
    public int GlyphCount;
    public Dictionary<int, double> FallbackW0 = new();
    /// <summary>Inserted pictures and shapes, drawn on top in this order.</summary>
    public List<PdfObject> Objects = new();
    public bool IsEmpty => Removed.Count == 0 && Lines.Count == 0 && Objects.Count == 0;
}

public static class PdfEditWriter
{
    /// <summary>The whole document with the edits applied (PDF bytes).</summary>
    public static byte[] BuildDocument(byte[] original, string password, IReadOnlyCollection<PdfPageEdits> edits, out string warning) =>
        BuildDocument(original, password, edits, out warning, removePassword: false, ownerPassword: null);

    /// <summary>The whole document with the edits applied; removePassword: written without encryption or permission
    /// restrictions (ownerPassword: the verified owner password of a permissions-only file, opened with it so nothing is lost).</summary>
    public static byte[] BuildDocument(byte[] original, string password, IReadOnlyCollection<PdfPageEdits> edits, out string warning,
                                       bool removePassword, string ownerPassword)
    {
        var openWith = !string.IsNullOrEmpty(ownerPassword) ? ownerPassword : password;
        // Writing a restricted file without its protection needs its owner password (verified here too, not only by the caller):
        // a user password alone never lifts the permission restrictions.
        if (removePassword) EnsureMayRemoveProtection(original, openWith);
        var encrypted = !removePassword && IsEncrypted(original, openWith);
        var doc = OpenForChanges(original, openWith, out warning, out var rebuilt);
        // A file whose restrictions can't be carried over (opened without its owner password) must not be saved as a copy that
        // silently lacks them: the caller asks for the owner password first (RequiresOwnerPasswordToSave).
        if (encrypted && rebuilt && HasRestrictions(original, openWith))
            throw new InvalidOperationException("This PDF has permission restrictions; saving it needs its owner password.");
        foreach (var e in edits.Where(e => !e.IsEmpty)) ApplyToPage(doc.Pages[e.Page], e);
        if (removePassword) return SaveUnprotected(doc);
        return SaveLikeOriginal(doc, original, password, ownerPassword, encrypted, rebuilt);
    }

    /// <summary>A changed document saved the way the original was protected: unencrypted when it wasn't (encrypted false),
    /// otherwise AES-256 with its open password and permission flags (see the comments below for the owner password).
    /// Shared by Save (BuildDocument) and the Watermark Remover (PdfWatermarks.Remove).</summary>
    internal static byte[] SaveLikeOriginal(PdfSharp.Pdf.PdfDocument doc, byte[] original, string password, string ownerPassword, bool encrypted, bool rebuilt)
    {
        if (!encrypted) return Save(doc, null);
        // Encrypted again (AES-256) with the open password it had; the owner password is the one typed, or the open password
        // when the file has no other (an owner-only file), or the open password when the original had it as both its user and
        // its owner password; otherwise a random one. Only an owner password the program invents must differ from the user one.
        string user = string.IsNullOrEmpty(password) ? null : password, owner = null;
        bool sameAsUser = false;
        if (!string.IsNullOrEmpty(ownerPassword) && ownerPassword != user) owner = ownerPassword;
        else if (!rebuilt && user != null && !RequiresOpenPassword(original))
        {
            owner = user; // the open password was the file's owner password and nothing is needed to open it
            user = null;
        }
        else if (!rebuilt && user != null && PdfUserPassword.Matches(original, user))
        {
            owner = user; // opened with owner permissions (Modify) by a password that is also the user password: keep it as both
            sameAsUser = true;
        }
        return SaveEncrypted(doc, user, owner, sameAsUser);
    }

    /// <summary>True when saving changes to this encrypted PDF needs its owner password (a typed or known one is passed as
    /// ownerPassword / password): it has permission restrictions that can't be carried over without it.</summary>
    public static bool RequiresOwnerPasswordToSave(byte[] bytes, string password)
    {
        if (!IsEncrypted(bytes, password)) return false;
        if (VerifyOwnerPassword(bytes, password)) return false;
        return HasRestrictions(bytes, password);
    }

    /// <summary>True when the PDF's permission flags deny anything (print, modify, copy, annotate, fill forms, assemble); a file
    /// that can't be read is taken to have restrictions.</summary>
    public static bool HasRestrictions(byte[] bytes, string password)
    {
        try
        {
            using var doc = PdfSharpReader.Open(new MemoryStream(bytes), password, PdfDocumentOpenMode.Import);
            var s = doc.SecuritySettings;
            return !(s.PermitPrint && s.PermitModifyDocument && s.PermitExtractContent && s.PermitAnnotations && s.PermitFormsFill && s.PermitAssembleDocument);
        }
        catch (Exception) { return true; }
    }

    /// <summary>True when the file can't be opened without a password at all (an open / user password is set).</summary>
    private static bool RequiresOpenPassword(byte[] bytes)
    {
        try { using var doc = PdfSharpReader.Open(new MemoryStream(bytes), null, PdfDocumentOpenMode.Import); return false; }
        catch (Exception) { return true; }
    }

    /// <summary>A PDF's bytes without its password (password: the one it opens with, or its owner password); the same
    /// bytes when it isn't encrypted. Used after the Watermark Remover when the copy is saved without a password.</summary>
    public static byte[] RemoveProtection(byte[] bytes, string password, out string warning)
    {
        warning = null;
        if (!IsEncrypted(bytes, password)) return bytes;
        EnsureMayRemoveProtection(bytes, password);
        return SaveUnprotected(OpenForChanges(bytes, password, out warning));
    }

    /// <summary>Throws InvalidOperationException when an encrypted PDF with permission restrictions would be written without
    /// its protection and password isn't its owner password (the user password alone doesn't lift the restrictions).</summary>
    internal static void EnsureMayRemoveProtection(byte[] bytes, string password)
    {
        if (!IsEncrypted(bytes, password) || VerifyOwnerPassword(bytes, password)) return;
        if (HasRestrictions(bytes, password))
            throw new InvalidOperationException("This PDF has permission restrictions; removing its protection needs its owner password.");
    }

    /// <summary>What a PDF's permission flags allow (all true for an unencrypted file).</summary>
    public readonly record struct PdfPermissions(bool Print, bool Modify, bool Extract)
    {
        public static readonly PdfPermissions All = new(true, true, true);
        public static readonly PdfPermissions None = new(false, false, false);
    }

    /// <summary>The permission flags of a PDF opened with password (an unencrypted file allows everything; a file that can't
    /// be read is taken to allow nothing). Owner access isn't considered here: callers check VerifyOwnerPassword.</summary>
    public static PdfPermissions GetPermissions(byte[] bytes, string password)
    {
        if (!IsEncrypted(bytes, password)) return PdfPermissions.All;
        try
        {
            using var doc = PdfSharpReader.Open(new MemoryStream(bytes), password, PdfDocumentOpenMode.Import);
            var s = doc.SecuritySettings;
            return new PdfPermissions(s.PermitPrint, s.PermitModifyDocument, s.PermitExtractContent);
        }
        catch (Exception) { return PdfPermissions.None; }
    }

    /// <summary>True when the PDF is encrypted (an open password, or only a permissions / owner password). PdfPig tells,
    /// because PDFsharp reports a file it has decrypted on open as not encrypted.</summary>
    public static bool IsEncrypted(byte[] bytes, string password)
    {
        try
        {
            var options = new UglyToad.PdfPig.ParsingOptions { UseLenientParsing = true, SkipMissingFonts = true };
            if (!string.IsNullOrEmpty(password)) options.Password = password;
            using var doc = UglyToad.PdfPig.PdfDocument.Open(bytes, options);
            return doc.IsEncrypted;
        }
        catch (Exception) { return true; } // can't be read without (another) password: encrypted
    }

    /// <summary>True when ownerPassword is the PDF's owner (permissions) password: the file opens with it in Modify mode
    /// with owner permissions. A user password, a wrong password or an unencrypted file give false.</summary>
    public static bool VerifyOwnerPassword(byte[] bytes, string ownerPassword)
    {
        if (string.IsNullOrEmpty(ownerPassword)) return false;
        try
        {
            if (!IsEncrypted(bytes, ownerPassword)) return false;
            // Modify mode needs owner permissions: a user password (or a wrong one) throws
            PdfSharpReader.Open(new MemoryStream(bytes), ownerPassword, PdfDocumentOpenMode.Modify);
            return true;
        }
        catch (Exception) { return false; }
    }

    /// <summary>The changed file as bytes with no encryption and no permission restrictions.</summary>
    internal static byte[] SaveUnprotected(PdfSharp.Pdf.PdfDocument doc)
    {
        doc.SecurityHandler.SetEncryptionToNoneAndResetPasswords(); // also when PDFsharp kept the original's encryption
        var ms = new MemoryStream();
        doc.Save(ms, false);
        return ms.ToArray();
    }

    /// <summary>The file opened to be changed (Modify mode; rebuilt from its pages without the owner password, see the top).</summary>
    internal static PdfSharp.Pdf.PdfDocument OpenForChanges(byte[] original, string password, out string warning) =>
        OpenForChanges(original, password, out warning, out _);

    /// <param name="rebuilt">Opened without owner permissions: the document was rebuilt from the pages (permissions not carried over).</param>
    internal static PdfSharp.Pdf.PdfDocument OpenForChanges(byte[] original, string password, out string warning, out bool rebuilt)
    {
        warning = null;
        rebuilt = false;
        PdfSharp.Pdf.PdfDocument doc;
        try { doc = PdfSharpReader.Open(new MemoryStream(original), password, PdfDocumentOpenMode.Modify); }
        catch (PdfReaderException)
        {
            rebuilt = true;
            // opened with the user password (or a permissions-only file): Modify needs the owner password, so rebuild from the pages
            var source = PdfSharpReader.Open(new MemoryStream(original), password, PdfDocumentOpenMode.Import);
            doc = new PdfSharp.Pdf.PdfDocument();
            try
            {
                doc.Info.Title = source.Info.Title;
                doc.Info.Author = source.Info.Author;
                doc.Info.Subject = source.Info.Subject;
                doc.Info.Keywords = source.Info.Keywords;
                doc.Info.Creator = source.Info.Creator;
            }
            catch (Exception) { }
            foreach (var page in source.Pages) doc.AddPage(page);
            warning = "The PDF's bookmarks, form fields and permissions settings weren't kept, because it was opened without its owner (permissions) password.";
        }
        return doc;
    }

    /// <summary>The changed file as bytes (encrypted again, AES-256, with the password it was opened with as its open password
    /// and a random owner password; unencrypted when password is empty).</summary>
    internal static byte[] Save(PdfSharp.Pdf.PdfDocument doc, string password)
    {
        if (string.IsNullOrEmpty(password))
        {
            var ms = new MemoryStream();
            doc.Save(ms, false);
            return ms.ToArray();
        }
        return SaveEncrypted(doc, password, null);
    }

    /// <summary>The changed file encrypted with AES-256 (PDF 2.0 security handler, PDFsharp's SetEncryptionToV5). user: the open
    /// password (null: opens without one); owner: the owner password, a random one when null or equal to user (unless
    /// ownerMayEqualUser: the original file already had that password as both). Permission flags the document already has
    /// (opened with owner permissions) are kept.</summary>
    internal static byte[] SaveEncrypted(PdfSharp.Pdf.PdfDocument doc, string user, string owner, bool ownerMayEqualUser = false)
    {
        if (string.IsNullOrEmpty(owner) || owner == user && !ownerMayEqualUser) owner = RandomOwnerPassword();
        doc.SecuritySettings.UserPassword = user ?? "";
        doc.SecuritySettings.OwnerPassword = owner;
        doc.SecurityHandler.SetEncryptionToV5(true);
        var ms = new MemoryStream();
        doc.Save(ms, false);
        var bytes = ms.ToArray();
        // Windows' PDF renderer (the app's page view) can't open AES-256 files: the same document with AES-128 and the same
        // passwords is what the Edit as PDF session keeps working with after the save (ViewCopyOf).
        try
        {
            // saved documents can't be saved twice: reopen the AES-256 bytes (with the owner password, so the permissions stay)
            var again = PdfSharpReader.Open(new MemoryStream(bytes), owner, PdfDocumentOpenMode.Modify);
            again.SecuritySettings.UserPassword = user ?? "";
            again.SecuritySettings.OwnerPassword = owner;
            again.SecurityHandler.SetEncryptionToV4UsingAES(true);
            var view = new MemoryStream();
            again.Save(view, false);
            ViewCopies.Add(bytes, view.ToArray());
        }
        catch (Exception ex)
        {
            // the file itself is fine; only the copy the page view works with is missing: the caller tells the user
            // (ViewCopyProblem), the session then tries the AES-256 bytes (LoadForView's own fallback)
            Services.Log.Warn("PDF working copy after saving with AES-256: " + ex.Message);
            ViewCopyProblems.AddOrUpdate(bytes, ex.Message);
        }
        return bytes;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<byte[], byte[]> ViewCopies = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<byte[], string> ViewCopyProblems = new();

    /// <summary>Why the AES-128 working copy of these saved AES-256 bytes couldn't be made (SaveEncrypted); null when it was
    /// made or wasn't needed.</summary>
    public static string ViewCopyProblem(byte[] saved) => saved != null && ViewCopyProblems.TryGetValue(saved, out var why) ? why : null;

    /// <summary>An unencrypted in-memory copy of an encrypted PDF's pages, only for Windows' renderer (WinPdfDocument.LoadForView)
    /// when it can't open the file itself (AES-256); null when the file isn't encrypted or the password doesn't open it
    /// (needsPassword: a password, or another one, is needed).</summary>
    internal static byte[] RenderCopy(byte[] bytes, string password, out bool needsPassword)
    {
        needsPassword = false;
        try
        {
            if (!IsEncrypted(bytes, password)) return null;
            using var source = PdfSharpReader.Open(new MemoryStream(bytes), password, PdfDocumentOpenMode.Import);
            var doc = new PdfSharp.Pdf.PdfDocument();
            foreach (var page in source.Pages) doc.AddPage(page);
            var ms = new MemoryStream();
            doc.Save(ms, false);
            return ms.ToArray();
        }
        catch (Exception ex)
        {
            needsPassword = ex is PdfReaderException && ex.Message.Contains("password", StringComparison.OrdinalIgnoreCase);
            if (!needsPassword) Services.Log.Warn("PDF render copy: " + ex.GetType().Name + ": " + ex.Message);
            return null;
        }
    }

    /// <summary>For a file SaveEncrypted wrote (AES-256, which Windows' renderer can't open): the same document encrypted with
    /// AES-128 that the viewer and the next save can work with; any other bytes are returned as they are.</summary>
    public static byte[] ViewCopyOf(byte[] saved) => ViewCopies.TryGetValue(saved, out var view) ? view : saved;

    /// <summary>A strong random owner password (36 characters from the system's secure random generator).</summary>
    private static string RandomOwnerPassword() => Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(27)).Replace('+', 'x').Replace('/', 'y');

    /// <summary>One page with its edits as a separate PDF (the preview the view renders). source is opened in Import mode.</summary>
    public static byte[] BuildPage(PdfSharp.Pdf.PdfDocument source, PdfPageEdits e)
    {
        var doc = new PdfSharp.Pdf.PdfDocument();
        var page = doc.AddPage(source.Pages[e.Page]);
        ApplyToPage(page, e);
        var ms = new MemoryStream();
        doc.Save(ms, false);
        return ms.ToArray();
    }

    public static void ApplyToPage(PdfPage page, PdfPageEdits e)
    {
        if (e.Removed.Count > 0)
        {
            var map = PdfTextScanner.Scan(page);
            if (map.Problem != null) throw new InvalidOperationException($"The text of page {e.Page + 1} can't be changed ({map.Problem}).");
            if (map.Glyphs.Count != e.GlyphCount) throw new InvalidOperationException($"Page {e.Page + 1} doesn't match the text that was edited.");
            SetContent(page, Rewrite(map, e.Removed, e.FallbackW0));
        }
        if (e.Lines.Count > 0) DrawLines(page, e);
        if (e.Objects.Count > 0) DrawObjects(page, e.Objects);
        Compress(page);
    }

    /// <summary>Inserted pictures and shapes (user space rectangles, mapped like the text: see ToXg at the top).</summary>
    private static void DrawObjects(PdfPage page, List<PdfObject> objects)
    {
        double x0 = page.MediaBox.X1, y0 = page.MediaBox.Y1, h = page.Height.Point;
        XPoint P(Point p) => new(p.X + x0, h - y0 - p.Y);
        using var g = XGraphics.FromPdfPage(page, XGraphicsPdfPageOptions.Append);
        foreach (var o in objects)
        {
            var r = o.Rect;
            double x = r.X + x0, y = h - y0 - r.Bottom, w = Math.Max(0.01, r.Width), hh = Math.Max(0.01, r.Height);
            if (o.IsImage)
            {
                using var img = XImage.FromStream(new MemoryStream(o.Image));
                g.DrawImage(img, x, y, w, hh);
                continue;
            }
            var pen = o.Stroke is System.Windows.Media.Color sc && o.Thickness > 0
                ? new XPen(XColor.FromArgb(sc.A, sc.R, sc.G, sc.B), o.Thickness) { LineCap = XLineCap.Round, LineJoin = XLineJoin.Round } : null;
            var brush = o.Fill is System.Windows.Media.Color fc ? new XSolidBrush(XColor.FromArgb(fc.A, fc.R, fc.G, fc.B)) : null;
            switch (o.Shape)
            {
                case PdfShapeKind.Line:
                case PdfShapeKind.Arrow:
                    if (pen == null) break;
                    var a = o.LineStart;
                    var b = o.LineEnd;
                    if (o.Shape == PdfShapeKind.Arrow)
                    {
                        var (stop, head) = PdfObject.ArrowHead(a, b, o.Thickness);
                        g.DrawLine(pen, P(a), P(stop));
                        g.DrawPolygon(new XSolidBrush(pen.Color), head.Select(P).ToArray(), XFillMode.Winding);
                    }
                    else g.DrawLine(pen, P(a), P(b));
                    break;
                case PdfShapeKind.Ellipse:
                    if (brush != null) g.DrawEllipse(brush, x, y, w, hh);
                    if (pen != null) g.DrawEllipse(pen, x, y, w, hh);
                    break;
                case PdfShapeKind.RoundedRectangle:
                    var rr = PdfObject.CornerRadius(r) * 2;
                    if (brush != null) g.DrawRoundedRectangle(brush, x, y, w, hh, rr, rr);
                    if (pen != null) g.DrawRoundedRectangle(pen, x, y, w, hh, rr, rr);
                    break;
                default:
                    if (brush != null) g.DrawRectangle(brush, x, y, w, hh);
                    if (pen != null) g.DrawRectangle(pen, x, y, w, hh);
                    break;
            }
        }
    }

    private static void DrawLines(PdfPage page, PdfPageEdits e)
    {
        double x0 = page.MediaBox.X1, y0 = page.MediaBox.Y1, h = page.Height.Point;
        var fonts = new Dictionary<RunStyle, XFont>();
        using var g = XGraphics.FromPdfPage(page, XGraphicsPdfPageOptions.Append);
        foreach (var line in e.Lines)
            foreach (var s in line.Segments)
            {
                if (s.Text.Length == 0) continue;
                var key = s.Style with { Color = default };
                if (!fonts.TryGetValue(key, out var font)) fonts[key] = font = MakeFont(s.Style);
                var brush = new XSolidBrush(XColor.FromArgb(s.Style.Color.R, s.Style.Color.G, s.Style.Color.B));
                g.DrawString(s.Text, font, brush, s.X + x0, h - y0 - s.Baseline, XStringFormats.BaseLineLeft);
            }
    }

    /// <summary>Flate-compresses the page's unfiltered content streams (after XGraphics, which edits the first stream's raw bytes).</summary>
    internal static void Compress(PdfPage page)
    {
        foreach (var item in page.Contents.Elements)
        {
            if (PdfTextScanner.Resolve(item) is not PdfDictionary { Stream: not null } d || d.Elements.ContainsKey("/Filter")) continue;
            try
            {
                var raw = d.Stream.Value;
                d.Stream.Value = new PdfSharp.Pdf.Filters.FlateDecode().Encode(raw, page.Owner.Options.FlateEncodeMode);
                d.Elements["/Filter"] = new PdfName("/FlateDecode");
            }
            catch (Exception) { }
        }
    }

    private static XFont MakeFont(RunStyle s)
    {
        var style = s.Bold && s.Italic ? XFontStyleEx.BoldItalic : s.Bold ? XFontStyleEx.Bold : s.Italic ? XFontStyleEx.Italic : XFontStyleEx.Regular;
        var options = new XPdfFontOptions(PdfFontEncoding.Unicode);
        try { return new XFont(SafeFonts.Clean(s.Family, "Arial") ?? "Arial", s.Size, style, options); }
        catch (Exception) { return new XFont("Arial", s.Size, style, options); }
    }

    /// <summary>The page's content with the removed glyphs' operators rewritten (see the comment at the top).</summary>
    public static byte[] Rewrite(PageGlyphMap map, HashSet<int> removed, Dictionary<int, double> fallbackW0)
    {
        var byOp = new SortedDictionary<int, List<GlyphRef>>();
        foreach (var i in removed)
        {
            if (i < 0 || i >= map.Glyphs.Count) continue;
            var g = map.Glyphs[i];
            if (g.OpIndex < 0) throw new InvalidOperationException("Text inside a form can't be edited.");
            byOp[g.OpIndex] = null;
        }
        foreach (var g in map.Glyphs)
            if (g.OpIndex >= 0 && byOp.ContainsKey(g.OpIndex)) (byOp[g.OpIndex] ??= new List<GlyphRef>()).Add(g);

        var output = new MemoryStream(map.Content.Length + 256);
        int last = 0;
        foreach (var (opIndex, glyphs) in byOp)
        {
            var op = map.Ops[opIndex];
            output.Write(map.Content, last, op.Start - last);
            var text = Replacement(op, glyphs, removed, fallbackW0);
            var bytes = Encoding.ASCII.GetBytes(text);
            output.Write(bytes, 0, bytes.Length);
            last = op.End;
        }
        output.Write(map.Content, last, map.Content.Length - last);
        return output.ToArray();
    }

    internal static string Replacement(ContentOp op, List<GlyphRef> glyphs, HashSet<int> removed, Dictionary<int, double> fallbackW0)
    {
        var sb = new StringBuilder(" ");
        if (op.Op == "'") sb.Append("T* ");
        else if (op.Op == "\"") sb.Append(PdfContentLexer.Num(op.Num(0))).Append(" Tw ").Append(PdfContentLexer.Num(op.Num(1))).Append(" Tc T* ");
        var elements = op.Op == "TJ" ? (List<object>)op.Operands[0] : new List<object> { op.Operands[^1] };
        sb.Append('[');
        for (int e = 0; e < elements.Count; e++)
        {
            if (elements[e] is double d) { sb.Append(PdfContentLexer.Num(d)).Append(' '); continue; }
            if (elements[e] is not ContentString str) continue;
            int keptFrom = -1, keptTo = -1;
            double adjust = 0;
            void FlushKept()
            {
                if (keptFrom < 0) return;
                sb.Append(PdfContentLexer.HexString(str.Bytes, keptFrom, keptTo - keptFrom)).Append(' ');
                keptFrom = -1;
            }
            void FlushAdjust()
            {
                if (adjust == 0) return;
                sb.Append(PdfContentLexer.Num(adjust)).Append(' ');
                adjust = 0;
            }
            foreach (var g in glyphs.Where(g => g.Element == e))
            {
                if (removed.Contains(g.Index))
                {
                    FlushKept();
                    var w0 = double.IsNaN(g.W0) ? fallbackW0.TryGetValue(g.Index, out var fw) ? fw : 0 : g.W0;
                    adjust += -1000 * (w0 + (g.Tc + (g.WordSpace ? g.Tw : 0)) / g.Tfs);
                }
                else
                {
                    FlushAdjust();
                    if (keptFrom < 0) keptFrom = g.ByteOffset;
                    keptTo = g.ByteOffset + g.ByteLength;
                }
            }
            FlushKept();
            FlushAdjust();
        }
        sb.Append("] TJ ");
        return sb.ToString();
    }

    /// <summary>Replaces the page's content streams with one stream (uncompressed here; Compress runs after the new text is drawn).</summary>
    internal static void SetContent(PdfPage page, byte[] content)
    {
        var doc = page.Owner;
        var stream = new PdfContent(doc);
        stream.CreateStream(content);
        doc.Internals.AddObject(stream);
        page.Contents.Elements.Clear();
        page.Contents.Elements.Add(stream.Reference);
    }

    /// <summary>Writes a file safely: a temporary file next to it, then an atomic replace (see <see cref="AtomicFile"/>).</summary>
    public static void SaveAtomically(byte[] bytes, string path) => AtomicFile.Write(path, bytes);
}
