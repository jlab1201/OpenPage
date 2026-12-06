// "Validator compare <original.docx> <roundtrip.docx>": checks that saving a document through OpenPage
// kept everything it does not model (Phase 2 preserve-on-save). Works on the raw part XML (no markup
// compatibility processing), so mc:AlternateContent Choice and Fallback are both counted on both sides.
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;

static class RoundTripCompare
{
    static readonly XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    static readonly XNamespace m = "http://schemas.openxmlformats.org/officeDocument/2006/math";
    static readonly XNamespace wp = "http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing";
    static readonly XNamespace mc = "http://schemas.openxmlformats.org/markup-compatibility/2006";
    static readonly XNamespace r = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    static readonly List<(string Status, string Check, string Detail)> rows = new();
    static void Row(string status, string check, string detail = "") => rows.Add((status, check, detail));
    static void Check(bool ok, string check, string detail = "") => Row(ok ? "PASS" : "FAIL", check, detail);

    // Package parts that must survive byte-for-byte (or canonically identical XML).
    static readonly string[] PreservedTypes =
    {
        "wordprocessingml.header+xml", "wordprocessingml.footer+xml", "wordprocessingml.comments+xml",
        "word.commentsExtended+xml", "word.commentsIds+xml", "word.commentsExtensible+xml",
        "wordprocessingml.commentsExtended+xml", "wordprocessingml.commentsIds+xml", "wordprocessingml.commentsExtensible+xml",
        "wordprocessingml.footnotes+xml", "wordprocessingml.endnotes+xml", "officedocument.theme+xml",
        "wordprocessingml.settings+xml", "wordprocessingml.fontTable+xml", "wordprocessingml.webSettings+xml",
        "wordprocessingml.styles+xml", "wordprocessingml.numbering+xml", // Phase 5: rewritten only when a style or list definition changed
    };

    sealed class Pkg : IDisposable
    {
        public WordprocessingDocument Doc;
        public string Path;
        public List<OpenXmlPart> Parts = new();
        public XDocument Main;
        public XElement Body;
        public Pkg(string path)
        {
            Path = path;
            Doc = WordprocessingDocument.Open(path, false);
            var seen = new HashSet<OpenXmlPart>();
            void Walk(OpenXmlPartContainer c)
            {
                foreach (var p in c.Parts)
                    if (seen.Add(p.OpenXmlPart)) { Parts.Add(p.OpenXmlPart); Walk(p.OpenXmlPart); }
            }
            Walk(Doc);
            Main = Xml(Doc.MainDocumentPart);
            Body = Main.Root.Element(w + "body");
        }
        public void Dispose() => Doc.Dispose();
    }

    static byte[] Bytes(OpenXmlPart p)
    {
        using var s = p.GetStream(FileMode.Open, FileAccess.Read);
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }
    static XDocument Xml(OpenXmlPart p)
    {
        using var s = p.GetStream(FileMode.Open, FileAccess.Read);
        return XDocument.Load(s);
    }
    static string Canonical(byte[] b)
    {
        try { using var ms = new MemoryStream(b); return XDocument.Load(ms).Root.ToString(SaveOptions.DisableFormatting); }
        catch { return Convert.ToBase64String(b); }
    }
    static string Hash(byte[] b) => Convert.ToHexString(SHA256.HashData(b));

