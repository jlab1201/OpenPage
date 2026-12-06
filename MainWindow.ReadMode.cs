using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using OpenPage.Controls;
using OpenPage.Document;

namespace OpenPage;

/*
 * Read Mode (View > Read Mode, F11): full screen, pages only. Works for documents (Print Layout) and for PDFs opened with Edit as PDF.
 * Hidden while on: ribbon, info bar, status bar, rulers, navigation / styles / task panes, comments pane. The editor (or PdfView.ReadOnly)
 * is read-only. A small bar fades in near the top edge (page X of Y, zoom, fit width, Exit) and hides again after ~2 s.
 * Esc / F11 exit; PgUp/PgDn/Space/arrows/Home/End scroll; Ctrl+wheel and Ctrl+plus/minus zoom. Everything changed on entry is saved in
 * _rm* fields and put back on exit (window state / style / resize mode, visibilities, pane widths, zoom, scroll offset).
 * Hooks in MainWindow.xaml.cs: InitReadMode() in the constructor (before Closing += Window_Closing) and ReadModeKey at the top of Window_PreviewKeyDown.
 */
public partial class MainWindow
{
    private bool _readMode;
    private WindowState _rmState;
    private WindowStyle _rmStyle;
    private ResizeMode _rmResize;
    private Visibility _rmRibbon, _rmInfo, _rmStatus, _rmHRuler, _rmVRuler, _rmNav, _rmStyles, _rmTask, _rmComments;
    private GridLength _rmNavW, _rmTaskW, _rmStylesW, _rmStatusH;
    private double _rmZoom, _rmScroll;
    private bool _rmEditorReadOnly, _rmPdfEditText, _rmPdfAddText;
    private Border _readBar;
    private TextBlock _readPage;
    private DispatcherTimer _readHide;

    /// <summary>True while Read Mode is on.</summary>
    public bool IsReadMode => _readMode;

    private void InitReadMode()
    {
        Closing += (_, _) => { if (_readMode) ExitReadMode(); }; // the session file must not remember the full-screen state
        PreviewMouseMove += (_, e) =>
        {
            if (!_readMode) return;
            if (e.GetPosition(this).Y <= 56) ShowReadBar();
        };
        _readHide = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _readHide.Tick += (_, _) =>
        {
            if (_readBar != null && _readBar.IsMouseOver) return; // stays while the pointer is on it
            _readHide.Stop();
            FadeReadBar(false);
        };
    }

    private void ReadMode_Click(object sender, RoutedEventArgs e) { if (_readMode) ExitReadMode(); else EnterReadMode(); }

    private Button ReadBarButton(string text, string tip, RoutedEventHandler click)
    {
        var b = new Button { Content = text, ToolTip = tip, Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(2, 0, 2, 0), MinWidth = 30, Focusable = false, Cursor = Cursors.Hand };
        b.SetResourceReference(Control.ForegroundProperty, "TextBrush");
        b.SetResourceReference(Control.BackgroundProperty, "PaneBackground");
        b.SetResourceReference(Control.BorderBrushProperty, "RibbonBorder");
        b.Click += click;
        return b;
    }

