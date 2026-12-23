using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Printing;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Navigation;
using System.Windows.Threading;
using Microsoft.Win32;
using OpenPage.Dialogs;
using OpenPage.Document;

namespace OpenPage;

public partial class MainWindow : Window
{
    private PageSetup _page = new();
    private string _path;
    private IReadOnlyList<string> _unsupported = Array.Empty<string>();
    private IReadOnlyList<string> _preserved = Array.Empty<string>();
    private byte[] _sourcePackage; // original .docx bytes: saving edits a copy of this package (keeps headers, comments...)
    private DocumentReview _review = new(); // comments, notes, track changes (Review.cs)
    private DocumentSections _sections = DocumentSections.ForPage(new PageSetup()); // _sections.Final.Page is _page
    private bool _dirty;
    private bool _loading;
    private bool _updatingUi;
    private bool _forceClose;
    private double _zoom = 1.0;
    private Color _fontColor = Colors.Red;
    private Color? _highlightColor = Colors.Yellow;
    private Dictionary<DependencyProperty, object> _painterFormat;
    private FindReplaceWindow _findWindow;
    private readonly DispatcherTimer _statsTimer;
    private static readonly Regex WordRegex = new(@"\S+", RegexOptions.Compiled);

    public MainWindow()
    {
        InitializeComponent();

        _statsTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _statsTimer.Tick += (_, _) => { _statsTimer.Stop(); UpdateStats(); };

        InitFontBoxes();
        InitStyles(); // style gallery, Styles pane, multilevel lists (MainWindow.Styles.cs, MainWindow.Lists.cs)

        Editor.AddHandler(Hyperlink.RequestNavigateEvent, new RequestNavigateEventHandler(Hyperlink_RequestNavigate));
        AddHandler(PreviewDragOverEvent, new DragEventHandler(Window_PreviewDragOver), true);
        AddHandler(PreviewDropEvent, new DragEventHandler(Window_PreviewDrop), true);
        PreviewKeyDown += Window_PreviewKeyDown;
        InitReadMode(); // MainWindow.ReadMode.cs (its Closing handler must run before Window_Closing)
        Closing += Window_Closing;
        Loaded += (_, _) => Editor.Focus();

        // Ribbon tabs aren't focusable (so clicking them keeps the caret in the document), which means TabItem's own
        // click-to-select (it selects through keyboard focus) doesn't fire: select the clicked tab explicitly.
        Ribbon.AddHandler(PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler((_, e) =>
        {
            for (var d = e.OriginalSource as DependencyObject; d != null && d != Ribbon; d = VisualTreeHelper.GetParent(d))
            {
                if (d is not TabItem tab) continue;
                if (tab.IsEnabled && tab.Visibility == Visibility.Visible) Ribbon.SelectedItem = tab;
                e.Handled = true;
                return;
            }
        }), true);
        InitPages();
        InitEditingExtras();
        InitRulers();
        InitSections(); // MainWindow.Sections.cs
        InitRevisions(); // MainWindow.Revisions.cs
        InitHeaderFooter(); // MainWindow.HeaderFooter.cs
        InitComments(); // MainWindow.Comments.cs
        InitNotes(); // MainWindow.Notes.cs
        InitUndoRepair(); // MainWindow.UndoRepair.cs
        InitFields(); // MainWindow.Fields.cs
        InitSearch(); // MainWindow.Search.cs
        InitProofing(); // MainWindow.Proofing.cs
        InitTables(); // MainWindow.Tables.cs
        InitPictureLayout(); // MainWindow.PictureLayout.cs
        InitPdfEdit(); // Edit as PDF (MainWindow.PdfEdit.cs)
        NewDocument(force: true);
        InitSession();
    }

    #region Document lifecycle

    private string DisplayName => _path == null ? "Document1" : Path.GetFileNameWithoutExtension(_path);

    // Edit as PDF shows the file name with its extension ("report.pdf - OpenPage"), like a PDF viewer
    private void UpdateTitle() => Title = $"{(_pdfEdit != null && _path != null ? Path.GetFileName(_path) : DisplayName)}{(_dirty ? " •" : "")} - OpenPage";

    private void SetDocument(LoadedDocument loaded, string path)
    {
        LeavePdfMode(); // a PDF open with Edit as PDF (MainWindow.PdfEdit.cs)
        _pdfSource = loaded.FromPdf ? path : null; // converted from a PDF: Save goes to Save As (MainWindow.Pdf.cs)
        _pdfNotes = loaded.PdfNotes ?? Array.Empty<string>();
        _pdfStats = loaded.PdfStats;
        _sourcePackage = loaded.SourcePackage;
        _unsupported = loaded.Unsupported ?? Array.Empty<string>();
        _preserved = loaded.PreservedContent ?? Array.Empty<string>();
        _sections = loaded.Sections ?? DocumentSections.ForPage(loaded.Page);
        _review = loaded.Review ?? new DocumentReview();
        _sections.Final.Page = loaded.Page;
        _coreProps = CoreProperties.Read(loaded.SourcePackage); // File › Info properties (MainWindow.Backstage.cs)
        _openedWithPassword = false; // set by OpenFile for a decrypted .docx (MainWindow.Password.cs)
        _encryptedSource = _nextEncryptedSource; _nextEncryptedSource = false; // an encrypted PDF converted to a document stays "encrypted" (MainWindow.Session.cs)
        SetDocument(loaded.Doc, loaded.Page, path);
        ReadProtection(loaded.SourcePackage); // a protected .docx opens read-only until its password is entered (MainWindow.Password.cs)
        UpdateInfoBar();
        OnRevisionsDocumentReplaced(); // MainWindow.Revisions.cs
    }

