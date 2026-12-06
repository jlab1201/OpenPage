using System.ComponentModel;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using OpenPage.Document.PdfEdit;
using OpenPage.Services;

namespace OpenPage.Dialogs;

/// <summary>What the Remove Watermark dialog was closed with.</summary>
public enum WatermarkDialogOutcome { Cancel, Remove }

/// <summary>One line of the Remove Watermark list: a category heading (with its expander and tick box) or a candidate with
/// its tick box.</summary>
public sealed class WatermarkRow : INotifyPropertyChanged
{
    private bool _checked, _expanded;
    private bool? _sectionChecked = false;
    private string _sectionCount = "";

    /// <summary>The candidate (null for a heading).</summary>
    public WatermarkCandidate Candidate { get; init; }
    /// <summary>The heading's name (null for a candidate).</summary>
    public string Header { get; init; }
    public WatermarkCategory Category { get; init; }
    /// <summary>A candidate's heading; a heading's candidates.</summary>
    public WatermarkRow Section { get; internal set; }
    internal List<WatermarkRow> Items { get; } = new();

    public string Title => Candidate?.Description ?? "";
    /// <summary>The "?" icon's tooltip: why it can't be seen ("Hidden from view: ..."), the full text (the title ends with
    /// "..." when it is very long), then kind, pages, where it is (in the search results) and signals.</summary>
    public string Tip
    {
        get
        {
            if (Candidate == null) return null;
            int n = Candidate.Pages.Count;
            var text = Candidate.Text.Length > 0 ? Candidate.Text : Candidate.Description;
            var kind = Candidate.IsSearchResult ? "Text line" + (Candidate.Hits.Count > 1 ? "s" : "") : Candidate.KindName;
            var hidden = Candidate.HiddenText;
            return (hidden.Length > 0 ? "Hidden from view: " + hidden + "\n\n" : "")
                   + text + "\n\nKind: " + kind + "\nPages: " + Candidate.PagesText + (n > 1 ? $" ({n} pages)" : "")
                   + (_inSearch && Candidate.Location.Length > 0 ? "\nWhere: " + Candidate.Location : "")
                   + (Candidate.Reasons.Length > 0 ? "\nSignals: " + Candidate.Reasons : "")
                   + (_inSearch && _match != null ? $"\nMatches: \"{_match}\"" : "");
        }
    }
    private bool _inSearch;
    private string _match;
    /// <summary>Whether the row is shown in the search results now (flat, with its place as a tag).</summary>
    public bool ShownInSearch => _inSearch;
    internal void SetSearch(bool on, string match)
    {
        _inSearch = on;
        _match = on ? match : null;
        Changed(nameof(ItemMargin));
        Changed(nameof(LocationTag));
        Changed(nameof(TagVisibility));
        Changed(nameof(Tip));
    }
    /// <summary>The small tag after the title: in the search results where the item is ("Header", "Footer", "Body",
    /// "Graphic"; mixed: "Header 12 · Body 1"); in its category "found by search" for an item that only a search lists,
    /// "less likely" for one listed although it scores low, "hidden" for hidden text listed from its lines.</summary>
    public string LocationTag => Candidate == null ? "" : _inSearch ? Candidate.Location
        : Candidate.PickedFromPreview ? "picked from preview" : Candidate.IsSearchResult ? "found by search"
        : Candidate.LessLikely ? "less likely" : Candidate.FromLines && Candidate.Hidden != WatermarkHidden.None ? "hidden" : "";
    public Visibility TagVisibility => string.IsNullOrEmpty(LocationTag) ? Visibility.Collapsed : Visibility.Visible;
    internal void TipChanged() { Changed(nameof(Tip)); Changed(nameof(LocationTag)); Changed(nameof(TagVisibility)); }
    /// <summary>The Item column's width, shared by all rows (set by the dialog).</summary>
    public WatermarkColumns Columns { get; internal set; }
    /// <summary>The Pages column: how many pages the item is on ("1,092").</summary>
    public string PagesCount => Candidate == null ? "" : Candidate.Pages.Count.ToString("N0");
    private bool _focusedRow;
    /// <summary>Whether this is the row clicked (or moved to with Up / Down): highlighted, and shown in the preview.</summary>
    public bool IsFocusedRow
    {
        get => _focusedRow;
        internal set { if (_focusedRow == value) return; _focusedRow = value; Changed(nameof(IsFocusedRow)); }
    }
    public string InfoName => Candidate == null ? null : "Details of " + Title;
    public Visibility HeaderVisibility => Header != null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility RowVisibility => Header == null ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>A candidate's margin in the list: items sit 42px in (under the heading's text); search results are flat.</summary>
    public Thickness ItemMargin => _inSearch ? new Thickness(6, 2, 8, 2) : new Thickness(42, 2, 8, 2);
    private bool _hasItems;
    /// <summary>A heading: whether the category holds any item (an empty one is shown dimmed, "None found", with no arrow).</summary>
    public bool HasItems => _hasItems;
    public double HeaderOpacity => _hasItems ? 1 : 0.55;
    internal void SetHasItems(bool on) { if (_hasItems == on) return; _hasItems = on; Changed(nameof(HasItems)); Changed(nameof(HeaderOpacity)); }
    public string SelectAllName => Header == null ? null : "Select all " + Header;

    public bool IsChecked
    {
        get => _checked;
        set
        {
            if (_checked == value) return;
            _checked = value;
            Changed(nameof(IsChecked));
            Toggled?.Invoke(this);
        }
    }

    /// <summary>A heading: its tick box (true all, false none, null some). Ticking it (true / false) ticks or clears all its
    /// candidates, also when it is collapsed.</summary>
    public bool? SectionChecked
    {
        get => _sectionChecked;
        set
        {
            if (value == null || _sectionChecked == value) { SetSectionState(_sectionChecked); return; }
            _sectionChecked = value;
            SectionToggled?.Invoke(this, value.Value);
        }
    }

    /// <summary>A heading: "3 of 12 selected".</summary>
    public string SectionCount => _sectionCount;

    /// <summary>A heading: whether its candidates are listed.</summary>
    public bool IsExpanded
    {
        get => _expanded;
        set
        {
            if (_expanded == value) return;
            _expanded = value;
            Changed(nameof(IsExpanded));
            ExpandedChanged?.Invoke(this);
        }
    }

    internal void SetSectionState(bool? state)
    {
        _sectionChecked = state;
        Changed(nameof(SectionChecked));
    }

    internal void SetSectionCount(string text)
    {
        if (_sectionCount == text) return;
        _sectionCount = text;
        Changed(nameof(SectionCount));
    }

    internal void SetExpandedSilently(bool value) { _expanded = value; Changed(nameof(IsExpanded)); }

    private void Changed(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    internal event Action<WatermarkRow> Toggled;
    internal event Action<WatermarkRow, bool> SectionToggled;
    internal event Action<WatermarkRow> ExpandedChanged;
    public event PropertyChangedEventHandler PropertyChanged;
}

/// <summary>The width of the list's Item column, shared by the column header and every row (the Pages column has a fixed width).</summary>
public sealed class WatermarkColumns : INotifyPropertyChanged
{
    public const double MinItem = 120, DefaultItem = 340, PagesWidth = 64;
    private double _item = DefaultItem, _max = double.PositiveInfinity;

    /// <summary>The width the user chose (at least MinItem).</summary>
    public double ItemWidth
    {
        get => _item;
        set
        {
            value = Math.Max(MinItem, value);
            if (Math.Abs(_item - value) < 0.01) return;
            _item = value;
            Changed();
        }
    }
    /// <summary>The width in use: the chosen one, narrowed so the Pages column stays inside a narrow list.</summary>
    public double Effective => Math.Min(_item, Math.Max(MinItem, _max));
    public GridLength ItemGridLength => new(Effective);
    internal void SetMax(double max)
    {
        if (Math.Abs(_max - max) < 0.5) return;
        _max = max;
        Changed();
    }
    private void Changed()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ItemWidth)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ItemGridLength)));
    }
    public event PropertyChangedEventHandler PropertyChanged;
}

/// <summary>A row's title, its tag and its "?": the tag (when there is one) and the icon sit right after the text; a title too
/// long for the row is cut with "..." and the tag and icon stay visible (first child: the title, second: the icon, third,
/// optional: the tag).</summary>
public sealed class TrimThenIcon : Panel
{
    private const double Gap = 6;

    private UIElement Tag3 => InternalChildren.Count > 2 && InternalChildren[2].Visibility != Visibility.Collapsed ? InternalChildren[2] : null;

    protected override Size MeasureOverride(Size available)
    {
        if (InternalChildren.Count < 2) return new Size();
        var title = InternalChildren[0];
        var icon = InternalChildren[1];
        icon.Measure(new Size(double.PositiveInfinity, available.Height));
        double fixedW = icon.DesiredSize.Width + Gap, h = icon.DesiredSize.Height;
        if (InternalChildren.Count > 2) InternalChildren[2].Measure(new Size(double.PositiveInfinity, available.Height));
        if (Tag3 is { } tag) { fixedW += tag.DesiredSize.Width + Gap; h = Math.Max(h, tag.DesiredSize.Height); }
        double room = double.IsInfinity(available.Width) ? double.PositiveInfinity : Math.Max(0, available.Width - fixedW);
        title.Measure(new Size(room, available.Height));
        return new Size(title.DesiredSize.Width + fixedW, Math.Max(title.DesiredSize.Height, h));
    }

    protected override Size ArrangeOverride(Size final)
    {
        if (InternalChildren.Count < 2) return final;
        var title = InternalChildren[0];
        var icon = InternalChildren[1];
        double w = title.DesiredSize.Width;
        title.Arrange(new Rect(0, (final.Height - title.DesiredSize.Height) / 2, w, title.DesiredSize.Height));
        double x = w + Gap;
        if (Tag3 is { } tag)
        {
            tag.Arrange(new Rect(x, (final.Height - tag.DesiredSize.Height) / 2, tag.DesiredSize.Width, tag.DesiredSize.Height));
            x += tag.DesiredSize.Width + Gap;
        }
        else if (InternalChildren.Count > 2) InternalChildren[2].Arrange(new Rect(x, 0, 0, 0));
        icon.Arrange(new Rect(x, (final.Height - icon.DesiredSize.Height) / 2, icon.DesiredSize.Width, icon.DesiredSize.Height));
        return final;
    }
}

/// <summary>
/// PDF › Remove Watermark (MainWindow.Watermark.cs): what was found in the PDF (Document/PdfEdit/PdfWatermarks.cs) in
/// collapsible categories - Headers, Footers, Body and Graphics (only Body starts open; an empty one shows "None found"
/// and no arrow; nothing is ticked when it opens, Remove stays off until something is) - each heading with a tick box for
/// all its items (also when collapsed) and "X of Y selected"; a "Select all" tick box above the list (ticked all, empty
/// none, filled some); a search box (Search or Enter) that finds the items with a line of text containing the words:
/// the SAME rows the categories hold (one row per item, so a tick in the results is the tick in the category, and the
/// counts are always those of the category rows), plus - for lines no listed item draws - groups made with the categories'
/// rules, added to their category ("found by search"; an unticked one goes again when the search is cleared or
/// replaced). While a search is shown the list holds only its results, each with a tag saying where it is (Header /
/// Footer / Body / Graphic); clearing it brings the categories back with the ticked results' categories open. Items that
/// can't be seen say "Hidden from view: ..." first in their "?" (the caller's contrast sampler adds text drawn in the colour
/// of what is behind it). The list is virtualized (collapsed categories aren't even in it), and bulk ticks validate and
/// refresh the preview once. Also the pages to clean (all, or a range like "1-3, 5"); a before / after preview of one page
/// (rendered by the caller as the ticks change, after a short pause; the focused item outlined through the page's crop box
/// and rotation, WatermarkScan.ToView); and a note about permission.
/// </summary>
public class WatermarkDialog : Window
{
    public const string PermissionNote = "Only remove watermarks from documents you own or have permission to modify.";

