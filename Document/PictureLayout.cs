using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace OpenPage.Document;

/*
 * Picture layout (Word's Layout Options / Picture Format › Arrange). Model, OOXML meaning and how it is displayed.
 *
 * Model: an immutable PictureLayoutInfo on the picture's Image (attached property Layout; null = in line, not rotated),
 * holding the DrawingML values of wp:inline / wp:anchor in their file units (EMU, 60000ths of a degree), so values the
 * user didn't touch are written back exactly:
 *  - wrap: wp:wrapSquare / wrapTight / wrapThrough / wrapTopAndBottom / wrapNone (+ behindDoc = Behind / In Front of Text)
 *    and wrapText (bothSides / left / right / largest);
 *  - z-order: relativeHeight (higher = in front), positionH / positionV: relativeFrom + posOffset or align;
 *  - distT/B/L/R, layoutInCell, allowOverlap, locked; a:xfrm rot / flipH / flipV; wp:docPr descr (alt text) and title.
 * OriginalLayout holds the values read from the file; DocxWriterPictures.cs rewrites only what differs from it (an
 * untouched picture keeps its original run byte for byte).
 *
 * Display (the editor is a single WPF flow, which has no anchored objects, see MainWindow.PictureLayout.cs):
 *  - In Line with Text: the usual InlineUIContainer.
 *  - Square / Tight / Through / Top and Bottom: the Image goes into a Figure (BlockUIContainer inside) at the anchor;
 *    WPF wraps the text around it (Figure anchored left / center / right of the column, from the picture's horizontal
 *    position; Top and Bottom = no text beside it). RichTextBox ignores Figure offsets, so the picture starts at the
 *    anchor line (vertical offsets are kept in the file but not shown).
 *  - Behind Text / In Front of Text: the picture leaves the text flow. Its InlineUIContainer stays at the anchor as a
 *    zero-size, invisible element (negative margins, Opacity 0), and FloatingPictureLayer draws the picture behind the
 *    text (above the white page) or in front of everything, at its page / margin / paragraph relative position, in
 *    relativeHeight order. Printing and PDF draw the same pictures (FloatingPicturePaginator).
 * Every layout change replaces the picture's container with a new one holding a copy of the Image with the new values
 * (one undo step); undo brings the old container back and EmbeddedRepair restores the old Image (with its old layout).
 */

public enum PictureWrap { Inline, Square, Tight, Through, TopAndBottom, BehindText, InFrontOfText }

/// <summary>Layout of one picture, in DrawingML units (see the comment above).</summary>
public sealed record PictureLayoutInfo
{
    public PictureWrap Wrap { get; init; } = PictureWrap.Inline;
    public string WrapText { get; init; } = "bothSides";
    public string HRelative { get; init; } = "column";
    public string HAlign { get; init; }          // left / center / right / inside / outside; null = HOffset
    public long HOffset { get; init; }           // EMU
    public string VRelative { get; init; } = "paragraph";
    public string VAlign { get; init; }          // top / center / bottom / inside / outside; null = VOffset
    public long VOffset { get; init; }           // EMU
    public uint RelativeHeight { get; init; } = 251659264;
    public long DistT { get; init; }
    public long DistB { get; init; }
    public long DistL { get; init; } = 114300;
    public long DistR { get; init; } = 114300;
    public bool LayoutInCell { get; init; } = true;
    public bool AllowOverlap { get; init; } = true;
    public bool Locked { get; init; }
    public int Rotation { get; init; }           // 60000ths of a degree, clockwise
    public bool FlipH { get; init; }
    public bool FlipV { get; init; }
    public string Descr { get; init; }
    public string Title { get; init; }

    public static readonly PictureLayoutInfo Default = new();

    public bool IsFloating => Wrap != PictureWrap.Inline;
    public bool IsOverlay => Wrap is PictureWrap.BehindText or PictureWrap.InFrontOfText;
    public bool WrapsText => Wrap is PictureWrap.Square or PictureWrap.Tight or PictureWrap.Through or PictureWrap.TopAndBottom;
    public double RotationDegrees => Rotation / 60000.0;

