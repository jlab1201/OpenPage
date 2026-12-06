using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows.Media;
using OpenPage.Controls;

using OpenPage.Services;

namespace OpenPage.Dialogs;

/// <summary>Read-only view of the pages exactly as they print (same paginator as Print/PDF, headers and footers included).</summary>
public class PrintPreviewWindow : Window
{
    public event Action PrintRequested;
    private readonly LazyPdfPreview _lazy;

    public PrintPreviewWindow(DocumentPaginator paginator, string name)
    {
        Title = $"Print Preview - {name}";
        Width = 1000;
        Height = 800;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FontFamily = new FontFamily("Segoe UI");
        SetResourceReference(BackgroundProperty, "CanvasBackground"); // theme (Services/Theme.cs)

        var print = new Button { Content = "Print...", Style = (Style)Application.Current.FindResource("DialogButton") };
        print.Click += (_, _) => { Close(); PrintRequested?.Invoke(); };
        var close = new Button { Content = "Close", IsCancel = true, Style = (Style)Application.Current.FindResource("DialogButton") };
        close.Click += (_, _) => Close();

        var bar = new DockPanel { LastChildFill = false }.Bind(Panel.BackgroundProperty, "DialogBackground");
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(10, 8, 10, 8) };
        buttons.Children.Add(print);
        buttons.Children.Add(close);
        DockPanel.SetDock(buttons, Dock.Right);
        bar.Children.Add(buttons);
        paginator.ComputePageCount();
        bar.Children.Add(new TextBlock
        {
            Text = $"{paginator.PageCount} page{(paginator.PageCount == 1 ? "" : "s")}. Use the toolbar to zoom or show several pages side by side.",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(14, 0, 0, 0),
            Foreground = (Brush)Application.Current.FindResource("SubtleTextBrush"),
        });

        _lazy = paginator is ILazyPagePaginator lazy ? new LazyPdfPreview(lazy) : null;
        Closed += (_, _) => _lazy?.Dispose(); // cancels pending renders
        var viewer = new DocumentViewer { Document = _lazy != null ? BuildLazyDocument(_lazy) : BuildFixedDocument(paginator) }.Paper(); // the standard viewer keeps its light toolbar

        var root = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        root.Children.Add(bar);
        root.Children.Add(viewer);
        Content = root;
    }

    // pages are placeholders until shown; each renders in the background at screen resolution
    private static FixedDocument BuildLazyDocument(LazyPdfPreview preview)
    {
        var fixedDoc = new FixedDocument();
        for (int i = 0; i < preview.PageCount; i++)
        {
            var size = preview.Paginator.SizeOf(i);
            var fixedPage = new FixedPage { Width = size.Width, Height = size.Height, Background = Brushes.White };
            fixedPage.Children.Add(new LazyPageView(preview, i));
            var content = new PageContent();
            ((IAddChild)content).AddChild(fixedPage);
            fixedDoc.Pages.Add(content);
        }
        return fixedDoc;
    }

    private static FixedDocument BuildFixedDocument(DocumentPaginator paginator)
    {
        var fixedDoc = new FixedDocument();
        for (int i = 0; i < paginator.PageCount; i++)
        {
            var page = paginator.GetPage(i);
            if (page?.Visual == null) continue;
            var fixedPage = new FixedPage { Width = page.Size.Width, Height = page.Size.Height, Background = Brushes.White };
            fixedPage.Children.Add(new VisualHost(page.Visual));
            var content = new PageContent();
            ((IAddChild)content).AddChild(fixedPage);
            fixedDoc.Pages.Add(content);
        }
        return fixedDoc;
    }
}
