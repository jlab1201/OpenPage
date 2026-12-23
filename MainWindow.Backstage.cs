using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Printing;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using OpenPage.Controls;
using OpenPage.Dialogs;
using OpenPage.Document;

namespace OpenPage;

/*
 * File backstage view (Phase 6): the File button (and Alt+F) covers the window with BackstageView
 * (Controls/BackstageView.cs) whose pages are built here:
 *  - Home: greeting, Blank document + starter templates (Document/Templates.cs), pinned and recent documents
 *  - New: every template; Open: Recent / This PC folders / Browse; Info: core properties (Document/CoreProperties.cs,
 *    read on load, patched into docProps/core.xml after a .docx save), size, pages, words, dates, Inspect Document
 *    (comments, tracked changes, properties with Remove All); Save / Save As (name, format, folders, Browse);
 *    Print (printer, copies, page range, orientation, live preview: Controls/BackstagePrint.cs); Export (Create PDF →
 *    ExportPdf(), Change File Type); Close; Help (OpenUserGuide); About (version, runtime, data folder, notices);
 *    Options opens Dialogs/OptionsDialog.cs, applied by ApplyOptions.
 *  - Esc or ← returns to the document. Ctrl+P opens the Print page.
 * Hookups elsewhere: MainWindow.xaml (BackstageHost overlay), MainWindow.xaml.cs (File button, Ctrl+P, BackstageKey at
 * the top of Window_PreviewKeyDown, NewDocument → NewBlankDocument, SetDocument → _coreProps, SaveTo →
 * CorePropertiesFinisher, Save As / Open default folder and format), MainWindow.Session.cs (ApplySessionOptions), App.xaml.cs
 * (--backstage &lt;page&gt; screenshots).
 */
public partial class MainWindow
{
    private BackstageView _backstage;
    private CoreProperties _coreProps = new();
    private PrintPreviewPane _printPreview;
    private string _saveAsFolder;
    private CheckBox _saveAsRemovePassword; // Save As "Remove password" (MainWindow.Password.cs); null when the file has none
    /// <summary>The Save As page is showing with "Remove password" ticked.</summary>
    public bool SaveAsRemovesPassword => _saveAsRemovePassword?.IsChecked == true && BackstagePage == "SaveAs";
    private string _exportTab = "pdf";

    public bool IsBackstageOpen => BackstageHost.Visibility == Visibility.Visible;
    public string BackstagePage => IsBackstageOpen ? _backstage?.CurrentPage : null;

    #region Open / close / navigate

    private void ShowBackstage(string page = "Home")
    {
        if (_backstage == null)
        {
            _backstage = new BackstageView();
            _backstage.NavigateRequested += OnBackstageNavigate;
            BackstageHost.Content = _backstage;
        }
        if (_findWindow?.IsVisible == true) _findWindow.Hide();
        BackstageHost.Visibility = Visibility.Visible;
        ShowBackstagePage(page);
    }

    public void CloseBackstage()
    {
        if (!IsBackstageOpen) return;
        BackstageHost.Visibility = Visibility.Collapsed;
        _printPreview?.Release();
        _printPreview = null;
        if (_backstage != null) _backstage.SetPage(null, null); // drop page visuals
        ActiveEditor.Focus();
    }

    private void OnBackstageNavigate(string page)
    {
        switch (page)
        {
            case "Back": CloseBackstage(); break;
            case "Save":
                if (_path != null && (FileFormats.CanSave(_path) || _pdfEdit != null)) { if (Save()) CloseBackstage(); }
                else ShowBackstagePage("SaveAs");
                break;
            case "Close": CloseDocumentFromBackstage(); break;
            case "Help": CloseBackstage(); OpenUserGuide(); break;
            case "Options": ShowOptions(); break;
            default: ShowBackstagePage(page); break;
        }
    }

