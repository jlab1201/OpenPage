using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OpenPage.Document;
using OpenPage.Services;

namespace OpenPage;

/*
 * Theme: View › Theme › Theme ▾ (Light / Dark / Use system setting) and Switch Modes (dark
 * page), File › Options › General › Theme. Stored in settings.json (Theme, DarkPage). Services/Theme.cs swaps
 * Themes/Light.xaml / Themes/Dark.xaml; this file reacts to the switch: the page effect, code-drawn parts (rulers, page
 * gaps, picture icons, backstage) and the View tab state.
 * Dark page (Switch Modes): DarkPageEffect on the page layers only (PageBack, the editor, PageFront, header/footer and note
 * layers). Floating pictures, the comments pane and every copy of the document (save, print, PDF, undo) are untouched.
 */
public partial class MainWindow
{
    private bool _themeHooked;

    /// <summary>InitSession hook: follow theme changes (the theme itself is installed by App.OnStartup).</summary>
    private void InitTheme()
    {
        if (!_themeHooked)
        {
            _themeHooked = true;
            Theme.Changed += OnThemeChanged;
            Closed += (_, _) => Theme.Changed -= OnThemeChanged;
        }
        ApplyPageEffect();
        UpdateThemeUi();
    }

    /// <summary>Light / Dark / Use system setting: applies at once and remembers it.</summary>
    public void SetTheme(string setting)
    {
        setting = Theme.Normalize(setting);
        _settings.Theme = setting;
        if (!App.TestMode) _settings.Save();
        var before = Theme.IsDark;
        Theme.Apply(setting);
        if (before == Theme.IsDark) UpdateThemeUi(); // same look (e.g. Light → system while Windows is light): the menu state still changes
    }

    /// <summary>Switch Modes: dark page on/off (display only; only shown while the dark theme is in effect).</summary>
    public void SetDarkPage(bool on)
    {
        _settings.DarkPage = on;
        if (!App.TestMode) _settings.Save();
        Theme.SetDarkPage(on);
        UpdateThemeUi();
    }

