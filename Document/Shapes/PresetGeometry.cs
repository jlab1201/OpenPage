using System.Globalization;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Media;
using System.Xml.Linq;

namespace OpenPage.Document.Shapes;

/*
 * DrawingML shape geometry engine (ECMA-376 Part 1, 20.1.9 and the preset definitions of presetShapeDefinitions.xml).
 *
 * A geometry is the same data as an <a:custGeom> or an entry of presetShapeDefinitions.xml: adjust values (avLst), guides
 * (gdLst: name + formula, evaluated in order), adjust handles (ahLst), the text rectangle and the paths (pathLst). The
 * formula language is the standard one ("*\/", "+-", "+/", "?:", abs, at2, cat2, cos, max, min, mod, pin, sat2, sin,
 * sqrt, tan, val) over the built-in guides (w, h, l, t, r, b, hc, vc, ss, ls, wd2..wd32, hd2..hd32, ssd2..ssd32, cd2,
 * cd4, cd8, 3cd4, 3cd8, 5cd8, 7cd8). Angles are 60000ths of a degree, arcTo uses visual ellipse angles.
 *
 * The preset subset OpenPage draws lives in PresetShapes.txt (embedded resource): a line-per-element transcription of
 * the standard's XML (same guide names and formulas), see the header of that file for the syntax. LoadXml reads the
 * standard's own XML layout as well (custGeom from documents, or a full presetShapeDefinitions.xml dropped in).
 *
 * Evaluate gives WPF geometries (one per path, with its fill mode and stroke flag), the text rectangle and the handle
 * positions for a shape of a given size and adjust values; SolveHandle turns a dragged handle position back into adjust
 * values (numeric search over the handle's range, so every preset works without per-shape code).
 */

public sealed class HandleDef
{
    public bool Polar;
    public string RefX, MinX, MaxX, RefY, MinY, MaxY;      // ahXY (Polar: R and angle)
    public string PosX, PosY;
    public IEnumerable<string> Refs => new[] { RefX, RefY }.Where(r => r != null);
}

public sealed class PathCmd
{
    public char Op; // M L A Q C Z
    public string[] Args;
}

public sealed class PathDef
{
    public double W, H; // 0 = shape coordinates
    public string Fill = "norm";
    public bool Stroke = true;
    public List<PathCmd> Cmds = new();
}

public sealed class GeometryDef
{
    public string Name;
    public List<(string Name, string Fmla)> Av = new();
    public List<(string Name, string Fmla)> Gd = new();
    public List<HandleDef> Handles = new();
    public string[] TextRect;                  // l t r b guide names
    public List<PathDef> Paths = new();
    public string Base;                        // derived preset: base geometry + transforms
    public List<string> Transforms = new();    // flipH, flipV, transpose

    /// <summary>The adjust values with their defaults (av names in order).</summary>
    public IEnumerable<(string Name, double Value)> Defaults(Func<string, GeometryDef> resolve)
    {
        var g = Base != null ? resolve(Base) ?? this : this;
        foreach (var (n, f) in g.Av)
        {
            var parts = f.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var v = parts.Length == 2 && parts[0] == "val" && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0;
            yield return (n, v);
        }
    }
}

/// <summary>A path ready to draw (shape coordinates, px).</summary>
public sealed record GeometryPath(PathGeometry Geometry, string Fill, bool Stroke);

public sealed class EvaluatedGeometry
{
    public List<GeometryPath> Paths = new();
    public Rect TextRect;
    public List<(HandleDef Def, Point Pos)> Handles = new();
    public Rect Bounds => Paths.Count == 0 ? Rect.Empty : Paths.Select(p => p.Geometry.Bounds).Aggregate(Rect.Union);

    /// <summary>The union of all paths (hit testing, wrap outline).</summary>
    public Geometry Outline()
    {
        var g = new GeometryGroup { FillRule = FillRule.Nonzero };
        foreach (var p in Paths) g.Children.Add(p.Geometry);
        return g;
    }
}

