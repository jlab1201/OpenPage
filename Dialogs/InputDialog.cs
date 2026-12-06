using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace OpenPage.Dialogs;

/// <summary>Small single-value prompt (e.g. Go To page).</summary>
public class InputDialog : Window
{
    private readonly TextBox _box = new() { Height = 26, VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 6, 0, 0) };

    public string Value => _box.Text.Trim();

    public InputDialog(string title, string prompt, string initial)
    {
        Title = title;
        Width = 340;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        FontFamily = new FontFamily("Segoe UI");
        _box.Text = initial;

        var ok = new Button { Content = "OK", IsDefault = true, Style = (Style)Application.Current.FindResource("DialogButton") };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Style = (Style)Application.Current.FindResource("DialogButton") };
        ok.Click += (_, _) => DialogResult = true;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);

        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(new TextBlock { Text = prompt });
        root.Children.Add(_box);
        root.Children.Add(buttons);
        Content = root;
        Loaded += (_, _) => { _box.Focus(); _box.SelectAll(); };
    }
}
