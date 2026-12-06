using System.Globalization;
using System.Windows;
using System.Windows.Media;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Graphics.Colors;
using OpenPage.Document.Pdf;

namespace OpenPage.Document.PdfEdit;

/*
 * Finds the text blocks of a page for "Edit as PDF": PdfPig's letters (in content order) are paired with the glyphs of the
 * content stream scan (PdfTextScanner.cs) by index, then
 *  - letters on one baseline that follow each other closely make a line (a gap of more than 1.6 em starts a new one, so
 *    table cells and columns stay apart); a run of letters drawn twice on top of each other (fake bold) counts once;
 *  - lines become a paragraph block when they have the same main font, size and colour, line up on the left (or a first
 *    line indent, or a common centre), keep the same line pitch (0.9-2 em) and the line above didn't end a paragraph;
 *    a line starting with a bullet or "1." starts a new block;
 *  - a block can be edited when every letter decodes to sensible Unicode (no private-use, control or replacement
 *    characters), isn't drawn inside a Form XObject, clipped/invisible, rotated or in vertical writing,
 *    and the page's glyph count matches PdfPig's. Anything else is shown with "This text can't be edited".
 * Fonts map to installed families with Pdf/PdfFontMap.cs, like the Word conversion.
 */
public static class PdfTextBlocks
{
    private const string Bullets = "•◦▪▫■□●○‣⁃∙·➢►▶✓✔❖◆◇–-*";

    private sealed class L
    {
        public int Index;
        public string Text;
        public double X0, X1, Baseline, Size;
        public RunStyle Style;
        public bool Space, Editable, Skip;
        public string Why;
    }

