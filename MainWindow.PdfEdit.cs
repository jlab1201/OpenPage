using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using OpenPage.Controls;
using OpenPage.Dialogs;
using OpenPage.Document;
using OpenPage.Document.Pdf;
using OpenPage.Document.PdfEdit;
using OpenPage.Services;

namespace OpenPage;

/*
 * "Edit as PDF" (File › Open of a PDF with the Edit choice, MainWindow.Pdf.cs): the file stays a PDF. Pieces:
 *  - Document/PdfEdit/: WinPdf.cs (Windows.Data.Pdf renderer through its COM ABI), PdfEditSession.cs (worker thread),
 *    PdfTextScanner.cs + PdfTextBlocks.cs (text blocks paired with the content stream's glyphs), PdfEditModel.cs +
 *    PdfEditDocument.cs (edits, layout, undo), PdfEditWriter.cs (content stream rewrite + new text with PDFsharp);
 *  - Controls/PdfEditView.cs: the pages, in-place editing, find / replace.
 * Here: entering / leaving the mode (the PDF ribbon tab replaces the Word tabs, the view replaces the editor, the status
 * bar shows "Page X of Y"), Save (Ctrl+S writes the PDF: temp file + atomic replace, then the saved file is reloaded),
 * Save As (.pdf = a copy; .docx/.rtf/.txt = convert the edited PDF), Convert to Word Document, print / export of the
 * edited PDF, the Insert group (Picture, Shapes, Signature - the objects live in the view and the document model) and the
 * Shape group (fill, outline, weight), keys, and the self-test hooks. Leaving: New, Open, Convert, closing the document - SetDocument calls
 * LeavePdfMode.
 */
public partial class MainWindow
{
    private PdfEditDocument _pdfEdit;
    private bool _pdfBusy;

    /// <summary>A PDF is open with "Edit as PDF".</summary>
    public bool IsPdfEditMode => _pdfEdit != null;
    /// <summary>Self-test access to the edits and the view.</summary>
    public PdfEditDocument PdfEdits => _pdfEdit;
    public Controls.PdfEditView PdfEditView => PdfView;
    /// <summary>The warning of the last PDF save (owner password missing etc.), null when none.</summary>
    public string LastPdfSaveWarning { get; private set; }

    private void InitPdfEdit()
    {
        PdfView.SelectionChanged += UpdatePdfRibbon;
        PdfView.PageStatusChanged += UpdatePageStatus;
        PdfView.ZoomRequested += d => SetZoom(_zoom + d * 0.1);
        PdfView.Message += Flash;
        PdfView.PdfPermissionLockedText = PdfPermissionTexts.Locked;
        PdfView.PdfCopyLockedText = PdfPermissionTexts.CopyLocked;
        PdfView.AddTextDone += () => PdfAddTextButton.IsChecked = false;
        PdfView.CommandBindings.Add(new CommandBinding(ApplicationCommands.Undo, (_, _) => PdfUndo(), (_, e) => e.CanExecute = PdfView.IsEditing || _pdfEdit?.CanUndo == true));
        PdfView.CommandBindings.Add(new CommandBinding(ApplicationCommands.Redo, (_, _) => PdfRedo(), (_, e) => e.CanExecute = PdfView.IsEditing || _pdfEdit?.CanRedo == true));
        // the font lists of the PDF tab are the Home tab's
        PdfFontBox.ItemsPanel = FontFamilyBox.ItemsPanel;
        PdfFontBox.ItemTemplate = FontFamilyBox.ItemTemplate;
        PdfFontBox.ItemsSource = FontFamilyBox.ItemsSource;
        PdfSizeBox.ItemsSource = FontSizeBox.ItemsSource;
    }