    /// <summary>"Move object with text": the vertical position follows the anchor paragraph.</summary>
    public bool MovesWithText => VRelative is "paragraph" or "line";
}

public static class PictureLayouts
{
    public static readonly DependencyProperty LayoutProperty =
        DependencyProperty.RegisterAttached("PictureLayout", typeof(PictureLayoutInfo), typeof(PictureLayouts), new PropertyMetadata(null));

    public static readonly DependencyProperty OriginalLayoutProperty =
        DependencyProperty.RegisterAttached("OriginalPictureLayout", typeof(PictureLayoutInfo), typeof(PictureLayouts), new PropertyMetadata(null));

    /// <summary>Display only: where the page view last drew a behind/in-front picture, relative to its page (print uses it).</summary>
    public static readonly DependencyProperty PageRectProperty =
        DependencyProperty.RegisterAttached("PicturePageRect", typeof(Rect), typeof(PictureLayouts), new PropertyMetadata(Rect.Empty));

    public static PictureLayoutInfo GetLayout(DependencyObject img) => img?.GetValue(LayoutProperty) as PictureLayoutInfo;
    public static void SetLayout(DependencyObject img, PictureLayoutInfo value) => img.SetValue(LayoutProperty, value);
    public static PictureLayoutInfo GetOriginalLayout(DependencyObject img) => img?.GetValue(OriginalLayoutProperty) as PictureLayoutInfo;
    public static void SetOriginalLayout(DependencyObject img, PictureLayoutInfo value) => img.SetValue(OriginalLayoutProperty, value);
    public static Rect GetPageRect(DependencyObject img) => (Rect)img.GetValue(PageRectProperty);
    public static void SetPageRect(DependencyObject img, Rect value) => img.SetValue(PageRectProperty, value);

    /// <summary>The picture's layout, or the default (in line).</summary>
    public static PictureLayoutInfo LayoutOf(Image img) => GetLayout(img) ?? PictureLayoutInfo.Default;

    public static bool IsOverlay(Image img) => GetLayout(img)?.IsOverlay == true;

    /// <summary>The picture of a Figure made by BuildContainer (null for any other anchored block).</summary>
    public static Image ImageOf(AnchoredBlock block) =>
        block is Figure f && f.Blocks.Count == 1 && f.Blocks.FirstBlock is BlockUIContainer { Child: Image img } ? img : null;

    /// <summary>The text element holding a picture: its Figure, or its InlineUIContainer / BlockUIContainer.</summary>
    public static TextElement ContainerOf(Image img)
    {
        if (img?.Parent is BlockUIContainer bui && bui.Parent is Figure fig) return fig;
        return img?.Parent as TextElement;
    }

    /// <summary>Figures can't be placed inside hyperlinks (WPF): such pictures stay in line on screen.</summary>
    public static bool CanFigureAt(TextElement container)
    {
        for (var p = container?.Parent; p != null; p = (p as FrameworkContentElement)?.Parent)
        {
            if (p is Hyperlink or AnchoredBlock) return false;
            if (p is Paragraph) return true;
        }
        return false;
    }

    /// <summary>Sets the Image properties that display a layout (margins, visibility, rotation).</summary>
    public static void ApplyDisplay(Image img)
    {
        var layout = GetLayout(img);
        if (layout?.IsOverlay == true)
        {
            double w = double.IsNaN(img.Width) ? 0 : img.Width, h = double.IsNaN(img.Height) ? 0 : img.Height;
            img.Margin = new Thickness(0, 0, -w, -h); // takes no room in the line
            img.Opacity = 0;                          // FloatingPictureLayer draws it
            img.IsHitTestVisible = false;
        }
        else
        {
            img.ClearValue(UIElement.OpacityProperty);
            img.ClearValue(UIElement.IsHitTestVisibleProperty);
            if (layout != null && layout.Rotation % 10800000 != 0)
            {
                // Like Word, a rotated picture takes the room of its rotated bounding box in the text.
                double w = double.IsNaN(img.Width) ? 0 : img.Width, h = double.IsNaN(img.Height) ? 0 : img.Height;
                var (bw, bh) = BoundingBox(w, h, layout.RotationDegrees);
                double dx = (bw - w) / 2, dy = (bh - h) / 2;
                img.Margin = new Thickness(dx, dy, dx, dy);
            }
            else img.ClearValue(FrameworkElement.MarginProperty);
        }
        if (TransformFor(layout) is Transform t)
        {
            img.RenderTransform = t;
            img.RenderTransformOrigin = new Point(0.5, 0.5);
        }
        else
        {
            img.ClearValue(UIElement.RenderTransformProperty);
            img.ClearValue(UIElement.RenderTransformOriginProperty);
        }
    }

