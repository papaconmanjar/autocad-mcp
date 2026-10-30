# AutoCAD MCP connector

Lets Claude (Claude Desktop, Claude Code, or any other MCP client) read and draw in the
**live drawing** of **AutoCAD 2027** (full AutoCAD, Windows). It follows the same design as
my cadwork 3D MCP connector.

```
Claude ──MCP (stdio)──► server/autocad_mcp_server.py ──TCP 127.0.0.1:53003──► ClaudeBridge plugin (inside acad.exe)
```

| Part | Runs in | What it does |
|---|---|---|
| `autocad_plugin/ClaudeBridge/` | AutoCAD (.NET 10, loaded at startup by a `.bundle`) | Listens on 127.0.0.1, runs each command on AutoCAD's main thread through the .NET API |
| `server/autocad_mcp_server.py` | your normal Python | The MCP server Claude talks to. It forwards each tool call to the bridge |

### Why it is split in two, and why the server is Python

- **No MCP inside AutoCAD.** AutoCAD 2027 ships Autodesk's own MCP plugin
  (`ModelContextProtocol` 0.4.0-preview), and all plugins share one process. The bridge
  references **no** MCP package. It uses only the .NET 10 shared framework
  (`System.Text.Json`, sockets) plus `Microsoft.CodeAnalysis.CSharp.Scripting` 4.10 for
  `execute_csharp`. The other Roslyn 4.10 assemblies are the ones in the AutoCAD folder.
- **The MCP server is Python (FastMCP)**, the same as the cadwork connector. The two
  connectors share the protocol, the conventions and the Python install.
  The server is a small stdio process, so Claude can restart it at any time without
  touching AutoCAD. When the bridge is unreachable, it checks whether `acad.exe` is running
  and tells Claude what is wrong.

## Requirements (verified on this machine)

| | |
|---|---|
| AutoCAD | 2027, release **R26.0** (acad.exe 26.0.118) |
| Runtime | **.NET 10** (`acdbmgd.runtimeconfig.json`: `net10.0`, WindowsDesktop) |
| API package | **AutoCAD.NET 26.0.0** (NuGet, net10.0, compile-time only) |
| Build | .NET 10 SDK (`winget install Microsoft.DotNet.SDK.10`) |
| Server | Python 3.10+ with `mcp` (`pip install -r server/requirements.txt`) |

## Installation

Close AutoCAD, then run:

```powershell
.\install.ps1                      # or: .\install.ps1 -Python C:\path\to\python.exe
```

It builds the plugin and deploys this bundle. **No admin rights are needed**, because it
installs per user:

```
%APPDATA%\Autodesk\ApplicationPlugins\ClaudeBridge.bundle\
    PackageContents.xml          (SeriesMin/SeriesMax = R26.0, LoadOnAutoCADStartup)
    Contents\ClaudeBridge.dll
    Contents\Microsoft.CodeAnalysis.CSharp.Scripting.dll
```

It also installs the server's Python dependencies and prints the MCP config entries.

Start AutoCAD. The command line shows `[Claude bridge] listening on 127.0.0.1:53003`. The
first time, AutoCAD may ask whether to load `ClaudeBridge.dll`; choose **Always Load**.

### Register with Claude

`install.ps1` prints both entries with your real paths. Below, replace
`C:\path\to\python.exe` and `C:\path\to\autocad-mcp` with yours.

**Claude Desktop**: edit `%APPDATA%\Claude\claude_desktop_config.json` and add the entry
under `mcpServers` (next to any other servers):

```json
{
  "mcpServers": {
    "autocad": {
      "command": "C:\\path\\to\\python.exe",
      "args": ["C:\\path\\to\\autocad-mcp\\server\\autocad_mcp_server.py"]
    }
  }
}
```

Then fully quit and reopen Claude Desktop.

**Claude Code**:

```powershell
claude mcp add autocad --scope user -- "C:\path\to\python.exe" "C:\path\to\autocad-mcp\server\autocad_mcp_server.py"
```

## Usage

Ask Claude things like:
- *"What's in this drawing? List the layers and count entities per layer."*
- *"Create layer A-WALL (red, 0.5 mm) and draw a 6 × 4 m room outline on it, closed polyline."*
- *"Insert block DOOR at 1200,0 rotated 90°, with attribute TAG = D01."*
- *"Move everything on layer TEMP 500 mm up, then zoom to it."*

Every tool call that changes the drawing is **one undo step** (undo group `CLAUDE`). Type
`U` in AutoCAD to revert the last thing Claude did, or let Claude call `undo`.

Commands inside AutoCAD:

| Command | |
|---|---|
| `CLAUDEBRIDGE` | Show bridge status (port, requests served) |
| `CLAUDEBRIDGESTART` | Start the listener again (after `stop_bridge` or `CLAUDEBRIDGESTOP`) |
| `CLAUDEBRIDGESTOP` | Stop listening |

Unlike the cadwork bridge, this bridge **does not block the AutoCAD UI**. You can keep
working while it listens. Requests wait until AutoCAD is idle. If you are in the middle of a
command for more than 30 s, Claude gets an "AutoCAD is busy" error instead of interfering.

### Tools

