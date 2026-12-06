using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace OpenPage.Controls;

/// <summary>Word's "Pages:" box: "1-3,5", "7-" (to the end), "2, 4, 6".</summary>
public static class PrintPageRange
{
    /// <summary>The 1-based pages in the order given (duplicates dropped); null with an error message when invalid.</summary>
    public static List<int> Parse(string text, int pageCount, out string error)
    {
        error = null;
        var pages = new List<int>();
        if (string.IsNullOrWhiteSpace(text)) { error = "Type the pages to print, for example 1-3,5."; return null; }
        foreach (var raw in text.Split(new[] { ',', ';' }, StringSplitOptions.None))
        {
            var part = raw.Trim();
            if (part.Length == 0) continue;
            int from, to;
            var dash = part.IndexOfAny(new[] { '-', '–' });
            if (dash < 0)
            {
                if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out from)) { error = $"\"{part}\" isn't a page number."; return null; }
                to = from;
            }
            else
            {
                var a = part[..dash].Trim();
                var b = part[(dash + 1)..].Trim();
                if (!int.TryParse(a, NumberStyles.None, CultureInfo.InvariantCulture, out from)) { error = $"\"{part}\" isn't a page range."; return null; }
                if (b.Length == 0) to = pageCount;
                else if (!int.TryParse(b, NumberStyles.None, CultureInfo.InvariantCulture, out to)) { error = $"\"{part}\" isn't a page range."; return null; }
            }
            if (from < 1 || to < from) { error = $"\"{part}\" isn't a valid page range."; return null; }
            if (from > pageCount) { error = $"The document has {pageCount} page{(pageCount == 1 ? "" : "s")}; there is no page {from}."; return null; }
            to = Math.Min(to, pageCount);
            for (int p = from; p <= to; p++) if (!pages.Contains(p)) pages.Add(p);
        }
        if (pages.Count == 0) { error = "Type the pages to print, for example 1-3,5."; return null; }
        return pages;
    }
}

/// <summary>Some pages of another paginator (print a page range).</summary>
public sealed class SubsetPaginator : DocumentPaginator
{
    private readonly DocumentPaginator _inner;
    private readonly IReadOnlyList<int> _pages; // 0-based

    public SubsetPaginator(DocumentPaginator inner, IReadOnlyList<int> zeroBasedPages)
    {
        _inner = inner;
        _pages = zeroBasedPages;
    }

    public override DocumentPage GetPage(int pageNumber) => pageNumber < _pages.Count ? _inner.GetPage(_pages[pageNumber]) : DocumentPage.Missing;
    public override bool IsPageCountValid => true;
    public override int PageCount => _pages.Count;
    public override Size PageSize { get => _inner.PageSize; set => _inner.PageSize = value; }
    public override IDocumentPaginatorSource Source => _inner.Source;
}

/// <summary>The live preview on File › Print: one page at a time, fit to the pane, with page navigation.</summary>
public class PrintPreviewPane : DockPanel
{
    private DocumentPaginator _paginator;
    private readonly Dictionary<int, FrameworkElement> _hosts = new();
    private LazyPdfPreview _lazy; // PDF pages render in the background at screen resolution // a page visual can only have one host
    private int _index;
    private readonly Border _page = new()
    {
        Background = Brushes.White,
        Effect = new DropShadowEffect { BlurRadius = 10, ShadowDepth = 1, Opacity = 0.25 },
    };
    private readonly TextBox _number = new() { Width = 36, Height = 22, VerticalContentAlignment = VerticalAlignment.Center, HorizontalContentAlignment = HorizontalAlignment.Center };
    private readonly TextBlock _of = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 10, 0) };

    public int PageCount => _paginator?.PageCount ?? 0;
    public int CurrentPage => _index + 1;

    public PrintPreviewPane()
    {
        SetResourceReference(BackgroundProperty, "CanvasBackground"); // theme canvas around the (white) printed page
        var bar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 8) };
        var prev = NavButton("", "Previous Page", () => Show(_index - 1));
        var next = NavButton("", "Next Page", () => Show(_index + 1));
        bar.Children.Add(prev);
        bar.Children.Add(_number);
        bar.Children.Add(_of);
        bar.Children.Add(next);
        _number.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            if (int.TryParse(_number.Text, out var n)) Show(n - 1);
            e.Handled = true;
        };
        SetDock(bar, Dock.Bottom);
        Children.Add(bar);
        var box = new Viewbox { Stretch = Stretch.Uniform, StretchDirection = StretchDirection.Both, Margin = new Thickness(28, 24, 28, 6), Child = _page };
        Children.Add(box);
        PreviewMouseWheel += (_, e) => { Show(_index + (e.Delta < 0 ? 1 : -1)); e.Handled = true; };
    }

    private static Button NavButton(string glyph, string tip, Action click)
    {
        var b = BackstageView.Flat(new TextBlock { Text = glyph, FontFamily = BackstageView.IconFont, FontSize = 12 }, new Thickness(8, 5, 8, 5));
        b.ToolTip = tip;
        b.Click += (_, _) => click();
        return b;
    }

    /// <summary>Shows the pages of a paginator made for this preview (its page visuals get hosted here).</summary>
    public void SetPaginator(DocumentPaginator paginator, int startPage = 0)
    {
        _lazy?.Dispose();
        _lazy = paginator is ILazyPagePaginator lazy ? new LazyPdfPreview(lazy) : null;
        _paginator = paginator;
        _hosts.Clear();
        paginator.ComputePageCount();
        Show(startPage);
    }

    /// <summary>Cancels pending renders and releases the PDF (the backstage closed).</summary>
    public void Release()
    {
        _lazy?.Dispose();
        _lazy = null;
        _paginator = null;
        _hosts.Clear();
        _page.Child = null;
    }

    public void Show(int index)
    {
        if (_paginator == null) return;
        var count = Math.Max(1, _paginator.PageCount);
        _index = Math.Clamp(index, 0, count - 1);
        _number.Text = (_index + 1).ToString(CultureInfo.CurrentCulture);
        _of.Text = $"of {count}";
        if (_lazy != null)
        {
            if (_paginator.PageCount == 0) { _page.Child = null; return; }
            var size = _lazy.Paginator.SizeOf(_index);
            _page.Width = size.Width;
            _page.Height = size.Height;
            _page.Child = null;
            if (!_hosts.TryGetValue(_index, out var lazyHost)) _hosts[_index] = lazyHost = new LazyPageView(_lazy, _index);
            _page.Child = lazyHost;
            return;
        }
        var page = _paginator.PageCount > 0 ? _paginator.GetPage(_index) : null;
        if (page?.Visual == null) { _page.Child = null; return; }
        _page.Width = page.Size.Width;
        _page.Height = page.Size.Height;
        _page.Child = null;
        if (!_hosts.TryGetValue(_index, out var host)) _hosts[_index] = host = new VisualHost(page.Visual);
        _page.Child = host;
    }
}
