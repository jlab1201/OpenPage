using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows.Threading;
using OpenPage.Dialogs;
using OpenPage.Document.PdfEdit;
using OpenPage.Services;

namespace OpenPage;

/*
 * Self-test group "pwsave" (OPENPAGE_SELFTEST_ONLY=pwsave): encrypted PDFs and what leaves the program unprotected.
 *  - an encrypted PDF converted to an editable document (open password, or permissions-only) is never autosaved / crash-saved to
 *    the recovery folder (_encryptedSource, MainWindow.Session.cs); New and a plain PDF clear that;
 *  - Edit as PDF: a normal Save of a restricted PDF asks for the owner password (Cancel saves nothing, a wrong one asks again),
 *    keeps the restrictions, writes AES-256 (/V 5, /AESV3) and an owner password that is not the user password;
 *  - a user-password PDF saved in place keeps its open password, AES-256, a random owner password (never equal to the user one);
 *  - Merge PDFs of a restricted input (tests\fixtures\pdf_owner_permissions.pdf) needs its owner password like Save does.
 * Test files come from PasswordTestFiles (MainWindow.PasswordTest.cs).
 */
public partial class MainWindow
{
    partial void SelfTestPwSave(Action<string, Func<bool>> step, string folder)
    {
        string F(string name) => Path.Combine(folder, name);
        bool Until(Func<bool> condition, int timeoutMs = 20000)
        {
            var sw = Stopwatch.StartNew();
            while (!condition())
            {
                if (sw.ElapsedMilliseconds > timeoutMs) return false;
                var frame = new DispatcherFrame();
                var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(15) };
                timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
                timer.Start();
                Dispatcher.PushFrame(frame);
            }
            return true;
        }
        bool AllText() => _pdfEdit != null && Until(() => Enumerable.Range(0, _pdfEdit.PageCount).All(p => _pdfEdit.HasText(p)));
        int Id(int page, string start) => _pdfEdit?.Text[page]?.Blocks.FirstOrDefault(b => b.Content.Text.StartsWith(start))?.Id ?? -1;
        static string Norm(string s) => new(s.Where(c => !char.IsWhiteSpace(c)).ToArray());
        static string PigText(byte[] bytes, string password)
        {
            var options = new UglyToad.PdfPig.ParsingOptions();
            if (password != null) options.Password = password;
            using var d = UglyToad.PdfPig.PdfDocument.Open(bytes, options);
            return Norm(string.Concat(d.GetPages().Select(p => p.Text)));
        }
        static bool IsAes256(byte[] bytes)
        {
            var s = Encoding.Latin1.GetString(bytes);
            return s.Contains("/V 5") && s.Contains("/AESV3");
        }
        bool RecoveryRefused(string what)
        {
            var ownRecovery = _recovery == null; // test mode has no recovery file of its own
            _recovery ??= new Recovery();
            try
            {
                _recovery.Save(Editor.Document, _page, _path, _sourcePackage, _sections, _review); // a copy that must be dropped
                var existed = _recovery.HasCopy;
                _dirty = true;
                _changedSinceAutosave = true;
                var crashSaved = EmergencyAutosave();
                Autosave();
                var none = !_recovery.HasCopy;
                _dirty = false;
                _changedSinceAutosave = false;
                return existed && !crashSaved && none;
            }
            finally { if (ownRecovery) { _recovery.Dispose(); _recovery = null; } }
        }

        try { PasswordTestFiles.Generate(folder); }
        catch (Exception ex) { step($"pwsave: generate test files - {ex.GetType().Name}: {ex.Message}", () => false); return; }

        var previousMode = TestPdfOpenMode;

