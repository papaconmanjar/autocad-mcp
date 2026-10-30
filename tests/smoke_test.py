"""Live smoke test against a running AutoCAD 2027 with the ClaudeBridge plugin.

It talks to the MCP server over stdio exactly like Claude does. It never touches your open
drawings: it creates a new blank drawing (acadiso.dwt) first and works only there.

    python tests/smoke_test.py            # core checks
    python tests/smoke_test.py --all      # also eval_lisp, execute_csharp, hatch, dimension, blocks, export

Steps: status -> new blank drawing -> create layer -> closed polyline + circle + text on it ->
query them back -> modify (move) the circle -> delete the text -> undo restores the text ->
undo again puts the circle back.
"""

import asyncio
import math
import os
import sys
import tempfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from mcp_client import connect  # noqa: E402

LAYER = "CLAUDE_SMOKE"
results = []


def check(name, condition, detail=""):
    results.append(bool(condition))
    mark = "PASS" if condition else "FAIL"
    print(f"  [{mark}] {name}" + (f"  ({detail})" if detail and not condition else ""))
    return condition


def close(a, b, tol=1e-6):
    return all(math.isclose(x, y, abs_tol=tol) for x, y in zip(a, b))


async def core(c):
    print("status")
    st = await c.call("status")
    check("bridge answers", st["bridge"]["port"])
    check("AutoCAD R26 (2027)", str(st.get("acadver", "")).startswith("26."), st.get("acadver"))

    print("new blank drawing")
    doc = await c.call("new_document", template="acadiso.dwt")
    check("new drawing is active", doc["is_active"], doc)
    print(f"    drawing: {doc['name']}, INSUNITS = {doc['insunits']['name']}")
    empty = await c.call("query_entities", detail="summary")
    check("drawing is empty", empty["total"] == 0, empty["total"])

    print("layer")
    layer = await c.call("create_layer", name=LAYER, color=3, linetype="DASHED", lineweight=0.35)
    check("layer created", layer["name"] == LAYER and layer["color"] == 3 and layer["linetype"] == "DASHED", layer)
    layers = await c.call("list_layers")
    check("layer listed", any(l["name"] == LAYER for l in layers["layers"]))

    print("geometry on the layer")
    pl = await c.call("create_polyline", points=[[0, 0], [4000, 0], [4000, 3000], [0, 3000]],
                      bulges=[0, 0.5, 0, 0], closed=True, layer=LAYER)
    check("closed polyline", pl["type"] == "LWPOLYLINE" and pl["closed"] and len(pl["vertices"]) == 4, pl)
    circle = await c.call("create_circle", center=[2000, 1500], radius=500, layer=LAYER)
    check("circle", circle["type"] == "CIRCLE" and math.isclose(circle["radius"], 500), circle)
    text = await c.call("create_text", text="Claude smoke test", position=[100, 3200], height=250, layer=LAYER)
    check("text", text["type"] == "TEXT" and text["text"] == "Claude smoke test", text)

    print("query back")
    q = await c.call("query_entities", layer=[LAYER])
    handles = {e["handle"] for e in q["entities"]}
    check("3 entities on the layer", q["total"] == 3, q["total"])
    check("handles match", handles == {pl["handle"], circle["handle"], text["handle"]}, handles)
    page = await c.call("query_entities", layer=[LAYER], limit=2)
    check("pagination", page["returned"] == 2 and page["next_offset"] == 2, page)
    circles = await c.call("query_entities", type=["CIRCLE"], bbox=[[1000, 1000], [3000, 2000]], bbox_mode="inside")
    check("type + bbox filter", circles["total"] == 1 and circles["entities"][0]["handle"] == circle["handle"])

    print("modify / delete / undo")
    moved = await c.call("modify_entities", handles=[circle["handle"]], operation="move", vector=[1000, 0, 0], color="red")
    info = (await c.call("get_entity_info", handles=[circle["handle"]]))["entities"][0]
    check("circle moved", close(info["center"], [3000, 1500, 0]), info["center"])
    check("circle recolored", info["color"] == 1, info["color"])
    deleted = await c.call("delete_entities", handles=[text["handle"]])
    check("text deleted", deleted["deleted"] == 1)
    after = await c.call("query_entities", layer=[LAYER], detail="summary")
    check("2 entities left", after["total"] == 2, after["total"])

    await c.call("undo", steps=1)
    restored = await c.call("query_entities", layer=[LAYER], detail="summary")
    check("one undo restores the deleted text", restored["total"] == 3, restored["total"])
    await c.call("undo", steps=1)
    info = (await c.call("get_entity_info", handles=[circle["handle"]]))["entities"][0]
    check("one more undo reverts the move + recolor as one step",
          close(info["center"], [2000, 1500, 0]) and info["color"] == "ByLayer", info)
    return doc


async def step(name, coro):
    """Run one extended check; a failure is recorded and the test goes on."""
    try:
        await coro
    except Exception as exc:
        check(name, False, f"{type(exc).__name__}: {exc}"[:400])


