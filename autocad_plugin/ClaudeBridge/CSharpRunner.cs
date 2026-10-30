using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;

namespace ClaudeBridge;

/// <summary>
/// Globals visible to execute_csharp scripts. The script runs on AutoCAD's main thread inside a
/// write-locked document and an open transaction (committed if the script succeeds, aborted if it throws).
/// </summary>
public sealed class ScriptGlobals
{
    internal Ctx C = null!;
    internal readonly StringBuilder Output = new();

    public Document Doc => C.Doc!;
    public Database Db => C.Db;
    public Transaction Tr => C.Tr;
    public Editor Ed => C.Ed;
    /// <summary>The "args" object passed to execute_csharp.</summary>
    public JsonObject Args { get; internal set; } = new();

    public void Print(object? value) => Output.AppendLine(value?.ToString());
    public ObjectId Id(string handle) => Acad.IdFromHandle(Db, handle);
    public Entity Ent(string handle, bool forWrite = false) => Acad.Entity(C, handle, forWrite ? OpenMode.ForWrite : OpenMode.ForRead);
    public BlockTableRecord ModelSpace(bool forWrite = false) =>
        (BlockTableRecord)Tr.GetObject(SymbolUtilityServices.GetBlockModelSpaceId(Db), forWrite ? OpenMode.ForWrite : OpenMode.ForRead);
    /// <summary>Appends a new entity to model space (call SetDatabaseDefaults first if you want CLAYER etc.).</summary>
    public T Add<T>(T entity) where T : Entity => Acad.Append(C, entity, new JsonObject());
    public JsonObject Describe(Entity e) => Info.Full(e, C);
}

/// <summary>Roslyn scripting for execute_csharp. Kept in its own class so Roslyn is only loaded on first use.</summary>
internal static class CSharpRunner
{
    static readonly ConcurrentDictionary<string, Script<object>> Cache = new();
    static ScriptOptions? _options;

    static ScriptOptions Options()
    {
        if (_options is not null) return _options;
        var wanted = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "System.Runtime", "System.Private.CoreLib", "netstandard", "System.Linq", "System.Collections",
            "System.Text.Json", "System.Console", "System.Runtime.Extensions", "System.Text.RegularExpressions",
            "acdbmgd", "acmgd", "accoremgd", "ClaudeBridge",
        };
        var refs = AppDomain.CurrentDomain.GetAssemblies()
            .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location) && wanted.Contains(a.GetName().Name ?? ""))
            .GroupBy(a => a.GetName().Name)
            .Select(g => g.OrderByDescending(a => a.GetName().Version).First())
            .Select(a => MetadataReference.CreateFromFile(a.Location));
        _options = ScriptOptions.Default
            .WithReferences(refs)
            .WithImports("System", "System.Linq", "System.Collections.Generic", "System.Text.Json.Nodes",
                "Autodesk.AutoCAD.ApplicationServices", "Autodesk.AutoCAD.DatabaseServices",
                "Autodesk.AutoCAD.Geometry", "Autodesk.AutoCAD.EditorInput", "Autodesk.AutoCAD.Colors")
            .WithEmitDebugInformation(false);
        return _options;
    }

    /// <summary>Runs on the socket thread.</summary>
    public static object Compile(JsonObject p)
    {
        if (!Config.AllowCSharp) throw new BridgeException("execute_csharp is disabled (AUTOCAD_MCP_ALLOW_CSHARP=0).");
        var code = p.Str("code");
        if (Cache.TryGetValue(code, out var cached)) return cached;
        var script = CSharpScript.Create<object>(code, Options(), typeof(ScriptGlobals));
        var errors = script.Compile().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        if (errors.Count > 0)
            throw new BridgeException("C# compile error(s):\n" + string.Join("\n", errors.Take(10).Select(d => d.ToString())));
        if (Cache.Count > 50) Cache.Clear();
        Cache[code] = script;
        return script;
    }

    /// <summary>Runs on AutoCAD's main thread inside the document lock and transaction.</summary>
    public static JsonNode Run(Ctx c)
    {
        var script = (Script<object>)c.Prepared!;
        var globals = new ScriptGlobals { C = c, Args = c.P.OptObj("args") ?? new JsonObject() };
        // Scripts are synchronous; awaiting UI-bound work from a script would deadlock AutoCAD.
        var state = script.RunAsync(globals).GetAwaiter().GetResult();
        var output = globals.Output.ToString();
        return new JsonObject
        {
            ["result"] = ToJson(state.ReturnValue, c, 0),
            ["output"] = output.Length > 20000 ? output[^20000..] : output,
        };
    }

    static JsonNode? ToJson(object? value, Ctx c, int depth)
    {
        switch (value)
        {
            case null: return null;
            case JsonNode n: return n.Parent is null ? n : n.DeepClone();
            case string s: return s;
            case bool b: return b;
            case double d: return J.N(d);
            case float f: return J.N(f);
            case int or long or short or byte or uint or ulong or decimal: return JsonValue.Create(Convert.ToDecimal(value));
            case ObjectId id: return id.IsNull ? null : id.Handle.ToString();
            case Handle h: return h.ToString();
            case Point3d p: return J.Arr(p);
            case Point2d p: return J.Arr(p);
            case Vector3d v: return J.Arr(v);
            case Entity e: return Info.Full(e, c);
            case Enum en: return en.ToString();
        }
        if (depth > 5) return value.ToString();
        if (value is IDictionary dict)
        {
            var o = new JsonObject();
            foreach (DictionaryEntry kv in dict) o[kv.Key.ToString()!] = ToJson(kv.Value, c, depth + 1);
            return o;
        }
        if (value is IEnumerable seq)
        {
            var a = new JsonArray();
            foreach (var item in seq)
            {
                if (a.Count >= 5000) break;
                a.Add(ToJson(item, c, depth + 1));
            }
            return a;
        }
        try { return JsonSerializer.SerializeToNode(value, value.GetType()); }
        catch { return value.ToString(); }
    }
}
