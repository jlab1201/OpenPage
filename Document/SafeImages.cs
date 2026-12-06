/* SafeImages: pictures in pasted or loaded rich content must be embedded. WPF's XAML loader turns <Image Source="http://host/x.png">
 * into a picture that is fetched from that location (a network request the moment the content is loaded or shown). RTF's
 * INCLUDEPICTURE fields are not turned into pictures by WPF, and file / UNC sources load as an empty picture (checked in
 * the reviewfix self-test), so the real exposure is http / https / ftp sources in pasted XAML / XamlPackage content.
 * - StripExternalSources: removes such Source="..." attributes from XAML text before WPF loads it (SafePaste);
 * - Sweep: afterwards clears the source of any Image that still points to a location.
 */
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace OpenPage.Document;

public static class SafeImages
{
    // Source="http://..." / "https://..." / "ftp://..." / "file:..." / "\host\..." (also the {} markup-free attribute forms)
    private static readonly Regex ExternalSource = new(
        @"(?<=\bSource\s*=\s*[""'])\s*(?:(?:https?|ftp|file|gopher)\s*:|\\|//)[^""']*", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>XAML text with every location-based Source attribute emptied. n = how many were removed.</summary>
    public static string StripExternalSources(string xaml, out int n)
    {
        var count = 0;
        var result = ExternalSource.Replace(xaml ?? "", _ => { count++; return ""; });
        n = count;
        return result;
    }

    /// <summary>A XamlPackage (zip) with the same clean-up applied to its XAML parts; null when nothing needed changing.</summary>
    public static MemoryStream StripExternalSources(Stream package, out int n)
    {
        n = 0;
        var copy = new MemoryStream();
        if (package.CanSeek) package.Position = 0;
        package.CopyTo(copy);
        if (package.CanSeek) package.Position = 0;
        var total = 0;
        try
        {
            using (var zip = new ZipArchive(copy, ZipArchiveMode.Update, leaveOpen: true))
            {
                foreach (var entry in zip.Entries.ToList())
                {
                    if (!entry.FullName.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase)) continue;
                    string text;
                    using (var r = new StreamReader(entry.Open(), Encoding.UTF8, true)) text = r.ReadToEnd();
                    var fixedText = StripExternalSources(text, out var k);
                    if (k == 0) continue;
                    total += k;
                    using var w = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                    w.BaseStream.SetLength(0);
                    w.Write(fixedText);
                }
            }
        }
        catch (InvalidDataException) { return null; }
        n = total;
        if (total == 0) return null;
        copy.Position = 0;
        return copy;
    }

    /// <summary>The location an image source was loaded from, or null for an embedded / generated picture.</summary>
    public static Uri ExternalUri(ImageSource source)
    {
        Uri uri = null;
        if (source is BitmapImage bi) uri = bi.UriSource;
        else if (source is BitmapFrame)
        {
            // a BitmapFrame created from a location prints as "BitmapFrameDecode <uri>"
            var text = source.ToString() ?? "";
            var i = text.IndexOf(' ');
            if (i > 0) Uri.TryCreate(text[(i + 1)..].Trim(), UriKind.Absolute, out uri);
        }
        if (uri == null || !uri.IsAbsoluteUri) return null;
        return uri.Scheme == "pack" ? null : uri;
    }

    /// <summary>Clears Image.Source of every picture in the tree that points to a location (the picture stays, empty). Returns how many.</summary>
    public static int Sweep(FlowDocument doc)
    {
        if (doc == null) return 0;
        var n = 0;
        void Fix(object o)
        {
            if (o is Image img && ExternalUri(img.Source) != null) { img.Source = null; n++; }
            if (o is DependencyObject d) foreach (var child in LogicalTreeHelper.GetChildren(d)) Fix(child);
        }
        Fix(doc);
        return n;
    }
}
