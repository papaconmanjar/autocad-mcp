using System;
using System.IO;
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Application;

namespace ClaudeBridge;

/// <summary>zoom, undo, export_dxf, save_as.</summary>
internal static partial class Tools
{
    static void RegisterView()
    {
        // Read lock: a view change must not become a "CLAUDE" undo group of its own.
        Add("zoom", Mode.Read, Zoom);
        Add("undo", Mode.App, Undo, commandContext: true);
        Add("export_dxf", Mode.Read, ExportDxf);
        Add("save_as", Mode.App, SaveAs);
    }

    static JsonNode Zoom(Ctx c)
    {
        var mode = (c.P.OptStr("mode") ?? "extents").ToLowerInvariant();
        Extents3d ext;
        switch (mode)
        {
            case "extents":
                ext = Extents(c, Acad.SpaceId(c, "current"), null)
                      ?? throw new BridgeException("The current space is empty; nothing to zoom to.");
                break;
            case "window":
                var a = c.P.Pt("p1");
                var b = c.P.Pt("p2");
                ext = new Extents3d(new Point3d(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Min(a.Z, b.Z)),
                                    new Point3d(Math.Max(a.X, b.X), Math.Max(a.Y, b.Y), Math.Max(a.Z, b.Z)));
                break;
            case "handles":
                ext = Extents(c, ObjectId.Null, Handles(c))
                      ?? throw new BridgeException("The given entities have no extents.");
                break;
            default:
                throw new BridgeException("mode must be 'extents', 'window' or 'handles'.");
        }

        using var view = c.Ed.GetCurrentView();
        var wcsToDcs = (Matrix3d.Rotation(-view.ViewTwist, view.ViewDirection, view.Target)
                        * Matrix3d.Displacement(view.Target - Point3d.Origin)
                        * Matrix3d.PlaneToWorld(view.ViewDirection)).Inverse();
        ext.TransformBy(wcsToDcs);
        var margin = 1.0 + (c.P.OptNum("margin") ?? 0.05) * 2;
        var width = Math.Max(ext.MaxPoint.X - ext.MinPoint.X, 1e-6) * margin;
        var height = Math.Max(ext.MaxPoint.Y - ext.MinPoint.Y, 1e-6) * margin;
        var ratio = view.Width / view.Height;
        if (width / height > ratio) height = width / ratio; else width = height * ratio;
        view.CenterPoint = new Point2d((ext.MinPoint.X + ext.MaxPoint.X) / 2, (ext.MinPoint.Y + ext.MaxPoint.Y) / 2);
        view.Width = width;
        view.Height = height;
        c.Ed.SetCurrentView(view);
        return new JsonObject { ["mode"] = mode, ["view_width"] = J.N(width), ["view_height"] = J.N(height) };
    }

    static Extents3d? Extents(Ctx c, ObjectId spaceId, System.Collections.Generic.List<string>? handles)
    {
        Extents3d? ext = null;
        void Grow(Entity e)
        {
            if (e.Bounds is not { } b) return;
            if (ext is { } x) { x.AddExtents(b); ext = x; }
            else ext = b;
        }
        if (handles is not null)
        {
            foreach (var h in handles) Grow(Acad.Entity(c, h, OpenMode.ForRead));
        }
        else
        {
            foreach (ObjectId id in (BlockTableRecord)c.Tr.GetObject(spaceId, OpenMode.ForRead))
                if (c.Tr.GetObject(id, OpenMode.ForRead) is Entity e && e.Visible) Grow(e);
        }
        return ext;
    }

    /// <summary>Runs UNDO n synchronously (command context).</summary>
    static JsonNode Undo(Ctx c)
    {
        var doc = c.Doc ?? throw new BridgeException("No drawing is open.");
        var steps = Math.Clamp(c.P.OptInt("steps") ?? 1, 1, 100);
        doc.Editor.Command("_.UNDO", steps.ToString());
        return new JsonObject { ["undone_steps"] = steps };
    }

    static DwgVersion ParseVersion(string? v) => (v ?? "current").ToLowerInvariant() switch
    {
        "current" or "2018" or "2027" => DwgVersion.Current,
        "2013" => DwgVersion.AC1027,
        "2010" => DwgVersion.AC1024,
        "2007" => DwgVersion.AC1021,
        "2004" => DwgVersion.AC1800,
        "2000" => DwgVersion.AC1015,
        _ => throw new BridgeException($"Unknown version '{v}'. Use current, 2013, 2010, 2007, 2004 or 2000."),
    };

    static string OutputPath(Ctx c, string extension)
    {
        var path = c.P.Str("path");
        if (!Path.IsPathRooted(path)) throw new BridgeException("'path' must be an absolute path.");
        if (!Path.GetExtension(path).Equals(extension, StringComparison.OrdinalIgnoreCase)) path += extension;
        var dir = Path.GetDirectoryName(path);
        if (dir is null || !Directory.Exists(dir)) throw new BridgeException($"Folder does not exist: {dir}");
        if (File.Exists(path) && !c.P.Bool("overwrite"))
            throw new BridgeException($"{path} already exists. Pass overwrite=true to replace it.");
        return path;
    }

    static JsonNode ExportDxf(Ctx c)
    {
        var path = OutputPath(c, ".dxf");
        c.Db.DxfOut(path, c.P.OptInt("precision") ?? 16, ParseVersion(c.P.OptStr("version")));
        return new JsonObject { ["path"] = path, ["bytes"] = new FileInfo(path).Length };
    }

    static JsonNode SaveAs(Ctx c)
    {
        var doc = c.Doc ?? throw new BridgeException("No drawing is open.");
        c.Db = doc.Database;
        var path = OutputPath(c, ".dwg");
        using (doc.LockDocument())
            c.Db.SaveAs(path, true, ParseVersion(c.P.OptStr("version")), c.Db.SecurityParameters);
        return new JsonObject { ["path"] = path, ["bytes"] = new FileInfo(path).Length, ["document"] = AcApp.DocumentManager.MdiActiveDocument?.Name };
    }
}