    /// <summary>The bounding box of a w × h picture turned by an angle (degrees).</summary>
    public static (double W, double H) BoundingBox(double w, double h, double degrees)
    {
        var a = degrees * Math.PI / 180;
        double c = Math.Abs(Math.Cos(a)), s = Math.Abs(Math.Sin(a));
        return (w * c + h * s, w * s + h * c);
    }

    /// <summary>The size, scaled down when needed (proportions kept) so the turned picture is at most maxWidth wide.</summary>
    public static (double W, double H) FitWidth(double w, double h, double degrees, double maxWidth)
    {
        var box = BoundingBox(w, h, degrees).W;
        if (box <= maxWidth + 0.001) return (w, h);
        var k = maxWidth / box;
        return (w * k, h * k);
    }

    /// <summary>True when a point is on the picture as drawn (its rectangle turned with it).</summary>
    public static bool Contains(PictureLayoutInfo layout, Rect rect, Point p)
    {
        if (layout is not { Rotation: not 0 }) return rect.Contains(p);
        var back = new RotateTransform(-layout.RotationDegrees, rect.X + rect.Width / 2, rect.Y + rect.Height / 2);
        return rect.Contains(back.Transform(p));
    }

    /// <summary>Rotation and flips around the picture's center (null when none). Applied with origin (0.5, 0.5).</summary>
    public static Transform TransformFor(PictureLayoutInfo layout)
    {
        if (layout == null || layout.Rotation == 0 && !layout.FlipH && !layout.FlipV) return null;
        var g = new TransformGroup();
        if (layout.FlipH || layout.FlipV) g.Children.Add(new ScaleTransform(layout.FlipH ? -1 : 1, layout.FlipV ? -1 : 1));
        if (layout.Rotation != 0) g.Children.Add(new RotateTransform(layout.RotationDegrees));
        g.Freeze();
        return g;
    }

    /// <summary>The same transform around the center of a rectangle (for drawing a copy of the picture).</summary>
    public static Transform TransformAround(PictureLayoutInfo layout, Rect r)
    {
        if (layout == null || layout.Rotation == 0 && !layout.FlipH && !layout.FlipV) return null;
        var g = new TransformGroup();
        double cx = r.X + r.Width / 2, cy = r.Y + r.Height / 2;
        if (layout.FlipH || layout.FlipV) g.Children.Add(new ScaleTransform(layout.FlipH ? -1 : 1, layout.FlipV ? -1 : 1, cx, cy));
        if (layout.Rotation != 0) g.Children.Add(new RotateTransform(layout.RotationDegrees, cx, cy));
        g.Freeze();
        return g;
    }

    /// <summary>The container that displays a picture with its layout (the Image must have no parent).</summary>
    public static Inline BuildContainer(Image img, PageSetup page, bool figureAllowed = true)
    {
        ApplyDisplay(img);
        var layout = GetLayout(img);
        if (layout?.WrapsText == true && figureAllowed) return BuildFigure(img, layout, page);
        return new InlineUIContainer(img) { BaselineAlignment = BaselineAlignment.Bottom };
    }

