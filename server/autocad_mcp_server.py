"""MCP server that lets Claude drive AutoCAD 2027.

Claude <--stdio/MCP--> this server <--TCP JSON lines--> ClaudeBridge plugin (inside AutoCAD)

Run:  python autocad_mcp_server.py
Env:  AUTOCAD_MCP_HOST (default 127.0.0.1), AUTOCAD_MCP_PORT (default 53003),
      AUTOCAD_MCP_TIMEOUT seconds per command (default 120)
"""

import itertools
import json
import os
import socket
import subprocess
from typing import Any, Optional

try:  # mcp >= 2
    from mcp.server.mcpserver import MCPServer as _Server
    from mcp.server.mcpserver.exceptions import ToolError
except ImportError:  # mcp 1.x
    from mcp.server.fastmcp import FastMCP as _Server
    from mcp.server.fastmcp.exceptions import ToolError

HOST = os.environ.get("AUTOCAD_MCP_HOST", "127.0.0.1")
PORT = int(os.environ.get("AUTOCAD_MCP_PORT", "53003"))
TIMEOUT_S = float(os.environ.get("AUTOCAD_MCP_TIMEOUT", "120"))

Point = list[float]
Color = int | str

INSTRUCTIONS = """\
Tools for reading and editing the drawing open in AutoCAD 2027, through the ClaudeBridge plugin.
- Call `status` first. It reports the active drawing and its INSUNITS (e.g. Millimeters or
  Meters): all coordinates and lengths are in those drawing units. Points are [x, y] or [x, y, z].
- Angles are in degrees, counter-clockwise from the X axis.
- Entities are identified by their handle (hex string such as "2A3F"); every create/query tool
  returns handles plus layer, type and key geometry.
- Every modifying tool call is a single undo step in AutoCAD (the user can type U to revert it).
- Colors: ACI number (1-255), "ByLayer", "ByBlock", a name like "red", "r,g,b" or "#rrggbb".
"""

mcp = _Server("autocad", instructions=INSTRUCTIONS)
_ids = itertools.count(1)


class BridgeError(ToolError):
    """Raised for bridge/AutoCAD failures; its message is shown to Claude as-is."""


def _autocad_running() -> Optional[bool]:
    """True/False if we can tell whether acad.exe runs, None if we cannot."""
    try:
        out = subprocess.run(
            ["tasklist", "/FI", "IMAGENAME eq acad.exe", "/NH"],
            capture_output=True, text=True, timeout=5,
            creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
        ).stdout
        return "acad.exe" in out.lower()
    except Exception:
        return None


def _unreachable(exc: Exception) -> BridgeError:
    running = _autocad_running()
    if running is False:
        hint = "AutoCAD is not running. Ask the user to start AutoCAD 2027; the bridge loads automatically."
    elif running:
        hint = ("AutoCAD is running but the bridge is not listening. Ask the user to type "
                "CLAUDEBRIDGESTART at the AutoCAD command line (if it says the command is unknown, "
                "the ClaudeBridge bundle is not installed or AutoCAD blocked it at startup).")
    else:
        hint = "Make sure AutoCAD 2027 is running with the ClaudeBridge plugin loaded."
    return BridgeError(f"Cannot reach the AutoCAD bridge at {HOST}:{PORT} ({exc}). {hint}")


def send_command(command: str, params: Optional[dict] = None) -> Any:
    """Send one command to the AutoCAD bridge and return its result."""
    request = {"id": next(_ids), "command": command, "params": params or {}}
    try:
        with socket.create_connection((HOST, PORT), timeout=5) as sock:
            sock.settimeout(TIMEOUT_S)
            sock.sendall((json.dumps(request) + "\n").encode("utf-8"))
            buf = b""
            while b"\n" not in buf:
                chunk = sock.recv(1 << 20)
                if not chunk:
                    raise BridgeError("AutoCAD bridge closed the connection")
                buf += chunk
    except socket.timeout as exc:
        raise BridgeError(
            f"AutoCAD did not answer within {TIMEOUT_S:.0f} s. It may be busy with a long "
            "operation or waiting in a dialog."
        ) from exc
    except ConnectionRefusedError as exc:
        raise _unreachable(exc) from exc
    except OSError as exc:
        raise _unreachable(exc) from exc
    response = json.loads(buf.split(b"\n", 1)[0].decode("utf-8"))
    if not response.get("ok"):
        detail = response.get("traceback") or ""
        raise BridgeError(f"AutoCAD error: {response.get('error')}\n{detail}".strip())
    return response.get("result")