    public static PdfPageText Build(Page page, PageGlyphMap map, int pageIndex, int firstId)
    {
        var result = new PdfPageText { Page = pageIndex };
        var crop = page.CropBox.Bounds;
        result.Crop = new Rect(crop.Left, crop.Bottom, crop.Width, crop.Height);
        var media = page.MediaBox.Bounds;
        result.MediaLeft = media.Left;
        result.MediaBottom = media.Bottom;
        result.MediaHeight = media.Height;
        result.Rotation = ((page.Rotation.Value % 360) + 360) % 360;
        var letters = page.Letters;
        result.GlyphCount = letters.Count;
        bool paired = map != null && map.Problem == null && map.Glyphs.Count == letters.Count;
        string pageWhy = map == null ? "the page couldn't be read" : map.Problem ?? (paired ? null : $"glyph count {map.Glyphs.Count} ≠ {letters.Count}");
        if (result.Rotation != 0) pageWhy ??= "rotated page";

        var all = new List<L>(letters.Count);
        for (int i = 0; i < letters.Count; i++)
        {
            var l = letters[i];
            var g = paired ? map.Glyphs[i] : null;
            var item = new L { Index = i, Text = l.Value ?? "" };
            var size = l.PointSize > 0.5 ? l.PointSize : l.FontSize;
            if (!(size > 0.5) || double.IsNaN(size)) size = 10;
            item.Size = Math.Round(size * 2) / 2;
            item.Baseline = l.StartBaseLine.Y;
            item.X0 = l.StartBaseLine.X;
            item.X1 = Math.Max(l.EndBaseLine.X, item.X0 + 0.01);
            bool horizontal = Math.Abs(l.EndBaseLine.Y - l.StartBaseLine.Y) < 0.01 * Math.Max(1, l.EndBaseLine.X - l.StartBaseLine.X) && l.EndBaseLine.X >= l.StartBaseLine.X;
            if (!horizontal) { item.Skip = true; all.Add(item); continue; } // rotated text: not part of any block
            var details = l.FontDetails;
            // Type 3 fonts (Chromium/Skia prints web and variable fonts this way) carry the real name in their descriptor;
            var fontName = g != null ? g.Font.MappingName(l.FontName) : l.FontName; // generic names ("CIDFont+F1", Type 3): the embedded font's own name
            var (family, bold, italic) = PdfFontMap.Map(fontName, details?.IsBold == true || details?.Weight >= 600 || g?.Font.FlagBold == true,
                                                        details?.IsItalic == true || g?.Font.FlagItalic == true);
            if (g?.Sheared == true) italic = true;
            item.Style = new RunStyle(family, item.Size, bold, italic, ColorOf(l.FillColor ?? l.Color));
            item.Space = string.IsNullOrWhiteSpace(item.Text);
            item.Why = pageWhy ?? Undecodable(item.Text);
            if (item.Why == null && g != null)
            {
                if (g.FormDepth > 0) item.Why = "text inside a form";
                else if (g.Font.Vertical) item.Why = "vertical text";
                else if (g.Tr > 2) item.Why = "clipping or invisible text";
                else if (!g.Horizontal) item.Why = "rotated text";
                else if (Math.Abs(g.Tfs) < 1e-6 || Math.Abs(g.Th) < 1e-6) item.Why = "zero font size";
                else if (double.IsNaN(g.W0))
                {
                    var adv = l.EndBaseLine.X - l.StartBaseLine.X;
                    var scale = g.Tfs * g.Th * g.XScale;
                    if (Math.Abs(scale) > 1e-9) result.FallbackW0[i] = adv / scale;
                    else item.Why = "unknown glyph width";
                }
            }
            item.Editable = item.Why == null;
            all.Add(item);
        }

        // ---- lines ----
        var ink = all.Where(x => !x.Skip && !x.Space).OrderByDescending(x => x.Baseline).ThenBy(x => x.X0).ToList();
        var clusters = new List<List<L>>();
        foreach (var x in ink)
        {
            var c = clusters.Count > 0 ? clusters[^1] : null;
            if (c != null && Math.Abs(c[0].Baseline - x.Baseline) < 0.2 * Math.Max(c[0].Size, x.Size)) c.Add(x);
            else clusters.Add(new List<L> { x });
        }
        var lines = new List<(PdfTextLine Line, List<L> Letters)>();
        foreach (var c in clusters)
        {
            c.Sort((p, q) => p.X0.CompareTo(q.X0));
            var cur = new List<L>();
            var dups = new List<L>();
            foreach (var x in c)
            {
                if (cur.Count > 0)
                {
                    var prev = cur[^1];
                    // drawn twice on top of itself (fake bold): same letter at almost the same place - not "ll" or "ee", which follow each other
                    if (x.Text == prev.Text && Math.Abs(x.X0 - prev.X0) < Math.Min(0.08 * x.Size, 0.4 * (prev.X1 - prev.X0)) && Math.Abs(x.Baseline - prev.Baseline) < 0.05 * x.Size) { dups.Add(x); continue; }
                    // a wide gap (columns, table cells) or a change between editable and locked text (a symbol-font bullet) ends the line
                    if (x.X0 - cur.Max(p => p.X1) > 1.6 * Math.Max(prev.Size, x.Size) || x.Editable != prev.Editable)
                    {
                        lines.Add(MakeLine(cur, dups, all));
                        cur = new List<L>();
                        dups = new List<L>();
                    }
                }
                cur.Add(x);
            }
            if (cur.Count > 0) lines.Add(MakeLine(cur, dups, all));
        }

        // ---- blocks ----
        lines.Sort((p, q) => p.Line.Baseline != q.Line.Baseline ? q.Line.Baseline.CompareTo(p.Line.Baseline) : p.Line.Left.CompareTo(q.Line.Left));
        var rules = HorizontalRules(page, out var dots);
        // a line right after a short marker on its baseline (a bullet in a symbol font, "1.") starts a list item
        var marked = new HashSet<PdfTextLine>();
        foreach (var (line, _) in lines)
            if (lines.Any(o => o.Line != line && Math.Abs(o.Line.Baseline - line.Baseline) < 0.2 * line.Size && o.Line.Left < line.Left - 0.5 && o.Line.Right < line.Left + line.Size
                               && line.Left - o.Line.Right < 3 * line.Size && o.Line.Content.Text.Trim().Length is > 0 and <= 3)
                // or a bullet drawn as a shape (Chromium draws list bullets as small filled circles / squares)
                || dots.Any(d => d.X < line.Left - 0.5 && line.Left - d.X < 3 * line.Size && d.Y > line.Baseline - 0.1 * line.Size && d.Y < line.Baseline + 0.7 * line.Size))
                marked.Add(line);
        var blocks = new List<(PdfTextBlock Block, List<L> Letters, RunStyle Main)>();
        foreach (var (line, ls) in lines)
        {
            var main = MainStyle(line.Content);
            (PdfTextBlock Block, List<L> Letters, RunStyle Main) target = default;
            double best = double.MaxValue;
            foreach (var cand in blocks)
            {
                var b = cand.Block;
                var last = b.Lines[^1];
                if (!SameStyle(cand.Main, main) && !Shares(line.Content, cand.Main)) continue;
                var dy = last.Baseline - line.Baseline;
                var em = Math.Max(last.Size, line.Size);
                if (dy < 0.9 * em || dy > 2.0 * em) continue;
                if (marked.Contains(line)) continue;
                double ox0 = Math.Max(last.Left, line.Left), ox1 = Math.Min(last.Right, line.Right);
                if (rules.Any(r => r.Y < last.Baseline - 0.1 * em && r.Y > line.Baseline + 0.1 * em && r.X1 > ox0 && r.X0 < ox1)) continue; // a table rule between them
                if (b.Lines.Count >= 2 && Math.Abs(dy - b.Pitch) > 0.2 * em) continue;
                if (Math.Min(last.Right, line.Right) - Math.Max(last.Left, line.Left) <= 0) continue;
                var maxRight = b.Lines.Max(x => x.Right);
                var leftAligned = Math.Abs(line.Left - (b.Lines.Count >= 2 ? b.Lines[^1].Left : last.Left)) < 0.6 * em;
                var indent = b.Lines.Count == 1 && line.Left < last.Left && last.Left - line.Left < 5 * em;
                var hanging = b.Lines.Count == 1 && StartsList(last.Content.Text) && line.Left > last.Left && line.Left - last.Left < 4 * em;
                var centred = Math.Abs((line.Left + line.Right) / 2 - (last.Left + last.Right) / 2) < 1.0 * em && b.Lines.All(x => Math.Abs((x.Left + x.Right) / 2 - (last.Left + last.Right) / 2) < 1.0 * em);
                if (!leftAligned && !indent && !centred && !hanging) continue;
                if (leftAligned || indent || hanging)
                {
                    var width = maxRight - b.Left;
                    var ended = last.Content.Text.TrimEnd().Length > 0 && ".!?:".Contains(last.Content.Text.TrimEnd()[^1]) && last.Right < maxRight - 4 * em
                                || last.Right < maxRight - 0.5 * width;
                    if (ended && !centred) continue;
                }
                if (StartsList(line.Content.Text)) continue;
                if (dy < best) { best = dy; target = cand; }
            }
            if (target.Block != null)
            {
                var b = target.Block;
                b.Pitch = b.Lines.Count == 1 ? b.Lines[0].Baseline - line.Baseline : (b.Pitch * (b.Lines.Count - 1) + (b.Lines[^1].Baseline - line.Baseline)) / b.Lines.Count;
                b.Lines.Add(line);
                target.Letters.AddRange(ls);
            }
            else
            {
                var b = new PdfTextBlock { Page = pageIndex };
                b.Lines.Add(line);
                blocks.Add((b, new List<L>(ls), main));
            }
        }

        int id = firstId;
        foreach (var (b, ls, main) in blocks)
        {
            b.Id = id++;
            if (b.Lines.Count == 1) b.Pitch = main.Size * 1.2;
            b.Glyphs = paired ? b.Lines.SelectMany(l => l.Glyphs).Distinct().OrderBy(i => i).ToArray() : Array.Empty<int>();
            var bad = ls.FirstOrDefault(x => !x.Editable);
            var text = b.Content.Text;
            if (bad != null) b.Reason = bad.Why;
            else if (Garbled(text)) b.Reason = "the text doesn't decode to readable characters";
            b.Editable = b.Reason == null && paired;
            b.Align = Alignment(b, result.Crop);
            b.HardBreaks = HardBreaks(b);
            result.Blocks.Add(b);
        }
        if (result.Blocks.Count == 0)
            result.Message = page.GetImages().Any() ? "This page has no recognisable text (it may be a scanned image). It can be viewed but not edited." : null;
        else if (!result.Blocks.Any(b => b.Editable))
            result.Message = "The text on this page can't be edited" + (pageWhy != null ? $" ({pageWhy})." : ".");
        return result;
    }