public static class PresetGeometry
{
    private static Dictionary<string, GeometryDef> _presets;
    private static readonly object Gate = new();

    /// <summary>Every preset name defined in PresetShapes.txt.</summary>
    public static IReadOnlyCollection<string> Names { get { Ensure(); return _presets.Keys; } }

    public static GeometryDef Get(string name)
    {
        Ensure();
        return name != null && _presets.TryGetValue(name, out var d) ? d : null;
    }

    public static bool Exists(string name) => Get(name) != null;

    private static void Ensure()
    {
        if (_presets != null) return;
        lock (Gate)
        {
            if (_presets != null) return;
            using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("OpenPage.PresetShapes.txt");
            using var r = new StreamReader(s ?? throw new InvalidOperationException("PresetShapes.txt resource missing"));
            _presets = ParseText(r.ReadToEnd());
        }
    }

    #region Text definitions (PresetShapes.txt)

    public static Dictionary<string, GeometryDef> ParseText(string text)
    {
        var result = new Dictionary<string, GeometryDef>(StringComparer.Ordinal);
        GeometryDef cur = null;
        PathDef path = null;
        int lineNo = 0;
        foreach (var raw in text.Split('\n'))
        {
            lineNo++;
            var hash = raw.IndexOf('#');
            var line = (hash >= 0 ? raw[..hash] : raw).Trim();
            if (line.Length == 0) continue;
            foreach (var stmt in line.Split(';'))
            {
                var t = stmt.Trim().Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                if (t.Length == 0) continue;
                try
                {
                    if (t[0].StartsWith('['))
                    {
                        cur = new GeometryDef { Name = t[0].Trim('[', ']') };
                        result[cur.Name] = cur;
                        path = null;
                        continue;
                    }
                    switch (t[0])
                    {
                        case "av": cur.Av.Add((t[1], t.Length == 3 ? "val " + t[2] : string.Join(' ', t.Skip(2)))); break;
                        case "gd": cur.Gd.Add((t[1], string.Join(' ', t.Skip(2)))); break;
                        case "xy":
                            cur.Handles.Add(new HandleDef { RefX = N(t[1]), MinX = N(t[2]), MaxX = N(t[3]), RefY = N(t[4]), MinY = N(t[5]), MaxY = N(t[6]), PosX = t[7], PosY = t[8] });
                            break;
                        case "polar":
                            cur.Handles.Add(new HandleDef { Polar = true, RefX = N(t[1]), MinX = N(t[2]), MaxX = N(t[3]), RefY = N(t[4]), MinY = N(t[5]), MaxY = N(t[6]), PosX = t[7], PosY = t[8] });
                            break;
                        case "rect": cur.TextRect = t.Skip(1).Take(4).ToArray(); break;
                        case "like":
                            cur.Base = t[1];
                            cur.Transforms.AddRange(t.Skip(2));
                            break;
                        case "star": Star(cur, int.Parse(t[1], CultureInfo.InvariantCulture), t[2], t.Length > 3 ? t[3] : null); break;
                        case "path":
                            path = new PathDef();
                            foreach (var kv in t.Skip(1))
                            {
                                var p = kv.Split('=');
                                switch (p[0])
                                {
                                    case "w": path.W = double.Parse(p[1], CultureInfo.InvariantCulture); break;
                                    case "h": path.H = double.Parse(p[1], CultureInfo.InvariantCulture); break;
                                    case "fill": path.Fill = p[1]; break;
                                    case "stroke": path.Stroke = p[1] is not ("0" or "false"); break;
                                }
                            }
                            cur.Paths.Add(path);
                            break;
                        case "M" or "L" or "A" or "Q" or "C" or "Z":
                            if (path == null) { path = new PathDef(); cur.Paths.Add(path); }
                            var op = t[0][0];
                            int n = op switch { 'M' => 2, 'L' => 2, 'A' => 4, 'Q' => 4, 'C' => 6, _ => 0 };
                            if (n == 0) { path.Cmds.Add(new PathCmd { Op = 'Z', Args = Array.Empty<string>() }); break; }
                            for (int i = 1; i + n <= t.Length; i += n)
                                path.Cmds.Add(new PathCmd { Op = op, Args = t.Skip(i).Take(n).ToArray() });
                            break;
                        default: throw new FormatException("unknown keyword " + t[0]);
                    }
                }
                catch (Exception ex) when (ex is not InvalidOperationException)
                {
                    throw new FormatException($"PresetShapes.txt line {lineNo}: {ex.Message}", ex);
                }
            }
        }
        return result;
    }

