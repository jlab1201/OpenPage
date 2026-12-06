using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

namespace OpenPage.Document;

/// <summary>A starter template on File › New (built in code; see <see cref="Templates"/>).</summary>
/// <param name="WantsToc">After loading, MainWindow inserts a table of contents before the paragraph named <see cref="Templates.TocAnchor"/>.</param>
public sealed record DocTemplate(string Id, string Name, string Description, Func<string, double, FlowDocument> Build, bool WantsToc = false);

/// <summary>
/// Blank documents and the starter templates of File › Home / New. Every document is a normal new document (the
/// built-in style catalog, StyleOps.CatalogSheet) whose Normal style uses the default font from File › Options ›
/// Advanced; paragraphs get their style through StyleOps.ApplyParagraphStyle, exactly like the Styles gallery does.
/// </summary>
public static class Templates
{
    /// <summary>Name of the paragraph before which the Report template's table of contents goes.</summary>
    public const string TocAnchor = "TemplateTocAnchor";

    public static readonly IReadOnlyList<DocTemplate> All = new DocTemplate[]
    {
        new("blank", "Blank document", "An empty document.", (f, s) => Blank(f, s)),
        new("single", "Single spaced (blank)", "No space between paragraphs, single line spacing.", SingleSpaced),
        new("letter", "Letter", "A business letter with sender, recipient, greeting and signature.", Letter),
        new("report", "Report", "Title page, table of contents and headed sections.", Report, WantsToc: true),
        new("resume", "Résumé", "A clean one-page résumé with experience, education and skills.", Resume),
        new("meeting", "Meeting notes", "Agenda, attendees, notes and an action items table.", MeetingNotes),
    };

    public static DocTemplate Find(string id) => All.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>An empty new document whose Normal style (and document font) is font / sizePt.</summary>
    public static FlowDocument Blank(string font, double sizePt, bool addParagraph = true)
    {
        var doc = DocHelpers.CreateDocument();
        font = string.IsNullOrWhiteSpace(font) ? DocStyles.DefaultFont : font.Trim();
        if (sizePt < 1 || sizePt > 1638) sizePt = DocStyles.DefaultSizePt;
        var sheet = StyleOps.SheetFor(doc); // the built-in catalog
        if (!string.Equals(font, DocStyles.DefaultFont, StringComparison.OrdinalIgnoreCase) || Math.Abs(sizePt - DocStyles.DefaultSizePt) > 0.01)
        {
            var normal = sheet.DefaultParagraph;
            if (!string.Equals(font, DocStyles.DefaultFont, StringComparison.OrdinalIgnoreCase)) normal.Props.Font = font;
            if (Math.Abs(sizePt - DocStyles.DefaultSizePt) > 0.01) normal.Props.SizePt = sizePt;
            normal.Dirty = true; // written to styles.xml
            doc.FontFamily = new FontFamily(font);
            doc.FontSize = Units.PtToPx(sizePt);
        }
        if (addParagraph) doc.Blocks.Add(new Paragraph());
        return doc;
    }

    #region Templates

    private static FlowDocument SingleSpaced(string font, double size)
    {
        var doc = Blank(font, size, addParagraph: false);
        var sheet = StyleOps.SheetFor(doc);
        var normal = sheet.DefaultParagraph;
        normal.Props.AfterPt = 0;
        normal.Props.LineFactor = 1.0;
        normal.Dirty = true;
        doc.Resources[typeof(Paragraph)] = new Style(typeof(Paragraph)) { Setters = { new Setter(Block.MarginProperty, new Thickness(0)) } };
        Add(doc, null, "");
        return doc;
    }

    private static FlowDocument Letter(string font, double size)
    {
        var doc = Blank(font, size, addParagraph: false);
        Add(doc, "NoSpacing", "[Your Name]");
        Add(doc, "NoSpacing", "[Street Address]");
        Add(doc, "NoSpacing", "[City, ST ZIP Code]");
        Add(doc, null, "[Email]  |  [Phone]");
        Add(doc, null, DateTime.Today.ToString("MMMM d, yyyy", System.Globalization.CultureInfo.CurrentCulture));
        Add(doc, "NoSpacing", "[Recipient Name]");
        Add(doc, "NoSpacing", "[Title]");
        Add(doc, "NoSpacing", "[Company]");
        Add(doc, null, "[Street Address, City, ST ZIP Code]");
        Add(doc, null, "Dear [Recipient Name],");
        Add(doc, null, "Thank you for taking the time to read this letter. Replace this text with the reason you are writing: " +
                       "say what you would like to happen and why it matters to the reader.");
        Add(doc, null, "Use a second paragraph for the details. Keep it short and specific, and mention anything you have enclosed.");
        Add(doc, null, "I look forward to hearing from you.");
        Add(doc, null, "Sincerely,");
        Add(doc, null, "");
        Add(doc, "NoSpacing", "[Your Name]");
        Add(doc, null, "[Your Title]");
        return doc;
    }

