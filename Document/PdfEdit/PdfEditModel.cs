using System.Text;
using System.Windows;
using System.Windows.Media;

namespace OpenPage.Document.PdfEdit;

/*
 * The editable text of a PDF opened with "Edit as PDF" (MainWindow.PdfEdit.cs, Controls/PdfEditView.cs). Coordinates are
 * PDF user space in points (y up), the space PdfPig reports letters in.
 *  - PdfTextBlock: a paragraph-like group of lines found on a page (PdfTextBlocks.cs) with the glyphs that draw it;
 *  - BlockState: what the user did to a block (new text, deleted, moved; or a new text box, picture or shape - PdfObject);
 *    immutable, so undo/redo just swaps states (PdfEditDocument);
 *  - BlockLayout: a state turned into "glyphs to remove" + "lines to draw" (Layout). Lines whose text didn't change keep
 *    their original glyphs; a changed line is redrawn at its baseline when the edited text still fits the same lines,
 *    otherwise the rest of the paragraph reflows within the block width (single-line blocks just grow).
 * PdfEditWriter.cs applies layouts to the PDF; the view previews them.
 */
public sealed record RunStyle(string Family, double Size, bool Bold, bool Italic, Color Color)
{
    public static RunStyle Default => new("Arial", 12, false, false, Colors.Black);
}

public sealed record StyledRun(string Text, RunStyle Style);

/// <summary>Immutable styled text: runs with adjacent equal styles merged. '\n' is a forced line break.</summary>
public sealed class TextContent
{
    public static readonly TextContent Empty = new(Array.Empty<StyledRun>());

    public IReadOnlyList<StyledRun> Runs { get; }
    public string Text { get; }
    public int Length => Text.Length;

    private TextContent(IReadOnlyList<StyledRun> runs)
    {
        Runs = runs;
        Text = string.Concat(runs.Select(r => r.Text));
    }

    public static TextContent From(IEnumerable<StyledRun> runs)
    {
        var list = new List<StyledRun>();
        foreach (var r in runs)
        {
            if (string.IsNullOrEmpty(r.Text)) continue;
            if (list.Count > 0 && list[^1].Style == r.Style) list[^1] = list[^1] with { Text = list[^1].Text + r.Text };
            else list.Add(r);
        }
        return list.Count == 0 ? Empty : new TextContent(list);
    }

    public static TextContent Plain(string text, RunStyle style) => From(new[] { new StyledRun(text, style) });

    public RunStyle StyleAt(int index)
    {
        int at = 0;
        foreach (var r in Runs)
        {
            if (index < at + r.Text.Length) return r.Style;
            at += r.Text.Length;
        }
        return Runs.Count > 0 ? Runs[^1].Style : RunStyle.Default;
    }

    public RunStyle FirstStyle => Runs.Count > 0 ? Runs[0].Style : RunStyle.Default;
    public double MaxSize => Runs.Count > 0 ? Runs.Max(r => r.Style.Size) : RunStyle.Default.Size;

    public TextContent Sub(int start, int length)
    {
        if (length <= 0) return Empty;
        var result = new List<StyledRun>();
        int at = 0, end = start + length;
        foreach (var r in Runs)
        {
            int rs = at, re = at + r.Text.Length;
            at = re;
            int s = Math.Max(rs, start), e = Math.Min(re, end);
            if (s < e) result.Add(r with { Text = r.Text.Substring(s - rs, e - s) });
        }
        return From(result);
    }

    public TextContent Sub(int start) => Sub(start, Length - start);

    public TextContent Concat(TextContent other) => From(Runs.Concat(other.Runs));

    public TextContent Append(string text, RunStyle style) => From(Runs.Append(new StyledRun(text, style)));

