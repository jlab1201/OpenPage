using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

using OpenPage.Services;

namespace OpenPage.Dialogs;

/// <summary>A spelling issue shown by the Spelling pane.</summary>
public sealed class ProofingIssueView
{
    public bool RepeatedWord { get; init; }
    public string Word { get; init; }
    public string Before { get; init; }
    public string After { get; init; }
    public IReadOnlyList<string> Suggestions { get; init; } = Array.Empty<string>();
}

/// <summary>
/// Word's Spelling task pane (Review › Spelling &amp; Grammar, F7), docked to the right of the pages:
/// Not in Dictionary / Repeated Word, Ignore Once, Ignore All, Add, suggestions, Change, Change All, Delete.
/// The checking itself is done by MainWindow.Proofing.cs (WPF's spell checker + repeated words).
/// </summary>
public class SpellingPane : Border
{
    private readonly TextBlock _caption = new() { FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) };
    private readonly TextBlock _context = new() { TextWrapping = TextWrapping.Wrap, FontSize = 13, Margin = new Thickness(0, 0, 0, 10) };
    private readonly ListBox _suggestions = new ListBox { Height = 150, Margin = new Thickness(0, 4, 0, 8), }.Bind(Control.BorderBrushProperty, "InputBorder");
    private readonly Button _ignoreOnce = PaneButton("Ignore Once"), _ignoreAll = PaneButton("Ignore All"), _add = PaneButton("Add"),
        _change = PaneButton("Change"), _changeAll = PaneButton("Change All"), _delete = PaneButton("Delete"), _done = PaneButton("OK");
    private readonly TextBlock _suggestLabel = new() { Text = "Suggestions", Foreground = Theme.Brush("SubtleTextBrush"), Margin = new Thickness(0, 6, 0, 0) };
    private readonly TextBlock _language = new() { Foreground = Theme.Brush("SubtleTextBrush"), Margin = new Thickness(0, 12, 0, 0) };
    private readonly StackPanel _issuePanel = new();
    private readonly StackPanel _donePanel = new() { Visibility = Visibility.Collapsed };
    private readonly TextBlock _doneText = new() { TextWrapping = TextWrapping.Wrap, FontSize = 13, Margin = new Thickness(0, 4, 0, 12) };
    private readonly StackPanel _row1 = new() { Orientation = Orientation.Horizontal };
    private readonly StackPanel _row2 = new() { Orientation = Orientation.Horizontal };

    public event Action IgnoreOnce, IgnoreAll, AddToDictionary, DeleteRepeated, CloseRequested;
    public event Action<string> Change, ChangeAll;

    public ProofingIssueView Issue { get; private set; }

    public string SelectedSuggestion => _suggestions.SelectedItem as string;

    private static Button PaneButton(string text) => new() { Content = text, MinWidth = 80, Height = 26, Margin = new Thickness(0, 0, 6, 6), Padding = new Thickness(8, 0, 8, 0) };

    public SpellingPane()
    {
        Width = 300;
        this.Bind(BackgroundProperty, "PaneBackground");
        var root = new DockPanel { Margin = new Thickness(14, 10, 10, 10) };
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        var close = new Button
        {
            Content = new TextBlock { Text = "\uE8BB", FontFamily = (FontFamily)Application.Current.FindResource("IconFont"), FontSize = 10 },
            Style = (Style)Application.Current.FindResource("RibbonSmall"), ToolTip = "Close",
        };
        close.Click += (_, _) => CloseRequested?.Invoke();
        DockPanel.SetDock(close, Dock.Right);
        header.Children.Add(close);
        header.Children.Add(new TextBlock { Text = "Spelling", FontSize = 18 }.Bind(TextBlock.ForegroundProperty, "TextBrush"));
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        DockPanel.SetDock(_language, Dock.Bottom);
        root.Children.Add(_language);

        _row1.Children.Add(_ignoreOnce);
        _row1.Children.Add(_ignoreAll);
        _row1.Children.Add(_add);
        _row1.Children.Add(_delete);
        _row2.Children.Add(_change);
        _row2.Children.Add(_changeAll);
        _issuePanel.Children.Add(_caption);
        _issuePanel.Children.Add(_context);
        _issuePanel.Children.Add(_row1);
        _issuePanel.Children.Add(_suggestLabel);
        _issuePanel.Children.Add(_suggestions);
        _issuePanel.Children.Add(_row2);
        _donePanel.Children.Add(_doneText);
        _donePanel.Children.Add(_done);
        var stack = new StackPanel();
        stack.Children.Add(_issuePanel);
        stack.Children.Add(_donePanel);
        root.Children.Add(stack);
        Child = root;

        _ignoreOnce.Click += (_, _) => IgnoreOnce?.Invoke();
        _ignoreAll.Click += (_, _) => IgnoreAll?.Invoke();
        _add.Click += (_, _) => AddToDictionary?.Invoke();
        _delete.Click += (_, _) => DeleteRepeated?.Invoke();
        _change.Click += (_, _) => { if (SelectedSuggestion is string s) Change?.Invoke(s); };
        _changeAll.Click += (_, _) => { if (SelectedSuggestion is string s) ChangeAll?.Invoke(s); };
        _done.Click += (_, _) => CloseRequested?.Invoke();
        _suggestions.MouseDoubleClick += (_, _) => { if (SelectedSuggestion is string s) Change?.Invoke(s); };
        _suggestions.SelectionChanged += (_, _) => _change.IsEnabled = _changeAll.IsEnabled = SelectedSuggestion != null;
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { CloseRequested?.Invoke(); e.Handled = true; } };
    }

    public string LanguageName { set => _language.Text = value; }

    /// <summary>Shows an issue (null = the check is complete).</summary>
    public void Show(ProofingIssueView issue, string doneMessage = null)
    {
        Issue = issue;
        _issuePanel.Visibility = issue == null ? Visibility.Collapsed : Visibility.Visible;
        _donePanel.Visibility = issue == null ? Visibility.Visible : Visibility.Collapsed;
        if (issue == null)
        {
            _doneText.Text = doneMessage ?? "The spelling check is complete. You're good to go.";
            return;
        }
        _caption.Text = issue.RepeatedWord ? "Repeated Word" : "Not in Dictionary";
        _caption.Foreground = Theme.Brush(issue.RepeatedWord ? "AccentBrush" : "ErrorTextBrush");
        _context.Inlines.Clear();
        _context.Inlines.Add(new Run(issue.Before ?? ""));
        _context.Inlines.Add(new Run(issue.Word)
        {
            FontWeight = FontWeights.SemiBold,
            Foreground = Theme.Brush("ErrorTextBrush"),
            TextDecorations = issue.RepeatedWord ? null : new TextDecorationCollection { new TextDecoration(TextDecorationLocation.Underline, new Pen(Brushes.Red, 1) { DashStyle = DashStyles.Dot }, 2, TextDecorationUnit.Pixel, TextDecorationUnit.Pixel) },
        });
        _context.Inlines.Add(new Run(issue.After ?? ""));
        var repeated = issue.RepeatedWord;
        _ignoreAll.Visibility = _add.Visibility = repeated ? Visibility.Collapsed : Visibility.Visible;
        _ignoreOnce.Content = repeated ? "Ignore" : "Ignore Once";
        _delete.Visibility = repeated ? Visibility.Visible : Visibility.Collapsed;
        _suggestLabel.Visibility = _suggestions.Visibility = _row2.Visibility = repeated ? Visibility.Collapsed : Visibility.Visible;
        _suggestions.Items.Clear();
        foreach (var s in issue.Suggestions) _suggestions.Items.Add(s);
        if (issue.Suggestions.Count == 0) _suggestions.Items.Add(new ListBoxItem { Content = "(No suggestions)", IsEnabled = false, Foreground = Theme.Brush("SubtleTextBrush") });
        _suggestions.SelectedIndex = issue.Suggestions.Count > 0 ? 0 : -1;
        _change.IsEnabled = _changeAll.IsEnabled = issue.Suggestions.Count > 0;
    }

    public void SelectSuggestion(string s) => _suggestions.SelectedItem = s;

    /// <summary>Clicks a button by its caption (self-test): "Ignore Once", "Ignore All", "Add", "Change", "Change All", "Delete".</summary>
    public void Click(string caption)
    {
        var button = new[] { _ignoreOnce, _ignoreAll, _add, _change, _changeAll, _delete, _done }.FirstOrDefault(b => b.Content as string == caption || (caption == "Ignore Once" && b == _ignoreOnce));
        button?.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
    }

    public string Caption => _caption.Text;

    public void FocusDefault() => Dispatcher.BeginInvoke(new Action(() => { if (_change.IsEnabled && _change.IsVisible) _change.Focus(); else if (_ignoreOnce.IsVisible) _ignoreOnce.Focus(); else _done.Focus(); }));
}
