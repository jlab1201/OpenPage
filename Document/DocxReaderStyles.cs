using System.Windows;
using System.Windows.Documents;
using DocumentFormat.OpenXml;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace OpenPage.Document;

/// <summary>Phase 5: the document's style sheet and list definitions (see StyleOps.cs, ListOps.cs).</summary>
public partial class DocxReader
{
    private readonly Dictionary<int, ListDefinition> _listDefs = new();

    private static StyleProps ToProps(Fmt f) => f == null ? new StyleProps() : new StyleProps
    {
        Font = f.Font, SizePt = f.SizePt, Bold = f.Bold, Italic = f.Italic, Underline = f.Underline, Strike = f.Strike,
        Color = f.Color, Align = f.Align, BeforePt = f.BeforePt, AfterPt = f.AfterPt, LineFactor = f.LineFactor,
        LineExactPt = f.LineExactPt, IndLeft = f.IndLeft, IndRight = f.IndRight, IndFirst = f.IndFirst, OutlineLvl = f.OutlineLvl,
    };

    /// <summary>Every w:style of the package (own formatting, as ReadStyles resolved it), plus latent built-ins.</summary>
    private StyleSheet BuildStyleSheet()
    {
        var sheet = new StyleSheet { FromPackage = true, Defaults = ToProps(_defaults) };
        var styles = _main.StyleDefinitionsPart?.Styles;
        if (styles != null)
        {
            foreach (var s in styles.Elements<W.Style>())
            {
                var id = s.StyleId?.Value;
                if (id == null || !_styles.TryGetValue(id, out var def)) continue;
                var props = ToProps(def.Run).Merge(ToProps(def.Para));
                var ds = new DocStyle
                {
                    Id = id,
                    Name = def.Name,
                    Type = def.Type ?? "paragraph",
                    BasedOn = def.BasedOn,
                    Next = Attr(Child(s, "next"), "val"),
                    Link = Attr(Child(s, "link"), "val"),
                    QFormat = Child(s, "qFormat") is OpenXmlElement q && OnOff(q),
                    SemiHidden = Child(s, "semiHidden") is OpenXmlElement sh && OnOff(sh),
                    UnhideWhenUsed = Child(s, "unhideWhenUsed") is OpenXmlElement uh && OnOff(uh),
                    Hidden = Child(s, "hidden") is OpenXmlElement h && OnOff(h),
                    UiPriority = Num(Attr(Child(s, "uiPriority"), "val")) is double pr ? (int)pr : null,
                    IsDefault = def.IsDefault,
                    Custom = Attr(s, "customStyle") is "1" or "true" or "on",
                    Props = props,
                    OriginalProps = props.Clone(),
                    NumId = def.Para?.NumId,
                    OriginalXml = s.OuterXml,
                };
                sheet.Styles.Add(ds);
            }
        }
        // Built-ins the package doesn't define (Word's latent styles): offered in the gallery, written when used/modified.
        foreach (var c in StyleOps.CatalogSheet().Styles)
        {
            if (sheet.Find(c.Id) != null || sheet.FindByName(c.Name, c.Type) != null) continue;
            if (c.IsDefault && sheet.Styles.Any(x => x.IsDefault && x.IsParagraph)) c.IsDefault = false;
            c.Latent = true;
            sheet.Styles.Add(c);
        }
        return sheet;
    }

    private static LevelDef ParseLevel(OpenXmlElement lvl)
    {
        var ind = Child(Child(lvl, "pPr"), "ind");
        var fonts = Child(Child(lvl, "rPr"), "rFonts");
        return new LevelDef
        {
            Format = Attr(Child(lvl, "numFmt"), "val") ?? "decimal",
            Text = Attr(Child(lvl, "lvlText"), "val") ?? "",
            Start = (int)(Num(Attr(Child(lvl, "start"), "val")) ?? 1),
            PStyle = Attr(Child(lvl, "pStyle"), "val"),
            IsLegal = Child(lvl, "isLgl") is OpenXmlElement lg && OnOff(lg),
            Suffix = Attr(Child(lvl, "suff"), "val"),
            LeftTw = (int)(Num(Attr(ind, "left") ?? Attr(ind, "start")) ?? 0),
            HangingTw = (int)(Num(Attr(ind, "hanging")) ?? -(Num(Attr(ind, "firstLine")) ?? 0)),
            Font = SafeFonts.Clean(Attr(fonts, "ascii") ?? Attr(fonts, "hAnsi")),
        };
    }

    /// <summary>numbering.xml as list definitions: one per w:abstractNum, cloned for a w:num that overrides levels.</summary>
    private void ReadListDefinitions(W.Numbering numbering)
    {
        var abstracts = new Dictionary<int, ListDefinition>();
        foreach (var abs in numbering.Elements<W.AbstractNum>())
        {
            var id = abs.AbstractNumberId?.Value ?? -1;
            var def = new ListDefinition { AbstractId = id, MultiLevelType = Attr(Child(abs, "multiLevelType"), "val") ?? "hybridMultilevel" };
            foreach (var lvl in abs.Elements<W.Level>())
            {
                var i = lvl.LevelIndex?.Value ?? 0;
                if (i is >= 0 and <= 8) def.Levels[i] = ParseLevel(lvl);
            }
            for (int i = 0; i < 9; i++) def.Levels[i] ??= ListOps.DefaultLevel(i);
            abstracts[id] = def;
        }
        foreach (var num in numbering.Elements<W.NumberingInstance>())
        {
            if (num.NumberID?.Value is not int numId || num.AbstractNumId?.Val?.Value is not int absId || !abstracts.TryGetValue(absId, out var def)) continue;
            var overrides = num.ChildElements.Where(c => c.LocalName == "lvlOverride").ToList();
            if (overrides.Any(o => Child(o, "lvl") != null))
            {
                def = def.Clone();
                foreach (var o in overrides)
                    if (Child(o, "lvl") is OpenXmlElement lvl && Num(Attr(o, "ilvl")) is double li && li is >= 0 and <= 8) def.Levels[(int)li] = ParseLevel(lvl);
            }
            foreach (var o in overrides)
            {
                if (Num(Attr(Child(o, "startOverride"), "val")) is double so && Num(Attr(o, "ilvl")) is double li && li is >= 0 and <= 8)
                {
                    if (!def.NumStarts.TryGetValue(numId, out var map)) def.NumStarts[numId] = map = new Dictionary<int, int>();
                    map[(int)li] = (int)so;
                }
            }
            _listDefs[numId] = def;
        }
    }

    /// <summary>
    /// A paragraph numbered through a heading style ("1.1 Heading 2") starts its own list instead of nesting inside the
    /// body list before it (other lists nest as before).
    /// </summary>
    private bool StartsOwnList(int numId, int level, int parentNumId, int parentLevel) =>
        parentNumId != numId &&
        (_listDefs.TryGetValue(numId, out var def) && def.Level(level).PStyle != null ||
         _listDefs.TryGetValue(parentNumId, out var parent) && parent.Level(parentLevel).PStyle != null);

    /// <summary>A list built from a w:num: its definition, and the computed-marker look when WPF can't draw the level's marker.</summary>
    private void ApplyListDefinition(List list, int numId, int level)
    {
        if (!_listDefs.TryGetValue(numId, out var def)) return;
        ListOps.SetDefinition(list, def);
        list.MarkerStyle = ListOps.NativeMarker(def.Level(level), level) ?? TextMarkerStyle.None;
    }
}