    private const string ListXaml =
        "<ItemsControl xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:d=\"clr-namespace:OpenPage.Dialogs;assembly=OpenPage\" " +
        "VirtualizingPanel.IsVirtualizing=\"True\" VirtualizingPanel.VirtualizationMode=\"Recycling\" VirtualizingPanel.ScrollUnit=\"Pixel\" " +
        "ScrollViewer.CanContentScroll=\"True\" Focusable=\"True\" FocusVisualStyle=\"{x:Null}\" KeyboardNavigation.TabNavigation=\"Continue\">" +
        "<ItemsControl.Template><ControlTemplate TargetType=\"ItemsControl\">" +
        "<ScrollViewer Padding=\"6\" CanContentScroll=\"True\" VerticalScrollBarVisibility=\"Auto\" HorizontalScrollBarVisibility=\"Disabled\" Focusable=\"False\">" +
        "<ItemsPresenter/></ScrollViewer></ControlTemplate></ItemsControl.Template>" +
        "<ItemsControl.ItemsPanel><ItemsPanelTemplate><VirtualizingStackPanel/></ItemsPanelTemplate></ItemsControl.ItemsPanel>" +
        "<ItemsControl.ItemTemplate><DataTemplate><Grid>" +
        // a heading: chevron, tri-state tick box, name, "n of m selected"; the whole line opens / closes the category
        "<Grid Visibility=\"{Binding HeaderVisibility, Mode=OneTime}\" Margin=\"0,6,0,2\" Height=\"26\" Opacity=\"{Binding HeaderOpacity}\">" +
        "<Grid.ColumnDefinitions><ColumnDefinition Width=\"18\"/><ColumnDefinition Width=\"24\"/><ColumnDefinition Width=\"*\"/><ColumnDefinition Width=\"Auto\"/></Grid.ColumnDefinitions>" +
        "<ToggleButton Grid.ColumnSpan=\"4\" IsChecked=\"{Binding IsExpanded, Mode=TwoWay}\" IsEnabled=\"{Binding HasItems}\" Focusable=\"True\" Cursor=\"Hand\" AutomationProperties.Name=\"{Binding Header, Mode=OneTime}\">" +
        "<ToggleButton.Template><ControlTemplate TargetType=\"ToggleButton\"><Border x:Name=\"bg\" Background=\"Transparent\" CornerRadius=\"3\">" +
        "<Path x:Name=\"chev\" Data=\"M0,0 L4,4 L0,8\" Stroke=\"{DynamicResource TextBrush}\" StrokeThickness=\"1.6\" StrokeLineJoin=\"Round\" " +
        "HorizontalAlignment=\"Left\" VerticalAlignment=\"Center\" Margin=\"6,0,0,0\" RenderTransformOrigin=\"0.5,0.5\"><Path.RenderTransform><RotateTransform Angle=\"0\"/></Path.RenderTransform></Path></Border>" +
        "<ControlTemplate.Triggers><Trigger Property=\"IsMouseOver\" Value=\"True\"><Setter TargetName=\"bg\" Property=\"Background\" Value=\"#1E808080\"/></Trigger>" +
        "<Trigger Property=\"IsEnabled\" Value=\"False\"><Setter TargetName=\"chev\" Property=\"Visibility\" Value=\"Hidden\"/></Trigger>" +
        "<Trigger Property=\"IsChecked\" Value=\"True\"><Setter TargetName=\"chev\" Property=\"RenderTransform\"><Setter.Value><RotateTransform Angle=\"90\"/></Setter.Value></Setter></Trigger>" +
        "</ControlTemplate.Triggers></ControlTemplate></ToggleButton.Template></ToggleButton>" +
        "<CheckBox Grid.Column=\"1\" IsChecked=\"{Binding SectionChecked, Mode=TwoWay}\" IsEnabled=\"{Binding HasItems}\" AutomationProperties.Name=\"{Binding SelectAllName, Mode=OneTime}\" " +
        "ToolTip=\"Tick or clear every item in this category\" VerticalAlignment=\"Center\" HorizontalAlignment=\"Left\"/>" +
        "<TextBlock Grid.Column=\"2\" Text=\"{Binding Header, Mode=OneTime}\" FontWeight=\"SemiBold\" VerticalAlignment=\"Center\" IsHitTestVisible=\"False\" Foreground=\"{DynamicResource TextBrush}\"/>" +
        "<TextBlock Grid.Column=\"3\" Text=\"{Binding SectionCount}\" Margin=\"10,0,8,0\" Opacity=\"0.75\" FontSize=\"11.5\" VerticalAlignment=\"Center\" IsHitTestVisible=\"False\" Foreground=\"{DynamicResource TextBrush}\"/>" +
        "</Grid>" +
        // an item: a row with the Item column (tick box, title, "?" right after the title - cut with an ellipsis when too long) and the
        // Pages column; clicking it (not the tick box) focuses it - the highlight - and shows it in the preview
        "<Border Visibility=\"{Binding RowVisibility, Mode=OneTime}\" Margin=\"0,1,0,1\" BorderThickness=\"1\" CornerRadius=\"3\">" +
        "<Border.Style><Style TargetType=\"Border\"><Setter Property=\"Background\" Value=\"Transparent\"/><Setter Property=\"BorderBrush\" Value=\"Transparent\"/>" +
        "<Style.Triggers><DataTrigger Binding=\"{Binding IsFocusedRow}\" Value=\"True\"><Setter Property=\"Background\" Value=\"#2E3B82F6\"/><Setter Property=\"BorderBrush\" Value=\"#903B82F6\"/></DataTrigger></Style.Triggers></Style></Border.Style>" +
        "<Grid><Grid.ColumnDefinitions><ColumnDefinition Width=\"{Binding Columns.ItemGridLength}\"/><ColumnDefinition Width=\"64\"/></Grid.ColumnDefinitions>" +
        "<Grid Margin=\"{Binding ItemMargin}\"><Grid.ColumnDefinitions><ColumnDefinition Width=\"Auto\"/><ColumnDefinition Width=\"*\"/></Grid.ColumnDefinitions>" +
        "<CheckBox IsChecked=\"{Binding IsChecked, Mode=TwoWay}\" VerticalAlignment=\"Center\" AutomationProperties.Name=\"{Binding Title, Mode=OneTime}\" ToolTip=\"Tick to remove this item\"/>" +
        "<d:TrimThenIcon Grid.Column=\"1\" Margin=\"8,0,0,0\" VerticalAlignment=\"Center\">" +
        "<TextBlock Text=\"{Binding Title, Mode=OneTime}\" TextTrimming=\"CharacterEllipsis\" TextWrapping=\"NoWrap\" Foreground=\"{DynamicResource TextBrush}\" ToolTip=\"{Binding Tip}\"/>" +
        "<Button Tag=\"info\" Width=\"18\" Height=\"18\" VerticalAlignment=\"Center\" Cursor=\"Help\" " +
        "AutomationProperties.Name=\"{Binding InfoName, Mode=OneTime}\" ToolTip=\"{Binding Tip}\" ToolTipService.InitialShowDelay=\"150\" ToolTipService.ShowDuration=\"60000\">" +
        "<Button.Template><ControlTemplate TargetType=\"Button\"><Border x:Name=\"ring\" Width=\"16\" Height=\"16\" CornerRadius=\"8\" BorderThickness=\"1\" Background=\"Transparent\" " +
        "BorderBrush=\"{DynamicResource TextBrush}\" Opacity=\"0.6\"><TextBlock Text=\"?\" FontSize=\"10.5\" FontWeight=\"Bold\" HorizontalAlignment=\"Center\" VerticalAlignment=\"Center\" " +
        "Foreground=\"{DynamicResource TextBrush}\"/></Border><ControlTemplate.Triggers>" +
        "<Trigger Property=\"IsMouseOver\" Value=\"True\"><Setter TargetName=\"ring\" Property=\"Opacity\" Value=\"1\"/><Setter TargetName=\"ring\" Property=\"Background\" Value=\"#28808080\"/></Trigger>" +
        "<Trigger Property=\"IsKeyboardFocused\" Value=\"True\"><Setter TargetName=\"ring\" Property=\"Opacity\" Value=\"1\"/><Setter TargetName=\"ring\" Property=\"BorderThickness\" Value=\"2\"/></Trigger>" +
        "</ControlTemplate.Triggers></ControlTemplate></Button.Template></Button>" +
        // the tag: where a search result is (Header / Footer / Body / Graphic), or "found by search" in its category
        "<Border Visibility=\"{Binding TagVisibility}\" CornerRadius=\"7\" Padding=\"6,0,6,1\" VerticalAlignment=\"Center\" Background=\"#22808080\" IsHitTestVisible=\"False\">" +
        "<TextBlock Text=\"{Binding LocationTag}\" FontSize=\"10.5\" Opacity=\"0.85\" Foreground=\"{DynamicResource TextBrush}\"/></Border>" +
        "</d:TrimThenIcon></Grid>" +
        "<TextBlock Grid.Column=\"1\" Text=\"{Binding PagesCount, Mode=OneTime}\" HorizontalAlignment=\"Right\" VerticalAlignment=\"Center\" Margin=\"0,0,8,0\" Opacity=\"0.85\" IsHitTestVisible=\"False\" Foreground=\"{DynamicResource TextBrush}\"/>" +
        "</Grid></Border></Grid></DataTemplate></ItemsControl.ItemTemplate></ItemsControl>";

    private static readonly (WatermarkCategory Category, string Name)[] Categories =
    {
        (WatermarkCategory.Headers, "Headers"),
        (WatermarkCategory.Footers, "Footers"),
        (WatermarkCategory.Body, "Body"),
        (WatermarkCategory.Graphics, "Graphics"),
    };