    private void ThemeMenu_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = ThemeButton, Placement = PlacementMode.Bottom };
        foreach (var (setting, glyph) in new[] { (Theme.Light, ""), (Theme.Dark, ""), (Theme.UseSystem, "") })
        {
            var item = new MenuItem
            {
                Header = Theme.DisplayName(setting),
                IsChecked = Theme.Setting == setting,
                Padding = new Thickness(4, 5, 4, 5),
                Icon = new TextBlock { Text = glyph, FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 14 },
                ToolTip = setting == Theme.UseSystem ? "Follow Windows: Settings › Personalization › Colors › Choose your default app mode" : null,
            };
            var s = setting;
            item.Click += (_, _) => SetTheme(s);
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var page = new MenuItem
        {
            Header = "Dark page (Switch Modes)", IsCheckable = false, IsChecked = Theme.DarkPageRequested, IsEnabled = Theme.IsDark,
            Padding = new Thickness(4, 5, 4, 5),
            ToolTip = "Show the page dark with light text while the Dark theme is on. Printing, PDF and the saved document keep their colors.",
        };
        page.Click += (_, _) => SetDarkPage(!Theme.DarkPageRequested);
        menu.Items.Add(page);
        menu.IsOpen = true;
    }

    private void DarkPage_Click(object sender, RoutedEventArgs e) => SetDarkPage(DarkPageButton.IsChecked == true);

    private void OnThemeChanged()
    {
        ApplyPageEffect();
        UpdateThemeUi();
        HRuler.InvalidateVisual();
        VRuler.InvalidateVisual();
        PageFront.InvalidateVisual();
        if (_pictureTab != null) RebuildPictureTab();
        if (_shapeTab != null) RebuildShapeTab(); // MainWindow.Shapes.cs (code-drawn icons)
        _frontPictures?.InvalidateVisual();
        UpdatePictureChrome();
        // Code-built UI picks the new colors up when it is rebuilt.
        if (_backstage != null)
        {
            var open = IsBackstageOpen ? _backstage.CurrentPage : null;
            _backstage = null;
            BackstageHost.Content = null;
            if (open != null) { BackstageHost.Visibility = Visibility.Collapsed; ShowBackstage(open); }
        }
        try { RefreshStylesPane(); } catch (Exception ex) { Services.Log.Warn("theme: styles pane: " + ex.Message); }
        if (NavPaneCheck.IsChecked == true) RefreshNavigationIfShown();
        if (_findWindow != null && !_findWindow.IsVisible) _findWindow = null; // rebuilt with the new colors next time
    }

    /// <summary>The dark page effect on the page layers (never on the document, its copies or the floating pictures).</summary>
    private void ApplyPageEffect()
    {
        var effect = Theme.PageEffect;
        foreach (var layer in PageLayers()) layer.Effect = effect;
    }

    private IEnumerable<UIElement> PageLayers()
    {
        yield return PageBack;
        yield return PageBorder;
        yield return PageFront;
        yield return HeaderFooterLayer;
        if (_noteLayer != null) yield return _noteLayer;
    }

    private void UpdateThemeUi()
    {
        ThemeGlyph.Text = Theme.IsDark ? "" : "";
        DarkPageButton.IsEnabled = Theme.IsDark;
        DarkPageButton.IsChecked = Theme.DarkPage;
        DarkPageGlyph.Text = Theme.DarkPage ? "" : "";
    }

    private void RebuildPictureTab()
    {
        var old = _pictureTab;
        var index = Ribbon.Items.IndexOf(old);
        var selected = Ribbon.SelectedItem == old;
        var visibility = old.Visibility;
        var previous = _picturePreviousTab;
        BuildPictureTab(); // appends the new tab
        Ribbon.Items.Remove(_pictureTab);
        Ribbon.Items.Remove(old);
        Ribbon.Items.Insert(Math.Max(0, Math.Min(index, Ribbon.Items.Count)), _pictureTab);
        _pictureTab.Visibility = visibility;
        if (selected) Ribbon.SelectedItem = _pictureTab;
        _picturePreviousTab = previous;
        UpdatePictureTab();
    }

    #region Self-test

    partial void SelfTestTheme(Action<string, Func<bool>> step, string folder)
    {
        var startSetting = Theme.Setting;
        var startDarkPage = Theme.DarkPageRequested;
        var settingsBefore = (_settings.Theme, _settings.DarkPage);
        Color C(Brush b) => (b as SolidColorBrush)?.Color ?? Colors.Transparent;
        Color Key(string key) => C(Theme.Brush(key));
        var light = Theme.LightDictionary;
        var dark = Theme.DarkDictionary;
        Color In(ResourceDictionary d, string key) => C(d[key] as Brush);

        step("theme: dark switches ribbon, canvas, status bar and panes", () =>
        {
            SetTheme(Theme.Light);
            UpdateLayout();
            var lightStatus = C(StatusBar.Background);
            var lightCanvas = C(DocScroller.Background);
            var lightNav = C(NavPane.Background);
            SetTheme(Theme.Dark);
            UpdateLayout();
            var ok = Theme.IsDark
                     && C(StatusBar.Background) == In(dark, "StatusBackground") && lightStatus == In(light, "StatusBackground")
                     && C(DocScroller.Background) == In(dark, "CanvasBackground") && lightCanvas != C(DocScroller.Background)
                     && C(NavPane.Background) == In(dark, "PaneBackground") && lightNav != C(NavPane.Background)
                     && C(StylesPane.Background) == In(dark, "PaneBackground")
                     && C(Background) == In(dark, "CanvasBackground")
                     && Key("RibbonBackground") == In(dark, "RibbonBackground") && Key("TabStripBackground") == In(dark, "TabStripBackground")
                     && FindResource(SystemColors.WindowBrushKey) is SolidColorBrush w && w.Color == In(dark, "DialogBackground");
            SetTheme(Theme.Light);
            UpdateLayout();
            return ok && !Theme.IsDark && C(StatusBar.Background) == lightStatus && C(DocScroller.Background) == lightCanvas
                   && C(StylesPane.Background) == In(light, "PaneBackground");
        });

        step("theme: setting persists (settings.json) and system follows Windows app mode", () =>
        {
            SetTheme(Theme.Dark);
            _settings.Save(); // the test data folder
            var saved = AppSettings.Load().Theme == Theme.Dark;
            Theme.SystemLightOverride = () => false; // Windows in dark app mode
            SetTheme(Theme.UseSystem);
            var followsDark = Theme.IsDark && Theme.Setting == Theme.UseSystem;
            Theme.SystemLightOverride = () => true;
            SetTheme(Theme.UseSystem);
            var followsLight = !Theme.IsDark;
            Theme.SystemLightOverride = null;
            var registryRead = Theme.SystemUsesLightTheme() || !Theme.SystemUsesLightTheme(); // read-only, never throws
            SetTheme(Theme.Light);
            _settings.Save();
            return saved && followsDark && followsLight && registryRead && AppSettings.Load().Theme == Theme.Light;
        });

        step("theme: Switch Modes (dark page) never changes the document, its save, print/PDF copy or undo", () =>
        {
            var complex = Path.GetFullPath(Path.Combine(folder, "..", "complex.docx"));
            if (File.Exists(complex)) SetDocument(FileFormats.Load(complex), complex);
            RepaginateNow(true);
            string BodyXml(string file)
            {
                using var pkg = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(file, false);
                return pkg.MainDocumentPart.Document.Body.OuterXml;
            }
            byte[] PrintedPixels()
            {
                var p = CreatePaginator();
                p.ComputePageCount();
                var page = p.GetPage(0);
                var size = page.Size;
                var bmp = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
                var host = new DrawingVisual();
                using (var dc = host.RenderOpen()) dc.DrawRectangle(Brushes.White, null, new Rect(size));
                bmp.Render(host);
                bmp.Render(page.Visual);
                var pixels = new byte[bmp.PixelWidth * bmp.PixelHeight * 4];
                bmp.CopyPixels(pixels, bmp.PixelWidth * 4, 0);
                return pixels;
            }
            var before = Path.Combine(folder, "theme_page_before.docx");
            var after = Path.Combine(folder, "theme_page_after.docx");
            FileFormats.Save(Editor.Document, _page, before, _sourcePackage, _sections, _review);
            var printedBefore = PrintedPixels();
            var canUndo = Editor.CanUndo;
            var text = DocHelpers.PlainText(Editor.Document);
            var fgBefore = Editor.Document.Foreground;
            SetTheme(Theme.Dark);
            SetDarkPage(true);
            UpdateLayout();
            var effectOn = Theme.DarkPage && PageBorder.Effect is DarkPageEffect && PageBack.Effect != null && PageFront.Effect != null
                           && _frontPictures.Effect == null && Editor.Effect == null && CommentsPane.Effect == null;
            SaveScreenshotTo(Path.Combine(folder, "theme_dark_page.png"));
            FileFormats.Save(Editor.Document, _page, after, _sourcePackage, _sections, _review);
            var printedAfter = PrintedPixels();
            var same = BodyXml(before) == BodyXml(after) && printedBefore.AsSpan().SequenceEqual(printedAfter)
                       && Editor.CanUndo == canUndo && DocHelpers.PlainText(Editor.Document) == text && Editor.Document.Foreground == fgBefore;
            SetDarkPage(false);
            var effectOff = PageBorder.Effect == null && PageBack.Effect == null;
            SetTheme(Theme.Light);
            var lightHidesDarkPage = !Theme.DarkPage;
            File.Delete(before);
            File.Delete(after);
            return effectOn && same && effectOff && lightHidesDarkPage;
        });

        step("theme: every ribbon tab, backstage page, Options and the main dialogs render in dark (tests\\out\\theme_dark_*.png)", () =>
        {
            SetTheme(Theme.Dark);
            var failures = new List<string>();
            var contextual = Ribbon.Items.OfType<TabItem>().Where(t => t.Visibility != Visibility.Visible).ToList();
            foreach (var t in contextual) t.Visibility = Visibility.Visible;
            var selectedBefore = Ribbon.SelectedItem;
            foreach (TabItem tab in Ribbon.Items)
            {
                var name = (tab.Header as string ?? "tab").Replace(" ", "").Replace("&", "");
                try
                {
                    Ribbon.SelectedItem = tab;
                    UpdateLayout();
                    SaveScreenshotTo(Path.Combine(folder, $"theme_dark_{name.ToLowerInvariant()}.png"));
                }
                catch (Exception ex) { failures.Add($"{name}: {ex.Message}"); }
            }
            foreach (var t in contextual) t.Visibility = Visibility.Collapsed;
            Ribbon.SelectedItem = selectedBefore is TabItem { Visibility: Visibility.Visible } ? selectedBefore : Ribbon.Items[0];
            foreach (var page in new[] { "Home", "New", "Open", "Info", "SaveAs", "Print", "Export", "About" })
            {
                try
                {
                    ShowBackstagePage(page);
                    UpdateLayout();
                    SaveScreenshotTo(Path.Combine(folder, $"theme_dark_backstage_{page.ToLowerInvariant()}.png"));
                }
                catch (Exception ex) { failures.Add($"backstage {page}: {ex.Message}"); }
            }
            CloseBackstage();
            try
            {
                var navBefore = NavPaneCheck.IsChecked;
                NavPaneCheck.IsChecked = true;
                RefreshNavigation();
                SetStylesPane(true);
                ShowSpellingPane();
                UpdateLayout();
                SaveScreenshotTo(Path.Combine(folder, "theme_dark_panes.png"));
                CloseSpellingPane();
                SetStylesPane(false);
                NavPaneCheck.IsChecked = navBefore;
            }
            catch (Exception ex) { failures.Add("panes: " + ex.Message); }
            try
            {
                Editor_ContextMenuOpening(Editor, null);
                var menu = Editor.ContextMenu;
                menu.PlacementTarget = Editor;
                menu.IsOpen = true;
                menu.UpdateLayout();
                SaveElement(menu, Path.Combine(folder, "theme_dark_contextmenu.png"), menu.Background);
                menu.IsOpen = false;
            }
            catch (Exception ex) { failures.Add("context menu: " + ex.Message); }
            var dialogs = new List<(string, Window)> { ("options", CreateOptionsDialog("General")) };
            try { dialogs.AddRange(CreateDialogsForScreenshot().Take(4)); } catch (Exception ex) { failures.Add("dialogs: " + ex.Message); }
            foreach (var (name, dlg) in dialogs)
            {
                try
                {
                    dlg.Owner = this;
                    dlg.ShowActivated = false;
                    dlg.Show();
                    dlg.UpdateLayout();
                    SaveElement((FrameworkElement)dlg.Content, Path.Combine(folder, $"theme_dark_dialog_{name}.png"), dlg.Background);
                }
                catch (Exception ex) { failures.Add($"dialog {name}: {ex.Message}"); }
                finally { dlg.Close(); }
            }
            SetTheme(Theme.Light);
            if (failures.Count > 0) File.WriteAllLines(Path.Combine(folder, "theme_failures.txt"), failures);
            return failures.Count == 0 && File.Exists(Path.Combine(folder, "theme_dark_home.png"));
        });

        step("theme: text/background contrast is at least 4.5:1 in both themes", () =>
        {
            var pairs = new[]
            {
                ("TextBrush", "RibbonBackground"), ("TextBrush", "TabStripBackground"), ("SubtleTextBrush", "RibbonBackground"),
                ("AccentBrush", "TabStripBackground"), ("AccentBrush", "RibbonBackground"), ("TextBrush", "HoverBackground"),
                ("TextBrush", "CheckedBackground"), ("StatusForeground", "StatusBackground"), ("TextBrush", "PaneBackground"),
                ("SubtleTextBrush", "PaneBackground"), ("TextBrush", "DialogBackground"), ("SubtleTextBrush", "DialogBackground"),
                ("TextBrush", "DialogPanelBackground"), ("TextBrush", "MenuBackground"), ("TextBrush", "MenuHover"),
                ("TextBrush", "InputBackground"), ("TextBrush", "ToolTipBackground"), ("ContextualTabBrush", "ContextualTabBackground"),
                ("BackstageNavText", "BackstageNavBackground"), ("BackstageNavText", "BackstageNavHover"), ("BackstageNavText", "BackstageNavSelected"),
                ("TextBrush", "BackstageBackground"), ("SubtleTextBrush", "BackstageBackground"), ("AccentBrush", "BackstageBackground"),
                ("TextBrush", "BackstageHover"), ("TextBrush", "BackstageSelectedRow"), ("InfoBarText", "InfoBarWarnBackground"),
                ("InfoBarText", "InfoBarInfoBackground"), ("FileButtonForeground", "AccentFillBrush"), ("RulerTick", "RulerTextArea"),
                ("ErrorTextBrush", "DialogBackground"), ("TextBrush", "SelectedRowBackground"), ("TextBrush", "RowHoverBackground"),
                ("TextBrush", "ControlBackground"), ("TextBrush", "ControlHover"),
            };
            var bad = new List<string>();
            foreach (var (name, d) in new[] { ("light", light), ("dark", dark) })
                foreach (var (fg, bg) in pairs)
                {
                    var ratio = Theme.Contrast(In(d, fg), In(d, bg));
                    if (ratio < 4.5) bad.Add($"{name} {fg}/{bg} {ratio:F2}");
                }
            // Dark page: black text on white paper as shown.
            var pageRatio = Theme.Contrast(Theme.DarkPageColor(Colors.Black), Theme.DarkPageColor(Colors.White));
            if (pageRatio < 4.5) bad.Add($"dark page {pageRatio:F2}");
            if (bad.Count > 0) File.WriteAllLines(Path.Combine(folder, "theme_contrast.txt"), bad);
            return bad.Count == 0;
        });

        // Back to how the run started.
        Theme.SystemLightOverride = null;
        SetDarkPage(startDarkPage);
        SetTheme(startSetting);
        (_settings.Theme, _settings.DarkPage) = settingsBefore;
    }

    private void SaveScreenshotTo(string path) => SaveElement((FrameworkElement)Content, path, Background);

    private static void SaveElement(FrameworkElement root, string path, Brush background = null)
    {
        root.UpdateLayout();
        var dpi = VisualTreeHelper.GetDpi(root);
        var bmp = new RenderTargetBitmap(Math.Max(1, (int)(root.ActualWidth * dpi.DpiScaleX)), Math.Max(1, (int)(root.ActualHeight * dpi.DpiScaleY)),
            dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        if (background != null)
        {
            var under = new DrawingVisual();
            using (var dc = under.RenderOpen()) dc.DrawRectangle(background, null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
            bmp.Render(under);
        }
        bmp.Render(root);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(path);
        enc.Save(fs);
    }

    #endregion
}
