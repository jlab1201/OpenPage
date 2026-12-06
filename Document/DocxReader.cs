using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace OpenPage.Document;

/// <summary>Converts a .docx file into a WPF FlowDocument.</summary>
public partial class DocxReader
{
    /// <summary>Formatting resolved from styles and direct properties. Null means "not specified".</summary>
    private class Fmt
    {
        public string Font;
        public double? SizePt;
        public bool? Bold, Italic, Underline, Strike, Hidden;
        public Color? Color, Highlight;
        public string VertAlign;
        public TextAlignment? Align;
        public double? BeforePt, AfterPt, LineFactor, LineExactPt;
        public double? IndLeft, IndRight, IndFirst; // px
        public bool? PageBreakBefore, Contextual;
        public int? NumId, Ilvl, OutlineLvl;
        public Color? ParaShade;
        public OpenXmlElement Borders; // w:pBdr
        public string StyleId; // not inherited; set per paragraph

        public Fmt Clone() => (Fmt)MemberwiseClone();

        public Fmt Merge(Fmt o)
        {
            if (o == null) return this;
            Font = o.Font ?? Font; SizePt = o.SizePt ?? SizePt;
            Bold = o.Bold ?? Bold; Italic = o.Italic ?? Italic; Underline = o.Underline ?? Underline;
            Strike = o.Strike ?? Strike; Hidden = o.Hidden ?? Hidden;
            Color = o.Color ?? Color; Highlight = o.Highlight ?? Highlight; VertAlign = o.VertAlign ?? VertAlign;
            Align = o.Align ?? Align; BeforePt = o.BeforePt ?? BeforePt; AfterPt = o.AfterPt ?? AfterPt;
            if (o.LineFactor != null || o.LineExactPt != null) { LineFactor = o.LineFactor; LineExactPt = o.LineExactPt; }
            IndLeft = o.IndLeft ?? IndLeft; IndRight = o.IndRight ?? IndRight; IndFirst = o.IndFirst ?? IndFirst;
            PageBreakBefore = o.PageBreakBefore ?? PageBreakBefore;
            Contextual = o.Contextual ?? Contextual;
            NumId = o.NumId ?? NumId; Ilvl = o.Ilvl ?? Ilvl; OutlineLvl = o.OutlineLvl ?? OutlineLvl;
            ParaShade = o.ParaShade ?? ParaShade; Borders = o.Borders ?? Borders;
            return this;
        }
    }

    private class StyleDef
    {
        public string Id, Name, Type, BasedOn;
        public bool IsDefault;
        public Fmt Para, Run;
        public bool HasTableBorders;
        public Fmt FirstRow;          // tblStylePr type="firstRow" run formatting
        public Color? FirstRowShade;  // tblStylePr type="firstRow" cell shading
    }

    private class ListState
    {
        public List List;
        public int Level;
        public int NumId;
    }

    private MainDocumentPart _main;
    private OpenXmlPart _part; // part whose relationships the content being converted uses (the main document or a header/footer)
    private readonly Dictionary<string, StyleDef> _styles = new();
    private Fmt _defaults = new();
    private string _defaultParaStyle;
    private string _minorFont = DocStyles.DefaultFont, _majorFont = "Calibri Light";
    private readonly Dictionary<int, int> _numToAbstract = new();
    private readonly Dictionary<(int, int), (string Format, int Start)> _levels = new();
    private readonly Dictionary<int, int> _listCounters = new();
    private bool _pendingPageBreak;

    public PageSetup Page { get; } = new();

    private readonly SortedSet<string> _unsupported = new();
    private readonly DocumentReview _review = new(); // comments (DocxReaderComments.cs), notes, track changes
    private readonly SortedSet<string> _preserved = new();

    public static LoadedDocument Load(string path) => Load(path, null, out _);

    /// <summary>
    /// Opens a .docx. A password-protected one (a compound file with an encrypted package, OfficeCrypto/) is decrypted
    /// with password: DocumentPasswordException when it's missing or wrong (the caller asks and tries again). encrypted
    /// says the file was protected; the document is then kept as a plain package, so saving it removes the password.
    /// </summary>
    public static LoadedDocument Load(string path, string password, out bool encrypted)
    {
        var bytes = ReadFileBytes(path);
        encrypted = OfficeCrypto.CompoundFile.IsCompoundFile(bytes);
        if (encrypted) bytes = OfficeCrypto.OoxmlDecryptor.Decrypt(new OfficeCrypto.CompoundFile(bytes), password);
        return LoadPackage(bytes);
    }

