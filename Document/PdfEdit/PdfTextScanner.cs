using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfLimits = OpenPage.Document.Pdf.PdfLimits;
using PdfLimitException = OpenPage.Document.Pdf.PdfLimitException;

namespace OpenPage.Document.PdfEdit;

/*
 * Interprets the text operators of a page's content stream (ISO 32000-1 9.3 text state, 9.4 text objects): BT/ET, Tf, Tm,
 * Td, TD, T*, TL, Tc, Tw, Tz, Ts, Tr, q/Q, cm, Tj, TJ, ' and ", following Form XObjects (Do). Every glyph shown gets a
 * GlyphRef in content order - the order PdfPig produces its letters in - with the operator, string element and byte
 * range that drew it, the text state, its width (the font's /Widths or CIDFont /W) and its origin. PdfTextBlocks.cs pairs
 * glyph i with PdfPig letter i (the counts must agree, else the page's text isn't editable) and PdfEditWriter.cs rewrites
 * the operators that drew removed glyphs.
 * Codes are split by the font's encoding: one byte for simple fonts and Type 3, two for Type 0 with Identity-H/V or a UCS-2
 * / UTF-16 CMap, and the codespace ranges of an embedded CMap; other predefined CMaps (mixed-byte CJK encodings) aren't
 * supported (Problem is set).
 */
public sealed class PdfFontInfo
{
    public string ResourceName;
    public string BaseFont = "";
    public string Subtype = "";
    public bool Type3;
    public bool Vertical;
    /// <summary>Codespace ranges (byte length, low, high); null = one byte per code.</summary>
    public List<(int Len, uint Lo, uint Hi)> CodeSpaces;
    public bool Unsupported;
    /// <summary>Glyph widths in thousandths of text space (code → width); null when the font has no width table.</summary>
    public Dictionary<int, double> Widths;
    public double DefaultWidth = double.NaN;
    /// <summary>Code → width scale (1/1000, or the Type 3 FontMatrix).</summary>
    public double WidthScale = 0.001;
    public bool IdentityCid;
    public bool FlagBold, FlagItalic;
    /// <summary>Family name from the embedded TrueType/OpenType font's name table (e.g. "Calibri" behind "CIDFont+F1",
    /// the names Microsoft Print to PDF writes); null when there is none.</summary>
    public string EmbeddedFamily;
    public bool EmbeddedBold, EmbeddedItalic;

    /// <summary>The best name to map to an installed font: the embedded family when the PDF's name says nothing.</summary>
    public string MappingName(string pdfName)
    {
        var bare = Pdf.PdfFontMap.StripSubset(pdfName ?? "");
        bool generic = bare.Length == 0 || Type3 || Regex.IsMatch(bare, @"^(CIDFont\+)?F\d+$|^CIDFont|^Type3$|^T3Font", RegexOptions.IgnoreCase);
        if (generic && EmbeddedFamily != null) return EmbeddedFamily + (EmbeddedBold ? ",Bold" : "") + (EmbeddedItalic ? (EmbeddedBold ? "Italic" : ",Italic") : "");
        if (generic && BaseFont.Length > 0 && !Regex.IsMatch(Pdf.PdfFontMap.StripSubset(BaseFont), @"^(CIDFont\+)?F\d+$|^CIDFont", RegexOptions.IgnoreCase)) return BaseFont;
        return pdfName;
    }

    public int NextCode(byte[] s, int pos, out int length)
    {
        if (CodeSpaces == null) { length = 1; return s[pos]; }
        uint code = 0;
        for (int len = 1; len <= 4 && pos + len <= s.Length; len++)
        {
            code = (code << 8) | s[pos + len - 1];
            foreach (var (l, lo, hi) in CodeSpaces)
                if (l == len && code >= lo && code <= hi) { length = len; return (int)code; }
        }
        // no range matched: the shortest range length (ISO 32000-1 9.7.6.3)
        length = Math.Max(1, Math.Min(CodeSpaces.Min(c => c.Len), s.Length - pos));
        code = 0;
        for (int k = 0; k < length; k++) code = (code << 8) | s[pos + k];
        return (int)code;
    }

    /// <summary>Width of a code in text space units per unit font size (w0), NaN when unknown.</summary>
    public double W0(int code)
    {
        if (Widths != null && Widths.TryGetValue(code, out var w)) return w * WidthScale;
        return double.IsNaN(DefaultWidth) ? double.NaN : DefaultWidth * WidthScale;
    }
}

