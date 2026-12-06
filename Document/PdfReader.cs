using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using OpenPage.Document.Pdf;

namespace OpenPage.Document;

/*
 * Opening a PDF as an editable document, like Word's "PDF Reflow" (File › Open, MainWindow.Pdf.cs). Two steps:
 *  - Analyze (any thread): PdfPig (Apache-2.0) reads the file and Document/Pdf/PdfAnalyzer.cs + PdfPageAnalyzer.cs turn
 *    each page's words, rules and images into paragraphs, lists, headings, tables and pictures (PdfDocModel).
 *  - Build (UI thread): the model becomes a FlowDocument with the app's usual objects: paragraphs with direct run
 *    formatting (superscript / subscript runs keep the size of their line's text, shown smaller like Home › Superscript),
 *    Heading 1-3 style tags, WPF Lists, tables made like Insert › Table (TableOps), pictures in line (aligned like the
 *    PDF) or wrapped (Square, PictureLayout.cs: aligned to the margin they touch, at their height on the page, anchored
 *    where the text beside them starts), page breaks, one section with the PDF's page size and inferred margins, and the
 *    vector graphics and the pictures behind / in front of the text as floating objects at their place on the page
 *    (Document/Pdf/PdfShapes.cs).
 * The result has no source package (no preserve-mode snapshots): saving writes a new .docx.
 * Before the analysis, watermarks found with high confidence are taken out of a copy of the file (the open dialog's "Leave
 * out watermarks", AppSettings.PdfConvertRemoveWatermarks; PdfEdit/PdfWatermarks.cs), so they don't become text or pictures.
 */
public static class PdfReader
{
    /// <summary>Converts a PDF synchronously (FileFormats.Load, --convert). Throws PdfPasswordException / InvalidDataException.</summary>
    public static LoadedDocument Load(string path, string password = null) => Build(Analyze(path, password));

    /// <summary>removeWatermarks: the watermarks found with high confidence (PdfEdit/PdfWatermarks.cs) are left out. Off by
    /// default: watermarks are only left out when the user's setting asks for it (never for Load / --convert).</summary>
    internal static PdfDocModel Analyze(string path, string password, Action<int, int> progress = null, bool removeWatermarks = false, string ownerPassword = null)
    {
        // read once: the PDF isn't kept open (Save As PDF may overwrite it); over PdfLimits.MaxFileBytes: PdfLimitException
        var bytes = PdfLimits.ReadFile(path);
        return Analyze(bytes, password, progress, removeWatermarks, ownerPassword);
    }

    /// <summary>Analyses PDF bytes (MainWindow's Convert of Edit as PDF too), optionally without their watermarks.</summary>
    /// <remarks>Safety (PdfLimits.cs): the size / decompression limits are checked first (PdfLimitException, an IOException),
    /// and the parsing runs on a thread with a large stack, so deep nesting can't overflow the caller's stack.</remarks>
    /// Permissions: an encrypted PDF whose flags deny copying needs its owner password (ownerPassword, or password when it is
    /// the owner password; else PdfPermissionException before any work); one whose flags deny changes keeps its watermarks.
    internal static PdfDocModel Analyze(byte[] bytes, string password, Action<int, int> progress, bool removeWatermarks, string ownerPassword = null)
    {
        PdfLimits.Validate(bytes);
        return PdfLimits.RunWithLargeStack(() =>
        {
            if (PdfEdit.PdfEditWriter.IsEncrypted(bytes, password))
            {
                Pdf.PdfAnalyzer.EnsureMayExtract(bytes, password, ownerPassword);
                if (removeWatermarks && !PdfEdit.PdfEditWriter.GetPermissions(bytes, password).Modify
                    && !PdfEdit.PdfEditWriter.VerifyOwnerPassword(bytes, ownerPassword) && !PdfEdit.PdfEditWriter.VerifyOwnerPassword(bytes, password))
                    removeWatermarks = false; // removing content from a file that doesn't allow changes needs its owner password
            }
            var left = new List<string>();
            var input = removeWatermarks ? WithoutWatermarks(bytes, password, left) : bytes;
            var model = PdfAnalyzer.Analyze(input, password, progress, ownerPassword);
            model.WatermarksLeftOut = left;
            return model;
        });
    }

