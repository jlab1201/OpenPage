using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using OpenPage.Document;

using OpenPage.Services;

namespace OpenPage.Dialogs;

/// <summary>Shared look of the small Find/Replace format dialogs.</summary>
internal static class FormatDialogLayout
{
    public static void Setup(Window w, string title)
    {
        w.Title = title;
        w.SizeToContent = SizeToContent.WidthAndHeight;
        w.ResizeMode = ResizeMode.NoResize;
        w.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        w.ShowInTaskbar = false;
        w.FontFamily = new FontFamily("Segoe UI");
    }

    public static StackPanel Buttons(Window w, Action ok)
    {
        var okButton = new Button { Content = "OK", IsDefault = true, Style = (Style)Application.Current.FindResource("DialogButton") };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Style = (Style)Application.Current.FindResource("DialogButton") };
        okButton.Click += (_, _) => { ok(); w.DialogResult = true; };
        var panel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        panel.Children.Add(okButton);
        panel.Children.Add(cancel);
        return panel;
    }

    public static TextBlock Label(string text) => new() { Text = text, Margin = new Thickness(0, 0, 0, 3) };

    public static bool? Tri(CheckBox c) => c.IsChecked;
}

/// <summary>Find Font / Replace Font: every property can be left unspecified (three-state boxes, empty fields).</summary>
public class FindFontDialog : Window
{
    private readonly ComboBox _font = new() { IsEditable = true, Width = 190 };
    private readonly ComboBox _size = new() { IsEditable = true, Width = 70, Margin = new Thickness(12, 0, 0, 0) };
    private readonly CheckBox _bold = Tri("Bold"), _italic = Tri("Italic"), _underline = Tri("Underline"), _strike = Tri("Strikethrough"),
        _super = Tri("Superscript"), _sub = Tri("Subscript");
    private readonly ComboBox _color = new() { Width = 150 };
    private static readonly (string Name, Color? Color)[] ColorChoices =
    {
        ("(not specified)", null), ("Automatic / Black", Colors.Black), ("Red", Color.FromRgb(0xC0, 0, 0)), ("Bright red", Colors.Red),
        ("Blue", Color.FromRgb(0x00, 0x70, 0xC0)), ("Dark blue", Color.FromRgb(0x00, 0x20, 0x60)), ("Green", Color.FromRgb(0x00, 0xB0, 0x50)),
        ("Orange", Color.FromRgb(0xFF, 0xC0, 0x00)), ("Purple", Color.FromRgb(0x70, 0x30, 0xA0)), ("Gray", Color.FromRgb(0x80, 0x80, 0x80)),
    };

    private static CheckBox Tri(string text) => new() { Content = text, IsThreeState = true, IsChecked = null, Margin = new Thickness(0, 3, 18, 3) };

    public FormatSpec Result { get; private set; }

