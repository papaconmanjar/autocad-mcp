using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace ClaudeBridge;

/// <summary>modify_entities, delete_entities.</summary>
internal static partial class Tools
{
    static void RegisterModify()
    {
        Add("modify_entities", Mode.Write, ModifyEntities);
        Add("delete_entities", Mode.Write, DeleteEntities);
    }

    static JsonNode ModifyEntities(Ctx c)
    {
        var handles = Handles(c);
        var operation = (c.P.OptStr("operation") ?? "none").ToLowerInvariant();
        var entities = handles.Select(h => Acad.Entity(c, h, OpenMode.ForWrite)).ToList();

        Matrix3d? xform = operation switch
        {
            "none" => null,
            "move" or "copy" => Matrix3d.Displacement(c.P.Vec("vector")),
            "rotate" => Matrix3d.Rotation(J.ToRad(c.P.Num("angle")), Vector3d.ZAxis, c.P.Pt("base_point")),
            "scale" => c.P.Num("factor") is var f && f > 0
                ? Matrix3d.Scaling(f, c.P.Pt("base_point"))
                : throw new BridgeException("'factor' must be positive."),
            "mirror" => Matrix3d.Mirroring(MirrorPlane(c)),
            _ => throw new BridgeException($"Unknown operation '{operation}'. Use none, move, copy, rotate, scale or mirror."),
        };

        var targets = entities;
        var copies = operation == "copy" || (operation == "mirror" && !c.P.Bool("erase_source"));
        if (copies) targets = Clone(c, entities);
        if (xform is { } m)
            foreach (var e in targets) e.TransformBy(m);

        var attrs = c.P.OptObj("attributes");
        foreach (var e in targets)
        {
            Acad.ApplyProperties(c, e, c.P);
            if (attrs is not null)
            {
                if (e is not BlockReference br) throw new BridgeException($"'attributes' given but {e.Handle} is not a block reference.");
                SetAttributes(c, br, attrs);
            }
        }
        return new JsonObject
        {
            ["operation"] = operation,
            ["source_handles"] = new JsonArray(entities.Select(e => (JsonNode?)e.Handle.ToString()).ToArray()),
            ["handles"] = new JsonArray(targets.Select(e => (JsonNode?)e.Handle.ToString()).ToArray()),
            ["entities"] = new JsonArray(targets.Select(e => (JsonNode?)Info.Full(e, c)).ToArray()),
        };
    }

    /// <summary>Mirror about the vertical plane through mirror_line [[x1, y1], [x2, y2]] (like the MIRROR command).</summary>
    static Plane MirrorPlane(Ctx c)
    {
        var line = c.P.OptArr("mirror_line");
        if (line is null || line.Count != 2) throw new BridgeException("'mirror_line' must be [[x1, y1], [x2, y2]].");
        var a = J.Pt(line[0], "mirror_line[0]");
        var b = J.Pt(line[1], "mirror_line[1]");
        var dir = b - a;
        if (dir.Length < 1e-12) throw new BridgeException("mirror_line points must differ.");
        return new Plane(a, dir.CrossProduct(Vector3d.ZAxis).GetNormal());
    }

    /// <summary>Deep-clones entities into their own space (keeps attributes, xdata, etc.) and opens the copies for write.</summary>
    static List<Entity> Clone(Ctx c, List<Entity> sources)
    {
        var result = new List<Entity>();
        foreach (var group in sources.GroupBy(e => e.OwnerId))
        {
            var ids = new ObjectIdCollection(group.Select(e => e.ObjectId).ToArray());
            var mapping = new IdMapping();
            c.Db.DeepCloneObjects(ids, group.Key, mapping, false);
            foreach (var e in group)
                if (mapping[e.ObjectId] is { IsCloned: true } pair)
                    result.Add((Entity)c.Tr.GetObject(pair.Value, OpenMode.ForWrite));
        }
        return result;
    }

    static JsonNode DeleteEntities(Ctx c)
    {
        var handles = Handles(c);
        var entities = handles.Select(h => Acad.Entity(c, h, OpenMode.ForWrite)).ToList();
        foreach (var e in entities) e.Erase();
        return new JsonObject
        {
            ["deleted"] = entities.Count,
            ["handles"] = new JsonArray(entities.Select(e => (JsonNode?)e.Handle.ToString()).ToArray()),
        };
    }
}
