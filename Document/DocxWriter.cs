using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using A = DocumentFormat.OpenXml.Drawing;
using DW = DocumentFormat.OpenXml.Drawing.Wordprocessing;
using PIC = DocumentFormat.OpenXml.Drawing.Pictures;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace OpenPage.Document;

/// <summary>Converts a WPF FlowDocument into a .docx file (preserve mode lives in DocxPreserver.cs).</summary>
public partial class DocxWriter
{
    private class ListDef
    {
        public int NumId;
        public int AbstractId;
        public bool Existing; // reuses a numbering definition already in the package
        public int Start = 1;
        public readonly Dictionary<int, TextMarkerStyle> Markers = new();
        public ListDefinition Definition; // multilevel list definition (DocxWriterStyles.cs)
        public int ExistingAbstract = -1, OverrideLevel, OverrideStart; // restart of an existing abstractNum
    }

    private MainDocumentPart _main;
    private OpenXmlPart _part; // part being written (main document or a header/footer): new pictures and links go there
    private PageSetup _page;
    private readonly List<ListDef> _lists = new();
    private uint _drawingId = 1;
    private DocumentReview _review; // comments (DocxWriterComments.cs), notes, track changes; null = none

    /// <param name="sourcePackage">Original .docx bytes; when given, a copy of that package is edited and only its body replaced.</param>
    /// <param name="sections">Sections and headers/footers (see Sections.cs); null = one section using page.</param>
    /// <param name="finish">Optional in-memory post-processing of the package (bytes, wasFreshPackage), e.g. core properties.</param>
    public static void Save(FlowDocument doc, PageSetup page, string path, byte[] sourcePackage = null, DocumentSections sections = null,
                            DocumentReview review = null, Func<byte[], bool, byte[]> finish = null)
    {
        // Build in memory first, apply the finishing step (core properties) there, then write once and atomically.
        byte[] bytes = null;
        var fresh = false;
        if (sourcePackage != null)
        {
            try { bytes = SavePreserving(doc, page, sourcePackage, sections, review); }
            catch (Exception ex)
            {
                // A damaged original must not make the document unsaveable: fall back to a fresh package.
                System.Diagnostics.Trace.WriteLine("DocxWriter: preserve mode failed, writing a new package: " + ex);
            }
        }
        if (bytes == null)
        {
            using var ms = new MemoryStream();
            using (var pkg = WordprocessingDocument.Create(ms, WordprocessingDocumentType.Document))
            {
                new DocxWriter { _page = page, _sections = sections, _review = review }.Write(pkg, doc);
            }
            bytes = ms.ToArray();
            fresh = true;
        }
        if (finish != null) bytes = finish(bytes, fresh);
        AtomicFile.Write(path, bytes);
    }

    private void Write(WordprocessingDocument pkg, FlowDocument doc)
    {
        _main = pkg.AddMainDocumentPart();
        _part = _main;
        PrepareSheetStyles(doc); // the document's styles (DocxWriterStyles.cs)
        var body = new W.Body();
        _main.Document = new W.Document(body);

        var styles = _main.AddNewPart<StyleDefinitionsPart>();
        styles.Styles = AddSheetStyles(BuildStyles());

        var sections = _sections ?? DocumentSections.ForPage(_page);
        var ordered = PrepareSections(sections, doc, includeFinal: true);
        PrepareHeadersFooters(ordered);
        PrepareComments(doc); // DocxWriterComments.cs
        PrepareNotes(); // DocxWriterNotes.cs

        foreach (var el in WriteBlocks(doc.Blocks))
            body.Append(el);
        AddTableStyles(); // table styles the tables use (DocxWriterTables.cs)
        body.Append(BuildSection(sections.Final, _page));
        AddFieldStyles(styles.Styles, body); // DocxWriterFields.cs
        FinishNotes(body);
        if (sections.DifferentOddEven)
        {
            var settings = _main.AddNewPart<DocumentSettingsPart>();
            settings.Settings = new W.Settings(new W.EvenAndOddHeaders());
            settings.Settings.Save();
        }
        WriteRevisionSettingsNew(); // w:trackRevisions (DocxWriterRevisions.cs)

        if (_lists.Count > 0)
        {
            var numbering = _main.AddNewPart<NumberingDefinitionsPart>();
            numbering.Numbering = BuildNumbering();
        }
        WriteCommentParts(); // DocxWriterComments.cs
        _main.Document.Save();
    }

    #region Blocks

    private IEnumerable<OpenXmlElement> WriteBlocks(BlockCollection blocks) => blocks.SelectMany(WriteBlock);

