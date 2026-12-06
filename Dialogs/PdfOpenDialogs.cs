using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using OpenPage.Services;

namespace OpenPage.Dialogs;

/// <summary>How a PDF opens (AppSettings.PdfOpenMode; File › Open of a .pdf, MainWindow.Pdf.cs).</summary>
public enum PdfOpenMode
{
    /// <summary>Edit as PDF: the file stays a PDF; graphics intact, recognisable text editable (MainWindow.PdfEdit.cs).</summary>
    Edit,
    /// <summary>Convert to an editable Word document (PDF Reflow, Document/PdfReader.cs).</summary>
    Convert,
}

/// <summary>
/// The choice shown when a PDF is opened: Edit as PDF (keep layout, the default) or Convert to Word document (with Word's
/// conversion notice, and "Leave out watermarks"), and "Remember my choice" (AppSettings.PdfOpenMode; File › Options › General resets it).
/// </summary>
public class PdfOpenChoiceDialog : Window
{
    private readonly RadioButton _edit, _convert;
    private readonly CheckBox _remember = new() { Content = "_Remember my choice", VerticalAlignment = VerticalAlignment.Center };
    private readonly CheckBox _watermarks = new()
    {
        Content = new AccessText { Text = "_Leave out watermarks", TextWrapping = TextWrapping.Wrap },
        IsChecked = false, // off by default (AppSettings.PdfConvertRemoveWatermarks): watermarks are never left out unless asked
        VerticalAlignment = VerticalAlignment.Center,
    };

    public PdfOpenMode Choice
    {
        get => _convert.IsChecked == true ? PdfOpenMode.Convert : PdfOpenMode.Edit;
        set { _edit.IsChecked = value == PdfOpenMode.Edit; _convert.IsChecked = value == PdfOpenMode.Convert; }
    }

    /// <summary>Convert: leave out the watermarks found with high confidence (AppSettings.PdfConvertRemoveWatermarks).</summary>
    public bool RemoveWatermarks
    {
        get => _watermarks.IsChecked == true;
        set => _watermarks.IsChecked = value;
    }

    public bool RememberChoice
    {
        get => _remember.IsChecked == true;
        set => _remember.IsChecked = value;
    }

    public PdfOpenChoiceDialog(string fileName = null)
    {
        Title = "Open PDF";
        Width = 400;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        FontFamily = new FontFamily("Segoe UI");
        this.Bind(BackgroundProperty, "DialogBackground");
        this.Bind(ForegroundProperty, "TextBrush");

        _edit = Option("Edit as PDF (keep layout)",
            "The file stays a PDF. Pictures, lines and graphics stay exactly as they are; you can edit, move and add text " +
            "that OpenPage recognises. Saving updates the PDF.");
        _convert = Option("Convert to editable document",
            "OpenPage rebuilds the text as a normal document you can reflow and edit, and save as .docx. Pages full of " +
            "graphics or complex layouts may come out looking different from the PDF. The PDF itself isn't changed.");
        _edit.IsChecked = true;

        var ok = new Button { Content = "OK", IsDefault = true, Style = (Style)Application.Current.FindResource("DialogButton") };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Style = (Style)Application.Current.FindResource("DialogButton") };
        ok.Click += (_, _) => DialogResult = true;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);

        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(new TextBlock
        {
            Text = fileName == null ? "How do you want to open this PDF?" : $"How do you want to open \"{fileName}\"?",
            FontSize = 14,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10),
        });
        root.Children.Add(_edit);
        root.Children.Add(_convert);
        _watermarks.SetResourceReference(ForegroundProperty, "TextBrush");
        var wmRow = HelpRow(_watermarks, "Leave out watermarks",
            "Leave out watermarks that OpenPage detects (such as CONFIDENTIAL, DRAFT or a faint logo on every page). " +
            "Only the items that are clearly watermarks are left out. Edit as PDF has PDF › Remove Watermark to choose them yourself.");
        wmRow.Margin = new Thickness(26, 0, 0, 0);
        root.Children.Add(wmRow);
        var wmNotice = new TextBlock
        {
            Text = "Only remove watermarks from documents you own or have permission to modify.",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 11.5,
            Opacity = 0.8,
            Margin = new Thickness(26, 2, 0, 4),
        };
        wmNotice.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        root.Children.Add(wmNotice);
        void Sync() => _watermarks.IsEnabled = _convert.IsChecked == true;
        _edit.Checked += (_, _) => Sync();
        _convert.Checked += (_, _) => Sync();
        Sync();
        var rememberRow = HelpRow(_remember, "Remember my choice",
            "You can change this later in File › Options › General. In a PDF, PDF › Convert switches at any time.");
        rememberRow.Margin = new Thickness(0, 14, 0, 0);
        root.Children.Add(rememberRow);
        root.Children.Add(buttons);
        Content = root;
        Loaded += (_, _) => (_edit.IsChecked == true ? _edit : _convert).Focus();
    }

    private static RadioButton Option(string title, string description)
    {
        var panel = HelpRow(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, FontSize = 13, VerticalAlignment = VerticalAlignment.Center }, title, description);
        panel.Margin = new Thickness(4, 0, 0, 0);
        var radio = new RadioButton { Content = panel, GroupName = "PdfOpenMode", Margin = new Thickness(0, 6, 0, 6), VerticalContentAlignment = VerticalAlignment.Center };
        radio.SetResourceReference(ForegroundProperty, "TextBrush");
        return radio;
    }

    /// <summary>A control followed by its round "?" helper.</summary>
    private static StackPanel HelpRow(FrameworkElement control, string name, string text)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(control);
        row.Children.Add(HelpMark.Create(name, text));
        return row;
    }
}