    /// <summary>A .docx (or encrypted compound file) read into memory, refusing files over DocxLimits.MaxFileBytes.</summary>
    public static byte[] ReadFileBytes(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var ms = new MemoryStream();
        if (stream.Length > DocxLimits.MaxFileBytes) throw new DocxLimitException("file too large"); // DocxLimits.cs
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    /// <summary>Opens a plain (already decrypted) .docx package from memory; the caller decrypts an encrypted file first
    /// (MainWindow.Password.cs does it off the UI thread with OoxmlDecryptor.DecryptAsync).</summary>
    public static LoadedDocument LoadPackage(byte[] bytes)
    {
        DocxLimits.ValidatePackage(bytes); // zip bomb / entry count / XML nesting: a friendly error instead of a freeze or crash
        using var pkg = WordprocessingDocument.Open(new MemoryStream(bytes, false), false);
        var reader = new DocxReader();
        FlowDocument doc;
        try
        {
            doc = reader.Convert(pkg);
            reader.DetectUnsupported(doc);
        }
        catch (InsufficientExecutionStackException ex) { throw new DocxLimitException("stack", ex); }
        return new LoadedDocument(doc, reader.Page, reader._unsupported.ToList())
        {
            SourcePackage = bytes,
            PreservedContent = reader._preserved.ToList(),
            Sections = reader._sections,
            Review = reader._review,
        };
    }

    /// <summary>
    /// Fills _preserved (kept on save but not editable here) and _unsupported (changes on save), so the user can be
    /// told before overwriting the original.
    /// </summary>
    private void DetectUnsupported(FlowDocument doc)
    {
        // Headers and footers are editable; only graphics inside them that aren't pictures are kept as-is.
        foreach (var part in _main.HeaderParts.Cast<OpenXmlPart>().Concat(_main.FooterParts))
        {
            var hfNames = new HashSet<string>(part.RootElement?.Descendants().Select(e => e.LocalName) ?? Enumerable.Empty<string>());
            if (hfNames.Overlaps(new[] { "txbxContent", "wsp", "wgp", "chart", "OLEObject", "rect", "oval" }) ||
                hfNames.Contains("shape") && !hfNames.Contains("imagedata"))
            {
                _preserved.Add("shapes or text boxes in headers/footers");
                break;
            }
        }

        var body = _main.Document?.Body;
        if (body == null) return;
        var names = new HashSet<string>(body.Descendants().Select(e => e.LocalName));
        // Shapes and text boxes of the body are editable (DocxReaderShapes.cs); only those kept as placeholders count.
        if (_keptTextBoxes) _preserved.Add("text boxes");
        if (_keptShapes) _preserved.Add("shapes");
        if (names.Contains("chart")) _preserved.Add("charts");
        if (names.Contains("relIds")) _preserved.Add("SmartArt");
        if (names.Contains("OLEObject")) _preserved.Add("embedded objects");
        if (names.Contains("oMath") || names.Contains("oMathPara")) _preserved.Add("equations");
        // Fields are editable and updatable (Phase 5); only fields OpenPage can't calculate or structure are listed.
        if (names.Contains("instrText") || names.Contains("fldSimple")) DetectFields(doc); // DocxReaderFields.cs
        DetectRevisions(body, names); // tracked insertions/deletions are editable; other revision kinds are kept (DocxReaderRevisions.cs)
        if (names.Contains("sdt")) _unsupported.Add("content controls (their content is kept as normal text)");
    }

    private FlowDocument Convert(WordprocessingDocument pkg)
    {
        _main = pkg.MainDocumentPart ?? throw new InvalidDataException("The file has no document body.");
        _part = _main;
        ReadTheme();
        ReadStyles();
        ReadNumbering();
        ReadAnnotations();
        ReadRevisionSettings(); // DocxReaderRevisions.cs
        ReadComments(); // before any content: comment markers refer to CommentInfo by id (DocxReaderComments.cs)

        var body = _main.Document?.Body;
        var doc = DocHelpers.CreateDocument();
        StyleOps.SetSheet(doc, BuildStyleSheet()); // the document's styles (DocxReaderStyles.cs)
        doc.FontFamily = SafeFonts.Family(_defaults.Font);
        doc.FontSize = Units.PtToPx(_defaults.SizePt ?? 10);
        _sections = DocumentSections.ForPage(Page);
        if (body == null) return doc;

        var sect = body.Elements<W.SectionProperties>().LastOrDefault()
                   ?? body.Descendants<W.SectionProperties>().LastOrDefault();
        if (sect != null) ReadSection(sect, Page);
        ReadSections(body); // before the body: header/footer conversion must not disturb the body's list/field state
        ReadNotes(body); // DocxReaderNotes.cs (also before the body, for the same reason)

        ConvertBlocks(body.ChildElements, doc.Blocks, null);
        StructureBlockFields(doc.Blocks); // TOC fields → TOC Sections (DocxReaderFields.cs)
        if (doc.Blocks.Count == 0) doc.Blocks.Add(new Paragraph());
        return doc;
    }

    #region XML helpers

    private static string Attr(OpenXmlElement el, string name) =>
        el?.GetAttributes().FirstOrDefault(a => a.LocalName == name).Value;

    private static OpenXmlElement Child(OpenXmlElement el, string name) =>
        el?.ChildElements.FirstOrDefault(c => c.LocalName == name);

    private static bool OnOff(OpenXmlElement el)
    {
        var v = Attr(el, "val");
        return v == null || v is "1" or "true" or "on";
    }

    private static double? Num(string s) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;

    private static Color? HexColor(string hex)
    {
        if (string.IsNullOrEmpty(hex) || hex == "auto" || hex.Length != 6) return null;
        try { return (Color)ColorConverter.ConvertFromString("#" + hex); } catch { return null; }
    }

    private static readonly Dictionary<string, Color> HighlightColors = new(StringComparer.OrdinalIgnoreCase)
    {
        ["yellow"] = Colors.Yellow, ["green"] = Color.FromRgb(0, 255, 0), ["cyan"] = Colors.Cyan,
        ["magenta"] = Colors.Magenta, ["blue"] = Colors.Blue, ["red"] = Colors.Red,
        ["darkBlue"] = Colors.DarkBlue, ["darkCyan"] = Colors.DarkCyan, ["darkGreen"] = Colors.DarkGreen,
        ["darkMagenta"] = Colors.DarkMagenta, ["darkRed"] = Colors.DarkRed, ["darkYellow"] = Colors.Olive,
        ["darkGray"] = Colors.DarkGray, ["lightGray"] = Colors.LightGray, ["black"] = Colors.Black, ["white"] = Colors.White,
    };

    #endregion

    #region Styles, theme, numbering

    private void ReadTheme()
    {
        var theme = _main.ThemePart?.Theme;
        if (theme == null) return;
        string Face(string scheme) =>
            SafeFonts.Clean(Attr(theme.Descendants().FirstOrDefault(e => e.LocalName == scheme)?.ChildElements.FirstOrDefault(e => e.LocalName == "latin"), "typeface"));
        _minorFont = Face("minorFont") is { Length: > 0 } minor ? minor : _minorFont;
        _majorFont = Face("majorFont") is { Length: > 0 } major ? major : _majorFont;
        ReadThemeColors(theme); // shape colors (DocxReaderShapes.cs)
    }

    private void ReadStyles()
    {
        var styles = _main.StyleDefinitionsPart?.Styles;
        if (styles == null) return;

        var defaults = styles.DocDefaults;
        if (defaults != null)
        {
            ReadRunProps(defaults.Descendants().FirstOrDefault(e => e.LocalName == "rPr"), _defaults);
            ReadParaProps(defaults.Descendants().FirstOrDefault(e => e.LocalName == "pPr"), _defaults);
        }

        foreach (var s in styles.Elements<W.Style>())
        {
            var def = new StyleDef
            {
                Id = s.StyleId?.Value,
                Type = Attr(s, "type"),
                Name = s.StyleName?.Val?.Value,
                BasedOn = s.BasedOn?.Val?.Value,
                IsDefault = Attr(s, "default") is "1" or "true",
                Para = ReadParaProps(Child(s, "pPr"), new Fmt()),
                Run = ReadRunProps(Child(s, "rPr"), new Fmt()),
                HasTableBorders = HasBorders(Child(Child(s, "tblPr"), "tblBorders")),
            };
            if (def.Id == null) continue;
            foreach (var cond in s.ChildElements.Where(c => c.LocalName == "tblStylePr" && Attr(c, "type") == "firstRow"))
            {
                def.FirstRow = ReadRunProps(Child(cond, "rPr"), def.FirstRow ?? new Fmt());
                def.FirstRowShade = HexColor(Attr(Child(Child(cond, "tcPr"), "shd"), "fill")) ?? def.FirstRowShade;
            }
            _styles[def.Id] = def;
            if (def.IsDefault && def.Type == "paragraph") _defaultParaStyle = def.Id;
        }
    }

    private IEnumerable<StyleDef> StyleChain(string id)
    {
        var chain = new List<StyleDef>();
        while (id != null && _styles.TryGetValue(id, out var s) && !chain.Contains(s))
        {
            chain.Insert(0, s);
            id = s.BasedOn;
        }
        return chain;
    }

    private void ReadNumbering()
    {
        var numbering = _main.NumberingDefinitionsPart?.Numbering;
        if (numbering == null) return;
        foreach (var abs in numbering.Elements<W.AbstractNum>())
        {
            var absId = abs.AbstractNumberId?.Value ?? -1;
            foreach (var lvl in abs.Elements<W.Level>())
            {
                var ilvl = lvl.LevelIndex?.Value ?? 0;
                var fmt = Attr(Child(lvl, "numFmt"), "val") ?? "decimal";
                var start = (int)(Num(Attr(Child(lvl, "start"), "val")) ?? 1);
                _levels[(absId, ilvl)] = (fmt, start);
            }
        }
        foreach (var num in numbering.Elements<W.NumberingInstance>())
        {
            var absId = num.AbstractNumId?.Val?.Value;
            if (num.NumberID?.Value is int id && absId != null) _numToAbstract[id] = absId.Value;
        }
        ReadListDefinitions(numbering); // multilevel list definitions (DocxReaderStyles.cs)
    }

    private Fmt ReadRunProps(OpenXmlElement rPr, Fmt f)
    {
        if (rPr == null) return f;
        foreach (var e in rPr.ChildElements)
        {
            switch (e.LocalName)
            {
                case "rFonts":
                    var font = Attr(e, "ascii") ?? Attr(e, "hAnsi");
                    var theme = Attr(e, "asciiTheme") ?? Attr(e, "hAnsiTheme");
                    if (theme != null) font = theme.StartsWith("major") ? _majorFont : _minorFont;
                    if (font != null) f.Font = SafeFonts.Clean(font); // no "location#Family" (UNC / WebDAV font paths)
                    break;
                case "b": f.Bold = OnOff(e); break;
                case "i": f.Italic = OnOff(e); break;
                case "strike": case "dstrike": f.Strike = OnOff(e); break;
                case "vanish": f.Hidden = OnOff(e); break;
                case "u": f.Underline = Attr(e, "val") != "none"; break;
                case "sz": if (Num(Attr(e, "val")) is double sz) f.SizePt = sz / 2; break;
                case "color": f.Color = HexColor(Attr(e, "val")) ?? f.Color; break;
                case "highlight":
                    var h = Attr(e, "val");
                    if (h == "none") f.Highlight = Colors.Transparent;
                    else if (h != null && HighlightColors.TryGetValue(h, out var hc)) f.Highlight = hc;
                    break;
                case "shd":
                    if (HexColor(Attr(e, "fill")) is Color fill) f.Highlight = fill;
                    break;
                case "vertAlign": f.VertAlign = Attr(e, "val"); break;
            }
        }
        return f;
    }

    private Fmt ReadParaProps(OpenXmlElement pPr, Fmt f)
    {
        if (pPr == null) return f;
        foreach (var e in pPr.ChildElements)
        {
            switch (e.LocalName)
            {
                case "jc":
                    f.Align = Attr(e, "val") switch
                    {
                        "center" => TextAlignment.Center,
                        "right" or "end" => TextAlignment.Right,
                        "both" or "distribute" => TextAlignment.Justify,
                        _ => TextAlignment.Left,
                    };
                    break;
                case "spacing":
                    if (Num(Attr(e, "before")) is double b) f.BeforePt = b / 20;
                    if (Num(Attr(e, "after")) is double a) f.AfterPt = a / 20;
                    if (Num(Attr(e, "line")) is double line)
                    {
                        var rule = Attr(e, "lineRule") ?? "auto";
                        if (rule == "auto") { f.LineFactor = line / 240; f.LineExactPt = null; }
                        else { f.LineExactPt = line / 20; f.LineFactor = null; }
                    }
                    break;
                case "ind":
                    if (Num(Attr(e, "left") ?? Attr(e, "start")) is double l) f.IndLeft = Units.TwipsToPx(l);
                    if (Num(Attr(e, "right") ?? Attr(e, "end")) is double r) f.IndRight = Units.TwipsToPx(r);
                    if (Num(Attr(e, "firstLine")) is double fl) f.IndFirst = Units.TwipsToPx(fl);
                    if (Num(Attr(e, "hanging")) is double hg) f.IndFirst = -Units.TwipsToPx(hg);
                    break;
                case "pageBreakBefore": f.PageBreakBefore = OnOff(e); break;
                case "contextualSpacing": f.Contextual = OnOff(e); break;
                case "numPr":
                    if (Num(Attr(Child(e, "numId"), "val")) is double nid) f.NumId = (int)nid;
                    if (Num(Attr(Child(e, "ilvl"), "val")) is double il) f.Ilvl = (int)il;
                    break;
                case "outlineLvl":
                    if (Num(Attr(e, "val")) is double ol) f.OutlineLvl = (int)ol;
                    break;
                case "shd":
                    var shade = Attr(e, "fill");
                    if (HexColor(shade) is Color sc) f.ParaShade = sc;
                    else if (shade == "auto") f.ParaShade = Colors.Transparent;
                    break;
                case "pBdr": f.Borders = e; break;
            }
        }
        return f;
    }

    private static bool HasBorders(OpenXmlElement borders) =>
        borders != null && borders.ChildElements.Any(b => Attr(b, "val") is string v && v != "nil" && v != "none");

    #endregion

    #region Section

    private static void ReadSection(W.SectionProperties sect, PageSetup page)
    {
        var size = sect.GetFirstChild<W.PageSize>();
        if (size?.Width?.Value is uint w) page.Width = Units.TwipsToPx(w);
        if (size?.Height?.Value is uint h) page.Height = Units.TwipsToPx(h);
        var m = sect.GetFirstChild<W.PageMargin>();
        if (m != null)
        {
            page.Margins = new Thickness(
                Units.TwipsToPx(m.Left?.Value ?? 1440),
                Units.TwipsToPx(Math.Abs(m.Top?.Value ?? 1440)),
                Units.TwipsToPx(m.Right?.Value ?? 1440),
                Units.TwipsToPx(Math.Abs(m.Bottom?.Value ?? 1440)));
        }
    }

    #endregion

    #region Blocks

    private int _depth; // current nesting of ConvertBlocks / ConvertInlines (DocxLimits.MaxBlockDepth)
    private long _imagePixels; // decoded bitmap pixels so far (DocxLimits.MaxTotalImagePixels)

    /// <summary>Guards the recursion: content nested deeper than the limit is dropped (and reported as changed on save).</summary>
    private bool EnterNesting()
    {
        System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
        if (_depth >= DocxLimits.MaxBlockDepth)
        {
            _unsupported.Add($"content nested more than {DocxLimits.MaxBlockDepth} levels deep (not shown)");
            return false;
        }
        _depth++;
        return true;
    }

    private void ConvertBlocks(IEnumerable<OpenXmlElement> elements, BlockCollection target, Fmt tableFmt)
    {
        if (!EnterNesting()) return;
        try { ConvertBlocksCore(elements, target, tableFmt); }
        finally { _depth--; }
    }

    private void ConvertBlocksCore(IEnumerable<OpenXmlElement> elements, BlockCollection target, Fmt tableFmt)
    {
        var stack = new List<ListState>();
        Paragraph prev = null, last = null;
        Fmt prevFmt = null;
        string pendingMarkers = null; // bookmarks/comment ranges sitting between paragraphs
        List<Inline> pendingComments = null; // comment markers sitting between paragraphs (DocxReaderComments.cs)
        foreach (var el in elements)
        {
            switch (el.LocalName)
            {
                case "commentRangeStart" or "commentRangeEnd" when CommentRangeMarker(el) is Inline commentMarker:
                    (pendingComments ??= new List<Inline>()).Add(commentMarker);
                    break;
                case "bookmarkStart":
                case "bookmarkEnd":
                case "commentRangeStart":
                case "commentRangeEnd":
                case "permStart":
                case "permEnd":
                    // Valid inside a paragraph too, so they move into the next one (or the previous one at the end).
                    pendingMarkers += el.OuterXml;
                    break;
                case "p":
                    var (para, fmt) = ConvertParagraph((W.Paragraph)el, tableFmt);
                    if (para == null) break;
                    last = para;
                    if (pendingMarkers != null)
                    {
                        var marker = HiddenOpaque(pendingMarkers);
                        if (para.Inlines.FirstInline is Inline first) para.Inlines.InsertBefore(first, marker);
                        else para.Inlines.Add(marker);
                        pendingMarkers = null;
                    }
                    if (pendingComments != null)
                    {
                        Inline after = para.Inlines.FirstInline is InlineUIContainer { Child: OpaqueElement { Kind: OpaqueKind.Hidden } } hidden ? hidden : null;
                        foreach (var cm in pendingComments)
                        {
                            if (after != null) para.Inlines.InsertAfter(after, cm);
                            else if (para.Inlines.FirstInline is Inline head) para.Inlines.InsertBefore(head, cm);
                            else para.Inlines.Add(cm);
                            after = cm;
                        }
                        pendingComments = null;
                    }
                    // "Don't add space between paragraphs of the same style"
                    if (prev != null && fmt.Contextual == true && prevFmt.Contextual == true && fmt.StyleId == prevFmt.StyleId)
                    {
                        prev.Margin = new Thickness(prev.Margin.Left, prev.Margin.Top, prev.Margin.Right, 0);
                        para.Margin = new Thickness(para.Margin.Left, 0, para.Margin.Right, para.Margin.Bottom);
                        Ooxml.SetSnapshot(prev, Ooxml.CaptureParagraph(prev));
                        Ooxml.SetSnapshot(para, Ooxml.CaptureParagraph(para));
                    }
                    prev = para;
                    prevFmt = fmt;
                    if (fmt.NumId is int numId && numId != 0 && _numToAbstract.ContainsKey(numId))
                        AddListItem(para, numId, fmt.Ilvl ?? 0, stack, target);
                    else
                    {
                        stack.Clear();
                        target.Add(para);
                    }
                    break;
                case "tbl":
                    stack.Clear();
                    prev = null;
                    target.Add(ConvertTable((W.Table)el));
                    break;
                case "sdt":
                case "customXml":
                    var content = Child(el, "sdtContent") ?? el;
                    stack.Clear();
                    ConvertBlocks(content.ChildElements, target, tableFmt);
                    break;
            }
        }
        if (pendingMarkers != null && last != null) last.Inlines.Add(HiddenOpaque(pendingMarkers));
        if (pendingComments != null && last != null) foreach (var cm in pendingComments) last.Inlines.Add(cm);
    }

    private void AddListItem(Paragraph para, int numId, int level, List<ListState> stack, BlockCollection target)
    {
        var item = new ListItem(para);
        if (stack.Count > 0 && StartsOwnList(numId, level, stack[^1].NumId, stack[^1].Level)) stack.Clear(); // heading numbering (DocxReaderStyles.cs)
        while (stack.Count > 0 && stack[^1].Level > level) stack.RemoveAt(stack.Count - 1);

        if (stack.Count > 0 && stack[^1].Level == level && stack[^1].NumId == numId)
        {
            stack[^1].List.ListItems.Add(item);
        }
        else
        {
            if (stack.Count > 0 && stack[^1].Level == level) stack.RemoveAt(stack.Count - 1);
            var list = CreateList(numId, level);
            if (stack.Count > 0 && stack[^1].List.ListItems.LastListItem is ListItem parent)
            {
                parent.Blocks.Add(list);
            }
            else
            {
                stack.Clear();
                target.Add(list);
                if (level == 0 && _listCounters.TryGetValue(numId, out var count))
                    list.StartIndex = list.StartIndex + count;
            }
            ListOps.AfterRead(list, level); // explicit level when it isn't the nesting depth (ListOps.cs)
            stack.Add(new ListState { List = list, Level = level, NumId = numId });
            list.ListItems.Add(item);
        }
        if (level == 0) _listCounters[numId] = _listCounters.GetValueOrDefault(numId) + 1;
    }

    private List CreateList(int numId, int level)
    {
        var abs = _numToAbstract[numId];
        var (format, start) = _levels.TryGetValue((abs, level), out var l) ? l : ("decimal", 1);
        var list = new List { StartIndex = Math.Max(1, start) };
        Ooxml.SetNumId(list, numId);
        list.MarkerStyle = format switch
        {
            "bullet" => (level % 3) switch { 0 => TextMarkerStyle.Disc, 1 => TextMarkerStyle.Circle, _ => TextMarkerStyle.Square },
            "lowerLetter" => TextMarkerStyle.LowerLatin,
            "upperLetter" => TextMarkerStyle.UpperLatin,
            "lowerRoman" => TextMarkerStyle.LowerRoman,
            "upperRoman" => TextMarkerStyle.UpperRoman,
            "none" => TextMarkerStyle.None,
            _ => TextMarkerStyle.Decimal,
        };
        ApplyListDefinition(list, numId, level); // computed markers for levels WPF can't draw (DocxReaderStyles.cs)
        return list;
    }

    private (Paragraph, Fmt) ConvertParagraph(W.Paragraph p, Fmt tableFmt)
    {
        var pPr = p.ParagraphProperties;
        var explicitStyle = pPr?.ParagraphStyleId?.Val?.Value;
        var styleId = explicitStyle ?? _defaultParaStyle;

        // Resolve paragraph formatting: defaults < table style < paragraph style chain < direct.
        var fmt = _defaults.Clone().Merge(tableFmt);
        var chain = StyleChain(styleId).ToList();
        foreach (var s in chain) fmt.Merge(s.Run).Merge(s.Para);
        var direct = ReadParaProps(pPr, new Fmt());
        fmt.Merge(direct);
        fmt.StyleId = styleId;

        // Tag keeps the original style id so saving can write it back unchanged (see Ooxml.cs).
        var para = new Paragraph { Tag = explicitStyle };
        // A section break (w:pPr/w:sectPr) becomes a SectionInfo on the paragraph; the writer regenerates the sectPr
        // from it, so it is left out of the original properties.
        var sectPr = pPr?.GetFirstChild<W.SectionProperties>();
        SectionInfo section = null;
        if (sectPr != null)
        {
            var stripped = (W.ParagraphProperties)pPr.CloneNode(true);
            stripped.RemoveAllChildren<W.SectionProperties>();
            Ooxml.SetOriginalProps(para, stripped.HasChildren || stripped.HasAttributes ? stripped.OuterXml : null);
            if (_sectionByElement.TryGetValue(sectPr, out var found))
            {
                section = found.Info;
                DocumentSections.SetSection(para, section);
            }
        }
        else Ooxml.SetOriginalProps(para, pPr?.OuterXml);
        var level = HeadingLevel(chain, fmt);
        if (level >= 0) Ooxml.SetOutlineLevel(para, level);

        ApplyRunFormatting(para, fmt);
        para.TextAlignment = fmt.Align ?? TextAlignment.Left;

        var inList = fmt.NumId is int n && n != 0 && _numToAbstract.ContainsKey(n);
        var left = inList ? 0 : fmt.IndLeft ?? 0;
        para.Margin = new Thickness(Math.Max(0, left), Units.PtToPx(fmt.BeforePt ?? 0), Math.Max(0, fmt.IndRight ?? 0), Units.PtToPx(fmt.AfterPt ?? 0));
        if (!inList && fmt.IndFirst is double first && first != 0)
        {
            try { para.TextIndent = Math.Max(first, -left); } catch (ArgumentException) { }
        }

        var sizePx = Units.PtToPx(fmt.SizePt ?? 10);
        if (fmt.LineExactPt is double exact)
        {
            para.LineHeight = Math.Max(1, Units.PtToPx(exact));
            para.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        }
        else if (fmt.LineFactor is double factor && factor > 1.12) para.LineHeight = factor * sizePx * DocStyles.SingleLineRatio;

        if (_pendingPageBreak || fmt.PageBreakBefore == true)
        {
            DocHelpers.SetPageBreak(para, true);
            _pendingPageBreak = false;
        }

        ConvertInlines(p.ChildElements, para, fmt, null);
        StructureFields(para); // body fields → field Spans (DocxReaderFields.cs)
        EndParagraphFields();
        ApplyParagraphDecor(para, fmt);
        if (section != null) SectionOps.DecorateBreak(para, _sectionByElement[sectPr].NextStart);
        Ooxml.SetSnapshot(para, Ooxml.CaptureParagraph(para));
        return (para, fmt);
    }

    private static readonly System.Text.RegularExpressions.Regex HeadingName =
        new(@"^heading\s*([1-9])$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>0-based heading level from w:outlineLvl or a "heading N" style name; -1 when not a heading.</summary>
    private static int HeadingLevel(List<StyleDef> chain, Fmt fmt)
    {
        if (fmt.OutlineLvl is int lvl) return lvl is >= 0 and < 9 ? lvl : -1;
        for (int i = chain.Count - 1; i >= 0; i--)
        {
            var m = HeadingName.Match(chain[i].Name ?? "");
            if (m.Success) return m.Groups[1].Value[0] - '1';
        }
        return -1;
    }

    /// <summary>Paragraph shading and borders, combined with the page break hint (section breaks: SectionOps.DecorateBreak).</summary>
    private static void ApplyParagraphDecor(Paragraph para, Fmt fmt)
    {
        if (fmt.ParaShade is Color shade && shade != Colors.Transparent && shade != Colors.White)
            para.Background = new SolidColorBrush(shade);

        double l = 0, t = 0, r = 0, b = 0, pl = 0, pt = 0, pr = 0, pb = 0;
        Brush brush = null;
        foreach (var side in fmt.Borders?.ChildElements ?? Enumerable.Empty<OpenXmlElement>())
        {
            if (Attr(side, "val") is not string val || val is "none" or "nil") continue;
            var px = Math.Max(0.5, Units.PtToPx((Num(Attr(side, "sz")) ?? 4) / 8));
            var space = Math.Min(24, Units.PtToPx(Num(Attr(side, "space")) ?? 0));
            brush ??= new SolidColorBrush(HexColor(Attr(side, "color")) ?? Colors.Black);
            switch (side.LocalName)
            {
                case "top": t = px; pt = space; break;
                case "bottom": b = px; pb = space; break;
                case "left": case "start": l = px; pl = space; break;
                case "right": case "end": r = px; pr = space; break;
            }
        }
        if (para.BreakPageBefore) { t = Math.Max(t, 1); pt = 12; }
        if (brush == null && !para.BreakPageBefore) return;
        para.BorderBrush = brush ?? DocHelpers.PageBreakBrush;
        para.BorderThickness = new Thickness(l, t, r, b);
        para.Padding = new Thickness(pl, pt, pr, pb);
    }

    #endregion

    #region Inlines

    private void ConvertInlines(IEnumerable<OpenXmlElement> elements, Paragraph para, Fmt paraFmt, Uri link)
    {
        if (!EnterNesting()) return;
        try { ConvertInlinesCore(elements, para, paraFmt, link); }
        finally { _depth--; }
    }

    private void ConvertInlinesCore(IEnumerable<OpenXmlElement> elements, Paragraph para, Fmt paraFmt, Uri link)
    {
        var list = elements.ToList();
        for (int i = 0; i < list.Count; i++)
        {
            var el = list[i];
            try
            {
                // Inside headers/footers, PAGE / NUMPAGES fields become editable field runs (see Sections.cs).
                if (_inHeaderFooter && TryPageField(list, ref i, para, paraFmt, link)) continue;
                switch (el.LocalName)
                {
                    case "r":
                        ConvertRun((W.Run)el, para, paraFmt, link);
                        break;
                    case "hyperlink":
                        var id = Attr(el, "id");
                        Uri uri = null;
                        if (id != null)
                            uri = _part.HyperlinkRelationships.FirstOrDefault(r => r.Id == id)?.Uri;
                        // Internal links to bookmarks (e.g. table of contents entries) are kept as "#bookmark".
                        else if (Attr(el, "anchor") is { Length: > 0 } anchor)
                            uri = new Uri("#" + anchor, UriKind.Relative);
                        ConvertInlines(el.ChildElements, para, paraFmt, uri ?? link);
                        break;
                    case "fldSimple":
                        AddInline(para, link, FieldCharInline(SimpleFieldBegin(el)));
                        ConvertInlines(el.ChildElements, para, paraFmt, link);
                        AddInline(para, link, FieldCharInline(new W.Run(new W.FieldChar { FieldCharType = W.FieldCharValues.End }).OuterXml));
                        break;
                    case "ins":
                    case "del":
                        ConvertRevision(el, para, paraFmt, link); // tracked change: DocxReaderRevisions.cs
                        break;
                    case "moveTo":
                        AddInline(para, link, MovedOpaque(el, paraFmt));
                        break;
                    case "smartTag":
                    case "customXml":
                    case "sdt":
                    case "sdtContent":
                        ConvertInlines(el.ChildElements, para, paraFmt, link);
                        break;
                    case "commentRangeStart" or "commentRangeEnd" when CommentRangeMarker(el) is Inline commentMarker:
                        AddInline(para, link, commentMarker);
                        break;
                    case "bookmarkStart":
                    case "bookmarkEnd":
                    case "commentRangeStart":
                    case "commentRangeEnd":
                    case "permStart":
                    case "permEnd":
                        AddInline(para, link, HiddenOpaque(el.CloneNode(true).OuterXml));
                        break;
                    case "moveFrom":
                        AddInline(para, link, DeletedOpaque(el, paraFmt));
                        break;
                    case "oMath":
                    case "oMathPara":
                        AddInline(para, link, EquationOpaque(el, paraFmt));
                        break;
                }
            }
            catch
            {
                // A malformed element is dropped rather than failing the whole document.
            }
        }
    }

    private void ConvertRun(W.Run r, Paragraph para, Fmt paraFmt, Uri link)
    {
        var rPr = r.RunProperties;
        var fmt = paraFmt.Clone();
        var rStyle = rPr?.RunStyle?.Val?.Value;
        foreach (var s in StyleChain(rStyle)) fmt.Merge(s.Run);
        if (link != null && (rStyle == null || !_styles.ContainsKey(rStyle)))
        {
            // Links without a defined character style still look like links.
            fmt.Color = Color.FromRgb(0x05, 0x63, 0xC1);
            fmt.Underline = true;
        }
        ReadRunProps(rPr, fmt);
        if (fmt.Hidden == true)
        {
            // Hidden text is kept as-is but not shown.
            foreach (var fc in r.Elements().Where(e => e.LocalName == "fldChar")) TrackField(fc);
            AddInline(para, link, HiddenOpaque(r.CloneNode(true).OuterXml));
            return;
        }

        var text = new System.Text.StringBuilder();
        void Flush()
        {
            if (text.Length == 0) return;
            var run = new Run(text.ToString());
            ApplyRunFormatting(run, fmt);
            if (rStyle != null) StyleOps.SetCharStyle(run, rStyle); // character style (StyleOps.cs)
            Ooxml.SetOriginalProps(run, rPr?.OuterXml);
            Ooxml.SetSnapshot(run, Ooxml.CaptureRun(run));
            AddInline(para, link, run);
            text.Clear();
        }
        // Run-internal content the editor can't edit becomes its own w:r (same rPr) inside an opaque element.
        void Opaque(OpenXmlElement c, Func<string, Inline> make)
        {
            Flush();
            var xml = RunXml(rPr, c);
            Inline inline;
            try { inline = make(xml); }
            catch { inline = HiddenOpaque(xml); }
            if (inline != null) AddInline(para, link, inline);
        }

        foreach (var c in r.ChildElements)
        {
            var name = c.LocalName;
            if (name is "rPr" or "lastRenderedPageBreak") continue;
            if (name == "fldChar")
            {
                TrackField(c);
                Opaque(c, FieldCharInline); // DocxReaderFields.cs
                continue;
            }
            if (InFieldCode || name is "instrText" or "delInstrText")
            {
                Opaque(c, HiddenOpaque); // field instructions are never displayed
                continue;
            }
            switch (name)
            {
                case "t": case "delText": text.Append(c.InnerText); break;
                case "tab": case "ptab": text.Append('\t'); break;
                case "noBreakHyphen": text.Append('-'); break;
                case "sym":
                    if (int.TryParse(Attr(c, "char"), NumberStyles.HexNumber, null, out var code))
                        text.Append(code >= 0xF000 ? '•' : (char)code);
                    break;
                case "br":
                case "cr":
                    Flush();
                    if (Attr(c, "type") == "page")
                    {
                        if (!HasVisibleContent(para)) DocHelpers.SetPageBreak(para, true);
                        else _pendingPageBreak = true;
                    }
                    else AddInline(para, link, new LineBreak());
                    break;
                case "commentReference":
                    Opaque(c, xml => CommentReferenceMarker(xml, Attr(c, "id")) ?? CommentOpaque(xml, Attr(c, "id")));
                    break;
                case "footnoteReference":
                case "endnoteReference":
                    Opaque(c, xml => NoteReferenceInline(xml, c, fmt)); // DocxReaderNotes.cs
                    break;
                case "footnoteRef":
                case "endnoteRef":
                    Opaque(c, xml => NoteMarkInline(xml, fmt));
                    break;
                case "drawing":
                case "pict":
                case "object":
                case "AlternateContent": // Word 2010+ wraps some drawings; any embedded picture is found inside
                    Opaque(c, xml => ConvertGraphic(c, xml));
                    break;
                default:
                    Opaque(c, HiddenOpaque); // e.g. soft hyphens, date/page-number placeholders, ruby
                    break;
            }
        }
        Flush();
    }

    /// <summary>True once the paragraph holds anything besides hidden markers.</summary>
    private static bool HasVisibleContent(Paragraph para) =>
        para.Inlines.Any(i => i is not InlineUIContainer { Child: OpaqueElement { Kind: OpaqueKind.Hidden } });

    /// <summary>Adds an inline to the paragraph (inside a hyperlink when needed); adjacent hidden markers are merged.</summary>
    private void AddInline(Paragraph para, Uri link, Inline inline)
    {
        var target = para.Inlines;
        if (link != null)
        {
            var h = para.Inlines.LastInline as Hyperlink;
            if (h == null || h.NavigateUri != link)
            {
                h = new Hyperlink { NavigateUri = link };
                para.Inlines.Add(h);
            }
            target = h.Inlines;
        }
        ApplyRevisionKey(inline); // inside w:ins / w:del (DocxReaderRevisions.cs)
        if (inline is InlineUIContainer { Child: OpaqueElement { Kind: OpaqueKind.Hidden } add } && Mergeable(add) && !IsFieldMark(add) &&
            target.LastInline is InlineUIContainer { Child: OpaqueElement { Kind: OpaqueKind.Hidden } prev } last && Mergeable(prev) && !IsFieldMark(prev) &&
            RevisionStore.KeyOf(last) == RevisionStore.KeyOf(inline))
        {
            last.Child = CreateHidden(prev.Xml + add.Xml);
            return;
        }
        target.Add(inline);
    }

    private void ApplyRunFormatting(TextElement el, Fmt fmt)
    {
        var sizePx = Units.PtToPx(fmt.SizePt ?? 10);
        el.FontFamily = SafeFonts.Family(fmt.Font);
        el.FontWeight = fmt.Bold == true ? FontWeights.Bold : FontWeights.Normal;
        el.FontStyle = fmt.Italic == true ? FontStyles.Italic : FontStyles.Normal;
        el.Foreground = new SolidColorBrush(fmt.Color ?? Colors.Black);

        if (el is Inline inline)
        {
            if (fmt.Highlight is Color hl && hl != Colors.Transparent) inline.Background = new SolidColorBrush(hl);
            var deco = new TextDecorationCollection();
            if (fmt.Underline == true) deco.Add(TextDecorations.Underline);
            if (fmt.Strike == true) deco.Add(TextDecorations.Strikethrough);
            if (deco.Count > 0) inline.TextDecorations = deco;
            if (fmt.VertAlign is "superscript" or "subscript")
            {
                inline.BaselineAlignment = fmt.VertAlign == "superscript" ? Formatting.Superscript : BaselineAlignment.Subscript;
                sizePx *= Formatting.ScriptScale;
            }
        }
        el.FontSize = Math.Max(1, sizePx);
    }

    /// <summary>A plain picture as an Image (null when it isn't one or can't be decoded).</summary>
    private Inline ConvertPicture(OpenXmlElement container, string runXml, double w, double h)
    {
        var blip = container.Descendants().FirstOrDefault(e => e.LocalName == "blip");
        var relId = blip != null
            ? Attr(blip, "embed")
            : Attr(container.Descendants().FirstOrDefault(e => e.LocalName == "imagedata"), "id");
        if (relId == null || _part.GetPartById(relId) is not ImagePart part) return null;

        var bytes = PartBytes(part);
        var src = LoadImageSource(bytes, part.ContentType, ref w, ref h);
        if (src == null) return null;
        var img = new System.Windows.Controls.Image { Source = src, Stretch = Stretch.Fill };
        ReadPictureLayout(container, img); // wrap, position, z-order, rotation, alt text (DocxReaderPictures.cs)
        // a picture in line is shrunk to the column; a floating one keeps its size (a page background is wider than the margins)
        var max = Page.ContentWidth;
        if (w > max && PictureLayouts.GetLayout(img)?.IsFloating != true) { h *= max / w; w = max; }
        img.Width = w;
        img.Height = h;
        img.Tag = new ImageData(bytes, part.ContentType, runXml, w, h);
        return new InlineUIContainer(img) { BaselineAlignment = BaselineAlignment.Bottom };
    }

    private static byte[] PartBytes(OpenXmlPart part)
    {
        using var s = part.GetStream();
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    /// <summary>Decodes a bitmap, or renders an EMF/WMF preview. Fills in w/h when unknown; null on failure.</summary>
    private ImageSource LoadImageSource(byte[] bytes, string contentType, ref double w, ref double h)
    {
        ImageSource src = null;
        if (!ReaderMetafile.IsMetafile(contentType, bytes))
        {
            // a bitmap with an absurd pixel count (or too many in total) is skipped (the caller shows a placeholder), never decoded
            var pixels = DocxLimits.PixelCount(bytes);
            if (pixels > DocxLimits.MaxImagePixels || _imagePixels + pixels > DocxLimits.MaxTotalImagePixels)
            {
                _unsupported.Add("pictures too large to show (kept as placeholders)");
                return null;
            }
            _imagePixels += pixels;
            try { src = DocHelpers.LoadBitmap(bytes); } catch { }
        }
        if (src == null)
        {
            try { src = DocHelpers.LoadBitmap(ReaderMetafile.RenderPng(bytes, ref w, ref h)); } catch { return null; }
        }
        if (w <= 0 || h <= 0) { w = src.Width; h = src.Height; }
        return src;
    }

    private static double CssLength(string style, string prop)
    {
        foreach (var part in style.Split(';'))
        {
            var kv = part.Split(':');
            if (kv.Length != 2 || kv[0].Trim() != prop) continue;
            var v = kv[1].Trim();
            var unit = v.Length > 2 ? v[^2..] : "";
            var n = Num(new string(v.TakeWhile(ch => char.IsDigit(ch) || ch == '.').ToArray())) ?? 0;
            return unit switch { "pt" => Units.PtToPx(n), "in" => n * 96, "cm" => n * 96 / 2.54, "mm" => n * 96 / 25.4, _ => n };
        }
        return 0;
    }

    #endregion

    #region Tables

    private Table ConvertTable(W.Table t)
    {
        var table = new Table { CellSpacing = 0 };
        var tblPr = t.GetFirstChild<W.TableProperties>();
        Ooxml.SetOriginalProps(table, tblPr?.OuterXml);
        var styleId = tblPr?.TableStyle?.Val?.Value;
        var bordered = HasBorders(Child(tblPr, "tblBorders"));
        var tableFmt = new Fmt();
        Fmt firstRowFmt = null;
        Color? firstRowShade = null;
        var firstRowOn = FirstRowLook(Child(tblPr, "tblLook"));
        foreach (var s in StyleChain(styleId))
        {
            bordered |= s.HasTableBorders;
            tableFmt.Merge(s.Run).Merge(s.Para);
            if (!firstRowOn) continue;
            if (s.FirstRow != null) (firstRowFmt ??= new Fmt()).Merge(s.FirstRow);
            firstRowShade = s.FirstRowShade ?? firstRowShade;
        }
        if (Child(tblPr, "tblBorders") is OpenXmlElement explicitBorders && !HasBorders(explicitBorders) && explicitBorders.HasChildren)
            bordered = false;

        var grid = t.GetFirstChild<W.TableGrid>()?.Elements<W.GridColumn>()
            .Select(g => Units.TwipsToPx(Num(g.Width?.Value) ?? 0)).ToList() ?? new List<double>();
        var rows = t.Elements<W.TableRow>().ToList();
        var colCount = Math.Max(grid.Count, rows.Count == 0 ? 0 : rows.Max(r => r.Elements<W.TableCell>().Sum(CellSpan)));
        if (grid.Count < colCount || grid.All(g => g <= 0))
            grid = Enumerable.Repeat(Page.ContentWidth / Math.Max(1, colCount), colCount).ToList();
        // WPF clips tables wider than the text column, so shrink to fit. The cell borders are drawn inside the column
        // widths, so a full-width table's right border ends exactly on the right margin (as in Word).
        var available = Page.ContentWidth;
        if (grid.Sum() > available)
        {
            var scale = available / grid.Sum();
            grid = grid.Select(g => g * scale).ToList();
        }
        foreach (var w in grid) table.Columns.Add(new TableColumn { Width = new GridLength(Math.Max(8, w)) });

        var group = new TableRowGroup();
        table.RowGroups.Add(group);
        var origins = new TableCell[colCount + 1];

        var firstRowCellFmt = firstRowFmt != null ? tableFmt.Clone().Merge(firstRowFmt) : tableFmt;
        foreach (var tr in rows)
        {
            var row = new TableRow();
            Ooxml.SetOriginalProps(row, tr.TableRowProperties?.OuterXml);
            ReadRowModel(row, tr.TableRowProperties); // table model (DocxReaderTables.cs)
            group.Rows.Add(row);
            var isFirst = tr == rows[0];
            var col = (int)(Num(Attr(Child(tr.TableRowProperties, "gridBefore"), "val")) ?? 0);
            foreach (var tc in tr.Elements<W.TableCell>())
            {
                var span = CellSpan(tc);
                var tcPr = tc.TableCellProperties;
                var vMerge = Child(tcPr, "vMerge");
                var vMergeVal = Attr(vMerge, "val");
                if (vMerge != null && vMergeVal != "restart" && col < origins.Length && origins[col] != null)
                {
                    origins[col].RowSpan++;
                    col += span;
                    continue;
                }

                var cell = new TableCell { ColumnSpan = span, Padding = new Thickness(7, 1, 7, 1) };
                Ooxml.SetOriginalProps(cell, tcPr?.OuterXml);
                ReadCellModel(cell, tcPr);
                ConvertBlocks(tc.ChildElements, cell.Blocks, isFirst ? firstRowCellFmt : tableFmt);
                if (cell.Blocks.Count == 0) cell.Blocks.Add(new Paragraph());
                var cellBorders = Child(tcPr, "tcBorders");
                if (bordered || HasBorders(cellBorders))
                {
                    cell.BorderBrush = Brushes.Black;
                    cell.BorderThickness = new Thickness(0.5);
                }
                if (HexColor(Attr(Child(tcPr, "shd"), "fill")) is Color fill) cell.Background = new SolidColorBrush(fill);
                else if (isFirst && firstRowShade is Color headerFill) cell.Background = new SolidColorBrush(headerFill);
                row.Cells.Add(cell);

                for (int i = col; i < col + span && i < origins.Length; i++)
                    origins[i] = vMergeVal == "restart" ? cell : null;
                col += span;
            }
        }
        if (bordered)
        {
            table.BorderBrush = Brushes.Black;
            table.BorderThickness = new Thickness(0.5);
        }
        ReadTableModel(table, tblPr, tableFmt, firstRowFmt); // model + Word-like rendering (DocxReaderTables.cs)
        return table;
    }

    /// <summary>w:tblLook firstRow="1" (or the legacy hex val with bit 0x0020).</summary>
    private static bool FirstRowLook(OpenXmlElement look)
    {
        if (look == null) return false;
        if (Attr(look, "firstRow") is string fr) return fr is "1" or "true" or "on";
        return int.TryParse(Attr(look, "val"), NumberStyles.HexNumber, null, out var v) && (v & 0x0020) != 0;
    }

    private static int CellSpan(W.TableCell tc) =>
        Math.Max(1, (int)(Num(Attr(Child(tc.TableCellProperties, "gridSpan"), "val")) ?? 1));

    #endregion
}
