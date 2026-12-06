using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using OpenPage.Dialogs;
using OpenPage.Document;
using OpenPage.Document.OfficeCrypto;

namespace OpenPage;

/*
 * Password-protected files and saving them without the password. The user always opens the file with its password (or,
 * for a PDF that only restricts permissions, types its owner password to lift them): nothing is guessed or bypassed.
 *  - .docx: an encrypted document (Document/OfficeCrypto/: compound file + Agile / Standard decryption) asks for its
 *    password on open (wrong ones ask again). OpenPage writes plain .docx files, so saving it removes the password; the
 *    message bar says so. Editing restrictions (w:documentProtection / w:writeProtection) are honoured: the document
 *    opens read-only until the protection password is entered (checked against the stored hash), a normal save keeps
 *    them, and "Remove password" takes them out only after the password was verified (DocxProtection.cs).
 *  - PDF (Edit as PDF): a normal Save keeps the password; "Remove password" writes it without encryption or permission
 *    restrictions (PdfEditWriter). A permissions-only PDF (no open password) asks for its owner password and checks it
 *    first; a wrong one asks again, Cancel doesn't save.
 *  - UI: File › Info shows "Protected with a password" with Remove Password, which opens Save As with the name
 *    "<name> (no password)" and "Remove password" ticked (MainWindow.Backstage.cs); SaveTo(path, removePassword).
 */
public partial class MainWindow
{
    /// <summary>The open .docx was decrypted with its password; saving writes it without one.</summary>
    private bool _openedWithPassword;
    /// <summary>The open .docx restricts editing (an enforced w:documentProtection, or w:writeProtection).</summary>
    private bool _editRestricted;
    /// <summary>File › Info › Remove Password: the next Save As page starts with "Remove password" ticked.</summary>
    private bool _removePasswordPending;

    /// <summary>Self-test: passwords typed into the open prompt of an encrypted .docx, in order (empty: Cancel).</summary>
    public Queue<string> TestDocumentPasswords { get; } = new();
    public int DocumentPasswordPrompts { get; private set; }
    /// <summary>Self-test: owner passwords typed for a permissions-only PDF, in order (empty: Cancel).</summary>
    public Queue<string> TestOwnerPasswords { get; } = new();
    public int OwnerPasswordPrompts { get; private set; }

    /// <summary>The open file has a password or restrictions that saving can remove (File › Info › Remove Password).</summary>
    public bool IsPasswordProtected => _pdfEdit != null ? _pdfEdit.Session.IsEncrypted : _openedWithPassword || _editRestricted;
    public bool OpenedWithPassword => _openedWithPassword;
    public bool IsEditRestricted => _editRestricted;

    // ---- .docx editing restrictions: honoured, never bypassed ----
    // An enforced w:documentProtection (any edit type) or a w:writeProtection opens the document read-only. Entering the
    // protection password (checked against the stored hash, DocxProtection.Verify) allows editing for this session; the
    // file keeps its protection. Remove Password takes the restrictions out of a saved copy only after the password was
    // verified (or when they store no password). A protection whose hash OpenPage can't check stays read-only.

    /// <summary>The restrictions of the open .docx (DocxProtectionInfo.None: none).</summary>
    private DocxProtectionInfo _protection = DocxProtectionInfo.None;
    /// <summary>Protection passwords verified this session (kept in memory only, for Remove Password).</summary>
    private readonly List<string> _protectionPasswords = new();
    /// <summary>The user entered the protection password (or confirmed editing a protection without one).</summary>
    private bool _protectionUnlocked;

    /// <summary>The open .docx is protected and the password hasn't been entered: no editing, saving keeps the file as it was.</summary>
    public bool IsEditLocked => _pdfEdit == null && _editRestricted && !_protectionUnlocked;
    public bool IsProtectionUnlocked => _protectionUnlocked;
    /// <summary>Self-test: the number of protection password prompts (answers come from TestOwnerPasswords).</summary>
    public int ProtectionPasswordPrompts { get; private set; }