    private static FlowDocument Report(string font, double size)
    {
        var doc = Blank(font, size, addParagraph: false);
        Add(doc, "Title", "Report Title");
        Add(doc, "Subtitle", "Subtitle  |  " + DateTime.Today.ToString("MMMM yyyy", System.Globalization.CultureInfo.CurrentCulture));
        Add(doc, null, "Prepared by [Your Name] for [Organization]. Replace this paragraph with a one-sentence summary of the report.");
        var intro = Add(doc, "Heading1", "Introduction");
        DocHelpers.SetPageBreak(intro, true);
        intro.Name = TocAnchor;
        Add(doc, null, "Explain what this report is about, who it is for and what the reader will learn. " +
                       "Headings are styled with Heading 1 and Heading 2, so the table of contents updates by itself " +
                       "(References › Update Table).");
        Add(doc, "Heading2", "Background");
        Add(doc, null, "Describe the situation that led to this report.");
        Add(doc, "Heading2", "Scope");
        Add(doc, null, "List what is covered and what is not.");
        Add(doc, "Heading1", "Findings");
        Add(doc, null, "Present the facts, data and analysis. Add tables and pictures from the Insert tab.");
        Add(doc, "Heading2", "Key Results");
        AddList(doc, TextMarkerStyle.Disc, "First result", "Second result", "Third result");
        Add(doc, "Heading1", "Conclusion");
        Add(doc, null, "Summarize the findings and recommend next steps.");
        return doc;
    }

    private static FlowDocument Resume(string font, double size)
    {
        var doc = Blank(font, size, addParagraph: false);
        Add(doc, "Title", "[Your Name]");
        Add(doc, "Subtitle", "[Street Address]  |  [City, ST ZIP]  |  [Phone]  |  [Email]");
        Add(doc, "Heading1", "Objective");
        Add(doc, null, "To get started right away, replace this text with a brief statement of your career goal.");
        Add(doc, "Heading1", "Experience");
        Add(doc, "Heading2", "[Job Title]  |  [Company]  |  [Dates From – To]");
        AddList(doc, TextMarkerStyle.Disc, "Summarize your key responsibilities.", "Describe an achievement and its result.", "Mention the tools and skills you used.");
        Add(doc, "Heading2", "[Job Title]  |  [Company]  |  [Dates From – To]");
        AddList(doc, TextMarkerStyle.Disc, "Summarize your key responsibilities.", "Describe an achievement and its result.");
        Add(doc, "Heading1", "Education");
        Add(doc, "Heading2", "[Degree]  |  [School]  |  [Year]");
        Add(doc, null, "Relevant coursework, awards and honors.");
        Add(doc, "Heading1", "Skills");
        AddList(doc, TextMarkerStyle.Disc, "[Skill]", "[Skill]", "[Skill]");
        return doc;
    }

    private static FlowDocument MeetingNotes(string font, double size)
    {
        var doc = Blank(font, size, addParagraph: false);
        Add(doc, "Title", "Meeting Notes");
        Add(doc, "Subtitle", DateTime.Today.ToString("dddd, MMMM d, yyyy", System.Globalization.CultureInfo.CurrentCulture) + "  |  [Time]  |  [Location]");
        Add(doc, "Heading1", "Attendees");
        AddList(doc, TextMarkerStyle.Disc, "[Name]", "[Name]", "[Name]");
        Add(doc, "Heading1", "Agenda");
        AddList(doc, TextMarkerStyle.Decimal, "[Topic]", "[Topic]", "[Topic]");
        Add(doc, "Heading1", "Notes");
        Add(doc, null, "Type the discussion points and decisions here.");
        Add(doc, "Heading1", "Action Items");
        var table = TableOps.CreateTable(4, 3, new PageSetup().ContentWidth);
        string[][] cells =
        {
            new[] { "Action", "Owner", "Due" },
            new[] { "[Action item]", "[Name]", "[Date]" },
            new[] { "[Action item]", "[Name]", "[Date]" },
            new[] { "[Action item]", "[Name]", "[Date]" },
        };
        var rows = table.RowGroups[0].Rows;
        for (int r = 0; r < rows.Count; r++)
            for (int c = 0; c < 3; c++)
                if (rows[r].Cells[c].Blocks.FirstBlock is Paragraph p)
                    p.Inlines.Add(new Run(cells[r][c]) { FontWeight = r == 0 ? FontWeights.Bold : FontWeights.Normal });
        doc.Blocks.Add(table);
        Add(doc, "Heading1", "Next Meeting");
        Add(doc, null, "[Date, time and place]");
        return doc;
    }

    #endregion

    #region Helpers

    private static Paragraph Add(FlowDocument doc, string styleId, string text)
    {
        var p = text.Length > 0 ? new Paragraph(new Run(text)) : new Paragraph();
        doc.Blocks.Add(p);
        Style(doc, p, styleId);
        return p;
    }

    private static void Style(FlowDocument doc, Paragraph p, string styleId)
    {
        var sheet = StyleOps.SheetFor(doc);
        var style = styleId == null ? sheet.DefaultParagraph : sheet.Find(styleId) ?? sheet.DefaultParagraph;
        StyleOps.ApplyParagraphStyle(p, style, sheet);
    }

    private static void AddList(FlowDocument doc, TextMarkerStyle marker, params string[] items)
    {
        var list = new List { MarkerStyle = marker };
        doc.Blocks.Add(list);
        foreach (var text in items)
        {
            var p = new Paragraph(new Run(text));
            list.ListItems.Add(new ListItem(p));
            Style(doc, p, null);
            p.Margin = new Thickness(0); // list items are tight, like Word's List Paragraph
        }
        list.Margin = new Thickness(0, 0, 0, Units.PtToPx(8));
    }

    #endregion
}