def _clean(**kwargs) -> dict:
    return {k: v for k, v in kwargs.items() if v is not None}


# ------------------------------------------------------------------ tools

@mcp.tool()
def status() -> dict:
    """AutoCAD version, open drawings, the active drawing with its INSUNITS (drawing units)
    and current layer, and bridge health. Call this first."""
    result = send_command("status")
    result["server"] = {"host": HOST, "port": PORT, "timeout_s": TIMEOUT_S}
    return result


@mcp.tool()
def list_documents() -> dict:
    """List open drawings (name, path, INSUNITS, current layer, which one is active)."""
    return send_command("list_documents")


@mcp.tool()
def set_active_document(name: Optional[str] = None, index: Optional[int] = None) -> dict:
    """Make an open drawing the active one, by file name, full path or index from list_documents.
    All other tools work on the active drawing."""
    return send_command("set_active_document", _clean(name=name, index=index))


@mcp.tool()
def new_document(template: str = "acadiso.dwt") -> dict:
    """Create a new drawing from a template (acadiso.dwt = metric/mm, acad.dwt = imperial/inch)
    and make it active."""
    return send_command("new_document", {"template": template})


# ------------------------------------------------------------- query

@mcp.tool()
def query_entities(
    type: Optional[list[str]] = None,
    layer: Optional[list[str]] = None,
    block_name: Optional[list[str]] = None,
    bbox: Optional[list[Point]] = None,
    bbox_mode: str = "intersects",
    space: str = "model",
    detail: str = "full",
    offset: int = 0,
    limit: int = 100,
) -> dict:
    """Find entities in the drawing. Filters (all optional, combined with AND; wildcards * and ?):
    type = DXF names such as LINE, LWPOLYLINE, CIRCLE, ARC, TEXT, MTEXT, INSERT, HATCH, DIMENSION;
    layer = layer names; block_name = block names (INSERT only); bbox = [[xmin, ymin], [xmax, ymax]]
    with bbox_mode 'intersects' or 'inside'. space: 'model', 'current', a layout name or 'all'.
    detail: 'full' (all properties) or 'summary' (handle, type, layer, bbox).
    Paginated: up to `limit` (max 1000) results from `offset`; use next_offset for the next page."""
    return send_command("query_entities", _clean(
        type=type, layer=layer, block_name=block_name, bbox=bbox, bbox_mode=bbox_mode,
        space=space, detail=detail, offset=offset, limit=limit))


@mcp.tool()
def get_entity_info(handles: list[str]) -> dict:
    """Full properties of entities by handle: type, layer, color, linetype, lineweight, bbox and
    type-specific geometry (points, vertices + bulges, radius, text, attributes...)."""
    return {"entities": send_command("get_entity_info", {"handles": handles})}


# ------------------------------------------------------------ create

_PROPS_DOC = """
    Common options: layer (must exist), color, linetype, lineweight (mm, e.g. 0.25),
    space ('model' default, 'current' or a layout name). Returns the new entity's properties."""


def _with_props(fn):
    fn.__doc__ = (fn.__doc__ or "") + _PROPS_DOC
    return fn


@mcp.tool()
@_with_props
def create_line(
    start: Point,
    end: Point,
    layer: Optional[str] = None,
    color: Optional[Color] = None,
    linetype: Optional[str] = None,
    lineweight: Optional[float | str] = None,
    space: Optional[str] = None,
) -> dict:
    """Draw a line from start to end (drawing units)."""
    return send_command("create_line", _clean(
        start=start, end=end, layer=layer, color=color, linetype=linetype,
        lineweight=lineweight, space=space))


@mcp.tool()
@_with_props
def create_polyline(
    points: list[Point],
    closed: bool = False,
    bulges: Optional[list[float]] = None,
    kind: str = "auto",
    width: Optional[float] = None,
    layer: Optional[str] = None,
    color: Optional[Color] = None,
    linetype: Optional[str] = None,
    lineweight: Optional[float | str] = None,
    space: Optional[str] = None,
) -> dict:
    """Draw a polyline through points. bulges[i] makes segment i (from point i to i+1) an arc:
    bulge = tan(included_angle / 4), positive = counter-clockwise, 1 = semicircle, 0 = straight.
    kind: 'auto' (2D LWPOLYLINE if all points share one Z, else 3D), '2d' or '3d' (no bulges).
    width = constant 2D polyline width."""
    return send_command("create_polyline", _clean(
        points=points, closed=closed, bulges=bulges, kind=kind, width=width, layer=layer,
        color=color, linetype=linetype, lineweight=lineweight, space=space))


