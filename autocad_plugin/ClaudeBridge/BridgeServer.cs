using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace ClaudeBridge;

/// <summary>
/// TCP listener on 127.0.0.1. Protocol (same as the cadwork bridge): one JSON object per line.
///   request:  {"id": 1, "command": "create_line", "params": {...}}
///   response: {"id": 1, "ok": true, "result": ...}
///             {"id": 1, "ok": false, "error": "...", "traceback": "..."}
/// </summary>
internal sealed class BridgeServer(int port, MainThread main)
{
    public int Port { get; } = port;
    public bool Running { get; private set; }
    public DateTime StartedUtc { get; private set; }
    public long Requests;

    TcpListener? _listener;
    CancellationTokenSource? _cts;

    public void Start()
    {
        _listener = new TcpListener(IPAddress.Loopback, Port);
        _listener.Start();
        _cts = new CancellationTokenSource();
        Running = true;
        StartedUtc = DateTime.UtcNow;
        var token = _cts.Token;
        _ = Task.Run(() => AcceptLoop(token));
    }

    public void Stop()
    {
        if (!Running) return;
        Running = false;
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
    }

    async Task AcceptLoop(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener!.AcceptTcpClientAsync(token).ConfigureAwait(false); }
            catch { break; }
            _ = Task.Run(() => Serve(client, token));
        }
    }

    async Task Serve(TcpClient client, CancellationToken token)
    {
        try
        {
            using (client)
            {
                var stream = client.GetStream();
                using var reader = new StreamReader(stream, new UTF8Encoding(false));
                using var writer = new StreamWriter(stream, new UTF8Encoding(false)) { NewLine = "\n", AutoFlush = true };
                while (!token.IsCancellationRequested)
                {
                    var line = await reader.ReadLineAsync(token).ConfigureAwait(false);
                    if (line is null) break;
                    if (line.Trim().Length == 0) continue;
                    var response = await Handle(line).ConfigureAwait(false);
                    await writer.WriteLineAsync(response).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // client went away or the bridge is stopping
        }
        catch (Exception ex)
        {
            Plugin.Log("connection error: " + ex.Message);
        }
    }

    async Task<string> Handle(string line)
    {
        JsonNode? id = null;
        try
        {
            if (JsonNode.Parse(line) is not JsonObject request)
                throw new BridgeException("Request must be a JSON object.");
            id = request["id"]?.DeepClone();
            var command = request["command"]?.GetValue<string>() ?? throw new BridgeException("Missing 'command'.");
            var p = request["params"] as JsonObject ?? new JsonObject();
            Interlocked.Increment(ref Requests);

            if (command == "stop")
            {
                _ = Task.Delay(200).ContinueWith(_ => { Stop(); Plugin.Log("stopped by Claude. Run CLAUDEBRIDGESTART to start it again."); });
                return Ok(id, "bridge stopping; run CLAUDEBRIDGESTART in AutoCAD to start it again");
            }
            return Ok(id, await Tools.Run(command, p, main).ConfigureAwait(false));
        }
        catch (BridgeException ex)
        {
            return Error(id, ex.Message, null);
        }
        catch (Autodesk.AutoCAD.Runtime.Exception ex)
        {
            return Error(id, $"AutoCAD error {ex.ErrorStatus}: {ex.Message}", ex.StackTrace);
        }
        catch (System.Text.Json.JsonException ex)
        {
            return Error(id, "Bad JSON: " + ex.Message, null);
        }
        catch (Exception ex)
        {
            return Error(id, $"{ex.GetType().Name}: {ex.Message}", ex.ToString());
        }
    }

    static string Ok(JsonNode? id, JsonNode? result) =>
        new JsonObject { ["id"] = id, ["ok"] = true, ["result"] = result }.ToJsonString();

    static string Error(JsonNode? id, string message, string? traceback)
    {
        var o = new JsonObject { ["id"] = id, ["ok"] = false, ["error"] = message };
        if (traceback is not null)
            o["traceback"] = traceback.Length > 4000 ? traceback[..4000] : traceback;
        return o.ToJsonString();
    }
}