public sealed class GlyphRef
{
    public int Index;
    public int OpIndex;
    /// <summary>String element of the operator (TJ array index; 0 for Tj ' ").</summary>
    public int Element;
    public int ByteOffset, ByteLength;
    public int Code;
    /// <summary>Single-byte code 32: word spacing applies.</summary>
    public bool WordSpace;
    public double W0;
    public int FormDepth;
    /// <summary>The page content operator that drew it (for a glyph inside a form: the form's Do).</summary>
    public int TopOp;
    public PdfFontInfo Font;
    public double Tfs, Tc, Tw, Th, Rise;
    public int Tr;
    /// <summary>Tm × CTM when the glyph is drawn (its origin is (0, Rise) through it).</summary>
    public Matrix TextToUser;
    public bool PositionKnown;

    public Point Origin => TextToUser.Transform(new Point(0, Rise));
    /// <summary>Length of the text-space x unit in user space.</summary>
    public double XScale => Math.Sqrt(TextToUser.M11 * TextToUser.M11 + TextToUser.M12 * TextToUser.M12);
    /// <summary>Upright text on a horizontal baseline (a shear - synthetic italic - is allowed).</summary>
    public bool Horizontal => Math.Abs(TextToUser.M12) < 1e-6 * Math.Max(1, Math.Abs(TextToUser.M11)) && TextToUser.M11 > 0 && TextToUser.M22 > 0;
    /// <summary>Slanted by the text matrix (synthetic oblique, as Chromium prints italics of fonts without one).</summary>
    public bool Sheared => Math.Abs(TextToUser.M21) > 0.1 * Math.Abs(TextToUser.M22);
}

public sealed class PageGlyphMap
{
    public byte[] Content;
    public List<ContentOp> Ops;
    public List<GlyphRef> Glyphs = new();
    /// <summary>Why the page's glyphs can't be paired with PdfPig's letters (null = fine).</summary>
    public string Problem;
    public bool HasForms;
    /// <summary>While scanning: the page content operator being run.</summary>
    internal int TopOp;
}

public static class PdfTextScanner
{
    private sealed class GState
    {
        public Matrix Ctm = Matrix.Identity;
        public double Tc, Tw, Th = 1, TL, Tfs, Rise;
        public int Tr;
        public PdfFontInfo Font;
        public GState Clone() => (GState)MemberwiseClone();
    }

    /// <summary>The decoded, concatenated content streams of a page (a newline between streams). PdfLimitException when
    /// they decode to more than PdfLimits.MaxContentBytes together (each is measured before it is decoded).</summary>
    public static byte[] PageContent(PdfPage page)
    {
        var parts = new List<byte[]>();
        var contents = page.Elements["/Contents"];
        long total = 0;
        foreach (var item in Items(contents))
            if (Resolve(item) is PdfDictionary { Stream: not null } d)
            {
                var part = PdfLimits.Unfiltered(d, Math.Max(0, PdfLimits.MaxContentBytes - total)) ?? Array.Empty<byte>();
                total += part.LongLength + 1;
                if (total > PdfLimits.MaxContentBytes) throw new PdfLimitException("page content too large");
                parts.Add(part);
            }
        var all = new byte[Math.Max(0, total)];
        int at = 0;
        foreach (var p in parts)
        {
            Buffer.BlockCopy(p, 0, all, at, p.Length);
            at += p.Length;
            all[at++] = 10;
        }
        return all;
    }

    private static IEnumerable<PdfItem> Items(PdfItem item)
    {
        var resolved = Resolve(item);
        if (resolved is PdfArray a) foreach (var e in a.Elements) yield return e;
        else if (resolved != null) yield return resolved;
    }

    internal static PdfItem Resolve(PdfItem item) => item is PdfReference r ? r.Value : item;

    public static PageGlyphMap Scan(PdfPage page)
    {
        var map = new PageGlyphMap { Content = PageContent(page) };
        map.Ops = PdfContentLexer.Parse(map.Content);
        var resources = Resolve(page.Elements["/Resources"]) as PdfDictionary;
        var fonts = new Dictionary<PdfDictionary, PdfFontInfo>(ReferenceEqualityComparer.Instance);
        try { Run(map, map.Ops, resources, Matrix.Identity, 0, fonts, new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance)); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { map.Problem ??= "content stream: " + ex.Message; }
        return map;
    }

