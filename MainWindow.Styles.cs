using System.IO;
using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OpenPage.Controls;
using OpenPage.Dialogs;
using OpenPage.Document;

using OpenPage.Services;

namespace OpenPage;

/// <summary>
/// The document's styles (Document/StyleOps.cs): Home › Styles gallery with live previews, the Styles pane
/// (Ctrl+Alt+Shift+S), Modify / New Style, Update to Match Selection, Select All instances, Delete, Clear All.
/// </summary>
public partial class MainWindow
{
    private const int GalleryVisible = 6;
    private StackPanel _galleryRow;
    private int _galleryFirst;
    private StyleSheet _shownSheet;
    private string _currentStyleId;
    private List<TextElement> _multiSelection; // Select All N Instance(s): the next style applies to all of them
    private bool _settingMultiSelection;

    private static readonly Brush TileBorder = new SolidColorBrush(Color.FromRgb(0xD9, 0xD9, 0xD9));
    private static readonly Brush TileAccent = new SolidColorBrush(Color.FromRgb(0x0F, 0x76, 0x6E));
    private static readonly Brush TileCurrent = new SolidColorBrush(Color.FromRgb(0xD5, 0xED, 0xEA));
    private static readonly Brush TileHover = new SolidColorBrush(Color.FromRgb(0xEF, 0xF8, 0xF7));

    /// <summary>The main document's style sheet (the built-in catalog for documents not read from .docx).</summary>
    private StyleSheet CurrentSheet => StyleOps.SheetFor(Editor.Document);

    private void InitStyles()
    {
        _galleryRow = new StackPanel { Orientation = Orientation.Horizontal, Height = 62, ClipToBounds = true };
        var arrows = new StackPanel { Margin = new Thickness(1, 0, 0, 0) };
        Button Arrow(string glyph, string tip, Action click)
        {
            var b = new Button { Content = new TextBlock { Text = glyph, FontSize = 8 }, Width = 16, Height = 20, Padding = new Thickness(0), Focusable = false, ToolTip = tip, Style = (Style)FindResource("RibbonSmall"), MinWidth = 16, Margin = new Thickness(0) };
            b.Click += (_, _) => click();
            return b;
        }
        arrows.Children.Add(Arrow("▲", "Previous row", () => ScrollGallery(-GalleryVisible)));
        arrows.Children.Add(Arrow("▼", "Next row", () => ScrollGallery(GalleryVisible)));
        Button more = null;
        more = Arrow("▾", "More styles", () => ShowGalleryPopup(more));
        arrows.Children.Add(more);
        var host = new StackPanel { Orientation = Orientation.Horizontal };
        host.Children.Add(new Border { Child = _galleryRow, BorderThickness = new Thickness(1), Background = Brushes.White }.Bind(Border.BorderBrushProperty, "RibbonBorder")); // tiles preview the (white) page in both themes
        host.Children.Add(arrows);
        StylesGalleryHost.Content = host;

        StylesPane.ApplyRequested += ApplyDocStyle;
        StylesPane.ActionRequested += StyleAction;
        StylesPane.CloseRequested += () => SetStylesPane(false);
        StylesPane.CountOf = s => StyleOps.Instances(Editor.Document, CurrentSheet, s).Count;
        Editor.SelectionChanged += (_, _) => { if (!_settingMultiSelection) _multiSelection = null; };
        InitLists(); // MainWindow.Lists.cs
    }

    /// <summary>A different document is shown: follow its sheet.</summary>
    private void OnStylesDocumentReplaced()
    {
        if (_shownSheet != null) _shownSheet.Changed -= OnSheetChanged;
        _shownSheet = CurrentSheet;
        _shownSheet.Changed += OnSheetChanged;
        _galleryFirst = 0;
        _currentStyleId = null;
        _multiSelection = null;
        RefreshStylesUi();
        _listAdorner?.Invalidate();
    }

    private void OnSheetChanged()
    {
        RefreshStylesUi();
        _listAdorner?.Invalidate();
        RefreshNavigationIfShown();
    }

    private void RefreshNavigationIfShown()
    {
        if (NavPane.Visibility == Visibility.Visible) RefreshNavigation();
    }

    private void RefreshStylesUi()
    {
        BuildGalleryRow();
        if (StylesPane.Visibility == Visibility.Visible) RefreshStylesPane();
        _currentStyleId = null;
        UpdateStylesUi();
    }

    private void RefreshStylesPane()
    {
        var sheet = CurrentSheet;
        StylesPane.Refresh(sheet, sheet.PaneStyles(StyleOps.StylesInUse(Editor.Document, sheet)), CurrentStyleAtCaret()?.Id);
    }

