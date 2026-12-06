using System.Globalization;
using System.Windows.Documents;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace OpenPage.Document;

/// <summary>Reader side of the table model (TableOps.cs): w:tblPr / w:trPr / w:tcPr → TableProps / RowProps / CellProps.</summary>
public partial class DocxReader
{
    private Dictionary<string, XElement> _tableStyleXml;

    /// <summary>The package's table styles (id → w:style), parsed once per document.</summary>
    private Dictionary<string, XElement> TableStyleXml()
    {
        if (_tableStyleXml != null) return _tableStyleXml;
        try
        {
            var styles = _main?.StyleDefinitionsPart?.Styles;
            _tableStyleXml = styles == null ? new() : TableStyles.ParseStyles(SafeXml.Parse(styles.OuterXml));
        }
        catch (System.Xml.XmlException) { _tableStyleXml = new(); }
        return _tableStyleXml;
    }

    /// <summary>Hook at the end of ConvertTable: attaches the model and renders the table like Word.</summary>
    private void ReadTableModel(Table table, W.TableProperties tblPr, Fmt tableFmt, Fmt firstRowFmt)
    {
        var props = TableXml.ReadTable(tblPr);
        TableOps.SetProps(table, props);
        TableOps.SetSnapshot(table, props);
        var grid = table.Columns.Select(c => c.Width.IsAbsolute ? c.Width.Value : 8).ToArray();
        table.SetValue(TableOps.GridProperty, grid);
        table.SetValue(TableOps.GridSnapshotProperty, grid.ToArray());
        var whole = new CellText(tableFmt?.Bold == true, tableFmt?.Italic == true, tableFmt?.Color);
        var first = firstRowFmt != null ? new CellText(firstRowFmt.Bold == true, firstRowFmt.Italic == true, firstRowFmt.Color) : null;
        TableStyles.Render(table, TableStyleXml(), first, whole, readTime: true);
    }

    private static void ReadRowModel(TableRow row, W.TableRowProperties trPr)
    {
        var props = TableXml.ReadRow(trPr);
        TableOps.SetRowProps(row, props);
        TableOps.SetSnapshot(row, props);
    }

    private static void ReadCellModel(TableCell cell, W.TableCellProperties tcPr)
    {
        var props = TableXml.ReadCell(tcPr);
        TableOps.SetCellProps(cell, props);
        TableOps.SetSnapshot(cell, props);
    }
}

/// <summary>Parsing of table property XML into the model records.</summary>
public static class TableXml
{
    private static readonly XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

    private static XElement X(OpenXmlElement el)
    {
        if (el == null) return null;
        try { return SafeXml.ParseElement(el.OuterXml); } catch (System.Xml.XmlException) { return null; }
    }

    private static bool On(XElement e) => e != null && ((string)e.Attribute(w + "val") is null or "1" or "true" or "on");

    private static double? Twips(XAttribute a) =>
        double.TryParse((string)a, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? Units.TwipsToPx(v) : null;

    public static TableProps ReadTable(W.TableProperties tblPr)
    {
        var x = X(tblPr);
        if (x == null) return new TableProps(null, TableLook.Missing, Borders.Empty, false, null, 0, "auto", 0, null);
        var look = ReadLook(x.Element(w + "tblLook"));
        var tblW = x.Element(w + "tblW");
        var type = (string)tblW?.Attribute(w + "type") ?? "auto";
        double width = 0;
        if (double.TryParse((string)tblW?.Attribute(w + "w"), NumberStyles.Float, CultureInfo.InvariantCulture, out var wv))
            width = type == "dxa" ? Units.TwipsToPx(wv) : type == "pct" ? ((string)tblW.Attribute(w + "w")).EndsWith("%") ? wv * 50 : wv : wv;
        else if (type == "pct" && ((string)tblW?.Attribute(w + "w"))?.TrimEnd('%') is string pct && double.TryParse(pct, NumberStyles.Float, CultureInfo.InvariantCulture, out var pv))
            width = pv * 50;
        var jc = (string)x.Element(w + "jc")?.Attribute(w + "val");
        var ind = x.Element(w + "tblInd");
        var indent = (string)ind?.Attribute(w + "type") is null or "dxa" ? Twips(ind?.Attribute(w + "w")) ?? 0 : 0;
        return new TableProps(
            (string)x.Element(w + "tblStyle")?.Attribute(w + "val"),
            look,
            TableStyles.ParseBorders(x.Element(w + "tblBorders")),
            (string)x.Element(w + "tblLayout")?.Attribute(w + "type") == "fixed",
            jc is "center" or "right" or "end" ? (jc == "end" ? "right" : jc) : null,
            indent,
            type is "dxa" or "pct" ? type : "auto",
            width,
            TableStyles.ParseMargins(x.Element(w + "tblCellMar")));
    }

    public static TableLook ReadLook(XElement look)
    {
        if (look == null) return TableLook.Missing;
        bool? A(string n) => (string)look.Attribute(w + n) is string v ? v is "1" or "true" or "on" : null;
        int.TryParse((string)look.Attribute(w + "val"), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var bits);
        return new TableLook(
            A("firstRow") ?? (bits & 0x20) != 0,
            A("lastRow") ?? (bits & 0x40) != 0,
            A("firstColumn") ?? (bits & 0x80) != 0,
            A("lastColumn") ?? (bits & 0x100) != 0,
            !(A("noHBand") ?? (bits & 0x200) != 0),
            !(A("noVBand") ?? (bits & 0x400) != 0));
    }

    public static RowProps ReadRow(W.TableRowProperties trPr)
    {
        var x = X(trPr);
        if (x == null) return RowProps.Empty;
        var h = x.Element(w + "trHeight");
        var height = Twips(h?.Attribute(w + "val")) ?? 0;
        var rule = (string)h?.Attribute(w + "hRule");
        if (height <= 0 || rule == "auto") { height = 0; rule = null; }
        else rule ??= "atLeast";
        return new RowProps(height, rule, On(x.Element(w + "tblHeader")), On(x.Element(w + "cantSplit")));
    }

    public static CellProps ReadCell(W.TableCellProperties tcPr)
    {
        var x = X(tcPr);
        if (x == null) return CellProps.Empty;
        var b = TableStyles.ParseBorders(x.Element(w + "tcBorders"));
        var va = (string)x.Element(w + "vAlign")?.Attribute(w + "val");
        return new CellProps(
            new Borders(b.Top, b.Left, b.Bottom, b.Right),
            x.Element(w + "shd") is XElement shd ? TableStyles.ShadingFill(shd) : null,
            va is "center" or "bottom" or "both" ? (va == "both" ? "center" : va) : null,
            TableStyles.ParseMargins(x.Element(w + "tcMar")) is var m && x.Element(w + "tcMar") != null ? m : null,
            (string)x.Element(w + "textDirection")?.Attribute(w + "val"));
    }
}
