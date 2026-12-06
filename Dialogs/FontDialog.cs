using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using OpenPage.Document;

using OpenPage.Services;

namespace OpenPage.Dialogs;

/// <summary>Word-style Font dialog. Only properties the user changes are applied, so mixed selections keep their formatting.</summary>
public class FontDialog : Window
{
    private readonly TextBox _fontBox = new() { Margin = new Thickness(0, 4, 0, 2) };
    private readonly ListBox _fontList = new() { Height = 150 };
    private readonly ListBox _styleList = new() { Height = 150 };
    private readonly TextBox _sizeBox = new() { Margin = new Thickness(0, 4, 0, 2) };
    private readonly ListBox _sizeList = new() { Height = 150 };
    private readonly CheckBox _underline = new() { Content = "Underline", IsThreeState = false, Margin = new Thickness(0, 4, 0, 4) };
    private readonly CheckBox _strike = new() { Content = "Strikethrough", Margin = new Thickness(0, 4, 0, 4) };
    private readonly CheckBox _super = new() { Content = "Superscript", Margin = new Thickness(0, 4, 0, 4) };
    private readonly CheckBox _sub = new() { Content = "Subscript", Margin = new Thickness(0, 4, 0, 4) };
    private readonly Border _colorSwatch = new() { Width = 40, Height = 16, BorderBrush = Brushes.Gray, BorderThickness = new Thickness(1) };
    private readonly TextBlock _preview = new() { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };

    private readonly HashSet<string> _changed = new();
    private bool _init = true;
    private Color? _color;

    private static readonly string[] Styles = { "Regular", "Italic", "Bold", "Bold Italic" };

    public FontDialog(RichTextBox editor)
    {
        Title = "Font";
        Width = 520;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        FontFamily = new FontFamily("Segoe UI");

        var fonts = Fonts.SystemFontFamilies.Select(f => f.Source).Distinct().OrderBy(n => n).ToList();
        _fontList.ItemsSource = fonts;
        _styleList.ItemsSource = Styles;
        _sizeList.ItemsSource = Formatting.FontSizes.Select(s => s.ToString("0.#")).ToList();

        // Current selection
        var sel = editor.Selection;
        if (sel.GetPropertyValue(TextElement.FontFamilyProperty) is FontFamily ff) { _fontBox.Text = ff.Source.Split(',')[0]; _fontList.SelectedItem = _fontBox.Text; }
        var bold = sel.GetPropertyValue(TextElement.FontWeightProperty) is FontWeight w ? w.ToOpenTypeWeight() >= 600 : (bool?)null;
        var italic = sel.GetPropertyValue(TextElement.FontStyleProperty) is FontStyle st ? st != FontStyles.Normal : (bool?)null;
        if (bold != null && italic != null) _styleList.SelectedIndex = (bold.Value ? 2 : 0) + (italic.Value ? 1 : 0);
        if (sel.GetPropertyValue(TextElement.FontSizeProperty) is double px) _sizeBox.Text = (Math.Round(Units.PxToPt(px) * 2) / 2).ToString("0.#");
        if (sel.GetPropertyValue(TextElement.ForegroundProperty) is SolidColorBrush fg) _color = fg.Color;
        _underline.IsChecked = Formatting.HasDecoration(editor, TextDecorationLocation.Underline);
        _strike.IsChecked = Formatting.HasDecoration(editor, TextDecorationLocation.Strikethrough);
        var baseline = sel.GetPropertyValue(Inline.BaselineAlignmentProperty);
        _super.IsChecked = baseline is Formatting.Superscript;
        _sub.IsChecked = baseline is BaselineAlignment.Subscript;
        var sample = sel.Text.Trim();
        _preview.Text = sample.Length is > 0 and < 40 && !sample.Contains('\n') ? sample : "AaBbYyZz";

        // Wiring
        _fontList.SelectionChanged += (_, _) => { if (_fontList.SelectedItem is string f) { _fontBox.Text = f; Touch("font"); } };
        _fontBox.TextChanged += (_, _) =>
        {
            var match = fonts.FirstOrDefault(f => f.StartsWith(_fontBox.Text, StringComparison.OrdinalIgnoreCase));
            if (match != null && !_init) _fontList.ScrollIntoView(match);
            Touch("font");
        };
        _styleList.SelectionChanged += (_, _) => Touch("style");
        _sizeList.SelectionChanged += (_, _) => { if (_sizeList.SelectedItem is string s) { _sizeBox.Text = s; Touch("size"); } };
        _sizeBox.TextChanged += (_, _) => Touch("size");
        _underline.Click += (_, _) => Touch("underline");
        _strike.Click += (_, _) => Touch("strike");
        _super.Click += (_, _) => { if (_super.IsChecked == true) _sub.IsChecked = false; Touch("script"); };
        _sub.Click += (_, _) => { if (_sub.IsChecked == true) _super.IsChecked = false; Touch("script"); };

        var colorButton = new Button { Padding = new Thickness(6, 3, 6, 3), Content = _colorSwatch, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 0) };
        colorButton.Click += (_, _) => ColorPalette.Show(colorButton, ColorPalette.FontColors, "Automatic", c => { _color = c ?? Colors.Black; Touch("color"); });