    /// <summary>The style shown as current: the caret run's character style, else its paragraph style.</summary>
    private DocStyle CurrentStyleAtCaret()
    {
        var sheet = CurrentSheet;
        var editor = ActiveEditor;
        if (editor?.Document == null) return null;
        var pos = editor.Selection.Start;
        if (pos.Parent is Run run && StyleOps.GetCharStyle(run) is string cs && sheet.Find(cs) is DocStyle c && c.IsCharacter && c.QFormat)
            return c;
        return pos.Paragraph is Paragraph p ? (editor == Editor ? sheet.ParagraphStyleOf(p) : sheet.Find(p.Tag as string) ?? sheet.DefaultParagraph) : null;
    }

    /// <summary>Highlights the current style (called from UpdateToolbar; cheap when nothing changed).</summary>
    private void UpdateStylesUi()
    {
        if (_galleryRow == null) return;
        var id = CurrentStyleAtCaret()?.Id;
        if (id == _currentStyleId) return;
        _currentStyleId = id;
        foreach (var tile in _galleryRow.Children.OfType<Border>()) PaintTile(tile, (tile.Tag as DocStyle)?.Id == id);
        if (StylesPane.Visibility == Visibility.Visible) StylesPane.SetCurrent(id);
    }

    #region Gallery

    private Border Tile(DocStyle s)
    {
        var sheet = CurrentSheet;
        var p = s.IsCharacter ? sheet.Resolve(sheet.DefaultParagraph).Merge(sheet.Resolve(s)) : sheet.Resolve(s);
        var sample = new TextBlock
        {
            Text = "AaBbCcDd",
            FontFamily = new FontFamily(p.Font ?? DocStyles.DefaultFont),
            FontSize = Math.Clamp(Units.PtToPx(p.SizePt ?? 11) * 0.95, 10, 19),
            FontWeight = p.Bold == true ? FontWeights.Bold : FontWeights.Normal,
            FontStyle = p.Italic == true ? FontStyles.Italic : FontStyles.Normal,
            Foreground = new SolidColorBrush(p.Color ?? Colors.Black),
            TextDecorations = p.Underline == true ? TextDecorations.Underline : null,
            TextTrimming = TextTrimming.None,
            ClipToBounds = true,
        };
        var label = new TextBlock { Text = s.DisplayName, FontSize = 10.5, Foreground = new SolidColorBrush(Color.FromRgb(0x44, 0x44, 0x44)), TextTrimming = TextTrimming.CharacterEllipsis, HorizontalAlignment = HorizontalAlignment.Center };
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition());
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var sampleBox = new Border { Child = sample, ClipToBounds = true, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetRow(label, 1);
        grid.Children.Add(sampleBox);
        grid.Children.Add(label);
        var shortcut = s.Id switch { "Heading1" => " (Ctrl+Alt+1)", "Heading2" => " (Ctrl+Alt+2)", "Heading3" => " (Ctrl+Alt+3)", _ => s.IsDefault ? " (Ctrl+Shift+N)" : "" };
        var tile = new Border
        {
            Child = grid, Width = 72, Height = 60, Padding = new Thickness(5, 3, 5, 3), BorderThickness = new Thickness(1),
            BorderBrush = Brushes.Transparent, Background = Brushes.Transparent, Tag = s, Cursor = Cursors.Hand,
            ToolTip = s.DisplayName + shortcut,
        };
        tile.MouseEnter += (_, _) => { if (s.Id != _currentStyleId) tile.Background = TileHover; tile.BorderBrush = TileAccent; };
        tile.MouseLeave += (_, _) => PaintTile(tile, s.Id == _currentStyleId);
        tile.MouseLeftButtonUp += (_, _) => ApplyDocStyle(s);
        tile.MouseRightButtonUp += (_, e) =>
        {
            var menu = StylesPane.BuildMenu(s);
            menu.PlacementTarget = tile;
            menu.Placement = PlacementMode.Bottom;
            menu.IsOpen = true;
            e.Handled = true;
        };
        return tile;
    }

    private static void PaintTile(Border tile, bool current)
    {
        tile.Background = current ? TileCurrent : Brushes.Transparent;
        tile.BorderBrush = current ? TileAccent : Brushes.Transparent;
    }

    /// <summary>The gallery's styles (also used by the self-test).</summary>
    private List<DocStyle> GalleryStyles() => CurrentSheet.QuickStyles();

    private void BuildGalleryRow()
    {
        if (_galleryRow == null) return;
        var styles = GalleryStyles();
        _galleryFirst = Math.Clamp(_galleryFirst, 0, Math.Max(0, styles.Count - 1));
        _galleryRow.Children.Clear();
        foreach (var s in styles.Skip(_galleryFirst).Take(GalleryVisible)) _galleryRow.Children.Add(Tile(s));
        _galleryRow.Width = GalleryVisible * 72;
        _currentStyleId = null;
    }