    private IEnumerable<OpenXmlElement> WriteBlock(Block block)
    {
        switch (block)
        {
            case Paragraph p:
                yield return WriteParagraph(p, null, 0);
                break;
            case List list:
                var def = NewListDef(list);
                var items = WriteList(list, def, 0).ToList();
                // The gap after the whole list lives on the List element; Word wants it on the last paragraph.
                if (list.Margin.Bottom > 0.5 && items.LastOrDefault() is W.Paragraph last)
                {
                    var pPr = last.ParagraphProperties ??= new W.ParagraphProperties();
                    var spacing = pPr.SpacingBetweenLines;
                    if (spacing == null)
                    {
                        spacing = new W.SpacingBetweenLines();
                        // Keep schema order: spacing goes before ind/jc/rPr.
                        var anchor = pPr.ChildElements.FirstOrDefault(c => c is W.Indentation or W.Justification or W.ParagraphMarkRunProperties);
                        if (anchor != null) pPr.InsertBefore(spacing, anchor); else pPr.Append(spacing);
                    }
                    spacing.After = ((int)Math.Round(Units.PxToPt(list.Margin.Bottom) * 20)).ToString();
                }
                foreach (var el in items) yield return el;
                break;
            case Table t:
                yield return WriteTable(t);
                break;
            case Section toc when FieldOps.IsToc(toc): // table of contents (DocxWriterFields.cs)
                foreach (var el in WriteTocSection(toc)) yield return el;
                break;
            case Section s:
                foreach (var el in WriteBlocks(s.Blocks)) yield return el;
                break;
            case BlockUIContainer bui when bui.Child is Image img:
                var para = new W.Paragraph();
                if (Picture(img) is OpenXmlElement r) para.Append(r);
                yield return para;
                break;
            case BlockUIContainer { Child: OpaqueElement oe } when _preserve:
                foreach (var el in OpaqueBlocks(oe.Xml)) yield return el;
                break;
            case BlockUIContainer bui when EmbeddedRepair.IsPlaceholder(bui.Child):
                EmbeddedRepair.ReportSkipped(bui); // lost by WPF undo and never repaired: leave it out (EmbeddedRepair.cs)
                break;
        }
    }

    private ListDef NewListDef(List list)
    {
        if (NewListDefFor(list) is ListDef special) return special; // multilevel definitions, restarts (DocxWriterStyles.cs)
        ListDef def;
        if (_preserve && Ooxml.GetNumId(list) > 0)
            def = new ListDef { NumId = Ooxml.GetNumId(list), Existing = true };
        else if (_preserve)
            def = new ListDef { NumId = ++_maxNumId, Start = Math.Max(1, list.StartIndex) };
        else
            def = new ListDef { NumId = _lists.Count + 1, AbstractId = _lists.Count + 1, Start = Math.Max(1, list.StartIndex) };
        _lists.Add(def);
        return def;
    }

    private IEnumerable<OpenXmlElement> WriteList(List list, ListDef def, int level)
    {
        level = ListOps.LevelOf(list, level); // explicit w:ilvl (ListOps.cs)
        def.Markers.TryAdd(level, list.MarkerStyle);
        foreach (var item in list.ListItems)
        {
            var first = true;
            foreach (var block in item.Blocks)
            {
                switch (block)
                {
                    case Paragraph p:
                        var wp = WriteParagraph(p, first ? def.NumId : null, level);
                        if (!first)
                        {
                            var pPr = wp.ParagraphProperties ??= new W.ParagraphProperties();
                            pPr.Indentation ??= new W.Indentation();
                            pPr.Indentation.Left = (720 * (level + 1)).ToString();
                        }
                        first = false;
                        yield return wp;
                        break;
                    case List nested:
                        // A nested list built from its own numbering definition keeps it.
                        var nestedDef = _preserve && Ooxml.GetNumId(nested) > 0 && Ooxml.GetNumId(nested) != def.NumId || ListOps.GetStartOverride(nested) > 0 ? NewListDef(nested) : def;
                        foreach (var el in WriteList(nested, nestedDef, Math.Min(8, level + 1))) yield return el;
                        break;
                    default:
                        foreach (var el in WriteBlock(block)) yield return el;
                        break;
                }
            }
        }
    }

    /// <summary>A paragraph, with the w:sectPr of the section it ends (if any; never inside a table).</summary>
    private W.Paragraph WriteParagraph(Paragraph p, int? numId, int level)
    {
        var para = WriteParagraphCore(p, numId, level);
        FixFieldStyle(p, para); // TOC n / Caption styles in new files (DocxWriterFields.cs)
        if (_tableDepth == 0 && _sectionEnds.TryGetValue(p, out var section))
        {
            var pPr = para.ParagraphProperties;
            if (pPr == null) para.PrependChild(pPr = new W.ParagraphProperties());
            pPr.SectionProperties = SectionXml(section, section.Page);
        }
        return para;
    }

