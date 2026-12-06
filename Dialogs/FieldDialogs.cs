using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using OpenPage.Document;

using OpenPage.Services;

namespace OpenPage.Dialogs;

/// <summary>Shared look of the field dialogs (Segoe UI, OK/Cancel row, labeled rows).</summary>
public abstract class FieldDialogBase : Window
{
    protected FieldDialogBase(string title, double width)
    {
        Title = title;
        Width = width;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        FontFamily = new FontFamily("Segoe UI");
    }

    protected static Style ButtonStyle => Application.Current?.TryFindResource("DialogButton") as Style;

    protected static TextBlock Label(string text, double top = 8) => new() { Text = text, Margin = new Thickness(0, top, 0, 3) };

    protected static TextBlock Heading(string text) => new() { Text = text, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 4) };

    protected StackPanel Buttons(string okText = "OK", Action ok = null)
    {
        var okButton = new Button { Content = okText, IsDefault = true, Style = ButtonStyle, MinWidth = 76 };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Style = ButtonStyle, MinWidth = 76 };
        okButton.Click += (_, _) => { if (ok != null) ok(); else DialogResult = true; };
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        row.Children.Add(okButton);
        row.Children.Add(cancel);
        return row;
    }

    protected static ComboBox Combo(IEnumerable<string> items, int selected = 0)
    {
        var c = new ComboBox { Height = 26, VerticalContentAlignment = VerticalAlignment.Center };
        foreach (var i in items) c.Items.Add(i);
        if (c.Items.Count > 0) c.SelectedIndex = Math.Clamp(selected, 0, c.Items.Count - 1);
        return c;
    }

    protected static TextBox Box(string text = "") => new() { Text = text, Height = 26, VerticalContentAlignment = VerticalAlignment.Center };
}

/// <summary>Insert › Quick Parts › Field...: the supported fields with their format options, or any field code.</summary>
public sealed class FieldDialog : FieldDialogBase
{
    public static readonly (string Name, string Category, string Help)[] Fields =
    {
        ("Author", "Document Information", "The author of the document (document properties)"),
        ("CreateDate", "Date and Time", "The date the document was created"),
        ("Date", "Date and Time", "Today's date"),
        ("FileName", "Document Information", "The document's file name"),
        ("NumPages", "Document Information", "The number of pages in the document"),
        ("Page", "Numbering", "The number of the current page"),
        ("PageRef", "Links and References", "The page number of a bookmark"),
        ("PrintDate", "Date and Time", "The date the document was last printed"),
        ("Ref", "Links and References", "The text of a bookmark"),
        ("SaveDate", "Date and Time", "The date the document was last saved"),
        ("SectionPages", "Numbering", "The number of pages in the section"),
        ("Seq", "Numbering", "Sequence numbering (captions)"),
        ("Time", "Date and Time", "The current time"),
        ("Title", "Document Information", "The document's title (document properties)"),
    };

    public static readonly string[] DatePictures =
    {
        "M/d/yyyy", "dddd, MMMM d, yyyy", "MMMM d, yyyy", "M/d/yy", "yyyy-MM-dd", "d-MMM-yy", "M.d.yyyy", "MMM. d, yy",
        "d MMMM yyyy", "MMMM yy", "MMM-yy", "M/d/yyyy h:mm AM/PM", "M/d/yyyy h:mm:ss AM/PM", "h:mm AM/PM", "h:mm:ss AM/PM", "HH:mm", "HH:mm:ss",
    };

    public static readonly (string Label, string Switch)[] NumberFormats =
    {
        ("1, 2, 3, ...", null), ("a, b, c, ...", "alphabetic"), ("A, B, C, ...", "ALPHABETIC"), ("i, ii, iii, ...", "roman"), ("I, II, III, ...", "ROMAN"),
    };

