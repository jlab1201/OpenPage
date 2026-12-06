using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using OpenPage.Document;

namespace OpenPage.Controls;

/// <summary>How tracked changes are shown (Review › Tracking).</summary>
public enum RevisionMarkupMode
{
    /// <summary>Insertions underlined, deletions struck through (author colors), change bars in the left margin.</summary>
    AllMarkup,
    /// <summary>Only the change bars.</summary>
    SimpleMarkup,
}

/*
 * Draws tracked-change markup OVER the editor without touching the document: inserted text gets an underline and
 * deleted text a strike line in the author's color, every changed line a change bar in the left page margin (Word's
 * "All Markup"). Nothing is set on the runs, so the markup can't reach saving, the Phase 2 snapshots, undo, the
 * clipboard or the format painter. Only the visible part of the document is scanned on each render.
 *
 * Also marked with a bar: formatting changes (w:rPrChange in a run's original properties), paragraph-mark revisions
 * (w:ins / w:del in the original w:pPr) and kept-verbatim revision placeholders (moves).
 */
public class RevisionMarkupAdorner : Adorner
{
    private readonly RichTextBox _editor;
    private readonly Func<Rect> _viewport;
    private RevisionMarkupMode _mode = RevisionMarkupMode.AllMarkup;

    public static readonly Color[] AuthorColors =
    {
        Color.FromRgb(0xB7, 0x1C, 0x1C), Color.FromRgb(0x15, 0x65, 0xC0), Color.FromRgb(0x2E, 0x7D, 0x32),
        Color.FromRgb(0x6A, 0x1B, 0x9A), Color.FromRgb(0xE6, 0x51, 0x00), Color.FromRgb(0x00, 0x83, 0x8F),
        Color.FromRgb(0xAD, 0x14, 0x57), Color.FromRgb(0x5D, 0x40, 0x37),
    };

    private static readonly Dictionary<Color, Pen> Pens = new();
    private static readonly Pen BarPen = Frozen(new Pen(new SolidColorBrush(Color.FromRgb(0x60, 0x60, 0x60)), 1.2));

    /// <param name="viewport">The visible part of the editor, in editor coordinates (only that part is drawn).</param>
    public RevisionMarkupAdorner(RichTextBox editor, Func<Rect> viewport) : base(editor)
    {
        _editor = editor;
        _viewport = viewport;
        IsHitTestVisible = false;
    }

    public RevisionMarkupMode Mode
    {
        get => _mode;
        set { _mode = value; InvalidateVisual(); }
    }

    /// <summary>Time the last render took (ms), for the perf check.</summary>
    public double LastRenderMs { get; private set; }

    /// <summary>Lines drawn by the last render: (kind, rect) with kind 'I' insert, 'D' delete, 'B' change bar.</summary>
    public List<(char Kind, Rect Rect)> LastMarks { get; } = new();

    public static Color ColorFor(string author) => AuthorColors[RevisionStore.AuthorIndex(author) % AuthorColors.Length];

    private static Pen PenFor(Color c)
    {
        if (!Pens.TryGetValue(c, out var pen)) Pens[c] = pen = Frozen(new Pen(new SolidColorBrush(c), 1));
        return pen;
    }

    private static Pen Frozen(Pen p)
    {
        p.Freeze();
        return p;
    }