    public static int Run(string origPath, string rtPath)
    {
        using var o = new Pkg(origPath);
        using var t = new Pkg(rtPath);
        Console.WriteLine($"Round-trip compare: {Path.GetFileName(origPath)} -> {Path.GetFileName(rtPath)}");

        // 1. schema
        var errors = new OpenXmlValidator(FileFormatVersions.Office2019).Validate(t.Doc).ToList();
        Check(errors.Count == 0, "schema errors in round-trip = 0",
              errors.Count == 0 ? "" : $"{errors.Count}: " + string.Join(" | ", errors.Take(3).Select(e => $"{e.Path?.XPath}: {e.Description}")));

        // 2. preserved parts
        foreach (var part in o.Parts.Where(p => PreservedTypes.Any(pt => p.ContentType.EndsWith(pt))))
        {
            var name = part.Uri.ToString();
            var ob = Bytes(part);
            var same = t.Parts.FirstOrDefault(p => p.Uri.ToString() == name && p.ContentType == part.ContentType);
            string status;
            if (same != null)
            {
                var tb = Bytes(same);
                status = ob.AsSpan().SequenceEqual(tb) ? "identical bytes"
                       : Canonical(ob) == Canonical(tb) ? "identical XML (bytes differ)" : null;
                if (status == null)
                {
                    // maybe a renamed part with the original content exists
                    var alt = t.Parts.FirstOrDefault(p => p.ContentType == part.ContentType && Canonical(Bytes(p)) == Canonical(ob));
                    status = alt != null ? $"content moved to {alt.Uri}" : null;
                }
                Check(status != null, $"part kept: {name}", status ?? "CONTENT CHANGED");
            }
            else
            {
                var alt = t.Parts.FirstOrDefault(p => p.ContentType == part.ContentType && Canonical(Bytes(p)) == Canonical(ob));
                Check(alt != null, $"part kept: {name}", alt != null ? $"identical content at {alt.Uri}" : "MISSING");
            }
        }

        // styles: every original style id still present
        var oStyles = StyleIds(o); var tStyles = StyleIds(t);
        var lostStyles = oStyles.Except(tStyles).ToList();
        Check(lostStyles.Count == 0, "styles: original style ids present",
              lostStyles.Count == 0 ? $"{oStyles.Count} styles (+{tStyles.Except(oStyles).Count()} new)" : $"missing {lostStyles.Count}: {Short(lostStyles)}");

        // numbering: every original num / abstractNum id still present
        var oNum = NumIds(o); var tNum = NumIds(t);
        var lostNum = oNum.Except(tNum).ToList();
        if (oNum.Count > 0)
            Check(lostNum.Count == 0, "numbering: num/abstractNum ids present",
                  lostNum.Count == 0 ? $"{oNum.Count} ids" : $"missing: {Short(lostNum)}");

        // media (pictures incl. EMF) preserved by content
        var tMedia = t.Parts.OfType<ImagePart>().Select(p => Hash(Bytes(p))).ToHashSet();
        var lostMedia = o.Parts.OfType<ImagePart>().Where(p => !tMedia.Contains(Hash(Bytes(p)))).Select(p => p.Uri.ToString()).ToList();
        if (o.Parts.OfType<ImagePart>().Any())
            Check(lostMedia.Count == 0, "media parts kept (by content hash)",
                  lostMedia.Count == 0 ? $"{o.Parts.OfType<ImagePart>().Count()} images" : $"missing: {Short(lostMedia)}");

        // 3. body element counts
        void Count(string label, Func<XElement, int> f)
        {
            int a = f(o.Body), b = f(t.Body);
            Check(a == b, $"count {label}", $"{a} -> {b}");
        }
        Func<XElement, int> N(params XName[] names) => body => names.Sum(n => body.Descendants(n).Count());
        Count("w:p (paragraphs)", N(w + "p"));
        Count("w:commentReference", N(w + "commentReference"));
        Count("w:commentRangeStart", N(w + "commentRangeStart"));
        Count("w:commentRangeEnd", N(w + "commentRangeEnd"));
        Count("w:footnoteReference", N(w + "footnoteReference"));
        Count("w:endnoteReference", N(w + "endnoteReference"));
        Count("w:bookmarkStart", N(w + "bookmarkStart"));
        Count("w:bookmarkEnd", N(w + "bookmarkEnd"));
        // A w:fldSimple may legitimately be rewritten as the equivalent begin/separate/end complex field.
        Count("w:fldChar (fldSimple = 3)", b => b.Descendants(w + "fldChar").Count() + 3 * b.Descendants(w + "fldSimple").Count());
        Count("fields (fldChar begin + fldSimple)", b => b.Descendants(w + "fldChar").Count(e => (string)e.Attribute(w + "fldCharType") == "begin")
                                                        + b.Descendants(w + "fldSimple").Count());
        Count("w:del", N(w + "del"));
        Count("m:oMath (incl. in oMathPara)", N(m + "oMath"));
        Count("m:oMathPara", N(m + "oMathPara"));
        Count("w:drawing + w:pict", N(w + "drawing", w + "pict"));
        Count("mc:AlternateContent", N(mc + "AlternateContent"));
        Count("w:tbl", N(w + "tbl"));
        // Tables (Phase 5): structure, merges and table/row properties survive an untouched round trip.
        Count("w:tr", N(w + "tr"));
        Count("w:tc", N(w + "tc"));
        Count("w:gridSpan", N(w + "gridSpan"));
        Count("w:vMerge", N(w + "vMerge"));
        Count("w:tblHeader", N(w + "tblHeader"));
        static string CanonEl(XElement e) => new XElement(e.Name, e.Attributes().Where(a => !a.IsNamespaceDeclaration).OrderBy(a => a.Name.ToString()),
            e.Elements().Select(CanonEl)).ToString(SaveOptions.DisableFormatting);
        var oTblPr = o.Body.Descendants().Where(e => e.Name == w + "tblPr" || e.Name == w + "trPr").Select(CanonEl).ToList();
        var tTblPr = t.Body.Descendants().Where(e => e.Name == w + "tblPr" || e.Name == w + "trPr").Select(CanonEl).ToList();
        Check(oTblPr.SequenceEqual(tTblPr), "table/row properties (tblPr, trPr) equal", $"{oTblPr.Count} -> {tTblPr.Count}");
        Count("w:sectPr", N(w + "sectPr"));
        Count("w:headerReference + w:footerReference", N(w + "headerReference", w + "footerReference"));
        int hfO = o.Parts.Count(p => p is HeaderPart or FooterPart), hfT = t.Parts.Count(p => p is HeaderPart or FooterPart);
        Check(hfO == hfT, "header/footer parts", $"{hfO} -> {hfT}");
        var oHfInstr = o.Parts.Where(p => p is HeaderPart or FooterPart).SelectMany(p => Instructions(Xml(p).Root)).ToHashSet();
        var tHfInstr = t.Parts.Where(p => p is HeaderPart or FooterPart).SelectMany(p => Instructions(Xml(p).Root)).ToHashSet();
        if (oHfInstr.Count > 0 || tHfInstr.Count > 0)
            Check(oHfInstr.SetEquals(tHfInstr), "header/footer field instructions equal", string.Join("; ", tHfInstr));
        Count("wp:anchor", N(wp + "anchor"));
        Count("w:hyperlink", N(w + "hyperlink"));
        // Phase 4: tracked changes are kept (insertions are no longer accepted on save).
        Count("w:ins", N(w + "ins"));
        Count("w:delText + w:delInstrText", N(w + "delText", w + "delInstrText"));
        Count("w:moveFrom + w:moveTo", N(w + "moveFrom", w + "moveTo"));
        Count("w:rPrChange + w:pPrChange", N(w + "rPrChange", w + "pPrChange"));
        var oRev = Revisions(o.Body); var tRev = Revisions(t.Body);
        Check(oRev.SequenceEqual(tRev), "tracked changes equal (kind, author, date, text)",
              oRev.SequenceEqual(tRev) ? $"{oRev.Count} changes" :
              $"lost [{Short(oRev.Except(tRev))}] new [{Short(tRev.Except(oRev))}]");
        var ids = t.Body.Descendants().Where(e => e.Name == w + "ins" || e.Name == w + "del" || e.Name == w + "moveFrom" || e.Name == w + "moveTo")
            .Where(e => e.Parent?.Name != w + "rPr" && e.Parent?.Name != w + "trPr")
            .Select(e => (string)e.Attribute(w + "id")).ToList();
        Check(ids.Count == ids.Distinct().Count() && ids.All(i => i != null), "tracked change ids unique", $"{ids.Count} ids");

        // 4. field instructions
        var oInstr = Instructions(o.Body); var tInstr = Instructions(t.Body);
        Check(oInstr.SetEquals(tInstr), "field instruction set equal",
              oInstr.SetEquals(tInstr) ? $"{oInstr.Count} distinct" :
              $"lost [{string.Join("; ", oInstr.Except(tInstr))}] new [{string.Join("; ", tInstr.Except(oInstr))}]");

        // 5. visible text
        var oText = ParagraphTexts(o.Body).Where(s => s.Length > 0).ToList();
        var tText = ParagraphTexts(t.Body).Where(s => s.Length > 0).ToList();
        int diff = Enumerable.Range(0, Math.Max(oText.Count, tText.Count))
            .FirstOrDefault(i => i >= oText.Count || i >= tText.Count || oText[i] != tText[i], -1);
        Check(diff < 0, "visible text equal (non-empty paragraphs)",
              diff < 0 ? $"{oText.Count} paragraphs" :
              $"#{diff}: \"{Clip(diff < oText.Count ? oText[diff] : "<none>")}\" vs \"{Clip(diff < tText.Count ? tText[diff] : "<none>")}\"");

        // 6. paragraph styles multiset (explicit "Normal" is the same as none)
        var oPs = PStyles(o.Body); var tPs = PStyles(t.Body);
        var psDiff = oPs.Keys.Union(tPs.Keys).Where(k => oPs.GetValueOrDefault(k) != tPs.GetValueOrDefault(k))
            .Select(k => $"{k} {oPs.GetValueOrDefault(k)}->{tPs.GetValueOrDefault(k)}").ToList();
        Check(psDiff.Count == 0, "pStyle multiset equal", psDiff.Count == 0 ? $"{oPs.Values.Sum()} uses" : Short(psDiff));

        // 7. relationship ids resolve
        var broken = new List<string>();
        CheckRels(t.Doc.MainDocumentPart, t.Main, broken);
        foreach (var hp in t.Parts.Where(p => p is HeaderPart or FooterPart or FootnotesPart or EndnotesPart or WordprocessingCommentsPart))
            CheckRels(hp, Xml(hp), broken);
        Check(broken.Count == 0, "r:id/r:embed/r:link resolve", broken.Count == 0 ? "" : Short(broken));

        // 8. properties OpenPage does not model
        foreach (var n in new[] { "keepNext", "keepLines", "widowControl", "caps", "smallCaps", "tabs", "pBdr", "shd", "lang" })
            Count($"w:{n}", N(w + n));
        Count("w:spacing in rPr (char spacing)", b => b.Descendants(w + "spacing").Count(e => e.Parent?.Name == w + "rPr"));
        Count("theme colors/fonts (themeColor, asciiTheme attrs)", b => b.Descendants().Count(e => e.Attribute(w + "themeColor") != null || e.Attribute(w + "asciiTheme") != null));

        // 9. informational
        Row("INFO", "file size", $"{new FileInfo(origPath).Length:N0} -> {new FileInfo(rtPath).Length:N0} bytes");
        var lostParts = o.Parts.Select(p => p.Uri.ToString()).Except(t.Parts.Select(p => p.Uri.ToString())).ToList();
        if (lostParts.Count > 0) Row("INFO", "other part URIs not in round-trip", Short(lostParts));
        var (pChanged, pTotal, rChanged, rTotal) = XmlChurn(o.Body, t.Body);
        Row("INFO", "paragraph XML changed (by index)", $"{pChanged}/{pTotal}");
        Row("INFO", "run w:rPr changed (by paragraph+run index)", $"{rChanged}/{rTotal}");

        // report
        int wCheck = Math.Max(20, rows.Max(x => x.Check.Length));
        foreach (var (s, c, d) in rows)
            Console.WriteLine($"  {s,-4}  {c.PadRight(wCheck)}  {d}");
        int fails = rows.Count(x => x.Status == "FAIL");
        Console.WriteLine(fails == 0 ? "RESULT: PASS" : $"RESULT: FAIL ({fails} of {rows.Count(x => x.Status != "INFO")} checks failed)");
        return fails == 0 ? 0 : 1;
    }