        // ---- recovery copies ----
        step("pwsave: encrypted PDF converted to a document (open password) - autosave and crash-save write nothing", () =>
        {
            TestPdfOpenMode = PdfOpenMode.Convert;
            TestPdfPassword = PasswordTestFiles.Password;
            var work = F("pwsave_conv.pdf");
            File.Copy(F("pw_encrypted.pdf"), work, true);
            OpenFile(work);
            TestPdfPassword = null;
            return !IsPdfEditMode && _encryptedSource && !_openedWithPassword && RecoveryRefused("password");
        });
        step("pwsave: New clears the encrypted-source flag, so a normal document is autosaved again", () =>
        {
            NewDocument(force: true);
            if (_encryptedSource) return false;
            var ownRecovery = _recovery == null;
            _recovery ??= new Recovery();
            try
            {
                _dirty = true;
                _changedSinceAutosave = true;
                Autosave();
                var saved = _recovery.HasCopy;
                _recovery.Clear();
                return saved;
            }
            finally { _dirty = false; _changedSinceAutosave = false; if (ownRecovery) { _recovery.Dispose(); _recovery = null; } }
        });
        step("pwsave: permissions-only PDF converted to a document (copy denied: with its owner password) - no recovery copy either", () =>
        {
            TestPdfOpenMode = PdfOpenMode.Convert;
            var work = F("pwsave_conv_perm.pdf");
            File.Copy(F("pw_permissions.pdf"), work, true);
            TestOwnerPasswords.Clear();
            TestOwnerPasswords.Enqueue(PasswordTestFiles.OwnerPassword); // its copy permission is denied (pdfperm group)
            OpenFile(work);
            TestOwnerPasswords.Clear();
            return !IsPdfEditMode && _encryptedSource && RecoveryRefused("permissions");
        });
        step("pwsave: an unencrypted PDF converted to a document is not flagged", () =>
        {
            TestPdfOpenMode = PdfOpenMode.Convert;
            var work = F("pwsave_conv_plain.pdf");
            File.Copy(F("pw_plain_ref.pdf"), work, true);
            OpenFile(work);
            var ok = !IsPdfEditMode && !_encryptedSource;
            NewDocument(force: true);
            return ok;
        });
        step("pwsave: Edit as PDF of an encrypted PDF, then Convert to Word keeps the flag", () =>
        {
            TestPdfOpenMode = PdfOpenMode.Edit;
            TestPdfPassword = PasswordTestFiles.Password;
            var work = F("pwsave_edit_conv.pdf");
            File.Copy(F("pw_encrypted.pdf"), work, true);
            OpenFile(work);
            TestPdfPassword = null;
            if (!IsPdfEditMode || !ConvertPdfModeToWord()) return false;
            var ok = !IsPdfEditMode && _encryptedSource && RecoveryRefused("edit-convert");
            NewDocument(force: true);
            return ok && !_encryptedSource;
        });

