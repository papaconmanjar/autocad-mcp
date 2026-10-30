using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;

namespace ClaudeBridge;

/// <summary>list_layers, create_layer, set_current_layer.</summary>
internal static partial class Tools
{
    static void RegisterLayers()
    {
        Add("list_layers", Mode.Read, ListLayers);
        Add("create_layer", Mode.Write, CreateLayer);
        Add("set_current_layer", Mode.Write, SetCurrentLayer);
    }

    static JsonObject LayerInfo(Ctx c, LayerTableRecord l) => new()
    {
        ["name"] = l.Name,
        ["color"] = Acad.ColorJson(l.Color),
        ["linetype"] = l.LinetypeObjectId.IsNull ? "Continuous" : ((LinetypeTableRecord)c.Tr.GetObject(l.LinetypeObjectId, OpenMode.ForRead)).Name,
        ["lineweight"] = Acad.LineWeightJson(l.LineWeight),
        ["on"] = !l.IsOff,
        ["frozen"] = l.IsFrozen,
        ["locked"] = l.IsLocked,
        ["plottable"] = l.IsPlottable,
        ["current"] = l.ObjectId == c.Db.Clayer,
        ["description"] = l.Description,
    };

    static JsonNode ListLayers(Ctx c)
    {
        var lt = (LayerTable)c.Tr.GetObject(c.Db.LayerTableId, OpenMode.ForRead);
        var list = new JsonArray();
        foreach (ObjectId id in lt)
        {
            var l = (LayerTableRecord)c.Tr.GetObject(id, OpenMode.ForRead);
            if (!l.IsErased) list.Add(LayerInfo(c, l));
        }
        return new JsonObject { ["count"] = list.Count, ["current"] = ((LayerTableRecord)c.Tr.GetObject(c.Db.Clayer, OpenMode.ForRead)).Name, ["layers"] = list };
    }

    /// <summary>Creates the layer, or updates the given properties if it already exists.</summary>
    static JsonNode CreateLayer(Ctx c)
    {
        var name = c.P.Str("name");
        try { SymbolUtilityServices.ValidateSymbolName(name, false); }
        catch (Autodesk.AutoCAD.Runtime.Exception) { throw new BridgeException($"'{name}' is not a valid layer name."); }

        var lt = (LayerTable)c.Tr.GetObject(c.Db.LayerTableId, OpenMode.ForRead);
        var existed = lt.Has(name);
        LayerTableRecord layer;
        if (existed)
        {
            layer = (LayerTableRecord)c.Tr.GetObject(lt[name], OpenMode.ForWrite);
        }
        else
        {
            // a new record has no linetype until one is set
            layer = new LayerTableRecord { Name = name, LinetypeObjectId = c.Db.ContinuousLinetype };
            lt.UpgradeOpen();
            lt.Add(layer);
            c.Tr.AddNewlyCreatedDBObject(layer, true);
        }
        if (c.P["color"] is { } color) layer.Color = Acad.ParseColor(color);
        if (c.P.OptStr("linetype") is { } ltName) layer.LinetypeObjectId = Acad.LinetypeId(c, ltName);
        if (c.P["lineweight"] is { } lw) layer.LineWeight = Acad.ParseLineWeight(lw);
        if (c.P.OptStr("description") is { } desc) layer.Description = desc;
        if (c.P["plot"] is not null) layer.IsPlottable = c.P.Bool("plot", true);
        if (c.P["on"] is not null) layer.IsOff = !c.P.Bool("on", true);
        if (c.P["locked"] is not null) layer.IsLocked = c.P.Bool("locked");
        if (c.P["frozen"] is not null)
        {
            if (c.P.Bool("frozen") && layer.ObjectId == c.Db.Clayer) throw new BridgeException("The current layer cannot be frozen.");
            layer.IsFrozen = c.P.Bool("frozen");
        }
        if (c.P.Bool("set_current")) MakeCurrent(c, layer);
        var info = LayerInfo(c, layer);
        info["existed"] = existed;
        return info;
    }

    static void MakeCurrent(Ctx c, LayerTableRecord layer)
    {
        if (layer.IsFrozen) throw new BridgeException($"Layer '{layer.Name}' is frozen; thaw it first (create_layer with frozen=false).");
        c.Db.Clayer = layer.ObjectId;
    }

    static JsonNode SetCurrentLayer(Ctx c)
    {
        var layer = (LayerTableRecord)c.Tr.GetObject(Acad.LayerId(c, c.P.Str("name")), OpenMode.ForRead);
        MakeCurrent(c, layer);
        return LayerInfo(c, layer);
    }
}