    /// <summary>The PDF without the watermarks detected with high confidence (descriptions added to removed); the bytes as
    /// they are when there are none or the file can't be read here (the analysis then reports the real problem).</summary>
    internal static byte[] WithoutWatermarks(byte[] bytes, string password, List<string> removed)
    {
        try
        {
            var scan = PdfEdit.PdfWatermarks.Detect(bytes, password);
            var chosen = scan.Recommended.ToList();
            if (chosen.Count == 0) return bytes;
            var result = PdfEdit.PdfWatermarks.Remove(bytes, password, chosen, null, out var count, out _, keepProtection: false);
            if (count == 0) return bytes;
            removed?.AddRange(chosen.Select(c => c.Description));
            return result;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Services.Log.Warn("PDF conversion: watermarks not removed: " + ex.Message);
            return bytes;
        }
    }

    private static double Px(double pt) => Units.PtToPx(pt);

    internal static LoadedDocument Build(PdfDocModel m)
    {
        var doc = Templates.Blank(m.BodyFont, m.BodySizePt, addParagraph: false);
        var page = new PageSetup
        {
            Width = Px(m.PageWidthPt),
            Height = Px(m.PageHeightPt),
            Margins = new Thickness(Px(m.MarginL), Px(m.MarginT), Px(m.MarginR), Px(m.MarginB)),
        };
        double maxW = page.ContentWidth, maxH = Math.Max(96, page.Height - page.Margins.Top - page.Margins.Bottom - 8);
        var lists = new List<(List List, int Level, PdfListKind Kind, double TextLeft)>();
        var anchors = new List<(int Page, double Y, Paragraph Para)>(); // paragraphs shapes can anchor to (PdfShapes.cs)
        int skipped = 0;

        foreach (var item in m.Items)
        {
            if (item is not PdfParagraph { Marker: not null }) lists.Clear();
            switch (item)
            {
                case PdfParagraph p when p.Marker != null:
                    anchors.Add((p.Page, AnchorY(p), AddListItem(doc, p, lists, maxW, maxH)));
                    break;
                case PdfParagraph p:
                    var made = MakeParagraph(p, false, maxW, maxH);
                    doc.Blocks.Add(made);
                    anchors.Add((p.Page, AnchorY(p), made));
                    break;
                case PdfTable t:
                    if (t.PageBreakBefore)
                    {
                        var br = new Paragraph();
                        DocHelpers.SetPageBreak(br, true);
                        doc.Blocks.Add(br);
                    }
                    doc.Blocks.Add(MakeTable(t, m, maxW, maxH));
                    break;
                case PdfImage img:
                    var image = MakeImage(img, maxW, maxH);
                    if (image == null) { skipped++; break; }
                    var para = new Paragraph(new InlineUIContainer(image) { BaselineAlignment = BaselineAlignment.Bottom })
                    {
                        TextAlignment = Align(img.Align),
                        Margin = new Thickness(Px(img.IndentPt), Px(img.SpaceBeforePt), 0, Px(6)),
                    };
                    if (img.PageBreakBefore) DocHelpers.SetPageBreak(para, true);
                    doc.Blocks.Add(para);
                    anchors.Add((img.Page, img.Y0, para));
                    break;
            }
        }
        if (doc.Blocks.Count == 0) doc.Blocks.Add(new Paragraph());

        // vector graphics: floating shapes / drawings at their place on the page, anchored to the nearest paragraph above
        // them on that page (else the page's first one); positions are relative to the page, so they don't depend on margins
        int shapes = 0, drawings = 0;
        foreach (var f in m.Floats)
        {
            var onPage = anchors.Where(a => a.Page == f.Page).ToList();
            if (onPage.Count == 0) { skipped++; continue; }
            var anchor = onPage.Where(a => a.Y <= f.Y0 + 2).OrderByDescending(a => a.Y).Select(a => a.Para).FirstOrDefault()
                         ?? onPage.OrderBy(a => a.Y).First().Para;
            Image el;
            try { el = PdfShapes.Make(f); }
            catch (Exception) { el = null; }
            if (el == null) { skipped++; continue; }
            var container = new InlineUIContainer(el) { BaselineAlignment = BaselineAlignment.Bottom };
            if (anchor.Inlines.FirstInline is Inline firstInline) anchor.Inlines.InsertBefore(firstInline, container);
            else anchor.Inlines.Add(container);
            if (f.Vector != null) shapes++; else drawings++;
        }
        var notes = m.Notes();
        if (skipped > 0 && !notes.Contains("Some graphics could not be converted.")) notes.Add("Some graphics could not be converted.");
        var sections = DocumentSections.ForPage(page);
        sections.Final.HeaderDistance = Px(m.HeaderDistancePt);
        sections.Final.FooterDistance = Px(m.FooterDistancePt);
        int pictures = Math.Max(0, m.Images + drawings - skipped);
        return new LoadedDocument(doc, page, Array.Empty<string>())
        {
            FromPdf = true,
            PdfNotes = notes,
            Sections = sections,
            PdfStats = $"{m.Pages} page{(m.Pages == 1 ? "" : "s")}, {m.Tables} table{(m.Tables == 1 ? "" : "s")}, {pictures} picture{(pictures == 1 ? "" : "s")}"
                       + (shapes > 0 ? $", {shapes} shape{(shapes == 1 ? "" : "s")}" : ""),
        };
    }