        // ---- saving a restricted PDF ----
        TestPdfOpenMode = PdfOpenMode.Edit;
        var permWork = F("pwsave_perm.pdf");
        step("pwsave: restricted PDF - Save with edits asks for the owner password; Cancel saves nothing", () =>
        {
            File.Copy(F("pw_permissions.pdf"), permWork, true);
            OpenFile(permWork);
            if (!IsPdfEditMode || !_pdfEdit.Session.IsPermissionsOnly || !AllText()) return false;
            var id = Id(0, "Restricted");
            if (id < 0) return false;
            _pdfEdit.Apply("Typing", _pdfEdit.Edit(id) with { Content = _pdfEdit.Content(id).Replace(0, 10, "Changed") });
            var before = File.ReadAllBytes(permWork);
            TestOwnerPasswords.Clear(); // empty: Cancel
            var prompts = OwnerPasswordPrompts;
            var ok = SavePdfEdits(permWork, copy: false);
            var asked = OwnerPasswordPrompts - prompts;
            return !ok && asked == 1 && File.ReadAllBytes(permWork).AsSpan().SequenceEqual(before) && _dirty;
        });
        step("pwsave: restricted PDF - a wrong owner password asks again; the right one saves, keeping the restrictions with AES-256", () =>
        {
            TestOwnerPasswords.Clear();
            TestOwnerPasswords.Enqueue("not-the-owner");
            TestOwnerPasswords.Enqueue(PasswordTestFiles.OwnerPassword);
            var prompts = OwnerPasswordPrompts;
            var ok = SavePdfEdits(permWork, copy: false);
            var asked = OwnerPasswordPrompts - prompts;
            var bytes = File.ReadAllBytes(permWork);
            var text = PigText(bytes, null);
            var result = ok && asked == 2 && PdfEditWriter.IsEncrypted(bytes, null) && PdfEditWriter.HasRestrictions(bytes, null)
                         && PdfEditWriter.VerifyOwnerPassword(bytes, PasswordTestFiles.OwnerPassword) && IsAes256(bytes)
                         && text.Contains("Changed") && !text.Contains("Restricted") && _pdfEdit.Session.IsPermissionsOnly;
            TestOwnerPasswords.Clear();
            return result;
        });
        step("pwsave: restricted PDF - a second save with edits asks again (the file is still restricted); a save without edits doesn't", () =>
        {
            if (!AllText()) throw new Exception("alltext");
            var id = Id(0, "Changed");
            if (id < 0) throw new Exception("id " + string.Join("|", _pdfEdit.Text[0].Blocks.Select(b => b.Content.Text)));
            var before = File.ReadAllBytes(permWork);
            var prompts = OwnerPasswordPrompts;
            var noEdits = SavePdfEdits(permWork, copy: false);
            if (!noEdits || OwnerPasswordPrompts != prompts || !File.ReadAllBytes(permWork).AsSpan().SequenceEqual(before)) throw new Exception($"noEdits={noEdits} prompts={OwnerPasswordPrompts - prompts} same={File.ReadAllBytes(permWork).AsSpan().SequenceEqual(before)}");
            if (!AllText()) throw new Exception("alltext2"); id = Id(0, "Changed"); if (id < 0) throw new Exception("id2");
            _pdfEdit.Apply("Typing", _pdfEdit.Edit(id) with { Content = _pdfEdit.Content(id).Replace(0, 7, "Again") });
            TestOwnerPasswords.Clear();
            TestOwnerPasswords.Enqueue(PasswordTestFiles.OwnerPassword);
            var ok = SavePdfEdits(permWork, copy: false);
            var bytes = File.ReadAllBytes(permWork);
            var result = ok && OwnerPasswordPrompts == prompts + 1 && PigText(bytes, null).Contains("Again") && PdfEditWriter.HasRestrictions(bytes, null) && IsAes256(bytes); if (!result) throw new Exception($"ok={ok} prompts={OwnerPasswordPrompts - prompts} text={PigText(bytes, null)} restr={PdfEditWriter.HasRestrictions(bytes, null)} aes={IsAes256(bytes)}"); result = ok && OwnerPasswordPrompts == prompts + 1 && PigText(bytes, null).Contains("Again") && PdfEditWriter.HasRestrictions(bytes, null) && IsAes256(bytes);
            NewDocument(force: true);
            return result;
        });
        step("pwsave: restricted PDF - \"Remove password\" still removes the restrictions (owner password asked)", () =>
        {
            File.Copy(F("pw_permissions.pdf"), permWork, true);
            OpenFile(permWork);
            if (!IsPdfEditMode) return false;
            var output = F("pwsave_perm_open.pdf");
            File.Delete(output);
            TestOwnerPasswords.Clear();
            TestOwnerPasswords.Enqueue(PasswordTestFiles.OwnerPassword);
            var ok = SaveTo(output, removePassword: true);
            var result = ok && !PdfEditWriter.IsEncrypted(File.ReadAllBytes(output), null);
            NewDocument(force: true);
            return result;
        });