    private static string N(string s) => s == "-" ? null : s;

    /// <summary>
    /// The regular N-pointed stars (star4, star7, star8, star10, star12, star16, star24, star32): outer points on the
    /// ellipse (wd2·hf/100000, hd2), the first at the top, inner points on the ellipse scaled by adj/50000, as the standard
    /// defines them point by point.
    /// </summary>
    private static void Star(GeometryDef d, int n, string adj, string hf)
    {
        d.Av.Add(("adj", "val " + adj));
        if (hf != null) d.Av.Add(("hf", "val " + hf));
        d.Gd.Add(("a", "pin 0 adj 50000"));
        d.Gd.Add(("swd2", hf != null ? "*/ wd2 hf 100000" : "*/ wd2 1 1"));
        d.Gd.Add(("iwd2", "*/ swd2 a 50000"));
        d.Gd.Add(("ihd2", "*/ hd2 a 50000"));
        d.Gd.Add(("yAdj", "+- vc 0 ihd2"));
        var path = new PathDef();
        for (int i = 0; i < 2 * n; i++)
        {
            double angle = 270 + i * 180.0 / n;
            var ang = ((long)Math.Round(angle * 60000) % 21600000).ToString(CultureInfo.InvariantCulture);
            string rx = i % 2 == 0 ? "swd2" : "iwd2", ry = i % 2 == 0 ? "hd2" : "ihd2";
            d.Gd.Add(($"dx{i}", $"cos {rx} {ang}"));
            d.Gd.Add(($"dy{i}", $"sin {ry} {ang}"));
            d.Gd.Add(($"x{i}", $"+- hc dx{i} 0"));
            d.Gd.Add(($"y{i}", $"+- vc dy{i} 0"));
            path.Cmds.Add(new PathCmd { Op = i == 0 ? 'M' : 'L', Args = new[] { $"x{i}", $"y{i}" } });
        }
        path.Cmds.Add(new PathCmd { Op = 'Z', Args = Array.Empty<string>() });
        d.Paths.Add(path);
        // Text in the middle of the inner polygon.
        d.Gd.Add(("tdx", "cos iwd2 2700000"));
        d.Gd.Add(("tdy", "sin ihd2 2700000"));
        d.Gd.Add(("tl", "+- hc 0 tdx"));
        d.Gd.Add(("tr", "+- hc tdx 0"));
        d.Gd.Add(("tt", "+- vc 0 tdy"));
        d.Gd.Add(("tb", "+- vc tdy 0"));
        d.TextRect = new[] { "tl", "tt", "tr", "tb" };
        d.Handles.Add(new HandleDef { RefY = "adj", MinY = "0", MaxY = "50000", PosX = "hc", PosY = "yAdj" });
    }

    #endregion

    #region XML definitions (custGeom / presetShapeDefinitions.xml)

