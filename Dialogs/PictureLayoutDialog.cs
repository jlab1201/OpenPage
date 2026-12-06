using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using OpenPage.Controls;
using OpenPage.Document;

namespace OpenPage.Dialogs;

/// <summary>Word's Layout dialog for a picture: Position, Text Wrapping and Size tabs (MainWindow.PictureLayout.cs).</summary>
public sealed class PictureLayoutDialog : TableDialog
{
    private static readonly (string Value, string Label)[] HAligns = { ("left", "Left"), ("center", "Centered"), ("right", "Right") };
    private static readonly (string Value, string Label)[] HRelatives =
        { ("margin", "Margin"), ("page", "Page"), ("column", "Column"), ("character", "Character"), ("leftMargin", "Left Margin"), ("rightMargin", "Right Margin") };
    private static readonly (string Value, string Label)[] VAligns = { ("top", "Top"), ("center", "Centered"), ("bottom", "Bottom") };
    private static readonly (string Value, string Label)[] VRelatives =
        { ("margin", "Margin"), ("page", "Page"), ("paragraph", "Paragraph"), ("line", "Line"), ("topMargin", "Top Margin"), ("bottomMargin", "Bottom Margin") };
    private static readonly (PictureWrap Wrap, string Label)[] Wraps =
    {
        (PictureWrap.Inline, "In line with text"), (PictureWrap.Square, "Square"), (PictureWrap.Tight, "Tight"), (PictureWrap.Through, "Through"),
        (PictureWrap.TopAndBottom, "Top and bottom"), (PictureWrap.BehindText, "Behind text"), (PictureWrap.InFrontOfText, "In front of text"),
    };
    private static readonly (string Value, string Label)[] Sides = { ("bothSides", "Both sides"), ("left", "Left only"), ("right", "Right only"), ("largest", "Largest only") };

    private readonly PictureLayoutInfo _initial;
    private readonly RadioButton _hAlignOn, _hAbsOn, _vAlignOn, _vAbsOn;
    private readonly ComboBox _hAlign, _hAlignRel, _hAbsRel, _vAlign, _vAlignRel, _vAbsRel, _side;
    private readonly TextBox _hAbs, _vAbs, _distT, _distB, _distL, _distR, _height, _width, _rotation;
    private readonly CheckBox _moveWithText, _overlap, _inCell, _lockAnchor, _lockRatio;
    private readonly List<RadioButton> _wrapButtons = new();
    private readonly double _ratio;
    private bool _syncing;

    public PictureLayoutInfo Result { get; private set; }
    public double ResultWidth { get; private set; }
    public double ResultHeight { get; private set; }

