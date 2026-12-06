using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Xml.Linq;

namespace OpenPage.Document;

/// <summary>
/// The document's core properties (docProps/core.xml: title, subject, author, keywords...), shown and edited on
/// File › Info. Read from the original package when a .docx is opened.
///
/// Saving: after the .docx is written (FileFormats.Save, preserve mode or a fresh package), <see cref="ApplyTo"/>
/// patches only docProps/core.xml inside the saved zip; every other entry is copied unchanged. In preserve mode only the
/// properties edited in OpenPage are changed (every other element of core.xml is kept as it was); a fresh package
/// (new document, .rtf/.txt saved as .docx) gets a complete core.xml with the author and the dates.
/// </summary>
public sealed class CoreProperties
{
    public const string RelType = "http://schemas.openxmlformats.org/package/2006/relationships/metadata/core-properties";
    public const string ContentType = "application/vnd.openxmlformats-package.core-properties+xml";
    private static readonly XNamespace Cp = "http://schemas.openxmlformats.org/package/2006/metadata/core-properties";
    private static readonly XNamespace Dc = "http://purl.org/dc/elements/1.1/";
    private static readonly XNamespace DcTerms = "http://purl.org/dc/terms/";
    private static readonly XNamespace Xsi = "http://www.w3.org/2001/XMLSchema-instance";
    private static readonly XNamespace Rel = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace Ct = "http://schemas.openxmlformats.org/package/2006/content-types";

    /// <summary>Editable properties: key → (namespace, element name).</summary>
    public static readonly IReadOnlyDictionary<string, (XNamespace Ns, string Name)> Fields = new Dictionary<string, (XNamespace, string)>
    {
        ["Title"] = (Dc, "title"),
        ["Subject"] = (Dc, "subject"),
        ["Author"] = (Dc, "creator"),
        ["Keywords"] = (Cp, "keywords"),
        ["Comments"] = (Dc, "description"),
        ["Category"] = (Cp, "category"),
        ["Status"] = (Cp, "contentStatus"),
        ["LastModifiedBy"] = (Cp, "lastModifiedBy"),
    };

    private readonly Dictionary<string, string> _values = new();
    private readonly HashSet<string> _edited = new();

    public DateTime? Created { get; set; }
    public DateTime? Modified { get; set; }
    public string Revision { get; private set; }

    /// <summary>True when the original package had a core properties part.</summary>
    public bool FromPackage { get; private set; }

    public string Get(string key) => _values.TryGetValue(key, out var v) ? v : null;

    /// <summary>Sets a property (marks it edited: written on every following save of this document).</summary>
    public bool Set(string key, string value)
    {
        if (!Fields.ContainsKey(key)) throw new ArgumentException("Unknown property " + key);
        value = string.IsNullOrEmpty(value) ? null : value;
        if (Get(key) == value) return false;
        if (value == null) _values.Remove(key); else _values[key] = value;
        _edited.Add(key);
        return true;
    }

    public IReadOnlyCollection<string> Edited => _edited;

    public string Title { get => Get("Title"); set => Set("Title", value); }
    public string Subject { get => Get("Subject"); set => Set("Subject", value); }
    public string Author { get => Get("Author"); set => Set("Author", value); }
    public string Keywords { get => Get("Keywords"); set => Set("Keywords", value); }
    public string Comments { get => Get("Comments"); set => Set("Comments", value); }

    #region Reading

    /// <summary>Reads the core properties of a .docx package (null or unreadable: empty properties).</summary>
    public static CoreProperties Read(byte[] package)
    {
        var props = new CoreProperties();
        if (package == null) return props;
        try
        {
            using var zip = new ZipArchive(new MemoryStream(package), ZipArchiveMode.Read);
            var entry = FindCoreEntry(zip);
            if (entry == null) return props;
            XDocument xml;
            using (var s = entry.Open()) xml = SafeXml.Load(s);
            props.Parse(xml);
            props.FromPackage = true;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or System.Xml.XmlException) { }
        return props;
    }

    public static CoreProperties ReadFile(string path)
    {
        try { return Read(File.ReadAllBytes(path)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new CoreProperties(); }
    }

    private void Parse(XDocument xml)
    {
        var root = xml.Root;
        if (root == null) return;
        foreach (var (key, (ns, name)) in Fields)
            if (root.Element(ns + name) is XElement el && el.Value.Length > 0) _values[key] = el.Value;
        Created = ParseDate(root.Element(DcTerms + "created")?.Value);
        Modified = ParseDate(root.Element(DcTerms + "modified")?.Value);
        Revision = root.Element(Cp + "revision")?.Value;
    }

    private static DateTime? ParseDate(string s) =>
        DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d)
            ? DateTime.SpecifyKind(d, DateTimeKind.Utc).ToLocalTime() : null;

    private static string FormatDate(DateTime d) => d.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    /// <summary>The core properties part: the target of the package relationship, else docProps/core.xml.</summary>
    private static ZipArchiveEntry FindCoreEntry(ZipArchive zip)
    {
        var rels = zip.GetEntry("_rels/.rels");
        if (rels != null)
        {
            try
            {
                XDocument xml;
                using (var s = rels.Open()) xml = SafeXml.Load(s);
                var target = xml.Root?.Elements(Rel + "Relationship").FirstOrDefault(r => (string)r.Attribute("Type") == RelType)?.Attribute("Target")?.Value;
                if (target != null && zip.GetEntry(Uri.UnescapeDataString(target.TrimStart('/'))) is ZipArchiveEntry e) return e;
            }
            catch (System.Xml.XmlException) { }
        }
        return zip.GetEntry("docProps/core.xml");
    }

    #endregion

    #region Writing

