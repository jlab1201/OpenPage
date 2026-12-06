using System.Text.RegularExpressions;
using System.Windows.Media;

namespace OpenPage.Document.Pdf;

/*
 * PDF font name → installed font family (PDF import, Document/PdfReader.cs). PDF files name fonts by their PostScript
 * name (ISO 32000-1 9.6.2 BaseFont), usually with a subset tag: "ABCDEF+Arial-BoldMT", "TimesNewRomanPS-ItalicMT",
 * "Calibri,Bold", "Helvetica-Oblique", "CMBX12". The name is split into family + weight/style, the common PostScript
 * names are mapped to their Windows families (the standard 14 fonts to Arial / Times New Roman / Courier New) and
 * anything else falls back to an installed family with the same name, or a similar one (serif / sans / monospace).
 */
internal static class PdfFontMap
{
    private static readonly Regex SubsetTag = new(@"^[A-Z]{6}\+", RegexOptions.Compiled);
    private static readonly Regex StyleWords = new(@"(Bold|Black|Heavy|Semibold|SemiBold|Demi|DemiBold|ExtraBold|UltraBold|Italic|Oblique|Inclined|Slanted|Light|Thin|Regular|Roman|Book|Medium|Normal|Plain|Condensed|Narrow|Cond)",
                                                     RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Lower-case name without spaces → Windows family. TeX's Computer Modern names map by prefix (see Map).</summary>
    private static readonly Dictionary<string, string> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        ["arial"] = "Arial", ["arialmt"] = "Arial", ["helvetica"] = "Arial", ["helveticaneue"] = "Arial", ["helv"] = "Arial",
        ["arialnarrow"] = "Arial Narrow", ["arialblack"] = "Arial Black", ["arialunicodems"] = "Arial",
        ["liberationsans"] = "Arial", ["nimbussans"] = "Arial", ["nimbussansl"] = "Arial", ["freesans"] = "Arial", ["arimo"] = "Arial",
        ["times"] = "Times New Roman", ["timesroman"] = "Times New Roman", ["timesnewroman"] = "Times New Roman",
        ["timesnewromanps"] = "Times New Roman", ["timesnewromanpsmt"] = "Times New Roman", ["timesten"] = "Times New Roman",
        ["liberationserif"] = "Times New Roman", ["nimbusroman"] = "Times New Roman", ["nimbusromno9l"] = "Times New Roman",
        ["freeserif"] = "Times New Roman", ["tinos"] = "Times New Roman", ["timesnewromanmt"] = "Times New Roman",
        ["courier"] = "Courier New", ["couriernew"] = "Courier New", ["couriernewps"] = "Courier New", ["couriernewpsmt"] = "Courier New",
        ["liberationmono"] = "Courier New", ["nimbusmono"] = "Courier New", ["freemono"] = "Courier New", ["cousine"] = "Courier New",
        ["symbol"] = "Symbol", ["symbolmt"] = "Symbol", ["zapfdingbats"] = "Wingdings", ["wingdings"] = "Wingdings",
        ["calibri"] = "Calibri", ["calibrilight"] = "Calibri Light", ["cambria"] = "Cambria", ["cambriamath"] = "Cambria Math",
        ["candara"] = "Candara", ["consolas"] = "Consolas", ["constantia"] = "Constantia", ["corbel"] = "Corbel",
        ["georgia"] = "Georgia", ["verdana"] = "Verdana", ["tahoma"] = "Tahoma", ["trebuchetms"] = "Trebuchet MS",
        ["segoeui"] = "Segoe UI", ["segoeuilight"] = "Segoe UI Light", ["segoeuisemibold"] = "Segoe UI Semibold",
        ["garamond"] = "Garamond", ["ebgaramond"] = "Garamond", ["bookantiqua"] = "Book Antiqua", ["palatino"] = "Palatino Linotype",
        ["palatinolinotype"] = "Palatino Linotype", ["centurygothic"] = "Century Gothic", ["century"] = "Century",
        ["centuryschoolbook"] = "Century Schoolbook", ["newcenturyschlbk"] = "Century Schoolbook", ["bookmanoldstyle"] = "Bookman Old Style",
        ["bookman"] = "Bookman Old Style", ["comicsansms"] = "Comic Sans MS", ["impact"] = "Impact", ["lucidaconsole"] = "Lucida Console",
        ["lucidasans"] = "Lucida Sans", ["lucidasansunicode"] = "Lucida Sans Unicode", ["franklingothic"] = "Franklin Gothic Medium",
        ["franklingothicbook"] = "Franklin Gothic Book", ["gillsans"] = "Gill Sans MT", ["gillsansmt"] = "Gill Sans MT",
        ["dejavusans"] = "Verdana", ["dejavuserif"] = "Georgia", ["dejavusansmono"] = "Consolas", ["bitstreamverasans"] = "Verdana",
        ["notosans"] = "Segoe UI", ["notoserif"] = "Georgia", ["opensans"] = "Segoe UI", ["roboto"] = "Segoe UI",
        ["sourcesanspro"] = "Segoe UI", ["sourcesans3"] = "Segoe UI", ["lato"] = "Segoe UI", ["inter"] = "Segoe UI",
        ["sourcecodepro"] = "Consolas", ["menlo"] = "Consolas", ["monaco"] = "Consolas", ["myriadpro"] = "Segoe UI", ["myriad"] = "Segoe UI",
        ["minionpro"] = "Times New Roman", ["minion"] = "Times New Roman", ["aptos"] = "Calibri", ["msgothic"] = "MS Gothic",
        ["msmincho"] = "MS Mincho", ["simsun"] = "SimSun", ["msyahei"] = "Microsoft YaHei", ["microsoftyahei"] = "Microsoft YaHei",
        ["malgungothic"] = "Malgun Gothic", ["meiryo"] = "Meiryo", ["yugothic"] = "Yu Gothic",
    };

