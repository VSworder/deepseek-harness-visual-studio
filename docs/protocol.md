# Visual Studio bridge protocol

The [gate plugin](../packages/dsh-plugin-vs-gate/lib/index.js) intercepts file tools
at DSH's `tools/pre-execute` event. [BridgeServer](../src/DeepSeekHarness.Bridge/BridgeServer.cs)
serves the VS review window and read-only IDE tools on `http://127.0.0.1:<port>/`.
All routes require `x-dsh-vs-authorization: <token>`, including `/health`.

## Discovery

The VSIX extracts the plugin under `%LOCALAPPDATA%\DeepSeekHarness\dsh-plugin\`.
The generated `vs-bridge\dsh-patch.yml` mounts the `index.js` **file** by URL. A
directory URL fails module loading. The plugin mounts the MCP client through DSH's
loader. The patch leaves approval and sandbox settings unchanged.

- **VS menu launch.** The per-instance `start-<pid>.cmd` sets `DSH_VS_BRIDGE_PORT`
  and `DSH_VS_BRIDGE_TOKEN`. With a valid pair the plugin contacts only this bridge.
  DSH Web and the optional TUI use the same patch and bridge.
- **Discovery by lock file.** Without that pair, a manual patch or standalone plugin
  scans `%LOCALAPPDATA%\DeepSeekHarness\vs-bridge\*.lock`. A lock contains `port`,
  `authToken`, `pid` and `workspaceFolders`. Visual Studio reaps stale process IDs
  on startup. The plugin accepts UTF-8 with or without a BOM and uses the actual
  review request to test availability.

For review, the plugin ranks locks against `exec.agent.session.header.cwd`, falling
back to the process directory when no session directory is available. Exact matches
rank first, followed by a containing workspace, a workspace inside the session directory,
then unrelated workspaces. Ties retain discovery order. A failed request can move to
the next candidate. A valid response ends the search.

## POST /permission

The plugin sends UTF-8 JSON with `Content-Type: application/json; charset=utf-8`.
It reconstructs supported `write`, `edit` and `str_replace_editor` mutations.
Reads and shell commands never use this endpoint.

| Field | Meaning |
| --- | --- |
| `filePath` | Absolute target path. Relative `write` and `edit` paths resolve against the session directory |
| `currentContents` | Current UTF-8 file text, or an empty string for a new file |
| `newContents` | Full proposed text |
| `cwd` | Session directory used by VS for workspace matching |
| `toolName` | DSH tool name supplied for context |
| `callId` | DSH call identifier used to correlate in-flight reviews when available |

The bridge accepts the session directory when it matches a workspace, contains it or
is inside it. This comparison is case-insensitive and respects directory boundaries.
It routes requests by `cwd` and does not constrain `filePath`. See
[Security](../SECURITY.md) for file access and temporary copies.

### HTTP 200 verdicts

| Body | Meaning | Plugin behavior |
| --- | --- | --- |
| `{"accept":true}` | User accepted the diff | Continue with `next()` so other DSH checks still run |
| `{"accept":false,"reason":"..."}` | User rejected the diff | Return `deny` with the reason or a default rejection message |
| `{"ask":true}` | This VS instance declines the workspace | Continue with `next()` and leave ordinary DSH policy in charge |

The bridge's `{"ask":true}` has a different meaning from DSH's `{kind:"ask"}`.
The latter requests a decision from DSH's approval service. Only an approval permits
the call to continue. A policy of `never` or an unavailable approval channel can deny
the request without prompting.

### Failures

| Status | Example |
| --- | --- |
| 400 | Malformed request or missing `filePath` |
| 401 | Missing or incorrect bridge token |
| 503 | Missing review handler or unavailable diff UI |
| 500 | Internal bridge error |

The plugin treats any non-200 status, malformed JSON, invalid verdict, connection
failure or 24-hour review timeout as a failed request. If no candidate succeeds,
it logs a warning. For an explicit bridge it requests DSH approval when downstream
checks return `allow`, preserving an existing `ask`, `deny` or `cancel`. With lock-only
discovery it defers to normal DSH policy. An aborted review returns `cancel`.

## POST /mcp

The plugin registers the `vs` server with `@deepseek-ai/dsh-mcp-client` over Streamable
HTTP. The client chooses a bridge at mount time using the explicit pair or a lock ranked
against the process directory. If no candidate exists, it retries discovery every ten
seconds for up to ten minutes. A mounted client stays bound to its chosen endpoint.
With multiple VS instances, verify the connection with `mcp__vs__get_environment`.

The endpoint accepts one JSON-RPC object per POST. It advertises protocol revision
`2025-06-18`, returns JSON responses and acknowledges recognized notifications with
HTTP 202. `tools/list` uses raw tool names. DSH exposes them as `mcp__vs__<name>`.
The [tool table](../README.md#seven-read-only-mcp-tools) describes the seven tools.
Tool results use MCP text content, including JSON text for `get_solution_info`,
`get_errors`, `find_symbols` and `find_references`. A tool failure carries `isError: true`.
For `find_symbols`, the outer `params.name` identifies the tool and the nested
`params.arguments.name` identifies the requested symbol. Field order is immaterial.
For `find_references`, supply line and column as positive JSON integers. Coordinates
are 1-based UTF-16 positions in the current document. Each search uses a single
Roslyn solution snapshot and requests cancellation after 30 seconds.
