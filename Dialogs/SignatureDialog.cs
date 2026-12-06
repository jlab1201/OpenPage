using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OpenPage.Document;
using OpenPage.Services;

namespace OpenPage.Dialogs;

/*
 * Insert › Signature (Word view and the PDF tab, MainWindow.Signature.cs):
 *  - SignaturePad: draw with the mouse, a pen or a finger (mouse events; WPF promotes pen and touch to them, and the pad
 *    turns off press-and-hold and flicks so a stroke starts at once). Each stroke is smoothed automatically as it is drawn
 *    (Document/SignatureInk.cs) and shown as smooth curves with round ends.
 *  - SignatureDialog: the pad, pen colour (black / blue) and thickness, Undo stroke, Clear, an optional name. "Save and
 *    Insert" saves the signature right away (Services/SignatureStore.cs: a transparent PNG in OpenPage-data\signatures)
 *    and returns it for inserting.
 *  - SignatureImportDialog: "Import from image..." - pick a PNG / JPG / BMP / GIF / TIFF, preview it with the background
 *    removed (Document/SignatureImport.cs), name it and save it like a drawn one.
 *  - SignaturePickerDialog ("My Signatures"): the saved signatures as cards - click one to insert it, × deletes it after a
 *    confirmation, "New signature" opens the drawing dialog (the new one is inserted when saved).
 */
public sealed class SignaturePad : FrameworkElement
{
    private readonly List<List<Point>> _strokes = new();
    private List<Point> _current;
    private Color _color = Colors.Black;
    private double _thickness = 2.5;

    /// <summary>The strokes changed (drawn, undone, cleared).</summary>
    public event Action Changed;

    public SignaturePad()
    {
        Cursor = Cursors.Pen;
        Focusable = false;
        Stylus.SetIsPressAndHoldEnabled(this, false);
        Stylus.SetIsFlicksEnabled(this, false);
        Stylus.SetIsTapFeedbackEnabled(this, false);
    }

    /// <summary>The raw strokes (pad coordinates, DIPs).</summary>
    public IReadOnlyList<IReadOnlyList<Point>> Strokes => _strokes;

    public bool IsEmpty => _strokes.Count == 0;

    public Color InkColor { get => _color; set { _color = value; InvalidateVisual(); } }
    public double InkThickness { get => _thickness; set { _thickness = value; InvalidateVisual(); } }

    public void AddStroke(IEnumerable<Point> points)
    {
        var list = points.ToList();
        if (list.Count == 0) return;
        _strokes.Add(list);
        InvalidateVisual();
        Changed?.Invoke();
    }

    public void UndoStroke()
    {
        if (_strokes.Count == 0) return;
        _strokes.RemoveAt(_strokes.Count - 1);
        InvalidateVisual();
        Changed?.Invoke();
    }

    public void Clear()
    {
        _strokes.Clear();
        _current = null;
        InvalidateVisual();
        Changed?.Invoke();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        _current = new List<Point> { e.GetPosition(this) };
        _strokes.Add(_current);
        CaptureMouse();
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_current == null || !IsMouseCaptured) return;
        var p = e.GetPosition(this);
        if ((p - _current[^1]).Length >= 0.5) { _current.Add(p); InvalidateVisual(); }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_current == null) return;
        _current.Add(e.GetPosition(this));
        _current = null;
        ReleaseMouseCapture();
        InvalidateVisual();
        Changed?.Invoke();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_current == null) return;
        _current = null;
        Changed?.Invoke();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, w, h)); // paper (also takes the mouse everywhere)
        // signing line guide (not part of the signature)
        var guide = new Pen(new SolidColorBrush(Color.FromRgb(0xC8, 0xC8, 0xC8)), 1);
        double y = Math.Round(h * 0.72) + 0.5;
        dc.DrawLine(guide, new Point(28, y), new Point(w - 28, y));
        var tf = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        var x = new FormattedText("×", System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight, tf, 16, guide.Brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        dc.DrawText(x, new Point(10, y - x.Height + 2));
        if (_strokes.Count == 0)
        {
            var hint = new FormattedText("Sign here with your mouse, pen or finger", System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight, tf, 13,
                                         new SolidColorBrush(Color.FromRgb(0xA0, 0xA0, 0xA0)), VisualTreeHelper.GetDpi(this).PixelsPerDip);
            dc.DrawText(hint, new Point((w - hint.Width) / 2, y - hint.Height - 30));
            return;
        }
        var geometry = SignatureInk.ToGeometry(_strokes.Select(s => (IReadOnlyList<Point>)SignatureInk.Smooth(s)));
        dc.DrawGeometry(null, SignatureInk.MakePen(_color, _thickness), geometry);
    }
}

