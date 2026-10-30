"""Offline tests for the MCP server (no AutoCAD needed): a fake bridge speaks the JSON-lines
protocol on a free port. Run: python -m pytest tests/test_server.py
"""

import importlib.util
import json
import socket
import threading
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]


def _load_server(monkeypatch, port):
    monkeypatch.setenv("AUTOCAD_MCP_PORT", str(port))
    spec = importlib.util.spec_from_file_location("autocad_mcp_server", ROOT / "server/autocad_mcp_server.py")
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


def _free_port():
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


class FakeBridge:
    """Answers each request with handler(command, params) -> (ok, payload)."""

    def __init__(self, port, handler):
        self.requests = []
        self.handler = handler
        self.srv = socket.create_server(("127.0.0.1", port))
        threading.Thread(target=self._serve, daemon=True).start()

    def _serve(self):
        while True:
            try:
                conn, _ = self.srv.accept()
            except OSError:
                return
            with conn:
                buf = b""
                while b"\n" not in buf:
                    chunk = conn.recv(65536)
                    if not chunk:
                        break
                    buf += chunk
                req = json.loads(buf.split(b"\n")[0])
                self.requests.append(req)
                ok, payload = self.handler(req["command"], req["params"])
                resp = {"id": req["id"], "ok": ok, ("result" if ok else "error"): payload}
                conn.sendall((json.dumps(resp) + "\n").encode())

    def close(self):
        self.srv.close()


@pytest.fixture()
def port():
    return _free_port()


def test_forwards_command_and_params(monkeypatch, port):
    bridge = FakeBridge(port, lambda cmd, p: (True, {"handle": "2A", "echo": p}))
    server = _load_server(monkeypatch, port)
    res = server.create_line([0, 0], [10, 5], layer="A-WALL", color="red")
    assert bridge.requests[-1]["command"] == "create_line"
    assert bridge.requests[-1]["params"] == {"start": [0, 0], "end": [10, 5], "layer": "A-WALL", "color": "red"}
    assert res["handle"] == "2A"
    bridge.close()


def test_none_arguments_are_not_sent(monkeypatch, port):
    bridge = FakeBridge(port, lambda cmd, p: (True, {"entities": []}))
    server = _load_server(monkeypatch, port)
    server.query_entities(layer=["0"])
    assert "type" not in bridge.requests[-1]["params"]
    assert bridge.requests[-1]["params"]["layer"] == ["0"]
    bridge.close()


def test_bridge_error_is_raised(monkeypatch, port):
    bridge = FakeBridge(port, lambda cmd, p: (False, "Layer 'X' does not exist."))
    server = _load_server(monkeypatch, port)
    with pytest.raises(server.BridgeError, match="Layer 'X' does not exist"):
        server.create_line([0, 0], [1, 1], layer="X")
    bridge.close()


def test_unreachable_bridge_gives_clear_error(monkeypatch, port):
    server = _load_server(monkeypatch, port)  # nothing listens on this port
    with pytest.raises(server.BridgeError, match="Cannot reach the AutoCAD bridge"):
        server.status()


def test_list_results_are_wrapped(monkeypatch, port):
    bridge = FakeBridge(port, lambda cmd, p: (True, [{"handle": h} for h in p["handles"]]))
    server = _load_server(monkeypatch, port)
    assert server.get_entity_info(["1", "2"]) == {"entities": [{"handle": "1"}, {"handle": "2"}]}
    bridge.close()