    private static (PdfTextLine, List<L>) MakeLine(List<L> letters, List<L> dups, List<L> all)
    {
        var line = new PdfTextLine
        {
            Baseline = letters.GroupBy(x => Math.Round(x.Baseline, 1)).OrderByDescending(g => g.Sum(x => x.X1 - x.X0)).First().Key,
            Left = letters.Min(x => x.X0),
            Right = letters.Max(x => x.X1),
            Size = letters.Max(x => x.Size),
        };
        // spaces: the space letters inside the line's extent on its baseline
        var spaces = all.Where(x => x.Space && !x.Skip && Math.Abs(x.Baseline - line.Baseline) < 0.2 * line.Size && x.X0 >= line.Left - 0.5 && x.X0 <= line.Right + 0.5).ToList();
        foreach (var s in spaces) s.Skip = true; // a space belongs to one line only
        // the usual gap between neighbouring letters of the line (the median): tracking / letter-spacing
        var gaps = new List<double>();
        for (int i = 1; i < letters.Count; i++) gaps.Add(letters[i].X0 - letters[i - 1].X1);
        gaps.Sort();
        double usualGap = gaps.Count == 0 ? 0 : Math.Max(0, gaps[gaps.Count / 2]);
        var runs = new List<StyledRun>();
        var lefts = new List<double>();
        var rights = new List<double>();
        for (int i = 0; i < letters.Count; i++)
        {
            var x = letters[i];
            if (i > 0)
            {
                var prev = letters[i - 1];
                var gap = x.X0 - prev.X1;
                // a space glyph between the two (its advance may overlap the previous letter's: kerning), or a gap clearly wider
                // than the line's usual gap between letters (word spacing done with TJ/Td; letter-spaced text has wide usual gaps)
                bool spaceBetween = spaces.Any(s => s.X0 > prev.X0 + 0.01 && s.X0 <= x.X0 + 0.5);
                var em = Math.Max(x.Size, prev.Size);
                if (spaceBetween || gap > Math.Max(0.2 * em, usualGap + 0.15 * em))
                {
                    runs.Add(new StyledRun(" ", prev.Style));
                    lefts.Add(prev.X1);
                    rights.Add(x.X0);
                }
            }
            var text = Clean(x.Text);
            runs.Add(new StyledRun(text, x.Style));
            for (int k = 0; k < text.Length; k++)
            {
                double w = (x.X1 - x.X0) / text.Length;
                lefts.Add(x.X0 + k * w);
                rights.Add(x.X0 + (k + 1) * w);
            }
        }
        line.Content = TextContent.From(runs);
        line.CharLeft = lefts.ToArray();
        line.CharRight = rights.ToArray();
        // letters drawn twice still belong to the line (they are removed with it)
        line.Glyphs = letters.Concat(dups).Concat(spaces).Select(x => x.Index).OrderBy(i => i).ToArray();
        return (line, letters.Concat(dups).Concat(spaces).ToList());
    }

