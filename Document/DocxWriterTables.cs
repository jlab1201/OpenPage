using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using DocumentFormat.OpenXml;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace OpenPage.Document;

/*
 * Writer side of the table model (TableOps.cs). For a table with a model the w:tblPr / w:trPr / w:tcPr come from the
 * model, never from what WPF shows (cell backgrounds and borders are computed from the table style):
 *  - new files and tables/rows/cells without original XML: every property is written;
 *  - preserve mode: the original property element is kept and only the properties whose value differs from the
 *    reader's snapshot are rewritten (an untouched table is written back as it was read).
 * Table styles referenced by w:tblStyle are added to styles.xml when the package lacks them (built-in definitions
 * from TableStyles.Catalog, or the document's own definition when saving a new package).
 * Text inside a styled cell is compared with the paragraph style plus the table style's text formatting, so bold or
 * colored text that comes from the table style isn't written as direct formatting.
 */
public partial class DocxWriter
{
    private CellText _cellText; // table style text formatting of the cell being written
    private readonly HashSet<string> _tableStylesUsed = new(StringComparer.Ordinal);

    /// <summary>BuildRunProps hook: the comparison base inside a styled table cell.</summary>
    private ParaStyle CellBase(ParaStyle style)
    {
        if (_cellText == null || _cellText == CellText.Plain || style == null) return style;
        return new ParaStyle
        {
            Id = style.Id, Name = style.Name, Font = style.Font, SizePt = style.SizePt,
            Bold = style.Bold || _cellText.Bold,
            Italic = style.Italic || _cellText.Italic,
            Color = style.Color != Colors.Black ? style.Color : _cellText.Color ?? style.Color,
            SpaceBeforePt = style.SpaceBeforePt, SpaceAfterPt = style.SpaceAfterPt, Alignment = style.Alignment, OutlineLevel = style.OutlineLevel,
        };
    }

    /// <summary>Writes the cell's blocks with the cell's table-style text formatting as the base (BuildCell hook).</summary>
    private IEnumerable<OpenXmlElement> WriteCellBlocks(TableCell cell)
    {
        var saved = _cellText;
        _cellText = TableOps.GetProps(TableOps.TableOf(cell) ?? (DependencyObject)cell) != null ? TableStyles.GetAppliedText(cell) : null;
        try { return WriteBlocks(cell.Blocks).ToList(); }
        finally { _cellText = saved; }
    }

    private static bool HasModel(Table t) => TableOps.GetProps(t) != null;

    #region Table