    /// <param name="tab">0 Position, 1 Text Wrapping, 2 Size.</param>
    public PictureLayoutDialog(PictureLayoutInfo layout, double width, double height, double naturalWidth, double naturalHeight, int tab = 0, bool lockRatio = true) : base("Layout")
    {
        _initial = layout ?? PictureLayoutInfo.Default;
        var l = _initial;
        _ratio = height / Math.Max(1, width);

        // ---- Position ----
        int Index<T>((string Value, T Label)[] items, string value, int fallback = 0) { var i = Array.FindIndex(items, x => x.Value == value); return i < 0 ? fallback : i; }
        string[] Labels((string, string)[] items) => items.Select(x => x.Item2).ToArray();
        _hAlignOn = Radio("Alignment", "h", l.HAlign != null);
        _hAbsOn = Radio("Absolute position", "h", l.HAlign == null);
        _hAlign = Combo(Index(HAligns, l.HAlign), Labels(HAligns));
        _hAlignRel = Combo(Index(HRelatives, l.HRelative), Labels(HRelatives));
        _hAbs = Box(TableUnits.Format(Units.EmuToPx(l.HOffset)));
        _hAbsRel = Combo(Index(HRelatives, l.HRelative, 2), Labels(HRelatives));
        _vAlignOn = Radio("Alignment", "v", l.VAlign != null);
        _vAbsOn = Radio("Absolute position", "v", l.VAlign == null);
        _vAlign = Combo(Index(VAligns, l.VAlign), Labels(VAligns));
        _vAlignRel = Combo(Index(VRelatives, l.VRelative), Labels(VRelatives));
        _vAbs = Box(TableUnits.Format(Units.EmuToPx(l.VOffset)));
        _vAbsRel = Combo(Index(VRelatives, l.VRelative, 2), Labels(VRelatives));
        _moveWithText = Check("Move object with text", l.MovesWithText);
        _overlap = Check("Allow overlap", l.AllowOverlap);
        _inCell = Check("Layout in table cell", l.LayoutInCell);
        _lockAnchor = Check("Lock anchor", l.Locked);
        _moveWithText.Click += (_, _) =>
        {
            // Like Word: moving with the text measures the vertical position from the paragraph, otherwise from the page.
            var rel = _moveWithText.IsChecked == true ? "paragraph" : "page";
            _vAbsRel.SelectedIndex = Index(VRelatives, rel);
            if (_vAlignOn.IsChecked == true && _moveWithText.IsChecked == true) _vAbsOn.IsChecked = true;
        };
        var position = new StackPanel { Margin = new Thickness(10) };
        position.Children.Add(Heading("Horizontal"));
        position.Children.Add(Row(Fixed(_hAlignOn), _hAlign, Label("relative to "), _hAlignRel));
        position.Children.Add(Row(Fixed(_hAbsOn), _hAbs, Label("to the right of "), _hAbsRel));
        position.Children.Add(Heading("Vertical"));
        position.Children.Add(Row(Fixed(_vAlignOn), _vAlign, Label("relative to "), _vAlignRel));
        position.Children.Add(Row(Fixed(_vAbsOn), _vAbs, Label("below "), _vAbsRel));
        position.Children.Add(Heading("Options"));
        position.Children.Add(Row(Fixed(_moveWithText, 200), _overlap));
        position.Children.Add(Row(Fixed(_lockAnchor, 200), _inCell));

        // ---- Text Wrapping ----
        var wrapping = new StackPanel { Margin = new Thickness(10) };
        wrapping.Children.Add(Heading("Wrapping style"));
        var grid = new WrapPanel { Width = 420 };
        foreach (var (wrap, label) in Wraps)
        {
            var rb = new RadioButton
            {
                GroupName = "wrap", IsChecked = l.Wrap == wrap, Tag = wrap, Margin = new Thickness(0, 4, 12, 4), Width = 128,
                Content = Row(new Image { Source = PictureIcons.Wrap(wrap), Width = 32, Height = 32, Margin = new Thickness(0, 0, 6, 0) }, Label(label)),
            };
            _wrapButtons.Add(rb);
            grid.Children.Add(rb);
        }
        wrapping.Children.Add(grid);
        wrapping.Children.Add(Heading("Wrap text"));
        _side = Combo(Index(Sides, l.WrapText), Labels(Sides));
        wrapping.Children.Add(_side);
        wrapping.Children.Add(Heading("Distance from text"));
        _distT = Box(TableUnits.Format(Units.EmuToPx(l.DistT)));
        _distB = Box(TableUnits.Format(Units.EmuToPx(l.DistB)));
        _distL = Box(TableUnits.Format(Units.EmuToPx(l.DistL)));
        _distR = Box(TableUnits.Format(Units.EmuToPx(l.DistR)));
        wrapping.Children.Add(Row(Fixed(Label("Top"), 50), _distT, Fixed(Label("Left"), 50), _distL));
        wrapping.Children.Add(Row(Fixed(Label("Bottom"), 50), _distB, Fixed(Label("Right"), 50), _distR));

        // ---- Size ----
        var size = new StackPanel { Margin = new Thickness(10) };
        _height = Box(TableUnits.Format(height));
        _width = Box(TableUnits.Format(width));
        _rotation = Box(l.RotationDegrees.ToString("0.#", CultureInfo.CurrentCulture) + "°");
        _lockRatio = Check("Lock aspect ratio", lockRatio); // shapes start unlocked (Word)
        _height.TextChanged += (_, _) => Sync(_height, _width, 1 / _ratio);
        _width.TextChanged += (_, _) => Sync(_width, _height, _ratio);
        size.Children.Add(Heading("Size"));
        size.Children.Add(Row(Fixed(Label("Height"), 60), _height));
        size.Children.Add(Row(Fixed(Label("Width"), 60), _width));
        size.Children.Add(Heading("Rotate"));
        size.Children.Add(Row(Fixed(Label("Rotation"), 60), _rotation));
        size.Children.Add(Heading("Scale"));
        size.Children.Add(_lockRatio);
        size.Children.Add(Label($"Original size: height {TableUnits.Format(naturalHeight)}, width {TableUnits.Format(naturalWidth)}", 8));
        var reset = new Button { Content = "Reset", Style = ButtonStyle, HorizontalAlignment = HorizontalAlignment.Left };
        reset.Click += (_, _) =>
        {
            _syncing = true;
            _height.Text = TableUnits.Format(naturalHeight);
            _width.Text = TableUnits.Format(naturalWidth);
            _rotation.Text = "0°";
            _syncing = false;
        };
        size.Children.Add(reset);

        var tabs = new TabControl { Width = 470, Height = 330 };
        tabs.Items.Add(new TabItem { Header = "Position", Content = position });
        tabs.Items.Add(new TabItem { Header = "Text Wrapping", Content = wrapping });
        tabs.Items.Add(new TabItem { Header = "Size", Content = size });
        tabs.SelectedIndex = Math.Clamp(tab, 0, 2);
        SetBody(tabs, Validate);
    }