    private static string Clean(string s) =>
        s.Replace("ﬁ", "fi").Replace("ﬂ", "fl").Replace("ﬀ", "ff").Replace("ﬃ", "ffi").Replace("ﬄ", "ffl").Replace(' ', ' ');

    private static RunStyle MainStyle(TextContent c) =>
        c.Runs.Where(r => r.Text.Trim().Length > 0).GroupBy(r => r.Style).OrderByDescending(g => g.Sum(r => r.Text.Length)).Select(g => g.Key).FirstOrDefault() ?? c.FirstStyle;

    private static bool SameStyle(RunStyle a, RunStyle b) =>
        a.Family == b.Family && Math.Abs(a.Size - b.Size) < 0.6 && a.Bold == b.Bold && a.Italic == b.Italic && a.Color == b.Color;

    /// <summary>For each line but the last: it ends although the next line's first word would have fitted after it.</summary>
    private static bool[] HardBreaks(PdfTextBlock b)
    {
        var result = new bool[Math.Max(0, b.Lines.Count - 1)];
        if (b.Lines.Count < 2 || b.Align == TextAlignment.Justify) return result;
        double right = b.Right;
        for (int i = 0; i < b.Lines.Count - 1; i++)
        {
            var line = b.Lines[i];
            var next = b.Lines[i + 1];
            if (line.Content.Text.EndsWith('-')) continue;
            var text = next.Content.Text;
            int end = text.IndexOf(' ');
            if (end < 0) end = text.Length;
            if (end == 0 || next.CharRight.Length < end) continue;
            double firstWord = next.CharRight[end - 1] - next.CharLeft[0];
            double space = line.Size * 0.28;
            if (b.Align == TextAlignment.Center)
                result[i] = line.Right - line.Left + space + firstWord <= right - b.Left + 0.5;
            else
                result[i] = line.Right + space + firstWord <= right + 0.5;
        }
        return result;
    }

