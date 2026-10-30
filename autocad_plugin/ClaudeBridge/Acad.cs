using System;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.Colors;
using Autodesk.AutoCAD.DatabaseServices;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Application;

namespace ClaudeBridge;

/// <summary>Helpers around the AutoCAD database: handles, spaces, layers and common entity properties.</summary>
internal static class Acad
{
    public static ObjectId IdFromHandle(Database db, string handle)
    {
        var h = handle.Trim();
        if (h.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) h = h[2..];
        if (!long.TryParse(h, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value))
            throw new BridgeException($"'{handle}' is not a valid handle (hex string such as \"2A3F\").");
        if (!db.TryGetObjectId(new Handle(value), out var id) || id.IsNull || id.IsErased)
            throw new BridgeException($"No object with handle {h} in this drawing (or it was erased).");
        return id;
    }

    public static Entity Entity(Ctx c, string handle, OpenMode mode)
    {
        var obj = c.Tr.GetObject(IdFromHandle(c.Db, handle), OpenMode.ForRead);
        if (obj is not Entity e)
            throw new BridgeException($"Handle {handle} is a {obj.GetType().Name}, not a drawing entity.");
        if (mode == OpenMode.ForWrite)
        {
            var layer = (LayerTableRecord)c.Tr.GetObject(e.LayerId, OpenMode.ForRead);
            if (layer.IsLocked)
                throw new BridgeException($"Entity {handle} is on locked layer '{layer.Name}'. Unlock the layer first.");
            e.UpgradeOpen();
        }
        return e;
    }

    /// <summary>"model" (default), "current", or a layout name such as "Layout1".</summary>
    public static ObjectId SpaceId(Ctx c, string? space)
    {
        if (string.IsNullOrEmpty(space) || space.Equals("model", StringComparison.OrdinalIgnoreCase))
            return SymbolUtilityServices.GetBlockModelSpaceId(c.Db);
        if (space.Equals("current", StringComparison.OrdinalIgnoreCase))
            return c.Db.CurrentSpaceId;
        var layouts = (DBDictionary)c.Tr.GetObject(c.Db.LayoutDictionaryId, OpenMode.ForRead);
        foreach (var entry in layouts)
            if (entry.Key.Equals(space, StringComparison.OrdinalIgnoreCase))
                return ((Layout)c.Tr.GetObject(entry.Value, OpenMode.ForRead)).BlockTableRecordId;
        throw new BridgeException($"Unknown space '{space}'. Use 'model', 'current' or a layout name ({string.Join(", ", layouts.Cast<DBDictionaryEntry>().Select(x => x.Key))}).");
    }

    /// <summary>Applies layer/color/linetype/lineweight from the request and appends the entity.</summary>
    public static T Append<T>(Ctx c, T e, JsonObject? p = null) where T : Entity
    {
        p ??= c.P;
        ApplyProperties(c, e, p);
        var btr = (BlockTableRecord)c.Tr.GetObject(SpaceId(c, p.OptStr("space")), OpenMode.ForWrite);
        btr.AppendEntity(e);
        c.Tr.AddNewlyCreatedDBObject(e, true);
        return e;
    }

    public static void ApplyProperties(Ctx c, Entity e, JsonObject p)
    {
        if (p.OptStr("layer") is { } layer) e.LayerId = LayerId(c, layer);
        if (p["color"] is { } color) e.Color = ParseColor(color);
        if (p.OptStr("linetype") is { } lt) e.LinetypeId = LinetypeId(c, lt);
        if (p["lineweight"] is { } lw) e.LineWeight = ParseLineWeight(lw);
    }

    public static ObjectId LayerId(Ctx c, string name)
    {
        var lt = (LayerTable)c.Tr.GetObject(c.Db.LayerTableId, OpenMode.ForRead);
        if (!lt.Has(name))
            throw new BridgeException($"Layer '{name}' does not exist. Create it with create_layer first.");
        return lt[name];
    }

    /// <summary>Returns the linetype, loading it from acadiso.lin / acad.lin if needed.</summary>
    public static ObjectId LinetypeId(Ctx c, string name)
    {
        var table = (LinetypeTable)c.Tr.GetObject(c.Db.LinetypeTableId, OpenMode.ForRead);
        if (table.Has(name)) return table[name];
        var file = c.Db.Measurement == MeasurementValue.Metric ? "acadiso.lin" : "acad.lin";
        try { c.Db.LoadLineTypeFile(name, file); }
        catch (Autodesk.AutoCAD.Runtime.Exception)
        {
            throw new BridgeException($"Linetype '{name}' is not in the drawing and could not be loaded from {file}.");
        }
        table = (LinetypeTable)c.Tr.GetObject(c.Db.LinetypeTableId, OpenMode.ForRead);
        if (!table.Has(name)) throw new BridgeException($"Linetype '{name}' not found in {file}.");
        return table[name];
    }

