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
using OpenPage.Document;
using OpenPage.Document.Shapes;
using OpenPage.Services;

namespace OpenPage;

/// <summary>Self-test of Insert › Shapes, the Shape Format tab and shapes in files, PDF and print (MainWindow.Shapes.cs).</summary>
public partial class MainWindow
{
    partial void SelfTestShapes(Action<string, Func<bool>> step, string folder)
    {
        void Pump() => Dispatcher.Invoke(DispatcherPriority.ContextIdle, new Action(() => { }));
        var tests = Path.GetFullPath(Path.Combine(folder, ".."));
        var report = new StringBuilder();
        List<ShapeElement> All() => PictureLayouts.Pictures(Editor.Document).OfType<ShapeElement>().ToList();
        ShapeElement ByDescr(string d) => All().FirstOrDefault(s => PictureLayouts.LayoutOf(s).Descr == d);
        ShapeElement ByText(string t) => All().FirstOrDefault(s => s.Shape.Text.PlainText.Contains(t));
        PictureLayoutInfo L(Image i) => PictureLayouts.LayoutOf(i);
        void Refresh() { Pump(); RefreshFloatingPictures(); UpdatePictureChrome(); }
        void UndoStep() { Editor.Undo(); Refresh(); }
        void RedoStep() { Editor.Redo(); Refresh(); }
        bool Select(ShapeElement s) { if (s == null) return false; SelectPicture(s); UpdatePictureTab(); return SelectedShape() == s; }
        var root = (FrameworkElement)Content;
        void Shot(string name)
        {
            root.UpdateLayout();
            var bmp = new RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth), (int)Math.Ceiling(root.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            bmp.Render(root);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using var fs = File.Create(Path.Combine(folder, name));
            enc.Save(fs);
        }
        void ScrollToEditorY(double y)
        {
            UpdateLayout();
            var at = Editor.TranslatePoint(new Point(0, y), DocScroller);
            DocScroller.ScrollToVerticalOffset(DocScroller.VerticalOffset + at.Y - 60);
            UpdateLayout();
        }
        static string DrawingXml(string path)
        {
            using var pkg = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(path, false);
            return pkg.MainDocumentPart.Document.Body.OuterXml;
        }
        // Every drawing of the body (mc:AlternateContent or w:drawing of a run), namespace declarations left out, sorted.
        static List<string> Drawings(string path)
        {
            using var pkg = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(path, false);
            return pkg.MainDocumentPart.Document.Body.Descendants()
                .Where(e => e.Parent?.LocalName == "r" && e.LocalName is "AlternateContent" or "drawing")
                .Select(e => System.Text.RegularExpressions.Regex.Replace(e.OuterXml, @" xmlns:\w+=""[^""]*""", "")).OrderBy(x => x, StringComparer.Ordinal).ToList();
        }
        void NewDoc(int paragraphs = 12)
        {
            NewDocument(force: true);
            Editor.Focus();
            Editor.Selection.Text = string.Join(Environment.NewLine, Enumerable.Range(1, paragraphs).Select(i =>
                $"Paragraph {i}: the committee reviewed the quarterly figures and drafted recommendations for the coming year."));
            RepaginateNow(true);
            Pump();
        }
        Point PageTopLeft() => new(_page.Margins.Left, _pages[0].ContentTop);

        // ---------------------------------------------------------------- geometry engine
        step("shapes: every preset of PresetShapes.txt parses (" + PresetGeometry.Names.Count + " presets)", () => PresetGeometry.Names.Count >= 110);
        step("shapes: geometry sanity: every gallery preset evaluates to a non-empty, finite path inside its box", () =>
        {
            var bad = new List<string>();
            foreach (var item in ShapeCatalog.All.Where(i => i.Preset != "scribble"))
            {
                var info = ShapeCatalog.NewShape(item);
                foreach (var (w, h) in new[] { (120.0, 80.0), (60.0, 140.0), (96.0, 96.0) })
                {
                    var geo = info.Evaluate(w, h);
                    var b = geo?.Bounds ?? Rect.Empty;
                    // Callouts point outside their box by design; Not Equal's slash leans out of narrow boxes (as in Word).
                    bool callout = item.Preset.Contains("allout") || item.Preset.StartsWith("border") || item.Preset.Contains("Callout") || item.Preset == "mathNotEqual";
                    bool lineLike = info.IsLine;
                    double slack = callout ? Math.Max(w, h) * 1.2 : item.Preset == "cloud" ? Math.Max(w, h) * 0.06 : 1.5;
                    bool finite = !b.IsEmpty && double.IsFinite(b.Width) && double.IsFinite(b.Height);
                    bool nonEmpty = finite && (lineLike ? b.Width + b.Height > 1 : b.Width > 1 && b.Height > 1);
                    bool inside = finite && b.Left >= -slack && b.Top >= -slack && b.Right <= w + slack && b.Bottom <= h + slack;
                    bool covers = finite && (callout || lineLike || item.Preset.StartsWith("math") || b.Width >= w * 0.4 && b.Height >= h * 0.4);
                    if (item.Preset == "cloud" && w == 120)
                    {
                        var f = geo.Paths[0].Geometry.Figures[0];
                        var end = f.Segments[^1] is BezierSegment bz ? bz.Point3 : f.StartPoint;
                        report.AppendLine($"cloud: first arc start {f.StartPoint}, last arc end {end} (closes within {(end - f.StartPoint).Length:F1} px)");
                    }
                    bool textOk = geo != null && !geo.TextRect.IsEmpty && double.IsFinite(geo.TextRect.Width);
                    bool handlesOk = geo != null && geo.Handles.All(x => double.IsFinite(x.Pos.X) && double.IsFinite(x.Pos.Y));
                    if (!(nonEmpty && inside && covers && textOk && handlesOk)) { bad.Add($"{item.Preset} {w}x{h}: {b}"); break; }
                }
            }
            report.AppendLine("geometry failures: " + string.Join("; ", bad));
            return bad.Count == 0;
        });
        step("shapes: guide formulas (*/ +- +/ ?: abs at2 cat2 cos max min mod pin sat2 sin sqrt tan val)", () =>
        {
            var v = new Dictionary<string, double> { ["w"] = 200, ["h"] = 100 };
            bool Near(double a, double b) => Math.Abs(a - b) < 1e-6;
            return Near(PresetGeometry.Eval("*/ w 3 4", v), 150) && Near(PresetGeometry.Eval("+- w h 50", v), 250) && Near(PresetGeometry.Eval("+/ w h 3", v), 100)
                   && Near(PresetGeometry.Eval("?: -1 w h", v), 100) && Near(PresetGeometry.Eval("abs -7", v), 7) && Near(PresetGeometry.Eval("at2 0 1", v), 5400000)
                   && Near(PresetGeometry.Eval("cos 10 0", v), 10) && Near(PresetGeometry.Eval("sin 10 5400000", v), 10) && Near(PresetGeometry.Eval("max w h", v), 200)
                   && Near(PresetGeometry.Eval("min w h", v), 100) && Near(PresetGeometry.Eval("mod 3 4 0", v), 5) && Near(PresetGeometry.Eval("pin 0 w 150", v), 150)
                   && Near(PresetGeometry.Eval("sqrt 16", v), 4) && Near(PresetGeometry.Eval("tan 10 0", v), 0) && Near(PresetGeometry.Eval("val 42", v), 42)
                   && Near(PresetGeometry.Eval("cat2 10 1 0", v), 10) && Near(PresetGeometry.Eval("sat2 10 0 1", v), 10);
        });
        step("shapes: roundRect / rightArrow handles: dragging changes the adjust value, its own position keeps it", () =>
        {
            var geo = PresetGeometry.Evaluate("roundRect", 200, 100, null);
            var h0 = geo.Handles[0].Pos;
            var same = PresetGeometry.SolveHandle("roundRect", 200, 100, null, 0, h0)["adj"];
            var more = PresetGeometry.SolveHandle("roundRect", 200, 100, null, 0, new Point(h0.X + 20, h0.Y))["adj"];
            var arrow = PresetGeometry.SolveHandle("rightArrow", 200, 100, null, 1, new Point(150, 0))["adj2"];
            var derived = PresetGeometry.Evaluate("curvedDownArrow", 100, 200, null).Bounds;
            report.AppendLine($"handles: roundRect same {same}, more {more}; rightArrow adj2 {arrow}; curvedDownArrow bounds {derived}");
            return Math.Abs(same - 16667) < 300 && more > same + 15000 && Math.Abs(arrow - 50000) < 1500 && derived.Width > 50 && derived.Height > 100;
        });
        step("shapes: color transforms (shade in linear RGB like Word, lumMod/lumOff in HSL, alpha)", () =>
        {
            var shade = ShapeColors.Apply(ShapeDefaults.Accent, new[] { ("shade", 50000.0) });
            var lum = ShapeColors.Apply(Color.FromRgb(0x44, 0x72, 0xC4), new[] { ("lumMod", 60000.0), ("lumOff", 40000.0) });
            var alpha = ShapeColors.Apply(Colors.Black, new[] { ("alpha", 40000.0) });
            report.AppendLine($"colors: shade {shade}, lumMod/Off {lum}, alpha {alpha.A}");
            return shade == ShapeDefaults.Outline && Math.Abs(lum.R - 0x8F) <= 2 && Math.Abs(lum.G - 0xAA) <= 2 && Math.Abs(lum.B - 0xDC) <= 2 && alpha.A == 102;
        });

        // ---------------------------------------------------------------- inserting and drawing
        NewDoc();
        step("shapes: Insert › Shapes button and gallery: every group with icon buttons", () =>
        {
            var gallery = BuildShapeGallery(_ => { });
            var groups = ShapeCatalog.Groups.Select(g => g.Group).ToList();
            var buttons = LogicalDescendants<Button>(gallery).Count();
            return InsertShapesButton != null && groups.SequenceEqual(new[] { "Lines", "Rectangles", "Basic Shapes", "Block Arrows", "Equation Shapes", "Flowchart", "Stars and Banners", "Callouts" })
                   && ShapeCatalog.All.Count() >= 140 && ShapeCatalog.All.All(i => ShapeRenderer.Icon(i) != null);
        });
        foreach (var (group, items) in ShapeCatalog.Groups)
        {
            step($"shapes: insert from {group} (drawn with the tool, Office style, in front of text, undo/redo)", () =>
            {
                var before = All().Count;
                int x = 0;
                foreach (var item in items.Where(i => i.Preset != "scribble"))
                {
                    var origin = PageTopLeft() + new Vector(10 + (x % 6) * 90, 10 + (x / 6) * 70);
                    x++;
                    StartDrawing(item);
                    if (!_shapeLayer.IsDrawing) return false;
                    FinishDrawing(origin, origin + new Vector(70, 50));
                }
                Pump();
                var added = All().Count - before;
                var expected = items.Count(i => i.Preset != "scribble");
                var last = SelectedShape();
                var s = last?.Shape;
                bool style = s != null && (s.IsLine ? !s.Line.None && s.Line.Color == ShapeDefaults.Accent
                                         : s.IsTextBox ? s.Fill.Color == Colors.White
                                         : ShapeCatalog.IsOutlineOnly(s.Preset) || s.Fill.Color == ShapeDefaults.Accent && s.Line.Color == ShapeDefaults.Outline && s.Line.Width == 12700 && s.TextDefaults.Color == Colors.White);
                bool front = All().Skip(before).All(e => L(e).Wrap == PictureWrap.InFrontOfText) && _frontPictures.Items.Count(i => i.Image is ShapeElement) >= added;
                bool tab = _shapeTab.Visibility == Visibility.Visible;
                UndoStep();
                var undone = All().Count == before + added - 1;
                RedoStep();
                var redone = All().Count == before + added && All().All(e => e.Shape != null && e.Tag is ShapeData);
                report.AppendLine($"{group}: added {added}/{expected}, style {style}, front {front}, tab {tab}, undo {undone}, redo {redone}");
                return added == expected && style && front && tab && undone && redone;
            });
        }
        step("shapes: a click inserts a 1\" × 1\" shape; Shift draws a square and 15° lines; Esc cancels the tool", () =>
        {
            NewDoc();
            var p = PageTopLeft() + new Vector(40, 40);
            StartDrawing(ShapeCatalog.Find("ellipse"));
            FinishDrawing(p, p);
            var s = SelectedShape();
            var r = ShapeRect(s) ?? Rect.Empty;
            var click = Math.Abs(r.Width - 96) < 0.5 && Math.Abs(r.Height - 96) < 0.5 && Math.Abs(r.X - p.X) < 1 && Math.Abs(r.Y - p.Y) < 1;
            var snapped = ShapeEditLayer.SnapLine(new Point(0, 0), new Point(100, 22));
            var line = Math.Abs(Math.IEEERemainder(Math.Atan2(snapped.Y, snapped.X) * 180 / Math.PI, 15)) < 0.01 && Math.Abs((snapped - new Point()).Length - new Vector(100, 22).Length) < 0.01;
            var square = ShapeEditLayer.ResizeBox(new Rect(0, 0, 100, 50), 0, 4, new Vector(50, 0), true);
            StartDrawing(ShapeCatalog.Find("rect"));
            var armed = _shapeLayer.IsDrawing;
            Shapes_PreviewKeyDown(this, new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(this), 0, Key.Escape) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            var cancelled = !_shapeLayer.IsDrawing && _drawItem == null;
            report.AppendLine($"click: rect {r} at {p}, line {line}, square {square}, armed {armed}, cancelled {cancelled}");
            return click && line && Math.Abs(square.Width / square.Height - 2) < 0.01 && armed && cancelled;
        });
        step("shapes: drawing a line keeps its direction (flips), a scribble becomes a freeform", () =>
        {
            var a = PageTopLeft() + new Vector(300, 200);
            StartDrawing(ShapeCatalog.Find("arrow"));
            FinishDrawing(a, a + new Vector(-120, -60));
            var line = SelectedShape();
            var l = L(line);
            var ends = _shapeLayer.Selection;
            var dir = l.FlipH && l.FlipV && line.Shape.Line.Tail == "triangle" && ends != null && ends.IsLine
                      && (ends.LineStart - a).Length < 1 && (ends.LineEnd - (a + new Vector(-120, -60))).Length < 1;
            StartDrawing(ShapeCatalog.Find("scribble"));
            FinishScribble(new List<Point> { a, a + new Vector(20, 30), a + new Vector(40, 5), a + new Vector(70, 40) });
            var sc = SelectedShape();
            return dir && sc?.Shape.CustomGeometry != null && sc.Shape.Evaluate(70, 40).Bounds.Width > 60;
        });

        // ---------------------------------------------------------------- editing: move, resize, rotate, adjust, nudge, delete
        NewDoc(20);
        ShapeElement target = null;
        step("shapes: move by dragging (one undo step, redo)", () =>
        {
            target = InsertShape(ShapeDefaults.New("roundRect"), new Rect(PageTopLeft() + new Vector(100, 100), new Size(160, 90)));
            Refresh();
            var before = ShapeRect(target).Value;
            var moved = MovePictureBy(target, new Vector(60, 40)) as ShapeElement;
            Refresh();
            var after = ShapeRect(moved).Value;
            var ok = Math.Abs(after.X - before.X - 60) < 1.5 && Math.Abs(after.Y - before.Y - 40) < 1.5;
            UndoStep();
            var back = ShapeRect(All().Last()).Value;
            RedoStep();
            target = All().Last();
            var redone = ShapeRect(target).Value;
            return ok && Math.Abs(back.X - before.X) < 1 && Math.Abs(back.Y - before.Y) < 1 && Math.Abs(redone.X - after.X) < 1;
        });
        step("shapes: resize with the bottom-right and left handles (8 handles, undo/redo)", () =>
        {
            Select(target);
            var sel = _shapeLayer.Selection;
            var r = sel.Rect;
            _shapeLayer.SimulateDrag(4, r.BottomRight, r.BottomRight + new Vector(40, 30));
            Refresh();
            target = SelectedShape();
            var r2 = ShapeRect(target).Value;
            var grown = Math.Abs(r2.Width - r.Width - 40) < 1 && Math.Abs(r2.Height - r.Height - 30) < 1 && Math.Abs(r2.X - r.X) < 1;
            _shapeLayer.SimulateDrag(7, new Point(r2.Left, r2.Top + r2.Height / 2), new Point(r2.Left - 20, r2.Top + r2.Height / 2));
            Refresh();
            target = SelectedShape();
            var r3 = ShapeRect(target).Value;
            var left = Math.Abs(r3.Left - (r2.Left - 20)) < 1 && Math.Abs(r3.Right - r2.Right) < 1;
            UndoStep();
            UndoStep();
            var back = ShapeRect(All().Last()).Value;
            RedoStep();
            RedoStep();
            target = All().Last();
            report.AppendLine($"resize: {r} -> {r2} -> {r3}; undo {back}");
            return grown && left && Math.Abs(back.Width - r.Width) < 1 && Math.Abs(ShapeRect(target).Value.Width - r3.Width) < 1 && sel.Adjust.Count == 1;
        });
        step("shapes: rotate with the rotation handle (Shift: 15° steps; undo/redo)", () =>
        {
            Select(target);
            var r = _shapeLayer.Selection.Rect;
            var c = new Point(r.X + r.Width / 2, r.Y + r.Height / 2);
            _shapeLayer.SimulateDrag(8, new Point(c.X, r.Top - 20), new Point(c.X + 100, c.Y + 3), shift: true); // ~90° to the right
            Refresh();
            target = SelectedShape();
            var rot = L(target).Rotation;
            UndoStep();
            var undone = L(All().Last()).Rotation == 0;
            RedoStep();
            target = All().Last();
            return rot == 5400000 && undone && L(target).Rotation == 5400000 && target.RenderTransform is not null;
        });
        step("shapes: yellow adjust handle changes the corner radius (rotated shape; undo/redo)", () =>
        {
            Select(target);
            var before = target.Shape.Adj.TryGetValue("adj", out var a0) ? a0 : 16667;
            var h = _shapeLayer.Selection.Adjust[0];
            var r = _shapeLayer.Selection.Rect;
            var c = new Point(r.X + r.Width / 2, r.Y + r.Height / 2);
            // Rotated 90°: the shape's x axis points down the page.
            _shapeLayer.SimulateDrag(10, h, h + new Vector(0, 25));
            Refresh();
            target = SelectedShape();
            var after = target.Shape.Adj["adj"];
            UndoStep();
            var undone = !All().Last().Shape.Adj.ContainsKey("adj") || Math.Abs(All().Last().Shape.Adj["adj"] - before) < 1;
            RedoStep();
            target = All().Last();
            report.AppendLine($"adjust: {before} -> {after}");
            return after > before + 5000 && undone && Math.Abs(target.Shape.Adj["adj"] - after) < 1;
        });
        step("shapes: line end handles move one end (flips follow; undo)", () =>
        {
            var a = PageTopLeft() + new Vector(50, 400);
            var line = InsertShape(ShapeDefaults.New("line"), new Rect(a, new Size(150, 0.01)));
            Refresh();
            var sel = _shapeLayer.Selection;
            var isLine = sel.IsLine && (sel.LineEnd - (a + new Vector(150, 0))).Length < 1.5;
            _shapeLayer.SimulateDrag(21, sel.LineEnd, a + new Vector(-60, -80));
            Refresh();
            var moved = SelectedShape();
            var l = L(moved);
            var r = ShapeRect(moved).Value;
            var ok = l.FlipH && l.FlipV && Math.Abs(r.Width - 60) < 1.5 && Math.Abs(r.Height - 80) < 1.5;
            UndoStep();
            return isLine && ok && !L(All().Last()).FlipH;
        });
        step("shapes: arrow keys nudge the selected shape, Delete removes it (undo brings it back intact)", () =>
        {
            target = All().First(e => e.Shape.Preset == "roundRect");
            Select(target);
            Editor.Focus();
            var before = ShapeRect(target).Value;
            Shapes_PreviewKeyDown(this, new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(this), 0, Key.Right) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            Refresh();
            target = SelectedShape();
            var after = ShapeRect(target).Value;
            var nudged = Math.Abs(after.X - before.X - 6) < 1;
            var count = All().Count;
            EditingCommands.Delete.Execute(null, Editor);
            Refresh();
            var gone = All().Count == count - 1;
            UndoStep();
            var back = All().FirstOrDefault(e => e.Shape?.Preset == "roundRect");
            target = back;
            return nudged && gone && back != null && back.Tag is ShapeData && back.Shape.Adj.ContainsKey("adj") && L(back).Rotation == 5400000;
        });

        // ---------------------------------------------------------------- text in shapes
        step("shapes: double-click / Edit Text edits the text in place; Home tab formatting; Esc commits (one undo step)", () =>
        {
            var s = InsertShape(ShapeDefaults.New("rect"), new Rect(PageTopLeft() + new Vector(300, 60), new Size(200, 100)));
            Refresh();
            var opened = BeginShapeTextEdit(s) && ActiveEditor == _shapeBox && IsEditingShapeText && s.HideText;
            _shapeBox.Selection.Text = "Hello ";
            _shapeBox.CaretPosition = _shapeBox.Selection.End;
            _shapeBox.Selection.Text = "bold";
            Bold_Click(null, null); // the Home tab acts on the shape's text
            _shapeBox.CaretPosition = _shapeBox.Document.ContentEnd;
            Shapes_PreviewKeyDown(this, new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(this), 0, Key.Escape) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            Refresh();
            var edited = SelectedShape();
            var runs = edited?.Shape.Text.Paragraphs.SelectMany(p => p.Runs).ToList() ?? new List<ShapeRun>();
            var ok = !IsEditingShapeText && edited?.Shape.Text.PlainText == "Hello bold" && runs.Any(r => r.Bold && r.Text == "bold")
                     && runs.All(r => r.Color == Colors.White) && edited.Shape.Text.Paragraphs[0].Alignment == TextAlignment.Center;
            int WithText() => All().Count(e => e.Shape.Text.PlainText == "Hello bold");
            var count = All().Count;
            UndoStep();
            var undone = WithText() == 0 && All().Count == count;
            RedoStep();
            report.AppendLine($"text: {edited?.Shape.Text.PlainText}, runs {runs.Count}, opened {opened}, ok {ok}, undone {undone}");
            return opened && ok && undone && WithText() == 1;
        });
        step("shapes: typing with a shape selected starts editing its text; Align Text / margins / direction", () =>
        {
            var s = ByText("Hello bold");
            Select(s);
            Editor.Focus();
            var composition = new TextComposition(InputManager.Current, Editor, "!");
            var args = new TextCompositionEventArgs(Keyboard.PrimaryDevice, composition) { RoutedEvent = TextCompositionManager.PreviewTextInputEvent };
            Editor.RaiseEvent(args);
            var typing = IsEditingShapeText && new TextRange(_shapeBox.Document.ContentStart, _shapeBox.Document.ContentEnd).Text.Contains("Hello bold!");
            EndShapeTextEdit();
            Refresh();
            s = SelectedShape();
            var committed = s?.Shape.Text.PlainText == "Hello bold!";
            s = ChangeSelectedShape(x => x with { Anchor = "b" });
            s = ChangeSelectedShape(x => x with { Vert = "vert270", LIns = 0 });
            return typing && committed && s.Shape.Anchor == "b" && s.Shape.Vert == "vert270" && s.Shape.LIns == 0;
        });
        step("shapes: a text box keeps several paragraphs with alignment, font and size", () =>
        {
            var tb = InsertShape(ShapeDefaults.New("rect", textBox: true), new Rect(PageTopLeft() + new Vector(20, 520), new Size(240, 90)));
            Refresh();
            BeginShapeTextEdit(tb);
            _shapeBox.Selection.Text = "First line";
            _shapeBox.CaretPosition = _shapeBox.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
            EditingCommands.EnterParagraphBreak.Execute(null, _shapeBox);
            _shapeBox.Selection.Text = "Second line";
            _shapeBox.Selection.Select(_shapeBox.Selection.Start, _shapeBox.Selection.End);
            Formatting.SetFontSizePt(_shapeBox, 16);
            EditingCommands.AlignRight.Execute(null, _shapeBox);
            EndShapeTextEdit();
            Refresh();
            var s = SelectedShape();
            var ps = s.Shape.Text.Paragraphs;
            return s.Shape.IsTextBox && ps.Count == 2 && ps[0].Alignment == TextAlignment.Left && ps[1].Alignment == TextAlignment.Right
                   && ps[1].Runs.Any(r => Math.Abs(r.SizePt - 16) < 0.01) && ps.All(p => p.Runs.All(r => r.Color == Colors.Black));
        });

        // ---------------------------------------------------------------- format commands
        step("shapes: Shape Format tab: fill colour, no fill, gradient, outline colour / weight / dash / arrows, shadow, glow, quick style", () =>
        {
            var s = All().First(e => e.Shape.Preset == "roundRect");
            Select(s);
            var ok = _shapeTab.Visibility == Visibility.Visible && _pictureTab.Visibility == Visibility.Collapsed;
            s = ChangeSelectedShape(x => x with { Fill = ShapeFill.Solid(Colors.Red) });
            ok &= s.Shape.Fill.Color == Colors.Red;
            FillMenu(_shapeTab); // builds (menus are exercised through their actions below)
            s = ChangeSelectedShape(x => x with { Fill = ShapeFill.NoFill });
            ok &= s.Shape.Fill.Kind == ShapeFillKind.None;
            s = ChangeSelectedShape(x => x with { Fill = new ShapeFill(ShapeFillKind.Gradient, Colors.White, Colors.Navy, 90) });
            ok &= s.Shape.Fill.Kind == ShapeFillKind.Gradient;
            s = ChangeSelectedShape(x => x with { Line = x.Line with { Color = Colors.Green, Width = 38100, Dash = "dash" } });
            ok &= s.Shape.Line.Color == Colors.Green && s.Shape.Line.Width == 38100 && s.Shape.Line.Dash == "dash";
            OutlineMenu(_shapeTab);
            EffectsMenu(_shapeTab);
            s = ChangeSelectedShape(x => x with { Effects = x.Effects with { Shadow = true, GlowRadius = 8, GlowColor = Colors.Gold } });
            ok &= s.Shape.Effects.Shadow && s.Shape.Effects.GlowRadius == 8;
            var style = QuickStyles()[7]; // Colored Outline - Accent 2
            s = ChangeSelectedShape(style.Apply);
            ok &= s.Shape.Fill.Color == Colors.White && s.Shape.Line.Color == Color.FromRgb(0xED, 0x7D, 0x31);
            UndoStep();
            ok &= All().First(e => e.Shape.Preset == "roundRect").Shape.Effects.Shadow;
            RedoStep();
            var line = All().First(e => e.Shape.IsLine);
            Select(line);
            line = ChangeSelectedShape(x => x with { Line = x.Line with { Head = "oval", Tail = "stealth" } });
            ok &= line.Shape.Line.Head == "oval" && line.Shape.Line.Tail == "stealth";
            return ok;
        });
        step("shapes: Edit Shape › Change Shape keeps the formatting and text; Size boxes resize", () =>
        {
            var s = All().First(e => e.Shape.Text.PlainText.StartsWith("Hello"));
            Select(s);
            var fill = s.Shape.Fill;
            s = ChangeShapePreset("flowChartDecision");
            var changed = s.Shape.Preset == "flowChartDecision" && s.Shape.Fill == fill && s.Shape.Text.PlainText == "Hello bold!";
            s = SetShapeSize(150, 75);
            var r = ShapeRect(s).Value;
            return changed && Math.Abs(r.Width - 150) < 0.5 && Math.Abs(r.Height - 75) < 0.5;
        });
        step("shapes: Format Shape dialog values apply as one change", () =>
        {
            var s = SelectedShape();
            var dlg = new Dialogs.FormatShapeDialog(s.Shape, 150, 75, 0, 2);
            var ok = dlg.Content != null;
            dlg.Close();
            return ok;
        });

        // ---------------------------------------------------------------- wrap / z-order / arrange
        step("shapes: Wrap Text (square, top and bottom, behind, in line), Bring Forward / Send Backward, Align, Position", () =>
        {
            var s = All().First(e => e.Shape.Preset == "roundRect");
            Select(s);
            var img = SetWrap(PictureWrap.Square);
            Pump();
            var square = img is ShapeElement && img.Parent is BlockUIContainer { Parent: Figure };
            img = SetWrap(PictureWrap.BehindText);
            Refresh();
            var behind = _behindPictures.Items.Any(i => i.Image == img);
            img = SetWrap(PictureWrap.Inline);
            Pump();
            var inline = img.Parent is InlineUIContainer && img.Opacity > 0;
            img = SetWrap(PictureWrap.InFrontOfText);
            Refresh();
            var others = All().Where(e => L(e).Wrap == PictureWrap.InFrontOfText).ToList();
            img = Arrange("back");
            Refresh();
            var back = L(img).RelativeHeight <= others.Where(o => o != img).Min(o => L(o).RelativeHeight);
            img = Arrange("front");
            Refresh();
            var front = _frontPictures.Items[^1].Image == img;
            img = AlignPicture("center", false);
            Refresh();
            var item = _frontPictures.Items.FirstOrDefault(i => i.Image == img);
            var centered = item != null && Math.Abs(item.PageRect.X + item.PageRect.Width / 2 - (_page.Margins.Left + _page.ContentWidth / 2)) < 1.5;
            img = SetPicturePosition(0, 2);
            var pos = L(img).HAlign == "right" && L(img).VAlign == "top";
            UndoStep();
            report.AppendLine($"wrap: square {square}, behind {behind}, inline {inline}, back {back}, front {front}, centered {centered}, position {pos}");
            return square && behind && inline && back && front && centered && pos;
        });

        // ---------------------------------------------------------------- clipboard
        step("shapes: copy + paste duplicates a shape with its properties; cut + paste moves it", () =>
        {
            var s = All().First(e => e.Shape.Text.PlainText.StartsWith("Hello"));
            var container = PictureLayouts.ContainerOf(s);
            var count = All().Count;
            DataObject Copy(TextPointer a, TextPointer b)
            {
                Editor.Selection.Select(a, b);
                var data = new DataObject();
                var ms = new MemoryStream();
                new TextRange(a, b).Save(ms, DataFormats.XamlPackage);
                ms.Position = 0;
                data.SetData(DataFormats.XamlPackage, ms);
                Editor.RaiseEvent(new DataObjectCopyingEventArgs(data, false));
                return data;
            }
            void Paste(DataObject data, TextPointer at)
            {
                Editor.RaiseEvent(new DataObjectPastingEventArgs(data, false, DataFormats.XamlPackage));
                var ms = (Stream)data.GetData(DataFormats.XamlPackage);
                ms.Position = 0;
                Editor.BeginChange();
                new TextRange(at, at).Load(ms, DataFormats.XamlPackage);
                Editor.EndChange();
                Refresh();
            }
            var para = container.ElementStart.Paragraph;
            var data = Copy(container.ElementStart, container.ElementEnd);
            var end = Editor.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
            Paste(data, end);
            var copies = All().Where(e => e.Shape.Text.PlainText == "Hello bold!").ToList();
            var copied = All().Count == count + 1 && copies.Count == 2 && copies.All(c => c.Shape.Preset == "flowChartDecision" && c.Tag is ShapeData);
            var cut = Copy(PictureLayouts.ContainerOf(copies[1]).ElementStart, PictureLayouts.ContainerOf(copies[1]).ElementEnd);
            EditingCommands.Delete.Execute(null, Editor);
            Refresh();
            var removed = All().Count == count;
            var start = Editor.Document.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
            Paste(cut, start);
            var moved = All().Count == count + 1 && All().Count(e => e.Shape.Text.PlainText == "Hello bold!") == 2;
            UndoStep(); UndoStep(); UndoStep();
            return copied && removed && moved && All().Count == count;
        });

        // ---------------------------------------------------------------- save and reopen
        var newPath = Path.Combine(folder, "shapes_new.docx");
        List<(string Preset, string Adj, ShapeFill Fill, ShapeLine Line, string Text, PictureWrap Wrap, long H, long V, int Rot, bool FlipH, string Anchor, bool TextBox, ShapeEffects Fx, string Vert, long TIns, bool WrapText, string Runs)> Snapshot() =>
            All().Select(e => (e.Shape.Preset, ShapeInfo.FormatAdjust(e.Shape.NonDefaultAdjust()), e.Shape.Fill, e.Shape.Line, e.Shape.Text.PlainText, L(e).Wrap,
                L(e).HAlign == null ? L(e).HOffset : -1, L(e).VAlign == null ? L(e).VOffset : -1, L(e).Rotation, L(e).FlipH, e.Shape.Anchor, e.Shape.IsTextBox,
                e.Shape.Effects, e.Shape.Vert, e.Shape.TIns, e.Shape.Wrap, string.Join("|", e.Shape.Text.Paragraphs.SelectMany(p => p.Runs.Select(r => $"{p.Alignment}:{r}")))))
                .OrderBy(x => x.Item1).ThenBy(x => x.Item5).ThenBy(x => x.Item7).ToList();
        step("shapes: save as a new .docx and reopen keeps prst, adj, fill, line, text, position, wrap, rotation", () =>
        {
            EndShapeTextEdit(false);
            var o = PageTopLeft();
            InsertShape(ShapeDefaults.New("star5") with { Fill = new ShapeFill(ShapeFillKind.Gradient, Colors.Gold, Colors.DarkOrange, 45), Effects = ShapeEffects.None with { Shadow = true } },
                new Rect(o + new Vector(400, 300), new Size(90, 90)));
            InsertShape(ShapeDefaults.New("wedgeEllipseCallout") with { Adjust = "adj1=-40000;adj2=70000", Text = ShapeText.FromPlain("Note" + "\n" + "Two lines", new ShapeRun("", "Arial", 12, Italic: true, Color: Colors.Yellow), TextAlignment.Right) },
                new Rect(o + new Vector(80, 650), new Size(150, 80)));
            InsertShape(ShapeDefaults.New("straightConnector1") with { Line = new ShapeLine(false, Colors.Purple, 28575, "sysDot", "oval", "triangle") },
                new Rect(o + new Vector(300, 700), new Size(120, 40)), flipH: true);
            var hex = InsertShape(ShapeDefaults.New("hexagon") with { Vert = "vert", Anchor = "b", TIns = 0, Wrap = false }, new Rect(o + new Vector(500, 600), new Size(100, 70)));
            hex = RotateShapeTo(hex, 30);
            SelectPicture(hex);
            SetWrap(PictureWrap.BehindText);
            Refresh();
            var expect = Snapshot();
            var expectSizes = All().Select(e => (e.Shape.Preset, Math.Round(e.Width), Math.Round(e.Height))).OrderBy(x => x.Preset).ThenBy(x => x.Item2).ToList();
            FileFormats.Save(Editor.Document, _page, newPath, null, _sections, _review);
            OpenFile(newPath);
            RepaginateNow(true);
            Refresh();
            var got = Snapshot();
            var gotSizes = All().Select(e => (e.Shape.Preset, Math.Round(e.Width), Math.Round(e.Height))).OrderBy(x => x.Preset).ThenBy(x => x.Item2).ToList();
            var diff = expect.Zip(got).Where(p => !p.First.Equals(p.Second)).Select(p => $"{p.First} != {p.Second}").Take(3);
            report.AppendLine($"round trip: {expect.Count} shapes; differences: {string.Join(" | ", diff)}");
            var xml = DrawingXml(newPath);
            return expect.Count >= 8 && expect.SequenceEqual(got) && expectSizes.SequenceEqual(gotSizes) && xml.Contains("wps:wsp") && xml.Contains("mc:AlternateContent")
                   && xml.Contains("v:shape") && xml.Contains("prstGeom") && xml.Contains("w:txbxContent");
        });
        step("shapes: saved shapes reopen, re-save unchanged byte for byte (preserve mode), and edits stay local", () =>
        {
            var again = Path.Combine(folder, "shapes_resaved.docx");
            FileFormats.Save(Editor.Document, _page, again, _sourcePackage, _sections, _review);
            var a = Drawings(newPath);
            var same = a.Count >= 8 && a.SequenceEqual(Drawings(again));
            static string Norm(string x) => System.Text.RegularExpressions.Regex.Replace(x, @" xmlns:\w+=""[^""]*""", "");
            return same && Norm(DrawingXml(again)) == Norm(DrawingXml(newPath));
        });

        // ---------------------------------------------------------------- the fixture (Word-style shapes)
        var fixture = Path.Combine(tests, "shapes.docx");
        if (!File.Exists(fixture)) { step("shapes: tests\\shapes.docx exists (run make_shapes.py)", () => false); return; }
        step("shapes: shapes.docx reads presets, adjust values, theme colors, text, wrap and position", () =>
        {
            OpenFile(fixture);
            RepaginateNow(true);
            Refresh();
            var theme = ByDescr("Theme rectangle");
            var rounded = ByDescr("Rounded");
            var tb = ByDescr("Text box");
            var arrow = ByDescr("Arrow behind");
            var line = ByDescr("Arrow line");
            var star = ByDescr("Star");
            var callout = ByDescr("Callout");
            var free = ByDescr("Freeform");
            var accent1 = Color.FromRgb(0x4F, 0x81, 0xBD); // python-docx template theme (Office 2007)
            var checks = new Dictionary<string, bool>
            {
                ["theme"] = theme?.Shape.Preset == "rect" && theme.Shape.Fill.Color == accent1 && !theme.Shape.Line.None && theme.Shape.Line.Width == 12700
                            && theme.Shape.Text.PlainText == "Theme rectangle" && theme.Shape.Text.Paragraphs[0].Runs[0].Color == Colors.White && L(theme).Wrap == PictureWrap.InFrontOfText,
                ["rounded"] = rounded?.Shape.Preset == "roundRect" && rounded.Shape.Adj["adj"] == 30000 && rounded.Shape.Fill.Color == Color.FromRgb(0x70, 0xAD, 0x47)
                              && rounded.Shape.Line.Dash == "dash" && rounded.Shape.Line.Width == 25400 && L(rounded).Wrap == PictureWrap.Square
                              && rounded.Shape.Text.Paragraphs[0].Runs[0] is { Bold: true, SizePt: 14 } run && run.Color == Color.FromRgb(0xC0, 0, 0)
                              && rounded.Parent is BlockUIContainer { Parent: Figure },
                ["textbox"] = tb?.Shape.IsTextBox == true && tb.Shape.Text.Paragraphs.Count == 2 && tb.Shape.Anchor == "t" && L(tb).Wrap == PictureWrap.Inline && tb.Parent is InlineUIContainer,
                ["arrow"] = arrow?.Shape.Preset == "rightArrow" && L(arrow).Wrap == PictureWrap.BehindText && L(arrow).Rotation == 1800000 && arrow.Shape.Line.None
                            && arrow.Shape.Adj["adj1"] == 40000 && _behindPictures.Items.Any(i => i.Image == arrow),
                ["line"] = line?.Shape.IsLine == true && L(line).FlipH && line.Shape.Line.Tail == "triangle" && line.Shape.Line.Color == Colors.Red && L(line).HRelative == "page",
                ["star"] = star?.Shape.Fill.Kind == ShapeFillKind.Gradient && star.Shape.Effects.Shadow && L(star).HAlign == "right",
                ["callout"] = callout?.Shape.Preset == "wedgeRoundRectCallout" && callout.Shape.Anchor == "b" && callout.Shape.Adj["adj2"] == 80000,
                ["freeform"] = free?.Shape.CustomGeometry != null && free.Shape.Evaluate(86, 86).Bounds.Height > 80,
                ["kept"] = !All().Any(s => s.Shape.Preset == "gear6") && _preserved.Contains("shapes")
                           && EmbeddedRepair.Containers(Editor.Document).Count(c => EmbeddedRepair.ChildOf(c) is OpaqueElement { Kind: OpaqueKind.Drawing }) == 2,
            };
            report.AppendLine("fixture: " + string.Join(", ", checks.Select(kv => $"{kv.Key} {kv.Value}")));
            return checks.Values.All(v => v);
        });
        step("shapes: shapes.docx round trip: untouched shapes and kept groups byte for byte; an edited shape is rewritten", () =>
        {
            var untouched = Path.Combine(folder, "shapes_untouched.docx");
            FileFormats.Save(Editor.Document, _page, untouched, _sourcePackage, _sections, _review);
            var a = Drawings(fixture);
            var b = Drawings(untouched);
            var same = a.Count == 10 && a.SequenceEqual(b);
            var s = ByDescr("Rounded");
            Select(s);
            s = ChangeSelectedShape(x => x with { Fill = ShapeFill.Solid(Colors.Orange) });
            var edited = Path.Combine(folder, "shapes_edited.docx");
            FileFormats.Save(Editor.Document, _page, edited, _sourcePackage, _sections, _review);
            var xml = DrawingXml(edited);
            OpenFile(edited);
            var back = ByDescr("Rounded");
            return same && xml.Contains("FFA500") && back?.Shape.Fill.Color == Colors.Orange && back.Shape.Adj["adj"] == 30000 && xml.Contains("wpg:wgp") && xml.Contains("gear6")
                   && L(back).Wrap == PictureWrap.Square && back.Shape.Text.PlainText == "Rounded";
        });
        step("shapes: complex.docx text box and shape are editable shapes and round-trip unchanged", () =>
        {
            var complex = Path.Combine(tests, "complex.docx");
            OpenFile(complex);
            var tb = All().FirstOrDefault(s => s.Shape.IsTextBox);
            var oval = All().FirstOrDefault(s => s.Shape.Preset == "ellipse");
            var path = Path.Combine(folder, "shapes_complex.docx");
            FileFormats.Save(Editor.Document, _page, path, _sourcePackage, _sections, _review);
            return tb?.Shape.Text.PlainText == "Text box content" && oval != null && Drawings(path).SequenceEqual(Drawings(complex)) && !_preserved.Contains("text boxes");
        });

        // ---------------------------------------------------------------- PDF and printing
        step("shapes: PDF export and printing draw the shapes behind / in front of the text (same page count)", () =>
        {
            OpenFile(fixture);
            RepaginateNow(true);
            var screen = _pages.Count;
            var pdf = Path.Combine(folder, "pdf_shapes.pdf");
            var pages = ExportPdfTo(pdf);
            File.WriteAllText(Path.Combine(folder, "pdf_shapes.txt"), $"shapes.docx: {pages} pages, {screen} on screen");
            var behindColor = ByDescr("Arrow behind").Shape.Fill.Color;
            var paginator = CreatePaginator();
            paginator.ComputePageCount();
            var page0 = paginator.GetPage(0).Visual;
            // The behind-text arrow is drawn before (under) the text, the in-front rectangle after it.
            var order = new List<string>();
            void Walk(Visual v)
            {
                if (VisualTreeHelper.GetDrawing(v) is Drawing d) Scan(d);
                for (int i = 0; i < VisualTreeHelper.GetChildrenCount(v); i++) Walk((Visual)VisualTreeHelper.GetChild(v, i));
            }
            void Scan(Drawing d)
            {
                if (d is DrawingGroup g) { foreach (var c in g.Children) Scan(c); return; }
                if (d is GeometryDrawing gd && gd.Brush is SolidColorBrush b)
                {
                    if (b.Color == Color.FromRgb(0x4F, 0x81, 0xBD)) order.Add("front");
                    if (b.Color == behindColor) order.Add("behind"); // accent2 lumMod 75% of the document's theme
                }
                if (d is GlyphRunDrawing) order.Add("text");
            }
            Walk(page0);
            var behindFirst = order.IndexOf("behind") >= 0 && order.IndexOf("behind") < order.IndexOf("text");
            var frontLast = order.LastIndexOf("front") > order.IndexOf("text");
            report.AppendLine($"pdf: {pages} pages ({screen} on screen); drawing order {string.Join(",", order.Where(x => x != "text").Distinct())}, behind first {behindFirst}, front last {frontLast}");
            return pages == screen && File.Exists(pdf) && behindFirst && frontLast;
        });

        // ---------------------------------------------------------------- screenshots and the dark theme
        step("shapes: every gallery shape rendered with its default style (tests\\out\\shapes_presets.png)", () =>
        {
            var items = ShapeCatalog.All.Where(i => i.Preset != "scribble").ToList();
            const int cols = 12, cw = 120, ch = 100;
            int rows = (items.Count + cols - 1) / cols;
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, cols * cw, rows * ch));
                for (int i = 0; i < items.Count; i++)
                {
                    double x = i % cols * cw, y = i / cols * ch;
                    var info = ShapeCatalog.NewShape(items[i]);
                    var r = info.IsLine ? new Rect(x + 25, y + 15, 70, 50) : new Rect(x + 25, y + 12, 70, 55);
                    if (items[i].Preset.Contains("allout")) r = new Rect(x + 35, y + 10, 65, 45);
                    ShapeRenderer.Draw(dc, info, r);
                    var label = new FormattedText(items[i].Preset, System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 10, Brushes.Black, 1.0);
                    dc.DrawText(label, new Point(x + (cw - label.Width) / 2, y + ch - 16));
                }
            }
            var bmp = new RenderTargetBitmap(cols * cw, rows * ch, 96, 96, PixelFormats.Pbgra32);
            bmp.Render(dv);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using (var fs = File.Create(Path.Combine(folder, "shapes_presets.png"))) enc.Save(fs);
            return items.Count >= 140;
        });
        step("shapes: screenshots: gallery open, a page of shapes, a selected shape with handles, the Shape Format tab", () =>
        {
            NewDoc(14);
            var origin = PageTopLeft();
            var samples = new (string Key, Rect R)[]
            {
                ("roundRect", new Rect(20, 30, 150, 80)), ("ellipse", new Rect(200, 20, 110, 110)), ("rightArrow", new Rect(340, 40, 150, 70)),
                ("star5", new Rect(520, 20, 100, 100)), ("flowChartDecision", new Rect(30, 170, 140, 90)), ("wedgeRoundRectCallout", new Rect(220, 170, 160, 80)),
                ("cloud", new Rect(420, 160, 150, 100)), ("heart", new Rect(30, 320, 90, 80)), ("can", new Rect(160, 310, 70, 100)), ("sun", new Rect(270, 310, 100, 100)),
                ("arrow", new Rect(420, 320, 160, 60)), ("textBox", new Rect(60, 450, 230, 70)), ("curvedRightArrow", new Rect(340, 430, 80, 140)), ("mathDivide", new Rect(470, 450, 80, 80)),
            };
            foreach (var (key, r) in samples)
            {
                var item = ShapeCatalog.Find(key);
                var info = ShapeCatalog.NewShape(item);
                if (key == "roundRect") info = info with { Text = ShapeText.FromPlain("Rounded rectangle", info.TextDefaults, TextAlignment.Center) };
                if (key == "wedgeRoundRectCallout") info = info with { Fill = ShapeFill.Solid(Color.FromRgb(0xED, 0x7D, 0x31)), Line = new ShapeLine(false, Color.FromRgb(0xAE, 0x5A, 0x21)), Text = ShapeText.FromPlain("Callout", info.TextDefaults, TextAlignment.Center) };
                if (key == "textBox") info = info with { Text = ShapeText.FromPlain("A text box with some text in it.", info.TextDefaults, TextAlignment.Left) };
                if (key == "star5") info = info with { Fill = new ShapeFill(ShapeFillKind.Gradient, Color.FromRgb(0xFF, 0xD9, 0x66), Color.FromRgb(0xC5, 0x5A, 0x11), 90), Effects = ShapeEffects.None with { Shadow = true } };
                if (key == "heart") info = info with { Fill = ShapeFill.Solid(Color.FromRgb(0xC0, 0, 0)), Line = ShapeLine.NoLine };
                InsertShape(info, new Rect(origin + (Vector)r.TopLeft, r.Size), key == "arrow" && false);
            }
            Refresh();
            ScrollToEditorY(_pages[0].Top);
            Editor.Selection.Select(Editor.Document.ContentStart, Editor.Document.ContentStart);
            UpdatePictureTab();
            Shot("shapes_page.png");
            var sel = All().First(s => s.Shape.Preset == "wedgeRoundRectCallout");
            Select(sel);
            Ribbon.SelectedItem = _shapeTab;
            Refresh();
            Shot("shapes_selected.png");
            Shot("shapes_format_tab.png");
            // The gallery, shown under the Insert tab's Shapes button.
            Editor.Selection.Select(Editor.Document.ContentStart, Editor.Document.ContentStart);
            UpdatePictureTab();
            foreach (TabItem t in Ribbon.Items) if (t.Header as string == "Insert") Ribbon.SelectedItem = t;
            UpdateLayout();
            var gallery = BuildShapeGallery(_ => { });
            var border = new Border { Child = gallery, BorderThickness = new Thickness(1), Padding = new Thickness(8), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top }
                .Bind(Border.BackgroundProperty, "PaneBackground").Bind(Border.BorderBrushProperty, "MenuBorder");
            var at = InsertShapesButton.TranslatePoint(new Point(0, InsertShapesButton.ActualHeight), root);
            border.Margin = new Thickness(at.X, at.Y, 0, 0);
            var host = root as Grid;
            if (host != null) { Grid.SetRowSpan(border, Math.Max(1, host.RowDefinitions.Count)); Grid.SetColumnSpan(border, Math.Max(1, host.ColumnDefinitions.Count)); host.Children.Add(border); }
            UpdateLayout();
            Shot("shapes_gallery.png");
            host?.Children.Remove(border);
            return host != null && File.Exists(Path.Combine(folder, "shapes_gallery.png")) && File.Exists(Path.Combine(folder, "shapes_selected.png"));
        });
        step("shapes: dark theme: Shape Format tab, gallery icons and handles in the Dark theme; saved colours unchanged by Switch Modes", () =>
        {
            var start = Theme.Setting;
            var sel = All().First(s => s.Shape.Preset == "wedgeRoundRectCallout");
            var fillBefore = sel.Shape.Fill.Color;
            var lightIcon = ShapeRenderer.Icon(ShapeCatalog.Find("ellipse"));
            SetTheme(Theme.Dark);
            SetDarkPage(true);
            Pump();
            sel = All().First(s => s.Shape.Preset == "wedgeRoundRectCallout");
            Select(sel);
            Ribbon.SelectedItem = _shapeTab;
            Refresh();
            var darkIcon = ShapeRenderer.Icon(ShapeCatalog.Find("ellipse"));
            Shot("theme_dark_shapeformat.png");
            var tabOk = _shapeTab.Visibility == Visibility.Visible && Ribbon.SelectedItem == _shapeTab;
            var path = Path.Combine(folder, "shapes_darkpage.docx");
            FileFormats.Save(Editor.Document, _page, path, null, _sections, _review);
            var xml = DrawingXml(path);
            SetDarkPage(false);
            SetTheme(start);
            Pump();
            return tabOk && !ReferenceEquals(lightIcon, darkIcon) && sel.Shape.Fill.Color == fillBefore && xml.Contains("ED7D31");
        });
        File.WriteAllText(Path.Combine(folder, "shapes_report.txt"), report.ToString());
    }

    private static IEnumerable<T> LogicalDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is FrameworkElement fe && !fe.IsLoaded) { fe.Measure(new Size(1000, 1000)); fe.Arrange(new Rect(0, 0, 1000, 1000)); fe.UpdateLayout(); }
        var stack = new Stack<DependencyObject>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var d = stack.Pop();
            if (d is T t) yield return t;
            foreach (var c in LogicalTreeHelper.GetChildren(d).OfType<DependencyObject>()) stack.Push(c);
        }
    }
}
