using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using OpenPage.Document;

using OpenPage.Services;

namespace OpenPage.Dialogs;

public enum FindTab { Find, Replace, GoTo }

public enum GoToTarget { Page, Section, Line, Bookmark, Comment, Footnote, Endnote, Heading, Table, Graphic }

/// <summary>What the Find and Replace dialog needs from the main window (MainWindow.Search.cs).</summary>
public interface IFindHost
{
    /// <summary>The editor searched (the body, or the header/footer/note being edited).</summary>
    RichTextBox SearchTarget { get; }

    /// <summary>A search index of the target that is rebuilt only after edits.</summary>
    DocSearch SearchIndex();

    /// <summary>Selects a found range and scrolls it into view.</summary>
    void ShowMatch(TextRange range);

    /// <summary>Highlights every match (null clears); returns the count.</summary>
    int HighlightAll(FindOptions options);

    /// <summary>Tracking context for replacements (null when Track Changes is off).</summary>
    ReplaceTracking ReplaceTracking { get; }

    /// <summary>Current Home › Text Highlight Color (Replace › Format › Highlight).</summary>
    Color HighlightColor { get; }

    /// <summary>Paragraph styles for Format › Style...</summary>
    IReadOnlyList<(string Id, string Name)> StyleChoices();

    /// <summary>Go To: moves to an item. Returns null on success, else a message.</summary>
    string GoTo(GoToTarget what, string value, int direction);

    /// <summary>Names offered for a Go To target (bookmarks, reviewers); null when the target takes a number.</summary>
    IReadOnlyList<string> GoToNames(GoToTarget what);

    /// <summary>Remembered options.</summary>
    FindSettings Settings { get; }

    void SaveSettings();
}

/// <summary>
/// Word's Find and Replace dialog (Ctrl+H, Ctrl+G; Advanced Find): Find / Replace / Go To tabs, More &gt;&gt; search
/// options, Format ▾ (Font, Paragraph, Style, Highlight), Special ▾, Find In ▾, Reading Highlight ▾, Replace All.
/// </summary>
public class FindReplaceWindow : Window
{
    /// <summary>Status line when a search has no matches.</summary>
    public const string NotFoundText = "No matches found.";

    private readonly IFindHost _host;
    private readonly TabControl _tabs = new() { Margin = new Thickness(10, 10, 10, 0) };
    private readonly TabItem _findTab = new() { Header = "Find" }, _replaceTab = new() { Header = "Replace" }, _goToTab = new() { Header = "Go To" };
    private readonly Grid _findPanel = new() { Margin = new Thickness(10, 12, 10, 8) };
    private readonly Grid _goToPanel = new() { Margin = new Thickness(10, 12, 10, 8) };

    private readonly ComboBox _find = Combo(), _replace = Combo();
    private readonly TextBlock _optionsText = Gray(), _findFormatText = Gray(), _replaceFormatText = Gray();
    private readonly FrameworkElement[] _replaceRows;
    private readonly TextBlock _findFormatLabel = new() { Text = "Format:", VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _replaceFormatLabel = new() { Text = "Format:", VerticalAlignment = VerticalAlignment.Center };

    private readonly Button _more = DialogButton("More >>"), _replaceButton = DialogButton("Replace"), _replaceAllButton = DialogButton("Replace All"),
        _findNextButton = DialogButton("Find Next"), _cancel = DialogButton("Cancel"), _readingHighlight = DialogButton("Reading Highlight ▾"),
        _findIn = DialogButton("Find In ▾"), _formatButton = DialogButton("Format ▾"), _specialButton = DialogButton("Special ▾"),
        _noFormatting = DialogButton("No Formatting");

    private readonly ComboBox _direction = new() { Width = 90, Margin = new Thickness(8, 0, 0, 0) };
    private readonly CheckBox _matchCase = Check("Match case"), _wholeWord = Check("Find whole words only"), _wildcards = Check("Use wildcards"),
        _soundsLike = Check("Sounds like (English)"), _wordForms = Check("Find all word forms (English)"),
        _prefix = Check("Match prefix"), _suffix = Check("Match suffix"), _ignorePunct = Check("Ignore punctuation characters"),
        _ignoreSpace = Check("Ignore white-space characters");
    private readonly Border _optionsPanel = new() { Visibility = Visibility.Collapsed };
    private readonly TextBlock _bottomLabel = new() { FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 4) };
    private readonly TextBlock _status = new() { Foreground = Theme.Brush("SubtleTextBrush"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0), MaxWidth = 380, HorizontalAlignment = HorizontalAlignment.Left };

