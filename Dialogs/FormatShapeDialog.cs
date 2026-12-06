using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using OpenPage.Document;
using OpenPage.Document.Shapes;

namespace OpenPage.Dialogs;

/// <summary>
/// Word's Format Shape pane as a dialog (MainWindow.Shapes.cs): Fill &amp; Line (no fill / solid / gradient, colors; no line /
/// solid line, color, width, dash type, arrows), Effects (shadow, glow), Text Box (vertical alignment, text direction, internal
/// margins, wrap) and Size (height, width, rotation).
/// </summary>
public sealed class FormatShapeDialog : TableDialog
{
    private static readonly (string Value, string Label)[] DashTypes =
        { ("solid", "Solid"), ("sysDot", "Round Dot"), ("sysDash", "Square Dot"), ("dash", "Dash"), ("dashDot", "Dash Dot"), ("lgDash", "Long Dash"), ("lgDashDot", "Long Dash Dot") };
    private static readonly (string Value, string Label)[] Ends =
        { ("none", "None"), ("triangle", "Arrow"), ("arrow", "Open Arrow"), ("stealth", "Stealth Arrow"), ("diamond", "Diamond"), ("oval", "Oval") };
    private static readonly (string Value, string Label)[] Anchors = { ("t", "Top"), ("ctr", "Middle"), ("b", "Bottom") };
    private static readonly (string Value, string Label)[] Directions = { ("horz", "Horizontal"), ("vert", "Rotate all text 90°"), ("vert270", "Rotate all text 270°") };

    private readonly ShapeInfo _initial;
    private readonly RadioButton _noFill, _solidFill, _gradFill, _noLine, _solidLine;
    private readonly Button _fillColor, _fillColor2, _lineColor, _glowColor;
    private readonly TextBox _gradAngle, _lineWidth, _glowSize, _lIns, _tIns, _rIns, _bIns, _height, _width, _rotation;
    private readonly ComboBox _dash, _head, _tail, _anchor, _direction;
    private readonly CheckBox _shadow, _wrap;
    private Color _fill, _fill2, _line, _glow;

    public ShapeInfo Result { get; private set; }
    public double ResultWidth { get; private set; }
    public double ResultHeight { get; private set; }
    public double ResultRotation { get; private set; }

