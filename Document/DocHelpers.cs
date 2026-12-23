using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace OpenPage.Document;

/// <summary>Original bytes of an embedded picture, kept on Image.Tag so saving doesn't re-encode it.</summary>
/// <remarks>
/// WPF's undo writes every removed Image out with XamlWriter, its Tag included, and never reads it back (EmbeddedRepair
/// restores the picture). The bytes are hidden from it: one XAML element per byte took about 5 s per MB for each resize,
/// deletion or undo.
/// </remarks>
/// <param name="OriginalRunXml">For pictures read from a .docx: the complete original w:r (see Ooxml.cs).</param>
/// <param name="OriginalWidth">Display width when read, to detect resizing (px).</param>
/// <param name="OriginalHeight">Display height when read (px).</param>
public record ImageData(
    [property: DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] byte[] Bytes,
    string ContentType,
    [property: DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] string OriginalRunXml = null,
    double OriginalWidth = 0, double OriginalHeight = 0);

public static class DocHelpers
{
    public static readonly Brush PageBreakBrush = new SolidColorBrush(Color.FromRgb(0xB0, 0xB0, 0xB0));

    public static FlowDocument CreateDocument()
    {
        var doc = new FlowDocument
        {
            FontFamily = new FontFamily(DocStyles.DefaultFont),
            FontSize = Units.PtToPx(DocStyles.DefaultSizePt),
            Foreground = Brushes.Black,
            PagePadding = new Thickness(0),
            TextAlignment = TextAlignment.Left,
        };
        doc.Resources.Add(typeof(Paragraph), new Style(typeof(Paragraph))
        {
            Setters = { new Setter(Block.MarginProperty, new Thickness(0, 0, 0, Units.PtToPx(DocStyles.Normal.SpaceAfterPt))) }
        });
        doc.Resources.Add(typeof(List), new Style(typeof(List))
        {
            Setters =
            {
                new Setter(Block.MarginProperty, new Thickness(0)),
                new Setter(Block.PaddingProperty, new Thickness(36, 0, 0, 0)),
            }
        });
        doc.Resources.Add(typeof(Table), new Style(typeof(Table))
        {
            Setters =
            {
                new Setter(Table.CellSpacingProperty, 0.0),
                new Setter(Block.MarginProperty, new Thickness(0, 0, 0, Units.PtToPx(8))),
            }
        });
        return doc;
    }

    public static Paragraph EmptyParagraph() => new();

    /// <summary>Flags a paragraph as starting a new page and shows a visual separator line.</summary>
    public static void SetPageBreak(Paragraph p, bool on)
    {
        p.BreakPageBefore = on;
        if (on)
        {
            p.BorderBrush = PageBreakBrush;
            p.BorderThickness = new Thickness(0, 1, 0, 0);
            p.Padding = new Thickness(0, 12, 0, 0);
        }
        else
        {
            p.ClearValue(Block.BorderBrushProperty);
            p.ClearValue(Block.BorderThicknessProperty);
            p.ClearValue(Block.PaddingProperty);
        }
    }

    /// <summary>Decodes a bitmap. One whose header declares more than DocxLimits.MaxImagePixels is decoded smaller (same
    /// aspect, within the limit) instead of allocating gigabytes; the shown size doesn't depend on the pixel size.</summary>
    public static BitmapImage LoadBitmap(byte[] bytes)
    {
        var (w, h) = DeclaredPixelSize(bytes);
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = new MemoryStream(bytes);
        if (w > 0 && h > 0 && (long)w * h > DocxLimits.MaxImagePixels)
        {
            var scale = Math.Sqrt((double)DocxLimits.MaxImagePixels / ((double)w * h));
            if (w >= h) bmp.DecodePixelWidth = Math.Max(1, (int)(w * scale));
            else bmp.DecodePixelHeight = Math.Max(1, (int)(h * scale));
        }
        bmp.EndInit();
        bmp.Freeze();
        if (bmp.DecodePixelWidth == 0 && bmp.DecodePixelHeight == 0) Originals.AddOrUpdate(bmp, bytes);
        return bmp;
    }

