/* SafePaste: rich clipboard content (RTF, XAML, XamlPackage) is untrusted like an opened file. WPF's RichTextBox pastes it
 * with its own converter, so the pasted content gets the same checks as a loaded RTF file (FileFormats.cs): font families
 * with a location ("file://host/share/#Arial", SafeFonts.cs) become the default font, and hyperlinks to anything but
 * http / https / mailto (or a "#bookmark") lose their link (SafeLinks.cs). Content that passes both checks is pasted as is;
 * otherwise the cleaned copy is pasted as a XamlPackage. Attached to every editor by EmbeddedRepair.Attach, and to the
 * Edit as PDF text box (PdfEditView).
 */
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Documents;

namespace OpenPage.Document;

public static class SafePaste
{
    private static readonly string[] RichFormats = { DataFormats.XamlPackage, DataFormats.Xaml, DataFormats.Rtf };

    public static void Attach(UIElement box) => DataObject.AddPastingHandler(box, OnPasting);

    /// <summary>The pasting handler: replaces e.DataObject with a cleaned copy when the rich content needs it.</summary>
    public static void OnPasting(object sender, DataObjectPastingEventArgs e)
    {
        try
        {
            var format = e.FormatToApply;
            if (Array.IndexOf(RichFormats, format) < 0) return;
            var clean = Clean(e.DataObject, format);
            if (clean == null) return;
            e.DataObject = clean;
            e.FormatToApply = DataFormats.XamlPackage;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // content that can't be checked isn't pasted as rich content: plain text only (or nothing)
            Services.Log.Warn("Paste: rich content not checked, pasting text only: " + ex.Message);
            if (e.DataObject.GetDataPresent(DataFormats.UnicodeText))
            {
                var text = new DataObject();
                text.SetData(DataFormats.UnicodeText, e.DataObject.GetData(DataFormats.UnicodeText));
                e.DataObject = text;
                e.FormatToApply = DataFormats.UnicodeText;
            }
            else e.CancelCommand();
        }
    }

    /// <summary>A cleaned data object for the rich format, or null when the content is safe as it is.</summary>
    public static DataObject Clean(IDataObject data, string format)
    {
        if (data == null || !data.GetDataPresent(format)) return null;
        var value = data.GetData(format);
        Stream stream = value switch
        {
            Stream s => s,
            string text => new MemoryStream(format == DataFormats.Rtf ? Encoding.Latin1.GetBytes(text) : Encoding.UTF8.GetBytes(text)),
            byte[] bytes => new MemoryStream(bytes),
            _ => null,
        };
        if (stream == null) return null;
        // pictures with a location (http / https / ftp / file) would be fetched by WPF while loading: strip them from the XAML first (SafeImages.cs)
        int imageFixes = 0;
        if (format == DataFormats.Xaml)
        {
            if (stream.CanSeek) stream.Position = 0;
            string text;
            using (var reader = new StreamReader(stream, Encoding.UTF8, true, 1024, leaveOpen: true)) text = reader.ReadToEnd();
            var stripped = SafeImages.StripExternalSources(text, out imageFixes);
            stream = new MemoryStream(Encoding.UTF8.GetBytes(imageFixes > 0 ? stripped : text));
        }
        else if (format == DataFormats.XamlPackage)
        {
            var stripped = SafeImages.StripExternalSources(stream, out imageFixes);
            if (stripped != null) stream = stripped;
        }
        var doc = new FlowDocument();
        var range = new TextRange(doc.ContentStart, doc.ContentEnd);
        if (stream.CanSeek) stream.Position = 0;
        range.Load(stream, format);
        if (stream.CanSeek) stream.Position = 0; // the original stays readable when it is pasted as is
        if (value is Stream orig && orig.CanSeek) orig.Position = 0;
        int fixes = imageFixes + SafeImages.Sweep(doc) + SweepFonts(doc) + SafeLinks.Sweep(doc);
        if (fixes == 0) return null;
        var ms = new MemoryStream();
        new TextRange(doc.ContentStart, doc.ContentEnd).Save(ms, DataFormats.XamlPackage);
        ms.Position = 0;
        var result = new DataObject();
        result.SetData(DataFormats.XamlPackage, ms);
        if (data.GetDataPresent(DataFormats.UnicodeText)) result.SetData(DataFormats.UnicodeText, data.GetData(DataFormats.UnicodeText));
        return result;
    }

    /// <summary>Like SafeFonts.Sweep, judged by the family name only: the XAML loader may give every FontFamily a base URI of
    /// its own (the package), which isn't from the content; a name without a location still means an installed font.</summary>
    private static int SweepFonts(FlowDocument doc)
    {
        int n = 0;
        void Fix(DependencyObject d)
        {
            if (d.ReadLocalValue(TextElement.FontFamilyProperty) is System.Windows.Media.FontFamily f && !SafeFonts.IsSafeName(f.Source))
            {
                d.SetValue(TextElement.FontFamilyProperty, new System.Windows.Media.FontFamily(DocStyles.DefaultFont));
                n++;
            }
            foreach (var child in LogicalTreeHelper.GetChildren(d))
                if (child is DependencyObject c) Fix(c);
        }
        Fix(doc);
        return n;
    }
}