    // ----------------------------------------------------------------- color

    static readonly string[] AciNames = ["byblock", "red", "yellow", "green", "cyan", "blue", "magenta", "white"];

    /// <summary>ACI number (1-255, 0 = ByBlock, 256 = ByLayer), "ByLayer", "ByBlock", a name ("red"), "r,g,b" or "#rrggbb".</summary>
    public static Color ParseColor(JsonNode node)
    {
        if (node is JsonValue v && !v.TryGetValue(out string? _))
        {
            var aci = (short)Math.Round(J.ToDouble(node, "color"));
            if (aci is < 0 or > 256) throw new BridgeException("ACI color must be 0-256.");
            return Color.FromColorIndex(aci == 256 ? ColorMethod.ByLayer : aci == 0 ? ColorMethod.ByBlock : ColorMethod.ByAci, aci);
        }
        var s = (node is JsonValue sv && sv.TryGetValue(out string? str) ? str : node.ToJsonString()).Trim();
        var lower = s.ToLowerInvariant();
        if (lower == "bylayer") return Color.FromColorIndex(ColorMethod.ByLayer, 256);
        if (lower == "byblock") return Color.FromColorIndex(ColorMethod.ByBlock, 0);
        var index = Array.IndexOf(AciNames, lower);
        if (index > 0) return Color.FromColorIndex(ColorMethod.ByAci, (short)index);
        if (short.TryParse(s, out var n)) return ParseColor(JsonValue.Create(n));
        if (lower.StartsWith('#') && lower.Length == 7)
            return Color.FromRgb(Convert.ToByte(s[1..3], 16), Convert.ToByte(s[3..5], 16), Convert.ToByte(s[5..7], 16));
        var parts = s.Split(',');
        if (parts.Length == 3 && parts.All(x => byte.TryParse(x.Trim(), out _)))
            return Color.FromRgb(byte.Parse(parts[0].Trim()), byte.Parse(parts[1].Trim()), byte.Parse(parts[2].Trim()));
        throw new BridgeException($"Cannot read color '{s}'. Use an ACI number, ByLayer, ByBlock, a name like 'red', 'r,g,b' or '#rrggbb'.");
    }

    public static JsonNode? ColorJson(Color c) => c.ColorMethod switch
    {
        ColorMethod.ByLayer => "ByLayer",
        ColorMethod.ByBlock => "ByBlock",
        ColorMethod.ByAci or ColorMethod.ByPen or ColorMethod.Foreground => (int)c.ColorIndex,
        ColorMethod.ByColor => $"{c.Red},{c.Green},{c.Blue}",
        _ => c.ToString(),
    };

    // ------------------------------------------------------------ lineweight

    /// <summary>Millimetres (0.25), hundredths of a mm (25), "ByLayer", "ByBlock" or "Default".</summary>
    public static LineWeight ParseLineWeight(JsonNode node)
    {
        if (node is JsonValue v && v.TryGetValue(out string? s) && !double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
        {
            return s.Trim().ToLowerInvariant() switch
            {
                "bylayer" => LineWeight.ByLayer,
                "byblock" => LineWeight.ByBlock,
                "default" => LineWeight.ByLineWeightDefault,
                _ => throw new BridgeException($"Cannot read lineweight '{s}'."),
            };
        }
        var d = J.ToDouble(node, "lineweight");
        var hundredths = (int)Math.Round(d < 3 ? d * 100 : d);
        if (!Enum.IsDefined(typeof(LineWeight), hundredths) || hundredths < 0)
            throw new BridgeException($"Lineweight {d} is not a standard AutoCAD lineweight (e.g. 0.13, 0.18, 0.25, 0.35, 0.5, 0.7 mm).");
        return (LineWeight)hundredths;
    }

    public static JsonNode? LineWeightJson(LineWeight lw) => lw switch
    {
        LineWeight.ByLayer => "ByLayer",
        LineWeight.ByBlock => "ByBlock",
        LineWeight.ByLineWeightDefault => "Default",
        _ => J.N((int)lw / 100.0),
    };

    public static object? SysVar(string name)
    {
        try { return AcApp.GetSystemVariable(name); }
        catch { return null; }
    }
}