    /// <summary>Replaces a range with plain text in the style of the replaced text's first character.</summary>
    public TextContent Replace(int start, int length, string text)
    {
        var style = Length == 0 ? RunStyle.Default : StyleAt(Math.Min(start, Length - 1));
        return From(Sub(0, start).Runs.Append(new StyledRun(text, style)).Concat(Sub(start + length).Runs));
    }

    public TextContent WithStyle(Func<RunStyle, RunStyle> change) => From(Runs.Select(r => r with { Style = change(r.Style) }));

    /// <summary>Same characters with the same styles.</summary>
    public bool SameAs(TextContent other)
    {
        if (other == null || other.Text != Text) return false;
        for (int i = 0, j = 0; i < Runs.Count || j < other.Runs.Count;)
        {
            if (i >= Runs.Count || j >= other.Runs.Count) return false;
            if (Runs[i] != other.Runs[j]) return false;
            i++; j++;
        }
        return true;
    }

    /// <summary>Styled equality of this[start..start+other.Length] with other.</summary>
    public bool RegionEquals(int start, TextContent other)
    {
        if (start < 0 || start + other.Length > Length) return false;
        if (string.CompareOrdinal(Text, start, other.Text, 0, other.Length) != 0) return false;
        for (int k = 0; k < other.Length; k++)
            if (StyleAt(start + k) != other.StyleAt(k)) return false;
        return true;
    }

    public override string ToString() => Text;
}

/// <summary>One line of a block as found in the PDF.</summary>
public sealed class PdfTextLine
{
    public double Baseline, Left, Right;
    /// <summary>Largest font size on the line (pt).</summary>
    public double Size;
    public TextContent Content;
    /// <summary>Glyph indices (PageGlyphMap / PdfPig letters) that draw the line, spaces included.</summary>
    public int[] Glyphs;
    /// <summary>x range of each character of Content.Text (find highlights).</summary>
    public double[] CharLeft, CharRight;
}

public sealed class PdfTextBlock
{
    public int Id;
    public int Page;
    public List<PdfTextLine> Lines = new();
    public bool Editable;
    public string Reason;
    public TextAlignment Align = TextAlignment.Left;
    public double Pitch;
    public int[] Glyphs = Array.Empty<int>();

    public double Left => Lines.Min(l => l.Left);
    public double Right => Lines.Max(l => l.Right);
    public double Size => Lines.Max(l => l.Size);
    public double WrapWidth => Right - Left;
    /// <summary>Width new text wraps at: the block width, or the widest original line in the installed font that replaces
    /// the PDF's (a wider substitute would otherwise push words of unchanged lines onto new lines).</summary>
    public double EditWidth => Math.Max(WrapWidth, Lines.Max(l => PdfTextMeasure.Width(l.Content)));
    public bool MultiLine => Lines.Count > 1;

    /// <summary>Lines joined with spaces (a line ending in '-' joins directly; a deliberate break is '\n').</summary>
    public TextContent Content
    {
        get
        {
            var c = TextContent.Empty;
            for (int i = 0; i < Lines.Count; i++)
            {
                c = c.Concat(Lines[i].Content);
                if (i < Lines.Count - 1 && Separator(i).Length > 0) c = c.Append(Separator(i), Lines[i].Content.StyleAt(Lines[i].Content.Length - 1));
            }
            return c;
        }
    }

    /// <summary>Lines that end before the next line's first word would have fitted: a deliberate break (a heading set on
    /// several lines, an address), kept as '\n' so editing doesn't run the lines together.</summary>
    public bool[] HardBreaks = Array.Empty<bool>();

    public string Separator(int line) =>
        line >= Lines.Count - 1 ? "" : line < HardBreaks.Length && HardBreaks[line] ? "\n" : Lines[line].Content.Text.EndsWith('-') ? "" : " ";

    /// <summary>Bounds in user space (y up): x from the left edge to the right edge, y from below the last baseline to above the first.</summary>
    public Rect Bounds
    {
        get
        {
            double top = Lines[0].Baseline + Lines[0].Size * 0.92, bottom = Lines[^1].Baseline - Lines[^1].Size * 0.26;
            return new Rect(Left, bottom, Math.Max(1, Right - Left), Math.Max(1, top - bottom));
        }
    }