    private void BuildReadBar()
    {
        if (_readBar != null) return;
        _readPage = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 12, 0), MinWidth = 90, TextAlignment = TextAlignment.Center };
        _readPage.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(_readPage);
        row.Children.Add(ReadBarButton("−", "Zoom Out", ZoomOut_Click));
        row.Children.Add(ReadBarButton("+", "Zoom In", ZoomIn_Click));
        row.Children.Add(ReadBarButton("Fit width", "Zoom so the page fills the window width", PageWidth_Click));
        row.Children.Add(ReadBarButton("Exit Read Mode", "Exit Read Mode (Esc)", (_, _) => ExitReadMode()));
        _readBar = new Border
        {
            Child = row, Padding = new Thickness(8, 6, 8, 6), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(0, 0, 8, 8),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, Opacity = 0, IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 8, ShadowDepth = 2, Opacity = 0.25 },
        };
        _readBar.SetResourceReference(Border.BackgroundProperty, "PaneBackground");
        _readBar.SetResourceReference(Border.BorderBrushProperty, "RibbonBorder");
        Grid.SetRowSpan(_readBar, 4);
        Panel.SetZIndex(_readBar, 90);
        Root.Children.Add(_readBar);
    }

    private void ShowReadBar() { FadeReadBar(true); _readHide.Stop(); _readHide.Start(); }

    private void FadeReadBar(bool show)
    {
        if (_readBar == null) return;
        if (show) { _readBar.Visibility = Visibility.Visible; _readBar.IsHitTestVisible = true; UpdateReadPage(); }
        else _readBar.IsHitTestVisible = false;
        var anim = new DoubleAnimation(show ? 1 : 0, TimeSpan.FromMilliseconds(show ? 120 : 350));
        if (!show) anim.Completed += (_, _) => { if (_readBar.Opacity == 0 && !_readBar.IsHitTestVisible) _readBar.Visibility = Visibility.Collapsed; };
        _readBar.BeginAnimation(OpacityProperty, anim);
    }

    private void UpdateReadPage()
    {
        if (_readPage == null) return;
        if (_pdfEdit != null) { _readPage.Text = $"Page {PdfView.CurrentPage + 1} of {_pdfEdit.PageCount}"; return; }
        var total = Math.Max(1, _pages.Count);
        var top = Editor.TranslatePoint(new Point(0, 0), DocScroller).Y;
        var page = _pages.Count == 0 ? 0 : PageIndexAt((DocScroller.ViewportHeight / 2 - top) / _zoom);
        _readPage.Text = $"Page {Math.Clamp(page + 1, 1, total)} of {total}";
    }

    private void ReadScrollChanged(object sender, EventArgs e) => UpdateReadPage();

    private double ReadOffset => _pdfEdit != null ? PdfView.VerticalOffset : DocScroller.VerticalOffset;
    private double ReadViewport => _pdfEdit != null ? PdfView.ViewportHeight : DocScroller.ViewportHeight;
    private void ReadScrollTo(double y)
    {
        y = Math.Max(0, y);
        if (_pdfEdit != null) PdfView.ScrollToOffset(y); else DocScroller.ScrollToVerticalOffset(y);
    }

    public void EnterReadMode()
    {
        if (_readMode || IsBackstageOpen || _pdfConverting || _pdfBusy) return;
        if (IsEditingHeaderFooter) { Flash("Finish editing the header or footer first."); return; }
        if (_pdfEdit != null) { PdfView.EndEdit(commit: true); PdfView.HideFind(); PdfView.Select(-1); }
        BuildReadBar();
        _rmState = WindowState; _rmStyle = WindowStyle; _rmResize = ResizeMode;
        _rmRibbon = Ribbon.Visibility; _rmInfo = InfoBar.Visibility; _rmStatus = StatusBar.Visibility;
        _rmHRuler = HRulerBar.Visibility; _rmVRuler = VRuler.Visibility;
        _rmNav = NavPane.Visibility; _rmStyles = StylesPane.Visibility; _rmTask = TaskPaneHost.Visibility; _rmComments = CommentsPane.Visibility;
        _rmNavW = NavColumn.Width; _rmTaskW = TaskPaneColumn.Width; _rmStylesW = StylesPaneColumn.Width; _rmStatusH = Root.RowDefinitions[3].Height;
        _rmZoom = _zoom; _rmScroll = ReadOffset;
        _rmEditorReadOnly = Editor.IsReadOnly; _rmPdfEditText = PdfView.EditTextMode; _rmPdfAddText = PdfView.AddTextMode;
        _readMode = true;

        Editor.IsReadOnly = true;
        PdfView.ReadOnly = true;
        PdfView.EditTextMode = false; PdfView.AddTextMode = false;
        Ribbon.Visibility = InfoBar.Visibility = StatusBar.Visibility = Visibility.Collapsed;
        Root.RowDefinitions[3].Height = new GridLength(0);
        HRulerBar.Visibility = VRuler.Visibility = Visibility.Collapsed;
        NavPane.Visibility = StylesPane.Visibility = TaskPaneHost.Visibility = CommentsPane.Visibility = Visibility.Collapsed;
        NavColumn.Width = TaskPaneColumn.Width = StylesPaneColumn.Width = new GridLength(0);

        if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal; // so the borderless maximize below covers the taskbar
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        WindowState = WindowState.Maximized;

        DocScroller.ScrollChanged += ReadScrollChanged;
        PdfView.PageStatusChanged += UpdateReadPage;
        Keyboard.ClearFocus();
        if (_pdfEdit != null) PdfView.Focus(); else DocScroller.Focus();
        UpdateLayout();
        ReadScrollTo(_rmScroll);
        ShowReadBar();
    }

    public void ExitReadMode()
    {
        if (!_readMode) return;
        _readMode = false;
        DocScroller.ScrollChanged -= ReadScrollChanged;
        PdfView.PageStatusChanged -= UpdateReadPage;
        _readHide.Stop();
        _readBar.BeginAnimation(OpacityProperty, null);
        _readBar.Opacity = 0; _readBar.IsHitTestVisible = false; _readBar.Visibility = Visibility.Collapsed;

        WindowState = WindowState.Normal;
        WindowStyle = _rmStyle;
        ResizeMode = _rmResize;
        WindowState = _rmState;

        Ribbon.Visibility = _rmRibbon; InfoBar.Visibility = _rmInfo; StatusBar.Visibility = _rmStatus;
        Root.RowDefinitions[3].Height = _rmStatusH;
        HRulerBar.Visibility = _rmHRuler; VRuler.Visibility = _rmVRuler;
        NavPane.Visibility = _rmNav; StylesPane.Visibility = _rmStyles; TaskPaneHost.Visibility = _rmTask; CommentsPane.Visibility = _rmComments;
        NavColumn.Width = _rmNavW; TaskPaneColumn.Width = _rmTaskW; StylesPaneColumn.Width = _rmStylesW;
        Editor.IsReadOnly = _rmEditorReadOnly;
        PdfView.ReadOnly = false;
        PdfView.EditTextMode = _rmPdfEditText; PdfView.AddTextMode = _rmPdfAddText;
        if (Math.Abs(_zoom - _rmZoom) > 1e-6) SetZoom(_rmZoom);
        UpdateLayout();
        ReadScrollTo(_rmScroll);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => { if (!_readMode) { ReadScrollTo(_rmScroll); UpdateRulers(); } }));
        if (_pdfEdit != null) PdfView.Focus(); else Editor.Focus();
    }

    /// <summary>F11 anywhere; in Read Mode all keys are handled here (reading keys scroll, the rest are swallowed). True: handled.</summary>
    private bool ReadModeKey(KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var mods = Keyboard.Modifiers;
        if (key == Key.F11 && mods == ModifierKeys.None) { if (_readMode) ExitReadMode(); else EnterReadMode(); return true; }
        if (!_readMode) return false;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt or Key.DeadCharProcessed) return true;
        if (key == Key.Escape && mods == ModifierKeys.None) { ExitReadMode(); return true; }
        double page = Math.Max(40, ReadViewport * 0.9);
        if (mods == ModifierKeys.Control)
        {
            if (key is Key.OemPlus or Key.Add) { ZoomIn_Click(null, null); return true; }
            if (key is Key.OemMinus or Key.Subtract) { ZoomOut_Click(null, null); return true; }
            if (key is Key.D0 or Key.NumPad0) { Zoom100_Click(null, null); return true; }
            if (key is Key.C or Key.A) return false; // copy / select all stay available
            return true;
        }
        if (mods != ModifierKeys.None && mods != ModifierKeys.Shift) return true;
        switch (key)
        {
            case Key.PageDown: ReadScrollTo(ReadOffset + page); break;
            case Key.PageUp: ReadScrollTo(ReadOffset - page); break;
            case Key.Space: ReadScrollTo(ReadOffset + (mods == ModifierKeys.Shift ? -page : page)); break;
            case Key.Down: ReadScrollTo(ReadOffset + 60); break;
            case Key.Up: ReadScrollTo(ReadOffset - 60); break;
            case Key.Right: ReadScrollTo(ReadOffset + page); break; // next screen of pages
            case Key.Left: ReadScrollTo(ReadOffset - page); break;
            case Key.Home: ReadScrollTo(0); break;
            case Key.End: ReadScrollTo(1e9); break;
        }
        UpdateReadPage();
        return true;
    }

    // ---------------------------------------------------------------- self-test (group "readmode")

    partial void SelfTestReadMode(Action<string, Func<bool>> step, string folder)
    {
        string Find(params string[] rel)
        {
            for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            {
                var p = Path.Combine(new[] { d.FullName }.Concat(rel).ToArray());
                if (File.Exists(p)) return p;
            }
            return null;
        }
        void Pump() { Dispatcher.Invoke(DispatcherPriority.Background, new Action(() => { })); UpdateLayout(); }
        bool Hidden(UIElement u) => u.Visibility != Visibility.Visible;
        bool Clean() => !_readMode && Ribbon.IsVisible && StatusBar.IsVisible && WindowStyle == WindowStyle.SingleBorderWindow && ResizeMode == ResizeMode.CanResize
                        && Root.RowDefinitions[3].Height.Value == 26 && !Editor.IsReadOnly && !PdfView.ReadOnly;
        bool HiddenAll() => Hidden(Ribbon) && Hidden(StatusBar) && Hidden(HRulerBar) && Hidden(VRuler) && Hidden(NavPane) && Hidden(StylesPane) && Hidden(CommentsPane)
                            && Root.RowDefinitions[3].Height.Value == 0 && WindowStyle == WindowStyle.None && WindowState == WindowState.Maximized;
        KeyEventArgs K(Key k) => new(Keyboard.PrimaryDevice, PresentationSource.FromVisual(this), Environment.TickCount, k) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        void Shot(string name)
        {
            try
            {
                var dir = Path.Combine(folder, "readmode"); Directory.CreateDirectory(dir);
                var rtb = new RenderTargetBitmap((int)Root.ActualWidth, (int)Root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                rtb.Render(Root);
                var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(rtb));
                using var fs = File.Create(Path.Combine(dir, name)); enc.Save(fs);
            }
            catch { }
        }

        var docx = Find("tests", "complex.docx");
        var pdf = Find("tests", "fixtures", "pdf_30pages_sections.pdf");
        if (docx == null || pdf == null) { step("read mode: test files found", () => false); return; }

        step("read mode: document, enter hides ribbon / status bar / rulers / panes and goes full screen", () =>
        {
            OpenFile(docx);
            WindowState = WindowState.Normal; WindowStyle = WindowStyle.SingleBorderWindow; ResizeMode = ResizeMode.CanResize;
            Pump();
            SetZoom(0.8);
            EnterReadMode(); Pump();
            var ok = _readMode && HiddenAll() && _readBar.Visibility == Visibility.Visible;
            Shot("readmode_docx.png");
            return ok;
        });
        step("read mode: document is read-only and typing keys are blocked", () =>
        {
            var before = DocHelpers.PlainText(Editor.Document);
            var swallowed = ReadModeKey(K(Key.A));
            return Editor.IsReadOnly && swallowed && !EditingCommands.EnterParagraphBreak.CanExecute(null, Editor) && !ApplicationCommands.Cut.CanExecute(null, Editor) && DocHelpers.PlainText(Editor.Document) == before;
        });
        step("read mode: page down scrolls, zoom keys work, page indicator reads Page X of Y", () =>
        {
            DocScroller.ScrollToVerticalOffset(0); Pump();
            ReadModeKey(K(Key.PageDown));
            Pump();
            var moved = DocScroller.VerticalOffset > 50 || DocScroller.ScrollableHeight < 50;
            var z = _zoom; ZoomIn_Click(null, null); var zoomed = _zoom > z;
            UpdateReadPage();
            return moved && zoomed && _readPage.Text.StartsWith("Page ") && _readPage.Text.Contains(" of ");
        });
        step("read mode: document exit restores window, ribbon, status bar, zoom and edit state", () =>
        {
            ExitReadMode(); Pump();
            return Clean() && Math.Abs(_zoom - 0.8) < 1e-6 && WindowState == WindowState.Normal;
        });
        step("read mode: F11 toggles, Esc exits, and a Maximized window comes back Maximized", () =>
        {
            WindowState = WindowState.Maximized; Pump();
            var on = ReadModeKey(K(Key.F11)) && _readMode;
            var esc = ReadModeKey(K(Key.Escape)) && !_readMode;
            var back = WindowState == WindowState.Maximized && WindowStyle == WindowStyle.SingleBorderWindow && Ribbon.IsVisible;
            var on2 = ReadModeKey(K(Key.F11)) && _readMode;
            var off = ReadModeKey(K(Key.F11)) && !_readMode;
            WindowState = WindowState.Normal; Pump();
            return on && esc && back && on2 && off && Clean();
        });
        step("read mode: PDF enter hides the UI, blocks editing, scrolls, and exit restores the edit tools", () =>
        {
            if (!OpenPdfForEditing(pdf)) return false;
            Pump();
            var tool = PdfView.EditTextMode;
            EnterReadMode(); Pump();
            var ok = _readMode && _pdfEdit != null && HiddenAll() && PdfView.ReadOnly && !PdfView.EditTextMode && !PdfView.IsEditing;
            ReadModeKey(K(Key.PageDown));
            Pump();
            ok &= PdfView.VerticalOffset > 50;
            bool Centered() { Pump(); var c = PdfView.CenterCheck(); return c is { } t && Math.Abs(t.Page - t.Viewport) < 4; }
            ok &= Centered();
            ZoomIn_Click(null, null); ok &= Centered();
            ZoomOut_Click(null, null); ZoomOut_Click(null, null); ok &= Centered();
            PageWidth_Click(null, null); ok &= Centered();
            ZoomOut_Click(null, null); ok &= Centered();
            UpdateReadPage();
            ok &= _readPage.Text.StartsWith("Page ") && _readPage.Text.EndsWith(" of 30");
            Shot("readmode_pdf.png");
            ExitReadMode(); Pump();
            return ok && Clean() && PdfView.EditTextMode == tool && WindowState == WindowState.Normal;
        });
    }
}
