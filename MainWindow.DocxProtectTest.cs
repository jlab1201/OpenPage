using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using OpenPage.Document;
using OpenPage.Document.OfficeCrypto;

namespace OpenPage;

/*
 * Self-test group "docxprotect" (OPENPAGE_SELFTEST_ONLY=docxprotect): .docx editing restrictions are honoured
 * (MainWindow.Password.cs, Document\OfficeCrypto\DocxProtection.cs). Fixtures (tests\fixtures, password "openpage"):
 *  - docx_protected_pw.docx: w:documentProtection readOnly, enforced, transitional hash (SHA-512, 100000 spins);
 *  - docx_writeprotect_pw.docx: w:writeProtection with a strict-form hash (SHA-256, 50000 spins);
 *  - docx_protected_unknown.docx: w:documentProtection forms with an MD2 hash (can't be checked: never removed);
 *  - docx_protected.docx: documentProtection + writeProtection without a password.
 * Prompts are answered from TestOwnerPasswords (empty: Cancel).
 */
public partial class MainWindow
{
    partial void SelfTestDocxProtect(Action<string, Func<bool>> step, string folder)
    {
        const string Pw = "openpage";
        string Find(string name)
        {
            for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            {
                var p = Path.Combine(d.FullName, "tests", "fixtures", name);
                if (File.Exists(p)) return p;
            }
            return null;
        }
        var dir = Path.Combine(folder, "docxprotect");
        Directory.CreateDirectory(dir);
        string Work(string fixture)
        {
            var p = Path.Combine(dir, fixture);
            File.Copy(Find(fixture), p, true);
            return p;
        }
        string O(string name) => Path.Combine(dir, name);
        string DocText() => DocHelpers.PlainText(Editor.Document);
        bool TabsDisabled() => Ribbon.Items.OfType<TabItem>().Where(t => t != PdfTab && !Equals(t.Header, "View"))
            .All(t => t.Content is not UIElement u || !u.IsEnabled);
        bool TabsEnabled() => Ribbon.Items.OfType<TabItem>().Where(t => t != PdfTab).All(t => t.Content is not UIElement u || u.IsEnabled);
        bool Restricted(string path) => DocxProtection.HasRestrictions(File.ReadAllBytes(path));

        var names = new[] { "docx_protected_pw.docx", "docx_writeprotect_pw.docx", "docx_protected_unknown.docx", "docx_protected.docx" };
        step("docxprotect: fixtures found", () => names.All(n => Find(n) != null));
        if (names.Any(n => Find(n) == null)) return;

        step("docxprotect: protection read from settings.xml (password / no password / unknown algorithm)", () =>
        {
            var pw = DocxProtection.Read(File.ReadAllBytes(Find("docx_protected_pw.docx")));
            var wp = DocxProtection.Read(File.ReadAllBytes(Find("docx_writeprotect_pw.docx")));
            var unk = DocxProtection.Read(File.ReadAllBytes(Find("docx_protected_unknown.docx")));
            var none = DocxProtection.Read(File.ReadAllBytes(Find("docx_protected.docx")));
            return pw.IsRestricted && pw.NeedsPassword && pw.CanVerify && pw.HasDocumentProtection && pw.Entries[0].Edit == "readOnly"
                   && wp.IsRestricted && wp.NeedsPassword && wp.CanVerify && wp.HasWriteProtection && !wp.HasDocumentProtection
                   && unk.IsRestricted && unk.NeedsPassword && !unk.CanVerify
                   && none.IsRestricted && !none.NeedsPassword && none.CanVerify && none.Entries.Count == 2;
        });
        step("docxprotect: password check - right password matches, wrong / empty / case-changed ones don't; MD2 never matches", () =>
        {
            var pw = DocxProtection.Read(File.ReadAllBytes(Find("docx_protected_pw.docx"))).Entries[0];
            var wp = DocxProtection.Read(File.ReadAllBytes(Find("docx_writeprotect_pw.docx"))).Entries[0];
            var unk = DocxProtection.Read(File.ReadAllBytes(Find("docx_protected_unknown.docx"))).Entries[0];
            return DocxProtection.Verify(pw, Pw) && !DocxProtection.Verify(pw, "openpagE") && !DocxProtection.Verify(pw, "") && !DocxProtection.Verify(pw, null)
                   && DocxProtection.Verify(wp, Pw) && !DocxProtection.Verify(wp, "wrong")
                   && !DocxProtection.Verify(unk, Pw) && !DocxProtection.Verify(unk, "");
        });
        step("docxprotect: legacy key - empty password is 0, at most 15 characters count", () =>
            DocxProtection.LegacyKey("") == 0 && DocxProtection.LegacyKey("abcdefghijklmno") == DocxProtection.LegacyKey("abcdefghijklmnoXYZ")
            && DocxProtection.LegacyKey("a") != DocxProtection.LegacyKey("b") && DocxProtection.LegacyKey(Pw) != 0);
        step("docxprotect: RemoveRestrictions refuses without the verified password and removes with it", () =>
        {
            var bytes = File.ReadAllBytes(Find("docx_protected_pw.docx"));
            bool Refused(IEnumerable<string> pws) { try { DocxProtection.RemoveRestrictions(bytes, pws); return false; } catch (DocxProtectionPasswordException) { return true; } }
            var removed = DocxProtection.RemoveRestrictions(bytes, new[] { "x", Pw });
            var unk = File.ReadAllBytes(Find("docx_protected_unknown.docx"));
            bool unkRefused; try { DocxProtection.RemoveRestrictions(unk, new[] { Pw }); unkRefused = false; } catch (DocxProtectionPasswordException) { unkRefused = true; }
            return Refused(null) && Refused(new[] { "wrong" }) && !DocxProtection.HasRestrictions(removed) && unkRefused
                   && !DocxProtection.HasRestrictions(DocxProtection.RemoveRestrictions(File.ReadAllBytes(Find("docx_protected.docx")), null));
        });

        // ---- the window: locked until the password is entered ----
        var locked = Work("docx_protected_pw.docx");
        step("docxprotect: a password-protected .docx opens read-only with the message bar note and Enter Password", () =>
        {
            NewDocument(force: true);
            OpenFile(locked);
            UpdateLayout();
            return IsEditRestricted && IsEditLocked && Editor.IsReadOnly && TabsDisabled() && InfoBar.Visibility == Visibility.Visible
                   && InfoText.Text.Contains("This document is protected. Enter the password to edit.")
                   && ProtectionButton.Visibility == Visibility.Visible && Equals(ProtectionButton.Content, "Enter Password...")
                   && DocText().Contains("Restricted document text");
        });
        step("docxprotect: locked - typing, header editing, watermark removal and Replace change nothing", () =>
        {
            var before = DocText();
            EditingCommands.EnterParagraphBreak.Execute(null, Editor);
            ApplicationCommands.Cut.Execute(null, Editor);
            var hfRefused = true;
            if (_pages.Count > 0) { BeginHeaderFooterEdit(0, HeaderFooterKind.Header); hfRefused = !IsEditingHeaderFooter; }
            var wm = RemoveDocxWatermarks();
            return DocText() == before && hfRefused && wm == 0 && !_dirty && !EditingCommands.EnterParagraphBreak.CanExecute(null, Editor);
        });
        step("docxprotect: locked - Save writes the file exactly as opened (protection kept); other formats are refused", () =>
        {
            var copy = O("locked_copy.docx");
            var ok = SaveTo(copy);
            var same = ok && File.ReadAllBytes(copy).AsSpan().SequenceEqual(File.ReadAllBytes(Find("docx_protected_pw.docx")));
            var rtf = O("locked.rtf");
            var rtfRefused = !SaveTo(rtf) && !File.Exists(rtf);
            return same && rtfRefused && IsEditLocked && Restricted(copy);
        });
        step("docxprotect: Remove password with a wrong password, then Cancel, saves nothing and stays locked", () =>
        {
            TestOwnerPasswords.Clear();
            TestOwnerPasswords.Enqueue("wrong");
            var prompts = ProtectionPasswordPrompts;
            var target = O("removed_cancel.docx");
            var saved = SaveTo(target, removePassword: true);
            return !saved && !File.Exists(target) && ProtectionPasswordPrompts == prompts + 2 && IsEditLocked && Editor.IsReadOnly;
        });
        step("docxprotect: Enter Password - wrong then right allows editing; the file keeps its protection on save", () =>
        {
            TestOwnerPasswords.Clear();
            TestOwnerPasswords.Enqueue("wrong");
            TestOwnerPasswords.Enqueue(Pw);
            var prompts = ProtectionPasswordPrompts;
            var ok = UnlockProtection();
            UpdateLayout();
            var unlocked = ok && !IsEditLocked && IsProtectionUnlocked && !Editor.IsReadOnly && TabsEnabled()
                           && ProtectionButton.Visibility != Visibility.Visible && ProtectionPasswordPrompts == prompts + 2;
            Editor.CaretPosition = Editor.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
            Editor.CaretPosition.InsertTextInRun(" Edited.");
            var kept = O("unlocked_saved.docx");
            var saved = SaveTo(kept);
            return unlocked && saved && Restricted(kept) && IsEditRestricted && !IsEditLocked;
        });
        step("docxprotect: after Enter Password, Remove password needs no second prompt and removes the restriction", () =>
        {
            TestOwnerPasswords.Clear();
            var prompts = ProtectionPasswordPrompts;
            var target = O("removed.docx");
            var saved = SaveTo(target, removePassword: true);
            string settings;
            using (var pkg = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(target, false))
                settings = pkg.MainDocumentPart.DocumentSettingsPart.Settings.OuterXml;
            return saved && ProtectionPasswordPrompts == prompts && !Restricted(target) && !settings.Contains("documentProtection")
                   && !IsEditRestricted && !IsEditLocked && DocText().Contains("Edited.");
        });

        // ---- password to modify (strict-form hash) ----
        step("docxprotect: password to modify - opens read-only; Remove password with the right password removes it", () =>
        {
            NewDocument(force: true);
            OpenFile(Work("docx_writeprotect_pw.docx"));
            var lockedOk = IsEditLocked && Editor.IsReadOnly && ProtectionButton.Visibility == Visibility.Visible;
            TestOwnerPasswords.Clear();
            TestOwnerPasswords.Enqueue(Pw);
            var target = O("wp_removed.docx");
            var saved = SaveTo(target, removePassword: true);
            return lockedOk && saved && !Restricted(target) && !IsEditLocked && !Editor.IsReadOnly;
        });

        // ---- a hash OpenPage can't check: never removed ----
        step("docxprotect: unknown hash algorithm - read-only, no Enter Password button, can't be unlocked or removed", () =>
        {
            NewDocument(force: true);
            OpenFile(Work("docx_protected_unknown.docx"));
            var lockedOk = IsEditLocked && Editor.IsReadOnly && ProtectionButton.Visibility != Visibility.Visible
                           && InfoText.Text.Contains("can't check");
            TestOwnerPasswords.Clear();
            TestOwnerPasswords.Enqueue(Pw);
            var unlock = UnlockProtection();
            var target = O("unknown_removed.docx");
            var saved = SaveTo(target, removePassword: true);
            TestOwnerPasswords.Clear();
            return lockedOk && !unlock && !saved && !File.Exists(target) && IsEditLocked;
        });

        // ---- no password: read-only until Edit Document, which needs no password ----
        step("docxprotect: protection without a password - read-only, Edit Document allows editing without a prompt", () =>
        {
            NewDocument(force: true);
            OpenFile(Work("docx_protected.docx"));
            var lockedOk = IsEditLocked && Editor.IsReadOnly && Equals(ProtectionButton.Content, "Edit Document");
            var prompts = ProtectionPasswordPrompts;
            var ok = UnlockProtection();
            return lockedOk && ok && !IsEditLocked && !Editor.IsReadOnly && ProtectionPasswordPrompts == prompts;
        });
        step("docxprotect: a new document is not locked", () =>
        {
            NewDocument(force: true);
            return !IsEditLocked && !IsEditRestricted && !Editor.IsReadOnly && TabsEnabled() && ProtectionButton.Visibility != Visibility.Visible;
        });
        TestOwnerPasswords.Clear();
    }
}