    /// <summary>Opens the backstage on a page (also used by --backstage screenshots and the self-test).</summary>
    public void ShowBackstagePage(string page)
    {
        if (!IsBackstageOpen) { ShowBackstage(page); return; }
        page = page switch
        {
            null or "" => "Home",
            _ => BackstageView.Items.Select(i => i.Page).Concat(BackstageView.BottomItems.Select(i => i.Page))
                     .FirstOrDefault(p => p != null && string.Equals(p, page.Replace(" ", ""), StringComparison.OrdinalIgnoreCase)) ?? "Home",
        };
        if (page is "Save" or "Close" or "Help" or "Options") { OnBackstageNavigate(page); return; }
        UIElement content = page switch
        {
            "New" => BuildNewPage(),
            "Open" => BuildOpenPage(),
            "Info" => BuildInfoPage(),
            "SaveAs" => BuildSaveAsPage(),
            "Print" => BuildPrintPage(),
            "Export" => BuildExportPage(),
            "About" => BuildAboutPage(),
            _ => BuildHomePage(),
        };
        _backstage.SetPage(page, content, scroll: page != "Print");
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (IsBackstageOpen && !_backstage.IsKeyboardFocusWithin) _backstage.NavItem(page)?.Focus();
        });
    }

    /// <summary>
    /// Keys while the backstage is open (or Alt+F to open it). null: not a backstage key (normal handling); true: handled;
    /// false: leave it to the focused control (text boxes on the pages) without the editor's shortcuts.
    /// </summary>
    private bool? BackstageKey(Key key, ModifierKeys mods)
    {
        if (!IsBackstageOpen)
        {
            if (mods == ModifierKeys.Alt && key == Key.F) { ShowBackstage("Home"); return true; }
            return null;
        }
        if (mods == ModifierKeys.None && key == Key.Escape)
        {
            if (Keyboard.FocusedElement is DependencyObject f && DocHelpers.FindAncestor<ComboBox>(f) is { IsDropDownOpen: true }) return false;
            CloseBackstage();
            return true;
        }
        if (mods == ModifierKeys.Alt && key == Key.F) { CloseBackstage(); return true; }
        if (mods == ModifierKeys.None && key == Key.F1) return null;
        if (mods == ModifierKeys.None && key == Key.F12) { CloseBackstage(); SaveAs(); return true; }
        if (mods == ModifierKeys.Control)
        {
            switch (key)
            {
                case Key.P: ShowBackstagePage("Print"); return true;
                case Key.O: ShowBackstagePage("Open"); return true;
                case Key.N: CloseBackstage(); NewDocument(); return true;
                case Key.S: OnBackstageNavigate("Save"); return true;
                case Key.A or Key.C or Key.V or Key.X or Key.Z or Key.Y: return false; // text boxes
            }
            return true;
        }
        if (mods != ModifierKeys.None && mods != ModifierKeys.Shift) return true;
        if (key is >= Key.F2 and <= Key.F24) return true;
        return false;
    }

    private void CloseDocumentFromBackstage()
    {
        if (!ConfirmDiscard()) return;
        NewDocument(force: true);
        CloseBackstage();
    }

    #endregion

    #region New documents and templates

    /// <summary>A new blank document with the default font from File › Options (NewDocument).</summary>
    private FlowDocument NewBlankDocument() => Templates.Blank(_settings.DefaultFont, _settings.DefaultFontSize);

    public bool CreateFromTemplate(DocTemplate t, bool confirm = true)
    {
        if (confirm && !ConfirmDiscard()) return false;
        try
        {
            Mouse.OverrideCursor = Cursors.Wait;
            var doc = t.Build(_settings.DefaultFont, _settings.DefaultFontSize);
            SetDocument(new LoadedDocument(doc, new PageSetup(), Array.Empty<string>()), null);
            if (t.WantsToc)
            {
                var anchor = DocHelpers.AllParagraphs(Editor.Document.Blocks).FirstOrDefault(p => p.Name == Templates.TocAnchor);
                if (anchor != null)
                {
                    anchor.ClearValue(FrameworkContentElement.NameProperty);
                    Editor.CaretPosition = anchor.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
                    InsertToc(new TocOptions(), "Contents"); // MainWindow.Fields.cs
                }
                Editor.CaretPosition = Editor.Document.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
            }
            // A template is a fresh, unmodified document.
            Editor.IsUndoEnabled = false;
            Editor.IsUndoEnabled = true;
            _dirty = false;
            _changedSinceAutosave = false;
            UpdateTitle();
            CloseBackstage();
            Flash(t.Id == "blank" ? "New blank document" : $"New document from the {t.Name} template");
            return true;
        }
        finally
        {
            Mouse.OverrideCursor = null;
        }
    }

    private WrapPanel TemplateTiles(IEnumerable<DocTemplate> templates)
    {
        var wrap = new WrapPanel();
        foreach (var t in templates)
            wrap.Children.Add(BackstageView.TemplateTile(t.Id, t.Name, t.Description, () => CreateFromTemplate(t)));
        return wrap;
    }

    #endregion

    #region Home, New, Open

    private UIElement BuildHomePage()
    {
        var hour = DateTime.Now.Hour;
        var page = BackstageView.Page(hour < 12 ? "Good morning" : hour < 18 ? "Good afternoon" : "Good evening");
        page.Children.Add(TemplateTiles(Templates.All));
        page.Children.Add(BackstageView.Link("More templates  →", () => ShowBackstagePage("New")));
        page.Children.Add(BackstageView.Rule(18, 8));
        AddRecentList(page, 12);
        return page;
    }

    private UIElement BuildNewPage()
    {
        var page = BackstageView.Page("New");
        page.Children.Add(BackstageView.Sub("Start with a blank document or one of the starter templates. Placeholder text in [brackets] is meant to be replaced.", 12.5));
        page.Children.Add(new Border { Height = 14 });
        page.Children.Add(TemplateTiles(Templates.All));
        return page;
    }

    private UIElement BuildOpenPage()
    {
        var page = BackstageView.Page("Open");
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(300) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        var places = new StackPanel();
        var recentPlace = BackstageView.Place("", "Recent", null, () => { });
        recentPlace.Tag = "selected";
        places.Children.Add(recentPlace);
        places.Children.Add(BackstageView.Rule(8, 8));
        places.Children.Add(BackstageView.Header("This PC", 0));
        foreach (var (glyph, name, folder) in StandardFolders())
            places.Children.Add(BackstageView.Place(glyph, name, ShortenFolder(folder), () => OpenWithDialogIn(folder)));
        places.Children.Add(BackstageView.Rule(8, 8));
        places.Children.Add(BackstageView.Place("", "Browse", "Choose a document on this PC (Ctrl+O)", () => OpenWithDialogIn(null)));
        grid.Children.Add(places);

        var right = new StackPanel { Margin = new Thickness(28, 0, 0, 0) };
        AddRecentList(right, 50);
        var folders = RecentFolders().Take(8).ToList();
        if (folders.Count > 0)
        {
            right.Children.Add(BackstageView.Header("Folders", 18));
            foreach (var f in folders)
            {
                var row = BackstageView.Place("", Path.GetFileName(f.TrimEnd('\\')) is { Length: > 0 } n ? n : f, ShortenFolder(f), () => OpenWithDialogIn(f));
                row.Width = double.NaN;
                row.HorizontalAlignment = HorizontalAlignment.Stretch;
                right.Children.Add(row);
            }
        }
        Grid.SetColumn(right, 1);
        grid.Children.Add(right);
        page.Children.Add(grid);
        return page;
    }

    private static IEnumerable<(string Glyph, string Name, string Folder)> StandardFolders()
    {
        yield return ("", "Documents", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        yield return ("", "Desktop", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        if (Directory.Exists(downloads)) yield return ("", "Downloads", downloads);
    }

    private IEnumerable<string> RecentFolders() =>
        _settings.PinnedFiles.Concat(_settings.RecentFiles).Select(Path.GetDirectoryName).Where(d => !string.IsNullOrEmpty(d))
            .Distinct(StringComparer.OrdinalIgnoreCase).Where(Directory.Exists);

    private void OpenWithDialogIn(string folder)
    {
        if (!ConfirmDiscard()) return;
        var dlg = new OpenFileDialog { Filter = FileFormats.OpenFilter, Title = "Open" };
        var start = folder ?? DefaultDocumentsFolder();
        if (Directory.Exists(start)) dlg.InitialDirectory = start;
        if (dlg.ShowDialog(this) != true) return;
        CloseBackstage();
        OpenFile(dlg.FileName);
    }

    /// <summary>File › Options › Save › Default local file location (Documents when unset or missing).</summary>
    private string DefaultDocumentsFolder() =>
        !string.IsNullOrEmpty(_settings.DefaultFolder) && Directory.Exists(_settings.DefaultFolder)
            ? _settings.DefaultFolder : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

    /// <summary>The Save As dialog of a never-saved document: default folder and format (File › Options › Save).</summary>
    private void ApplySaveDefaults(SaveFileDialog dlg)
    {
        dlg.InitialDirectory = DefaultDocumentsFolder();
        dlg.FilterIndex = _settings.DefaultSaveFormat switch { "rtf" => 2, "txt" => 3, _ => 1 };
        dlg.DefaultExt = "." + (_settings.DefaultSaveFormat is "rtf" or "txt" ? _settings.DefaultSaveFormat : "docx");
    }

    /// <summary>Pinned documents first, then recent ones (both from settings).</summary>
    public List<(string Path, bool Pinned)> RecentEntries(int max)
    {
        var list = _settings.PinnedFiles.Select(p => (p, true)).ToList();
        list.AddRange(_settings.RecentFiles.Where(r => !_settings.PinnedFiles.Contains(r, StringComparer.OrdinalIgnoreCase)).Take(Math.Max(0, max)).Select(p => (p, false)));
        return list;
    }

    private void AddRecentList(Panel panel, int max)
    {
        var entries = RecentEntries(Math.Min(max, Math.Clamp(_settings.MaxRecentFiles, 0, 50)));
        var pinned = entries.Where(e => e.Pinned).ToList();
        var recent = entries.Where(e => !e.Pinned).ToList();
        if (pinned.Count > 0)
        {
            panel.Children.Add(BackstageView.Header("Pinned"));
            foreach (var e in pinned) panel.Children.Add(RecentRow(e.Path, true));
            panel.Children.Add(new Border { Height = 10 });
        }
        var head = new DockPanel { Margin = new Thickness(0, 6, 0, 6) };
        if (recent.Count > 0)
        {
            var clear = BackstageView.Link("Clear unpinned documents", () =>
            {
                _settings.RecentFiles.RemoveAll(r => !_settings.PinnedFiles.Contains(r, StringComparer.OrdinalIgnoreCase));
                SaveRecentSettings();
                ShowBackstagePage(_backstage.CurrentPage);
            });
            DockPanel.SetDock(clear, Dock.Right);
            clear.VerticalAlignment = VerticalAlignment.Center;
            head.Children.Add(clear);
        }
        var h = BackstageView.Header("Recent", 0);
        h.Margin = new Thickness(0);
        head.Children.Add(h);
        panel.Children.Add(head);
        if (recent.Count == 0)
        {
            panel.Children.Add(BackstageView.Sub(pinned.Count == 0
                ? "You haven't opened any documents recently. Click Open to browse for a document."
                : "No other recent documents.", 12.5));
            return;
        }
        var columns = new Grid { Margin = new Thickness(6, 0, 6, 4) };
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });
        columns.ColumnDefinitions.Add(new ColumnDefinition());
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(206) });
        var nameHead = BackstageView.Sub("Name", 11.5);
        Grid.SetColumn(nameHead, 1);
        var dateHead = BackstageView.Sub("Date modified", 11.5);
        Grid.SetColumn(dateHead, 2);
        columns.Children.Add(nameHead);
        columns.Children.Add(dateHead);
        panel.Children.Add(columns);
        foreach (var e in recent) panel.Children.Add(RecentRow(e.Path, false));
    }

    private Button RecentRow(string path, bool pinned)
    {
        var exists = File.Exists(path);
        var date = exists ? FriendlyDate(File.GetLastWriteTime(path)) : "Not found";
        return BackstageView.FileRow(Path.GetFileName(path), ShortenFolder(Path.GetDirectoryName(path)), date, pinned,
            () => OpenRecentFromBackstage(path), () => TogglePin(path), missing: !exists);
    }

    private static string FriendlyDate(DateTime d)
    {
        var c = CultureInfo.CurrentCulture;
        if (d.Date == DateTime.Today) return "Today at " + d.ToString("t", c);
        if (d.Date == DateTime.Today.AddDays(-1)) return "Yesterday at " + d.ToString("t", c);
        return d.ToString("d", c) + " " + d.ToString("t", c);
    }

    private void OpenRecentFromBackstage(string path)
    {
        if (!File.Exists(path))
        {
            _settings.RecentFiles.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
            SaveRecentSettings();
            Alert($"\"{path}\" can't be found. It may have been moved or deleted.", MessageBoxImage.Information);
            ShowBackstagePage(_backstage.CurrentPage);
            return;
        }
        if (!ConfirmDiscard()) return;
        CloseBackstage();
        OpenFile(path);
    }

    public void TogglePin(string path)
    {
        var i = _settings.PinnedFiles.FindIndex(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        if (i >= 0) _settings.PinnedFiles.RemoveAt(i);
        else _settings.PinnedFiles.Insert(0, path);
        SaveRecentSettings();
        if (IsBackstageOpen) ShowBackstagePage(_backstage.CurrentPage);
    }

    private void SaveRecentSettings()
    {
        if (!App.TestMode) _settings.Save();
    }

    #endregion

    #region Info

    private UIElement BuildInfoPage()
    {
        var page = BackstageView.Page("Info", 1200);
        page.Children.Add(new TextBlock { Text = DisplayName, FontSize = 20, Margin = new Thickness(0, -8, 0, 2) });
        if (_path != null)
        {
            var where = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 16) };
            where.Children.Add(BackstageView.Sub(Path.GetDirectoryName(_path) + "   ", 12));
            where.Children.Add(BackstageView.Link("Open file location", () =>
            {
                try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_path}\"") { UseShellExecute = true }); } catch { }
            }));
            page.Children.Add(where);
        }
        else page.Children.Add(new Border { Height = 0, Margin = new Thickness(0, 0, 0, 16), Child = null });
        page.Children.Add(BackstageView.Rule(0, 14));

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 380 });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(400) });

        var left = new StackPanel();
        left.Children.Add(BackstageView.BigCommand("", "Check for Issues", "Inspect Document",
            "Before sharing this file, be aware that it contains:", () => ShowBackstagePage("Info"), InspectList()));
        left.Children.Add(BackstageView.Rule(10, 14));
        if (IsEditLocked && _protection.CanVerify) // a protected .docx: editing needs its password (MainWindow.Password.cs)
        {
            left.Children.Add(BackstageView.BigCommand("", _protection.NeedsPassword ? "Enter Password" : "Edit Document", "Protected document",
                _protection.NeedsPassword
                    ? "This document opens read-only. Enter the protection password to edit it; the file keeps its protection when you save."
                    : "This document opens read-only (its protection has no password). Choose Edit Document to edit it; the file keeps its protection when you save.",
                () => { if (UnlockProtection()) ShowBackstagePage("Info"); }));
            left.Children.Add(BackstageView.Rule(10, 14));
        }
        if (IsPasswordProtected) // MainWindow.Password.cs
        {
            left.Children.Add(BackstageView.BigCommand("", "Remove Password", "Protected with a password", ProtectionDescription(), StartRemovePassword));
            left.Children.Add(BackstageView.Rule(10, 14));
        }
        left.Children.Add(BackstageView.BigCommand("", "Save a Copy", "Versions and copies",
            _path == null ? "This document hasn't been saved yet." : "Save a copy under another name or in another format.",
            () => ShowBackstagePage("SaveAs")));
        if (_dirty)
            left.Children.Add(BackstageView.Sub("There are unsaved changes. AutoRecover keeps a copy every " +
                $"{Math.Clamp(_settings.AutosaveMinutes, 1, 120)} minute{(_settings.AutosaveMinutes == 1 ? "" : "s")}" +
                (_settings.AutosaveEnabled ? "." : " when it's on (File › Options › Save)."), 12));
        grid.Children.Add(left);

        var right = new StackPanel();
        right.Children.Add(BackstageView.Header("Properties", 0));
        var stats = BodyStatistics();
        long? size = _path != null && File.Exists(_path) ? new FileInfo(_path).Length : null;
        right.Children.Add(InfoRow("Size", size is long s ? FormatSize(s) : "Not saved yet"));
        right.Children.Add(InfoRow("Pages", Math.Max(1, _pages.Count).ToString("N0", CultureInfo.CurrentCulture)));
        right.Children.Add(InfoRow("Words", stats.Words.ToString("N0", CultureInfo.CurrentCulture)));
        right.Children.Add(PropertyRow("Title", "Title", "Add a title"));
        right.Children.Add(PropertyRow("Tags", "Keywords", "Add a tag"));
        right.Children.Add(PropertyRow("Comments", "Comments", "Add comments"));
        right.Children.Add(PropertyRow("Subject", "Subject", "Specify the subject"));
        right.Children.Add(PropertyRow("Categories", "Category", "Add a category"));
        right.Children.Add(PropertyRow("Status", "Status", "Add text"));

        right.Children.Add(BackstageView.Header("Related Dates", 16));
        var modified = _coreProps.Modified ?? (_path != null && File.Exists(_path) ? File.GetLastWriteTime(_path) : null);
        var created = _coreProps.Created ?? (_path != null && File.Exists(_path) ? File.GetCreationTime(_path) : null);
        right.Children.Add(InfoRow("Last Modified", modified is DateTime m ? FriendlyDate(m) : "—"));
        right.Children.Add(InfoRow("Created", created is DateTime c ? FriendlyDate(c) : "—"));

        right.Children.Add(BackstageView.Header("Related People", 16));
        right.Children.Add(PropertyRow("Author", "Author", "Add an author", _path == null ? CommentAuthor : null));
        right.Children.Add(InfoRow("Last Modified By", _coreProps.Get("LastModifiedBy") ?? (_path == null ? "—" : "Not saved by OpenPage yet")));
        Grid.SetColumn(right, 2);
        grid.Children.Add(right);
        page.Children.Add(grid);
        return page;
    }

    /// <summary>Inspect Document lite: what the file contains, each with Remove All.</summary>
    private UIElement InspectList()
    {
        var panel = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
        var comments = _review.Comments.Count;
        var revisions = RevisionOps.All(Editor.Document).Count;
        var props = CoreProperties.Fields.Keys.Count(k => k != "LastModifiedBy" && _coreProps.Get(k) != null);
        var headers = _sections.Enumerate(Editor.Document).Count();
        void Item(string text, int count, Action removeAll)
        {
            var row = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };
            if (count > 0 && removeAll != null && !IsEditLocked) // a locked protected .docx: nothing is removed (MainWindow.Password.cs)
            {
                var b = BackstageView.Link("Remove All", () => { removeAll(); ShowBackstagePage("Info"); });
                b.Margin = new Thickness(12, 0, 0, 0);
                DockPanel.SetDock(b, Dock.Right);
                row.Children.Add(b);
            }
            row.Children.Add(new TextBlock { Text = "•  " + text, FontSize = 12.5, Foreground = count > 0 ? BackstageView.Text : BackstageView.SubText, TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(row);
        }
        Item(comments == 0 ? "No comments" : $"Comments ({comments})", comments, DeleteAllComments);
        Item(revisions == 0 ? "No tracked changes" : $"Tracked changes ({revisions}): Remove All accepts them", revisions, () => ResolveAll(true));
        Item(props == 0 ? "No document properties" : $"Document properties and author's name ({props})", props, ClearDocumentProperties);
        Item(headers > 1 ? $"{headers} sections" : "1 section", 0, null);
        if (IsEditLocked)
            panel.Children.Add(new TextBlock { Text = "This document is protected: Remove All is available after you enter the password.", FontSize = 12, Foreground = BackstageView.SubText, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) });
        return panel;
    }

    public void ClearDocumentProperties()
    {
        var changed = false;
        foreach (var key in CoreProperties.Fields.Keys) changed |= _coreProps.Set(key, null);
        if (changed) MarkDirty();
    }

    private static string FormatSize(long bytes) => bytes < 1024 ? $"{bytes} bytes"
        : bytes < 1024 * 1024 ? $"{bytes / 1024.0:0.#} KB" : $"{bytes / 1024.0 / 1024.0:0.#} MB";

    private static Grid InfoRow(string label, string value)
    {
        var g = new Grid { Margin = new Thickness(0, 3, 0, 3) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
        g.ColumnDefinitions.Add(new ColumnDefinition());
        g.Children.Add(new TextBlock { Text = label, FontSize = 12.5, Foreground = BackstageView.SubText });
        var v = new TextBlock { Text = value, FontSize = 12.5, TextWrapping = TextWrapping.Wrap };
        Grid.SetColumn(v, 1);
        g.Children.Add(v);
        return g;
    }

    /// <summary>An editable property (Word: "Add a title"); committed on Enter or when focus leaves.</summary>
    private Grid PropertyRow(string label, string key, string placeholder, string suggested = null)
    {
        var g = new Grid { Margin = new Thickness(0, 1, 0, 1) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
        g.ColumnDefinitions.Add(new ColumnDefinition());
        g.Children.Add(new TextBlock { Text = label, FontSize = 12.5, Foreground = BackstageView.SubText, VerticalAlignment = VerticalAlignment.Center });
        var value = _coreProps.Get(key);
        var box = new TextBox
        {
            Text = value ?? "",
            FontSize = 12.5,
            Padding = new Thickness(2, 2, 2, 2),
            BorderThickness = new Thickness(1),
            BorderBrush = Brushes.Transparent,
            Background = Brushes.Transparent,
            Tag = key,
            ToolTip = placeholder,
            AcceptsReturn = key == "Comments",
            TextWrapping = TextWrapping.Wrap,
        };
        System.Windows.Automation.AutomationProperties.SetName(box, label);
        var hint = new TextBlock { Text = suggested ?? placeholder, FontSize = 12.5, Foreground = BackstageView.SubText, Margin = new Thickness(5, 3, 0, 0), IsHitTestVisible = false };
        void Hint() => hint.Visibility = box.Text.Length == 0 && !box.IsKeyboardFocused ? Visibility.Visible : Visibility.Collapsed;
        box.MouseEnter += (_, _) => box.BorderBrush = BackstageView.Line;
        box.MouseLeave += (_, _) => { if (!box.IsKeyboardFocused) box.BorderBrush = Brushes.Transparent; };
        box.GotKeyboardFocus += (_, _) => { box.BorderBrush = BackstageView.Accent; box.Background = Services.Theme.Brush("InputBackground"); Hint(); };
        box.LostKeyboardFocus += (_, _) =>
        {
            box.BorderBrush = Brushes.Transparent;
            box.Background = Brushes.Transparent;
            Hint();
            SetDocumentProperty(key, box.Text.Trim());
        };
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && !box.AcceptsReturn) { SetDocumentProperty(key, box.Text.Trim()); e.Handled = true; }
        };
        box.TextChanged += (_, _) => Hint();
        var cell = new Grid();
        cell.Children.Add(box);
        cell.Children.Add(hint);
        Hint();
        Grid.SetColumn(cell, 1);
        g.Children.Add(cell);
        return g;
    }

    /// <summary>Sets a core property of the document (File › Info); the document becomes dirty when it changed.</summary>
    public void SetDocumentProperty(string key, string value)
    {
        if (_coreProps.Set(key, value)) MarkDirty();
    }

    public string GetDocumentProperty(string key) => _coreProps.Get(key);

    /// <summary>In-memory step of a .docx save: applies the core properties to the package bytes before they are written (once, atomically).</summary>
    private Func<byte[], bool, byte[]> CorePropertiesFinisher()
    {
        var user = CommentAuthor;
        return (bytes, fresh) =>
        {
            try { return _coreProps.Apply(bytes, freshPackage: fresh, user); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Xml.XmlException)
            {
                Flash("The document properties couldn't be saved: " + ex.Message);
                return bytes;
            }
        };
    }

    #endregion

    #region Save As

    private UIElement BuildSaveAsPage()
    {
        var page = BackstageView.Page("Save As");
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(300) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        var places = new StackPanel();
        var recentPlace = BackstageView.Place("", "Recent", null, () => { });
        recentPlace.Tag = "selected";
        places.Children.Add(recentPlace);
        places.Children.Add(BackstageView.Rule(8, 8));
        places.Children.Add(BackstageView.Header("This PC", 0));
        foreach (var (glyph, name, folder) in StandardFolders())
            places.Children.Add(BackstageView.Place(glyph, name, ShortenFolder(folder), () => SaveAsDialogIn(folder)));
        places.Children.Add(BackstageView.Rule(8, 8));
        places.Children.Add(BackstageView.Place("", "Browse", "Choose where to save (F12)", () => SaveAsDialogIn(null)));
        grid.Children.Add(places);

        var right = new StackPanel { Margin = new Thickness(28, 0, 0, 0), MaxWidth = 640, HorizontalAlignment = HorizontalAlignment.Left };
        var folders = new List<string>();
        if (_path != null) folders.Add(Path.GetDirectoryName(_path));
        folders.AddRange(RecentFolders());
        folders.Add(DefaultDocumentsFolder());
        folders = folders.Where(f => !string.IsNullOrEmpty(f)).Distinct(StringComparer.OrdinalIgnoreCase).Take(10).ToList();
        _saveAsFolder = folders.FirstOrDefault(f => string.Equals(f, _saveAsFolder, StringComparison.OrdinalIgnoreCase)) ?? folders.First();

        var target = BackstageView.Sub("", 12);
        var removing = _removePasswordPending; // File › Info › Remove Password (MainWindow.Password.cs)
        _removePasswordPending = false;
        var nameBox = new TextBox { Text = removing ? NoPasswordName() : DisplayName, Height = 28, FontSize = 13, VerticalContentAlignment = VerticalAlignment.Center, Width = 420, HorizontalAlignment = HorizontalAlignment.Left };
        System.Windows.Automation.AutomationProperties.SetName(nameBox, "File name");
        var format = new ComboBox { VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(8, 0, 8, 0), Height = 28, Width = 420, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0) };
        // Edit as PDF: PDF first (a copy); the Word types convert the edited PDF (MainWindow.PdfEdit.cs)
        foreach (var (ext, text) in _pdfEdit != null ? SaveFormats.OrderBy(f => f.Ext != ".pdf").ToArray() : SaveFormats) format.Items.Add(new ComboBoxItem { Content = text, Tag = ext });
        var currentExt = _pdfEdit != null ? ".pdf" : _path != null && FileFormats.CanSave(_path) ? Path.GetExtension(_path).ToLowerInvariant() : "." + (_settings.DefaultSaveFormat ?? "docx");
        format.SelectedItem = format.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == currentExt) ?? format.Items[0];
        void UpdateTarget() => target.Text = "Saves to " + _saveAsFolder;
        UpdateTarget();
        var save = BackstageView.Primary("Save", () =>
        {
            var name = nameBox.Text.Trim();
            if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                Alert("Type a file name without \\ / : * ? \" < > |.", MessageBoxImage.Information);
                return;
            }
            var ext = (string)((ComboBoxItem)format.SelectedItem).Tag;
            var path = Path.Combine(_saveAsFolder, name.EndsWith(ext, StringComparison.OrdinalIgnoreCase) ? name : name + ext);
            if (File.Exists(path) && !string.Equals(path, _path, StringComparison.OrdinalIgnoreCase) &&
                MessageBox.Show(this, $"\"{Path.GetFileName(path)}\" already exists in {_saveAsFolder}.\nDo you want to replace it?", "Save As",
                    MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            if (SaveTo(path, SaveAsRemovesPassword)) CloseBackstage();
        }, 100);
        save.Margin = new Thickness(0, 10, 0, 0);
        save.HorizontalAlignment = HorizontalAlignment.Left;
        right.Children.Add(nameBox);
        right.Children.Add(format);
        _saveAsRemovePassword = null;
        if (IsPasswordProtected)
        {
            // a .docx opened with its password is always saved without it (OpenPage writes no encrypted files)
            var always = _pdfEdit == null && _openedWithPassword;
            // editing restrictions of a .docx are only removed when ticked, and only with their password (MainWindow.Password.cs)
            var restrictions = _pdfEdit == null && _editRestricted;
            const string ownership = " Only remove protection from documents you own or have permission to modify.";
            _saveAsRemovePassword = new CheckBox
            {
                Content = "Remove password",
                IsChecked = removing || always && !restrictions,
                IsEnabled = !always || restrictions,
                Margin = new Thickness(0, 10, 0, 0),
                FontSize = 13,
                ToolTip = (always && restrictions ? "OpenPage saves documents without an open password. Ticked: the editing restrictions are removed too; you'll be asked for the protection password."
                    : always ? "OpenPage saves documents without a password, so the saved document opens without one."
                    : _pdfEdit?.Session.IsPermissionsOnly == true ? "Saves the PDF without its permissions restrictions; you'll be asked for the owner password."
                    : _pdfEdit != null ? "Saves the PDF so that it opens without a password; whenever the PDF has restrictions, you'll be asked for the owner password. The original keeps its password unless you save over it."
                    : _protection.NeedsPassword ? "Saves the document without its editing restrictions; you'll be asked for the protection password."
                    : "Saves the document without its editing restrictions.") + ownership,
            };
            _saveAsRemovePassword.SetResourceReference(ForegroundProperty, "TextBrush");
            System.Windows.Automation.AutomationProperties.SetName(_saveAsRemovePassword, "Remove password");
            right.Children.Add(_saveAsRemovePassword);
        }
        right.Children.Add(save);
        target.Margin = new Thickness(0, 8, 0, 0);
        right.Children.Add(target);
        right.Children.Add(BackstageView.Header("Folders", 20));
        var rows = new List<Button>();
        foreach (var f in folders)
        {
            var label = Path.GetFileName(f.TrimEnd('\\')) is { Length: > 0 } n ? n : f;
            Button row = null;
            row = BackstageView.Place("", label, ShortenFolder(f), () =>
            {
                _saveAsFolder = f;
                foreach (var r in rows) r.Tag = r == row ? "selected" : null;
                UpdateTarget();
            });
            row.Width = double.NaN;
            row.HorizontalAlignment = HorizontalAlignment.Stretch;
            row.ToolTip = f;
            if (string.Equals(f, _saveAsFolder, StringComparison.OrdinalIgnoreCase)) row.Tag = "selected";
            rows.Add(row);
            right.Children.Add(row);
        }
        Grid.SetColumn(right, 1);
        grid.Children.Add(right);
        page.Children.Add(grid);
        return page;
    }

    private static readonly (string Ext, string Text)[] SaveFormats =
    {
        (".docx", "DOCX Document (*.docx)"), (".rtf", "Rich Text Format (*.rtf)"), (".txt", "Plain Text (*.txt)"),
        (".pdf", "PDF (*.pdf)"), // a PDF copy through the PDF export (MainWindow.Pdf.cs)
    };

    private void SaveAsDialogIn(string folder, string ext = null)
    {
        var dlg = new SaveFileDialog { Filter = FileFormats.SaveFilter, Title = "Save As", FileName = DisplayName, AddExtension = true };
        if (_path == null) ApplySaveDefaults(dlg);
        else
        {
            dlg.InitialDirectory = Path.GetDirectoryName(_path);
            dlg.FilterIndex = FileFormats.CanSave(_path) ? FileFormats.SaveFilterIndex(Path.GetExtension(_path)) : 1; // from a PDF: DOCX Document
            dlg.DefaultExt = ".docx";
            if (_pdfEdit != null) { dlg.Filter = PdfModeSaveFilter; dlg.FilterIndex = 1; dlg.DefaultExt = ".pdf"; }
        }
        if (folder != null && Directory.Exists(folder)) dlg.InitialDirectory = folder;
        if (ext != null)
        {
            dlg.FilterIndex = _pdfEdit != null ? PdfModeSaveFilterIndex(ext) : FileFormats.SaveFilterIndex(ext);
            dlg.DefaultExt = ext;
        }
        var removePassword = SaveAsRemovesPassword;
        if (removePassword && _saveAsRemovePassword.IsEnabled) dlg.FileName = NoPasswordName();
        if (dlg.ShowDialog(this) != true) return;
        if (SaveTo(dlg.FileName, removePassword)) CloseBackstage();
    }

    #endregion

    #region Print

    private ComboBox _printerBox, _rangeBox;
    private TextBox _pagesBox, _copiesBox;

    private UIElement BuildPrintPage()
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(340) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());

        var settings = new StackPanel { Margin = new Thickness(44, 26, 24, 20) };
        settings.Children.Add(BackstageView.PageTitle("Print"));
        var printRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 18) };
        var print = BackstageView.Primary("", PrintFromBackstage);
        var face = new StackPanel { Width = 74 };
        face.Children.Add(new TextBlock { Text = "", FontFamily = BackstageView.IconFont, FontSize = 28, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center });
        face.Children.Add(new TextBlock { Text = "Print", Foreground = Brushes.White, FontSize = 13, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 0) });
        print.Content = face;
        print.Height = 84;
        print.Padding = new Thickness(8);
        printRow.Children.Add(print);
        var copies = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(18, 0, 0, 0) };
        copies.Children.Add(new TextBlock { Text = "Copies:", VerticalAlignment = VerticalAlignment.Center, FontSize = 13, Margin = new Thickness(0, 0, 8, 0) });
        _copiesBox = new TextBox { Text = "1", Width = 48, Height = 26, VerticalContentAlignment = VerticalAlignment.Center, HorizontalContentAlignment = HorizontalAlignment.Center };
        copies.Children.Add(_copiesBox);
        printRow.Children.Add(copies);
        settings.Children.Add(printRow);

        settings.Children.Add(BackstageView.Header("Printer", 0));
        _printerBox = new ComboBox { VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(8, 0, 8, 0), Height = 30, Margin = new Thickness(0, 0, 0, 4) };
        var printers = PrinterNames(out var defaultName);
        foreach (var name in printers) _printerBox.Items.Add(name);
        _printerBox.SelectedItem = _printerBox.Items.Cast<string>().FirstOrDefault(n => n == defaultName) ?? (_printerBox.Items.Count > 0 ? _printerBox.Items[0] : null);
        if (_printerBox.Items.Count == 0) { _printerBox.Items.Add("(No printers installed)"); _printerBox.SelectedIndex = 0; _printerBox.IsEnabled = false; print.IsEnabled = false; }
        settings.Children.Add(_printerBox);
        settings.Children.Add(BackstageView.Link("Printer Properties", ShowPrinterDialog));

        settings.Children.Add(BackstageView.Header("Settings", 18));
        _rangeBox = new ComboBox { VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(8, 0, 8, 0), Height = 30 };
        foreach (var (tag, text) in new[] { ("all", "Print All Pages"), ("current", "Print Current Page"), ("custom", "Custom Print") })
            _rangeBox.Items.Add(new ComboBoxItem { Content = text, Tag = tag });
        _rangeBox.SelectedIndex = 0;
        settings.Children.Add(_rangeBox);
        var pagesRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        pagesRow.Children.Add(new TextBlock { Text = "Pages:", VerticalAlignment = VerticalAlignment.Center, Width = 50 });
        _pagesBox = new TextBox { Width = 160, Height = 26, VerticalContentAlignment = VerticalAlignment.Center, ToolTip = "Type page numbers and/or page ranges separated by commas, for example 1-3,5" };
        pagesRow.Children.Add(_pagesBox);
        settings.Children.Add(pagesRow);
        _pagesBox.TextChanged += (_, _) => { if (_pagesBox.IsKeyboardFocused) _rangeBox.SelectedIndex = 2; };

        var orientation = new ComboBox { VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(8, 0, 8, 0), Height = 30, Margin = new Thickness(0, 12, 0, 0) };
        orientation.Items.Add(new ComboBoxItem { Content = "Portrait Orientation", Tag = false });
        orientation.Items.Add(new ComboBoxItem { Content = "Landscape Orientation", Tag = true });
        orientation.SelectedIndex = _page.IsLandscape ? 1 : 0;
        orientation.SelectionChanged += (_, _) =>
        {
            var landscape = (bool)((ComboBoxItem)orientation.SelectedItem).Tag;
            if (landscape == _page.IsLandscape) return;
            SetPage(p => (p.Width, p.Height) = (p.Height, p.Width));
            RefreshPrintPreview();
            orientation.Focus();
        };
        settings.Children.Add(orientation);
        settings.Children.Add(SettingLine("", PaperName(), $"{FormatLength(_page.Width)} × {FormatLength(_page.Height)}"));
        var m = _page.Margins;
        settings.Children.Add(SettingLine("", MarginsName(m), $"Left: {FormatLength(m.Left)}  Right: {FormatLength(m.Right)}"));
        settings.Children.Add(SettingLine("", "1 Page Per Sheet", "Print in color or black and white with Printer Properties"));
        grid.Children.Add(settings);

        _printPreview = new PrintPreviewPane();
        Grid.SetColumn(_printPreview, 1);
        grid.Children.Add(_printPreview);
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () => RefreshPrintPreview(CaretPageIndex()));
        return grid;
    }

    private void RefreshPrintPreview(int page = -1)
    {
        if (_printPreview == null) return;
        try { _printPreview.SetPaginator(CreatePaginator(), page < 0 ? _printPreview.CurrentPage - 1 : page); }
        catch (Exception ex) { Flash("Print preview failed: " + ex.Message); }
    }

    private static FrameworkElement SettingLine(string glyph, string title, string sub)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
        row.Children.Add(new TextBlock { Text = glyph, FontFamily = BackstageView.IconFont, FontSize = 22, Width = 36, Foreground = BackstageView.SubText, VerticalAlignment = VerticalAlignment.Center });
        var t = new StackPanel();
        t.Children.Add(new TextBlock { Text = title, FontSize = 13 });
        t.Children.Add(new TextBlock { Text = sub, FontSize = 11.5, Foreground = BackstageView.SubText, TextWrapping = TextWrapping.Wrap, MaxWidth = 230 });
        row.Children.Add(t);
        return row;
    }

    private string PaperName()
    {
        double w = Math.Min(_page.Width, _page.Height) / 96, h = Math.Max(_page.Width, _page.Height) / 96;
        bool Is(double a, double b) => Math.Abs(w - a) < 0.05 && Math.Abs(h - b) < 0.05;
        return Is(8.5, 11) ? "Letter" : Is(8.5, 14) ? "Legal" : Is(8.27, 11.69) ? "A4" : Is(5.83, 8.27) ? "A5" : Is(7.25, 10.5) ? "Executive" : "Custom Size";
    }

    private static string MarginsName(Thickness m)
    {
        bool Is(double l, double t, double r, double b) => Math.Abs(m.Left - l) < 1 && Math.Abs(m.Top - t) < 1 && Math.Abs(m.Right - r) < 1 && Math.Abs(m.Bottom - b) < 1;
        return Is(96, 96, 96, 96) ? "Normal Margins" : Is(48, 48, 48, 48) ? "Narrow Margins" : Is(72, 96, 72, 96) ? "Moderate Margins" : Is(192, 96, 192, 96) ? "Wide Margins" : "Custom Margins";
    }

    private static List<string> PrinterNames(out string defaultName)
    {
        defaultName = null;
        try
        {
            using var server = new LocalPrintServer();
            try { defaultName = server.DefaultPrintQueue?.FullName; } catch (PrintQueueException) { }
            return server.GetPrintQueues(new[] { EnumeratedPrintQueueTypes.Local, EnumeratedPrintQueueTypes.Connections })
                .Select(q => q.FullName).Distinct().OrderBy(n => n).ToList();
        }
        catch (Exception ex) when (ex is PrintSystemException or InvalidOperationException or UnauthorizedAccessException)
        {
            return new List<string>();
        }
    }

    private PrintQueue FindQueue(string name)
    {
        var server = new LocalPrintServer();
        return server.GetPrintQueues(new[] { EnumeratedPrintQueueTypes.Local, EnumeratedPrintQueueTypes.Connections })
            .FirstOrDefault(q => q.FullName == name);
    }

    private void ShowPrinterDialog()
    {
        var dlg = new PrintDialog { UserPageRangeEnabled = false };
        try { if (_printerBox?.SelectedItem is string n && FindQueue(n) is PrintQueue q) dlg.PrintQueue = q; } catch (PrintSystemException) { }
        bool chosen;
        try { chosen = dlg.ShowDialog() == true && dlg.PrintQueue != null; }
        catch (Exception ex)
        {
            Services.Log.Error("Printer dialog failed", ex);
            Alert("The printer settings couldn't be opened.\n\n" + ex.Message, MessageBoxImage.Error);
            return;
        }
        if (chosen)
        {
            if (!_printerBox.Items.Contains(dlg.PrintQueue.FullName)) _printerBox.Items.Add(dlg.PrintQueue.FullName);
            _printerBox.SelectedItem = dlg.PrintQueue.FullName;
            if (dlg.PrintTicket?.CopyCount is int c) _copiesBox.Text = c.ToString(CultureInfo.CurrentCulture);
        }
    }

    /// <summary>The 0-based pages the Print page's settings select (null with a message when the range is invalid).</summary>
    public List<int> SelectedPrintPages(int pageCount, out string error)
    {
        error = null;
        var mode = (_rangeBox?.SelectedItem as ComboBoxItem)?.Tag as string ?? "all";
        if (mode == "current") return new List<int> { Math.Clamp(_printPreview?.CurrentPage - 1 ?? CaretPageIndex(), 0, Math.Max(0, pageCount - 1)) };
        if (mode == "custom") return PrintPageRange.Parse(_pagesBox.Text, pageCount, out error)?.Select(p => p - 1).ToList();
        return Enumerable.Range(0, pageCount).ToList();
    }

    private void PrintFromBackstage()
    {
        if (_printerBox?.SelectedItem is not string printer) return;
        if (!int.TryParse(_copiesBox.Text.Trim(), out var copies) || copies < 1 || copies > 999)
        {
            Alert("Type a number of copies between 1 and 999.", MessageBoxImage.Information);
            return;
        }
        try
        {
            Mouse.OverrideCursor = Cursors.Wait;
            var paginator = CreatePaginator();
            paginator.ComputePageCount();
            var pages = SelectedPrintPages(paginator.PageCount, out var error);
            if (pages == null) { Mouse.OverrideCursor = null; Alert(error, MessageBoxImage.Information); return; }
            var queue = FindQueue(printer) ?? throw new InvalidOperationException($"The printer \"{printer}\" isn't available.");
            if (IsPdfPrinter(queue)) // OpenPage writes the PDF itself: the driver recompresses pictures (MainWindow.PrintPdf.cs)
            {
                var result = PrintToPdfFile(paginator, pages);
                if (result == PdfPrintResult.Saved) CloseBackstage();
                if (result != PdfPrintResult.UsePrinter) return;
                Mouse.OverrideCursor = Cursors.Wait;
            }
            if (App.TestMode) throw new InvalidOperationException("Self-tests don't print."); // no printer dialogs or paper
            var ticket = queue.UserPrintTicket?.Clone() ?? queue.DefaultPrintTicket.Clone();
            ticket.CopyCount = copies;
            ticket.PageOrientation = _page.IsLandscape ? PageOrientation.Landscape : PageOrientation.Portrait;
            ticket.PageMediaSize = new PageMediaSize(Math.Min(_page.Width, _page.Height), Math.Max(_page.Width, _page.Height));
            var writer = PrintQueue.CreateXpsDocumentWriter(queue);
            DocumentPaginator job = pages.Count == paginator.PageCount && pages.SequenceEqual(Enumerable.Range(0, pages.Count)) ? paginator : new SubsetPaginator(paginator, pages);
            writer.Write(job, ticket);
            CloseBackstage();
            Flash($"Sent {pages.Count} page{(pages.Count == 1 ? "" : "s")} to {printer}");
        }
        catch (PrintingCanceledException) { Mouse.OverrideCursor = null; } // a PDF printer's file prompt was cancelled
        catch (Exception ex) // any print-system / driver / page error (COMException, Win32Exception, XPS errors...): a message, not a crash
        {
            Mouse.OverrideCursor = null;
            Services.Log.Error("Print failed", ex);
            Alert("Printing failed.\n\n" + ex.Message, MessageBoxImage.Error);
        }
        finally
        {
            Mouse.OverrideCursor = null;
        }
    }

    #endregion

    #region Export

    private UIElement BuildExportPage()
    {
        var page = BackstageView.Page("Export");
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(300) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        var tabs = new StackPanel();
        var pdf = BackstageView.Place("", "Create PDF Document", null, () => { _exportTab = "pdf"; ShowBackstagePage("Export"); });
        var type = BackstageView.Place("", "Change File Type", null, () => { _exportTab = "type"; ShowBackstagePage("Export"); });
        (_exportTab == "type" ? type : pdf).Tag = "selected";
        tabs.Children.Add(pdf);
        tabs.Children.Add(type);
        tabs.Children.Add(BackstageView.Place("", "Merge PDFs...", null, () => { CloseBackstage(); MergePdfsInteractive(); })); // MainWindow.PdfMerge.cs
        grid.Children.Add(tabs);

        var right = new StackPanel { Margin = new Thickness(28, 0, 0, 0), MaxWidth = 620, HorizontalAlignment = HorizontalAlignment.Left };
        if (_exportTab == "type")
        {
            right.Children.Add(BackstageView.Header("Change File Type", 4));
            right.Children.Add(BackstageView.Sub("Document File Types", 12.5));
            var list = new StackPanel { Margin = new Thickness(0, 8, 0, 12) };
            string selected = ".docx";
            var rows = new List<Button>();
            foreach (var (ext, title, desc) in new[]
                     {
                         (".docx", "Document (*.docx)", "The standard .docx format, readable by most word processors"),
                         (".rtf", "Rich Text Format (*.rtf)", "Preserves text formatting information"),
                         (".txt", "Plain Text (*.txt)", "Contains only the text in your document"),
                     })
            {
                Button row = null;
                row = BackstageView.Place(ext == ".txt" ? "" : "", title, desc, () =>
                {
                    selected = ext;
                    foreach (var r in rows) r.Tag = r == row ? "selected" : null;
                });
                row.Width = 420;
                if (ext == selected) row.Tag = "selected";
                rows.Add(row);
                list.Children.Add(row);
            }
            right.Children.Add(list);
            var saveAs = BackstageView.Primary("Save As", () => SaveAsDialogIn(null, selected), 110);
            saveAs.HorizontalAlignment = HorizontalAlignment.Left;
            right.Children.Add(saveAs);
        }
        else
        {
            right.Children.Add(BackstageView.Header("Create a PDF Document", 4));
            foreach (var line in new[]
                     {
                         "Preserves layout, formatting, fonts and images",
                         "Content can't be easily changed",
                         "Free viewers are available on the web and built into Windows browsers",
                     })
                right.Children.Add(new TextBlock { Text = "•  " + line, FontSize = 12.5, Margin = new Thickness(0, 2, 0, 2) });
            var create = BackstageView.Primary("", () => { CloseBackstage(); ExportPdf(); });
            var face = new StackPanel { Width = 92 };
            face.Children.Add(new TextBlock { Text = "", FontFamily = BackstageView.IconFont, FontSize = 26, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center });
            face.Children.Add(new TextBlock { Text = "Create PDF", Foreground = Brushes.White, FontSize = 13, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 0) });
            create.Content = face;
            create.Height = 80;
            create.Padding = new Thickness(8);
            create.Margin = new Thickness(0, 16, 0, 0);
            create.HorizontalAlignment = HorizontalAlignment.Left;
            right.Children.Add(create);
        }
        Grid.SetColumn(right, 1);
        grid.Children.Add(right);
        page.Children.Add(grid);
        return page;
    }

    #endregion

    #region About

    public static string AppVersion
    {
        get
        {
            var asm = Assembly.GetEntryAssembly() ?? typeof(MainWindow).Assembly;
            var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrEmpty(info)) return info.Split('+')[0];
            return asm.GetName().Version?.ToString(3) ?? "1.0.0";
        }
    }

    private static DateTime? BuildDate()
    {
        try
        {
            // InformationalVersion is "1.0.0 (built yyyy-MM-dd)" (OpenPage.csproj); the exe's file time changes when it is copied.
            var info = typeof(MainWindow).Assembly
                .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion;
            var m = info == null ? null : System.Text.RegularExpressions.Regex.Match(info, @"built (\d{4}-\d{2}-\d{2})");
            if (m?.Success == true && DateTime.TryParse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var built)) return built;
            var exe = Environment.ProcessPath;
            return string.IsNullOrEmpty(exe) || !File.Exists(exe) ? null : File.GetLastWriteTime(exe);
        }
        catch { return null; }
    }

    /// <summary>THIRD-PARTY-NOTICES.txt: an embedded resource, else a file next to the exe, else the built-in text.</summary>
    public static string ThirdPartyNotices()
    {
        try
        {
            var asm = typeof(MainWindow).Assembly;
            var name = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith("THIRD-PARTY-NOTICES.txt", StringComparison.OrdinalIgnoreCase));
            if (name != null)
            {
                using var s = asm.GetManifestResourceStream(name);
                using var r = new StreamReader(s!);
                return r.ReadToEnd();
            }
            var file = Path.Combine(AppContext.BaseDirectory, "THIRD-PARTY-NOTICES.txt");
            if (File.Exists(file)) return File.ReadAllText(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return BuiltInNotices;
    }

    private const string BuiltInNotices =
        "OpenPage uses the following third-party components:\n\n" +
        "Open XML SDK (DocumentFormat.OpenXml)\nCopyright (c) .NET Foundation and Contributors. Licensed under the MIT License.\nhttps://github.com/dotnet/Open-XML-SDK\n\n" +
        "System.Drawing.Common\nCopyright (c) .NET Foundation and Contributors. Licensed under the MIT License.\nhttps://github.com/dotnet/runtime\n\n" +
        ".NET runtime and Windows Presentation Foundation (WPF)\nCopyright (c) .NET Foundation and Contributors. Licensed under the MIT License.\nhttps://github.com/dotnet/runtime  https://github.com/dotnet/wpf\n\n" +
        "PdfPig (opening PDF files)\nCopyright (c) UglyToad and PdfPig contributors. Licensed under the Apache License, Version 2.0.\nhttps://github.com/UglyToad/PdfPig  https://www.apache.org/licenses/LICENSE-2.0\n\n" +
        "PDFsharp-WPF (PDF export, saving edited PDFs)\nCopyright (c) 2001-2024 empira Software GmbH, Troisdorf (Cologne Area), Germany. Licensed under the MIT License.\nhttps://github.com/empira/PDFsharp\n\n" +
        "Edit as PDF draws pages with Windows' built-in PDF renderer (Windows.Data.Pdf), part of Windows 10/11; it isn't distributed with OpenPage.\n\n" +
        "MIT License\n\nPermission is hereby granted, free of charge, to any person obtaining a copy of this software and associated " +
        "documentation files (the \"Software\"), to deal in the Software without restriction, including without limitation the rights " +
        "to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit persons to whom " +
        "the Software is furnished to do so, subject to the following conditions:\n\nThe above copyright notice and this permission notice " +
        "shall be included in all copies or substantial portions of the Software.\n\nTHE SOFTWARE IS PROVIDED \"AS IS\", WITHOUT WARRANTY OF " +
        "ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND " +
        "NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN " +
        "AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.\n";

    /// <summary>The Acceptable Use policy (About page link).</summary>
    public const string AcceptableUseUrl = "https://github.com/jlab1201/OpenPage/blob/main/ACCEPTABLE_USE.md";

    private UIElement BuildAboutPage()
    {
        var page = BackstageView.Page("About");
        var head = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 14) };
        // the logo emblem (Assets/logo.png, built from Assets/logo-source.png by tools/make-icon.ps1)
        var icon = new Image
        {
            Source = new System.Windows.Media.Imaging.BitmapImage(new Uri("pack://application:,,,/Assets/logo.png")),
            Height = 64, Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 16, 0)
        };
        RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.HighQuality);
        head.Children.Add(icon);
        var names = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        names.Children.Add(new TextBlock { Text = "OpenPage", FontSize = 26, FontWeight = FontWeights.SemiBold });
        names.Children.Add(BackstageView.Sub("A free word processor and PDF editor. Write documents, then read, edit, convert and merge PDFs.", 13));
        head.Children.Add(names);
        page.Children.Add(head);

        var built = BuildDate();
        var details = new StackPanel { MaxWidth = 760, HorizontalAlignment = HorizontalAlignment.Left };
        details.Children.Add(InfoRow("Version", AppVersion));
        details.Children.Add(InfoRow("Build date", built is DateTime b ? b.ToString("D", CultureInfo.CurrentCulture) : "—"));
        details.Children.Add(InfoRow(".NET runtime", System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription +
                                                     $" ({System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture})"));
        details.Children.Add(InfoRow("Windows", System.Runtime.InteropServices.RuntimeInformation.OSDescription));
        var dataRow = InfoRow("Data folder", Services.AppData.Folder);
        details.Children.Add(dataRow);
        var links = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(130, 0, 0, 4) };
        links.Children.Add(BackstageView.Link("Open folder", () =>
        {
            try { Process.Start(new ProcessStartInfo(Services.AppData.Folder) { UseShellExecute = true }); }
            catch (Exception ex) { Flash("Couldn't open the folder: " + ex.Message); }
        }));
        var help = BackstageView.Link("User guide (F1)", () => { CloseBackstage(); OpenUserGuide(); });
        help.Margin = new Thickness(20, 0, 0, 0);
        links.Children.Add(help);
        details.Children.Add(links);
        page.Children.Add(details);

        page.Children.Add(new Border
        {
            Background = Services.Theme.Brush("BackstageTip"),
            BorderBrush = Services.Theme.Brush("InfoBarInfoBorder"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(0, 14, 0, 14),
            MaxWidth = 760,
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = new TextBlock
            {
                Text = "OpenPage is an independent project. It is not affiliated with, endorsed by or sponsored by any other software " +
                       "maker, and it contains no code from other office suites. All trademarks belong to their respective owners.",
                TextWrapping = TextWrapping.Wrap, FontSize = 12.5,
            },
        });
        // the Acceptable Use policy (ACCEPTABLE_USE.md, also shipped in the zip and the installer); opened through SafeLinks (OpenLink)
        var policy = new StackPanel { MaxWidth = 760, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 14), Tag = "acceptable-use" };
        policy.Children.Add(new TextBlock
        {
            Text = "Use OpenPage only on documents you own or have permission to change. OpenPage never cracks or bypasses passwords.",
            TextWrapping = TextWrapping.Wrap, FontSize = 12.5, Margin = new Thickness(0, 0, 0, 4),
        });
        policy.Children.Add(BackstageView.Link("Acceptable Use policy", () => OpenLink(new Uri(AcceptableUseUrl)))); // MainWindow.Editing.cs: SafeLinks check
        page.Children.Add(policy);
        page.Children.Add(BackstageView.Header("Third-party notices", 4));
        page.Children.Add(new TextBox
        {
            Text = ThirdPartyNotices(),
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Height = 240,
            MaxWidth = 760,
            HorizontalAlignment = HorizontalAlignment.Left,
            FontFamily = new FontFamily("Consolas, Segoe UI"),
            FontSize = 11.5,
            Padding = new Thickness(6),
            BorderBrush = BackstageView.Line,
            Tag = "notices",
        });
        return page;
    }

    #endregion

    #region Options

    private static readonly string[] OptionLanguages =
    {
        "en-US", "en-GB", "en-AU", "en-CA", "en-IN", "en-NZ", "fr-FR", "fr-CA", "fr-BE", "fr-CH", "de-DE", "de-AT", "de-CH",
        "es-ES", "es-MX", "es-US", "it-IT", "pt-BR", "pt-PT", "nl-NL",
    };

    /// <summary>The Options dialog filled from the current settings (also for --backstage options screenshots).</summary>
    public OptionsDialog CreateOptionsDialog(string category = null)
    {
        var m = new OptionsModel
        {
            UserName = CommentAuthor,
            UserInitials = _settings.UserInitials,
            Theme = Services.Theme.Setting,
            PdfOpenMode = _settings.PdfOpenMode ?? "ask",
            ShowRuler = RulerCheck.IsChecked == true,
            Units = _settings.MeasurementUnits ?? "auto",
            SpellCheck = SpellCheckBox.IsChecked == true,
            CustomWords = CustomWords.ToList(),
            ProofingLanguage = _settings.ProofingLanguage,
            Languages = OptionLanguages.Select(t => (t, LanguageName(t))).OrderBy(l => l.Item2).ToList(),
            AutosaveEnabled = _settings.AutosaveEnabled,
            AutosaveMinutes = Math.Clamp(_settings.AutosaveMinutes, 1, 120),
            DefaultSaveFormat = _settings.DefaultSaveFormat ?? "docx",
            DefaultFolder = _settings.DefaultFolder,
            MaxRecent = Math.Clamp(_settings.MaxRecentFiles, 0, 50),
            DefaultFont = string.IsNullOrWhiteSpace(_settings.DefaultFont) ? DocStyles.DefaultFont : _settings.DefaultFont,
            DefaultFontSize = _settings.DefaultFontSize > 0 ? _settings.DefaultFontSize : DocStyles.DefaultSizePt,
            FontNames = FontFamilyBox.ItemsSource as IReadOnlyList<string> ?? Array.Empty<string>(),
            DataFolder = Services.AppData.Folder,
        };
        return new OptionsDialog(m, category);
    }

    private void ShowOptions(string category = null)
    {
        var dlg = CreateOptionsDialog(category);
        dlg.Owner = this;
        if (dlg.ShowDialog() != true) return;
        ApplyOptions(dlg.Model);
        Flash("Options saved");
    }

    /// <summary>Applies File › Options at once and stores them in settings.json.</summary>
    public void ApplyOptions(OptionsModel m)
    {
        _settings.UserName = m.UserName;
        _settings.UserInitials = m.UserInitials;
        _settings.PdfOpenMode = m.PdfOpenMode ?? "ask"; // opening PDF files (MainWindow.Pdf.cs)
        if (Services.Theme.Normalize(m.Theme) != Services.Theme.Setting) SetTheme(m.Theme); // Theme (MainWindow.Theme.cs)
        RulerCheck.IsChecked = m.ShowRuler;
        _settings.ShowRuler = m.ShowRuler;
        _settings.MeasurementUnits = m.Units;
        ApplyUnits();
        SpellCheckBox.IsChecked = m.SpellCheck;
        _settings.SpellCheck = m.SpellCheck;
        if (!m.CustomWords.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(CustomWords)) WriteCustomDictionary(m.CustomWords);
        _settings.ProofingLanguage = m.ProofingLanguage;
        _settings.AutosaveEnabled = m.AutosaveEnabled;
        _settings.AutosaveMinutes = m.AutosaveMinutes;
        ApplyAutosaveSettings();
        _settings.DefaultSaveFormat = m.DefaultSaveFormat;
        _settings.DefaultFolder = m.DefaultFolder;
        _settings.MaxRecentFiles = m.MaxRecent;
        _settings.TrimRecent();
        _settings.DefaultFont = m.DefaultFont;
        _settings.DefaultFontSize = m.DefaultFontSize;
        if (!App.TestMode) _settings.Save();
        if (IsBackstageOpen && _backstage.CurrentPage is string page) ShowBackstagePage(page);
    }

    /// <summary>Startup (InitSession): measurement units and the AutoRecover timer from settings.</summary>
    private void ApplySessionOptions()
    {
        ApplyUnits();
        ApplyAutosaveSettings();
    }

    private void ApplyUnits()
    {
        var metric = (_settings.MeasurementUnits ?? "auto") switch
        {
            "cm" => true,
            "in" => false,
            _ => RegionInfo.CurrentRegion.IsMetric,
        };
        HRuler.Metric = VRuler.Metric = TableUnits.Metric = metric;
        HRuler.InvalidateVisual();
        VRuler.InvalidateVisual();
        UpdateRulers();
    }

    /// <summary>The AutoRecover timer: every AutosaveMinutes (1-120) when AutosaveEnabled.</summary>
    private void ApplyAutosaveSettings()
    {
        if (_autosaveTimer == null)
        {
            _autosaveTimer = new DispatcherTimer();
            _autosaveTimer.Tick += (_, _) => Autosave();
        }
        _autosaveTimer.Interval = TimeSpan.FromMinutes(Math.Clamp(_settings.AutosaveMinutes, 1, 120));
        if (_settings.AutosaveEnabled) _autosaveTimer.Start(); else _autosaveTimer.Stop();
    }

    /// <summary>Rewrites custom.dic from the Options list and reloads it in every editor.</summary>
    private void WriteCustomDictionary(IEnumerable<string> words)
    {
        try
        {
            File.WriteAllLines(CustomDictionaryPath, words.Where(w => !string.IsNullOrWhiteSpace(w)).Select(w => w.Trim()), new System.Text.UnicodeEncoding(false, true));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Flash("Couldn't update the custom dictionary: " + ex.Message);
            return;
        }
        LoadCustomDictionary();
        foreach (var rtb in new[] { Editor, _hfBox, _noteBox, _commentBox }.Where(r => r != null).Distinct())
        {
            try
            {
                var list = SpellCheck.GetCustomDictionaries(rtb);
                list.Remove(CustomDictionaryUri);
                list.Add(CustomDictionaryUri);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException) { }
        }
        ScheduleProofingStatus();
    }

    #endregion

    #region Self-test

    partial void SelfTestBackstage(Action<string, Func<bool>> step, string folder)
    {
        string Text() => DocHelpers.PlainText(Editor.Document);
        List<string> Headings() => DocHelpers.AllParagraphs(Editor.Document.Blocks)
            .Where(p => p.Tag is string t && t.StartsWith("Heading", StringComparison.Ordinal))
            .Select(p => new TextRange(p.ContentStart, p.ContentEnd).Text.Trim()).ToList();
        var shots = Path.GetFullPath(Path.Combine(folder));
        void Shot(string name)
        {
            try
            {
                UpdateLayout();
                var root = (FrameworkElement)Content;
                var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                bmp.Render(root);
                var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
                using var fs = File.Create(Path.Combine(shots, $"backstage_{name}.png"));
                enc.Save(fs);
            }
            catch (Exception) { }
        }
        void Pump() => Dispatcher.Invoke(DispatcherPriority.Background, () => { });

        NewDocument(force: true);
        var saved = (_settings.UserName, _settings.UserInitials, _settings.DefaultFont, _settings.DefaultFontSize, _settings.AutosaveMinutes,
                     _settings.AutosaveEnabled, _settings.MaxRecentFiles, _settings.MeasurementUnits, _settings.RecentFiles.ToList(), _settings.PinnedFiles.ToList());

        step("backstage: File button opens Home, Esc closes", () =>
        {
            FileButton_Click(FileButton, null);
            var opened = IsBackstageOpen && BackstagePage == "Home" && BackstageHost.Visibility == Visibility.Visible;
            Pump();
            var handled = BackstageKey(Key.Escape, ModifierKeys.None) == true;
            return opened && handled && !IsBackstageOpen;
        });
        step("backstage: Alt+F opens, Ctrl+P shows Print, editor shortcuts are blocked", () =>
        {
            var alt = BackstageKey(Key.F, ModifierKeys.Alt) == true && IsBackstageOpen;
            var print = BackstageKey(Key.P, ModifierKeys.Control) == true && BackstagePage == "Print";
            var blocked = BackstageKey(Key.B, ModifierKeys.Control) == true; // Ctrl+B must not bold the hidden text
            var typing = BackstageKey(Key.A, ModifierKeys.None) == false;    // letters go to the page's text boxes
            CloseBackstage();
            var closedNone = BackstageKey(Key.B, ModifierKeys.Control) == null;
            return alt && print && blocked && typing && closedNone;
        });
        step("backstage: every page builds", () =>
        {
            var ok = true;
            foreach (var page in new[] { "Home", "New", "Open", "Info", "SaveAs", "Print", "Export", "About" })
            {
                ShowBackstagePage(page);
                Pump();
                ok &= BackstagePage == page && _backstage.PageContent != null;
                Shot(page.ToLowerInvariant());
            }
            _exportTab = "type";
            ShowBackstagePage("Export");
            Pump();
            Shot("export_type");
            _exportTab = "pdf";
            CloseBackstage();
            return ok && !IsBackstageOpen;
        });
        step("backstage: print preview shows the document's pages", () =>
        {
            NewDocument(force: true);
            Editor.CaretPosition = Editor.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
            Editor.Selection.Text = "Page one";
            Formatting.InsertPageBreak(Editor);
            Editor.CaretPosition = Editor.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
            Editor.Selection.Text = "Page two";
            RepaginateNow(true);
            ShowBackstagePage("Print");
            RefreshPrintPreview(0);
            var count = _printPreview?.PageCount ?? 0;
            _printPreview?.Show(1);
            var second = _printPreview?.CurrentPage == 2;
            _rangeBox.SelectedIndex = 2;
            _pagesBox.Text = "2";
            var sel = SelectedPrintPages(count, out _);
            _rangeBox.SelectedIndex = 1;
            var current = SelectedPrintPages(count, out _);
            Shot("print_pages");
            CloseBackstage();
            _dirty = false;
            return count == 2 && second && sel?.SequenceEqual(new[] { 1 }) == true && current?.SequenceEqual(new[] { 1 }) == true;
        });
        step("backstage: page range parser", () =>
            PrintPageRange.Parse("1-3,5", 10, out _)?.SequenceEqual(new[] { 1, 2, 3, 5 }) == true
            && PrintPageRange.Parse(" 2 , 4-", 6, out _)?.SequenceEqual(new[] { 2, 4, 5, 6 }) == true
            && PrintPageRange.Parse("3,3,1", 5, out _)?.SequenceEqual(new[] { 3, 1 }) == true
            && PrintPageRange.Parse("5-3", 10, out var e1) == null && e1 != null
            && PrintPageRange.Parse("12", 10, out var e2) == null && e2.Contains("10 pages")
            && PrintPageRange.Parse("a-b", 10, out _) == null && PrintPageRange.Parse("", 10, out _) == null
            && PrintPageRange.Parse("2-99", 4, out _)?.SequenceEqual(new[] { 2, 3, 4 }) == true);

        foreach (var t in Templates.All)
        {
            step($"backstage: template '{t.Name}' creates a document", () =>
            {
                var ok = CreateFromTemplate(t, confirm: false) && !_dirty && _path == null && !IsBackstageOpen;
                var text = Text();
                var heads = Headings();
                ok &= t.Id switch
                {
                    "blank" => text.Trim().Length == 0 && Editor.Document.Blocks.Count == 1,
                    "single" => StyleOps.SheetFor(Editor.Document).DefaultParagraph.Props.AfterPt == 0,
                    "letter" => text.Contains("Dear [Recipient Name],") && text.Contains("Sincerely,"),
                    "report" => heads.Take(3).SequenceEqual(new[] { "Introduction", "Background", "Scope" }) && heads.Contains("Conclusion")
                                && Editor.Document.Blocks.OfType<Section>().Any(FieldOps.IsToc) && Text().Contains("Contents"),
                    "resume" => heads.Contains("Experience") && heads.Contains("Education") && heads.Contains("Skills") && Editor.Document.Blocks.OfType<List>().Count() >= 3,
                    "meeting" => heads.SequenceEqual(new[] { "Attendees", "Agenda", "Notes", "Action Items", "Next Meeting" }) && Editor.Document.Blocks.OfType<Table>().Any(),
                    _ => false,
                };
                if (t.Id is "report" or "resume" or "meeting" or "letter")
                {
                    var file = Path.Combine(folder, $"template_{t.Id}.docx");
                    FileFormats.Save(Editor.Document, _page, file, _sourcePackage, _sections, _review);
                    var back = FileFormats.Load(file);
                    var backHeads = DocHelpers.AllParagraphs(back.Doc.Blocks).Count(p => p.Tag is string tag && tag.StartsWith("Heading", StringComparison.Ordinal));
                    ok &= backHeads == heads.Count;
                }
                if (t.Id == "report") Shot("template_report");
                return ok;
            });
        }

        step("backstage: options apply the default font to new documents", () =>
        {
            var m = CreateOptionsDialog().Model;
            m.DefaultFont = "Arial";
            m.DefaultFontSize = 12;
            ApplyOptions(m);
            NewDocument(force: true);
            var docOk = Editor.Document.FontFamily.Source == "Arial" && Math.Abs(Units.PxToPt(Editor.Document.FontSize) - 12) < 0.01;
            Editor.Selection.Text = "Default font text";
            var file = Path.Combine(folder, "options_font.docx");
            FileFormats.Save(Editor.Document, _page, file, _sourcePackage, _sections, _review);
            string styles;
            using (var pkg = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(file, false))
                styles = pkg.MainDocumentPart.StyleDefinitionsPart.Styles.OuterXml;
            var back = FileFormats.Load(file);
            var para = DocHelpers.AllParagraphs(back.Doc.Blocks).First();
            var run = para.Inlines.OfType<Run>().First();
            _dirty = false;
            return docOk && styles.Contains("Arial") && run.FontFamily.Source.StartsWith("Arial") && Math.Abs(Units.PxToPt(run.FontSize) - 12) < 0.01;
        });
        step("backstage: options apply AutoRecover interval, units, recent count, user name and persist", () =>
        {
            var m = CreateOptionsDialog("Save").Model;
            m.AutosaveMinutes = 7;
            m.Units = "cm";
            m.MaxRecent = 3;
            m.UserName = "Options Tester";
            m.UserInitials = "OT";
            _settings.RecentFiles = Enumerable.Range(1, 6).Select(i => Path.Combine(folder, $"r{i}.docx")).ToList();
            ApplyOptions(m);
            var timer = _autosaveTimer != null && _autosaveTimer.Interval == TimeSpan.FromMinutes(7) && _autosaveTimer.IsEnabled;
            var units = HRuler.Metric && TableUnits.Metric;
            var recent = _settings.RecentFiles.Count == 3;
            var user = CommentAuthor == "Options Tester" && CommentInitials == "OT";
            _settings.Save(); // test data folder
            var back = Services.AppSettings.Load();
            var persisted = back.AutosaveMinutes == 7 && back.MeasurementUnits == "cm" && back.MaxRecentFiles == 3 && back.DefaultFont == "Arial"
                            && back.UserName == "Options Tester";
            m.AutosaveEnabled = false;
            ApplyOptions(m);
            var off = !_autosaveTimer.IsEnabled;
            // the dialog shows the applied values
            var dlg = CreateOptionsDialog("Advanced");
            var shown = dlg.Model.MaxRecent == 3 && dlg.Model.DefaultFont == "Arial" && dlg.Model.Units == "cm";
            return timer && units && recent && user && persisted && off && shown;
        });
        step("backstage: options dialog builds every category and commits", () =>
        {
            var dlg = CreateOptionsDialog();
            dlg.Owner = this;
            dlg.Show();
            var ok = true;
            foreach (var c in OptionsDialog.Categories)
            {
                dlg.SelectCategory(c);
                Pump();
                ok &= dlg.CurrentCategory == c;
            }
            ok &= dlg.TryCommit();
            dlg.Close();
            return ok;
        });
        step("backstage: custom dictionary edited in Options", () =>
        {
            var m = CreateOptionsDialog().Model;
            var before = m.CustomWords.ToList();
            m.CustomWords = before.Concat(new[] { "Zorblax" }).ToList();
            ApplyOptions(m);
            var added = CustomWords.Contains("Zorblax") && File.ReadAllText(CustomDictionaryPath).Contains("Zorblax");
            m.CustomWords = before;
            ApplyOptions(m);
            return added && !CustomWords.Contains("Zorblax");
        });
        step("backstage: recent list with pinned documents", () =>
        {
            var a = Path.Combine(folder, "selftest.docx");
            var b = Path.Combine(folder, "complex_edited.docx");
            _settings.MaxRecentFiles = 12;
            _settings.RecentFiles = new List<string> { a, b, Path.Combine(folder, "missing-file.docx") };
            _settings.PinnedFiles = new List<string>();
            TogglePin(b);
            var entries = RecentEntries(12);
            var ok = entries.Count == 3 && entries[0] == (b, true) && entries[1] == (a, false);
            ShowBackstagePage("Home");
            Pump();
            Shot("home_recent");
            ShowBackstagePage("Open");
            Pump();
            Shot("open");
            var rows = FindVisuals<Button>(_backstage).Count(x => x.ToolTip is string tip && tip.EndsWith(".docx"));
            TogglePin(b);
            CloseBackstage();
            return ok && rows >= 3 && _settings.PinnedFiles.Count == 0;
        });

        var sample = Path.GetFullPath(Path.Combine(folder, "..", "sample.docx"));
        if (File.Exists(sample))
        {
            step("backstage: Info properties edit → save (preserve) → reopen; other parts identical", () =>
            {
                OpenFile(sample);
                var originalTitle = GetDocumentProperty("Title");
                ShowBackstagePage("Info");
                Pump();
                SetDocumentProperty("Title", "Backstage Title");
                SetDocumentProperty("Author", "Info Author");
                SetDocumentProperty("Keywords", "alpha; beta");
                var dirty = _dirty;
                Shot("info");
                CloseBackstage();
                var output = Path.Combine(folder, "info_props.docx");
                var ok = SaveTo(output);
                var back = CoreProperties.ReadFile(output);
                ok &= back.Title == "Backstage Title" && back.Author == "Info Author" && back.Keywords == "alpha; beta" && dirty;
                // every other part byte-identical to a save without property edits
                var plain = Path.Combine(folder, "info_plain.docx");
                FileFormats.Save(Editor.Document, _page, plain, _sourcePackage, _sections, _review);
                ok &= SamePartsExceptCore(plain, output, out var diff);
                if (!ok && diff != null) File.WriteAllText(Path.Combine(folder, "info_props_diff.txt"), diff);
                // core.xml keeps the elements that weren't edited
                var orig = CoreProperties.ReadFile(sample);
                ok &= back.Created == orig.Created && back.Get("LastModifiedBy") == orig.Get("LastModifiedBy") && originalTitle == orig.Title;
                OpenFile(output);
                ok &= GetDocumentProperty("Title") == "Backstage Title" && GetDocumentProperty("Author") == "Info Author" && !_dirty;
                return ok;
            });
        }
        step("backstage: new document gets core properties (author, dates) on save", () =>
        {
            NewDocument(force: true);
            Editor.Selection.Text = "New file";
            SetDocumentProperty("Subject", "Fresh subject");
            var output = Path.Combine(folder, "info_new.docx");
            var ok = SaveTo(output);
            var back = CoreProperties.ReadFile(output);
            using (var pkg = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(output, false))
                ok &= pkg.CoreFilePropertiesPart != null && pkg.PackageProperties.Subject == "Fresh subject";
            return ok && back.Subject == "Fresh subject" && back.Author == CommentAuthor && back.Created != null && back.Modified != null;
        });
        step("backstage: Inspect Document removes comments and properties", () =>
        {
            ClearDocumentProperties();
            var cleared = CoreProperties.Fields.Keys.All(k => GetDocumentProperty(k) == null);
            ShowBackstagePage("Info");
            Pump();
            var built = _backstage.PageContent != null;
            CloseBackstage();
            _dirty = false;
            return cleared && built;
        });
        step("backstage: About shows the version and notices", () =>
        {
            ShowBackstagePage("About");
            Pump();
            var texts = FindVisuals<TextBlock>(_backstage).Select(t => t.Text).ToList();
            var notices = FindVisuals<TextBox>(_backstage).FirstOrDefault(t => (string)t.Tag == "notices")?.Text ?? "";
            var asmVersion = typeof(MainWindow).Assembly.GetName().Version;
            Shot("about");
            CloseBackstage();
            return texts.Contains(AppVersion) && AppVersion.StartsWith($"{asmVersion.Major}.{asmVersion.Minor}")
                   && notices.Contains("Open XML SDK") && notices.Contains("MIT")
                   && texts.Any(t => t.Contains("not affiliated with", StringComparison.OrdinalIgnoreCase));
        });
        step("backstage: Close returns to a new blank document", () =>
        {
            Editor.Selection.Text = "x";
            _dirty = false;
            ShowBackstagePage("Info");
            OnBackstageNavigate("Close");
            return !IsBackstageOpen && _path == null && Text().Trim().Length == 0;
        });

        // restore the settings the steps changed
        (_settings.UserName, _settings.UserInitials, _settings.DefaultFont, _settings.DefaultFontSize, _settings.AutosaveMinutes,
         _settings.AutosaveEnabled, _settings.MaxRecentFiles, _settings.MeasurementUnits, _settings.RecentFiles, _settings.PinnedFiles) = saved;
        ApplySessionOptions();
        NewDocument(force: true);
    }

    private static List<T> FindVisuals<T>(DependencyObject root) where T : DependencyObject
    {
        var found = new List<T>();
        void Walk(DependencyObject d)
        {
            if (d is T t) found.Add(t);
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++) Walk(VisualTreeHelper.GetChild(d, i));
        }
        Walk(root);
        return found;
    }

    /// <summary>True when the two packages have the same entries with identical bytes, docProps/core.xml aside.</summary>
    private static bool SamePartsExceptCore(string a, string b, out string diff)
    {
        diff = null;
        using var za = System.IO.Compression.ZipFile.OpenRead(a);
        using var zb = System.IO.Compression.ZipFile.OpenRead(b);
        static byte[] Bytes(System.IO.Compression.ZipArchiveEntry e) { using var s = e.Open(); using var ms = new MemoryStream(); s.CopyTo(ms); return ms.ToArray(); }
        var namesA = za.Entries.Select(e => e.FullName).Where(n => n != "docProps/core.xml").OrderBy(n => n).ToList();
        var namesB = zb.Entries.Select(e => e.FullName).Where(n => n != "docProps/core.xml").OrderBy(n => n).ToList();
        if (!namesA.SequenceEqual(namesB)) { diff = "entries: " + string.Join(",", namesA) + " vs " + string.Join(",", namesB); return false; }
        foreach (var n in namesA)
            if (!Bytes(za.GetEntry(n)).AsSpan().SequenceEqual(Bytes(zb.GetEntry(n))))
            {
                diff = "differs: " + n;
                return false;
            }
        return true;
    }

    #endregion
}
