using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using OpenPage.Controls;
using OpenPage.Dialogs;
using OpenPage.Document;
using OpenPage.Document.Shapes;

using OpenPage.Services;

namespace OpenPage;

/*
 * Picture layout and arrange options (Word's Picture Format tab, Layout Options button, right-click Wrap Text / Bring to
 * Front / Send to Back / Size and Position / Edit Alt Text). Model and display: Document/PictureLayout.cs.
 *
 * Why this display model: WPF's FlowDocument has no anchored objects with offsets, z-order or "behind text". A spike in
 * a RichTextBox showed: Figure / Floater wrap the text (Figure also on both sides of a centered picture) but their
 * offsets and page anchors are ignored (they sit at the anchor line); a zero-size element with negative margins can
 * stay in the text without taking room. So:
 *  - Square / Tight / Through / Top and Bottom -> a Figure (real text wrap, left / center / right of the column).
 *  - Behind Text / In Front of Text -> a zero-size invisible anchor in the text + FloatingPictureLayer copies (behind:
 *    above the white page and below the editor; in front: above everything), positioned from positionH / positionV
 *    (page, margin, column, character, paragraph, line; align or offset) on the anchor's page, in relativeHeight order.
 *    The anchor moves with the text; the layer is refreshed after repagination and edits (only when the document has
 *    floating pictures, so typing elsewhere costs nothing).
 *  - Every change is one undo step: the picture's container is replaced by a new one holding a copy of the Image with
 *    the new layout (EmbeddedRepair restores the old Image on undo; clipboard copies keep the layout the same way).
 * Selecting: click a picture (wrapped / in front), or click a behind-text picture where there is no text (or Ctrl+click
 * anywhere on it). Selected behind / in-front pictures can be dragged (offsets updated, anchor moved to the paragraph
 * under the new position like Word), resized and rotated with their handles (ShapeEditLayer, as every picture), deleted with Delete. Printing and PDF draw the
 * same pictures on the same pages (FloatingPicturePaginator, from the positions shown on screen).
 * Shapes (MainWindow.Shapes.cs) are floating objects too: ShapeElement derives from Image, so SelectedPicture, every
 * layout command, the menus, dragging, ReplacePicture (with a modify hook for the shape's properties) and printing apply
 * to them unchanged; only the Picture Format tab gives way to the Shape Format tab.
 */
public partial class MainWindow
{
    private FloatingPictureLayer _behindPictures, _frontPictures;
    private TabItem _pictureTab, _picturePreviousTab;
    private TextBox _picHeightBox, _picWidthBox;
    private bool _hasFloatingPictures, _pictureRefreshPending;
    private readonly HashSet<Paragraph> _figureParagraphs = new();
    private Popup _layoutPopup;

    private void InitPictureLayout()
    {
        _behindPictures = new FloatingPictureLayer(front: false);
        _frontPictures = new FloatingPictureLayer(front: true);
        PageHost.Children.Insert(PageHost.Children.IndexOf(PageBack) + 1, _behindPictures);
        PageHost.Children.Insert(PageHost.Children.IndexOf(PageFront) + 1, _frontPictures);
        _frontPictures.PictureMouseDown += (img, e) =>
        {
            if (IsEditingHeaderFooter) return;
            if (ReferenceEquals(img, _shapeEditing)) return; // clicking around the text being edited keeps editing
            if (_shapeBox != null) { EndShapeTextEdit(select: false); if (PictureLayouts.ContainerOf(img) == null) return; }
            SelectPicture(img);
            if (e.ChangedButton == MouseButton.Right) ShowPictureContextMenu();
            else if (e.ClickCount == 2 && img is ShapeElement shape) BeginShapeTextEdit(shape); // MainWindow.Shapes.cs
            else if (e.ClickCount == 2) ShowPictureLayoutDialog(0);
        };
        _frontPictures.PictureMoved += MoveFloatingPicture;
        Editor.LayoutUpdated += (_, _) => FollowSelectedPicture();
        ZoomTransform.Changed += (_, _) => { if (_chromeImage != null) UpdatePictureChrome(); }; // the handles keep their size on screen
        EmbeddedRepair.Repaired += (box, _) => { if (box == Editor) UpdatePictureTab(); }; // undo / redo brought another Image element
        _frontPictures.LayoutOptionsClick += ShowLayoutOptions;

        Editor.PreviewMouseLeftButtonDown += PictureLayout_PreviewMouseDown;
        Editor.TextChanged += (_, e) =>
        {
            if (Editor.Document == null || _applyingPads) return;
            if (_hasFloatingPictures || EmbeddedRepair.ContainersIn(Editor.Document, e.Changes)
                    .Any(c => EmbeddedRepair.ChildOf(c) is Image i && PictureLayouts.GetLayout(i)?.IsFloating == true))
                ScheduleFloatingRefresh();
        };
        PagesChanged += () => { if (_hasFloatingPictures) RefreshFloatingPictures(); };
        // A wrapped picture whose size changed in place (Larger / Smaller): its Figure follows (display only).
        EventManager.RegisterClassHandler(typeof(Image), SizeChangedEvent, new SizeChangedEventHandler((s, _) =>
        {
            if (s is Image { Parent: BlockUIContainer { Parent: Figure fig } } && Editor.Document != null
                && DocHelpers.FindAncestor<FlowDocument>(fig) == Editor.Document)
                WithPageLayoutChange(() => PictureLayouts.SyncFigure(fig));
        }));
        BuildPictureTab();
        InitPictureDrag(); // dragging in-line and wrapped pictures (MainWindow.PictureDrag.cs)
        InitShapes(); // Insert Shapes, Shape Format (MainWindow.Shapes.cs)
    }

    /// <summary>SetDocument hook (before the editor owns the document): pictures take their layouts.</summary>
    private void PrepareFloatingPictures(FlowDocument doc, PageSetup page)
    {
        _chromeImage = null;
        ResetShapes(); // MainWindow.Shapes.cs
        _hasFloatingPictures = PictureLayouts.PrepareDocument(doc, page) > 0;
        _figureParagraphs.Clear();
        _behindPictures?.SetItems(null);
        _frontPictures?.SetItems(null);
        _frontPictures?.SetSelection(null, null, false, PictureWrap.Inline);
        if (_hasFloatingPictures) ScheduleFloatingRefresh();
    }

    #region Display

