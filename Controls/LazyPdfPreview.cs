using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace OpenPage.Controls;

/// <summary>A paginator over a PDF that can render pages for the preview at screen resolution, off the UI thread
/// (print still goes through DocumentPaginator.GetPage at full resolution).</summary>
public interface ILazyPagePaginator : IDisposable
{
    int PageCount { get; }
    /// <summary>Page size in DIPs (known up front, no rendering).</summary>
    Size SizeOf(int index);
    /// <summary>Renders a page at <paramref name="scale"/> pixels per DIP; thread-safe; null when disposed.</summary>
    BitmapSource RenderPreview(int index, double scale);
}

/// <summary>Renders and caches preview pages in the background. Dispose cancels pending renders.</summary>
public sealed class LazyPdfPreview : IDisposable
{
    public const double PreviewScale = 1.25; // 120 dpi: sharp on screen, a fraction of the 200 dpi print cost
    private const int MaxCached = 12;

    private readonly ILazyPagePaginator _paginator;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly CancellationTokenSource _cts = new();
    private readonly Dictionary<int, BitmapSource> _cache = new();
    private readonly List<int> _order = new();
    private readonly Dictionary<int, List<Action<BitmapSource>>> _pending = new();
    private bool _disposed;

    public LazyPdfPreview(ILazyPagePaginator paginator) { _paginator = paginator; }

    public ILazyPagePaginator Paginator => _paginator;
    public int PageCount => _paginator.PageCount;

    /// <summary>Calls back on the UI thread with the page (null if it couldn't be rendered); at once when cached.</summary>
    public void Request(int index, Action<BitmapSource> done)
    {
        if (_disposed) return;
        if (_cache.TryGetValue(index, out var hit)) { done(hit); return; }
        if (_pending.TryGetValue(index, out var waiting)) { waiting.Add(done); return; }
        _pending[index] = new List<Action<BitmapSource>> { done };
        var ct = _cts.Token;
        Task.Run(() =>
        {
            if (ct.IsCancellationRequested) return;
            BitmapSource bmp = null;
            try { bmp = _paginator.RenderPreview(index, PreviewScale); } catch (Exception) { }
            if (ct.IsCancellationRequested) return;
            _dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                if (_disposed) return;
                if (bmp != null)
                {
                    _cache[index] = bmp;
                    _order.Remove(index);
                    _order.Add(index);
                    if (_order.Count > MaxCached) { _cache.Remove(_order[0]); _order.RemoveAt(0); }
                }
                if (_pending.Remove(index, out var list)) foreach (var cb in list) cb(bmp);
            });
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        _pending.Clear();
        _cache.Clear();
        var p = _paginator;
        Task.Run(p.Dispose); // waits for a render in progress (the paginator serializes its document)
    }
}

/// <summary>One page in the preview: white paper with "Rendering..." until the bitmap arrives.</summary>
public sealed class LazyPageView : FrameworkElement
{
    private readonly LazyPdfPreview _preview;
    private readonly int _index;
    private readonly Size _size;
    private BitmapSource _image;
    private bool _requested, _failed;

    public LazyPageView(LazyPdfPreview preview, int index)
    {
        _preview = preview;
        _index = index;
        _size = preview.Paginator.SizeOf(index);
        Width = _size.Width;
        Height = _size.Height;
        Loaded += (_, _) => Fetch();
        Unloaded += (_, _) => { _image = null; _requested = false; }; // pages scrolled away give their bitmap back
    }

    /// <summary>True once the page's bitmap has arrived.</summary>
    public int PageIndex => _index;
    public bool HasImage => _image != null;

    private void Fetch()
    {
        if (_requested || _image != null) return;
        _requested = true;
        _preview.Request(_index, bmp =>
        {
            _image = bmp;
            _failed = bmp == null;
            InvalidateVisual();
        });
    }

    protected override void OnRender(DrawingContext dc)
    {
        var rect = new Rect(_size);
        dc.DrawRectangle(Brushes.White, null, rect);
        if (_image != null) { dc.DrawImage(_image, rect); return; }
        var text = new FormattedText(_failed ? "This page couldn't be shown." : "Rendering...", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface("Segoe UI"), 20, Brushes.Gray, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        dc.DrawText(text, new Point((_size.Width - text.Width) / 2, (_size.Height - text.Height) / 2));
    }
}
