"""Tiny MCP stdio client used by the smoke test: starts server/autocad_mcp_server.py exactly like
Claude would and calls its tools.

    python tests/mcp_client.py status
    python tests/mcp_client.py create_line '{"start": [0, 0], "end": [100, 0]}'
"""

import asyncio
import json
import sys
from contextlib import asynccontextmanager
from pathlib import Path

from mcp import ClientSession, StdioServerParameters
from mcp.client.stdio import stdio_client

SERVER = Path(__file__).resolve().parents[1] / "server" / "autocad_mcp_server.py"


class ToolFailed(Exception):
    pass


class Client:
    def __init__(self, session: ClientSession):
        self.session = session

    async def tools(self) -> list[str]:
        return [t.name for t in (await self.session.list_tools()).tools]

    async def call(self, name: str, /, **args):
        res = await self.session.call_tool(name, args)
        text = "\n".join(c.text for c in res.content if getattr(c, "type", "") == "text")
        # mcp 2.x uses snake_case attribute names, mcp 1.x camelCase
        if getattr(res, "is_error", None) or getattr(res, "isError", None):
            raise ToolFailed(f"{name}: {text}")
        structured = getattr(res, "structured_content", None) or getattr(res, "structuredContent", None)
        if isinstance(structured, dict):
            # FastMCP wraps non-dict return values as {"result": ...}
            return structured.get("result", structured) if set(structured) == {"result"} else structured
        try:
            return json.loads(text)
        except ValueError:
            return text


@asynccontextmanager
async def connect():
    params = StdioServerParameters(command=sys.executable, args=[str(SERVER)])
    async with stdio_client(params) as (read, write):
        async with ClientSession(read, write) as session:
            await session.initialize()
            yield Client(session)


async def _main(argv):
    async with connect() as client:
        if len(argv) < 2:
            print("\n".join(await client.tools()))
            return
        args = json.loads(argv[2]) if len(argv) > 2 else {}
        print(json.dumps(await client.call(argv[1], **args), indent=2, ensure_ascii=False))


if __name__ == "__main__":
    asyncio.run(_main(sys.argv))