    /// <summary>Opens a PDF as a PDF (the Edit choice). False when cancelled; throws for unreadable files (OpenFile reports).</summary>
    /// <param name="password">The open password when already known (the conversion's fallback), else asked when needed.</param>
    /// <param name="convertFallback">No page renderer on this PC: convert instead (false when the conversion sent it here).</param>
    private bool OpenPdfForEditing(string path, string password = null, bool convertFallback = true)
    {
        var bytes = PdfLimits.ReadFile(path); // refuses huge files; the file isn't kept open: Save replaces it
        if (bytes.Length == 0) throw new InvalidDataException("The file is empty.");
        PdfEditSession session;
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                session = WaitWithFrame(PdfEditSession.OpenAsync(path, bytes, password, Dispatcher), $"Opening {Path.GetFileName(path)}...");
                break;
            }
            catch (PdfPasswordException ex)
            {
                password = AskPdfPassword(Path.GetFileName(path), ex.WrongPassword, attempt);
                if (password == null) return false;
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or TypeLoadException or DllNotFoundException or EntryPointNotFoundException)
            {
                // no Windows PDF renderer on this PC: open it the other way
                if (!convertFallback)
                {
                    Alert(PdfPermissionTexts.NoRendererNotConverted, MessageBoxImage.Information);
                    return false;
                }
                Flash("This PC can't show PDF pages; the PDF was converted to a document instead.");
                return OpenPdfConverted(path, allowViewFallback: false);
            }
        }
        EnterPdfMode(session);
        RememberRecent(path);
        Flash(session.CanModify
            ? $"Opened {Path.GetFileName(path)} ({session.PageCount} page{(session.PageCount == 1 ? "" : "s")}) - click text to edit it"
            : $"Opened {Path.GetFileName(path)} ({session.PageCount} page{(session.PageCount == 1 ? "" : "s")}) for viewing - its permissions don't allow changes");
        return true;
    }

    private void EnterPdfMode(PdfEditSession session)
    {
        var size = session.PageSizes.Length > 0 ? session.PageSizes[0] : new Size(816, 1056);
        var page = new PageSetup { Width = size.Width, Height = size.Height };
        SetDocument(new LoadedDocument(NewBlankDocument(), page, Array.Empty<string>()), session.Path); // leaves a previous PDF mode
        var doc = new PdfEditDocument(session);
        _pdfEdit = doc;
        doc.StateChanged += OnPdfStateChanged;
        ApplyPdfModeUi(true);
        PdfView.SetDocument(doc);
        PdfView.EditLocked = !session.CanModify; // permissions deny changes: view-only until the owner password is given
        PdfView.CopyLocked = !session.CanExtract; // permissions deny copying: no Copy / Cut / drag out of the text editor
        PdfView.Zoom = _zoom;
        PdfEditTextButton.IsChecked = true;
        PdfView.EditTextMode = true;
        PdfView.AddTextMode = false;
        PdfAddTextButton.IsChecked = false;
        _dirty = false;
        UpdateTitle();
        UpdateInfoBar();
        UpdatePageStatus();
        UpdatePdfRibbon();
        PdfView.Focus();
    }

    private void LeavePdfMode()
    {
        if (_pdfEdit == null) return;
        var doc = _pdfEdit;
        _pdfEdit = null;
        PdfView.EndEdit(commit: false);
        PdfView.HideFind();
        PdfView.SetDocument(null);
        PdfView.EditLocked = false;
        PdfView.CopyLocked = false;
        UpdatePdfOwnerButton();
        doc.StateChanged -= OnPdfStateChanged;
        doc.Session.Dispose();
        ApplyPdfModeUi(false);
    }

    private void OnPdfStateChanged()
    {
        if (_pdfEdit == null) return;
        _dirty = _pdfEdit.IsDirty;
        UpdateTitle();
        UpdatePdfRibbon();
        CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>The Word UI off and the PDF UI on (or back).</summary>
    private void ApplyPdfModeUi(bool pdf)
    {
        PdfView.Visibility = pdf ? Visibility.Visible : Visibility.Collapsed;
        DocPanel.Visibility = pdf ? Visibility.Collapsed : Visibility.Visible;
        foreach (TabItem tab in Ribbon.Items)
        {
            if (tab == PdfTab) tab.Visibility = pdf ? Visibility.Visible : Visibility.Collapsed;
            else if (tab.Style == (Style)FindResource("RibbonContextualTab")) { if (pdf) tab.Visibility = Visibility.Collapsed; }
            else if (tab.Header as string != "View") tab.Visibility = pdf ? Visibility.Collapsed : Visibility.Visible;
        }
        Ribbon.SelectedItem = pdf ? PdfTab : Ribbon.Items.Cast<TabItem>().First(t => t.Header as string == "Home");
        var word = pdf ? Visibility.Collapsed : Visibility.Visible;
        WordStatus.Visibility = CharStatus.Visibility = ProofingStatusButton.Visibility = LanguageStatusButton.Visibility = word;
        QatUndoButton.CommandTarget = pdf ? PdfView : Editor;
        QatRedoButton.CommandTarget = pdf ? PdfView : Editor;
        if (pdf)
        {
            NavPane.Visibility = Visibility.Collapsed;
            NavColumn.Width = new GridLength(0);
        }
        else NavPane_Changed(null, null);
        NavPaneCheck.IsEnabled = !pdf;
        CommandManager.InvalidateRequerySuggested();
    }

    private void UpdatePdfRibbon()
    {
        if (_pdfEdit == null) return;
        _updatingUi = true;
        try
        {
            var style = PdfView.CurrentStyle;
            if (!PdfFontBox.IsKeyboardFocusWithin) PdfFontBox.Text = style.Family ?? "";
            if (!PdfSizeBox.IsKeyboardFocusWithin) PdfSizeBox.Text = double.IsNaN(style.Size) ? "" : (Math.Round(style.Size * 2) / 2).ToString("0.#");
            PdfBoldButton.IsChecked = style.Bold;
            PdfItalicButton.IsChecked = style.Italic;
            PdfColorSwatch.Fill = new SolidColorBrush(style.Color);
            var sel = PdfView.SelectedBlock;
            PdfDeleteButton.IsEnabled = !PdfView.IsEditing && sel >= 0 && _pdfEdit.IsEditable(sel) && !_pdfEdit.IsDeleted(sel);
            var shape = PdfView.SelectedShape ?? PdfView.NewShapeStyle;
            PdfFillSwatch.Fill = shape.Fill is Color fill ? new SolidColorBrush(fill) : Brushes.Transparent;
            PdfOutlineSwatch.Fill = shape.Stroke is Color stroke ? new SolidColorBrush(stroke) : Brushes.Transparent;
        }
        finally { _updatingUi = false; }
    }

    /// <summary>Runs a task while the window keeps painting (nested frame, busy cursor, clicks ignored); returns its result.</summary>
    private T WaitWithFrame<T>(Task<T> task, string message)
    {
        if (!task.IsCompleted)
        {
            var previous = MessageStatus.Text;
            Mouse.OverrideCursor = Cursors.Wait;
            MessageStatus.Text = message;
            _pdfBusy = true;
            var block = new MouseButtonEventHandler((_, e) => e.Handled = true);
            AddHandler(PreviewMouseDownEvent, block, true);
            try
            {
                var frame = new DispatcherFrame();
                task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
                Dispatcher.PushFrame(frame);
            }
            finally
            {
                _pdfBusy = false;
                RemoveHandler(PreviewMouseDownEvent, block);
                Mouse.OverrideCursor = null;
                if (MessageStatus.Text == message) MessageStatus.Text = previous;
            }
        }
        return task.GetAwaiter().GetResult();
    }

    private void WaitWithFrame(Task task, string message) => WaitWithFrame(task.ContinueWith(t => { t.GetAwaiter().GetResult(); return true; }, TaskScheduler.Default), message);

    #region PDF permissions (owner password)

    /// <summary>Asks for the open PDF's owner password (verified on the session's worker; a wrong one asks again) and records
    /// it in the session (GrantOwnerAccessAsync), which also unlocks editing. False: cancelled. promptFormat: {0} = file name.</summary>
    private bool AskOwnerPasswordFor(string promptFormat, string button)
    {
        if (_pdfEdit == null) return false;
        var session = _pdfEdit.Session;
        var name = Path.GetFileName(_path ?? "PDF");
        if (!AskVerifiedOwnerPassword(name, string.Format(promptFormat, name), button, session.GrantOwnerAccessAsync, out _)) return false; // MainWindow.Password.cs
        ApplyPdfPermissionLock();
        return true;
    }

    /// <summary>View-only when the PDF's permissions deny changes and no owner password is known; the message bar follows.</summary>
    private void ApplyPdfPermissionLock()
    {
        if (_pdfEdit == null) return;
        var locked = !_pdfEdit.Session.CanModify;
        if (locked) PdfView.EndEdit(commit: false);
        PdfView.EditLocked = locked;
        PdfView.CopyLocked = !_pdfEdit.Session.CanExtract;
        UpdateInfoBar();
        UpdatePdfRibbon();
        CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>Message bar action "Enter owner password to edit": verified owner password → editing enabled.</summary>
    public bool UnlockPdfEditing()
    {
        if (_pdfEdit == null || _pdfEdit.Session.CanModify) return _pdfEdit != null;
        if (!AskOwnerPasswordFor(PdfPermissionTexts.EditPrompt, "Edit")) return false;
        Flash(PdfPermissionTexts.Unlocked);
        return true;
    }

    private Button _pdfOwnerButton;

    /// <summary>Shows the message bar's "Enter owner password to edit" while the PDF is view-only (created on first use).</summary>
    private void UpdatePdfOwnerButton()
    {
        var show = _pdfEdit != null && !_pdfEdit.Session.CanModify;
        if (_pdfOwnerButton == null)
        {
            if (!show || InfoBar.Child is not DockPanel panel) return;
            _pdfOwnerButton = new Button { Content = PdfPermissionTexts.UnlockButton, Padding = new Thickness(10, 2, 10, 2), Margin = new Thickness(8, 0, 8, 0), Focusable = false };
            DockPanel.SetDock(_pdfOwnerButton, Dock.Right);
            _pdfOwnerButton.Click += (_, _) => UnlockPdfEditing();
            panel.Children.Insert(Math.Max(0, panel.Children.IndexOf(SaveCopyButton)) + 1, _pdfOwnerButton);
        }
        _pdfOwnerButton.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Self-test: the message bar offers "Enter owner password to edit".</summary>
    public bool PdfOwnerButtonShown => _pdfOwnerButton?.Visibility == Visibility.Visible && InfoBar.Visibility == Visibility.Visible;

    #endregion

    #region Save, Save As, convert, print

    /// <summary>The edited PDF's bytes (the original when nothing changed) and a warning about what wasn't kept.</summary>
    /// <param name="removePassword">Written without its password and permission restrictions (ownerPassword: the verified
    /// owner password of a permissions-only file, MainWindow.Password.cs).</param>
    private (byte[] Bytes, string Warning) BuildEditedPdf(bool removePassword = false, string ownerPassword = null)
    {
        PdfView.EndEdit(commit: true);
        return WaitWithFrame(_pdfEdit.Session.BuildEditedAsync(_pdfEdit.AllEdits(), removePassword, ownerPassword), "Writing the PDF...");
    }

    /// <summary>The PDF has edits to write (an edit being typed counts: it is committed first).</summary>
    private bool EditsPending()
    {
        PdfView.EndEdit(commit: true);
        return _pdfEdit.AllEdits().Any(e => !e.IsEmpty);
    }

    /// <summary>Ctrl+S (copy = false: writes over the PDF and reloads it) or Save As / Export PDF (copy = true: a copy, this document stays).
    /// removePassword: the file is written without its password (File › Info › Remove Password, Save As "Remove password").</summary>
    private bool SavePdfEdits(string path, bool copy, bool removePassword = false)
    {
        if (_pdfEdit == null) return false;
        if (!copy && _path != null && !string.Equals(Path.GetFullPath(path), Path.GetFullPath(_path), StringComparison.OrdinalIgnoreCase)) copy = true;
        if (copy && _path != null && string.Equals(Path.GetFullPath(path), Path.GetFullPath(_path), StringComparison.OrdinalIgnoreCase)) copy = false;
        removePassword &= _pdfEdit.Session.IsEncrypted;
        var session = _pdfEdit.Session;
        string ownerPassword = session.OwnerPassword; // verified earlier in this session (Enter owner password), else null
        // Removing the protection of a restricted PDF needs its owner password: a permissions-only file, and also one with an
        // open password AND restrictions opened with only the open password (the user password doesn't lift restrictions).
        if (removePassword && !session.HasOwnerRights
            && (session.IsPermissionsOnly || WaitWithFrame(session.Invoke(() => PdfEditWriter.HasRestrictions(session.Bytes, session.Password)), "Checking the PDF's permissions..."))
            && !AskVerifiedOwnerPassword(out ownerPassword)) return false; // MainWindow.Password.cs
        // A normal save of a restricted PDF (permissions-only, or opened without its owner password) would drop the restrictions:
        // it needs the owner password to keep them, else nothing is saved.
        if (!removePassword && _pdfEdit.Session.IsEncrypted && !_pdfEdit.Session.HasOwnerRights && EditsPending()
            && WaitWithFrame(_pdfEdit.Session.Invoke(() => PdfEditWriter.RequiresOwnerPasswordToSave(_pdfEdit.Session.Bytes, _pdfEdit.Session.Password)), "Checking the PDF's permissions...")
            && !AskVerifiedOwnerPassword(out ownerPassword, forSave: true)) return false;
        byte[] bytes;
        string warning;
        try
        {
            (bytes, warning) = BuildEditedPdf(removePassword, ownerPassword);
            LastPdfSaveWarning = warning;
            Mouse.OverrideCursor = Cursors.Wait;
            // nothing changed and the same file: leave it as it is (an AES-256 file stays AES-256; the session's working copy may differ)
            if (copy || removePassword || EditsPending()) PdfEditWriter.SaveAtomically(bytes, path);
        }
        catch (Exception ex)
        {
            Mouse.OverrideCursor = null;
            Alert($"The PDF couldn't be saved.\n\n{ex.Message}\n\nIf the file is open in a PDF viewer, close it and try again.", MessageBoxImage.Error);
            return false;
        }
        finally { Mouse.OverrideCursor = null; }
        // from here on the file is written: a failure is "saved, but ...", never "couldn't be saved"
        try
        {
            var note = removePassword ? " without password" : "";
            var viewProblem = PdfEditWriter.ViewCopyProblem(bytes);
            if (!copy)
            {
                var hadEdits = _pdfEdit.IsDirty;
                try
                {
                    WaitWithFrame(_pdfEdit.Session.ReloadAsync(PdfEditWriter.ViewCopyOf(bytes), path, withoutPassword: removePassword), "Reloading...");
                }
                catch (Exception ex)
                {
                    // The session still has the previous file (ReloadAsync swaps only on success) with the edits on top, so
                    // what's shown is what was written. The edits are kept (nothing is lost); reopening the file starts clean.
                    LastPdfSaveWarning = "Saved, but reloading failed: " + ex.Message;
                    _path = path;
                    OnSaved(path);
                    _dirty = _pdfEdit.IsDirty;
                    UpdateTitle();
                    Flash($"Saved {Path.GetFileName(path)}{note}");
                    Alert($"The PDF was saved to {Path.GetFileName(path)}, but it couldn't be loaded again for editing."
                        + (viewProblem != null ? $"\n\nThe working copy for the page view couldn't be made: {viewProblem}" : "")
                        + $"\n\n{ex.Message}\n\nClose the file and open it again to keep editing the saved version.", MessageBoxImage.Warning);
                    return true;
                }
                _pdfEdit.Reset();
                PdfView.Reload();
                _path = path;
                _dirty = false;
                OnSaved(path);
                UpdateTitle();
                Flash(hadEdits || removePassword ? $"Saved {Path.GetFileName(path)}{note}" : $"Saved {Path.GetFileName(path)} (no changes)");
            }
            else Flash($"Saved a copy{note}: {Path.GetFileName(path)}");
            if (viewProblem != null && !copy)
            {
                // the reload worked through LoadForView's fallback, but tell the user rather than only logging it
                warning = (warning != null ? warning + "\n\n" : "") + "The page view couldn't make its working copy of the saved file ("
                          + viewProblem + "). If pages don't show correctly, close the file and open it again.";
                LastPdfSaveWarning = warning;
            }
            if (warning != null && !App.TestMode) MessageBox.Show(this, "The PDF was saved.\n\n" + warning, "OpenPage", MessageBoxButton.OK, MessageBoxImage.Information);
            return true;
        }
        catch (Exception ex)
        {
            Alert($"The PDF was saved to {Path.GetFileName(path)}, but updating the window afterwards failed.\n\n{ex.Message}", MessageBoxImage.Warning);
            return true;
        }
    }

    /// <summary>SaveTo in PDF mode: .pdf writes the PDF (a copy under another name), other types convert the edited PDF first.</summary>
    private bool SaveFromPdfMode(string path, bool removePassword = false)
    {
        if (string.Equals(Path.GetExtension(path), ".pdf", StringComparison.OrdinalIgnoreCase))
        {
            // a copy opens in the PDF viewer; saving over the open PDF doesn't (it is already on screen)
            bool copy = _path == null || !string.Equals(Path.GetFullPath(path), Path.GetFullPath(_path), StringComparison.OrdinalIgnoreCase);
            if (!SavePdfEdits(path, copy: true, removePassword)) return false;
            if (copy) OpenSavedPdf(path); // MainWindow.Export.cs
            return true;
        }
        return ConvertPdfModeToWord(path);
    }

    /// <summary>Convert to Word Document: the edited PDF through the PDF conversion; saveTo (optional) saves the result.</summary>
    public bool ConvertPdfModeToWord(string saveTo = null)
    {
        if (_pdfEdit == null) return false;
        // Converting copies the content out: a PDF whose permissions deny copying needs its verified owner password first
        if (!_pdfEdit.Session.CanExtract && !AskOwnerPasswordFor(PdfPermissionTexts.ConvertPrompt, "Convert"))
        {
            Flash(PdfPermissionTexts.NotConverted);
            return false;
        }
        try
        {
            var ownerPassword = _pdfEdit.Session.OwnerPassword;
            var (bytes, _) = BuildEditedPdf(ownerPassword: ownerPassword);
            var password = _pdfEdit.Session.Password;
            var source = _path;
            var name = Path.GetFileName(source ?? "PDF");
            var removeWatermarks = _settings.PdfConvertRemoveWatermarks;
            var model = WaitWithFrame(Task.Run(() => PdfReader.Analyze(bytes, password, (i, n) =>
            {
                if (i == 1 || i == n || i % 5 == 0)
                    Dispatcher.BeginInvoke(DispatcherPriority.Background, () => { if (_pdfBusy) MessageStatus.Text = $"Converting {name}: page {i} of {n}..."; });
            }, removeWatermarks, ownerPassword)), $"Converting {name}...");
            Mouse.OverrideCursor = Cursors.Wait;
            var loaded = PdfReader.Build(model);
            _nextEncryptedSource = _pdfEdit.Session.IsEncrypted; // decrypted content: no recovery copies (MainWindow.Session.cs)
            SetDocument(loaded, source); // leaves PDF mode; a converted PDF (Save goes to Save As)
            Mouse.OverrideCursor = null;
            if (saveTo != null) return SaveTo(saveTo);
            Flash($"Converted {name} to a document ({loaded.PdfStats})");
            return true;
        }
        catch (Exception ex)
        {
            Mouse.OverrideCursor = null;
            Alert($"The PDF couldn't be converted.\n\n{ex.Message}", MessageBoxImage.Warning);
            return false;
        }
        finally { Mouse.OverrideCursor = null; }
    }

    /// <summary>Export › Create PDF in PDF mode: the edited PDF. Returns the page count.</summary>
    private int ExportPdfEditsTo(string path)
    {
        if (!SavePdfEdits(path, copy: true)) throw new IOException("The PDF couldn't be written.");
        return _pdfEdit.PageCount;
    }

    /// <summary>Print / print preview of the edited PDF: pages rendered by Windows' renderer at 200 dpi.</summary>
    private DocumentPaginator CreatePdfEditPaginator()
    {
        // a PDF whose permissions deny printing needs its verified owner password (print and print preview; the callers
        // report the exception: nothing is printed or shown)
        if (!_pdfEdit.Session.CanPrint && !AskOwnerPasswordFor(PdfPermissionTexts.PrintPrompt, "Print"))
            throw new PdfPermissionException(PdfPermissionTexts.NotPrinted);
        var (bytes, _) = BuildEditedPdf(ownerPassword: _pdfEdit.Session.OwnerPassword);
        return new PdfPagePaginator(WinPdfDocument.LoadForView(bytes, _pdfEdit.Session.Password), 200);
    }

    /// <summary>A paginator over a PDF's pages as bitmaps (print at the full dpi; the preview renders lazily at screen resolution).</summary>
    private sealed class PdfPagePaginator : DocumentPaginator, ILazyPagePaginator
    {
        private readonly WinPdfDocument _doc;
        private readonly double _dpi;
        private readonly Size[] _sizes; // read up front on the UI thread, so previews never touch the document for sizes
        private readonly object _gate = new(); // WinPdfDocument is used from one thread at a time
        private bool _disposed;

        public PdfPagePaginator(WinPdfDocument doc, double dpi)
        {
            _doc = doc;
            _dpi = dpi;
            _sizes = new Size[doc.PageCount];
            for (int i = 0; i < _sizes.Length; i++) _sizes[i] = doc.PageSize(i);
            PageSize = _sizes.Length > 0 ? _sizes[0] : new Size(816, 1056);
        }

        public Size SizeOf(int index) => _sizes[index];

        public BitmapSource RenderPreview(int index, double scale)
        {
            lock (_gate)
            {
                if (_disposed) return null;
                var size = _sizes[index];
                var bmp = _doc.Render(index, (int)Math.Round(size.Width * scale), (int)Math.Round(size.Height * scale), 96 * scale);
                bmp.Freeze();
                return bmp;
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                _doc.Dispose();
            }
        }

        public override DocumentPage GetPage(int pageNumber)
        {
            // WPF's ComputePageCount probes past the last page and expects Missing, not an exception
            if (pageNumber < 0 || pageNumber >= _sizes.Length) return DocumentPage.Missing;
            var size = _sizes[pageNumber];
            BitmapSource bmp;
            lock (_gate)
            {
                if (_disposed) return DocumentPage.Missing;
                bmp = _doc.Render(pageNumber, (int)Math.Round(size.Width * _dpi / 96), (int)Math.Round(size.Height * _dpi / 96), _dpi);
            }
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.DrawRectangle(Brushes.White, null, new Rect(size));
                dc.DrawImage(bmp, new Rect(size));
            }
            return new DocumentPage(visual, size, new Rect(size), new Rect(size));
        }

        public override bool IsPageCountValid => true;
        public override int PageCount => _sizes.Length;
        public override Size PageSize { get; set; }
        public override IDocumentPaginatorSource Source => null;
    }

    #endregion

    #region Ribbon (PDF tab) and keys

    private void PdfUndo()
    {
        if (PdfView.IsEditing) { PdfView.Editor.Undo(); return; }
        _pdfEdit?.Undo();
        UpdatePdfRibbon();
    }

    private void PdfRedo()
    {
        if (PdfView.IsEditing) { PdfView.Editor.Redo(); return; }
        _pdfEdit?.Redo();
        UpdatePdfRibbon();
    }

    private void PdfEditText_Click(object sender, RoutedEventArgs e)
    {
        PdfView.EndEdit(commit: true);
        PdfView.EditTextMode = PdfEditTextButton.IsChecked == true;
        if (!PdfView.EditTextMode) { PdfView.Select(-1); PdfView.AddTextMode = false; PdfAddTextButton.IsChecked = false; }
        PdfView.Refresh();
    }

    private void PdfAddText_Click(object sender, RoutedEventArgs e)
    {
        PdfView.EndEdit(commit: true);
        if (PdfAddTextButton.IsChecked == true && !PdfView.EditTextMode) { PdfEditTextButton.IsChecked = true; PdfView.EditTextMode = true; PdfView.Refresh(); }
        PdfView.AddTextMode = PdfAddTextButton.IsChecked == true;
        if (PdfView.AddTextMode) Flash("Click on the page where the text should go (Esc to cancel)");
        PdfView.Focus();
    }

    private void PdfDelete_Click(object sender, RoutedEventArgs e)
    {
        if (!PdfView.DeleteSelected()) Flash("Select a text block first (click it, then press Esc to stop editing).");
        PdfView.Focus();
    }

    // ---- Insert group: Picture, Shapes, Signature (MainWindow.Signature.cs); Shape group: fill, outline, weight ----

    /// <summary>True (and the owner password was asked, but not given) when the PDF is view-only by its permissions.</summary>
    private bool PdfEditBlocked() => _pdfEdit != null && !_pdfEdit.Session.CanModify && !UnlockPdfEditing();

    private void PdfInsertPicture_Click(object sender, RoutedEventArgs e)
    {
        if (PdfEditBlocked()) return;
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = "Insert Picture", Filter = "Pictures|*.png;*.jpg;*.jpeg;*.bmp;*.gif|All files|*.*" };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            if (PdfView.InsertPicture(File.ReadAllBytes(dlg.FileName)) >= 0) Flash("Picture inserted - drag it or its move handle to place it; drag a corner to resize it");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
        {
            Alert("Couldn't insert the picture.\n\n" + ex.Message, MessageBoxImage.Warning);
        }
        PdfView.Focus();
    }

    private static readonly (PdfShapeKind Kind, string Name, string Icon)[] PdfShapes =
    {
        (PdfShapeKind.Rectangle, "Rectangle", "M2,4 H18 V16 H2 Z"),
        (PdfShapeKind.RoundedRectangle, "Rounded Rectangle", "M6,4 H14 A4,4 0 0 1 18,8 V12 A4,4 0 0 1 14,16 H6 A4,4 0 0 1 2,12 V8 A4,4 0 0 1 6,4 Z"),
        (PdfShapeKind.Ellipse, "Oval", "M2,10 A8,6 0 1 1 18,10 A8,6 0 1 1 2,10 Z"),
        (PdfShapeKind.Line, "Line", "M2,17 L18,3"),
        (PdfShapeKind.Arrow, "Arrow", "M2,17 L15.5,5.2 M11,4 L18,3 L16.5,9.5"),
    };

    private void PdfInsertShape_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = (UIElement)sender, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var (kind, name, icon) in PdfShapes)
        {
            var item = new MenuItem
            {
                Header = name,
                Icon = new System.Windows.Shapes.Path { Data = Geometry.Parse(icon), StrokeThickness = 1.4, Width = 20, Height = 20, Stretch = Stretch.None }.Bind(System.Windows.Shapes.Shape.StrokeProperty, "IconLineBrush"),
            };
            var k = kind;
            item.Click += (_, _) => PdfStartShape(k);
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    /// <summary>Arms the PDF view's drawing tool with a shape (the next drag on a page draws it).</summary>
    public void PdfStartShape(PdfShapeKind kind)
    {
        if (_pdfEdit == null || PdfEditBlocked()) return;
        if (!PdfView.EditTextMode) { PdfEditTextButton.IsChecked = true; PdfView.EditTextMode = true; PdfView.Refresh(); }
        PdfAddTextButton.IsChecked = false;
        PdfView.BeginInsertShape(kind);
        Flash("Drag on the page to draw the shape; a click makes a standard size (Esc to cancel)");
    }

    private void PdfShapeFill_Click(object sender, RoutedEventArgs e) =>
        ColorPalette.Show((FrameworkElement)sender, ColorPalette.FontColors, "No Fill", c => PdfView.ApplyShapeStyle("Shape Fill", o => o with { Fill = c }));

    private void PdfShapeOutline_Click(object sender, RoutedEventArgs e) =>
        ColorPalette.Show((FrameworkElement)sender, ColorPalette.FontColors, "No Outline", c => PdfView.ApplyShapeStyle("Shape Outline", o => o with { Stroke = c }));

    private void PdfShapeWeight_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = (UIElement)sender, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        var current = (PdfView.SelectedShape ?? PdfView.NewShapeStyle).Thickness;
        foreach (var pt in new[] { 0.5, 1, 1.5, 2, 3, 4.5, 6 })
        {
            var weight = pt;
            var item = new MenuItem
            {
                Header = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Children =
                    {
                        new TextBlock { Text = $"{pt:0.#} pt", Width = 46 },
                        new Border { Width = 60, Height = Math.Max(1, pt * 96 / 72), VerticalAlignment = VerticalAlignment.Center }.Bind(Border.BackgroundProperty, "TextBrush"),
                    },
                },
                IsCheckable = true,
                IsChecked = Math.Abs(current - pt) < 0.01,
            };
            item.Click += (_, _) => PdfView.ApplyShapeStyle("Shape Weight", o => o with { Thickness = weight });
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private void PdfFind_Click(object sender, RoutedEventArgs e) => PdfView.ShowFind(false);
    private void PdfReplace_Click(object sender, RoutedEventArgs e) => PdfView.ShowFind(true);
    private void PdfConvert_Click(object sender, RoutedEventArgs e) => ConvertPdfModeToWord();

    private void PdfSetFont(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        name = name.Trim();
        PdfView.ApplyFormat("Font", s => s with { Family = name }, TextElement.FontFamilyProperty, _ => new FontFamily(name));
    }

    private void PdfSetSize(double pt)
    {
        if (!(pt >= 1 && pt <= 1638)) return;
        PdfView.ApplyFormat("Font Size", s => s with { Size = pt }, TextElement.FontSizeProperty, _ => pt * 96 / 72);
    }

    private void PdfFontBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingUi || PdfFontBox.SelectedItem is not string name) return;
        if (!PdfFontBox.IsDropDownOpen && !PdfFontBox.IsKeyboardFocusWithin) return;
        PdfSetFont(name);
    }

    private void PdfFontBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { PdfSetFont(PdfFontBox.Text); e.Handled = true; }
        else if (e.Key == Key.Escape) PdfView.Focus();
    }

    private void PdfSizeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingUi || PdfSizeBox.SelectedItem is not string s) return;
        if (!PdfSizeBox.IsDropDownOpen && !PdfSizeBox.IsKeyboardFocusWithin) return;
        if (double.TryParse(s, out var pt)) PdfSetSize(pt);
    }

    private void PdfSizeBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { if (double.TryParse(PdfSizeBox.Text, out var pt)) PdfSetSize(pt); e.Handled = true; }
        else if (e.Key == Key.Escape) PdfView.Focus();
    }

    private void PdfBold_Click(object sender, RoutedEventArgs e) => PdfToggleBold();
    private void PdfItalic_Click(object sender, RoutedEventArgs e) => PdfToggleItalic();

    private void PdfToggleBold()
    {
        var on = !PdfView.CurrentStyle.Bold;
        PdfView.ApplyFormat("Bold", s => s with { Bold = on }, TextElement.FontWeightProperty, _ => on ? FontWeights.Bold : FontWeights.Normal);
    }

    private void PdfToggleItalic()
    {
        var on = !PdfView.CurrentStyle.Italic;
        PdfView.ApplyFormat("Italic", s => s with { Italic = on }, TextElement.FontStyleProperty, _ => on ? FontStyles.Italic : FontStyles.Normal);
    }

    /// <summary>Font colour of the selected text / block (self-test and the palette).</summary>
    public void PdfSetColor(Color c) =>
        PdfView.ApplyFormat("Font Color", s => s with { Color = c }, TextElement.ForegroundProperty, _ => new SolidColorBrush(c));

    private void PdfColor_Click(object sender, RoutedEventArgs e) =>
        ColorPalette.Show((FrameworkElement)sender, ColorPalette.FontColors, "Automatic", color => PdfSetColor(color ?? Colors.Black));

    /// <summary>Keys in PDF mode (Window_PreviewKeyDown). True: handled here.</summary>
    private bool PdfModeKey(Key key, ModifierKeys mods)
    {
        bool inTextBox = Keyboard.FocusedElement is TextBox or ComboBox || Keyboard.FocusedElement is DependencyObject d && DocHelpers.FindAncestor<ComboBox>(d) != null;
        bool editing = PdfView.IsEditing && PdfView.Editor.IsKeyboardFocusWithin;
        if (mods == ModifierKeys.None && key == Key.Escape && !inTextBox) return PdfView.Escape();
        if (mods == ModifierKeys.None && key == Key.Delete && !editing && !inTextBox) return PdfView.DeleteSelected();
        if (mods == ModifierKeys.Control && !editing && !inTextBox)
        {
            switch (key)
            {
                case Key.Z: PdfUndo(); return true;
                case Key.Y: PdfRedo(); return true;
                case Key.B when PdfView.SelectedBlock >= 0: PdfToggleBold(); return true;
                case Key.I when PdfView.SelectedBlock >= 0: PdfToggleItalic(); return true;
            }
        }
        if (mods == ModifierKeys.Control && key == Key.F) { PdfView.ShowFind(false); return true; }
        if (mods == ModifierKeys.Control && key == Key.H) { PdfView.ShowFind(true); return true; }
        return false;
    }

    #endregion
}