/// <summary>
/// A small round "?" helper (same look as the one in the Remove Watermark list): its text shows as a tooltip on hover and on
/// keyboard focus, and a click (or Enter / Space) opens it as a small popup that closes when anything else is clicked.
/// </summary>
public static class HelpMark
{
    /// <summary>The popup opened by the last click (the --dialogshot capture renders it).</summary>
    public static ToolTip LastPopup { get; private set; }

    public static Button Create(string name, string text)
    {
        var tip = new ToolTip { Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 340 } };
        var ring = new FrameworkElementFactory(typeof(Border));
        ring.Name = "ring";
        ring.SetValue(FrameworkElement.WidthProperty, 16.0);
        ring.SetValue(FrameworkElement.HeightProperty, 16.0);
        ring.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
        ring.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        ring.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        ring.SetResourceReference(Border.BorderBrushProperty, "TextBrush");
        ring.SetValue(UIElement.OpacityProperty, 0.6);
        var mark = new FrameworkElementFactory(typeof(TextBlock));
        mark.SetValue(TextBlock.TextProperty, "?");
        mark.SetValue(TextBlock.FontSizeProperty, 10.5);
        mark.SetValue(TextBlock.FontWeightProperty, FontWeights.Bold);
        mark.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        mark.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        mark.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        ring.AppendChild(mark);
        var template = new ControlTemplate(typeof(Button)) { VisualTree = ring };
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(UIElement.OpacityProperty, 1.0, "ring"));
        hover.Setters.Add(new Setter(Border.BackgroundProperty, new SolidColorBrush(Color.FromArgb(0x28, 0x80, 0x80, 0x80)), "ring"));
        var focus = new Trigger { Property = UIElement.IsKeyboardFocusedProperty, Value = true };
        focus.Setters.Add(new Setter(UIElement.OpacityProperty, 1.0, "ring"));
        focus.Setters.Add(new Setter(Border.BorderThicknessProperty, new Thickness(2), "ring"));
        template.Triggers.Add(hover);
        template.Triggers.Add(focus);

        var b = new Button
        {
            Width = 18, Height = 18, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
            Cursor = System.Windows.Input.Cursors.Help, Template = template, ToolTip = tip, Focusable = true,
        };
        AutomationProperties.SetName(b, "More about: " + name);
        AutomationProperties.SetHelpText(b, text);
        System.Windows.Controls.ToolTipService.SetInitialShowDelay(b, 150);
        System.Windows.Controls.ToolTipService.SetShowDuration(b, 60000);
        b.GotKeyboardFocus += (_, _) => tip.IsOpen = true;     // the tooltip also shows on keyboard focus
        b.LostKeyboardFocus += (_, _) => tip.IsOpen = false;
        b.Click += (_, e) =>
        {
            e.Handled = true;
            tip.IsOpen = false;
            LastPopup = new ToolTip { Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 340 }, PlacementTarget = b, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom, StaysOpen = false, IsOpen = true };
        };
        return b;
    }
}

/// <summary>Password prompt for an encrypted PDF or .docx, or a PDF's owner password (same layout as InputDialog, with a
/// PasswordBox). prompt / title replace the PDF open wording.</summary>
public class PdfPasswordDialog : Window
{
    private readonly PasswordBox _box = new() { Height = 26, VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 6, 0, 0) };

    public string Password => _box.Password;

    public PdfPasswordDialog(string fileName, bool retry, string prompt = null, string title = null)
    {
        Title = title ?? "Password";
        Width = 360;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        FontFamily = new FontFamily("Segoe UI");

        var ok = new Button { Content = "OK", IsDefault = true, Style = (Style)Application.Current.FindResource("DialogButton") };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Style = (Style)Application.Current.FindResource("DialogButton") };
        ok.Click += (_, _) => DialogResult = true;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);

        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(new TextBlock
        {
            Text = (retry ? "The password is incorrect. Try again.\n\n" : "") + (prompt ?? $"\"{fileName}\" is protected. Enter the password to open it:"),
            TextWrapping = TextWrapping.Wrap,
        });
        root.Children.Add(_box);
        root.Children.Add(buttons);
        Content = root;
        Loaded += (_, _) => _box.Focus();
    }
}
