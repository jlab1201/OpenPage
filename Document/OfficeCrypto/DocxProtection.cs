using System.IO;
using System.Xml;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;

namespace OpenPage.Document.OfficeCrypto;

/// <summary>
/// Editing restrictions of a .docx (word/settings.xml): w:documentProtection (Restrict Editing, enforced when
/// w:enforcement is on) and w:writeProtection (password to modify / "recommend read-only"). They are kept on a normal
/// save; File › Info › Remove Password (or "Remove password" in Save As) takes them out of the saved copy.
/// </summary>
public static class DocxProtection
{
    private const string WNs = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

    /// <summary>True when the package restricts editing (an enforced documentProtection, or a writeProtection).</summary>
    public static bool HasRestrictions(byte[] package)
    {
        if (package == null) return false;
        try
        {
            using var pkg = WordprocessingDocument.Open(new MemoryStream(package, false), false);
            var root = Settings(pkg.MainDocumentPart?.DocumentSettingsPart);
            if (root == null) return false;
            XNamespace w = WNs;
            if (root.Element(w + "writeProtection") != null) return true;
            var dp = root.Element(w + "documentProtection");
            return dp != null && (string)dp.Attribute(w + "enforcement") is "1" or "true" or "on";
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or XmlException or OpenXmlPackageException) { return false; }
    }

    /// <summary>The package without w:documentProtection / w:writeProtection (the same bytes when there are none).</summary>
    public static byte[] RemoveRestrictions(byte[] package)
    {
        if (package == null) return null;
        using var ms = new MemoryStream();
        ms.Write(package, 0, package.Length);
        ms.Position = 0;
        var changed = false;
        using (var pkg = WordprocessingDocument.Open(ms, true))
        {
            var part = pkg.MainDocumentPart?.DocumentSettingsPart;
            var root = Settings(part);
            if (root != null)
            {
                XNamespace w = WNs;
                var found = root.Elements(w + "documentProtection").Concat(root.Elements(w + "writeProtection")).ToList();
                if (found.Count > 0)
                {
                    foreach (var e in found) e.Remove();
                    using var stream = part.GetStream(FileMode.Create, FileAccess.Write);
                    using var writer = XmlWriter.Create(stream, new XmlWriterSettings { Encoding = new System.Text.UTF8Encoding(false) });
                    root.Document.Save(writer);
                    changed = true;
                }
            }
        }
        return changed ? ms.ToArray() : package;
    }

    private static XElement Settings(DocumentSettingsPart part)
    {
        if (part == null) return null;
        using var s = part.GetStream(FileMode.Open, FileAccess.Read);
        using var r = XmlReader.Create(s, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        return XDocument.Load(r).Root;
    }
}