    private W.Paragraph WriteParagraphCore(Paragraph p, int? numId, int level)
    {
        if (_preserve && Ooxml.GetSnapshot(p) is ParagraphSnapshot snap)
        {
            try { return PreservedParagraph(p, snap, numId, level); }
            catch (Exception ex) { System.Diagnostics.Trace.WriteLine("DocxWriter: paragraph fallback: " + ex.Message); }
        }

        var style = SheetParaStyle(p) ?? DocStyles.Of(p); // the document's own style (DocxWriterStyles.cs)
        var pPr = new W.ParagraphProperties();

        // In preserve mode Tag may be any style of the original package; only reference styles that will exist.
        var styleId = _preserve ? StyleRef(p.Tag as string) : style != DocStyles.Normal ? style.Id : null;
        if (styleId == null && numId != null) styleId = StyleRef("ListParagraph");
        if (styleId != null) pPr.Append(new W.ParagraphStyleId { Val = styleId });
        if (p.BreakPageBefore) pPr.Append(new W.PageBreakBefore());
        if (numId != null)
            pPr.Append(new W.NumberingProperties(new W.NumberingLevelReference { Val = level }, new W.NumberingId { Val = numId.Value }));

        var spacing = new W.SpacingBetweenLines();
        var before = Twips(p.Margin.Top);
        var after = Twips(p.Margin.Bottom);
        if (before != (int)Math.Round(style.SpaceBeforePt * 20)) spacing.Before = before.ToString();
        if (after != (int)Math.Round(style.SpaceAfterPt * 20)) spacing.After = after.ToString();
        SetLineSpacing(p, spacing);
        if (spacing.HasAttributes) pPr.Append(spacing);

        var ind = new W.Indentation();
        if (numId == null && p.Margin.Left > 0.5) ind.Left = Units.PxToTwips(p.Margin.Left).ToString();
        if (p.Margin.Right > 0.5) ind.Right = Units.PxToTwips(p.Margin.Right).ToString();
        if (p.TextIndent > 0.5) ind.FirstLine = Units.PxToTwips(p.TextIndent).ToString();
        else if (p.TextIndent < -0.5) ind.Hanging = Units.PxToTwips(-p.TextIndent).ToString();
        if (ind.HasAttributes) pPr.Append(ind);

        if (p.TextAlignment != style.Alignment) pPr.Append(Justify(p.TextAlignment));

        // Paragraph mark formatting keeps empty paragraphs at the right height.
        // (In preserve mode only when the style's values are known, i.e. a catalog style.)
        if ((!_preserve || DocStyles.Find(p.Tag as string) != null) && BuildRunProps(p, style, false) is W.RunProperties markProps)
            pPr.Append(new W.ParagraphMarkRunProperties(markProps.ChildElements.Select(c => c.CloneNode(true))));

        var para = new W.Paragraph();
        if (pPr.HasChildren) para.Append(pPr);
        WriteInlines(p.Inlines, para, _preserve ? BaseFromParagraph(p) : style, false);
        return para;
    }

    /// <summary>Margin in px → spacing in twentieths of a point.</summary>
    private static int Twips(double px) => (int)Math.Round(Units.PxToPt(px) * 20);

    private static W.Justification Justify(TextAlignment a) => new()
    {
        Val = a switch
        {
            TextAlignment.Center => W.JustificationValues.Center,
            TextAlignment.Right => W.JustificationValues.Right,
            TextAlignment.Justify => W.JustificationValues.Both,
            _ => W.JustificationValues.Left,
        }
    };

    /// <summary>Writes the paragraph's line height into w:spacing (line/lineRule); false when it has none.</summary>
    private static bool SetLineSpacing(Paragraph p, W.SpacingBetweenLines spacing)
    {
        if (!double.IsNaN(p.LineHeight) && p.LineStackingStrategy == LineStackingStrategy.BlockLineHeight)
        {
            spacing.Line = Units.PxToTwips(p.LineHeight).ToString();
            spacing.LineRule = W.LineSpacingRuleValues.Exact;
            return true;
        }
        if (!double.IsNaN(p.LineHeight) && p.FontSize > 0)
        {
            var factor = p.LineHeight / (p.FontSize * DocStyles.SingleLineRatio);
            spacing.Line = ((int)Math.Round(240 * factor)).ToString();
            spacing.LineRule = W.LineSpacingRuleValues.Auto;
            return true;
        }
        return false;
    }

    #endregion

    #region Inlines

    private void WriteInlines(InlineCollection inlines, OpenXmlCompositeElement target, ParaStyle style, bool inLink)
    {
        var outer = target;
        foreach (var inline in inlines)
        {
            target = RevisionTarget(outer, inline); // a tracked change goes inside w:ins / w:del (DocxWriterRevisions.cs)
            switch (inline)
            {
                case Run run when DocumentSections.GetFieldCode(run) is string code:
                    WriteField(run, code, target, style, inLink);
                    break;
                case Run run:
                    if (!string.IsNullOrEmpty(run.Text)) target.Append(WriteRun(run, style, inLink));
                    break;
                case LineBreak lb:
                    target.Append(new W.Run(new W.Break()));
                    break;
                case Hyperlink h when h.NavigateUri is { IsAbsoluteUri: true } uri && SafeLinks.IsAllowed(uri) && !inLink:
                    // Other schemes (file:, UNC, javascript:, ...) fall through to Span: the text is kept, the link is dropped.
                    // Preserve mode: reuse the original package's relationship for the same target.
                    var rel = (_preserve ? _part.HyperlinkRelationships.FirstOrDefault(x => x.IsExternal && x.Uri == uri) : null)
                              ?? _part.AddHyperlinkRelationship(uri, true);
                    var wl = new W.Hyperlink { Id = rel.Id, History = true };
                    WriteInlines(h.Inlines, wl, style, true);
                    target.Append(wl);
                    break;
                case Hyperlink h when h.NavigateUri is { IsAbsoluteUri: false } local && local.OriginalString.StartsWith('#') && !inLink:
                    // Link to a bookmark inside the document.
                    var anchorLink = new W.Hyperlink { Anchor = local.OriginalString[1..], History = true };
                    WriteInlines(h.Inlines, anchorLink, style, true);
                    target.Append(anchorLink);
                    break;
                case Span span:
                    WriteInlines(span.Inlines, target, style, inLink);
                    break;
                case InlineUIContainer note when NoteOps.IsNoteContainer(note):
                    WriteNoteInline(note, target); // DocxWriterNotes.cs
                    break;
                case InlineUIContainer iui when iui.Child is Image img:
                    if (Picture(img) is OpenXmlElement pic) target.Append(pic);
                    break;
                case AnchoredBlock anchored:
                    WriteAnchoredPicture(anchored, target); // picture with text wrapping (DocxWriterPictures.cs)
                    break;
                case InlineUIContainer { Child: CommentAnchor ca }:
                    WriteCommentAnchor(ca, target); // DocxWriterComments.cs
                    break;
                case InlineUIContainer { Child: OpaqueElement fe } when !_preserve && FieldOps.IsWritableMarkup(fe):
                    AppendOpaque(target, fe.Xml); // field codes and TOC leaders go into new files too (FieldOps.cs)
                    break;
                case InlineUIContainer { Child: OpaqueElement oe } when _preserve:
                    AppendOpaque(target, oe.Xml);
                    break;
                case InlineUIContainer iui when EmbeddedRepair.IsPlaceholder(iui.Child):
                    EmbeddedRepair.ReportSkipped(iui); // lost by WPF undo and never repaired: leave it out (EmbeddedRepair.cs)
                    break;
            }
            FinishRevisionTarget(outer, target, inline);
        }
    }