    public override string ToString() => $"#{Id} p{Page} {(Editable ? "" : "(locked) ")}{Content.Text}";
}

/// <summary>A page's text and geometry (from PdfPig and the glyph scan).</summary>
public sealed class PdfPageText
{
    public int Page;
    public List<PdfTextBlock> Blocks = new();
    /// <summary>The crop box in user space (what Windows renders) and the page's /Rotate.</summary>
    public Rect Crop;
    public int Rotation;
    /// <summary>MediaBox lower-left corner and height (PdfEditWriter's coordinate mapping).</summary>
    public double MediaLeft, MediaBottom, MediaHeight;
    /// <summary>A note for the user ("scanned page", "can't be edited"); null when the page has editable text.</summary>
    public string Message;
    public int GlyphCount;
    /// <summary>w0 of glyphs whose font has no width table, from PdfPig's letter advances (glyph index → w0).</summary>
    public Dictionary<int, double> FallbackW0 = new();
    public bool HasText => Blocks.Count > 0;
}

/// <summary>What the user did to a block. Immutable.</summary>
public sealed record BlockState(int Id, int Page)
{
    public bool Deleted { get; init; }
    /// <summary>New text (null = the original).</summary>
    public TextContent Content { get; init; }
    /// <summary>Offset in points (user space).</summary>
    public double Dx { get; init; }
    public double Dy { get; init; }
    /// <summary>A new text box: its first baseline's left end.</summary>
    public bool IsNew { get; init; }
    public double X { get; init; }
    public double Baseline { get; init; }
    /// <summary>A new picture or shape (Insert group of the PDF tab) instead of a text box; null for text.</summary>
    public PdfObject Object { get; init; }
}

public enum PdfShapeKind { Rectangle, RoundedRectangle, Ellipse, Line, Arrow }

/// <summary>
/// An inserted picture (PNG / JPEG / BMP / GIF bytes; a signature is a transparent PNG) or shape. Immutable. Rect is in
/// user space (y up). A line or arrow runs between two opposite corners of Rect - from the left (FromRight: right) and
/// bottom (FromTop: top) corner to the opposite one - with the arrowhead at the end. Fill null = no fill, Stroke null = no
/// outline; Thickness is the outline width in points.
/// </summary>
public sealed record PdfObject
{
    public Rect Rect { get; init; }
    public byte[] Image { get; init; }
    public PdfShapeKind Shape { get; init; }
    public Color? Fill { get; init; }
    public Color? Stroke { get; init; } = Colors.Black;
    public double Thickness { get; init; } = 1.5;
    public bool FromRight { get; init; }
    public bool FromTop { get; init; }

    public bool IsImage => Image != null;
    public bool IsLine => !IsImage && Shape is PdfShapeKind.Line or PdfShapeKind.Arrow;

    public Point LineStart => new(FromRight ? Rect.Right : Rect.Left, FromTop ? Rect.Bottom : Rect.Top);
    public Point LineEnd => new(FromRight ? Rect.Left : Rect.Right, FromTop ? Rect.Top : Rect.Bottom);

    /// <summary>A line or arrow between two points (user space).</summary>
    public PdfObject WithLine(Point start, Point end) => this with
    {
        Rect = new Rect(start, end),
        FromRight = start.X > end.X,
        FromTop = start.Y > end.Y, // y up: Rect.Bottom is the top edge
    };

    /// <summary>An arrowhead for a line from start to end (any space whose units are points): where the line stops, and the
    /// head's three corners (tip first).</summary>
    public static (Point LineEnd, Point[] Head) ArrowHead(Point start, Point end, double thickness)
    {
        var v = end - start;
        double len = v.Length;
        if (len < 0.01) return (end, new[] { end, end, end });
        v /= len;
        double headLen = Math.Min(len, Math.Max(7, thickness * 4.5)), half = headLen * 0.45;
        var n = new Vector(-v.Y, v.X);
        var b = end - v * headLen;
        return (end - v * headLen * 0.8, new[] { end, b + n * half, b - n * half });
    }

