using System;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace ClaudeBridge;

/// <summary>create_line, create_polyline, create_circle, create_arc, create_text, create_mtext, create_hatch, create_dimension.</summary>
internal static partial class Tools
{
    static void RegisterCreate()
    {
        Add("create_line", Mode.Write, CreateLine);
        Add("create_polyline", Mode.Write, CreatePolyline);
        Add("create_circle", Mode.Write, CreateCircle);
        Add("create_arc", Mode.Write, CreateArc);
        Add("create_text", Mode.Write, CreateText);
        Add("create_mtext", Mode.Write, CreateMText);
        Add("create_hatch", Mode.Write, CreateHatch);
        Add("create_dimension", Mode.Write, CreateDimension);
    }

    static JsonNode CreateLine(Ctx c)
    {
        var line = new Line(c.P.Pt("start"), c.P.Pt("end"));
        line.SetDatabaseDefaults(c.Db);
        return Info.Full(Acad.Append(c, line), c);
    }

    static JsonNode CreatePolyline(Ctx c)
    {
        var pts = c.P.Points("points");
        if (pts.Count < 2) throw new BridgeException("A polyline needs at least 2 points.");
        var bulges = c.P.OptArr("bulges")?.Select((n, i) => n is null ? 0.0 : J.ToDouble(n, $"bulges[{i}]")).ToList() ?? [];
        if (bulges.Count > pts.Count) throw new BridgeException("'bulges' has more entries than 'points'.");
        var closed = c.P.Bool("closed");
        var kind = (c.P.OptStr("kind") ?? "auto").ToLowerInvariant();
        var flat = pts.All(pt => Math.Abs(pt.Z - pts[0].Z) < 1e-9);
        var is3d = kind switch
        {
            "2d" => !flat ? throw new BridgeException("kind='2d' needs all points at the same Z (it becomes the elevation).") : false,
            "3d" => true,
            "auto" => !flat,
            _ => throw new BridgeException("kind must be 'auto', '2d' or '3d'."),
        };

        if (is3d)
        {
            if (bulges.Any(b => b != 0)) throw new BridgeException("3D polylines cannot have bulges (arcs). Use kind='2d' with points at one Z.");
            var p3 = new Polyline3d(Poly3dType.SimplePoly, new Point3dCollection(pts.ToArray()), closed);
            p3.SetDatabaseDefaults(c.Db);
            return Info.Full(Acad.Append(c, p3), c);
        }

        var pl = new Polyline();
        var width = c.P.OptNum("width") ?? 0.0;
        for (int i = 0; i < pts.Count; i++)
            pl.AddVertexAt(i, new Point2d(pts[i].X, pts[i].Y), i < bulges.Count ? bulges[i] : 0.0, width, width);
        pl.Closed = closed;
        pl.Elevation = pts[0].Z;
        pl.SetDatabaseDefaults(c.Db);
        return Info.Full(Acad.Append(c, pl), c);
    }

    static JsonNode CreateCircle(Ctx c)
    {
        var radius = c.P.OptNum("radius") ?? (c.P.OptNum("diameter") is { } d ? d / 2 : throw new BridgeException("Give 'radius' or 'diameter'."));
        if (radius <= 0) throw new BridgeException("Radius must be positive.");
        var circle = new Circle(c.P.Pt("center"), Vector3d.ZAxis, radius);
        circle.SetDatabaseDefaults(c.Db);
        return Info.Full(Acad.Append(c, circle), c);
    }

    static JsonNode CreateArc(Ctx c)
    {
        Arc arc;
        if (c.P.Has("start") && c.P.Has("mid") && c.P.Has("end"))
        {
            Point3d s = c.P.Pt("start"), m = c.P.Pt("mid"), e = c.P.Pt("end");
            CircularArc3d ca;
            try { ca = new CircularArc3d(s, m, e); }
            catch { throw new BridgeException("start, mid and end must not be collinear."); }
            double a1 = Math.Atan2(s.Y - ca.Center.Y, s.X - ca.Center.X);
            double a2 = Math.Atan2(e.Y - ca.Center.Y, e.X - ca.Center.X);
            // AutoCAD arcs run counter-clockwise from start to end angle
            if (ca.Normal.Z < 0) (a1, a2) = (a2, a1);
            arc = new Arc(new Point3d(ca.Center.X, ca.Center.Y, s.Z), Vector3d.ZAxis, ca.Radius, a1, a2);
        }
        else
        {
            arc = new Arc(c.P.Pt("center"), Vector3d.ZAxis, c.P.Num("radius"),
                J.ToRad(c.P.Num("start_angle")), J.ToRad(c.P.Num("end_angle")));
        }
        arc.SetDatabaseDefaults(c.Db);
        return Info.Full(Acad.Append(c, arc), c);
    }

    static ObjectId TextStyleId(Ctx c, string? name)
    {
        if (name is null) return c.Db.Textstyle;
        var table = (TextStyleTable)c.Tr.GetObject(c.Db.TextStyleTableId, OpenMode.ForRead);
        if (!table.Has(name)) throw new BridgeException($"Text style '{name}' does not exist.");
        return table[name];
    }

    static T ParseEnum<T>(string? value, T fallback, string what) where T : struct, Enum
    {
        if (value is null) return fallback;
        var v = value.Replace("_", "").Replace(" ", "");
        if (Enum.TryParse<T>(v, true, out var r)) return r;
        throw new BridgeException($"Unknown {what} '{value}'. Valid: {string.Join(", ", Enum.GetNames<T>())}.");
    }