    /// <summary>A geometry from DrawingML XML: an a:custGeom, or one entry of presetShapeDefinitions.xml.</summary>
    public static GeometryDef LoadXml(XElement root)
    {
        var d = new GeometryDef { Name = root.Name.LocalName };
        XElement C(XElement e, string name) => e?.Elements().FirstOrDefault(x => x.Name.LocalName == name);
        string A(XElement e, string name) => (string)e?.Attribute(name);
        foreach (var gd in C(root, "avLst")?.Elements() ?? Enumerable.Empty<XElement>()) d.Av.Add((A(gd, "name"), A(gd, "fmla")));
        foreach (var gd in C(root, "gdLst")?.Elements() ?? Enumerable.Empty<XElement>()) d.Gd.Add((A(gd, "name"), A(gd, "fmla")));
        foreach (var ah in C(root, "ahLst")?.Elements() ?? Enumerable.Empty<XElement>())
        {
            var pos = C(ah, "pos");
            if (ah.Name.LocalName == "ahPolar")
                d.Handles.Add(new HandleDef { Polar = true, RefX = A(ah, "gdRefR"), MinX = A(ah, "minR"), MaxX = A(ah, "maxR"), RefY = A(ah, "gdRefAng"), MinY = A(ah, "minAng"), MaxY = A(ah, "maxAng"), PosX = A(pos, "x"), PosY = A(pos, "y") });
            else
                d.Handles.Add(new HandleDef { RefX = A(ah, "gdRefX"), MinX = A(ah, "minX"), MaxX = A(ah, "maxX"), RefY = A(ah, "gdRefY"), MinY = A(ah, "minY"), MaxY = A(ah, "maxY"), PosX = A(pos, "x"), PosY = A(pos, "y") });
        }
        if (C(root, "rect") is XElement rect) d.TextRect = new[] { A(rect, "l"), A(rect, "t"), A(rect, "r"), A(rect, "b") };
        foreach (var p in C(root, "pathLst")?.Elements() ?? Enumerable.Empty<XElement>())
        {
            var pd = new PathDef
            {
                W = double.TryParse(A(p, "w"), NumberStyles.Float, CultureInfo.InvariantCulture, out var w) ? w : 0,
                H = double.TryParse(A(p, "h"), NumberStyles.Float, CultureInfo.InvariantCulture, out var h) ? h : 0,
                Fill = A(p, "fill") ?? "norm",
                Stroke = A(p, "stroke") is not ("0" or "false"),
            };
            foreach (var c in p.Elements())
            {
                var pts = c.Elements().Where(e => e.Name.LocalName == "pt").SelectMany(e => new[] { A(e, "x"), A(e, "y") }).ToArray();
                switch (c.Name.LocalName)
                {
                    case "moveTo": pd.Cmds.Add(new PathCmd { Op = 'M', Args = pts }); break;
                    case "lnTo": pd.Cmds.Add(new PathCmd { Op = 'L', Args = pts }); break;
                    case "quadBezTo": pd.Cmds.Add(new PathCmd { Op = 'Q', Args = pts }); break;
                    case "cubicBezTo": pd.Cmds.Add(new PathCmd { Op = 'C', Args = pts }); break;
                    case "arcTo": pd.Cmds.Add(new PathCmd { Op = 'A', Args = new[] { A(c, "wR"), A(c, "hR"), A(c, "stAng"), A(c, "swAng") } }); break;
                    case "close": pd.Cmds.Add(new PathCmd { Op = 'Z', Args = Array.Empty<string>() }); break;
                }
            }
            d.Paths.Add(pd);
        }
        return d;
    }

    /// <summary>Every preset of a presetShapeDefinitions.xml file (its root holds one element per preset).</summary>
    public static Dictionary<string, GeometryDef> LoadXmlFile(Stream s) =>
        XDocument.Load(s).Root!.Elements().Select(LoadXml).ToDictionary(g => g.Name);

    #endregion

    #region Evaluation

    private static readonly string[] Builtins = { "w", "h" };