public sealed class SignatureDialog : Window
{
    public static readonly Color Blue = Color.FromRgb(0x1A, 0x3D, 0x9C);
    private readonly SignatureStore _store;
    private readonly SignaturePad _pad = new() { Width = 560, Height = 200 };
    private readonly TextBox _name = new() { Width = 260, Height = 26, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly Button _save, _undo, _clear;

    /// <summary>"Import from image...": picks a picture instead of drawing.</summary>
    public Button ImportButton { get; }

    /// <summary>The saved signature (after "Save and Insert").</summary>
    public SavedSignature Result { get; private set; }

    public SignaturePad Pad => _pad;

    public SignatureDialog(SignatureStore store)
    {
        _store = store;
        Title = "Draw Signature";
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 12;

        var root = new StackPanel { Margin = new Thickness(16, 12, 16, 14) };
        root.Children.Add(new TextBlock { Text = "Draw your signature below (the strokes are smoothed automatically), or import a picture of it.", Margin = new Thickness(0, 0, 0, 8) });
        root.Children.Add(new Border
        {
            Child = _pad,
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xB0, 0xB0, 0xB0)),
            CornerRadius = new CornerRadius(3),
            HorizontalAlignment = HorizontalAlignment.Left,
            ClipToBounds = true,
        });

