using System.IO;
using System.Windows;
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
 *    message bar says so. Editing restrictions (w:documentProtection / w:writeProtection) are kept on a normal save and
 *    taken out with "Remove password" (DocxProtection.cs).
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

    /// <summary>File › Info: what the protection is and what Remove Password does.</summary>
    private string ProtectionDescription()
    {
        if (_pdfEdit != null)
            return _pdfEdit.Session.IsPermissionsOnly
                ? "This PDF has a permissions password that restricts printing, copying or changes. Remove Password saves a copy " +
                  "without the restrictions; you'll need the owner password."
                : "A password is required to open this PDF. Remove Password saves a copy that opens without a password.";
        if (_openedWithPassword)
            return "This document was opened with its password. OpenPage saves documents without a password, so saving removes it; " +
                   "Remove Password saves a copy and leaves the original protected." + (_editRestricted ? " Editing restrictions are removed too." : "");
        return "This document restricts editing (Restrict Editing or a password to modify). Remove Password saves a copy without the restriction.";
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

    /// <summary>The message bar note of a document opened with its password (UpdateInfoBar), or null.</summary>
    private string PasswordInfoText() => _openedWithPassword
        ? "Opened a password-protected document. Saving will remove the password (OpenPage saves documents without one)."
        : null;
}