    // The file each full-size bitmap was decoded from (the same array as ImageData.Bytes, not a copy).
    private static readonly ConditionalWeakTable<BitmapSource, byte[]> Originals = new();

    /// <summary>The picture file LoadBitmap decoded this bitmap from; null when unknown or when it was decoded smaller.</summary>
    internal static byte[] OriginalBytes(BitmapSource bmp) => bmp != null && Originals.TryGetValue(bmp, out var bytes) ? bytes : null;

    /// <summary>Pixel size from a bitmap's header without decoding it; (0, 0) when unknown.</summary>
    internal static (int Width, int Height) DeclaredPixelSize(byte[] bytes)
    {
        try
        {
            var dec = BitmapDecoder.Create(new MemoryStream(bytes, false), BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
            var f = dec.Frames[0];
            return (f.PixelWidth, f.PixelHeight);
        }
        catch (Exception) { return (0, 0); }
    }

    public static Image CreateImage(byte[] bytes, string contentType, double width, double height)
    {
        var img = new Image
        {
            Source = LoadBitmap(bytes),
            Stretch = Stretch.Fill,
            Width = width,
            Height = height,
            Tag = new ImageData(bytes, contentType),
        };
        return img;
    }

    public static string ContentTypeFromExtension(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".bmp" => "image/bmp",
        ".tif" or ".tiff" => "image/tiff",
        _ => "image/png",
    };

    /// <summary>Returns the bytes of a picture, encoding it as PNG when the original bytes are unknown.</summary>
    public static ImageData GetImageData(Image img)
    {
        if (img.Tag is ImageData d) return d;
        if (img.Source is not BitmapSource src) return null;
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(src));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return new ImageData(ms.ToArray(), "image/png");
    }

    /// <summary>Deep copy of a document (pictures included), for printing and page counting.</summary>
    public static FlowDocument Clone(FlowDocument source)
    {
        var copy = CreateDocument();
        var range = new TextRange(source.ContentStart, source.ContentEnd);
        using var ms = new MemoryStream();
        range.Save(ms, DataFormats.XamlPackage, true);
        ms.Position = 0;
        new TextRange(copy.ContentStart, copy.ContentEnd).Load(ms, DataFormats.XamlPackage);
        copy.FontFamily = source.FontFamily;
        copy.FontSize = source.FontSize;

        // The XAML package format drops page breaks and style tags; copy them across paragraph by paragraph.
        var from = AllParagraphs(source.Blocks).ToList();
        var to = AllParagraphs(copy.Blocks).ToList();
        if (from.Count == to.Count)
        {
            for (int i = 0; i < from.Count; i++)
            {
                to[i].Tag = from[i].Tag;
                if (from[i].BreakPageBefore) to[i].BreakPageBefore = true;
            }
        }
        // The page view's layout padding is display-only: serialization saw the coerced values, so put back the real ones.
        var fromBlocks = PadTargets(source.Blocks).ToList();
        var toBlocks = PadTargets(copy.Blocks).ToList();
        if (fromBlocks.Count == toBlocks.Count)
        {
            for (int i = 0; i < fromBlocks.Count; i++)
            {
                if (!LayoutPadding.IsAdjusted(fromBlocks[i]) || fromBlocks[i].GetType() != toBlocks[i].GetType()) continue;
                CopyLocalValue(fromBlocks[i], toBlocks[i], Block.PaddingProperty);
                CopyLocalValue(fromBlocks[i], toBlocks[i], Block.BorderThicknessProperty);
            }
        }
        return copy;
    }

    private static void CopyLocalValue(DependencyObject from, DependencyObject to, DependencyProperty dp)
    {
        var value = from.ReadLocalValue(dp);
        if (value == DependencyProperty.UnsetValue) to.ClearValue(dp);
        else to.SetValue(dp, value);
    }