        // ---- saving a PDF with an open password ----
        step("pwsave: user-password PDF - Save keeps the open password, AES-256 and a random owner password (not the user password)", () =>
        {
            var work = F("pwsave_user.pdf");
            File.Copy(F("pw_encrypted.pdf"), work, true);
            TestPdfPassword = PasswordTestFiles.Password;
            OpenFile(work);
            TestPdfPassword = null;
            if (!IsPdfEditMode || !AllText()) return false;
            var id = Id(0, "Secret");
            if (id < 0) return false;
            _pdfEdit.Apply("Typing", _pdfEdit.Edit(id) with { Content = _pdfEdit.Content(id).Replace(0, 6, "Edited") });
            var prompts = OwnerPasswordPrompts;
            var ok = SavePdfEdits(work, copy: false);
            var bytes = File.ReadAllBytes(work);
            var result = ok && OwnerPasswordPrompts == prompts && IsAes256(bytes) && PdfEditWriter.IsEncrypted(bytes, PasswordTestFiles.Password)
                         && PigText(bytes, PasswordTestFiles.Password).Contains("Editedparagraph")
                         && !PdfEditWriter.VerifyOwnerPassword(bytes, PasswordTestFiles.Password)       // owner != user
                         && !PdfEditWriter.VerifyOwnerPassword(bytes, PasswordTestFiles.OwnerPassword)  // the old owner password is gone
                         && _pdfEdit.Session.Password == PasswordTestFiles.Password;
            NewDocument(force: true);
            return result;
        });
        step("pwsave: PDF opened with its owner password - Save re-encrypts with AES-256, user password kept, owner password random", () =>
        {
            var work = F("pwsave_owner.pdf");
            File.Copy(F("pw_encrypted.pdf"), work, true);
            TestPdfPassword = PasswordTestFiles.OwnerPassword;
            OpenFile(work);
            TestPdfPassword = null;
            if (!IsPdfEditMode || !_pdfEdit.Session.HasOwnerAccess || !AllText()) return false;
            var id = Id(0, "Secret");
            if (id < 0) return false;
            _pdfEdit.Apply("Typing", _pdfEdit.Edit(id) with { Content = _pdfEdit.Content(id).Replace(0, 6, "Owned") });
            var ok = SavePdfEdits(work, copy: false);
            var bytes = File.ReadAllBytes(work);
            var result = ok && IsAes256(bytes) && PdfEditWriter.IsEncrypted(bytes, PasswordTestFiles.OwnerPassword)
                         && PigText(bytes, PasswordTestFiles.OwnerPassword).Contains("Ownedparagraph")
                         && !PdfEditWriter.VerifyOwnerPassword(bytes, PasswordTestFiles.OwnerPassword);
            NewDocument(force: true);
            return result;
        });
        step("pwsave: a saved AES-256 PDF opens again in Edit as PDF (render copy for Windows' renderer)", () =>
        {
            var work = F("pwsave_user.pdf"); // saved above with AES-256
            TestPdfPassword = PasswordTestFiles.Password;
            OpenFile(work);
            TestPdfPassword = null;
            var ok = IsPdfEditMode && IsAes256(File.ReadAllBytes(work)) && _pdfEdit.Session.IsEncrypted && AllText() && Id(0, "Edited") >= 0;
            NewDocument(force: true);
            return ok;
        });

        // ---- a password that is both the user and the owner password ----
        step("pwsave: PdfUserPassword tells the user password from the owner password (RC4 file)", () =>
        {
            var enc = File.ReadAllBytes(F("pw_encrypted.pdf"));
            var perm = File.ReadAllBytes(F("pw_permissions.pdf"));
            return PdfUserPassword.Matches(enc, PasswordTestFiles.Password) && !PdfUserPassword.Matches(enc, PasswordTestFiles.OwnerPassword)
                   && !PdfUserPassword.Matches(enc, "wrong") && !PdfUserPassword.Matches(perm, PasswordTestFiles.OwnerPassword)
                   && !PdfUserPassword.Matches(File.ReadAllBytes(F("pw_plain_ref.pdf")), "x");
        });
        step("pwsave: PDF whose user and owner password are the same - Save keeps it as both (AES-256), restrictions kept", () =>
        {
            const string both = "both-openpage";
            var work = F("pwsave_both.pdf");
            PasswordTestFiles.Pdf(work, "Secret paragraph to edit.", both, both, restrict: true);
            TestPdfPassword = both;
            OpenFile(work);
            TestPdfPassword = null;
            if (!IsPdfEditMode || !_pdfEdit.Session.HasOwnerAccess || !AllText()) return false;
            var id = Id(0, "Secret");
            if (id < 0) return false;
            _pdfEdit.Apply("Typing", _pdfEdit.Edit(id) with { Content = _pdfEdit.Content(id).Replace(0, 6, "Shared") });
            var prompts = OwnerPasswordPrompts;
            var ok = SavePdfEdits(work, copy: false);
            var bytes = File.ReadAllBytes(work);
            var result = ok && OwnerPasswordPrompts == prompts && IsAes256(bytes)
                         && PdfEditWriter.VerifyOwnerPassword(bytes, both) && PdfUserPassword.Matches(bytes, both) // both, in the AES-256 (R6) file
                         && PdfEditWriter.HasRestrictions(bytes, both) && PigText(bytes, both).Contains("Sharedparagraph");
            NewDocument(force: true);
            return result;
        });