/// <summary>User-facing texts about a PDF's permission flags (owner password needed). {0}: the file name.</summary>
internal static class PdfPermissionTexts
{
    public const string ConvertPrompt = "\"{0}\" has permissions that don't allow copying its content. Enter its owner password to convert it to an editable document:";
    public const string PrintPrompt = "\"{0}\" has permissions that don't allow printing. Enter its owner password to print it:";
    public const string EditPrompt = "\"{0}\" has permissions that don't allow changes. Enter its owner password to edit it:";
    public const string NotConverted = "Not converted: this PDF's permissions don't allow copying its content without its owner password.";
    public const string NoRendererNotConverted = "This PC can't show PDF pages, and this PDF's permissions don't allow converting it without its owner password.";
    public const string NotPrinted = "This PDF's permissions don't allow printing without its owner password.";
    public const string OpenedAsPdf = "Opened as PDF (view only where its permissions say so): converting it needs its owner password.";
    public const string ViewOnlyInfo = "View only: this PDF's permissions don't allow changes. You can read, zoom and search it; editing needs its owner password.";
    public const string UnlockButton = "Enter owner password to edit...";
    public const string Unlocked = "Owner password accepted - you can edit this PDF now";
    public const string Locked = "This PDF's permissions don't allow changes - use \"Enter owner password to edit\" in the message bar.";
    public const string CopyLocked = "This PDF's permissions don't allow copying its text - copying needs its owner password.";
}
