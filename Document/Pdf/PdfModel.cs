namespace OpenPage.Document.Pdf;

/*
 * Intermediate model of a converted PDF (PDF import, Document/PdfReader.cs). PdfAnalyzer fills it on a worker thread
 * from PdfPig's page content; PdfReader.Build turns it into WPF objects on the UI thread. Plain data, no WPF types.
 * Coordinates are PDF points (1/72 in) measured from the top-left corner of the page (PDF's own origin is bottom-left).
 */

internal enum PdfAlign { Left, Center, Right, Justify }

internal enum PdfListKind { None, Bullet, Decimal, LowerLatin, UpperLatin, LowerRoman, UpperRoman }

/// <summary>
/// Character formatting of a run. Rgb is 0xRRGGBB; Script: 1 superscript, -1 subscript. For superscript / subscript runs
/// SizePt is the size of the text they belong to (Word's w:sz; the run is drawn smaller, Formatting.ScriptScale).
/// </summary>
internal sealed record PdfRunStyle(string Font, bool Bold, bool Italic, double SizePt, int Rgb, int Script, bool Underline, bool Strike);

internal sealed class PdfRun
{
    public string Text;
    public PdfRunStyle Style;
}

/// <summary>A letter group of one word with one style (before superscript/underline are known).</summary>
internal sealed class PdfPart
{
    public string Text;
    public string Font;
    public bool Bold, Italic;
    public double SizePt, Baseline;
    public int Rgb;
    public int Script;
    public double BaseSizePt; // superscript / subscript: the line's main size
}

internal sealed class PdfWord
{
    public string Text;
    public double X0, X1, Y0, Y1, Baseline, SizePt;
    public List<PdfPart> Parts = new();
    public bool Underline, Strike;
    public int Seq; // text-showing operation that drew its first letter (PdfPig Letter.TextSequence): painting order
    public double CenterX => (X0 + X1) / 2;
    public double CenterY => (Y0 + Y1) / 2;
}

internal sealed class PdfLine
{
    public List<PdfWord> Words = new();
    public double X0, X1, Y0, Y1, Baseline, SizePt;
    public string Font;
    public bool AllBold;
    /// <summary>Text column the line belongs to (NaN = the page margins).</summary>
    public double ColL = double.NaN, ColR = double.NaN;
    public int Page;

    public string Text => string.Join(" ", Words.Select(w => w.Text));

    public void Measure()
    {
        Words.Sort((a, b) => a.X0.CompareTo(b.X0));
        X0 = Words.Min(w => w.X0); X1 = Words.Max(w => w.X1);
        Y0 = Words.Min(w => w.Y0); Y1 = Words.Max(w => w.Y1);
        // dominant size by letter count, its baseline; superscript / subscript parts are relative to them
        var parts = Words.SelectMany(w => w.Parts).ToList();
        var bySize = parts.GroupBy(p => Math.Round(p.SizePt * 2) / 2).OrderByDescending(g => g.Sum(p => p.Text.Length)).ThenByDescending(g => g.Key).First();
        SizePt = bySize.Key;
        var bases = bySize.Select(p => p.Baseline).OrderBy(b => b).ToList();
        Baseline = bases[bases.Count / 2];
        foreach (var p in parts)
        {
            p.Script = 0;
            p.BaseSizePt = SizePt;
            var rise = Baseline - p.Baseline; // raised > 0 (top-down coordinates)
            if (p.SizePt < SizePt * 0.9)
            {
                // smaller text off the baseline: Word ~65 %, LibreOffice 58 %, browsers 83 % (font-size: smaller), raised
                // ~33 % / lowered ~10-20 % of the main size, by a moved text matrix or by text rise (Ts)
                if (rise > SizePt * 0.15) p.Script = 1;
                else if (rise < -SizePt * 0.08) p.Script = -1;
            }
            else if (Math.Abs(rise) >= SizePt * 0.25 && Math.Abs(rise) <= SizePt * 0.55 && p.Text.Length <= 3 && parts.Count > 1)
                p.Script = Math.Sign(rise); // a few letters of the same size, raised / lowered by text rise
        }
        Font = parts.GroupBy(p => p.Font).OrderByDescending(g => g.Sum(p => p.Text.Length)).First().Key;
        AllBold = parts.All(p => p.Bold || p.Text.All(c => !char.IsLetterOrDigit(c)));
    }
}

internal abstract class PdfItem
{
    public int Page;
    public bool PageBreakBefore;
}

internal sealed class PdfParagraph : PdfItem
{
    public List<PdfLine> Lines = new();
    public List<PdfRun> Runs = new();
    public PdfAlign Align;
    public double LeftIndentPt, FirstIndentPt, SpaceBeforePt, LineSpacingPt, SizePt;
    public string Font;
    public bool AllBold;
    public int HeadingLevel; // 1-3, 0 = body text
    public PdfListKind ListKind;
    public int ListNumber = 1, ListLevel;
    public string Marker;    // list marker text ("•", "3.", "b)") taken off the first line
    public double MarkerX, TextLeft;
    public List<PdfImage> Floats = new(); // pictures wrapped by this paragraph's text (anchored where the text beside them starts)
    public Dictionary<PdfWord, int> WordStarts = new(); // offset of each word in Text (BuildRuns)
    public double ColL, ColR;

    public string Text => string.Concat(Runs.Select(r => r.Text));
    public PdfLine First => Lines[0];
    public PdfLine Last => Lines[^1];
}

internal sealed class PdfCell
{
    public int Row, Col, RowSpan = 1, ColSpan = 1;
    public int? Fill; // 0xRRGGBB shading
    public List<PdfLine> Lines = new();
    public List<PdfParagraph> Paragraphs = new();
}