    private static HashSet<string> _installed;
    private static readonly object Lock = new();
    private static readonly Dictionary<string, (string, bool, bool)> Cache = new(StringComparer.Ordinal);

    /// <summary>Family names of the installed fonts (case-insensitive).</summary>
    private static HashSet<string> Installed
    {
        get
        {
            lock (Lock)
            {
                if (_installed != null) return _installed;
                var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    foreach (var f in Fonts.SystemFontFamilies)
                        foreach (var n in f.FamilyNames.Values) set.Add(n);
                }
                catch (Exception) { } // no font list: the known names are still used
                return _installed = set;
            }
        }
    }

    /// <summary>Strips "ABCDEF+" (subset fonts, ISO 32000-1 9.6.4).</summary>
    public static string StripSubset(string name) => string.IsNullOrEmpty(name) ? "" : SubsetTag.Replace(name, "");

    /// <summary>Family, bold and italic for a PDF font name; the descriptor flags add bold/italic when the name doesn't say.</summary>
    public static (string Family, bool Bold, bool Italic) Map(string pdfName, bool flagBold, bool flagItalic)
    {
        var key = (pdfName ?? "") + (flagBold ? "|b" : "|") + (flagItalic ? "i" : "");
        lock (Lock)
            if (Cache.TryGetValue(key, out var hit)) return hit;
        var result = MapUncached(pdfName ?? "", flagBold, flagItalic);
        result.Item1 = SafeFonts.Clean(result.Item1, "Arial"); // a PDF-supplied name never carries a font location (SafeFonts.cs)
        lock (Lock) Cache[key] = result;
        return result;
    }

    private static (string, bool, bool) MapUncached(string pdfName, bool flagBold, bool flagItalic)
    {
        var name = StripSubset(pdfName).Trim();
        string family = name, style = "";
        int cut = name.IndexOfAny(new[] { ',', '-' });
        if (cut > 0) { family = name[..cut]; style = name[(cut + 1)..]; }
        // PostScript suffixes: ArialMT, TimesNewRomanPSMT, TimesNewRomanPS-BoldMT
        family = Regex.Replace(family, "(PSMT|PS|MT)$", "");
        style = Regex.Replace(style, "(PSMT|PS|MT)$", "");
        // Style words glued to the family: "CalibriBold", "Arial,BoldItalic", "Helvetica-BoldOblique"
        var glued = StyleWords.Match(family);
        if (cut <= 0 && glued.Success && glued.Index > 0)
        {
            style = family[glued.Index..];
            family = family[..glued.Index];
        }
        bool bold = flagBold || Regex.IsMatch(style, "bold|black|heavy|demi", RegexOptions.IgnoreCase)
                    || Regex.IsMatch(name, @"(?i)(bold|black|heavy)") && !Regex.IsMatch(style, "(?i)light|thin");
        bool italic = flagItalic || Regex.IsMatch(style + name, "italic|oblique|inclined|slanted", RegexOptions.IgnoreCase);

        var compact = family.Replace(" ", "").Replace("_", "");
        // TeX Computer Modern / Latin Modern: cmr (roman), cmbx (bold), cmti / cmsl (italic), cmtt (typewriter), cmss (sans)
        var tex = Regex.Match(compact, @"^(?i)(cm|lm)(r|bx|b|ti|sl|it|tt|ss|ssbx|ssi|csc|mi|sy|ex)\d*$");
        if (tex.Success)
        {
            var t = tex.Groups[2].Value.ToLowerInvariant();
            bold |= t is "bx" or "b" or "ssbx";
            italic |= t is "ti" or "sl" or "it" or "ssi" or "mi";
            return (t is "tt" ? "Courier New" : t.StartsWith("ss") ? "Arial" : t is "sy" or "ex" ? "Cambria Math" : "Times New Roman", bold, italic);
        }
        if (Known.TryGetValue(compact, out var known)) return (Fallback(known, compact), bold, italic);
        if (Known.TryGetValue(StripStyleWords(compact), out known)) return (Fallback(known, compact), bold, italic);

        // "SegoeUI" → "Segoe UI", "BookmanOldStyle" → "Bookman Old Style"
        var spaced = Regex.Replace(family, @"(?<=[a-z])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])", " ").Trim();
        foreach (var candidate in new[] { family, spaced, StripStyleWords(spaced).Trim() })
            if (candidate.Length > 0 && Installed.Contains(candidate)) return (candidate, bold, italic);
        return (Fallback(null, compact), bold, italic);
    }

    private static string StripStyleWords(string s) => StyleWords.Replace(s, "");

    /// <summary>The family itself when installed, else a similar standard one.</summary>
    private static string Fallback(string family, string compact)
    {
        if (family != null && (Installed.Count == 0 || Installed.Contains(family))) return family;
        var c = compact.ToLowerInvariant();
        if (Regex.IsMatch(c, "mono|courier|code|consol|typewriter|fixed")) return "Courier New";
        if (Regex.IsMatch(c, "serif") && !c.Contains("sans") || Regex.IsMatch(c, "times|roman|garamond|book|minion|georgia|cambria|palatino|baskerville|caslon|antiqua|century|bodoni|didot|schoolbook|cheltenham"))
            return Installed.Contains("Cambria") && c.Contains("cambria") ? "Cambria" : "Times New Roman";
        return "Arial";
    }
}