    static JsonNode CreateText(Ctx c)
    {
        var pos = c.P.Pt("position");
        var t = new DBText();
        t.SetDatabaseDefaults(c.Db);
        t.TextString = c.P.Str("text");
        t.TextStyleId = TextStyleId(c, c.P.OptStr("style"));
        t.Height = c.P.OptNum("height") ?? c.Db.Textsize;
        t.Rotation = J.ToRad(c.P.OptNum("rotation") ?? 0);
        t.Position = pos;
        var justify = (c.P.OptStr("justify") ?? "BaseLeft").ToLowerInvariant() switch
        {
            "left" => AttachmentPoint.BaseLeft,
            "center" => AttachmentPoint.BaseCenter,
            "right" => AttachmentPoint.BaseRight,
            "middle" => AttachmentPoint.MiddleCenter,
            var j => ParseEnum(j, AttachmentPoint.BaseLeft, "justify"),
        };
        if (justify is AttachmentPoint.BaseAlign or AttachmentPoint.BaseFit)
            throw new BridgeException("Aligned/Fit justification is not supported; use another justify value.");
        Acad.Append(c, t);
        if (justify != AttachmentPoint.BaseLeft)
        {
            t.Justify = justify;
            t.AlignmentPoint = pos;
            t.AdjustAlignment(c.Db);
        }
        return Info.Full(t, c);
    }

    static JsonNode CreateMText(Ctx c)
    {
        var m = new MText();
        m.SetDatabaseDefaults(c.Db);
        m.Location = c.P.Pt("location");
        m.Contents = c.P.Str("contents");
        m.TextStyleId = TextStyleId(c, c.P.OptStr("style"));
        m.TextHeight = c.P.OptNum("height") ?? c.Db.Textsize;
        m.Width = c.P.OptNum("width") ?? 0;
        m.Rotation = J.ToRad(c.P.OptNum("rotation") ?? 0);
        m.Attachment = ParseEnum(c.P.OptStr("attachment"), AttachmentPoint.TopLeft, "attachment");
        return Info.Full(Acad.Append(c, m), c);
    }

    static JsonNode CreateHatch(Ctx c)
    {
        var handles = c.P.Strings("boundary_handles");
        var points = c.P.Has("boundary_points") ? c.P.Points("boundary_points") : null;
        if (handles.Count == 0 && points is null)
            throw new BridgeException("Give 'boundary_handles' (closed entities) or 'boundary_points' (a polygon).");
        var boundaryIds = handles.Select(h => Acad.IdFromHandle(c.Db, h)).ToList();

        var hatch = new Hatch();
        hatch.SetDatabaseDefaults(c.Db);
        Acad.Append(c, hatch);
        var pattern = (c.P.OptStr("pattern") ?? "SOLID").ToUpperInvariant();
        try { hatch.SetHatchPattern(HatchPatternType.PreDefined, pattern); }
        catch (Autodesk.AutoCAD.Runtime.Exception) { throw new BridgeException($"Unknown hatch pattern '{pattern}' (try SOLID, ANSI31, ANSI37, AR-CONC, NET, DOTS...)."); }
        if (pattern != "SOLID")
        {
            // scale/angle need a pattern first, and only take effect when the pattern is set again
            hatch.PatternScale = c.P.OptNum("scale") ?? 1.0;
            hatch.PatternAngle = J.ToRad(c.P.OptNum("angle") ?? 0);
            hatch.SetHatchPattern(HatchPatternType.PreDefined, pattern);
        }
        hatch.Associative = boundaryIds.Count > 0 && c.P.Bool("associative", true);

        foreach (var id in boundaryIds)
            hatch.AppendLoop(HatchLoopTypes.External, new ObjectIdCollection { id });
        if (points is not null)
        {
            if (points.Count < 3) throw new BridgeException("'boundary_points' needs at least 3 points.");
            var loop = new Point2dCollection(points.Select(pt => new Point2d(pt.X, pt.Y)).ToArray());
            if (!loop[0].IsEqualTo(loop[^1])) loop.Add(loop[0]);
            hatch.AppendLoop(HatchLoopTypes.Polyline | HatchLoopTypes.External, loop, new DoubleCollection(new double[loop.Count]));
        }
        try { hatch.EvaluateHatch(true); }
        catch (Autodesk.AutoCAD.Runtime.Exception ex)
        {
            throw new BridgeException($"Could not build the hatch ({ex.ErrorStatus}). Boundaries must be closed (closed polylines, circles, ellipses, splines, regions).");
        }
        return Info.Full(hatch, c);
    }

    static JsonNode CreateDimension(Ctx c)
    {
        var p1 = c.P.Pt("p1");
        var p2 = c.P.Pt("p2");
        var dimLine = c.P.Pt("dim_line_point");
        var text = c.P.OptStr("text_override") ?? "";
        var styleId = c.Db.Dimstyle;
        if (c.P.OptStr("style") is { } styleName)
        {
            var table = (DimStyleTable)c.Tr.GetObject(c.Db.DimStyleTableId, OpenMode.ForRead);
            if (!table.Has(styleName)) throw new BridgeException($"Dimension style '{styleName}' does not exist.");
            styleId = table[styleName];
        }
        Dimension dim = (c.P.OptStr("kind") ?? "aligned").ToLowerInvariant() switch
        {
            "aligned" => new AlignedDimension(p1, p2, dimLine, text, styleId),
            "linear" or "rotated" => new RotatedDimension(J.ToRad(c.P.OptNum("rotation") ?? 0), p1, p2, dimLine, text, styleId),
            var k => throw new BridgeException($"Unknown dimension kind '{k}'. Use 'aligned' or 'linear'."),
        };
        dim.SetDatabaseDefaults(c.Db);
        dim.DimensionStyle = styleId;
        Acad.Append(c, dim);
        dim.RecomputeDimensionBlock(true);
        return Info.Full(dim, c);
    }
}
