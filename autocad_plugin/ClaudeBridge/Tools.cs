using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Application;

namespace ClaudeBridge;

/// <summary>How a command touches the drawing.</summary>
internal enum Mode
{
    /// <summary>Application level (documents, bridge info): no lock or transaction.</summary>
    App,
    /// <summary>Reads the active drawing: read lock + transaction.</summary>
    Read,
    /// <summary>Changes the active drawing: write lock (= one undo group) + transaction, rolled back on error.</summary>
    Write,
}

/// <param name="Prepare">Optional work done on the socket thread before queuing (e.g. compiling a C# script).</param>
/// <param name="CommandContext">Run through ExecuteInCommandContextAsync (needed by acedEvaluateLisp).</param>
internal sealed record Handler(Mode Mode, Func<Ctx, JsonNode?> Run, Func<JsonObject, object>? Prepare = null, bool CommandContext = false);

/// <summary>Everything a command handler needs. Doc/Db/Tr/Ed are set for Read and Write handlers.</summary>
internal sealed class Ctx
{
    public required JsonObject P;
    public Document? Doc;
    public Database Db = null!;
    public Transaction Tr = null!;
    public Editor Ed = null!;
    public object? Prepared;
}

internal static partial class Tools
{
    /// <summary>Name of the undo group each Write command creates (shown by UNDO / the undo list).</summary>
    public const string UndoName = "CLAUDE";

    static readonly Dictionary<string, Handler> Map = new(StringComparer.OrdinalIgnoreCase);

    static void Add(string name, Mode mode, Func<Ctx, JsonNode?> run, Func<JsonObject, object>? prepare = null, bool commandContext = false) =>
        Map[name] = new Handler(mode, run, prepare, commandContext);

    static Tools()
    {
        RegisterCore();
        RegisterQuery();
        RegisterCreate();
        RegisterBlocks();
        RegisterLayers();
        RegisterModify();
        RegisterView();
        RegisterScripting();
    }

    public static Task<JsonNode?> Run(string command, JsonObject p, MainThread main)
    {
        if (!Map.TryGetValue(command, out var handler))
            throw new BridgeException($"Unknown command '{command}'.");
        var prepared = handler.Prepare?.Invoke(p);
        return main.Run(() => Start(handler, p, prepared), Config.BusyTimeout);
    }

    /// <summary>Runs on AutoCAD's main thread (application context).</summary>
    static Task<JsonNode?> Start(Handler h, JsonObject p, object? prepared)
    {
        if (!h.CommandContext) return Task.FromResult(Execute(h, p, prepared));

        var done = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = RunInCommandContext(() =>
        {
            try { done.TrySetResult(Execute(h, p, prepared)); }
            catch (Exception ex) { done.TrySetException(ex); }
        }, done);
        return done.Task;
    }

    static async Task RunInCommandContext(Action action, TaskCompletionSource<JsonNode?> done)
    {
        try
        {
            // ExecutionResult is AutoCAD's own awaitable, not a Task
            await AcApp.DocumentManager.ExecuteInCommandContextAsync(_ => { action(); return Task.CompletedTask; }, null);
            done.TrySetException(new BridgeException("AutoCAD did not run the request in command context."));
        }
        catch (Exception ex)
        {
            done.TrySetException(ex);
        }
    }

    static JsonNode? Execute(Handler h, JsonObject p, object? prepared)
    {
        var c = new Ctx { P = p, Doc = AcApp.DocumentManager.MdiActiveDocument, Prepared = prepared };
        if (h.Mode == Mode.App) return h.Run(c);

        var doc = c.Doc ?? throw new BridgeException("No drawing is open in AutoCAD. Open one, or create one with new_document.");
        // A write lock with a command name makes everything done under it a single undo group.
        using var docLock = h.Mode == Mode.Write
            ? doc.LockDocument(DocumentLockMode.Write, UndoName, UndoName, false)
            : doc.LockDocument(DocumentLockMode.Read, null, null, false);
        // Right after a document switch AutoCAD may not have made the new drawing current yet;
        // APIs that use the working database (text alignment, etc.) must see this one.
        if (HostApplicationServices.WorkingDatabase != doc.Database)
            HostApplicationServices.WorkingDatabase = doc.Database;
        using var tr = doc.TransactionManager.StartTransaction();
        c.Db = doc.Database;
        c.Tr = tr;
        c.Ed = doc.Editor;
        var result = h.Run(c);  // an exception here disposes (= aborts) the transaction
        // Redraw is best effort; it fails (eNotFromThisDocument) while a document switch is pending.
        if (h.Mode == Mode.Write)
            try { doc.TransactionManager.QueueForGraphicsFlush(); } catch (Autodesk.AutoCAD.Runtime.Exception) { }
        tr.Commit();
        if (h.Mode == Mode.Write)
            try { c.Ed.UpdateScreen(); } catch (Autodesk.AutoCAD.Runtime.Exception) { }
        return result;
    }

    // ------------------------------------------------------------- shared

    /// <summary>Handles from the "handles" parameter (a string or a list).</summary>
    static List<string> Handles(Ctx c, string key = "handles")
    {
        var list = c.P.Strings(key);
        if (list.Count == 0) throw new BridgeException($"'{key}' must list at least one entity handle.");
        return list;
    }
}