        // ---- Watermark Remover on a restricted PDF: like Save, the copy keeps the restrictions (owner password asked) ----
        string fixtures = null;
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null && fixtures == null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "tests", "fixtures", "pdf_watermark_diagonal.pdf"))) fixtures = Path.Combine(d.FullName, "tests", "fixtures");
        step("pwsave: restricted PDF - Watermark Remover asks for the owner password (Cancel removes nothing), then keeps the restrictions", () =>
        {
            if (fixtures == null) return false;
            var work = F("pwsave_wm_perm.pdf");
            using (var src = PdfSharp.Pdf.IO.PdfReader.Open(Path.Combine(fixtures, "pdf_watermark_diagonal.pdf"), PdfSharp.Pdf.IO.PdfDocumentOpenMode.Modify))
            {
                src.SecuritySettings.OwnerPassword = PasswordTestFiles.OwnerPassword;
                src.SecuritySettings.PermitModifyDocument = false;
                src.SecuritySettings.PermitPrint = false;
                src.Save(work);
            }
            OpenFile(work);
            if (!IsPdfEditMode || !_pdfEdit.Session.IsPermissionsOnly) return false;
            var (scan, bytes) = ScanPdfWatermarks();
            var chosen = scan?.Recommended.ToList();
            if (chosen == null || chosen.Count == 0) return false;
            var output = F("pwsave_wm_perm_out.pdf");
            File.Delete(output);
            TestOwnerPasswords.Clear(); // Cancel
            var prompts = OwnerPasswordPrompts;
            var cancelled = !RemovePdfWatermarks(bytes, scan, chosen, null, output, removePassword: false) && OwnerPasswordPrompts == prompts + 1 && !File.Exists(output);
            TestOwnerPasswords.Enqueue(PasswordTestFiles.OwnerPassword);
            var ok = RemovePdfWatermarks(bytes, scan, chosen, null, output, removePassword: false);
            var result = File.Exists(output) ? File.ReadAllBytes(output) : Array.Empty<byte>();
            var kept = ok && IsAes256(result) && PdfEditWriter.IsEncrypted(result, null) && PdfEditWriter.HasRestrictions(result, null)
                       && PdfEditWriter.VerifyOwnerPassword(result, PasswordTestFiles.OwnerPassword) && !PigText(result, null).Contains("CONFIDENTIAL")
                       && IsPdfEditMode && _pdfEdit.Session.IsPermissionsOnly;
            TestOwnerPasswords.Clear();
            NewDocument(force: true);
            return cancelled && kept;
        });

        step("pwsave: Merge PDFs of a restricted input asks for its owner password (Cancel merges nothing); with it, the result says it's unrestricted", () =>
        {
            var perm = fixtures == null ? null : Path.Combine(fixtures, "pdf_owner_permissions.pdf");
            if (perm == null || !File.Exists(perm)) return false;
            const string owner = "owner-openpage"; // tests\fixtures\README.md
            var plain = F("pw_plain_ref.pdf");
            var output = F("pwsave_merge.pdf");
            File.Delete(output);
            var inputs = new[] { new PdfMergeInput { Path = plain }, new PdfMergeInput { Path = perm } };
            TestOwnerPasswords.Clear(); // Cancel
            var prompts = OwnerPasswordPrompts;
            var cancelled = !MergePdfsTo(inputs, output) && OwnerPasswordPrompts == prompts + 1 && !File.Exists(output) && LastMergeMessage.Contains("owner password");
            bool refusedDirectly;
            try { PdfMerger.Merge(inputs); refusedDirectly = false; }
            catch (InvalidDataException ex) { refusedDirectly = ex.Message.Contains("owner password"); }
            TestOwnerPasswords.Enqueue("not-the-owner");
            TestOwnerPasswords.Enqueue(owner);
            prompts = OwnerPasswordPrompts;
            var merged = MergePdfsTo(inputs, output);
            var result = File.Exists(output) ? File.ReadAllBytes(output) : Array.Empty<byte>();
            var ok = merged && OwnerPasswordPrompts == prompts + 2 && result.Length > 0 && !PdfEditWriter.IsEncrypted(result, null)
                     && LastMergeMessage.Contains("doesn't carry the permission restrictions") && LastMergeMessage.Contains("pdf_owner_permissions.pdf")
                     && inputs[1].OwnerPassword == null; // the caller's inputs aren't changed
            var output2 = F("pwsave_merge_plain.pdf");
            File.Delete(output2);
            prompts = OwnerPasswordPrompts;
            var plainOk = MergePdfsTo(new[] { new PdfMergeInput { Path = plain }, new PdfMergeInput { Path = plain } }, output2)
                          && OwnerPasswordPrompts == prompts && !LastMergeMessage.Contains("restrictions");
            TestOwnerPasswords.Clear();
            return cancelled && refusedDirectly && ok && plainOk;
        });

        TestPdfOpenMode = previousMode;
        TestOwnerPasswords.Clear();
    }
}
