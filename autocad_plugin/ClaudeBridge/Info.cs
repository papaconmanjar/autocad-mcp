using System;
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace ClaudeBridge;

/// <summary>Describes entities as JSON: common properties plus the key geometry of each type.</summary>
internal static class Info
{
    public static JsonObject Summary(Entity e)
    {
        var o = new JsonObject
        {
            ["handle"] = e.Handle.ToString(),
            ["type"] = e.GetRXClass().DxfName,
            ["layer"] = e.Layer,
        };
        if (e.Bounds is { } b) o["bbox"] = new JsonArray(J.Arr(b.MinPoint), J.Arr(b.MaxPoint));
        return o;
    }

    public static JsonObject Full(Entity e, Ctx c)
    {
        var o = Summary(e);
        o["class"] = e.GetType().Name;
        o["color"] = Acad.ColorJson(e.Color);
        o["linetype"] = e.Linetype;
        o["lineweight"] = Acad.LineWeightJson(e.LineWeight);
        if (c.Tr.GetObject(e.OwnerId, OpenMode.ForRead) is BlockTableRecord owner)
            o["space"] = owner.IsLayout ? (owner.Name.Equals(BlockTableRecord.ModelSpace, StringComparison.OrdinalIgnoreCase) ? "model" : LayoutName(owner, c)) : owner.Name;

        switch (e)
        {
            case Line l:
                o["start"] = J.Arr(l.StartPoint);
                o["end"] = J.Arr(l.EndPoint);
                o["length"] = J.N(l.Length);
                o["angle"] = J.Deg(l.Angle);
                break;
            case Polyline pl:
                var pts = new JsonArray();
                var bulges = new JsonArray();
                for (int i = 0; i < pl.NumberOfVertices; i++)
                {
                    pts.Add(J.Arr(pl.GetPoint2dAt(i)));
                    bulges.Add(J.N(pl.GetBulgeAt(i)));
                }
                o["closed"] = pl.Closed;
                o["elevation"] = J.N(pl.Elevation);
                o["vertices"] = pts;
                o["bulges"] = bulges;
                o["length"] = J.N(pl.Length);
                if (pl.Closed) o["area"] = J.N(pl.Area);
                if (pl.ConstantWidth > 0) o["width"] = J.N(pl.ConstantWidth);
                break;
            case Polyline3d p3:
                o["closed"] = p3.Closed;
                o["vertices"] = Vertices(p3, c);
                o["length"] = J.N(p3.Length);
                break;
            case Polyline2d p2:
                o["closed"] = p2.Closed;
                o["vertices"] = Vertices(p2, c);
                o["length"] = J.N(p2.Length);
                break;
            case Circle ci:
                o["center"] = J.Arr(ci.Center);
                o["radius"] = J.N(ci.Radius);
                o["area"] = J.N(ci.Area);
                break;
            case Arc a:
                o["center"] = J.Arr(a.Center);
                o["radius"] = J.N(a.Radius);
                o["start_angle"] = J.Deg(a.StartAngle);
                o["end_angle"] = J.Deg(a.EndAngle);
                o["start"] = J.Arr(a.StartPoint);
                o["end"] = J.Arr(a.EndPoint);
                o["length"] = J.N(a.Length);
                break;
            case Ellipse el:
                o["center"] = J.Arr(el.Center);
                o["major_axis"] = J.Arr(el.MajorAxis);
                o["radius_ratio"] = J.N(el.RadiusRatio);
                break;
            case AttributeReference ar:
                o["tag"] = ar.Tag;
                o["text"] = ar.TextString;
                o["position"] = J.Arr(ar.Position);
                o["height"] = J.N(ar.Height);
                break;
            case DBText t:
                o["text"] = t.TextString;
                o["position"] = J.Arr(t.Position);
                if (t.Justify != AttachmentPoint.BaseLeft) o["alignment_point"] = J.Arr(t.AlignmentPoint);
                o["justify"] = t.Justify.ToString();
                o["height"] = J.N(t.Height);
                o["rotation"] = J.Deg(t.Rotation);
                o["style"] = t.TextStyleName;
                break;
            case MText m:
                o["contents"] = m.Contents;
                o["text"] = m.Text;
                o["location"] = J.Arr(m.Location);
                o["height"] = J.N(m.TextHeight);
                o["width"] = J.N(m.Width);
                o["rotation"] = J.Deg(m.Rotation);
                o["attachment"] = m.Attachment.ToString();
                o["style"] = m.TextStyleName;
                break;
            case Hatch h:
                o["pattern"] = h.PatternName;
                o["pattern_type"] = h.PatternType.ToString();
                o["scale"] = J.N(h.PatternScale);
                o["angle"] = J.Deg(h.PatternAngle);
                o["associative"] = h.Associative;
                o["loops"] = h.NumberOfLoops;
                try { o["area"] = J.N(h.Area); } catch { }
                break;
            case Dimension d:
                o["dimension_type"] = d.GetType().Name;
                o["measurement"] = J.N(d.Measurement);
                o["text_override"] = d.DimensionText;
                o["style"] = d.DimensionStyleName;
                if (d is AlignedDimension ad)
                {
                    o["xline1"] = J.Arr(ad.XLine1Point);
                    o["xline2"] = J.Arr(ad.XLine2Point);
                    o["dim_line_point"] = J.Arr(ad.DimLinePoint);
                }
                else if (d is RotatedDimension rd)
                {
                    o["xline1"] = J.Arr(rd.XLine1Point);
                    o["xline2"] = J.Arr(rd.XLine2Point);
                    o["dim_line_point"] = J.Arr(rd.DimLinePoint);
                    o["rotation"] = J.Deg(rd.Rotation);
                }
                break;
            case BlockReference br:
                o["name"] = EffectiveName(br, c);
                if (br.IsDynamicBlock) o["block_record_name"] = br.Name;
                o["position"] = J.Arr(br.Position);
                o["rotation"] = J.Deg(br.Rotation);
                o["scale"] = new JsonArray(J.N(br.ScaleFactors.X), J.N(br.ScaleFactors.Y), J.N(br.ScaleFactors.Z));
                o["is_dynamic"] = br.IsDynamicBlock;
                o["attributes"] = Attributes(br, c);
                break;
            case DBPoint pt:
                o["position"] = J.Arr(pt.Position);
                break;
            case Spline sp:
                o["degree"] = sp.Degree;
                o["closed"] = sp.Closed;
                o["control_points"] = sp.NumControlPoints;
                o["fit_points"] = sp.NumFitPoints;
                break;
            case Region r:
                try { o["area"] = J.N(r.Area); } catch { }
                break;
        }
        return o;
    }