    public FindFontDialog(string title, FormatSpec current)
    {
        FormatDialogLayout.Setup(this, title);
        current ??= new FormatSpec();
        _font.ItemsSource = new[] { "" }.Concat(Fonts.SystemFontFamilies.Select(f => f.Source).Distinct().OrderBy(n => n)).ToList();
        _font.Text = current.FontFamily ?? "";
        _size.ItemsSource = new[] { "" }.Concat(Formatting.FontSizes.Select(s => s.ToString("0.#"))).ToList();
        _size.Text = current.SizePt?.ToString("0.#") ?? "";
        _bold.IsChecked = current.Bold; _italic.IsChecked = current.Italic; _underline.IsChecked = current.Underline;
        _strike.IsChecked = current.Strikethrough; _super.IsChecked = current.Superscript; _sub.IsChecked = current.Subscript;
        _color.ItemsSource = ColorChoices.Select(c => c.Name).ToList();
        var ci = Array.FindIndex(ColorChoices, c => c.Color == current.Color);
        _color.SelectedIndex = ci >= 0 ? ci : 0;

        var root = new StackPanel { Margin = new Thickness(16) };
        var top = new StackPanel { Orientation = Orientation.Horizontal };
        var fontCol = new StackPanel();
        fontCol.Children.Add(FormatDialogLayout.Label("Font:"));
        fontCol.Children.Add(_font);
        var sizeCol = new StackPanel();
        sizeCol.Children.Add(new TextBlock { Text = "Size:", Margin = new Thickness(12, 0, 0, 3) });
        sizeCol.Children.Add(_size);
        top.Children.Add(fontCol);
        top.Children.Add(sizeCol);
        root.Children.Add(top);

        root.Children.Add(new TextBlock { Text = "Font style and effects", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 14, 0, 4) });
        var grid = new UniformGrid3();
        foreach (var c in new[] { _bold, _italic, _underline, _strike, _super, _sub }) grid.Children.Add(c);
        root.Children.Add(grid);
        root.Children.Add(new TextBlock { Text = "A filled box means \"must have\", an empty box \"must not have\", a dimmed box \"either\".",
            Foreground = Theme.Brush("SubtleTextBrush"), FontSize = 11, Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap, MaxWidth = 300, HorizontalAlignment = HorizontalAlignment.Left });
        var colorRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
        colorRow.Children.Add(new TextBlock { Text = "Font color:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
        colorRow.Children.Add(_color);
        root.Children.Add(colorRow);
        root.Children.Add(FormatDialogLayout.Buttons(this, Accept));
        Content = new Border { Child = root }.Bind(Border.BackgroundProperty, SystemColors.WindowBrushKey); // theme (Services/Theme.cs)
    }

    private void Accept()
    {
        var r = new FormatSpec
        {
            HighlightColor = Colors.Yellow,
            FontFamily = string.IsNullOrWhiteSpace(_font.Text) ? null : _font.Text.Trim(),
            SizePt = double.TryParse(_size.Text, out var pt) && pt > 0 ? pt : null,
            Bold = _bold.IsChecked, Italic = _italic.IsChecked, Underline = _underline.IsChecked, Strikethrough = _strike.IsChecked,
            Superscript = _super.IsChecked, Subscript = _sub.IsChecked,
            Color = _color.SelectedIndex > 0 ? ColorChoices[_color.SelectedIndex].Color : null,
        };
        Result = r;
    }

    /// <summary>Two-column wrap of the effect boxes.</summary>
    private sealed class UniformGrid3 : System.Windows.Controls.Primitives.UniformGrid
    {
        public UniformGrid3() { Columns = 2; }
    }
}

/// <summary>Find Paragraph / Replace Paragraph: alignment (unspecified by default).</summary>
public class FindParagraphDialog : Window
{
    private readonly ComboBox _align = new() { Width = 160 };
    private static readonly (string Name, TextAlignment? Value)[] Choices =
        { ("(not specified)", null), ("Left", TextAlignment.Left), ("Centered", TextAlignment.Center), ("Right", TextAlignment.Right), ("Justified", TextAlignment.Justify) };

    public TextAlignment? Result { get; private set; }

    public FindParagraphDialog(string title, TextAlignment? current)
    {
        FormatDialogLayout.Setup(this, title);
        _align.ItemsSource = Choices.Select(c => c.Name).ToList();
        _align.SelectedIndex = Math.Max(0, Array.FindIndex(Choices, c => c.Value == current));
        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(new TextBlock { Text = "General", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) });
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(new TextBlock { Text = "Alignment:", Width = 80, VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(_align);
        root.Children.Add(row);
        root.Children.Add(FormatDialogLayout.Buttons(this, () => Result = Choices[Math.Max(0, _align.SelectedIndex)].Value));
        Content = new Border { Child = root }.Bind(Border.BackgroundProperty, SystemColors.WindowBrushKey); // theme (Services/Theme.cs)
    }
}

/// <summary>Find Style / Replace Style: picks a paragraph style.</summary>
public class FindStyleDialog : Window
{
    private readonly ListBox _list = new() { Width = 260, Height = 220 };
    private readonly TextBlock _description = new() { Foreground = Theme.Brush("SubtleTextBrush"), Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap, MaxWidth = 260 };

    public (string Id, string Name)? Result { get; private set; }