    private static FrameworkElement Fixed(FrameworkElement e, double width = 130)
    {
        e.Width = width;
        return e;
    }

    private void Sync(TextBox from, TextBox to, double factor)
    {
        if (_syncing || _lockRatio?.IsChecked != true || TableUnits.Parse(from.Text) is not double v) return;
        _syncing = true;
        to.Text = TableUnits.Format(v * factor);
        _syncing = false;
    }

    private static long Emu(TextBox b, long fallback) => TableUnits.Parse(b.Text) is double px ? Units.PxToEmu(px) : fallback;

    private bool Validate()
    {
        var l = _initial;
        var wrap = _wrapButtons.FirstOrDefault(b => b.IsChecked == true)?.Tag is PictureWrap w ? w : l.Wrap;
        var result = l with
        {
            Wrap = wrap,
            WrapText = Sides[Math.Max(0, _side.SelectedIndex)].Value,
            DistT = Emu(_distT, l.DistT), DistB = Emu(_distB, l.DistB), DistL = Emu(_distL, l.DistL), DistR = Emu(_distR, l.DistR),
            AllowOverlap = _overlap.IsChecked == true, LayoutInCell = _inCell.IsChecked == true, Locked = _lockAnchor.IsChecked == true,
        };
        if (_hAlignOn.IsChecked == true)
            result = result with { HAlign = HAligns[Math.Max(0, _hAlign.SelectedIndex)].Value, HRelative = HRelatives[Math.Max(0, _hAlignRel.SelectedIndex)].Value, HOffset = l.HAlign == null ? l.HOffset : 0 };
        else
            result = result with { HAlign = null, HRelative = HRelatives[Math.Max(0, _hAbsRel.SelectedIndex)].Value, HOffset = Emu(_hAbs, l.HOffset) };
        if (_vAlignOn.IsChecked == true)
            result = result with { VAlign = VAligns[Math.Max(0, _vAlign.SelectedIndex)].Value, VRelative = VRelatives[Math.Max(0, _vAlignRel.SelectedIndex)].Value, VOffset = l.VAlign == null ? l.VOffset : 0 };
        else
            result = result with { VAlign = null, VRelative = VRelatives[Math.Max(0, _vAbsRel.SelectedIndex)].Value, VOffset = Emu(_vAbs, l.VOffset) };
        // Unchanged fields keep their exact original values (no rounding through inches).
        if (result.HAlign == null && result.HRelative == l.HRelative && l.HAlign == null && Math.Abs(Units.EmuToPx(result.HOffset - l.HOffset)) < 0.6) result = result with { HOffset = l.HOffset };
        if (result.VAlign == null && result.VRelative == l.VRelative && l.VAlign == null && Math.Abs(Units.EmuToPx(result.VOffset - l.VOffset)) < 0.6) result = result with { VOffset = l.VOffset };
        foreach (var (name, orig) in new[] { ("T", l.DistT), ("B", l.DistB), ("L", l.DistL), ("R", l.DistR) })
        {
            long now = name switch { "T" => result.DistT, "B" => result.DistB, "L" => result.DistL, _ => result.DistR };
            if (Math.Abs(Units.EmuToPx(now - orig)) >= 0.6) continue;
            result = name switch { "T" => result with { DistT = orig }, "B" => result with { DistB = orig }, "L" => result with { DistL = orig }, _ => result with { DistR = orig } };
        }
        var rotText = new string(_rotation.Text.Where(ch => char.IsDigit(ch) || ch is '.' or ',' or '-').ToArray());
        if (double.TryParse(rotText, NumberStyles.Float, CultureInfo.CurrentCulture, out var deg))
        {
            var rot = (int)Math.Round((deg % 360 + 360) % 360 * 60000);
            if (Math.Abs(rot - l.Rotation) >= 600) result = result with { Rotation = rot };
        }
        if (TableUnits.Parse(_width.Text) is not double width || TableUnits.Parse(_height.Text) is not double height || width < 4 || height < 4)
        {
            MessageBox.Show(this, "Enter a valid height and width.", "Layout", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        Result = result;
        ResultWidth = width;
        ResultHeight = height;
        return true;
    }
}