    public static string EffectiveName(BlockReference br, Ctx c)
    {
        var id = br.IsDynamicBlock ? br.DynamicBlockTableRecord : br.BlockTableRecord;
        return ((BlockTableRecord)c.Tr.GetObject(id, OpenMode.ForRead)).Name;
    }

    public static JsonObject Attributes(BlockReference br, Ctx c)
    {
        var attrs = new JsonObject();
        foreach (ObjectId id in br.AttributeCollection)
        {
            if (c.Tr.GetObject(id, OpenMode.ForRead) is AttributeReference ar && !attrs.ContainsKey(ar.Tag))
                attrs[ar.Tag] = ar.IsMTextAttribute ? ar.MTextAttribute.Contents : ar.TextString;
        }
        return attrs;
    }

    static JsonArray Vertices(Curve poly, Ctx c)
    {
        var a = new JsonArray();
        foreach (ObjectId id in (System.Collections.IEnumerable)poly)
        {
            var v = c.Tr.GetObject(id, OpenMode.ForRead);
            if (v is PolylineVertex3d v3 && v3.VertexType != Vertex3dType.ControlVertex) a.Add(J.Arr(v3.Position));
            else if (v is Vertex2d v2 && v2.VertexType != Vertex2dType.SplineControlVertex) a.Add(J.Arr(v2.Position));
        }
        return a;
    }

    static string LayoutName(BlockTableRecord btr, Ctx c) =>
        btr.LayoutId.IsNull ? btr.Name : ((Layout)c.Tr.GetObject(btr.LayoutId, OpenMode.ForRead)).LayoutName;
}