    /// <summary>
    /// Sets up a (cloned) document for printing: page size and margins, no on-screen page-break hints, paragraphs kept
    /// whole, and optionally the page view's own page breaks so print and screen paginate the same way.
    /// </summary>
    /// <param name="breaks">Units (index into <see cref="PageUnits"/>) that start a page, with blank pages to insert before them.</param>
    public static FlowDocument PrepareForPaging(FlowDocument doc, PageSetup page, IReadOnlyList<(int Unit, int BlankPagesBefore)> breaks = null)
    {
        doc.PageWidth = page.Width;
        doc.PageHeight = page.Height;
        doc.PagePadding = page.Margins;
        doc.ColumnWidth = double.PositiveInfinity;
        doc.ColumnGap = 0;
        var hint = ((SolidColorBrush)PageBreakBrush).Color;
        foreach (var p in AllParagraphs(doc.Blocks))
        {
            // Page-break and section-break separators are only an on-screen hint.
            var isHint = p.BorderBrush is SolidColorBrush b && b.Color == hint;
            if (p.BreakPageBefore || isHint)
            {
                if (isHint) p.ClearValue(Block.BorderBrushProperty);
                p.ClearValue(Block.BorderThicknessProperty);
                p.ClearValue(Block.PaddingProperty);
            }
            // The page view moves a paragraph that doesn't fit to the next page as a whole; do the same here.
            p.KeepTogether = true;
        }
        if (breaks != null && breaks.Count > 0)
        {
            var units = PageUnits(doc.Blocks).ToList();
            foreach (var (index, blanks) in breaks.Where(b => b.Unit > 0 && b.Unit < units.Count).OrderByDescending(b => b.Unit))
            {
                var target = units[index] switch
                {
                    TableRow row => SplitTableBefore(row),
                    Block block => block,
                    _ => null,
                };
                if (target == null) continue;
                target.BreakPageBefore = true;
                for (int i = 0; i < blanks && target.SiblingBlocks != null; i++)
                    target.SiblingBlocks.InsertBefore(target, new Paragraph { BreakPageBefore = true, Margin = new Thickness(0) });
            }
        }
        return doc;
    }

    /// <summary>Moves a row and the rows after it into a copy of the table placed right after it; returns the table that now starts with the row.</summary>
    private static Block SplitTableBefore(TableRow row)
    {
        if (row.Parent is not TableRowGroup group || group.Parent is not Table table) return null;
        int gi = table.RowGroups.IndexOf(group), ri = group.Rows.IndexOf(row);
        if (gi == 0 && ri == 0) return table;
        if (table.SiblingBlocks == null) return null;
        var copy = new Table();
        CopyLocalValues(table, copy);
        foreach (var col in table.Columns) copy.Columns.Add(new TableColumn { Width = col.Width, Background = col.Background });
        var newGroup = new TableRowGroup();
        CopyLocalValues(group, newGroup);
        copy.RowGroups.Add(newGroup);
        while (group.Rows.Count > ri)
        {
            var r = group.Rows[ri];
            group.Rows.RemoveAt(ri);
            newGroup.Rows.Add(r);
        }
        while (table.RowGroups.Count > gi + 1)
        {
            var g = table.RowGroups[gi + 1];
            table.RowGroups.RemoveAt(gi + 1);
            copy.RowGroups.Add(g);
        }
        if (group.Rows.Count == 0) table.RowGroups.Remove(group);
        table.SiblingBlocks.InsertAfter(table, copy);
        return copy;
    }

    private static void CopyLocalValues(DependencyObject from, DependencyObject to)
    {
        var e = from.GetLocalValueEnumerator();
        while (e.MoveNext())
            if (!e.Current.Property.ReadOnly) to.SetValue(e.Current.Property, e.Current.Value);
    }

    /// <summary>
    /// The pieces the page view places on pages, in document order: paragraphs (also inside lists and sections), block
    /// containers and table rows (a row moves as a whole; content inside cells is not split further).
    /// </summary>
    public static IEnumerable<TextElement> PageUnits(BlockCollection blocks)
    {
        foreach (var b in blocks)
        {
            switch (b)
            {
                case Paragraph or BlockUIContainer:
                    yield return b;
                    break;
                case Section s:
                    foreach (var x in PageUnits(s.Blocks)) yield return x;
                    break;
                case List l:
                    foreach (var li in l.ListItems)
                        foreach (var x in PageUnits(li.Blocks)) yield return x;
                    break;
                case Table t:
                    foreach (var g in t.RowGroups)
                        foreach (var r in g.Rows) yield return r;
                    break;
            }
        }
    }