    /// <param name="tab">0 Fill &amp; Line, 1 Effects, 2 Text Box, 3 Size.</param>
    public FormatShapeDialog(ShapeInfo shape, double width, double height, double rotation, int tab = 0) : base("Format Shape")
    {
        _initial = shape;
        var s = shape;
        _fill = s.Fill.Kind == ShapeFillKind.None ? ShapeDefaults.Accent : s.Fill.Color;
        _fill2 = s.Fill.Kind == ShapeFillKind.Gradient ? s.Fill.Color2 : Colors.White;
        _line = s.Line.None ? ShapeDefaults.Outline : s.Line.Color;
        _glow = s.Effects.GlowRadius > 0 ? s.Effects.GlowColor : ShapeDefaults.Accent;
        int Index((string Value, string Label)[] items, string v) => Math.Max(0, Array.FindIndex(items, x => x.Value == v));
        string[] Labels((string, string)[] items) => items.Select(x => x.Item2).ToArray();
        static string Pt(double px) => Units.PxToPt(px).ToString("0.##", CultureInfo.CurrentCulture) + " pt";

        // ---- Fill & Line ----
        _noFill = Radio("No fill", "fill", s.Fill.Kind == ShapeFillKind.None);
        _solidFill = Radio("Solid fill", "fill", s.Fill.Kind == ShapeFillKind.Solid);
        _gradFill = Radio("Gradient fill", "fill", s.Fill.Kind == ShapeFillKind.Gradient);
        _fillColor = ColorButton(() => _fill, c => _fill = c);
        _fillColor2 = ColorButton(() => _fill2, c => _fill2 = c);
        _gradAngle = Box(s.Fill.Angle.ToString("0", CultureInfo.CurrentCulture) + "°", 60);
        _noLine = Radio("No line", "line", s.Line.None);
        _solidLine = Radio("Solid line", "line", !s.Line.None);
        _lineColor = ColorButton(() => _line, c => _line = c);
        _lineWidth = Box(Pt(Units.EmuToPx(s.Line.Width)), 70);
        _dash = Combo(Index(DashTypes, s.Line.Dash), Labels(DashTypes));
        _head = Combo(Index(Ends, s.Line.Head), Labels(Ends));
        _tail = Combo(Index(Ends, s.Line.Tail), Labels(Ends));
        var fillLine = new StackPanel { Margin = new Thickness(10) };
        fillLine.Children.Add(Heading("Fill"));
        fillLine.Children.Add(Row(_noFill, _solidFill, _gradFill));
        fillLine.Children.Add(Row(Fixed(Label("Color"), 90), _fillColor, Label("  Gradient to "), _fillColor2, Label("  Angle "), _gradAngle));
        fillLine.Children.Add(Heading("Line"));
        fillLine.Children.Add(Row(_noLine, _solidLine));
        fillLine.Children.Add(Row(Fixed(Label("Color"), 90), _lineColor));
        fillLine.Children.Add(Row(Fixed(Label("Width"), 90), _lineWidth));
        fillLine.Children.Add(Row(Fixed(Label("Dash type"), 90), _dash));
        fillLine.Children.Add(Row(Fixed(Label("Begin arrow"), 90), _head));
        fillLine.Children.Add(Row(Fixed(Label("End arrow"), 90), _tail));

        // ---- Effects ----
        _shadow = Check("Shadow (Offset: Bottom Right)", s.Effects.Shadow);
        _glowSize = Box(s.Effects.GlowRadius > 0 ? Pt(s.Effects.GlowRadius) : "0 pt", 70);
        _glowColor = ColorButton(() => _glow, c => _glow = c);
        var effects = new StackPanel { Margin = new Thickness(10) };
        effects.Children.Add(Heading("Shadow"));
        effects.Children.Add(_shadow);
        effects.Children.Add(Heading("Glow"));
        effects.Children.Add(Row(Fixed(Label("Size"), 90), _glowSize));
        effects.Children.Add(Row(Fixed(Label("Color"), 90), _glowColor));

        // ---- Text Box ----
        _anchor = Combo(Index(Anchors, s.Anchor), Labels(Anchors));
        _direction = Combo(Index(Directions, s.Vert), Labels(Directions));
        _lIns = Box(TableUnits.Format(Units.EmuToPx(s.LIns)));
        _tIns = Box(TableUnits.Format(Units.EmuToPx(s.TIns)));
        _rIns = Box(TableUnits.Format(Units.EmuToPx(s.RIns)));
        _bIns = Box(TableUnits.Format(Units.EmuToPx(s.BIns)));
        _wrap = Check("Wrap text in shape", s.Wrap);
        var textBox = new StackPanel { Margin = new Thickness(10) };
        textBox.Children.Add(Heading("Text box"));
        textBox.Children.Add(Row(Fixed(Label("Vertical alignment"), 130), _anchor));
        textBox.Children.Add(Row(Fixed(Label("Text direction"), 130), _direction));
        textBox.Children.Add(Heading("Internal margins"));
        textBox.Children.Add(Row(Fixed(Label("Left"), 60), _lIns, Fixed(Label("Right"), 60), _rIns));
        textBox.Children.Add(Row(Fixed(Label("Top"), 60), _tIns, Fixed(Label("Bottom"), 60), _bIns));
        textBox.Children.Add(_wrap);

        // ---- Size ----
        _height = Box(TableUnits.Format(height));
        _width = Box(TableUnits.Format(width));
        _rotation = Box(rotation.ToString("0.#", CultureInfo.CurrentCulture) + "°");
        var size = new StackPanel { Margin = new Thickness(10) };
        size.Children.Add(Heading("Size"));
        size.Children.Add(Row(Fixed(Label("Height"), 90), _height));
        size.Children.Add(Row(Fixed(Label("Width"), 90), _width));
        size.Children.Add(Row(Fixed(Label("Rotation"), 90), _rotation));

        var tabs = new TabControl { Width = 470, MinHeight = 340 };
        tabs.Items.Add(new TabItem { Header = "Fill & Line", Content = fillLine });
        tabs.Items.Add(new TabItem { Header = "Effects", Content = effects });
        tabs.Items.Add(new TabItem { Header = "Text Box", Content = textBox });
        tabs.Items.Add(new TabItem { Header = "Size", Content = size });
        tabs.SelectedIndex = Math.Clamp(tab, 0, 3);
        ResultWidth = width;
        ResultHeight = height;
        ResultRotation = rotation;
        SetBody(tabs, Collect);
    }