    private static Figure BuildFigure(Image img, PictureLayoutInfo layout, PageSetup page)
    {
        double w = (double.IsNaN(img.Width) ? img.ActualWidth : img.Width) + img.Margin.Left + img.Margin.Right;
        var anchor = HorizontalAnchor(layout, w, page);
        double l = Units.EmuToPx(layout.DistL), r = Units.EmuToPx(layout.DistR), t = Units.EmuToPx(layout.DistT), b = Units.EmuToPx(layout.DistB);
        if (layout.Wrap == PictureWrap.TopAndBottom) l = r = 0;
        else if (anchor == FigureHorizontalAnchor.ContentLeft) l = 0;
        else if (anchor == FigureHorizontalAnchor.ContentRight) r = 0;
        var bui = new BlockUIContainer(img) { Margin = new Thickness(0), Padding = new Thickness(0) };
        return new Figure(bui)
        {
            HorizontalAnchor = anchor,
            VerticalAnchor = FigureVerticalAnchor.ParagraphTop,
            WrapDirection = layout.Wrap == PictureWrap.TopAndBottom ? WrapDirection.None : layout.WrapText switch
            {
                "left" => WrapDirection.Left,
                "right" => WrapDirection.Right,
                _ => WrapDirection.Both,
            },
            Width = new FigureLength(Math.Max(1, w + l + r)),
            Padding = new Thickness(l, t, r, b),
            Margin = new Thickness(0),
            CanDelayPlacement = false,
        };
    }

    /// <summary>Keeps a Figure's width in step with its picture (after resizing).</summary>
    public static bool SyncFigure(Figure fig)
    {
        if (ImageOf(fig) is not Image img) return false;
        if ((GetLayout(img)?.Rotation ?? 0) % 10800000 != 0) ApplyDisplay(img); // rotated: the bounding box follows the size
        double w = (double.IsNaN(img.Width) ? img.ActualWidth : img.Width) + img.Margin.Left + img.Margin.Right;
        var target = Math.Max(1, w + fig.Padding.Left + fig.Padding.Right);
        if (Math.Abs(fig.Width.Value - target) < 0.5) return false;
        fig.Width = new FigureLength(target);
        return true;
    }

    /// <summary>Column side a wrapped picture sits on: from its alignment, else from where its offset puts it.</summary>
    public static FigureHorizontalAnchor HorizontalAnchor(PictureLayoutInfo layout, double width, PageSetup page)
    {
        var cw = page?.ContentWidth ?? 624;
        var left = page?.Margins.Left ?? 96;
        if (layout.HAlign != null)
            return layout.HAlign switch
            {
                "center" => FigureHorizontalAnchor.ContentCenter,
                "right" or "outside" => FigureHorizontalAnchor.ContentRight,
                _ => FigureHorizontalAnchor.ContentLeft,
            };
        var x = Units.EmuToPx(layout.HOffset);
        double xc = layout.HRelative switch
        {
            "page" or "leftMargin" or "insideMargin" => x - left,
            "rightMargin" or "outsideMargin" => cw + x,
            _ => x,
        };
        var center = xc + width / 2;
        if (center < cw / 3) return FigureHorizontalAnchor.ContentLeft;
        if (center > cw * 2 / 3) return FigureHorizontalAnchor.ContentRight;
        return FigureHorizontalAnchor.ContentCenter;
    }

    /// <summary>
    /// Shows the pictures of a document that is about to be displayed with their layouts: wrapped pictures move into
    /// Figures, behind/in-front pictures collapse to their anchor. Call before the document is attached to an editor.
    /// </summary>
    public static int PrepareDocument(FlowDocument doc, PageSetup page)
    {
        int n = 0;
        foreach (var c in EmbeddedRepair.Containers(doc))
        {
            if (c is not InlineUIContainer iui || iui.Child is not Image img || GetLayout(img) is not PictureLayoutInfo layout) continue;
            if (!layout.IsFloating && layout.Rotation == 0 && !layout.FlipH && !layout.FlipV) continue;
            if (layout.WrapsText && CanFigureAt(iui) && iui.Parent is Paragraph or Span)
            {
                var siblings = iui.SiblingInlines;
                iui.Child = null;
                var fig = BuildContainer(img, page);
                if (iui.Parent is Paragraph para && layout.VRelative != "line" && para.Inlines.FirstInline != iui)
                {
                    // WPF places a Figure at the line after its anchor; Word draws a paragraph-relative picture from the
                    // paragraph's top: show (and keep) it at the start of its paragraph (same anchor paragraph in Word).
                    siblings.Remove(iui);
                    para.Inlines.InsertBefore(para.Inlines.FirstInline, fig);
                }
                else
                {
                    siblings.InsertBefore(iui, fig);
                    siblings.Remove(iui);
                }
            }
            else ApplyDisplay(img);
            n++;
        }
        return n;
    }