    static string Short(IEnumerable<string> items) { var l = items.ToList(); return string.Join(", ", l.Take(8)) + (l.Count > 8 ? $" (+{l.Count - 8} more)" : ""); }
    static string Clip(string s) => s.Length > 70 ? s[..70] + "..." : s;

    static HashSet<string> StyleIds(Pkg p)
    {
        var sp = p.Doc.MainDocumentPart.StyleDefinitionsPart;
        return sp == null ? new() : Xml(sp).Root.Elements(w + "style").Select(e => (string)e.Attribute(w + "styleId")).ToHashSet();
    }
    static HashSet<string> NumIds(Pkg p)
    {
        var np = p.Doc.MainDocumentPart.NumberingDefinitionsPart;
        if (np == null) return new();
        var root = Xml(np).Root;
        return root.Elements(w + "num").Select(e => "num " + (string)e.Attribute(w + "numId"))
            .Concat(root.Elements(w + "abstractNum").Select(e => "abstractNum " + (string)e.Attribute(w + "abstractNumId"))).ToHashSet();
    }

    // Field instructions: complex fields (instrText between begin and separate/end, nested-aware) + fldSimple/@instr.
    static HashSet<string> Instructions(XElement body)
    {
        var set = new HashSet<string>();
        var stack = new Stack<StringBuilder>();
        foreach (var e in body.Descendants())
        {
            if (e.Name == w + "fldChar")
            {
                var type = (string)e.Attribute(w + "fldCharType");
                if (type == "begin") stack.Push(new StringBuilder());
                else if (type == "separate" && stack.Count > 0) { set.Add(Norm(stack.Peek().ToString())); stack.Peek().Clear().Append('\0'); }
                else if (type == "end" && stack.Count > 0) { var sb = stack.Pop(); if (sb.Length == 0 || sb[0] != '\0') set.Add(Norm(sb.ToString())); }
            }
            else if (e.Name == w + "instrText" && stack.Count > 0 && (stack.Peek().Length == 0 || stack.Peek()[0] != '\0'))
                stack.Peek().Append(e.Value);
            else if (e.Name == w + "fldSimple")
                set.Add(Norm((string)e.Attribute(w + "instr") ?? ""));
        }
        set.Remove("");
        return set;
    }
    static string Norm(string s) => string.Join(' ', s.Split((char[])null, StringSplitOptions.RemoveEmptyEntries));