@mcp.tool()
@_with_props
def create_circle(
    center: Point,
    radius: Optional[float] = None,
    diameter: Optional[float] = None,
    layer: Optional[str] = None,
    color: Optional[Color] = None,
    linetype: Optional[str] = None,
    lineweight: Optional[float | str] = None,
    space: Optional[str] = None,
) -> dict:
    """Draw a circle from center and radius (or diameter)."""
    return send_command("create_circle", _clean(
        center=center, radius=radius, diameter=diameter, layer=layer, color=color,
        linetype=linetype, lineweight=lineweight, space=space))


@mcp.tool()
@_with_props
def create_arc(
    center: Optional[Point] = None,
    radius: Optional[float] = None,
    start_angle: Optional[float] = None,
    end_angle: Optional[float] = None,
    start: Optional[Point] = None,
    mid: Optional[Point] = None,
    end: Optional[Point] = None,
    layer: Optional[str] = None,
    color: Optional[Color] = None,
    linetype: Optional[str] = None,
    lineweight: Optional[float | str] = None,
    space: Optional[str] = None,
) -> dict:
    """Draw an arc, either from center + radius + start_angle + end_angle (degrees, the arc runs
    counter-clockwise from start to end), or through three points start, mid, end."""
    return send_command("create_arc", _clean(
        center=center, radius=radius, start_angle=start_angle, end_angle=end_angle,
        start=start, mid=mid, end=end, layer=layer, color=color, linetype=linetype,
        lineweight=lineweight, space=space))


@mcp.tool()
@_with_props
def create_text(
    text: str,
    position: Point,
    height: Optional[float] = None,
    rotation: float = 0,
    justify: str = "BaseLeft",
    style: Optional[str] = None,
    layer: Optional[str] = None,
    color: Optional[Color] = None,
    space: Optional[str] = None,
) -> dict:
    """Single-line text (TEXT). height in drawing units (default TEXTSIZE), rotation in degrees.
    justify: BaseLeft (default), BaseCenter, BaseRight, MiddleCenter, TopLeft, TopCenter, TopRight,
    MiddleLeft, MiddleRight, BottomLeft, BottomCenter, BottomRight (or Left/Center/Right/Middle);
    position is the justification point. style = text style name."""
    return send_command("create_text", _clean(
        text=text, position=position, height=height, rotation=rotation, justify=justify,
        style=style, layer=layer, color=color, space=space))


@mcp.tool()
@_with_props
def create_mtext(
    contents: str,
    location: Point,
    height: Optional[float] = None,
    width: float = 0,
    rotation: float = 0,
    attachment: str = "TopLeft",
    style: Optional[str] = None,
    layer: Optional[str] = None,
    color: Optional[Color] = None,
    space: Optional[str] = None,
) -> dict:
    """Multiline text (MTEXT). contents may use MTEXT codes (\\P = new paragraph). width = wrap
    width (0 = no wrapping). attachment: TopLeft, TopCenter, TopRight, MiddleLeft, MiddleCenter,
    MiddleRight, BottomLeft, BottomCenter, BottomRight."""
    return send_command("create_mtext", _clean(
        contents=contents, location=location, height=height, width=width, rotation=rotation,
        attachment=attachment, style=style, layer=layer, color=color, space=space))


@mcp.tool()
@_with_props
def create_hatch(
    boundary_handles: Optional[list[str]] = None,
    boundary_points: Optional[list[Point]] = None,
    pattern: str = "SOLID",
    scale: float = 1.0,
    angle: float = 0,
    associative: bool = True,
    layer: Optional[str] = None,
    color: Optional[Color] = None,
    space: Optional[str] = None,
) -> dict:
    """Hatch the inside of closed boundaries: boundary_handles = closed entities (closed
    polylines, circles, ...; inner ones become islands), and/or boundary_points = a polygon.
    pattern: SOLID, ANSI31, ANSI37, AR-CONC, NET, DOTS... angle in degrees. associative applies to
    boundary_handles only."""
    return send_command("create_hatch", _clean(
        boundary_handles=boundary_handles, boundary_points=boundary_points, pattern=pattern,
        scale=scale, angle=angle, associative=associative, layer=layer, color=color, space=space))


