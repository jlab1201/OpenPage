using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using OpenPage.Document;
using OpenPage.Services;

namespace OpenPage.Controls;

/// <summary>
/// Word's Styles task pane (Home › Styles dialog launcher, Ctrl+Alt+Shift+S): the document's styles with the current one
/// highlighted; click to apply, hover ▾ / right-click for Update to Match Selection, Modify, Select All, Delete.
/// </summary>
public class StylesPane : Border
{
    private readonly StackPanel _rows = new();
    private readonly CheckBox _preview = new() { Content = "Show Preview", Margin = new Thickness(10, 6, 0, 2) };
    private readonly Dictionary<string, Border> _byId = new();
    private StyleSheet _sheet;
    private string _current;

    public event Action<DocStyle> ApplyRequested;
    /// <summary>"update", "modify", "select", "delete", "new", "clear", "gallery".</summary>
    public event Action<string, DocStyle> ActionRequested;
    public event Action CloseRequested;

    /// <summary>Number of uses of a style in the document (for "Select All N Instance(s)").</summary>
    public Func<DocStyle, int> CountOf { get; set; } = _ => 0;

    public IReadOnlyList<DocStyle> Items { get; private set; } = Array.Empty<DocStyle>();
    public string CurrentId => _current;
    public bool ShowPreview { get => _preview.IsChecked == true; set => _preview.IsChecked = value; }

    // Theme colors (Themes/*.xaml); rows are rebuilt on a theme change (MainWindow.Theme.cs → RefreshStylesPane).
    private static Brush Accent => Theme.Brush("AccentBrush");
    private static Brush Hover => Theme.Brush("RowHoverBackground");
    private static Brush Selected => Theme.Brush("SelectedRowBackground");

    public StylesPane()
    {
        this.Bind(BackgroundProperty, "PaneBackground").Bind(BorderBrushProperty, "RibbonBorder");
        BorderThickness = new Thickness(1, 0, 0, 0);
        Width = 260;

        var header = new DockPanel { Margin = new Thickness(12, 10, 6, 6) };
        var close = new Button { Content = new TextBlock { Text = "", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 10 }, ToolTip = "Close", Focusable = false, Padding = new Thickness(6, 3, 6, 3), Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
        close.Click += (_, _) => CloseRequested?.Invoke();
        DockPanel.SetDock(close, Dock.Right);
        header.Children.Add(close);
        header.Children.Add(new TextBlock { Text = "Styles", FontSize = 16, VerticalAlignment = VerticalAlignment.Center }.Bind(TextBlock.ForegroundProperty, "TextBrush"));

        var footer = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        footer.Children.Add(new Border { Height = 1, Margin = new Thickness(0, 4, 0, 2) }.Bind(Border.BackgroundProperty, "RibbonBorder"));
        footer.Children.Add(_preview);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8, 6, 0, 0) };
        Button Tool(string glyph, string tip, string action)
        {
            var b = new Button { Content = new TextBlock { Text = glyph, FontSize = 14 }, ToolTip = tip, Width = 30, Height = 26, Margin = new Thickness(2, 0, 2, 0), Focusable = false, Background = Brushes.Transparent }.Bind(Control.BorderBrushProperty, "RibbonBorder");
            b.Click += (_, _) => ActionRequested?.Invoke(action, null);
            return b;
        }
        buttons.Children.Add(Tool("A+", "New Style", "new"));
        footer.Children.Add(buttons);
        _preview.Checked += (_, _) => Rebuild();
        _preview.Unchecked += (_, _) => Rebuild();