    /// <summary>
    /// Patches the saved .docx at path. freshPackage: the file was written as a new package (all properties, author and
    /// dates are written); otherwise only edited properties change (nothing at all is written when none was edited).
    /// </summary>
    public void ApplyTo(string path, bool freshPackage, string userName)
    {
        if (!freshPackage && _edited.Count == 0) return;
        AtomicFile.Write(path, Apply(File.ReadAllBytes(path), freshPackage, userName));
    }

    /// <summary>In-memory variant of <see cref="ApplyTo"/>: returns the package bytes with the core properties applied.</summary>
    public byte[] Apply(byte[] bytes, bool freshPackage, string userName)
    {
        if (!freshPackage && _edited.Count == 0) return bytes;
        using var ms = new MemoryStream();
        ms.Write(bytes);
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Update, leaveOpen: true))
        {
            var entry = FindCoreEntry(zip);
            XDocument xml = null;
            if (entry != null)
            {
                try { using var s = entry.Open(); xml = SafeXml.Load(s); }
                catch (System.Xml.XmlException) { xml = null; }
            }
            var created = entry == null || xml?.Root == null;
            if (created) xml = NewCoreXml();
            var root = xml.Root!;

            IEnumerable<string> keys = freshPackage ? Fields.Keys : _edited;
            foreach (var key in keys)
            {
                var (ns, name) = Fields[key];
                var value = Get(key);
                if (freshPackage && key == "Author" && value == null && !_edited.Contains(key)) value = userName;
                if (freshPackage && key == "LastModifiedBy" && !_edited.Contains(key)) value = userName ?? value;
                SetElement(root, ns + name, value);
            }
            if (freshPackage)
            {
                var now = DateTime.Now;
                Created ??= now;
                Modified = now;
                SetDate(root, "created", Created.Value);
                SetDate(root, "modified", now);
            }

            if (entry == null)
            {
                entry = zip.CreateEntry("docProps/core.xml", CompressionLevel.Optimal);
                AddPackagePointers(zip, "/docProps/core.xml");
            }
            else
            {
                var name = entry.FullName;
                entry.Delete();
                entry = zip.CreateEntry(name, CompressionLevel.Optimal);
            }
            using var w = entry.Open();
            xml.Declaration ??= new XDeclaration("1.0", "UTF-8", "yes");
            using var writer = System.Xml.XmlWriter.Create(w, new System.Xml.XmlWriterSettings { Encoding = new System.Text.UTF8Encoding(false) });
            xml.Save(writer);
        }
        return ms.ToArray();
    }

    private static XDocument NewCoreXml() => new(new XDeclaration("1.0", "UTF-8", "yes"),
        new XElement(Cp + "coreProperties",
            new XAttribute(XNamespace.Xmlns + "cp", Cp.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "dc", Dc.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "dcterms", DcTerms.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "dcmitype", "http://purl.org/dc/dcmitype/"),
            new XAttribute(XNamespace.Xmlns + "xsi", Xsi.NamespaceName)));

    private static void SetElement(XElement root, XName name, string value)
    {
        var el = root.Element(name);
        if (value == null) { el?.Remove(); return; }
        if (el == null) root.Add(new XElement(name, value));
        else el.Value = value;
    }

    private static void SetDate(XElement root, string name, DateTime value)
    {
        var el = root.Element(DcTerms + name);
        if (el == null) root.Add(el = new XElement(DcTerms + name));
        el.SetAttributeValue(Xsi + "type", "dcterms:W3CDTF");
        el.Value = FormatDate(value);
        if (root.GetNamespaceOfPrefix("xsi") == null) root.SetAttributeValue(XNamespace.Xmlns + "xsi", Xsi.NamespaceName);
        if (root.GetNamespaceOfPrefix("dcterms") == null) root.SetAttributeValue(XNamespace.Xmlns + "dcterms", DcTerms.NamespaceName);
    }

    /// <summary>A new core part needs its package relationship and content type.</summary>
    private static void AddPackagePointers(ZipArchive zip, string partName)
    {
        var rels = zip.GetEntry("_rels/.rels");
        XDocument relsXml = null;
        if (rels != null) using (var s = rels.Open()) relsXml = SafeXml.Load(s);
        relsXml ??= new XDocument(new XDeclaration("1.0", "UTF-8", "yes"), new XElement(Rel + "Relationships"));
        var ids = relsXml.Root!.Elements(Rel + "Relationship").Select(r => (string)r.Attribute("Id")).ToHashSet();
        var id = "rIdCore";
        for (int n = 1; ids.Contains(id); n++) id = "rIdCore" + n;
        relsXml.Root.Add(new XElement(Rel + "Relationship", new XAttribute("Type", RelType), new XAttribute("Target", partName.TrimStart('/')), new XAttribute("Id", id)));
        Rewrite(zip, "_rels/.rels", relsXml);

        var types = zip.GetEntry("[Content_Types].xml");
        if (types == null) return;
        XDocument typesXml;
        using (var s = types.Open()) typesXml = SafeXml.Load(s);
        if (!typesXml.Root!.Elements(Ct + "Override").Any(o => string.Equals((string)o.Attribute("PartName"), partName, StringComparison.OrdinalIgnoreCase)))
        {
            typesXml.Root.Add(new XElement(Ct + "Override", new XAttribute("PartName", partName), new XAttribute("ContentType", ContentType)));
            Rewrite(zip, "[Content_Types].xml", typesXml);
        }
    }

    private static void Rewrite(ZipArchive zip, string name, XDocument xml)
    {
        zip.GetEntry(name)?.Delete();
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var w = entry.Open();
        using var writer = System.Xml.XmlWriter.Create(w, new System.Xml.XmlWriterSettings { Encoding = new System.Text.UTF8Encoding(false) });
        xml.Save(writer);
    }

    #endregion
}
