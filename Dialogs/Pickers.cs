using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Documents;
using System.Windows.Media;
using OpenPage.Services;

namespace OpenPage.Dialogs;

internal static class PopupHelper
{
    public static Popup Create(FrameworkElement target, UIElement content)
    {
        var popup = new Popup
        {
            PlacementTarget = target,
            Placement = PlacementMode.Bottom,
            StaysOpen = false,
            AllowsTransparency = true,
            PopupAnimation = PopupAnimation.Fade,
            Child = new Border
            {
                BorderThickness = new Thickness(1),
                Padding = new Thickness(8),
                Margin = new Thickness(0, 0, 6, 6),
                Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 6, ShadowDepth = 2, Opacity = 0.2 },
                Child = content,
            }.Bind(Border.BackgroundProperty, "PaneBackground").Bind(Border.BorderBrushProperty, "MenuBorder").Bind(TextElement.ForegroundProperty, "TextBrush"),
        };
        return popup;
    }

    public static TextBlock Caption(string text) => new()
    {
        Text = text,
        FontWeight = FontWeights.SemiBold,
        Foreground = Theme.Brush("TextBrush"),
        Margin = new Thickness(0, 0, 0, 6),
    };
}

/// <summary>Drop-down color swatches, like Word's font color and highlight menus.</summary>
public static class ColorPalette
{
    private static Color C(string hex) => (Color)ColorConverter.ConvertFromString("#" + hex);

    public static readonly Color[] FontColors =
        new[]
        {
            "FFFFFF", "000000", "E7E6E6", "44546A", "4472C4", "ED7D31", "A5A5A5", "FFC000", "5B9BD5", "70AD47",
            "F2F2F2", "7F7F7F", "D0CECE", "D6DCE4", "D9E2F3", "FBE5D5", "EDEDED", "FFF2CC", "DEEBF6", "E2EFD9",
            "BFBFBF", "404040", "757070", "333F4F", "2F5496", "C55A11", "7B7B7B", "BF8F00", "2E75B5", "538135",
            "C00000", "FF0000", "FFC000", "FFFF00", "92D050", "00B050", "00B0F0", "0070C0", "002060", "7030A0",
        }.Select(C).ToArray();

    public static readonly Color[] HighlightColors =
        new[]
        {
            "FFFF00", "00FF00", "00FFFF", "FF00FF", "0000FF", "FF0000", "00008B", "008B8B",
            "006400", "8B008B", "8B0000", "808000", "A9A9A9", "D3D3D3", "000000",
        }.Select(C).ToArray();

    public static void Show(FrameworkElement target, Color[] colors, string noneLabel, Action<Color?> pick)
    {
        var panel = new StackPanel();
        Popup popup = null;

        var none = new Button
        {
            Content = noneLabel,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(6, 3, 6, 3),
            Margin = new Thickness(0, 0, 0, 6),
            Background = Brushes.Transparent,
            BorderBrush = Theme.Brush("RibbonBorder"),
            Focusable = false,
        };
        none.Click += (_, _) => { popup.IsOpen = false; pick(null); };
        panel.Children.Add(none);

        var grid = new UniformGrid { Columns = colors.Length > 20 ? 10 : 8 };
        foreach (var color in colors)
        {
            var swatch = new Button
            {
                Width = 18,
                Height = 18,
                Margin = new Thickness(2),
                Background = new SolidColorBrush(color),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0xBB, 0xBB, 0xBB)),
                Focusable = false,
                Cursor = Cursors.Hand,
                ToolTip = $"#{color.R:X2}{color.G:X2}{color.B:X2}",
                Template = SwatchTemplate(),
            };
            var c = color;
            swatch.Click += (_, _) => { popup.IsOpen = false; pick(c); };
            grid.Children.Add(swatch);
        }
        panel.Children.Add(grid);

        popup = PopupHelper.Create(target, panel);
        popup.IsOpen = true;
    }

    private static ControlTemplate _swatchTemplate;

    private static ControlTemplate SwatchTemplate()
    {
        if (_swatchTemplate != null) return _swatchTemplate;
        var border = new FrameworkElementFactory(typeof(Border));
        border.Name = "Bd";
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        border.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
        border.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        var template = new ControlTemplate(typeof(Button)) { VisualTree = border };
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BorderBrushProperty, new SolidColorBrush(Color.FromRgb(0xF2, 0x94, 0x36)), "Bd"));
        hover.Setters.Add(new Setter(Border.BorderThicknessProperty, new Thickness(2), "Bd"));
        template.Triggers.Add(hover);
        _swatchTemplate = template;
        return template;
    }
}