@mcp.tool()
@_with_props
def create_dimension(
    p1: Point,
    p2: Point,
    dim_line_point: Point,
    kind: str = "aligned",
    rotation: float = 0,
    text_override: Optional[str] = None,
    style: Optional[str] = None,
    layer: Optional[str] = None,
    color: Optional[Color] = None,
    space: Optional[str] = None,
) -> dict:
    """Dimension between p1 and p2; dim_line_point sets where the dimension line sits.
    kind 'aligned' (parallel to p1-p2) or 'linear' (measured along `rotation` degrees: 0 =
    horizontal, 90 = vertical). text_override replaces the measured text ("<>" = measured value).
    style = dimension style name (default: current)."""
    return send_command("create_dimension", _clean(
        p1=p1, p2=p2, dim_line_point=dim_line_point, kind=kind, rotation=rotation,
        text_override=text_override, style=style, layer=layer, color=color, space=space))


# ------------------------------------------------------------ blocks

@mcp.tool()
@_with_props
def insert_block(
    name: str,
    position: Point,
    scale: Optional[float | list[float]] = None,
    rotation: float = 0,
    attributes: Optional[dict[str, str]] = None,
    source_file: Optional[str] = None,
    layer: Optional[str] = None,
    color: Optional[Color] = None,
    space: Optional[str] = None,
) -> dict:
    """Insert a block reference. attributes = {TAG: value}; tags not given keep their default.
    scale is a number or [sx, sy, sz]; rotation in degrees. If the block is not defined in the
    drawing, source_file (full path to a .dwg) is imported as block `name`."""
    return send_command("insert_block", _clean(
        name=name, position=position, scale=scale, rotation=rotation, attributes=attributes,
        source_file=source_file, layer=layer, color=color, space=space))


@mcp.tool()
def list_blocks(include_anonymous: bool = False) -> dict:
    """Block definitions in the drawing with attribute definitions (tag, prompt, default),
    reference count, dynamic/xref flags."""
    return send_command("list_blocks", {"include_anonymous": include_anonymous})


@mcp.tool()
def get_block_attributes(handles: list[str]) -> dict:
    """Attribute values ({TAG: value}) of block references. To change them use
    modify_entities(handles, attributes={...})."""
    return {"blocks": send_command("get_block_attributes", {"handles": handles})}


# ------------------------------------------------------------ layers

@mcp.tool()
def list_layers() -> dict:
    """All layers with color, linetype, lineweight, on/frozen/locked/plottable and which is current."""
    return send_command("list_layers")


@mcp.tool()
def create_layer(
    name: str,
    color: Optional[Color] = None,
    linetype: Optional[str] = None,
    lineweight: Optional[float | str] = None,
    description: Optional[str] = None,
    plot: Optional[bool] = None,
    on: Optional[bool] = None,
    frozen: Optional[bool] = None,
    locked: Optional[bool] = None,
    set_current: bool = False,
) -> dict:
    """Create a layer, or update the given properties if it already exists ('existed' in the result).
    linetype is loaded from acadiso.lin/acad.lin if needed (e.g. DASHED, HIDDEN, CENTER).
    lineweight in mm (0.25, 0.35, 0.5...)."""
    return send_command("create_layer", _clean(
        name=name, color=color, linetype=linetype, lineweight=lineweight, description=description,
        plot=plot, on=on, frozen=frozen, locked=locked, set_current=set_current))


@mcp.tool()
def set_current_layer(name: str) -> dict:
    """Make a layer current (new entities without an explicit layer go there)."""
    return send_command("set_current_layer", {"name": name})


# ------------------------------------------------------------ modify

@mcp.tool()
def modify_entities(
    handles: list[str],
    operation: str = "none",
    vector: Optional[Point] = None,
    base_point: Optional[Point] = None,
    angle: Optional[float] = None,
    factor: Optional[float] = None,
    mirror_line: Optional[list[Point]] = None,
    erase_source: bool = False,
    layer: Optional[str] = None,
    color: Optional[Color] = None,
    linetype: Optional[str] = None,
    lineweight: Optional[float | str] = None,
    attributes: Optional[dict[str, str]] = None,
) -> dict:
    """Transform and/or change properties of entities (one undo step).
    operation: 'none' | 'move' (vector) | 'copy' (vector; returns the new handles) |
    'rotate' (base_point, angle in degrees CCW) | 'scale' (base_point, factor) |
    'mirror' (mirror_line [[x1,y1],[x2,y2]]; keeps the originals unless erase_source=true).
    layer/color/linetype/lineweight/attributes ({TAG: value}, block references) are applied to the
    resulting entities (the copies for copy/mirror)."""
    return send_command("modify_entities", _clean(
        handles=handles, operation=operation, vector=vector, base_point=base_point, angle=angle,
        factor=factor, mirror_line=mirror_line, erase_source=erase_source, layer=layer,
        color=color, linetype=linetype, lineweight=lineweight, attributes=attributes))


