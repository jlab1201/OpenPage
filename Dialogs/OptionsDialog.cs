using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using OpenPage.Services;

namespace OpenPage.Dialogs;

/// <summary>The values File › Options edits (copied from AppSettings by MainWindow.Backstage.cs and applied back on OK).</summary>
public sealed class OptionsModel
{
    // General
    public string UserName;
    public string UserInitials;
    /// <summary>Theme: "system", "light" or "dark" (Services/Theme.cs).</summary>
    public string Theme = "system";
    /// <summary>Opening PDF files: "ask", "edit" or "convert" (AppSettings.PdfOpenMode).</summary>
    public string PdfOpenMode = "ask";
    // Display
    public bool ShowRuler;
    public string Units = "auto"; // auto / in / cm
    // Proofing
    public bool SpellCheck;
    public List<string> CustomWords = new();
    public string ProofingLanguage;
    public IReadOnlyList<(string Tag, string Name)> Languages = Array.Empty<(string, string)>();
    // Save
    public bool AutosaveEnabled = true;
    public int AutosaveMinutes = 2;
    public string DefaultSaveFormat = "docx";
    public string DefaultFolder;
    // Advanced
    public int MaxRecent = 12;
    public string DefaultFont = "Calibri";
    public double DefaultFontSize = 11;
    public IReadOnlyList<string> FontNames = Array.Empty<string>();
    /// <summary>Data folder shown under Advanced (read only).</summary>
    public string DataFolder;
}

/// <summary>File › Options: Word Options style dialog with categories on the left.</summary>
public class OptionsDialog : Window
{
    public static readonly string[] Categories = { "General", "Display", "Proofing", "Save", "Advanced" };

    private readonly OptionsModel _m;
    private readonly ListBox _nav = new() { BorderThickness = new Thickness(0), Background = Brushes.Transparent, Padding = new Thickness(0, 6, 0, 0) };
    private readonly ContentControl _host = new();
    private readonly Dictionary<string, FrameworkElement> _pages = new();

    // General
    private readonly TextBox _userName = Box(260);
    private readonly TextBox _initials = Box(80);
    private readonly ComboBox _theme = Combo(200);
    private readonly ComboBox _pdfOpen = Combo(260);
    // Display
    private readonly CheckBox _ruler = Check("Show the _ruler");
    private readonly ComboBox _units = Combo(180);
    // Proofing
    private readonly CheckBox _spell = Check("Check _spelling as you type");
    private readonly ListBox _words = new() { Height = 150, Width = 260 };
    private readonly TextBox _newWord = Box(180);
    private readonly ComboBox _language = Combo(260);
    // Save
    private readonly CheckBox _autosave = Check("Save _AutoRecover information every");
    private readonly TextBox _minutes = Box(46);
    private readonly ComboBox _format = Combo(260);
    private readonly TextBox _folder = Box(300);
    // Advanced
    private readonly TextBox _recent = Box(46);
    private readonly ComboBox _font = new() { Width = 200, IsEditable = true, Height = 24, IsTextSearchEnabled = true };
    private readonly ComboBox _size = new() { Width = 64, IsEditable = true, Height = 24 };