    /// <summary>WriteTable hook: the model's w:tblPr (all of it for a new table, only what changed in preserve mode).</summary>
    private void WriteTableModel(W.TableProperties tblPr, Table t)
    {
        var props = TableOps.GetProps(t);
        if (props == null) return;
        var snap = _preserve && Ooxml.GetOriginalProps(t) != null ? TableOps.GetSnapshot(t) as TableProps : null;
        bool Changed<T>(Func<TableProps, T> f) => snap == null || !EqualityComparer<T>.Default.Equals(f(props), f(snap));

        if (Changed(p => p.StyleId))
            tblPr.TableStyle = props.StyleId != null && TableStyleRef(props.StyleId) is string sid ? new W.TableStyle { Val = sid } : null;
        if (Changed(p => (p.WidthType, p.WidthValue)))
            tblPr.TableWidth = props.WidthType switch
            {
                "dxa" => new W.TableWidth { Width = Units.PxToTwips(props.WidthValue).ToString(), Type = W.TableWidthUnitValues.Dxa },
                "pct" => new W.TableWidth { Width = ((int)Math.Round(props.WidthValue)).ToString(), Type = W.TableWidthUnitValues.Pct },
                _ => new W.TableWidth { Width = "0", Type = W.TableWidthUnitValues.Auto },
            };
        if (Changed(p => p.Align))
            tblPr.TableJustification = props.Align switch
            {
                "center" => new W.TableJustification { Val = W.TableRowAlignmentValues.Center },
                "right" => new W.TableJustification { Val = W.TableRowAlignmentValues.Right },
                _ => null,
            };
        if (Changed(p => p.Indent))
            tblPr.TableIndentation = props.Indent > 0.5 ? new W.TableIndentation { Width = Units.PxToTwips(props.Indent), Type = W.TableWidthUnitValues.Dxa } : null;
        if (Changed(p => p.Borders))
            tblPr.TableBorders = props.Borders.IsEmpty ? null : new W.TableBorders(
                new OpenXmlElement[] { Line<W.TopBorder>(props.Borders.Top), Line<W.LeftBorder>(props.Borders.Left), Line<W.BottomBorder>(props.Borders.Bottom),
                        Line<W.RightBorder>(props.Borders.Right), Line<W.InsideHorizontalBorder>(props.Borders.InsideH), Line<W.InsideVerticalBorder>(props.Borders.InsideV) }
                    .Where(b => b != null));
        if (Changed(p => p.Fixed))
            tblPr.TableLayout = new W.TableLayout { Type = props.Fixed ? W.TableLayoutValues.Fixed : W.TableLayoutValues.Autofit };
        if (Changed(p => p.CellMargins))
            tblPr.TableCellMarginDefault = props.CellMargins is Thickness m
                ? new W.TableCellMarginDefault(
                    new W.TopMargin { Width = Units.PxToTwips(m.Top).ToString(), Type = W.TableWidthUnitValues.Dxa },
                    new W.TableCellLeftMargin { Width = (short)Units.PxToTwips(m.Left), Type = W.TableWidthValues.Dxa },
                    new W.BottomMargin { Width = Units.PxToTwips(m.Bottom).ToString(), Type = W.TableWidthUnitValues.Dxa },
                    new W.TableCellRightMargin { Width = (short)Units.PxToTwips(m.Right), Type = W.TableWidthValues.Dxa })
                : null;
        if (Changed(p => p.Look))
        {
            var l = props.Look;
            tblPr.TableLook = new W.TableLook
            {
                Val = l.Hex, FirstRow = l.FirstRow, LastRow = l.LastRow, FirstColumn = l.FirstColumn, LastColumn = l.LastColumn,
                NoHorizontalBand = !l.BandedRows, NoVerticalBand = !l.BandedColumns,
            };
        }
    }

    private static T Line<T>(BorderSpec b) where T : W.BorderType, new()
    {
        if (b == null) return null;
        if (b.IsNone) return new T { Val = W.BorderValues.Nil };
        return new T
        {
            Val = new W.BorderValues(b.Val),
            Size = (uint)Math.Max(2, b.Size),
            Space = (uint)Math.Max(0, b.Space),
            Color = b.Color is Color c ? Hex(c) : "auto",
        };
    }

    #endregion

    #region Rows

    /// <summary>WriteTable hook: the row's w:trPr (null when it has nothing).</summary>
    private W.TableRowProperties WriteRowModel(W.TableRowProperties trPr, TableRow row)
    {
        var props = TableOps.GetRowProps(row);
        if (props == null) return trPr;
        var snap = _preserve && trPr != null && Ooxml.GetOriginalProps(row) != null ? TableOps.GetSnapshot(row) as RowProps : null;
        trPr ??= new W.TableRowProperties();
        if (snap == null || props.Height != snap.Height || props.HeightRule != snap.HeightRule)
        {
            SetRowChild<W.TableRowHeight>(trPr, props.Height > 0 ? new W.TableRowHeight
            {
                Val = (uint)Units.PxToTwips(props.Height),
                HeightType = props.HeightRule == "exact" ? W.HeightRuleValues.Exact : W.HeightRuleValues.AtLeast,
            } : null);
        }
        if (snap == null || props.Header != snap.Header) SetRowChild<W.TableHeader>(trPr, props.Header ? new W.TableHeader() : null);
        if (snap == null || props.CantSplit != snap.CantSplit) SetRowChild<W.CantSplit>(trPr, props.CantSplit ? new W.CantSplit() : null);
        return trPr.HasChildren ? trPr : null;
    }

