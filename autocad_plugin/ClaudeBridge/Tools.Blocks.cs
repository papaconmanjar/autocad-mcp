using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace ClaudeBridge;

/// <summary>insert_block, list_blocks, get_block_attributes.</summary>
internal static partial class Tools
{
    static void RegisterBlocks()
    {
        Add("insert_block", Mode.Write, InsertBlock);
        Add("list_blocks", Mode.Read, ListBlocks);
        Add("get_block_attributes", Mode.Read, GetBlockAttributes);
    }

    static ObjectId BlockId(Ctx c, string name, string? sourceFile)
    {
        var bt = (BlockTable)c.Tr.GetObject(c.Db.BlockTableId, OpenMode.ForRead);
        if (bt.Has(name)) return bt[name];
        if (sourceFile is null)
            throw new BridgeException($"Block '{name}' is not defined in this drawing. Use list_blocks, or pass source_file (a .dwg) to import it.");
        if (!File.Exists(sourceFile)) throw new BridgeException($"source_file not found: {sourceFile}");
        using var src = new Database(false, true);
        src.ReadDwgFile(sourceFile, FileOpenMode.OpenForReadAndAllShare, true, "");
        return c.Db.Insert(name, src, true);
    }

    static JsonNode InsertBlock(Ctx c)
    {
        var name = c.P.Str("name");
        var btrId = BlockId(c, name, c.P.OptStr("source_file"));
        var btr = (BlockTableRecord)c.Tr.GetObject(btrId, OpenMode.ForRead);
        var defs = new List<AttributeDefinition>();
        if (btr.HasAttributeDefinitions)
            foreach (ObjectId id in btr)
                if (c.Tr.GetObject(id, OpenMode.ForRead) is AttributeDefinition ad && !ad.Constant)
                    defs.Add(ad);

        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (c.P.OptObj("attributes") is { } attrs)
            foreach (var (tag, v) in attrs)
                values[tag] = v is JsonValue jv && jv.TryGetValue(out string? s) ? s : v?.ToJsonString() ?? "";
        var unknown = values.Keys.Where(k => !defs.Any(d => d.Tag.Equals(k, StringComparison.OrdinalIgnoreCase))).ToList();
        if (unknown.Count > 0)
            throw new BridgeException($"Block '{name}' has no attribute(s) {string.Join(", ", unknown)}. Its attributes: {string.Join(", ", defs.Select(d => d.Tag))}.");

        var scale = c.P["scale"] switch
        {
            null => new Scale3d(1),
            JsonArray a => new Scale3d(J.ToDouble(a[0]!, "scale"), J.ToDouble(a[1]!, "scale"), a.Count > 2 ? J.ToDouble(a[2]!, "scale") : 1.0),
            var n => new Scale3d(J.ToDouble(n, "scale")),
        };
        var br = new BlockReference(c.P.Pt("position"), btrId)
        {
            ScaleFactors = scale,
            Rotation = J.ToRad(c.P.OptNum("rotation") ?? 0),
        };
        br.SetDatabaseDefaults(c.Db);
        Acad.Append(c, br);

        foreach (var ad in defs)
        {
            var ar = new AttributeReference();
            ar.SetAttributeFromBlock(ad, br.BlockTransform);
            if (values.TryGetValue(ad.Tag, out var value)) ar.TextString = value;
            br.AttributeCollection.AppendAttribute(ar);
            c.Tr.AddNewlyCreatedDBObject(ar, true);
            if (ad.IsMTextAttributeDefinition) ar.UpdateMTextAttribute();
            else if (ad.Justify != AttachmentPoint.BaseLeft) ar.AdjustAlignment(c.Db);
        }
        return Info.Full(br, c);
    }

    static JsonNode ListBlocks(Ctx c)
    {
        var includeAnonymous = c.P.Bool("include_anonymous");
        var bt = (BlockTable)c.Tr.GetObject(c.Db.BlockTableId, OpenMode.ForRead);
        var list = new JsonArray();
        foreach (ObjectId id in bt)
        {
            var btr = (BlockTableRecord)c.Tr.GetObject(id, OpenMode.ForRead);
            if (btr.IsLayout || (btr.IsAnonymous && !includeAnonymous)) continue;
            var attrs = new JsonArray();
            if (btr.HasAttributeDefinitions)
                foreach (ObjectId eid in btr)
                    if (c.Tr.GetObject(eid, OpenMode.ForRead) is AttributeDefinition ad)
                        attrs.Add(new JsonObject { ["tag"] = ad.Tag, ["prompt"] = ad.Prompt, ["default"] = ad.TextString, ["constant"] = ad.Constant });
            int refs = btr.GetBlockReferenceIds(true, false).Count;
            if (btr.IsDynamicBlock)
                foreach (ObjectId anon in btr.GetAnonymousBlockIds())
                    refs += ((BlockTableRecord)c.Tr.GetObject(anon, OpenMode.ForRead)).GetBlockReferenceIds(true, false).Count;
            var o = new JsonObject
            {
                ["name"] = btr.Name,
                ["handle"] = btr.Handle.ToString(),
                ["origin"] = J.Arr(btr.Origin),
                ["reference_count"] = refs,
                ["is_dynamic"] = btr.IsDynamicBlock,
                ["is_xref"] = btr.IsFromExternalReference,
                ["attributes"] = attrs,
            };
            if (btr.IsFromExternalReference) o["xref_path"] = btr.PathName;
            if (!string.IsNullOrEmpty(btr.Comments)) o["description"] = btr.Comments;
            list.Add(o);
        }
        return new JsonObject { ["count"] = list.Count, ["blocks"] = list };
    }

    static JsonNode GetBlockAttributes(Ctx c)
    {
        var list = new JsonArray();
        foreach (var h in Handles(c))
        {
            if (Acad.Entity(c, h, OpenMode.ForRead) is not BlockReference br)
                throw new BridgeException($"Entity {h} is not a block reference.");
            list.Add(new JsonObject
            {
                ["handle"] = br.Handle.ToString(),
                ["name"] = Info.EffectiveName(br, c),
                ["attributes"] = Info.Attributes(br, c),
            });
        }
        return list;
    }

    /// <summary>Sets attribute values on a block reference (used by modify_entities).</summary>
    static void SetAttributes(Ctx c, BlockReference br, JsonObject values)
    {
        var refs = new Dictionary<string, AttributeReference>(StringComparer.OrdinalIgnoreCase);
        foreach (ObjectId id in br.AttributeCollection)
            if (c.Tr.GetObject(id, OpenMode.ForRead) is AttributeReference ar) refs.TryAdd(ar.Tag, ar);
        foreach (var (tag, v) in values)
        {
            if (!refs.TryGetValue(tag, out var ar))
                throw new BridgeException($"Block reference {br.Handle} has no attribute '{tag}'. Its attributes: {string.Join(", ", refs.Keys)}.");
            ar.UpgradeOpen();
            var text = v is JsonValue jv && jv.TryGetValue(out string? s) ? s : v?.ToJsonString() ?? "";
            if (ar.IsMTextAttribute)
            {
                var mt = ar.MTextAttribute;
                mt.Contents = text;
                ar.MTextAttribute = mt;
                ar.UpdateMTextAttribute();
            }
            else
            {
                ar.TextString = text;
            }
        }
    }
}