    /// <summary>The line uses the block's main style for a good part of its text (a word in another font doesn't split a paragraph).</summary>
    private static bool Shares(TextContent line, RunStyle main) =>
        line.Runs.Where(r => SameStyle(r.Style, main)).Sum(r => r.Text.Trim().Length) >= Math.Max(3, line.Text.Trim().Length * 0.3);

    /// <summary>Horizontal rules (thin filled bars, stroked lines, rectangle edges) that separate table rows.</summary>
    private static List<(double Y, double X0, double X1)> HorizontalRules(Page page, out List<Point> dots)
    {
        var rules = new List<(double, double, double)>();
        dots = new List<Point>();
        try
        {
            foreach (var path in page.Paths)
            {
                if (path.IsClipping || !path.IsStroked && !path.IsFilled) continue;
                foreach (var sub in path)
                {
                    var pts = new List<(double X, double Y)>();
                    foreach (var cmd in sub.Commands)
                    {
                        if (cmd is UglyToad.PdfPig.Core.PdfSubpath.Move m) pts.Add((m.Location.X, m.Location.Y));
                        else if (cmd is UglyToad.PdfPig.Core.PdfSubpath.Line l)
                        {
                            if (pts.Count == 0) pts.Add((l.From.X, l.From.Y));
                            pts.Add((l.To.X, l.To.Y));
                        }
                    }
                    if (path.IsFilled && sub.Commands.Count > 0)
                    {
                        var box = sub.GetBoundingRectangle();
                        if (box is { } bb && bb.Width is > 1.2 and < 9 && bb.Height is > 1.2 and < 9 && Math.Abs(bb.Width - bb.Height) < 1.5)
                            dots.Add(new Point((bb.Left + bb.Right) / 2, (bb.Bottom + bb.Top) / 2));
                    }
                    if (pts.Count < 2) continue;
                    double x0 = pts.Min(p => p.X), x1 = pts.Max(p => p.X), y0 = pts.Min(p => p.Y), y1 = pts.Max(p => p.Y);
                    if (path.IsFilled && y1 - y0 <= 2.5 && x1 - x0 >= 3) { rules.Add(((y0 + y1) / 2, x0, x1)); continue; }
                    if (!path.IsStroked) continue;
                    for (int i = 1; i < pts.Count; i++)
                        if (Math.Abs(pts[i].Y - pts[i - 1].Y) < 0.6 && Math.Abs(pts[i].X - pts[i - 1].X) >= 3)
                            rules.Add(((pts[i].Y + pts[i - 1].Y) / 2, Math.Min(pts[i].X, pts[i - 1].X), Math.Max(pts[i].X, pts[i - 1].X)));
                    if (sub.IsDrawnAsRectangle) { rules.Add((y0, x0, x1)); rules.Add((y1, x0, x1)); }
                }
            }
        }
        catch (Exception) { }
        return rules;
    }