    private W.Run WriteRun(Run run, ParaStyle style, bool inLink)
    {
        var r = new W.Run();
        W.RunProperties rp = null;
        if (!(_preserve && Ooxml.GetSnapshot(run) is RunSnapshot snap && TryPreservedRunProps(run, snap, out rp)))
            rp = BuildRunProps(run, style, inLink);
        if (rp is { HasChildren: true }) r.Append(rp);
        var parts = run.Text.Replace("\r\n", "\n").Split('\t');
        for (int i = 0; i < parts.Length; i++)
        {
            if (i > 0) r.Append(new W.TabChar());
            var lines = parts[i].Split('\n');
            for (int j = 0; j < lines.Length; j++)
            {
                if (j > 0) r.Append(new W.Break());
                if (lines[j].Length > 0) r.Append(RunText(run, lines[j])); // w:delText in a tracked deletion (DocxWriterRevisions.cs)
            }
        }
        return r;
    }

    /// <summary>Gets a non-inherited inline property, looking through enclosing spans.</summary>
    private static object LocalInlineValue(TextElement el, DependencyProperty dp)
    {
        for (var cur = el; cur is Inline; cur = cur.Parent as TextElement)
        {
            var v = cur.ReadLocalValue(dp);
            if (v != DependencyProperty.UnsetValue) return v;
        }
        return null;
    }

    private W.RunProperties BuildRunProps(TextElement el, ParaStyle style, bool inLink)
    {
        style = CellBase(style); // inside a styled table cell: the table style's text formatting is the base (DocxWriterTables.cs)
        var rp = new W.RunProperties();
        style = CharStyleBase(el, style); // character style values aren't direct formatting (DocxWriterStyles.cs)
        if (inLink && StyleRef("Hyperlink") is string linkStyle) rp.Append(new W.RunStyle { Val = linkStyle });
        if (rp.RunStyle == null && CharStyleRef(el) is string charStyle) rp.Append(new W.RunStyle { Val = charStyle });

        var font = el.FontFamily?.Source?.Split(',')[0].Trim();
        if (!string.IsNullOrEmpty(font) && !font.Equals(style.Font, StringComparison.OrdinalIgnoreCase))
            rp.Append(new W.RunFonts { Ascii = font, HighAnsi = font, ComplexScript = font, EastAsia = font });

        var bold = el.FontWeight.ToOpenTypeWeight() >= 600;
        if (bold != style.Bold) rp.Append(new W.Bold { Val = OnOffValue.FromBoolean(bold) });
        var italic = el.FontStyle != FontStyles.Normal;
        if (italic != style.Italic) rp.Append(new W.Italic { Val = OnOffValue.FromBoolean(italic) });

        var decorations = LocalInlineValue(el, Inline.TextDecorationsProperty) as TextDecorationCollection;
        if (decorations?.Any(d => d.Location == TextDecorationLocation.Strikethrough) == true) rp.Append(new W.Strike());

        if (el.Foreground is SolidColorBrush fg && fg.Color != style.Color && !inLink)
            rp.Append(new W.Color { Val = Hex(fg.Color) });

        var baseline = LocalInlineValue(el, Inline.BaselineAlignmentProperty) as BaselineAlignment?;
        var script = baseline is Formatting.Superscript or BaselineAlignment.Subscript;
        var sizePt = Units.PxToPt(el.FontSize) / (script ? Formatting.ScriptScale : 1);
        var halfPts = (int)Math.Round(sizePt * 2);
        if (halfPts != (int)Math.Round(style.SizePt * 2) && halfPts > 0)
        {
            rp.Append(new W.FontSize { Val = halfPts.ToString() });
            rp.Append(new W.FontSizeComplexScript { Val = halfPts.ToString() });
        }

        var background = LocalInlineValue(el, TextElement.BackgroundProperty) as SolidColorBrush;
        W.HighlightColorValues? highlight = null;
        if (background != null && background.Color.A > 0)
        {
            highlight = HighlightFor(background.Color);
            if (highlight != null) rp.Append(new W.Highlight { Val = highlight.Value });
        }

        if (decorations?.Any(d => d.Location == TextDecorationLocation.Underline) == true && !inLink)
            rp.Append(new W.Underline { Val = W.UnderlineValues.Single });

        if (background != null && background.Color.A > 0 && highlight == null)
            rp.Append(new W.Shading { Val = W.ShadingPatternValues.Clear, Color = "auto", Fill = Hex(background.Color) });

        if (script)
            rp.Append(new W.VerticalTextAlignment
            {
                Val = baseline == Formatting.Superscript ? W.VerticalPositionValues.Superscript : W.VerticalPositionValues.Subscript
            });

        return rp.HasChildren ? rp : null;
    }

