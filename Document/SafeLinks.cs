/* SafeLinks: which hyperlink targets are written out as live links (exported PDF link actions,
 * saved .docx relationships) and opened on Ctrl+Click / Open Link. Only http, https and mailto; anything else
 * (file:, UNC paths, javascript:, custom protocol handlers, ...) keeps its text but loses the link.
 * In-document bookmark links ("#name", relative) are kept: they only move the caret.
 */
using System.Windows;
using System.Windows.Documents;

namespace OpenPage.Document;

public static class SafeLinks
{
    public static bool IsAllowed(Uri uri) =>
        uri is { IsAbsoluteUri: true } &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeMailto);

    /// <summary>True for a link that may stay live in a document: an allowed web / mail link, or a "#bookmark" one.</summary>
    public static bool IsAllowedInDocument(Uri uri) =>
        uri == null || IsAllowed(uri) || !uri.IsAbsoluteUri && uri.OriginalString.StartsWith('#');

    /// <summary>Clears the NavigateUri of every hyperlink in doc whose target isn't allowed (the text stays). Returns how many.</summary>
    public static int Sweep(FlowDocument doc)
    {
        if (doc == null) return 0;
        int n = 0;
        void Fix(DependencyObject d)
        {
            if (d is Hyperlink h && !IsAllowedInDocument(h.NavigateUri))
            {
                h.NavigateUri = null;
                n++;
            }
            foreach (var child in LogicalTreeHelper.GetChildren(d))
                if (child is DependencyObject c) Fix(c);
        }
        Fix(doc);
        return n;
    }
}