| Tool | Purpose |
|---|---|
| `status` | Version, open drawings, active drawing, **INSUNITS** (drawing units), current layer, bridge health |
| `list_documents`, `set_active_document`, `new_document` | Drawings (all other tools work on the active drawing) |
| `query_entities` | Filter by type (DXF name), layer, block name, bounding box; paginated; handles + properties |
| `get_entity_info` | Full properties by handle |
| `create_line`, `create_polyline` (2D/3D, closed, bulges), `create_circle`, `create_arc`, `create_text`, `create_mtext`, `create_hatch`, `create_dimension` (aligned/linear) | Create geometry with layer/color/linetype/lineweight |
| `insert_block` (attributes, optional import from a .dwg), `list_blocks`, `get_block_attributes` | Blocks |
| `list_layers`, `create_layer` (color, linetype, lineweight; also updates), `set_current_layer` | Layers |
| `modify_entities` | move / copy / rotate / scale / mirror, and set layer, color, linetype, lineweight, attribute values |
| `delete_entities`, `undo` | |
| `zoom` | extents / window / to handles |
| `export_dxf`, `save_as` | Files |
| `eval_lisp` | Evaluate an AutoLISP expression and return its value (errors come back as messages) |
| `execute_csharp` | Run a C# snippet in AutoCAD (Roslyn) with `Doc`, `Db`, `Tr`, `Ed` and helpers: the escape hatch |
| `stop_bridge` | Stop the listener (restart with `CLAUDEBRIDGESTART`) |

Coordinates are in **drawing units**: check `insunits` in `status` (Millimeters, Meters,
Inches…). Points are `[x, y]` or `[x, y, z]`. Angles are in degrees, counter-clockwise.
Handles are hex strings.

## How it works (bridge internals)

- **Threading**: socket threads only parse JSON. Every AutoCAD call is queued to the main
  thread. A hidden control's `BeginInvoke` wakes the queue immediately, and `Application.Idle`
  retries it. A request only runs while the editor is quiescent (no active command).
  `eval_lisp` and `undo` go through `ExecuteInCommandContextAsync`, because `acedEvaluateLisp`
  and `Editor.Command` need command context.
- **Undo, locking and transactions**: a modifying command runs under
  `LockDocument(Write, "CLAUDE", "CLAUDE", …)`, which makes it one undo group. Everything
  happens in one `Transaction`, which is committed on success. Any exception aborts it, so
  nothing is half-done, and the error goes back to Claude as JSON. Read-only commands
  (queries, zoom, export) take a read lock and create no undo step.
- **Errors never escape into AutoCAD**: every handler is wrapped. Plugin startup failures
  are written to `%LOCALAPPDATA%\ClaudeBridge\bridge.log`.

## Configuration

Set these as environment variables. On the bridge side they must be set before AutoCAD starts.

| Variable | Default | Side |
|---|---|---|
| `AUTOCAD_MCP_PORT` | `53003` | both |
| `AUTOCAD_MCP_HOST` | `127.0.0.1` | server |
| `AUTOCAD_MCP_TIMEOUT` | `120` s per command | server |
| `AUTOCAD_MCP_BUSY_TIMEOUT` | `30` s to wait for AutoCAD to become idle | bridge |
| `AUTOCAD_MCP_ALLOW_CSHARP` | `1`. Set to `0` to disable `execute_csharp` | bridge |
| `AUTOCAD_MCP_ALLOW_LISP` | `1`. Set to `0` to disable `eval_lisp` | bridge |

## Security

The bridge only listens on `127.0.0.1`. `execute_csharp` and `eval_lisp` can run any code
inside AutoCAD with your user's rights. Set the `ALLOW_*` variables to `0` if you don't want
that.

## Tests

```powershell
python -m pytest tests\test_server.py     # offline: MCP server against a fake bridge
python tests\smoke_test.py                # live: needs AutoCAD running; works in a NEW blank drawing
python tests\smoke_test.py --all          # + eval_lisp, execute_csharp, hatch, dimension, blocks, mirror, zoom, DXF
python tests\mcp_client.py status         # call any tool by hand: mcp_client.py <tool> '<json args>'
```

The smoke test drives the real MCP server over stdio, exactly like Claude does. It calls
status, creates a layer, draws a closed polyline, a circle and a text on it, queries them
back, moves and recolors the circle, deletes the text, and then checks that one `undo`
brings the text back and a second one reverts the move and recolor together.

## Solution layout

```
AutoCadMcp.sln
├─ autocad_plugin/ClaudeBridge/   C# plugin (ClaudeBridge.csproj, PackageContents.xml)
│    Plugin.cs        IExtensionApplication, CLAUDEBRIDGE* commands, Roslyn assembly resolver
│    BridgeServer.cs  TCP JSON-lines listener
│    MainThread.cs    main-thread queue (BeginInvoke + Idle, quiescence check)
│    Tools*.cs        command handlers; Info.cs entity → JSON; Acad.cs / Json.cs helpers
│    CSharpRunner.cs  execute_csharp (Roslyn scripting)
├─ server/            autocad_mcp_server.py, requirements.txt, AutoCadMcpServer.pyproj
├─ tests/             smoke_test.py, mcp_client.py, test_server.py
└─ install.ps1
```
