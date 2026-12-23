using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using OpenPage.Dialogs;
using OpenPage.Document;
using OpenPage.Document.Pdf;

namespace OpenPage;

/*
 * Opening PDF files. OpenFile sends a .pdf here (File › Open, Recent, drag and drop, the command line), which first asks how
 * to open it (Dialogs/PdfOpenDialogs.cs PdfOpenChoiceDialog, unless AppSettings.PdfOpenMode remembers a choice; File ›
 * Options › General resets it):
 *  - Edit as PDF (keep layout), the default: the file stays a PDF; its pages are shown as they are and the recognisable
 *    text is edited in place (MainWindow.PdfEdit.cs, Document/PdfEdit/, Controls/PdfEditView.cs);
 *  - Convert to Word document (like Word's PDF Reflow; the converter is Document/PdfReader.cs + Document/Pdf/; "Leave out
 *    watermarks", AppSettings.PdfConvertRemoveWatermarks, first takes the detected watermarks out of a copy): the
 *    analysis runs on a worker thread while a nested dispatcher frame keeps the window painting (busy cursor, page
 *    progress in the status bar; input is ignored until it is done); the WPF objects are built on the UI thread.
 * Either way an encrypted PDF that doesn't open with the empty password asks for its password (PdfPasswordDialog) and a
 * damaged file gives a friendly error (OpenFile's).
 * A document converted from a PDF never writes over the PDF on Save: Save goes to Save As with Word Document first
 * (FileFormats.CanSave is false for .pdf). Save As › PDF (*.pdf) writes a PDF with the PDF export (SaveTo) and, as in
 * Word, leaves the document as it was; Save As .docx makes it a normal .docx document (_pdfSource cleared).
 * Hookups: MainWindow.xaml.cs (OpenFile, SaveTo, SetDocument, UpdateInfoBar, drag and drop, Window_PreviewKeyDown,
 * Window_Closing), MainWindow.Backstage.cs (Save As formats), FileFormats.cs (filters).
 */
public partial class MainWindow
{
    private string _pdfSource;                                 // the PDF this document was converted from (null = not from a PDF)
    private IReadOnlyList<string> _pdfNotes = Array.Empty<string>();
    private string _pdfStats;
    private bool _pdfConverting;

    /// <summary>Self-test hook: the password "typed" when a PDF asks for one in test mode (null = Cancel).</summary>
    public string TestPdfPassword { get; set; }
    /// <summary>Self-test hook: how many times a PDF password was asked for.</summary>
    public int PdfPasswordPrompts { get; private set; }
    /// <summary>Self-test hook: the choice "made" in the open dialog in test mode (null = Convert, which the older tests expect).</summary>
    public PdfOpenMode? TestPdfOpenMode { get; set; }

    /// <summary>Save As types while a PDF is open with Edit as PDF (PDF first: a copy; the others convert).</summary>
    private const string PdfModeSaveFilter = "PDF (*.pdf)|*.pdf|DOCX Document (*.docx)|*.docx|Rich Text Format (*.rtf)|*.rtf|Plain Text (*.txt)|*.txt";
    private static int PdfModeSaveFilterIndex(string ext) => (ext ?? "").ToLowerInvariant() switch { ".docx" => 2, ".rtf" => 3, ".txt" => 4, _ => 1 };

    public bool IsFromPdf => _pdfSource != null;

    private static bool IsPdf(string path) => string.Equals(Path.GetExtension(path), ".pdf", StringComparison.OrdinalIgnoreCase);

    /// <summary>The remembered choice (AppSettings.PdfOpenMode), or null to ask.</summary>
    private PdfOpenMode? RememberedPdfOpenMode => (_settings.PdfOpenMode ?? "ask").ToLowerInvariant() switch
    {
        "edit" => PdfOpenMode.Edit,
        "convert" => PdfOpenMode.Convert,
        _ => null,
    };

    /// <summary>Stores "Remember my choice" (null = ask every time).</summary>
    public void RememberPdfOpenMode(PdfOpenMode? mode)
    {
        _settings.PdfOpenMode = mode switch { PdfOpenMode.Edit => "edit", PdfOpenMode.Convert => "convert", _ => "ask" };
        if (!App.TestMode) _settings.Save();
    }