    public FindStyleDialog(string title, IReadOnlyList<(string Id, string Name)> styles, string currentId)
    {
        FormatDialogLayout.Setup(this, title);
        foreach (var s in styles) _list.Items.Add(new ListBoxItem { Content = s.Name, Tag = s });
        _list.SelectedIndex = Math.Max(0, styles.ToList().FindIndex(s => string.Equals(s.Id, currentId, StringComparison.OrdinalIgnoreCase)));
        _list.SelectionChanged += (_, _) => Describe();
        _list.MouseDoubleClick += (_, _) => { Accept(); DialogResult = true; };
        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(FormatDialogLayout.Label(title.StartsWith("Replace") ? "Replace With Style:" : "Find what style:"));
        root.Children.Add(_list);
        root.Children.Add(_description);
        root.Children.Add(FormatDialogLayout.Buttons(this, Accept));
        Content = new Border { Child = root }.Bind(Border.BackgroundProperty, SystemColors.WindowBrushKey); // theme (Services/Theme.cs)
        Describe();
    }

    private void Describe()
    {
        if (_list.SelectedItem is not ListBoxItem { Tag: (string id, string _) }) return;
        var s = DocStyles.Find(id);
        _description.Text = s == null ? "Paragraph style from this document" :
            $"Font: {s.Font}, {s.SizePt:0.#} pt{(s.Bold ? ", Bold" : "")}{(s.Italic ? ", Italic" : "")}, Space after: {s.SpaceAfterPt:0.#} pt";
    }

    private void Accept()
    {
        if (_list.SelectedItem is ListBoxItem { Tag: (string id, string name) }) Result = (id, name);
    }
}

/// <summary>Navigation pane › Options...: Word's "Find Options" dialog.</summary>
public class FindOptionsDialog : Window
{
    private readonly CheckBox _matchCase = Box("Match case"), _whole = Box("Find whole words only"), _wild = Box("Use wildcards"),
        _sounds = Box("Sounds like (English)"), _forms = Box("Find all word forms (English)"), _highlight = Box("Highlight all"),
        _incremental = Box("Incremental find"), _prefix = Box("Match prefix"), _suffix = Box("Match suffix"),
        _punct = Box("Ignore punctuation characters"), _space = Box("Ignore white-space characters");

    private static CheckBox Box(string text) => new() { Content = text, Margin = new Thickness(0, 3, 24, 3) };

    public FindOptionsDialog(FindSettings s)
    {
        FormatDialogLayout.Setup(this, "Find Options");
        _matchCase.IsChecked = s.MatchCase; _whole.IsChecked = s.WholeWord; _wild.IsChecked = s.UseWildcards;
        _highlight.IsChecked = s.HighlightAll; _incremental.IsChecked = s.Incremental; _prefix.IsChecked = s.MatchPrefix;
        _suffix.IsChecked = s.MatchSuffix; _punct.IsChecked = s.IgnorePunctuation; _space.IsChecked = s.IgnoreWhiteSpace;
        _sounds.IsEnabled = _forms.IsEnabled = false;
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        var left = new StackPanel();
        foreach (var c in new[] { _matchCase, _whole, _wild, _sounds, _forms, _highlight, _incremental }) left.Children.Add(c);
        var right = new StackPanel();
        foreach (var c in new[] { _prefix, _suffix }) right.Children.Add(c);
        right.Children.Add(new Border { Height = 24 });
        foreach (var c in new[] { _punct, _space }) right.Children.Add(c);
        Grid.SetColumn(right, 1);
        grid.Children.Add(left);
        grid.Children.Add(right);
        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(grid);
        root.Children.Add(FormatDialogLayout.Buttons(this, () =>
        {
            s.MatchCase = _matchCase.IsChecked == true; s.WholeWord = _whole.IsChecked == true; s.UseWildcards = _wild.IsChecked == true;
            s.HighlightAll = _highlight.IsChecked == true; s.Incremental = _incremental.IsChecked == true; s.MatchPrefix = _prefix.IsChecked == true;
            s.MatchSuffix = _suffix.IsChecked == true; s.IgnorePunctuation = _punct.IsChecked == true; s.IgnoreWhiteSpace = _space.IsChecked == true;
        }));
        Content = new Border { Child = root }.Bind(Border.BackgroundProperty, SystemColors.WindowBrushKey); // theme (Services/Theme.cs)
    }
}
