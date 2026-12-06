using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using OpenPage.Controls;
using OpenPage.Dialogs;
using OpenPage.Document;

namespace OpenPage;

/// <summary>Ribbon dialog launchers (the small arrow in a group's corner).</summary>
public static class RibbonCommands
{
    public static readonly RoutedUICommand Launcher = new("Open dialog", "Launcher", typeof(RibbonCommands));
}

/// <summary>Right-click menu, picture resizing, Font/Paragraph dialogs, search highlights and Go To.</summary>
public partial class MainWindow
{
    private ImageResizeAdorner _imageAdorner;
    private SearchHighlightAdorner _searchAdorner;

    private void InitEditingExtras()
    {
        Editor.ContextMenu = new ContextMenu();
        Editor.ContextMenuOpening += Editor_ContextMenuOpening;
        Editor.PreviewMouseLeftButtonDown += Editor_PreviewMouseLeftButtonDown;
        CommandBindings.Add(new CommandBinding(RibbonCommands.Launcher, (_, e) =>
        {
            if (e.Parameter as string == "Font") ShowFontDialog();
            else if (e.Parameter as string == "Paragraph") ShowParagraphDialog();
            else if (e.Parameter as string == "Styles") ToggleStylesPane(); // MainWindow.Styles.cs
        }));
    }

    /// <summary>Clears per-document overlays when a different document is shown.</summary>
    private void OnDocumentReplaced()
    {
        RemoveImageAdorner();
        _searchAdorner?.SetRanges(null);
    }

    #region Context menu

    private void Editor_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (IsEditingHeaderFooter) { e.Handled = true; return; } // the body is read-only while a header/footer is edited
        var menu = Editor.ContextMenu;
        menu.Items.Clear();
        MenuItem Item(string header, Action action, string gesture = null, bool enabled = true)
        {
            var mi = new MenuItem { Header = header, InputGestureText = gesture ?? "", IsEnabled = enabled };
            mi.Click += (_, _) => { action(); UpdateToolbar(); };
            return mi;
        }

        // Spelling suggestions first, like Word.
        var error = Editor.GetSpellingError(Editor.CaretPosition);
        if (error != null && Editor.Selection.IsEmpty)
        {
            var suggestions = error.Suggestions.Take(6).ToList();
            if (suggestions.Count == 0) menu.Items.Add(new MenuItem { Header = "(No spelling suggestions)", IsEnabled = false });
            foreach (var s in suggestions)
            {
                var suggestion = s;
                var mi = Item(suggestion, () => error.Correct(suggestion));
                mi.FontWeight = FontWeights.SemiBold;
                menu.Items.Add(mi);
            }
            menu.Items.Add(Item("Ignore All", () => error.IgnoreAll()));
            AddSpellingMenuItems(menu, error); // Add to Dictionary (MainWindow.Proofing.cs)
            menu.Items.Add(new Separator());
        }

        var hasSelection = !Editor.Selection.IsEmpty;
        AddRevisionMenuItems(menu); // Accept/Reject Change (MainWindow.Revisions.cs)
        menu.Items.Add(Item("Cut", () => ApplicationCommands.Cut.Execute(null, Editor), "Ctrl+X", hasSelection)); // command: tracked when Track Changes is on
        menu.Items.Add(Item("Copy", () => Editor.Copy(), "Ctrl+C", hasSelection));
        menu.Items.Add(Item("Paste", () => ApplicationCommands.Paste.Execute(null, Editor), "Ctrl+V", Clipboard.ContainsText() || Clipboard.ContainsImage() || Clipboard.ContainsData(DataFormats.Rtf)));
        menu.Items.Add(Item("Paste as Text Only", PasteAsTextTracked, "Ctrl+Shift+V", Clipboard.ContainsText()));
        menu.Items.Add(new Separator());

        AddShapeMenuItems(menu); // Edit Text, Bring to Front, Send to Back, Wrap Text, Format Shape (MainWindow.Shapes.cs)
        if (DocHelpers.ImagesIn(Editor.Selection).Any())
        {
            var pic = new MenuItem { Header = "Picture Size" };
            pic.Items.Add(Item("Larger", () => ResizePictures(1.1)));
            pic.Items.Add(Item("Smaller", () => ResizePictures(1 / 1.1)));
            pic.Items.Add(Item("Original Size", () => { if (Formatting.ResetImageSize(Editor, _page.ContentWidth)) MarkDirty(); }));
            menu.Items.Add(pic);
            menu.Items.Add(new Separator());
            AddPictureMenuItems(menu); // Wrap Text, Bring to Front, Send to Back, Size and Position, Alt Text (MainWindow.PictureLayout.cs)
        }

        var link = DocHelpers.FindAncestor<Hyperlink>(Editor.Selection.Start.Parent);
        if (link != null)
        {
            menu.Items.Add(Item("Edit Link...", InsertLink, "Ctrl+K"));
            menu.Items.Add(Item("Open Link", () => OpenLink(link.NavigateUri)));
            menu.Items.Add(Item("Copy Link", () => Clipboard.SetText(link.NavigateUri?.ToString() ?? "")));
            menu.Items.Add(Item("Remove Link", () => Formatting.RemoveHyperlink(Editor, link)));
            menu.Items.Add(new Separator());
        }
        else
        {
            menu.Items.Add(Item("Link...", InsertLink, "Ctrl+K"));
        }

        AddTableMenuItems(menu); // table commands (MainWindow.Tables.cs)

