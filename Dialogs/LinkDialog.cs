using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

using OpenPage.Services;

namespace OpenPage.Dialogs;

/// <summary>"Insert Hyperlink" dialog: text to display plus address.</summary>
public class LinkDialog : Window
{
    private readonly TextBox _text = new() { Height = 26, VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4, 0, 12) };
    private readonly TextBox _address = new() { Height = 26, VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4, 0, 6) };
    private readonly TextBlock _error = new() { Foreground = Theme.Brush("ErrorTextBrush"), Height = 18 };

    public string DisplayText { get; private set; }
    public Uri Uri { get; private set; }

    public LinkDialog(string selectedText, string existingAddress)
    {
        Title = "Insert Link";
        Width = 440;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        FontFamily = new FontFamily("Segoe UI");

        _text.Text = selectedText?.Trim() ?? "";
        _text.IsEnabled = existingAddress == null;
        _address.Text = existingAddress ?? "https://";

        var ok = new Button { Content = "OK", IsDefault = true, Style = (Style)Application.Current.FindResource("DialogButton") };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Style = (Style)Application.Current.FindResource("DialogButton") };
        ok.Click += (_, _) => Accept();

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);

        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(new TextBlock { Text = "Text to display:" });
        root.Children.Add(_text);
        root.Children.Add(new TextBlock { Text = "Address (web page or email):" });
        root.Children.Add(_address);
        root.Children.Add(_error);
        root.Children.Add(buttons);
        Content = root;

        Loaded += (_, _) =>
        {
            var focus = _text.IsEnabled && _text.Text.Length == 0 ? _text : _address;
            focus.Focus();
            focus.SelectAll();
        };
    }

    private void Accept()
    {
        var address = _address.Text.Trim();
        if (address.Contains('@') && !address.Contains("://") && !address.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
            address = "mailto:" + address;
        else if (!address.Contains("://") && !address.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
            address = "https://" + address;

        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || address is "https://" or "http://")
        {
            _error.Text = "Please enter a valid web address.";
            return;
        }
        Uri = uri;
        DisplayText = string.IsNullOrWhiteSpace(_text.Text) ? address : _text.Text;
        DialogResult = true;
    }
}