    /// <summary>Guide values of a geometry for a shape of w × h with the given adjust values (missing ones: defaults).</summary>
    public static Dictionary<string, double> Guides(GeometryDef d, double w, double h, IReadOnlyDictionary<string, double> adj)
    {
        var v = new Dictionary<string, double>(StringComparer.Ordinal);
        double ss = Math.Min(w, h), ls = Math.Max(w, h);
        v["w"] = w; v["h"] = h; v["l"] = 0; v["t"] = 0; v["r"] = w; v["b"] = h;
        v["hc"] = w / 2; v["vc"] = h / 2; v["ss"] = ss; v["ls"] = ls;
        foreach (var n in new[] { 2, 3, 4, 5, 6, 8, 10, 12, 16, 32 })
        {
            v["wd" + n] = w / n; v["hd" + n] = h / n; v["ssd" + n] = ss / n;
        }
        v["cd2"] = 10800000; v["cd4"] = 5400000; v["cd8"] = 2700000;
        v["3cd4"] = 16200000; v["3cd8"] = 8100000; v["5cd8"] = 13500000; v["7cd8"] = 18900000;
        foreach (var (name, fmla) in d.Av)
            v[name] = adj != null && adj.TryGetValue(name, out var a) ? a : Eval(fmla, v);
        // Adjust values set for names the geometry doesn't declare (e.g. "adj" vs "adj1") are ignored.
        foreach (var (name, fmla) in d.Gd) v[name] = Eval(fmla, v);
        return v;
    }

    private static double Arg(string s, Dictionary<string, double> v)
    {
        if (s == null) return 0;
        if (v.TryGetValue(s, out var x)) return x;
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0;
    }

    private const double ToRad = Math.PI / 180 / 60000;

    public static double Eval(string fmla, Dictionary<string, double> v)
    {
        if (string.IsNullOrWhiteSpace(fmla)) return 0;
        var t = fmla.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        double X(int i) => i < t.Length ? Arg(t[i], v) : 0;
        double x = X(1), y = X(2), z = X(3);
        double r = t[0] switch
        {
            "*/" => z == 0 ? 0 : x * y / z,
            "+-" => x + y - z,
            "+/" => z == 0 ? 0 : (x + y) / z,
            "?:" => x > 0 ? y : z,
            "abs" => Math.Abs(x),
            "at2" => Math.Atan2(y, x) / ToRad,
            "cat2" => x * Math.Cos(Math.Atan2(z, y)),
            "cos" => x * Math.Cos(y * ToRad),
            "max" => Math.Max(x, y),
            "min" => Math.Min(x, y),
            "mod" => Math.Sqrt(x * x + y * y + z * z),
            "pin" => y < x ? x : y > z ? z : y,
            "sat2" => x * Math.Sin(Math.Atan2(z, y)),
            "sin" => x * Math.Sin(y * ToRad),
            "sqrt" => Math.Sqrt(Math.Max(0, x)),
            "tan" => x * Math.Tan(y * ToRad),
            "val" => x,
            _ => 0,
        };
        return double.IsFinite(r) ? r : 0;
    }

    /// <summary>The geometry of a shape: paths, text rectangle, handles. Null when the preset is unknown.</summary>
    public static EvaluatedGeometry Evaluate(string preset, double w, double h, IReadOnlyDictionary<string, double> adj) =>
        Get(preset) is GeometryDef d ? Evaluate(d, w, h, adj) : null;

    public static EvaluatedGeometry Evaluate(GeometryDef d, double w, double h, IReadOnlyDictionary<string, double> adj)
    {
        w = Math.Max(0, w); h = Math.Max(0, h);
        if (d.Base != null && Get(d.Base) is GeometryDef b)
        {
            bool swap = d.Transforms.Count(x => x == "transpose") % 2 == 1;
            var inner = EvaluateCore(b, swap ? h : w, swap ? w : h, adj);
            var map = Mapper(d.Transforms, swap ? h : w, swap ? w : h);
            return MapGeometry(inner, map);
        }
        return EvaluateCore(d, w, h, adj);
    }

    /// <summary>Point mapping of a derived preset (base coordinates -> shape coordinates).</summary>
    private static Func<Point, Point> Mapper(List<string> ops, double bw, double bh)
    {
        Func<Point, Point> f = p => p;
        double W = bw, H = bh;
        foreach (var op in ops)
        {
            var prev = f;
            double cw = W, ch = H;
            switch (op)
            {
                case "flipH": f = p => { var q = prev(p); return new Point(cw - q.X, q.Y); }; break;
                case "flipV": f = p => { var q = prev(p); return new Point(q.X, ch - q.Y); }; break;
                case "transpose": f = p => { var q = prev(p); return new Point(q.Y, q.X); }; (W, H) = (H, W); break;
            }
        }
        return f;
    }