    /// <summary>Message bar: a warning when saving will change something, otherwise a note about content kept but not editable.</summary>
    private void UpdateInfoBar()
    {
        var warn = _unsupported.Count > 0;
        if (warn)
            InfoText.Text = $"Saving over the original will change: {string.Join(", ", _unsupported)}. Everything else is kept" +
                            (_preserved.Count > 0 ? $", including {string.Join("; ", _preserved)} (not editable here)." : ".");
        else if (_preserved.Count > 0)
            InfoText.Text = $"This document has {string.Join("; ", _preserved)}. OpenPage keeps them exactly when you save, but can't edit them here.";
        else if (PdfInfoText() is string pdfInfo) InfoText.Text = pdfInfo; // MainWindow.Pdf.cs
        if (PasswordInfoText() is string passwordInfo) // a .docx opened with its password (MainWindow.Password.cs)
            InfoText.Text = warn || _preserved.Count > 0 || _pdfSource != null ? passwordInfo + " " + InfoText.Text : passwordInfo;
        // Theme colors (Themes/Light.xaml, Dark.xaml): they follow a theme switch.
        InfoBar.SetResourceReference(Border.BackgroundProperty, warn ? "InfoBarWarnBackground" : "InfoBarInfoBackground");
        InfoBar.SetResourceReference(Border.BorderBrushProperty, warn ? "InfoBarWarnBorder" : "InfoBarInfoBorder");
        InfoIcon.Text = warn ? "\uE7BA" : "\uE946";
        InfoIcon.SetResourceReference(TextBlock.ForegroundProperty, warn ? "InfoBarWarnIcon" : "InfoBarInfoIcon");
        SaveCopyButton.Visibility = warn ? Visibility.Visible : Visibility.Collapsed;
        InfoBar.Visibility = warn || _preserved.Count > 0 || _pdfSource != null || _pdfEdit != null || _openedWithPassword || IsEditLocked ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetDocument(FlowDocument doc, PageSetup page, string path)
    {
        if (IsEditingHeaderFooter) EndHeaderFooterEdit(restoreCaret: false);
        _loading = true;
        EmbeddedRepair.Clear(); // prototypes of the previous document (MainWindow.UndoRepair.cs)
        PrepareFloatingPictures(doc, page); // pictures take their wrap/position layouts (MainWindow.PictureLayout.cs)
        TableOps.EnsureParagraphsAfterTables(doc); // Word always has a paragraph after a table (MainWindow.TableMove.cs)
        EmbeddedRepair.Stamp(doc); // before the editor owns it: no undo unit
        Editor.Document = doc;
        doc.PagePadding = new Thickness(0); // RichTextBox imposes 5px side padding on assignment
        _page = page;
        _path = path;
        ApplyPageSetup();
        DecorateHyperlinks(doc);
        Editor.CaretPosition = doc.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
        _dirty = false;
        _loading = false;
        UpdateTitle();
        UpdateToolbar();
        UpdateStats();
        DocScroller.ScrollToTop();
        OnDocumentReplaced();
        OnPagesDocumentReplaced();
        OnTablesDocumentReplaced(); // MainWindow.Tables.cs
        OnStylesDocumentReplaced(); // MainWindow.Styles.cs
        Editor.Focus();
    }

    private void NewDocument(bool force = false)
    {
        if (!force && !ConfirmDiscard()) return;
        var doc = NewBlankDocument(); // default font from File › Options (MainWindow.Backstage.cs)
        SetDocument(new LoadedDocument(doc, new PageSetup(), Array.Empty<string>()), null);
    }

    public void OpenFile(string path)
    {
        try
        {
            if (IsPdf(path)) { OpenPdf(path); return; } // converted to an editable document (MainWindow.Pdf.cs)
            Mouse.OverrideCursor = Cursors.Wait;
            var encrypted = false;
            var loaded = Path.GetExtension(path).ToLowerInvariant() is ".docx" or ".docm" or ".dotx"
                ? LoadDocxAskingPassword(path, out encrypted) // a password-protected .docx asks for its password (MainWindow.Password.cs)
                : FileFormats.Load(path);
            if (loaded == null) return; // password prompt cancelled
            SetDocument(loaded, path);
            if (encrypted)
            {
                _openedWithPassword = true;
                UpdateInfoBar();
            }
            RememberRecent(path);
            Flash(encrypted ? $"Opened {Path.GetFileName(path)} with its password" : $"Opened {Path.GetFileName(path)}");
        }
        catch (Exception ex)
        {
            Alert($"Couldn't open \"{Path.GetFileName(path)}\".\n\n{ex.Message}", MessageBoxImage.Warning);
        }
        finally
        {
            Mouse.OverrideCursor = null;
        }
    }

    private void OpenWithDialog()
    {
        if (!ConfirmDiscard()) return;
        var dlg = new OpenFileDialog { Filter = FileFormats.OpenFilter, Title = "Open" };
        if (_path == null) dlg.InitialDirectory = DefaultDocumentsFolder(); // File › Options › Save (MainWindow.Backstage.cs)
        if (dlg.ShowDialog(this) == true) OpenFile(dlg.FileName);
    }

    private bool Save()
    {
        if (_pdfEdit != null && _path != null) return SavePdfEdits(_path, copy: false); // Edit as PDF: writes the PDF (MainWindow.PdfEdit.cs)
        if (_path == null || !FileFormats.CanSave(_path)) return SaveAs();
        return SaveTo(_path);
    }

    private bool SaveAs()
    {
        var dlg = new SaveFileDialog
        {
            Filter = FileFormats.SaveFilter,
            Title = "Save As",
            FileName = DisplayName,
            DefaultExt = ".docx",
            AddExtension = true,
        };
        if (_path != null)
        {
            dlg.InitialDirectory = Path.GetDirectoryName(_path);
            // a document from a PDF (or another type Save can't write) offers Word Document first
            dlg.FilterIndex = FileFormats.CanSave(_path) ? FileFormats.SaveFilterIndex(Path.GetExtension(_path)) : 1;
        }
        else ApplySaveDefaults(dlg); // default folder and format (MainWindow.Backstage.cs)
        if (_pdfEdit != null) { dlg.Filter = PdfModeSaveFilter; dlg.FilterIndex = 1; dlg.DefaultExt = ".pdf"; }
        if (dlg.ShowDialog(this) != true) return false;
        return SaveTo(dlg.FileName);
    }

    /// <param name="removePassword">Save without the password / editing restrictions (File › Info › Remove Password, Save As
    /// "Remove password"; MainWindow.Password.cs). A .docx opened with its password is always saved without it.</param>
    private bool SaveTo(string path, bool removePassword = false)
    {
        if (_pdfEdit != null) return SaveFromPdfMode(path, removePassword); // Edit as PDF: .pdf = a copy, other types convert (MainWindow.PdfEdit.cs)
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".pdf") return SavePdfCopy(path); // Save As › PDF (MainWindow.Pdf.cs)
        // a protected .docx that is still locked: only a .docx copy (with its protection) or Remove Password with the password
        if (IsEditLocked && ext != ".docx")
        {
            Inform("This document is protected. Enter the password to edit it before saving it in another format.");
            return false;
        }
        if (IsEditLocked && !removePassword) return SaveLockedCopy(path);
        if (ext == ".txt" && HasFormatting() &&
            MessageBox.Show(this, "Saving as plain text will lose all formatting, pictures and tables. Continue?",
                "OpenPage", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return false;
        if (_unsupported.Count > 0 && _path != null && string.Equals(Path.GetFullPath(path), Path.GetFullPath(_path), StringComparison.OrdinalIgnoreCase))
        {
            var answer = MessageBox.Show(this,
                $"Saving over \"{Path.GetFileName(path)}\" will permanently remove:\n\n  • {string.Join("\n  • ", _unsupported)}\n\n" +
                "Yes: save anyway\nNo: save a copy under a new name instead\nCancel: don't save",
                "OpenPage", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning);
            if (answer == MessageBoxResult.No) return SaveAs();
            if (answer != MessageBoxResult.Yes) return false;
        }
        try
        {
            Mouse.OverrideCursor = Cursors.Wait;
            RepairEmbeddedNow(); // MainWindow.UndoRepair.cs
            EmbeddedRepair.ResetSkipped();
            // Remove password: the editing restrictions leave the kept package (and so this and later saves), only after their
            // password was verified (MainWindow.Password.cs); cancelled or impossible: nothing is saved
            var package = _sourcePackage;
            if (removePassword && _editRestricted && ext == ".docx")
            {
                Mouse.OverrideCursor = null;
                package = PackageWithoutProtection();
                if (package == null) return false;
                Mouse.OverrideCursor = Cursors.Wait;
            }
            using (ext != ".docx" ? SuspendAllPageLayout() : null) // .rtf/.txt serialize effective values
                FileFormats.Save(Editor.Document, _page, path, package, _sections, _review, CorePropertiesFinisher()); // one atomic write
            var withoutPassword = _openedWithPassword || package != _sourcePackage;
            if (package != _sourcePackage) { _sourcePackage = package; ReadProtection(package); }
            _openedWithPassword = false; // the saved file has no password
            _path = path;
            _dirty = false;
            _unsupported = Array.Empty<string>();
            _pdfSource = null; // a converted PDF is now a normal document of the saved type
            _pdfNotes = Array.Empty<string>();
            UpdateInfoBar();
            OnSaved(path);
            UpdateTitle();
            Flash(withoutPassword ? $"Saved {Path.GetFileName(path)} without password" : $"Saved {Path.GetFileName(path)}");
            WarnSkippedEmbedded(); // MainWindow.UndoRepair.cs
            return true;
        }
        catch (Exception ex)
        {
            Services.Log.Error("Save failed", ex);
            Alert($"Couldn't save the file.\n\n{ex.Message}", MessageBoxImage.Error);
            return false;
        }
        finally
        {
            Mouse.OverrideCursor = null;
        }
    }

    private bool HasFormatting() => Editor.Document.Blocks.Any(b => b is not Paragraph) || DocHelpers.ImagesIn(new TextRange(Editor.Document.ContentStart, Editor.Document.ContentEnd)).Any();

    private bool ConfirmDiscard()
    {
        if (_pdfEdit != null) PdfView.EndEdit(commit: true); // text being typed in a PDF counts as a change (MainWindow.PdfEdit.cs)
        if (!_dirty) return true;
        var result = MessageBox.Show(this, $"Do you want to save changes to \"{DisplayName}\"?", "OpenPage",
            MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        return result switch
        {
            MessageBoxResult.Yes => Save(),
            MessageBoxResult.No => true,
            _ => false,
        };
    }

    private void Window_Closing(object sender, CancelEventArgs e)
    {
        if (_pdfConverting || _pdfBusy) e.Cancel = true; // a PDF is being converted / written (MainWindow.Pdf.cs, MainWindow.PdfEdit.cs)
        else if (!_forceClose && !ConfirmDiscard()) e.Cancel = true;
        else
        {
            _findWindow?.Close();
            EndSession();
        }
    }

    public void ForceClose()
    {
        _forceClose = true;
        Close();
    }

    public void ScrollDocument(double offset) => DocScroller.ScrollToVerticalOffset(offset);

    public string Diagnostics()
    {
        var doc = Editor.Document;
        var r = doc.ContentStart.GetInsertionPosition(LogicalDirection.Forward).GetCharacterRect(LogicalDirection.Forward);
        return $"EditorWidth={Editor.ActualWidth} Padding={Editor.Padding} PagePadding={doc.PagePadding} PageWidth={doc.PageWidth} " +
               $"ContentWidth={_page.ContentWidth} FirstCharLeft={r.Left} ColumnWidth={doc.ColumnWidth}";
    }

    public void SelectRibbonTab(string header)
    {
        if (SelectHeaderFooterTab(header)) return; // contextual tab: enters header/footer editing (MainWindow.HeaderFooter.cs)
        if (SelectTableTab(header)) return; // table contextual tabs: caret into the first table (MainWindow.Tables.cs)
        if (SelectPictureTab(header)) return; // Picture Format: selects the first picture (MainWindow.PictureLayout.cs)
        if (SelectShapeTab(header)) return; // Shape Format: selects the first shape (MainWindow.Shapes.cs)
        foreach (TabItem tab in Ribbon.Items)
            if (string.Equals(tab.Header as string, header, StringComparison.OrdinalIgnoreCase)) Ribbon.SelectedItem = tab;
    }

    private void Alert(string message, MessageBoxImage icon)
    {
        if (App.TestMode) throw new InvalidOperationException(message);
        MessageBox.Show(this, message, "OpenPage", MessageBoxButton.OK, icon);
    }

    private void Flash(string message)
    {
        MessageStatus.Text = message;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        timer.Tick += (_, _) => { timer.Stop(); if (MessageStatus.Text == message) MessageStatus.Text = ""; };
        timer.Start();
    }

    #endregion

    #region Page setup & zoom

    private void ApplyPageSetup()
    {
        Editor.Width = _page.Width;
        Editor.MinHeight = _page.Height;
        Editor.Padding = _page.Margins;
        _statsTimer.Start();
        UpdateRulers();
        OnPageSetupChanged();
    }

    private void SetPage(Action<PageSetup> change)
    {
        change(_page);
        ApplyPageSetup();
        MarkDirty();
        ActiveEditor.Focus();
    }

    private void SetZoom(double zoom)
    {
        _zoom = Math.Clamp(zoom, 0.25, 3.0);
        ZoomTransform.ScaleX = ZoomTransform.ScaleY = _zoom;
        _updatingUi = true;
        ZoomSlider.Value = _zoom * 100;
        _updatingUi = false;
        ZoomText.Text = $"{Math.Round(_zoom * 100)}%";
        if (_pdfEdit != null) PdfView.Zoom = _zoom; // MainWindow.PdfEdit.cs
    }

    private void ZoomIn_Click(object sender, RoutedEventArgs e) => SetZoom(Math.Round(_zoom * 10 + 1) / 10);
    private void ZoomOut_Click(object sender, RoutedEventArgs e) => SetZoom(Math.Round(_zoom * 10 - 1) / 10);
    private void Zoom100_Click(object sender, RoutedEventArgs e) => SetZoom(1);
    private void PageWidth_Click(object sender, RoutedEventArgs e) =>
        SetZoom(_pdfEdit != null ? (PdfView.ActualWidth - 70) / Math.Max(1, _page.Width) : (DocScroller.ViewportWidth - 48) / (_page.Width + 2));

    private void ZoomSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_updatingUi && IsLoaded) SetZoom(e.NewValue / 100);
    }

    private void DocScroller_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        SetZoom(_zoom + (e.Delta > 0 ? 0.1 : -0.1));
        e.Handled = true;
    }

