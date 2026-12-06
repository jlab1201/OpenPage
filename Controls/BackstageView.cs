using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using OpenPage.Services;

namespace OpenPage.Controls;

/// <summary>
/// File backstage view: a neutral navigation column on the left (accent bar on the selected item) (← back, Home, New, Open, Info, Save,
/// Save As, Print, Export, Close, and Help / Options / About at the bottom) and the selected page on the right. It is only
/// the shell and the shared look; MainWindow.Backstage.cs builds the pages and handles the commands.
/// </summary>
public class BackstageView : Grid
{
    // Theme colors (Themes/Light.xaml, Dark.xaml). Pages are rebuilt when they are shown, and the whole view is rebuilt
    // on a theme switch (MainWindow.Theme.cs); the shared templates refer to the keys dynamically.
    public static Brush NavBackground => Theme.Brush("BackstageNavBackground");
    public static Brush Accent => Theme.Brush("AccentBrush");
    public static Brush AccentFill => Theme.Brush("AccentFillBrush");
    public static Brush Text => Theme.Brush("TextBrush");
    public static Brush SubText => Theme.Brush("SubtleTextBrush");
    public static Brush Line => Theme.Brush("DividerBrush");
    public static Brush Frame => Theme.Brush("FrameBorder");
    public static readonly FontFamily IconFont = new("Segoe Fluent Icons, Segoe MDL2 Assets");

    /// <summary>(page, label, glyph or null). Pages after the first null entry go to the bottom group.</summary>
    public static readonly (string Page, string Label, string Glyph)[] Items =
    {
        ("Home", "Home", ""), ("New", "New", ""), ("Open", "Open", ""), (null, null, null),
        ("Info", "Info", null), ("Save", "Save", null), ("SaveAs", "Save As", null), ("Print", "Print", null),
        ("Export", "Export", null), ("Close", "Close", null),
    };

    public static readonly (string Page, string Label)[] BottomItems = { ("Help", "Help"), ("About", "About"), ("Options", "Options") };

    private readonly ContentControl _content = new();
    private readonly ScrollViewer _scroller;
    private readonly Dictionary<string, Button> _nav = new();

    /// <summary>A navigation item was clicked ("Back" for the arrow).</summary>
    public event Action<string> NavigateRequested;

    public string CurrentPage { get; private set; }