    private void ScrollGallery(int delta)
    {
        var count = GalleryStyles().Count;
        var next = Math.Clamp(_galleryFirst + delta, 0, Math.Max(0, count - 1));
        if (next == _galleryFirst) return;
        _galleryFirst = next;
        BuildGalleryRow();
        UpdateStylesUi();
    }

    private void ShowGalleryPopup(FrameworkElement target)
    {
        var popup = new Popup { PlacementTarget = target, Placement = PlacementMode.Bottom, StaysOpen = false };
        var wrap = new WrapPanel { Width = GalleryVisible * 74 + 4, Margin = new Thickness(2) };
        foreach (var s in GalleryStyles())
        {
            var tile = Tile(s);
            if (s.Id == CurrentStyleAtCaret()?.Id) PaintTile(tile, true);
            tile.MouseLeftButtonUp += (_, _) => popup.IsOpen = false;
            wrap.Children.Add(tile);
        }
        var root = new StackPanel { Background = Brushes.White }.Paper(); // style previews: paper-like in both themes (Services/Theme.cs)
        root.Children.Add(wrap);
        root.Children.Add(new Separator());
        Button Link(string text, Action action)
        {
            var b = new Button { Content = text, HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(12, 5, 12, 5), Background = Brushes.White, BorderThickness = new Thickness(0), Focusable = false };
            b.Click += (_, _) => { popup.IsOpen = false; action(); };
            return b;
        }
        root.Children.Add(Link("Create a Style", ShowNewStyle));
        root.Children.Add(Link("Clear Formatting", ClearAllFormatting));
        root.Children.Add(Link("Apply Styles...  (Styles pane)", () => SetStylesPane(true)));
        popup.Child = new Border { Child = root, BorderBrush = TileBorder, BorderThickness = new Thickness(1) };
        popup.IsOpen = true;
    }

    #endregion

    #region Pane and commands

    private void ToggleStylesPane() => SetStylesPane(StylesPane.Visibility != Visibility.Visible);