    private static FrameworkElement Fixed(FrameworkElement e, double width) { e.Width = width; return e; }

    private Button ColorButton(Func<Color> get, Action<Color> set)
    {
        var b = new Button { Width = 40, Height = 22, Margin = new Thickness(0, 2, 8, 4), Background = new SolidColorBrush(get()), Focusable = false, ToolTip = "Choose a color" };
        b.Click += (_, _) => ColorPalette.Show(b, ColorPalette.FontColors, "Automatic", c =>
        {
            set(c ?? Colors.Black);
            b.Background = new SolidColorBrush(get());
        });
        return b;
    }

    private static double? Number(TextBox b)
    {
        var t = b.Text.Replace("°", "").Replace("pt", "").Trim();
        return double.TryParse(t, NumberStyles.Float, CultureInfo.CurrentCulture, out var v) ? v : null;
    }

    private bool Collect()
    {
        var s = _initial;
        var angle = Number(_gradAngle) ?? 90;
        var fill = _noFill.IsChecked == true ? ShapeFill.NoFill
            : _gradFill.IsChecked == true ? new ShapeFill(ShapeFillKind.Gradient, _fill, _fill2, angle)
            : ShapeFill.Solid(_fill);
        if (fill == ShapeFill.Solid(s.Fill.Color) && s.Fill.Kind == ShapeFillKind.Solid) fill = s.Fill;
        var widthPt = Number(_lineWidth) ?? Units.PxToPt(Units.EmuToPx(s.Line.Width));
        var line = _noLine.IsChecked == true ? s.Line with { None = true }
            : new ShapeLine(false, _line, (long)Math.Round(Math.Clamp(widthPt, 0.1, 100) * 12700), DashTypes[Math.Max(0, _dash.SelectedIndex)].Value,
                Ends[Math.Max(0, _head.SelectedIndex)].Value, Ends[Math.Max(0, _tail.SelectedIndex)].Value);
        if (s.Line.None && _noLine.IsChecked == true) line = s.Line;
        var glow = Number(_glowSize) ?? 0;
        var effects = new ShapeEffects(_shadow.IsChecked == true, glow > 0 ? Units.PtToPx(glow) : 0, glow > 0 ? _glow : default, s.Effects.SoftEdge);
        if (effects.Shadow == s.Effects.Shadow && Math.Abs(effects.GlowRadius - s.Effects.GlowRadius) < 0.01 && (glow <= 0 || effects.GlowColor == s.Effects.GlowColor)) effects = s.Effects;
        long Emu(TextBox b, long fallback) => TableUnits.Parse(b.Text) is double px ? Units.PxToEmu(Math.Max(0, px)) : fallback;
        Result = s with
        {
            Fill = fill, Line = line, Effects = effects,
            Anchor = Anchors[Math.Max(0, _anchor.SelectedIndex)].Value, Vert = Directions[Math.Max(0, _direction.SelectedIndex)].Value,
            LIns = Emu(_lIns, s.LIns), TIns = Emu(_tIns, s.TIns), RIns = Emu(_rIns, s.RIns), BIns = Emu(_bIns, s.BIns),
            Wrap = _wrap.IsChecked == true,
        };
        if (TableUnits.Parse(_width.Text) is double w && w >= 1) ResultWidth = w;
        if (TableUnits.Parse(_height.Text) is double h && h >= 1) ResultHeight = h;
        ResultRotation = Number(_rotation) ?? ResultRotation;
        return true;
    }
}