    /// <summary>Corner radius of a rounded rectangle (points).</summary>
    public static double CornerRadius(Rect r) => Math.Min(r.Width, r.Height) * 0.16;

    /// <summary>The area for hit testing and the selection (user space): Rect, widened for a thin line.</summary>
    public Rect Bounds
    {
        get
        {
            var r = Rect;
            if (IsLine) r.Inflate(Math.Max(2, Thickness / 2 + 1), Math.Max(2, Thickness / 2 + 1));
            return r;
        }
    }
}

public sealed record DrawnSegment(string Text, RunStyle Style, double X, double Baseline);

public sealed class DrawnLine
{
    public List<DrawnSegment> Segments = new();
    public double Baseline, Left, Right, Ascent, Descent;
}

public sealed class BlockLayout
{
    public List<DrawnLine> Lines = new();
    public HashSet<int> Removed = new();
    /// <summary>Original lines kept as they are (index into the block's lines).</summary>
    public List<int> Kept = new();
    /// <summary>The block's area after the change (user space); Rect.Empty when deleted.</summary>
    public Rect Bounds = Rect.Empty;
    public bool Changed => Removed.Count > 0 || Lines.Count > 0;
}

/// <summary>Text widths and font metrics through WPF's glyph typefaces (the fonts PDFsharp embeds).</summary>
public static class PdfTextMeasure
{
    private static readonly Dictionary<(string, bool, bool), GlyphTypeface> Faces = new();
    private static readonly object Lock = new();

    public static GlyphTypeface Face(RunStyle s)
    {
        var key = (s.Family ?? "Arial", s.Bold, s.Italic);
        lock (Lock)
        {
            if (Faces.TryGetValue(key, out var hit)) return hit;
            GlyphTypeface face = null;
            foreach (var family in new[] { key.Item1, "Arial" })
            {
                try
                {
                    var tf = new Typeface(SafeFonts.Family(family), s.Italic ? FontStyles.Italic : FontStyles.Normal, s.Bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal);
                    if (tf.TryGetGlyphTypeface(out face)) break;
                }
                catch (Exception) { }
            }
            Faces[key] = face;
            return face;
        }
    }

    public static double Width(string text, RunStyle s)
    {
        var face = Face(s);
        if (face == null) return text.Length * s.Size * 0.5;
        double w = 0;
        lock (Lock)
        {
            var map = face.CharacterToGlyphMap;
            foreach (var ch in text)
                w += map.TryGetValue(ch, out var g) ? face.AdvanceWidths[g] : 0.5;
        }
        return w * s.Size;
    }

    public static double Width(TextContent t) => t.Runs.Sum(r => Width(r.Text, r.Style));

    public static double Ascent(RunStyle s) => (Face(s)?.Baseline ?? 0.9) * s.Size;
    public static double Descent(RunStyle s) => Face(s) is GlyphTypeface f ? (f.Height - f.Baseline) * s.Size : 0.22 * s.Size;
}