    private void SetStylesPane(bool show)
    {
        StylesPane.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show) { _currentStyleId = null; RefreshStylesPane(); UpdateStylesUi(); }
        else ActiveEditor.Focus();
    }

    /// <summary>Applies a style to the selection (to every instance after Select All), like a click in the gallery.</summary>
    private void ApplyDocStyle(DocStyle s)
    {
        var sheet = CurrentSheet;
        var editor = ActiveEditor;
        if (_multiSelection is { Count: > 0 } targets && editor == Editor)
        {
            Editor.BeginChange();
            foreach (var el in targets)
            {
                if (s.IsCharacter)
                {
                    Editor.Selection.Select(el.ContentStart, el.ContentEnd);
                    StyleOps.ApplyCharacterStyle(Editor, s, sheet);
                }
                else if ((el as Paragraph ?? (el as Inline)?.Parent as Paragraph ?? DocHelpers.FindAncestor<Paragraph>(el)) is Paragraph p)
                    StyleOps.ApplyParagraphStyle(p, s, sheet);
            }
            Editor.EndChange();
            _multiSelection = null;
            _searchAdorner?.SetRanges(null);
        }
        else if (s.IsLinked && !editor.Selection.IsEmpty && DocHelpers.ParagraphsIn(editor.Selection).Count == 1 &&
                 editor.Selection.Text.Trim() != new TextRange(editor.Selection.Start.Paragraph.ContentStart, editor.Selection.Start.Paragraph.ContentEnd).Text.Trim() &&
                 sheet.Find(s.Link) is DocStyle linkedChar && linkedChar.IsCharacter)
            StyleOps.ApplyCharacterStyle(editor, linkedChar, sheet); // part of a paragraph: the linked character style
        else Formatting.ApplyStyle(editor, s, sheet);
        editor.Focus();
        _currentStyleId = null;
        UpdateToolbar();
        RefreshNavigationIfShown();
        if (StylesPane.Visibility == Visibility.Visible) RefreshStylesPane();
    }

    private void StyleAction(string action, DocStyle s)
    {
        var sheet = CurrentSheet;
        switch (action)
        {
            case "clear": ClearAllFormatting(); break;
            case "new": ShowNewStyle(); break;
            case "modify": ShowModifyStyle(s); break;
            case "update": UpdateStyleToMatch(s); break;
            case "select": SelectAllInstances(s); break;
            case "delete":
                if (App.TestMode || MessageBox.Show(this, $"Do you want to delete style {s.DisplayName} from the document?", "OpenPage",
                        MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                    StyleOps.DeleteStyle(Editor, sheet, s);
                break;
            case "gallery":
                StyleOps.Commit(Editor, sheet, () =>
                {
                    var target = sheet.Find(s.Id);
                    target.QFormat = !target.QFormat;
                    target.Dirty = true;
                    target.Latent = false;
                });
                break;
        }
        UpdateToolbar();
    }

    private void ShowModifyStyle(DocStyle s)
    {
        var sheet = CurrentSheet;
        var dlg = new StyleDialog(sheet, s, false) { Owner = this };
        if (dlg.ShowDialog() != true) return;
        StyleOps.ModifyStyle(Editor, sheet, s, dlg.Result);
        Editor.Focus();
    }

    /// <summary>A new style's starting point: the selection's formatting, based on its paragraph style.</summary>
    private DocStyle NewStyleFromSelection()
    {
        var sheet = CurrentSheet;
        var p = Editor.Selection.Start.Paragraph ?? Editor.CaretPosition.Paragraph;
        var basis = p != null ? sheet.ParagraphStyleOf(p) : sheet.DefaultParagraph;
        var n = 1;
        while (sheet.FindByName("Style" + n) != null) n++;
        var style = new DocStyle { Name = "Style" + n, Type = "paragraph", BasedOn = basis?.Id, Next = null, QFormat = true, UiPriority = null };
        if (p != null) style.Props = StyleOps.PropsFromParagraph(sheet, style, p, Editor.Selection.Start.Parent as Run ?? StyleOps.RunsOf(p).FirstOrDefault());
        return style;
    }

    private void ShowNewStyle()
    {
        var sheet = CurrentSheet;
        var dlg = new StyleDialog(sheet, NewStyleFromSelection(), true) { Owner = this };
        if (dlg.ShowDialog() != true) return;
        AddAndApplyStyle(dlg.Result);
    }

    private void AddAndApplyStyle(DocStyle style)
    {
        var sheet = CurrentSheet;
        var paragraphs = DocHelpers.ParagraphsIn(Editor.Selection);
        StyleOps.AddStyle(Editor, sheet, style, () =>
        {
            if (style.IsCharacter) StyleOps.ApplyCharacterStyle(Editor, style, sheet);
            else foreach (var p in paragraphs) StyleOps.ApplyParagraphStyle(p, style, sheet);
        });
        Editor.Focus();
    }

    private void UpdateStyleToMatch(DocStyle s)
    {
        var sheet = CurrentSheet;
        var p = Editor.Selection.Start.Paragraph ?? Editor.CaretPosition.Paragraph;
        if (p == null) return;
        var edited = s.Clone();
        edited.Props = StyleOps.PropsFromParagraph(sheet, s, p, Editor.Selection.Start.Parent as Run ?? StyleOps.RunsOf(p).FirstOrDefault());
        StyleOps.ModifyStyle(Editor, sheet, s, edited);
    }

    private void SelectAllInstances(DocStyle s)
    {
        var instances = StyleOps.Instances(Editor.Document, CurrentSheet, s);
        if (instances.Count == 0) return;
        _settingMultiSelection = true;
        try
        {
            Editor.Selection.Select(instances[0].ContentStart, instances[^1].ContentEnd);
            _multiSelection = instances;
            HighlightMatches("", false); // makes sure the highlight layer exists (MainWindow.Editing.cs)
            _searchAdorner?.SetRanges(instances.Select(i => new TextRange(i.ContentStart, i.ContentEnd)).ToList());
        }
        finally { _settingMultiSelection = false; }
        Flash($"{instances.Count} instance(s) of {s.DisplayName} selected: choose a style to apply it to all of them");
        Editor.Focus();
    }

    private void ClearAllFormatting()
    {
        var sheet = CurrentSheet;
        var editor = ActiveEditor;
        editor.BeginChange();
        StyleOps.ApplyCharacterStyle(editor, null, sheet);
        foreach (var p in DocHelpers.ParagraphsIn(editor.Selection))
        {
            if (editor == Editor) StyleOps.ApplyParagraphStyle(p, sheet.DefaultParagraph, sheet);
            else DocStyles.Apply(p, DocStyles.Normal);
        }
        Formatting.ClearFormatting(editor);
        editor.EndChange();
        _currentStyleId = null;
        UpdateToolbar();
    }

    private void AddStyleMenuItems(ContextMenu menu)
    {
        if (Editor.Selection.Start.Paragraph == null) return;
        var styles = new MenuItem { Header = "Styles" };
        foreach (var style in GalleryStyles())
        {
            var s = style;
            var mi = new MenuItem { Header = s.DisplayName, IsChecked = s.Id == CurrentStyleAtCaret()?.Id };
            mi.Click += (_, _) => ApplyDocStyle(s);
            styles.Items.Add(mi);
        }
        styles.Items.Add(new Separator());
        var create = new MenuItem { Header = "Create a Style..." };
        create.Click += (_, _) => ShowNewStyle();
        styles.Items.Add(create);
        if (CurrentStyleAtCaret() is DocStyle cur)
        {
            var modify = new MenuItem { Header = $"Modify {cur.DisplayName}..." };
            modify.Click += (_, _) => ShowModifyStyle(cur);
            styles.Items.Add(modify);
        }
        var pane = new MenuItem { Header = "Styles Pane", InputGestureText = "Ctrl+Alt+Shift+S" };
        pane.Click += (_, _) => SetStylesPane(true);
        styles.Items.Add(pane);
        menu.Items.Add(styles);
    }

    #endregion

    #region Self-test

    private static void StylesTestPng(FrameworkElement root, string path)
    {
        root.UpdateLayout();
        var dpi = VisualTreeHelper.GetDpi(root);
        var bmp = new RenderTargetBitmap(Math.Max(1, (int)(root.ActualWidth * dpi.DpiScaleX)), Math.Max(1, (int)(root.ActualHeight * dpi.DpiScaleY)),
            dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bmp.Render(root);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(path);
        enc.Save(fs);
    }

    private static string StylesTestPartText(string docx, string part)
    {
        using var zip = ZipFile.OpenRead(docx);
        var e = zip.GetEntry(part);
        if (e == null) return null;
        using var r = new StreamReader(e.Open());
        return r.ReadToEnd();
    }

    private static byte[] StylesTestPartBytes(string docx, string part)
    {
        using var zip = ZipFile.OpenRead(docx);
        var e = zip.GetEntry(part);
        if (e == null) return null;
        using var s = e.Open();
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    private static string StylesTestStyleXml(string stylesXml, string id) =>
        stylesXml == null ? null : Regex.Match(stylesXml, "<w:style [^>]*w:styleId=\"" + Regex.Escape(id) + "\"[^>]*?(/>|>.*?</w:style>)", RegexOptions.Singleline) is { Success: true } m ? m.Value : null;

    partial void SelfTestStyles(Action<string, Func<bool>> step, string folder)
    {
        var src = Path.GetFullPath(Path.Combine(folder, "..", "styles.docx"));
        if (!File.Exists(src)) { step("styles: tests/styles.docx exists", () => false); return; }
        TextRange Find(string t) => new DocSearch(Editor.Document).FindAll(t, true).FirstOrDefault();
        Paragraph P(string t) => Find(t)?.Start.Paragraph;
        Run R(string t) => P(t) is Paragraph p ? StyleOps.RunsOf(p).FirstOrDefault(r => r.Text.Contains(t)) : null;
        void Caret(string t) { Editor.Focus(); Editor.CaretPosition = Find(t).Start.GetInsertionPosition(LogicalDirection.Forward); }
        void Select(string t) { var r = Find(t); Editor.Selection.Select(r.Start, r.End); }
        Color C(TextElement e) => (e.Foreground as SolidColorBrush)?.Color ?? Colors.Black;
        bool Pt(double px, double pt) => Math.Abs(Units.PxToPt(px) - pt) < 0.1;
        string M(string t) => P(t) is Paragraph p && ListOps.ComputeMarkers(Editor.Document).TryGetValue(p, out var m) ? m.Text : null;
        var blue = Color.FromRgb(0x1F, 0x4E, 0x79);
        var green = Color.FromRgb(0x00, 0x64, 0x00);

        SetDocument(FileFormats.Load(src), src);
        var sheet = CurrentSheet;
        step("styles: gallery lists the document's quick styles in Word's order", () =>
        {
            var ids = GalleryStyles().Select(s => s.Id).ToList();
            return ids[0] == "Normal" && ids.Contains("MyBody") && ids.Contains("Highlighted") && ids.Contains("MyLinked") && !ids.Contains("MyLinkedChar") &&
                   !ids.Contains("Heading4") && ids.IndexOf("Heading1") < ids.IndexOf("Title") && ids.IndexOf("Strong") < ids.IndexOf("MyBase") &&
                   _galleryRow.Children.Count == GalleryVisible;
        });
        step("styles: current style follows the caret", () =>
        {
            Caret("First body");
            UpdateToolbar();
            var body = _currentStyleId == "MyBody";
            Caret("important");
            Editor.CaretPosition = Editor.CaretPosition.GetPositionAtOffset(2);
            UpdateToolbar();
            return body && _currentStyleId == "Highlighted";
        });
        step("styles: apply a custom paragraph style (based-on chain resolved)", () =>
        {
            Caret("Plain paragraph");
            ApplyDocStyle(sheet.Find("MyQuote"));
            var p = P("Plain paragraph");
            return p.Tag as string == "MyQuote" && p.FontFamily.Source == "Georgia" && Pt(p.FontSize, 12) && p.FontStyle == FontStyles.Italic &&
                   C(p) == blue && Math.Abs(p.Margin.Left - 48) < 0.5;
        });
        step("styles: apply a character style to the selection", () =>
        {
            Select("Between");
            ApplyDocStyle(sheet.Find("Highlighted"));
            var r = R("Between");
            return r != null && StyleOps.GetCharStyle(r) == "Highlighted" && r.FontWeight == FontWeights.Bold && C(r) == Color.FromRgb(0xC0, 0, 0) &&
                   StyleOps.GetCharStyle(R("the lists")) == null;
        });
        step("styles: a linked style on part of a paragraph applies its character half", () =>
        {
            Select("lists");
            ApplyDocStyle(sheet.Find("MyLinked"));
            return StyleOps.GetCharStyle(R("lists")) == "MyLinkedChar" && P("Between").Tag == null;
        });
        step("styles: modify style updates its paragraphs and keeps direct formatting", () =>
        {
            var my = sheet.Find("MyBody");
            var edited = my.Clone();
            edited.Props.Color = green;
            edited.Props.SizePt = 13;
            StyleOps.ModifyStyle(Editor, sheet, my, edited);
            var first = P("First body");
            var direct = R("Direct size run");
            var quote = P("A quotation");
            return C(first) == green && Pt(StyleOps.RunsOf(first).First().FontSize, 13) && Pt(direct.FontSize, 14) && C(direct) == green &&
                   C(quote) == green && Pt(quote.FontSize, 13) && C(P("Character styles")) != green;
        });
        step("styles: modify style is one undo step (text and style sheet)", () =>
        {
            Editor.Undo();
            var undone =C(P("First body")) == blue && CurrentSheet.Find("MyBody").Props.Color == blue;
            Editor.Redo();
            return undone && C(P("First body")) == green && CurrentSheet.Find("MyBody").Props.Color == green && sheet == CurrentSheet;
        });
        step("styles: Modify Style dialog", () =>
        {
            var dlg = new StyleDialog(sheet, sheet.Find("Heading1"), false) { Owner = this, ShowActivated = false, Left = -4000, WindowStartupLocation = WindowStartupLocation.Manual };
            dlg.SetForTest(sizePt: 18);
            dlg.Show();
            StylesTestPng((FrameworkElement)dlg.Content, Path.Combine(folder, "styles_dialog.png"));
            dlg.Close();
            return dlg.Result.Props.SizePt == 18 && dlg.Result.Id == "Heading1" && sheet.Find("Heading1").Props.SizePt != 18;
        });
        step("styles: new style from the selection", () =>
        {
            Caret("Second body");
            var ns = NewStyleFromSelection();
            ns.Name = "Test Style";
            ns.Props.Bold = true;
            AddAndApplyStyle(ns);
            var p = P("Second body");
            var s = CurrentSheet.FindByName("Test Style");
            return s != null && s.Custom && s.BasedOn == "MyBody" && p.Tag as string == s.Id && p.FontWeight == FontWeights.Bold && C(p) == green &&
                   GalleryStyles().Contains(s);
        });
        step("styles: delete a custom style", () =>
        {
            StyleOps.DeleteStyle(Editor, CurrentSheet, CurrentSheet.Find("Obsolete"));
            var p = P("This paragraph uses");
            return CurrentSheet.Find("Obsolete") == null && p.Tag == null && C(p) == Colors.Black && CurrentSheet.Deleted.Contains("Obsolete");
        });
        step("styles: Select All instances, then one style for all of them", () =>
        {
            SelectAllInstances(CurrentSheet.Find("MyBody"));
            var count = _multiSelection?.Count ?? 0;
            ApplyDocStyle(CurrentSheet.Find("MyBase"));
            var restyled = P("First body").Tag as string == "MyBase" && P("Body with direct").Tag as string == "MyBase";
            Editor.Undo();
            return count == 2 && restyled && P("First body").Tag as string == "MyBody";
        });
        step("styles: Styles pane lists the styles and highlights the current one", () =>
        {
            SetStylesPane(true);
            StylesPane.ShowPreview = true;
            Caret("A quotation");
            UpdateToolbar();
            var ok = StylesPane.Items.Any(s => s.Id == "MyBody") && StylesPane.Items.Any(s => s.Id == "TestStyle") && StylesPane.CurrentId == "MyQuote" &&
                     StylesPane.BuildMenu(CurrentSheet.Find("MyBody")).Items.OfType<MenuItem>().Any(i => (i.Header as string)?.StartsWith("Select All 2") == true);
            StylesTestPng((FrameworkElement)Content, Path.Combine(folder, "styles_pane.png"));
            return ok;
        });

        // ---- multilevel lists ----
        step("lists: markers of multilevel lists, restarts and heading numbering", () =>
            M("Outline one point one") == "1.1." && M("Outline one point two point one") == "1.2.1." && M("Outline two") == "2." &&
            M("Restarted one") == "1." && M("Restarted two") == "2." && M("Introduction") == "1" && M("Scope") == "1.1" && M("Details") == "1.2" &&
            M("Second chapter") == "2");
        step("lists: computed markers are drawn (not part of the text)", () =>
        {
            ScrollIntoView(Find("Outline one").Start, alwaysToTop: true);
            _listAdorner?.InvalidateVisual();
            StylesTestPng((FrameworkElement)Content, Path.Combine(folder, "styles_lists.png"));
            return _listAdorner != null && _listAdorner.LastDrawn.Any(d => d.Text == "1.2.1.") && !DocHelpers.PlainText(Editor.Document).Contains("1.2.1.");
        });
        step("lists: Tab / Shift+Tab change the list level", () =>
        {
            Caret("Outline two");
            var tab = ListTabApplies();
            ChangeListLevel(1);
            var demoted = M("Outline two");
            ChangeListLevel(-1);
            return tab && demoted == "1.3." && M("Outline two") == "2.";
        });
        step("lists: restart numbering", () => { ListOps.Restart(Editor, P("Outline two")); return M("Outline two") == "1." && M("Outline one") == "1."; });
        step("lists: set numbering value", () => { ListOps.SetValue(Editor, P("Restarted two"), 5); return M("Restarted two") == "5." && M("Restarted one") == "1."; });
        step("lists: continue numbering", () => ListOps.Continue(Editor, P("Restarted one")) && M("Restarted one") == "2." && M("Restarted two") == "5.");
        step("lists: Multilevel List gallery (1. 1.1. 1.1.1.) on a new list", () =>
        {
            Editor.CaretPosition = Editor.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
            EditingCommands.EnterParagraphBreak.Execute(null, Editor);
            ApplyDocStyle(CurrentSheet.DefaultParagraph);
            Editor.Selection.Text = "Fresh one";
            Editor.CaretPosition = Editor.Selection.End;
            ApplyMultilevel(ListOps.Outline());
            EditingCommands.EnterParagraphBreak.Execute(null, Editor);
            Editor.Selection.Text = "Fresh nested";
            Editor.CaretPosition = Editor.Selection.End;
            ChangeListLevel(1);
            return M("Fresh one") == "1." && M("Fresh nested") == "1.1.";
        });
        step("lists: Define New Bullet", () =>
        {
            EditingCommands.EnterParagraphBreak.Execute(null, Editor);
            while (ListOps.ListOf(Editor.CaretPosition.Paragraph) != null) EditingCommands.DecreaseIndentation.Execute(null, Editor);
            Editor.Selection.Text = "Arrow bullet";
            Editor.CaretPosition = Editor.Selection.End;
            ListOps.DefineBullet(Editor, "➢", "Segoe UI Symbol");
            var list = ListOps.ListOf(P("Arrow bullet"));
            return M("Arrow bullet") == "➢" && list?.MarkerStyle == TextMarkerStyle.None;
        });

        // ---- saving ----
        var edited = Path.Combine(folder, "styles_edited.docx");
        step("styles: preserve-mode save writes only the changed styles", () =>
        {
            FileFormats.Save(Editor.Document, _page, edited, _sourcePackage, _sections, _review);
            var before = StylesTestPartText(src, "word/styles.xml");
            var after = StylesTestPartText(edited, "word/styles.xml");
            var body = StylesTestPartText(edited, "word/document.xml");
            var numbering = StylesTestPartText(edited, "word/numbering.xml");
            var myBody = StylesTestStyleXml(after, "MyBody");
            return myBody.Contains("w:val=\"006400\"") && myBody.Contains("<w:sz w:val=\"26\"") && myBody.Contains("<w:spacing w:after=\"120\"") &&
                   StylesTestStyleXml(after, "TestStyle") is string ts && ts.Contains("w:customStyle=\"1\"") && ts.Contains("<w:b") &&
                   StylesTestStyleXml(after, "Obsolete") == null &&
                   StylesTestStyleXml(after, "Heading1") == StylesTestStyleXml(before, "Heading1") && StylesTestStyleXml(after, "MyQuote") == StylesTestStyleXml(before, "MyQuote") &&
                   after.Length - before.Length < 2000 &&
                   body.Contains("<w:rStyle w:val=\"Highlighted\"") && body.Contains("<w:rStyle w:val=\"MyLinkedChar\"") && body.Contains("<w:pStyle w:val=\"MyQuote\"") &&
                   Regex.Matches(numbering, "<w:startOverride").Count >= 3 && numbering.Contains("w:val=\"%1.%2.\"") && numbering.Contains("➢");
        });
        step("styles: preserve-mode save reopens with styles and lists", () => CheckReopened(FileFormats.Load(edited)));
        var fresh = Path.Combine(folder, "styles_new.docx");
        step("styles: new-file save reopens with styles and lists", () =>
        {
            FileFormats.Save(Editor.Document, _page, fresh);
            return CheckReopened(FileFormats.Load(fresh));
        });
        step("styles: untouched styles.xml and numbering.xml stay byte-identical", () =>
        {
            SetDocument(FileFormats.Load(src), src);
            Editor.CaretPosition = Editor.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
            Editor.Selection.Text = " Typed.";
            var untouched = Path.Combine(folder, "styles_untouched.docx");
            FileFormats.Save(Editor.Document, _page, untouched, _sourcePackage, _sections, _review);
            return StylesTestPartBytes(untouched, "word/styles.xml").AsSpan().SequenceEqual(StylesTestPartBytes(src, "word/styles.xml")) &&
                   StylesTestPartBytes(untouched, "word/numbering.xml").AsSpan().SequenceEqual(StylesTestPartBytes(src, "word/numbering.xml")) &&
                   StylesTestPartText(untouched, "word/document.xml").Contains("Typed.");
        });
        step("styles: new document: built-in gallery, character style and modified Normal saved", () =>
        {
            NewDocument(force: true);
            Editor.Selection.Text = "New document strong text";
            var ns = CurrentSheet;
            var galleryOk = GalleryStyles().Select(s => s.Id).Take(3).SequenceEqual(new[] { "Normal", "NoSpacing", "Heading1" });
            Select("strong");
            ApplyDocStyle(ns.Find("Strong"));
            var normal = ns.DefaultParagraph;
            var e = normal.Clone();
            e.Props.Font = "Georgia";
            StyleOps.ModifyStyle(Editor, ns, normal, e);
            var path = Path.Combine(folder, "styles_newdoc.docx");
            FileFormats.Save(Editor.Document, _page, path);
            var back = FileFormats.Load(path);
            var p = DocHelpers.AllParagraphs(back.Doc.Blocks).First();
            var run = StyleOps.RunsOf(p).FirstOrDefault(r => r.Text.Contains("strong"));
            return galleryOk && P("New document").FontFamily.Source == "Georgia" && p.FontFamily.Source == "Georgia" &&
                   run != null && StyleOps.GetCharStyle(run) == "Strong" && run.FontWeight == FontWeights.Bold &&
                   StylesTestStyleXml(StylesTestPartText(path, "word/styles.xml"), "Normal").Contains("Georgia");
        });
        SetStylesPane(false);
    }

    /// <summary>Self-test: the edited styles.docx after saving and reopening.</summary>
    private static bool CheckReopened(LoadedDocument back)
    {
        var doc = back.Doc;
        var sheet = StyleOps.GetSheet(doc);
        Paragraph P(string t) => DocHelpers.AllParagraphs(doc.Blocks).FirstOrDefault(p => new TextRange(p.ContentStart, p.ContentEnd).Text.Contains(t));
        var markers = ListOps.ComputeMarkers(doc);
        string M(string t) => P(t) is Paragraph p && markers.TryGetValue(p, out var m) ? m.Text : null;
        var green = Color.FromRgb(0, 0x64, 0);
        var first = P("First body");
        var between = StyleOps.RunsOf(P("Between")).FirstOrDefault(r => r.Text.Contains("Between"));
        return sheet != null && sheet.FindByName("Test Style") != null && sheet.Find("Obsolete") == null &&
               StyleOps.RunsOf(first).All(r => (r.Foreground as SolidColorBrush)?.Color == green) &&
               P("Plain paragraph").Tag as string == "MyQuote" && between != null && StyleOps.GetCharStyle(between) == "Highlighted" &&
               M("Outline one point two point one") == "1.2.1." && M("Outline two") == "1." && M("Restarted one") == "2." && M("Restarted two") == "5." &&
               M("Fresh one") == "1." && M("Fresh nested") == "1.1." && M("Arrow bullet") == "➢" && M("Scope") == "1.1" && M("Second chapter") == "2";
    }

    #endregion
}