    /// <summary>Every block that can carry layout padding (paragraphs and block containers anywhere, cells included).</summary>
    public static IEnumerable<Block> PadTargets(BlockCollection blocks)
    {
        foreach (var b in blocks)
        {
            switch (b)
            {
                case Paragraph or BlockUIContainer:
                    yield return b;
                    break;
                case Section s:
                    foreach (var x in PadTargets(s.Blocks)) yield return x;
                    break;
                case List l:
                    foreach (var li in l.ListItems)
                        foreach (var x in PadTargets(li.Blocks)) yield return x;
                    break;
                case Table t:
                    foreach (var g in t.RowGroups)
                        foreach (var r in g.Rows)
                            foreach (var c in r.Cells)
                                foreach (var x in PadTargets(c.Blocks)) yield return x;
                    break;
            }
        }
    }

    /// <summary>Runs anywhere in a document (inside spans and links too), in document order.</summary>
    public static IEnumerable<Run> AllRuns(FlowDocument doc)
    {
        static IEnumerable<Run> In(InlineCollection inlines)
        {
            foreach (var i in inlines)
            {
                if (i is Run r) yield return r;
                else if (i is Span s)
                    foreach (var x in In(s.Inlines)) yield return x;
            }
        }
        foreach (var p in AllParagraphs(doc.Blocks))
            foreach (var r in In(p.Inlines)) yield return r;
    }

    public static IEnumerable<Paragraph> AllParagraphs(BlockCollection blocks)
    {
        foreach (var b in blocks)
        {
            switch (b)
            {
                case Paragraph p:
                    yield return p;
                    break;
                case Section s:
                    foreach (var x in AllParagraphs(s.Blocks)) yield return x;
                    break;
                case List l:
                    foreach (var li in l.ListItems)
                        foreach (var x in AllParagraphs(li.Blocks)) yield return x;
                    break;
                case Table t:
                    foreach (var g in t.RowGroups)
                        foreach (var r in g.Rows)
                            foreach (var c in r.Cells)
                                foreach (var x in AllParagraphs(c.Blocks)) yield return x;
                    break;
            }
        }
    }

    /// <summary>Paragraphs touched by a range, in document order.</summary>
    public static List<Paragraph> ParagraphsIn(TextRange range)
    {
        var result = new List<Paragraph>();
        var pos = range.Start;
        while (pos != null && pos.CompareTo(range.End) <= 0)
        {
            var p = pos.Paragraph;
            if (p != null)
            {
                if (!result.Contains(p)) result.Add(p);
                pos = p.ContentEnd.GetNextInsertionPosition(LogicalDirection.Forward);
            }
            else
            {
                pos = pos.GetNextInsertionPosition(LogicalDirection.Forward);
            }
        }
        return result;
    }

    public static T FindAncestor<T>(DependencyObject o) where T : DependencyObject
    {
        while (o != null && o is not T)
            o = o is FrameworkContentElement fce ? fce.Parent : LogicalTreeHelper.GetParent(o);
        return o as T;
    }

    /// <summary>The pictures in a range (shapes excluded: see ObjectsIn).</summary>
    public static IEnumerable<Image> ImagesIn(TextRange range) => ObjectsIn(range).Where(i => i is not Shapes.ShapeElement);

    /// <summary>The floating-object elements in a range: pictures and shapes (Shapes.ShapeElement derives from Image).</summary>
    public static IEnumerable<Image> ObjectsIn(TextRange range)
    {
        var seen = new HashSet<Image>();
        for (var p = range.Start; p != null && p.CompareTo(range.End) < 0; p = p.GetNextContextPosition(LogicalDirection.Forward))
        {
            if (p.GetPointerContext(LogicalDirection.Forward) != TextPointerContext.ElementStart) continue;
            var el = p.GetAdjacentElement(LogicalDirection.Forward);
            var img = el switch
            {
                InlineUIContainer iui => iui.Child as Image,
                BlockUIContainer bui => bui.Child as Image,
                _ => null,
            };
            if (img != null && seen.Add(img)) yield return img;
        }
    }

    public static string PlainText(FlowDocument doc) => new TextRange(doc.ContentStart, doc.ContentEnd).Text;
}