    private void ScheduleFloatingRefresh()
    {
        if (_pictureRefreshPending) return;
        _pictureRefreshPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            _pictureRefreshPending = false;
            RefreshFloatingPictures();
        });
    }

    /// <summary>Re-reads the floating pictures and redraws the layers and the selection chrome.</summary>
    private void RefreshFloatingPictures()
    {
        if (_behindPictures == null || Editor.Document == null) return;
        var behind = new List<FloatingPicture>();
        var front = new List<FloatingPicture>();
        _figureParagraphs.Clear();
        bool any = false;
        foreach (var c in EmbeddedRepair.Containers(Editor.Document))
        {
            if (EmbeddedRepair.ChildOf(c) is not Image img || PictureLayouts.GetLayout(img) is not PictureLayoutInfo l || !l.IsFloating) continue;
            any = true;
            if (c is BlockUIContainer { Parent: Figure fig } && fig.Parent is Paragraph fp) _figureParagraphs.Add(fp);
            if (!l.IsOverlay || c is not InlineUIContainer) continue;
            if (img.Opacity > 0) PictureLayouts.ApplyDisplay(img); // e.g. pasted from another program's copy
            if (OverlayRect(img, l, out var pageIndex) is not Rect r) continue;
            var page = _pages[pageIndex];
            var pageRect = new Rect(r.X - page.Bounds.X, r.Y - page.Top, r.Width, r.Height);
            PictureLayouts.SetPageRect(img, pageRect);
            (l.Wrap == PictureWrap.BehindText ? behind : front).Add(new FloatingPicture(img, img.Source, r, l, pageIndex, pageRect));
        }
        _hasFloatingPictures = any;
        _behindPictures.SetItems(behind.OrderBy(i => i.Layout.RelativeHeight).ToList());
        PageFront.SetBehind(_behindPictures.Items); // their parts in the top / bottom margins (a page background)
        _frontPictures.SetItems(front.OrderBy(i => i.Layout.RelativeHeight).ToList());
        UpdatePictureChrome();
    }

    /// <summary>Where a behind / in-front picture is drawn (Editor coordinates) and on which page; null when unknown.</summary>
    private Rect? OverlayRect(Image img, PictureLayoutInfo l, out int pageIndex)
    {
        pageIndex = 0;
        if (_pages.Count == 0 || img.Parent is not InlineUIContainer anchor || !anchor.ElementStart.IsInSameDocument(Editor.Document.ContentStart)) return null;
        var line = anchor.ElementStart.GetCharacterRect(LogicalDirection.Forward);
        if (line.IsEmpty || double.IsInfinity(line.Top)) return null;
        pageIndex = PageIndexAt(line.Top + 0.5);
        var page = _pages[pageIndex];
        double w = double.IsNaN(img.Width) ? img.ActualWidth : img.Width, h = double.IsNaN(img.Height) ? img.ActualHeight : img.Height;
        var para = anchor.ElementStart.Paragraph;
        double paraTop = line.Top;
        if (para != null)
        {
            var first = para.ContentStart.GetInsertionPosition(LogicalDirection.Forward).GetCharacterRect(LogicalDirection.Forward);
            if (!first.IsEmpty && !double.IsInfinity(first.Top)) paraTop = first.Top;
        }
        var (x0, xs) = HorizontalFrame(l.HRelative, page, line.Left);
        var (y0, ys) = VerticalFrame(l.VRelative, page, paraTop, line.Top);
        double x = l.HAlign switch
        {
            "left" or "inside" => x0,
            "center" => x0 + (xs - w) / 2,
            "right" or "outside" => x0 + xs - w,
            _ => x0 + Units.EmuToPx(l.HOffset),
        };
        double y = l.VAlign switch
        {
            "top" or "inside" => y0,
            "center" => y0 + (ys - h) / 2,
            "bottom" or "outside" => y0 + ys - h,
            _ => y0 + Units.EmuToPx(l.VOffset),
        };
        return new Rect(x, y, Math.Max(1, w), Math.Max(1, h));
    }

    private (double X0, double Span) HorizontalFrame(string relativeFrom, PageInfo page, double charX)
    {
        var m = _page.Margins;
        return relativeFrom switch
        {
            "page" => (0, page.Width),
            "leftMargin" or "insideMargin" => (0, m.Left),
            "rightMargin" or "outsideMargin" => (page.Width - m.Right, m.Right),
            "character" => (charX, 0),
            _ => (m.Left, _page.ContentWidth), // margin, column
        };
    }

    private (double Y0, double Span) VerticalFrame(string relativeFrom, PageInfo page, double paraTop, double lineTop)
    {
        var m = _page.Margins;
        return relativeFrom switch
        {
            "page" => (page.Top, page.Height),
            "margin" => (page.Top + m.Top, Math.Max(0, page.Height - m.Top - m.Bottom)),
            "topMargin" or "insideMargin" => (page.Top, m.Top),
            "bottomMargin" or "outsideMargin" => (page.Top + page.Height - m.Bottom, m.Bottom),
            "line" => (lineTop, 0),
            _ => (paraTop, 0), // paragraph
        };
    }

    /// <summary>Pagination hook (MainWindow.Pages.cs AddUnit): a paragraph with a wrapped picture ends below the picture.</summary>
    private double PictureUnitBottom(TextElement el, double bottom)
    {
        if (_figureParagraphs.Count == 0 || el is not Paragraph p || !_figureParagraphs.Contains(p)) return bottom;
        foreach (var fig in p.Inlines.OfType<Figure>())
        {
            if (PictureLayouts.ImageOf(fig) is not Image img || !img.IsVisible) continue;
            try
            {
                var r = img.TransformToAncestor(Editor).TransformBounds(new Rect(0, 0, img.ActualWidth, img.ActualHeight));
                bottom = Math.Max(bottom, r.Bottom + fig.Padding.Bottom);
            }
            catch (InvalidOperationException) { }
        }
        return bottom;
    }

    #endregion

    #region Selection

    /// <summary>The single selected picture (selection = just that picture), or null.</summary>
    private Image SelectedPicture()
    {
        if (Editor.Document == null || IsEditingHeaderFooter) return null;
        var sel = Editor.Selection;
        if (sel.IsEmpty) return null;
        var images = DocHelpers.ObjectsIn(sel).Take(2).ToList(); // a picture or a shape (MainWindow.Shapes.cs)
        return images.Count == 1 && sel.Text.Trim().Length == 0 ? images[0] : null;
    }

    private void SelectPicture(Image img)
    {
        if (PictureLayouts.ContainerOf(img) is not TextElement c) return;
        Editor.Focus();
        Editor.Selection.Select(c.ElementStart, c.ElementEnd);
        UpdatePictureChrome();
    }

    private void PictureLayout_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (IsEditingHeaderFooter || e.Handled) return;
        if (e.OriginalSource is Image { Parent: BlockUIContainer { Parent: Figure fig } } wrapped)
        {
            Editor.Focus();
            Editor.Selection.Select(fig.ElementStart, fig.ElementEnd);
            e.Handled = true;
            ArmPictureDrag(wrapped, e); // drag to move it (MainWindow.PictureDrag.cs)
            return;
        }
        // Behind-text pictures: a click where there is no text (or Ctrl+click) selects the topmost one under the mouse.
        if (_behindPictures.Items.Count == 0) return;
        var p = e.GetPosition(Editor);
        var hit = _behindPictures.ItemAt(p);
        if (hit == null) return;
        bool overText = false;
        var pos = Editor.GetPositionFromPoint(p, false);
        if (pos != null)
        {
            var a = pos.GetCharacterRect(LogicalDirection.Forward);
            var b = pos.GetCharacterRect(LogicalDirection.Backward);
            overText = !a.IsEmpty && p.Y >= a.Top && p.Y <= a.Bottom || !b.IsEmpty && p.Y >= b.Top && p.Y <= b.Bottom;
        }
        if (overText && (Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
        SelectPicture(hit.Image);
        e.Handled = true;
    }

    /// <summary>Selection-changed hook: contextual tab and chrome.</summary>
    private void UpdatePictureTab()
    {
        if (_pictureTab == null) return;
        var img = SelectedPicture();
        var show = img != null && img is not ShapeElement && !Editor.IsReadOnly; // shapes: the Shape Format tab (MainWindow.Shapes.cs)
        UpdateShapeTab(img as ShapeElement);
        var visible = _pictureTab.Visibility == Visibility.Visible;
        if (show != visible)
        {
            if (show) _pictureTab.Visibility = Visibility.Visible;
            else
            {
                if (Ribbon.SelectedItem == _pictureTab)
                    Ribbon.SelectedItem = _picturePreviousTab is { Visibility: Visibility.Visible } ? _picturePreviousTab : Ribbon.Items[0];
                _pictureTab.Visibility = Visibility.Collapsed;
            }
        }
        if (Ribbon.SelectedItem is TabItem sel && sel != _pictureTab && sel != _shapeTab) _picturePreviousTab = sel;
        if (show)
        {
            var (w, h) = PictureSize(img);
            if (!_picHeightBox.IsKeyboardFocusWithin) _picHeightBox.Text = TableUnits.Format(h);
            if (!_picWidthBox.IsKeyboardFocusWithin) _picWidthBox.Text = TableUnits.Format(w);
        }
        UpdatePictureChrome();
    }

    private void UpdatePictureChrome()
    {
        if (_frontPictures == null) return;
        var img = SelectedPicture();
        _chromeImage = img;
        _chromeRect = null;
        _chromeLocked = Editor.IsReadOnly;
        if (img == null) { _frontPictures.SetSelection(null, null, false, PictureWrap.Inline); UpdateShapeChrome(null, null); return; }
        var l = PictureLayouts.LayoutOf(img);
        if (l.IsOverlay)
        {
            var item = _behindPictures.Items.Concat(_frontPictures.Items).FirstOrDefault(i => ReferenceEquals(i.Image, img));
            UpdateShapeChrome(img, item?.Rect); // frame and handles (MainWindow.Shapes.cs)
            _frontPictures.SetSelection(img, item?.Rect, true, l.Wrap, _shapeLayer?.PictureHandles, _shapeLayer?.HitRadius ?? 0, _chromeLocked && img is not ShapeElement);
            return;
        }
        _chromeRect = PictureRectInEditor(img);
        UpdateShapeChrome(img, _chromeRect != null ? CurrentPictureRect(img) : null);
        _frontPictures.SetSelection(img, _chromeRect, false, l.Wrap, _shapeLayer?.PictureHandles, _shapeLayer?.HitRadius ?? 0, _chromeLocked && img is not ShapeElement);
    }

    private Image _chromeImage;      // the picture the frame and handles are around, its box as drawn, and whether it was read-only
    private Rect? _chromeRect;
    private bool _chromeLocked;

    /// <summary>After a layout pass: the frame and handles follow a selected in-line or wrapped picture that moved or changed.</summary>
    private void FollowSelectedPicture()
    {
        if (_chromeImage == null || Editor.Document == null || _shapeLayer?.IsDragging == true) return;
        if (_chromeLocked == Editor.IsReadOnly && !IsEditingHeaderFooter)
        {
            if (PictureLayouts.LayoutOf(_chromeImage).IsOverlay) return; // RefreshFloatingPictures
            var now = PictureRectInEditor(_chromeImage);
            if (now is Rect a && _chromeRect is Rect b ? Math.Abs(a.X - b.X) + Math.Abs(a.Y - b.Y) + Math.Abs(a.Width - b.Width) + Math.Abs(a.Height - b.Height) < 0.1 : now == _chromeRect) return;
        }
        UpdatePictureChrome();
    }

    private static (double W, double H) PictureSize(Image img) =>
        (double.IsNaN(img.Width) ? img.ActualWidth : img.Width, double.IsNaN(img.Height) ? img.ActualHeight : img.Height);

    #endregion

    #region Changing a picture

    private IEnumerable<PictureLayoutInfo> OtherLayouts(Image except) =>
        PictureLayouts.Pictures(Editor.Document).Where(i => !ReferenceEquals(i, except)).Select(PictureLayouts.GetLayout).Where(l => l != null);

    /// <summary>
    /// Replaces the picture's container with one showing the new layout / size (one undo step) and selects it.
    /// moveTo: a paragraph to anchor the picture at (its start) instead of the current place; insertAt: a text position
    /// to put it at instead (dragging an in-line picture, MainWindow.PictureDrag.cs). Returns the new Image.
    /// </summary>
    private Image ReplacePicture(Image img, PictureLayoutInfo layout, double? width = null, double? height = null, Paragraph moveTo = null,
                                 TextPointer insertAt = null, Action<Image> modify = null)
    {
        if (img == null || PictureLayouts.ContainerOf(img) is not Inline old || old.Parent == null) return null;
        var editedText = TakeShapeTextEdit(img); // a shape whose text is being edited keeps the typed text (MainWindow.Shapes.cs)
        if (EmbeddedRepair.CloneElement(img) is not Image copy) return null;
        PictureLayouts.SetLayout(copy, layout);
        modify?.Invoke(copy); // e.g. a shape's new ShapeInfo (MainWindow.Shapes.cs)
        if (editedText != null && copy is ShapeElement edited) edited.Shape = edited.Shape with { Text = editedText };
        if (width is double w) copy.Width = Math.Max(4, w);
        if (height is double h) copy.Height = Math.Max(4, h);
        copy.ClearValue(FrameworkElement.MaxHeightProperty);
        Editor.BeginChange();
        Inline fresh;
        try
        {
            if (insertAt != null)
            {
                // A marker run splits the text at the drop position (WPF inserts inlines only at element edges).
                fresh = PictureLayouts.BuildContainer(copy, _page, false);
                var marker = new Run(string.Empty, insertAt.GetInsertionPosition(LogicalDirection.Forward));
                marker.SiblingInlines.InsertAfter(marker, fresh);
                marker.SiblingInlines.Remove(marker);
                old.SiblingInlines.Remove(old);
            }
            else if (moveTo != null)
            {
                fresh = PictureLayouts.BuildContainer(copy, _page, true);
                if (moveTo.Inlines.FirstInline is Inline first) moveTo.Inlines.InsertBefore(first, fresh);
                else moveTo.Inlines.Add(fresh);
                old.SiblingInlines.Remove(old);
            }
            else
            {
                fresh = PictureLayouts.BuildContainer(copy, _page, PictureLayouts.CanFigureAt(old) || old is Figure);
                old.SiblingInlines.InsertBefore(old, fresh);
                old.SiblingInlines.Remove(old);
            }
            var c = PictureLayouts.ContainerOf(copy) ?? fresh;
            Editor.Selection.Select(c.ElementStart, c.ElementEnd);
        }
        finally { Editor.EndChange(); }
        EmbeddedRepair.Flush(Editor); // key the new container now: a next change may remove it before the dispatcher runs
        MarkDirty();
        _changedSinceAutosave = true;
        Editor.UpdateLayout();
        _hasFloatingPictures = true;
        RefreshFloatingPictures();
        SchedulePagination();
        UpdatePictureTab();
        UpdateToolbar();
        return copy;
    }

    private Image ChangeSelectedLayout(Func<PictureLayoutInfo, PictureLayoutInfo> change)
    {
        var img = SelectedPicture();
        if (img == null) return null;
        var old = PictureLayouts.GetLayout(img) ?? PictureLayoutInfo.Default;
        var next = change(old);
        if (next == null || next == old) return img;
        return ReplacePicture(img, next);
    }

    private Image SetWrap(PictureWrap wrap) => ChangeSelectedLayout(l => PictureLayouts.WithWrap(l, wrap, OtherLayouts(SelectedPicture())));

    private Image Arrange(string command)
    {
        var img = SelectedPicture();
        if (img == null) return null;
        var l = PictureLayouts.LayoutOf(img);
        var others = OtherLayouts(img).ToList();
        switch (command)
        {
            case "frontText":
                return ChangeSelectedLayout(x => x.Wrap == PictureWrap.InFrontOfText ? x : PictureLayouts.Reorder(PictureLayouts.WithWrap(x, PictureWrap.InFrontOfText, others), "front", others));
            case "behindText":
                return ChangeSelectedLayout(x => x.Wrap == PictureWrap.BehindText ? x : PictureLayouts.Reorder(PictureLayouts.WithWrap(x, PictureWrap.BehindText, others), "back", others));
            default:
                if (!l.IsFloating)
                {
                    // Word turns an in-line picture into a floating one for Bring to Front / Send to Back.
                    if (command is "front" or "forward") return ChangeSelectedLayout(x => PictureLayouts.Reorder(PictureLayouts.WithWrap(x, PictureWrap.InFrontOfText, others), "front", others));
                    return ChangeSelectedLayout(x => PictureLayouts.Reorder(PictureLayouts.WithWrap(x, PictureWrap.BehindText, others), "back", others));
                }
                return ChangeSelectedLayout(x => PictureLayouts.Reorder(x, command, others));
        }
    }

    /// <summary>Position ▾ (row, col) or -1 for In Line with Text.</summary>
    private Image SetPicturePosition(int row, int col)
    {
        var img = SelectedPicture();
        if (img == null) return null;
        if (row < 0) return SetWrap(PictureWrap.Inline);
        var next = PictureLayouts.AtPosition(PictureLayouts.GetLayout(img), row, col, OtherLayouts(img));
        // A wrapped picture is shown at its anchor line: anchor it at the paragraph near the target on the same page.
        Paragraph moveTo = next.WrapsText ? ParagraphNearPageRow(img, row, PictureSize(img).H) : null;
        return ReplacePicture(img, next, moveTo: moveTo);
    }

    private Paragraph ParagraphNearPageRow(Image img, int row, double height)
    {
        if (_pages.Count == 0 || PictureLayouts.ContainerOf(img) is not TextElement c) return null;
        var r = c.ElementStart.GetCharacterRect(LogicalDirection.Forward);
        if (r.IsEmpty) return null;
        var page = _pages[PageIndexAt(r.Top)];
        var m = _page.Margins;
        double target = row switch
        {
            0 => page.Top + m.Top,
            1 => page.Top + (page.Height - height) / 2,
            _ => page.Top + page.Height - m.Bottom - height,
        };
        Paragraph best = null;
        double bestTop = double.NegativeInfinity;
        foreach (var p in Editor.Document.Blocks.OfType<Paragraph>())
        {
            var top = p.ContentStart.GetInsertionPosition(LogicalDirection.Forward).GetCharacterRect(LogicalDirection.Forward).Top;
            if (top < page.Top || top > page.Top + page.Height) continue;
            if (top <= target + 1 && top > bestTop) { best = p; bestTop = top; }
            if (best == null) { best = p; bestTop = top; }
        }
        var current = c.ElementStart.Paragraph;
        return best == null || best == current && current?.Parent is FlowDocument ? null : best;
    }

    private Image AlignPicture(string align, bool toPage)
    {
        var img = SelectedPicture();
        if (img == null) return null;
        var l = PictureLayouts.LayoutOf(img);
        if (!l.IsFloating) { Flash("Choose a text wrapping option first (Wrap Text) to align a picture."); return img; }
        var rel = toPage ? "page" : "margin";
        return ChangeSelectedLayout(x => align is "left" or "center" or "right"
            ? x with { HAlign = align, HRelative = rel, HOffset = 0 }
            : x with { VAlign = align == "middle" ? "center" : align, VRelative = rel, VOffset = 0 });
    }

    private Image RotatePicture(string kind)
    {
        if (kind is "right" or "left" && SelectedPicture() is Image img and not ShapeElement)
        {
            var l = PictureLayouts.LayoutOf(img);
            return ReplaceRotated(img, l with { Rotation = (l.Rotation + (kind == "right" ? 5400000 : 21600000 - 5400000)) % 21600000 });
        }
        return ChangeSelectedLayout(l => kind switch
        {
            "right" => l with { Rotation = (l.Rotation + 5400000) % 21600000 },
            "left" => l with { Rotation = (l.Rotation + 21600000 - 5400000) % 21600000 },
            "flipV" => l with { FlipV = !l.FlipV },
            _ => l with { FlipH = !l.FlipH },
        });
    }

    /// <summary>Move with Text (vertical position from the paragraph) / Fix Position on Page (from the page).</summary>
    private Image SetMoveWithText(bool move)
    {
        var img = SelectedPicture();
        if (img == null) return null;
        var l = PictureLayouts.LayoutOf(img);
        if (!l.IsFloating || l.MovesWithText == move) return img;
        var rect = CurrentPictureRect(img);
        if (rect == null || _pages.Count == 0) return img;
        var page = _pages[PageIndexAt(rect.Value.Top)];
        double top;
        if (move)
        {
            var c = PictureLayouts.ContainerOf(img);
            var para = c?.ElementStart.Paragraph;
            var pr = para?.ContentStart.GetInsertionPosition(LogicalDirection.Forward).GetCharacterRect(LogicalDirection.Forward) ?? Rect.Empty;
            top = rect.Value.Top - (pr.IsEmpty ? rect.Value.Top : pr.Top);
        }
        else top = rect.Value.Top - page.Top;
        return ReplacePicture(img, l with { VRelative = move ? "paragraph" : "page", VAlign = null, VOffset = Units.PxToEmu(top) });
    }

    /// <summary>The picture's unrotated rectangle in Editor coordinates (overlay position, or where the text shows it).</summary>
    private Rect? CurrentPictureRect(Image img)
    {
        var l = PictureLayouts.LayoutOf(img);
        if (l.IsOverlay) return OverlayRect(img, l, out _);
        try
        {
            if (!img.IsVisible) return null;
            var b = img.TransformToAncestor(Editor).TransformBounds(new Rect(0, 0, img.ActualWidth, img.ActualHeight));
            var (w, h) = PictureSize(img);
            return new Rect(b.X + b.Width / 2 - w / 2, b.Y + b.Height / 2 - h / 2, w, h);
        }
        catch (InvalidOperationException) { return null; }
    }

    /// <summary>A behind / in-front picture dragged by delta (Editor units): new offsets; the anchor follows like Word.</summary>
    private void MoveFloatingPicture(Image img, Vector delta) { if (!Editor.IsReadOnly) MovePictureBy(img, delta); }

    private Image MovePictureBy(Image img, Vector delta)
    {
        var l = PictureLayouts.LayoutOf(img);
        if (!l.IsOverlay || OverlayRect(img, l, out var oldPage) is not Rect r) return img;
        var target = new Rect(r.X + delta.X, r.Y + delta.Y, r.Width, r.Height);
        // The anchor goes to the paragraph at the picture's new top when it moves with the text or changes page.
        Paragraph moveTo = null;
        var newPageIndex = PageIndexAt(Math.Max(0, target.Top));
        if (l.MovesWithText || newPageIndex != oldPage)
        {
            var probe = new Point(_page.Margins.Left + 2, Math.Clamp(target.Top, _pages[newPageIndex].ContentTop + 1, _pages[newPageIndex].ContentBottom - 1));
            var pos = Editor.GetPositionFromPoint(probe, true);
            var para = pos?.Paragraph;
            var current = (PictureLayouts.ContainerOf(img) as TextElement)?.ElementStart.Paragraph;
            if (para != null && para != current && para.Parent is FlowDocument or Section or ListItem) moveTo = para;
        }
        var anchorPara = moveTo ?? (PictureLayouts.ContainerOf(img) as TextElement)?.ElementStart.Paragraph;
        var pageIndex = moveTo != null ? newPageIndex : oldPage;
        var page = _pages[pageIndex];
        double paraTop = target.Top, lineTop = target.Top, charX = target.Left;
        if (anchorPara != null)
        {
            var pr = anchorPara.ContentStart.GetInsertionPosition(LogicalDirection.Forward).GetCharacterRect(LogicalDirection.Forward);
            if (!pr.IsEmpty) { paraTop = pr.Top; lineTop = pr.Top; charX = pr.Left; }
        }
        if (moveTo == null && PictureLayouts.ContainerOf(img) is TextElement c)
        {
            var lr = c.ElementStart.GetCharacterRect(LogicalDirection.Forward);
            if (!lr.IsEmpty) { lineTop = lr.Top; charX = lr.Left; }
        }
        var (x0, _) = HorizontalFrame(l.HRelative, page, charX);
        var (y0, _) = VerticalFrame(l.VRelative, page, paraTop, lineTop);
        var next = l with
        {
            HAlign = null, HOffset = Units.PxToEmu(target.X - x0),
            VAlign = null, VOffset = Units.PxToEmu(target.Y - y0),
        };
        return ReplacePicture(img, next, moveTo: moveTo);
    }

    /// <summary>The width a picture's rotated bounding box may take where the picture is (no limit behind / in front of the text).</summary>
    private double PictureRoom(Image img)
    {
        var l = PictureLayouts.LayoutOf(img);
        if (l.IsOverlay || PictureLayouts.ContainerOf(img) is not TextElement c || DocHelpers.FindAncestor<Paragraph>(c) is not Paragraph para) return double.PositiveInfinity;
        var room = TableOps.AvailableWidth(para.Parent, _page.ContentWidth);
        room -= Math.Max(0, para.Margin.Left) + Math.Max(0, para.Margin.Right) + para.Padding.Left + para.Padding.Right;
        if (!l.WrapsText) room -= Math.Max(0, para.TextIndent);
        else if (l.Wrap != PictureWrap.TopAndBottom) room -= Units.EmuToPx(l.DistL) + Units.EmuToPx(l.DistR); // the Figure's padding
        return Math.Max(24, room);
    }

    /// <summary>A resize handle was dragged: the picture gets the new box (Editor coordinates, unrotated). One undo step.</summary>
    private Image ApplyPictureRect(Image img, Rect target)
    {
        var (w, h) = PictureSize(img);
        if (Math.Abs(target.Width - w) < 0.1 && Math.Abs(target.Height - h) < 0.1) return img;
        var l = PictureLayouts.LayoutOf(img);
        var next = l;
        if (l.IsOverlay && OverlayRect(img, l, out _) is Rect old && OverlayRect(img, l with { HAlign = null, HOffset = 0, VAlign = null, VOffset = 0 }, out _) is Rect origin)
        {
            // An aligned picture stays aligned when that is where the handle put it.
            double Aligned(string align, double start, double shrink) =>
                start + shrink * (align switch { "center" => 0.5, "right" or "bottom" or "outside" => 1, _ => 0 });
            if (Math.Abs(Aligned(l.HAlign, old.X, old.Width - target.Width) - target.X) > 0.1)
                next = next with { HAlign = null, HOffset = Units.PxToEmu(target.X - origin.X) };
            if (Math.Abs(Aligned(l.VAlign, old.Y, old.Height - target.Height) - target.Y) > 0.1)
                next = next with { VAlign = null, VOffset = Units.PxToEmu(target.Y - origin.Y) };
        }
        return ReplacePicture(img, next, target.Width, target.Height);
    }

    /// <summary>The rotation handle was dragged. One undo step.</summary>
    private Image RotatePictureTo(Image img, double degrees)
    {
        var rot = (int)(Math.Round(degrees * 60000) % 21600000);
        if (rot < 0) rot += 21600000;
        var l = PictureLayouts.LayoutOf(img);
        return rot == l.Rotation ? img : ReplaceRotated(img, l with { Rotation = rot });
    }

    /// <summary>Gives a picture a layout with another rotation; one in the text shrinks when it would be wider than its room.</summary>
    private Image ReplaceRotated(Image img, PictureLayoutInfo next)
    {
        var (w, h) = PictureSize(img);
        var (nw, nh) = PictureLayouts.FitWidth(w, h, next.RotationDegrees, PictureRoom(img));
        return nw < w ? ReplacePicture(img, next, nw, nh) : ReplacePicture(img, next);
    }

    private Image SetPictureSize(double? width, double? height)
    {
        var img = SelectedPicture();
        if (img == null) return null;
        var (w, h) = PictureSize(img);
        var ratio = h / Math.Max(1, w);
        if (width is double nw) { w = nw; h = nw * ratio; }
        else if (height is double nh) { h = nh; w = nh / ratio; }
        else return img;
        return ReplacePicture(img, PictureLayouts.LayoutOf(img), w, h);
    }

    private Image ResetPicture()
    {
        var img = SelectedPicture();
        if (img?.Source is not ImageSource src) return null;
        double w = src.Width, h = src.Height;
        if (img.Tag is ImageData { OriginalWidth: > 0 } d && d.OriginalRunXml != null) { w = d.OriginalWidth; h = d.OriginalHeight; }
        if (w > _page.ContentWidth) { h *= _page.ContentWidth / w; w = _page.ContentWidth; }
        var l = PictureLayouts.LayoutOf(img) with { Rotation = 0, FlipH = false, FlipV = false };
        return ReplacePicture(img, l, w, h);
    }

    private void EditAltText()
    {
        var img = SelectedPicture();
        if (img == null) return;
        var dlg = new InputDialog("Alt Text", "How would you describe this picture to someone who can't see it?", PictureLayouts.LayoutOf(img).Descr ?? "") { Owner = this };
        if (dlg.ShowDialog() != true) return;
        var text = dlg.Value;
        ChangeSelectedLayout(l => l with { Descr = text.Length == 0 ? null : text });
    }

    private void ShowPictureLayoutDialog(int tab)
    {
        var img = SelectedPicture();
        if (img == null) return;
        var (w, h) = PictureSize(img);
        var src = img.Source;
        var dlg = new PictureLayoutDialog(PictureLayouts.LayoutOf(img), w, h, src?.Width ?? w, src?.Height ?? h, tab, lockRatio: img is not ShapeElement) { Owner = this };
        if (dlg.ShowDialog() != true || dlg.Result == null) return;
        bool sized = Math.Abs(dlg.ResultWidth - w) >= 0.5 || Math.Abs(dlg.ResultHeight - h) >= 0.5;
        var layout = dlg.Result;
        if (!PictureLayouts.LayoutOf(img).IsFloating && layout.IsFloating)
            layout = PictureLayouts.WithWrap(PictureLayouts.LayoutOf(img), layout.Wrap, OtherLayouts(img)) with
            {
                HRelative = layout.HRelative, HAlign = layout.HAlign, HOffset = layout.HOffset, VRelative = layout.VRelative, VAlign = layout.VAlign,
                VOffset = layout.VOffset, WrapText = layout.WrapText, Rotation = layout.Rotation, AllowOverlap = layout.AllowOverlap,
                LayoutInCell = layout.LayoutInCell, Locked = layout.Locked,
            };
        if (layout == PictureLayouts.LayoutOf(img) && !sized) return;
        ReplacePicture(img, layout, sized ? dlg.ResultWidth : null, sized ? dlg.ResultHeight : null);
    }

    #endregion

    #region Ribbon tab, menus, Layout Options

    private Style RibbonStyle(string key) => (Style)FindResource(key);

    private Button PicLargeButton(string label, ImageSource icon, string tip, Action click)
    {
        var panel = new StackPanel();
        panel.Children.Add(new Image { Source = icon, Width = 30, Height = 30, Margin = new Thickness(0, 2, 0, 0) });
        panel.Children.Add(new TextBlock { Text = label, Style = RibbonStyle("LargeLabel") });
        var b = new Button { Style = RibbonStyle("RibbonLarge"), ToolTip = tip, Content = panel };
        b.Click += (_, _) => click();
        return b;
    }

    private Button PicSmallButton(string label, ImageSource icon, string tip, Action click)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(new Image { Source = icon, Width = 18, Height = 18 });
        panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(5, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        var b = new Button { Style = RibbonStyle("RibbonSmallText"), ToolTip = tip, Content = panel };
        b.Click += (_, _) => click();
        return b;
    }

    private HeaderedContentControl PicGroup(string header, UIElement content) =>
        new() { Header = header, Style = RibbonStyle("RibbonGroup"), Content = content };

    private void BuildPictureTab()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(PicGroup("Adjust", PicLargeButton("Reset Picture", PictureIcons.Picture("reset"), "Reset Picture: discard size, rotation and flips", () => ResetPicture())));
        row.Children.Add(PicGroup("Accessibility", PicLargeButton("Alt Text", PictureIcons.Picture("alt"), "Alt Text: describe the picture for people who can't see it", EditAltText)));

        var arrange = new StackPanel { Orientation = Orientation.Horizontal };
        Button pos = null, wrap = null, fwd = null, back = null;
        pos = PicLargeButton("Position ▾", PictureIcons.Position(1, 1), "Position: where the picture goes on the page; text wraps around it", () => PositionMenu(pos).IsOpen = true);
        wrap = PicLargeButton("Wrap Text ▾", PictureIcons.Wrap(PictureWrap.Square), "Wrap Text: how text flows around the picture", () => WrapMenu(wrap).IsOpen = true);
        fwd = PicLargeButton("Bring Forward ▾", PictureIcons.Order("forward"), "Bring Forward: in front of other floating pictures", () => OrderMenu(fwd, true).IsOpen = true);
        back = PicLargeButton("Send Backward ▾", PictureIcons.Order("backward"), "Send Backward: behind other floating pictures", () => OrderMenu(back, false).IsOpen = true);
        arrange.Children.Add(pos);
        arrange.Children.Add(wrap);
        arrange.Children.Add(fwd);
        arrange.Children.Add(back);
        var small = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        Button align = null, rotate = null;
        align = PicSmallButton("Align ▾", PictureIcons.Align("left"), "Align: line the picture up with the margins or the page", () => AlignMenu(align).IsOpen = true);
        rotate = PicSmallButton("Rotate ▾", PictureIcons.Rotate("right"), "Rotate or flip the picture", () => RotateMenu(rotate).IsOpen = true);
        small.Children.Add(align);
        small.Children.Add(rotate);
        small.Children.Add(PicSmallButton("Layout...", PictureIcons.Wrap(PictureWrap.Tight), "More Layout Options: position, text wrapping and size", () => ShowPictureLayoutDialog(1)));
        arrange.Children.Add(small);
        row.Children.Add(PicGroup("Arrange", arrange));

        _picHeightBox = new TextBox { Width = 64, Height = 24, VerticalContentAlignment = VerticalAlignment.Center, ToolTip = "Shape Height" };
        _picWidthBox = new TextBox { Width = 64, Height = 24, VerticalContentAlignment = VerticalAlignment.Center, ToolTip = "Shape Width" };
        void SizeBox(TextBox box, bool height)
        {
            void Apply()
            {
                if (TableUnits.Parse(box.Text) is not double v || v < 4 || SelectedPicture() is not Image img) { UpdatePictureTab(); return; }
                var (w, h) = PictureSize(img);
                if (Math.Abs((height ? h : w) - v) < 0.5) return;
                if (height) SetPictureSize(null, v); else SetPictureSize(v, null);
            }
            box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Apply(); Editor.Focus(); e.Handled = true; } else if (e.Key == Key.Escape) { UpdatePictureTab(); Editor.Focus(); } };
            box.LostKeyboardFocus += (_, _) => Apply();
        }
        SizeBox(_picHeightBox, true);
        SizeBox(_picWidthBox, false);
        var sizes = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        StackPanel SizeRow(string label, TextBox box)
        {
            var p = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
            p.Children.Add(new TextBlock { Text = label, Width = 50, VerticalAlignment = VerticalAlignment.Center, FontSize = 12 }.Bind(TextBlock.ForegroundProperty, "TextBrush"));
            p.Children.Add(box);
            return p;
        }
        sizes.Children.Add(SizeRow("Height:", _picHeightBox));
        sizes.Children.Add(SizeRow("Width:", _picWidthBox));
        sizes.Children.Add(PicSmallButton("Size...", PictureIcons.Picture("size"), "Size: height, width, rotation", () => ShowPictureLayoutDialog(2)));
        row.Children.Add(PicGroup("Size", sizes));

        _pictureTab = new TabItem
        {
            Header = "Picture Format",
            Style = RibbonStyle("RibbonContextualTab"),
            Visibility = Visibility.Collapsed,
            Content = row,
        };
        Ribbon.Items.Add(_pictureTab);
    }

    private ContextMenu PicMenu(FrameworkElement target, IEnumerable<object> items)
    {
        var menu = new ContextMenu { PlacementTarget = target, Placement = PlacementMode.Bottom };
        foreach (var i in items) menu.Items.Add(i);
        return menu;
    }

    private MenuItem PicItem(string header, ImageSource icon, Action action, bool isChecked = false, bool enabled = true)
    {
        var mi = new MenuItem
        {
            Header = header, IsChecked = isChecked, IsEnabled = enabled, Padding = new Thickness(4, 4, 4, 4),
            Icon = icon == null ? null : new Image { Source = icon, Width = 20, Height = 20 },
        };
        mi.Click += (_, _) => { action(); UpdateToolbar(); };
        return mi;
    }

    private static MenuItem PicHeading(string text) => new() { Header = text, IsEnabled = false, FontWeight = FontWeights.SemiBold };

    private ContextMenu PositionMenu(FrameworkElement target)
    {
        var items = new List<object> { PicHeading("In Line with Text"), PicItem("In Line with Text", PictureIcons.Wrap(PictureWrap.Inline), () => SetPicturePosition(-1, 0)), PicHeading("With Text Wrapping") };
        string[] rows = { "Top", "Middle", "Bottom" }, cols = { "Left", "Center", "Right" };
        for (int r = 0; r < 3; r++)
            for (int c = 0; c < 3; c++)
            {
                int rr = r, cc = c;
                items.Add(PicItem($"Position in {rows[r]} {cols[c]} with Square Text Wrapping", PictureIcons.Position(r, c), () => SetPicturePosition(rr, cc)));
            }
        items.Add(new Separator());
        items.Add(PicItem("More Layout Options...", null, () => ShowPictureLayoutDialog(0)));
        return PicMenu(target, items);
    }

    private IEnumerable<object> WrapItems()
    {
        var img = SelectedPicture();
        var l = img == null ? PictureLayoutInfo.Default : PictureLayouts.LayoutOf(img);
        foreach (var (wrap, label) in new[]
                 {
                     (PictureWrap.Inline, "In Line with Text"), (PictureWrap.Square, "Square"), (PictureWrap.Tight, "Tight"), (PictureWrap.Through, "Through"),
                     (PictureWrap.TopAndBottom, "Top and Bottom"), (PictureWrap.BehindText, "Behind Text"), (PictureWrap.InFrontOfText, "In Front of Text"),
                 })
        {
            var w = wrap;
            yield return PicItem(label, PictureIcons.Wrap(wrap), () => SetWrap(w), l.Wrap == wrap);
        }
        yield return new Separator();
        yield return PicItem("Move with Text", null, () => SetMoveWithText(true), l.IsFloating && l.MovesWithText, l.IsFloating);
        yield return PicItem("Fix Position on Page", null, () => SetMoveWithText(false), l.IsFloating && !l.MovesWithText, l.IsFloating);
        yield return new Separator();
        yield return PicItem("More Layout Options...", null, () => ShowPictureLayoutDialog(1));
    }

    private ContextMenu WrapMenu(FrameworkElement target) => PicMenu(target, WrapItems());

    private IEnumerable<object> OrderItems(bool forward) => forward
        ? new object[]
        {
            PicItem("Bring Forward", PictureIcons.Order("forward"), () => Arrange("forward")),
            PicItem("Bring to Front", PictureIcons.Order("front"), () => Arrange("front")),
            PicItem("Bring in Front of Text", PictureIcons.Order("frontText"), () => Arrange("frontText")),
        }
        : new object[]
        {
            PicItem("Send Backward", PictureIcons.Order("backward"), () => Arrange("backward")),
            PicItem("Send to Back", PictureIcons.Order("back"), () => Arrange("back")),
            PicItem("Send Behind Text", PictureIcons.Order("behindText"), () => Arrange("behindText")),
        };

    private ContextMenu OrderMenu(FrameworkElement target, bool forward) => PicMenu(target, OrderItems(forward));

    private ContextMenu AlignMenu(FrameworkElement target)
    {
        var floating = SelectedPicture() is Image img && PictureLayouts.LayoutOf(img).IsFloating;
        var items = new List<object>();
        foreach (var (key, label) in new[] { ("left", "Align Left"), ("center", "Align Center"), ("right", "Align Right"), (null, null), ("top", "Align Top"), ("middle", "Align Middle"), ("bottom", "Align Bottom") })
        {
            if (key == null) { items.Add(new Separator()); continue; }
            var k = key;
            items.Add(PicItem(label, PictureIcons.Align(key == "middle" ? "middle" : key), () => AlignPicture(k, _alignToPage), enabled: floating));
        }
        items.Add(new Separator());
        items.Add(PicItem("Align to Page", null, () => _alignToPage = true, _alignToPage));
        items.Add(PicItem("Align to Margin", null, () => _alignToPage = false, !_alignToPage));
        return PicMenu(target, items);
    }

    private bool _alignToPage;

    private ContextMenu RotateMenu(FrameworkElement target) => PicMenu(target, new object[]
    {
        PicItem("Rotate Right 90°", PictureIcons.Rotate("right"), () => RotatePicture("right")),
        PicItem("Rotate Left 90°", PictureIcons.Rotate("left"), () => RotatePicture("left")),
        PicItem("Flip Vertical", PictureIcons.Rotate("flipV"), () => RotatePicture("flipV")),
        PicItem("Flip Horizontal", PictureIcons.Rotate("flipH"), () => RotatePicture("flipH")),
        new Separator(),
        PicItem("More Rotation Options...", null, () => ShowPictureLayoutDialog(2)),
    });

    /// <summary>Right-click menu hook (MainWindow.Editing.cs): Wrap Text, Bring to Front, Send to Back, Size and Position, Alt Text.</summary>
    private void AddPictureMenuItems(ContextMenu menu)
    {
        if (SelectedPicture() == null) return;
        AddPictureItems(menu.Items);
        menu.Items.Add(new Separator());
    }

    private void AddPictureItems(ItemCollection items)
    {
        MenuItem Sub(string header, ImageSource icon, IEnumerable<object> children)
        {
            var mi = new MenuItem { Header = header, Icon = new Image { Source = icon, Width = 20, Height = 20 } };
            foreach (var c in children) mi.Items.Add(c);
            return mi;
        }
        items.Add(Sub("Wrap Text", PictureIcons.Wrap(PictureWrap.Square), WrapItems()));
        items.Add(Sub("Bring to Front", PictureIcons.Order("front"), OrderItems(true)));
        items.Add(Sub("Send to Back", PictureIcons.Order("back"), OrderItems(false)));
        items.Add(PicItem("Size and Position...", PictureIcons.Picture("size"), () => ShowPictureLayoutDialog(0)));
        items.Add(PicItem("Edit Alt Text...", PictureIcons.Picture("alt"), EditAltText));
    }

    /// <summary>Right-click on a behind / in-front picture (the editor's own menu belongs to the text).</summary>
    private void ShowPictureContextMenu()
    {
        var menu = new ContextMenu { PlacementTarget = _frontPictures, Placement = PlacementMode.MousePoint };
        MenuItem Cmd(string header, RoutedCommand command, string gesture)
        {
            var mi = new MenuItem { Header = header, InputGestureText = gesture };
            mi.Click += (_, _) => command.Execute(null, Editor);
            return mi;
        }
        menu.Items.Add(Cmd("Cut", ApplicationCommands.Cut, "Ctrl+X"));
        menu.Items.Add(Cmd("Copy", ApplicationCommands.Copy, "Ctrl+C"));
        menu.Items.Add(Cmd("Delete", EditingCommands.Delete, "Del"));
        menu.Items.Add(new Separator());
        if (SelectedPicture() is ShapeElement) AddShapeItems(menu.Items); // MainWindow.Shapes.cs
        else AddPictureItems(menu.Items);
        menu.IsOpen = true;
    }

    /// <summary>The Layout Options button next to a selected picture: Word's wrap-style popup.</summary>
    private void ShowLayoutOptions(FrameworkElement button) => ShowLayoutOptions(button, false);

    /// <param name="inPage">Screenshots: the panel is placed in the page view instead of a popup window.</param>
    private void ShowLayoutOptions(FrameworkElement button, bool inPage)
    {
        var img = SelectedPicture();
        if (img == null) return;
        var l = PictureLayouts.LayoutOf(img);
        var root = new StackPanel { Margin = new Thickness(10), Width = 200 };
        var titleRow = new DockPanel();
        var close = new Button { Content = "✕", Width = 20, Height = 20, Padding = new Thickness(0), BorderThickness = new Thickness(0), Background = Brushes.Transparent, Focusable = false };
        DockPanel.SetDock(close, Dock.Right);
        titleRow.Children.Add(close);
        titleRow.Children.Add(new TextBlock { Text = "Layout Options", FontWeight = FontWeights.SemiBold, FontSize = 13 });
        root.Children.Add(titleRow);
        Button WrapButton(PictureWrap wrap, string tip)
        {
            var b = new Button
            {
                Width = 40, Height = 40, Margin = new Thickness(0, 0, 4, 4), Padding = new Thickness(2), Focusable = false, ToolTip = tip,
                Background = Services.Theme.Brush(l.Wrap == wrap ? "CheckedBackground" : "PaneBackground"),
                BorderBrush = Services.Theme.Brush(l.Wrap == wrap ? "AccentBrush" : "RibbonBorder"),
                Content = new Image { Source = PictureIcons.Wrap(wrap), Width = 32, Height = 32 },
            };
            b.Click += (_, _) => { _layoutPopup.IsOpen = false; SetWrap(wrap); };
            return b;
        }
        root.Children.Add(new TextBlock { Text = "In Line with Text", Margin = new Thickness(0, 8, 0, 4), Foreground = Services.Theme.Brush("SubtleTextBrush") });
        root.Children.Add(WrapButton(PictureWrap.Inline, "In Line with Text"));
        root.Children.Add(new TextBlock { Text = "With Text Wrapping", Margin = new Thickness(0, 6, 0, 4), Foreground = Services.Theme.Brush("SubtleTextBrush") });
        var grid = new WrapPanel();
        foreach (var (w, tip) in new[] { (PictureWrap.Square, "Square"), (PictureWrap.Tight, "Tight"), (PictureWrap.Through, "Through"), (PictureWrap.TopAndBottom, "Top and Bottom"), (PictureWrap.BehindText, "Behind Text"), (PictureWrap.InFrontOfText, "In Front of Text") })
            grid.Children.Add(WrapButton(w, tip));
        root.Children.Add(grid);
        var move = new RadioButton { Content = "Move with text", IsChecked = l.IsFloating && l.MovesWithText, IsEnabled = l.IsFloating, Margin = new Thickness(0, 6, 0, 2) };
        var fix = new RadioButton { Content = "Fix position on page", IsChecked = l.IsFloating && !l.MovesWithText, IsEnabled = l.IsFloating, Margin = new Thickness(0, 2, 0, 6) };
        move.Checked += (_, _) => { if (_layoutPopup.IsOpen) { _layoutPopup.IsOpen = false; SetMoveWithText(true); } };
        fix.Checked += (_, _) => { if (_layoutPopup.IsOpen) { _layoutPopup.IsOpen = false; SetMoveWithText(false); } };
        root.Children.Add(move);
        root.Children.Add(fix);
        var more = new TextBlock { Text = "See more...", Foreground = (Brush)FindResource("AccentBrush"), Cursor = Cursors.Hand, TextDecorations = TextDecorations.Underline };
        more.MouseLeftButtonUp += (_, _) => { _layoutPopup.IsOpen = false; ShowPictureLayoutDialog(1); };
        root.Children.Add(more);
        if (_layoutPopup != null) _layoutPopup.IsOpen = false;
        _layoutPopup = new Popup
        {
            PlacementTarget = button, Placement = PlacementMode.Right, HorizontalOffset = 4, StaysOpen = false, AllowsTransparency = true,
            Child = new Border
            {
                Background = Services.Theme.Brush("PaneBackground"), BorderBrush = Services.Theme.Brush("MenuBorder"), BorderThickness = new Thickness(1),
                Child = root, Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 8, ShadowDepth = 2, Opacity = 0.25 }, Margin = new Thickness(0, 0, 8, 8),
            }.Bind(TextElement.ForegroundProperty, "TextBrush"),
        };
        close.Click += (_, _) => _layoutPopup.IsOpen = false;
        if (inPage)
        {
            var panel = (FrameworkElement)_layoutPopup.Child;
            _layoutPopup.Child = null;
            var at = button.TranslatePoint(new Point(button.ActualWidth + 4, 0), PageHost);
            panel.HorizontalAlignment = HorizontalAlignment.Left;
            panel.VerticalAlignment = VerticalAlignment.Top;
            panel.Margin = new Thickness(at.X, at.Y, 0, 0);
            PageHost.Children.Add(panel);
            return;
        }
        _layoutPopup.IsOpen = true;
    }

    /// <summary>--tab "Picture Format" (screenshots): selects the first picture first.</summary>
    private bool SelectPictureTab(string name)
    {
        if (!string.Equals(name, "Picture Format", StringComparison.OrdinalIgnoreCase) && !name.StartsWith("Layout Options", StringComparison.OrdinalIgnoreCase)) return false;
        var popup = name.StartsWith("Layout Options", StringComparison.OrdinalIgnoreCase);
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
        {
            RepaginateNow(true);
            var imgs = PictureLayouts.Pictures(Editor.Document).Where(i => i is not ShapeElement).ToList();
            var img = imgs.FirstOrDefault(i => PictureLayouts.LayoutOf(i).Wrap == PictureWrap.Square) ?? imgs.FirstOrDefault();
            if (img == null) return;
            SelectPicture(img);
            UpdatePictureTab();
            Ribbon.SelectedItem = _pictureTab;
            if (popup)
            {
                UpdateLayout();
                if (_frontPictures.LayoutOptionsButton is Button b) ShowLayoutOptions(b, inPage: true);
            }
        });
        return true;
    }

    #endregion

    #region Printing

    /// <summary>Print/PDF hook (CreatePagedPaginator): draws the behind / in-front pictures on their printed pages.</summary>
    private DocumentPaginator WithFloatingPictures(DocumentPaginator inner)
    {
        if (!_hasFloatingPictures) return inner;
        RefreshFloatingPictures();
        var items = _behindPictures.Items.Concat(_frontPictures.Items).ToList();
        if (items.Count == 0) return inner;
        return new FloatingPicturePaginator(inner, items);
    }

    #endregion

    #region Self-test

    partial void SelfTestPictureLayout(Action<string, Func<bool>> step, string folder)
    {
        void Pump() => Dispatcher.Invoke(DispatcherPriority.ContextIdle, new Action(() => { }));
        void UndoStep() { Editor.Undo(); Pump(); RefreshFloatingPictures(); }
        void RedoStep() { Editor.Redo(); Pump(); RefreshFloatingPictures(); }
        var tests = Path.GetFullPath(Path.Combine(folder, ".."));
        var docPath = Path.Combine(tests, "pictures.docx");
        void Save(string name) => FileFormats.Save(Editor.Document, _page, Path.Combine(folder, name), _sourcePackage, _sections, _review);
        Image Pic(string descr) => PictureLayouts.Pictures(Editor.Document).FirstOrDefault(i => PictureLayouts.LayoutOf(i).Descr == descr);
        PictureLayoutInfo L(Image i) => PictureLayouts.LayoutOf(i);
        bool Select(Image i) { if (i == null) return false; SelectPicture(i); UpdatePictureTab(); return SelectedPicture() == i; }
        static string DrawingXml(string path)
        {
            using var pkg = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(path, false);
            // Namespace declarations and "<x />" spacing depend on the serializer: compare the drawing XML without them.
            static string Norm(string x) => System.Text.RegularExpressions.Regex.Replace(
                System.Text.RegularExpressions.Regex.Replace(x, @" xmlns:\w+=""[^""]*""", ""), @"\s+/>", "/>");
            return string.Join("\n", pkg.MainDocumentPart.Document.Body.Descendants<DocumentFormat.OpenXml.Wordprocessing.Drawing>().Select(d => Norm(d.OuterXml)));
        }

        if (!File.Exists(docPath)) { step("pictures: tests\\pictures.docx exists (run make_pictures.py)", () => false); return; }
        OpenFile(docPath);
        RepaginateNow(true);
        Pump();
        RefreshFloatingPictures();

        step("pictures: layouts read (square, tight, top-bottom, behind, in front, rotated, alt text)", () =>
        {
            var all = PictureLayouts.Pictures(Editor.Document).Select(L).ToList();
            return all.Any(l => l.Wrap == PictureWrap.Square) && all.Any(l => l.Wrap == PictureWrap.Tight) && all.Any(l => l.Wrap == PictureWrap.TopAndBottom)
                   && all.Any(l => l.Wrap == PictureWrap.BehindText) && all.Count(l => l.Wrap == PictureWrap.InFrontOfText) >= 2
                   && all.Any(l => l.Rotation != 0) && all.Any(l => l.FlipH) && all.Any(l => l.Descr == "Inline picture");
        });
        step("pictures: wrapped pictures are Figures and the text wraps beside them", () =>
        {
            var sq = Pic("Square left");
            if (sq?.Parent is not BlockUIContainer { Parent: Figure fig } || fig.HorizontalAnchor != FigureHorizontalAnchor.ContentLeft) return false;
            var para = (Paragraph)fig.Parent;
            var img = sq.TransformToAncestor(Editor).TransformBounds(new Rect(0, 0, sq.ActualWidth, sq.ActualHeight));
            // Some text of the anchor paragraph is on a line beside the picture (to its right).
            for (var p = para.ContentStart; p != null && p.CompareTo(para.ContentEnd) < 0; p = p.GetNextInsertionPosition(LogicalDirection.Forward))
            {
                var r = p.GetCharacterRect(LogicalDirection.Forward);
                if (!r.IsEmpty && r.Top > img.Top + 2 && r.Bottom < img.Bottom - 2 && r.Left >= img.Right - 1) return true;
            }
            return false;
        });
        step("pictures: right-aligned square picture sits at the right of the column", () =>
            Pic("Square right")?.Parent is BlockUIContainer { Parent: Figure { HorizontalAnchor: FigureHorizontalAnchor.ContentRight } });
        step("pictures: behind / in front pictures leave the flow and are drawn on the layers", () =>
        {
            var b = Pic("Behind text");
            var f = Pic("Front low");
            return b != null && f != null && b.Opacity == 0 && f.Opacity == 0 && b.Parent is InlineUIContainer && b.Margin.Right < 0
                   && _behindPictures.Items.Any(i => i.Image == b) && _frontPictures.Items.Count(i => i.Image == f || i.Image == Pic("Front high")) == 2;
        });
        step("pictures: in-front pictures drawn in relativeHeight order", () =>
        {
            var items = _frontPictures.Items.ToList();
            int lo = items.FindIndex(i => i.Image == Pic("Front low")), hi = items.FindIndex(i => i.Image == Pic("Front high"));
            return lo >= 0 && hi > lo && L(items[hi].Image).RelativeHeight > L(items[lo].Image).RelativeHeight;
        });
        step("pictures: position relative to page and to margin", () =>
        {
            var page = Pic("Front low");
            var item = _frontPictures.Items.First(i => i.Image == page);
            // Front low: 1in from the page's left edge, 2in below the top margin.
            return Math.Abs(item.PageRect.X - 96) < 1 && Math.Abs(item.PageRect.Y - (_page.Margins.Top + 192)) < 1;
        });

        step("pictures: Picture Format tab appears on picture selection and hides after", () =>
        {
            var shown = Select(Pic("Inline picture")) && _pictureTab.Visibility == Visibility.Visible;
            var start = Editor.Document.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
            Editor.Selection.Select(start, start);
            UpdatePictureTab();
            return shown && _pictureTab.Visibility == Visibility.Collapsed;
        });

        // ---- each wrap style, undo/redo ----
        var undoBase = 0;
        foreach (var wrap in new[] { PictureWrap.Square, PictureWrap.Tight, PictureWrap.Through, PictureWrap.TopAndBottom, PictureWrap.BehindText, PictureWrap.InFrontOfText, PictureWrap.Inline })
        {
            step($"pictures: wrap {wrap} applies, displays and undoes", () =>
            {
                Select(Pic("Inline picture"));
                var before = L(SelectedPicture()).Wrap;
                var img = SetWrap(wrap);
                Pump();
                var l = L(img);
                bool shown = wrap switch
                {
                    PictureWrap.Inline => img.Parent is InlineUIContainer && img.Opacity > 0,
                    PictureWrap.BehindText => img.Parent is InlineUIContainer && img.Opacity == 0 && _behindPictures.Items.Any(i => i.Image == img),
                    PictureWrap.InFrontOfText => img.Parent is InlineUIContainer && img.Opacity == 0 && _frontPictures.Items.Any(i => i.Image == img),
                    PictureWrap.TopAndBottom => img.Parent is BlockUIContainer { Parent: Figure { WrapDirection: WrapDirection.None } },
                    _ => img.Parent is BlockUIContainer { Parent: Figure },
                };
                if (l.Wrap != wrap || !shown || SelectedPicture() != img) return false;
                if (wrap == PictureWrap.Inline) return before == PictureWrap.InFrontOfText; // last one: keep it in line
                UndoStep();
                Pump();
                var back = L(Pic("Inline picture")).Wrap == before;
                RedoStep();
                Pump();
                undoBase++;
                return back && L(Pic("Inline picture")).Wrap == wrap;
            });
        }

        // ---- z-order ----
        step("pictures: Bring Forward / Send Backward / to Front / to Back reorder in-front pictures", () =>
        {
            Select(Pic("Front low"));
            Arrange("forward");
            Pump();
            var up = L(Pic("Front low")).RelativeHeight > L(Pic("Front high")).RelativeHeight
                     && _frontPictures.Items.ToList().FindIndex(i => i.Image == Pic("Front low")) > _frontPictures.Items.ToList().FindIndex(i => i.Image == Pic("Front high"));
            Select(Pic("Front low"));
            Arrange("backward");
            var down = L(Pic("Front low")).RelativeHeight < L(Pic("Front high")).RelativeHeight;
            Select(Pic("Front low"));
            Arrange("front");
            var front = _frontPictures.Items[^1].Image == Pic("Front low");
            Select(Pic("Front low"));
            Arrange("back");
            var back = _frontPictures.Items[0].Image == Pic("Front low");
            UndoStep();
            var undone = _frontPictures.Items[^1].Image == Pic("Front low") || L(Pic("Front low")).RelativeHeight > L(Pic("Front high")).RelativeHeight;
            RedoStep();
            return up && down && front && back && undone;
        });
        step("pictures: Send Behind Text / Bring in Front of Text switch layers", () =>
        {
            Select(Pic("Front high"));
            Arrange("behindText");
            Pump();
            var behind = L(Pic("Front high")).Wrap == PictureWrap.BehindText && _behindPictures.Items.Any(i => i.Image == Pic("Front high"));
            Select(Pic("Front high"));
            Arrange("frontText");
            Pump();
            return behind && L(Pic("Front high")).Wrap == PictureWrap.InFrontOfText && _frontPictures.Items.Any(i => i.Image == Pic("Front high"));
        });

        // ---- position presets, align, rotate, move ----
        step("pictures: Position presets (square wrap, aligned to the margin)", () =>
        {
            Select(Pic("Tight"));
            var img = SetPicturePosition(0, 2);
            var l = L(img);
            var ok = l.HAlign == "right" && l.HRelative == "margin" && l.VAlign == "top" && l.VRelative == "margin"
                     && img.Parent is BlockUIContainer { Parent: Figure { HorizontalAnchor: FigureHorizontalAnchor.ContentRight } };
            UndoStep();
            Pump();
            return ok && L(Pic("Tight")).HAlign == null;
        });
        step("pictures: Align Center (margin) on an in-front picture", () =>
        {
            Select(Pic("Front high"));
            var img = AlignPicture("center", false);
            Pump();
            var item = _frontPictures.Items.FirstOrDefault(i => i.Image == img);
            return L(img).HAlign == "center" && item != null && Math.Abs(item.PageRect.X + item.PageRect.Width / 2 - (_page.Margins.Left + _page.ContentWidth / 2)) < 1;
        });
        step("pictures: rotate right / flip, undo", () =>
        {
            Select(Pic("Inline picture"));
            var img = RotatePicture("right");
            var rot = L(img).Rotation == 5400000 && img.RenderTransform is TransformGroup;
            img = RotatePicture("flipH");
            var flip = L(img).FlipH;
            UndoStep();
            Pump();
            return rot && flip && !L(Pic("Inline picture")).FlipH && L(Pic("Inline picture")).Rotation == 5400000;
        });
        step("pictures: moving an in-front picture by API updates its offsets (one undo step)", () =>
        {
            var img = Pic("Front low");
            Select(img);
            var before = _frontPictures.Items.First(i => i.Image == img).Rect;
            var oldOffset = L(img).HOffset;
            img = MovePictureBy(img, new Vector(48, 24));
            Pump();
            RefreshFloatingPictures();
            var after = _frontPictures.Items.First(i => i.Image == img).Rect;
            var moved = Math.Abs(after.X - before.X - 48) < 1.5 && Math.Abs(after.Y - before.Y - 24) < 1.5 && L(img).HOffset == oldOffset + Units.PxToEmu(48);
            UndoStep();
            Pump();
            RefreshFloatingPictures();
            var back = _frontPictures.Items.First(i => i.Image == Pic("Front low")).Rect;
            return moved && Math.Abs(back.X - before.X) < 1 && Math.Abs(back.Y - before.Y) < 1;
        });
        step("pictures: Delete removes a selected in-front picture; undo brings it back", () =>
        {
            Select(Pic("Front low"));
            EditingCommands.Delete.Execute(null, Editor);
            Pump();
            RefreshFloatingPictures();
            var gone = Pic("Front low") == null && _frontPictures.Items.All(i => PictureLayouts.LayoutOf(i.Image).Descr != "Front low");
            UndoStep();
            Pump();
            RefreshFloatingPictures();
            return gone && Pic("Front low") is Image back && back.Tag is ImageData && _frontPictures.Items.Any(i => i.Image == back);
        });
        step("pictures: alt text and size change", () =>
        {
            Select(Pic("Rotated"));
            var img = ChangeSelectedLayout(l => l with { Descr = "Rotated, described" });
            img = SetPictureSize(150, null);
            return L(img).Descr == "Rotated, described" && Math.Abs(img.Width - 150) < 0.5;
        });

        // ---- save (preserve + new) and reopen ----
        var preserved = Path.Combine(folder, "pictures_edited.docx");
        string beforeXml = null;
        step("pictures: save (preserve) -> reopen keeps wrap, z-order, position, rotation, alt text", () =>
        {
            var expect = PictureLayouts.Pictures(Editor.Document).Select(L).Select(l => (l.Descr, l.Wrap, l.IsFloating ? l.RelativeHeight : 0, l.HAlign, l.HOffset, l.VOffset, l.Rotation, l.FlipH)).OrderBy(x => x.Descr).ToList();
            Save("pictures_edited.docx");
            OpenFile(preserved);
            RepaginateNow(true);
            var got = PictureLayouts.Pictures(Editor.Document).Select(L).Select(l => (l.Descr, l.Wrap, l.IsFloating ? l.RelativeHeight : 0, l.HAlign, l.HOffset, l.VOffset, l.Rotation, l.FlipH)).OrderBy(x => x.Descr).ToList();
            beforeXml = DrawingXml(preserved);
            return expect.SequenceEqual(got) && got.Any(x => x.Descr == "Rotated, described");
        });
        step("pictures: untouched pictures keep their drawing XML byte for byte", () =>
        {
            var orig = DrawingXml(docPath).Split('\n');
            var now = beforeXml.Split('\n');
            // "Square right" and "Behind text" were never touched.
            return new[] { "Square right", "Behind text", "Top and bottom" }.All(d => orig.First(x => x.Contains($"descr=\"{d}\"")) is string o && now.Contains(o));
        });
        step("pictures: new document with a floating picture saves a valid wp:anchor and reopens", () =>
        {
            NewDocument(force: true);
            Editor.Focus();
            Editor.Selection.Text = string.Concat(Enumerable.Repeat("Some text to wrap around the picture. ", 30));
            Editor.CaretPosition = Editor.Document.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
            Formatting.InsertImage(Editor, File.ReadAllBytes(Path.Combine(tests, "pic.png")), "image/png", _page.ContentWidth);
            Pump();
            Select(PictureLayouts.Pictures(Editor.Document).First());
            var img = SetWrap(PictureWrap.Square);
            img = RotatePicture("left");
            img = ChangeSelectedLayout(l => l with { Descr = "New floating" });
            Save("pictures_new.docx");
            Select(img);
            img = SetWrap(PictureWrap.BehindText);
            Save("pictures_new_behind.docx");
            OpenFile(Path.Combine(folder, "pictures_new.docx"));
            var l1 = L(PictureLayouts.Pictures(Editor.Document).First());
            var xml = DrawingXml(Path.Combine(folder, "pictures_new.docx"));
            OpenFile(Path.Combine(folder, "pictures_new_behind.docx"));
            var l2 = L(PictureLayouts.Pictures(Editor.Document).First());
            return l1.Wrap == PictureWrap.Square && l1.Rotation == 16200000 && l1.Descr == "New floating" && xml.Contains("wp:anchor") && xml.Contains("wrapSquare")
                   && l2.Wrap == PictureWrap.BehindText && xml.Contains("relativeHeight");
        });
        step("pictures: PDF export draws floating pictures (same page count)", () =>
        {
            OpenFile(docPath);
            RepaginateNow(true);
            var screen = _pages.Count;
            var pdf = Path.Combine(folder, "pictures.pdf");
            var pages = ExportPdfTo(pdf);
            var paginator = CreatePaginator();
            paginator.ComputePageCount();
            int drawn = 0;
            for (int i = 0; i < paginator.PageCount; i++)
                if (HasPictureDrawing(paginator.GetPage(i).Visual)) drawn++;
            return pages == screen && File.Exists(pdf) && new FileInfo(pdf).Length > 1000 && drawn > 0;
        });
        step("pictures: complex.docx floating picture now floats (Figure)", () =>
        {
            OpenFile(Path.Combine(tests, "complex.docx"));
            return PictureLayouts.Pictures(Editor.Document).Any(i => i.Parent is BlockUIContainer { Parent: Figure });
        });
        step("pictures: typing in large.docx skips picture refreshes (no floating pictures)", () =>
        {
            OpenFile(Path.Combine(tests, "large.docx"));
            Pump();
            return !_hasFloatingPictures && !_pictureRefreshPending;
        });
    }

    private static bool HasPictureDrawing(Visual v)
    {
        static bool InDrawing(Drawing d) => d is ImageDrawing || d is DrawingGroup g && g.Children.Any(InDrawing);
        if (v is DrawingVisual && VisualTreeHelper.GetDrawing(v) is Drawing d && InDrawing(d)) return true;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(v); i++)
            if (VisualTreeHelper.GetChild(v, i) is Visual c && HasPictureDrawing(c)) return true;
        return false;
    }

    #endregion
}