public static class PdfBlockLayout
{
    /// <summary>A state as glyphs to remove and lines to draw. block is null for a new text box.</summary>
    public static BlockLayout Layout(PdfTextBlock block, BlockState st)
    {
        var result = new BlockLayout();
        if (block == null)
        {
            if (st is { Object: PdfObject o, Deleted: false })
            {
                var r = o.Bounds;
                r.Offset(st.Dx, st.Dy);
                result.Bounds = r;
                return result;
            }
            if (st == null || st.Deleted || st.Content == null || st.Content.Length == 0) return result;
            double baseline = st.Baseline + st.Dy;
            bool first = true;
            foreach (var (line, _) in Wrap(st.Content, double.PositiveInfinity))
            {
                var size = line.Length > 0 ? line.MaxSize : st.Content.MaxSize;
                if (!first) baseline -= size * 1.2;
                first = false;
                result.Lines.Add(Place(line, st.X + st.Dx, baseline, TextAlignment.Left, 0, false, line.Length > 0 ? null : st.Content.FirstStyle));
            }
            result.Bounds = BoundsOf(result.Lines);
            return result;
        }
        int n = block.Lines.Count;
        if (st == null || !st.Deleted && st.Content == null && st.Dx == 0 && st.Dy == 0)
        {
            result.Kept.AddRange(Enumerable.Range(0, n));
            result.Bounds = block.Bounds;
            return result;
        }
        if (st.Deleted)
        {
            result.Removed.UnionWith(block.Glyphs);
            return result;
        }

        var content = st.Content ?? block.Content;
        var plan = Plan(block, content); // per output line: kept original line index, or new text
        bool moved = st.Dx != 0 || st.Dy != 0;
        foreach (var p in plan)
        {
            if (p.Kept >= 0 && !moved) { result.Kept.Add(p.Kept); continue; }
            if (p.Kept >= 0)
            {
                var ol = block.Lines[p.Kept];
                bool justify = block.Align == TextAlignment.Justify && p.Kept < n - 1;
                result.Lines.Add(Place(ol.Content, ol.Left + st.Dx, ol.Baseline + st.Dy, TextAlignment.Left, justify ? ol.Right - ol.Left : 0, justify));
            }
            else
            {
                var line = Place(p.Text, p.X + st.Dx, p.Baseline + st.Dy, p.Align, p.Width, p.Justify, p.Text.Length == 0 ? content.FirstStyle : null);
                result.Lines.Add(line);
            }
        }
        for (int i = 0; i < n; i++)
            if (!result.Kept.Contains(i)) result.Removed.UnionWith(block.Lines[i].Glyphs);
        var rects = result.Kept.Select(i => LineRect(block.Lines[i])).Concat(result.Lines.Select(LineRect)).ToList();
        result.Bounds = rects.Count == 0 ? Rect.Empty : rects.Aggregate(Rect.Union);
        return result;
    }

    private sealed class PlanLine
    {
        public int Kept = -1;
        public TextContent Text;
        public double X, Baseline, Width;
        public TextAlignment Align;
        public bool Justify;
    }

