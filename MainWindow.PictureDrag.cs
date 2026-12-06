using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using OpenPage.Controls;
using OpenPage.Document;

namespace OpenPage;

/*
 * Moving pictures with the mouse, like Word (behind / in-front pictures are dragged in FloatingPictureLayer):
 *  - In Line with Text: press on the picture (it is selected) and drag; a drop caret follows the text position under
 *    the mouse and a dashed outline the picture. On release the picture moves there (ReplacePicture with insertAt: the
 *    container is replaced by a copy at the new place, one undo step; EmbeddedRepair restores the Image on undo/redo).
 *  - Square / Tight / Through / Top and Bottom (a Figure): on release the Figure is anchored at the paragraph under the
 *    mouse and aligned left / center / right of the column from where the outline was dropped (the display model of
 *    PictureLayout.cs: wrapped pictures sit at their anchor paragraph, left / center / right).
 *  - The move cursor (four-way arrow) shows over a selected picture; the resize handles keep their own cursors.
 */
public partial class MainWindow
{
    private (Image Image, Point Start, bool Moving)? _picDrag;

    private void InitPictureDrag()
    {
        // Mouse down on a picture of the body: Editor_PreviewMouseLeftButtonDown / PictureLayout_PreviewMouseDown select it and
        // arm the drag; this class handler does the same when the press is routed to the picture without reaching the
        // editor first (embedded elements sit in a separate visual island of the text view).
        EventManager.RegisterClassHandler(typeof(Image), UIElement.PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler((s, e) =>
        {
            if (s is not Image img || e.Handled || IsEditingHeaderFooter || Editor.Document == null) return;
            if (PictureLayouts.ContainerOf(img) is not TextElement c || DocHelpers.FindAncestor<FlowDocument>(c) != Editor.Document) return;
            if (PictureLayouts.LayoutOf(img).IsOverlay) return;
            Editor.Focus();
            Editor.Selection.Select(c.ElementStart, c.ElementEnd);
            e.Handled = true;
            ArmPictureDrag(img, e);
        }));
        Editor.PreviewMouseMove += PictureDrag_MouseMove;
        Editor.PreviewMouseLeftButtonUp += PictureDrag_MouseUp;
        Editor.LostMouseCapture += (_, _) => EndPictureDrag(apply: false, default);
        // After the editor's own handler (I-beam): the event's cursor is read once routing ends.
        Editor.AddHandler(Mouse.QueryCursorEvent, new QueryCursorEventHandler((_, e) =>
        {
            if (_picDrag is { Moving: true }) { e.Cursor = Cursors.SizeAll; e.Handled = true; return; }
            if (e.OriginalSource is Image img && !IsEditingHeaderFooter && ReferenceEquals(img, SelectedPicture()))
            {
                e.Cursor = Cursors.SizeAll;
                e.Handled = true;
            }
        }), handledEventsToo: true);
        // The move handle (Controls/MoveHandle.cs) of the selected or hovered picture / shape.
        _frontPictures.MoveHandleDown += MoveHandle_MouseDown;
        PageHost.PreviewMouseMove += (_, e) =>
        {
            if (e.LeftButton == MouseButtonState.Released && _picDrag == null && !_ignoreMouseHover) UpdateObjectHover(e.GetPosition(_frontPictures), e.OriginalSource);
        };
        PageHost.MouseLeave += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (!PageHost.IsMouseOver && !_ignoreMouseHover) _frontPictures.SetHover(null, null);
        }));
    }

    /// <summary>
    /// The object under the mouse (front-layer coordinates; source = the element under it) gets a move handle: an in-front
    /// picture or shape, or an in-line / wrapped one in the body. Kept while the mouse is on its way to the handle.
    /// </summary>
    public void UpdateObjectHover(Point p, object source)
    {
        if (Editor.Document == null || Editor.IsReadOnly || IsEditingHeaderFooter || _shapeLayer?.IsDrawing == true) { _frontPictures.SetHover(null, null); return; }
        if (_frontPictures.MoveHandleElement.IsMouseOver || _frontPictures.KeepsHover(p))
        {
            if (_frontPictures.HoverImage is Image kept && HoverBounds(kept) is Rect kb) _frontPictures.SetHover(kept, kb);
            return;
        }
        Image hit = _frontPictures.Items.Where(i => i.Rect.Contains(p)).OrderByDescending(i => i.Layout.RelativeHeight).FirstOrDefault()?.Image;
        if (hit == null && source is Image img)
        {
            if ( PictureLayouts.ContainerOf(img) is TextElement c && DocHelpers.FindAncestor<FlowDocument>(c) == Editor.Document && !PictureLayouts.LayoutOf(img).IsOverlay)
                hit = img;
        }
        _frontPictures.SetHover(hit, hit != null ? HoverBounds(hit) : null);
    }

    /// <summary>An object's box as drawn, front-layer coordinates (null when it isn't shown).</summary>
    private Rect? HoverBounds(Image img)
    {
        if (_frontPictures.Items.FirstOrDefault(i => ReferenceEquals(i.Image, img)) is FloatingPicture f) return FloatingPictureLayer.BoundsOf(img, f.Rect);
        try
        {
            if (!img.IsVisible || img.ActualWidth <= 0) return null;
            return img.TransformToVisual(_frontPictures).TransformBounds(new Rect(0, 0, img.ActualWidth, img.ActualHeight));
        }
        catch (InvalidOperationException) { return null; }
    }

    /// <summary>The move handle was pressed: the object is selected and a drag starts (floating: the layer's; else the in-text one).</summary>
    private void MoveHandle_MouseDown(Image img, MouseButtonEventArgs e)
    {
        if (IsEditingHeaderFooter || Editor.IsReadOnly || img == null) return;
        if (_shapeBox != null) EndShapeTextEdit(select: false);
        if (!ReferenceEquals(SelectedPicture(), img)) SelectPicture(img);
        _frontPictures.SetHover(null, null);
        if (e.ClickCount > 1) return;
        if (PictureLayouts.LayoutOf(img).IsOverlay) _frontPictures.BeginMove(img, e.GetPosition(_frontPictures));
        else ArmPictureDrag(img, e);
    }

    /// <summary>Mouse down on an in-line or wrapped picture (already selected by the caller): a drag may follow.</summary>
    private void ArmPictureDrag(Image img, MouseButtonEventArgs e)
    {
        if (e.ClickCount > 1 || Editor.IsReadOnly || IsEditingHeaderFooter || PictureLayouts.LayoutOf(img).IsOverlay) return;
        _picDrag = (img, e.GetPosition(Editor), false);
        Editor.CaptureMouse();
    }

    private void PictureDrag_MouseMove(object sender, MouseEventArgs e)
    {
        if (_picDrag is not { } d) return;
        if (e.LeftButton != MouseButtonState.Pressed) return; // the release comes as MouseUp (the editor has the capture)
        var pt = e.GetPosition(Editor);
        e.Handled = true;
        if (!d.Moving && (pt - d.Start).Length < 4) return;
        _picDrag = d with { Moving = true };
        ShowPictureDrop(d.Image, pt, pt - d.Start);
    }

    private void PictureDrag_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_picDrag == null) return;
        var moving = _picDrag.Value.Moving;
        EndPictureDrag(apply: true, e.GetPosition(Editor));
        if (moving) e.Handled = true;
    }

    private void EndPictureDrag(bool apply, Point pt)
    {
        if (_picDrag is not { } d) return;
        _picDrag = null;
        HideDropIndicator();
        if (Editor.IsMouseCaptured) Editor.ReleaseMouseCapture();
        if (apply && d.Moving) DropPicture(d.Image, pt, pt - d.Start);
    }

    /// <summary>The picture's rectangle in Editor coordinates (as shown in the text).</summary>
    private Rect? PictureRectInEditor(Image img)
    {
        try
        {
            if (!img.IsVisible || img.ActualWidth <= 0) return null;
            return img.TransformToAncestor(Editor).TransformBounds(new Rect(0, 0, img.ActualWidth, img.ActualHeight));
        }
        catch (InvalidOperationException) { return null; }
    }

    /// <summary>Text position an in-line picture dropped at a point goes to (null: nowhere / where it already is).</summary>
    private TextPointer InlineDropPosition(Image img, Point pt)
    {
        if (PictureLayouts.ContainerOf(img) is not InlineUIContainer old) return null;
        var pos = Editor.GetPositionFromPoint(pt, true);
        if (pos == null || pos.Paragraph == null) return null;
        pos = pos.GetInsertionPosition(LogicalDirection.Forward);
        for (DependencyObject x = pos.Parent; x != null; x = (x as FrameworkContentElement)?.Parent)
            if (x is AnchoredBlock || x == old) return null; // inside a wrapped picture's Figure or onto itself
        // Right next to itself (no text or element in between): nothing moves.
        if (pos.Paragraph == old.ElementStart.Paragraph)
        {
            var (a, b) = pos.CompareTo(old.ElementStart) <= 0 ? (pos, old.ElementStart) : (old.ElementEnd, pos);
            var between = new TextRange(a, b);
            if (between.Text.Length == 0 && !DocHelpers.ImagesIn(between).Any() && !HasElementsBetween(a, b)) return null;
        }
        return pos;
    }

    private static bool HasElementsBetween(TextPointer a, TextPointer b)
    {
        for (var p = a; p != null && p.CompareTo(b) < 0; p = p.GetNextContextPosition(LogicalDirection.Forward))
            if (p.GetPointerContext(LogicalDirection.Forward) == TextPointerContext.EmbeddedElement) return true;
        return false;
    }

    /// <summary>Wrapped picture dropped at a point: the paragraph to anchor at and the horizontal alignment.</summary>
    private (Paragraph Para, string Align)? WrappedDropTarget(Image img, Point pt, Vector delta)
    {
        var pos = Editor.GetPositionFromPoint(pt, true);
        var para = pos?.Paragraph;
        for (DependencyObject x = para; x != null; x = (x as FrameworkContentElement)?.Parent)
            if (x is AnchoredBlock) { para = (x as AnchoredBlock)?.Parent as Paragraph; break; } // dropped on itself: its own paragraph
        if (para == null || para.Parent is not (FlowDocument or Section or ListItem)) return null;
        string align = "left";
        if (PictureRectInEditor(img) is Rect r)
        {
            var center = r.Left + r.Width / 2 + delta.X - ContainerLeft(para.Parent);
            var width = TableOps.AvailableWidth(para.Parent, _page.ContentWidth);
            align = center < width / 3 ? "left" : center > width * 2 / 3 ? "right" : "center";
        }
        return (para, align);
    }

    private void ShowPictureDrop(Image img, Point pt, Vector delta)
    {
        if (_dropIndicator == null)
        {
            var layer = AdornerLayer.GetAdornerLayer(Editor);
            if (layer == null) return;
            _dropIndicator = new DragDropIndicator(Editor);
            layer.Add(_dropIndicator);
        }
        Rect? ghost = PictureRectInEditor(img) is Rect r ? Rect.Offset(r, delta) : null;
        Rect? caret = null;
        if (PictureLayouts.LayoutOf(img).WrapsText && PictureLayouts.ContainerOf(img) is Figure)
        {
            if (WrappedDropTarget(img, pt, delta) is { } w)
                caret = w.Para.ContentStart.GetInsertionPosition(LogicalDirection.Forward).GetCharacterRect(LogicalDirection.Forward);
        }
        else if (InlineDropPosition(img, pt) is TextPointer p)
            caret = p.GetCharacterRect(LogicalDirection.Forward);
        _dropIndicator.Set(caret is Rect c && !c.IsEmpty ? c : null, null, ghost);
    }

    /// <summary>
    /// Drops a dragged picture at a point (Editor coordinates; delta = how far the mouse moved): in-line pictures move to
    /// the text position there, wrapped ones re-anchor and re-align. One undo step. Public for the self-test.
    /// </summary>
    public Image DropPicture(Image img, Point pt, Vector delta)
    {
        if (img == null || PictureLayouts.ContainerOf(img) is not TextElement container) return null;
        var layout = PictureLayouts.LayoutOf(img);
        if (layout.IsOverlay) return null;
        if (container is Figure)
        {
            if (WrappedDropTarget(img, pt, delta) is not { } w) return null;
            var current = container.ElementStart.Paragraph ?? (container.Parent as Paragraph);
            var next = layout with { HRelative = "column", HAlign = w.Align, HOffset = 0, VRelative = "paragraph", VAlign = null, VOffset = 0 };
            if (w.Para == current && next == layout) return img;
            return ReplacePicture(img, next, moveTo: w.Para == current ? null : w.Para);
        }
        if (InlineDropPosition(img, pt) is not TextPointer target) return null;
        return ReplacePicture(img, layout, insertAt: target);
    }
    #region Self-test (called from SelfTestTableMove)

    private void SelfTestPictureDrag(Action<string, Func<bool>> step, string folder, System.Text.StringBuilder report, Action<string> shot, Action<double> scrollTo)
    {
        void Pump() => Dispatcher.Invoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, new Action(() => { }));
        var tests = System.IO.Path.GetFullPath(System.IO.Path.Combine(folder, ".."));
        var png = System.IO.File.ReadAllBytes(System.IO.Path.Combine(tests, "pic.png"));
        string ParaText(Paragraph p) => new TextRange(p.ContentStart, p.ContentEnd).Text;
        Image Pic() => PictureLayouts.Pictures(Editor.Document).FirstOrDefault();
        // Text of a paragraph with the picture shown as [P].
        string Shape(Paragraph p)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var i in p.Inlines)
            {
                if (i is Run r) sb.Append(r.Text);
                else if (i is InlineUIContainer { Child: Image }) sb.Append("[P]");
                else if (i is Figure) sb.Append("[F]");
                else if (i is Span s) sb.Append(new TextRange(s.ContentStart, s.ContentEnd).Text);
            }
            return sb.ToString();
        }
        bool Intact(Image img) => img?.Tag is ImageData && img.Source != null;
        TextPointer At(string word)
        {
            var r = new DocSearch(Editor.Document).FindAll(word, true).FirstOrDefault();
            return r?.Start;
        }

        step("picture drag: an in-line picture dragged into the text moves there (drop caret, one undo step, picture restored)", () =>
        {
            NewDocument(force: true);
            Editor.Focus();
            Editor.Selection.Text = "Alpha Beta Gamma Delta";
            Editor.CaretPosition = At("Beta");
            Formatting.InsertImage(Editor, png, "image/png", _page.ContentWidth);
            Pump();
            var para = (Paragraph)Editor.Document.Blocks.FirstBlock;
            var before = Shape(para);
            var img = Pic();
            // Press on the picture: selected and armed for a drag.
            Editor.Selection.Select(Editor.Document.ContentStart, Editor.Document.ContentStart);
            var down = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent, Source = img };
            img.RaiseEvent(down); // the class handler on Image (the press reaches the picture first)
            var armed = _picDrag?.Image == img && SelectedPicture() == img;
            EndPictureDrag(apply: false, default);
            // Hover cursor over the selected picture: the move cursor.
            var q = new QueryCursorEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.QueryCursorEvent };
            img.RaiseEvent(q);
            var cursor = q.Cursor == Cursors.SizeAll;
            var target = At("Delta").GetCharacterRect(LogicalDirection.Forward);
            var drop = new Point(target.Left + 1, target.Top + target.Height / 2);
            var start = PictureRectInEditor(img)?.TopLeft ?? new Point();
            scrollTo(target.Top);
            ShowPictureDrop(img, drop, drop - start);
            var caret = _dropIndicator?.Caret;
            shot("tablefix_picture_drag.png");
            HideDropIndicator();
            var moved = DropPicture(img, drop, drop - start);
            Pump();
            para = (Paragraph)Editor.Document.Blocks.FirstBlock;
            var after = Shape(para);
            var movedOk = moved != null && Intact(Pic()) && SelectedPicture() == Pic();
            Editor.Undo();
            Pump();
            para = (Paragraph)Editor.Document.Blocks.FirstBlock;
            var undone = Shape(para);
            var undoOk = Intact(Pic());
            Editor.Redo();
            Pump();
            para = (Paragraph)Editor.Document.Blocks.FirstBlock;
            var redone = Shape(para);
            var redoOk = Intact(Pic());
            report.AppendLine($"picture: {before} -> {after} -> undo {undone} -> redo {redone}; armed {armed}, cursor {cursor}, caret {caret}");
            return armed && cursor && caret != null && movedOk && before == "Alpha [P]Beta Gamma Delta" && after == "Alpha Beta Gamma [P]Delta"
                   && undone == before && undoOk && redone == after && redoOk;
        });
        step("picture drag: dropping an in-line picture next to itself changes nothing; a moved picture saves and reopens", () =>
        {
            var img = Pic();
            var r = PictureRectInEditor(img).Value;
            var same = DropPicture(img, new Point(r.Right + 1, r.Top + r.Height - 3), new Vector(2, 0)) == null;
            var path = System.IO.Path.Combine(folder, "tablefix_picture_moved.docx");
            FileFormats.Save(Editor.Document, _page, path, _sourcePackage, _sections, _review);
            var back = FileFormats.Load(path);
            var p = back.Doc.Blocks.OfType<Paragraph>().First();
            var shape = string.Concat(p.Inlines.Select(i => i is Run run ? run.Text : i is InlineUIContainer { Child: Image } ? "[P]" : ""));
            report.AppendLine("picture reopened: " + shape);
            return same && shape == "Alpha Beta Gamma [P]Delta";
        });
        step("picture drag: a picture moves into another paragraph and into a table cell", () =>
        {
            Editor.CaretPosition = Editor.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
            EditingCommands.EnterParagraphBreak.Execute(null, Editor);
            Editor.Selection.Text = "Second line";
            Formatting.InsertTable(Editor, 1, 2, TextWidthOf(Editor));
            Pump();
            var img = Pic();
            var line = At("Second").GetCharacterRect(LogicalDirection.Forward);
            var start = PictureRectInEditor(img).Value.TopLeft;
            var drop = new Point(line.Left + 1, line.Top + line.Height / 2);
            img = DropPicture(img, drop, drop - start);
            Pump();
            var second = Editor.Document.Blocks.OfType<Paragraph>().First(p => ParaText(p).Contains("Second"));
            var inSecond = Shape(second) == "[P]Second line" && Shape((Paragraph)Editor.Document.Blocks.FirstBlock) == "Alpha Beta Gamma Delta";
            var cell = Editor.Document.Blocks.OfType<Table>().First().RowGroups[0].Rows[0].Cells[1];
            var cr = cell.ContentStart.GetInsertionPosition(LogicalDirection.Forward).GetCharacterRect(LogicalDirection.Forward);
            start = PictureRectInEditor(img).Value.TopLeft;
            drop = new Point(cr.Left + 2, cr.Top + cr.Height / 2);
            img = DropPicture(img, drop, drop - start);
            Pump();
            var inCell = DocHelpers.FindAncestor<TableCell>(PictureLayouts.ContainerOf(img)) == cell && Intact(img);
            Editor.Undo();
            Editor.Undo();
            Pump();
            var back = Shape((Paragraph)Editor.Document.Blocks.FirstBlock) == "Alpha Beta Gamma [P]Delta" && Intact(Pic());
            return inSecond && inCell && back;
        });
        step("picture drag: a Square-wrapped picture re-anchors at the paragraph it is dropped on and aligns to the drop side", () =>
        {
            NewDocument(force: true);
            Editor.Focus();
            for (int i = 0; i < 4; i++)
            {
                Editor.Selection.Text = $"Paragraph {i + 1}. " + string.Concat(Enumerable.Repeat("Text that wraps around the picture. ", 8));
                Editor.CaretPosition = Editor.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
                if (i < 3) EditingCommands.EnterParagraphBreak.Execute(null, Editor);
            }
            Editor.CaretPosition = Editor.Document.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
            Formatting.InsertImage(Editor, png, "image/png", _page.ContentWidth);
            Pump();
            SelectPicture(Pic());
            var img = SetWrap(PictureWrap.Square);
            Pump();
            UpdateLayout();
            var r = PictureRectInEditor(img).Value;
            var third = Editor.Document.Blocks.OfType<Paragraph>().ElementAt(2);
            var tr = third.ContentStart.GetInsertionPosition(LogicalDirection.Forward).GetCharacterRect(LogicalDirection.Forward);
            var drop = new Point(_page.Margins.Left + _page.ContentWidth - 20, tr.Top + 4); // right side of paragraph 3
            var delta = new Vector(drop.X - (r.Left + r.Width / 2), tr.Top - r.Top);
            scrollTo(tr.Top);
            ShowPictureDrop(img, drop, delta);
            var ghost = _dropIndicator?.Ghost;
            shot("tablefix_picture_wrapped_drag.png");
            HideDropIndicator();
            img = DropPicture(img, drop, delta);
            Pump();
            var l = PictureLayouts.LayoutOf(img);
            var fig = PictureLayouts.ContainerOf(img) as Figure;
            var ok = fig != null && fig.Parent == third && l.HAlign == "right" && l.Wrap == PictureWrap.Square && fig.HorizontalAnchor == FigureHorizontalAnchor.ContentRight && Intact(img);
            report.AppendLine($"wrapped: anchored in paragraph {Editor.Document.Blocks.OfType<Paragraph>().ToList().IndexOf(fig?.Parent as Paragraph) + 1}, align {l.HAlign}, ghost {ghost}");
            Editor.Undo();
            Pump();
            var back = PictureLayouts.ContainerOf(Pic()) as Figure;
            var undone = back?.Parent == Editor.Document.Blocks.FirstBlock && Intact(Pic());
            Editor.Redo();
            Pump();
            return ok && ghost != null && undone && (PictureLayouts.ContainerOf(Pic()) as Figure)?.Parent == third;
        });
        step("picture drag: Picture Format › Position still works after a drag (top right, square wrap)", () =>
        {
            SelectPicture(Pic());
            var img = SetPicturePosition(0, 2);
            Pump();
            var l = PictureLayouts.LayoutOf(img);
            return img != null && l.HAlign == "right" && l.VAlign == "top" && l.WrapsText && Intact(img);
        });
    }

    #endregion
}