    public OptionsDialog(OptionsModel model, string startCategory = null)
    {
        _m = model;
        Title = "OpenPage Options";
        Width = 820;
        Height = 600;
        MinWidth = 640;
        MinHeight = 440;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 12;
        this.Bind(BackgroundProperty, "DialogBackground"); // theme (Services/Theme.cs)

        BuildPages();
        foreach (var c in Categories)
            _nav.Items.Add(new ListBoxItem { Content = c, Padding = new Thickness(14, 7, 10, 7), Tag = c, FontSize = 13 });
        _nav.SelectionChanged += (_, _) =>
        {
            if (_nav.SelectedItem is ListBoxItem { Tag: string c }) _host.Content = _pages[c];
        };
        var start = Array.IndexOf(Categories, startCategory ?? "General");
        _nav.SelectedIndex = Math.Max(0, start);

        var ok = new Button { Content = "OK", IsDefault = true, Style = (Style)Application.Current.FindResource("DialogButton") };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Style = (Style)Application.Current.FindResource("DialogButton") };
        ok.Click += (_, _) => { if (Commit()) DialogResult = true; };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(12) };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);

        var navBorder = new Border
        {
            BorderThickness = new Thickness(0, 0, 1, 0),
            Width = 170,
            Child = _nav,
        }.Bind(Border.BackgroundProperty, "DialogPanelBackground").Bind(Border.BorderBrushProperty, "DividerBrush");
        var scroller = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _host, Padding = new Thickness(22, 14, 22, 14) };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.RowDefinitions.Add(new RowDefinition());
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.Children.Add(navBorder);
        Grid.SetRowSpan(navBorder, 2);
        Grid.SetColumn(scroller, 1);
        grid.Children.Add(scroller);
        var bottom = new Border { BorderThickness = new Thickness(0, 1, 0, 0), Child = buttons }.Bind(Border.BorderBrushProperty, "DividerBrush");
        Grid.SetColumn(bottom, 1);
        Grid.SetRow(bottom, 1);
        grid.Children.Add(bottom);
        Content = grid;
    }

    /// <summary>The edited values (updated by OK).</summary>
    public OptionsModel Model => _m;

    /// <summary>Validates and copies the controls into Model (what OK does; false when a value is invalid).</summary>
    public bool TryCommit() => Commit();

    public string CurrentCategory => (_nav.SelectedItem as ListBoxItem)?.Tag as string;

    public void SelectCategory(string c) => _nav.SelectedIndex = Math.Max(0, Array.IndexOf(Categories, c));

    #region Pages

    private void BuildPages()
    {
        // General
        _userName.Text = _m.UserName;
        _initials.Text = _m.UserInitials ?? "";
        foreach (var setting in new[] { Services.Theme.UseSystem, Services.Theme.Light, Services.Theme.Dark })
            _theme.Items.Add(new ComboBoxItem { Content = Services.Theme.DisplayName(setting), Tag = setting });
        _theme.SelectedItem = _theme.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == Services.Theme.Normalize(_m.Theme)) ?? _theme.Items[0];
        foreach (var (tag, text) in new[] { ("ask", "Ask every time"), ("edit", "Edit as PDF (keep layout)"), ("convert", "Convert to editable document") })
            _pdfOpen.Items.Add(new ComboBoxItem { Content = text, Tag = tag });
        _pdfOpen.SelectedItem = _pdfOpen.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == (_m.PdfOpenMode ?? "ask")) ?? _pdfOpen.Items[0];
        _pages["General"] = Page("General options for working with OpenPage.",
            Section("Your name and appearance",
                Row("_User name:", _userName),
                Row("_Initials:", _initials),
                Note("Comments and tracked changes are marked with this name and these initials. Leave Initials empty to use the initials of the name."),
                Row("_Theme:", _theme),
                Note("Use system setting follows Windows (Settings › Personalization › Colors › Choose your default app mode). The page stays white; View › Switch Modes shows it dark.")),
            Section("Opening PDF files",
                Row("When opening a _PDF:", _pdfOpen),
                Note("Ask every time shows the choice (and resets \"Remember my choice\"). Edit as PDF keeps the file a PDF with its layout; Convert to editable document reflows it into an editable document.")));

        // Display
        _ruler.IsChecked = _m.ShowRuler;
        foreach (var (tag, text) in new[] { ("auto", "Windows region setting"), ("in", "Inches"), ("cm", "Centimeters") })
            _units.Items.Add(new ComboBoxItem { Content = text, Tag = tag });
        _units.SelectedItem = _units.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == (_m.Units ?? "auto")) ?? _units.Items[0];
        _pages["Display"] = Page("Change how document content is displayed on the screen.",
            Section("Page display options", _ruler),
            Section("Measurements",
                Row("Show _measurements in units of:", _units),
                Note("Used by the rulers and by the dialogs that take lengths (table properties, header and footer distances).")));

        // Proofing
        _spell.IsChecked = _m.SpellCheck;
        foreach (var w in _m.CustomWords.OrderBy(w => w, StringComparer.CurrentCultureIgnoreCase)) _words.Items.Add(w);
        var add = SmallButton("_Add");
        add.Click += (_, _) =>
        {
            var word = _newWord.Text.Trim();
            if (word.Length == 0 || word.Contains(' ')) return;
            if (!_words.Items.Cast<string>().Contains(word, StringComparer.OrdinalIgnoreCase)) _words.Items.Add(word);
            _newWord.Clear();
            _newWord.Focus();
        };
        var remove = SmallButton("_Delete");
        remove.Click += (_, _) => { if (_words.SelectedItem != null) _words.Items.Remove(_words.SelectedItem); };
        var removeAll = SmallButton("Delete A_ll");
        removeAll.Click += (_, _) => _words.Items.Clear();
        var wordButtons = new StackPanel { Margin = new Thickness(8, 0, 0, 0) };
        wordButtons.Children.Add(add);
        wordButtons.Children.Add(remove);
        wordButtons.Children.Add(removeAll);
        var addRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        addRow.Children.Add(new Label { Content = "_Word:", Target = _newWord, Padding = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
        addRow.Children.Add(_newWord);
        var dict = new StackPanel { Orientation = Orientation.Horizontal };
        dict.Children.Add(_words);
        dict.Children.Add(wordButtons);
        _language.Items.Add(new ComboBoxItem { Content = "Windows' language", Tag = "" });
        foreach (var (tag, name) in _m.Languages) _language.Items.Add(new ComboBoxItem { Content = name, Tag = tag });
        _language.SelectedItem = _language.Items.Cast<ComboBoxItem>().FirstOrDefault(i => string.Equals((string)i.Tag, _m.ProofingLanguage ?? "", StringComparison.OrdinalIgnoreCase)) ?? _language.Items[0];
        _pages["Proofing"] = Page("Spelling and the custom dictionary.",
            Section("Spelling", _spell,
                Row("Default proofing _language:", _language)),
            Section("Custom dictionary (custom.dic)", addRow, dict,
                Note("Words added with \"Add to Dictionary\" are kept here and never marked as misspelled.")));

        // Save
        _autosave.IsChecked = _m.AutosaveEnabled;
        _minutes.Text = _m.AutosaveMinutes.ToString(CultureInfo.CurrentCulture);
        var auto = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 4) };
        _autosave.Margin = new Thickness(0, 0, 6, 0);
        _autosave.VerticalAlignment = VerticalAlignment.Center;
        auto.Children.Add(_autosave);
        auto.Children.Add(_minutes);
        auto.Children.Add(new TextBlock { Text = " minutes", VerticalAlignment = VerticalAlignment.Center });
        _minutes.IsEnabled = _m.AutosaveEnabled;
        _autosave.Click += (_, _) => _minutes.IsEnabled = _autosave.IsChecked == true;
        foreach (var (tag, text) in new[] { ("docx", "DOCX Document (*.docx)"), ("rtf", "Rich Text Format (*.rtf)"), ("txt", "Plain Text (*.txt)") })
            _format.Items.Add(new ComboBoxItem { Content = text, Tag = tag });
        _format.SelectedItem = _format.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == _m.DefaultSaveFormat) ?? _format.Items[0];
        _folder.Text = _m.DefaultFolder ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var browse = SmallButton("_Browse...");
        browse.Margin = new Thickness(6, 0, 0, 0);
        browse.Click += (_, _) =>
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Default local file location", InitialDirectory = Directory.Exists(_folder.Text) ? _folder.Text : null };
            if (dlg.ShowDialog(this) == true) _folder.Text = dlg.FolderName;
        };
        var folderRow = new StackPanel { Orientation = Orientation.Horizontal };
        folderRow.Children.Add(_folder);
        folderRow.Children.Add(browse);
        _pages["Save"] = Page("Customize how documents are saved.",
            Section("Save documents",
                Row("Save files in this _format:", _format), auto,
                Note("If OpenPage closes unexpectedly, the next start offers to restore the autosaved copy."),
                Row("Default local file _location:", folderRow)));

        // Advanced
        _recent.Text = _m.MaxRecent.ToString(CultureInfo.CurrentCulture);
        _font.ItemsSource = _m.FontNames;
        _font.Text = _m.DefaultFont;
        _size.ItemsSource = Document.Formatting.FontSizes.Select(s => s.ToString("0.#", CultureInfo.CurrentCulture)).ToList();
        _size.Text = _m.DefaultFontSize.ToString("0.#", CultureInfo.CurrentCulture);
        var fontRow = new StackPanel { Orientation = Orientation.Horizontal };
        fontRow.Children.Add(_font);
        fontRow.Children.Add(new TextBlock { Text = "  Size:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 6, 0) });
        fontRow.Children.Add(_size);
        var data = new TextBox { Text = _m.DataFolder ?? "", IsReadOnly = true, BorderThickness = new Thickness(0), Background = Brushes.Transparent, Foreground = Sub, TextWrapping = TextWrapping.Wrap };
        _pages["Advanced"] = Page("Advanced options for working with OpenPage.",
            Section("Display",
                Row("Show this number of Recent _Documents:", _recent),
                Note("0 to 50. File › Home and File › Open list them; pinned documents are always shown.")),
            Section("New documents",
                Row("Default _font for new documents:", fontRow),
                Note("The Normal style of new documents and templates uses this font and size (documents you open keep their own).")),
            Section("Settings", Row("Data folder:", data)));
    }

    private bool Commit()
    {
        if (!int.TryParse(_minutes.Text.Trim(), NumberStyles.Integer, CultureInfo.CurrentCulture, out var minutes) || minutes < 1 || minutes > 120)
            return Invalid("Save", "Enter an AutoRecover interval between 1 and 120 minutes.", _minutes);
        if (!int.TryParse(_recent.Text.Trim(), NumberStyles.Integer, CultureInfo.CurrentCulture, out var recent) || recent < 0 || recent > 50)
            return Invalid("Advanced", "Enter a number of recent documents between 0 and 50.", _recent);
        if (!double.TryParse(_size.Text.Trim(), NumberStyles.Float, CultureInfo.CurrentCulture, out var size) || size < 1 || size > 1638)
            return Invalid("Advanced", "Enter a font size between 1 and 1638 points.", _size);
        if (string.IsNullOrWhiteSpace(_font.Text))
            return Invalid("Advanced", "Enter a font name.", _font);
        if (string.IsNullOrWhiteSpace(_userName.Text))
            return Invalid("General", "Enter a user name.", _userName);

        _m.UserName = _userName.Text.Trim();
        _m.UserInitials = string.IsNullOrWhiteSpace(_initials.Text) ? null : _initials.Text.Trim();
        _m.Theme = (_theme.SelectedItem as ComboBoxItem)?.Tag as string ?? Services.Theme.UseSystem;
        _m.PdfOpenMode = (_pdfOpen.SelectedItem as ComboBoxItem)?.Tag as string ?? "ask";
        _m.ShowRuler = _ruler.IsChecked == true;
        _m.Units = (_units.SelectedItem as ComboBoxItem)?.Tag as string ?? "auto";
        _m.SpellCheck = _spell.IsChecked == true;
        _m.CustomWords = _words.Items.Cast<string>().ToList();
        var lang = (_language.SelectedItem as ComboBoxItem)?.Tag as string;
        _m.ProofingLanguage = string.IsNullOrEmpty(lang) ? null : lang;
        _m.AutosaveEnabled = _autosave.IsChecked == true;
        _m.AutosaveMinutes = minutes;
        _m.DefaultSaveFormat = (_format.SelectedItem as ComboBoxItem)?.Tag as string ?? "docx";
        var folder = _folder.Text.Trim();
        _m.DefaultFolder = folder.Length == 0 || string.Equals(folder, Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), StringComparison.OrdinalIgnoreCase) ? null : folder;
        _m.MaxRecent = recent;
        _m.DefaultFont = _font.Text.Trim();
        _m.DefaultFontSize = Math.Round(size * 2) / 2;
        return true;
    }

    private bool Invalid(string category, string message, Control focus)
    {
        SelectCategory(category);
        MessageBox.Show(this, message, "OpenPage Options", MessageBoxButton.OK, MessageBoxImage.Warning);
        focus.Focus();
        return false;
    }

    #endregion

    #region Layout helpers

    private static Brush Sub => Services.Theme.Brush("SubtleTextBrush");
    private static Brush Rule => Services.Theme.Brush("DividerBrush");

    private static TextBox Box(double width) => new() { Width = width, Height = 24, VerticalContentAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left };
    private static ComboBox Combo(double width) => new() { Width = width, Height = 24, HorizontalAlignment = HorizontalAlignment.Left };
    private static CheckBox Check(string text) => new() { Content = text, Margin = new Thickness(0, 4, 0, 4) };

    private static Button SmallButton(string text) => new() { Content = text, MinWidth = 90, Height = 26, Margin = new Thickness(0, 0, 0, 6), Padding = new Thickness(10, 0, 10, 0) };

    private static FrameworkElement Page(string intro, params UIElement[] sections)
    {
        var panel = new StackPanel { MaxWidth = 620, HorizontalAlignment = HorizontalAlignment.Left };
        panel.Children.Add(new TextBlock { Text = intro, FontSize = 13, Margin = new Thickness(0, 0, 0, 14), TextWrapping = TextWrapping.Wrap });
        foreach (var s in sections) panel.Children.Add(s);
        return panel;
    }

    private static UIElement Section(string header, params UIElement[] content)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 16) };
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        head.Children.Add(new TextBlock { Text = header, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 8, 0) });
        head.Children.Add(new Border { Height = 1, Background = Rule, VerticalAlignment = VerticalAlignment.Center });
        panel.Children.Add(head);
        var body = new StackPanel { Margin = new Thickness(10, 0, 0, 0) };
        foreach (var c in content) body.Children.Add(c);
        panel.Children.Add(body);
        return panel;
    }

    private static UIElement Row(string label, UIElement control)
    {
        var grid = new Grid { Margin = new Thickness(0, 4, 0, 4) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(230) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        var l = new Label { Content = label, Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Center, Target = control as UIElement };
        grid.Children.Add(l);
        Grid.SetColumn(control, 1);
        grid.Children.Add(control);
        return grid;
    }

    private static UIElement Note(string text) =>
        new TextBlock { Text = text, Foreground = Sub, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 6), FontSize = 11.5 };

    #endregion
}