    /// <summary>Top of a paragraph on its own page (0 for an empty anchor paragraph).</summary>
    private static double AnchorY(PdfParagraph p)
    {
        var own = p.Lines.Where(l => l.Page == p.Page).ToList();
        return own.Count > 0 ? own.Min(l => l.Y0) : p.Lines.Count > 0 ? p.Lines.Min(l => l.Y0) : 0;
    }

    private static TextAlignment Align(PdfAlign a) => a switch
    {
        PdfAlign.Center => TextAlignment.Center,
        PdfAlign.Right => TextAlignment.Right,
        PdfAlign.Justify => TextAlignment.Justify,
        _ => TextAlignment.Left,
    };

    private static Paragraph MakeParagraph(PdfParagraph p, bool inList, double maxW, double maxH)
    {
        var para = new Paragraph
        {
            TextAlignment = Align(p.Align),
            Margin = new Thickness(inList ? 0 : Px(p.LeftIndentPt), Px(p.SpaceBeforePt), 0, 0),
        };
        if (!string.IsNullOrEmpty(p.Font)) para.FontFamily = SafeFonts.Family(p.Font);
        if (p.SizePt > 0) para.FontSize = Px(p.SizePt);
        if (!inList && Math.Abs(p.FirstIndentPt) >= 2)
        {
            try { para.TextIndent = Math.Max(Px(p.FirstIndentPt), -Px(p.LeftIndentPt)); } catch (ArgumentException) { }
        }
        if (p.LineSpacingPt > 0) para.LineHeight = Px(p.LineSpacingPt);
        // the runs, with the wrapped pictures where the text beside them starts
        var floats = p.Floats.OrderBy(f => f.AnchorChar).ToList();
        int fi = 0, pos = 0;
        foreach (var r in p.Runs)
        {
            int start = 0;
            while (fi < floats.Count && floats[fi].AnchorChar < pos + r.Text.Length)
            {
                int cut = Math.Clamp(floats[fi].AnchorChar - pos, start, r.Text.Length);
                if (cut > start) para.Inlines.Add(MakeRun(r, r.Text[start..cut]));
                start = cut;
                AddWrapped(para, p, floats[fi++], maxW, maxH);
            }
            if (start < r.Text.Length) para.Inlines.Add(MakeRun(r, r.Text[start..]));
            pos += r.Text.Length;
        }
        while (fi < floats.Count) AddWrapped(para, p, floats[fi++], maxW, maxH);
        if (p.HeadingLevel is >= 1 and <= 3)
        {
            para.Tag = "Heading" + p.HeadingLevel; // the built-in heading styles (DocStyles); the PDF's look stays as direct formatting
            Ooxml.SetOutlineLevel(para, p.HeadingLevel - 1);
        }
        if (p.PageBreakBefore) DocHelpers.SetPageBreak(para, true);
        return para;
    }

