using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using OpenPage.Document;

using OpenPage.Services;

namespace OpenPage.Dialogs;

/// <summary>Lengths shown in inches or centimeters (Windows region, like the rulers); "pt", "cm", "in"/" are accepted.</summary>
public static class TableUnits
{
    public static bool Metric { get; set; } = RegionInfo.CurrentRegion.IsMetric;

    public static string Format(double px) => Metric
        ? (px / 96 * 2.54).ToString("0.##", CultureInfo.CurrentCulture) + " cm"
        : (px / 96).ToString("0.##", CultureInfo.CurrentCulture) + "\"";

    public static double? Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = text.Trim().ToLowerInvariant();
        var number = new string(t.Where(ch => char.IsDigit(ch) || ch is '.' or ',' or '-').ToArray());
        if (!double.TryParse(number, NumberStyles.Float, CultureInfo.CurrentCulture, out var v) &&
            !double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out v)) return null;
        if (t.EndsWith("pt")) return Units.PtToPx(v);
        if (t.EndsWith("cm")) return v / 2.54 * 96;
        if (t.EndsWith("mm")) return v / 25.4 * 96;
        if (t.EndsWith("\"") || t.EndsWith("in")) return v * 96;
        return Metric ? v / 2.54 * 96 : v * 96;
    }
}

/// <summary>Common look of the table dialogs (Segoe UI, OK/Cancel, fixed size).</summary>
public abstract class TableDialog : Window
{
    protected TableDialog(string title)
    {
        Title = title;
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        FontFamily = new FontFamily("Segoe UI");
    }

    protected static Style ButtonStyle => Application.Current?.TryFindResource("DialogButton") as Style;

    /// <summary>Sets the content: body + OK/Cancel row.</summary>
    protected void SetBody(UIElement body, Func<bool> validate = null)
    {
        var ok = new Button { Content = "OK", IsDefault = true, Style = ButtonStyle };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Style = ButtonStyle };
        ok.Click += (_, _) => { if (validate == null || validate()) DialogResult = true; };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        var root = new StackPanel { Margin = new Thickness(16), MinWidth = 280 };
        root.Children.Add(body);
        root.Children.Add(buttons);
        Content = root;
    }

    protected static TextBlock Label(string text, double top = 0) => new() { Text = text, Margin = new Thickness(0, top, 0, 4), VerticalAlignment = VerticalAlignment.Center };
    protected static TextBlock Heading(string text) => new() { Text = text, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 6) };
    protected static TextBox Box(string text = "", double width = 80) => new() { Text = text, Width = width, Height = 24, VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 2, 8, 4) };
    protected static RadioButton Radio(string text, string group, bool on = false) => new() { Content = text, GroupName = group, IsChecked = on, Margin = new Thickness(0, 3, 14, 3) };
    protected static CheckBox Check(string text, bool on = false) => new() { Content = text, IsChecked = on, Margin = new Thickness(0, 3, 0, 3) };
    protected static ComboBox Combo(int selected, params string[] items) => new() { ItemsSource = items, SelectedIndex = selected, Width = 150, Height = 24, Margin = new Thickness(0, 2, 8, 4) };

    protected static StackPanel Row(params UIElement[] children)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var c in children) p.Children.Add(c);
        return p;
    }

    protected static int? Int(TextBox b) => int.TryParse(b.Text.Trim(), NumberStyles.Integer, CultureInfo.CurrentCulture, out var v) ? v : null;
}

/// <summary>Split Cells: number of columns and rows.</summary>
public class SplitCellsDialog : TableDialog
{
    private readonly TextBox _cols = Box("2", 60), _rows = Box("1", 60);
    public int Columns => Int(_cols) ?? 1;
    public int Rows => Int(_rows) ?? 1;