    // Run-level w:ins / w:del in document order: "ins|author|date|text" (adjacent wrappers of the same change merged).
    static List<string> Revisions(XElement body)
    {
        var list = new List<string>();
        foreach (var e in body.Descendants().Where(e => (e.Name == w + "ins" || e.Name == w + "del") && e.Parent?.Name != w + "rPr" && e.Parent?.Name != w + "trPr"))
        {
            var text = string.Concat(e.Descendants().Where(d => d.Name == w + "t" || d.Name == w + "delText").Select(d => d.Value));
            var key = $"{e.Name.LocalName}|{(string)e.Attribute(w + "author")}|{(string)e.Attribute(w + "date")}|";
            if (list.Count > 0 && list[^1].StartsWith(key) && e.ElementsBeforeSelf().LastOrDefault()?.Name == e.Name) list[^1] += text;
            else list.Add(key + text);
        }
        return list;
    }

    static bool InFallback(XElement e) => e.Ancestors(mc + "Fallback").Any();

    // Text of w:t whose nearest paragraph is p (text box paragraphs are their own entries); mc:Fallback is skipped.
    static List<string> ParagraphTexts(XElement body) =>
        body.Descendants(w + "p").Where(p => !InFallback(p))
            .Select(p => Norm(string.Concat(p.Descendants(w + "t").Where(t => t.Ancestors(w + "p").First() == p && !InFallback(t)).Select(t => t.Value))))
            .ToList();