        var scroller = new ScrollViewer { Content = _rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false };
        var dock = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(footer, Dock.Bottom);
        dock.Children.Add(header);
        dock.Children.Add(footer);
        dock.Children.Add(scroller);
        Child = dock;
    }

    public void Refresh(StyleSheet sheet, IReadOnlyList<DocStyle> styles, string currentId)
    {
        _sheet = sheet;
        Items = styles;
        _current = currentId;
        Rebuild();
    }

    public void SetCurrent(string id)
    {
        if (_current == id) return;
        if (_current != null && _byId.TryGetValue(_current, out var old)) Paint(old, false);
        _current = id;
        if (id != null && _byId.TryGetValue(id, out var row)) { Paint(row, true); row.BringIntoView(); }
    }

    private void Paint(Border row, bool selected)
    {
        row.Background = selected ? Selected : row.IsMouseOver ? Hover : Brushes.Transparent;
        row.BorderBrush = selected ? Accent : Brushes.Transparent;
    }

    private void Rebuild()
    {
        _rows.Children.Clear();
        _byId.Clear();
        if (_sheet == null) return;
        var clear = Row(null, "Clear All", null);
        _rows.Children.Add(clear);
        foreach (var s in Items)
        {
            var row = Row(s, s.DisplayName, s.IsLinked ? "¶a" : s.IsCharacter ? "a" : "¶");
            _byId[s.Id] = row;
            _rows.Children.Add(row);
            if (s.Id == _current) Paint(row, true);
        }
    }

    private Border Row(DocStyle s, string label, string kind)
    {
        var name = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 12.5, Foreground = Theme.Brush("TextBrush") };
        if (s != null && ShowPreview)
        {
            var p = _sheet.Resolve(s);
            name.FontFamily = new FontFamily(p.Font ?? DocStyles.DefaultFont);
            name.FontSize = Math.Clamp(Units.PtToPx(p.SizePt ?? 11), 11, 20);
            name.FontWeight = p.Bold == true ? FontWeights.Bold : FontWeights.Normal;
            name.FontStyle = p.Italic == true ? FontStyles.Italic : FontStyles.Normal;
            if (p.Color is Color c) name.Foreground = new SolidColorBrush(Theme.IsDark && Theme.Contrast(c, Theme.Color("PaneBackground")) < 4.5 ? Theme.DarkPageColor(c) : c);
            if (p.Underline == true) name.TextDecorations = TextDecorations.Underline;
        }
        var glyph = new TextBlock { Text = kind ?? "", Foreground = Theme.Brush("SubtleTextBrush"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 4, 0), FontSize = 12 };
        var more = new Button
        {
            Content = new TextBlock { Text = "▾", FontSize = 10 }, Width = 18, Height = 18, Padding = new Thickness(0), Focusable = false,
            Visibility = Visibility.Hidden, ToolTip = "Style options",
        };
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(more, 1);
        Grid.SetColumn(glyph, 2);
        grid.Children.Add(name);
        if (s != null) grid.Children.Add(more);
        grid.Children.Add(glyph);
        var row = new Border
        {
            Child = grid, Padding = new Thickness(10, 3, 4, 3), Margin = new Thickness(4, 0, 4, 0), MinHeight = 26,
            BorderThickness = new Thickness(1), BorderBrush = Brushes.Transparent, Background = Brushes.Transparent, Cursor = Cursors.Hand,
            ToolTip = s == null ? "Clear the formatting of the selection" : StyleOps.Describe(_sheet, s), Tag = s,
        };
        row.MouseEnter += (_, _) => { if (s != null) more.Visibility = Visibility.Visible; if (s == null || s.Id != _current) row.Background = Hover; };
        row.MouseLeave += (_, _) => { more.Visibility = Visibility.Hidden; Paint(row, s != null && s.Id == _current); };
        row.MouseLeftButtonUp += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject d && IsInside(d, more)) return;
            if (s == null) ActionRequested?.Invoke("clear", null); else ApplyRequested?.Invoke(s);
        };
        more.Click += (_, _) => ShowMenu(s, more);
        row.MouseRightButtonUp += (_, e) => { if (s != null) { ShowMenu(s, row); e.Handled = true; } };
        return row;
    }

    private static bool IsInside(DependencyObject d, DependencyObject ancestor)
    {
        for (; d != null; d = VisualTreeHelper.GetParent(d) ?? LogicalTreeHelper.GetParent(d))
            if (d == ancestor) return true;
        return false;
    }

    /// <summary>The menu of a style (hover ▾ / right-click).</summary>
    public ContextMenu BuildMenu(DocStyle s)
    {
        var menu = new ContextMenu();
        void Add(string header, string action, bool enabled = true)
        {
            var mi = new MenuItem { Header = header, IsEnabled = enabled, Padding = new Thickness(4, 4, 4, 4) };
            mi.Click += (_, _) => ActionRequested?.Invoke(action, s);
            menu.Items.Add(mi);
        }
        var n = CountOf(s);
        Add($"Update {s.DisplayName} to Match Selection", "update");
        Add("Modify...", "modify");
        Add(n == 0 ? "Select All: (No Data)" : $"Select All {n} Instance(s)", "select", n > 0);
        menu.Items.Add(new Separator());
        if (s.Custom || s.OriginalXml == null && !s.Latent && !s.IsDefault) Add($"Delete {s.DisplayName}...", "delete");
        Add(s.QFormat ? "Remove from Style Gallery" : "Add to Style Gallery", "gallery");
        return menu;
    }

    private void ShowMenu(DocStyle s, FrameworkElement target)
    {
        var menu = BuildMenu(s);
        menu.PlacementTarget = target;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }
}