/// <summary>Draws the behind / in-front pictures onto printed pages (positions taken from the page view).</summary>
public sealed class FloatingPicturePaginator : DocumentPaginator
{
    private readonly DocumentPaginator _inner;
    private readonly List<FloatingPicture> _items;
    private readonly Dictionary<int, DocumentPage> _cache = new();

    public FloatingPicturePaginator(DocumentPaginator inner, List<FloatingPicture> items)
    {
        _inner = inner;
        _items = items;
    }

    public override bool IsPageCountValid => _inner.IsPageCountValid;
    public override int PageCount => _inner.PageCount;
    public override Size PageSize { get => _inner.PageSize; set => _inner.PageSize = value; }
    public override IDocumentPaginatorSource Source => _inner.Source;
    public override void ComputePageCount() => _inner.ComputePageCount();

    public override DocumentPage GetPage(int pageNumber)
    {
        if (_cache.TryGetValue(pageNumber, out var cached)) return cached;
        var page = _inner.GetPage(pageNumber);
        var mine = _items.Where(i => i.PageIndex == pageNumber).ToList();
        if (page == DocumentPage.Missing || page.Visual == null || mine.Count == 0) return _cache[pageNumber] = page;
        var root = new ContainerVisual();
        DrawingVisual Layer(IEnumerable<FloatingPicture> pics)
        {
            var dv = new DrawingVisual();
            using var dc = dv.RenderOpen();
            foreach (var p in pics.OrderBy(p => p.Layout.RelativeHeight)) FloatingPictureLayer.DrawObject(dc, p.Image, p.Source, p.PageRect, p.Layout);
            return dv;
        }
        var behind = mine.Where(i => i.Layout.Wrap == PictureWrap.BehindText).ToList();
        var front = mine.Where(i => i.Layout.Wrap != PictureWrap.BehindText).ToList();
        if (behind.Count > 0) root.Children.Add(Layer(behind));
        if (VisualTreeHelper.GetParent(page.Visual) is ContainerVisual old) old.Children.Remove(page.Visual);
        root.Children.Add(page.Visual);
        if (front.Count > 0) root.Children.Add(Layer(front));
        return _cache[pageNumber] = new DocumentPage(root, page.Size, page.BleedBox, page.ContentBox);
    }
}