    public BackstageView()
    {
        this.Bind(BackgroundProperty, "BackstageBackground");
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(176) });
        ColumnDefinitions.Add(new ColumnDefinition());

        var top = new StackPanel();
        var back = NavButton("Back", null, "", 52);
        back.ToolTip = "Back to the document (Esc)";
        top.Children.Add(back);
        foreach (var (page, label, glyph) in Items)
        {
            if (page == null)
            {
                top.Children.Add(new Border { Height = 1, Margin = new Thickness(18, 8, 18, 8) }.Bind(Border.BackgroundProperty, "BackstageNavRule"));
                continue;
            }
            var b = NavButton(page, label, glyph, 40);
            _nav[page] = b;
            top.Children.Add(b);
        }
        var bottom = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        foreach (var (page, label) in BottomItems)
        {
            var b = NavButton(page, label, null, 38);
            _nav[page] = b;
            bottom.Children.Add(b);
        }
        var nav = new DockPanel { LastChildFill = false }.Bind(Panel.BackgroundProperty, "BackstageNavBackground");
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(bottom, Dock.Bottom);
        nav.Children.Add(top);
        nav.Children.Add(bottom);
        Children.Add(nav);

        _scroller = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _content,
            Focusable = false,
        };
        SetColumn(_scroller, 1);
        Children.Add(_scroller);
        SetResourceReference(TextElement.ForegroundProperty, "TextBrush");
        TextElement.SetFontFamily(this, new FontFamily("Segoe UI"));
    }

    /// <summary>Shows a page and highlights its navigation item. scroll: false for pages that manage their own scrolling (Print).</summary>
    public void SetPage(string page, UIElement content, bool scroll = true)
    {
        CurrentPage = page;
        foreach (var (name, button) in _nav) button.Tag = name == page ? "selected" : null;
        _scroller.VerticalScrollBarVisibility = scroll ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        _content.Content = content;
        _scroller.ScrollToTop();
    }

    public UIElement PageContent => _content.Content as UIElement;

    public Button NavItem(string page) => _nav.TryGetValue(page, out var b) ? b : null;

    private Button NavButton(string page, string label, string glyph, double height)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (glyph != null)
            panel.Children.Add(new TextBlock { Text = glyph, FontFamily = IconFont, FontSize = label == null ? 18 : 16, Width = label == null ? 22 : 26, VerticalAlignment = VerticalAlignment.Center }.Bind(TextBlock.ForegroundProperty, "BackstageNavText"));
        if (label != null)
            panel.Children.Add(new TextBlock { Text = label, FontSize = 14, VerticalAlignment = VerticalAlignment.Center }.Bind(TextBlock.ForegroundProperty, "BackstageNavText"));
        var b = new Button
        {
            Content = panel,
            Height = height,
            Padding = new Thickness(glyph != null && label == null ? 20 : 22, 0, 10, 0),
            Template = NavTemplate(),
            Cursor = Cursors.Hand,
            Focusable = true,
            HorizontalContentAlignment = HorizontalAlignment.Left,
        };
        AutomationProperties(b, label ?? "Back");
        b.Click += (_, _) => NavigateRequested?.Invoke(page);
        return b;
    }

    private static void AutomationProperties(Button b, string name) => System.Windows.Automation.AutomationProperties.SetName(b, name);

    private static ControlTemplate _navTemplate;

    private static ControlTemplate NavTemplate()
    {
        if (_navTemplate != null) return _navTemplate;
        var t = new ControlTemplate(typeof(Button));
        var bd = new FrameworkElementFactory(typeof(Border), "Bd");
        bd.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        var grid = new FrameworkElementFactory(typeof(Grid));
        var bar = new FrameworkElementFactory(typeof(Border), "Bar");
        bar.SetValue(FrameworkElement.WidthProperty, 4.0);
        bar.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Left);
        bar.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 6, 0, 6));
        bar.SetValue(Border.CornerRadiusProperty, new CornerRadius(0, 2, 2, 0));
        bar.SetResourceReference(Border.BackgroundProperty, "BackstageNavBar");
        bar.SetValue(UIElement.VisibilityProperty, Visibility.Collapsed);
        var pad = new FrameworkElementFactory(typeof(Border));
        pad.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        cp.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Left);
        pad.AppendChild(cp);
        grid.AppendChild(pad);
        grid.AppendChild(bar);
        bd.AppendChild(grid);
        t.VisualTree = bd;
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, Theme.Ref("BackstageNavHover"), "Bd"));
        var selected = new Trigger { Property = FrameworkElement.TagProperty, Value = "selected" };
        selected.Setters.Add(new Setter(Border.BackgroundProperty, Theme.Ref("BackstageNavSelected"), "Bd"));
        selected.Setters.Add(new Setter(UIElement.VisibilityProperty, Visibility.Visible, "Bar"));
        t.Triggers.Add(hover);
        t.Triggers.Add(selected);
        return _navTemplate = t;
    }

    #region Shared building blocks for pages

    public static Brush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    /// <summary>The page's outer panel with its big title ("Home", "New", "Info"...).</summary>
    public static StackPanel Page(string title, double maxWidth = 1100)
    {
        var panel = new StackPanel { Margin = new Thickness(44, 26, 44, 30), MaxWidth = maxWidth, HorizontalAlignment = HorizontalAlignment.Left };
        panel.Children.Add(PageTitle(title));
        return panel;
    }

    public static TextBlock PageTitle(string text) => new()
    {
        Text = text,
        FontSize = 34,
        FontFamily = new FontFamily("Segoe UI Light"),
        Margin = new Thickness(0, 0, 0, 18),
        Foreground = Text,
    };

    public static TextBlock Header(string text, double top = 6) => new()
    {
        Text = text,
        FontSize = 16,
        FontWeight = FontWeights.SemiBold,
        Margin = new Thickness(0, top, 0, 10),
        Foreground = Text,
    };

    public static TextBlock Sub(string text, double size = 12) => new()
    {
        Text = text,
        FontSize = size,
        Foreground = SubText,
        TextWrapping = TextWrapping.Wrap,
    };

    public static Border Rule(double top = 6, double bottom = 12) => new() { Height = 1, Background = Line, Margin = new Thickness(0, top, 0, bottom) };

    /// <summary>A flat button that highlights on hover (rows, tiles, places).</summary>
    public static Button Flat(object content, Thickness padding)
    {
        var b = new Button { Content = content, Padding = padding, Template = FlatTemplate(), Cursor = Cursors.Hand, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        return b;
    }

    private static ControlTemplate _flat;

    private static ControlTemplate FlatTemplate()
    {
        if (_flat != null) return _flat;
        var t = new ControlTemplate(typeof(Button));
        var bd = new FrameworkElementFactory(typeof(Border), "Bd");
        bd.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        bd.SetValue(Border.BorderBrushProperty, Brushes.Transparent);
        bd.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        bd.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(ContentPresenter.HorizontalAlignmentProperty, new TemplateBindingExtension(Control.HorizontalContentAlignmentProperty));
        cp.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        bd.AppendChild(cp);
        t.VisualTree = bd;
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, Theme.Ref("BackstageHover"), "Bd"));
        var focus = new Trigger { Property = UIElement.IsKeyboardFocusedProperty, Value = true };
        focus.Setters.Add(new Setter(Border.BorderBrushProperty, Theme.Ref("FocusBorder"), "Bd"));
        var pressed = new Trigger { Property = ButtonBase.IsPressedProperty, Value = true };
        pressed.Setters.Add(new Setter(Border.BackgroundProperty, Theme.Ref("BackstagePressed"), "Bd"));
        var selected = new Trigger { Property = FrameworkElement.TagProperty, Value = "selected" };
        selected.Setters.Add(new Setter(Border.BackgroundProperty, Theme.Ref("BackstageSelectedRow"), "Bd"));
        var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.45, "Bd"));
        t.Triggers.Add(hover);
        t.Triggers.Add(focus);
        t.Triggers.Add(selected);
        t.Triggers.Add(pressed);
        t.Triggers.Add(disabled);
        return _flat = t;
    }

    /// <summary>A template tile: the page thumbnail with its name below (File › Home / New).</summary>
    public static Button TemplateTile(string id, string name, string tooltip, Action click)
    {
        var stack = new StackPanel { Width = 152 };
        stack.Children.Add(new Border
        {
            Width = 150, Height = 194,
            BorderBrush = Frame, BorderThickness = new Thickness(1),
            Background = Brushes.White, // a page preview: paper stays white
            Child = BackstageThumbnails.For(id),
        });
        stack.Children.Add(new TextBlock { Text = name, FontSize = 12.5, Margin = new Thickness(2, 7, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis });
        var b = Flat(stack, new Thickness(6));
        b.ToolTip = tooltip;
        b.Margin = new Thickness(0, 0, 10, 10);
        b.Click += (_, _) => click();
        return b;
    }

    /// <summary>A recent document row: icon, name, folder, date, and a pin toggle.</summary>
    public static Button FileRow(string name, string folder, string date, bool pinned, Action open, Action togglePin, bool missing = false)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(170) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
        var icon = DocIcon(missing);
        grid.Children.Add(icon);
        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0) };
        texts.Children.Add(new TextBlock { Text = name, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = missing ? SubText : Text });
        texts.Children.Add(new TextBlock { Text = folder, FontSize = 11.5, Foreground = SubText, TextTrimming = TextTrimming.CharacterEllipsis });
        SetColumn(texts, 1);
        grid.Children.Add(texts);
        var when = new TextBlock { Text = date, FontSize = 12, Foreground = SubText, VerticalAlignment = VerticalAlignment.Center };
        SetColumn(when, 2);
        grid.Children.Add(when);
        if (togglePin != null)
        {
            var pin = new Button
            {
                Content = new TextBlock { Text = pinned ? "" : "", FontFamily = IconFont, FontSize = 13, Foreground = pinned ? Accent : SubText },
                Template = FlatTemplate(), Padding = new Thickness(7), Cursor = Cursors.Hand, VerticalAlignment = VerticalAlignment.Center,
                ToolTip = pinned ? "Unpin from list" : "Pin to list",
                Opacity = pinned ? 1 : 0.6,
            };
            pin.Click += (_, e) => { e.Handled = true; togglePin(); };
            SetColumn(pin, 3);
            grid.Children.Add(pin);
        }
        var b = Flat(grid, new Thickness(6, 5, 6, 5));
        b.ToolTip = System.IO.Path.Combine(folder ?? "", name ?? "");
        b.Click += (_, _) => open();
        return b;
    }

    /// <summary>
    /// The document icon of the recent files list: a white page with a folded corner and text lines, outlined in the
    /// accent colour.
    /// </summary>
    public static FrameworkElement DocIcon(bool dim = false, double size = 28)
    {
        var canvas = new Canvas { Width = 32, Height = 32 };
        canvas.Children.Add(new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M6,3 H19.6 L26,9.4 V29 H6 Z"),
            Fill = Brushes.White, Stroke = AccentFill, StrokeThickness = 2, StrokeLineJoin = PenLineJoin.Miter,
        });
        canvas.Children.Add(new System.Windows.Shapes.Path { Data = Geometry.Parse("M19,2 V10 H27 Z"), Fill = AccentFill });
        foreach (var (y, right) in new[] { (13.0, 23.0), (17.0, 23.0), (21.0, 23.0), (25.0, 18.0) })
            canvas.Children.Add(new System.Windows.Shapes.Rectangle { Width = right - 9, Height = 2, Fill = AccentFill, Margin = new Thickness(9, y - 1, 0, 0) });
        return new Viewbox
        {
            Width = size, Height = size, Child = canvas, Stretch = Stretch.Uniform, Opacity = dim ? 0.45 : 1,
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left,
        };
    }

    /// <summary>A place on Open / Save As (Recent, This PC, Browse): big glyph, title and an optional subtitle.</summary>
    public static Button Place(string glyph, string title, string subtitle, Action click)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(new TextBlock { Text = glyph, FontFamily = IconFont, FontSize = 24, Width = 40, VerticalAlignment = VerticalAlignment.Center, Foreground = Accent });
        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(new TextBlock { Text = title, FontSize = 14 });
        if (subtitle != null) texts.Children.Add(new TextBlock { Text = subtitle, FontSize = 11.5, Foreground = SubText, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 210 });
        row.Children.Add(texts);
        var b = Flat(row, new Thickness(10, 10, 10, 10));
        b.Margin = new Thickness(0, 0, 0, 2);
        b.Width = 270;
        b.HorizontalAlignment = HorizontalAlignment.Left;
        b.HorizontalContentAlignment = HorizontalAlignment.Left;
        b.Click += (_, _) => click();
        return b;
    }

    /// <summary>A square command button with a caption on the right (Info: Inspect Document; Export: Create PDF).</summary>
    public static Grid BigCommand(string glyph, string caption, string title, string description, Action click, UIElement extra = null)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(116) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        var face = new StackPanel { Width = 92 };
        face.Children.Add(new TextBlock { Text = glyph, FontFamily = IconFont, FontSize = 32, HorizontalAlignment = HorizontalAlignment.Center, Foreground = Accent, Margin = new Thickness(0, 6, 0, 6) });
        face.Children.Add(new TextBlock { Text = caption, FontSize = 12, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Center });
        var b = Flat(face, new Thickness(6, 8, 6, 8));
        b.BorderThickness = new Thickness(1);
        b.VerticalAlignment = VerticalAlignment.Top;
        b.Click += (_, _) => click();
        var frame = new Border { BorderBrush = Frame, BorderThickness = new Thickness(1), Child = b, Width = 104, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        grid.Children.Add(frame);
        var texts = new StackPanel { Margin = new Thickness(4, 4, 0, 0) };
        texts.Children.Add(new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) });
        texts.Children.Add(Sub(description, 12.5));
        if (extra != null) texts.Children.Add(extra);
        SetColumn(texts, 1);
        grid.Children.Add(texts);
        return grid;
    }

    /// <summary>An accent-filled button (Print, Save, Create PDF).</summary>
    public static Button Primary(string text, Action click, double width = 0)
    {
        var b = new Button
        {
            Content = new TextBlock { Text = text, Foreground = Brushes.White, FontSize = 13 },
            Background = AccentFill, BorderBrush = AccentFill, Height = 32, Padding = new Thickness(18, 0, 18, 0), Cursor = Cursors.Hand,
        };
        if (width > 0) b.Width = width;
        b.Template = PrimaryTemplate();
        b.Click += (_, _) => click();
        return b;
    }

    private static ControlTemplate _primary;

    private static ControlTemplate PrimaryTemplate()
    {
        if (_primary != null) return _primary;
        var t = new ControlTemplate(typeof(Button));
        var bd = new FrameworkElementFactory(typeof(Border), "Bd");
        bd.SetResourceReference(Border.BackgroundProperty, "AccentFillBrush");
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(2));
        bd.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cp.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        bd.AppendChild(cp);
        t.VisualTree = bd;
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, Theme.Ref("PrimaryButtonHover"), "Bd"));
        var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.5, "Bd"));
        t.Triggers.Add(hover);
        t.Triggers.Add(disabled);
        return _primary = t;
    }

    /// <summary>A hyperlink-looking button.</summary>
    public static Button Link(string text, Action click)
    {
        var tb = new TextBlock { Text = text, Foreground = Accent, FontSize = 12.5, Cursor = Cursors.Hand };
        var b = new Button { Content = tb, Template = LinkTemplate(), Cursor = Cursors.Hand, HorizontalAlignment = HorizontalAlignment.Left };
        b.MouseEnter += (_, _) => tb.TextDecorations = TextDecorations.Underline;
        b.MouseLeave += (_, _) => tb.TextDecorations = null;
        b.Click += (_, _) => click();
        return b;
    }

    private static ControlTemplate _link;

    private static ControlTemplate LinkTemplate()
    {
        if (_link != null) return _link;
        var t = new ControlTemplate(typeof(Button));
        t.VisualTree = new FrameworkElementFactory(typeof(ContentPresenter));
        return _link = t;
    }

    #endregion
}