    private void PageBorder_MouseDown(object sender, MouseButtonEventArgs e)
    {
        // Clicking below the last page's text moves the caret to the end, like Word (margins and gaps: PageFront).
        if (e.OriginalSource == PageBorder && !IsEditingHeaderFooter)
        {
            EnsureParagraphAtDocumentEnd(); // a table ending the document gets the paragraph to type into (MainWindow.TableMove.cs)
            Editor.CaretPosition = Editor.Document.ContentEnd;
            Editor.Focus();
        }
    }

    private void Margins_Click(object sender, RoutedEventArgs e)
    {
        ShowMenu((FrameworkElement)sender,
            ("Normal  (1\" all sides)", () => SetPage(p => p.Margins = new Thickness(96))),
            ("Narrow  (0.5\" all sides)", () => SetPage(p => p.Margins = new Thickness(48))),
            ("Moderate  (1\" top/bottom, 0.75\" sides)", () => SetPage(p => p.Margins = new Thickness(72, 96, 72, 96))),
            ("Wide  (1\" top/bottom, 2\" sides)", () => SetPage(p => p.Margins = new Thickness(192, 96, 192, 96))));
    }

    private void Orientation_Click(object sender, RoutedEventArgs e)
    {
        void Orient(bool landscape) => SetPage(p =>
        {
            if (p.IsLandscape == landscape) return;
            (p.Width, p.Height) = (p.Height, p.Width);
        });
        ShowMenu((FrameworkElement)sender, ("Portrait", () => Orient(false)), ("Landscape", () => Orient(true)));
    }

    private void PageSize_Click(object sender, RoutedEventArgs e)
    {
        void Size(double wIn, double hIn) => SetPage(p =>
        {
            double w = wIn * 96, h = hIn * 96;
            if (p.IsLandscape) (w, h) = (h, w);
            p.Width = w;
            p.Height = h;
        });
        ShowMenu((FrameworkElement)sender,
            ("Letter  (8.5\" × 11\")", () => Size(8.5, 11)),
            ("Legal  (8.5\" × 14\")", () => Size(8.5, 14)),
            ("A4  (21 cm × 29.7 cm)", () => Size(8.27, 11.69)),
            ("A5  (14.8 cm × 21 cm)", () => Size(5.83, 8.27)),
            ("Executive  (7.25\" × 10.5\")", () => Size(7.25, 10.5)));
    }