    private static Func<Point, Point> InverseMapper(List<string> ops, double w, double h)
    {
        // Inverse ops in reverse order; dimensions tracked backwards from the final size.
        var dims = new List<(double W, double H)>();
        double W = w, H = h;
        for (int i = ops.Count - 1; i >= 0; i--)
        {
            dims.Insert(0, (W, H));
            if (ops[i] == "transpose") (W, H) = (H, W);
        }
        return p =>
        {
            for (int i = ops.Count - 1; i >= 0; i--)
            {
                var (cw, ch) = dims[i];
                p = ops[i] switch
                {
                    "flipH" => new Point(cw - p.X, p.Y),
                    "flipV" => new Point(p.X, ch - p.Y),
                    "transpose" => new Point(p.Y, p.X),
                    _ => p,
                };
            }
            return p;
        };
    }

    private static EvaluatedGeometry MapGeometry(EvaluatedGeometry g, Func<Point, Point> map)
    {
        var r = new EvaluatedGeometry();
        foreach (var p in g.Paths)
        {
            var pg = new PathGeometry { FillRule = p.Geometry.FillRule };
            foreach (var f in p.Geometry.Figures)
            {
                var nf = new PathFigure { StartPoint = map(f.StartPoint), IsClosed = f.IsClosed, IsFilled = f.IsFilled };
                foreach (var s in f.Segments)
                    nf.Segments.Add(s switch
                    {
                        LineSegment l => new LineSegment(map(l.Point), true),
                        BezierSegment bz => new BezierSegment(map(bz.Point1), map(bz.Point2), map(bz.Point3), true),
                        _ => s.Clone(),
                    });
                pg.Figures.Add(nf);
            }
            pg.Freeze();
            r.Paths.Add(new GeometryPath(pg, p.Fill, p.Stroke));
        }
        var a = map(g.TextRect.TopLeft);
        var c = map(g.TextRect.BottomRight);
        r.TextRect = new Rect(a, c);
        foreach (var (def, pos) in g.Handles) r.Handles.Add((def, map(pos)));
        return r;
    }

    private static EvaluatedGeometry EvaluateCore(GeometryDef d, double w, double h, IReadOnlyDictionary<string, double> adj)
    {
        var v = Guides(d, w, h, adj);
        var r = new EvaluatedGeometry();
        foreach (var p in d.Paths) r.Paths.Add(new GeometryPath(BuildPath(p, v, w, h), p.Fill, p.Stroke));
        if (d.TextRect is { Length: 4 } tr)
        {
            double l = Arg(tr[0], v), t = Arg(tr[1], v), rr = Arg(tr[2], v), b = Arg(tr[3], v);
            r.TextRect = new Rect(new Point(Math.Min(l, rr), Math.Min(t, b)), new Point(Math.Max(l, rr), Math.Max(t, b)));
        }
        else r.TextRect = new Rect(0, 0, w, h);
        foreach (var hd in d.Handles) r.Handles.Add((hd, new Point(Arg(hd.PosX, v), Arg(hd.PosY, v))));
        return r;
    }