    // Go To
    private readonly ListBox _goToList = new() { Height = 168, Width = 170 };
    private readonly TextBlock _goToPrompt = new() { Margin = new Thickness(0, 0, 0, 4) };
    private readonly ComboBox _goToValue = new() { IsEditable = true, Width = 270, Height = 26, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly Button _goToPrev = DialogButton("Previous"), _goToNext = DialogButton("Next"), _goToClose = DialogButton("Close");
    private readonly TextBlock _goToStatus = Gray();

    private FormatSpec _findFormat, _replaceFormat;
    private bool _replaceFocused;
    private bool _scopeSelection;
    private TextPointer _scopeStart, _scopeEnd;
    private bool _highlighting;
    private bool _updating;

    private static readonly (string Label, GoToTarget Target, string Prompt)[] GoToItems =
    {
        ("Page", GoToTarget.Page, "Enter page number:"), ("Section", GoToTarget.Section, "Enter section number:"),
        ("Line", GoToTarget.Line, "Enter line number:"), ("Bookmark", GoToTarget.Bookmark, "Enter bookmark name:"),
        ("Comment", GoToTarget.Comment, "Enter reviewer's name:"), ("Footnote", GoToTarget.Footnote, "Enter footnote number:"),
        ("Endnote", GoToTarget.Endnote, "Enter endnote number:"), ("Heading", GoToTarget.Heading, "Enter heading number:"),
        ("Table", GoToTarget.Table, "Enter table number:"), ("Graphic", GoToTarget.Graphic, "Enter graphic number:"),
    };

    #region Construction

    private static ComboBox Combo() => new() { IsEditable = true, Height = 24, VerticalContentAlignment = VerticalAlignment.Center, MinWidth = 380 };
    private static TextBlock Gray() => new() { Foreground = Theme.Brush("SubtleTextBrush"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 380 };
    private static CheckBox Check(string text) => new() { Content = text, Margin = new Thickness(0, 3, 0, 3) };
    private static Button DialogButton(string text) => new() { Content = text, MinWidth = 88, Height = 24, Padding = new Thickness(8, 0, 8, 0), Margin = new Thickness(6, 0, 0, 0) };

    public FindReplaceWindow(IFindHost host)
    {
        _host = host;
        Title = "Find and Replace";
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 12;
        SetResourceReference(BackgroundProperty, SystemColors.ControlBrushKey); // theme (Services/Theme.cs)
        UseLayoutRounding = true;

        // ---- Find / Replace panel ----
        _findPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(92) });
        _findPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        for (int i = 0; i < 6; i++) _findPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        void Put(UIElement el, int row, int col, int span = 1)
        {
            Grid.SetRow(el, row); Grid.SetColumn(el, col); Grid.SetColumnSpan(el, span);
            _findPanel.Children.Add(el);
        }
        Put(new Label { Content = "Fi_nd what:", Target = _find, Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Center }, 0, 0);
        Put(_find, 0, 1);
        var optRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        Put(new TextBlock { Text = "Options:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4, 0, 0) }, 1, 0);
        optRow.Children.Add(_optionsText);
        Put(optRow, 1, 1);
        _findFormatLabel.Margin = new Thickness(0, 2, 0, 0);
        _findFormatText.Margin = new Thickness(0, 2, 0, 0);
        Put(_findFormatLabel, 2, 0);
        Put(_findFormatText, 2, 1);
        var replaceLabel = new Label { Content = "Replace w_ith:", Target = _replace, Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 12, 0, 0) };
        _replace.Margin = new Thickness(0, 12, 0, 0);
        Put(replaceLabel, 3, 0);
        Put(_replace, 3, 1);
        _replaceFormatLabel.Margin = new Thickness(0, 4, 0, 0);
        _replaceFormatText.Margin = new Thickness(0, 4, 0, 0);
        Put(_replaceFormatLabel, 4, 0);
        Put(_replaceFormatText, 4, 1);
        _replaceRows = new FrameworkElement[] { replaceLabel, _replace, _replaceFormatLabel, _replaceFormatText };

        // ---- Go To panel ----
        _goToPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _goToPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var listCol = new StackPanel { Margin = new Thickness(0, 0, 16, 0) };
        listCol.Children.Add(new Label { Content = "G_o to what:", Target = _goToList, Padding = new Thickness(0, 0, 0, 4) });
        foreach (var item in GoToItems) _goToList.Items.Add(item.Label);
        listCol.Children.Add(_goToList);
        _goToPanel.Children.Add(listCol);
        var valueCol = new StackPanel();
        valueCol.Children.Add(_goToPrompt);
        valueCol.Children.Add(_goToValue);
        valueCol.Children.Add(new TextBlock
        {
            Text = "Enter + and \u2013 to move relative to the current location. Example: +4 will move forward four items.",
            TextWrapping = TextWrapping.Wrap, MaxWidth = 270, Margin = new Thickness(0, 10, 0, 0), Foreground = Theme.Brush("SubtleTextBrush"),
        });
        _goToStatus.Margin = new Thickness(0, 10, 0, 0);
        _goToStatus.TextWrapping = TextWrapping.Wrap;
        _goToStatus.MaxWidth = 270;
        valueCol.Children.Add(_goToStatus);
        Grid.SetColumn(valueCol, 1);
        _goToPanel.Children.Add(valueCol);
        _goToList.SelectionChanged += (_, _) => GoToTargetChanged();
        _goToValue.AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, _) => UpdateGoToButton()));
        _goToValue.SelectionChanged += (_, _) => Dispatcher.BeginInvoke(new Action(UpdateGoToButton));

        _tabs.Items.Add(_findTab);
        _tabs.Items.Add(_replaceTab);
        _tabs.Items.Add(_goToTab);
        _tabs.SelectionChanged += (s, e) => { if (e.OriginalSource == _tabs) TabChanged(); };

        // ---- Buttons ----
        _findNextButton.Click += (_, _) => FindNext();
        _replaceButton.Click += (_, _) => ReplaceOne();
        _replaceAllButton.Click += (_, _) => ReplaceAll();
        _cancel.Click += (_, _) => Close();
        _cancel.IsCancel = true;
        _more.Click += (_, _) => SetMoreOptions(_optionsPanel.Visibility != Visibility.Visible);
        _readingHighlight.Click += (_, _) => ShowMenu(_readingHighlight, ("Highlight All", () => { _highlighting = true; RefreshHighlights(true); }),
            ("Clear Highlighting", () => { _highlighting = false; _host.HighlightAll(null); SetStatus(""); }));
        _findIn.Click += (_, _) => ShowMenu(_findIn, ("Main Document", () => FindIn(selection: false)), ("Current Selection", () => FindIn(selection: true)));
        _formatButton.Click += (_, _) => ShowFormatMenu();
        _specialButton.Click += (_, _) => ShowSpecialMenu();
        _noFormatting.Click += (_, _) => { if (_replaceFocused) _replaceFormat = null; else _findFormat = null; UpdateFormatLines(); };
        _goToNext.Click += (_, _) => GoTo(string.IsNullOrWhiteSpace(_goToValue.Text) ? 1 : 0);
        _goToPrev.Click += (_, _) => GoTo(-1);
        _goToClose.Click += (_, _) => Close();

        var buttonRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var b in new[] { _readingHighlight, _findIn, _replaceButton, _replaceAllButton, _findNextButton, _cancel, _goToPrev, _goToNext, _goToClose })
            buttonRow.Children.Add(b);
        var bottom = new DockPanel { Margin = new Thickness(10, 10, 10, 0), LastChildFill = false };
        _more.Margin = new Thickness(0);
        DockPanel.SetDock(_more, Dock.Left);
        bottom.Children.Add(_more);
        DockPanel.SetDock(buttonRow, Dock.Right);
        bottom.Children.Add(buttonRow);

        // ---- Search options (More >>) ----
        var options = new StackPanel { Margin = new Thickness(10, 6, 10, 0) };
        options.Children.Add(new Separator { Margin = new Thickness(0, 4, 0, 6) });
        options.Children.Add(new TextBlock { Text = "Search Options", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) });
        var dirRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
        dirRow.Children.Add(new TextBlock { Text = "Search:", VerticalAlignment = VerticalAlignment.Center });
        foreach (var d in new[] { "All", "Down", "Up" }) _direction.Items.Add(d);
        dirRow.Children.Add(_direction);
        options.Children.Add(dirRow);
        var cols = new Grid();
        cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(250) });
        cols.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var left = new StackPanel();
        foreach (var c in new[] { _matchCase, _wholeWord, _wildcards, _soundsLike, _wordForms }) left.Children.Add(c);
        var right = new StackPanel();
        foreach (var c in new[] { _prefix, _suffix }) right.Children.Add(c);
        right.Children.Add(new Border { Height = 46 });
        foreach (var c in new[] { _ignorePunct, _ignoreSpace }) right.Children.Add(c);
        Grid.SetColumn(right, 1);
        cols.Children.Add(left);
        cols.Children.Add(right);
        options.Children.Add(cols);
        _soundsLike.IsEnabled = _wordForms.IsEnabled = false;
        _soundsLike.ToolTip = _wordForms.ToolTip = "Not available in OpenPage";
        options.Children.Add(_bottomLabel);
        var fmtRow = new StackPanel { Orientation = Orientation.Horizontal };
        _formatButton.Margin = new Thickness(0);
        foreach (var b in new[] { _formatButton, _specialButton, _noFormatting }) fmtRow.Children.Add(b);
        options.Children.Add(fmtRow);
        _optionsPanel.Child = options;

        var root = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        root.Children.Add(_tabs);
        root.Children.Add(bottom);
        root.Children.Add(_optionsPanel);
        var statusHost = new Border { Margin = new Thickness(10, 0, 10, 0), Child = _status };
        root.Children.Add(statusHost);
        Content = root;

        // ---- State ----
        var s = host.Settings ?? new FindSettings();
        _matchCase.IsChecked = s.MatchCase; _wholeWord.IsChecked = s.WholeWord; _wildcards.IsChecked = s.UseWildcards;
        _prefix.IsChecked = s.MatchPrefix; _suffix.IsChecked = s.MatchSuffix; _ignorePunct.IsChecked = s.IgnorePunctuation; _ignoreSpace.IsChecked = s.IgnoreWhiteSpace;
        _direction.SelectedIndex = (int)s.Direction;
        _find.ItemsSource = s.RecentFind.ToList();
        _replace.ItemsSource = s.RecentReplace.ToList();
        foreach (var c in new[] { _matchCase, _wholeWord, _wildcards, _prefix, _suffix, _ignorePunct, _ignoreSpace })
            c.Click += (_, _) => OptionsChanged();
        _direction.SelectionChanged += (_, _) => OptionsChanged();
        _find.AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, _) => { SetStatus(""); if (_highlighting) RefreshHighlights(false); }));
        _find.GotKeyboardFocus += (_, _) => { _replaceFocused = false; };
        _replace.GotKeyboardFocus += (_, _) => { _replaceFocused = true; };
        _goToList.SelectedIndex = 0;
        SetMoreOptions(s.MoreOptions);
        UpdateEnabledOptions();
        UpdateFormatLines();
        Closed += (_, _) => { _host.HighlightAll(null); SaveOptions(); };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.F3) { FindNext(Keyboard.Modifiers == ModifierKeys.Shift ? false : null); e.Handled = true; }
        };
    }

    #endregion

    #region Public API (MainWindow, self-test)

    public FindTab CurrentTab => _tabs.SelectedItem == _goToTab ? FindTab.GoTo : _tabs.SelectedItem == _replaceTab ? FindTab.Replace : FindTab.Find;

    public string FindText { get => _find.Text; set => _find.Text = value ?? ""; }
    public string ReplaceText { get => _replace.Text; set => _replace.Text = value ?? ""; }
    public FormatSpec FindFormat { get => _findFormat; set { _findFormat = value; UpdateFormatLines(); } }
    public FormatSpec ReplaceFormat { get => _replaceFormat; set { _replaceFormat = value; UpdateFormatLines(); } }
    public string StatusText => _status.Text;
    public string GoToStatusText => _goToStatus.Text;
    public bool MoreOptionsShown => _optionsPanel.Visibility == Visibility.Visible;

    public void SetOption(string name, bool value)
    {
        var box = name switch
        {
            "MatchCase" => _matchCase, "WholeWord" => _wholeWord, "Wildcards" => _wildcards, "Prefix" => _prefix,
            "Suffix" => _suffix, "IgnorePunctuation" => _ignorePunct, "IgnoreWhiteSpace" => _ignoreSpace, _ => null,
        };
        if (box == null) return;
        box.IsChecked = value;
        OptionsChanged();
    }

    /// <summary>Shows a tab; the Find what box takes the selection's text when it is short (like Word).</summary>
    public void ShowTab(FindTab tab, string initialText)
    {
        _tabs.SelectedItem = tab switch { FindTab.Replace => _replaceTab, FindTab.GoTo => _goToTab, _ => _findTab };
        TabChanged();
        if (tab != FindTab.GoTo && !string.IsNullOrEmpty(initialText) && !initialText.Contains('\n') && !initialText.Contains('\r') && initialText.Length < 256)
            _find.Text = initialText;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (tab == FindTab.GoTo) { _goToValue.Focus(); return; }
            _find.Focus();
            if (_find.Template?.FindName("PART_EditableTextBox", _find) is TextBox tb) tb.SelectAll();
        }));
    }

    public void SetGoTo(GoToTarget target, string value)
    {
        _goToList.SelectedIndex = Array.FindIndex(GoToItems, g => g.Target == target);
        _goToValue.Text = value ?? "";
    }

    /// <summary>The options as set in the dialog.</summary>
    public FindOptions CurrentOptions()
    {
        var o = new FindOptions
        {
            Text = _find.Text ?? "",
            MatchCase = _matchCase.IsChecked == true,
            WholeWord = _wholeWord.IsChecked == true && _wholeWord.IsEnabled,
            UseWildcards = _wildcards.IsChecked == true,
            MatchPrefix = _prefix.IsChecked == true && _prefix.IsEnabled,
            MatchSuffix = _suffix.IsChecked == true && _suffix.IsEnabled,
            IgnorePunctuation = _ignorePunct.IsChecked == true && _ignorePunct.IsEnabled,
            IgnoreWhiteSpace = _ignoreSpace.IsChecked == true && _ignoreSpace.IsEnabled,
            Direction = (FindDirection)Math.Max(0, _direction.SelectedIndex),
            Format = _findFormat is { IsEmpty: false } ? _findFormat : null,
        };
        return o;
    }

    #endregion

    #region Layout state

    private void TabChanged()
    {
        if (_updating) return;
        _updating = true;
        foreach (TabItem t in _tabs.Items) t.Content = null;
        var tab = CurrentTab;
        if (tab == FindTab.GoTo) _goToTab.Content = _goToPanel;
        else ((TabItem)_tabs.SelectedItem).Content = _findPanel;
        var replace = tab == FindTab.Replace;
        foreach (var el in _replaceRows) el.Visibility = replace ? Visibility.Visible : Visibility.Collapsed;
        _replaceButton.Visibility = _replaceAllButton.Visibility = replace ? Visibility.Visible : Visibility.Collapsed;
        _readingHighlight.Visibility = _findIn.Visibility = tab == FindTab.Find ? Visibility.Visible : Visibility.Collapsed;
        _findNextButton.Visibility = _cancel.Visibility = tab == FindTab.GoTo ? Visibility.Collapsed : Visibility.Visible;
        _goToPrev.Visibility = _goToNext.Visibility = _goToClose.Visibility = tab == FindTab.GoTo ? Visibility.Visible : Visibility.Collapsed;
        _more.Visibility = tab == FindTab.GoTo ? Visibility.Hidden : Visibility.Visible;
        _optionsPanel.Visibility = tab != FindTab.GoTo && _moreShown ? Visibility.Visible : Visibility.Collapsed;
        _findNextButton.IsDefault = tab != FindTab.GoTo;
        _goToNext.IsDefault = tab == FindTab.GoTo;
        _goToClose.IsCancel = tab == FindTab.GoTo;
        _cancel.IsCancel = tab != FindTab.GoTo;
        _bottomLabel.Text = replace ? "Replace" : "Find";
        if (!replace) _replaceFocused = false;
        _status.Text = "";
        UpdateFormatLines();
        UpdateGoToButton();
        _updating = false;
    }

    private bool _moreShown;

    private void SetMoreOptions(bool show)
    {
        _moreShown = show;
        _optionsPanel.Visibility = show && CurrentTab != FindTab.GoTo ? Visibility.Visible : Visibility.Collapsed;
        _more.Content = show ? "<< Less" : "More >>";
    }

    private void OptionsChanged()
    {
        UpdateEnabledOptions();
        UpdateFormatLines();
        if (_highlighting) RefreshHighlights(false);
    }

    /// <summary>Like Word: wildcards turn off the options that don't apply to patterns; whole words needs plain text.</summary>
    private void UpdateEnabledOptions()
    {
        var wild = _wildcards.IsChecked == true;
        _wholeWord.IsEnabled = _prefix.IsEnabled = _suffix.IsEnabled = _ignorePunct.IsEnabled = _ignoreSpace.IsEnabled = !wild;
        _matchCase.IsEnabled = !wild;
        if (wild) _matchCase.IsChecked = true;
    }

    private void UpdateFormatLines()
    {
        var o = CurrentOptions();
        var parts = new List<string>();
        if (o.Direction != FindDirection.All) parts.Add("Search " + o.Direction);
        if (o.MatchCase) parts.Add("Match Case");
        if (o.WholeWord) parts.Add("Whole Words");
        if (o.UseWildcards) parts.Add("Use Wildcards");
        if (o.MatchPrefix) parts.Add("Match Prefix");
        if (o.MatchSuffix) parts.Add("Match Suffix");
        if (o.IgnorePunctuation) parts.Add("Ignore Punctuation");
        if (o.IgnoreWhiteSpace) parts.Add("Ignore White Space");
        _optionsText.Text = parts.Count == 0 ? "Search Down" : string.Join(", ", parts);
        if (o.Direction == FindDirection.All && parts.Count == 0) _optionsText.Text = "";
        var ff = _findFormat is { IsEmpty: false } ? _findFormat.Describe() : null;
        var rf = _replaceFormat is { IsEmpty: false } ? _replaceFormat.Describe() : null;
        _findFormatText.Text = ff ?? "";
        _findFormatText.ToolTip = ff;
        _findFormatLabel.Visibility = _findFormatText.Visibility = ff != null ? Visibility.Visible : Visibility.Collapsed;
        var replace = CurrentTab == FindTab.Replace;
        _replaceFormatText.Text = rf ?? "";
        _replaceFormatText.ToolTip = rf;
        _replaceFormatLabel.Visibility = _replaceFormatText.Visibility = replace && rf != null ? Visibility.Visible : Visibility.Collapsed;
        _noFormatting.IsEnabled = (_replaceFocused ? rf : ff) != null;
    }

    private void SetStatus(string text) => _status.Text = text ?? "";

    private void SaveOptions()
    {
        var s = _host.Settings;
        if (s == null) return;
        s.CopyFrom(CurrentOptions());
        s.MatchCase = _matchCase.IsChecked == true;
        s.MoreOptions = _moreShown;
        _host.SaveSettings();
    }

    private void Remember()
    {
        var s = _host.Settings;
        if (s == null) return;
        var f = _find.Text;
        var r = _replace.Text;
        s.Remember(s.RecentFind, f);
        if (CurrentTab == FindTab.Replace) s.Remember(s.RecentReplace, r);
        _find.ItemsSource = s.RecentFind.ToList();
        _replace.ItemsSource = s.RecentReplace.ToList();
        _find.Text = f;
        _replace.Text = r;
    }

    #endregion

    #region Menus

    private void ShowMenu(FrameworkElement target, params (string Header, Action Action)[] items)
    {
        var menu = new ContextMenu { PlacementTarget = target, Placement = PlacementMode.Bottom };
        foreach (var (header, action) in items)
        {
            if (header == null) { menu.Items.Add(new Separator()); continue; }
            var mi = new MenuItem { Header = header };
            mi.Click += (_, _) => action();
            menu.Items.Add(mi);
        }
        menu.IsOpen = true;
    }

    private void ShowFormatMenu()
    {
        var replace = _replaceFocused && CurrentTab == FindTab.Replace;
        var title = replace ? "Replace" : "Find";
        FormatSpec Current() => (replace ? _replaceFormat : _findFormat) ?? new FormatSpec { HighlightColor = _host.HighlightColor };
        void Set(FormatSpec f)
        {
            f.HighlightColor = _host.HighlightColor;
            if (replace) _replaceFormat = f; else _findFormat = f;
            UpdateFormatLines();
        }
        ShowMenu(_formatButton,
            ("Font...", () =>
            {
                var cur = Current();
                var dlg = new FindFontDialog(title + " Font", cur) { Owner = this };
                if (dlg.ShowDialog() != true) return;
                var r = dlg.Result;
                r.Highlight = cur.Highlight; r.StyleId = cur.StyleId; r.StyleName = cur.StyleName; r.Alignment = cur.Alignment;
                Set(r);
            }),
            ("Paragraph...", () =>
            {
                var cur = Current().Clone();
                var dlg = new FindParagraphDialog(title + " Paragraph", cur.Alignment) { Owner = this };
                if (dlg.ShowDialog() != true) return;
                cur.Alignment = dlg.Result;
                Set(cur);
            }),
            ("Style...", () =>
            {
                var cur = Current().Clone();
                var dlg = new FindStyleDialog(title + " Style", _host.StyleChoices(), cur.StyleId) { Owner = this };
                if (dlg.ShowDialog() != true || dlg.Result is not var (id, name)) return;
                cur.StyleId = id;
                cur.StyleName = name;
                Set(cur);
            }),
            ("Highlight", () =>
            {
                // Word cycles: Highlight → Not Highlight → (not specified).
                var cur = Current().Clone();
                cur.Highlight = cur.Highlight switch { null => true, true => false, false => null };
                Set(cur);
            }));
    }

    private void ShowSpecialMenu()
    {
        var replace = _replaceFocused && CurrentTab == FindTab.Replace;
        var wild = _wildcards.IsChecked == true;
        var box = replace ? _replace : _find;
        void Insert(string code)
        {
            box.Focus();
            if (box.Template?.FindName("PART_EditableTextBox", box) is TextBox tb)
            {
                var at = tb.SelectionStart;
                tb.SelectedText = code;
                tb.SelectionStart = at + code.Length;
                tb.SelectionLength = 0;
            }
            else box.Text += code;
        }
        (string, Action) I(string label, string code) => ($"{label}\t{code}", () => Insert(code));
        var items = new List<(string, Action)>();
        if (replace)
        {
            items.Add(I("Paragraph Mark", "^p"));
            items.Add(I("Tab Character", "^t"));
            items.Add(I("Caret Character", "^^"));
            items.Add(I("Clipboard Contents", "^c"));
            items.Add(wild ? I("Find What Expression", "\\1") : I("Find What Text", "^&"));
            items.Add((null, null));
            items.Add(I("Em Dash", "^+"));
            items.Add(I("En Dash", "^="));
            items.Add(I("Manual Line Break", "^l"));
            items.Add(I("Manual Page Break", "^m"));
            items.Add(I("Nonbreaking Hyphen", "^~"));
            items.Add(I("Nonbreaking Space", "^s"));
            items.Add(I("Optional Hyphen", "^-"));
        }
        else if (wild)
        {
            items.Add(I("Any Character", "?"));
            items.Add(I("Character in Range", "[-]"));
            items.Add(I("Beginning of Word", "<"));
            items.Add(I("End of Word", ">"));
            items.Add(I("Expression", "()"));
            items.Add(I("Not", "[!]"));
            items.Add(I("Num Occurrences", "{,}"));
            items.Add(I("Previous 1 or More", "@"));
            items.Add(I("0 or More Characters", "*"));
            items.Add((null, null));
            items.Add(I("Tab Character", "^t"));
            items.Add(I("Caret Character", "^^"));
            items.Add(I("Paragraph Mark", "^13"));
            items.Add(I("Em Dash", "^+"));
            items.Add(I("En Dash", "^="));
            items.Add(I("Graphic", "^g"));
            items.Add(I("Manual Line Break", "^l"));
            items.Add(I("Manual Page Break", "^m"));
            items.Add(I("Nonbreaking Space", "^s"));
        }
        else
        {
            items.Add(I("Paragraph Mark", "^p"));
            items.Add(I("Tab Character", "^t"));
            items.Add(I("Any Character", "^?"));
            items.Add(I("Any Digit", "^#"));
            items.Add(I("Any Letter", "^$"));
            items.Add(I("Caret Character", "^^"));
            items.Add((null, null));
            items.Add(I("Em Dash", "^+"));
            items.Add(I("En Dash", "^="));
            items.Add(I("Endnote Mark", "^e"));
            items.Add(I("Footnote Mark", "^f"));
            items.Add(I("Graphic", "^g"));
            items.Add(I("Manual Line Break", "^l"));
            items.Add(I("Manual Page Break", "^m"));
            items.Add(I("Nonbreaking Hyphen", "^~"));
            items.Add(I("Nonbreaking Space", "^s"));
            items.Add(I("Optional Hyphen", "^-"));
            items.Add(I("White Space", "^w"));
        }
        var menu = new ContextMenu { PlacementTarget = _specialButton, Placement = PlacementMode.Bottom };
        foreach (var (header, action) in items)
        {
            if (header == null) { menu.Items.Add(new Separator()); continue; }
            var parts = header.Split('\t');
            var mi = new MenuItem { Header = parts[0], InputGestureText = parts[1] };
            mi.Click += (_, _) => action();
            menu.Items.Add(mi);
        }
        menu.IsOpen = true;
    }

    #endregion

    #region Find / Replace

    private RichTextBox Editor => _host.SearchTarget;

    private bool Prepare(out FindOptions o)
    {
        o = CurrentOptions();
        if (!o.IsValid) { SetStatus("Type something to find, or choose a format."); return false; }
        try { if (!string.IsNullOrEmpty(o.Text)) WordPattern.Build(o); }
        catch (PatternException ex) { SetStatus(ex.Message); return false; }
        Remember();
        return true;
    }

    private (int From, int To) Scope(DocSearch search)
    {
        if (!_scopeSelection || _scopeStart == null || _scopeEnd == null) return (0, -1);
        return (search.IndexOf(_scopeStart), search.IndexOf(_scopeEnd));
    }

    /// <summary>Find Next (forward: null = by the Search direction). Returns true when a match was selected.</summary>
    public bool FindNext(bool? forwardOverride = null)
    {
        if (!Prepare(out var o)) return false;
        var search = _host.SearchIndex();
        var forward = forwardOverride ?? o.Direction != FindDirection.Up;
        var sel = Editor.Selection;
        var (from, to) = Scope(search);
        var pos = search.IndexOf(forward ? sel.End : sel.Start);
        SearchHit hit;
        bool wrapped;
        try
        {
            hit = search.FindNext(o, pos, forward, wrap: false, out wrapped, from, to);
            if (hit == null)
            {
                var any = search.FindAll(o, from, to, 1).Count > 0;
                if (!any)
                {
                    SetStatus(NotFoundText + " Select More >> for search options.");
                    System.Media.SystemSounds.Beep.Play();
                    return false;
                }
                var ask = o.Direction != FindDirection.All && !_scopeSelection;
                if (ask && !App.TestMode && MessageBox.Show(this,
                        forward ? "Reached the end of the document. Continue searching from the beginning?"
                                : "Reached the beginning of the document. Continue searching from the end?",
                        "OpenPage", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                    return false;
                hit = search.FindNext(o, forward ? from : (to < 0 ? search.Text.Length : to), forward, wrap: true, out _, from, to);
                wrapped = true;
            }
        }
        catch (PatternException ex) { SetStatus(ex.Message); return false; }
        if (hit == null) return false;
        var range = search.RangeOf(hit);
        if (range == null) return false;
        _host.ShowMatch(range);
        SetStatus(wrapped ? (forward ? "We reached the end of the document and continued from the beginning." : "We reached the beginning of the document and continued from the end.") : "");
        return true;
    }

    /// <summary>True when the selection is exactly a match of the current options.</summary>
    private SearchHit SelectedHit(DocSearch search, FindOptions o)
    {
        var sel = Editor.Selection;
        if (sel.IsEmpty && string.IsNullOrEmpty(o.Text) == false) return null;
        var s = search.IndexOf(sel.Start);
        var e = search.IndexOf(sel.End);
        if (e <= s) return null;
        // Search a little around the selection so lookbehinds (whole word, <) see the context.
        var hits = search.FindAll(o, Math.Max(0, s - 64), Math.Min(search.Text.Length, e + 64));
        return hits.FirstOrDefault(h => h.Index == s && h.End == e);
    }

    /// <summary>Replace: replaces the selected match (if the selection is one), then finds the next.</summary>
    public bool ReplaceOne()
    {
        if (Editor.IsReadOnly) { SetStatus("This document is read-only."); return false; } // e.g. a protected document
        if (!Prepare(out var o)) return false;
        var search = _host.SearchIndex();
        SearchHit hit;
        try { hit = SelectedHit(search, o); }
        catch (PatternException ex) { SetStatus(ex.Message); return false; }
        if (hit != null)
        {
            string text;
            try
            {
                var formatOnly = string.IsNullOrEmpty(_replace.Text) && _replaceFormat is { IsEmpty: false };
                text = formatOnly ? null : WordPattern.ExpandReplacement(_replace.Text, hit.Match, o.UseWildcards);
            }
            catch (PatternException ex) { SetStatus(ex.Message); return false; }
            TextRange done;
            using (Editor.DeclareChangeBlock())
                done = search.Replace(hit, text, _replaceFormat is { IsEmpty: false } ? _replaceFormat : null, Tracking);
            if (done != null) Editor.Selection.Select(done.End, done.End);
            search = _host.SearchIndex();
        }
        var found = FindNext();
        if (!found && hit != null) SetStatus("We replaced the selection. There are no more matches.");
        return hit != null;
    }

    private ReplaceTracking Tracking => _host.ReplaceTracking;

    /// <summary>Replace All (one undo step). Returns the number of replacements.</summary>
    public int ReplaceAll()
    {
        if (Editor.IsReadOnly) { SetStatus("This document is read-only."); return 0; } // e.g. a protected document
        if (!Prepare(out var o)) return 0;
        var sel = Editor.Selection;
        TextPointer start = null, end = null;
        var inSelection = _scopeSelection && _scopeStart != null;
        if (inSelection) { start = _scopeStart; end = _scopeEnd; }
        else if (!sel.IsEmpty)
        {
            // A selection that isn't just a match limits Replace All to the selection (like Word).
            var search = _host.SearchIndex();
            SearchHit selectedHit = null;
            try { selectedHit = SelectedHit(search, o); } catch (PatternException) { }
            if (selectedHit == null && sel.Text.Length > 0)
            {
                start = sel.Start;
                end = sel.End;
                inSelection = true;
            }
        }
        int n;
        try
        {
            n = DocSearch.ReplaceAll(Editor, o, _replace.Text, _replaceFormat, Tracking, start, end);
        }
        catch (PatternException ex) { SetStatus(ex.Message); return 0; }
        var msg = n == 0 ? NotFoundText
            : $"Replaced {n} item{(n == 1 ? "" : "s")}{(inSelection ? " in the selection" : "")}.";
        SetStatus(msg);
        if (n > 0 && !App.TestMode) MessageBox.Show(this, msg, "OpenPage", MessageBoxButton.OK, MessageBoxImage.Information);
        if (_highlighting) RefreshHighlights(false);
        return n;
    }

    private void RefreshHighlights(bool report)
    {
        var o = CurrentOptions();
        if (!_highlighting || !o.IsValid) { _host.HighlightAll(null); return; }
        int count;
        try { count = _host.HighlightAll(o); }
        catch (PatternException ex) { SetStatus(ex.Message); return; }
        if (report || _status.Text.Length == 0 || _status.Text.Contains("highlighted") || _status.Text.StartsWith("Found "))
            SetStatus(count == 0 ? NotFoundText : $"Found {count} item{(count == 1 ? "" : "s")} (highlighted).");
    }

    /// <summary>Find In ▾: Main Document selects the first match and counts them; Current Selection limits the search.</summary>
    private void FindIn(bool selection)
    {
        if (!Prepare(out var o)) return;
        var sel = Editor.Selection;
        _scopeSelection = selection && !sel.IsEmpty;
        _scopeStart = _scopeSelection ? sel.Start.GetPositionAtOffset(0, LogicalDirection.Backward) : null;
        _scopeEnd = _scopeSelection ? sel.End.GetPositionAtOffset(0, LogicalDirection.Forward) : null;
        var search = _host.SearchIndex();
        var (from, to) = Scope(search);
        List<SearchHit> hits;
        try { hits = search.FindAll(o, from, to); }
        catch (PatternException ex) { SetStatus(ex.Message); return; }
        _highlighting = true;
        _host.HighlightAll(o);
        if (hits.Count > 0 && search.RangeOf(hits[0]) is TextRange first) _host.ShowMatch(first);
        SetStatus(hits.Count == 0 ? NotFoundText
            : $"Found {hits.Count} item{(hits.Count == 1 ? "" : "s")}{(_scopeSelection ? " in the selection" : "")}.");
    }

    #endregion

    #region Go To

    private (string Label, GoToTarget Target, string Prompt) GoToItem => GoToItems[Math.Max(0, _goToList.SelectedIndex)];

    private void GoToTargetChanged()
    {
        var item = GoToItem;
        _goToPrompt.Text = item.Prompt;
        var names = _host.GoToNames(item.Target);
        _goToValue.ItemsSource = names;
        _goToValue.Text = item.Target == GoToTarget.Comment ? "" : "";
        _goToValue.IsEditable = true;
        _goToStatus.Text = "";
        UpdateGoToButton();
    }

    private void UpdateGoToButton()
    {
        var empty = string.IsNullOrWhiteSpace(_goToValue.Text) || _goToValue.Text == "Any reviewer";
        var named = GoToItem.Target is GoToTarget.Bookmark or GoToTarget.Comment;
        _goToNext.Content = empty || (GoToItem.Target == GoToTarget.Comment) ? "Next" : "Go To";
        _goToPrev.IsEnabled = empty || GoToItem.Target == GoToTarget.Comment || (!named && (_goToValue.Text.StartsWith('+') || _goToValue.Text.StartsWith('-')));
        if (GoToItem.Target == GoToTarget.Bookmark) { _goToPrev.IsEnabled = false; _goToNext.Content = "Go To"; }
    }

    /// <summary>Go To (direction 0 = go to the typed item; ±1 = previous / next).</summary>
    public string GoTo(int direction)
    {
        var msg = _host.GoTo(GoToItem.Target, _goToValue.Text?.Trim() ?? "", direction);
        _goToStatus.Text = msg ?? "";
        return msg;
    }

    #endregion
}
