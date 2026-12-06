/* SafeXml: LINQ to XML loading for document-derived XML (package parts, part OuterXml). DTDs are
 * prohibited (no entity expansion / "billion laughs") and no XmlResolver is set (no external
 * entity or schema fetches). Every XDocument.Load / Parse on data that came from a file goes
 * through here.
 */
using System.IO;
using System.Xml;
using System.Xml.Linq;

namespace OpenPage.Document;

public static class SafeXml
{
    public static XmlReaderSettings Settings(bool closeInput = false) => new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        CloseInput = closeInput,
    };

    public static XDocument Load(Stream s, LoadOptions options = LoadOptions.None)
    {
        using var r = XmlReader.Create(s, Settings());
        return XDocument.Load(r, options);
    }

    public static XDocument Parse(string text, LoadOptions options = LoadOptions.None)
    {
        using var r = XmlReader.Create(new StringReader(text), Settings(true));
        return XDocument.Load(r, options);
    }

    public static XElement ParseElement(string text, LoadOptions options = LoadOptions.None)
    {
        using var r = XmlReader.Create(new StringReader(text), Settings(true));
        return XElement.Load(r, options);
    }
}
