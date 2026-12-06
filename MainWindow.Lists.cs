using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Shapes;
using OpenPage.Controls;
using OpenPage.Dialogs;
using OpenPage.Document;

using OpenPage.Services;

namespace OpenPage;

/// <summary>
/// Multilevel lists (Document/ListOps.cs): Home › Multilevel List gallery, Change List Level (Tab / Shift+Tab at the
/// start of a list item), Restart / Continue Numbering and Set Numbering Value on the right-click menu, Define New Bullet;
/// computed markers drawn by Controls/ListMarkerAdorner.
/// </summary>
public partial class MainWindow
{
    private ListMarkerAdorner _listAdorner;

    private void InitLists()
    {
        Editor.Loaded += (_, _) => EnsureListAdorner();
        Editor.TextChanged += (_, _) =>
        {
            _listAdorner?.Invalidate();
            // Pagination moves text after the edit: draw again once layout settled.
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ContextIdle, () => _listAdorner?.InvalidateVisual());
        };
        Editor.SizeChanged += (_, _) => _listAdorner?.InvalidateVisual();
        DocScroller.ScrollChanged += (_, _) => _listAdorner?.InvalidateVisual();
    }

    private void EnsureListAdorner()
    {
        if (_listAdorner != null) return;
        var layer = System.Windows.Documents.AdornerLayer.GetAdornerLayer(Editor);
        if (layer == null) return;
        _listAdorner = new ListMarkerAdorner(Editor, RevisionViewport);
        layer.Add(_listAdorner);
    }

    private Paragraph CaretParagraph => ActiveEditor.Selection.Start.Paragraph ?? ActiveEditor.CaretPosition.Paragraph;

    /// <summary>Tab / Shift+Tab change the list level when the caret is at the start of a list item (or several items are selected).</summary>
    private bool ListTabApplies()
    {
        if (!ActiveEditor.IsKeyboardFocusWithin || Formatting.CurrentCell(ActiveEditor) != null) return false;
        var p = CaretParagraph;
        if (ListOps.ListOf(p) == null || p.Parent is not ListItem item || item.Blocks.FirstBlock != p) return false;
        var sel = ActiveEditor.Selection;
        if (!sel.IsEmpty) return DocHelpers.ParagraphsIn(sel).Count > 1 && DocHelpers.ParagraphsIn(sel).All(x => ListOps.ListOf(x) != null);
        var start = p.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
        return ActiveEditor.CaretPosition.CompareTo(start) <= 0 || new TextRange(start, ActiveEditor.CaretPosition).Text.Length == 0;
    }

    private void ChangeListLevel(int delta, int toLevel = -1)
    {
        if (ListOps.ChangeLevel(ActiveEditor, delta, toLevel)) MarkDirty();
        ActiveEditor.Focus();
    }

    #region Multilevel List gallery

    /// <summary>A small picture of a list definition: three levels with their markers.</summary>
    private static FrameworkElement ListPreview(ListDefinition def, int highlightLevel = -1)
    {
        var panel = new StackPanel { Width = 120, Margin = new Thickness(4) };
        var counters = new int[9];
        for (int level = 0; level < 3; level++)
        {
            counters[level] = def.Level(level).Start;
            var lvl = def.Level(level);
            var glyph = lvl.Format == "bullet" ? ListOps.BulletGlyph(lvl) : (ListOps.MarkerText(def, level, counters), null);
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(Math.Min(60, level * 12), 3, 0, 3) };
            row.Children.Add(new TextBlock
            {
                Text = glyph.Item1, FontSize = 10, MinWidth = 22, Foreground = level == highlightLevel ? Brushes.Black : new SolidColorBrush(Color.FromRgb(0x40, 0x40, 0x40)),
                FontFamily = glyph.Item2 != null ? new FontFamily(glyph.Item2) : new FontFamily("Segoe UI"),
                FontWeight = level == highlightLevel ? FontWeights.Bold : FontWeights.Normal,
            });
            row.Children.Add(new Rectangle { Width = 70 - level * 12, Height = 2, Fill = new SolidColorBrush(Color.FromRgb(0xA0, 0xA0, 0xA0)), VerticalAlignment = VerticalAlignment.Center });
            panel.Children.Add(row);
        }
        return new Border { Child = panel, Background = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(0xC8, 0xC8, 0xC8)), BorderThickness = new Thickness(1), ToolTip = def.Name };
    }

    private void MultilevelMenu_Click(object sender, RoutedEventArgs e)
    {
        var target = (FrameworkElement)sender;
        var popup = new Popup { PlacementTarget = target, Placement = PlacementMode.Bottom, StaysOpen = false, AllowsTransparency = true };
        var root = new StackPanel { Background = Brushes.White }.Paper(); // list previews: paper-like in both themes (Services/Theme.cs)
        root.Children.Add(new TextBlock { Text = "List Library", FontWeight = FontWeights.SemiBold, Margin = new Thickness(10, 8, 10, 4) });
        var grid = new WrapPanel { Width = 3 * 140, Margin = new Thickness(6, 0, 6, 6) };
        foreach (var preset in ListOps.Presets())
        {
            var def = preset;
            var tile = new Button { Content = ListPreview(def), Margin = new Thickness(4), Padding = new Thickness(0), Focusable = false, Background = Brushes.White, ToolTip = def.Name };
            tile.Click += (_, _) => { popup.IsOpen = false; ApplyMultilevel(def); };
            grid.Children.Add(tile);
        }
        root.Children.Add(grid);
        root.Children.Add(new Separator());
        Button Link(string text, Action action, bool enabled = true)
        {
            var b = new Button { Content = text, HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(12, 5, 12, 5), Background = Brushes.White, BorderThickness = new Thickness(0), Focusable = false, IsEnabled = enabled };
            b.Click += (_, _) => { popup.IsOpen = false; action(); };
            return b;
        }
        var inList = ListOps.ListOf(CaretParagraph) != null;
        root.Children.Add(Link("Change List Level ▸", () => ShowLevelMenu(target), inList));
        root.Children.Add(Link("Define New Bullet...", () => DefineNewBullet(target)));
        popup.Child = new Border { Child = root, BorderBrush = new SolidColorBrush(Color.FromRgb(0xC6, 0xC6, 0xC6)), BorderThickness = new Thickness(1), Background = Brushes.White };
        popup.IsOpen = true;
    }

    private void ApplyMultilevel(ListDefinition def)
    {
        bool ok;
        if (def.Level(0).PStyle == "Heading1")
        {
            var n = ListOps.ApplyHeadingNumbering(ActiveEditor, CurrentSheet, def);
            ok = n > 0 || ListOps.ApplyDefinition(ActiveEditor, def);
            if (n > 0) Flash($"Numbered {n} heading(s)");
        }
        else ok = ListOps.ApplyDefinition(ActiveEditor, def);
        if (ok) MarkDirty();
        ActiveEditor.Focus();
        UpdateToolbar();
    }

    private void ShowLevelMenu(FrameworkElement target)
    {
        var list = ListOps.ListOf(CaretParagraph);
        if (list == null) return;
        var def = ListOps.DefinitionOf(list) ?? ListOps.FromMarkers(ListOps.TopList(list));
        var current = ListOps.LevelOf(list);
        var menu = new ContextMenu { PlacementTarget = target, Placement = PlacementMode.Bottom };
        var counters = Enumerable.Repeat(1, 9).ToArray();
        for (int level = 0; level < 9; level++)
        {
            var l = level;
            var lvl = def.Level(level);
            var text = lvl.Format == "bullet" ? ListOps.BulletGlyph(lvl).Text : ListOps.MarkerText(def, level, counters);
            var mi = new MenuItem { Header = new string(' ', level * 3) + text + "   Level " + (level + 1), IsChecked = level == current, Padding = new Thickness(4, 3, 4, 3) };
            mi.Click += (_, _) => ChangeListLevel(0, l);
            menu.Items.Add(mi);
        }
        menu.IsOpen = true;
    }

    private void DefineNewBullet(FrameworkElement target) =>
        SymbolPicker.Show(target, symbol =>
        {
            if (ListOps.DefineBullet(ActiveEditor, symbol, symbol.Length > 0 && symbol[0] > 0x2000 ? "Segoe UI Symbol" : null)) MarkDirty();
            ActiveEditor.Focus();
            UpdateToolbar();
        });

    #endregion

    #region Right-click menu

    private void AddListMenuItems(ContextMenu menu)
    {
        var p = CaretParagraph;
        if (ActiveEditor != Editor || ListOps.ListOf(p) == null) return;
        MenuItem Item(string header, Action action)
        {
            var mi = new MenuItem { Header = header };
            mi.Click += (_, _) => { action(); MarkDirty(); UpdateToolbar(); };
            return mi;
        }
        var numbered = ListOps.DefinitionOf(ListOps.ListOf(p)) is ListDefinition d ? d.Level(ListOps.LevelOf(ListOps.ListOf(p))).Format != "bullet"
                                                                                     : !Formatting.IsBullet(ListOps.ListOf(p).MarkerStyle);
        if (numbered)
        {
            menu.Items.Add(Item("Restart Numbering", () => ListOps.Restart(Editor, p)));
            menu.Items.Add(Item("Continue Numbering", () => { if (!ListOps.Continue(Editor, p)) Flash("There's no previous list to continue."); }));
            menu.Items.Add(Item("Set Numbering Value...", () => SetNumberingValue(p)));
        }
        var level = new MenuItem { Header = "Change List Level" };
        for (int i = 0; i < 9; i++)
        {
            var l = i;
            level.Items.Add(Item($"Level {i + 1}", () => ChangeListLevel(0, l)));
        }
        menu.Items.Add(level);
        menu.Items.Add(new Separator());
    }

    private void SetNumberingValue(Paragraph p)
    {
        var markers = ListOps.ComputeMarkers(Editor.Document);
        var current = markers.TryGetValue(p, out var m) ? new string(m.Text.Where(char.IsDigit).ToArray()) : "1";
        var dlg = new InputDialog("Set Numbering Value", "Set value to:", current.Length > 0 ? current : "1") { Owner = this };
        if (dlg.ShowDialog() != true || !int.TryParse(dlg.Value, out var value) || value < 0) return;
        ListOps.SetValue(Editor, p, value);
    }

    #endregion
}
