using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using OpenPage.Controls;
using OpenPage.Document;

namespace OpenPage;

/*
 * Self-test group "picresize" (OPENPAGE_SELFTEST_ONLY=picresize): resizing and rotating pictures with the mouse handles
 * (Controls\ShapeEditLayer.cs, ApplyPictureRect / RotatePictureTo in MainWindow.PictureLayout.cs). The handles are dragged
 * through the layer in the real page view: the mouse path is given in window pixels, so zoom and rotation count.
 */
public partial class MainWindow
{
    partial void SelfTestPicResize(Action<string, Func<bool>> step, string folder)
    {
        var report = new StringBuilder();
        var root = (FrameworkElement)Content;
        var bytes = File.ReadAllBytes(Path.Combine(folder, "pic.png"));
        void Pump() { Dispatcher.Invoke(DispatcherPriority.ContextIdle, new Action(() => { })); UpdateLayout(); }
        Image Pic() => PictureLayouts.Pictures(Editor.Document).FirstOrDefault();
        PictureLayoutInfo L(Image i) => PictureLayouts.LayoutOf(i);
        bool Near(double a, double b, double tol = 0.6) => Math.Abs(a - b) <= tol;
        // Fails with the reason in the log.
        bool Check(bool ok, string what) => ok ? true : throw new InvalidOperationException(what);

        Image Setup(double w, double h, double angle, PictureWrap wrap, double zoom = 1, bool flipH = false, bool flipV = false)
        {
            NewDocument(force: true);
            SetZoom(zoom);
            Editor.Focus();
            Editor.Selection.Text = string.Concat(Enumerable.Repeat("Text around the picture on the page. ", 40));
            Editor.CaretPosition = Editor.Document.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
            Formatting.InsertImage(Editor, bytes, "image/png", _page.ContentWidth);
            Pump();
            SelectPicture(Pic());
            var l = PictureLayouts.WithWrap(L(Pic()), wrap, OtherLayouts(Pic())) with { Rotation = (int)(angle * 60000), FlipH = flipH, FlipV = flipV };
            if (l.IsOverlay) l = l with { HOffset = Units.PxToEmu(150), VOffset = Units.PxToEmu(120) };
            var img = ReplacePicture(Pic(), l, w, h);
            Pump();
            return img;
        }
        Point[] Handles() => ShapeEditLayer.HandlePoints(_shapeLayer.Selection.Rect, _shapeLayer.Selection.Angle, _shapeLayer.Selection.ChromeScale);
        Point ToWindow(Point p) => _shapeLayer.TranslatePoint(p, root);
        Point ToLayer(Point p) => root.TranslatePoint(p, _shapeLayer);
        // Presses on a handle and moves the mouse by a number of window pixels.
        void Press(int handle, Vector move)
        {
            var at = ToWindow(Handles()[handle]);
            Check(_shapeLayer.InputHitTest(ToLayer(at)) == _shapeLayer && _shapeLayer.HandleAt(ToLayer(at)) == handle, $"handle {handle} isn't where it is drawn");
            _shapeLayer.BeginDrag(ToLayer(at));
            _shapeLayer.DragTo(ToLayer(at + move / 2));
            _shapeLayer.DragTo(ToLayer(at + move));
        }
        // The handles sit on the picture as the page shows it (its corners, through its real transform).
        bool OnPicture(Image img)
        {
            var hp = Handles();
            Point[] corners;
            if (L(img).IsOverlay)
            {
                var item = _frontPictures.Items.Concat(_behindPictures.Items).First(i => i.Image == img);
                var t = PictureLayouts.TransformAround(item.Layout, item.Rect) ?? Transform.Identity;
                corners = new[] { item.Rect.TopLeft, item.Rect.TopRight, item.Rect.BottomRight, item.Rect.BottomLeft }.Select(t.Transform).ToArray();
            }
            else corners = new[] { new Point(0, 0), new Point(img.ActualWidth, 0), new Point(img.ActualWidth, img.ActualHeight), new Point(0, img.ActualHeight) }
                .Select(p => img.TranslatePoint(p, _shapeLayer)).ToArray();
            return new[] { 0, 2, 4, 6 }.All(i => corners.Any(c => (c - hp[i]).Length < 0.6));
        }
        // An in-line / wrapped picture has the room of its rotated bounding box and isn't cut.
        void CheckRoom(Image img)
        {
            if (L(img).IsOverlay) return;
            var (bw, bh) = PictureLayouts.BoundingBox(img.Width, img.Height, L(img).RotationDegrees);
            Check(Near(img.Width + img.Margin.Left + img.Margin.Right, bw) && Near(img.Height + img.Margin.Top + img.Margin.Bottom, bh), $"margins {img.Margin} of {img.Width:0}x{img.Height:0} aren't its box {bw:0}x{bh:0}");
            Check(LayoutInformation.GetLayoutClip(img) == null, "the picture is clipped");
            Check(bw <= _page.ContentWidth + 0.6, "wider than the text");
            if (PictureLayouts.ContainerOf(img) is Figure f) Check(Near(f.Width.Value, bw + f.Padding.Left + f.Padding.Right), $"figure width {f.Width.Value:0}, box {bw:0}");
            var box = PictureRectInEditor(img).Value;
            Check(box.Left > _page.Margins.Left - 1 && box.Right < _page.Margins.Left + _page.ContentWidth + 1, $"box {box} leaves the text");
        }
        Rect TextEnd() => Editor.Document.ContentEnd.GetCharacterRect(LogicalDirection.Backward);
        void Shot(string name, double scale = 1.5)
        {
            UpdateLayout();
            var bmp = new RenderTargetBitmap((int)(root.ActualWidth * scale), (int)(root.ActualHeight * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
            bmp.Render(root);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using var fs = File.Create(Path.Combine(folder, name));
            enc.Save(fs);
        }

        var wraps = new[] { PictureWrap.Inline, PictureWrap.Square, PictureWrap.InFrontOfText, PictureWrap.BehindText };
        foreach (var angle in new[] { 0.0, 90, 180, 270, 30 })
            foreach (var wrap in wraps)
            {
                var zoom = angle switch { 90 => 1.5, 270 => 0.5, _ => 1.0 };
                var flip = angle is 180 or 30;
                step($"picresize: corner drag, {wrap}, {angle} degrees, zoom {zoom * 100}%{(flip ? ", flipped" : "")}: 1:1 preview, no reflow, applied on release, one undo step", () =>
                {
                    var img = Setup(200, 120, angle, wrap, zoom, flip, angle == 30);
                    Check(OnPicture(img), "handles aren't on the picture");
                    var end = TextEnd();
                    var h = Handles();
                    var dir = h[4] - h[0];
                    dir.Normalize();
                    var move = dir * 60 * zoom; // window pixels
                    _dirty = false;
                    Press(4, move);
                    Pump();
                    var preview = _shapeLayer.PicturePreview(false).Value;
                    var moved = ShapeEditLayer.HandlePoints(preview.Rect, preview.Angle);
                    Check(((moved[4] - h[4]) * zoom - move).Length < 0.2, "the preview doesn't follow the mouse 1:1");
                    Check((moved[0] - h[0]).Length < 0.01, "the opposite corner moved");
                    Check(Pic() == img && img.Width == 200 && img.Height == 120 && TextEnd() == end && !_dirty, "the document changed during the drag");
                    _shapeLayer.Finish(false);
                    Pump();
                    var now = Pic();
                    Check(Near(now.Width, preview.Rect.Width) && Near(now.Width / now.Height, 200.0 / 120, 0.01) && now.Width > 240, $"size {now.Width}x{now.Height}, preview {preview.Rect.Size}");
                    CheckRoom(now);
                    Check(_dirty && SelectedPicture() == now && _shapeLayer.PictureHandles.Count == 9 && OnPicture(now), "selection or handles lost");
                    if (L(now).IsOverlay) Check((Handles()[0] - h[0]).Length < 1, "the opposite corner moved on release");
                    Check(L(now).Rotation == (int)(angle * 60000) && L(now).FlipH == flip, "rotation / flip changed");
                    Editor.Undo();
                    Pump();
                    Check(Near(Pic().Width, 200) && Near(Pic().Height, 120) && L(Pic()).Rotation == (int)(angle * 60000), "one undo doesn't restore the size");
                    Editor.Redo();
                    Pump();
                    Check(Near(Pic().Width, preview.Rect.Width), "redo");
                    return true;
                });
            }

        step("picresize: moving only sideways or only down resizes from a corner (0 and 90 degrees)", () =>
        {
            foreach (var angle in new[] { 0.0, 90 })
                foreach (var move in new[] { new Vector(50, 0), new Vector(0, 50) })
                {
                    var img = Setup(200, 120, angle, PictureWrap.Inline);
                    var h = Handles();
                    var outward = Array.FindIndex(h, p => p.X > h[..8].Max(q => q.X) - 1 && p.Y > h[..8].Max(q => q.Y) - 1); // bottom right on screen
                    Press(outward, move);
                    _shapeLayer.Finish(false);
                    Pump();
                    Check(Pic().Width > 210 && Near(Pic().Width / Pic().Height, 200.0 / 120, 0.01), $"{angle}: {move} -> {Pic().Width}x{Pic().Height}");
                }
            return true;
        });
        step("picresize: a side handle stretches one dimension at any rotation", () =>
        {
            foreach (var angle in new[] { 0.0, 90, 30 })
            {
                Setup(200, 120, angle, PictureWrap.InFrontOfText);
                var h = Handles();
                var v = h[3] - h[7];
                v.Normalize();
                Press(3, v * 40);
                _shapeLayer.Finish(false);
                Pump();
                Check(Near(Pic().Width, 240) && Near(Pic().Height, 120) && (Handles()[7] - h[7]).Length < 1, $"{angle}: {Pic().Width}x{Pic().Height}");
            }
            return true;
        });
        step("picresize: cursors point the way the handle is on screen, at every rotation and flipped", () =>
        {
            foreach (var flip in new[] { false, true })
                foreach (var angle in new[] { 0.0, 30, 45, 90, 135, 180, 270, 315 })
                {
                    var img = Setup(140, 140, angle, PictureWrap.Inline, flipH: flip);
                    var h = Handles();
                    var c = new Point((h[0].X + h[4].X) / 2, (h[0].Y + h[4].Y) / 2);
                    for (int i = 0; i < 8; i++)
                    {
                        var v = h[i] - c;
                        var a = (Math.Atan2(-v.Y, v.X) * 180 / Math.PI + 360) % 180; // direction on screen
                        var want = new[] { (0.0, Cursors.SizeWE), (45, Cursors.SizeNESW), (90, Cursors.SizeNS), (135, Cursors.SizeNWSE), (180, Cursors.SizeWE) }.MinBy(x => Math.Abs(x.Item1 - a)).Item2;
                        Check(ShapeEditLayer.CursorFor(i, _shapeLayer.Selection.Angle) == want, $"{angle} degrees, handle {i}: not {want}");
                    }
                }
            return true;
        });
        step("picresize: Esc, lost capture and a mere click change nothing", () =>
        {
            var img = Setup(200, 120, 90, PictureWrap.Inline);
            _dirty = false;
            Press(4, new Vector(40, 40));
            Shapes_PreviewKeyDown(this, new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(this), 0, Key.Escape) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            Check(!_shapeLayer.IsDragging, "Esc didn't cancel");
            _shapeLayer.Finish(false); // the button goes up after Esc
            Press(4, new Vector(40, 40));
            _shapeLayer.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.LostMouseCaptureEvent });
            Check(!_shapeLayer.IsDragging, "lost capture didn't cancel");
            for (int i = 0; i < 9; i++) { Press(i, new Vector(0, 0)); _shapeLayer.Finish(false); }
            Press(4, new Vector(1, 0));
            _shapeLayer.Finish(false);
            Pump();
            return Pic() == img && img.Width == 200 && img.Height == 120 && !_dirty && L(img).Rotation == 5400000 && OnPicture(img);
        });
        step("picresize: a release through the mouse-up event applies the drag (the capture ends first)", () =>
        {
            var img = Setup(200, 120, 0, PictureWrap.InFrontOfText);
            Press(4, new Vector(40, 40));
            var captured = _shapeLayer.IsMouseCaptured;
            var fired = 0;
            void Count(Rect _) => fired++;
            _shapeLayer.Resized += Count;
            // (the event carries the real mouse position: only that the drag is applied matters)
            _shapeLayer.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
            _shapeLayer.Resized -= Count;
            report.AppendLine($"captured {captured}, fired {fired}");
            return !_shapeLayer.IsDragging && !_shapeLayer.IsMouseCaptured && (!captured || fired == 1);
        });
        step("picresize: rotation handle turns the picture (Shift: 15 degree steps), room follows, one undo step", () =>
        {
            foreach (var wrap in new[] { PictureWrap.Inline, PictureWrap.Square, PictureWrap.InFrontOfText })
            {
                Setup(200, 120, 0, wrap, 1.5);
                var r = _shapeLayer.Selection.Rect;
                var c = ToWindow(new Point(r.X + r.Width / 2, r.Y + r.Height / 2));
                var from = ToWindow(Handles()[8]);
                Press(8, c + new Vector(100, -10) - from); // about 84 degrees
                Check(Pic().Width == 200 && L(Pic()).Rotation == 0, "changed during the drag");
                _shapeLayer.Finish(true);
                Pump();
                Check(L(Pic()).Rotation == 90 * 60000 && Near(Pic().Width, 200) && OnPicture(Pic()), $"{wrap}: rotation {L(Pic()).RotationDegrees}");
                CheckRoom(Pic());
                Editor.Undo();
                Pump();
                Check(L(Pic()).Rotation == 0, "undo");
            }
            return true;
        });
        step("picresize: the rotated box stays within the text width, proportions kept; sensible minimum", () =>
        {
            foreach (var wrap in new[] { PictureWrap.Inline, PictureWrap.Square, PictureWrap.TopAndBottom })
                foreach (var angle in new[] { 0.0, 90, 30 })
                {
                    Setup(200, 120, angle, wrap);
                    var h = Handles();
                    Press(4, (h[4] - h[0]) * 8);
                    _shapeLayer.Finish(false);
                    Pump();
                    CheckRoom(Pic());
                    Check(PictureLayouts.BoundingBox(Pic().Width, Pic().Height, angle).W > _page.ContentWidth - 30 && Near(Pic().Width / Pic().Height, 200.0 / 120, 0.01), $"{wrap} {angle}: {Pic().Width}x{Pic().Height}");
                    h = Handles();
                    Press(4, (h[0] - h[4]) * 2);
                    _shapeLayer.Finish(false);
                    Pump();
                    Check(Near(Pic().Width, 16, 0.1) && Near(Pic().Height, 9.6, 0.1) && OnPicture(Pic()), $"minimum {Pic().Width}x{Pic().Height}");
                    // The tiny picture can be made larger again.
                    h = Handles();
                    var v = h[4] - h[0];
                    v.Normalize();
                    Press(4, v * 80);
                    _shapeLayer.Finish(false);
                    Pump();
                    Check(Pic().Width > 60, "a small picture can't be enlarged");
                }
            // Turning a tall picture with the ribbon: it still fits the text.
            Setup(500, 800, 0, PictureWrap.Inline);
            RotatePicture("right");
            Pump();
            CheckRoom(Pic());
            return Near(Pic().Width / Pic().Height, 0.625, 0.01);
        });
        step("picresize: handles are at least 12 px on screen at 25% to 300% and no button covers them", () =>
        {
            foreach (var zoom in new[] { 0.25, 0.5, 1, 3 })
                foreach (var angle in new[] { 0.0, 30, 90, 180, 270, 315 })
                    foreach (var (w, h0) in new[] { (200.0, 120.0), (24.0, 20.0) })
                        foreach (var wrap in new[] { PictureWrap.Inline, PictureWrap.InFrontOfText })
                        {
                            Setup(w, h0, angle, wrap, zoom);
                            var radius = _shapeLayer.HitRadius;
                            Check(radius * 2 * zoom >= 12, $"zoom {zoom}: {radius * 2 * zoom} px");
                            var name = $"{wrap} {w}x{h0} {angle} degrees zoom {zoom}";
                            var hp = _shapeLayer.PictureHandles;
                            Check(hp.Count >= 5, name + ": handles missing");
                            Check(_frontPictures.OptionsButtonRect is Rect && _frontPictures.MoveHandleRect is Rect, name + ": buttons missing");
                            foreach (var b in new[] { _frontPictures.OptionsButtonRect.Value, _frontPictures.MoveHandleRect.Value })
                                foreach (var p in hp)
                                    Check((p - new Point(Math.Clamp(p.X, b.Left, b.Right), Math.Clamp(p.Y, b.Top, b.Bottom))).Length >= radius, name + ": a button covers a handle");
                            Check(hp.All(p => _shapeLayer.HandleAt(p) >= 0), name + ": handle not hit");
                        }
            SetZoom(1);
            return true;
        });
        step("picresize: a rotated floating picture is hit and hovered on its rotated outline", () =>
        {
            foreach (var wrap in new[] { PictureWrap.InFrontOfText, PictureWrap.BehindText })
            {
                var img = Setup(200, 60, 90, wrap);
                var layer = wrap == PictureWrap.BehindText ? _behindPictures : _frontPictures;
                var r = layer.Items[0].Rect;
                var end = new Point(r.X + 100, r.Y + 30 - 80);
                var empty = new Point(r.X + 10, r.Y + 30);
                Check(layer.ItemAt(end)?.Image == img && layer.ItemAt(empty) == null, $"{wrap}: item");
                Check(_frontPictures.InputHitTest(end) != null && _frontPictures.InputHitTest(empty) == null, $"{wrap}: hit area");
            }
            return true;
        });
        step("picresize: the handles follow the picture when the text or its size changes", () =>
        {
            var img = Setup(200, 120, 90, PictureWrap.Inline);
            var top = Handles()[0].Y;
            var p = img.Parent is InlineUIContainer c ? c.ElementStart.Paragraph : null;
            Editor.Document.Blocks.InsertBefore(p, new Paragraph(new Run("A paragraph above")));
            Pump();
            Check(Handles()[0].Y > top + 10 && OnPicture(img), "after a paragraph was added above");
            Formatting.ResizeImages(Editor, 1.2);
            Pump();
            return OnPicture(img);
        });
        step("picresize: a picture in a table cell stays within the cell", () =>
        {
            NewDocument(force: true);
            Editor.Focus();
            Formatting.InsertTable(Editor, 1, 3, TextWidthOf(Editor));
            Pump();
            var cell = Editor.Document.Blocks.OfType<Table>().First().RowGroups[0].Rows[0].Cells[1];
            Editor.CaretPosition = cell.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
            Formatting.InsertImage(Editor, bytes, "image/png", 60);
            Pump();
            SelectPicture(Pic());
            Pump();
            Press(4, new Vector(600, 600));
            _shapeLayer.Finish(false);
            Pump();
            return Pic().Width > 100 && Pic().Width <= _page.ContentWidth / 3 && LayoutInformation.GetLayoutClip(Pic()) == null && OnPicture(Pic());
        });
        step("picresize: a locked (read-only) document shows the frame only and refuses edits", () =>
        {
            var img = Setup(200, 120, 30, PictureWrap.Inline);
            Editor.IsReadOnly = true;
            try
            {
                UpdatePictureChrome();
                Check(_shapeLayer.Selection.Locked && _shapeLayer.PictureHandles.Count == 0 && _frontPictures.OptionsButtonRect == null, "handles shown");
                Check(!_shapeLayer.BeginDrag(Handles()[4]), "a drag started");
                _shapeLayer.Selection.Locked = false; // as if the lock came during a drag
                Press(4, new Vector(50, 50));
                _shapeLayer.Finish(false);
                Pump();
                Check(Pic() == img && img.Width == 200, "resized");
            }
            finally { Editor.IsReadOnly = false; }
            UpdatePictureChrome();
            return _shapeLayer.PictureHandles.Count == 9;
        });
        step("picresize: the header / footer editor hides the handles; they are back afterwards", () =>
        {
            Setup(200, 120, 30, PictureWrap.Inline);
            BeginHeaderFooterEdit(0, HeaderFooterKind.Header);
            Pump();
            var hidden = IsEditingHeaderFooter && _shapeLayer.Selection == null;
            EndHeaderFooterEdit();
            Pump();
            SelectPicture(Pic());
            Pump();
            return hidden && !IsEditingHeaderFooter && OnPicture(Pic());
        });
        step("picresize: .docx keeps the dragged size and rotation (in line, wrapped, in front)", () =>
        {
            foreach (var wrap in new[] { PictureWrap.Inline, PictureWrap.Square, PictureWrap.InFrontOfText })
            {
                Setup(200, 120, 30, wrap);
                var h = Handles();
                Press(4, (h[4] - h[0]) * 0.3);
                _shapeLayer.Finish(false);
                Pump();
                Press(3, (Handles()[3] - Handles()[7]) * 0.1); // and stretched
                _shapeLayer.Finish(false);
                Pump();
                var (w, ht) = (Pic().Width, Pic().Height);
                var rect = CurrentPictureRect(Pic()).Value;
                var path = Path.Combine(folder, $"picresize_{wrap}.docx");
                FileFormats.Save(Editor.Document, _page, path, _sourcePackage, _sections, _review);
                OpenFile(path);
                RepaginateNow(true);
                Pump();
                var back = Pic();
                Check(Near(back.Width, w) && Near(back.Height, ht) && L(back).RotationDegrees == 30 && L(back).Wrap == wrap, $"{wrap}: {w:0.0}x{ht:0.0} came back {back.Width:0.0}x{back.Height:0.0}");
                CheckRoom(back);
                if (wrap == PictureWrap.InFrontOfText) Check(Near(CurrentPictureRect(back).Value.X, rect.X, 1) && Near(CurrentPictureRect(back).Value.Y, rect.Y, 1), "position");
            }
            return true;
        });
        // A photo of about 1 MB (noise: JPEG can't make it small).
        byte[] Photo()
        {
            const int w = 1600, h = 1200;
            var px = new byte[w * h * 3];
            new Random(1).NextBytes(px);
            var enc = new JpegBitmapEncoder { QualityLevel = 60 };
            enc.Frames.Add(BitmapFrame.Create(BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr24, null, px, w * 3)));
            using var ms = new MemoryStream();
            enc.Save(ms);
            return ms.ToArray();
        }
        step("picresize: a large photo in a long document: release, rotate, undo and redo are quick and keep its bytes", () =>
        {
            var photo = Photo();
            Setup(300, 225, 90, PictureWrap.Inline);
            for (int i = 0; i < 60; i++) Editor.Document.Blocks.Add(new Paragraph(new Run(string.Concat(Enumerable.Repeat("More text on the following pages. ", 25)))));
            Pic().Source = DocHelpers.LoadBitmap(photo);
            Pic().Tag = new ImageData(photo, "image/jpeg", new string('x', 100000));
            Pump();
            // What WPF's undo does with a removed picture: its bytes must stay out of it.
            var xaml = System.Windows.Markup.XamlWriter.Save(Pic()).Length;
            Check(xaml < 5000, $"undo writes {xaml} characters for the picture");
            var times = new List<string>();
            void Timed(string what, Action action)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                action();
                UpdateLayout();
                times.Add($"{what} {sw.ElapsedMilliseconds}");
                Check(sw.ElapsedMilliseconds < 2000, string.Join(", ", times) + " ms");
                Pump();
                Check(Pic().Tag is ImageData d && d.Bytes.Length == photo.Length && Pic().Source != null, what + ": the picture's data is gone");
            }
            Press(4, (Handles()[4] - Handles()[0]) * 0.2);
            Timed("resize", () => _shapeLayer.Finish(false));
            Press(8, new Vector(60, 60));
            Timed("rotate", () => _shapeLayer.Finish(false));
            Timed("undo", () => Editor.Undo());
            Timed("redo", () => Editor.Redo());
            report.AppendLine($"photo {photo.Length / 1024} KB, {_pages.Count} pages: {string.Join(", ", times)} ms");
            return true;
        });
        step("picresize: the spelling check after a change doesn't hold up the window, and the status bar still shows errors", () =>
        {
            var spell = SpellCheckBox.IsChecked;
            SpellCheckBox.IsChecked = true;
            double longest = 0;
            var op = new System.Diagnostics.Stopwatch();
            void Started(object o, DispatcherHookEventArgs e) => op.Restart();
            void Completed(object o, DispatcherHookEventArgs e) => longest = Math.Max(longest, op.Elapsed.TotalMilliseconds);
            void Run(Func<bool> until, int ms)
            {
                var frame = new DispatcherFrame();
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(50) };
                timer.Tick += (_, _) => { if (until() || sw.ElapsedMilliseconds > ms) { timer.Stop(); frame.Continue = false; } };
                timer.Start();
                Dispatcher.PushFrame(frame);
            }
            try
            {
                Setup(200, 120, 0, PictureWrap.Inline);
                for (int i = 0; i < 150; i++) Editor.Document.Blocks.Add(new Paragraph(new Run(string.Concat(Enumerable.Repeat("More text on the following pages. ", 25)))));
                Press(4, new Vector(40, 40));
                _shapeLayer.Finish(false);
                Dispatcher.Hooks.OperationStarted += Started;
                Dispatcher.Hooks.OperationCompleted += Completed;
                try
                {
                    ScheduleProofingStatus();
                    Run(() => false, 3000);
                }
                finally { Dispatcher.Hooks.OperationStarted -= Started; Dispatcher.Hooks.OperationCompleted -= Completed; }
                report.AppendLine($"spelling: longest operation {longest:0} ms");
                Check(longest < 2000, $"the window was held up for {longest:0} ms");
                // Once WPF's own scan is through, the indicator is right.
                NewDocument(force: true);
                Editor.Selection.Text = "This sentence has a zzqxvw in it. ";
                ProofingBadge.Text = "?";
                ScheduleProofingStatus();
                Run(() => ProofingBadge.Text != "?", 15000);
                return Check(ProofingBadge.Text == "\uE711", "the indicator shows no error");
            }
            finally { SpellCheckBox.IsChecked = spell; }
        });
        step("picresize: screenshots", () =>
        {
            Setup(220, 130, 30, PictureWrap.Inline);
            Shot("picresize_inline30.png");
            Press(4, new Vector(20, 70));
            Shot("picresize_inline30_drag.png");
            _shapeLayer.Finish(false);
            Pump();
            Shot("picresize_inline30_after.png");
            Setup(220, 130, 90, PictureWrap.Square, flipH: true);
            Shot("picresize_square90.png");
            Setup(160, 90, 315, PictureWrap.InFrontOfText, 0.5);
            Shot("picresize_front315_zoom50.png");
            Setup(24, 20, 0, PictureWrap.InFrontOfText);
            Shot("picresize_small.png");
            return true;
        });
        SetZoom(1);
        // Dragging a picture to another place in the text (MainWindow.PictureDrag.cs) with the same selection chrome.
        SelfTestPictureDrag(step, folder, report, name => Shot(name), y =>
        {
            UpdateLayout();
            DocScroller.ScrollToVerticalOffset(DocScroller.VerticalOffset + Editor.TranslatePoint(new Point(0, y), DocScroller).Y - 60);
            UpdateLayout();
        });
        File.WriteAllText(Path.Combine(folder, "picresize_report.txt"), report.ToString());
    }
}