    private static void Run(PageGlyphMap map, List<ContentOp> ops, PdfDictionary resources, Matrix baseCtm, int depth,
                            Dictionary<PdfDictionary, PdfFontInfo> fonts, HashSet<PdfDictionary> forms)
    {
        var gs = new GState { Ctm = baseCtm };
        var stack = new Stack<GState>();
        Matrix tm = Matrix.Identity, tlm = Matrix.Identity;
        bool known = true;
        for (int oi = 0; oi < ops.Count; oi++)
        {
            var op = ops[oi];
            if (depth == 0) map.TopOp = oi;
            switch (op.Op)
            {
                case "q": stack.Push(gs.Clone()); break;
                case "Q": if (stack.Count > 0) gs = stack.Pop(); break;
                case "cm":
                    if (op.Operands.Count >= 6) gs.Ctm = Matrix.Multiply(new Matrix(op.Num(0), op.Num(1), op.Num(2), op.Num(3), op.Num(4), op.Num(5)), gs.Ctm);
                    break;
                case "BT": tm = tlm = Matrix.Identity; known = true; break;
                case "ET": break;
                case "Tc": gs.Tc = op.Num(0); break;
                case "Tw": gs.Tw = op.Num(0); break;
                case "Tz": gs.Th = op.Num(0) / 100; break;
                case "TL": gs.TL = op.Num(0); break;
                case "Ts": gs.Rise = op.Num(0); break;
                case "Tr": gs.Tr = (int)op.Num(0); break;
                case "Tf":
                    gs.Tfs = op.Num(1);
                    gs.Font = op.Operands.Count > 0 && op.Operands[0] is ContentName fn ? FontFor(resources, fn.Name, fonts) : null;
                    if (gs.Font == null) map.Problem ??= "missing font " + (op.Operands.Count > 0 ? op.Operands[0] : "?");
                    break;
                case "Td":
                    tlm = Matrix.Multiply(new Matrix(1, 0, 0, 1, op.Num(0), op.Num(1)), tlm); tm = tlm; known = true;
                    break;
                case "TD":
                    gs.TL = -op.Num(1);
                    tlm = Matrix.Multiply(new Matrix(1, 0, 0, 1, op.Num(0), op.Num(1)), tlm); tm = tlm; known = true;
                    break;
                case "Tm":
                    if (op.Operands.Count >= 6) { tlm = tm = new Matrix(op.Num(0), op.Num(1), op.Num(2), op.Num(3), op.Num(4), op.Num(5)); known = true; }
                    break;
                case "T*":
                    tlm = Matrix.Multiply(new Matrix(1, 0, 0, 1, 0, -gs.TL), tlm); tm = tlm; known = true;
                    break;
                case "Tj":
                case "'":
                case "\"":
                {
                    if (op.Op != "Tj")
                    {
                        if (op.Op == "\"" && op.Operands.Count >= 3) { gs.Tw = op.Num(0); gs.Tc = op.Num(1); }
                        tlm = Matrix.Multiply(new Matrix(1, 0, 0, 1, 0, -gs.TL), tlm); tm = tlm; known = true;
                    }
                    if (op.Operands.Count > 0 && op.Operands[^1] is ContentString s) Show(map, s.Bytes, oi, 0, gs, ref tm, ref known, depth);
                    break;
                }
                case "TJ":
                    if (op.Operands.Count > 0 && op.Operands[0] is List<object> arr)
                        for (int e = 0; e < arr.Count; e++)
                        {
                            if (arr[e] is ContentString str) Show(map, str.Bytes, oi, e, gs, ref tm, ref known, depth);
                            else if (arr[e] is double adj)
                                tm = Matrix.Multiply(new Matrix(1, 0, 0, 1, -adj / 1000 * gs.Tfs * gs.Th, 0), tm);
                        }
                    break;
                case "Do":
                    if (op.Operands.Count > 0 && op.Operands[0] is ContentName xn) RunForm(map, resources, xn.Name, gs, depth, fonts, forms);
                    break;
            }
        }
    }