internal sealed class PdfTable : PdfItem
{
    public double X0, X1, Y0, Y1;
    public double[] Xs, Ys; // grid lines
    public List<PdfCell> Cells = new();
    public int Rows => Ys.Length - 1;
    public int Cols => Xs.Length - 1;
}

internal sealed class PdfImage : PdfItem
{
    public byte[] Bytes;
    public string ContentType;
    public double X0, X1, Y0, Y1;
    public double WidthPt => X1 - X0;
    public double HeightPt => Y1 - Y0;
    public PdfAlign Align;
    public double IndentPt, SpaceBeforePt;
    public string WrapSide; // "left" / "right" when text flows beside it, else null (in line)
    public bool Scanned;    // the page's only content
    // wrapped pictures: horizontal alignment to the margins ("left" / "right" / "center", null = at X0 on the page), the
    // gap to the text beside it, and where that text starts (its first word; AnchorChar = offset in the paragraph's text)
    public string HAlign;
    public double GapPt;
    public PdfWord AnchorWord;
    public int AnchorChar;
}

/// <summary>One path command in page points (top-left origin): 'M' / 'L' (1 point), 'C' (3 points), 'Z'.</summary>
internal readonly record struct PdfCmd(char Op, double[] P);

/// <summary>A visible vector path of a page (ISO 32000-1 8.5) with its paint (ISO 32000-1 8.4.3 line style).</summary>
internal sealed class PdfVector
{
    public List<PdfCmd> Cmds = new();
    public int? Stroke, Fill;           // 0xRRGGBB, null = not painted
    public double WidthPt = 1;
    public double[] Dash;               // dash array in points (null = solid)
    public int Cap, Join;               // ISO 32000 values: cap 0 butt / 1 round / 2 square; join 0 miter / 1 round / 2 bevel
    public bool EvenOdd;
    public bool WhiteOnly;              // white fill, no stroke: only drawn inside a dense drawing
    public int Order;                   // painting order on the page
    public double X0, Y0, X1, Y1;

    public void Measure()
    {
        var xs = Cmds.SelectMany(c => c.P.Where((_, i) => i % 2 == 0)).ToList();
        var ys = Cmds.SelectMany(c => c.P.Where((_, i) => i % 2 == 1)).ToList();
        if (xs.Count == 0) return;
        X0 = xs.Min(); X1 = xs.Max(); Y0 = ys.Min(); Y1 = ys.Max();
    }
}

/// <summary>Text drawn into a dense drawing's picture (it isn't in the text flow).</summary>
internal sealed record PdfDrawingText(string Text, double X, double XEnd, double Baseline, string Font, bool Bold, bool Italic, double SizePt, int Rgb);

/// <summary>
/// A floating object at an absolute place on a PDF page: one vector path as an editable shape, a dense drawing (many
/// paths, e.g. a chart) rendered as one picture, or a picture under / over the text (a page background, a picture with
/// text printed on it, a stamp). Anchored to the nearest paragraph of its page (PdfReader.Build).
/// </summary>
internal sealed class PdfFloat
{
    public int Page;
    public PdfVector Vector;            // a shape
    public List<PdfVector> Drawing;     // a dense drawing (picture)
    public PdfImage Image;              // a picture behind / in front of the text
    public List<PdfDrawingText> Texts = new();
    public double X0, Y0, X1, Y1;
    public bool Behind;                 // behind the text (filled shapes, page-size drawings), else in front
    public int Order;
}

/// <summary>The whole converted document.</summary>
internal sealed class PdfDocModel
{
    public double PageWidthPt = 612, PageHeightPt = 792;
    public double MarginL = 72, MarginT = 72, MarginR = 72, MarginB = 72;
    public string BodyFont = "Calibri";
    public double BodySizePt = 11;
    public List<PdfItem> Items = new();
    public List<PdfFloat> Floats = new();
    public double HeaderDistancePt = 36, FooterDistancePt = 36;
    public int Pages, ScannedPages, FailedPages, DroppedGraphics, SkippedImages, RotatedWords, Tables, Images;
    /// <summary>Pixels of the pictures taken so far (capped at DocxLimits.MaxTotalImagePixels, PdfPageAnalyzer.ReadImage).</summary>
    public long ImagePixels;
    public string Title;
    /// <summary>Watermarks the conversion left out (PdfReader.WithoutWatermarks): their descriptions.</summary>
    public List<string> WatermarksLeftOut = new();

    /// <summary>Notes for the message bar ("some graphics could not be converted", ...).</summary>
    public List<string> Notes()
    {
        var notes = new List<string>();
        if (WatermarksLeftOut.Count > 0)
            notes.Add($"Watermark{(WatermarksLeftOut.Count == 1 ? "" : "s")} left out: {string.Join("; ", WatermarksLeftOut)}.");
        if (ScannedPages > 0) notes.Add("This PDF contains scanned pages without text; they were inserted as pictures.");
        if (SkippedImages > 0) notes.Add("Some graphics could not be converted.");
        if (RotatedWords > 0) notes.Add("Rotated text was added as plain paragraphs.");
        if (FailedPages > 0) notes.Add($"{FailedPages} page{(FailedPages == 1 ? "" : "s")} couldn't be read and {(FailedPages == 1 ? "was" : "were")} left out.");
        return notes;
    }
}

/// <summary>The PDF is encrypted and the password (none, or the one given) doesn't open it.</summary>
public sealed class PdfPasswordException : Exception
{
    public bool WrongPassword { get; }
    public PdfPasswordException(bool wrongPassword) : base(wrongPassword ? "The password is incorrect." : "This PDF is protected by a password.") => WrongPassword = wrongPassword;
}