    private static long Emu(double pt) => Units.PxToEmu(Px(pt));

    /// <summary>
    /// A picture the text flowed beside: Square wrapping (PictureLayout.cs builds the Figure), at its place on the page:
    /// aligned to the margin it touches (or centred), else at its offset from the page edge; the gap to the text beside it
    /// is the wrap distance on that side.
    /// </summary>
    private static void AddWrapped(Paragraph para, PdfParagraph p, PdfImage pi, double maxW, double maxH)
    {
        if (MakeImage(pi, maxW, maxH) is not Image img) return;
        long gap = Emu(Math.Clamp(pi.GapPt, 0, 36));
        bool left = pi.WrapSide != "right";
        PictureLayouts.SetLayout(img, PictureLayoutInfo.Default with
        {
            Wrap = PictureWrap.Square,
            HRelative = pi.HAlign != null ? "margin" : "page", HAlign = pi.HAlign, HOffset = pi.HAlign != null ? 0 : Emu(pi.X0),
            // a paragraph carried on from the previous page: relative to the line beside it (its page is the picture's)
            VRelative = p.Page < pi.Page ? "line" : "page", VOffset = p.Page < pi.Page ? 0 : Emu(pi.Y0),
            DistL = left ? 0 : gap, DistR = left ? gap : 0, LayoutInCell = false,
        });
        para.Inlines.Add(new InlineUIContainer(img) { BaselineAlignment = BaselineAlignment.Bottom });
    }

    private static Run MakeRun(PdfRun r, string text = null)
    {
        var s = r.Style;
        var run = new Run(text ?? r.Text)
        {
            FontFamily = SafeFonts.Family(s.Font),
            // superscript / subscript: the style holds the size of the text it belongs to; drawn smaller like Home › Superscript
            FontSize = Math.Max(1, Px(s.SizePt) * (s.Script != 0 ? Formatting.ScriptScale : 1)),
            FontWeight = s.Bold ? FontWeights.Bold : FontWeights.Normal,
            FontStyle = s.Italic ? FontStyles.Italic : FontStyles.Normal,
            Foreground = s.Rgb == 0 ? Brushes.Black : new SolidColorBrush(Color.FromRgb((byte)(s.Rgb >> 16), (byte)(s.Rgb >> 8), (byte)s.Rgb)),
        };
        if (s.Script != 0) run.BaselineAlignment = s.Script > 0 ? Formatting.Superscript : BaselineAlignment.Subscript;
        if (s.Underline || s.Strike)
        {
            var deco = new TextDecorationCollection();
            if (s.Underline) deco.Add(TextDecorations.Underline);
            if (s.Strike) deco.Add(TextDecorations.Strikethrough);
            run.TextDecorations = deco;
        }
        return run;
    }

    private static TextMarkerStyle MarkerStyle(PdfListKind kind, int level, string marker) => kind switch
    {
        PdfListKind.Decimal => TextMarkerStyle.Decimal,
        PdfListKind.LowerLatin => TextMarkerStyle.LowerLatin,
        PdfListKind.UpperLatin => TextMarkerStyle.UpperLatin,
        PdfListKind.LowerRoman => TextMarkerStyle.LowerRoman,
        PdfListKind.UpperRoman => TextMarkerStyle.UpperRoman,
        _ => marker is "◦" or "○" ? TextMarkerStyle.Circle : marker is "▪" or "■" or "□" or "▫" ? TextMarkerStyle.Square
             : marker is "-" or "–" ? TextMarkerStyle.Disc : (level % 3) switch { 1 => TextMarkerStyle.Circle, 2 => TextMarkerStyle.Square, _ => TextMarkerStyle.Disc },
    };

