using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using OpenPage.Document.Pdf;
using OpenPage.Document.PdfEdit;
using OpenPage.Services;

namespace OpenPage.Dialogs;

/// <summary>One row of the Merge PDFs list.</summary>
public sealed class PdfMergeEntry : INotifyPropertyChanged
{
    private string _pages = "";
    private string _error;
    private int _number;

    public string Path { get; init; }
    /// <summary>Used instead of the file (the open PDF with unsaved edits).</summary>
    public byte[] Bytes { get; init; }
    public string Password { get; init; }
    public int PageCount { get; init; }
    public string Name => System.IO.Path.GetFileName(Path);
    public string Note { get; init; } = "";
    public string PagesText => PageCount == 1 ? "1 page" : $"{PageCount} pages";
    public Visibility NoteVisibility => string.IsNullOrEmpty(Note) ? Visibility.Collapsed : Visibility.Visible;

    public int Number
    {
        get => _number;
        set { _number = value; Changed(nameof(Number)); }
    }

    /// <summary>The pages to take; blank = all (1-3, 5, 8-). Validated on every change.</summary>
    public string Pages
    {
        get => _pages;
        set
        {
            _pages = value ?? "";
            PdfMerger.TryParseRanges(_pages, PageCount, out var list, out var error);
            Error = error;
            SelectedCount = list?.Count ?? 0;
            Changed(nameof(Pages));
            PagesChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>What is wrong with Pages (null when it is fine).</summary>
    public string Error
    {
        get => _error;
        private set { _error = value; Changed(nameof(Error)); Changed(nameof(ErrorVisibility)); }
    }

    public Visibility ErrorVisibility => string.IsNullOrEmpty(_error) ? Visibility.Collapsed : Visibility.Visible;
    /// <summary>How many pages the range takes (0 when it is invalid).</summary>
    public int SelectedCount { get; private set; }

    internal event EventHandler PagesChanged;
    public event PropertyChangedEventHandler PropertyChanged;
    private void Changed(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public PdfMergeEntry() { SelectedCount = 0; }
    internal void Init() { SelectedCount = PageCount; }

    public PdfMergeInput ToInput() => new() { Path = Path, Bytes = Bytes, Password = Password, Pages = _pages };
}

/// <summary>
/// Merge PDFs: the list of PDF files (Add files, drag them in from Explorer, Remove, Move up / down or drag a row), each with
/// its page count and an optional "Pages" range (blank = all, "1-3, 5, 8-"), and the total. Merge is enabled when the list is
/// usable. The actual merge and the Save As happen in MainWindow.PdfMerge.cs. A password-protected file asks for its
/// password when it is added (PdfPasswordDialog); cancelling skips the file with a note under the list.
/// </summary>
public class PdfMergeDialog : Window
{
    private const string RowXaml =
        "<DataTemplate xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\">" +
        "<Grid Margin=\"2,4\" Background=\"Transparent\" ToolTip=\"{Binding Path}\">" +
        "<Grid.ColumnDefinitions><ColumnDefinition Width=\"26\"/><ColumnDefinition Width=\"*\"/><ColumnDefinition Width=\"74\"/><ColumnDefinition Width=\"150\"/></Grid.ColumnDefinitions>" +
        "<Grid.RowDefinitions><RowDefinition Height=\"Auto\"/><RowDefinition Height=\"Auto\"/></Grid.RowDefinitions>" +
        "<TextBlock Text=\"{Binding Number}\" Foreground=\"{DynamicResource SubtleTextBrush}\" VerticalAlignment=\"Center\"/>" +
        "<StackPanel Grid.Column=\"1\" VerticalAlignment=\"Center\" Margin=\"0,0,8,0\">" +
        "<TextBlock Text=\"{Binding Name}\" TextTrimming=\"CharacterEllipsis\" FontWeight=\"SemiBold\" Foreground=\"{DynamicResource TextBrush}\"/>" +
        "<TextBlock Text=\"{Binding Note}\" Visibility=\"{Binding NoteVisibility}\" FontSize=\"11\" TextTrimming=\"CharacterEllipsis\" Foreground=\"{DynamicResource SubtleTextBrush}\"/>" +
        "</StackPanel>" +
        "<TextBlock Grid.Column=\"2\" Text=\"{Binding PagesText}\" VerticalAlignment=\"Center\" Foreground=\"{DynamicResource TextBrush}\"/>" +
        "<TextBox Grid.Column=\"3\" Height=\"24\" VerticalContentAlignment=\"Center\" Text=\"{Binding Pages, UpdateSourceTrigger=PropertyChanged}\" " +
        "AutomationProperties.Name=\"Pages to take (blank = all)\" ToolTip=\"Pages to take, such as 1-3, 5, 8-. Leave blank for all pages.\"/>" +
        "<TextBlock Grid.Row=\"1\" Grid.Column=\"1\" Grid.ColumnSpan=\"3\" Text=\"{Binding Error}\" Visibility=\"{Binding ErrorVisibility}\" TextWrapping=\"Wrap\" FontSize=\"11.5\" Margin=\"0,3,0,0\" Foreground=\"{DynamicResource ErrorTextBrush}\"/>" +
        "</Grid></DataTemplate>";

    private readonly ListBox _list = new();
    private readonly Button _add, _remove, _up, _down, _merge;
    private readonly TextBlock _total = new() { FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 0) };
    private readonly TextBlock _notes = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(0, 4, 0, 0) };
    private Point _dragStart;
    private PdfMergeEntry _dragEntry;

    public ObservableCollection<PdfMergeEntry> Entries { get; } = new();

    /// <summary>Asks for a file's password (file name, retry); null = cancelled. Default: PdfPasswordDialog.</summary>
    public Func<string, bool, string> PasswordPrompt { get; set; }

    /// <summary>What Add files offers (null: the OpenFileDialog); the self-test sets it.</summary>
    public string[] TestAddFiles { get; set; }

    /// <summary>Notes under the list (files that were skipped and why).</summary>
    public string Notes => _notes.Text;
    public int TotalPages { get; private set; }
    public bool CanMerge => _merge.IsEnabled;
    public string Summary => _total.Text;

    public IReadOnlyList<PdfMergeInput> Inputs => Entries.Select(e => e.ToInput()).ToList();

    public PdfMergeDialog(IEnumerable<PdfMergeEntry> initial = null)
    {
        Title = "Merge PDFs";
        Width = 680;
        Height = 520;
        MinWidth = 520;
        MinHeight = 380;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        FontFamily = new FontFamily("Segoe UI");
        this.Bind(BackgroundProperty, "DialogBackground");
        this.Bind(ForegroundProperty, "TextBrush");
        AllowDrop = true;
        Drop += OnDrop;
        DragOver += OnDragOver;

        var buttonStyle = (Style)Application.Current.FindResource("DialogButton");
        Button B(string text, string name) => new() { Content = text, Style = buttonStyle, Margin = new Thickness(0, 0, 0, 6), MinWidth = 110 };
        _add = B("_Add files...", "Add");
        _remove = B("_Remove", "Remove");
        _up = B("Move _up", "Up");
        _down = B("Move _down", "Down");
        _add.Click += (_, _) => AddFilesInteractive();
        _remove.Click += (_, _) => RemoveSelected();
        _up.Click += (_, _) => MoveSelected(-1);
        _down.Click += (_, _) => MoveSelected(1);
        AutomationProperties.SetName(_add, "Add files");

        _merge = new Button { Content = "Merge", IsDefault = true, Style = buttonStyle, IsEnabled = false };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Style = buttonStyle };
        _merge.Click += (_, _) => { if (CanMerge) DialogResult = true; };

        var hint = new TextBlock
        {
            Text = "Add the PDF files in the order you want them. Drag files here from Explorer, or drag a row to reorder. " +
                   "Under Pages, type the pages to take from a file (such as 1-3, 5, 8-); leave it blank for all pages.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10),
        };

        _list.ItemTemplate = (DataTemplate)XamlReader.Parse(RowXaml);
        _list.ItemsSource = Entries;
        _list.SelectionMode = SelectionMode.Single;
        _list.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        _list.AllowDrop = true;
        _list.Drop += OnDrop;
        _list.DragOver += OnDragOver;
        _list.SetResourceReference(BackgroundProperty, "InputBackground");
        _list.SetResourceReference(BorderBrushProperty, "InputBorder");
        _list.SetResourceReference(ForegroundProperty, "TextBrush");
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
        AutomationProperties.SetName(_list, "PDF files to merge");
        _list.SelectionChanged += (_, _) => Refresh();
        _list.PreviewMouseLeftButtonDown += (_, e) =>
        {
            _dragStart = e.GetPosition(null);
            _dragEntry = e.OriginalSource is DependencyObject d && !InsideTextBox(d) ? EntryAt(d) : null;
        };
        _list.PreviewMouseMove += OnListMouseMove;
        _list.GotKeyboardFocus += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject d && EntryAt(d) is { } entry) _list.SelectedItem = entry; // typing in a row's Pages box selects the row
        };
        _list.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Delete && e.OriginalSource is not TextBox) { RemoveSelected(); e.Handled = true; }
        };
        Entries.CollectionChanged += (_, _) => { Renumber(); Refresh(); };

        var side = new StackPanel { Margin = new Thickness(12, 0, 0, 0) };
        side.Children.Add(_add);
        side.Children.Add(_remove);
        side.Children.Add(_up);
        side.Children.Add(_down);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        buttons.Children.Add(_merge);
        buttons.Children.Add(cancel);

        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition());
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var listBorder = new Border { BorderThickness = new Thickness(1), Child = _list };
        listBorder.SetResourceReference(Border.BorderBrushProperty, "InputBorder");
        _list.BorderThickness = new Thickness(0);
        body.Children.Add(listBorder);
        Grid.SetColumn(side, 1);
        body.Children.Add(side);

        var root = new Grid { Margin = new Thickness(16) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition());
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.Children.Add(hint);
        Grid.SetRow(body, 1);
        root.Children.Add(body);
        Grid.SetRow(_total, 2);
        root.Children.Add(_total);
        _notes.SetResourceReference(ForegroundProperty, "ErrorTextBrush");
        Grid.SetRow(_notes, 3);
        root.Children.Add(_notes);
        Grid.SetRow(buttons, 4);
        root.Children.Add(buttons);
        Content = root;

        if (initial != null) foreach (var e in initial) Insert(Entries.Count, e);
        if (Entries.Count > 0) _list.SelectedIndex = 0;
        Refresh();
        Loaded += (_, _) => (Entries.Count > 0 ? (UIElement)_merge : _add).Focus();
    }

    // ---- the list ----

    private void Insert(int index, PdfMergeEntry e)
    {
        e.Init();
        e.PagesChanged += (_, _) => Refresh();
        Entries.Insert(Math.Clamp(index, 0, Entries.Count), e);
    }

    private void Renumber() { for (int i = 0; i < Entries.Count; i++) Entries[i].Number = i + 1; }

    private PdfMergeEntry EntryAt(DependencyObject d)
    {
        for (; d != null; d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d is ListBoxItem item) return item.DataContext as PdfMergeEntry;
        return null;
    }

    private static bool InsideTextBox(DependencyObject d)
    {
        for (; d != null; d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d is System.Windows.Controls.Primitives.TextBoxBase or System.Windows.Controls.Primitives.ScrollBar) return true;
        return false;
    }

    public void RemoveSelected()
    {
        int i = _list.SelectedIndex;
        if (i < 0) return;
        Entries.RemoveAt(i);
        if (Entries.Count > 0) _list.SelectedIndex = Math.Min(i, Entries.Count - 1);
    }

    public void MoveSelected(int delta)
    {
        int i = _list.SelectedIndex;
        if (i < 0) return;
        Move(i, i + delta);
    }

    /// <summary>Moves the row at from to index to (the row stays selected).</summary>
    public void Move(int from, int to)
    {
        if (from < 0 || from >= Entries.Count) return;
        to = Math.Clamp(to, 0, Entries.Count - 1);
        if (from == to) return;
        var e = Entries[from];
        Entries.Move(from, to);
        _list.SelectedItem = e;
        Refresh();
    }

    /// <summary>Selects a row (for the self-test and keyboard use).</summary>
    public void Select(int index) => _list.SelectedIndex = index;

    private void Refresh()
    {
        int sel = _list.SelectedIndex;
        _remove.IsEnabled = sel >= 0;
        _up.IsEnabled = sel > 0;
        _down.IsEnabled = sel >= 0 && sel < Entries.Count - 1;
        bool valid = Entries.All(e => e.Error == null);
        TotalPages = valid ? Entries.Sum(e => e.SelectedCount) : 0;
        bool oneWithRange = Entries.Count == 1 && !string.IsNullOrWhiteSpace(Entries[0].Pages);
        _merge.IsEnabled = valid && TotalPages > 0 && (Entries.Count >= 2 || oneWithRange);
        _total.Text = Entries.Count == 0
            ? "No files yet."
            : !valid
                ? "Fix the page ranges marked above."
                : $"{Entries.Count} file{(Entries.Count == 1 ? "" : "s")}, {TotalPages} page{(TotalPages == 1 ? "" : "s")} in the merged PDF"
                  + (Entries.Count == 1 && !oneWithRange ? " (add another file, or type a range, to merge)" : "");
    }

    // ---- adding files ----

    private void AddFilesInteractive()
    {
        string[] files = TestAddFiles;
        if (files == null)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Title = "Add PDF files", Filter = "PDF files (*.pdf)|*.pdf", Multiselect = true, CheckFileExists = true };
            if (Entries.Count > 0 && File.Exists(Entries[^1].Path ?? "")) dlg.InitialDirectory = Path.GetDirectoryName(Entries[^1].Path);
            if (dlg.ShowDialog(this) != true) return;
            files = dlg.FileNames;
        }
        AddFiles(files);
    }

    /// <summary>Adds the files after the selected row (or at the end), asking for passwords. Returns how many were added;
    /// skipped files are explained in Notes.</summary>
    public int AddFiles(IEnumerable<string> paths)
    {
        var notes = new List<string>();
        int added = 0;
        int at = _list.SelectedIndex >= 0 ? _list.SelectedIndex + 1 : Entries.Count;
        foreach (var path in paths)
        {
            var name = Path.GetFileName(path);
            if (!string.Equals(Path.GetExtension(path), ".pdf", StringComparison.OrdinalIgnoreCase)) { notes.Add($"Skipped {name}: it isn't a PDF file."); continue; }
            if (!File.Exists(path)) { notes.Add($"Skipped {name}: the file wasn't found."); continue; }
            string password = null;
            int count = 0;
            bool ok = false;
            for (int attempt = 0; ; attempt++)
            {
                try { count = PdfMerger.PageCount(new PdfMergeInput { Path = path, Password = password }); ok = true; break; }
                catch (PdfPasswordException ex)
                {
                    password = AskPassword(name, ex.WrongPassword);
                    if (password == null) { notes.Add($"Skipped {name}: its password wasn't entered."); break; }
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
                {
                    notes.Add($"Skipped {name}: {ex.Message}");
                    break;
                }
            }
            if (!ok) continue;
            Insert(at++, new PdfMergeEntry { Path = Path.GetFullPath(path), Password = password, PageCount = count });
            added++;
        }
        _notes.Text = string.Join("\n", notes);
        if (added > 0) _list.SelectedIndex = at - 1;
        Refresh();
        return added;
    }

    private string AskPassword(string fileName, bool retry)
    {
        if (PasswordPrompt != null) return PasswordPrompt(fileName, retry);
        var dlg = new PdfPasswordDialog(fileName, retry) { Owner = this };
        return dlg.ShowDialog() == true ? dlg.Password : null;
    }

    // ---- drag and drop (files from Explorer; rows within the list) ----

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy
                  : e.Data.GetDataPresent(typeof(PdfMergeEntry)) ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (e.Data.GetDataPresent(typeof(PdfMergeEntry)))
        {
            var entry = (PdfMergeEntry)e.Data.GetData(typeof(PdfMergeEntry));
            int from = Entries.IndexOf(entry);
            var target = e.OriginalSource is DependencyObject d ? EntryAt(d) : null;
            int to = target != null ? Entries.IndexOf(target) : Entries.Count - 1;
            if (from >= 0) Move(from, to);
        }
        else if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            var target = e.OriginalSource is DependencyObject d ? EntryAt(d) : null;
            if (target != null) _list.SelectedItem = target; else _list.SelectedIndex = Entries.Count - 1;
            AddFiles(files.Where(f => File.Exists(f)).OrderBy(f => f, StringComparer.OrdinalIgnoreCase));
        }
    }

    private void OnListMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _dragEntry == null) return;
        var now = e.GetPosition(null);
        if (Math.Abs(now.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(now.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        var entry = _dragEntry;
        _dragEntry = null;
        DragDrop.DoDragDrop(_list, new DataObject(typeof(PdfMergeEntry), entry), DragDropEffects.Move);
    }
}