    private static void RunForm(PageGlyphMap map, PdfDictionary resources, string name, GState gs, int depth,
                                Dictionary<PdfDictionary, PdfFontInfo> fonts, HashSet<PdfDictionary> forms)
    {
        var xobjects = Resolve(resources?.Elements["/XObject"]) as PdfDictionary;
        if (Resolve(xobjects?.Elements["/" + name]) is not PdfDictionary x || x.Elements.GetName("/Subtype") != "/Form" || x.Stream == null) return;
        if (depth > 10 || !forms.Add(x)) { map.Problem ??= "nested form"; return; }
        map.HasForms = true;
        try
        {
            var matrix = Matrix.Identity;
            if (Resolve(x.Elements["/Matrix"]) is PdfArray m && m.Elements.Count == 6)
                matrix = new Matrix(Number(m.Elements[0]), Number(m.Elements[1]), Number(m.Elements[2]), Number(m.Elements[3]), Number(m.Elements[4]), Number(m.Elements[5]));
            var formResources = Resolve(x.Elements["/Resources"]) as PdfDictionary ?? resources;
            var ops = PdfContentLexer.Parse(PdfLimits.Unfiltered(x, PdfLimits.MaxContentBytes) ?? Array.Empty<byte>());
            Run(map, ops, formResources, Matrix.Multiply(matrix, gs.Ctm), depth + 1, fonts, forms);
        }
        finally { forms.Remove(x); }
    }

    private static void Show(PageGlyphMap map, byte[] bytes, int opIndex, int element, GState gs, ref Matrix tm, ref bool known, int depth)
    {
        var font = gs.Font;
        if (font == null) { map.Problem ??= "text without a font"; return; }
        if (font.Unsupported) map.Problem ??= "unsupported encoding in " + font.BaseFont;
        int pos = 0;
        while (pos < bytes.Length)
        {
            int code = font.NextCode(bytes, pos, out var len);
            var w0 = font.W0(code);
            bool wordSpace = len == 1 && code == 32;
            var g = new GlyphRef
            {
                Index = map.Glyphs.Count, OpIndex = depth == 0 ? opIndex : -1, TopOp = map.TopOp, Element = element, ByteOffset = pos, ByteLength = len, Code = code,
                WordSpace = wordSpace, W0 = w0, FormDepth = depth, Font = font, Tfs = gs.Tfs, Tc = gs.Tc, Tw = gs.Tw, Th = gs.Th, Rise = gs.Rise,
                Tr = gs.Tr, TextToUser = Matrix.Multiply(tm, gs.Ctm), PositionKnown = known,
            };
            map.Glyphs.Add(g);
            if (double.IsNaN(w0)) known = false;
            else
            {
                var tx = (w0 * gs.Tfs + gs.Tc + (wordSpace ? gs.Tw : 0)) * gs.Th;
                tm = Matrix.Multiply(new Matrix(1, 0, 0, 1, tx, 0), tm);
            }
            pos += len;
        }
    }

    private static double Number(PdfItem item) => Resolve(item) switch
    {
        PdfInteger i => i.Value,
        PdfReal r => r.Value,
        PdfLongInteger l => l.Value,
        _ => 0,
    };

    private static PdfFontInfo FontFor(PdfDictionary resources, string name, Dictionary<PdfDictionary, PdfFontInfo> cache)
    {
        var fontDict = Resolve(resources?.Elements["/Font"]) as PdfDictionary;
        if (Resolve(fontDict?.Elements["/" + name]) is not PdfDictionary f) return null;
        if (cache.TryGetValue(f, out var hit)) return hit;
        var info = ReadFont(f, name);
        cache[f] = info;
        return info;
    }

    /// <summary>Widths one /W array may set (all of them: twice the 65536 CIDs).</summary>
    internal const long MaxWidthEntries = 2 * 65536;