    private static Paragraph AddListItem(FlowDocument doc, PdfParagraph p, List<(List List, int Level, PdfListKind Kind, double TextLeft)> stack, double maxW, double maxH)
    {
        var para = MakeParagraph(p, true, maxW, maxH);
        while (stack.Count > 0 && stack[^1].Level > p.ListLevel) stack.RemoveAt(stack.Count - 1);
        if (stack.Count > 0 && stack[^1].Level == p.ListLevel && stack[^1].Kind == p.ListKind)
        {
            stack[^1].List.ListItems.Add(new ListItem(para));
            return para;
        }
        if (stack.Count > 0 && stack[^1].Level == p.ListLevel) stack.RemoveAt(stack.Count - 1);
        var list = new List
        {
            MarkerStyle = MarkerStyle(p.ListKind, p.ListLevel, p.Marker),
            StartIndex = p.ListKind == PdfListKind.Bullet ? 1 : Math.Clamp(p.ListNumber, 1, 9999),
        };
        double baseX = stack.Count > 0 ? stack[^1].TextLeft : p.ColL;
        list.Padding = new Thickness(Math.Clamp(Px(p.TextLeft - baseX), 18, 96), 0, 0, 0);
        if (stack.Count > 0 && stack[^1].List.ListItems.LastListItem is ListItem parent) parent.Blocks.Add(list);
        else
        {
            stack.Clear();
            doc.Blocks.Add(list);
        }
        stack.Add((list, p.ListLevel, p.ListKind, p.TextLeft));
        list.ListItems.Add(new ListItem(para));
        return para;
    }

    private static Image MakeImage(PdfImage pi, double maxW, double maxH)
    {
        try
        {
            var src = DocHelpers.LoadBitmap(pi.Bytes);
            double w = Px(pi.WidthPt), h = Px(pi.HeightPt);
            if (w < 1 || h < 1) { w = src.Width; h = src.Height; }
            double scale = Math.Min(1, Math.Min(maxW / w, maxH / h));
            w *= scale;
            h *= scale;
            return new Image { Source = src, Stretch = Stretch.Fill, Width = w, Height = h, Tag = new ImageData(pi.Bytes, pi.ContentType) };
        }
        catch (Exception) { return null; } // a colour space or format WPF can't decode: left out
    }

    private static Table MakeTable(PdfTable t, PdfDocModel m, double maxW, double maxH)
    {
        var widths = t.Xs.Zip(t.Xs.Skip(1)).Select(z => Px(z.Second - z.First)).ToList();
        double total = widths.Sum(), indent = Math.Max(0, Px(t.X0 - m.MarginL));
        if (total + indent > maxW)
        {
            indent = Math.Max(0, Math.Min(indent, maxW - total));
            if (total > maxW) widths = widths.Select(w => w * maxW / total).ToList();
        }
        var table = TableOps.CreateTable(t.Rows, t.Cols, widths.Sum());
        TableOps.SetGrid(table, widths);
        if (indent >= 4) TableOps.SetProps(table, TableProps.NewTable() with { Indent = indent });
        var rows = table.RowGroups[0].Rows;
        foreach (var row in rows) row.Cells.Clear();
        foreach (var c in t.Cells.OrderBy(c => c.Row).ThenBy(c => c.Col))
        {
            var cell = new TableCell { Padding = new Thickness(7, 1, 7, 1), ColumnSpan = c.ColSpan, RowSpan = c.RowSpan };
            TableOps.SetCellProps(cell, c.Fill is int rgb && rgb != 0xFFFFFF
                ? CellProps.Empty with { Fill = Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb) }
                : CellProps.Empty);
            foreach (var p in c.Paragraphs)
            {
                var para = MakeParagraph(p, false, maxW, maxH);
                para.Margin = new Thickness(Px(p.LeftIndentPt), 0, 0, 0);
                cell.Blocks.Add(para);
            }
            if (cell.Blocks.Count == 0) cell.Blocks.Add(new Paragraph { Margin = new Thickness(0) });
            rows[c.Row].Cells.Add(cell);
        }
        TableStyles.Render(table);
        return table;
    }
}