    private WatermarkScan _scan;
    private readonly Func<int, IReadOnlyList<WatermarkCandidate>, int, (ImageSource Before, ImageSource After)> _preview;
    private readonly ItemsControl _list;
    private readonly List<WatermarkRow> _headers = new();
    private readonly List<WatermarkRow> _rows = new();
    private readonly Dictionary<WatermarkCandidate, WatermarkRow> _rowOf = new();
    private List<WatermarkRow> _searchRows = new();
    private readonly Func<int, Rect, double> _contrast;
    private readonly RadioButton _allPages = new() { Content = "_All pages", IsChecked = true, GroupName = "WmScope", Margin = new Thickness(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly RadioButton _somePages = new() { Content = "_Pages:", GroupName = "WmScope", VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBox _range = new() { Width = 120, Height = 24, Margin = new Thickness(6, 0, 0, 0), VerticalContentAlignment = VerticalAlignment.Center };
    private readonly Image _before = new() { Stretch = Stretch.Fill }, _after = new() { Stretch = Stretch.Fill };
    private readonly TextBlock _pageLabel = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 8, 0), MinWidth = 80, TextAlignment = TextAlignment.Center };
    private readonly TextBlock _count = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0), Opacity = 0.85 };
    private readonly TextBlock _error = new() { Foreground = Brushes.Firebrick, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0), Visibility = Visibility.Collapsed };
    private readonly CheckBox _allBox = new() { Content = "Select _all", FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, ToolTip = "Tick or clear every item in every category" };
    private readonly TextBox _search = new() { Height = 24, VerticalContentAlignment = VerticalAlignment.Center, ToolTip = "Type words from the text to remove, then press Enter or Search" };
    private readonly TextBlock _searchHint = new() { Text = "Search the text of the PDF...", Opacity = 0.5, IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
    private readonly TextBlock _searchStatus = new() { TextWrapping = TextWrapping.Wrap, FontSize = 11.5, Opacity = 0.85, Margin = new Thickness(0, 2, 0, 6), Visibility = Visibility.Collapsed };
    private readonly Button _remove;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private bool _bulk, _syncing, _rebuildQueued, _searching, _loading, _closed, _scanStarted;
    private readonly TextBlock _resultsLine = new() { Margin = new Thickness(10, 6, 8, 4), Opacity = 0.85, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, Visibility = Visibility.Collapsed };
    private readonly TextBlock _intro = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
    private readonly TextBlock _hidden = new() { TextWrapping = TextWrapping.Wrap, FontSize = 11.5, Opacity = 0.75, Margin = new Thickness(0, 6, 0, 0), Visibility = Visibility.Collapsed };
    private readonly List<UIElement> _lockable = new();
    private readonly Border _loadingPanel = new() { Visibility = Visibility.Collapsed };
    private readonly ProgressBar _bar = new() { IsIndeterminate = true, Height = 6, Margin = new Thickness(0, 0, 0, 12) };
    private readonly TextBlock _loadText = new() { Text = "Scanning for watermarks\u2026", FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _loadPage = new() { HorizontalAlignment = HorizontalAlignment.Center, Opacity = 0.75, FontSize = 11.5, Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap };
    private readonly string _fileName;
    private readonly int _startPage;
    private readonly Func<Action<int, int>, CancellationToken, WatermarkScan> _scanner;
    private CancellationTokenSource _cts;

    // ---- layout (split, columns), focused row, zoom ----
    private readonly AppSettings _settings;
    private readonly WatermarkColumns _columns = new();
    private readonly ColumnDefinition _leftCol = new() { MinWidth = 320 }, _rightCol = new() { MinWidth = 300 };
    private WatermarkRow _focused;
    private readonly TextBlock _afterCaption = new() { Text = "After", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4), HorizontalAlignment = HorizontalAlignment.Center };
    private readonly TextBlock _zoomLabel = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 8, 0), MinWidth = 48, TextAlignment = TextAlignment.Center };
    private readonly ScrollViewer _svBefore = new(), _svAfter = new();
    private readonly Grid _pageBefore = new(), _pageAfter = new();
    private readonly Canvas _highlight = new() { IsHitTestVisible = false };
    private readonly List<Rect> _highlightRects = new();
    // the hover box: the line of text under the pointer in Before (also text that can't be seen), drawn as its turned quad
    private readonly Canvas _hover = new() { IsHitTestVisible = false };
    private IReadOnlyList<WatermarkTextLine> _hitLines = Array.Empty<WatermarkTextLine>();
    private int _hitPage = -1;
    private WatermarkTextLine _hoverLine;
    private bool _hoverHidden;
    private readonly List<Point> _hoverPolygon = new();
    private readonly Dictionary<WatermarkTextLine, bool> _flatLine = new();
    private Point _downAt;
    private ScrollViewer _downSv;
    private Button _firstBtn, _prevBtn, _nextBtn, _lastBtn;
    private StackPanel _nav;
    private DockPanel _previewPanel;
    private bool _scrollToEnd;
    private long _lastTurn, _lastWheelScroll;
    private double _zoom;                 // 0 = Fit, else the scale (1 = 100%: 96 dips per 72 points)
    private bool _syncScroll, _resetScroll, _scrollToHighlight;
    private int _renderWidth;             // the width the last preview was rendered at
    private Point _panStart;
    private double _panH, _panV;
    private ScrollViewer _panning;
    private const double MaxZoom = 4.0, MaxRenderWidth = 2400;

    public WatermarkDialogOutcome Outcome { get; private set; } = WatermarkDialogOutcome.Cancel;
    /// <summary>The ticked candidates (after Remove): one per ticked category row (search results are those rows).</summary>
    public List<WatermarkCandidate> Chosen => _rows.Where(r => r.IsChecked).Select(r => r.Candidate).Distinct().ToList();
    /// <summary>The pages to clean (0-based), null for all pages.</summary>
    public HashSet<int> PageScope => _somePages.IsChecked == true ? PdfWatermarks.ParsePages(_range.Text, _scan.PageCount) : null;
    /// <summary>The page shown in the preview (0-based).</summary>
    public int PreviewPage { get; private set; }
    /// <summary>The candidate rows (no headings) of every category, collapsed or not, in list order.</summary>
    public IReadOnlyList<WatermarkRow> Rows => _rows;
    /// <summary>The categories shown (not empty), in order.</summary>
    public IReadOnlyList<string> Sections => _headers.Select(h => h.Header).ToList();
    /// <summary>Self-test: a category's heading row (null for Search).</summary>
    public WatermarkRow SectionRow(WatermarkCategory category) => _headers.FirstOrDefault(h => h.Category == category);
    /// <summary>Self-test: the candidate rows of a category; Search: the rows the search shows (category rows themselves).</summary>
    public IReadOnlyList<WatermarkRow> RowsIn(WatermarkCategory category) => category == WatermarkCategory.Search ? _searchRows : _headers.First(h => h.Category == category).Items;
    /// <summary>The rows of the last search (empty when none is shown); each is a row of a category.</summary>
    public IReadOnlyList<WatermarkRow> SearchRows => _searchRows;
    /// <summary>Self-test: the rows the list shows now (headings and the rows of expanded categories).</summary>
    public IReadOnlyList<WatermarkRow> VisibleItems => (IReadOnlyList<WatermarkRow>)_list.ItemsSource;
    /// <summary>Self-test: whether the list shows only search results (categories hidden).</summary>
    public bool IsSearching => _searching;
    /// <summary>Self-test: the line above the search results ("Search results for ... - n lines"); empty when not searching.</summary>
    public string ResultsLine => _resultsLine.Visibility == Visibility.Visible ? _resultsLine.Text : "";
    /// <summary>Whether the PDF is still being scanned (the dialog shows a progress indicator; search, Select all and Remove are off).</summary>
    public bool IsLoading => _loading;
    /// <summary>Self-test: the loading panel's texts ("Scanning for watermarks...", "Page 12 of 240") and whether it is shown.</summary>
    public string LoadingText => _loadText.Text;
    public string LoadingProgressText => _loadPage.Text;
    public bool LoadingShown => _loadingPanel.Visibility == Visibility.Visible;
    /// <summary>Self-test: the progress bar.</summary>
    public ProgressBar LoadingBar => _bar;
    /// <summary>Why the scan failed (null while it runs or after it worked).</summary>
    public string ScanError { get; private set; }
    /// <summary>The scan the dialog shows (null while it is scanning, or when it failed or was cancelled).</summary>
    public WatermarkScan Scan => _loading || ScanError != null ? null : _scan;
    /// <summary>Self-test: the controls disabled during the scan.</summary>
    public IReadOnlyList<UIElement> LockedControls => _lockable;
    /// <summary>Self-test: the "X of Y selected" text.</summary>
    public string CountText => _count.Text;
    /// <summary>Self-test: whether Remove can be clicked.</summary>
    public bool CanRemove => _remove.IsEnabled;
    /// <summary>Self-test: the list control.</summary>
    public ItemsControl List => _list;
    /// <summary>The "Select all" tick box above the list.</summary>
    public CheckBox SelectAllBox => _allBox;
    /// <summary>Self-test: the search box and what the last search said ("No matches for ...").</summary>
    public string SearchText { get => _search.Text; set => _search.Text = value; }
    public string SearchStatus => _searchStatus.Text;
    public ImageSource BeforeImage => _before.Source;
    public ImageSource AfterImage => _after.Source;
    public string PageRange { get => _range.Text; set { _range.Text = value; _somePages.IsChecked = !string.IsNullOrWhiteSpace(value); _allPages.IsChecked = string.IsNullOrWhiteSpace(value); } }

    /// <param name="scan">The scan to show; null when scanner is given.</param>
    /// <param name="scanner">Scans the PDF on a background thread after the dialog is shown (progress: page, page count): the dialog
    /// opens at once with a progress indicator and fills in when the scan is done. Closing the dialog cancels it.</param>
    /// <param name="contrast">The contrast of the rendered page in an area (page, area as fractions of the shown page from its
    /// top-left): about 1 when it is all one colour; NaN when unknown. Text with a contrast under 1.2 is "Hidden from view".</param>
    public WatermarkDialog(WatermarkScan scan, string fileName,
                           Func<int, IReadOnlyList<WatermarkCandidate>, int, (ImageSource Before, ImageSource After)> preview, int previewPage = -1,
                           Func<Action<int, int>, CancellationToken, WatermarkScan> scanner = null, AppSettings settings = null,
                           Func<int, Rect, double> contrast = null)
    {
        bool loading = scanner != null;
        _contrast = contrast;
        if (loading) scan = new WatermarkScan();
        _fileName = fileName;
        _startPage = previewPage;
        _scanner = scanner;
        _scan = scan;
        _preview = preview;
        Title = "Remove Watermark";
        _settings = settings ?? AppSettings.Load();
        MinWidth = 680;
        MinHeight = 480;
        var work = SystemParameters.WorkArea;
        Width = _settings.WatermarkDialogWidth >= MinWidth ? Math.Min(_settings.WatermarkDialogWidth, work.Width) : 940;
        Height = _settings.WatermarkDialogHeight >= MinHeight ? Math.Min(_settings.WatermarkDialogHeight, work.Height) : 680;
        if (_settings.WatermarkItemColumn >= WatermarkColumns.MinItem) _columns.ItemWidth = _settings.WatermarkItemColumn;
        double frac = _settings.WatermarkListFraction is >= 0.2 and <= 0.8 ? _settings.WatermarkListFraction : 1.3 / 2.3;
        _leftCol.Width = new GridLength(frac, GridUnitType.Star);
        _rightCol.Width = new GridLength(1 - frac, GridUnitType.Star);
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        FontFamily = new FontFamily("Segoe UI");
        this.Bind(BackgroundProperty, "DialogBackground");
        this.Bind(ForegroundProperty, "TextBrush");

        // categories: one heading each (an empty one is dimmed), every candidate in exactly one
        foreach (var (category, name) in Categories)
        {
            var h = new WatermarkRow { Header = name, Category = category, Columns = _columns };
            h.SectionToggled += (row, on) => SetRows(row.Items, _ => on);
            h.ExpandedChanged += _ => QueueRebuild();
            _headers.Add(h);
        }
        _list = (ItemsControl)XamlReader.Parse(ListXaml);
        _list.AddHandler(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, new RoutedEventHandler(OnInfoClick));
        _list.PreviewMouseLeftButtonDown += OnListMouseDown;
        _list.PreviewKeyDown += OnListKeyDown;
        _list.SizeChanged += (_, e) => _columns.SetMax(e.NewSize.Width - 12 - 17 - WatermarkColumns.PagesWidth - 6);
        Rebuild();
        var listBorder = new Border { BorderThickness = new Thickness(1) };
        listBorder.SetResourceReference(Border.BorderBrushProperty, "RibbonBorder");

        // the list's header: Select all tick box and the count
        var head = new DockPanel { Margin = new Thickness(8, 6, 8, 6), LastChildFill = false };
        _allBox.SetResourceReference(ForegroundProperty, "TextBrush");
        _allBox.Checked += (_, _) => { if (!_syncing) SelectAll(); };
        _allBox.Unchecked += (_, _) => { if (!_syncing) DeselectAll(); };
        _allBox.Indeterminate += (_, _) => { if (!_syncing) SelectAll(); };
        head.Children.Add(_allBox);
        _count.Margin = new Thickness(0);
        DockPanel.SetDock(_count, Dock.Right);
        head.Children.Add(_count);
        var headBorder = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Child = head };
        headBorder.SetResourceReference(Border.BorderBrushProperty, "RibbonBorder");
        var inList = new DockPanel();
        DockPanel.SetDock(headBorder, Dock.Top);
        inList.Children.Add(headBorder);
        DockPanel.SetDock(_resultsLine, Dock.Top);
        inList.Children.Add(_resultsLine);
        // the column header: Item | Pages; the divider between them resizes the Item column of every row
        var colHead = new Grid { Margin = new Thickness(6, 0, 0, 0), Height = 22 };
        var itemCol = new ColumnDefinition { Width = _columns.ItemGridLength };
        colHead.ColumnDefinitions.Add(itemCol);
        colHead.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(WatermarkColumns.PagesWidth) });
        colHead.Children.Add(new TextBlock { Text = "Item", FontWeight = FontWeights.SemiBold, FontSize = 11.5, Opacity = 0.85, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) });
        var pagesHead = new TextBlock { Text = "Pages", FontWeight = FontWeights.SemiBold, FontSize = 11.5, Opacity = 0.85, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 8, 0) };
        Grid.SetColumn(pagesHead, 1);
        colHead.Children.Add(pagesHead);
        var line = new System.Windows.Shapes.Rectangle { Width = 1, Margin = new Thickness(2, 3, 2, 3), HorizontalAlignment = HorizontalAlignment.Center, IsHitTestVisible = false };
        line.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "RibbonBorder");
        var thumb = new System.Windows.Controls.Primitives.Thumb
        {
            Width = 7, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, -3, 0), Cursor = Cursors.SizeWE, Background = Brushes.Transparent,
            ToolTip = "Drag to change the width of the Item column", Template = ThumbTemplate(),
        };
        System.Windows.Automation.AutomationProperties.SetName(thumb, "Item column width");
        var divider = new Grid { Width = 7, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, -3, 0) };
        divider.Children.Add(line);
        thumb.Margin = new Thickness(0);
        divider.Children.Add(thumb);
        Panel.SetZIndex(divider, 5);
        colHead.Children.Add(divider);
        thumb.DragDelta += (_, e) => _columns.ItemWidth = _columns.Effective + e.HorizontalChange;
        _columns.PropertyChanged += (_, _) => itemCol.Width = _columns.ItemGridLength;
        var colBorder = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Child = colHead };
        colBorder.SetResourceReference(Border.BorderBrushProperty, "RibbonBorder");
        DockPanel.SetDock(colBorder, Dock.Top);
        inList.Children.Add(colBorder);
        inList.Children.Add(_list);
        // the loading panel covers the list while the PDF is scanned
        _loadingPanel.SetResourceReference(Border.BackgroundProperty, "DialogBackground");
        var loadStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Width = 260 };
        loadStack.Children.Add(_bar);
        loadStack.Children.Add(_loadText);
        loadStack.Children.Add(_loadPage);
        _loadingPanel.Child = loadStack;
        var listHost = new Grid();
        listHost.Children.Add(inList);
        listHost.Children.Add(_loadingPanel);
        listBorder.Child = listHost;

        // search: the box (with a hint and a clear button) and the Search button; Enter searches
        var searchRow = new DockPanel { Margin = new Thickness(0, 0, 0, 2) };
        var go = new Button { Content = "_Search", Padding = new Thickness(12, 2, 12, 2), MinHeight = 24, Margin = new Thickness(6, 0, 0, 0), ToolTip = "Find every line of text in the PDF that contains these words (all pages)" };
        go.Click += (_, _) => RunSearch();
        var clear = new Button { Content = "✕", Width = 24, Height = 24, Margin = new Thickness(4, 0, 0, 0), ToolTip = "Clear the search (ticked results stay)", Padding = new Thickness(0) };
        clear.Click += (_, _) => ClearSearch();
        DockPanel.SetDock(go, Dock.Right);
        DockPanel.SetDock(clear, Dock.Right);
        searchRow.Children.Add(go);
        searchRow.Children.Add(clear);
        var box = new Grid();
        box.Children.Add(_search);
        box.Children.Add(_searchHint);
        searchRow.Children.Add(box);
        _search.TextChanged += (_, _) =>
        {
            _searchHint.Visibility = _search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (_search.Text.Length == 0 && _searching) ClearSearch(false); // an emptied box brings the categories back
        };
        _search.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true; // not the dialog's Remove
            RunSearch();
        };
        System.Windows.Automation.AutomationProperties.SetName(_search, "Search the text of the PDF");

        var scope = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        scope.Children.Add(new TextBlock { Text = "Remove from:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) });
        scope.Children.Add(_allPages);
        scope.Children.Add(_somePages);
        scope.Children.Add(_range);
        _allPages.SetResourceReference(ForegroundProperty, "TextBrush");
        _somePages.SetResourceReference(ForegroundProperty, "TextBrush");
        _range.GotFocus += (_, _) => _somePages.IsChecked = true;
        _range.TextChanged += (_, _) => Validate();
        _allPages.Checked += (_, _) => Validate();
        _somePages.Checked += (_, _) => Validate();

        var note = new TextBlock { Text = PermissionNote, TextWrapping = TextWrapping.Wrap, FontSize = 11.5, Opacity = 0.75, Margin = new Thickness(0, 10, 0, 0) };

        var left = new DockPanel { LastChildFill = true };
        var top = new StackPanel();
        top.Children.Add(_intro);
        top.Children.Add(searchRow);
        top.Children.Add(_searchStatus);
        DockPanel.SetDock(top, Dock.Top);
        left.Children.Add(top);
        var bottom = new StackPanel();
        bottom.Children.Add(_hidden);
        bottom.Children.Add(scope);
        bottom.Children.Add(_error);
        bottom.Children.Add(note);
        DockPanel.SetDock(bottom, Dock.Bottom);
        left.Children.Add(bottom);
        left.Children.Add(listBorder);

        // preview: before | after of one page, each in a scroll viewer (zoomed and scrolled together)
        var first = new Button { Content = "«", Width = 28, Height = 24, ToolTip = "First page" };
        var prev = new Button { Content = "◀", Width = 28, Height = 24, ToolTip = "Previous page" };
        var next = new Button { Content = "▶", Width = 28, Height = 24, ToolTip = "Next page" };
        var last = new Button { Content = "»", Width = 28, Height = 24, ToolTip = "Last page" };
        _firstBtn = first; _prevBtn = prev; _nextBtn = next; _lastBtn = last;
        System.Windows.Automation.AutomationProperties.SetName(first, "First page");
        System.Windows.Automation.AutomationProperties.SetName(prev, "Previous page");
        System.Windows.Automation.AutomationProperties.SetName(next, "Next page");
        System.Windows.Automation.AutomationProperties.SetName(last, "Last page");
        first.Click += (_, _) => NavigatePage(0, false);
        prev.Click += (_, _) => NavigatePage(PreviewPage - 1, false);
        next.Click += (_, _) => NavigatePage(PreviewPage + 1, false);
        last.Click += (_, _) => NavigatePage(_scan.PageCount - 1, false);
        var nav = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 0) };
        nav.Children.Add(first);
        nav.Children.Add(prev);
        nav.Children.Add(_pageLabel);
        nav.Children.Add(next);
        nav.Children.Add(last);
        _nav = nav;
        var zoomOut = new Button { Content = "−", Width = 28, Height = 24, ToolTip = "Zoom out" };
        var zoomIn = new Button { Content = "+", Width = 28, Height = 24, ToolTip = "Zoom in" };
        var fit = new Button { Content = "Fit", Width = 40, Height = 24, Margin = new Thickness(8, 0, 0, 0), ToolTip = "Show the whole page" };
        zoomOut.Click += (_, _) => ZoomOut();
        zoomIn.Click += (_, _) => ZoomIn();
        fit.Click += (_, _) => ZoomFit();
        System.Windows.Automation.AutomationProperties.SetName(zoomOut, "Zoom out");
        System.Windows.Automation.AutomationProperties.SetName(zoomIn, "Zoom in");
        var zoomBar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 0),
                                       ToolTip = "Ctrl + mouse wheel zooms at the pointer; drag the page to move it" };
        zoomBar.Children.Add(zoomOut);
        zoomBar.Children.Add(_zoomLabel);
        zoomBar.Children.Add(zoomIn);
        zoomBar.Children.Add(fit);
        var pair = new Grid();
        pair.ColumnDefinitions.Add(new ColumnDefinition());
        pair.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        pair.ColumnDefinitions.Add(new ColumnDefinition());
        pair.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        pair.RowDefinitions.Add(new RowDefinition());
        void Column(UIElement label, ScrollViewer sv, Grid page, Image image, Canvas overlay, int col)
        {
            Grid.SetColumn(label, col);
            pair.Children.Add(label);
            page.Background = Brushes.White;
            page.HorizontalAlignment = HorizontalAlignment.Center;
            page.VerticalAlignment = VerticalAlignment.Center;
            page.Children.Add(image);
            if (overlay != null) page.Children.Add(overlay);
            if (overlay == _highlight) page.Children.Add(_hover);
            sv.Content = page;
            sv.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
            sv.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            sv.Focusable = false;
            sv.Cursor = Cursors.Arrow;
            sv.PreviewMouseWheel += OnPreviewWheel;
            sv.PreviewMouseLeftButtonDown += OnPaneDown;
            sv.PreviewMouseMove += OnPaneMove;
            sv.PreviewMouseLeftButtonUp += OnPaneUp;
            if (sv == _svBefore) sv.MouseLeave += (_, _) => ClearHover();
            sv.ScrollChanged += OnPaneScrolled;
            sv.SizeChanged += (_, _) => ApplyLayout();
            var frame = new Border { Background = new SolidColorBrush(Color.FromRgb(0xC9, 0xC9, 0xC9)), BorderThickness = new Thickness(1), Child = sv, ClipToBounds = true };
            frame.SetResourceReference(Border.BorderBrushProperty, "RibbonBorder");
            Grid.SetColumn(frame, col);
            Grid.SetRow(frame, 1);
            pair.Children.Add(frame);
        }
        var beforeLabel = new TextBlock { Text = "Before", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4), HorizontalAlignment = HorizontalAlignment.Center,
                                          ToolTip = "Point at text to box it (also text that can't be seen); click it to show it in the list" };
        Column(beforeLabel, _svBefore, _pageBefore, _before, _highlight, 0);
        Column(_afterCaption, _svAfter, _pageAfter, _after, null, 2);
        var right = new DockPanel { Margin = new Thickness(8, 0, 0, 0), Focusable = true, FocusVisualStyle = null };
        _previewPanel = right;
        right.PreviewMouseDown += (_, e) => { if (e.OriginalSource is not TextBox) right.Focus(); };
        right.KeyDown += (_, e) => { if (HandleNavKey(e.Key)) e.Handled = true; };
        DockPanel.SetDock(zoomBar, Dock.Bottom);
        right.Children.Add(zoomBar);
        DockPanel.SetDock(nav, Dock.Bottom);
        right.Children.Add(nav);
        right.Children.Add(pair);

        // the list and the preview, with a draggable divider between them
        var body = new Grid();
        body.ColumnDefinitions.Add(_leftCol);
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        body.ColumnDefinitions.Add(_rightCol);
        body.Children.Add(left);
        var splitter = new GridSplitter
        {
            Width = 6, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch, ResizeDirection = GridResizeDirection.Columns,
            ResizeBehavior = GridResizeBehavior.PreviousAndNext, Background = Brushes.Transparent, Cursor = Cursors.SizeWE, ToolTip = "Drag to resize the list and the preview",
            Focusable = false,
        };
        splitter.MouseEnter += (_, _) => splitter.Background = new SolidColorBrush(Color.FromArgb(0x30, 0x80, 0x80, 0x80));
        splitter.MouseLeave += (_, _) => splitter.Background = Brushes.Transparent;
        Grid.SetColumn(splitter, 1);
        body.Children.Add(splitter);
        Grid.SetColumn(right, 2);
        body.Children.Add(right);

        _remove = new Button { Content = "_Remove Selected", IsDefault = true, Style = (Style)Application.Current.FindResource("DialogButton"), MinWidth = 120 };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Style = (Style)Application.Current.FindResource("DialogButton") };
        _remove.Click += (_, _) => { if (Validate()) { Outcome = WatermarkDialogOutcome.Remove; DialogResult = true; } };
        var buttons = new DockPanel { Margin = new Thickness(0, 14, 0, 0), LastChildFill = false };
        var okCancel = new StackPanel { Orientation = Orientation.Horizontal };
        okCancel.Children.Add(_remove);
        okCancel.Children.Add(cancel);
        DockPanel.SetDock(okCancel, Dock.Right);
        buttons.Children.Add(okCancel);

        var root = new DockPanel { Margin = new Thickness(16) };
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(buttons);
        root.Children.Add(body);
        Content = root;

        _timer.Tick += (_, _) => { _timer.Stop(); UpdatePreview(); };
        _lockable.AddRange(new UIElement[] { _search, go, clear, _allBox });
        if (loading)
        {
            SetLoading(true);
            Rebuild();
            PreviewPage = 0;
            Validate();
            ContentRendered += (_, _) => { if (!_scanStarted) StartScan(); };
        }
        else Populate(scan);
        Closed += (_, _) =>
        {
            SaveLayout();
            _closed = true;
            _cts?.Cancel();
            _timer.Stop();
        };
    }

    // the round "?" next to an item: a click (or Enter / Space) shows its details; they close when anything else is clicked
    private void OnInfoClick(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not Button { Tag: "info" } b || b.DataContext is not WatermarkRow row) return;
        e.Handled = true;
        new ToolTip { Content = row.Tip, PlacementTarget = b, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom, StaysOpen = false, IsOpen = true, MaxWidth = 480 };
    }

    /// <summary>Fills the dialog from a finished scan: the intro, the categories (nothing ticked; only Body open), the preview.</summary>
    private void Populate(WatermarkScan scan)
    {
        _scan = scan;
        int n = scan.Candidates.Count;
        _intro.Text = n == 0
            ? $"OpenPage didn't find anything in \"{_fileName}\" that looks like a watermark. Search for its text to find it."
            : n == 1
                ? $"OpenPage found an item in \"{_fileName}\" that may be a watermark. Tick it to remove it, or search to find other text to remove."
                : $"OpenPage found {n} items in \"{_fileName}\" that may be watermarks (the likely ones first). " +
                  "Nothing is ticked yet: tick the ones to remove, open a category to see more, or search for text to remove.";
        _hidden.Text = scan.Hidden == 0 ? "" : $"{scan.Hidden} item{(scan.Hidden == 1 ? " is" : "s are")} not listed (on one page only, visible and not watermark-like); search for its text to find one.";
        _hidden.Visibility = scan.Hidden == 0 ? Visibility.Collapsed : Visibility.Visible;
        foreach (var c in scan.Candidates) { c.Selected = false; AddRow(c, PdfWatermarks.Category(scan, c)); }
        SampleVisibility(scan.Candidates.ToList(), lines: true, background: true);
        foreach (var h in _headers) h.SetExpandedSilently(h.Category == WatermarkCategory.Body && h.Items.Count > 0); // only Body starts open
        Rebuild();
        PreviewPage = _startPage >= 0 ? _startPage : FirstPage();
        Validate();
        UpdatePreview();
    }

    /// <summary>Text whose page area has (almost) no contrast in the render - drawn in the colour of what is behind it, like
    /// white on white over a picture - is Hidden from view (Background); Detect already tells it for text on a plain
    /// rectangle or the white page. Samples up to 2 hits per item and, with lines, every line not yet listed whose
    /// background Detect couldn't tell (WatermarkTextLine.BehindUnknown: such a line found flat is listed, "hidden from
    /// view"). Each page is rendered once (the samples go page by page); with background, after the first page the rest
    /// go one page per idle moment, so the dialog doesn't wait (SamplingDone).</summary>
    private async void SampleVisibility(IEnumerable<WatermarkCandidate> candidates, bool lines = false, bool background = false)
    {
        if (_contrast == null || _scan == null) { SamplingDone = true; return; }
        const WatermarkHidden Already = WatermarkHidden.RenderMode | WatermarkHidden.ClipOnly | WatermarkHidden.Tiny | WatermarkHidden.OffPage | WatermarkHidden.Transparent;
        var todo = new List<(WatermarkCandidate C, WatermarkTextLine L, int Page, Rect View)>();
        foreach (var c in candidates)
        {
            if (c.Sampled) continue;
            c.Sampled = true;
            if (c.Kind is not (WatermarkKind.Text or WatermarkKind.HeaderFooter) || c.Text.Length == 0 || (c.Hidden & Already) != 0 || c.Hidden.HasFlag(WatermarkHidden.Background)) continue;
            foreach (var h in c.Hits.Where(h => !h.Shown.IsEmpty).Take(2))
                todo.Add((c, null, h.Page, _scan.ToView(h.Page, h.Shown, 1, 1)));
        }
        if (lines)
            foreach (var l in _scan.Lines)
                if (l.BehindUnknown && l.Hidden == WatermarkHidden.None && !l.Outline.IsEmpty && _scan.OwnerOf(l) is { IsSearchResult: true })
                    todo.Add((null, l, l.Page, _scan.ToView(l.Page, l.Outline, 1, 1)));
        var tally = new Dictionary<WatermarkCandidate, (int Sampled, int Flat)>();
        int pages = 0;
        foreach (var page in todo.GroupBy(t => t.Page).OrderBy(g => g.Key))
        {
            if (background && pages++ > 0)
            {
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                if (_closed) return;
            }
            foreach (var t in page)
            {
                double k;
                try { k = _contrast(t.Page, t.View); } catch (Exception ex) { Log.Warn("Watermark contrast: " + ex.Message); continue; }
                if (double.IsNaN(k)) continue;
                bool flat = k < 1.2;
                if (t.L != null)
                {
                    _flatLine[t.L] = flat;
                    if (flat && _scan.ListSampledLine(t.L) is { } g && !_rowOf.ContainsKey(g))
                    {
                        g.Selected = false;
                        AddRow(g, PdfWatermarks.Category(_scan, g));
                        Rebuild();
                        Validate();
                    }
                    continue;
                }
                tally.TryGetValue(t.C, out var v);
                tally[t.C] = (v.Sampled + 1, v.Flat + (flat ? 1 : 0));
            }
        }
        foreach (var (c, v) in tally)
            if (v.Sampled > 0 && v.Flat == v.Sampled)
            {
                c.Hidden |= WatermarkHidden.Background;
                if (_rowOf.TryGetValue(c, out var row)) row.TipChanged();
            }
        if (lines) SamplingDone = true;
    }

    /// <summary>Self-test: the open's sampling of the rendered pages (SampleVisibility) has finished.</summary>
    public bool SamplingDone { get; private set; }

    private void SetLoading(bool on)
    {
        _loading = on;
        _loadingPanel.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        foreach (var e in _lockable) e.IsEnabled = !on;
        if (!on) SyncChecks(_rows.Count(r => r.IsChecked));
    }

    // scans on a background thread; the dialog is already showing its progress
    private async void StartScan()
    {
        _scanStarted = true;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        var scanner = _scanner;
        void Progress(int page, int total) => Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (!_loading || _closed || ct.IsCancellationRequested) return;
            _bar.IsIndeterminate = false;
            _bar.Maximum = total;
            _bar.Value = page;
            _loadPage.Text = $"Page {page} of {total}";
        }));
        try
        {
            var scan = await Task.Run(() => scanner(Progress, ct), ct);
            if (_closed || ct.IsCancellationRequested) return;
            SetLoading(false);
            Populate(scan);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (_closed) return;
            Log.Warn("Watermark scan: " + ex.Message);
            ScanError = ex.Message;
            _bar.Visibility = Visibility.Collapsed;
            _loadText.Text = "The PDF couldn't be checked for watermarks.";
            _loadPage.Text = ex.Message;
        }
    }

    private WatermarkRow AddRow(WatermarkCandidate c, WatermarkCategory category)
    {
        var h = _headers.First(x => x.Category == category);
        c.Selected = false; // nothing is ticked until the user ticks it
        var row = new WatermarkRow { Candidate = c, Category = category, Section = h, Columns = _columns };
        row.Toggled += Toggled;
        h.Items.Add(row);
        _rowOf[c] = row;
        RebuildRowList();
        return row;
    }

    // a group a search added to its category goes again when it isn't ticked (the next search finds the same object again)
    private void DropUntickedSearchGroups()
    {
        foreach (var h in _headers)
            foreach (var r in h.Items.Where(r => r.Candidate.IsSearchResult && !r.IsChecked).ToList())
            {
                h.Items.Remove(r);
                _rowOf.Remove(r.Candidate);
            }
        RebuildRowList();
    }

    private void RebuildRowList()
    {
        _rows.Clear();
        foreach (var h in _headers) _rows.AddRange(h.Items);
    }

    /// <summary>The list's items: each category with items, and the items of the expanded ones.</summary>
    private void Rebuild()
    {
        _rebuildQueued = false;
        var items = new List<WatermarkRow>();
        if (_searching)
        {
            // a search shows only its results (rows of the categories); the categories come back when it is cleared
            items.AddRange(_searchRows);
            _list.ItemsSource = items;
            KeepFocusValid(items);
            return;
        }
        foreach (var h in _headers)
        {
            items.Add(h);
            if (h.IsExpanded) items.AddRange(h.Items);
        }
        _list.ItemsSource = items;
        KeepFocusValid(items);
    }

    // the focused row left the list (a category closed, the search changed): no row is focused any more
    private void KeepFocusValid(List<WatermarkRow> items)
    {
        if (_focused == null || items.Contains(_focused)) return;
        _focused.IsFocusedRow = false;
        _focused = null;
        _timer.Stop();
        _timer.Start();
    }

    // an expander was clicked: the list changes after the click is done (the clicked heading's element is recycled)
    private void QueueRebuild()
    {
        if (_rebuildQueued) return;
        _rebuildQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => { if (_rebuildQueued) Rebuild(); }));
    }

    /// <summary>Opens or closes a category (Self-test; the expander does the same).</summary>
    public void SetExpanded(WatermarkCategory category, bool expanded)
    {
        var h = _headers.First(x => x.Category == category);
        h.SetExpandedSilently(expanded);
        Rebuild();
    }

    /// <summary>Ticks every candidate.</summary>
    public void SelectAll() => SetRows(_rows, _ => true);

    /// <summary>Clears every candidate.</summary>
    public void DeselectAll() => SetRows(_rows, _ => false);

    /// <summary>Ticks or clears all of a category's items (collapsed or not).</summary>
    public void SetCategory(WatermarkCategory category, bool on) => SetRows(_headers.First(h => h.Category == category).Items, _ => on);

    /// <summary>Sets the rows' tick boxes, then validates and schedules one preview refresh.</summary>
    private void SetRows(IEnumerable<WatermarkRow> rows, Func<WatermarkRow, bool> on)
    {
        _bulk = true;
        try
        {
            foreach (var r in rows.ToList())
            {
                r.IsChecked = on(r);
                r.Candidate.Selected = r.IsChecked;
            }
        }
        finally { _bulk = false; }
        var chosen = Chosen;
        if (chosen.Count > 0 && !chosen.Any(c => c.Hits.Any(h => h.Page == PreviewPage))) PreviewPage = chosen.Min(c => c.Hits.Min(h => h.Page));
        Validate();
        _timer.Stop();
        _timer.Start();
    }

    private void Toggled(WatermarkRow row)
    {
        var c = row.Candidate;
        c.Selected = row.IsChecked;
        if (_bulk) return;
        if (row.IsChecked && c.Hits.Count > 0 && !c.Hits.Any(h => h.Page == PreviewPage)) PreviewPage = c.Hits.Min(h => h.Page);
        Validate();
        _timer.Stop();
        _timer.Start();
    }

    /// <summary>Finds the items with a line of text containing the search box's words (WatermarkScan.Search): the rows of
    /// the categories themselves - a tick in the results is the tick in the category - plus, for lines no listed item
    /// draws, groups added to their category ("found by search"). Unticked groups of an earlier search go first.</summary>
    public void RunSearch()
    {
        var q = _search.Text.Trim();
        if (_loading) return;
        if (q.Length == 0) { ClearSearch(false); return; } // an empty search shows the categories again
        EndSearchView();
        DropUntickedSearchGroups();
        var found = _scan.Search(q, out int total);
        var rows = new List<WatermarkRow>();
        foreach (var c in found)
        {
            if (!_rowOf.TryGetValue(c, out var row)) row = AddRow(c, PdfWatermarks.Category(_scan, c));
            if (rows.Contains(row)) continue;
            row.SetSearch(true, q);
            rows.Add(row);
        }
        _searchRows = rows;
        SampleVisibility(found);
        _searching = true;
        Rebuild();
        string Items(int k) => k == 1 ? "1 item" : $"{k:N0} items";
        _searchStatus.Text = total == 0
            ? $"No matches for \"{q}\"."
            : $"{Items(total)} with \"{q}\"" + (found.Count < total ? $" (the first {found.Count} are listed)" : "")
              + ". They are the items of the categories: a tick here is the same tick there.";
        _searchStatus.Visibility = Visibility.Visible;
        _resultsLine.Text = $"Search results for \"{q}\" — {Items(total)}";
        _resultsLine.ToolTip = _resultsLine.Text;
        _resultsLine.Visibility = Visibility.Visible;
        Validate();
        ScrollTo(rows.FirstOrDefault());
    }

    // the rows leave the search view (flat, with their place) and are category rows again
    private void EndSearchView()
    {
        foreach (var r in _searchRows) r.SetSearch(false, null);
    }

    /// <summary>Empties the search box and shows the categories again (those holding a ticked result open); unticked groups
    /// that only the search listed go, ticked ones stay in their category.</summary>
    public void ClearSearch() => ClearSearch(true);

    private void ClearSearch(bool focus)
    {
        _searching = false;
        _search.Text = "";
        _resultsLine.Visibility = Visibility.Collapsed;
        foreach (var r in _searchRows.Where(r => r.IsChecked)) r.Section?.SetExpandedSilently(true);
        EndSearchView();
        _searchRows = new List<WatermarkRow>();
        DropUntickedSearchGroups();
        Rebuild();
        _searchStatus.Text = "";
        _searchStatus.Visibility = Visibility.Collapsed;
        Validate();
        if (focus) _search.Focus();
    }

    // brings a heading into view (the list is virtualized: through its panel)
    private void ScrollTo(WatermarkRow header)
    {
        if (header == null) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            try
            {
                int index = VisibleItems.ToList().IndexOf(header);
                if (index < 0) return;
                if (FindPanel(_list) is VirtualizingStackPanel panel) panel.BringIndexIntoViewPublic(index);
            }
            catch (Exception ex) { Log.Warn("Watermark list scroll: " + ex.Message); }
        }));
    }

    private static VirtualizingStackPanel FindPanel(DependencyObject o)
    {
        if (o is VirtualizingStackPanel p) return p;
        for (int k = 0; k < VisualTreeHelper.GetChildrenCount(o); k++)
            if (FindPanel(VisualTreeHelper.GetChild(o, k)) is { } found) return found;
        return null;
    }

    private int FirstPage()
    {
        var chosen = Chosen.Where(c => c.Hits.Count > 0).ToList();
        return chosen.Count > 0 ? chosen.Min(c => c.Hits.Min(h => h.Page)) : _scan.Candidates.Count > 0 && _scan.Candidates[0].Hits.Count > 0 ? _scan.Candidates[0].Pages.Min : 0;
    }

    /// <summary>Shows a page in the preview (0-based; wraps around), as the page buttons do.</summary>
    public void GoToPage(int page) => ShowPage(page);

    /// <summary>Self-test: the first / previous / next / last page buttons and the bar that holds them and the page label.</summary>
    public Button FirstPageButton => _firstBtn;
    public Button PrevPageButton => _prevBtn;
    public Button NextPageButton => _nextBtn;
    public Button LastPageButton => _lastBtn;
    public FrameworkElement NavBar => _nav;
    public string PageLabelText => _pageLabel.Text;

    /// <summary>Goes to a page (clamped, no wrap); toEnd shows the bottom of the page (going back by wheel).</summary>
    private void NavigatePage(int page, bool toEnd)
    {
        if (_scan.PageCount == 0) return;
        page = Math.Max(0, Math.Min(_scan.PageCount - 1, page));
        _lastTurn = Environment.TickCount64;
        if (page == PreviewPage) { UpdateNavButtons(); return; }
        ShowPage(page);
        _scrollToEnd = toEnd;
    }

    private void UpdateNavButtons()
    {
        if (_firstBtn == null) return;
        bool any = _scan.PageCount > 0;
        _firstBtn.IsEnabled = _prevBtn.IsEnabled = any && PreviewPage > 0;
        _nextBtn.IsEnabled = _lastBtn.IsEnabled = any && PreviewPage < _scan.PageCount - 1;
    }

    /// <summary>Home / End / PageUp / PageDown on the preview. Returns whether the key was used.</summary>
    private bool HandleNavKey(Key key)
    {
        switch (key)
        {
            case Key.Home: NavigatePage(0, false); return true;
            case Key.End: NavigatePage(_scan.PageCount - 1, false); return true;
            case Key.PageUp: NavigatePage(PreviewPage - 1, false); return true;
            case Key.PageDown: NavigatePage(PreviewPage + 1, false); return true;
        }
        return false;
    }

    /// <summary>Self-test: raises a key press on the preview panel.</summary>
    public void RaiseNavKey(Key key)
    {
        var src = PresentationSource.FromVisual(_previewPanel);
        _previewPanel.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, src, 0, key) { RoutedEvent = Keyboard.KeyDownEvent });
    }

    /// <summary>Self-test: raises a mouse wheel turn (negative delta = down) on the Before or After pane.</summary>
    public void RaiseWheel(bool after, int delta)
    {
        var sv = after ? _svAfter : _svBefore;
        sv.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta) { RoutedEvent = UIElement.PreviewMouseWheelEvent });
    }

    private void ShowPage(int page)
    {
        if (_scan.PageCount == 0) return;
        PreviewPage = (page % _scan.PageCount + _scan.PageCount) % _scan.PageCount;
        _resetScroll = true;
        _scrollToHighlight = _focused != null;
        UpdatePreview();
    }

    // ---- the focused row: a click on a row (not its tick box), Up / Down, Space ----

    /// <summary>The row shown in the preview (clicked or moved to), null when none.</summary>
    public WatermarkRow FocusedRow => _focused;

    /// <summary>Focuses a candidate row (the click on it): it is highlighted, the preview jumps to its first page (when it isn't on
    /// the page shown) and shows it outlined in Before and removed in After - also when it isn't ticked. The ticks don't change.</summary>
    public void FocusRow(WatermarkRow row)
    {
        if (row?.Candidate == null) return;
        if (_focused != null && _focused != row) _focused.IsFocusedRow = false;
        _focused = row;
        row.IsFocusedRow = true;
        var c = row.Candidate;
        if (c.Hits.Count > 0 && !c.Hits.Any(h => h.Page == PreviewPage))
        {
            PreviewPage = c.Hits.Min(h => h.Page);
            _resetScroll = true;
        }
        _scrollToHighlight = true;
        UpdatePreview();
    }

    private void OnListMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        for (var o = e.OriginalSource as DependencyObject; o != null && o != _list; o = o is Visual ? VisualTreeHelper.GetParent(o) : LogicalTreeHelper.GetParent(o))
        {
            if (o is System.Windows.Controls.Primitives.ButtonBase or System.Windows.Controls.Primitives.ScrollBar) return; // tick boxes, expanders, "?" and the scroll bar do their own thing
            if (o is FrameworkElement { DataContext: WatermarkRow { Candidate: not null } row })
            {
                _list.Focus();
                FocusRow(row);
                return;
            }
        }
    }

    // Up / Down move the focus through the listed items, Space ticks the focused one
    private void OnListKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Up or Key.Down)
        {
            var items = VisibleItems;
            int at = _focused == null ? -1 : items.ToList().IndexOf(_focused);
            int step = e.Key == Key.Down ? 1 : -1;
            for (int i = at < 0 ? (step > 0 ? 0 : items.Count - 1) : at + step; i >= 0 && i < items.Count; i += step)
                if (items[i].Candidate != null)
                {
                    FocusRow(items[i]);
                    ScrollTo(items[i]);
                    break;
                }
            e.Handled = true;
        }
        else if (e.Key == Key.Space && e.OriginalSource == _list && _focused != null)
        {
            _focused.IsChecked = !_focused.IsChecked;
            e.Handled = true;
        }
    }

    /// <summary>Renders the before / after preview of PreviewPage now (also after a pause when the ticks or the zoom change). After
    /// shows the ticked items removed, plus the focused item when it isn't ticked.</summary>
    public void UpdatePreview()
    {
        _timer.Stop();
        _pageLabel.Text = $"Page {PreviewPage + 1} of {_scan.PageCount}";
        UpdateNavButtons();
        PrepareHitLines();
        _afterCaption.Text = _focused != null && !_focused.IsChecked ? "After (if removed)" : "After";
        if (_preview == null) { ApplyLayout(); return; }
        int width = RenderWidth();
        try
        {
            var set = Chosen;
            if (_focused != null && !set.Contains(_focused.Candidate)) set.Add(_focused.Candidate);
            var (before, after) = _preview(PreviewPage, set, width);
            _before.Source = before;
            _after.Source = after;
            _renderWidth = width;
        }
        catch (Exception ex)
        {
            Log.Warn("Watermark preview: " + ex.Message);
            _after.Source = null;
        }
        ApplyLayout();
    }

    // ---- zoom ----

    /// <summary>The zoom shown (100% = the page at 96 dpi); Fit shows the whole page, the largest is 400%.</summary>
    public int ZoomPercent
    {
        get { var p = PageDips(PreviewPage); var fit = FitScale(p); return (int)Math.Round(CurrentScale(fit) * 100); }
    }
    /// <summary>Whether the preview shows the whole page (Fit).</summary>
    public bool IsFit => _zoom <= 0;
    /// <summary>The width (pixels) the previews were last rendered at.</summary>
    public int RenderedWidth => _renderWidth;
    /// <summary>The size the page is shown at (device independent pixels).</summary>
    public Size PageViewSize => new(_pageBefore.Width, _pageBefore.Height);
    /// <summary>Self-test: the Before / After scroll offsets (kept equal).</summary>
    public (double Horizontal, double Vertical) BeforeOffset => (_svBefore.HorizontalOffset, _svBefore.VerticalOffset);
    public (double Horizontal, double Vertical) AfterOffset => (_svAfter.HorizontalOffset, _svAfter.VerticalOffset);
    public ScrollViewer BeforeScroller => _svBefore;
    public ScrollViewer AfterScroller => _svAfter;
    /// <summary>The outlines of the focused item on the Before page (device independent pixels, from the page's top left).</summary>
    public IReadOnlyList<Rect> HighlightRects => _highlightRects;
    /// <summary>The caption above the After page ("After" or "After (if removed)").</summary>
    public string AfterCaption => _afterCaption.Text;
    /// <summary>The text of the zoom box under the preview.</summary>
    public string ZoomText => _zoomLabel.Text;

    public void ZoomIn() => ZoomBy(1.25);
    public void ZoomOut() => ZoomBy(1 / 1.25);
    public void ZoomFit()
    {
        _zoom = 0;
        _resetScroll = true;
        ApplyLayout();
    }
    /// <summary>Zooms to a percentage (Fit .. 400).</summary>
    public void SetZoomPercent(double percent)
    {
        var fit = FitScale(PageDips(PreviewPage));
        var scale = Math.Clamp(percent / 100, fit, MaxZoom);
        _zoom = scale <= fit * 1.0001 ? 0 : scale;
        _resetScroll = true;
        ApplyLayout();
    }

    private void ZoomBy(double factor, double? viewX = null, double? viewY = null, ScrollViewer sv = null)
    {
        sv ??= _svBefore;
        var p = PageDips(PreviewPage);
        var fit = FitScale(p);
        var cur = CurrentScale(fit);
        var next = Math.Clamp(cur * factor, fit, MaxZoom);
        double vx = viewX ?? sv.ViewportWidth / 2, vy = viewY ?? sv.ViewportHeight / 2;
        // the point of the page under (vx, vy) stays there
        double fx = sv.ExtentWidth > sv.ViewportWidth + 0.5 ? (sv.HorizontalOffset + vx) / sv.ExtentWidth : 0.5;
        double fy = sv.ExtentHeight > sv.ViewportHeight + 0.5 ? (sv.VerticalOffset + vy) / sv.ExtentHeight : 0.5;
        _zoom = next <= fit * 1.0001 ? 0 : next;
        ApplyLayout();
        _svBefore.UpdateLayout();
        _svAfter.UpdateLayout();
        SetOffsets(fx * _svBefore.ExtentWidth - vx, fy * _svBefore.ExtentHeight - vy);
    }

    private void SetOffsets(double h, double v)
    {
        h = Math.Clamp(h, 0, Math.Max(0, _svBefore.ScrollableWidth));
        v = Math.Clamp(v, 0, Math.Max(0, _svBefore.ScrollableHeight));
        _syncScroll = true;
        try
        {
            foreach (var s in new[] { _svBefore, _svAfter })
            {
                s.ScrollToHorizontalOffset(h);
                s.ScrollToVerticalOffset(v);
            }
        }
        finally { _syncScroll = false; }
    }

    // the page's size at 100%: the box Windows renders (the crop box, sides swapped when the page is turned) in points as
    // 96 dpi pixels - the same size the image is rendered at and the outline is mapped to
    private Size PageDips(int page)
    {
        double w = 612, h = 792;
        bool known = _scan.HasPageBox(page);
        if (known) { var s = _scan.ViewSize(page); w = s.Width; h = s.Height; }
        else if (_before.Source is System.Windows.Media.Imaging.BitmapSource img && img.PixelWidth > 0 && img.PixelHeight > 0) h = w * img.PixelHeight / img.PixelWidth;
        return new Size(w * 96 / 72, h * 96 / 72);
    }

    private double FitScale(Size page)
    {
        double vw = _svBefore.ActualWidth, vh = _svBefore.ActualHeight;
        if (vw < 40 || vh < 40) { vw = 190; vh = 300; }
        return Math.Max(0.05, Math.Min((vw - 2) / page.Width, (vh - 2) / page.Height));
    }

    private double CurrentScale(double fit) => _zoom <= 0 ? fit : Math.Clamp(_zoom, fit, MaxZoom);

    // the pixel width to render at: the shown width at the screen's dpi, in steps of 100 (so the renders can be reused), 360 .. 2400
    private int RenderWidth()
    {
        var p = PageDips(PreviewPage);
        double scale = CurrentScale(FitScale(p));
        double dpi = 1;
        try { dpi = Math.Max(1, VisualTreeHelper.GetDpi(this).DpiScaleX); } catch (Exception) { }
        return (int)Math.Clamp(Math.Ceiling(p.Width * scale * dpi / 100) * 100, 360, MaxRenderWidth);
    }

    // sizes the page in both panes for the zoom, redraws the outline, and asks for a sharper render when the zoom needs one
    private void ApplyLayout()
    {
        var p = PageDips(PreviewPage);
        double fit = FitScale(p), scale = CurrentScale(fit);
        double cw = Math.Round(p.Width * scale), ch = Math.Round(p.Height * scale);
        foreach (var g in new[] { _pageBefore, _pageAfter }) { g.Width = cw; g.Height = ch; }
        _zoomLabel.Text = (int)Math.Round(scale * 100) + "%";
        _zoomLabel.ToolTip = _zoom <= 0 ? "The whole page" : null;
        RebuildHighlight(cw, ch);
        DrawHover();
        if (_preview != null && !_closed && RenderWidth() != _renderWidth) { _timer.Stop(); _timer.Start(); }
        if (_resetScroll || _scrollToHighlight || _scrollToEnd)
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(ApplyPendingScroll));
    }

    private void ApplyPendingScroll()
    {
        if (_closed) return;
        _svBefore.UpdateLayout();
        _svAfter.UpdateLayout();
        if (_resetScroll) { _resetScroll = false; SetOffsets(0, 0); }
        if (_scrollToEnd) { _scrollToEnd = false; _scrollToHighlight = false; SetOffsets(0, _svBefore.ScrollableHeight); return; }
        if (!_scrollToHighlight) return;
        _scrollToHighlight = false;
        if (_highlightRects.Count == 0) return;
        var u = _highlightRects[0];
        foreach (var r in _highlightRects) u.Union(r);
        var sv = _svBefore;
        double h = sv.HorizontalOffset, v = sv.VerticalOffset;
        if (sv.ExtentWidth > sv.ViewportWidth + 0.5 && (u.X < h || u.Right > h + sv.ViewportWidth)) h = u.X + u.Width / 2 - sv.ViewportWidth / 2;
        if (sv.ExtentHeight > sv.ViewportHeight + 0.5 && (u.Y < v || u.Bottom > v + sv.ViewportHeight)) v = u.Y + u.Height / 2 - sv.ViewportHeight / 2;
        SetOffsets(h, v);
    }

    // the focused item's outline on the Before page: its tight ink box through the rendered (crop) box and the rotation
    private void RebuildHighlight(double cw, double ch)
    {
        _highlight.Children.Clear();
        _highlightRects.Clear();
        _highlight.Width = cw;
        _highlight.Height = ch;
        var c = _focused?.Candidate;
        if (c == null || PreviewPage < 0 || PreviewPage >= Math.Max(_scan.PageCount, _scan.PageBoxes.Count)) return;
        foreach (var hit in c.Hits.Where(x => x.Page == PreviewPage && !x.Shown.IsEmpty))
        {
            var r = _scan.ToView(PreviewPage, hit.Shown, cw, ch);
            if (r.IsEmpty) continue;
            r.Inflate(2, 2);
            _highlightRects.Add(r);
            var rect = new System.Windows.Shapes.Rectangle
            {
                Width = Math.Max(6, r.Width), Height = Math.Max(6, r.Height), Stroke = new SolidColorBrush(Color.FromRgb(0xE5, 0x48, 0x4D)),
                StrokeThickness = 2, Fill = new SolidColorBrush(Color.FromArgb(0x26, 0xE5, 0x48, 0x4D)), RadiusX = 2, RadiusY = 2,
            };
            Canvas.SetLeft(rect, r.X);
            Canvas.SetTop(rect, r.Y);
            _highlight.Children.Add(rect);
        }
    }

    // ---- the hover box and click to pick (Before) ----

    /// <summary>The line of text the pointer is over in Before (null when none).</summary>
    public WatermarkTextLine HoveredLine => _hoverLine;
    /// <summary>Whether the hovered line can't be seen (its own signals, its item's, or no contrast in the render).</summary>
    public bool HoveredHidden => _hoverLine != null && _hoverHidden;
    /// <summary>The hover box's corners (device independent pixels from the page's top left); empty when nothing is hovered.</summary>
    public IReadOnlyList<Point> HoverPolygon => _hoverPolygon;
    /// <summary>Self-test: the lines Before hit-tests now (made once per page shown).</summary>
    public IReadOnlyList<WatermarkTextLine> HitLines => _hitLines;

    // the page's hit geometry: made once when a page is shown (the scan's lines of the page with their quads)
    private void PrepareHitLines()
    {
        if (_hitPage == PreviewPage && _hitLines.Count > 0) return;
        if (_hitPage != PreviewPage) ClearHover();
        _hitPage = PreviewPage;
        _hitLines = _scan == null || _loading ? Array.Empty<WatermarkTextLine>() : _scan.LinesOn(PreviewPage);
    }

    /// <summary>Boxes the line of text at a point of the Before page (device independent pixels from its top left), as the
    /// pointer does: of the turned ink boxes holding the point the smallest wins; null (and no box) when there is none.</summary>
    public WatermarkTextLine HoverAt(Point view)
    {
        PrepareHitLines();
        double cw = _pageBefore.Width, ch = _pageBefore.Height;
        WatermarkTextLine line = null;
        if (_hitLines.Count > 0 && cw > 0 && ch > 0 && view.X >= 0 && view.Y >= 0 && view.X <= cw && view.Y <= ch)
        {
            var b = _scan.ViewBox(PreviewPage);
            double perDip = Math.Max(b.Width, b.Height) / Math.Max(cw, ch);
            line = WatermarkScan.HitTest(_hitLines, _scan.FromView(PreviewPage, view, cw, ch), 2 * perDip);
        }
        if (line != _hoverLine)
        {
            _hoverLine = line;
            _hoverHidden = line != null && IsHidden(line);
            DrawHover();
        }
        if (_panning == null) _svBefore.Cursor = line != null ? Cursors.Hand : Cursors.Arrow;
        return line;
    }

    /// <summary>Takes the hover box away (the pointer left the text or the preview).</summary>
    public void ClearHover()
    {
        if (_panning == null) _svBefore.Cursor = Cursors.Arrow;
        if (_hoverLine == null && _hoverPolygon.Count == 0) return;
        _hoverLine = null;
        DrawHover();
    }

    // can't be seen: the line's own signals (3 / 7 Tr, opacity 0, tiny, off the page), its item's (white on white found by
    // sampling), or - sampled once per line - no contrast in the rendered page under it
    private bool IsHidden(WatermarkTextLine line)
    {
        if (line.Hidden != WatermarkHidden.None) return true;
        if (_scan.OwnerOf(line) is { Hidden: not WatermarkHidden.None }) return true; // true of all the item's lines
        if (_contrast == null || line.Outline.IsEmpty) return false;
        if (_flatLine.TryGetValue(line, out var flat)) return flat;
        try
        {
            double k = _contrast(line.Page, _scan.ToView(line.Page, line.Outline, 1, 1));
            flat = !double.IsNaN(k) && k < 1.2;
        }
        catch (Exception ex) { Log.Warn("Watermark hover contrast: " + ex.Message); flat = false; }
        return _flatLine[line] = flat;
    }

    // the hover box: a dashed outline of the line's turned quad (blue; magenta with a "hidden" tag for text that can't be seen)
    private void DrawHover()
    {
        _hover.Children.Clear();
        _hoverPolygon.Clear();
        double cw = _pageBefore.Width, ch = _pageBefore.Height;
        _hover.Width = double.IsNaN(cw) ? 0 : cw;
        _hover.Height = double.IsNaN(ch) ? 0 : ch;
        var line = _hoverLine;
        if (line?.Quad == null || line.Page != PreviewPage || !(cw > 0) || !(ch > 0)) return;
        var q = line.Quad;
        // at least ~5 pixels across, so tiny text still shows a box
        double perDip = Math.Max(_scan.ViewBox(PreviewPage).Width, _scan.ViewBox(PreviewPage).Height) / Math.Max(cw, ch);
        double grow = 1.5 * perDip, minSide = 5 * perDip;
        double gl = Math.Max(grow, (minSide - q.Length) / 2), gh = Math.Max(grow, (minSide - q.Height) / 2);
        var o = q.Origin - q.U * gl - q.N * gh;
        double len = q.Length + 2 * gl, hgt = q.Height + 2 * gh;
        foreach (var c in new[] { o, o + q.U * len, o + q.U * len + q.N * hgt, o + q.N * hgt })
            _hoverPolygon.Add(_scan.ToView(PreviewPage, c, cw, ch));
        var colour = _hoverHidden ? Color.FromRgb(0xC0, 0x26, 0xD3) : Color.FromRgb(0x25, 0x63, 0xEB);
        var poly = new System.Windows.Shapes.Polygon
        {
            Points = new PointCollection(_hoverPolygon), Stroke = new SolidColorBrush(colour), StrokeThickness = 1.6,
            StrokeDashArray = new DoubleCollection { 3, 2 }, StrokeLineJoin = PenLineJoin.Round,
            Fill = new SolidColorBrush(Color.FromArgb(_hoverHidden ? (byte)0x30 : (byte)0x18, colour.R, colour.G, colour.B)),
        };
        _hover.Children.Add(poly);
        if (!_hoverHidden) return;
        // the "hidden" tag above the box's top corner
        var topPt = _hoverPolygon.OrderBy(p => p.Y).ThenBy(p => p.X).First();
        var tag = new Border
        {
            Background = new SolidColorBrush(colour), CornerRadius = new CornerRadius(3), Padding = new Thickness(4, 0, 4, 1),
            Child = new TextBlock { Text = "hidden", FontSize = 10, Foreground = Brushes.White, FontWeight = FontWeights.SemiBold },
        };
        tag.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Canvas.SetLeft(tag, Math.Clamp(topPt.X, 0, Math.Max(0, cw - tag.DesiredSize.Width)));
        Canvas.SetTop(tag, Math.Max(0, topPt.Y - tag.DesiredSize.Height - 2));
        _hover.Children.Add(tag);
    }

    /// <summary>Picks the line of text at a point of the Before page (the click on it); see PickLine.</summary>
    public WatermarkRow PickAt(Point view) => PickLine(HoverAt(view));

    /// <summary>Shows the item that draws a line in the list, highlighted (focused) and scrolled into view, its category open,
    /// without ticking it: the category's own row when there is one, else a row added to its category ("picked from
    /// preview"; a short code that changes per page at the same spot is one row for all its pages). A search that would hide
    /// it is cleared.</summary>
    public WatermarkRow PickLine(WatermarkTextLine line)
    {
        if (line == null || _loading || _scan == null) return null;
        var c = _scan.Pick(line, x => _rowOf.ContainsKey(x));
        if (c == null) return null;
        _rowOf.TryGetValue(c, out var row);
        if (_searching && (row == null || !_searchRows.Contains(row)))
        {
            ClearSearch(false);
            _rowOf.TryGetValue(c, out row);
        }
        if (row == null) row = AddRow(c, PdfWatermarks.Category(_scan, c));
        else row.TipChanged();
        if (!_searching) row.Section?.SetExpandedSilently(true);
        SampleVisibility(new[] { c });
        Rebuild();
        Validate();
        FocusRow(row);
        ScrollTo(row);
        return row;
    }


    private void OnPreviewWheel(object sender, MouseWheelEventArgs e)
    {
        var sv = (ScrollViewer)sender;
        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0)
        {
            if (e.Delta == 0 || _scan.PageCount < 2) return;
            long now = Environment.TickCount64;
            bool down = e.Delta < 0;
            bool atEdge = down ? sv.VerticalOffset >= sv.ScrollableHeight - 0.5 : sv.VerticalOffset <= 0.5;
            if (!atEdge) { _lastWheelScroll = now; return; } // scroll inside the page first
            e.Handled = true;
            // one flick = one page: not right after a page turn, nor while the page was still scrolling under the wheel
            if (now - _lastTurn < 400 || now - _lastWheelScroll < 250) { _lastTurn = now; return; }
            int target = PreviewPage + (down ? 1 : -1);
            if (target < 0 || target >= _scan.PageCount) return;
            NavigatePage(target, !down);
            return;
        }
        e.Handled = true;
        var pos = e.GetPosition(sv);
        ZoomBy(e.Delta > 0 ? 1.15 : 1 / 1.15, pos.X, pos.Y, sv);
    }

    private void OnPaneDown(object sender, MouseButtonEventArgs e)
    {
        var sv = (ScrollViewer)sender;
        _downSv = null;
        for (var o = e.OriginalSource as DependencyObject; o != null && o != sv; o = o is Visual ? VisualTreeHelper.GetParent(o) : LogicalTreeHelper.GetParent(o))
            if (o is System.Windows.Controls.Primitives.ScrollBar) return;
        _downSv = sv;
        _downAt = e.GetPosition(sv);
        if (sv.ScrollableWidth <= 0 && sv.ScrollableHeight <= 0) return;
        _panning = sv;
        _panStart = e.GetPosition(sv);
        _panH = sv.HorizontalOffset;
        _panV = sv.VerticalOffset;
        sv.CaptureMouse();
        sv.Cursor = Cursors.SizeAll;
        e.Handled = true;
    }

    private void OnPaneMove(object sender, MouseEventArgs e)
    {
        var sv = (ScrollViewer)sender;
        if (_panning != sv || !sv.IsMouseCaptured)
        {
            if (sv == _svBefore && _panning == null) HoverAt(e.GetPosition(_pageBefore));
            return;
        }
        var p = e.GetPosition(sv);
        SetOffsets(_panH - (p.X - _panStart.X), _panV - (p.Y - _panStart.Y));
    }

    private void OnPaneUp(object sender, MouseButtonEventArgs e)
    {
        var sv = (ScrollViewer)sender;
        // a click (not a drag) on text in Before picks it: it shows in the list
        if (sv == _svBefore && _downSv == sv && (e.GetPosition(sv) - _downAt).Length < 4)
        {
            _downSv = null;
            var at = e.GetPosition(_pageBefore);
            if (_panning == sv) { _panning = null; sv.ReleaseMouseCapture(); sv.Cursor = Cursors.Arrow; }
            if (HoverAt(at) != null) { PickAt(at); e.Handled = true; }
            return;
        }
        _downSv = null;
        if (_panning != sv) return;
        _panning = null;
        sv.ReleaseMouseCapture();
        sv.Cursor = Cursors.Arrow;
    }

    // both panes show the same part of the page
    private void OnPaneScrolled(object sender, ScrollChangedEventArgs e)
    {
        if (_syncScroll) return;
        var from = (ScrollViewer)sender;
        if (e.ExtentWidthChange != 0 || e.ExtentHeightChange != 0 || e.ViewportWidthChange != 0 || e.ViewportHeightChange != 0) from = _svBefore; // the page changed size: Before leads
        var to = from == _svBefore ? _svAfter : _svBefore;
        _syncScroll = true;
        try
        {
            if (Math.Abs(to.HorizontalOffset - from.HorizontalOffset) > 0.5) to.ScrollToHorizontalOffset(from.HorizontalOffset);
            if (Math.Abs(to.VerticalOffset - from.VerticalOffset) > 0.5) to.ScrollToVerticalOffset(from.VerticalOffset);
        }
        finally { _syncScroll = false; }
    }

    // ---- layout of the dialog (size, list / preview split, Item column): kept in the settings ----

    /// <summary>The Item column's width (at least 120); every row and the column header follow.</summary>
    public double ItemColumnWidth { get => _columns.ItemWidth; set => _columns.ItemWidth = value; }
    /// <summary>The Item column's width in use now (narrower than ItemColumnWidth when the list is narrow).</summary>
    public double ItemColumnEffectiveWidth => _columns.Effective;
    /// <summary>The list's share of the width shared with the preview (0.2 - 0.8).</summary>
    public double ListFraction
    {
        get
        {
            double l = _leftCol.ActualWidth, r = _rightCol.ActualWidth;
            if (l > 0 && r > 0) return l / (l + r);
            double a = _leftCol.Width.Value, b = _rightCol.Width.Value;
            return a + b > 0 ? a / (a + b) : 0.565;
        }
        set
        {
            value = Math.Clamp(value, 0.2, 0.8);
            _leftCol.Width = new GridLength(value, GridUnitType.Star);
            _rightCol.Width = new GridLength(1 - value, GridUnitType.Star);
        }
    }

    /// <summary>Remembers the dialog's size, the list / preview split and the Item column's width (done when it closes).</summary>
    public void SaveLayout()
    {
        try
        {
            if (WindowState == WindowState.Normal && ActualWidth > 0 && ActualHeight > 0)
            {
                _settings.WatermarkDialogWidth = Math.Round(ActualWidth);
                _settings.WatermarkDialogHeight = Math.Round(ActualHeight);
            }
            _settings.WatermarkItemColumn = _columns.ItemWidth;
            _settings.WatermarkListFraction = Math.Round(ListFraction, 4);
            _settings.Save();
        }
        catch (Exception ex) { Log.Warn("Watermark layout: " + ex.Message); }
    }

    private static ControlTemplate ThumbTemplate()
    {
        var t = new ControlTemplate(typeof(System.Windows.Controls.Primitives.Thumb));
        var f = new FrameworkElementFactory(typeof(Border));
        f.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        t.VisualTree = f;
        return t;
    }

    /// <summary>The headings' and the Select all tick boxes and counts from the rows.</summary>
    private void SyncChecks(int selected)
    {
        foreach (var h in _headers)
        {
            int on = h.Items.Count(r => r.IsChecked);
            h.SetSectionState(on == 0 ? false : on == h.Items.Count ? true : null);
            h.SetHasItems(h.Items.Count > 0);
            h.SetSectionCount(h.Items.Count == 0 ? "None found" : $"{on} of {h.Items.Count} selected");
        }
        _syncing = true;
        try { _allBox.IsChecked = selected == 0 ? false : selected == _rows.Count ? true : null; }
        finally { _syncing = false; }
        _allBox.IsEnabled = _rows.Count > 0 && !_loading;
    }

    private bool Validate()
    {
        string problem = null;
        if (_somePages.IsChecked == true && PdfWatermarks.ParsePages(_range.Text, _scan.PageCount) == null)
            problem = $"Type the pages to clean, like 1-3, 5 (the document has {_scan.PageCount} page{(_scan.PageCount == 1 ? "" : "s")}).";
        _error.Text = problem ?? "";
        _error.Visibility = problem == null ? Visibility.Collapsed : Visibility.Visible;
        int selected = _rows.Count(r => r.IsChecked);
        _count.Text = $"{selected} of {_rows.Count} selected";
        SyncChecks(selected);
        _remove.IsEnabled = problem == null && selected > 0 && !_loading;
        return problem == null && _remove.IsEnabled;
    }
}