    /// <summary>How to open a PDF: the remembered choice, else the dialog. Null when cancelled.</summary>
    private PdfOpenMode? ChoosePdfOpenMode(string path)
    {
        if (RememberedPdfOpenMode is PdfOpenMode remembered) return remembered;
        if (App.TestMode) return TestPdfOpenMode ?? PdfOpenMode.Convert;
        Mouse.OverrideCursor = null;
        var dlg = new PdfOpenChoiceDialog(Path.GetFileName(path)) { Owner = this, RemoveWatermarks = _settings.PdfConvertRemoveWatermarks };
        if (dlg.ShowDialog() != true) return null;
        if (dlg.Choice == PdfOpenMode.Convert && dlg.RemoveWatermarks != _settings.PdfConvertRemoveWatermarks)
        {
            _settings.PdfConvertRemoveWatermarks = dlg.RemoveWatermarks;
            if (!dlg.RememberChoice) _settings.Save();
        }
        if (dlg.RememberChoice) RememberPdfOpenMode(dlg.Choice);
        return dlg.Choice;
    }

    /// <summary>Opens a PDF as chosen (OpenFile's PDF branch; it catches and reports errors). False when cancelled.</summary>
    private bool OpenPdf(string path)
    {
        var mode = ChoosePdfOpenMode(path);
        if (mode == null) return false;
        return mode == PdfOpenMode.Edit ? OpenPdfForEditing(path) : OpenPdfConverted(path);
    }