        // Layout
        StackPanel Column(string label, params UIElement[] items)
        {
            var sp = new StackPanel { Margin = new Thickness(0, 0, 10, 0) };
            sp.Children.Add(new TextBlock { Text = label });
            foreach (var i in items) sp.Children.Add(i);
            return sp;
        }
        var lists = new Grid();
        lists.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
        lists.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.2, GridUnitType.Star) });
        lists.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.8, GridUnitType.Star) });
        var styleBox = new TextBlock { Margin = new Thickness(0, 4, 0, 2), Height = 22 };
        var c0 = Column("Font:", _fontBox, _fontList);
        var c1 = Column("Font style:", styleBox, _styleList);
        var c2 = Column("Size:", _sizeBox, _sizeList);
        Grid.SetColumn(c1, 1);
        Grid.SetColumn(c2, 2);
        lists.Children.Add(c0);
        lists.Children.Add(c1);
        lists.Children.Add(c2);

        var effects = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        effects.ColumnDefinitions.Add(new ColumnDefinition());
        effects.ColumnDefinitions.Add(new ColumnDefinition());
        var left = Column("Font color:", colorButton, _underline);
        var right = Column("Effects:", _strike, _super, _sub);
        Grid.SetColumn(right, 1);
        effects.Children.Add(left);
        effects.Children.Add(right);

        var previewBox = new Border
        {
            Height = 64,
            Margin = new Thickness(0, 10, 0, 0),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xCC, 0xCC, 0xCC)),
            BorderThickness = new Thickness(1),
            Background = Brushes.White,
            Child = _preview,
            ClipToBounds = true,
        }.Paper();

        var ok = new Button { Content = "OK", IsDefault = true, Style = (Style)Application.Current.FindResource("DialogButton") };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Style = (Style)Application.Current.FindResource("DialogButton") };
        ok.Click += (_, _) => DialogResult = true;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);

        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(lists);
        root.Children.Add(effects);
        root.Children.Add(new TextBlock { Text = "Preview", Margin = new Thickness(0, 10, 0, 0) });
        root.Children.Add(previewBox);
        root.Children.Add(buttons);
        Content = root;

        _styleList.SelectionChanged += (_, _) => styleBox.Text = _styleList.SelectedItem as string ?? "";
        styleBox.Text = _styleList.SelectedItem as string ?? "";
        _init = false;
        _changed.Clear();
        UpdatePreview();
        Loaded += (_, _) => { if (_fontList.SelectedItem != null) _fontList.ScrollIntoView(_fontList.SelectedItem); _fontBox.Focus(); _fontBox.SelectAll(); };
    }

    private void Touch(string what)
    {
        if (_init) return;
        _changed.Add(what);
        UpdatePreview();
    }

    private double? SizePt => double.TryParse(_sizeBox.Text, out var s) && s is >= 1 and <= 1638 ? s : null;

    private void UpdatePreview()
    {
        try { _preview.FontFamily = new FontFamily(string.IsNullOrWhiteSpace(_fontBox.Text) ? "Segoe UI" : _fontBox.Text); } catch { }
        var style = _styleList.SelectedIndex;
        _preview.FontWeight = style >= 2 ? FontWeights.Bold : FontWeights.Normal;
        _preview.FontStyle = style is 1 or 3 ? FontStyles.Italic : FontStyles.Normal;
        _preview.FontSize = Math.Min(Units.PtToPx(SizePt ?? 11), 48);
        _preview.Foreground = new SolidColorBrush(_color ?? Colors.Black);
        _colorSwatch.Background = new SolidColorBrush(_color ?? Colors.Black);
        var deco = new TextDecorationCollection();
        if (_underline.IsChecked == true) deco.Add(TextDecorations.Underline);
        if (_strike.IsChecked == true) deco.Add(TextDecorations.Strikethrough);
        _preview.TextDecorations = deco;
    }

    /// <summary>Applies the changed properties to the editor's selection as one undo step.</summary>
    public void Apply(RichTextBox editor)
    {
        var sel = editor.Selection;
        editor.BeginChange();
        if (_changed.Contains("font") && !string.IsNullOrWhiteSpace(_fontBox.Text))
            sel.ApplyPropertyValue(TextElement.FontFamilyProperty, new FontFamily(_fontBox.Text.Trim()));
        if (_changed.Contains("style") && _styleList.SelectedIndex >= 0)
        {
            sel.ApplyPropertyValue(TextElement.FontWeightProperty, _styleList.SelectedIndex >= 2 ? FontWeights.Bold : FontWeights.Normal);
            sel.ApplyPropertyValue(TextElement.FontStyleProperty, _styleList.SelectedIndex is 1 or 3 ? FontStyles.Italic : FontStyles.Normal);
        }
        if (_changed.Contains("size") && SizePt is double pt)
            sel.ApplyPropertyValue(TextElement.FontSizeProperty, Units.PtToPx(pt));
        if (_changed.Contains("color") && _color is Color c)
            sel.ApplyPropertyValue(TextElement.ForegroundProperty, new SolidColorBrush(c));
        if (_changed.Contains("underline") && Formatting.HasDecoration(editor, TextDecorationLocation.Underline) != (_underline.IsChecked == true))
            Formatting.ToggleDecoration(editor, TextDecorationLocation.Underline);
        if (_changed.Contains("strike") && Formatting.HasDecoration(editor, TextDecorationLocation.Strikethrough) != (_strike.IsChecked == true))
            Formatting.ToggleDecoration(editor, TextDecorationLocation.Strikethrough);
        if (_changed.Contains("script"))
        {
            var current = sel.GetPropertyValue(Inline.BaselineAlignmentProperty);
            BaselineAlignment target = _super.IsChecked == true ? Formatting.Superscript : _sub.IsChecked == true ? BaselineAlignment.Subscript : BaselineAlignment.Baseline;
            if (!Equals(current, target))
            {
                if (target == BaselineAlignment.Baseline && current is BaselineAlignment b) Formatting.ToggleScript(editor, b);
                else if (target != BaselineAlignment.Baseline) Formatting.ToggleScript(editor, target);
            }
        }
        editor.EndChange();
    }
}
