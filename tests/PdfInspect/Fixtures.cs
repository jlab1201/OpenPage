using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DocumentFormat.OpenXml.Packaging;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace PdfInspect;

/// <summary>The one generator for tests\fixtures\*. Same PDFsharp / Open XML SDK / [MS-OFFCRYPTO] code paths as the app's
/// self-tests (MainWindow.*Test.cs), written out here once. Deterministic dates; test passwords only.</summary>
internal static class Fixtures
{
    public const string Password = "openpage", OwnerPassword = "owner-openpage";

    public static int Generate(string folder)
    {
        Directory.CreateDirectory(folder);
        var made = new List<string>();
        void Save(string name, Action<string> make)
        {
            var path = Path.Combine(folder, name);
            if (File.Exists(path)) File.Delete(path);
            make(path);
            made.Add($"{name} {new FileInfo(path).Length / 1024.0:0.0} KB");
        }
        Save("pdf_watermark_diagonal.pdf", Watermark);
        Save("pdf_header_footer_logo.pdf", HeaderFooterLogo);
        Save("pdf_30pages_sections.pdf", Sections30);
        Save("pdf_tagged_pagination.pdf", TaggedPagination);
        Save("pdf_stamp_logo.pdf", StampLogo);
        Save("pdf_hidden_text.pdf", HiddenText);
        Save("pdf_page_codes.pdf", PageCodes);
        Save("pdf_xobject_annots.pdf", XObjectAnnots);
        Save("pdf_user_password.pdf", p => Simple(p, "Secret paragraph to edit.", Password, OwnerPassword, false));
        Save("pdf_owner_permissions.pdf", p => Simple(p, "Restricted but readable.", null, OwnerPassword, true));
        Save("pdf_user_password_restricted.pdf", p => Simple(p, "Secret and restricted paragraph.", Password, OwnerPassword, true));
        Save("pdf_split_text.pdf", SplitText);
        Save("pdf_scanned.pdf", Scanned);
        Save("pdf_form_bookmarks.pdf", FormBookmarks);
        Save("docx_encrypted_agile.docx", p => File.WriteAllBytes(p, Enc.CompoundFile(Enc.EncryptAgile(Docx(false), Password, "SHA512", 256), 9)));
        Save("docx_encrypted_standard.docx", p => File.WriteAllBytes(p, Enc.CompoundFile(Enc.EncryptStandard(Docx(false), Password), 12)));
        Save("docx_protected.docx", p => File.WriteAllBytes(p, Docx(true)));
        Save("docx_protected_pw.docx", p => File.WriteAllBytes(p, DocxSettings(ProtectionXml("documentProtection", "w:edit=\"readOnly\" w:enforcement=\"1\"", transitional: true, sha: "SHA512", spin: 100000))));
        Save("docx_writeprotect_pw.docx", p => File.WriteAllBytes(p, DocxSettings(ProtectionXml("writeProtection", "", transitional: false, sha: "SHA256", spin: 50000))));
        Save("docx_protected_unknown.docx", p => File.WriteAllBytes(p, DocxSettings(
            "<w:documentProtection w:edit=\"forms\" w:enforcement=\"1\" w:cryptProviderType=\"rsaFull\" w:cryptAlgorithmClass=\"hash\" w:cryptAlgorithmType=\"typeAny\" " +
            "w:cryptAlgorithmSid=\"1\" w:cryptSpinCount=\"1000\" w:hash=\"AAAAAAAAAAAAAAAAAAAAAA==\" w:salt=\"AAAAAAAAAAAAAAAAAAAAAA==\"/>")));
        Save("docx_bomb.docx", p => File.WriteAllBytes(p, DocxBomb()));
        Save("docx_deep_tables.docx", p => File.WriteAllBytes(p, DocxDeepTables(100)));
        Save("docx_deep_xml.docx", p => File.WriteAllBytes(p, DocxDeepXml(3000)));
        Save("docx_huge_image.docx", p => File.WriteAllBytes(p, DocxHugeImage(12000)));
        Save("docx_font_location.docx", p => File.WriteAllBytes(p, DocxFontLocation()));
        Save("docx_vml_hr.docx", p => File.WriteAllBytes(p, DocxVmlHr()));
        Save("signature_ink.png", p => File.WriteAllBytes(p, SignatureInkPng()));
        Save("signature_huge.png", p => File.WriteAllBytes(p, HugePng(8000)));
        // hostile PDFs / encrypted .docx for the PDF and decryption limits (self-test group pdflimits; Document\Pdf\PdfLimits.cs)
        Save("pdf_flate_bomb.pdf", p => File.WriteAllBytes(p, PdfFlateBomb(600)));
        Save("pdf_flate_bomb_ascii85.pdf", p => File.WriteAllBytes(p, PdfFlateBomb(600, ascii85: true)));
        Save("pdf_huge_image.pdf", p => File.WriteAllBytes(p, PdfHugeImage(12000)));
        Save("pdf_hostile_fonts.pdf", p => File.WriteAllBytes(p, PdfHostileFonts(4000, 6000)));
        Save("pdf_extreme_page.pdf", p => File.WriteAllBytes(p, PdfExtremePage()));
        Save("pdf_deep_nesting.pdf", p => File.WriteAllBytes(p, PdfDeepNesting(50000)));
        Save("docx_cfb_loop.docx", p => File.WriteAllBytes(p, CfbLoop()));
        Save("docx_encrypted_tampered.docx", p => File.WriteAllBytes(p, EncryptedTampered()));
        Save("docx_encrypted_bad_hashsize.docx", p => File.WriteAllBytes(p, EncryptedPatched(x => x.Replace("hashSize=\"64\"", "hashSize=\"4096\""))));
        Save("docx_encrypted_huge_spin.docx", p => File.WriteAllBytes(p, EncryptedPatched(x => x.Replace("spinCount=\"100000\"", "spinCount=\"5000000\""))));
        foreach (var m in made) Console.WriteLine(m);
        return 0;
    }

    static PdfDocument NewDoc(string title)
    {
        var doc = new PdfDocument();
        doc.Info.Title = "OpenPage fixture: " + title;
        doc.Info.CreationDate = new DateTime(2026, 1, 1);
        doc.Info.ModificationDate = new DateTime(2026, 1, 1);
        return doc;
    }

    static PdfPage NewPage(PdfDocument doc)
    {
        var page = doc.AddPage();
        page.Width = XUnit.FromPoint(612);
        page.Height = XUnit.FromPoint(792);
        return page;
    }

    static void Text(XGraphics g, string s, XFont f, double x, double y, XBrush b = null) => g.DrawString(s, f, b ?? XBrushes.Black, x, y, XStringFormats.BaseLineLeft);

    static void Body(XGraphics g, int p, int total)
    {
        var times = new XFont("Times New Roman", 12);
        Text(g, $"Body text of page {p + 1} of {total}.", times, 72, 140);
        Text(g, "This is the second line of the body, which must stay.", times, 72, 158);
        Text(g, "Closing body line near the bottom of the page.", times, 72, 700);
    }