    private static string Hex(Color c) => $"{c.R:X2}{c.G:X2}{c.B:X2}";

    private static W.HighlightColorValues? HighlightFor(Color c)
    {
        var map = new (Color, W.HighlightColorValues)[]
        {
            (Colors.Yellow, W.HighlightColorValues.Yellow), (Color.FromRgb(0, 255, 0), W.HighlightColorValues.Green),
            (Colors.Cyan, W.HighlightColorValues.Cyan), (Colors.Magenta, W.HighlightColorValues.Magenta),
            (Colors.Blue, W.HighlightColorValues.Blue), (Colors.Red, W.HighlightColorValues.Red),
            (Colors.DarkBlue, W.HighlightColorValues.DarkBlue), (Colors.DarkCyan, W.HighlightColorValues.DarkCyan),
            (Colors.DarkGreen, W.HighlightColorValues.DarkGreen), (Colors.DarkMagenta, W.HighlightColorValues.DarkMagenta),
            (Colors.DarkRed, W.HighlightColorValues.DarkRed), (Colors.Olive, W.HighlightColorValues.DarkYellow),
            (Colors.DarkGray, W.HighlightColorValues.DarkGray), (Colors.LightGray, W.HighlightColorValues.LightGray),
            (Colors.Black, W.HighlightColorValues.Black),
        };
        foreach (var (color, value) in map)
            if (color.R == c.R && color.G == c.G && color.B == c.B) return value;
        return null;
    }

    private OpenXmlElement Picture(Image img) => img is Shapes.ShapeElement shape
        ? Shape(shape) // DocxWriterShapes.cs
        : WithPictureLayout(img, (_preserve ? PreservedPicture(img) : null) ?? WritePicture(img)); // layout: DocxWriterPictures.cs

    private static (double W, double H) ImageSize(Image img)
    {
        var w = double.IsNaN(img.Width) ? img.ActualWidth : img.Width;
        var h = double.IsNaN(img.Height) ? img.ActualHeight : img.Height;
        if ((w <= 0 || h <= 0) && img.Source is ImageSource src) { w = src.Width; h = src.Height; }
        return (w, h);
    }

