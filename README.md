# Plugin_MCPServer

A [Genie4](https://github.com/GenieClient/Genie4) plugin that hosts a minimal [Model Context Protocol](https://modelcontextprotocol.io/) (MCP) server inside the Genie client. AI clients (Copilot, Claude, etc.) can read DragonRealms game output, send commands, and query Genie variables.

The server speaks JSON-RPC 2.0 over HTTP POST (protocol version `2025-03-26`) and uses `System.Net.HttpListener`. There is no SSE/streaming support.

## Requirements

- .NET 10 (`net10.0-windows`)
- Genie4 with `Interfaces.dll` (referenced from the project directory)

## Build and install

1. Build the project: `dotnet build -c Release`
2. Copy the output `MCPServer.dll` to Genie's `Plugins` folder.
3. Start Genie and load the plugin. It starts the server on load and echoes the listening address.

Type `/mcpserver`, or use the plugin's `Show` action, to check whether the server is running and echo the address it's listening on.

## Configuration

On first load the plugin sets these Genie variables if they are empty:

| Variable | Default | Description |
|---|---|---|
| `MCPServer.Host` | `127.0.0.1` | Host to bind. `0.0.0.0`, `*` or `+` bind all interfaces (may require admin rights/URL ACL on Windows). |
| `MCPServer.Port` | `8765` | Base TCP port. See [Multiple clients](#multiple-clients). |
| `MCPServer.Endpoint` | `mcp` | URL path. |

Endpoint: `http://{Host}:{Port}/{Endpoint}/`, e.g. `http://127.0.0.1:8765/mcp/`.

The listener is bound only at startup. To change it, set a variable (for example `#var MCPServer.Port 9000`), then type `/mcpserver restart` or reload the plugin.

### Multiple clients

If the base port is in use, the server tries the next one, up to 10 ports in all (8765-8774 by default). The `MCPServer.Port` variable isn't changed. Type `/mcpserver` in each Genie window to see which port it got, and give your AI client one server entry per port. If `MCPServer.Host` is `localhost`, use `localhost` in the URL too; on Windows that server rejects `127.0.0.1` URLs.

Ports go to whichever Genie starts first, so a character can get a different port next time or after `/mcpserver restart`.

## Tools

| Tool | Arguments | Description |
|---|---|---|
| `read_game_text` | `sinceId` (int, default 0), `maxLines` (int, 1-2000, default: no limit), `source` (`text`, `xml`, `all`; default `text`), `window` (string, default `main`), `includeAllWindows` (bool, default false), `waitForPrompt` (bool, default false), `timeoutMs` (int, max 60000) | Returns buffered lines as `[id] text` (`all` adds `(source:window)`), ending with `lastId=N`. If earlier lines were dropped, adds `truncated=true firstId=N`. Pass `lastId` as `sinceId` to poll for new output. With `waitForPrompt: true`, waits up to `timeoutMs` (default 5000) for a settled prompt after `sinceId` and adds `promptReceived=true/false`. Without it, `timeoutMs` (default 0) waits for any new line after `sinceId`. |
| `send_command` | `command` (string, required), `timeoutMs` (int, default 5000, max 60000), `waitForRoundtime` (bool, default true; waits for roundtime to reach 0 before sending), `source`, `window` (string, default `main`), `includeAllWindows` (bool, default false) | Sends a command as if typed. Sends are serialized, so concurrent calls each get their own reply. By default waits for a settled prompt (`>`, `R>`, or an XML `<prompt>` tag that stays the newest line for about 300 ms) and returns the reply lines, `promptReceived=true/false`, and `lastId=N`. If the timeout passes first, returns what was received. With `timeoutMs: 0`, returns without waiting for the reply. |
| `list_items` | `command` (string, required), `timeoutMs` (int, default 5000) | Sends an inventory command such as `INV LIST`, waits for a settled prompt, and returns `{"items":[{"id","container","name"}],"promptReceived","lastId"}` parsed from the XML feed. Only container listings have item tags; worn-item lists from `INV` return no items. Serialized with other sends. |
| `get_status` | none | Returns `{"roundtime":N,"ready":bool,"lastId":N}`. `roundtime` is the seconds remaining; `ready` is true when it is 0. This is the preferred roundtime source. |
| `get_variable` | `name` (string, required) | Returns a Genie variable's value, using the name without `$`. Hand variables: `lefthand`, `righthand`, `lefthandnoun`, `lefthandid`, `righthandnoun`, `righthandid`. An empty `lefthand`/`righthand` returns `Empty`; the noun and ID variables return an empty string. `MCPServer.roundtime` returns the same seconds as `get_status`. |
| `clear_game_text` | none | Clears the buffer. Not needed for normal use; poll with `sinceId` instead. |

Invalid argument types return JSON-RPC error `-32602`. Out-of-range `maxLines` and `timeoutMs` values are clamped.

Supported MCP methods: `initialize`, `ping`, `tools/list`, `tools/call`. Notifications are accepted (HTTP 202) and batches are supported.

## Behavior notes

- Game text (`ParseText`) and XML (`ParseXML`) are buffered in memory, up to the latest 2000 lines. Text lines record the game window they came from; the main window is `main` (unnamed text), and stream windows use their stream name (for example `logons`). The `window` filter applies to text lines only; XML lines are not filtered by window. `window` defaults to `main`; use `includeAllWindows: true` to see every window.
- `send_command` and `list_items` share one gate, so commands run one at a time and each reply is read from its own baseline. This adds about 300 ms per command because the prompt must stay the newest line for that long before it counts as settled.
- Roundtime comes from Genie's `$roundtime` variable, which Genie updates on each prompt. It's already corrected for server clock skew and includes Genie's `RoundTimeOffset` setting.
- Buffering stops when the plugin is disabled; the server keeps running. Unloading the plugin stops the server.
- There is no authentication. Keep the host on `127.0.0.1` unless you trust the network, since `send_command` can control your character.

## Client configuration

Visual Studio (`.mcp.json`) or VS Code (`.vscode/mcp.json`):

```json
{
  "servers": {
	"genie": {
	  "type": "http",
	  "url": "http://127.0.0.1:8765/mcp/"
	}
  }
}
```

## Testing

With Genie running and connected, ask your AI client to "read the latest game text" or "send the command `look`".

Or call the server directly:

```powershell
Invoke-RestMethod -Uri http://127.0.0.1:8765/mcp/ -Method Post -ContentType application/json -Body '{"jsonrpc":"2.0","id":1,"method":"tools/list"}'
```