    private static PathGeometry BuildPath(PathDef p, Dictionary<string, double> v, double w, double h)
    {
        double sx = p.W > 0 ? w / p.W : 1, sy = p.H > 0 ? h / p.H : 1;
        Point S(double x, double y) => new(x * sx, y * sy);
        // Nonzero, as DrawingML fills: holes (frame, donut, "No" symbol) are drawn in the opposite direction.
        var pg = new PathGeometry { FillRule = FillRule.Nonzero };
        PathFigure fig = null;
        Point cur = default; // path coordinates
        bool filled = p.Fill != "none";
        void Ensure()
        {
            if (fig != null) return;
            fig = new PathFigure { StartPoint = S(cur.X, cur.Y), IsFilled = filled };
            pg.Figures.Add(fig);
        }
        foreach (var c in p.Cmds)
        {
            double A(int i) => Arg(c.Args[i], v);
            switch (c.Op)
            {
                case 'M':
                    cur = new Point(A(0), A(1));
                    fig = new PathFigure { StartPoint = S(cur.X, cur.Y), IsFilled = filled };
                    pg.Figures.Add(fig);
                    break;
                case 'L':
                    Ensure();
                    cur = new Point(A(0), A(1));
                    fig.Segments.Add(new LineSegment(S(cur.X, cur.Y), true));
                    break;
                case 'Q':
                {
                    Ensure();
                    var c1 = new Point(A(0), A(1));
                    var e = new Point(A(2), A(3));
                    var q1 = cur + 2.0 / 3.0 * (c1 - cur);
                    var q2 = e + 2.0 / 3.0 * (c1 - e);
                    fig.Segments.Add(new BezierSegment(S(q1.X, q1.Y), S(q2.X, q2.Y), S(e.X, e.Y), true));
                    cur = e;
                    break;
                }
                case 'C':
                    Ensure();
                    fig.Segments.Add(new BezierSegment(S(A(0), A(1)), S(A(2), A(3)), S(A(4), A(5)), true));
                    cur = new Point(A(4), A(5));
                    break;
                case 'A':
                    Ensure();
                    cur = Arc(fig, cur, A(0), A(1), A(2), A(3), S);
                    break;
                case 'Z':
                    if (fig != null)
                    {
                        fig.IsClosed = true;
                        cur = new Point(fig.StartPoint.X / sx, fig.StartPoint.Y / sy);
                    }
                    fig = null;
                    break;
            }
        }
        pg.Freeze();
        return pg;
    }

    /// <summary>arcTo: from the current point (on the ellipse at visual angle stAng), sweep swAng. Cubic Béziers.</summary>
    private static Point Arc(PathFigure fig, Point cur, double wR, double hR, double stAng, double swAng, Func<double, double, Point> S)
    {
        if (wR <= 0 || hR <= 0 || swAng == 0) return cur;
        double st = stAng * ToRad, sw = swAng * ToRad;
        double Param(double a) => Math.Atan2(wR * Math.Sin(a), hR * Math.Cos(a));
        double t1 = Param(st);
        var center = new Point(cur.X - wR * Math.Cos(t1), cur.Y - hR * Math.Sin(t1));
        double dt;
        if (Math.Abs(sw) >= 2 * Math.PI - 1e-9) dt = sw;
        else
        {
            dt = Param(st + sw) - t1;
            while (sw > 0 && dt < 0) dt += 2 * Math.PI;
            while (sw < 0 && dt > 0) dt -= 2 * Math.PI;
            // Turns beyond one (rare) keep the visual sweep.
            if (Math.Abs(sw) > 2 * Math.PI) dt += Math.Sign(sw) * 2 * Math.PI * Math.Floor(Math.Abs(sw) / (2 * Math.PI));
        }
        int n = Math.Max(1, (int)Math.Ceiling(Math.Abs(dt) / (Math.PI / 2) - 1e-9));
        double step = dt / n, k = 4.0 / 3.0 * Math.Tan(step / 4);
        double a0 = t1;
        Point P(double a) => new(center.X + wR * Math.Cos(a), center.Y + hR * Math.Sin(a));
        Point D(double a) => new(-wR * Math.Sin(a), hR * Math.Cos(a));
        for (int i = 0; i < n; i++)
        {
            double a1 = a0 + step;
            Point p0 = P(a0), p3 = P(a1), d0 = D(a0), d1 = D(a1);
            var c1 = new Point(p0.X + k * d0.X, p0.Y + k * d0.Y);
            var c2 = new Point(p3.X - k * d1.X, p3.Y - k * d1.Y);
            fig.Segments.Add(new BezierSegment(S(c1.X, c1.Y), S(c2.X, c2.Y), S(p3.X, p3.Y), true));
            a0 = a1;
        }
        return P(t1 + dt);
    }