    /// <summary>Converts and opens a PDF as an editable document. A PDF whose permissions don't allow copying its content
    /// needs its verified owner password; without it the PDF is opened with Edit as PDF instead (viewing is allowed; changes
    /// follow its permissions), unless allowViewFallback is false (Edit as PDF itself sent it here: no page renderer).</summary>
    private bool OpenPdfConverted(string path, bool allowViewFallback = true)
    {
        string password = null, ownerPassword = null;
        PdfDocModel model;
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                model = AnalyzePdfInBackground(path, password, ownerPassword);
                break;
            }
            catch (PdfPasswordException ex)
            {
                password = AskPdfPassword(Path.GetFileName(path), ex.WrongPassword, attempt);
                if (password == null) return false;
            }
            catch (PdfPermissionException)
            {
                var name = Path.GetFileName(path);
                var bytes = PdfLimits.ReadFile(path);
                if (AskVerifiedOwnerPassword(name, string.Format(PdfPermissionTexts.ConvertPrompt, name), "Convert",
                        typed => Task.Run(() => PdfLimits.RunWithLargeStack(() => OpenPage.Document.PdfEdit.PdfEditWriter.VerifyOwnerPassword(bytes, typed))),
                        out var owner))
                {
                    ownerPassword = owner;
                    continue;
                }
                MessageStatus.Text = "";
                if (!allowViewFallback)
                {
                    Alert(PdfPermissionTexts.NotConverted, MessageBoxImage.Information);
                    return false;
                }
                // friendliest honest behaviour: the PDF can still be viewed, so it opens as a PDF (without conversion)
                if (!OpenPdfForEditing(path, password, convertFallback: false)) return false;
                Flash(PdfPermissionTexts.OpenedAsPdf);
                return true;
            }
        }
        Mouse.OverrideCursor = Cursors.Wait;
        MessageStatus.Text = "Building the document...";
        var loaded = PdfReader.Build(model); // WPF objects: UI thread
        _nextEncryptedSource = password != null || IsPdfFileEncrypted(path); // decrypted content: no recovery copies (MainWindow.Session.cs)
        SetDocument(loaded, path);
        RememberRecent(path);
        Flash($"Opened {Path.GetFileName(path)} ({loaded.PdfStats})");
        return true;
    }

    /// <summary>True when the file is an encrypted PDF (also a permissions-only one that opens without a password); unreadable: treated as encrypted.</summary>
    private static bool IsPdfFileEncrypted(string path)
    {
        try
        {
            var bytes = PdfLimits.ReadFile(path);
            PdfLimits.Validate(bytes);
            return PdfLimits.RunWithLargeStack(() => OpenPage.Document.PdfEdit.PdfEditWriter.IsEncrypted(bytes, null));
        }
        catch (Exception) { return true; }
    }

    private string AskPdfPassword(string fileName, bool retry, int attempt)
    {
        PdfPasswordPrompts++;
        if (App.TestMode) return attempt == 0 ? TestPdfPassword : null;
        Mouse.OverrideCursor = null;
        var dlg = new PdfPasswordDialog(fileName, retry) { Owner = this };
        return dlg.ShowDialog() == true ? dlg.Password : null;
    }

    /// <summary>Runs the PDF analysis on a worker thread; the window keeps painting (nested frame) but ignores input.</summary>
    private PdfDocModel AnalyzePdfInBackground(string path, string password, string ownerPassword = null)
    {
        var name = Path.GetFileName(path);
        Mouse.OverrideCursor = Cursors.Wait;
        MessageStatus.Text = $"Converting {name}...";
        _pdfConverting = true;
        var block = new MouseButtonEventHandler((_, e) => e.Handled = true);
        AddHandler(PreviewMouseDownEvent, block, true);
        try
        {
            var removeWatermarks = _settings.PdfConvertRemoveWatermarks;
            var task = Task.Run(() => PdfReader.Analyze(path, password, (i, n) =>
            {
                if (i == 1 || i == n || i % 5 == 0)
                    Dispatcher.BeginInvoke(DispatcherPriority.Background, () => { if (_pdfConverting) MessageStatus.Text = $"Converting {name}: page {i} of {n}..."; });
            }, removeWatermarks, ownerPassword));
            if (!task.IsCompleted)
            {
                var frame = new DispatcherFrame();
                task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
                Dispatcher.PushFrame(frame);
            }
            return task.GetAwaiter().GetResult(); // the analysis' own exception (password, damaged file)
        }
        finally
        {
            _pdfConverting = false;
            RemoveHandler(PreviewMouseDownEvent, block);
            MessageStatus.Text = "";
        }
    }

    /// <summary>Save As › PDF: writes a PDF with the PDF export; the document itself stays as it is (like Word).</summary>
    private bool SavePdfCopy(string path)
    {
        try
        {
            Mouse.OverrideCursor = Cursors.Wait;
            RepairEmbeddedNow(); // MainWindow.UndoRepair.cs
            var pages = ExportPdfTo(path); // MainWindow.Export.cs
            Flash($"Saved a PDF copy: {Path.GetFileName(path)} ({pages} page{(pages == 1 ? "" : "s")})");
            OpenSavedPdf(path); // MainWindow.Export.cs
            return true;
        }
        catch (Exception ex)
        {
            Services.Log.Error("Save As PDF failed", ex);
            Alert($"The PDF couldn't be saved.\n\n{ex.Message}\n\nIf the file is open in a PDF viewer, close it and try again.", MessageBoxImage.Error);
            return false;
        }
        finally { Mouse.OverrideCursor = null; }
    }

    /// <summary>The message bar of a converted PDF or of Edit as PDF (UpdateInfoBar), or null when the document isn't one.</summary>
    private string PdfInfoText()
    {
        UpdatePdfOwnerButton(); // MainWindow.PdfEdit.cs: "Enter owner password to edit" for a view-only PDF
        if (_pdfEdit != null && !_pdfEdit.Session.CanModify)
            return PdfPermissionTexts.ViewOnlyInfo;
        if (_pdfEdit != null)
            return "Editing as PDF: the pages stay as they are. Click text to edit it, drag it to move it; Save (Ctrl+S) updates the PDF. " +
                   "PDF › Convert to editable document converts it instead.";
        if (_pdfSource == null) return null;
        var text = $"Converted from PDF ({_pdfStats}). The text is editable; the layout may differ from the original. Saving creates a new .docx document; the PDF isn't changed.";
        return _pdfNotes.Count > 0 ? text + " " + string.Join(" ", _pdfNotes) : text;
    }
}
