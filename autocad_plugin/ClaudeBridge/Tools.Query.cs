using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace ClaudeBridge;

/// <summary>query_entities, get_entity_info.</summary>
internal static partial class Tools
{
    const int MaxPage = 1000;

    static void RegisterQuery()
    {
        Add("query_entities", Mode.Read, QueryEntities);
        Add("get_entity_info", Mode.Read, GetEntityInfo);
    }

    /// <summary>AutoCAD-style wildcard (* and ?, comma-separated alternatives), case-insensitive.</summary>
    static Regex Wildcard(IEnumerable<string> patterns) =>
        new("^(" + string.Join("|", patterns.SelectMany(p => p.Split(','))
                .Select(p => Regex.Escape(p.Trim()).Replace(@"\*", ".*").Replace(@"\?", "."))) + ")$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    static IEnumerable<ObjectId> SpacesToSearch(Ctx c, string? space)
    {
        if (space is not null && space.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            var layouts = (DBDictionary)c.Tr.GetObject(c.Db.LayoutDictionaryId, OpenMode.ForRead);
            foreach (DBDictionaryEntry entry in layouts)
                yield return ((Layout)c.Tr.GetObject(entry.Value, OpenMode.ForRead)).BlockTableRecordId;
        }
        else
        {
            yield return Acad.SpaceId(c, space);
        }
    }

    static JsonNode QueryEntities(Ctx c)
    {
        var p = c.P;
        var types = p.Strings("type");
        var typeMatch = types.Count > 0 ? Wildcard(types) : null;
        var layers = p.Strings("layer");
        var layerMatch = layers.Count > 0 ? Wildcard(layers) : null;
        var blocks = p.Strings("block_name");
        var blockMatch = blocks.Count > 0 ? Wildcard(blocks) : null;
        Extents3d? box = null;
        if (p.OptArr("bbox") is { } bb)
        {
            if (bb.Count != 2) throw new BridgeException("'bbox' must be [[xmin, ymin], [xmax, ymax]].");
            var a = J.Pt(bb[0], "bbox[0]");
            var b = J.Pt(bb[1], "bbox[1]");
            box = new Extents3d(new Point3d(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), 0), new Point3d(Math.Max(a.X, b.X), Math.Max(a.Y, b.Y), 0));
        }
        var inside = (p.OptStr("bbox_mode") ?? "intersects").Equals("inside", StringComparison.OrdinalIgnoreCase);
        var offset = Math.Max(0, p.OptInt("offset") ?? 0);
        var limit = Math.Clamp(p.OptInt("limit") ?? 100, 1, MaxPage);
        var full = !(p.OptStr("detail") ?? "full").Equals("summary", StringComparison.OrdinalIgnoreCase);

        int matched = 0;
        var items = new JsonArray();
        foreach (var spaceId in SpacesToSearch(c, p.OptStr("space")))
        {
            var btr = (BlockTableRecord)c.Tr.GetObject(spaceId, OpenMode.ForRead);
            foreach (ObjectId id in btr)
            {
                var cls = id.ObjectClass;
                // type filter without opening the object: DXF name (LWPOLYLINE) or class name (Polyline / AcDbPolyline)
                if (typeMatch is not null && !typeMatch.IsMatch(cls.DxfName) && !typeMatch.IsMatch(cls.Name)
                    && !typeMatch.IsMatch(cls.Name.StartsWith("AcDb") ? cls.Name[4..] : cls.Name))
                    continue;
                if (c.Tr.GetObject(id, OpenMode.ForRead) is not Entity e) continue;
                if (layerMatch is not null && !layerMatch.IsMatch(e.Layer)) continue;
                if (blockMatch is not null && (e is not BlockReference br || !blockMatch.IsMatch(Info.EffectiveName(br, c)))) continue;
                if (box is { } bx)
                {
                    if (e.Bounds is not { } eb) continue;
                    var hit = inside
                        ? eb.MinPoint.X >= bx.MinPoint.X && eb.MinPoint.Y >= bx.MinPoint.Y && eb.MaxPoint.X <= bx.MaxPoint.X && eb.MaxPoint.Y <= bx.MaxPoint.Y
                        : eb.MaxPoint.X >= bx.MinPoint.X && eb.MinPoint.X <= bx.MaxPoint.X && eb.MaxPoint.Y >= bx.MinPoint.Y && eb.MinPoint.Y <= bx.MaxPoint.Y;
                    if (!hit) continue;
                }
                if (matched >= offset && items.Count < limit)
                    items.Add(full ? Info.Full(e, c) : Info.Summary(e));
                matched++;
            }
        }
        var next = offset + items.Count;
        return new JsonObject
        {
            ["total"] = matched,
            ["offset"] = offset,
            ["returned"] = items.Count,
            ["next_offset"] = next < matched ? next : null,
            ["entities"] = items,
        };
    }

    static JsonNode GetEntityInfo(Ctx c)
    {
        var list = new JsonArray();
        foreach (var h in Handles(c))
            list.Add(Info.Full(Acad.Entity(c, h, OpenMode.ForRead), c));
        return list;
    }
}