    static byte[] Logo()
    {
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x1F, 0x4E, 0x79)), null, new Rect(0, 0, 40, 40));
            dc.DrawEllipse(Brushes.Orange, null, new Point(20, 20), 12, 12);
        }
        return Png(dv, 40, 40, PixelFormats.Bgr24);
    }

    static byte[] Png(DrawingVisual dv, int w, int h, PixelFormat format)
    {
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(new FormatConvertedBitmap(rtb, format, null, 0)));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    static PdfDictionary Dict(PdfDocument doc, PdfDictionary parent, string key)
    {
        if (parent.Elements.GetDictionary(key) is { } d) return d;
        d = new PdfDictionary(doc);
        parent.Elements[key] = d;
        return d;
    }

    static PdfDictionary Helvetica(PdfDocument doc)
    {
        var helv = new PdfDictionary(doc);
        helv.Elements["/Type"] = new PdfName("/Font");
        helv.Elements["/Subtype"] = new PdfName("/Type1");
        helv.Elements["/BaseFont"] = new PdfName("/Helvetica");
        helv.Elements["/Encoding"] = new PdfName("/WinAnsiEncoding");
        doc.Internals.AddObject(helv);
        return helv;
    }

    static void Raw(PdfDocument doc, PdfPage page, string content)
    {
        var raw = new PdfContent(doc);
        raw.CreateStream(Encoding.ASCII.GetBytes(content));
        doc.Internals.AddObject(raw);
        page.Contents.Elements.Add(raw.Reference);
    }

    // 3 pages, big transparent diagonal "CONFIDENTIAL" drawn with XGraphics alpha (ExtGState /ca) behind the body
    static void Watermark(string path)
    {
        var doc = NewDoc("diagonal transparent watermark");
        var big = new XFont("Arial", 72, XFontStyleEx.Bold);
        for (int p = 0; p < 3; p++)
        {
            using var g = XGraphics.FromPdfPage(NewPage(doc));
            var state = g.Save();
            g.RotateAtTransform(-45, new XPoint(306, 396));
            var w = g.MeasureString("CONFIDENTIAL", big).Width;
            Text(g, "CONFIDENTIAL", big, 306 - w / 2, 430, new XSolidBrush(XColor.FromArgb(70, 200, 0, 0)));
            g.Restore(state);
            Body(g, p, 3);
        }
        doc.Save(path);
    }

    // 3 pages: running header (title left, logo right), footer "Page n of N" centered
    static void HeaderFooterLogo(string path)
    {
        var doc = NewDoc("running header, footer Page n of N, logo");
        var logo = Logo();
        var small = new XFont("Arial", 9);
        for (int p = 0; p < 3; p++)
        {
            using var g = XGraphics.FromPdfPage(NewPage(doc));
            Text(g, "Acme Quarterly Report - Confidential", small, 72, 48);
            using (var img = XImage.FromStream(new MemoryStream(logo))) g.DrawImage(img, 500, 30, 40, 40);
            g.DrawLine(new XPen(XColors.Gray, 0.5), 72, 74, 540, 74);
            Body(g, p, 3);
            var foot = $"Page {p + 1} of 3";
            Text(g, foot, small, 306 - g.MeasureString(foot, small).Width / 2, 765);
        }
        doc.Save(path);
    }

    // 30 pages, section title on the right of the header changes every 5 pages, big black centred body headings
    static void Sections30(string path)
    {
        var doc = NewDoc("30 pages, varying header sections, big headings");
        var small = new XFont("Arial", 9);
        var head = new XFont("Arial", 28, XFontStyleEx.Bold);
        string[] sections = { "Overview", "Method", "Results", "Discussion", "Appendix", "Glossary" };
        string[] headings = { "Sample Results", "Draft Plan", "Final Notes", "Open Items", "Key Findings" };
        for (int p = 0; p < 30; p++)
        {
            using var g = XGraphics.FromPdfPage(NewPage(doc));
            var sec = $"Section {p / 5 + 1}: {sections[p / 5]}";
            Text(g, "Acme Annual Report", small, 72, 48);
            Text(g, sec, small, 540 - g.MeasureString(sec, small).Width, 48);
            var h = headings[p % 5];
            Text(g, h, head, 306 - g.MeasureString(h, head).Width / 2, 300);
            Body(g, p, 30);
            var foot = $"Page {p + 1} of 30";
            Text(g, foot, small, 306 - g.MeasureString(foot, small).Width / 2, 765);
        }
        doc.Save(path);
    }

    // header + diagonal DRAFT COPY inside /Artifact /HF0 BDC (Pagination property list), footer as /Artifact <</Subtype /Footer>> BDC
    static void TaggedPagination(string path)
    {
        var doc = NewDoc("tagged /Artifact /Pagination header and footer");
        var helv = Helvetica(doc);
        var page = NewPage(doc);
        using (var g = XGraphics.FromPdfPage(page)) Body(g, 0, 1);
        Dict(doc, page.Resources, "/Font").Elements["/WmF"] = helv.Reference;
        var props = new PdfDictionary(doc);
        props.Elements["/Type"] = new PdfName("/Pagination");
        Dict(doc, page.Resources, "/Properties").Elements["/HF0"] = props;
        Raw(doc, page, "/Artifact /HF0 BDC q 0 g BT /WmF 9 Tf 1 0 0 1 72 750 Tm (Tagged report title) Tj ET " +
                       "0.75 g BT /WmF 60 Tf 0.7071 0.7071 -0.7071 0.7071 170 260 Tm (DRAFT COPY) Tj ET Q EMC\n" +
                       "/Artifact <</Type /Pagination /Subtype /Footer>> BDC q 0 g BT /WmF 9 Tf 1 0 0 1 290 30 Tm (Page 1) Tj ET Q EMC\n");
        doc.Save(path);
    }

    // 5 pages of text that can't be seen (same as the self-test's wm_hidden.pdf): page 1 white text on white, grey text on a
    // box of the same grey, 1 pt text, 3 Tr (invisible) text; page 2 a /CropBox [60 60 552 732] with text outside it; pages 3-5
    // /Rotate 90, 180, 270. Each page has a visible Arial marker line at (100, 200 from the top).
    // 4 pages: body, a see-through red diagonal "CONFIDENTIAL" through the middle and, under it at the same spot (288, 400 from
    // the top), a 9 pt code that changes per page (letters and digits) - picked from the Watermark Remover's preview as one item
    static void PageCodes(string path)
    {
        var doc = NewDoc("per-page codes under a diagonal watermark");
        var big = new XFont("Arial", 72, XFontStyleEx.Bold);
        var small = new XFont("Arial", 9);
        string[] codes = { "QXK-7341", "MWP-2208", "BNV-5917", "RTG-0462" };
        for (int p = 0; p < 4; p++)
        {
            using var g = XGraphics.FromPdfPage(NewPage(doc));
            Body(g, p, 4);
            var state = g.Save();
            g.RotateAtTransform(-45, new XPoint(306, 396));
            var w = g.MeasureString("CONFIDENTIAL", big).Width;
            Text(g, "CONFIDENTIAL", big, 306 - w / 2, 430, new XSolidBrush(XColor.FromArgb(70, 200, 0, 0)));
            g.Restore(state);
            Text(g, codes[p], small, 288, 400);
        }
        doc.Save(path);
    }

    // 3 pages (same as the self-test's FormsAnnots): body, a plain form XObject /Fm0 drawn at (380, 600) on every page with dark
    // upright 10 pt "Archive set B" (scores low), and a /FreeText annotation "Checked by records office" (with an appearance
    // stream) at [380 300 560 330] on every page - listed by the Watermark Remover as "less likely" items
    static void XObjectAnnots(string path)
    {
        var doc = NewDoc("form XObject and text box annotations");
        var helv = Helvetica(doc);
        PdfDictionary Form(string content, double w, double h)
        {
            var form = new PdfDictionary(doc);
            form.Elements["/Type"] = new PdfName("/XObject");
            form.Elements["/Subtype"] = new PdfName("/Form");
            form.Elements["/BBox"] = new PdfArray(doc, new PdfReal(0), new PdfReal(0), new PdfReal(w), new PdfReal(h));
            var res = new PdfDictionary(doc);
            var fonts = new PdfDictionary(doc);
            fonts.Elements["/WmF"] = helv.Reference;
            res.Elements["/Font"] = fonts;
            form.Elements["/Resources"] = res;
            form.CreateStream(Encoding.ASCII.GetBytes(content));
            doc.Internals.AddObject(form);
            return form;
        }
        var fm = Form("q 0.2 g BT /WmF 10 Tf 4 10 Td (Archive set B) Tj ET Q", 200, 30);
        var look = Form("q 0 0 0.6 rg BT /WmF 9 Tf 4 10 Td (Checked by records office) Tj ET Q", 180, 30);
        var times = new XFont("Times New Roman", 12);
        for (int p = 0; p < 3; p++)
        {
            var page = NewPage(doc);
            using (var g = XGraphics.FromPdfPage(page))
            {
                Text(g, $"Body text of page {p + 1} of the test document.", times, 72, 100);
                Text(g, "This is the second line of the body, which must stay.", times, 72, 118);
                Text(g, "Closing body line at the bottom of the page.", times, 72, 700);
            }
            Dict(doc, page.Resources, "/XObject").Elements["/Fm0"] = fm.Reference;
            Raw(doc, page, "q 1 0 0 1 380 600 cm /Fm0 Do Q\n");
            var a = new PdfDictionary(doc);
            a.Elements["/Type"] = new PdfName("/Annot");
            a.Elements["/Subtype"] = new PdfName("/FreeText");
            a.Elements["/Rect"] = new PdfArray(doc, new PdfReal(380), new PdfReal(300), new PdfReal(560), new PdfReal(330));
            a.Elements["/F"] = new PdfInteger(4);
            a.Elements["/Contents"] = new PdfString("Checked by records office");
            a.Elements["/DA"] = new PdfString("/Helv 9 Tf 0 0 0.6 rg");
            var ap = new PdfDictionary(doc);
            ap.Elements["/N"] = look.Reference;
            a.Elements["/AP"] = ap;
            doc.Internals.AddObject(a);
            page.Elements["/Annots"] = new PdfArray(doc, a.Reference);
        }
        doc.Save(path);
    }

    static void HiddenText(string path)
    {
        string[] markers = { "Marker alpha typography", "Marker bravo quickly", "Marker charlie yearly", "Marker delta happy", "Marker echo jumping" };
        var doc = NewDoc("hidden text, crop box, rotated pages");
        var helv = Helvetica(doc);
        var arial = new XFont("Arial", 14);
        var tiny = new XFont("Arial", 1);
        for (int p = 0; p < 5; p++)
        {
            var page = NewPage(doc);
            using (var g = XGraphics.FromPdfPage(page))
            {
                Text(g, markers[p], arial, 100, 200);
                Text(g, $"Body text of hidden test page {p + 1}.", arial, 100, 480);
                if (p == 0)
                {
                    Text(g, "WHITE SECRET TEXT", arial, 100, 300, XBrushes.White);
                    var grey = XColor.FromArgb(128, 128, 128);
                    g.DrawRectangle(new XSolidBrush(grey), 90, 335, 300, 40);
                    Text(g, "BOXED HIDDEN TEXT", arial, 100, 360, new XSolidBrush(grey));
                    Text(g, "TINY HIDDEN TEXT", tiny, 100, 420);
                }
                if (p == 1) Text(g, "OUTSIDE CROP TEXT", arial, 20, 775);
            }
            if (p == 0)
            {
                Dict(doc, page.Resources, "/Font").Elements["/HvF"] = helv.Reference;
                Raw(doc, page, "q BT /HvF 12 Tf 3 Tr 1 0 0 1 100 540 Tm (INVISIBLE LAYER TEXT) Tj ET Q\n");
            }
            if (p == 1) page.Elements["/CropBox"] = new PdfArray(doc, new PdfInteger(60), new PdfInteger(60), new PdfInteger(552), new PdfInteger(732));
            if (p >= 2) page.Elements["/Rotate"] = new PdfInteger(90 * (p - 1));
        }
        doc.Save(path);
    }

    // 2 pages: bordered red "APPROVED" stamp (vector box + rotated text) with the logo image beside it, same place on each page
    static void StampLogo(string path)
    {
        var doc = NewDoc("stamp / logo graphic with text");
        var logo = Logo();
        var stamp = new XFont("Arial", 26, XFontStyleEx.Bold);
        for (int p = 0; p < 2; p++)
        {
            using var g = XGraphics.FromPdfPage(NewPage(doc));
            Body(g, p, 2);
            var state = g.Save();
            g.RotateAtTransform(-12, new XPoint(400, 600));
            g.DrawRectangle(new XPen(XColors.Red, 3), 300, 570, 200, 50);
            Text(g, "APPROVED", stamp, 322, 607, XBrushes.Red);
            g.Restore(state);
            using (var img = XImage.FromStream(new MemoryStream(logo))) g.DrawImage(img, 230, 570, 50, 50);
            Text(g, "Acme Corp", new XFont("Arial", 10), 226, 636);
        }
        doc.Save(path);
    }

    static void Simple(string path, string text, string user, string owner, bool restrict)
    {
        var doc = NewDoc(user != null ? "user password" : "owner password, restricted permissions");
        using (var g = XGraphics.FromPdfPage(NewPage(doc))) Text(g, text, new XFont("Times New Roman", 11), 72, 100);
        if (user != null) doc.SecuritySettings.UserPassword = user;
        if (owner != null) doc.SecuritySettings.OwnerPassword = owner;
        if (restrict)
        {
            doc.SecuritySettings.PermitModifyDocument = false;
            doc.SecuritySettings.PermitPrint = false;
            doc.SecuritySettings.PermitExtractContent = false;
            doc.SecuritySettings.PermitAnnotations = false;
        }
        doc.Save(path);
    }

    // standard (unembedded) Helvetica; sentences split over several Tj / TJ operators with kerning and Td/Tm moves
    static void SplitText(string path)
    {
        var doc = NewDoc("text split across Tj / TJ operators");
        var page = NewPage(doc);
        Dict(doc, page.Resources, "/Font").Elements["/F1"] = Helvetica(doc).Reference;
        Raw(doc, page,
            "BT /F1 18 Tf 72 720 Td (Split Text Test) Tj ET\n" +
            "BT /F1 12 Tf 72 680 Td (The quick ) Tj (brown fox ) Tj (jumps over ) Tj (the lazy dog.) Tj ET\n" +
            "BT /F1 12 Tf 72 660 Td [(Ke) 120 (rning) -250 (is) 30 ( applied) -80 ( here.)] TJ ET\n" +
            "BT /F1 12 Tf 72 640 Td (One word) Tj 60 0 Td (per) Tj 40 0 Td (op) Tj 40 0 Td (pair.) Tj ET\n" +
            "BT /F1 12 Tf 1 0 0 1 72 620 Tm (Para) Tj ET BT /F1 12 Tf 1 0 0 1 100 620 Tm (graph in two BT blocks.) Tj ET\n" +
            "BT /F1 10 Tf 72 590 Td [(A) -5 (l) -5 (l) -5 ( c) 8 (h) 8 (a) 8 (r) 8 (s) 8 ( k) 8 (e) 8 (r) 8 (n) 8 (e) 8 (d)] TJ 0 -14 Td (Second line via Td.) Tj ET\n");
        doc.Save(path);
    }

    // image-only page (no text layer), like a scan
    static void Scanned(string path)
    {
        var doc = NewDoc("image only, scanned style");
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, 400, 500));
            var rng = new Random(3);
            for (int i = 0; i < 24; i++)
                dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(40, 40, 40)), null, new Rect(30, 40 + i * 18, 120 + rng.Next(220), 7));
        }
        var png = Png(dv, 400, 500, PixelFormats.Gray8);
        using var g = XGraphics.FromPdfPage(NewPage(doc));
        using var img = XImage.FromStream(new MemoryStream(png));
        g.DrawImage(img, 56, 56, 500, 625);
        doc.Save(path);
    }

    // 3 pages with outlines (one nested) and an AcroForm: text field, checkbox, combo
    static void FormBookmarks(string path)
    {
        var doc = NewDoc("form fields and bookmarks");
        var pages = new List<PdfPage>();
        for (int p = 0; p < 3; p++)
        {
            var page = NewPage(doc);
            pages.Add(page);
            using var g = XGraphics.FromPdfPage(page);
            Text(g, p == 0 ? "Application form" : $"Chapter {p + 1}", new XFont("Arial", 18), 72, 72);
            if (p == 0)
            {
                var f = new XFont("Arial", 11);
                Text(g, "Name:", f, 72, 117); Text(g, "Subscribe:", f, 72, 157); Text(g, "Country:", f, 72, 197);
                g.DrawRectangle(new XPen(XColors.Black, 0.5), 150, 100, 200, 22);
                g.DrawRectangle(new XPen(XColors.Black, 0.5), 150, 144, 14, 14);
                g.DrawRectangle(new XPen(XColors.Black, 0.5), 150, 180, 120, 22);
            }
            else Body(g, p, 3);
        }
        var helv = Helvetica(doc);
        var fonts = new PdfDictionary(doc);
        fonts.Elements["/Helv"] = helv.Reference;
        var dr = new PdfDictionary(doc);
        dr.Elements["/Font"] = fonts;
        var fields = new PdfArray(doc);
        var annots = new PdfArray(doc);
        PdfDictionary Field(string name, string ft, double x, double y, double w, double h, PdfItem value)
        {
            var f = new PdfDictionary(doc);
            f.Elements["/Type"] = new PdfName("/Annot");
            f.Elements["/Subtype"] = new PdfName("/Widget");
            f.Elements["/FT"] = new PdfName(ft);
            f.Elements["/T"] = new PdfString(name);
            var r = new PdfArray(doc);
            foreach (var v in new[] { x, 792 - y - h, x + w, 792 - y }) r.Elements.Add(new PdfReal(v)); // PDF y runs up
            f.Elements["/Rect"] = r;
            f.Elements["/F"] = new PdfInteger(4);
            f.Elements["/DA"] = new PdfString("/Helv 11 Tf 0 g");
            if (value != null) f.Elements["/V"] = value;
            f.Elements["/P"] = pages[0].Reference;
            doc.Internals.AddObject(f);
            fields.Elements.Add(f.Reference);
            annots.Elements.Add(f.Reference);
            return f;
        }
        Field("full_name", "/Tx", 150, 100, 200, 22, new PdfString("Jane Example"));
        var cb = Field("subscribe", "/Btn", 150, 144, 14, 14, new PdfName("/Yes"));
        cb.Elements["/AS"] = new PdfName("/Yes");
        var co = Field("country", "/Ch", 150, 180, 120, 22, new PdfString("Canada"));
        co.Elements["/Ff"] = new PdfInteger(1 << 17); // combo
        var opt = new PdfArray(doc);
        foreach (var o in new[] { "Canada", "France", "Japan" }) opt.Elements.Add(new PdfString(o));
        co.Elements["/Opt"] = opt;
        pages[0].Elements["/Annots"] = annots;
        var acro = new PdfDictionary(doc);
        acro.Elements["/Fields"] = fields;
        acro.Elements["/DR"] = dr;
        acro.Elements["/DA"] = new PdfString("/Helv 11 Tf 0 g");
        acro.Elements["/NeedAppearances"] = new PdfBoolean(true);
        doc.Internals.Catalog.Elements["/AcroForm"] = acro;
        doc.Outlines.Add("Application form", pages[0], true);
        var b2 = doc.Outlines.Add("Chapter 2", pages[1], true);
        b2.Outlines.Add("Chapter 2 detail", pages[1], true);
        doc.Outlines.Add("Chapter 3", pages[2], true);
        doc.Save(path);
    }

    static byte[] Docx(bool protectedDoc)
    {
        using var ms = new MemoryStream();
        using (var pkg = WordprocessingDocument.Create(ms, DocumentFormat.OpenXml.WordprocessingDocumentType.Document))
        {
            var main = pkg.AddMainDocumentPart();
            var body = new W.Body();
            body.Append(new W.Paragraph(new W.Run(new W.Text(protectedDoc ? "Restricted document text" : "Secret docx text for the password test."))));
            for (int i = 1; i <= 5; i++) body.Append(new W.Paragraph(new W.Run(new W.Text($"Paragraph {i} of the fixture document."))));
            body.Append(new W.SectionProperties(new W.PageSize { Width = 12240, Height = 15840 }));
            main.Document = new W.Document(body);
            var settings = main.AddNewPart<DocumentSettingsPart>();
            settings.Settings = protectedDoc
                ? new W.Settings(new W.WriteProtection { Recommended = true },
                                 new W.DocumentProtection { Edit = W.DocumentProtectionValues.ReadOnly, Enforcement = true })
                : new W.Settings();
            settings.Settings.Save();
            main.Document.Save();
        }
        return ms.ToArray();
    }

    // ---- password-protected editing restrictions (hash: OpenPage Document\OfficeCrypto\DocxProtection.cs, linked) ----

    /// <summary>A protection element whose hash is made for Password, in the transitional (cryptAlgorithmSid / hash / salt /
    /// cryptSpinCount) or strict (algorithmName / hashValue / saltValue / spinCount) attribute form.</summary>
    static string ProtectionXml(string element, string attrs, bool transitional, string sha, int spin)
    {
        var salt = Enumerable.Range(0, 16).Select(i => (byte)(i * 17 + 3)).ToArray(); // fixed: reproducible fixtures
        var alg = sha switch { "SHA256" => System.Security.Cryptography.HashAlgorithmName.SHA256, _ => System.Security.Cryptography.HashAlgorithmName.SHA512 };
        var (hash, saltText) = OpenPage.Document.OfficeCrypto.DocxProtection.ComputeHash(Password, salt, spin, alg);
        var sid = sha == "SHA256" ? "12" : "14";
        var hashAttrs = transitional
            ? $"w:cryptProviderType=\"rsaAES\" w:cryptAlgorithmClass=\"hash\" w:cryptAlgorithmType=\"typeAny\" w:cryptAlgorithmSid=\"{sid}\" w:cryptSpinCount=\"{spin}\" w:hash=\"{hash}\" w:salt=\"{saltText}\""
            : $"w:algorithmName=\"{(sha == "SHA256" ? "SHA-256" : "SHA-512")}\" w:hashValue=\"{hash}\" w:saltValue=\"{saltText}\" w:spinCount=\"{spin}\"";
        return $"<w:{element} {attrs} {hashAttrs}/>";
    }

    /// <summary>The fixture .docx (6 paragraphs) with the given elements as its settings.xml content.</summary>
    static byte[] DocxSettings(string settingsInnerXml)
    {
        using var ms = new MemoryStream();
        var plain = Docx(true);
        ms.Write(plain, 0, plain.Length);
        ms.Position = 0;
        using (var pkg = WordprocessingDocument.Open(ms, true))
        {
            var part = pkg.MainDocumentPart.DocumentSettingsPart;
            using var s = part.GetStream(FileMode.Create, FileAccess.Write);
            var xml = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                      "<w:settings xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\">" + settingsInnerXml + "</w:settings>";
            var bytes = new UTF8Encoding(false).GetBytes(xml);
            s.Write(bytes, 0, bytes.Length);
        }
        return ms.ToArray();
    }

    // ---- hostile .docx fixtures for the input limits (OpenPage Document\DocxLimits.cs); all tiny on disk ----
    const string WNs = "xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"";

    static byte[] Rewrite(byte[] docx, Action<System.IO.Compression.ZipArchive> edit)
    {
        var ms = new MemoryStream();
        ms.Write(docx);
        using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Update, leaveOpen: true)) edit(zip);
        return ms.ToArray();
    }

    static void SetEntry(System.IO.Compression.ZipArchive zip, string name, Action<Stream> write)
    {
        zip.GetEntry(name)?.Delete();
        using var s = zip.CreateEntry(name, System.IO.Compression.CompressionLevel.SmallestSize).Open();
        write(s);
    }

    static string ReadEntry(System.IO.Compression.ZipArchive zip, string name)
    {
        using var r = new StreamReader(zip.GetEntry(name).Open());
        return r.ReadToEnd();
    }

    static byte[] DocWithBody(string bodyXml) => Rewrite(Docx(false), zip =>
        SetEntry(zip, "word/document.xml", s => s.Write(Encoding.UTF8.GetBytes(
            $"<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><w:document {WNs}><w:body>{bodyXml}</w:body></w:document>"))));

    /// <summary>Zip bomb: word/document.xml has 40 MB of whitespace (about 40 KB compressed, ratio far above 100:1).</summary>
    static byte[] DocxBomb() => Rewrite(Docx(false), zip => SetEntry(zip, "word/document.xml", s =>
    {
        s.Write(Encoding.UTF8.GetBytes($"<?xml version=\"1.0\" encoding=\"UTF-8\"?><w:document {WNs}><w:body><w:p><w:r><w:t>Bomb</w:t></w:r></w:p>"));
        var chunk = new byte[1 << 20];
        Array.Fill(chunk, (byte)' ');
        for (int i = 0; i < 40; i++) s.Write(chunk);
        s.Write(Encoding.UTF8.GetBytes("</w:body></w:document>"));
    }));

    /// <summary>`levels` tables nested in each other's cells (more than the reader's depth limit of 64: opens, deeper content dropped).</summary>
    static byte[] DocxDeepTables(int levels)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < levels; i++) sb.Append($"<w:tbl><w:tblPr/><w:tblGrid><w:gridCol w:w=\"4000\"/></w:tblGrid><w:tr><w:tc><w:p><w:r><w:t>Level {i}</w:t></w:r></w:p>");
        sb.Append("<w:p><w:r><w:t>Innermost</w:t></w:r></w:p>");
        for (int i = 0; i < levels; i++) sb.Append("<w:p/></w:tc></w:tr></w:tbl>");
        sb.Append("<w:p><w:r><w:t>After tables</w:t></w:r></w:p>");
        return DocWithBody(sb.ToString());
    }

    /// <summary>Content controls nested `levels` deep: far past the XML depth limit, so the file is refused.</summary>
    static byte[] DocxDeepXml(int levels) =>
        DocWithBody(string.Concat(Enumerable.Repeat("<w:sdt><w:sdtContent>", levels)) + "<w:p><w:r><w:t>Deep</w:t></w:r></w:p>" +
                    string.Concat(Enumerable.Repeat("</w:sdtContent></w:sdt>", levels)));

    /// <summary>Font names with a WPF font location ("location#Family", UNC / file: URIs to 127.0.0.1) in every place the reader
    /// takes a font from: run rFonts (ascii and hAnsi), docDefaults, theme minor/major latin typefaces and a numbering level.
    /// The app must replace them all with the default font (Document\SafeFonts.cs, `fonturi` group).</summary>
    static byte[] DocxFontLocation()
    {
        const string Bad1 = "file://127.0.0.1/openpage-fixture/#Arial", Bad2 = @"\\127.0.0.1\openpage-fixture\#Evil Sans";
        using var ms = new MemoryStream();
        using (var pkg = WordprocessingDocument.Create(ms, DocumentFormat.OpenXml.WordprocessingDocumentType.Document))
        {
            var main = pkg.AddMainDocumentPart();
            main.Document = new W.Document($"<w:document {WNs}><w:body>" +
                $"<w:p><w:r><w:rPr><w:rFonts w:ascii=\"{Bad1}\" w:hAnsi=\"{Bad1}\"/></w:rPr><w:t>Ascii location font</w:t></w:r></w:p>" +
                $"<w:p><w:r><w:rPr><w:rFonts w:hAnsi=\"{Bad2}\"/></w:rPr><w:t>UNC location font</w:t></w:r></w:p>" +
                "<w:p><w:r><w:rPr><w:rFonts w:asciiTheme=\"minorHAnsi\" w:hAnsiTheme=\"minorHAnsi\"/></w:rPr><w:t>Theme location font</w:t></w:r></w:p>" +
                "<w:p><w:pPr><w:numPr><w:ilvl w:val=\"0\"/><w:numId w:val=\"1\"/></w:numPr></w:pPr><w:r><w:t>Bullet location font</w:t></w:r></w:p>" +
                "<w:p><w:r><w:t>Default location font</w:t></w:r></w:p>" +
                "<w:sectPr><w:pgSz w:w=\"12240\" w:h=\"15840\"/></w:sectPr></w:body></w:document>");
            var styles = main.AddNewPart<StyleDefinitionsPart>();
            styles.Styles = new W.Styles($"<w:styles {WNs}><w:docDefaults><w:rPrDefault><w:rPr><w:rFonts w:ascii=\"{Bad2}\" w:hAnsi=\"{Bad2}\"/></w:rPr></w:rPrDefault></w:docDefaults></w:styles>");
            var numbering = main.AddNewPart<NumberingDefinitionsPart>();
            numbering.Numbering = new W.Numbering($"<w:numbering {WNs}><w:abstractNum w:abstractNumId=\"0\"><w:lvl w:ilvl=\"0\"><w:start w:val=\"1\"/><w:numFmt w:val=\"bullet\"/>" +
                $"<w:lvlText w:val=\"o\"/><w:pPr><w:ind w:left=\"720\" w:hanging=\"360\"/></w:pPr><w:rPr><w:rFonts w:ascii=\"{Bad1}\" w:hAnsi=\"{Bad1}\"/></w:rPr></w:lvl></w:abstractNum>" +
                "<w:num w:numId=\"1\"><w:abstractNumId w:val=\"0\"/></w:num></w:numbering>");
            var theme = main.AddNewPart<ThemePart>();
            theme.Theme = new DocumentFormat.OpenXml.Drawing.Theme("<a:theme xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" name=\"Hostile\"><a:themeElements>" +
                "<a:clrScheme name=\"c\"/><a:fontScheme name=\"f\">" +
                $"<a:majorFont><a:latin typeface=\"{Bad1}\"/></a:majorFont><a:minorFont><a:latin typeface=\"{Bad2}\"/></a:minorFont></a:fontScheme>" +
                "<a:fmtScheme name=\"m\"/></a:themeElements></a:theme>");
            main.Document.Save();
        }
        return ms.ToArray();
    }

    /// <summary>VML horizontal rules (v:rect o:hr="t" in w:pict, as Word's Horizontal Line / pasted HTML <hr> writes them):
    /// a default full-width gray rule between two headings, a 50% centred blue 3pt rule (o:hrpct="500"), and a rule in an
    /// indented paragraph (`docxshapes` group).</summary>
    static byte[] DocxVmlHr()
    {
        const string Ns = WNs + " xmlns:v=\"urn:schemas-microsoft-com:vml\" xmlns:o=\"urn:schemas-microsoft-com:office:office\"";
        static string Hr(string id, string attrs, string ppr = "") =>
            $"<w:p>{ppr}<w:r><w:pict><v:rect id=\"_x0000_i{id}\" {attrs} stroked=\"f\"/></w:pict></w:r></w:p>";
        return Rewrite(Docx(false), zip => SetEntry(zip, "word/document.xml", s => s.Write(Encoding.UTF8.GetBytes(
            $"<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><w:document {Ns}><w:body>" +
            "<w:p><w:r><w:t>Contact line</w:t></w:r></w:p>" +
            Hr("1025", "style=\"width:0;height:1.5pt\" o:hralign=\"center\" o:hrstd=\"t\" o:hr=\"t\" fillcolor=\"#a0a0a0\"") +
            "<w:p><w:r><w:t>SUMMARY</w:t></w:r></w:p>" +
            Hr("1026", "style=\"width:0;height:3pt\" o:hralign=\"center\" o:hrpct=\"500\" o:hrstd=\"t\" o:hrnoshade=\"t\" o:hr=\"t\" fillcolor=\"#2050c0\"") +
            "<w:p><w:r><w:t>ACHIEVEMENTS</w:t></w:r></w:p>" +
            Hr("1027", "style=\"width:0;height:1.5pt\" o:hralign=\"center\" o:hrstd=\"t\" o:hr=\"t\" fillcolor=\"#a0a0a0\"", "<w:pPr><w:ind w:left=\"1440\"/></w:pPr>") +
            "<w:p><w:r><w:t>End</w:t></w:r></w:p>" +
            "<w:sectPr><w:pgSz w:w=\"12240\" w:h=\"15840\"/><w:pgMar w:top=\"1440\" w:right=\"1440\" w:bottom=\"1440\" w:left=\"1440\"/></w:sectPr></w:body></w:document>"))));
    }

    /// <summary>A valid 1-bit grayscale PNG of side x side pixels, all black (side 8000 = 64 MP: over the 50 MP signature import limit; 12000 = 144 MP: over the 100 MP .docx limit); a few KB.</summary>
    static byte[] HugePng(int side)
    {
        var png = new MemoryStream();
        png.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
        void Chunk(string type, byte[] data)
        {
            var t = Encoding.ASCII.GetBytes(type);
            var len = new byte[4]; System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
            png.Write(len); png.Write(t); png.Write(data);
            uint crc = 0xFFFFFFFF;
            foreach (var b in t.Concat(data)) { crc ^= b; for (int k = 0; k < 8; k++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1; }
            var c = new byte[4]; System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(c, ~crc);
            png.Write(c);
        }
        var ihdr = new byte[13];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0), side);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), side);
        ihdr[8] = 1; ihdr[9] = 0; // 1 bit, grayscale
        var idat = new MemoryStream();
        using (var z = new System.IO.Compression.ZLibStream(idat, System.IO.Compression.CompressionLevel.SmallestSize, true))
        {
            var row = new byte[1 + (side + 7) / 8];
            for (int y = 0; y < side; y++) z.Write(row);
        }
        Chunk("IHDR", ihdr); Chunk("IDAT", idat.ToArray()); Chunk("IEND", Array.Empty<byte>());
        return png.ToArray();
    }

    /// <summary>signature_ink.png: 900 x 400 px, white paper with faint grey noise, dark-blue pen strokes (a loop and a wavy underline) inside wide white margins.</summary>
    static byte[] SignatureInkPng()
    {
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, 900, 400));
            var rnd = new Random(7);
            for (int i = 0; i < 400; i++)
            {
                byte g = (byte)rnd.Next(238, 252);
                dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(g, g, g)), null, new Rect(rnd.Next(900), rnd.Next(400), 3, 3));
            }
            var pen = new Pen(new SolidColorBrush(Color.FromRgb(0x10, 0x20, 0x60)), 6) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
            var g1 = new StreamGeometry();
            using (var c = g1.Open())
            {
                c.BeginFigure(new Point(200, 250), false, false);
                c.BezierTo(new Point(240, 120), new Point(330, 120), new Point(360, 230), true, true);
                c.BezierTo(new Point(390, 320), new Point(470, 120), new Point(520, 200), true, true);
                c.BezierTo(new Point(560, 270), new Point(640, 210), new Point(700, 230), true, true);
                c.BeginFigure(new Point(210, 300), false, false);
                c.BezierTo(new Point(350, 330), new Point(550, 270), new Point(690, 300), true, true);
            }
            dc.DrawGeometry(null, pen, g1);
        }
        return Png(dv, 900, 400, PixelFormats.Bgr24);
    }

    /// <summary>A valid 1-bit PNG of side x side pixels (side 12000 = 144 MP, over the 100 MP limit) in a document with a text paragraph around it; about 20 KB.</summary>
    static byte[] DocxHugeImage(int side)
    {
        var png = new MemoryStream(HugePng(side));

        const string drawing = "<w:r><w:drawing><wp:inline xmlns:wp=\"http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing\" distT=\"0\" distB=\"0\" distL=\"0\" distR=\"0\">" +
            "<wp:extent cx=\"1905000\" cy=\"1905000\"/><wp:docPr id=\"1\" name=\"Huge\"/>" +
            "<a:graphic xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\"><a:graphicData uri=\"http://schemas.openxmlformats.org/drawingml/2006/picture\">" +
            "<pic:pic xmlns:pic=\"http://schemas.openxmlformats.org/drawingml/2006/picture\"><pic:nvPicPr><pic:cNvPr id=\"0\" name=\"huge.png\"/><pic:cNvPicPr/></pic:nvPicPr>" +
            "<pic:blipFill><a:blip xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\" r:embed=\"rIdHuge\"/><a:stretch><a:fillRect/></a:stretch></pic:blipFill>" +
            "<pic:spPr><a:xfrm><a:off x=\"0\" y=\"0\"/><a:ext cx=\"1905000\" cy=\"1905000\"/></a:xfrm><a:prstGeom prst=\"rect\"><a:avLst/></a:prstGeom></pic:spPr></pic:pic>" +
            "</a:graphicData></a:graphic></wp:inline></w:drawing></w:r>";
        return Rewrite(DocWithBody($"<w:p><w:r><w:t>Before picture</w:t></w:r></w:p><w:p>{drawing}</w:p><w:p><w:r><w:t>After picture</w:t></w:r></w:p>"), zip =>
        {
            SetEntry(zip, "word/media/huge.png", s => s.Write(png.ToArray()));
            var rels = ReadEntry(zip, "word/_rels/document.xml.rels");
            SetEntry(zip, "word/_rels/document.xml.rels", s => s.Write(Encoding.UTF8.GetBytes(rels.Replace("</Relationships>",
                "<Relationship Id=\"rIdHuge\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/image\" Target=\"media/huge.png\"/></Relationships>"))));
            var ct = ReadEntry(zip, "[Content_Types].xml");
            if (!ct.Contains("Extension=\"png\"", StringComparison.OrdinalIgnoreCase))
                SetEntry(zip, "[Content_Types].xml", s => s.Write(Encoding.UTF8.GetBytes(ct.Replace("<Override", "<Default Extension=\"png\" ContentType=\"image/png\"/><Override"))));
        });
    }

    // ---- hostile PDFs written object by object (full control over the bytes; PDFsharp would normalise them) ----

    /// <summary>A PDF from object bodies (object 1 is the catalog), with a correct xref table.</summary>
    static byte[] RawPdf(IReadOnlyList<byte[]> objects)
    {
        var ms = new MemoryStream();
        void W(string t) { var b = Encoding.ASCII.GetBytes(t); ms.Write(b); }
        W("%PDF-1.7\n");
        ms.Write(new byte[] { 0x25, 0xE2, 0xE3, 0xCF, 0xD3, 0x0A }); // binary comment
        var offsets = new List<long>();
        for (int i = 0; i < objects.Count; i++)
        {
            offsets.Add(ms.Position);
            W($"{i + 1} 0 obj\n");
            ms.Write(objects[i]);
            W("\nendobj\n");
        }
        long xref = ms.Position;
        W($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (var o in offsets) W($"{o:D10} 00000 n \n");
        W($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return ms.ToArray();
    }

    static byte[] Obj(string text) => Encoding.ASCII.GetBytes(text);

    static byte[] StreamObj(string dict, byte[] data)
    {
        var ms = new MemoryStream();
        ms.Write(Encoding.ASCII.GetBytes($"<< {dict} /Length {data.Length} >>\nstream\n"));
        ms.Write(data);
        ms.Write(Encoding.ASCII.GetBytes("\nendstream"));
        return ms.ToArray();
    }

    static byte[] Zlib(Action<Stream> write)
    {
        var ms = new MemoryStream();
        using (var z = new System.IO.Compression.ZLibStream(ms, System.IO.Compression.CompressionLevel.SmallestSize, true)) write(z);
        return ms.ToArray();
    }

    static byte[] Zlib(byte[] data) => Zlib(z => z.Write(data));

    /// <summary>One page whose content stream is `mb` MB of spaces, Flate-compressed twice ([/FlateDecode /FlateDecode]): a few KB on disk.
    /// ascii85: the compressed data ASCII85-encoded on top ([/ASCII85Decode /FlateDecode /FlateDecode], Flate not the first stage).</summary>
    static byte[] PdfFlateBomb(int mb, bool ascii85 = false)
    {
        var inner = Zlib(z =>
        {
            var chunk = new byte[1 << 20];
            Array.Fill(chunk, (byte)' ');
            for (int i = 0; i < mb; i++) z.Write(chunk);
        });
        var outer = Zlib(inner);
        return RawPdf(new[]
        {
            Obj("<< /Type /Catalog /Pages 2 0 R >>"),
            Obj("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            Obj("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << >> /Contents 4 0 R >>"),
            ascii85 ? StreamObj("/Filter [/ASCII85Decode /FlateDecode /FlateDecode]", Ascii85(outer))
                    : StreamObj("/Filter [/FlateDecode /FlateDecode]", outer),
        });
    }

    /// <summary>ASCII85 encoding (PDF ASCII85Decode): 'z' for zero groups, 64-character lines, "~>" at the end.</summary>
    static byte[] Ascii85(byte[] data)
    {
        var sb = new StringBuilder();
        int line = 0;
        void Put(char c) { sb.Append(c); if (++line == 64) { sb.Append('\n'); line = 0; } }
        for (int i = 0; i < data.Length; i += 4)
        {
            int n = Math.Min(4, data.Length - i);
            uint v = 0;
            for (int j = 0; j < 4; j++) v = v << 8 | (j < n ? data[i + j] : 0u);
            if (v == 0 && n == 4) { Put('z'); continue; }
            var c = new char[5];
            for (int j = 4; j >= 0; j--) { c[j] = (char)('!' + v % 85); v /= 85; }
            for (int j = 0; j < n + 1; j++) Put(c[j]);
        }
        sb.Append("~>");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    /// <summary>One page with text and a side x side 1-bit image XObject (side 12000 = 144 MP, over the 100 MP limit; 18 MB decoded, a few KB on disk).</summary>
    static byte[] PdfHugeImage(int side)
    {
        var row = new byte[(side + 7) / 8];
        var data = Zlib(z => { for (int y = 0; y < side; y++) z.Write(row); });
        var content = Obj("BT /F1 14 Tf 72 720 Td (Before the huge picture) Tj ET q 200 0 0 200 72 400 cm /Im0 Do Q BT /F1 14 Tf 72 360 Td (After the huge picture) Tj ET");
        return RawPdf(new[]
        {
            Obj("<< /Type /Catalog /Pages 2 0 R >>"),
            Obj("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            Obj("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 5 0 R >> /XObject << /Im0 6 0 R >> >> /Contents 4 0 R >>"),
            StreamObj("", content),
            Obj("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>"),
            StreamObj($"/Type /XObject /Subtype /Image /Width {side} /Height {side} /ColorSpace /DeviceGray /BitsPerComponent 1 /Filter /FlateDecode", data),
        });
    }

    /// <summary>One page, two Type0 fonts: /F1 (Identity-H) with a /W array of `ranges` overlapping 0..65535 ranges (billions of
    /// width entries unbounded); /F2 with an embedded CMap of `blocks` begincodespacerange keywords and no end (quadratic for a lazy regex).</summary>
    static byte[] PdfHostileFonts(int ranges, int blocks)
    {
        var w = new StringBuilder("[");
        for (int i = 0; i < ranges; i++) w.Append("0 65535 500 ");
        w.Append(']');
        var cmap = new StringBuilder("/CIDInit /ProcSet findresource begin 12 dict begin begincmap\n");
        for (int i = 0; i < blocks; i++) cmap.Append("1 begincodespacerange <00> ");
        cmap.Append("\nendcmap end end\n");
        var content = Obj("BT /F1 12 Tf 72 720 Td <00410042> Tj ET BT /F2 12 Tf 72 700 Td <0043> Tj ET");
        return RawPdf(new[]
        {
            Obj("<< /Type /Catalog /Pages 2 0 R >>"),
            Obj("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            Obj("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 5 0 R /F2 7 0 R >> >> /Contents 4 0 R >>"),
            StreamObj("", content),
            Obj("<< /Type /Font /Subtype /Type0 /BaseFont /Hostile-W /Encoding /Identity-H /DescendantFonts [6 0 R] >>"),
            Obj("<< /Type /Font /Subtype /CIDFontType2 /BaseFont /Hostile-W /CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> /DW 1000 /W " + w + " >>"),
            Obj("<< /Type /Font /Subtype /Type0 /BaseFont /Hostile-CMap /Encoding 8 0 R /DescendantFonts [9 0 R] >>"),
            StreamObj("/Type /CMap /CMapName /Hostile /Filter /FlateDecode", Zlib(Encoding.ASCII.GetBytes(cmap.ToString()))),
            Obj("<< /Type /Font /Subtype /CIDFontType2 /BaseFont /Hostile-CMap /CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> /DW 1000 >>"),
        });
    }

    /// <summary>One 3 x 14400 pt page (the largest page side PDF allows, 4800:1) with a tiny line.</summary>
    static byte[] PdfExtremePage() => RawPdf(new[]
    {
        Obj("<< /Type /Catalog /Pages 2 0 R >>"),
        Obj("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
        Obj("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 3 14400] /Resources << >> /Contents 4 0 R >>"),
        StreamObj("", Obj("0 0 1 RG 1 w 1.5 0 m 1.5 14400 l S")),
    });

    /// <summary>One page whose /Resources hold an array nested `depth` levels deep (recursive parsers overflow a 1 MB stack).</summary>
    static byte[] PdfDeepNesting(int depth) => RawPdf(new[]
    {
        Obj("<< /Type /Catalog /Pages 2 0 R >>"),
        Obj("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
        Obj("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 5 0 R >> /Properties << /Deep " +
            new string('[', depth) + new string(']', depth) + " >> >> /Contents 4 0 R >>"),
        StreamObj("", Obj("BT /F1 14 Tf 72 720 Td (Deep nesting page) Tj ET")),
        Obj("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>"),
    });

    /// <summary>docx_encrypted_agile, but the FAT entry of the directory's first sector points back at itself (a chain cycle).</summary>
    static byte[] CfbLoop()
    {
        var bytes = Enc.CompoundFile(Enc.EncryptAgile(Docx(false), Password, "SHA512", 256), 9);
        uint dirStart = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(0x30));
        uint fat0 = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(0x4C));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan((int)((fat0 + 1) * 512 + dirStart * 4)), dirStart);
        return bytes;
    }

    /// <summary>Agile-encrypted, then one byte in the middle of EncryptedPackage flipped: the verifier passes, the HMAC must not.</summary>
    static byte[] EncryptedTampered()
    {
        var (info, package) = Enc.EncryptAgile(Docx(false), Password, "SHA512", 256);
        package[package.Length / 2] ^= 0x01;
        return Enc.CompoundFile((info, package), 9);
    }

    /// <summary>Agile-encrypted with the EncryptionInfo XML edited (hashSize, spinCount): the edits are checked before anything is derived.</summary>
    static byte[] EncryptedPatched(Func<string, string> edit)
    {
        var (info, package) = Enc.EncryptAgile(Docx(false), Password, "SHA512", 256);
        var xml = Encoding.UTF8.GetString(info, 8, info.Length - 8);
        var edited = edit(xml);
        if (edited == xml) throw new InvalidOperationException("EncryptionInfo edit didn't apply");
        var patched = info.Take(8).Concat(Encoding.UTF8.GetBytes(edited)).ToArray();
        return Enc.CompoundFile((patched, package), 9);
    }
}