    public SplitCellsDialog() : base("Split Cells")
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(140) });
        g.ColumnDefinitions.Add(new ColumnDefinition());
        g.RowDefinitions.Add(new RowDefinition());
        g.RowDefinitions.Add(new RowDefinition());
        void Put(UIElement e, int r, int c) { Grid.SetRow(e, r); Grid.SetColumn(e, c); g.Children.Add(e); }
        Put(Label("Number of columns:"), 0, 0); Put(_cols, 0, 1);
        Put(Label("Number of rows:"), 1, 0); Put(_rows, 1, 1);
        SetBody(g, () => Columns is >= 1 and <= 63 && Rows is >= 1 and <= 63);
        Loaded += (_, _) => { _cols.Focus(); _cols.SelectAll(); };
    }
}

/// <summary>Insert Table: rows and columns.</summary>
public class InsertTableDialog : TableDialog
{
    private readonly TextBox _cols = Box("5", 60), _rows = Box("2", 60);
    public int Columns => Int(_cols) ?? 0;
    public int Rows => Int(_rows) ?? 0;

    public InsertTableDialog() : base("Insert Table")
    {
        var body = new StackPanel();
        body.Children.Add(Row(Label("Number of columns:"), new FrameworkElement { Width = 20 }, _cols));
        body.Children.Add(Row(Label("Number of rows:"), new FrameworkElement { Width = 34 }, _rows));
        SetBody(body, () => Columns is >= 1 and <= 63 && Rows is >= 1 and <= 500);
        Loaded += (_, _) => { _cols.Focus(); _cols.SelectAll(); };
    }
}

/// <summary>Delete Cells: shift left / shift up / entire row / entire column.</summary>
public class DeleteCellsDialog : TableDialog
{
    private readonly RadioButton _left = Radio("Shift cells left", "d", true), _up = Radio("Shift cells up", "d"),
        _row = Radio("Delete entire row", "d"), _col = Radio("Delete entire column", "d");

    public TableOps.DeleteCellsMode Mode =>
        _up.IsChecked == true ? TableOps.DeleteCellsMode.ShiftUp : _row.IsChecked == true ? TableOps.DeleteCellsMode.EntireRow
        : _col.IsChecked == true ? TableOps.DeleteCellsMode.EntireColumn : TableOps.DeleteCellsMode.ShiftLeft;

    public DeleteCellsDialog() : base("Delete Cells")
    {
        var body = new StackPanel();
        foreach (var r in new[] { _left, _up, _row, _col }) body.Children.Add(r);
        SetBody(body);
    }
}

/// <summary>Sort: column, type, order, header row.</summary>
public class SortDialog : TableDialog
{
    private readonly ComboBox _column, _type = Combo(0, "Text", "Number", "Date");
    private readonly RadioButton _asc = Radio("Ascending", "o", true), _desc = Radio("Descending", "o");
    private readonly RadioButton _header = Radio("Header row", "h"), _noHeader = Radio("No header row", "h");

    public int Column => Math.Max(0, _column.SelectedIndex);
    public TableOps.SortType SortType => (TableOps.SortType)Math.Max(0, _type.SelectedIndex);
    public bool Descending => _desc.IsChecked == true;
    public bool HasHeader => _header.IsChecked == true;

    /// <param name="columns">Column names (the header row's text, or "Column N").</param>
    public SortDialog(IReadOnlyList<string> columns, bool hasHeader) : base("Sort")
    {
        _column = Combo(0, columns.ToArray());
        _header.IsChecked = hasHeader;
        _noHeader.IsChecked = !hasHeader;
        var body = new StackPanel();
        body.Children.Add(Heading("Sort by"));
        body.Children.Add(Row(_column, Label("Type:"), _type));
        body.Children.Add(Row(_asc, _desc));
        body.Children.Add(Heading("My list has"));
        body.Children.Add(Row(_header, _noHeader));
        SetBody(body);
    }
}