        AddFieldMenuItems(menu); // Update Field / Edit Field / Toggle Field Codes (MainWindow.Fields.cs)
        AddCommentMenuItems(menu); // MainWindow.Comments.cs
        menu.Items.Add(Item("Font...", ShowFontDialog, "Ctrl+D"));
        menu.Items.Add(Item("Paragraph...", ShowParagraphDialog));
        AddListMenuItems(menu); // Restart / Continue Numbering, Set Numbering Value (MainWindow.Lists.cs)
        AddStyleMenuItems(menu); // the document's styles (MainWindow.Styles.cs)
    }

    private void OpenLink(Uri uri)
    {
        if (uri is { IsAbsoluteUri: false } && uri.OriginalString.StartsWith('#')) { GoToBookmark(uri.OriginalString[1..]); return; }
        if (!SafeLinks.IsAllowed(uri)) { Flash("Only web (http, https) and e-mail (mailto) links can be opened."); return; } // Document/SafeLinks.cs
        try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception ex) { Flash("Couldn't open link: " + ex.Message); }
    }

    #endregion

    #region Picture resizing

    private void Editor_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Clicking a picture selects it (Word behaviour) so it can be resized, copied or deleted.
        if (IsEditingHeaderFooter) return; // MainWindow.HeaderFooter.cs handles clicks in the dimmed body
        if (e.OriginalSource is Image { Parent: InlineUIContainer container } img)
        {
            Editor.Focus();
            Editor.Selection.Select(container.ElementStart, container.ElementEnd);
            e.Handled = true;
            ArmPictureDrag(img, e); // drag to move it in the text (MainWindow.PictureDrag.cs)
        }
    }

    private void UpdateImageAdorner()
    {
        var sel = Editor.Selection;
        Image selected = null;
        if (!sel.IsEmpty)
        {
            var images = DocHelpers.ImagesIn(sel).Take(2).ToList();
            if (images.Count == 1 && sel.Text.Trim().Length == 0) selected = images[0];
        }
        if (_imageAdorner != null && selected != null && ReferenceEquals(_imageAdorner.AdornedElement, selected)) return;
        RemoveImageAdorner();
        if (selected == null) return;

        var layer = AdornerLayer.GetAdornerLayer(selected);
        if (layer == null) return;
        _imageAdorner = new ImageResizeAdorner(selected, _page.ContentWidth);
        _imageAdorner.Resized += () => { MarkDirty(); _changedSinceAutosave = true; _statsTimer.Start(); };
        layer.Add(_imageAdorner);
    }

    private void RemoveImageAdorner()
    {
        if (_imageAdorner == null) return;
        AdornerLayer.GetAdornerLayer(_imageAdorner.AdornedElement)?.Remove(_imageAdorner);
        _imageAdorner = null;
    }

    #endregion

    #region Dialogs

    private void ShowFontDialog()
    {
        var dlg = new FontDialog(ActiveEditor) { Owner = this };
        if (dlg.ShowDialog() == true) dlg.Apply(ActiveEditor);
        ActiveEditor.Focus();
        UpdateToolbar();
    }

    private void ShowParagraphDialog()
    {
        var para = ActiveEditor.Selection.Start.Paragraph ?? ActiveEditor.CaretPosition.Paragraph;
        if (para == null) return;
        var dlg = new ParagraphDialog(para) { Owner = this };
        if (dlg.ShowDialog() == true) dlg.Apply(ActiveEditor);
        ActiveEditor.Focus();
        UpdateToolbar();
    }

    private void PasteMenu_Click(object sender, RoutedEventArgs e) => ShowMenu((FrameworkElement)sender,
        ("Paste  (keep formatting)", () => ActiveEditor.Paste()),
        ("Keep Text Only", () => Formatting.PasteAsText(ActiveEditor)));

    #endregion

    #region Search highlights & Go To

    /// <summary>Jumps to a bookmark kept from the original file (target of an internal link such as a TOC entry).</summary>
    private void GoToBookmark(string name)
    {
        var needle = $"w:name=\"{System.Security.SecurityElement.Escape(name)}\"";
        for (var p = Editor.Document.ContentStart; p != null; p = p.GetNextContextPosition(LogicalDirection.Forward))
        {
            if (p.GetPointerContext(LogicalDirection.Forward) != TextPointerContext.ElementStart) continue;
            if (p.GetAdjacentElement(LogicalDirection.Forward) is InlineUIContainer { Child: OpaqueElement o } container
                && o.Xml.Contains("bookmarkStart") && o.Xml.Contains(needle))
            {
                Editor.CaretPosition = container.ElementEnd;
                ScrollIntoView(container.ElementEnd, alwaysToTop: true);
                Editor.Focus();
                return;
            }
        }
        Flash($"Bookmark \"{name}\" wasn't found.");
    }

    /// <summary>Highlights every match of a search (empty text clears). Returns the match count.</summary>
    public int HighlightMatches(string query, bool matchCase)
    {
        if (_searchAdorner == null)
        {
            var layer = AdornerLayer.GetAdornerLayer(Editor);
            if (layer == null) return 0;
            _searchAdorner = new SearchHighlightAdorner(Editor);
            layer.Add(_searchAdorner);
        }
        var matches = string.IsNullOrEmpty(query) ? new List<TextRange>() : new DocSearch(Editor.Document).FindAll(query, matchCase);
        _searchAdorner.SetRanges(matches);
        return matches.Count;
    }

    private void GoToPage() => ShowFindReplace(FindTab.GoTo); // Find and Replace › Go To tab (MainWindow.Search.cs)

    #endregion
}