    private static PdfFontInfo ReadFont(PdfDictionary f, string name)
    {
        var info = new PdfFontInfo
        {
            ResourceName = name,
            Subtype = f.Elements.GetName("/Subtype") ?? "",
            BaseFont = (f.Elements.GetName("/BaseFont") ?? "").TrimStart('/'),
        };
        info.Type3 = info.Subtype == "/Type3";
        PdfDictionary descriptor;
        if (info.Subtype == "/Type0")
        {
            var enc = Resolve(f.Elements["/Encoding"]);
            if (enc is PdfName en)
            {
                var e = en.Value.TrimStart('/');
                info.Vertical = e.EndsWith("-V");
                if (e is "Identity-H" or "Identity-V") { info.CodeSpaces = new() { (2, 0, 0xFFFF) }; info.IdentityCid = true; }
                else if (Regex.IsMatch(e, "UCS2|UTF16")) info.CodeSpaces = new() { (2, 0, 0xFFFF) };
                else { info.Unsupported = true; info.CodeSpaces = new() { (2, 0, 0xFFFF) }; }
            }
            else if (enc is PdfDictionary { Stream: not null } cmap)
            {
                byte[] cmapBytes;
                try { cmapBytes = PdfLimits.Unfiltered(cmap, PdfLimits.MaxCMapBytes); }
                catch (PdfLimitException) { cmapBytes = null; } // treated as unsupported below
                info.CodeSpaces = CodeSpaceRanges(cmapBytes);
                if (info.CodeSpaces.Count == 0) { info.Unsupported = true; info.CodeSpaces = new() { (2, 0, 0xFFFF) }; }
                info.Vertical = cmap.Elements.GetInteger("/WMode") == 1;
            }
            else { info.Unsupported = true; info.CodeSpaces = new() { (2, 0, 0xFFFF) }; }
            var descendants = Resolve(f.Elements["/DescendantFonts"]) as PdfArray;
            var cid = descendants != null && descendants.Elements.Count > 0 ? Resolve(descendants.Elements[0]) as PdfDictionary : null;
            descriptor = Resolve(cid?.Elements["/FontDescriptor"]) as PdfDictionary;
            if (cid != null && info.IdentityCid)
            {
                info.DefaultWidth = cid.Elements.ContainsKey("/DW") ? Number(cid.Elements["/DW"]) : 1000;
                info.Widths = new Dictionary<int, double>();
                if (Resolve(cid.Elements["/W"]) is PdfArray w)
                {
                    // CIDs are 0..65535 (Identity-H), so widths outside are ignored and the whole array may set at most
                    // MaxWidthEntries widths: overlapping ranges repeated many times can't cost billions of steps
                    var items = w.Elements.Select(Resolve).ToList();
                    long budget = MaxWidthEntries;
                    for (int i = 0; i < items.Count && budget > 0;)
                    {
                        if (i + 1 < items.Count && items[i + 1] is PdfArray list)
                        {
                            long c0 = (long)Number(items[i]);
                            for (int k = 0; k < list.Elements.Count && budget > 0; k++, budget--)
                                if (c0 + k is >= 0 and <= 0xFFFF) info.Widths[(int)(c0 + k)] = Number(list.Elements[k]);
                            i += 2;
                        }
                        else if (i + 2 < items.Count)
                        {
                            long c0 = Math.Max(0, (long)Number(items[i])), c1 = Math.Min(0xFFFF, (long)Number(items[i + 1]));
                            var width = Number(items[i + 2]);
                            for (long c = c0; c <= c1 && budget > 0; c++, budget--) info.Widths[(int)c] = width;
                            i += 3;
                        }
                        else break;
                    }
                }
            }
        }
        else
        {
            descriptor = Resolve(f.Elements["/FontDescriptor"]) as PdfDictionary;
            if (Resolve(f.Elements["/Widths"]) is PdfArray widths)
            {
                int first = f.Elements.GetInteger("/FirstChar");
                info.Widths = new Dictionary<int, double>();
                for (int i = 0; i < widths.Elements.Count && i < 65536; i++) info.Widths[first + i] = Number(widths.Elements[i]);
                info.DefaultWidth = descriptor != null && descriptor.Elements.ContainsKey("/MissingWidth") ? Number(descriptor.Elements["/MissingWidth"]) : 0;
            }
            if (info.Type3 && Resolve(f.Elements["/FontMatrix"]) is PdfArray fm && fm.Elements.Count == 6) info.WidthScale = Number(fm.Elements[0]);
        }
        if (descriptor != null)
        {
            try
            {
                var file = Resolve(descriptor.Elements["/FontFile2"]) as PdfDictionary ?? Resolve(descriptor.Elements["/FontFile3"]) as PdfDictionary;
                if (file?.Stream != null) (info.EmbeddedFamily, info.EmbeddedBold, info.EmbeddedItalic) = SfntNames(PdfLimits.Unfiltered(file, PdfLimits.MaxFontFileBytes));
            }
            catch (Exception) { }
            // Type 3 fonts have no /BaseFont; Chromium (Skia) names the original font in the descriptor
            if (info.BaseFont.Length == 0) info.BaseFont = (descriptor.Elements.GetName("/FontName") ?? "").TrimStart('/');
            var flags = descriptor.Elements.GetInteger("/Flags");
            info.FlagItalic = (flags & 64) != 0;
            info.FlagBold = (flags & (1 << 18)) != 0 || descriptor.Elements.ContainsKey("/FontWeight") && Number(descriptor.Elements["/FontWeight"]) >= 600;
        }
        return info;
    }