/// <summary>Separator choice used by Convert to Text / Convert Text to Table.</summary>
public abstract class SeparatorDialog : TableDialog
{
    protected readonly RadioButton Paragraphs = Radio("Paragraph marks", "s"), Tabs = Radio("Tabs", "s", true), Commas = Radio("Commas", "s"), Other = Radio("Other:", "s");
    protected readonly TextBox OtherText = Box("-", 40);

    public string Separator => Paragraphs.IsChecked == true ? "\n" : Commas.IsChecked == true ? "," : Other.IsChecked == true && OtherText.Text.Length > 0 ? OtherText.Text : "\t";

    protected SeparatorDialog(string title) : base(title) { }

    protected UIElement SeparatorPanel(string heading)
    {
        var p = new StackPanel();
        p.Children.Add(Heading(heading));
        p.Children.Add(Row(Paragraphs, Tabs));
        p.Children.Add(Row(Commas, Other, OtherText));
        OtherText.GotFocus += (_, _) => Other.IsChecked = true;
        return p;
    }
}

public class ConvertToTextDialog : SeparatorDialog
{
    public ConvertToTextDialog() : base("Convert Table to Text") => SetBody(SeparatorPanel("Separate text with"));
}

public class ConvertTextToTableDialog : SeparatorDialog
{
    private readonly TextBox _cols;
    public int Columns => Int(_cols) ?? 0;

    /// <param name="guess">Column count suggested from the selection (tabs).</param>
    public ConvertTextToTableDialog(int guess) : base("Convert Text to Table")
    {
        _cols = Box(Math.Max(1, guess).ToString(CultureInfo.CurrentCulture), 60);
        var body = new StackPanel();
        body.Children.Add(Row(Label("Number of columns:"), _cols));
        body.Children.Add(SeparatorPanel("Separate text at"));
        SetBody(body, () => Columns is >= 1 and <= 63);
    }
}

/// <summary>Cell Margins: the table's default cell margins.</summary>
public class CellMarginsDialog : TableDialog
{
    private readonly TextBox _top, _bottom, _left, _right;
    public Thickness Margins => new(TableUnits.Parse(_left.Text) ?? 0, TableUnits.Parse(_top.Text) ?? 0, TableUnits.Parse(_right.Text) ?? 0, TableUnits.Parse(_bottom.Text) ?? 0);

    public CellMarginsDialog(Thickness current) : base("Table Options")
    {
        _top = Box(TableUnits.Format(current.Top)); _bottom = Box(TableUnits.Format(current.Bottom));
        _left = Box(TableUnits.Format(current.Left)); _right = Box(TableUnits.Format(current.Right));
        var body = new StackPanel();
        body.Children.Add(Heading("Default cell margins"));
        body.Children.Add(Row(Label("Top:"), _top, Label("Left:"), _left));
        body.Children.Add(Row(Label("Bottom:"), _bottom, Label("Right:"), _right));
        SetBody(body, () => new[] { _top, _bottom, _left, _right }.All(b => TableUnits.Parse(b.Text) is >= 0));
    }
}

/// <summary>Borders and Shading: setting, line style/color/width, apply to cell or table; cell shading.</summary>
public class BordersShadingDialog : TableDialog
{
    public static readonly (string Name, string Val)[] Styles = { ("Single", "single"), ("Dotted", "dotted"), ("Dashed", "dashed"), ("Double", "double"), ("Thick", "thick") };
    public static readonly (string Name, int Size)[] Widths = { ("¼ pt", 2), ("½ pt", 4), ("¾ pt", 6), ("1 pt", 8), ("1½ pt", 12), ("2¼ pt", 18), ("3 pt", 24), ("4½ pt", 36), ("6 pt", 48) };