    /// <summary>Which original lines stay and which are redrawn (see the comment at the top).</summary>
    private static List<PlanLine> Plan(PdfTextBlock b, TextContent content)
    {
        int n = b.Lines.Count;
        // the original text as L0 s0 L1 s1 ... L(n-1); prefix lines: "Li si" matched from the start
        int pos = 0, a = 0;
        while (a < n)
        {
            var seg = b.Lines[a].Content;
            if (!content.RegionEquals(pos, seg)) break;
            int after = pos + seg.Length;
            if (a == n - 1)
            {
                if (after != content.Length) break; // the last line must end the text
                pos = after;
                a++;
                break;
            }
            if (b.Separator(a).Length > 0)
            {
                if (after >= content.Length || content.Text[after] != b.Separator(a)[0]) break;
                after++;
            }
            pos = after;
            a++;
        }
        if (a == n) return Enumerable.Range(0, n).Select(i => new PlanLine { Kept = i }).ToList();
        // suffix lines: "s(i-1) Li" matched from the end
        int end = content.Length, s = 0;
        while (s < n - a)
        {
            int idx = n - 1 - s;
            var seg = b.Lines[idx].Content;
            int start = end - seg.Length;
            if (start < pos || !content.RegionEquals(start, seg)) break;
            var sep = idx > 0 ? b.Separator(idx - 1) : "";
            if (sep.Length > 0)
            {
                if (start - 1 < pos || content.Text[start - 1] != sep[0]) break;
                start--;
            }
            end = start;
            s++;
        }
        var middle = content.Sub(pos, Math.Max(0, end - pos));
        int k = n - s - a; // original lines replaced by the middle
        var plan = new List<PlanLine>();
        for (int i = 0; i < a; i++) plan.Add(new PlanLine { Kept = i });
        double width = b.MultiLine ? b.EditWidth + 0.5 : double.PositiveInfinity;
        if (k > 0 && b.MultiLine)
        {
            var wrapped = Wrap(middle, width);
            if (wrapped.Count == k)
            {
                for (int j = 0; j < k; j++)
                {
                    var ol = b.Lines[a + j];
                    plan.Add(Line(b, wrapped[j].Line, ol, a + j, ol.Baseline, wrapped[j].ForcedEnd || a + j == n - 1));
                }
                for (int i = n - s; i < n; i++) plan.Add(new PlanLine { Kept = i });
                return plan;
            }
        }
        // reflow everything from the first changed line (a single-line block just grows)
        var rest = middle;
        for (int i = n - s; i < n; i++)
        {
            var sep = b.Separator(i - 1);
            if (sep.Length > 0) rest = rest.Append(sep, rest.Length > 0 ? rest.StyleAt(rest.Length - 1) : b.Lines[i].Content.FirstStyle);
            rest = rest.Concat(b.Lines[i].Content);
        }
        int first = Math.Min(a, n - 1);
        var lines = Wrap(rest, width);
        double baseline = b.Lines[first].Baseline;
        double origSize = b.Size, pitch = b.Pitch > 0 ? b.Pitch : origSize * 1.2;
        for (int j = 0; j < lines.Count; j++)
        {
            var text = lines[j].Line;
            var size = text.Length > 0 ? text.MaxSize : origSize;
            if (j > 0) baseline -= pitch * Math.Max(size, 1) / Math.Max(origSize, 1);
            var ol = first + j < n ? b.Lines[first + j] : null;
            bool last = j == lines.Count - 1;
            plan.Add(Line(b, text, ol, first + j, baseline, !last && lines[j].ForcedEnd || last));
        }
        return plan;
    }

    private static PlanLine Line(PdfTextBlock b, TextContent text, PdfTextLine original, int index, double baseline, bool paragraphEnd)
    {
        double left = original?.Left ?? (b.Lines.Count > 1 ? b.Lines.Skip(1).Min(l => l.Left) : b.Left);
        var p = new PlanLine { Text = text, Baseline = baseline, Align = b.Align };
        switch (b.Align)
        {
            case TextAlignment.Center:
                p.X = original != null ? (original.Left + original.Right) / 2 : (b.Left + b.Right) / 2;
                break;
            case TextAlignment.Right:
                p.X = original?.Right ?? b.Right;
                break;
            case TextAlignment.Justify:
                p.X = left;
                p.Width = b.Right - left;
                p.Justify = !paragraphEnd;
                p.Align = TextAlignment.Left;
                break;
            default:
                p.X = left;
                break;
        }
        return p;
    }

