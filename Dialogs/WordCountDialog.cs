using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

using OpenPage.Services;

namespace OpenPage.Dialogs;

/// <summary>The numbers shown by the Word Count dialog.</summary>
public sealed class WordCountNumbers
{
    public int Pages, Words, Characters, CharactersWithSpaces, Paragraphs, Lines;
}

/// <summary>Review › Word Count (and a click on the status bar's word count), like Word's dialog.</summary>
public class WordCountDialog : Window
{
    private readonly Func<bool, WordCountNumbers> _count;
    private readonly CheckBox _include = new() { Content = "Include textboxes, _footnotes and endnotes", Margin = new Thickness(0, 12, 0, 0) };
    private readonly TextBlock[] _values = new TextBlock[6];

    public WordCountNumbers Numbers { get; private set; }

    /// <param name="count">Computes the numbers (argument: include text boxes, footnotes and endnotes).</param>
    public WordCountDialog(Func<bool, WordCountNumbers> count, bool include, bool selection)
    {
        _count = count;
        Title = "Word Count";
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 12;

        var root = new StackPanel { Margin = new Thickness(16, 12, 16, 14), Width = 300 };
        root.Children.Add(new TextBlock { Text = selection ? "Statistics (selection):" : "Statistics:", Margin = new Thickness(0, 0, 0, 6) });
        var grid = new Grid { Margin = new Thickness(12, 0, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var labels = new[] { "Pages", "Words", "Characters (no spaces)", "Characters (with spaces)", "Paragraphs", "Lines" };
        for (int i = 0; i < labels.Length; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var label = new TextBlock { Text = labels[i], Margin = new Thickness(0, 3, 0, 3) };
            _values[i] = new TextBlock { Margin = new Thickness(0, 3, 0, 3), HorizontalAlignment = HorizontalAlignment.Right };
            Grid.SetRow(label, i);
            Grid.SetRow(_values[i], i);
            Grid.SetColumn(_values[i], 1);
            grid.Children.Add(label);
            grid.Children.Add(_values[i]);
        }
        root.Children.Add(grid);
        _include.IsChecked = include;
        _include.Click += (_, _) => Refresh();
        root.Children.Add(_include);
        var close = new Button { Content = "Close", IsDefault = true, IsCancel = true, Style = (Style)Application.Current.FindResource("DialogButton"), HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        close.Click += (_, _) => Close();
        root.Children.Add(close);
        Content = new Border { Child = root }.Bind(Border.BackgroundProperty, SystemColors.WindowBrushKey); // theme (Services/Theme.cs)
        Refresh();
    }

    public bool IncludeNotes => _include.IsChecked == true;

    private void Refresh()
    {
        Numbers = _count(_include.IsChecked == true);
        var n = Numbers;
        var v = new[] { n.Pages, n.Words, n.Characters, n.CharactersWithSpaces, n.Paragraphs, n.Lines };
        for (int i = 0; i < v.Length; i++) _values[i].Text = v[i].ToString("N0");
    }
}

/// <summary>Review › Language › Set Proofing Language: marks text with a language (WPF checks spelling per language).</summary>
public class LanguageDialog : Window
{
    private readonly ListBox _list = new() { Height = 200, Width = 300 };
    private readonly CheckBox _noCheck = new() { Content = "Do _not check spelling or grammar", Margin = new Thickness(0, 10, 0, 0) };
    private readonly CheckBox _detect = new() { Content = "Detect language automatically", Margin = new Thickness(0, 4, 0, 0), IsEnabled = false };

    public string SelectedLanguage { get; private set; }
    public bool NoProofing => _noCheck.IsChecked == true;
    public bool SetAsDefault { get; private set; }

    /// <param name="languages">Tag and whether WPF has a spelling dictionary for it.</param>
    public LanguageDialog(IReadOnlyList<(string Tag, string Name, bool HasSpeller)> languages, string current, bool noProofing, bool selection)
    {
        Title = "Language";
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 12;
        foreach (var l in languages)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(new TextBlock
            {
                Text = l.HasSpeller ? "\uE8FB" : "", FontFamily = (FontFamily)Application.Current.FindResource("IconFont"), FontSize = 11, Width = 18,
                Foreground = Theme.Brush("AccentBrush"), VerticalAlignment = VerticalAlignment.Center,
                ToolTip = l.HasSpeller ? "Spelling dictionary available" : null,
            });
            row.Children.Add(new TextBlock { Text = l.Name });
            _list.Items.Add(new ListBoxItem { Content = row, Tag = l.Tag });
        }
        _list.SelectedIndex = Math.Max(0, languages.ToList().FindIndex(l => string.Equals(l.Tag, current, StringComparison.OrdinalIgnoreCase)));
        _noCheck.IsChecked = noProofing;
        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(new TextBlock { Text = selection ? "Mark selected text as:" : "Mark the document as:", Margin = new Thickness(0, 0, 0, 4) });
        root.Children.Add(_list);
        root.Children.Add(new TextBlock
        {
            Text = "The speller automatically uses dictionaries of the selected language, if available.", TextWrapping = TextWrapping.Wrap,
            MaxWidth = 300, Foreground = Theme.Brush("SubtleTextBrush"), Margin = new Thickness(0, 8, 0, 0),
        });
        root.Children.Add(_noCheck);
        root.Children.Add(_detect);
        var buttons = new DockPanel { Margin = new Thickness(0, 16, 0, 0) };
        var setDefault = new Button { Content = "Set As _Default", Style = (Style)Application.Current.FindResource("DialogButton"), Margin = new Thickness(0) };
        var ok = new Button { Content = "OK", IsDefault = true, Style = (Style)Application.Current.FindResource("DialogButton") };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Style = (Style)Application.Current.FindResource("DialogButton") };
        void Accept() => SelectedLanguage = (_list.SelectedItem as ListBoxItem)?.Tag as string;
        setDefault.Click += (_, _) =>
        {
            Accept();
            var name = (_list.SelectedItem as ListBoxItem)?.Content is StackPanel sp && sp.Children[1] is TextBlock tb ? tb.Text : SelectedLanguage;
            if (App.TestMode || MessageBox.Show(this, $"Do you want to change the default language to {name}?\n\nThe change affects new documents.",
                    "OpenPage", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                SetAsDefault = true;
        };
        ok.Click += (_, _) => { Accept(); DialogResult = true; };
        _list.MouseDoubleClick += (_, _) => { Accept(); DialogResult = true; };
        DockPanel.SetDock(setDefault, Dock.Left);
        buttons.Children.Add(setDefault);
        var right = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        right.Children.Add(ok);
        right.Children.Add(cancel);
        buttons.Children.Add(right);
        root.Children.Add(buttons);
        Content = new Border { Child = root }.Bind(Border.BackgroundProperty, SystemColors.WindowBrushKey); // theme (Services/Theme.cs)
    }
}