    private readonly RadioButton _none = Radio("None", "set"), _box = Radio("Box", "set"), _all = Radio("All", "set", true), _custom = Radio("Keep (shading only)", "set");
    private readonly ComboBox _style = Combo(0, Styles.Select(s => s.Name).ToArray());
    private readonly ComboBox _width = Combo(1, Widths.Select(s => s.Name).ToArray());
    private readonly ComboBox _apply = Combo(0, "Cell", "Table");
    private readonly Button _colorButton = new() { Width = 150, Height = 24, HorizontalContentAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 2, 8, 4) };
    private readonly Button _fillButton = new() { Width = 150, Height = 24, HorizontalContentAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 2, 8, 4) };
    private readonly Canvas _preview = new() { Width = 120, Height = 90, Background = Brushes.White };
    private Color? _color;

    /// <summary>Chosen cell shading (only meaningful when FillChanged).</summary>
    public Color? Fill { get; private set; }
    public bool FillChanged { get; private set; }
    public bool ApplyToTable => _apply.SelectedIndex == 1;
    public TableOps.BorderTarget? Target => _none.IsChecked == true ? TableOps.BorderTarget.None : _box.IsChecked == true ? TableOps.BorderTarget.Outside
        : _all.IsChecked == true ? TableOps.BorderTarget.All : null;
    public BorderSpec Line => new(Styles[Math.Max(0, _style.SelectedIndex)].Val, Widths[Math.Max(0, _width.SelectedIndex)].Size, _color);

    public BordersShadingDialog(BorderSpec pen, Color? fill, bool wholeTable) : base("Borders and Shading")
    {
        if (pen != null)
        {
            _style.SelectedIndex = Math.Max(0, Array.FindIndex(Styles, s => s.Val == pen.Val));
            _width.SelectedIndex = Math.Max(0, Array.FindIndex(Widths, s => s.Size == pen.Size));
            _color = pen.Color;
        }
        Fill = fill;
        _apply.SelectedIndex = wholeTable ? 1 : 0;
        SetColorContent(_colorButton, _color, "Automatic");
        SetColorContent(_fillButton, Fill, "No Color");
        _colorButton.Click += (_, _) => ColorPalette.Show(_colorButton, ColorPalette.FontColors, "Automatic", c => { _color = c; SetColorContent(_colorButton, c, "Automatic"); Redraw(); });
        _fillButton.Click += (_, _) => ColorPalette.Show(_fillButton, ColorPalette.FontColors, "No Color", c => { Fill = c; FillChanged = true; SetColorContent(_fillButton, c, "No Color"); Redraw(); });

        var borders = new StackPanel();
        var setting = new StackPanel();
        setting.Children.Add(Heading("Setting"));
        foreach (var r in new[] { _none, _box, _all, _custom }) { setting.Children.Add(r); r.Checked += (_, _) => Redraw(); }
        var line = new StackPanel { Margin = new Thickness(18, 0, 0, 0) };
        line.Children.Add(Heading("Style"));
        line.Children.Add(_style);
        line.Children.Add(Label("Color:", 4));
        line.Children.Add(_colorButton);
        line.Children.Add(Label("Width:", 4));
        line.Children.Add(_width);
        var preview = new StackPanel { Margin = new Thickness(18, 0, 0, 0) };
        preview.Children.Add(Heading("Preview"));
        preview.Children.Add(new Border { BorderBrush = Brushes.Silver, BorderThickness = new Thickness(1), Child = _preview, Padding = new Thickness(8) });
        preview.Children.Add(Label("Apply to:", 8));
        preview.Children.Add(_apply);
        foreach (var c in new[] { _style, _width }) c.SelectionChanged += (_, _) => Redraw();
        borders.Children.Add(Row(setting, line, preview));

        var shading = new StackPanel();
        shading.Children.Add(Heading("Fill"));
        shading.Children.Add(_fillButton);
        shading.Children.Add(new TextBlock { Text = "Applies to the selected cells.", Foreground = Theme.Brush("SubtleTextBrush"), Margin = new Thickness(0, 6, 0, 0) });

        var tabs = new TabControl();
        tabs.Items.Add(new TabItem { Header = "Borders", Content = new Border { Padding = new Thickness(10), Child = borders } });
        tabs.Items.Add(new TabItem { Header = "Shading", Content = new Border { Padding = new Thickness(10), Child = shading } });
        SetBody(tabs);
        Redraw();
    }

    private static void SetColorContent(Button b, Color? c, string none)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal };
        p.Children.Add(new Rectangle { Width = 26, Height = 12, Fill = c is Color x ? new SolidColorBrush(x) : Brushes.Transparent, Stroke = Brushes.Gray, Margin = new Thickness(0, 0, 6, 0) });
        p.Children.Add(new TextBlock { Text = c is Color y ? $"#{y.R:X2}{y.G:X2}{y.B:X2}" : none });
        b.Content = p;
    }

    private void Redraw()
    {
        _preview.Children.Clear();
        if (Fill is Color f) _preview.Children.Add(new Rectangle { Width = 120, Height = 90, Fill = new SolidColorBrush(f) });
        var brush = new SolidColorBrush(_color ?? Colors.Black);
        var thick = Math.Max(1, Line.DisplayPx);
        void L(double x1, double y1, double x2, double y2, bool on) =>
            _preview.Children.Add(new System.Windows.Shapes.Line { X1 = x1, Y1 = y1, X2 = x2, Y2 = y2, Stroke = on ? brush : Brushes.Gainsboro, StrokeThickness = on ? thick : 1,
                StrokeDashArray = on && Line.Val is "dashed" ? new DoubleCollection { 4, 2 } : on && Line.Val is "dotted" ? new DoubleCollection { 1, 1 } : null });
        var outer = _box.IsChecked == true || _all.IsChecked == true;
        var inner = _all.IsChecked == true;
        L(0, 0, 120, 0, outer); L(0, 90, 120, 90, outer); L(0, 0, 0, 90, outer); L(120, 0, 120, 90, outer);
        L(60, 0, 60, 90, inner); L(0, 45, 120, 45, inner);
    }
}