    protected override void OnRender(DrawingContext dc)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        LastMarks.Clear();
        try { Draw(dc); }
        catch (InvalidOperationException) { } // layout not valid yet; the next render draws it
        LastRenderMs = sw.Elapsed.TotalMilliseconds;
    }

    private void Draw(DrawingContext dc)
    {
        var doc = _editor.Document;
        if (doc == null || !_editor.IsLoaded) return;
        var view = _viewport();
        if (view.IsEmpty || view.Height <= 0) return;

        var start = _editor.GetPositionFromPoint(new Point(_editor.Padding.Left + 1, Math.Max(0, view.Top)), true) ?? doc.ContentStart;
        var end = _editor.GetPositionFromPoint(new Point(_editor.ActualWidth - _editor.Padding.Right - 1, view.Bottom), true) ?? doc.ContentEnd;
        start = start.Paragraph?.ContentStart ?? start;
        end = end.Paragraph?.ContentEnd ?? end;
        if (start.CompareTo(end) >= 0) return;

        var barX = Math.Max(4, _editor.Padding.Left - 14);
        var bars = new List<(double Top, double Bottom)>();

        Paragraph lastPara = null;
        foreach (var seg in RevisionOps.Segments(start, end))
        {
            var para = seg.Start.Paragraph;
            if (para != lastPara)
            {
                lastPara = para;
                if (para != null && HasMarkRevision(para) && Line(para.ContentEnd.GetInsertionPosition(LogicalDirection.Backward)) is Rect pr)
                    bars.Add((pr.Top, pr.Bottom));
            }
            if (seg.IsHiddenMarker) continue;
            var info = RevisionStore.Get(seg.Element);
            var formatChange = info == null && seg.Element is Run r && Ooxml.GetOriginalProps(r) is string props && props.Contains("rPrChange");
            var kept = info == null && seg.Element is InlineUIContainer { Child: OpaqueElement { Kind: OpaqueKind.Deleted } };
            if (info == null && !formatChange && !kept) continue;

            foreach (var rect in LineRects(seg.Start, seg.End))
            {
                bars.Add((rect.Top, rect.Bottom));
                if (info == null || _mode != RevisionMarkupMode.AllMarkup) continue;
                var pen = PenFor(ColorFor(info.Author));
                if (info.Kind == RevisionKind.Insert)
                {
                    var y = Snap(rect.Bottom - Math.Max(1.5, rect.Height * 0.12));
                    dc.DrawLine(pen, new Point(rect.Left, y), new Point(rect.Right, y));
                    LastMarks.Add(('I', rect));
                }
                else
                {
                    var y = Snap(rect.Top + rect.Height * 0.56);
                    dc.DrawLine(pen, new Point(rect.Left, y), new Point(rect.Right, y));
                    LastMarks.Add(('D', rect));
                }
            }
        }

        // Change bars: one per line, merged when lines touch.
        bars.Sort();
        double? top = null, bottom = null;
        foreach (var (t, b) in bars)
        {
            if (top != null && t <= bottom + 1) { bottom = Math.Max(bottom.Value, b); continue; }
            Bar();
            top = t;
            bottom = b;
        }
        Bar();

        void Bar()
        {
            if (top == null) return;
            var x = Snap(barX);
            dc.DrawLine(BarPen, new Point(x, top.Value), new Point(x, bottom.Value));
            LastMarks.Add(('B', new Rect(x, top.Value, 0, bottom.Value - top.Value)));
        }
    }

    private static double Snap(double v) => Math.Round(v) + 0.5;

    /// <summary>
    /// Print/PDF/preview copy (a throwaway clone of the document, which keeps the revision keys): with All Markup the
    /// markup becomes real formatting there — inserted text underlined, deleted text struck through, both in the author's
    /// color — since an adorner can't be printed. Never used on the edited document.
    /// </summary>
    public static void ApplyToCopy(FlowDocument copy, RevisionMarkupMode mode)
    {
        if (mode != RevisionMarkupMode.AllMarkup) return;
        foreach (var seg in RevisionOps.Segments(copy.ContentStart, copy.ContentEnd))
        {
            if (seg.Element is not Run run || RevisionStore.Get(run) is not RevisionInfo info) continue;
            var deco = new TextDecorationCollection(run.TextDecorations ?? new TextDecorationCollection());
            deco.Add(info.Kind == RevisionKind.Insert ? TextDecorations.Underline : TextDecorations.Strikethrough);
            run.TextDecorations = deco;
            run.Foreground = new SolidColorBrush(ColorFor(info.Author));
        }
    }

    /// <summary>Paragraph-mark insertion/deletion kept from the file (w:ins / w:del inside the original w:pPr/w:rPr).</summary>
    private static bool HasMarkRevision(Paragraph p) =>
        Ooxml.GetOriginalProps(p) is string props && (props.Contains("<w:ins ") || props.Contains("<w:del ") || props.Contains("pPrChange"));

    private static Rect? Line(TextPointer p)
    {
        if (p == null) return null;
        var r = p.GetCharacterRect(LogicalDirection.Backward);
        return r.IsEmpty || double.IsInfinity(r.Top) ? null : r;
    }

    /// <summary>One rectangle per line that the range [a, b) covers (left edge of a to right edge of the last character).</summary>
    private static IEnumerable<Rect> LineRects(TextPointer a, TextPointer b)
    {
        var guard = 0;
        while (a != null && a.CompareTo(b) < 0 && guard++ < 10000)
        {
            var first = a.GetCharacterRect(LogicalDirection.Forward);
            var nextLine = a.GetLineStartPosition(1);
            TextPointer lineEnd = nextLine == null || nextLine.CompareTo(b) >= 0 ? b : nextLine;
            var last = lineEnd.GetCharacterRect(LogicalDirection.Backward);
            if (!first.IsEmpty && !last.IsEmpty && !double.IsInfinity(first.Top))
            {
                var top = Math.Min(first.Top, last.Top);
                var bottom = Math.Max(first.Bottom, last.Bottom);
                if (Math.Abs(first.Top - last.Top) > first.Height) { top = last.Top; bottom = last.Bottom; } // safety
                var right = Math.Max(first.Left, last.Left);
                if (right - first.Left > 0.5) yield return new Rect(first.Left, top, right - first.Left, bottom - top);
            }
            if (ReferenceEquals(lineEnd, b) || nextLine == null) yield break;
            a = nextLine;
        }
    }
}