/*
 * Layout padding: display-only space the page view (MainWindow.Pages.cs) adds above the first block of each page to
 * push it past the page gap. It is a COERCED value of Block.Padding, never a local value:
 *  - coercing a block without a local Padding creates no undo unit, and the page view switches the undo manager off
 *    while it changes pads (a block WITH a local Padding, e.g. a bordered paragraph, would otherwise get one);
 *  - DocxWriter/DocxPreserver never read Paragraph.Padding (only Margin, which is untouched), so .docx output and the
 *    Phase 2 snapshot comparison can't see it;
 *  - TextRange serialization writes effective values, so Clone puts the real values back, and the page view
 *    suspends the pads around clipboard copies and .rtf/.txt saves.
 * The same coercion hides the gray page-break / section-break hint lines (border + padding the reader adds) on screen,
 * since the page view shows real page breaks.
 */
public static class LayoutPadding
{
    private sealed class Box { public double Value; }

    private static readonly ConditionalWeakTable<DependencyObject, Box> Pads = new();

    /// <summary>True when the coercion is installed (must happen before the first Paragraph is created).</summary>
    public static bool IsAvailable { get; private set; }

    /// <summary>While true, coercion returns the real values (used around serialization).</summary>
    public static bool Suspended { get; set; }

    public static void Register()
    {
        if (IsAvailable) return;
        try
        {
            Block.PaddingProperty.OverrideMetadata(typeof(Paragraph),
                new FrameworkPropertyMetadata(new Thickness(), FrameworkPropertyMetadataOptions.AffectsMeasure, null, CoercePadding));
            Block.PaddingProperty.OverrideMetadata(typeof(BlockUIContainer),
                new FrameworkPropertyMetadata(new Thickness(), FrameworkPropertyMetadataOptions.AffectsMeasure, null, CoercePadding));
            IsAvailable = true;
            Block.BorderThicknessProperty.OverrideMetadata(typeof(Paragraph),
                new FrameworkPropertyMetadata(new Thickness(), FrameworkPropertyMetadataOptions.AffectsMeasure, null, CoerceBorder));
            Block.BorderBrushProperty.OverrideMetadata(typeof(Paragraph),
                new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, (d, _) => Refresh(d)));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { }
    }

    /// <summary>The on-screen page-break / section-break separator drawn by the reader and SetPageBreak.</summary>
    /// Section breaks labeled by SectionOps stay visible: they are the only way to see (and delete) a section break.
    public static bool IsHint(DependencyObject d) =>
        d is Paragraph p && ReferenceEquals(p.BorderBrush, DocHelpers.PageBreakBrush) && !SectionOps.IsBreakDecorated(p);

    public static double Get(DependencyObject d) => Pads.TryGetValue(d, out var box) ? box.Value : 0;

    /// <summary>Whether coercion currently changes this element's padding or border.</summary>
    public static bool IsAdjusted(DependencyObject d) => Get(d) > 0 || IsHint(d);

    /// <summary>Sets the extra top space of a block; returns false when it didn't change.</summary>
    public static bool Set(DependencyObject d, double pad)
    {
        pad = Math.Max(0, pad);
        if (Math.Abs(Get(d) - pad) < 0.01) return false;
        if (pad == 0) Pads.Remove(d);
        else Pads.AddOrUpdate(d, new Box { Value = pad });
        d.CoerceValue(Block.PaddingProperty);
        return true;
    }

    /// <summary>Re-evaluates the coerced values (after Suspended changes).</summary>
    public static void Refresh(DependencyObject d)
    {
        d.CoerceValue(Block.PaddingProperty);
        if (d is Paragraph) d.CoerceValue(Block.BorderThicknessProperty);
    }

    private static object CoercePadding(DependencyObject d, object value)
    {
        if (Suspended || value is not Thickness t) return value;
        if (IsHint(d)) t = new Thickness(0);
        var pad = Get(d);
        return pad > 0 ? new Thickness(t.Left, t.Top + pad, t.Right, t.Bottom) : t;
    }

    private static object CoerceBorder(DependencyObject d, object value) => !Suspended && IsHint(d) ? new Thickness(0) : value;
}