@mcp.tool()
def delete_entities(handles: list[str]) -> dict:
    """Erase entities by handle (one undo step). Confirm with the user before deleting anything
    they did not ask you to create."""
    return send_command("delete_entities", {"handles": handles})


@mcp.tool()
def undo(steps: int = 1) -> dict:
    """Undo the last `steps` operations in AutoCAD (each Claude tool call that changed the drawing
    is one step). Runs right after this call returns."""
    return send_command("undo", {"steps": steps})


# -------------------------------------------------------- view / files

@mcp.tool()
def zoom(
    mode: str = "extents",
    p1: Optional[Point] = None,
    p2: Optional[Point] = None,
    handles: Optional[list[str]] = None,
    margin: float = 0.05,
) -> dict:
    """Zoom the active view: mode 'extents' (everything in the current space), 'window' (p1, p2
    corners) or 'handles' (fit the given entities). margin = extra border as a fraction."""
    return send_command("zoom", _clean(mode=mode, p1=p1, p2=p2, handles=handles, margin=margin))


@mcp.tool()
def export_dxf(path: str, version: str = "current", overwrite: bool = False, precision: int = 16) -> dict:
    """Write the active drawing to a DXF file (absolute path). The drawing itself is not renamed.
    version: current, 2013, 2010, 2007, 2004, 2000."""
    return send_command("export_dxf", _clean(path=path, version=version, overwrite=overwrite, precision=precision))


@mcp.tool()
def save_as(path: str, version: str = "current", overwrite: bool = False) -> dict:
    """Save the active drawing as a .dwg (absolute path); the drawing then refers to that file.
    Ask the user before overwriting an existing file."""
    return send_command("save_as", _clean(path=path, version=version, overwrite=overwrite))


# ---------------------------------------------------------- escape hatches

@mcp.tool()
def eval_lisp(expression: str) -> dict:
    """Evaluate one AutoLISP expression in the active drawing and return its value, e.g.
    '(getvar "LTSCALE")', '(tblsearch "LAYER" "0")', '(setvar "PDMODE" 3)'.
    Lists become JSON arrays, enames {"ename": handle}, dotted pairs {"car", "cdr"}."""
    return send_command("eval_lisp", {"expression": expression})


@mcp.tool()
def execute_csharp(code: str, args: Optional[dict] = None) -> dict:
    """Run a C# script inside AutoCAD (Roslyn scripting) for anything the other tools don't cover.
    The script runs on AutoCAD's main thread with the document write-locked and a transaction open
    (committed on success, rolled back if it throws; one undo step). Globals: Doc, Db, Tr, Ed,
    Args (JsonObject from `args`), Print(obj), Id(handle) -> ObjectId, Ent(handle, forWrite=false)
    -> Entity, ModelSpace(forWrite=false), Add(entity) -> appends to model space,
    Describe(entity) -> JSON. Imported: System, System.Linq, System.Collections.Generic,
    System.Text.Json.Nodes and Autodesk.AutoCAD.{ApplicationServices, DatabaseServices, Geometry,
    EditorInput, Colors}. The value of the last expression (or `return x;`) is returned as JSON
    (ObjectIds become handles, entities their properties). Don't use await.
    Example: `var c = new Circle(new Point3d(0,0,0), Vector3d.ZAxis, 50); c.SetDatabaseDefaults(Db); Add(c); return c.Handle.ToString();`
    Tell the user what the code will do before running anything destructive."""
    return send_command("execute_csharp", _clean(code=code, args=args))


@mcp.tool()
def stop_bridge() -> str:
    """Stop the bridge listener inside AutoCAD. The user can start it again by typing
    CLAUDEBRIDGESTART in AutoCAD."""
    return send_command("stop")


def main():
    mcp.run()


if __name__ == "__main__":
    main()