    #endregion

    #region Handles

    /// <summary>Range of an adjust value for a handle axis (evaluated with the current values); huge ranges are bounded.</summary>
    private static (double Min, double Max) Range(string min, string max, Dictionary<string, double> v)
    {
        double lo = min == null ? -100000 : Arg(min, v), hi = max == null ? 100000 : Arg(max, v);
        if (lo > hi) (lo, hi) = (hi, lo);
        lo = Math.Max(lo, -600000);
        hi = Math.Min(hi, 600000);
        return (lo, hi);
    }

    /// <summary>
    /// New adjust values after dragging handle <paramref name="index"/> to <paramref name="target"/> (shape coordinates).
    /// Each adjust value the handle drives is searched over its range (coarse samples, then golden-section refinement).
    /// </summary>
    public static Dictionary<string, double> SolveHandle(string preset, double w, double h, IReadOnlyDictionary<string, double> adj, int index, Point target)
    {
        var d = Get(preset);
        return d == null ? new Dictionary<string, double>(adj ?? new Dictionary<string, double>()) : SolveHandle(d, w, h, adj, index, target);
    }

    public static Dictionary<string, double> SolveHandle(GeometryDef d, double w, double h, IReadOnlyDictionary<string, double> adj, int index, Point target)
    {
        var values = new Dictionary<string, double>(StringComparer.Ordinal);
        var geo = d;
        double bw = w, bh = h;
        if (d.Base != null && Get(d.Base) is GeometryDef b)
        {
            geo = b;
            bool swap = d.Transforms.Count(x => x == "transpose") % 2 == 1;
            if (swap) (bw, bh) = (h, w);
            target = InverseMapper(d.Transforms, w, h)(target);
        }
        foreach (var (n, val) in d.Defaults(Get)) values[n] = adj != null && adj.TryGetValue(n, out var a) ? a : val;
        if (index < 0 || index >= geo.Handles.Count) return values;
        var hd = geo.Handles[index];
        Point Pos(Dictionary<string, double> vals)
        {
            var g = Guides(geo, bw, bh, vals);
            return new Point(Arg(hd.PosX, g), Arg(hd.PosY, g));
        }
        double Cost(Point p)
        {
            if (!hd.Polar) return 0;
            return (p - target).LengthSquared;
        }
        for (int pass = 0; pass < (hd.Polar ? 3 : 2); pass++)
        {
            foreach (var axis in new[] { 0, 1 })
            {
                var name = axis == 0 ? hd.RefX : hd.RefY;
                if (name == null || !values.ContainsKey(name)) continue;
                var g0 = Guides(geo, bw, bh, values);
                var (lo, hi) = axis == 0 ? Range(hd.MinX, hd.MaxX, g0) : Range(hd.MinY, hd.MaxY, g0);
                double F(double x)
                {
                    values[name] = x;
                    var p = Pos(values);
                    if (hd.Polar) return Cost(p);
                    return axis == 0 ? Math.Abs(p.X - target.X) : Math.Abs(p.Y - target.Y);
                }
                const int samples = 80;
                double best = lo, bestCost = double.MaxValue;
                for (int i = 0; i <= samples; i++)
                {
                    var x = lo + (hi - lo) * i / samples;
                    var c = F(x);
                    if (c < bestCost) { bestCost = c; best = x; }
                }
                double step = (hi - lo) / samples, a = Math.Max(lo, best - step), bnd = Math.Min(hi, best + step);
                const double phi = 0.6180339887;
                for (int i = 0; i < 40 && bnd - a > 1e-3; i++)
                {
                    double x1 = bnd - phi * (bnd - a), x2 = a + phi * (bnd - a);
                    if (F(x1) <= F(x2)) bnd = x2; else a = x1;
                }
                var refined = (a + bnd) / 2;
                values[name] = F(refined) <= bestCost ? Math.Round(refined) : Math.Round(best);
            }
        }
        return values;
    }

    #endregion
}