    static Dictionary<string, int> PStyles(XElement body) =>
        body.Descendants(w + "pStyle").Select(e => (string)e.Attribute(w + "val")).Where(v => v != "Normal")
            .GroupBy(v => v).ToDictionary(g => g.Key, g => g.Count());

    static void CheckRels(OpenXmlPart part, XDocument xml, List<string> broken)
    {
        var ids = part.Parts.Select(p => p.RelationshipId)
            .Concat(part.ExternalRelationships.Select(x => x.Id))
            .Concat(part.HyperlinkRelationships.Select(x => x.Id))
            .Concat(part.DataPartReferenceRelationships.Select(x => x.Id)).ToHashSet();
        foreach (var a in xml.Descendants().Attributes().Where(a => a.Name.Namespace == r))
            if (!ids.Contains(a.Value)) broken.Add($"{part.Uri}: r:{a.Name.LocalName}={a.Value}");
    }

    static (int, int, int, int) XmlChurn(XElement ob, XElement tb)
    {
        var op = ob.Descendants(w + "p").ToList(); var tp = tb.Descendants(w + "p").ToList();
        int pc = 0, rc = 0, rt = 0, n = Math.Min(op.Count, tp.Count);
        for (int i = 0; i < n; i++)
        {
            if (op[i].ToString(SaveOptions.DisableFormatting) != tp[i].ToString(SaveOptions.DisableFormatting)) pc++;
            var orr = Runs(op[i]); var trr = Runs(tp[i]);
            for (int j = 0; j < Math.Min(orr.Count, trr.Count); j++)
            {
                rt++;
                string a = orr[j].Element(w + "rPr")?.ToString(SaveOptions.DisableFormatting) ?? "";
                string b = trr[j].Element(w + "rPr")?.ToString(SaveOptions.DisableFormatting) ?? "";
                if (a != b) rc++;
            }
        }
        return (pc, Math.Max(op.Count, tp.Count), rc, rt);
    }
    static List<XElement> Runs(XElement p) => p.Descendants(w + "r").Where(x => x.Ancestors(w + "p").First() == p).ToList();
}
