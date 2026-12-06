using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using OpenPage.Document;

namespace OpenPage.Dialogs;

/// <summary>Word-style Paragraph dialog: alignment, indentation, spacing and line spacing.</summary>
public class ParagraphDialog : Window
{
    private readonly ComboBox _align = Combo("Left", "Centered", "Right", "Justified");
    private readonly TextBox _left = Field();
    private readonly TextBox _right = Field();
    private readonly ComboBox _special = Combo("(none)", "First line", "Hanging");
    private readonly TextBox _by = Field();
    private readonly TextBox _before = Field();
    private readonly TextBox _after = Field();
    private readonly ComboBox _lineRule = Combo("Single", "1.15", "1.5 lines", "Double", "Multiple", "Exactly");
    private readonly TextBox _at = Field();
    private readonly CheckBox _pageBreak = new() { Content = "Page break before", Margin = new Thickness(0, 10, 0, 0) };

    private readonly Dictionary<Control, string> _initial = new();

    private static ComboBox Combo(params string[] items) => new() { ItemsSource = items, Width = 130, Height = 24, Margin = new Thickness(0, 2, 12, 6) };
    private static TextBox Field() => new() { Width = 70, Height = 24, VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 2, 12, 6) };

    private static string Inches(double px) => (px / 96).ToString("0.##", CultureInfo.CurrentCulture) + "\"";
    private static string Points(double px) => Math.Round(Units.PxToPt(px), 1).ToString("0.#", CultureInfo.CurrentCulture) + " pt";

    private static double? Parse(string text)
    {
        var digits = new string(text.Where(ch => char.IsDigit(ch) || ch is '.' or ',' or '-').ToArray());
        return double.TryParse(digits, NumberStyles.Float, CultureInfo.CurrentCulture, out var v) ? v : null;
    }

    public ParagraphDialog(Paragraph p)
    {
        Title = "Paragraph";
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        FontFamily = new FontFamily("Segoe UI");

        _align.SelectedIndex = p.TextAlignment switch { TextAlignment.Center => 1, TextAlignment.Right => 2, TextAlignment.Justify => 3, _ => 0 };
        _left.Text = Inches(p.Margin.Left);
        _right.Text = Inches(p.Margin.Right);
        _special.SelectedIndex = p.TextIndent > 0.5 ? 1 : p.TextIndent < -0.5 ? 2 : 0;
        _by.Text = _special.SelectedIndex == 0 ? "" : Inches(Math.Abs(p.TextIndent));
        _before.Text = Points(p.Margin.Top);
        _after.Text = Points(p.Margin.Bottom);
        if (double.IsNaN(p.LineHeight)) _lineRule.SelectedIndex = 0;
        else if (p.LineStackingStrategy == LineStackingStrategy.BlockLineHeight)
        {
            _lineRule.SelectedIndex = 5;
            _at.Text = Points(p.LineHeight);
        }
        else
        {
            var factor = Math.Round(p.LineHeight / (p.FontSize * DocStyles.SingleLineRatio), 2);
            _lineRule.SelectedIndex = factor switch { 1.15 => 1, 1.5 => 2, 2.0 => 3, _ => 4 };
            _at.Text = factor.ToString("0.##", CultureInfo.CurrentCulture);
        }
        _pageBreak.IsChecked = p.BreakPageBefore;
        _lineRule.SelectionChanged += (_, _) => UpdateAt();
        _special.SelectionChanged += (_, _) => { _by.IsEnabled = _special.SelectedIndex > 0; if (_by.IsEnabled && _by.Text == "") _by.Text = "0.5\""; };
        _by.IsEnabled = _special.SelectedIndex > 0;
        UpdateAt();

        foreach (var c in new Control[] { _align, _left, _right, _special, _by, _before, _after, _lineRule, _at, _pageBreak })
            _initial[c] = Value(c);

        Grid Row(params (string Label, Control Field)[] cells)
        {
            var g = new Grid();
            for (int i = 0; i < cells.Length; i++)
            {
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var label = new TextBlock { Text = cells[i].Label, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 0, 4) };
                Grid.SetColumn(label, i * 2);
                Grid.SetColumn(cells[i].Field, i * 2 + 1);
                g.Children.Add(label);
                g.Children.Add(cells[i].Field);
            }
            return g;
        }
        TextBlock Header(string text) => new() { Text = text, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 12, 0, 6), Foreground = (Brush)Application.Current.FindResource("AccentBrush") };

        var ok = new Button { Content = "OK", IsDefault = true, Style = (Style)Application.Current.FindResource("DialogButton") };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Style = (Style)Application.Current.FindResource("DialogButton") };
        ok.Click += (_, _) => DialogResult = true;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);

        var root = new StackPanel { Margin = new Thickness(16, 4, 16, 16) };
        root.Children.Add(Header("General"));
        root.Children.Add(Row(("Alignment:", _align)));
        root.Children.Add(Header("Indentation"));
        root.Children.Add(Row(("Left:", _left), ("Special:", _special)));
        root.Children.Add(Row(("Right:", _right), ("By:", _by)));
        root.Children.Add(Header("Spacing"));
        root.Children.Add(Row(("Before:", _before), ("Line spacing:", _lineRule)));
        root.Children.Add(Row(("After:", _after), ("At:", _at)));
        root.Children.Add(_pageBreak);
        root.Children.Add(buttons);
        Content = root;
    }

    private void UpdateAt()
    {
        var idx = _lineRule.SelectedIndex;
        _at.IsEnabled = idx >= 4;
        if (idx == 4 && Parse(_at.Text) is not double) _at.Text = "1.15";
        if (idx == 5 && !_at.Text.Contains("pt")) _at.Text = "12 pt";
        if (idx < 4) _at.Text = "";
    }

    private static string Value(Control c) => c switch
    {
        ComboBox cb => cb.SelectedIndex.ToString(),
        TextBox tb => tb.Text,
        CheckBox ch => ch.IsChecked.ToString(),
        _ => "",
    };

    private bool Changed(params Control[] controls) => controls.Any(c => Value(c) != _initial[c]);

    /// <summary>Applies the changed settings to every paragraph in the selection as one undo step.</summary>
    public void Apply(RichTextBox editor)
    {
        editor.BeginChange();
        foreach (var p in DocHelpers.ParagraphsIn(editor.Selection))
        {
            if (Changed(_align))
                p.TextAlignment = _align.SelectedIndex switch { 1 => TextAlignment.Center, 2 => TextAlignment.Right, 3 => TextAlignment.Justify, _ => TextAlignment.Left };

            var m = p.Margin;
            if (Changed(_left) && Parse(_left.Text) is double l) m.Left = Math.Max(0, l * 96);
            if (Changed(_right) && Parse(_right.Text) is double r) m.Right = Math.Max(0, r * 96);
            if (Changed(_before) && Parse(_before.Text) is double b) m.Top = Math.Max(0, Units.PtToPx(b));
            if (Changed(_after) && Parse(_after.Text) is double a) m.Bottom = Math.Max(0, Units.PtToPx(a));
            p.Margin = m;

            if (Changed(_special, _by))
            {
                var by = (Parse(_by.Text) ?? 0) * 96;
                var indent = _special.SelectedIndex switch { 1 => by, 2 => -by, _ => 0 };
                if (indent < 0 && p.Margin.Left < -indent) p.Margin = new Thickness(-indent, p.Margin.Top, p.Margin.Right, p.Margin.Bottom);
                try { p.TextIndent = indent; } catch (ArgumentException) { }
            }

            if (Changed(_lineRule, _at))
            {
                p.ClearValue(Block.LineStackingStrategyProperty);
                switch (_lineRule.SelectedIndex)
                {
                    case 0: p.ClearValue(Paragraph.LineHeightProperty); break;
                    case 1: p.LineHeight = 1.15 * p.FontSize * DocStyles.SingleLineRatio; break;
                    case 2: p.LineHeight = 1.5 * p.FontSize * DocStyles.SingleLineRatio; break;
                    case 3: p.LineHeight = 2.0 * p.FontSize * DocStyles.SingleLineRatio; break;
                    case 4:
                        var f = Math.Clamp(Parse(_at.Text) ?? 1, 0.5, 10);
                        if (f <= 1.0) p.ClearValue(Paragraph.LineHeightProperty);
                        else p.LineHeight = f * p.FontSize * DocStyles.SingleLineRatio;
                        break;
                    case 5:
                        p.LineHeight = Math.Max(1, Units.PtToPx(Parse(_at.Text) ?? 12));
                        p.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
                        break;
                }
            }

            if (Changed(_pageBreak)) DocHelpers.SetPageBreak(p, _pageBreak.IsChecked == true);
        }
        editor.EndChange();
    }
}