    /// <summary>trPr children are a free choice, but revision marks (ins, del, trPrChange) must come last.</summary>
    private static void SetRowChild<T>(W.TableRowProperties trPr, T el) where T : OpenXmlElement
    {
        foreach (var old in trPr.Elements<T>().ToList()) old.Remove();
        if (el == null) return;
        var tail = trPr.ChildElements.FirstOrDefault(c => c is W.Inserted or W.Deleted or W.TableRowPropertiesChange);
        if (tail != null) trPr.InsertBefore(el, tail); else trPr.Append(el);
    }

    #endregion

    #region Cells

    /// <summary>BuildCell hook: the cell's borders, shading, vertical alignment and margins from the model.</summary>
    /// <param name="src">The cell, or for a vertical-merge continuation the merge's first cell.</param>
    private void WriteCellModel(W.TableCellProperties tcPr, TableCell src, bool fromOriginal, int span)
    {
        if (src == null || TableOps.GetCellProps(src) is not CellProps props) return;
        var snap = fromOriginal ? TableOps.GetSnapshot(src) as CellProps : null;

        // Columns not resized and the cell spans what it spanned: its original preferred width stays (Word may store
        // widths that differ from the grid).
        if (fromOriginal && TableOps.GridUnchanged(TableOps.TableOf(src))
            && ParseProps<W.TableCellProperties>(Ooxml.GetOriginalProps(src)) is W.TableCellProperties orig
            && (orig.GridSpan?.Val?.Value ?? 1) == span && orig.TableCellWidth != null)
            tcPr.TableCellWidth = (W.TableCellWidth)orig.TableCellWidth.CloneNode(true);

        if (snap == null || props.Borders != snap.Borders)
        {
            var b = props.Borders;
            var tcb = (W.TableCellBorders)tcPr.TableCellBorders?.CloneNode(true) ?? new W.TableCellBorders();
            void Side<T>(BorderSpec spec, BorderSpec old, params Type[] variants) where T : W.BorderType, new()
            {
                if (snap != null && spec == old) return;
                foreach (var e in tcb.ChildElements.Where(e => variants.Contains(e.GetType())).ToList()) e.Remove();
                if (Line<T>(spec) is T el)
                {
                    // Schema order: top, left/start, bottom, right/end, insideH, insideV, tl2br, tr2bl.
                    var order = new[] { typeof(W.TopBorder), typeof(W.LeftBorder), typeof(W.StartBorder), typeof(W.BottomBorder), typeof(W.RightBorder), typeof(W.EndBorder),
                                        typeof(W.InsideHorizontalBorder), typeof(W.InsideVerticalBorder), typeof(W.TopLeftToBottomRightCellBorder), typeof(W.TopRightToBottomLeftCellBorder) };
                    var rank = Array.IndexOf(order, typeof(T));
                    var next = tcb.ChildElements.FirstOrDefault(c => Array.IndexOf(order, c.GetType()) > rank);
                    if (next != null) tcb.InsertBefore(el, next); else tcb.Append(el);
                }
            }
            Side<W.TopBorder>(b.Top, snap?.Borders.Top, typeof(W.TopBorder));
            Side<W.LeftBorder>(b.Left, snap?.Borders.Left, typeof(W.LeftBorder), typeof(W.StartBorder));
            Side<W.BottomBorder>(b.Bottom, snap?.Borders.Bottom, typeof(W.BottomBorder));
            Side<W.RightBorder>(b.Right, snap?.Borders.Right, typeof(W.RightBorder), typeof(W.EndBorder));
            tcPr.TableCellBorders = tcb.HasChildren ? tcb : null;
        }
        if (snap == null || props.Fill != snap.Fill)
            tcPr.Shading = props.Fill is Color c ? new W.Shading { Val = W.ShadingPatternValues.Clear, Color = "auto", Fill = Hex(c) } : null;
        if (snap == null || props.VAlign != snap.VAlign)
            tcPr.TableCellVerticalAlignment = props.VAlign switch
            {
                "center" => new W.TableCellVerticalAlignment { Val = W.TableVerticalAlignmentValues.Center },
                "bottom" => new W.TableCellVerticalAlignment { Val = W.TableVerticalAlignmentValues.Bottom },
                _ => snap != null ? new W.TableCellVerticalAlignment { Val = W.TableVerticalAlignmentValues.Top } : null,
            };
        if (snap == null || props.Margins != snap.Margins)
            tcPr.TableCellMargin = props.Margins is Thickness m
                ? new W.TableCellMargin(
                    new W.TopMargin { Width = Units.PxToTwips(m.Top).ToString(), Type = W.TableWidthUnitValues.Dxa },
                    new W.LeftMargin { Width = Units.PxToTwips(m.Left).ToString(), Type = W.TableWidthUnitValues.Dxa },
                    new W.BottomMargin { Width = Units.PxToTwips(m.Bottom).ToString(), Type = W.TableWidthUnitValues.Dxa },
                    new W.RightMargin { Width = Units.PxToTwips(m.Right).ToString(), Type = W.TableWidthUnitValues.Dxa })
                : null;
        if (snap == null && props.TextDirection is string dir && tcPr.TextDirection == null)
            tcPr.TextDirection = new W.TextDirection { Val = new W.TextDirectionValues(dir) };
    }

