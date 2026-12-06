/* SafeFonts: font names that come from a document (docx rFonts / theme typefaces / numbering
 * fonts, RTF font tables, ...) are untrusted. WPF's FontFamily accepts "location#Family"
 * (e.g. "file://host/share/#Arial"), which would make WPF read a font from a UNC / WebDAV path
 * when the text is laid out, leaking NTLM credentials. Every document-supplied name goes through
 * SafeFonts.Clean (readers) or SafeFonts.Family (FontFamily construction); a name containing a
 * location character is replaced by the default font. RTF is loaded by WPF's own converter, so
 * FileFormats sweeps the loaded FlowDocument with SafeFonts.Sweep.
 */
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

namespace OpenPage.Document;

public static class SafeFonts
{
    /// <summary>Longest font name accepted (OOXML allows 31 characters; leave room for fallback lists).</summary>
    public const int MaxLength = 256;

    /// <summary>True when <paramref name="name"/> is a plain family name (or comma-separated fallback list)
    /// with no location part: no '#', ':', '/', '\\' or control characters.</summary>
    public static bool IsSafeName(string name)
    {
        if (name == null) return true;
        if (name.Length > MaxLength) return false;
        foreach (var c in name)
            if (c is '#' or ':' or '/' or '\\' || char.IsControl(c)) return false;
        return true;
    }

    /// <summary>A document-supplied font name made safe: null/empty stays null, a hostile name becomes <paramref name="fallback"/>.</summary>
    public static string Clean(string name, string fallback = DocStyles.DefaultFont) =>
        string.IsNullOrEmpty(name) ? name : IsSafeName(name) ? name : fallback;

    /// <summary>new FontFamily(name) for a document-supplied name; hostile or empty names give the default font.</summary>
    public static FontFamily Family(string name, string fallback = DocStyles.DefaultFont)
    {
        var clean = Clean(name, fallback);
        return new FontFamily(string.IsNullOrWhiteSpace(clean) ? fallback : clean);
    }

    /// <summary>True when a FontFamily refers to installed fonts only (no base URI, no location in its source).</summary>
    public static bool IsSafe(FontFamily f) => f == null || (f.BaseUri == null && IsSafeName(f.Source));

    /// <summary>Replaces every locally set FontFamily in <paramref name="doc"/> that has a location with the default font.
    /// Returns how many were replaced.</summary>
    public static int Sweep(FlowDocument doc)
    {
        if (doc == null) return 0;
        int n = 0;
        void Fix(DependencyObject d)
        {
            if (d.ReadLocalValue(TextElement.FontFamilyProperty) is FontFamily f && !IsSafe(f))
            {
                d.SetValue(TextElement.FontFamilyProperty, new FontFamily(DocStyles.DefaultFont));
                n++;
            }
            foreach (var child in LogicalTreeHelper.GetChildren(d))
                if (child is DependencyObject c) Fix(c);
        }
        Fix(doc);
        return n;
    }
}