    private static bool StartsList(string text)
    {
        var t = text.TrimStart();
        if (t.Length == 0) return false;
        if (Bullets.Contains(t[0]) && (t.Length == 1 || t[1] == ' ')) return true;
        var first = t.Split(' ')[0];
        // "1." "12)" "a." "b)" "iv."
        return first.Length is >= 2 and <= 5 && first[^1] is '.' or ')' && (first[..^1].All(char.IsDigit) || first.Length <= 4 && first[..^1].All(char.IsLetter));
    }

    private static TextAlignment Alignment(PdfTextBlock b, Rect crop)
    {
        var lines = b.Lines;
        if (lines.Count == 1)
        {
            var center = (lines[0].Left + lines[0].Right) / 2;
            var pageCenter = crop.Left + crop.Width / 2;
            return Math.Abs(center - pageCenter) < 3 && lines[0].Right - lines[0].Left < crop.Width * 0.7 && lines[0].Left > crop.Left + crop.Width * 0.12
                ? TextAlignment.Center : TextAlignment.Left;
        }
        double tol = Math.Max(1.0, b.Size * 0.15);
        var rest = lines.Skip(1).ToList();
        bool lefts = rest.All(l => Math.Abs(l.Left - rest[0].Left) < tol);
        bool rights = lines.Take(lines.Count - 1).All(l => Math.Abs(l.Right - lines[0].Right) < tol);
        bool centres = lines.All(l => Math.Abs((l.Left + l.Right) / 2 - (lines[0].Left + lines[0].Right) / 2) < tol);
        if (lefts && rights && lines.Count > 2) return TextAlignment.Justify;
        if (lefts) return TextAlignment.Left;
        if (centres) return TextAlignment.Center;
        if (lines.All(l => Math.Abs(l.Right - lines[0].Right) < tol)) return TextAlignment.Right;
        return TextAlignment.Left;
    }

    /// <summary>Why a letter's text isn't trustworthy Unicode (null = fine).</summary>
    private static string Undecodable(string text)
    {
        if (text.Length == 0) return "no Unicode for a glyph";
        foreach (var ch in text)
        {
            if (ch is '�') return "unknown characters";
            if (ch >= '' && ch <= '') return "private-use characters";
            if (char.IsControl(ch) && ch is not ('\t' or '\n' or '\r')) return "control characters";
            if (char.IsSurrogate(ch)) continue;
        }
        return null;
    }

    /// <summary>Text that is mostly symbols nobody types: a font without a usable ToUnicode map.</summary>
    private static bool Garbled(string text)
    {
        int odd = 0, total = 0;
        foreach (var ch in text)
        {
            if (ch == ' ') continue;
            total++;
            var cat = char.GetUnicodeCategory(ch);
            if (char.IsLetterOrDigit(ch) || char.IsPunctuation(ch) || cat is UnicodeCategory.MathSymbol or UnicodeCategory.CurrencySymbol or UnicodeCategory.OtherSymbol
                    or UnicodeCategory.ModifierSymbol or UnicodeCategory.SpaceSeparator) continue;
            odd++;
        }
        return total > 0 && odd > total * 0.3;
    }

    private static Color ColorOf(IColor c)
    {
        if (c == null) return Colors.Black;
        try
        {
            var (r, g, b) = c.ToRGBValues();
            return Color.FromRgb((byte)Math.Round(Math.Clamp(r, 0, 1) * 255), (byte)Math.Round(Math.Clamp(g, 0, 1) * 255), (byte)Math.Round(Math.Clamp(b, 0, 1) * 255));
        }
        catch (Exception) { return Colors.Black; }
    }
}