    #endregion

    #region Table styles in styles.xml

    /// <summary>The style id to write for a table style (null when it can't be referenced). Missing ones are added to styles.xml.</summary>
    private string TableStyleRef(string id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        if (_preserve && _pkgStyles.ContainsKey(id)) return id;
        var builtIn = TableStyles.FindBuiltIn(id);
        if (_preserve && builtIn != null)
        {
            var byName = _pkgStyles.FirstOrDefault(kv => kv.Value.Type == "table" && string.Equals(kv.Value.Name, builtIn.Name, StringComparison.OrdinalIgnoreCase)).Key;
            if (byName != null) return byName;
        }
        if (builtIn == null && TableStyles.PackageStyles?.ContainsKey(id) != true) return null;
        _tableStylesUsed.Add(builtIn?.Id ?? id);
        return builtIn?.Id ?? id;
    }

    /// <summary>Adds the referenced table styles (and Normal Table) the styles part doesn't have yet.</summary>
    private void AddTableStyles()
    {
        if (_tableStylesUsed.Count == 0) return;
        var part = _main.StyleDefinitionsPart;
        if (part == null) return;
        var styles = part.Styles;
        if (styles == null) return;
        var existing = new HashSet<string>(styles.Elements<W.Style>().Select(s => s.StyleId?.Value).Where(s => s != null), StringComparer.Ordinal);
        var changed = false;
        void Add(string xml)
        {
            var style = new W.Style(xml);
            var id = style.StyleId?.Value;
            if (id == null || existing.Contains(id)) return;
            if (style.Default?.Value == true && styles.Elements<W.Style>().Any(s => s.Default?.Value == true && s.Type?.Value == W.StyleValues.Table))
                style.Default = null;
            styles.Append(style);
            existing.Add(id);
            changed = true;
        }
        Add(TableStyles.TableNormalXml);
        foreach (var id in _tableStylesUsed)
        {
            // The style and the styles it's based on (the document's own definitions when saving a new package).
            var chain = new List<string>();
            for (var cur = id; cur != null && chain.Count < 20 && !chain.Contains(cur);)
            {
                chain.Insert(0, cur);
                var src = TableStyles.FindBuiltIn(cur)?.Xml ?? (TableStyles.PackageStyles?.TryGetValue(cur, out var x) == true ? x.ToString(System.Xml.Linq.SaveOptions.DisableFormatting) : null);
                if (src == null) break;
                cur = SafeXml.ParseElement(src).Element(System.Xml.Linq.XName.Get("basedOn", WNs))?.Attribute(System.Xml.Linq.XName.Get("val", WNs))?.Value;
            }
            foreach (var cur in chain)
            {
                if (existing.Contains(cur)) continue;
                var xml = TableStyles.FindBuiltIn(cur)?.Xml
                          ?? (TableStyles.PackageStyles?.TryGetValue(cur, out var x) == true ? x.ToString(System.Xml.Linq.SaveOptions.DisableFormatting) : null);
                if (xml != null) Add(xml);
            }
        }
        if (changed) styles.Save();
    }

    #endregion
}