/// <summary>Table Properties: table width/alignment/indent, row height/header/break, column width, cell vertical alignment.</summary>
public class TablePropertiesDialog : TableDialog
{
    private readonly CheckBox _tableWidthOn = Check("Preferred width:");
    private readonly TextBox _tableWidth = Box();
    private readonly ComboBox _tableWidthUnit = Combo(0, "Inches/cm", "Percent");
    private readonly RadioButton _alignLeft = Radio("Left", "a"), _alignCenter = Radio("Center", "a"), _alignRight = Radio("Right", "a");
    private readonly TextBox _indent = Box();
    private readonly CheckBox _rowHeightOn = Check("Specify height:");
    private readonly TextBox _rowHeight = Box();
    private readonly ComboBox _rowRule = Combo(0, "At least", "Exactly");
    private readonly CheckBox _header = Check("Repeat as header row at the top of each page");
    private readonly CheckBox _canSplit = Check("Allow row to break across pages");
    private readonly TextBox _colWidth = Box();
    private readonly RadioButton _vTop = Radio("Top", "v"), _vCenter = Radio("Center", "v"), _vBottom = Radio("Bottom", "v");

    public TableProps Table { get; private set; }
    public RowProps RowResult { get; private set; }
    public double? ColumnWidth { get; private set; }
    public string VAlign { get; private set; }