    /// <summary>Segments of a line: x is the left end (Left), the centre (Center) or the right end (Right); justify spreads words to width.</summary>
    private static DrawnLine Place(TextContent text, double x, double baseline, TextAlignment align, double width, bool justify, RunStyle emptyStyle = null)
    {
        var line = new DrawnLine { Baseline = baseline };
        var trimmed = TrimEnd(text);
        double natural = PdfTextMeasure.Width(trimmed);
        double left = align switch
        {
            TextAlignment.Center => x - natural / 2,
            TextAlignment.Right => x - natural,
            _ => x,
        };
        int spaces = trimmed.Text.Count(c => c == ' ');
        double extra = justify && spaces > 0 && width > natural && natural > width * 0.6 ? (width - natural) / spaces : 0;
        double cx = left;
        foreach (var run in trimmed.Runs)
        {
            if (extra > 0)
            {
                // word by word so the extra space goes between words
                int i = 0;
                while (i < run.Text.Length)
                {
                    int j = run.Text.IndexOf(' ', i);
                    var word = j < 0 ? run.Text[i..] : run.Text[i..j];
                    if (word.Length > 0) line.Segments.Add(new DrawnSegment(word, run.Style, cx, baseline));
                    cx += PdfTextMeasure.Width(word, run.Style);
                    if (j < 0) break;
                    cx += PdfTextMeasure.Width(" ", run.Style) + extra;
                    i = j + 1;
                }
            }
            else
            {
                line.Segments.Add(new DrawnSegment(run.Text, run.Style, cx, baseline));
                cx += PdfTextMeasure.Width(run.Text, run.Style);
            }
        }
        line.Left = left;
        line.Right = Math.Max(left + 1, cx);
        var styles = trimmed.Runs.Select(r => r.Style).ToList();
        if (styles.Count == 0) styles.Add(emptyStyle ?? text.FirstStyle);
        line.Ascent = styles.Max(PdfTextMeasure.Ascent);
        line.Descent = styles.Max(PdfTextMeasure.Descent);
        return line;
    }

    private static TextContent TrimEnd(TextContent t)
    {
        int len = t.Length;
        while (len > 0 && t.Text[len - 1] is ' ' or '\n' or '\r') len--;
        return len == t.Length ? t : t.Sub(0, len);
    }

    /// <summary>Greedy word wrap; '\n' forces a break (ForcedEnd = the line ends a paragraph).</summary>
    public static List<(TextContent Line, bool ForcedEnd)> Wrap(TextContent text, double width)
    {
        var result = new List<(TextContent, bool)>();
        int start = 0;
        var s = text.Text;
        while (true)
        {
            int nl = s.IndexOf('\n', start);
            int paraEnd = nl < 0 ? s.Length : nl;
            WrapParagraph(text, start, paraEnd, width, result);
            if (nl < 0) break;
            var last = result[^1];
            result[^1] = (last.Item1, true);
            start = nl + 1;
        }
        if (result.Count == 0) result.Add((TextContent.Empty, false));
        return result;
    }

    private static void WrapParagraph(TextContent text, int start, int end, double width, List<(TextContent, bool)> result)
    {
        if (start >= end) { result.Add((TextContent.Empty, false)); return; }
        var s = text.Text;
        int lineStart = start;
        while (lineStart < end)
        {
            if (double.IsPositiveInfinity(width)) { result.Add((text.Sub(lineStart, end - lineStart), false)); return; }
            int lastBreak = -1;
            int i = lineStart;
            double w = 0;
            while (i < end)
            {
                var cw = PdfTextMeasure.Width(s[i].ToString(), text.StyleAt(i));
                if (s[i] == ' ') lastBreak = i;
                else if (w + cw > width && i > lineStart) break;
                w += cw;
                i++;
            }
            if (i >= end) { result.Add((text.Sub(lineStart, end - lineStart), false)); return; }
            int breakAt = lastBreak > lineStart ? lastBreak : i; // break at the last space, else inside the word
            result.Add((text.Sub(lineStart, breakAt - lineStart), false));
            lineStart = breakAt;
            while (lineStart < end && s[lineStart] == ' ') lineStart++;
        }
    }

    public static Rect LineRect(DrawnLine l) => new(l.Left, l.Baseline - l.Descent, Math.Max(1, l.Right - l.Left), Math.Max(1, l.Ascent + l.Descent));

    public static Rect LineRect(PdfTextLine l) => new(l.Left, l.Baseline - l.Size * 0.26, Math.Max(1, l.Right - l.Left), l.Size * 1.18);

    private static Rect BoundsOf(List<DrawnLine> lines) => lines.Count == 0 ? Rect.Empty : lines.Select(LineRect).Aggregate(Rect.Union);
}
