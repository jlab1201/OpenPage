using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Shapes;
using OpenPage.Document;

using OpenPage.Services;

namespace OpenPage.Dialogs;

/// <summary>
/// Word's "Modify Style" / "Create New Style from Formatting" dialog: name, type, based on, style for following paragraph,
/// quick formatting (font, size, bold/italic/underline, color, alignment, line spacing, spacing, indent), a preview, the
/// description, "Add to the Styles gallery" and Format ▾ › Font… / Paragraph… (the existing dialogs).
/// </summary>
public class StyleDialog : Window
{
    private readonly StyleSheet _sheet;
    private readonly DocStyle _edit;
    private readonly bool _isNew;
    private readonly TextBox _name = new() { Width = 300, Height = 24, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly ComboBox _type = new() { Width = 300, Height = 24 };
    private readonly ComboBox _basedOn = new() { Width = 300, Height = 24 };
    private readonly ComboBox _next = new() { Width = 300, Height = 24 };
    private readonly ComboBox _font = new() { Width = 170, Height = 24, IsEditable = true };
    private readonly ComboBox _size = new() { Width = 56, Height = 24, IsEditable = true };
    private readonly ToggleButton _bold = Toggle("B", FontWeights.Bold, FontStyles.Normal, false, "Bold");
    private readonly ToggleButton _italic = Toggle("I", FontWeights.Normal, FontStyles.Italic, false, "Italic");
    private readonly ToggleButton _underline = Toggle("U", FontWeights.Normal, FontStyles.Normal, true, "Underline");
    private readonly Border _colorSwatch = new() { Width = 36, Height = 14, BorderBrush = Brushes.Gray, BorderThickness = new Thickness(1) };
    private readonly ToggleButton[] _align = new ToggleButton[4];
    private readonly ToggleButton[] _lines = new ToggleButton[3];
    private readonly CheckBox _gallery = new() { Content = "Add to the Styles gallery", Margin = new Thickness(0, 10, 16, 0) };
    private readonly CheckBox _autoUpdate = new() { Content = "Automatically update", Margin = new Thickness(0, 10, 0, 0), IsEnabled = false };
    private readonly Border _previewBox = new Border { Width = 520, Height = 150, HorizontalAlignment = HorizontalAlignment.Left, Background = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(0xAB, 0xAB, 0xAB)), BorderThickness = new Thickness(1), ClipToBounds = true, Margin = new Thickness(0, 8, 0, 0) }.Paper();
    private readonly TextBlock _description = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0), Foreground = Theme.Brush("SubtleTextBrush"), FontSize = 11.5, MaxWidth = 520 };
    private readonly List<FrameworkElement> _paragraphOnly = new();
    private bool _init = true;

    /// <summary>The edited style (settings to apply: name, based on, next, gallery, own formatting).</summary>
    public DocStyle Result => _edit;

    private static ToggleButton Toggle(string text, FontWeight w, FontStyle s, bool u, string tip) => new()
    {
        Content = new TextBlock { Text = text, FontWeight = w, FontStyle = s, TextDecorations = u ? TextDecorations.Underline : null, FontFamily = new FontFamily("Georgia"), FontSize = 13 },
        Width = 26, Height = 24, Margin = new Thickness(2, 0, 0, 0), ToolTip = tip, Focusable = false,
    };

    /// <param name="style">The style to modify, or for a new style its starting settings (Id null).</param>
    public StyleDialog(StyleSheet sheet, DocStyle style, bool isNew)
    {
        _sheet = sheet;
        _isNew = isNew;
        _edit = style.Clone();
        Title = isNew ? "Create New Style from Formatting" : "Modify Style";
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        FontFamily = new FontFamily("Segoe UI");

        _name.Text = _edit.DisplayName;
        _type.ItemsSource = new[] { "Paragraph", "Character", "Linked (paragraph and character)" };
        _type.SelectedIndex = _edit.IsCharacter ? 1 : _edit.IsLinked ? 2 : 0;
        _type.IsEnabled = isNew;
        FillStyleCombos();
        _font.ItemsSource = Fonts.SystemFontFamilies.Select(f => f.Source).Distinct().OrderBy(n => n).ToList();
        _size.ItemsSource = Formatting.FontSizes.Select(s => s.ToString("0.#")).ToList();
        _gallery.IsChecked = _edit.QFormat;

        string[] alignTips = { "Align Left", "Center", "Align Right", "Justify" };
        string[] alignGeo = { "M1,3 H15 M1,6.5 H10 M1,10 H15 M1,13.5 H10", "M1,3 H15 M4,6.5 H12 M1,10 H15 M4,13.5 H12", "M1,3 H15 M6,6.5 H15 M1,10 H15 M6,13.5 H15", "M1,3 H15 M1,6.5 H15 M1,10 H15 M1,13.5 H15" };
        for (int i = 0; i < 4; i++)
        {
            var index = i;
            _align[i] = new ToggleButton { Content = AlignIcon(alignGeo[i]), Width = 26, Height = 24, Margin = new Thickness(2, 0, 0, 0), ToolTip = alignTips[i], Focusable = false };
            _align[i].Click += (_, _) => { _edit.Props.Align = (TextAlignment)(new[] { 0, 2, 1, 3 }[index] switch { 0 => TextAlignment.Left, 1 => TextAlignment.Right, 2 => TextAlignment.Center, _ => TextAlignment.Justify }); Changed(); };
        }
        string[] lineTips = { "Single Space", "1.5 Space", "Double Space" };
        double[] factors = { 1.0, 1.5, 2.0 };
        for (int i = 0; i < 3; i++)
        {
            var f = factors[i];
            _lines[i] = new ToggleButton { Content = new TextBlock { Text = i == 0 ? "1.0" : i == 1 ? "1.5" : "2.0", FontSize = 10.5 }, Width = 30, Height = 24, Margin = new Thickness(2, 0, 0, 0), ToolTip = lineTips[i], Focusable = false };
            _lines[i].Click += (_, _) => { _edit.Props.LineFactor = f; _edit.Props.LineExactPt = null; Changed(); };
        }

        Button Small(string text, string tip, Action action)
        {
            var b = new Button { Content = new TextBlock { Text = text, FontSize = 10.5 }, MinWidth = 30, Height = 24, Margin = new Thickness(2, 0, 0, 0), ToolTip = tip, Focusable = false, Padding = new Thickness(3, 0, 3, 0) };
            b.Click += (_, _) => { action(); Changed(); };
            return b;
        }
        var colorButton = new Button { Content = _colorSwatch, Height = 24, Padding = new Thickness(5, 0, 5, 0), Margin = new Thickness(6, 0, 0, 0), ToolTip = "Font Color", Focusable = false };
        colorButton.Click += (_, _) => ColorPalette.Show(colorButton, ColorPalette.FontColors, "Automatic", c => { _edit.Props.Color = c ?? Colors.Black; Changed(); });

        _bold.Click += (_, _) => { _edit.Props.Bold = _bold.IsChecked == true; Changed(); };
        _italic.Click += (_, _) => { _edit.Props.Italic = _italic.IsChecked == true; Changed(); };
        _underline.Click += (_, _) => { _edit.Props.Underline = _underline.IsChecked == true; Changed(); };
        _font.SelectionChanged += (_, _) => { if (!_init && _font.SelectedItem is string f) { _edit.Props.Font = f; Changed(); } };
        _font.LostFocus += (_, _) => { if (!_init && !string.IsNullOrWhiteSpace(_font.Text) && _font.Text != Resolved().Font) { _edit.Props.Font = _font.Text.Trim(); Changed(); } };
        _size.SelectionChanged += (_, _) => { if (!_init && _size.SelectedItem is string s && double.TryParse(s, out var pt)) { _edit.Props.SizePt = pt; Changed(); } };
        _size.LostFocus += (_, _) => { if (!_init && double.TryParse(_size.Text, out var pt) && pt is >= 1 and <= 1638 && pt != Resolved().SizePt) { _edit.Props.SizePt = pt; Changed(); } };
        _name.TextChanged += (_, _) => { if (!_init) _edit.Name = _name.Text.Trim(); };
        _basedOn.SelectionChanged += (_, _) => { if (!_init) { _edit.BasedOn = (_basedOn.SelectedItem as ComboBoxItem)?.Tag as string; Changed(); } };
        _next.SelectionChanged += (_, _) => { if (!_init) _edit.Next = (_next.SelectedItem as ComboBoxItem)?.Tag as string; };
        _type.SelectionChanged += (_, _) =>
        {
            if (_init) return;
            _edit.Type = _type.SelectedIndex == 1 ? "character" : "paragraph";
            FillStyleCombos();
            Changed();
        };
        _gallery.Click += (_, _) => _edit.QFormat = _gallery.IsChecked == true;

        // Layout
        Grid Rows(params (string Label, FrameworkElement Field)[] rows)
        {
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(200) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            for (int i = 0; i < rows.Length; i++)
            {
                g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var l = new TextBlock { Text = rows[i].Label, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 3, 0, 3) };
                var f = rows[i].Field;
                f.Margin = new Thickness(0, 3, 0, 3);
                f.HorizontalAlignment = HorizontalAlignment.Left;
                Grid.SetRow(l, i); Grid.SetRow(f, i); Grid.SetColumn(f, 1);
                g.Children.Add(l); g.Children.Add(f);
            }
            return g;
        }
        TextBlock Header(string text) => new() { Text = text, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 4), Foreground = (Brush)Application.Current.FindResource("AccentBrush") };
        Rectangle Sep() => new() { Width = 1, Fill = Theme.Brush("DividerBrush"), Margin = new Thickness(6, 3, 4, 3) };

        var nextRow = Rows(("Style for following paragraph:", _next));
        _paragraphOnly.Add(nextRow);
        var fontRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 0) };
        fontRow.Children.Add(_font);
        fontRow.Children.Add(new FrameworkElementSpacer(4));
        fontRow.Children.Add(_size);
        fontRow.Children.Add(new FrameworkElementSpacer(6));
        fontRow.Children.Add(_bold);
        fontRow.Children.Add(_italic);
        fontRow.Children.Add(_underline);
        fontRow.Children.Add(colorButton);
        var paraRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
        foreach (var b in _align) paraRow.Children.Add(b);
        paraRow.Children.Add(Sep());
        foreach (var b in _lines) paraRow.Children.Add(b);
        paraRow.Children.Add(Sep());
        paraRow.Children.Add(Small("↑+", "Increase Paragraph Spacing", () => { var r = Resolved(); _edit.Props.BeforePt = (r.BeforePt ?? 0) + 6; _edit.Props.AfterPt = (r.AfterPt ?? 0) + 6; }));
        paraRow.Children.Add(Small("↓−", "Decrease Paragraph Spacing", () => { var r = Resolved(); _edit.Props.BeforePt = Math.Max(0, (r.BeforePt ?? 0) - 6); _edit.Props.AfterPt = Math.Max(0, (r.AfterPt ?? 0) - 6); }));
        paraRow.Children.Add(Sep());
        paraRow.Children.Add(Small("⇤", "Decrease Indent", () => { var r = Resolved(); _edit.Props.IndLeft = Math.Max(0, (r.IndLeft ?? 0) - 48); }));
        paraRow.Children.Add(Small("⇥", "Increase Indent", () => { var r = Resolved(); _edit.Props.IndLeft = (r.IndLeft ?? 0) + 48; }));
        _paragraphOnly.Add(paraRow);

        var format = new Button { Content = "Format ▾", Style = (Style)Application.Current.FindResource("DialogButton"), Margin = new Thickness(0) };
        format.Click += (_, _) =>
        {
            var menu = new ContextMenu { PlacementTarget = format, Placement = PlacementMode.Top };
            var font = new MenuItem { Header = "Font..." };
            font.Click += (_, _) => FontFromDialog();
            var para = new MenuItem { Header = "Paragraph...", IsEnabled = !_edit.IsCharacter };
            para.Click += (_, _) => ParagraphFromDialog();
            menu.Items.Add(font);
            menu.Items.Add(para);
            menu.IsOpen = true;
        };
        var ok = new Button { Content = "OK", IsDefault = true, Style = (Style)Application.Current.FindResource("DialogButton") };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Style = (Style)Application.Current.FindResource("DialogButton") };
        ok.Click += (_, _) =>
        {
            var name = _name.Text.Trim();
            var clash = _sheet.FindByName(name);
            if (name.Length == 0 || clash != null && clash.Id != style.Id)
            {
                if (!App.TestMode) MessageBox.Show(this, name.Length == 0 ? "Please enter a name for the style." : "That style name already exists.", "OpenPage", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (!_edit.DisplayName.Equals(name, StringComparison.Ordinal)) _edit.Name = name;
            DialogResult = true;
        };
        var buttons = new DockPanel { Margin = new Thickness(0, 14, 0, 0), LastChildFill = false };
        DockPanel.SetDock(format, Dock.Left);
        buttons.Children.Add(format);
        DockPanel.SetDock(cancel, Dock.Right);
        DockPanel.SetDock(ok, Dock.Right);
        buttons.Children.Add(cancel);
        buttons.Children.Add(ok);
        var checks = new StackPanel { Orientation = Orientation.Horizontal };
        checks.Children.Add(_gallery);
        checks.Children.Add(_autoUpdate);
        var scope = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
        scope.Children.Add(new RadioButton { Content = "Only in this document", IsChecked = true, Margin = new Thickness(0, 0, 16, 0) });
        scope.Children.Add(new RadioButton { Content = "New documents based on this template", IsEnabled = false });

        var root = new StackPanel { Margin = new Thickness(16, 4, 16, 16) };
        root.Children.Add(Header("Properties"));
        root.Children.Add(Rows(("Name:", _name), ("Style type:", _type), ("Style based on:", _basedOn)));
        root.Children.Add(nextRow);
        root.Children.Add(Header("Formatting"));
        root.Children.Add(fontRow);
        root.Children.Add(paraRow);
        root.Children.Add(_previewBox);
        root.Children.Add(_description);
        root.Children.Add(checks);
        root.Children.Add(scope);
        root.Children.Add(buttons);
        Content = root;
        _init = false;
        Changed();
        Loaded += (_, _) => { _name.Focus(); _name.SelectAll(); };
    }

    private sealed class FrameworkElementSpacer : FrameworkElement
    {
        public FrameworkElementSpacer(double w) { Width = w; }
    }

    private static Path AlignIcon(string data) => new()
    {
        Data = Geometry.Parse(data), Stroke = Theme.Brush("IconBrush"), StrokeThickness = 1.2, Width = 16, Height = 16, Stretch = Stretch.None,
    };

    private void FillStyleCombos()
    {
        var wasInit = _init;
        _init = true;
        ComboBoxItem Item(DocStyle s) => new() { Content = s == null ? "(no style)" : s.DisplayName, Tag = s?.Id };
        var bases = _sheet.Styles.Where(s => s.Type == _edit.Type && s.Id != _edit.Id && !_sheet.Chain(s).Contains(_edit) && !s.Hidden)
                                 .OrderBy(s => s.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToList();
        _basedOn.Items.Clear();
        _basedOn.Items.Add(Item(null));
        foreach (var s in bases) _basedOn.Items.Add(Item(s));
        _basedOn.SelectedItem = _basedOn.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == _edit.BasedOn) ?? _basedOn.Items[0];
        _next.Items.Clear();
        _next.Items.Add(Item(null).With(i => i.Content = _isNew ? "(this style)" : _edit.DisplayName));
        foreach (var s in _sheet.Styles.Where(s => s.IsParagraph && !s.Hidden && s.Id != _edit.Id).OrderBy(s => s.DisplayName, StringComparer.CurrentCultureIgnoreCase))
            _next.Items.Add(Item(s));
        _next.SelectedItem = _next.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == _edit.Next) ?? _next.Items[0];
        _init = wasInit;
    }

    /// <summary>Effective formatting of the edited style (its base resolved from the sheet + its own settings).</summary>
    private StyleProps Resolved()
    {
        var baseStyle = _edit.BasedOn != null ? _sheet.Find(_edit.BasedOn) : null;
        var p = baseStyle != null ? _sheet.Resolve(baseStyle) : _edit.IsCharacter ? new StyleProps() : _sheet.Defaults.Clone();
        if (_edit.IsCharacter)
        {
            var para = _sheet.Resolve(_sheet.DefaultParagraph);
            return para.Merge(p).Merge(_edit.Props);
        }
        return p.Merge(_edit.Props);
    }

    private void Changed()
    {
        if (_init) return;
        _init = true;
        var r = Resolved();
        var look = StyleOps.LookOf(r, false);
        _font.Text = look.Font;
        _size.Text = Math.Round(Units.PxToPt(look.SizePx) * 2) / 2 is double pt ? pt.ToString("0.#") : "";
        _bold.IsChecked = look.Weight == FontWeights.Bold;
        _italic.IsChecked = look.Style == FontStyles.Italic;
        _underline.IsChecked = look.Underline;
        _colorSwatch.Background = new SolidColorBrush(look.Foreground);
        for (int i = 0; i < 4; i++) _align[i].IsChecked = look.Align == (new[] { TextAlignment.Left, TextAlignment.Center, TextAlignment.Right, TextAlignment.Justify })[i];
        var factor = r.LineExactPt != null ? -1 : r.LineFactor ?? 1;
        _lines[0].IsChecked = factor >= 0 && factor < 1.25;
        _lines[1].IsChecked = Math.Abs(factor - 1.5) < 0.01;
        _lines[2].IsChecked = Math.Abs(factor - 2) < 0.01;
        foreach (var e in _paragraphOnly) e.IsEnabled = !_edit.IsCharacter;
        _init = false;
        UpdatePreview(look);
        _description.Text = StyleOps.Describe(_sheet, _edit);
    }

    private void UpdatePreview(StyleLook look)
    {
        var gray = new SolidColorBrush(Color.FromRgb(0xA6, 0xA6, 0xA6));
        TextBlock Filler(string label) => new()
        {
            Text = string.Concat(Enumerable.Repeat(label + " ", 6)).Trim(), Foreground = gray, FontSize = 8.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 2),
        };
        var sample = new TextBlock
        {
            Text = _edit.IsCharacter ? "Sample Text Sample Text Sample Text" : "Sample Text Sample Text Sample Text Sample Text Sample Text Sample Text Sample Text",
            FontFamily = new FontFamily(look.Font),
            FontSize = Math.Min(look.SizePx, 26),
            FontWeight = look.Weight,
            FontStyle = look.Style,
            Foreground = new SolidColorBrush(look.Foreground),
            TextDecorations = look.Underline ? TextDecorations.Underline : null,
            TextAlignment = _edit.IsCharacter ? TextAlignment.Left : look.Align,
            TextWrapping = TextWrapping.Wrap,
            Margin = _edit.IsCharacter ? new Thickness(0, 4, 0, 4) : new Thickness(Math.Min(look.Left, 120) * 0.6, Math.Min(look.Top, 20) * 0.6 + 2, look.Right * 0.6, Math.Min(look.Bottom, 20) * 0.6 + 2),
        };
        var panel = new StackPanel { Margin = new Thickness(12, 8, 12, 8) };
        panel.Children.Add(Filler("Previous Paragraph"));
        panel.Children.Add(sample);
        panel.Children.Add(Filler("Following Paragraph"));
        _previewBox.Child = panel;
    }

    /// <summary>A scratch editor holding one paragraph with the style's look (so the existing dialogs can be reused).</summary>
    private (RichTextBox Box, Paragraph Para, Run Run) Scratch()
    {
        var look = StyleOps.LookOf(Resolved(), false);
        var run = new Run("Sample");
        var para = new Paragraph(run)
        {
            FontFamily = new FontFamily(look.Font), FontSize = look.SizePx, FontWeight = look.Weight, FontStyle = look.Style,
            Foreground = new SolidColorBrush(look.Foreground), TextAlignment = look.Align,
            Margin = new Thickness(look.Left, look.Top, look.Right, look.Bottom),
        };
        try { para.TextIndent = look.TextIndent; } catch (ArgumentException) { }
        if (!double.IsNaN(look.LineHeight)) { para.LineHeight = look.LineHeight; if (look.ExactLine) para.LineStackingStrategy = LineStackingStrategy.BlockLineHeight; }
        if (look.Underline) run.TextDecorations = TextDecorations.Underline;
        var doc = DocHelpers.CreateDocument();
        doc.Blocks.Add(para);
        var box = new RichTextBox(doc);
        box.SelectAll();
        return (box, para, run);
    }

    private void FontFromDialog()
    {
        var (box, _, run) = Scratch();
        var before = StyleOps.LookOf(Resolved(), false);
        var dlg = new FontDialog(box) { Owner = this };
        if (dlg.ShowDialog() != true) return;
        dlg.Apply(box);
        var r = box.Document.Blocks.FirstBlock is Paragraph p && p.Inlines.FirstInline is Run first ? first : run;
        var font = r.FontFamily?.Source?.Split(',')[0].Trim();
        if (!string.Equals(font, before.Font, StringComparison.OrdinalIgnoreCase)) _edit.Props.Font = font;
        if (Math.Abs(r.FontSize - before.SizePx) > 0.05) _edit.Props.SizePt = Math.Round(Units.PxToPt(r.FontSize) * 2) / 2;
        if (r.FontWeight != before.Weight) _edit.Props.Bold = r.FontWeight.ToOpenTypeWeight() >= 600;
        if (r.FontStyle != before.Style) _edit.Props.Italic = r.FontStyle != FontStyles.Normal;
        if ((r.Foreground as SolidColorBrush)?.Color is Color c && c != before.Foreground) _edit.Props.Color = c;
        var u = r.TextDecorations?.Any(d => d.Location == TextDecorationLocation.Underline) == true;
        var s = r.TextDecorations?.Any(d => d.Location == TextDecorationLocation.Strikethrough) == true;
        if (u != before.Underline) _edit.Props.Underline = u;
        if (s != before.Strike) _edit.Props.Strike = s;
        Changed();
    }

    private void ParagraphFromDialog()
    {
        var (box, para, _) = Scratch();
        var before = StyleOps.LookOf(Resolved(), false);
        var dlg = new ParagraphDialog(para) { Owner = this };
        if (dlg.ShowDialog() != true) return;
        dlg.Apply(box);
        if (para.TextAlignment != before.Align) _edit.Props.Align = para.TextAlignment;
        if (Math.Abs(para.Margin.Top - before.Top) > 0.05) _edit.Props.BeforePt = Math.Round(Units.PxToPt(para.Margin.Top) * 2) / 2;
        if (Math.Abs(para.Margin.Bottom - before.Bottom) > 0.05) _edit.Props.AfterPt = Math.Round(Units.PxToPt(para.Margin.Bottom) * 2) / 2;
        if (Math.Abs(para.Margin.Left - before.Left) > 0.05) _edit.Props.IndLeft = para.Margin.Left;
        if (Math.Abs(para.Margin.Right - before.Right) > 0.05) _edit.Props.IndRight = para.Margin.Right;
        if (Math.Abs(para.TextIndent - before.TextIndent) > 0.05) _edit.Props.IndFirst = para.TextIndent;
        var lineChanged = double.IsNaN(para.LineHeight) != double.IsNaN(before.LineHeight) || !double.IsNaN(para.LineHeight) && Math.Abs(para.LineHeight - before.LineHeight) > 0.05;
        if (lineChanged)
        {
            if (double.IsNaN(para.LineHeight)) { _edit.Props.LineFactor = 1.0; _edit.Props.LineExactPt = null; }
            else if (para.LineStackingStrategy == LineStackingStrategy.BlockLineHeight) { _edit.Props.LineExactPt = Math.Round(Units.PxToPt(para.LineHeight) * 2) / 2; _edit.Props.LineFactor = null; }
            else { _edit.Props.LineFactor = Math.Round(para.LineHeight / (para.FontSize * DocStyles.SingleLineRatio) * 100) / 100; _edit.Props.LineExactPt = null; }
        }
        Changed();
    }

    /// <summary>Self-test: sets fields as a user would.</summary>
    public void SetForTest(string name = null, double? sizePt = null, Color? color = null, bool? bold = null, string basedOn = null)
    {
        if (name != null) _name.Text = name;
        if (sizePt != null) _edit.Props.SizePt = sizePt;
        if (color != null) _edit.Props.Color = color;
        if (bold != null) _edit.Props.Bold = bold;
        if (basedOn != null) _edit.BasedOn = basedOn;
        Changed();
    }
}

internal static class ObjectExtensions
{
    public static T With<T>(this T o, Action<T> a) { a(o); return o; }
}