async def extended(c):
    print("extended")

    async def lisp():
        r = await c.call("eval_lisp", expression='(list (getvar "INSUNITS") (+ 1 2) "abc" (list 1.5 2.5 0.0))')
        check("eval_lisp", r["result"][0] == 4 and r["result"][1] == 3 and r["result"][2] == "abc", r)
        try:
            await c.call("eval_lisp", expression="(car nil")
            check("eval_lisp rejects unbalanced input", False)
        except Exception as exc:
            check("eval_lisp rejects unbalanced input", "Unbalanced" in str(exc), exc)
        try:
            await c.call("eval_lisp", expression="(/ 1 0)")
            check("eval_lisp reports LISP errors", False)
        except Exception as exc:
            check("eval_lisp reports LISP errors", "divide by zero" in str(exc).lower(), exc)

    async def csharp():
        cs = await c.call("execute_csharp", code=(
            'var l = new Line(new Point3d(0,0,0), new Point3d(Args["len"]!.GetValue<double>(),0,0));'
            "l.SetDatabaseDefaults(Db); Add(l); Print(\"hello\"); return l;"), args={"len": 1234})
        check("execute_csharp", math.isclose(cs["result"]["length"], 1234) and cs["output"].strip() == "hello", cs)
        try:
            await c.call("execute_csharp", code="throw new System.Exception(\"boom\");")
            check("execute_csharp error is reported", False)
        except Exception as exc:
            check("execute_csharp error is reported", "boom" in str(exc), exc)

    async def annotation():
        rect = await c.call("create_polyline", points=[[5000, 0], [7000, 0], [7000, 1000], [5000, 1000]], closed=True)
        hatch = await c.call("create_hatch", boundary_handles=[rect["handle"]], pattern="ANSI31", scale=20)
        check("hatch", hatch["type"] == "HATCH" and hatch["loops"] == 1, hatch)
        dim = await c.call("create_dimension", p1=[5000, 0], p2=[7000, 0], dim_line_point=[6000, -500], kind="linear")
        check("dimension", math.isclose(dim["measurement"], 2000), dim)
        mt = await c.call("create_mtext", contents="Line 1\\PLine 2", location=[0, 4000], height=200, width=3000)
        check("mtext", mt["type"] == "MTEXT", mt)

    async def arcs():
        arc = await c.call("create_arc", start=[0, -1000], mid=[500, -500], end=[1000, -1000])
        check("arc (3 points)", math.isclose(arc["radius"], 500) and close(arc["center"], [500, -1000, 0]), arc)
        mirror = await c.call("modify_entities", handles=[arc["handle"]], operation="mirror", mirror_line=[[0, -2000], [1, -2000]])
        m = mirror["entities"][0]
        check("mirror (copy)", mirror["handles"][0] != arc["handle"] and close(m["center"], [500, -3000, 0]), m)

    async def blocks():
        await c.call("execute_csharp", code=(
            'var bt = (BlockTable)Tr.GetObject(Db.BlockTableId, OpenMode.ForWrite);'
            'var b = new BlockTableRecord { Name = "SMOKE_TAG" }; bt.Add(b); Tr.AddNewlyCreatedDBObject(b, true);'
            'var circ = new Circle(Point3d.Origin, Vector3d.ZAxis, 100); b.AppendEntity(circ); Tr.AddNewlyCreatedDBObject(circ, true);'
            'var ad = new AttributeDefinition(new Point3d(0,-150,0), "?", "ROOM", "Room name", Db.Textstyle) { Height = 80 };'
            'b.AppendEntity(ad); Tr.AddNewlyCreatedDBObject(ad, true); return b.Name;'))
        listed = await c.call("list_blocks")
        check("block definition listed", any(b["name"] == "SMOKE_TAG" for b in listed["blocks"]), listed)
        ins = await c.call("insert_block", name="SMOKE_TAG", position=[8000, 500], attributes={"ROOM": "Kitchen"})
        attrs = (await c.call("get_block_attributes", handles=[ins["handle"]]))["blocks"]
        check("insert_block with attributes", attrs[0]["attributes"].get("ROOM") == "Kitchen", attrs)
        await c.call("modify_entities", handles=[ins["handle"]], attributes={"ROOM": "Bath"})
        attrs = (await c.call("get_block_attributes", handles=[ins["handle"]]))["blocks"]
        check("attribute changed", attrs[0]["attributes"].get("ROOM") == "Bath", attrs)
        copy = await c.call("modify_entities", handles=[ins["handle"]], operation="copy", vector=[0, 1000])
        check("copy keeps attributes", copy["entities"][0]["attributes"].get("ROOM") == "Bath", copy)
        q = await c.call("query_entities", block_name=["SMOKE_*"], detail="summary")
        check("query by block name", q["total"] == 2, q["total"])

    async def view_and_files():
        zoom = await c.call("zoom", mode="extents")
        check("zoom extents", zoom["view_width"] > 0, zoom)
        out = os.path.join(tempfile.gettempdir(), "claude_smoke.dxf")
        dxf = await c.call("export_dxf", path=out, overwrite=True)
        check("export_dxf", dxf["bytes"] > 1000, dxf)

    for name, fn in [("eval_lisp", lisp), ("execute_csharp", csharp), ("hatch/dimension/mtext", annotation),
                     ("arc/mirror", arcs), ("blocks", blocks), ("zoom/export", view_and_files)]:
        await step(name, fn())


async def main():
    async with connect() as c:
        await core(c)
        if "--all" in sys.argv:
            await extended(c)
    passed = sum(results)
    print(f"\n{passed}/{len(results)} checks passed")
    print("The test drawing is left open (unsaved) so you can inspect it; close it without saving.")
    sys.exit(0 if passed == len(results) else 1)


if __name__ == "__main__":
    asyncio.run(main())