    /// <summary>Every picture with a layout in a document (in line ones included), in document order.</summary>
    public static List<Image> Pictures(FlowDocument doc) =>
        EmbeddedRepair.Containers(doc).Select(EmbeddedRepair.ChildOf).OfType<Image>().ToList();

    // ---- Presets (Word's menus) ----

    public static PictureLayoutInfo WithWrap(PictureLayoutInfo l, PictureWrap wrap, IEnumerable<PictureLayoutInfo> others)
    {
        l ??= PictureLayoutInfo.Default;
        if (l.Wrap == wrap) return l;
        var next = l with { Wrap = wrap };
        if (!l.IsFloating && wrap != PictureWrap.Inline)
        {
            // From in line: Word keeps the picture where it was (column / paragraph relative) and puts it on top.
            var max = others.Where(o => o != null && o.IsFloating).Select(o => o.RelativeHeight).DefaultIfEmpty(251659263u).Max();
            next = next with { RelativeHeight = max + 1, DistL = l.DistL == 0 ? 114300 : l.DistL, DistR = l.DistR == 0 ? 114300 : l.DistR };
        }
        if (wrap == PictureWrap.Inline) next = next with { DistL = 0, DistR = 0, DistT = 0, DistB = 0 };
        return next;
    }

    /// <summary>Z-order commands among the floating pictures of the same layer (behind / in front of the text).</summary>
    public static PictureLayoutInfo Reorder(PictureLayoutInfo l, string command, IList<PictureLayoutInfo> others)
    {
        bool behind(PictureLayoutInfo x) => x.Wrap == PictureWrap.BehindText;
        var layer = others.Where(o => o != null && o.IsFloating && behind(o) == behind(l)).Select(o => o.RelativeHeight).OrderBy(v => v).ToList();
        uint rh = l.RelativeHeight;
        switch (command)
        {
            case "front":
                if (layer.Count > 0 && layer[^1] >= rh) rh = layer[^1] + 1;
                break;
            case "back":
                if (layer.Count > 0 && layer[0] <= rh) rh = Math.Max(1, layer[0] - 1);
                break;
            case "forward":
            {
                var above = layer.Where(v => v >= rh).ToList();
                if (above.Count == 0) break;
                var next = above.Skip(1).FirstOrDefault(v => v > above[0]);
                rh = next > above[0] + 1 ? above[0] + (next - above[0]) / 2 : above[0] + 1;
                break;
            }
            case "backward":
            {
                var below = layer.Where(v => v <= rh).OrderByDescending(v => v).ToList();
                if (below.Count == 0) break;
                var prev = below.Skip(1).FirstOrDefault(v => v < below[0]);
                rh = prev > 0 && below[0] - prev > 1 ? prev + (below[0] - prev) / 2 : Math.Max(1, below[0] - 1);
                break;
            }
        }
        return l with { RelativeHeight = rh };
    }

    /// <summary>Position ▾ presets: square wrap, aligned to the margin (row: top/center/bottom, col: left/center/right).</summary>
    public static PictureLayoutInfo AtPosition(PictureLayoutInfo l, int row, int col, IEnumerable<PictureLayoutInfo> others)
    {
        l ??= PictureLayoutInfo.Default;
        var next = l.WrapsText || l.IsOverlay ? l : WithWrap(l, PictureWrap.Square, others);
        return next with
        {
            HRelative = "margin", HAlign = col switch { 0 => "left", 1 => "center", _ => "right" }, HOffset = 0,
            VRelative = "margin", VAlign = row switch { 0 => "top", 1 => "center", _ => "bottom" }, VOffset = 0,
        };
    }
}
