using System;
using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Application;

namespace ClaudeBridge;

/// <summary>
/// Runs work on AutoCAD's main thread, in application context, one request at a time.
///
/// Requests arrive on socket threads and are queued. The queue is drained from the UI message
/// loop (a hidden control's BeginInvoke wakes it up immediately) and from Application.Idle, but
/// only while the editor is quiescent, so Claude never interferes with a command the user is
/// running. A request that cannot start within the busy timeout is cancelled and fails.
/// Work may finish asynchronously (command-context requests); the next request waits for it.
/// </summary>
internal sealed class MainThread
{
    sealed class Item(Func<Task<JsonNode?>> work)
    {
        public readonly Func<Task<JsonNode?>> Work = work;
        public readonly TaskCompletionSource<JsonNode?> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int State;  // 0 pending, 1 running, 2 cancelled
    }

    static readonly TimeSpan InFlightLimit = TimeSpan.FromMinutes(5);

    readonly ConcurrentQueue<Item> _queue = new();
    readonly System.Windows.Forms.Control _control = new();
    bool _pumping;
    Task? _inFlight;
    DateTime _inFlightSince;

    public MainThread()
    {
        _ = _control.Handle;  // create the window handle on this (the main) thread
        AcApp.Idle += (_, _) => Pump();
    }

    public async Task<JsonNode?> Run(Func<Task<JsonNode?>> work, TimeSpan busyTimeout)
    {
        var item = new Item(work);
        _queue.Enqueue(item);
        Wake();
        var first = await Task.WhenAny(item.Done.Task, Task.Delay(busyTimeout)).ConfigureAwait(false);
        if (first != item.Done.Task && Interlocked.CompareExchange(ref item.State, 2, 0) == 0)
            throw new BridgeException(
                $"AutoCAD is busy: a command or dialog has been active for {busyTimeout.TotalSeconds:0} s. " +
                "Ask the user to finish or cancel it (Esc), then try again.");
        return await item.Done.Task.ConfigureAwait(false);
    }

    void Wake()
    {
        try
        {
            if (_control.IsHandleCreated) _control.BeginInvoke(new Action(Pump));
        }
        catch { /* the Idle event will pick the request up */ }
    }

    void Pump()
    {
        if (_pumping) return;  // a handler that pumps messages must not re-enter
        _pumping = true;
        try
        {
            while (_queue.TryPeek(out var item))
            {
                if (_inFlight is { IsCompleted: false } && DateTime.UtcNow - _inFlightSince < InFlightLimit) return;
                if (!IsQuiescent()) return;  // retried on the next Idle event
                _queue.TryDequeue(out _);
                if (Interlocked.CompareExchange(ref item.State, 1, 0) != 0) continue;  // timed out

                Task<JsonNode?> task;
                try { task = item.Work(); }
                catch (Exception ex) { item.Done.SetException(ex); continue; }

                if (task.IsCompleted)
                {
                    Complete(item, task);
                    continue;
                }
                _inFlight = task;
                _inFlightSince = DateTime.UtcNow;
                task.ContinueWith(t => { Complete(item, t); Wake(); }, TaskScheduler.Default);
                return;
            }
        }
        finally
        {
            _pumping = false;
        }
    }

    static void Complete(Item item, Task<JsonNode?> task)
    {
        if (task.IsFaulted) item.Done.TrySetException(task.Exception!.InnerExceptions);
        else if (task.IsCanceled) item.Done.TrySetCanceled();
        else item.Done.TrySetResult(task.Result);
    }

    static bool IsQuiescent()
    {
        var doc = AcApp.DocumentManager.MdiActiveDocument;
        if (doc is null) return true;
        try { return doc.Editor.IsQuiescent; }
        catch { return true; }
    }
}