    private const string LockedFlash = "This document is protected. Enter the password to edit.";

    /// <summary>SetDocument: reads the restrictions of the new document and locks editing when there are any.</summary>
    private void ReadProtection(byte[] package)
    {
        _protection = DocxProtection.Read(package);
        _editRestricted = _protection.IsRestricted;
        _protectionUnlocked = false;
        _protectionPasswords.Clear();
        ApplyEditLock();
    }

    /// <summary>Read-only editor, editing ribbon tabs off and the message bar note while the document is locked.</summary>
    private void ApplyEditLock()
    {
        var locked = IsEditLocked;
        if (!_readMode && !IsEditingHeaderFooter) Editor.IsReadOnly = locked;
        else if (_readMode) _rmEditorReadOnly = locked; // Read Mode restores this on exit
        foreach (var item in Ribbon.Items)
            if (item is TabItem tab && tab != PdfTab && !Equals(tab.Header, "View") && tab.Content is UIElement content)
                content.IsEnabled = !locked;
        if (_commentBox != null) _commentBox.IsReadOnly = locked;
        ProtectionButton.Content = _protection.NeedsPassword ? "Enter Password..." : "Edit Document";
        ProtectionButton.Visibility = locked && _protection.CanVerify ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Edits refused while the document is locked (true: refused, with a note).</summary>
    private bool RefuseWhileLocked()
    {
        if (!IsEditLocked) return false;
        Flash(LockedFlash);
        return true;
    }

    /// <summary>An information note about the protection (self-test: the message bar flash instead of a message box).</summary>
    private void Inform(string message)
    {
        if (App.TestMode) { Flash(message); return; }
        MessageBox.Show(this, message, "OpenPage", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void ProtectionButton_Click(object sender, RoutedEventArgs e) => UnlockProtection();

    /// <summary>Asks for the protection password(s) and allows editing for this session when they're right. Nothing is
    /// removed from the document. False: cancelled, or a protection OpenPage can't check.</summary>
    public bool UnlockProtection()
    {
        if (!IsEditLocked) return true;
        if (!_protection.CanVerify)
        {
            Inform("This document is protected with a password format OpenPage can't check, so it stays read-only.");
            return false;
        }
        if (!AskProtectionPasswords(forRemoval: false)) return false;
        _protectionUnlocked = true;
        ApplyEditLock();
        UpdateInfoBar();
        UpdateToolbar();
        Flash("You can now edit this document. It keeps its protection when you save.");
        return true;
    }

    /// <summary>Asks for the password of every protection that stores one and that no verified password matches yet.</summary>
    private bool AskProtectionPasswords(bool forRemoval)
    {
        if (!_protection.CanVerify) return false;
        var name = Path.GetFileName(_path ?? DisplayName);
        foreach (var entry in _protection.Entries)
        {
            if (!entry.HasPassword || _protectionPasswords.Any(p => DocxProtection.Verify(entry, p))) continue;
            var what = entry.Kind == DocxProtectionKind.Write ? "a password to modify" : "editing restrictions";
            var prompt = $"\"{name}\" is protected with {what}. " + (forRemoval
                ? "Enter the protection password to save it without the protection:"
                : "Enter the password to edit it:");
            var before = OwnerPasswordPrompts;
            var ok = AskVerifiedOwnerPassword(name, prompt, forRemoval ? "Remove Password" : "OK",
                p => Task.Run(() => DocxProtection.Verify(entry, p)), out var typed);
            ProtectionPasswordPrompts += OwnerPasswordPrompts - before;
            if (!ok) return false;
            _protectionPasswords.Add(typed);
        }
        return true;
    }

    /// <summary>Save / Save As of a locked protected .docx: the package is written exactly as it was opened (protection and
    /// content unchanged; a decrypted package is written without its open password, like any save).</summary>
    private bool SaveLockedCopy(string path)
    {
        try
        {
            Mouse.OverrideCursor = Cursors.Wait;
            AtomicFile.Write(path, _sourcePackage);
            var withoutPassword = _openedWithPassword;
            _openedWithPassword = false;
            _path = path;
            _dirty = false;
            _unsupported = Array.Empty<string>();
            _pdfSource = null;
            _pdfNotes = Array.Empty<string>();
            UpdateInfoBar();
            OnSaved(path);
            UpdateTitle();
            Flash(withoutPassword ? $"Saved {Path.GetFileName(path)} without its open password; it keeps its protection"
                                  : $"Saved {Path.GetFileName(path)} (protected)");
            return true;
        }
        catch (Exception ex)
        {
            Alert($"Couldn't save the file.\n\n{ex.Message}", MessageBoxImage.Error);
            return false;
        }
        finally
        {
            Mouse.OverrideCursor = null;
        }
    }

    /// <summary>Remove Password for a protected .docx: the package without its restrictions once their password was
    /// verified (asked here if needed), or null when cancelled / impossible (nothing is removed).</summary>
    private byte[] PackageWithoutProtection()
    {
        if (!_protection.CanVerify)
        {
            Inform("This document is protected with a password format OpenPage can't check, so the protection can't be removed.");
            return null;
        }
        if (!AskProtectionPasswords(forRemoval: true)) return null;
        try { return DocxProtection.RemoveRestrictions(_sourcePackage, _protectionPasswords); }
        catch (DocxProtectionPasswordException ex) { Inform(ex.Message); return null; }
    }

    /// <summary>File › Info: what the protection is and what Remove Password does.</summary>
    private string ProtectionDescription()
    {
        if (_pdfEdit != null)
            return _pdfEdit.Session.IsPermissionsOnly
                ? "This PDF has an owner (permissions) password that restricts printing, copying or changes. Remove Password saves a copy " +
                  "without the restrictions and needs the owner password. Only remove protection from documents you own or have permission to modify."
                : "A password is required to open this PDF. Remove Password saves a copy that opens without a password; whenever the PDF " +
                  "also has restrictions, it needs the owner password. Only remove protection from documents you own or have permission to modify.";
        var restriction = !_editRestricted ? ""
            : !_protection.CanVerify ? " It also restricts editing with a password OpenPage can't check, so the restriction stays and the document is read-only."
            : _protection.NeedsPassword ? " It also restricts editing: Remove Password asks for the protection password before it removes the restriction."
            : " It also restricts editing (without a password); Remove Password removes the restriction.";
        if (_openedWithPassword)
            return "This document was opened with its password. OpenPage saves documents without a password, so saving removes it; " +
                   "Remove Password saves a copy and leaves the original protected." + restriction +
                   " Only remove protection from documents you own or have permission to modify.";
        return (!_protection.CanVerify
                   ? "This document restricts editing with a password OpenPage can't check, so it opens read-only and the restriction can't be removed."
                   : _protection.NeedsPassword
                       ? "This document restricts editing (Restrict Editing or a password to modify). It opens read-only until you enter the password. " +
                         "Remove Password saves a copy without the restriction and needs the protection password."
                       : "This document restricts editing (Restrict Editing or a read-only recommendation) without a password. " +
                         "Remove Password saves a copy without the restriction.") +
               " Only remove protection from documents you own or have permission to modify.";
    }

    /// <summary>File › Info › Remove Password: Save As with "&lt;name&gt; (no password)" and "Remove password" ticked.</summary>
    public void StartRemovePassword()
    {
        _removePasswordPending = true;
        ShowBackstagePage("SaveAs");
    }

    private string NoPasswordName() => DisplayName + " (no password)";

    /// <summary>Opens a .docx, asking for the password of an encrypted one until it's right (null: cancelled).</summary>
    /// The password hash (up to a million rounds) and the package decryption run on a worker thread while the window keeps
    /// painting (WaitWithFrame); only the plain package is then read here (DocxReader.LoadPackage).
    private LoadedDocument LoadDocxAskingPassword(string path, out bool encrypted)
    {
        var bytes = DocxReader.ReadFileBytes(path);
        encrypted = CompoundFile.IsCompoundFile(bytes);
        if (!encrypted) return DocxReader.LoadPackage(bytes);
        var cf = new CompoundFile(bytes);
        string password = null;
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                var plain = WaitWithFrame(OoxmlDecryptor.DecryptAsync(cf, password), $"Opening {Path.GetFileName(path)}...");
                Mouse.OverrideCursor = Cursors.Wait;
                return DocxReader.LoadPackage(plain);
            }
            catch (DocumentPasswordException ex)
            {
                password = AskDocumentPassword(Path.GetFileName(path), ex.WrongPassword, attempt);
                if (password == null) return null;
            }
        }
    }

    private string AskDocumentPassword(string fileName, bool retry, int attempt)
    {
        DocumentPasswordPrompts++;
        if (App.TestMode) return TestDocumentPasswords.Count > 0 ? TestDocumentPasswords.Dequeue() : null;
        Mouse.OverrideCursor = null;
        var dlg = new PdfPasswordDialog(fileName, retry, $"\"{fileName}\" is password-protected. Enter the password to open it:", "Password") { Owner = this };
        return dlg.ShowDialog() == true ? dlg.Password : null;
    }

    /// <summary>A permissions-only PDF: asks for its owner password until it's right (false: cancelled).</summary>
    private bool AskVerifiedOwnerPassword(out string ownerPassword, bool forSave = false)
    {
        var name = Path.GetFileName(_path ?? "PDF");
        var session = _pdfEdit.Session;
        return AskVerifiedOwnerPassword(name,
            $"\"{name}\" has a permissions password that restricts printing, copying or changes. " + (forSave
                ? "Enter its owner password to save your changes and keep the restrictions (Cancel doesn't save):"
                : "Enter its owner password to save it without the restrictions:"),
            forSave ? "Save" : "Remove Password", session.VerifyOwnerPasswordAsync, out ownerPassword);
    }

    /// <summary>Asks for a restricted PDF's owner password until verify accepts it (false: cancelled, or the check could
    /// no longer run). Self-test: TestOwnerPasswords.</summary>
    private bool AskVerifiedOwnerPassword(string name, string prompt, string button, Func<string, Task<bool>> verify, out string ownerPassword)
    {
        ownerPassword = null;
        for (int attempt = 0; ; attempt++)
        {
            OwnerPasswordPrompts++;
            string typed;
            if (App.TestMode) typed = TestOwnerPasswords.Count > 0 ? TestOwnerPasswords.Dequeue() : null;
            else
            {
                Mouse.OverrideCursor = null;
                var dlg = new PdfPasswordDialog(name, attempt > 0, prompt, button) { Owner = this };
                typed = dlg.ShowDialog() == true ? dlg.Password : null;
            }
            if (typed == null) return false;
            bool ok;
            try { ok = WaitWithFrame(verify(typed), "Checking the password..."); }
            catch (OperationCanceledException) { return false; } // the PDF was closed meanwhile
            if (ok)
            {
                ownerPassword = typed;
                return true;
            }
        }
    }

    /// <summary>The message bar note of a document opened with its password or a locked protected one (UpdateInfoBar), or null.</summary>
    private string PasswordInfoText()
    {
        string locked = null;
        if (IsEditLocked)
            locked = !_protection.CanVerify
                ? "This document is protected with a password OpenPage can't check. It is open read-only."
                : _protection.NeedsPassword
                    ? "This document is protected. Enter the password to edit."
                    : "This document is protected against changes (no password is set). It is open read-only.";
        var opened = _openedWithPassword
            ? "Opened a password-protected document. Saving will remove the password (OpenPage saves documents without one)."
            : null;
        return locked != null && opened != null ? locked + " " + opened : locked ?? opened;
    }
}