    private readonly ListBox _list = new() { Height = 240 };
    private readonly StackPanel _options = new();
    private readonly TextBox _code = new() { Height = 26, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly CheckBox _merge = new() { Content = "Preserve formatting during updates", IsChecked = true, Margin = new Thickness(0, 8, 0, 0) };
    private readonly TextBlock _help = new() { Foreground = Theme.Brush("SubtleTextBrush"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
    private readonly IReadOnlyList<string> _bookmarks;
    private Func<string> _build = () => "";
    private bool _building;

    /// <summary>The field instruction to insert (e.g. "DATE \@ "M/d/yyyy" \* MERGEFORMAT").</summary>
    public string Instruction { get; private set; }

    public FieldDialog(IReadOnlyList<string> bookmarks, string current = null) : base(current == null ? "Field" : "Edit Field", 620)
    {
        _bookmarks = bookmarks ?? Array.Empty<string>();
        foreach (var f in Fields) _list.Items.Add(f.Name);
        _list.SelectionChanged += (_, _) => ShowOptions();
        _code.TextChanged += (_, _) => { if (!_building) _build = () => _code.Text; };
        _merge.Checked += (_, _) => Rebuild();
        _merge.Unchecked += (_, _) => Rebuild();

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(200) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        var left = new StackPanel();
        left.Children.Add(Label("Field names:", 0));
        left.Children.Add(_list);
        left.Children.Add(_help);
        grid.Children.Add(left);
        var right = new StackPanel();
        Grid.SetColumn(right, 2);
        right.Children.Add(Label("Field properties", 0));
        right.Children.Add(_options);
        right.Children.Add(_merge);
        grid.Children.Add(right);

        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(grid);
        root.Children.Add(Label("Field codes:", 12));
        root.Children.Add(_code);
        root.Children.Add(Buttons("OK", Accept));
        Content = root;

        if (current != null)
        {
            var name = FieldCode.Parse(current).Name;
            var index = Array.FindIndex(Fields, f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            _list.SelectedIndex = index >= 0 ? index : 2;
            _building = true;
            _code.Text = current.Trim();
            _building = false;
            _build = () => _code.Text;
        }
        else _list.SelectedIndex = Array.FindIndex(Fields, f => f.Name == "Date");
    }

    /// <summary>Selects a field and its options without showing the dialog (tests).</summary>
    public string Build(string field, string option = null)
    {
        _list.SelectedIndex = Array.FindIndex(Fields, f => f.Name.Equals(field, StringComparison.OrdinalIgnoreCase));
        if (option != null && _options.Children.OfType<FrameworkElement>().FirstOrDefault(c => c is ComboBox or TextBox) is FrameworkElement input)
        {
            if (input is ComboBox cb) cb.SelectedItem = cb.Items.Cast<object>().FirstOrDefault(i => i.ToString() == option) ?? cb.SelectedItem;
            else if (input is TextBox tb) tb.Text = option;
        }
        Rebuild();
        return _code.Text;
    }

    private void ShowOptions()
    {
        if (_list.SelectedIndex < 0) return;
        var f = Fields[_list.SelectedIndex];
        _help.Text = f.Help;
        _options.Children.Clear();
        var name = f.Name.ToUpperInvariant();
        switch (name)
        {
            case "DATE" or "TIME" or "CREATEDATE" or "SAVEDATE" or "PRINTDATE":
            {
                _options.Children.Add(Label("Date formats:", 0));
                var now = DateTime.Now;
                var pictures = name == "TIME" ? DatePictures.Where(p => p.Contains('h') || p.Contains('H')).ToArray() : DatePictures;
                var list = new ListBox { Height = 180 };
                foreach (var p in pictures) list.Items.Add(new ListBoxItem { Content = FieldOps.FormatDate(now, p), Tag = p });
                list.SelectedIndex = 0;
                list.SelectionChanged += (_, _) => Rebuild();
                _options.Children.Add(list);
                _build = () => $"{name} \\@ \"{(list.SelectedItem as ListBoxItem)?.Tag}\"";
                break;
            }
            case "PAGE" or "NUMPAGES" or "SECTIONPAGES":
            {
                _options.Children.Add(Label("Format:", 0));
                var formats = Combo(NumberFormats.Select(n => n.Label));
                formats.SelectionChanged += (_, _) => Rebuild();
                _options.Children.Add(formats);
                _build = () => name + (NumberFormats[Math.Max(0, formats.SelectedIndex)].Switch is string s ? $" \\* {s}" : "");
                break;
            }
            case "SEQ":
            {
                _options.Children.Add(Label("Identifier (e.g. Figure):", 0));
                var id = Box("Figure");
                id.TextChanged += (_, _) => Rebuild();
                _options.Children.Add(id);
                _options.Children.Add(Label("Format:"));
                var formats = Combo(NumberFormats.Select(n => n.Label));
                formats.SelectionChanged += (_, _) => Rebuild();
                _options.Children.Add(formats);
                _build = () => $"SEQ {(id.Text.Trim().Length > 0 ? id.Text.Trim().Replace(' ', '_') : "Figure")} \\* {NumberFormats[Math.Max(0, formats.SelectedIndex)].Switch ?? "ARABIC"}";
                break;
            }
            case "REF" or "PAGEREF":
            {
                _options.Children.Add(Label("Bookmark name:", 0));
                var marks = Combo(_bookmarks);
                marks.IsEditable = true;
                marks.SelectionChanged += (_, _) => Dispatcher.BeginInvoke(Rebuild);
                marks.AddHandler(TextBox.TextChangedEvent, new TextChangedEventHandler((_, _) => Rebuild()));
                _options.Children.Add(marks);
                var link = new CheckBox { Content = "Insert hyperlink to bookmark", IsChecked = true, Margin = new Thickness(0, 8, 0, 0) };
                link.Checked += (_, _) => Rebuild();
                link.Unchecked += (_, _) => Rebuild();
                _options.Children.Add(link);
                _build = () => $"{name} {(marks.Text ?? "").Trim()}{(link.IsChecked == true ? " \\h" : "")}";
                break;
            }
            case "FILENAME":
            {
                var path = new CheckBox { Content = "Add path to filename" };
                path.Checked += (_, _) => Rebuild();
                path.Unchecked += (_, _) => Rebuild();
                _options.Children.Add(path);
                _build = () => "FILENAME" + (path.IsChecked == true ? " \\p" : "");
                break;
            }
            default:
                _options.Children.Add(new TextBlock { Text = "This field has no options.", Foreground = Theme.Brush("SubtleTextBrush") });
                _build = () => name;
                break;
        }
        Rebuild();
    }

    private void Rebuild()
    {
        var code = _build();
        if (_merge.IsChecked == true && !code.Contains("MERGEFORMAT") && FieldCode.Parse(code).Name is not ("SEQ" or "REF" or "PAGEREF")) code += " \\* MERGEFORMAT";
        _building = true;
        _code.Text = code;
        _building = false;
    }

    private void Accept()
    {
        var code = _code.Text.Trim().Trim('{', '}').Trim();
        if (FieldCode.Parse(code).Name.Length == 0) return;
        Instruction = code;
        DialogResult = true;
    }
}

/// <summary>References › Table of Contents › Custom Table of Contents...</summary>
public sealed class TocDialog : FieldDialogBase
{
    private readonly CheckBox _pages = new() { Content = "Show page numbers", IsChecked = true, Margin = new Thickness(0, 4, 0, 4) };
    private readonly CheckBox _right = new() { Content = "Right align page numbers", IsChecked = true, Margin = new Thickness(0, 4, 0, 4) };
    private readonly CheckBox _links = new() { Content = "Use hyperlinks instead of page numbers (in Web view)", IsChecked = true, Margin = new Thickness(0, 4, 0, 4) };
    private readonly ComboBox _leader = Combo(new[] { "(none)", "........", "--------", "________" }, 1);
    private readonly ComboBox _levels = Combo(Enumerable.Range(1, 9).Select(i => i.ToString()), 2);
    private readonly StackPanel _preview = new StackPanel { Background = Brushes.White, Margin = new Thickness(0, 4, 0, 0) }.Paper();

    public TocOptions Options { get; private set; }

    public TocDialog(TocOptions current) : base("Table of Contents", 460)
    {
        current ??= new TocOptions();
        _pages.IsChecked = current.PageNumbers;
        _right.IsChecked = current.RightAlign;
        _links.IsChecked = current.Hyperlinks;
        _leader.SelectedIndex = current.Leader switch { "none" => 0, "hyphen" => 2, "underscore" => 3, _ => 1 };
        _levels.SelectedIndex = Math.Clamp(current.MaxLevel, 1, 9) - 1;
        foreach (var c in new[] { _pages, _right, _links }) { c.Checked += (_, _) => Refresh(); c.Unchecked += (_, _) => Refresh(); }
        _leader.SelectionChanged += (_, _) => Refresh();
        _levels.SelectionChanged += (_, _) => Refresh();

        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(Heading("Print Preview"));
        root.Children.Add(new Border { BorderBrush = Brushes.Silver, BorderThickness = new Thickness(1), Padding = new Thickness(10, 6, 10, 6), Child = _preview });
        root.Children.Add(_pages);
        root.Children.Add(_right);
        root.Children.Add(Label("Tab leader:"));
        root.Children.Add(_leader);
        root.Children.Add(_links);
        root.Children.Add(Heading("General"));
        root.Children.Add(Label("Show levels:", 0));
        root.Children.Add(_levels);
        root.Children.Add(Buttons("OK", () => { Options = Read(); DialogResult = true; }));
        Content = root;
        Refresh();
    }

    public TocOptions Read() => new()
    {
        MinLevel = 1,
        MaxLevel = _levels.SelectedIndex + 1,
        PageNumbers = _pages.IsChecked == true,
        RightAlign = _right.IsChecked == true,
        Hyperlinks = _links.IsChecked == true,
        Leader = _leader.SelectedIndex switch { 0 => "none", 2 => "hyphen", 3 => "underscore", _ => "dot" },
    };

    private void Refresh()
    {
        _right.IsEnabled = _pages.IsChecked == true;
        _leader.IsEnabled = _pages.IsChecked == true && _right.IsChecked == true;
        _preview.Children.Clear();
        var o = Read();
        var ch = o.Leader switch { "none" => ' ', "hyphen" => '-', "underscore" => '_', _ => '.' };
        for (int level = 1; level <= Math.Min(3, o.MaxLevel); level++)
        {
            var row = new DockPanel { Margin = new Thickness(14 * (level - 1), 1, 0, 1), LastChildFill = true };
            var title = new TextBlock { Text = "Heading " + level, FontFamily = new FontFamily("Calibri"), FontSize = 13 };
            DockPanel.SetDock(title, Dock.Left);
            row.Children.Add(title);
            if (o.PageNumbers)
            {
                var num = new TextBlock { Text = (level * 2 - 1).ToString(), FontFamily = new FontFamily("Calibri"), FontSize = 13 };
                if (o.RightAlign)
                {
                    DockPanel.SetDock(num, Dock.Right);
                    row.Children.Add(num);
                    row.Children.Add(new TextBlock { Text = new string(ch, 200), TextAlignment = TextAlignment.Right, ClipToBounds = true, FontSize = 13, Margin = new Thickness(2, 0, 2, 0) });
                }
                else
                {
                    num.Margin = new Thickness(4, 0, 0, 0);
                    row.Children.Add(num);
                }
            }
            _preview.Children.Add(row);
        }
    }
}

/// <summary>References › Insert Caption...</summary>
public sealed class CaptionDialog : FieldDialogBase
{
    private readonly ComboBox _label;
    private readonly ComboBox _position = Combo(new[] { "Below selected item", "Above selected item" });
    private readonly ComboBox _format = Combo(FieldDialog.NumberFormats.Select(n => n.Label));
    private readonly CheckBox _exclude = new() { Content = "Exclude label from caption", Margin = new Thickness(0, 8, 0, 0) };
    private readonly TextBox _text = new() { Height = 26, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly TextBlock _prefix = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 4, 0) };
    private readonly Func<string, int> _nextNumber;

    public string CaptionLabel => _label.SelectedItem as string ?? "Figure";
    public bool Above => _position.SelectedIndex == 1;
    public bool ExcludeLabel => _exclude.IsChecked == true;
    public string CaptionText => _text.Text;
    public string NumberFormat => FieldDialog.NumberFormats[Math.Max(0, _format.SelectedIndex)].Switch ?? "ARABIC";

    /// <param name="labels">Labels to offer (Figure, Table, Equation and labels used in the document).</param>
    /// <param name="nextNumber">The number the next caption with a label gets (for the preview).</param>
    public CaptionDialog(IEnumerable<string> labels, string label, Func<string, int> nextNumber) : base("Caption", 420)
    {
        _nextNumber = nextNumber;
        _label = Combo(labels);
        _label.SelectedItem = label ?? "Figure";
        _label.SelectionChanged += (_, _) => Refresh();
        _format.SelectionChanged += (_, _) => Refresh();
        _exclude.Checked += (_, _) => Refresh();
        _exclude.Unchecked += (_, _) => Refresh();

        var caption = new DockPanel();
        var border = new Border { BorderBrush = Brushes.Silver, BorderThickness = new Thickness(1), Child = caption };
        DockPanel.SetDock(_prefix, Dock.Left);
        caption.Children.Add(_prefix);
        _text.BorderThickness = new Thickness(0);
        caption.Children.Add(_text);

        var newLabel = new Button { Content = "New Label...", Style = ButtonStyle, Margin = new Thickness(0, 10, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        newLabel.Click += (_, _) =>
        {
            var dlg = new InputDialog("New Label", "Label:", "") { Owner = this };
            if (dlg.ShowDialog() != true || dlg.Value.Length == 0) return;
            AddLabel(dlg.Value);
        };

        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(Label("Caption:", 0));
        root.Children.Add(border);
        root.Children.Add(Heading("Options"));
        root.Children.Add(Label("Label:", 0));
        root.Children.Add(_label);
        root.Children.Add(Label("Position:"));
        root.Children.Add(_position);
        root.Children.Add(Label("Numbering:"));
        root.Children.Add(_format);
        root.Children.Add(_exclude);
        root.Children.Add(newLabel);
        root.Children.Add(Buttons());
        Content = root;
        Loaded += (_, _) => _text.Focus();
        Refresh();
    }

    public void AddLabel(string label)
    {
        if (!_label.Items.Contains(label)) _label.Items.Add(label);
        _label.SelectedItem = label;
    }

    private void Refresh()
    {
        var n = _nextNumber?.Invoke(CaptionLabel) ?? 1;
        var number = FieldOps.FormatNumber(n, new[] { NumberFormat });
        _prefix.Text = ExcludeLabel ? number : $"{CaptionLabel} {number}";
    }
}

/// <summary>Items a cross-reference can point to.</summary>
public sealed record CrossRefItem(string Display, object Target);

/// <summary>References › Cross-reference...</summary>
public sealed class CrossReferenceDialog : FieldDialogBase
{
    public static readonly string[] Types = { "Heading", "Bookmark", "Figure", "Table", "Equation" };

    private readonly ComboBox _type = Combo(Types);
    private readonly ComboBox _refTo = new() { Height = 26 };
    private readonly CheckBox _link = new() { Content = "Insert as hyperlink", IsChecked = true, Margin = new Thickness(0, 8, 0, 0) };
    private readonly ListBox _items = new() { Height = 200 };
    private readonly TextBlock _which = new() { Margin = new Thickness(0, 10, 0, 3) };
    private readonly Func<string, IReadOnlyList<CrossRefItem>> _source;

    public string ReferenceType => _type.SelectedItem as string;
    /// <summary>"text" (REF), "page" (PAGEREF), "labelnumber", "captiontext" or "entire" (captions).</summary>
    public string ReferTo => (_refTo.SelectedItem as ComboBoxItem)?.Tag as string ?? "text";
    public bool Hyperlink => _link.IsChecked == true;
    public CrossRefItem Item => (_items.SelectedItem as ListBoxItem)?.Tag as CrossRefItem;

    public CrossReferenceDialog(Func<string, IReadOnlyList<CrossRefItem>> source, string type = "Heading") : base("Cross-reference", 440)
    {
        _source = source;
        _type.SelectedItem = type;
        _type.SelectionChanged += (_, _) => Fill();
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        var left = new StackPanel();
        left.Children.Add(Label("Reference type:", 0));
        left.Children.Add(_type);
        var right = new StackPanel();
        Grid.SetColumn(right, 2);
        right.Children.Add(Label("Insert reference to:", 0));
        right.Children.Add(_refTo);
        grid.Children.Add(left);
        grid.Children.Add(right);
        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(grid);
        root.Children.Add(_link);
        root.Children.Add(_which);
        root.Children.Add(_items);
        root.Children.Add(Buttons("Insert", () => { if (Item != null) DialogResult = true; }));
        Content = root;
        Fill();
    }

    /// <summary>Picks a type, a "refer to" kind and an item by its text (tests).</summary>
    public bool Choose(string type, string referTo, string itemText)
    {
        _type.SelectedItem = type;
        Fill();
        _refTo.SelectedItem = _refTo.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == referTo) ?? _refTo.SelectedItem;
        _items.SelectedItem = _items.Items.Cast<ListBoxItem>().FirstOrDefault(i => ((CrossRefItem)i.Tag).Display.Contains(itemText, StringComparison.OrdinalIgnoreCase));
        return Item != null;
    }

    private void Fill()
    {
        var type = ReferenceType ?? "Heading";
        _refTo.Items.Clear();
        void Add(string text, string tag) => _refTo.Items.Add(new ComboBoxItem { Content = text, Tag = tag });
        switch (type)
        {
            case "Heading": Add("Heading text", "text"); Add("Page number", "page"); _which.Text = "For which heading:"; break;
            case "Bookmark": Add("Bookmark text", "text"); Add("Page number", "page"); _which.Text = "For which bookmark:"; break;
            default:
                Add("Entire caption", "entire"); Add("Only label and number", "labelnumber"); Add("Only caption text", "captiontext"); Add("Page number", "page");
                _which.Text = $"For which {type.ToLowerInvariant()}:";
                break;
        }
        _refTo.SelectedIndex = 0;
        _items.Items.Clear();
        foreach (var item in _source?.Invoke(type) ?? Array.Empty<CrossRefItem>())
            _items.Items.Add(new ListBoxItem { Content = item.Display, Tag = item });
        if (_items.Items.Count > 0) _items.SelectedIndex = 0;
    }
}

/// <summary>What the Bookmark dialog works on (MainWindow.Fields.cs).</summary>
public interface IBookmarkHost
{
    IReadOnlyList<BookmarkInfo> ListBookmarks();
    bool AddBookmark(string name);
    bool DeleteBookmark(string name);
    void GoToBookmark(string name);
}

/// <summary>Insert › Bookmark...</summary>
public sealed class BookmarkDialog : FieldDialogBase
{
    private readonly IBookmarkHost _host;
    private readonly TextBox _name = Box();
    private readonly ListBox _list = new() { Height = 180 };
    private readonly RadioButton _byName = new() { Content = "Name", IsChecked = true, Margin = new Thickness(0, 0, 16, 0) };
    private readonly RadioButton _byLocation = new() { Content = "Location" };
    private readonly CheckBox _hidden = new() { Content = "Hidden bookmarks", Margin = new Thickness(0, 8, 0, 0) };
    private readonly TextBlock _error = new() { Foreground = Theme.Brush("ErrorTextBrush"), Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap };

    public BookmarkDialog(IBookmarkHost host) : base("Bookmark", 400)
    {
        _host = host;
        var add = new Button { Content = "Add", Style = ButtonStyle, IsDefault = true, MinWidth = 76 };
        var delete = new Button { Content = "Delete", Style = ButtonStyle, MinWidth = 76 };
        var go = new Button { Content = "Go To", Style = ButtonStyle, MinWidth = 76 };
        var close = new Button { Content = "Close", Style = ButtonStyle, IsCancel = true, MinWidth = 76 };
        add.Click += (_, _) => Add(_name.Text);
        delete.Click += (_, _) => Delete(_name.Text);
        go.Click += (_, _) => _host.GoToBookmark(_name.Text.Trim());
        close.Click += (_, _) => Close();
        _list.SelectionChanged += (_, _) => { if (_list.SelectedItem is string s) _name.Text = s; };
        _list.MouseDoubleClick += (_, _) => { if (_list.SelectedItem is string s) _host.GoToBookmark(s); };
        _byName.Checked += (_, _) => Refresh();
        _byLocation.Checked += (_, _) => Refresh();
        _hidden.Checked += (_, _) => Refresh();
        _hidden.Unchecked += (_, _) => Refresh();

        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(Label("Bookmark name:", 0));
        root.Children.Add(_name);
        root.Children.Add(_list);
        var sort = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        sort.Children.Add(new TextBlock { Text = "Sort by:", Margin = new Thickness(0, 0, 10, 0) });
        sort.Children.Add(_byName);
        sort.Children.Add(_byLocation);
        root.Children.Add(sort);
        root.Children.Add(_hidden);
        root.Children.Add(_error);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        foreach (var b in new[] { add, delete, go, close }) buttons.Children.Add(b);
        root.Children.Add(buttons);
        Content = root;
        Refresh();
    }

    /// <summary>Names shown in the list (sorted and filtered like Word's dialog).</summary>
    public IReadOnlyList<string> Shown => _list.Items.Cast<string>().ToList();

    public bool ShowHidden { get => _hidden.IsChecked == true; set => _hidden.IsChecked = value; }

    /// <summary>Word's rule: starts with a letter, then letters, digits or underscores, at most 40 characters.</summary>
    public static bool IsValidName(string name) =>
        !string.IsNullOrEmpty(name) && name.Length <= 40 && char.IsLetter(name[0]) && name.All(c => char.IsLetterOrDigit(c) || c == '_');

    public bool Add(string name)
    {
        name = name?.Trim();
        if (!IsValidName(name)) { _error.Text = "Bookmark names start with a letter and contain only letters, numbers and underscores."; return false; }
        _error.Text = "";
        var ok = _host.AddBookmark(name);
        Refresh();
        return ok;
    }

    public bool Delete(string name)
    {
        var ok = _host.DeleteBookmark(name?.Trim());
        Refresh();
        return ok;
    }

    private void Refresh()
    {
        var marks = _host.ListBookmarks().Where(b => ShowHidden || !b.IsHidden).Select(b => b.Name).Distinct();
        _list.Items.Clear();
        foreach (var n in _byName.IsChecked == true ? marks.OrderBy(n => n, StringComparer.OrdinalIgnoreCase) : marks) _list.Items.Add(n);
    }
}

/// <summary>"Update Table of Contents": page numbers only, or the entire table.</summary>
public sealed class UpdateTocDialog : FieldDialogBase
{
    private readonly RadioButton _pages = new() { Content = "Update page numbers only", IsChecked = true, Margin = new Thickness(0, 6, 0, 4) };
    private readonly RadioButton _all = new() { Content = "Update entire table", Margin = new Thickness(0, 4, 0, 4) };

    public bool Entire => _all.IsChecked == true;

    public UpdateTocDialog() : base("Update Table of Contents", 340)
    {
        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(new TextBlock { Text = "How should the table of contents be updated?", TextWrapping = TextWrapping.Wrap });
        root.Children.Add(_pages);
        root.Children.Add(_all);
        root.Children.Add(Buttons());
        Content = root;
    }
}

/// <summary>Insert › Date &amp; Time: available formats and "Update automatically" (inserts a DATE field).</summary>
public sealed class DateTimeDialog : FieldDialogBase
{
    private readonly ListBox _list = new() { Height = 260 };
    private readonly CheckBox _auto = new() { Content = "Update automatically", Margin = new Thickness(0, 10, 0, 0) };

    public string Picture => (_list.SelectedItem as ListBoxItem)?.Tag as string ?? FieldDialog.DatePictures[0];
    public bool UpdateAutomatically { get => _auto.IsChecked == true; set => _auto.IsChecked = value; }
    public string Text => FieldOps.FormatDate(DateTime.Now, Picture);

    public DateTimeDialog() : base("Date and Time", 320)
    {
        var now = DateTime.Now;
        foreach (var p in FieldDialog.DatePictures) _list.Items.Add(new ListBoxItem { Content = FieldOps.FormatDate(now, p), Tag = p });
        _list.SelectedIndex = 0;
        _list.MouseDoubleClick += (_, _) => DialogResult = true;
        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(Label("Available formats:", 0));
        root.Children.Add(_list);
        root.Children.Add(_auto);
        root.Children.Add(Buttons());
        Content = root;
    }
}