        // pen colour and thickness, undo, clear
        var tools = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        tools.Children.Add(new TextBlock { Text = "Pen:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
        tools.Children.Add(ColorChoice("Black", Colors.Black, true));
        tools.Children.Add(ColorChoice("Blue", Blue, false));
        tools.Children.Add(new TextBlock { Text = "Thickness:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(18, 0, 6, 0) });
        foreach (var (label, value) in new[] { ("Fine", 1.6), ("Medium", 2.5), ("Bold", 3.8) })
        {
            var r = new RadioButton { Content = label, GroupName = "thickness", IsChecked = value == 2.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
            r.Checked += (_, _) => _pad.InkThickness = value;
            tools.Children.Add(r);
        }
        _undo = new Button { Content = "Undo Stroke", Padding = new Thickness(10, 2, 10, 2), Margin = new Thickness(14, 0, 0, 0), ToolTip = "Remove the last stroke (Ctrl+Z)" };
        _undo.Click += (_, _) => _pad.UndoStroke();
        _clear = new Button { Content = "Clear", Padding = new Thickness(10, 2, 10, 2), Margin = new Thickness(6, 0, 0, 0) };
        _clear.Click += (_, _) => _pad.Clear();
        tools.Children.Add(_undo);
        tools.Children.Add(_clear);
        ImportButton = new Button { Content = "Import from image…", Padding = new Thickness(10, 2, 10, 2), Margin = new Thickness(14, 0, 0, 0), ToolTip = "Use a picture of your signature (PNG, JPG, BMP, GIF or TIFF)" };
        ImportButton.Click += (_, _) =>
        {
            if (SignatureImportDialog.PickAndImport(this, _store) is SavedSignature s) { Result = s; DialogResult = true; }
        };
        tools.Children.Add(ImportButton);
        root.Children.Add(tools);

        var nameRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        nameRow.Children.Add(new TextBlock { Text = "Name (optional):", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
        nameRow.Children.Add(_name);
        root.Children.Add(nameRow);
        root.Children.Add(new TextBlock
        {
            Text = "The signature is saved on this PC (OpenPage-data\\signatures) so you can insert it again from My Signatures.",
            Opacity = 0.75, Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap, MaxWidth = 560,
        });

        _save = new Button { Content = "Save and Insert", IsDefault = true, Style = (Style)Application.Current.FindResource("DialogButton"), MinWidth = 110, IsEnabled = false };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Style = (Style)Application.Current.FindResource("DialogButton") };
        _save.Click += (_, _) => SaveAndClose();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        buttons.Children.Add(_save);
        buttons.Children.Add(cancel);
        root.Children.Add(buttons);
        Content = new Border { Child = root }.Bind(Border.BackgroundProperty, SystemColors.WindowBrushKey); // theme (Services/Theme.cs)

        _pad.Changed += UpdateButtons;
        UpdateButtons();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Z && Keyboard.Modifiers == ModifierKeys.Control && !_name.IsKeyboardFocusWithin) { _pad.UndoStroke(); e.Handled = true; }
        };
    }

    private RadioButton ColorChoice(string label, Color color, bool on)
    {
        var swatch = new Border { Width = 12, Height = 12, Background = new SolidColorBrush(color), CornerRadius = new CornerRadius(6), Margin = new Thickness(0, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center };
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        content.Children.Add(swatch);
        content.Children.Add(new TextBlock { Text = label });
        var r = new RadioButton { Content = content, GroupName = "color", IsChecked = on, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        r.Checked += (_, _) => _pad.InkColor = color;
        return r;
    }

    private void UpdateButtons()
    {
        _save.IsEnabled = _undo.IsEnabled = _clear.IsEnabled = !_pad.IsEmpty;
    }

    /// <summary>Saves the drawn signature (also used by the self-test); null when nothing is drawn.</summary>
    public SavedSignature Save()
    {
        if (_pad.IsEmpty) return null;
        var png = SignatureInk.RenderPng(_pad.Strokes, _pad.InkColor, _pad.InkThickness, out _);
        return Result = _store.Save(png, _name.Text);
    }

    public string SignatureName { get => _name.Text; set => _name.Text = value; }

    private void SaveAndClose()
    {
        try
        {
            if (Save() != null) DialogResult = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            MessageBox.Show(this, "The signature couldn't be saved.\n\n" + ex.Message, "OpenPage", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}

public sealed class SignaturePickerDialog : Window
{
    private readonly SignatureStore _store;
    private readonly WrapPanel _cards = new() { Width = 560 };

    /// <summary>"Import from image..." card.</summary>
    public Button ImportButton { get; private set; }

    /// <summary>How many saved signatures are shown as thumbnails.</summary>
    public int ThumbnailCount { get; private set; }

    /// <summary>The signature to insert.</summary>
    public SavedSignature Result { get; private set; }

    public SignaturePickerDialog(SignatureStore store)
    {
        _store = store;
        Title = "My Signatures";
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 12;
        var root = new StackPanel { Margin = new Thickness(16, 12, 16, 14) };
        root.Children.Add(new TextBlock { Text = "Click a signature to insert it.", Margin = new Thickness(0, 0, 0, 8) });
        root.Children.Add(new ScrollViewer { Content = _cards, MaxHeight = 420, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false });
        var close = new Button { Content = "Cancel", IsCancel = true, Style = (Style)Application.Current.FindResource("DialogButton"), HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        root.Children.Add(close);
        Content = new Border { Child = root }.Bind(Border.BackgroundProperty, SystemColors.WindowBrushKey);
        Refresh();
    }

    private void Refresh()
    {
        _cards.Children.Clear();
        ThumbnailCount = 0;
        _cards.Children.Add(Card(null));
        var label = new TextBlock { Text = "Import from image…", FontSize = 14, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Foreground = Theme.Brush("AccentBrush") };
        var stack = new StackPanel();
        stack.Children.Add(new Border { Width = 160, Height = 70, Child = label });
        stack.Children.Add(new TextBlock { Text = "PNG, JPG, BMP, GIF, TIFF", HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 0), Opacity = 0.75 });
        var import = new Button { Content = stack, Padding = new Thickness(6), Margin = new Thickness(4), Cursor = Cursors.Hand, ToolTip = "Use a picture of your signature" };
        import.Click += (_, _) =>
        {
            if (SignatureImportDialog.PickAndImport(this, _store) is SavedSignature s) { Result = s; DialogResult = true; }
        };
        ImportButton = import;
        _cards.Children.Add(import);
        foreach (var s in _store.List()) { _cards.Children.Add(Card(s)); ThumbnailCount++; }
    }

    /// <summary>A card: the signature on white with its name and a delete button; null = "New signature".</summary>
    private FrameworkElement Card(SavedSignature s)
    {
        FrameworkElement preview;
        if (s == null)
            preview = new TextBlock { Text = "+  New signature", FontSize = 14, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Foreground = Theme.Brush("AccentBrush") };
        else
        {
            BitmapSource bmp = null;
            try
            {
                var img = new BitmapImage();
                img.BeginInit();
                img.CacheOption = BitmapCacheOption.OnLoad; // the file isn't kept open (it can be deleted)
                img.StreamSource = new MemoryStream(File.ReadAllBytes(s.Path));
                img.EndInit();
                img.Freeze();
                bmp = img;
            }
            catch (Exception ex) when (ex is IOException or NotSupportedException or UnauthorizedAccessException) { }
            preview = new Image { Source = bmp, Stretch = Stretch.Uniform, Margin = new Thickness(8) };
        }
        var paper = new Border { Width = 160, Height = 70, Background = s == null ? Brushes.Transparent : Brushes.White, Child = preview, CornerRadius = new CornerRadius(3) };
        var stack = new StackPanel();
        stack.Children.Add(paper);
        stack.Children.Add(new TextBlock { Text = s?.DisplayName ?? "Draw one now", HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 160 });
        var pick = new Button { Content = stack, Padding = new Thickness(6), Margin = new Thickness(4), Cursor = Cursors.Hand, ToolTip = s == null ? "Draw a new signature" : "Insert this signature" };
        pick.Click += (_, _) =>
        {
            if (s != null) { Result = s; DialogResult = true; return; }
            var draw = new SignatureDialog(_store) { Owner = this };
            if (draw.ShowDialog() == true && draw.Result != null) { Result = draw.Result; DialogResult = true; }
        };
        if (s == null) return pick;
        var delete = new Button
        {
            Content = new TextBlock { Text = "", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 10 },
            Width = 22, Height = 22, Padding = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 8, 8, 0), ToolTip = "Delete this signature", Cursor = Cursors.Arrow,
        };
        delete.Click += (_, _) =>
        {
            var answer = MessageBox.Show(this, $"Delete the saved signature \"{s.DisplayName}\"?\n\nIts picture is removed from OpenPage-data\\signatures. Documents it was inserted in keep their copy.",
                                         "Delete Signature", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes) return;
            if (!_store.Delete(s)) MessageBox.Show(this, "The signature couldn't be deleted.", "OpenPage", MessageBoxButton.OK, MessageBoxImage.Warning);
            Refresh();
        };
        var grid = new Grid();
        grid.Children.Add(pick);
        grid.Children.Add(delete);
        return grid;
    }
}

/// <summary>Import from image: the picture with its background removed, as the signature will look (on a light grey checker so transparency shows).</summary>
public sealed class SignatureImportDialog : Window
{
    private readonly SignatureStore _store;
    private readonly CheckBox _remove = new() { Content = "Remove background", IsChecked = true, Margin = new Thickness(0, 10, 0, 0) };
    private readonly TextBox _name = new() { Width = 260, Height = 26, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly Image _preview = new() { Stretch = Stretch.Uniform, Margin = new Thickness(10) };
    private readonly Button _save;
    private SignatureImport.Decoded _decoded;
    private byte[] _png;

    public SavedSignature Result { get; private set; }

    /// <summary>The processed signature picture (PNG) shown in the preview.</summary>
    public byte[] PreviewPng => _png;

    public bool RemoveBackground { get => _remove.IsChecked == true; set { _remove.IsChecked = value; Rebuild(); } }

    public string SignatureName { get => _name.Text; set => _name.Text = value; }

    public SignatureImportDialog(SignatureStore store)
    {
        _store = store;
        Title = "Import Signature";
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 12;
        var root = new StackPanel { Margin = new Thickness(16, 12, 16, 14) };
        root.Children.Add(new TextBlock { Text = "Preview of your signature:", Margin = new Thickness(0, 0, 0, 8) });
        var checker = new DrawingBrush(new GeometryDrawing(new SolidColorBrush(Color.FromRgb(0xE6, 0xE6, 0xE6)), null,
            new GeometryGroup { Children = { new RectangleGeometry(new Rect(0, 0, 8, 8)), new RectangleGeometry(new Rect(8, 8, 8, 8)) } }))
        { TileMode = TileMode.Tile, Viewport = new Rect(0, 0, 16, 16), ViewportUnits = BrushMappingMode.Absolute, Viewbox = new Rect(0, 0, 16, 16), ViewboxUnits = BrushMappingMode.Absolute };
        var paper = new Border { Width = 480, Height = 200, Background = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(0xB0, 0xB0, 0xB0)), BorderThickness = new Thickness(1), HorizontalAlignment = HorizontalAlignment.Left, Child = new Border { Background = checker, Child = _preview } };
        root.Children.Add(paper);
        root.Children.Add(_remove);
        var nameRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        nameRow.Children.Add(new TextBlock { Text = "Name (optional):", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
        nameRow.Children.Add(_name);
        root.Children.Add(nameRow);
        _save = new Button { Content = "Save and Insert", IsDefault = true, Style = (Style)Application.Current.FindResource("DialogButton"), MinWidth = 110, IsEnabled = false };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Style = (Style)Application.Current.FindResource("DialogButton") };
        _save.Click += (_, _) => SaveAndClose();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        buttons.Children.Add(_save);
        buttons.Children.Add(cancel);
        root.Children.Add(buttons);
        Content = new Border { Child = root }.Bind(Border.BackgroundProperty, SystemColors.WindowBrushKey);
        _remove.Click += (_, _) => Rebuild();
    }

    /// <summary>Loads the picture file; throws SignatureImageException (friendly message) when it can't be used.</summary>
    public void LoadFile(string path)
    {
        byte[] bytes;
        try
        {
            if (new FileInfo(path).Length > SignatureImport.MaxFileBytes) throw new SignatureImageException(SignatureImport.TooBigMessage);
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new SignatureImageException(SignatureImport.UnreadableMessage, ex); }
        _decoded = SignatureImport.Decode(bytes);
        Rebuild(throwOnError: true);
        if (string.IsNullOrWhiteSpace(_name.Text)) _name.Text = Path.GetFileNameWithoutExtension(path);
    }

    private void Rebuild(bool throwOnError = false)
    {
        if (_decoded == null) return;
        try
        {
            _png = SignatureImport.Render(_decoded, RemoveBackground, out _, out _);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = new MemoryStream(_png);
            bmp.EndInit();
            bmp.Freeze();
            _preview.Source = bmp;
            _save.IsEnabled = true;
        }
        catch (SignatureImageException ex)
        {
            _png = null; _preview.Source = null; _save.IsEnabled = false;
            if (throwOnError) throw;
            MessageBox.Show(this, ex.Message, "OpenPage", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    /// <summary>Saves the previewed signature (also used by the self-test); null when there is none.</summary>
    public SavedSignature Save() => _png == null ? null : Result = _store.Save(_png, _name.Text);

    private void SaveAndClose()
    {
        try { if (Save() != null) DialogResult = true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            MessageBox.Show(this, "The signature couldn't be saved.\n\n" + ex.Message, "OpenPage", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>File picker, then this dialog; returns the saved signature, or null when cancelled or the picture was refused (a message says why).</summary>
    public static SavedSignature PickAndImport(Window owner, SignatureStore store)
    {
        var pick = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Import Signature from Image",
            Filter = "Pictures (*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff)|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff|All files (*.*)|*.*",
        };
        if (pick.ShowDialog(owner) != true) return null;
        var dlg = new SignatureImportDialog(store) { Owner = owner };
        try { dlg.LoadFile(pick.FileName); }
        catch (SignatureImageException ex)
        {
            MessageBox.Show(owner, ex.Message, "Import Signature", MessageBoxButton.OK, MessageBoxImage.Information);
            return null;
        }
        return dlg.ShowDialog() == true ? dlg.Result : null;
    }
}