    /// <summary>Family (name ID 1, or 16) and bold/italic (name ID 2) from an sfnt font's name table; null family when absent.</summary>
    private static (string, bool, bool) SfntNames(byte[] font)
    {
        if (font == null || font.Length < 12) return (null, false, false);
        int U16(int o) => o + 1 < font.Length ? font[o] << 8 | font[o + 1] : 0;
        long U32(int o) => o + 3 < font.Length ? (long)font[o] << 24 | (long)font[o + 1] << 16 | (long)font[o + 2] << 8 | font[o + 3] : 0;
        int tables = U16(4);
        int nameAt = -1;
        for (int i = 0; i < tables && 12 + i * 16 + 16 <= font.Length; i++)
        {
            int rec = 12 + i * 16;
            if (font[rec] == 'n' && font[rec + 1] == 'a' && font[rec + 2] == 'm' && font[rec + 3] == 'e') nameAt = (int)U32(rec + 8);
        }
        if (nameAt < 0 || nameAt + 6 > font.Length) return (null, false, false);
        int count = U16(nameAt + 2), strings = nameAt + U16(nameAt + 4);
        string family = null, typo = null, sub = null;
        for (int i = 0; i < count; i++)
        {
            int r = nameAt + 6 + i * 12;
            if (r + 12 > font.Length) break;
            int platform = U16(r), id = U16(r + 6), len = U16(r + 8), off = strings + U16(r + 10);
            if (off + len > font.Length || id is not (1 or 2 or 16)) continue;
            string text = platform is 0 or 3 ? Encoding.BigEndianUnicode.GetString(font, off, len) : platform == 1 ? Encoding.Latin1.GetString(font, off, len) : null;
            if (string.IsNullOrWhiteSpace(text)) continue;
            if (id == 1 && (family == null || platform == 3)) family = text;
            else if (id == 16 && (typo == null || platform == 3)) typo = text;
            else if (id == 2 && (sub == null || platform == 3)) sub = text;
        }
        var name = typo ?? family;
        var style = sub ?? "";
        return (name?.Trim(), Regex.IsMatch(style, "bold|black|heavy", RegexOptions.IgnoreCase), Regex.IsMatch(style, "italic|oblique", RegexOptions.IgnoreCase));
    }

    /// <summary>begincodespacerange &lt;lo&gt; &lt;hi&gt; ... endcodespacerange of an embedded CMap. A plain forward scan
    /// (linear in the CMap's length; a lazy regex over a hostile CMap with many unclosed blocks was quadratic).</summary>
    internal static List<(int, uint, uint)> CodeSpaceRanges(byte[] cmap)
    {
        var list = new List<(int, uint, uint)>();
        if (cmap == null) return list;
        var span = cmap.AsSpan();
        ReadOnlySpan<byte> begin = "begincodespacerange"u8, end = "endcodespacerange"u8;
        int at = 0;
        while (list.Count < 256)
        {
            int b = span[at..].IndexOf(begin);
            if (b < 0) break;
            int start = at + b + begin.Length;
            int e = span[start..].IndexOf(end);
            if (e < 0) break; // no end after this block: no later block can have one either
            var block = span.Slice(start, e);
            at = start + e + end.Length;
            // pairs of hex strings <lo> <hi>
            string pending = null;
            for (int i = 0; i < block.Length && list.Count < 256; i++)
            {
                if (block[i] != '<') { if (!IsWhite(block[i])) pending = null; continue; }
                int close = block[(i + 1)..].IndexOf((byte)'>');
                if (close < 0) break;
                var hex = block.Slice(i + 1, close);
                i += close + 1;
                string h = IsHex(hex) ? Encoding.ASCII.GetString(hex) : null;
                if (h == null) { pending = null; continue; }
                if (pending == null) { pending = h; continue; }
                var lo = pending;
                pending = null;
                if (lo.Length != h.Length || lo.Length > 8 || lo.Length == 0 || lo.Length % 2 != 0) continue;
                list.Add((lo.Length / 2, Convert.ToUInt32(lo, 16), Convert.ToUInt32(h, 16)));
            }
        }
        return list;

        static bool IsWhite(byte c) => c is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n' or (byte)'\f' or 0;
        static bool IsHex(ReadOnlySpan<byte> s)
        {
            if (s.Length == 0 || s.Length > 8) return false;
            foreach (var c in s) if (!(c is >= (byte)'0' and <= (byte)'9' or >= (byte)'a' and <= (byte)'f' or >= (byte)'A' and <= (byte)'F')) return false;
            return true;
        }
    }
}