    public TablePropertiesDialog(TableProps table, RowProps row, double columnWidth, string vAlign, double tableWidth) : base("Table Properties")
    {
        _tableWidthOn.IsChecked = table.WidthType is "dxa" or "pct";
        _tableWidthUnit.SelectedIndex = table.WidthType == "pct" ? 1 : 0;
        _tableWidth.Text = table.WidthType == "pct" ? (table.WidthValue / 50).ToString("0.#", CultureInfo.CurrentCulture) + "%"
            : TableUnits.Format(table.WidthType == "dxa" ? table.WidthValue : tableWidth);
        (table.Align switch { "center" => _alignCenter, "right" => _alignRight, _ => _alignLeft }).IsChecked = true;
        _indent.Text = TableUnits.Format(table.Indent);
        _rowHeightOn.IsChecked = row.Height > 0;
        _rowHeight.Text = TableUnits.Format(row.Height > 0 ? row.Height : 0);
        _rowRule.SelectedIndex = row.HeightRule == "exact" ? 1 : 0;
        _header.IsChecked = row.Header;
        _canSplit.IsChecked = !row.CantSplit;
        _colWidth.Text = TableUnits.Format(columnWidth);
        (vAlign switch { "center" => _vCenter, "bottom" => _vBottom, _ => _vTop }).IsChecked = true;

        var t = new StackPanel();
        t.Children.Add(Heading("Size"));
        t.Children.Add(Row(_tableWidthOn, _tableWidth, Label("Measure in:"), _tableWidthUnit));
        t.Children.Add(Heading("Alignment"));
        t.Children.Add(Row(_alignLeft, _alignCenter, _alignRight, Label("Indent from left:"), _indent));
        var r = new StackPanel();
        r.Children.Add(Heading("Size"));
        r.Children.Add(Row(_rowHeightOn, _rowHeight, Label("Row height is:"), _rowRule));
        r.Children.Add(Heading("Options"));
        r.Children.Add(_canSplit);
        r.Children.Add(_header);
        var c = new StackPanel();
        c.Children.Add(Heading("Size"));
        c.Children.Add(Row(Label("Preferred width:"), _colWidth));
        var cell = new StackPanel();
        cell.Children.Add(Heading("Vertical alignment"));
        cell.Children.Add(Row(_vTop, _vCenter, _vBottom));

        var tabs = new TabControl { MinWidth = 470, MinHeight = 190 };
        foreach (var (name, content) in new (string, UIElement)[] { ("Table", t), ("Row", r), ("Column", c), ("Cell", cell) })
            tabs.Items.Add(new TabItem { Header = name, Content = new Border { Padding = new Thickness(10), Child = content } });
        SetBody(tabs, () => Collect(table, row));
    }

    private bool Collect(TableProps table, RowProps row)
    {
        var widthType = "auto";
        double widthValue = 0;
        if (_tableWidthOn.IsChecked == true)
        {
            if (_tableWidthUnit.SelectedIndex == 1)
            {
                var digits = new string(_tableWidth.Text.Where(ch => char.IsDigit(ch) || ch is '.' or ',').ToArray());
                if (!double.TryParse(digits, NumberStyles.Float, CultureInfo.CurrentCulture, out var pct) || pct <= 0 || pct > 600) return false;
                widthType = "pct";
                widthValue = pct * 50;
            }
            else
            {
                if (TableUnits.Parse(_tableWidth.Text) is not double px || px <= 8) return false;
                widthType = "dxa";
                widthValue = px;
            }
        }
        var indent = TableUnits.Parse(_indent.Text) ?? 0;
        Table = table with
        {
            WidthType = widthType, WidthValue = widthValue, Indent = Math.Max(0, indent),
            Align = _alignCenter.IsChecked == true ? "center" : _alignRight.IsChecked == true ? "right" : null,
        };
        var height = _rowHeightOn.IsChecked == true ? TableUnits.Parse(_rowHeight.Text) ?? 0 : 0;
        RowResult = row with
        {
            Height = Math.Max(0, height), HeightRule = height > 0 ? (_rowRule.SelectedIndex == 1 ? "exact" : "atLeast") : null,
            Header = _header.IsChecked == true, CantSplit = _canSplit.IsChecked != true,
        };
        ColumnWidth = TableUnits.Parse(_colWidth.Text);
        VAlign = _vCenter.IsChecked == true ? "center" : _vBottom.IsChecked == true ? "bottom" : null;
        return true;
    }
}
