using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using OpenPage.Controls;
using OpenPage.Dialogs;
using OpenPage.Document;
using OpenPage.Document.PdfEdit;
using OpenPage.Document.Shapes;
using OpenPage.Services;

namespace OpenPage;

/*
 * Self-test of the move handle (Controls/MoveHandle.cs on pictures, shapes, tables and PDF objects), Insert Picture / Shapes /
 * Signature in Edit as PDF (Controls/PdfEditView.cs, PdfEditWriter), signature smoothing (Document/SignatureInk.cs) and the
 * signature store (Services/SignatureStore.cs, in a temporary folder). OPENPAGE_SELFTEST_ONLY=objects runs only these steps.
 * Report: tests/out/objects.txt; screenshots objects_*.png.
 */
public partial class MainWindow
{
    partial void SelfTestObjects(Action<string, Func<bool>> step, string folder)
    {
        string F(string name) => Path.Combine(folder, name);
        var report = new StringBuilder();
        void Log(string s) { report.AppendLine(s); try { File.WriteAllText(F("objects.txt"), report.ToString()); } catch (Exception) { } }
        void Pump() => Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
        bool Until(Func<bool> condition, int timeoutMs = 20000)
        {
            var sw = Stopwatch.StartNew();
            while (!condition())
            {
                if (sw.ElapsedMilliseconds > timeoutMs) return false;
                var frame = new DispatcherFrame();
                var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(15) };
                timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
                timer.Start();
                Dispatcher.PushFrame(frame);
            }
            return true;
        }
        var pngPath = File.Exists(F("pic.png")) ? F("pic.png") : Path.GetFullPath(Path.Combine(folder, "..", "pic.png"));
        var png = File.ReadAllBytes(pngPath);
        string Text(Paragraph p)
        {
            var sb = new StringBuilder();
            foreach (var i in p.Inlines)
                sb.Append(i switch { Run r => r.Text, InlineUIContainer { Child: Image } => "[P]", Span s => new TextRange(s.ContentStart, s.ContentEnd).Text, _ => "" });
            return sb.ToString();
        }
        MouseButtonEventArgs Press(UIElement target)
        {
            var e = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonDownEvent, Source = target };
            target.RaiseEvent(e);
            return e;
        }
        _ignoreMouseHover = true;
        PdfView.IgnoreMouseHover = true;

        // ---------------------------------------------------------------- signature ink (smoothing)
        // A jittery, oversampled stroke: a wave with deterministic noise and repeated points, as a shaky mouse gives.
        var raw = new List<Point>();
        var rnd = new Random(7);
        for (int i = 0; i <= 240; i++)
        {
            var x = 20 + i * 1.6;
            var p = new Point(x + (rnd.NextDouble() - 0.5) * 2.4, 90 + Math.Sin(i / 18.0) * 35 + (rnd.NextDouble() - 0.5) * 2.4);
            raw.Add(p);
            if (i % 5 == 0) raw.Add(p); // repeated events
        }
        step("signature ink: smoothing drops duplicates, keeps both end points and makes the stroke much smoother", () =>
        {
            var simple = SignatureInk.Simplify(raw);
            var smooth = SignatureInk.Smooth(raw);
            double before = SignatureInk.TotalTurning(raw), after = SignatureInk.TotalTurning(smooth);
            bool noDuplicates = simple.Zip(simple.Skip(1)).All(z => (z.Second - z.First).Length >= SignatureInk.MinDistance - 1e-9 || z.Second == simple[^1]);
            Log($"ink: raw {raw.Count} points, turning {before:F1} rad; simplified {simple.Count}; smoothed {smooth.Count} points, turning {after:F1} rad");
            return simple.Count < raw.Count && noDuplicates && smooth[0] == raw[0] && smooth[^1] == raw[^1] && after < before * 0.5 && after > 0.5
                   && SignatureInk.Smooth(new[] { new Point(5, 5) }).Count == 1; // a dot stays a dot
        });
        step("signature ink: the PNG is transparent, cropped to the ink, 3x resolution (288 dpi) and drawn in the pen colour", () =>
        {
            var bytes = SignatureInk.RenderPng(new[] { raw, new List<Point> { new(60, 140), new(200, 150) } }, SignatureDialog.Blue, 2.5, out var size);
            var frame = BitmapFrame.Create(new MemoryStream(bytes), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var bmp = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
            var px = new byte[bmp.PixelWidth * bmp.PixelHeight * 4];
            bmp.CopyPixels(px, bmp.PixelWidth * 4, 0);
            int ink = 0, clear = 0, blue = 0;
            for (int i = 0; i < px.Length; i += 4)
            {
                if (px[i + 3] == 0) clear++;
                else if (px[i + 3] > 200) { ink++; if (px[i] > px[i + 2] + 60) blue++; }
            }
            Log($"signature png: {frame.PixelWidth}x{frame.PixelHeight} px at {frame.DpiX:F0} dpi = {size.Width:F1}x{size.Height:F1} DIP; ink {ink}, transparent {clear}, blue {blue}");
            return Math.Abs(frame.DpiX - 288) < 1 && px[3] == 0 && clear > ink && ink > 500 && blue > ink * 0.8
                   && Math.Abs(size.Width - (raw.Max(p => p.X) - raw.Min(p => p.X))) < 12 && size.Height > 70 && size.Height < 140;
        });

        // ---------------------------------------------------------------- signature store (temporary folder only)
        var tempStore = Path.Combine(Path.GetTempPath(), "OpenPage-signature-test-" + Guid.NewGuid().ToString("N"));
        SignatureStore store = null;
        step("signature store: save (named and unnamed), list newest first, delete only its own files - in a temporary folder", () =>
        {
            store = new SignatureStore(tempStore);
            var realData = Path.Combine(AppContext.BaseDirectory, "OpenPage-data");
            var sigPng = SignatureInk.RenderPng(new[] { raw }, Colors.Black, 2.5, out _);
            var a = store.Save(sigPng, "  Work signature ");
            System.Threading.Thread.Sleep(20);
            var b = store.Save(SignatureInk.RenderPng(new[] { raw }, Colors.Blue, 2.5, out _), null); // a different picture (identical ones are saved once)
            var list = store.List();
            var outsider = Path.Combine(Path.GetTempPath(), "signature-outsider-" + Guid.NewGuid().ToString("N") + ".png");
            File.WriteAllBytes(outsider, sigPng);
            bool refused = !store.Delete(new SavedSignature(outsider, "x", DateTime.Now)) && File.Exists(outsider);
            File.Delete(outsider);
            bool deleted = store.Delete(a) && !File.Exists(a.Path) && !File.Exists(Path.ChangeExtension(a.Path, ".json"));
            var after = store.List();
            Log($"store: {store.Folder}; saved {Path.GetFileName(a.Path)} \"{a.Name}\", {Path.GetFileName(b.Path)}; listed {list.Count} ({string.Join(", ", list.Select(s => s.DisplayName))}); outsider refused {refused}; after delete {after.Count}");
            return !store.Folder.StartsWith(realData, StringComparison.OrdinalIgnoreCase) && list.Count == 2 && list[0].Path == b.Path && list[1].Name == "Work signature"
                   && list[0].DisplayName.StartsWith("Signature of") && refused && deleted && after.Count == 1 && after[0].Path == b.Path;
        });
        step("signature dialog: drawing on the pad and Save stores the signature; My Signatures lists it", () =>
        {
            var dlg = new SignatureDialog(store);
            dlg.Pad.AddStroke(raw);
            dlg.Pad.AddStroke(new[] { new Point(40, 150), new Point(120, 160), new Point(260, 150) });
            dlg.Pad.UndoStroke();
            dlg.SignatureName = "Drawn in the test";
            var saved = dlg.Save();
            var picker = new SignaturePickerDialog(store);
            bool listed = store.List().Any(s => s.Name == "Drawn in the test");
            dlg.Close();
            picker.Close();
            return saved != null && File.Exists(saved.Path) && listed && dlg.Pad.Strokes.Count == 1;
        });

        // ---------------------------------------------------------------- move handle: pictures, shapes, tables
        Image Pic() => PictureLayouts.Pictures(Editor.Document).FirstOrDefault(i => i is not ShapeElement);
        TextPointer At(string word) => new DocSearch(Editor.Document).FindAll(word, true).FirstOrDefault()?.Start;
        step("move handle: a selected in-line picture shows the handle (accent, four-way arrow, move cursor); dragging it moves the picture (one undo step)", () =>
        {
            NewDocument(force: true);
            Editor.Focus();
            Editor.Selection.Text = "Alpha Beta Gamma Delta";
            Editor.CaretPosition = At("Beta");
            Formatting.InsertImage(Editor, png, "image/png", _page.ContentWidth);
            Pump();
            var img = Pic();
            SelectPicture(img);
            Pump();
            var handle = _frontPictures.MoveHandleRect;
            var box = (Border)_frontPictures.MoveHandleElement;
            var bounds = PictureRectInEditor(img) ?? Rect.Empty;
            bool placed = handle is Rect h && Math.Abs(h.Right - (bounds.Left - MoveHandle.Gap)) < 1.5 && Math.Abs(h.Bottom - (bounds.Top - MoveHandle.Gap)) < 1.5;
            bool look = box.Cursor == Cursors.SizeAll && (box.Background as SolidColorBrush)?.Color == Theme.Color("MoveHandleBackground") && box.Child is System.Windows.Shapes.Path;
            SaveWindowShot(F("objects_picture_handle.png"));
            var before = Text((Paragraph)Editor.Document.Blocks.FirstBlock);
            var down = Press(box);
            bool armed = down.Handled && _picDrag?.Image == img;
            var target = At("Delta").GetCharacterRect(LogicalDirection.Forward);
            var drop = new Point(target.Left + 1, target.Top + target.Height / 2);
            if (_picDrag is { } d) _picDrag = d with { Start = handle.Value.TopLeft, Moving = true };
            EndPictureDrag(apply: true, drop);
            Pump();
            var after = Text((Paragraph)Editor.Document.Blocks.FirstBlock);
            Editor.Undo();
            Pump();
            var undone = Text((Paragraph)Editor.Document.Blocks.FirstBlock);
            Log($"inline picture: handle {handle}, bounds {bounds}, placed {placed}, look {look}, armed {armed}: {before} -> {after} -> undo {undone}");
            return placed && look && armed && before == "Alpha [P]Beta Gamma Delta" && after == "Alpha Beta Gamma [P]Delta" && undone == before;
        });
        step("move handle: hovering an unselected picture shows its handle; it stays on the way to the handle and hides elsewhere", () =>
        {
            Editor.CaretPosition = Editor.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
            _frontPictures.SetSelection(null, null, false, PictureWrap.Inline);
            var img = Pic();
            var r = img.TransformToVisual(_frontPictures).TransformBounds(new Rect(0, 0, img.ActualWidth, img.ActualHeight));
            UpdateObjectHover(new Point(r.X + r.Width / 2, r.Y + r.Height / 2), img);
            bool shown = _frontPictures.HoverImage == img && _frontPictures.MoveHandleRect != null;
            UpdateObjectHover(new Point(r.Left - 6, r.Top - 6), null); // between the picture and its handle
            bool kept = _frontPictures.HoverImage == img;
            UpdateObjectHover(new Point(r.Right + 200, r.Bottom + 200), null);
            bool hidden = _frontPictures.HoverImage == null && _frontPictures.MoveHandleRect == null;
            return shown && kept && hidden;
        });
        step("move handle: an in-front shape shows the handle at its corner; pressing it selects the shape and a drag moves it (undo restores)", () =>
        {
            NewDocument(force: true);
            Editor.Focus();
            Editor.Selection.Text = "Text under the shape.";
            RepaginateNow(true);
            Pump();
            var origin = new Point(_page.Margins.Left, _pages[0].ContentTop);
            var shape = InsertShape(ShapeDefaults.New("rect"), new Rect(origin + new Vector(200, 120), new Size(160, 90)));
            Pump();
            Editor.CaretPosition = Editor.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward); // deselect
            Pump();
            var item = _frontPictures.Items.First(i => ReferenceEquals(i.Image, shape));
            UpdateObjectHover(new Point(item.Rect.X + 10, item.Rect.Y + 10), null);
            bool hoverShown = _frontPictures.HandleTarget == shape && _frontPictures.MoveHandleRect is Rect hr && Math.Abs(hr.Right - (item.Rect.Left - MoveHandle.Gap)) < 1;
            var down = Press(_frontPictures.MoveHandleElement);
            bool selected = down.Handled && SelectedPicture() == shape && _frontPictures.IsMoving;
            SaveWindowShot(F("objects_shape_handle.png"));
            var before = item.Rect;
            var moved = _frontPictures.SimulateDragEnd(new Vector(60, 40));
            Pump();
            var now = _frontPictures.Items.FirstOrDefault(i => i.Image is ShapeElement)?.Rect ?? Rect.Empty;
            Editor.Undo();
            Pump();
            var back = _frontPictures.Items.FirstOrDefault(i => i.Image is ShapeElement)?.Rect ?? Rect.Empty;
            Log($"shape: hover handle {hoverShown}, selected {selected}, {before} -> {now} -> undo {back}");
            return hoverShown && selected && moved && Math.Abs(now.X - before.X - 60) < 1.5 && Math.Abs(now.Y - before.Y - 40) < 1.5
                   && Math.Abs(back.X - before.X) < 1.5 && Math.Abs(back.Y - before.Y) < 1.5;
        });
        step("move handle: tables use the same handle (accent square, four-way arrow) and dragging it moves the table", () =>
        {
            NewDocument(force: true);
            Editor.Focus();
            Editor.Selection.Text = "Before";
            Editor.CaretPosition = Editor.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
            EditingCommands.EnterParagraphBreak.Execute(null, Editor);
            Editor.Selection.Text = "After";
            Editor.CaretPosition = ((Paragraph)Editor.Document.Blocks.FirstBlock).ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
            Formatting.InsertTable(Editor, 2, 2, TextWidthOf(Editor));
            Pump();
            var t = Editor.Document.Blocks.OfType<Table>().First();
            ShowTableHandle(t);
            Pump();
            var box = (Border)_tableHandle.Box;
            bool same = box.Width == MoveHandle.Size && (box.Background as SolidColorBrush)?.Color == Theme.Color("MoveHandleBackground")
                        && box.Child is System.Windows.Shapes.Path { Data: var g } && ReferenceEquals(g, MoveHandle.Arrow) && box.Cursor == Cursors.SizeAll;
            SaveWindowShot(F("objects_table_handle.png"));
            var down = Press(box);
            var after = Editor.Document.Blocks.OfType<Paragraph>().First(p => Text(p) == "After");
            var r = after.ContentEnd.GetInsertionPosition(LogicalDirection.Backward).GetCharacterRect(LogicalDirection.Backward);
            var drop = new Point(r.Left, r.Bottom - 2);
            if (_tableDrag is { } d) _tableDrag = d with { Moving = true };
            EndTableDrag(apply: true, drop);
            Pump();
            string Order() => string.Join("|", Editor.Document.Blocks.Select(b => b is Table ? "T" : new TextRange(b.ContentStart, b.ContentEnd).Text.Trim()));
            var moved = Order();
            Editor.Undo();
            Pump();
            var undone = Order();
            Log($"table: same handle {same}, armed {down.Handled}: {moved} -> undo {undone}");
            HideTableHandle();
            return same && down.Handled && moved.StartsWith("Before|After|T") && undone.StartsWith("Before|T|After");
        });

        // ---------------------------------------------------------------- Insert › Signature in the document
        step("signature: Insert › Signature puts the picture in front of the text at the caret, selected with its move handle; saved and reopened", () =>
        {
            NewDocument(force: true);
            Editor.Focus();
            Editor.Selection.Text = "Signed: ____________________";
            Editor.CaretPosition = Editor.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
            RepaginateNow(true);
            Pump();
            var sig = File.ReadAllBytes(store.List()[0].Path);
            var img = InsertSignature(sig);
            Pump();
            var l = PictureLayouts.LayoutOf(img);
            bool front = img != null && l.Wrap == PictureWrap.InFrontOfText && l.IsOverlay && SelectedPicture() == img && Math.Abs(img.Width - 192) < 0.5
                         && _frontPictures.MoveHandleRect != null && _frontPictures.Items.Any(i => ReferenceEquals(i.Image, img));
            SaveWindowShot(F("objects_signature_doc.png"));
            var path = F("objects_signature.docx");
            FileFormats.Save(Editor.Document, _page, path, _sourcePackage, _sections, _review);
            var back = FileFormats.Load(path);
            var reopened = PictureLayouts.Pictures(back.Doc).FirstOrDefault();
            var rl = reopened != null ? PictureLayouts.GetLayout(reopened) : null;
            Editor.Undo();
            Pump();
            bool undone = Pic() == null;
            Log($"signature in document: front {front}, reopened wrap {rl?.Wrap}, undo removes {undone}");
            return front && rl?.Wrap == PictureWrap.InFrontOfText && undone;
        });

        // ---------------------------------------------------------------- Edit as PDF: Insert Picture, Shapes, Signature
        try { PdfEditTestFiles.Generate(folder); }
        catch (Exception ex) { step($"pdf objects: generate test PDF - {ex.GetType().Name}: {ex.Message}", () => false); return; }
        var work = F("objects_pdf.pdf");
        File.Copy(F("pdfedit_main.pdf"), work, true);
        int picId = -1, sigId = -1, rectId = -1, ellipseId = -1, lineId = -1, arrowId = -1, roundId = -1;
        bool AllText() => _pdfEdit != null && Until(() => Enumerable.Range(0, _pdfEdit.PageCount).All(p => _pdfEdit.HasText(p)));
        step("pdf objects: the PDF tab has Insert Picture, Shapes and Signature, and the Shape group", () =>
        {
            TestPdfOpenMode = PdfOpenMode.Edit;
            OpenFile(work);
            if (!IsPdfEditMode || !AllText() || !Until(() => FirstPageShown())) return false;
            Ribbon.SelectedItem = PdfTab;
            Pump();
            SaveWindowShot(F("objects_pdf_ribbon.png"));
            return PdfInsertPictureButton.IsVisible && PdfInsertShapeButton.IsVisible && PdfInsertSignatureButton.IsVisible && PdfFillSwatch.IsVisible;
        });
        step("pdf objects: Insert Picture adds a selected picture with resize handles and the move handle (one undo step)", () =>
        {
            PdfView.ScrollToPage(0, Rect.Empty);
            Pump();
            int undo = UndoDepth();
            picId = PdfView.InsertPicture(png);
            var o = _pdfEdit.ObjectOf(picId);
            Pump();
            bool ok = picId >= 0 && o is { IsImage: true } && PdfView.SelectedBlock == picId && PdfView.MoveHandleTarget(0) == picId && PdfView.MoveHandleRect(0) != null
                      && _dirty && UndoDepth() == undo + 1;
            Log($"pdf picture: id {picId}, rect {o?.Rect}, handle {PdfView.MoveHandleRect(0)}");
            return ok;
        });
        step("pdf objects: dragging the move handle moves the picture; undo / redo", () =>
        {
            var before = _pdfEdit.ObjectOf(picId).Rect;
            var ok = PdfView.TestDragMoveHandle(picId, new Vector(-120, -150));
            var after = _pdfEdit.ObjectOf(picId).Rect;
            _pdfEdit.Undo();
            var undone = _pdfEdit.ObjectOf(picId).Rect;
            _pdfEdit.Redo();
            Log($"pdf picture moved: {before} -> {after}");
            return ok && Math.Abs(after.X - before.X + 120) < 0.6 && Math.Abs(after.Y - before.Y + 150) < 0.6 && undone == before && _pdfEdit.ObjectOf(picId).Rect == after;
        });
        step("pdf objects: dragging a corner resizes the picture and keeps its proportions", () =>
        {
            PdfView.Select(picId);
            Pump();
            var before = _pdfEdit.ObjectOf(picId).Rect;
            var ok = PdfView.TestDragResizeHandle(3, new Vector(40, -10)); // bottom-right corner: right and down
            var after = _pdfEdit.ObjectOf(picId).Rect;
            Log($"pdf picture resized: {before} -> {after}");
            return ok && after.Width > before.Width + 30 && Math.Abs(after.Width / after.Height - before.Width / before.Height) < 0.02
                   && Math.Abs(after.Left - before.Left) < 0.6 && Math.Abs(after.Bottom - before.Bottom) < 0.6; // the top-left corner stays
        });
        step("pdf objects: shapes drawn with the drawing tool (rectangle, rounded rectangle, oval, line, arrow) with fill, outline and weight", () =>
        {
            PdfView.NewShapeStyle = PdfView.NewShapeStyle with { Fill = Color.FromRgb(0xE0, 0x20, 0x20), Stroke = Colors.Black, Thickness = 1.5 };
            rectId = PdfView.TestDrawShape(0, PdfShapeKind.Rectangle, new Point(80, 290), new Point(180, 230));
            PdfView.NewShapeStyle = PdfView.NewShapeStyle with { Fill = null, Stroke = Color.FromRgb(0x10, 0x40, 0xC0), Thickness = 3 };
            ellipseId = PdfView.TestDrawShape(0, PdfShapeKind.Ellipse, new Point(200, 290), new Point(300, 230));
            lineId = PdfView.TestDrawShape(0, PdfShapeKind.Line, new Point(80, 200), new Point(180, 150));
            arrowId = PdfView.TestDrawShape(0, PdfShapeKind.Arrow, new Point(200, 200), new Point(300, 150));
            roundId = PdfView.TestDrawShape(0, PdfShapeKind.RoundedRectangle, new Point(80, 120), new Point(180, 70));
            PdfView.Select(roundId);
            PdfView.ApplyShapeStyle("Shape Fill", o => o with { Fill = Color.FromRgb(0x20, 0xA0, 0x40) });
            PdfView.ApplyShapeStyle("Shape Weight", o => o with { Thickness = 4.5 });
            var round = _pdfEdit.ObjectOf(roundId);
            var arrow = _pdfEdit.ObjectOf(arrowId);
            var line = _pdfEdit.ObjectOf(lineId);
            Log($"pdf shapes: rect {_pdfEdit.ObjectOf(rectId)?.Rect}, arrow {arrow?.LineStart}->{arrow?.LineEnd}, round fill {round?.Fill} weight {round?.Thickness}");
            return new[] { rectId, ellipseId, lineId, arrowId, roundId }.All(id => id >= 0) && _pdfEdit.ObjectOf(rectId).Shape == PdfShapeKind.Rectangle
                   && round.Fill == Color.FromRgb(0x20, 0xA0, 0x40) && round.Thickness == 4.5 && (arrow.LineStart - new Point(200, 200)).Length < 0.01 && (arrow.LineEnd - new Point(300, 150)).Length < 0.01
                   && line.IsLine && _pdfEdit.ObjectOf(ellipseId).Fill == null && PdfFillSwatch.Fill is SolidColorBrush { Color: var c } && c == Color.FromRgb(0x20, 0xA0, 0x40);
        });
        step("pdf objects: dragging a line's end moves only that end; a shape's move handle moves it", () =>
        {
            PdfView.Select(lineId);
            var ok = PdfView.TestDragResizeHandle(1, new Vector(20, -10));
            var line = _pdfEdit.ObjectOf(lineId);
            var moved = PdfView.TestDragMoveHandle(ellipseId, new Vector(10, 0));
            var ellipse = _pdfEdit.ObjectOf(ellipseId);
            return ok && (line.LineStart - new Point(80, 200)).Length < 0.01 && Math.Abs(line.LineEnd.X - 200) < 0.6 && Math.Abs(line.LineEnd.Y - 140) < 0.6
                   && moved && Math.Abs(ellipse.Rect.X - 210) < 0.6;
        });
        step("pdf objects: Insert Signature (a saved, smoothed signature) goes in 2\" wide; hovering an object shows its move handle", () =>
        {
            var sig = File.ReadAllBytes(store.List()[0].Path);
            sigId = PdfView.InsertPicture(sig, 144, "Insert Signature");
            var o = _pdfEdit.ObjectOf(sigId);
            if (o == null) return false;
            PdfView.MoveBlock(sigId, 330 - o.Rect.X, 40 - o.Rect.Y); // bottom right of the page, over nothing
            o = _pdfEdit.ObjectOf(sigId);
            PdfView.Select(-1);
            var hit = PdfView.TestHover(0, new Point(o.Rect.X + o.Rect.Width / 2, o.Rect.Y + o.Rect.Height / 2));
            bool hover = hit == sigId && PdfView.MoveHandleTarget(0) == sigId;
            PdfView.TestHover(0, new Point(560, 760)); // away
            bool away = PdfView.MoveHandleTarget(0) == -1;
            PdfView.Select(rectId);
            PdfView.ScrollToPage(0, new Rect(80, 40, 400, 260));
            Pump();
            SaveWindowShot(F("objects_pdf_view.png"));
            Log($"pdf signature: {o.Rect}, hover handle {hover}, hidden away {away}");
            return Math.Abs(o.Rect.Width - 144) < 0.5 && o.IsImage && hover && away;
        });
        step("pdf objects: Delete removes the selected object; undo brings it back", () =>
        {
            PdfView.Select(ellipseId);
            var deleted = PdfView.DeleteSelected() && _pdfEdit.ObjectOf(ellipseId) == null;
            _pdfEdit.Undo();
            return deleted && _pdfEdit.ObjectOf(ellipseId) != null;
        });
        Rect picRect = Rect.Empty, sigRect = Rect.Empty, rectRect = Rect.Empty, roundRect = Rect.Empty;
        step("pdf objects: Save writes the pictures (images) and shapes (paths) into the PDF; it reopens", () =>
        {
            picRect = _pdfEdit.ObjectOf(picId).Rect;
            sigRect = _pdfEdit.ObjectOf(sigId).Rect;
            rectRect = _pdfEdit.ObjectOf(rectId).Rect;
            roundRect = _pdfEdit.ObjectOf(roundId).Rect;
            using var before = UglyToad.PdfPig.PdfDocument.Open(F("pdfedit_main.pdf"));
            int imagesBefore = before.GetPage(1).GetImages().Count(), pathsBefore = before.GetPage(1).Paths.Count;
            var ok = Save();
            using var pdf = UglyToad.PdfPig.PdfDocument.Open(work);
            var page = pdf.GetPage(1);
            var images = page.GetImages().ToList();
            int paths = page.Paths.Count;
            bool picThere = images.Any(i => Math.Abs(i.BoundingBox.Left - picRect.Left) < 1 && Math.Abs(i.BoundingBox.Bottom - picRect.Top) < 1 && Math.Abs(i.BoundingBox.Width - picRect.Width) < 1);
            bool sigThere = images.Any(i => Math.Abs(i.BoundingBox.Left - sigRect.Left) < 1 && Math.Abs(i.BoundingBox.Width - 144) < 1);
            bool textKept = Norm(page.Text).Contains("Thequickbrownfox") && Norm(page.Text).Contains("CellA1");
            Log($"saved: images {imagesBefore} -> {images.Count}, paths {pathsBefore} -> {paths}, picture in place {picThere}, signature in place {sigThere}, text kept {textKept}");
            return ok && !_pdfEdit.IsDirty && images.Count == imagesBefore + 2 && paths >= pathsBefore + 6 && picThere && sigThere && textKept && AllText();
        });
        step("pdf objects: the saved page renders the shapes' colours and the signature over the white page (transparency kept)", () =>
        {
            using var win = WinPdfDocument.Load(File.ReadAllBytes(work));
            var px = Pixels(win.Render(0, 1632, 2112));
            double k = 96.0 / 72 * 2;
            (byte B, byte G, byte R) At(double x, double y)
            {
                int ix = (int)(x * k), iy = (int)((792 - y) * k), i = (iy * 1632 + ix) * 4;
                return (px[i], px[i + 1], px[i + 2]);
            }
            var red = At(rectRect.X + rectRect.Width / 2, rectRect.Y + rectRect.Height / 2);
            var green = At(roundRect.X + roundRect.Width / 2, roundRect.Y + roundRect.Height / 2);
            var corner = At(sigRect.Left + 0.6, sigRect.Bottom - 0.6);
            int dark = 0, white = 0;
            for (double y = sigRect.Top; y < sigRect.Bottom; y += 0.5)
                for (double x = sigRect.Left; x < sigRect.Right; x += 0.5)
                {
                    var c = At(x, y);
                    if (c.R + c.G + c.B < 200) dark++;
                    else if (c.R > 240 && c.G > 240 && c.B > 240) white++;
                }
            Log($"rendered: rectangle {red}, rounded {green}, signature corner {corner}, signature dark {dark} white {white}");
            return red.R > 200 && red.G < 70 && red.B < 70 && green.G > 130 && green.R < 80 && corner.R > 240 && corner.G > 240 && corner.B > 240 && dark > 100 && white > dark;
        });

        PdfView.IgnoreMouseHover = false;
        _ignoreMouseHover = false;
        TestPdfOpenMode = null;
        NewDocument(force: true);
        try { if (Directory.Exists(tempStore)) Directory.Delete(tempStore, true); } catch (IOException) { }
        step("signature store: the temporary test folder is removed", () => !Directory.Exists(tempStore));

        int UndoDepth()
        {
            int n = 0;
            var f = typeof(PdfEditDocument).GetField("_undo", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            if (f?.GetValue(_pdfEdit) is System.Collections.ICollection c) n = c.Count;
            return n;
        }
    }
}