/// <summary>Word-style "hover to choose rows × columns" table picker.</summary>
public static class TableGridPicker
{
    private const int Cols = 10, Rows = 8;

    public static void Show(FrameworkElement target, Action<int, int> insert)
    {
        var panel = new StackPanel();
        var caption = PopupHelper.Caption("Insert Table");
        panel.Children.Add(caption);
        var grid = new UniformGrid { Columns = Cols, Rows = Rows };
        var cells = new Border[Rows, Cols];
        Popup popup = null;

        var normal = Theme.IsDark ? Theme.Brush("ControlBorder") : new SolidColorBrush(Color.FromRgb(0xA0, 0xA0, 0xA0));
        var active = new SolidColorBrush(Color.FromRgb(0xF2, 0x94, 0x36));
        var activeFill = new SolidColorBrush(Theme.IsDark ? Color.FromRgb(0x5C, 0x3D, 0x1E) : Color.FromRgb(0xFD, 0xE7, 0xD0));
        var empty = Theme.Brush("InputBackground");

        for (int r = 0; r < Rows; r++)
        {
            for (int c = 0; c < Cols; c++)
            {
                var cell = new Border
                {
                    Width = 18,
                    Height = 18,
                    Margin = new Thickness(1.5),
                    BorderThickness = new Thickness(1),
                    BorderBrush = normal,
                    Background = empty,
                    Cursor = Cursors.Hand,
                };
                int row = r + 1, col = c + 1;
                cell.MouseEnter += (_, _) =>
                {
                    caption.Text = $"{col}×{row} Table";
                    for (int rr = 0; rr < Rows; rr++)
                        for (int cc = 0; cc < Cols; cc++)
                        {
                            var on = rr < row && cc < col;
                            cells[rr, cc].BorderBrush = on ? active : normal;
                            cells[rr, cc].Background = on ? activeFill : empty;
                        }
                };
                cell.MouseLeftButtonUp += (_, _) => { popup.IsOpen = false; insert(row, col); };
                cells[r, c] = cell;
                grid.Children.Add(cell);
            }
        }
        panel.Children.Add(grid);
        popup = PopupHelper.Create(target, panel);
        popup.IsOpen = true;
    }
}

/// <summary>Grid of commonly used symbols.</summary>
public static class SymbolPicker
{
    private const string Symbols =
        "©®™€£¥¢°±×÷≠≈≤≥∞µπΩαβγδθλσΣ√∑∫∂∆→←↑↓↔⇒•…—–§¶½¼¾¹²³‰‘’“”«»¿¡✓✗★☆☐☑♥♦♣♠";

    public static void Show(FrameworkElement target, Action<string> insert)
    {
        var panel = new StackPanel();
        panel.Children.Add(PopupHelper.Caption("Symbols"));
        var grid = new UniformGrid { Columns = 12 };
        Popup popup = null;
        foreach (var ch in Symbols)
        {
            var symbol = ch.ToString();
            var button = new Button
            {
                Content = symbol,
                Width = 30,
                Height = 30,
                FontSize = 16,
                Margin = new Thickness(1),
                Focusable = false,
                Background = Theme.Brush("InputBackground"),
                BorderBrush = Theme.Brush("RibbonBorder"),
                Cursor = Cursors.Hand,
            };
            button.Click += (_, _) => { popup.IsOpen = false; insert(symbol); };
            grid.Children.Add(button);
        }
        panel.Children.Add(grid);
        popup = PopupHelper.Create(target, panel);
        popup.IsOpen = true;
    }
}