    private W.Run WritePicture(Image img)
    {
        var data = DocHelpers.GetImageData(img);
        if (data == null) return null;
        var part = _part switch
        {
            HeaderPart hp => hp.AddImagePart(data.ContentType),
            FooterPart fp => fp.AddImagePart(data.ContentType),
            WordprocessingCommentsPart cp => cp.AddImagePart(data.ContentType),
            FootnotesPart np => np.AddImagePart(data.ContentType),
            EndnotesPart ep => ep.AddImagePart(data.ContentType),
            _ => _main.AddImagePart(data.ContentType),
        };
        using (var s = new MemoryStream(data.Bytes)) part.FeedData(s);
        var relId = _part.GetIdOfPart(part);

        var (w, h) = ImageSize(img);
        long cx = Units.PxToEmu(w), cy = Units.PxToEmu(h);
        var id = _drawingId++;
        _usedDocPr.Add(id);

        var inline = new DW.Inline(
            new DW.Extent { Cx = cx, Cy = cy },
            new DW.EffectExtent { LeftEdge = 0L, TopEdge = 0L, RightEdge = 0L, BottomEdge = 0L },
            new DW.DocProperties { Id = id, Name = "Picture " + id },
            new DW.NonVisualGraphicFrameDrawingProperties(new A.GraphicFrameLocks { NoChangeAspect = true }),
            new A.Graphic(new A.GraphicData(
                new PIC.Picture(
                    new PIC.NonVisualPictureProperties(
                        new PIC.NonVisualDrawingProperties { Id = 0U, Name = "Picture " + id },
                        new PIC.NonVisualPictureDrawingProperties()),
                    new PIC.BlipFill(new A.Blip { Embed = relId }, new A.Stretch(new A.FillRectangle())),
                    new PIC.ShapeProperties(
                        new A.Transform2D(new A.Offset { X = 0L, Y = 0L }, new A.Extents { Cx = cx, Cy = cy }),
                        new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle })))
            { Uri = "http://schemas.openxmlformats.org/drawingml/2006/picture" }))
        {
            DistanceFromTop = 0U, DistanceFromBottom = 0U, DistanceFromLeft = 0U, DistanceFromRight = 0U,
        };
        return new W.Run(new W.Drawing(inline));
    }

    #endregion

    #region Tables

    private W.Table WriteTable(Table t)
    {
        var colCount = Math.Max(t.Columns.Count, t.RowGroups.SelectMany(g => g.Rows).Select(r => r.Cells.Sum(c => c.ColumnSpan)).DefaultIfEmpty(1).Max());
        var widths = new double[colCount];
        var fallback = _page.ContentWidth / colCount;
        for (int i = 0; i < colCount; i++)
            widths[i] = i < t.Columns.Count && t.Columns[i].Width.IsAbsolute ? t.Columns[i].Width.Value : fallback;
        // Full-width tables are exactly the text width on screen (the reader shrinks wider ones to it, new tables are made
        // that wide), so they are saved as Word writes them: gridCol widths summing to the text width.
        var total = widths.Sum();
        // Whole twips per column, rounded cumulatively so gridCol/tcW widths add up to the rounded total.
        double sumPx = 0;
        int sumTwips = 0;
        for (int i = 0; i < colCount; i++)
        {
            sumPx = i == colCount - 1 ? total : sumPx + widths[i];
            var twips = Units.PxToTwips(sumPx) - sumTwips;
            sumTwips += twips;
            widths[i] = twips / 15.0;
        }

        var bordered = t.BorderThickness.Left > 0 || t.RowGroups.SelectMany(g => g.Rows).SelectMany(r => r.Cells).Any(c => c.BorderThickness.Left > 0);

        // Preserve mode keeps the original table properties (style, look, borders, widths, cell margins).
        var tblPr = _preserve ? ParseProps<W.TableProperties>(Ooxml.GetOriginalProps(t)) : null;
        if (tblPr == null && HasModel(t)) tblPr = new W.TableProperties(); // filled from the table model below
        if (tblPr == null)
        {
            tblPr = new W.TableProperties();
            if (bordered && StyleRef("TableGrid") is string grid) tblPr.Append(new W.TableStyle { Val = grid });
            tblPr.Append(new W.TableWidth { Width = "0", Type = W.TableWidthUnitValues.Auto });
            tblPr.Append(new W.TableLayout { Type = W.TableLayoutValues.Fixed });
            tblPr.Append(new W.TableLook { Val = "04A0", FirstRow = true, LastRow = false, FirstColumn = true, LastColumn = false, NoHorizontalBand = false, NoVerticalBand = true });
        }
        WriteTableModel(tblPr, t); // DocxWriterTables.cs

        var table = new W.Table(tblPr);
        table.Append(new W.TableGrid(widths.Select(w => new W.GridColumn { Width = Units.PxToTwips(w).ToString() })));

        // Remaining vertically merged rows (and their column span and first cell) per grid column.
        var pending = new (int Rows, int Span, TableCell Origin)[colCount];
        _tableDepth++;
        foreach (var row in t.RowGroups.SelectMany(g => g.Rows))
        {
            var tr = new W.TableRow();
            if (WriteRowModel(_preserve ? PreservedRowProps(row) : null, row) is W.TableRowProperties trPr) tr.Append(trPr); // DocxWriterTables.cs
            int col = 0, cellIndex = 0;
            while (col < colCount)
            {
                if (pending[col].Rows > 0)
                {
                    var span = pending[col].Span;
                    pending[col].Rows--;
                    tr.Append(BuildCell(widths, col, span, null, W.MergedCellValues.Continue, pending[col].Origin));
                    col += span;
                    continue;
                }
                if (cellIndex >= row.Cells.Count) break;
                var cell = row.Cells[cellIndex++];
                var colSpan = Math.Clamp(cell.ColumnSpan, 1, colCount - col);
                W.MergedCellValues? merge = null;
                if (cell.RowSpan > 1)
                {
                    merge = W.MergedCellValues.Restart;
                    pending[col] = (cell.RowSpan - 1, colSpan, cell);
                }
                tr.Append(BuildCell(widths, col, colSpan, cell, merge));
                col += colSpan;
            }
            table.Append(tr);
        }
        _tableDepth--;
        return table;
    }

    private W.TableCell BuildCell(double[] widths, int col, int span, TableCell cell, W.MergedCellValues? merge, TableCell origin = null)
    {
        var width = widths.Skip(col).Take(span).Sum();
        var tcPr = _preserve ? PreservedCellProps(cell ?? origin, cell != null, width, span, merge) : null;
        var fromOriginal = tcPr != null;
        if (tcPr == null)
        {
            tcPr = new W.TableCellProperties(new W.TableCellWidth { Width = Units.PxToTwips(width).ToString(), Type = W.TableWidthUnitValues.Dxa });
            if (span > 1) tcPr.Append(new W.GridSpan { Val = span });
            if (merge != null) tcPr.Append(merge == W.MergedCellValues.Restart ? new W.VerticalMerge { Val = merge.Value } : new W.VerticalMerge()); // continuation: bare w:vMerge, as Word writes it
            if (cell?.Background is SolidColorBrush bg && bg.Color.A > 0 && TableOps.GetCellProps(cell) == null)
                tcPr.Append(new W.Shading { Val = W.ShadingPatternValues.Clear, Color = "auto", Fill = Hex(bg.Color) });
        }

        WriteCellModel(tcPr, cell ?? origin, fromOriginal, span); // DocxWriterTables.cs
        var tc = new W.TableCell(tcPr);
        if (cell != null)
            foreach (var el in WriteCellBlocks(cell)) tc.Append(el);
        if (tc.LastChild is not W.Paragraph) tc.Append(new W.Paragraph());
        return tc;
    }

    #endregion

    #region Styles, numbering, section

    private static W.Styles BuildStyles()
    {
        var styles = new W.Styles(BuildDocDefaults());
        foreach (var s in CatalogStyles()) styles.Append(s);
        return styles;
    }

    private static W.DocDefaults BuildDocDefaults() =>
        new(
            new W.RunPropertiesDefault(new W.RunPropertiesBaseStyle(
                new W.RunFonts { Ascii = DocStyles.DefaultFont, HighAnsi = DocStyles.DefaultFont, EastAsia = DocStyles.DefaultFont, ComplexScript = DocStyles.DefaultFont },
                new W.FontSize { Val = "22" },
                new W.FontSizeComplexScript { Val = "22" },
                new W.Languages { Val = "en-US" })),
            new W.ParagraphPropertiesDefault(new W.ParagraphPropertiesBaseStyle(
                new W.SpacingBetweenLines { After = "160", Line = "259", LineRule = W.LineSpacingRuleValues.Auto })));

    /// <summary>Every style OpenPage defines: the DocStyles catalog, ListParagraph, Hyperlink, TableNormal, TableGrid.</summary>
    private static IEnumerable<W.Style> CatalogStyles()
    {
        foreach (var s in DocStyles.All)
        {
            var style = new W.Style { Type = W.StyleValues.Paragraph, StyleId = s.Id };
            if (s == DocStyles.Normal) style.Default = true;
            style.Append(new W.StyleName { Val = s.Name });
            if (s != DocStyles.Normal)
            {
                style.Append(new W.BasedOn { Val = "Normal" });
                style.Append(new W.NextParagraphStyle { Val = "Normal" });
            }
            style.Append(new W.UIPriority { Val = s.UiPriority });
            style.Append(new W.PrimaryStyle());

            var pPr = new W.StyleParagraphProperties();
            if (s.OutlineLevel >= 0) { pPr.Append(new W.KeepNext()); pPr.Append(new W.KeepLines()); }
            if (s != DocStyles.Normal)
                pPr.Append(new W.SpacingBetweenLines { Before = ((int)(s.SpaceBeforePt * 20)).ToString(), After = ((int)(s.SpaceAfterPt * 20)).ToString() });
            if (s.Alignment == TextAlignment.Center) pPr.Append(new W.Justification { Val = W.JustificationValues.Center });
            if (s.OutlineLevel >= 0) pPr.Append(new W.OutlineLevel { Val = s.OutlineLevel });
            if (pPr.HasChildren) style.Append(pPr);

            var rPr = new W.StyleRunProperties();
            if (s.Font != DocStyles.DefaultFont) rPr.Append(new W.RunFonts { Ascii = s.Font, HighAnsi = s.Font, EastAsia = s.Font, ComplexScript = s.Font });
            if (s.Bold) rPr.Append(new W.Bold());
            if (s.Italic) rPr.Append(new W.Italic());
            if (s.Color != Colors.Black) rPr.Append(new W.Color { Val = Hex(s.Color) });
            if (s.SizePt != DocStyles.DefaultSizePt)
            {
                rPr.Append(new W.FontSize { Val = ((int)(s.SizePt * 2)).ToString() });
                rPr.Append(new W.FontSizeComplexScript { Val = ((int)(s.SizePt * 2)).ToString() });
            }
            if (rPr.HasChildren) style.Append(rPr);
            yield return style;
        }

        foreach (var c in CharacterCatalogStyles()) yield return c; // Strong, Emphasis... (DocxWriterStyles.cs)

        yield return new W.Style(
            new W.StyleName { Val = "List Paragraph" },
            new W.BasedOn { Val = "Normal" },
            new W.UIPriority { Val = 34 },
            new W.PrimaryStyle(),
            new W.StyleParagraphProperties(new W.Indentation { Left = "720" }, new W.ContextualSpacing()))
        { Type = W.StyleValues.Paragraph, StyleId = "ListParagraph" };

        yield return new W.Style(
            new W.StyleName { Val = "Hyperlink" },
            new W.UIPriority { Val = 99 },
            new W.StyleRunProperties(new W.Color { Val = "0563C1" }, new W.Underline { Val = W.UnderlineValues.Single }))
        { Type = W.StyleValues.Character, StyleId = "Hyperlink" };

        yield return new W.Style(
            new W.StyleName { Val = "Normal Table" },
            new W.UIPriority { Val = 99 },
            new W.SemiHidden(),
            new W.StyleTableProperties(
                new W.TableIndentation { Width = 0, Type = W.TableWidthUnitValues.Dxa },
                new W.TableCellMarginDefault(
                    new W.TopMargin { Width = "0", Type = W.TableWidthUnitValues.Dxa },
                    new W.TableCellLeftMargin { Width = 108, Type = W.TableWidthValues.Dxa },
                    new W.BottomMargin { Width = "0", Type = W.TableWidthUnitValues.Dxa },
                    new W.TableCellRightMargin { Width = 108, Type = W.TableWidthValues.Dxa })))
        { Type = W.StyleValues.Table, StyleId = "TableNormal", Default = true };

        static W.BorderType Line<T>() where T : W.BorderType, new() => new T { Val = W.BorderValues.Single, Size = 4, Space = 0, Color = "auto" };
        yield return new W.Style(
            new W.StyleName { Val = "Table Grid" },
            new W.BasedOn { Val = "TableNormal" },
            new W.UIPriority { Val = 39 },
            new W.StyleParagraphProperties(new W.SpacingBetweenLines { After = "0", Line = "240", LineRule = W.LineSpacingRuleValues.Auto }),
            new W.StyleTableProperties(new W.TableBorders(
                Line<W.TopBorder>(), Line<W.LeftBorder>(), Line<W.BottomBorder>(), Line<W.RightBorder>(),
                Line<W.InsideHorizontalBorder>(), Line<W.InsideVerticalBorder>())))
        { Type = W.StyleValues.Table, StyleId = "TableGrid" };
    }

    private W.Numbering BuildNumbering()
    {
        var numbering = new W.Numbering();
        foreach (var def in _lists)
            numbering.Append(BuildAbstractNum(def));
        foreach (var def in _lists)
            numbering.Append(NumInstance(def));
        return numbering;
    }

    private W.AbstractNum BuildAbstractNum(ListDef def)
    {
        if (def.Definition != null) return BuildDefinedAbstractNum(def); // DocxWriterStyles.cs
        var abs = new W.AbstractNum { AbstractNumberId = def.AbstractId };
        abs.Append(new W.MultiLevelType { Val = W.MultiLevelValues.HybridMultilevel });
        var topMarker = def.Markers.GetValueOrDefault(0, TextMarkerStyle.Disc);
        for (int lvl = 0; lvl < 9; lvl++)
        {
            var marker = def.Markers.TryGetValue(lvl, out var m) ? m : DefaultMarker(topMarker, lvl);
            abs.Append(BuildLevel(lvl, marker, lvl == 0 ? def.Start : 1));
        }
        return abs;
    }

    private static bool IsBullet(TextMarkerStyle m) =>
        m is TextMarkerStyle.Disc or TextMarkerStyle.Circle or TextMarkerStyle.Square or TextMarkerStyle.Box or TextMarkerStyle.None;

    private static TextMarkerStyle DefaultMarker(TextMarkerStyle top, int lvl) => IsBullet(top)
        ? (lvl % 3) switch { 0 => TextMarkerStyle.Disc, 1 => TextMarkerStyle.Circle, _ => TextMarkerStyle.Square }
        : (lvl % 3) switch { 0 => TextMarkerStyle.Decimal, 1 => TextMarkerStyle.LowerLatin, _ => TextMarkerStyle.LowerRoman };

    private static W.Level BuildLevel(int lvl, TextMarkerStyle marker, int start)
    {
        var (fmt, text, font) = marker switch
        {
            TextMarkerStyle.Disc => (W.NumberFormatValues.Bullet, "", "Symbol"), // Word's bullet glyphs (private-use code points of the symbol fonts)
            TextMarkerStyle.Circle => (W.NumberFormatValues.Bullet, "o", "Courier New"),
            TextMarkerStyle.Square or TextMarkerStyle.Box => (W.NumberFormatValues.Bullet, "", "Wingdings"),
            TextMarkerStyle.None => (W.NumberFormatValues.None, "", null),
            TextMarkerStyle.LowerLatin => (W.NumberFormatValues.LowerLetter, $"%{lvl + 1}.", null),
            TextMarkerStyle.UpperLatin => (W.NumberFormatValues.UpperLetter, $"%{lvl + 1}.", null),
            TextMarkerStyle.LowerRoman => (W.NumberFormatValues.LowerRoman, $"%{lvl + 1}.", null),
            TextMarkerStyle.UpperRoman => (W.NumberFormatValues.UpperRoman, $"%{lvl + 1}.", null),
            _ => (W.NumberFormatValues.Decimal, $"%{lvl + 1}.", null),
        };
        var level = new W.Level(
            new W.StartNumberingValue { Val = start },
            new W.NumberingFormat { Val = fmt },
            new W.LevelText { Val = text },
            new W.LevelJustification { Val = W.LevelJustificationValues.Left },
            new W.PreviousParagraphProperties(new W.Indentation { Left = (720 * (lvl + 1)).ToString(), Hanging = "360" }))
        { LevelIndex = lvl };
        if (font != null)
            level.Append(new W.NumberingSymbolRunProperties(new W.RunFonts { Ascii = font, HighAnsi = font, Hint = W.FontTypeHintValues.Default }));
        return level;
    }

    /// <summary>A w:sectPr built from the model (sections created here, new files).</summary>
    private W.SectionProperties BuildSection(SectionInfo s, PageSetup page)
    {
        var sect = new W.SectionProperties();
        foreach (var r in References(s)) sect.Append(r);
        if (s.Start != SectionStart.NextPage) sect.Append(new W.SectionType { Val = SectionMark(s.Start) });
        var size = new W.PageSize { Width = (uint)Units.PxToTwips(page.Width), Height = (uint)Units.PxToTwips(page.Height) };
        if (page.IsLandscape) size.Orient = W.PageOrientationValues.Landscape;
        sect.Append(size);
        var m = page.Margins;
        sect.Append(new W.PageMargin
        {
            Top = Units.PxToTwips(m.Top), Bottom = Units.PxToTwips(m.Bottom),
            Left = (uint)Units.PxToTwips(m.Left), Right = (uint)Units.PxToTwips(m.Right),
            Header = (uint)Units.PxToTwips(s.HeaderDistance), Footer = (uint)Units.PxToTwips(s.FooterDistance), Gutter = 0U,
        });
        if (s.PageNumberStart is int start) sect.Append(new W.PageNumberType { Start = start });
        sect.Append(new W.Columns { Space = "720" });
        if (s.DifferentFirstPage) sect.Append(new W.TitlePage());
        sect.Append(new W.DocGrid { LinePitch = 360 });
        return sect;
    }

    #endregion
}