    #endregion

    #region Editor events & toolbar state

    private void MarkDirty()
    {
        if (_loading) return;
        if (!_dirty)
        {
            _dirty = true;
            UpdateTitle();
        }
    }

    private void Editor_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_applyingPads) return; // the page view's layout padding, not an edit
        SchedulePagination();
        MarkDirty();
        if (!_loading) _changedSinceAutosave = true;
        _searchAdorner?.SetRanges(null); // match positions are stale after an edit
        _statsTimer.Stop();
        _statsTimer.Start();
    }

    private void Editor_SelectionChanged(object sender, RoutedEventArgs e)
    {
        UpdateToolbar();
        EnsureCaretVisible();
        UpdatePageStatus();
        UpdateRulers();
        UpdateTableTabs(); // Table Design / Table Layout contextual tabs (MainWindow.Tables.cs)
        UpdatePictureTab(); // Picture Format contextual tab, frame and handles (MainWindow.PictureLayout.cs)
    }

    private void Editor_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_painterFormat == null) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (_painterFormat == null || ActiveEditor.Selection.IsEmpty) return;
            Formatting.PasteFormat(ActiveEditor, _painterFormat);
            _painterFormat = null;
            FormatPainterButton.IsChecked = false;
            ActiveEditor.Cursor = null;
        });
    }

    private void EnsureCaretVisible()
    {
        if (!ActiveEditor.IsKeyboardFocusWithin || !IsLoaded) return;
        var rect = ActiveEditor.CaretPosition.GetCharacterRect(LogicalDirection.Forward);
        if (rect.IsEmpty || double.IsInfinity(rect.Top)) return;
        var top = ActiveEditor.TranslatePoint(rect.TopLeft, DocScroller).Y;
        var bottom = ActiveEditor.TranslatePoint(rect.BottomLeft, DocScroller).Y;
        if (top < 0) DocScroller.ScrollToVerticalOffset(DocScroller.VerticalOffset + top - 20);
        else if (bottom > DocScroller.ViewportHeight) DocScroller.ScrollToVerticalOffset(DocScroller.VerticalOffset + bottom - DocScroller.ViewportHeight + 20);
    }

    private void UpdateToolbar()
    {
        if (ActiveEditor.Document == null) return;
        _updatingUi = true;
        try
        {
            var weight = Formatting.Get(ActiveEditor, TextElement.FontWeightProperty);
            BoldButton.IsChecked = weight is FontWeight w && w.ToOpenTypeWeight() >= 600;
            ItalicButton.IsChecked = Formatting.Get(ActiveEditor, TextElement.FontStyleProperty) is FontStyle s && s != FontStyles.Normal;
            UnderlineButton.IsChecked = Formatting.HasDecoration(ActiveEditor, TextDecorationLocation.Underline);
            StrikeButton.IsChecked = Formatting.HasDecoration(ActiveEditor, TextDecorationLocation.Strikethrough);
            var baseline = Formatting.Get(ActiveEditor, Inline.BaselineAlignmentProperty);
            SuperscriptButton.IsChecked = baseline is Formatting.Superscript;
            SubscriptButton.IsChecked = baseline is BaselineAlignment.Subscript;

            var align = Formatting.Get(ActiveEditor, Paragraph.TextAlignmentProperty);
            AlignLeftButton.IsChecked = align is TextAlignment.Left;
            AlignCenterButton.IsChecked = align is TextAlignment.Center;
            AlignRightButton.IsChecked = align is TextAlignment.Right;
            JustifyButton.IsChecked = align is TextAlignment.Justify;

            var list = DocHelpers.FindAncestor<List>(ActiveEditor.Selection.Start.Paragraph);
            BulletsButton.IsChecked = list != null && Formatting.IsBullet(list.MarkerStyle);
            NumberingButton.IsChecked = list != null && !Formatting.IsBullet(list.MarkerStyle);

            if (!FontFamilyBox.IsKeyboardFocusWithin)
                FontFamilyBox.Text = Formatting.Get(ActiveEditor, TextElement.FontFamilyProperty) is FontFamily ff ? ff.Source.Split(',')[0] : "";
            if (!FontSizeBox.IsKeyboardFocusWithin)
                FontSizeBox.Text = Formatting.Get(ActiveEditor, TextElement.FontSizeProperty) is double px ? (Math.Round(Units.PxToPt(px) * 2) / 2).ToString("0.#") : "";

            UpdateStylesUi(); // current style in the gallery and Styles pane (MainWindow.Styles.cs)
        }
        finally
        {
            _updatingUi = false;
        }
    }

    private void UpdateStats()
    {
        var stats = BodyStatistics(); // Word's rules, tracked deletions excluded (MainWindow.Proofing.cs)
        var words = stats.Words;
        var chars = stats.CharactersWithSpaces;
        WordStatus.Text = words == 1 ? "1 word" : $"{words:N0} words";
        CharStatus.Text = $"{chars:N0} characters";
        UpdatePageStatus();
        if (NavPane.Visibility == Visibility.Visible) RefreshNavigation();
        OnStatsUpdated(); // proofing indicator, Pages tab (MainWindow.Proofing.cs)
    }

    private void UpdatePageStatus()
    {
        if (_pdfEdit != null) { PageStatus.Text = $"Page {PdfView.CurrentPage + 1} of {_pdfEdit.PageCount}"; return; } // the page in the middle of the PDF view
        // Real pages from the page view (MainWindow.Pages.cs); the current page is the caret's.
        var total = Math.Max(1, _pages.Count);
        var current = Math.Clamp(CaretPageIndex() + 1, 1, total);
        PageStatus.Text = $"Page {current} of {total}";
    }

    private static void DecorateHyperlinks(FlowDocument doc)
    {
        foreach (var p in DocHelpers.AllParagraphs(doc.Blocks))
            foreach (var h in p.Inlines.OfType<Hyperlink>())
                h.ToolTip = $"{h.NavigateUri}\nCtrl+Click to follow link";
    }

    private void Hyperlink_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        e.Handled = true;
        if (Keyboard.Modifiers != ModifierKeys.Control || e.Uri == null) return;
        if (!e.Uri.IsAbsoluteUri)
        {
            if (e.Uri.OriginalString.StartsWith('#')) GoToBookmark(e.Uri.OriginalString[1..]);
            return;
        }
        if (!SafeLinks.IsAllowed(e.Uri)) { Flash("Only web (http, https) and e-mail (mailto) links can be opened."); return; } // Document/SafeLinks.cs
        try { Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception ex) { Flash("Couldn't open link: " + ex.Message); }
    }

    #endregion

    #region Keyboard & drag-drop

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_pdfConverting || _pdfBusy) { e.Handled = true; return; } // input waits for the PDF conversion (MainWindow.Pdf.cs)
        if (ReadModeKey(e)) { e.Handled = true; return; } // F11 and the Read Mode keys (MainWindow.ReadMode.cs)
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var mods = Keyboard.Modifiers;
        bool ctrl = mods == ModifierKeys.Control, ctrlShift = mods == (ModifierKeys.Control | ModifierKeys.Shift);
        bool ctrlAlt = mods == (ModifierKeys.Control | ModifierKeys.Alt);
        Action action = null;
        if (BackstageKey(key, mods) is bool backstage) { e.Handled = backstage; return; } // File backstage (MainWindow.Backstage.cs)
        if (_pdfEdit != null) // Edit as PDF: its own keys; of the Word shortcuts only the file ones apply (MainWindow.PdfEdit.cs)
        {
            if (PdfModeKey(key, mods)) { e.Handled = true; return; }
            bool fileKey = ctrl && key is Key.N or Key.O or Key.S or Key.P || ctrlShift && key == Key.S || mods == ModifierKeys.None && key is Key.F12 or Key.F1;
            if (!fileKey) return;
        }

        if (ctrl)
        {
            action = key switch
            {
                Key.N => () => NewDocument(),
                Key.O => OpenWithDialog,
                Key.S => () => Save(),
                Key.P => () => ShowBackstage("Print"), // like Word: File › Print (MainWindow.Backstage.cs)
                Key.F => ShowNavigationSearch, // MainWindow.Search.cs
                Key.H => () => ShowFind(true),
                Key.K => InsertLink,
                Key.G => () => ShowFindReplace(FindTab.GoTo),
                Key.D => ShowFontDialog,
                Key.Enter => InsertPageBreak,
                Key.Space => () => Formatting.ClearFormatting(ActiveEditor),
                Key.OemPlus => () => Formatting.ToggleScript(ActiveEditor, BaselineAlignment.Subscript),
                Key.OemCloseBrackets => () => StepSize(1),
                Key.OemOpenBrackets => () => StepSize(-1),
                Key.U => () => Formatting.ToggleDecoration(ActiveEditor, TextDecorationLocation.Underline),
                _ => null,
            };
        }
        else if (ctrlShift)
        {
            action = key switch
            {
                Key.S => () => SaveAs(),
                Key.Enter when Formatting.CurrentCell(ActiveEditor) != null => () => TableOps.SplitTable(ActiveEditor), // Word's Split Table
                Key.V => () => { if (ActiveEditor == Editor) PasteAsTextTracked(); else Formatting.PasteAsText(ActiveEditor); },
                Key.E => ToggleTrackChanges, // MainWindow.Revisions.cs
                Key.N => () => Formatting.ApplyStyle(ActiveEditor, DocStyles.Normal),
                Key.OemPlus => () => Formatting.ToggleScript(ActiveEditor, Formatting.Superscript),
                Key.OemPeriod => () => Formatting.StepFontSize(ActiveEditor, 1),
                Key.OemComma => () => Formatting.StepFontSize(ActiveEditor, -1),
                Key.X => () => Formatting.ToggleDecoration(ActiveEditor, TextDecorationLocation.Strikethrough),
                _ => null,
            };
        }
        else if (ctrlAlt)
        {
            action = key switch
            {
                Key.D1 or Key.NumPad1 => () => Formatting.ApplyStyle(ActiveEditor, DocStyles.Find("Heading1")),
                Key.D2 or Key.NumPad2 => () => Formatting.ApplyStyle(ActiveEditor, DocStyles.Find("Heading2")),
                Key.D3 or Key.NumPad3 => () => Formatting.ApplyStyle(ActiveEditor, DocStyles.Find("Heading3")),
                _ => null,
            };
        }
        else if (mods == ModifierKeys.None && key == Key.F12) action = () => SaveAs();
        else if (mods == ModifierKeys.None && key == Key.F1) action = OpenUserGuide; // MainWindow.Help.cs (Phase 6)
        else if (mods == (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift) && key == Key.S) action = ToggleStylesPane; // MainWindow.Styles.cs
        else if (key == Key.Tab && (mods == ModifierKeys.None || mods == ModifierKeys.Shift) && ListTabApplies()) // MainWindow.Lists.cs
            action = () => ChangeListLevel(mods == ModifierKeys.Shift ? -1 : 1);
        else if (mods == (ModifierKeys.Alt | ModifierKeys.Shift) && key is Key.Left or Key.Right && ActiveEditor.IsKeyboardFocusWithin
                 && ListOps.ListOf(CaretParagraph) != null) // Word's Promote/Demote: list level anywhere, also in table cells
            action = () => ChangeListLevel(key == Key.Left ? -1 : 1);
        else if (key == Key.Tab && mods == ModifierKeys.Control && ActiveEditor.IsKeyboardFocusWithin && Formatting.CurrentCell(ActiveEditor) != null)
            action = () => { ActiveEditor.Selection.Text = "\t"; ActiveEditor.CaretPosition = ActiveEditor.Selection.End; }; // a tab character in a cell (Word)
        else if (mods == ModifierKeys.None && key == Key.Enter && ActiveEditor.IsKeyboardFocusWithin && TableToOpenAbove(ActiveEditor) is Table openAbove)
            action = () => TableOps.InsertParagraphBefore(ActiveEditor, openAbove); // Enter at the start of a table that begins the document (MainWindow.TableMove.cs)
        else if (mods == ModifierKeys.None && key == Key.F7) action = ShowSpellingPane; // MainWindow.Proofing.cs
        else if (key == Key.Tab && ActiveEditor.IsKeyboardFocusWithin && Formatting.CurrentCell(ActiveEditor) is TableCell cell
                 && (mods == ModifierKeys.None || mods == ModifierKeys.Shift))
        {
            action = () => MoveToCell(cell, mods == ModifierKeys.Shift ? -1 : 1);
        }
        else if (key == Key.Escape && _painterFormat != null)
        {
            action = () => { _painterFormat = null; FormatPainterButton.IsChecked = false; ActiveEditor.Cursor = null; };
        }
        else if (key == Key.Escape && mods == ModifierKeys.None && IsEditingHeaderFooter)
        {
            action = () => EndHeaderFooterEdit(); // MainWindow.HeaderFooter.cs
        }

        // a protected .docx that is locked (MainWindow.Password.cs): only the file, find and view keys work
        if (IsEditLocked && (action != null || key is Key.F9) && !(ctrl && key is Key.N or Key.O or Key.S or Key.P or Key.F or Key.G
                || ctrlShift && key == Key.S || mods == ModifierKeys.None && key is Key.F12 or Key.F1))
        {
            e.Handled = true;
            RefuseWhileLocked();
            return;
        }
        if (action == null && HandleFieldKey(key, mods)) { e.Handled = true; return; } // F9 / Shift+F9 / Alt+F9 (MainWindow.Fields.cs)
        if (action != null)
        {
            e.Handled = true;
            action();
            UpdateToolbar();
        }
    }

    private void StepSize(double deltaPt)
    {
        var px = Formatting.Get(ActiveEditor, TextElement.FontSizeProperty) is double s ? s : Units.PtToPx(11);
        Formatting.SetFontSizePt(ActiveEditor, Math.Max(1, Math.Round(Units.PxToPt(px)) + deltaPt));
    }

    private void MoveToCell(TableCell cell, int direction)
    {
        if (DocHelpers.FindAncestor<Table>(cell) is not Table table) return;
        var cells = table.RowGroups.SelectMany(g => g.Rows).SelectMany(r => r.Cells).ToList();
        var index = cells.IndexOf(cell) + direction;
        if (index >= cells.Count)
        {
            Formatting.InsertRow(ActiveEditor, below: true);
            cells = table.RowGroups.SelectMany(g => g.Rows).SelectMany(r => r.Cells).ToList();
        }
        if (index < 0 || index >= cells.Count) return;
        var target = cells[index];
        ActiveEditor.Selection.Select(target.ContentStart.GetInsertionPosition(LogicalDirection.Forward),
                                target.ContentEnd.GetInsertionPosition(LogicalDirection.Backward));
    }

    private static string DroppedFile(DragEventArgs e) =>
        e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length == 1 ? files[0] : null;

    private static bool IsDocumentFile(string path) =>
        path != null && Path.GetExtension(path).ToLowerInvariant() is ".docx" or ".docm" or ".dotx" or ".rtf" or ".txt" or ".doc" or ".pdf";

    private static bool IsImageFile(string path) =>
        path != null && Path.GetExtension(path).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".tif" or ".tiff";

    private void Window_PreviewDragOver(object sender, DragEventArgs e)
    {
        var file = DroppedFile(e);
        if (IsDocumentFile(file) || IsImageFile(file))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    /// <summary>A PDF is being converted / written / checked (a wait frame of MainWindow.Pdf.cs / MainWindow.PdfEdit.cs runs):
    /// drops are ignored, they would open or insert into a document that is about to be replaced.</summary>
    internal bool DropBlocked => _pdfBusy || _pdfConverting;

    private void Window_PreviewDrop(object sender, DragEventArgs e)
    {
        if (DropBlocked) { e.Effects = DragDropEffects.None; e.Handled = true; return; }
        var file = DroppedFile(e);
        if (IsDocumentFile(file))
        {
            e.Handled = true;
            // after the drop returns: a PDF conversion runs a nested frame, which mustn't happen inside OLE drag and drop
            if (IsPdf(file)) Dispatcher.BeginInvoke(DispatcherPriority.Input, () => { if (!DropBlocked && ConfirmDiscard()) OpenFile(file); });
            else if (ConfirmDiscard()) OpenFile(file);
        }
        else if (IsImageFile(file))
        {
            e.Handled = true;
            InsertPictureFile(file);
        }
    }

    #endregion

    #region File menu, print, PDF

    private void FileButton_Click(object sender, RoutedEventArgs e) => ShowBackstage("Home"); // MainWindow.Backstage.cs

    private void Save_Click(object sender, RoutedEventArgs e) => Save();
    private void SaveCopy_Click(object sender, RoutedEventArgs e) => SaveAs();
    private void CloseInfoBar_Click(object sender, RoutedEventArgs e) => InfoBar.Visibility = Visibility.Collapsed;

    // same page breaks as the screen, with headers/footers; Edit as PDF: the edited PDF's pages (MainWindow.PdfEdit.cs)
    private DocumentPaginator CreatePaginator()
    {
        if (PaginatorFaultForTest?.Invoke() is Exception fault) throw fault; // self-test group savecrash (MainWindow.SaveCrashTest.cs)
        return _pdfEdit != null ? CreatePdfEditPaginator() : CreatePagedPaginator();
    }

    // Print, Print Preview and the PDF printer: any failure (the print dialog, the print system, building the pages) is an
    // error message, never an unhandled exception; cancelling a PDF printer's file prompt is silent.
    private void Print()
    {
        try
        {
            var dlg = new PrintDialog { UserPageRangeEnabled = false };
            if (dlg.ShowDialog() != true) return;
            var paginator = CreatePaginator();
            if (IsPdfPrinter(dlg.PrintQueue) && PrintToPdfFile(paginator) != PdfPrintResult.UsePrinter) return; // MainWindow.PrintPdf.cs
            dlg.PrintDocument(paginator, DisplayName);
        }
        catch (PrintingCanceledException) { }
        catch (Exception ex)
        {
            Services.Log.Error("Print failed", ex);
            Alert("Printing failed.\n\n" + ex.Message, MessageBoxImage.Error);
        }
    }

    /// <summary>Opens the built-in user guide (implemented in MainWindow.Help.cs; Phase 6).</summary>
    partial void OpenUserGuideCore();
    private void OpenUserGuide() => OpenUserGuideCore();

    private void ExportPdf()
    {
        if (ExportPdfDirect()) return; // writes the PDF itself, no printer (MainWindow.Export.cs); false = fall back below
        ExportPdfViaPrinter();
    }

    private void ExportPdfViaPrinter()
    {
        try
        {
            using var server = new LocalPrintServer();
            var queue = server.GetPrintQueues().FirstOrDefault(q => q.Name.Equals("Microsoft Print to PDF", StringComparison.OrdinalIgnoreCase));
            if (queue == null)
            {
                MessageBox.Show(this, "The \"Microsoft Print to PDF\" printer isn't installed.\nEnable it in Windows Features, or use File › Print with another PDF printer.",
                    "OpenPage", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var dlg = new PrintDialog { PrintQueue = queue };
            var ticket = queue.DefaultPrintTicket.Clone();
            ticket.PageMediaSize = new PageMediaSize(_page.IsLandscape ? _page.Height : _page.Width, _page.IsLandscape ? _page.Width : _page.Height);
            ticket.PageOrientation = _page.IsLandscape ? PageOrientation.Landscape : PageOrientation.Portrait;
            dlg.PrintTicket = ticket;
            Flash("Choose where to save the PDF...");
            dlg.PrintDocument(CreatePaginator(), DisplayName);
        }
        catch (PrintingCanceledException) { }
        catch (Exception ex)
        {
            Services.Log.Error("PDF export via the PDF printer failed", ex);
            Alert("PDF export failed.\n\n" + ex.Message, MessageBoxImage.Error);
        }
    }

    private void ShowPrintPreview()
    {
        PrintPreviewWindow preview;
        try { preview = new PrintPreviewWindow(CreatePaginator(), DisplayName) { Owner = this }; }
        catch (Exception ex)
        {
            Services.Log.Error("Print Preview failed", ex);
            Alert("Print Preview failed.\n\n" + ex.Message, MessageBoxImage.Error);
            return;
        }
        preview.PrintRequested += Print;
        preview.ShowDialog();
    }

    private void PrintPreview_Click(object sender, RoutedEventArgs e) => ShowPrintPreview();

    #endregion

    #region Home tab

    private void InitFontBoxes()
    {
        var factory = new FrameworkElementFactory(typeof(VirtualizingStackPanel));
        FontFamilyBox.ItemsPanel = new ItemsPanelTemplate(factory);
        var itemFactory = new FrameworkElementFactory(typeof(TextBlock));
        itemFactory.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding());
        itemFactory.SetBinding(TextBlock.FontFamilyProperty, new System.Windows.Data.Binding());
        itemFactory.SetValue(TextBlock.FontSizeProperty, 14.0);
        FontFamilyBox.ItemTemplate = new DataTemplate { VisualTree = itemFactory };
        FontFamilyBox.ItemsSource = Fonts.SystemFontFamilies.Select(f => f.Source).Distinct().OrderBy(n => n).ToList();
        FontSizeBox.ItemsSource = Formatting.FontSizes.Select(s => s.ToString("0.#")).ToList();
    }

    private void FontFamilyBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingUi || FontFamilyBox.SelectedItem is not string name) return;
        if (!FontFamilyBox.IsDropDownOpen && !FontFamilyBox.IsKeyboardFocusWithin) return;
        Formatting.Set(ActiveEditor, TextElement.FontFamilyProperty, new FontFamily(name));
    }

    private void FontFamilyBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && !string.IsNullOrWhiteSpace(FontFamilyBox.Text))
        {
            Formatting.Set(ActiveEditor, TextElement.FontFamilyProperty, new FontFamily(FontFamilyBox.Text.Trim()));
            e.Handled = true;
        }
        else if (e.Key == Key.Escape) ActiveEditor.Focus();
    }

    private void FontSizeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingUi || FontSizeBox.SelectedItem is not string s) return;
        if (!FontSizeBox.IsDropDownOpen && !FontSizeBox.IsKeyboardFocusWithin) return;
        if (double.TryParse(s, out var pt)) Formatting.SetFontSizePt(ActiveEditor, pt);
    }

    private void FontSizeBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            if (double.TryParse(FontSizeBox.Text, out var pt)) Formatting.SetFontSizePt(ActiveEditor, pt);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape) ActiveEditor.Focus();
    }

    private void GrowFont_Click(object sender, RoutedEventArgs e) => Formatting.StepFontSize(ActiveEditor, 1);
    private void ShrinkFont_Click(object sender, RoutedEventArgs e) => Formatting.StepFontSize(ActiveEditor, -1);
    private void ClearFormatting_Click(object sender, RoutedEventArgs e) => Formatting.ClearFormatting(ActiveEditor);

    private void Bold_Click(object sender, RoutedEventArgs e) { EditingCommands.ToggleBold.Execute(null, ActiveEditor); ActiveEditor.Focus(); UpdateToolbar(); }
    private void Italic_Click(object sender, RoutedEventArgs e) { EditingCommands.ToggleItalic.Execute(null, ActiveEditor); ActiveEditor.Focus(); UpdateToolbar(); }
    private void Underline_Click(object sender, RoutedEventArgs e) { Formatting.ToggleDecoration(ActiveEditor, TextDecorationLocation.Underline); UpdateToolbar(); }
    private void Strike_Click(object sender, RoutedEventArgs e) { Formatting.ToggleDecoration(ActiveEditor, TextDecorationLocation.Strikethrough); UpdateToolbar(); }
    private void Subscript_Click(object sender, RoutedEventArgs e) { Formatting.ToggleScript(ActiveEditor, BaselineAlignment.Subscript); UpdateToolbar(); }
    private void Superscript_Click(object sender, RoutedEventArgs e) { Formatting.ToggleScript(ActiveEditor, Formatting.Superscript); UpdateToolbar(); }

    private void FontColor_Click(object sender, RoutedEventArgs e) => Formatting.Set(ActiveEditor, TextElement.ForegroundProperty, new SolidColorBrush(_fontColor));

    private void FontColorMenu_Click(object sender, RoutedEventArgs e)
    {
        ColorPalette.Show((FrameworkElement)sender, ColorPalette.FontColors, "Automatic", color =>
        {
            _fontColor = color ?? Colors.Black;
            FontColorSwatch.Fill = new SolidColorBrush(_fontColor);
            FontColor_Click(null, null);
        });
    }

    private void Highlight_Click(object sender, RoutedEventArgs e) => Formatting.SetHighlight(ActiveEditor, _highlightColor);

    private void HighlightMenu_Click(object sender, RoutedEventArgs e)
    {
        ColorPalette.Show((FrameworkElement)sender, ColorPalette.HighlightColors, "No Color", color =>
        {
            _highlightColor = color;
            HighlightSwatch.Fill = color is Color c ? new SolidColorBrush(c) : Brushes.Transparent;
            Highlight_Click(null, null);
        });
    }

    private void FormatPainter_Click(object sender, RoutedEventArgs e)
    {
        if (FormatPainterButton.IsChecked == true)
        {
            _painterFormat = Formatting.CaptureFormat(ActiveEditor);
            ActiveEditor.Cursor = Cursors.Pen;
            Flash("Select text to apply the copied formatting (Esc to cancel)");
        }
        else
        {
            _painterFormat = null;
            ActiveEditor.Cursor = null;
        }
        ActiveEditor.Focus();
    }

    private void Bullets_Click(object sender, RoutedEventArgs e) => ToggleList(EditingCommands.ToggleBullets);
    private void Numbering_Click(object sender, RoutedEventArgs e) => ToggleList(EditingCommands.ToggleNumbering);

    private void ToggleList(RoutedUICommand command)
    {
        ActiveEditor.BeginChange();
        command.Execute(null, ActiveEditor);
        Formatting.NormalizeListSpacing(ActiveEditor);
        ActiveEditor.EndChange();
        ActiveEditor.Focus();
        UpdateToolbar();
    }

    private void BulletsMenu_Click(object sender, RoutedEventArgs e) => ShowMenu((FrameworkElement)sender,
        ("●  Filled circle", () => Formatting.SetListMarker(ActiveEditor, TextMarkerStyle.Disc)),
        ("○  Hollow circle", () => Formatting.SetListMarker(ActiveEditor, TextMarkerStyle.Circle)),
        ("■  Square", () => Formatting.SetListMarker(ActiveEditor, TextMarkerStyle.Square)));

    private void NumberingMenu_Click(object sender, RoutedEventArgs e) => ShowMenu((FrameworkElement)sender,
        ("1.  2.  3.", () => Formatting.SetListMarker(ActiveEditor, TextMarkerStyle.Decimal)),
        ("a.  b.  c.", () => Formatting.SetListMarker(ActiveEditor, TextMarkerStyle.LowerLatin)),
        ("A.  B.  C.", () => Formatting.SetListMarker(ActiveEditor, TextMarkerStyle.UpperLatin)),
        ("i.  ii.  iii.", () => Formatting.SetListMarker(ActiveEditor, TextMarkerStyle.LowerRoman)),
        ("I.  II.  III.", () => Formatting.SetListMarker(ActiveEditor, TextMarkerStyle.UpperRoman)));

    private void Align_Click(object sender, RoutedEventArgs e)
    {
        var command = ((FrameworkElement)sender).Tag switch
        {
            "Center" => EditingCommands.AlignCenter,
            "Right" => EditingCommands.AlignRight,
            "Justify" => EditingCommands.AlignJustify,
            _ => EditingCommands.AlignLeft,
        };
        command.Execute(null, ActiveEditor);
        ActiveEditor.Focus();
        UpdateToolbar();
    }

    private void LineSpacing_Click(object sender, RoutedEventArgs e) => ShowMenu((FrameworkElement)sender,
        ("1.0", () => Formatting.SetLineSpacing(ActiveEditor, 1.0)),
        ("1.15", () => Formatting.SetLineSpacing(ActiveEditor, 1.15)),
        ("1.5", () => Formatting.SetLineSpacing(ActiveEditor, 1.5)),
        ("2.0", () => Formatting.SetLineSpacing(ActiveEditor, 2.0)),
        ("2.5", () => Formatting.SetLineSpacing(ActiveEditor, 2.5)),
        ("3.0", () => Formatting.SetLineSpacing(ActiveEditor, 3.0)),
        (null, null),
        ("Remove space after paragraph", () => Formatting.SetSpaceAfter(ActiveEditor, 0)),
        ("Add space after paragraph", () => Formatting.SetSpaceAfter(ActiveEditor, 8)));

    private void Find_Click(object sender, RoutedEventArgs e) => ShowFind(false);
    private void Replace_Click(object sender, RoutedEventArgs e) => ShowFind(true);

    private void ShowFind(bool replace)
    {
        // Like Word: Find = navigation pane search, Replace = Find and Replace dialog (MainWindow.Search.cs).
        if (replace) ShowFindReplace(FindTab.Replace);
        else ShowNavigationSearch();
    }

    #endregion

    #region Insert tab

    private void PageBreak_Click(object sender, RoutedEventArgs e) => InsertPageBreak();

    private void InsertPageBreak()
    {
        if (IsEditingHeaderFooter) { Flash("Page breaks can't be inserted in a header or footer."); return; }
        Formatting.InsertPageBreak(Editor);
    }

    private void InsertTable_Click(object sender, RoutedEventArgs e) =>
        TableGridPicker.Show(InsertTableButton, (rows, cols) => Formatting.InsertTable(ActiveEditor, rows, cols, TextWidthOf(ActiveEditor)));

    private void InsertPicture_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Insert Picture",
            Filter = "Pictures|*.png;*.jpg;*.jpeg;*.gif;*.bmp;*.tif;*.tiff|All files|*.*",
        };
        if (dlg.ShowDialog(this) == true) InsertPictureFile(dlg.FileName);
    }

    private void InsertPictureFile(string path)
    {
        try
        {
            Formatting.InsertImage(ActiveEditor, File.ReadAllBytes(path), DocHelpers.ContentTypeFromExtension(path), _page.ContentWidth);
        }
        catch (Exception ex)
        {
            Alert("Couldn't insert the picture.\n\n" + ex.Message, MessageBoxImage.Warning);
        }
    }

    private void GrowPicture_Click(object sender, RoutedEventArgs e) => ResizePictures(1.1);
    private void ShrinkPicture_Click(object sender, RoutedEventArgs e) => ResizePictures(1 / 1.1);

    private void ResizePictures(double factor)
    {
        if (Formatting.ResizeImages(ActiveEditor, factor)) MarkDirty();
        else Flash("Select a picture first (click just after it and press Shift+Left).");
        ActiveEditor.Focus();
    }

    private void InsertLink_Click(object sender, RoutedEventArgs e) => InsertLink();

    private void InsertLink()
    {
        var existing = DocHelpers.FindAncestor<Hyperlink>(ActiveEditor.Selection.Start.Parent);
        var dlg = new LinkDialog(ActiveEditor.Selection.Text, existing?.NavigateUri?.ToString()) { Owner = this };
        if (dlg.ShowDialog() != true) return;
        if (existing != null)
        {
            existing.NavigateUri = dlg.Uri;
            existing.ToolTip = $"{dlg.Uri}\nCtrl+Click to follow link";
            return;
        }
        Formatting.InsertHyperlink(ActiveEditor, dlg.DisplayText, dlg.Uri);
        DecorateHyperlinks(ActiveEditor.Document);
    }

    private void InsertDate_Click(object sender, RoutedEventArgs e)
    {
        var now = DateTime.Now;
        var formats = new[] { "MMMM d, yyyy", "M/d/yyyy", "dddd, MMMM d, yyyy", "yyyy-MM-dd", "d MMMM yyyy", "h:mm tt", "M/d/yyyy h:mm tt" };
        ShowMenu((FrameworkElement)sender, formats.Select(f =>
        {
            var text = now.ToString(f);
            return (text, (Action)(() => Formatting.InsertText(ActiveEditor, text)));
        }).ToArray());
    }

    private void InsertSymbol_Click(object sender, RoutedEventArgs e) =>
        SymbolPicker.Show((FrameworkElement)sender, symbol => Formatting.InsertText(ActiveEditor, symbol));

    #endregion

    #region Layout tab

    private void SpaceAfterNone_Click(object sender, RoutedEventArgs e) => Formatting.SetSpaceAfter(ActiveEditor, 0);
    private void SpaceAfterNormal_Click(object sender, RoutedEventArgs e) => Formatting.SetSpaceAfter(ActiveEditor, 8);
    private void SpaceAfterLarge_Click(object sender, RoutedEventArgs e) => Formatting.SetSpaceAfter(ActiveEditor, 12);

    private void RowAbove_Click(object sender, RoutedEventArgs e) => Formatting.InsertRow(ActiveEditor, below: false);
    private void RowBelow_Click(object sender, RoutedEventArgs e) => Formatting.InsertRow(ActiveEditor, below: true);
    private void ColLeft_Click(object sender, RoutedEventArgs e) => Formatting.InsertColumn(ActiveEditor, right: false);
    private void ColRight_Click(object sender, RoutedEventArgs e) => Formatting.InsertColumn(ActiveEditor, right: true);
    private void DeleteRow_Click(object sender, RoutedEventArgs e) => Formatting.DeleteRow(ActiveEditor);
    private void DeleteColumn_Click(object sender, RoutedEventArgs e) => Formatting.DeleteColumn(ActiveEditor);
    private void DeleteTable_Click(object sender, RoutedEventArgs e) => Formatting.DeleteTable(ActiveEditor);

    #endregion

    #region View tab & navigation pane

    private void NavPane_Changed(object sender, RoutedEventArgs e)
    {
        var show = NavPaneCheck.IsChecked == true;
        NavPane.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        NavColumn.Width = show ? new GridLength(260) : new GridLength(0);
        if (show) RefreshNavigation();
    }

    private void CloseNavPane_Click(object sender, RoutedEventArgs e) => NavPaneCheck.IsChecked = false;

    private void SpellCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (Editor != null) Editor.SpellCheck.IsEnabled = SpellCheckBox.IsChecked == true;
    }

    private void RefreshNavigation()
    {
        _updatingUi = true;
        NavList.Items.Clear();
        foreach (var p in DocHelpers.AllParagraphs(Editor.Document.Blocks))
        {
            // Built-in styles first, then heading levels the reader resolved from the document's own styles.
            var style = DocStyles.Find(p.Tag as string);
            var level = style?.OutlineLevel ?? -1;
            if (level < 0) level = Ooxml.GetOutlineLevel(p);
            if (level < 0 && style?.Id != "Title") continue;
            var text = new TextRange(p.ContentStart, p.ContentEnd).Text.Trim();
            if (text.Length == 0) continue;
            level = Math.Max(0, level);
            NavList.Items.Add(new ListBoxItem
            {
                Content = new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis, FontWeight = level == 0 ? FontWeights.SemiBold : FontWeights.Normal },
                Padding = new Thickness(8 + level * 16, 5, 8, 5),
                Tag = p,
                ToolTip = text,
            });
        }
        NavEmptyText.Visibility = NavList.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _updatingUi = false;
    }

    private void NavList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingUi || NavList.SelectedItem is not ListBoxItem { Tag: Paragraph p }) return;
        Editor.Focus();
        Editor.CaretPosition = p.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
        ScrollIntoView(p.ContentStart, alwaysToTop: true);
    }

    private void ScrollIntoView(TextPointer pointer) => ScrollIntoView(pointer, false);

    private void ScrollIntoView(TextPointer pointer, bool alwaysToTop)
    {
        var rect = pointer.GetCharacterRect(LogicalDirection.Forward);
        if (rect.IsEmpty) return;
        var y = Editor.TranslatePoint(rect.TopLeft, DocScroller).Y;
        if (alwaysToTop || y < 0 || y > DocScroller.ViewportHeight - 40)
            DocScroller.ScrollToVerticalOffset(DocScroller.VerticalOffset + y - (alwaysToTop ? 30 : DocScroller.ViewportHeight / 3));
    }

    #endregion

    #region Helpers

    private void ShowMenu(FrameworkElement target, params (string Header, Action Action)[] items)
    {
        var menu = new ContextMenu { PlacementTarget = target, Placement = PlacementMode.Bottom };
        foreach (var (header, action) in items)
        {
            if (header == null) { menu.Items.Add(new Separator()); continue; }
            var item = new MenuItem { Header = header, Padding = new Thickness(4, 5, 4, 5) };
            item.Click += (_, _) => { action(); UpdateToolbar(); };
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    #endregion
}
