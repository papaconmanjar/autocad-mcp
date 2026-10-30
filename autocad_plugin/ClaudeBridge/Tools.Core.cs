using System;
using System.IO;
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Application;

namespace ClaudeBridge;

/// <summary>status and documents.</summary>
internal static partial class Tools
{
    static void RegisterCore()
    {
        Add("status", Mode.App, Status);
        Add("list_documents", Mode.App, ListDocuments);
        Add("set_active_document", Mode.App, SetActiveDocument);
        Add("new_document", Mode.App, NewDocument);
    }

    static JsonNode Status(Ctx c)
    {
        var server = Plugin.Server;
        return new JsonObject
        {
            ["product"] = Acad.SysVar("PRODUCT")?.ToString(),
            ["acadver"] = Acad.SysVar("ACADVER")?.ToString(),
            ["version"] = AcApp.Version.ToString(),
            ["dotnet"] = Environment.Version.ToString(),
            ["document_count"] = AcApp.DocumentManager.Count,
            ["active_document"] = c.Doc is null ? null : DocInfo(c.Doc, true),
            ["bridge"] = new JsonObject
            {
                ["version"] = typeof(Tools).Assembly.GetName().Version?.ToString(),
                ["port"] = server?.Port,
                ["uptime_s"] = server is null ? null : (long)(DateTime.UtcNow - server.StartedUtc).TotalSeconds,
                ["requests"] = server?.Requests,
                ["undo_group"] = UndoName,
                ["allow_csharp"] = Config.AllowCSharp,
                ["allow_lisp"] = Config.AllowLisp,
                ["log"] = Plugin.LogPath,
            },
        };
    }

    static JsonObject DocInfo(Document d, bool active)
    {
        var db = d.Database;
        var o = new JsonObject
        {
            ["name"] = Path.GetFileName(d.Name),
            ["path"] = d.Name,
            ["is_active"] = active,
            ["read_only"] = d.IsReadOnly,
            ["insunits"] = new JsonObject { ["code"] = (int)db.Insunits, ["name"] = db.Insunits.ToString() },
            ["measurement"] = db.Measurement.ToString(),
        };
        try
        {
            using var tr = db.TransactionManager.StartOpenCloseTransaction();
            o["current_layer"] = ((LayerTableRecord)tr.GetObject(db.Clayer, OpenMode.ForRead)).Name;
            o["current_space"] = db.TileMode ? "model" : active ? LayoutManager.Current.CurrentLayout : "paper";
            tr.Commit();
        }
        catch { /* drawing busy or not fully open */ }
        return o;
    }

    static JsonNode ListDocuments(Ctx c)
    {
        var docs = new JsonArray();
        int i = 0;
        foreach (Document d in AcApp.DocumentManager)
        {
            var info = DocInfo(d, d == c.Doc);
            info["index"] = i++;
            docs.Add(info);
        }
        return new JsonObject { ["count"] = docs.Count, ["documents"] = docs };
    }

    static Document FindDocument(JsonObject p)
    {
        var dm = AcApp.DocumentManager;
        if (p.OptInt("index") is { } index)
        {
            int i = 0;
            foreach (Document d in dm)
                if (i++ == index) return d;
            throw new BridgeException($"No document with index {index} ({dm.Count} open).");
        }
        var name = p.Str("name");
        foreach (Document d in dm)
            if (d.Name.Equals(name, StringComparison.OrdinalIgnoreCase)
                || Path.GetFileName(d.Name).Equals(name, StringComparison.OrdinalIgnoreCase)
                || Path.GetFileNameWithoutExtension(d.Name).Equals(name, StringComparison.OrdinalIgnoreCase))
                return d;
        throw new BridgeException($"No open document named '{name}'. Use list_documents.");
    }

    static JsonNode SetActiveDocument(Ctx c)
    {
        var doc = FindDocument(c.P);
        if (doc != c.Doc) AcApp.DocumentManager.MdiActiveDocument = doc;
        return DocInfo(doc, true);
    }

    static JsonNode NewDocument(Ctx c)
    {
        var template = c.P.OptStr("template") ?? "acadiso.dwt";
        Document doc;
        try { doc = AcApp.DocumentManager.Add(template); }
        catch (Autodesk.AutoCAD.Runtime.Exception ex)
        {
            throw new BridgeException($"Cannot create a drawing from template '{template}' ({ex.ErrorStatus}). Pass a template name on the template path (acadiso.dwt, acad.dwt) or a full path.");
        }
        AcApp.DocumentManager.MdiActiveDocument = doc;
        return DocInfo(doc, true);
    }
}
