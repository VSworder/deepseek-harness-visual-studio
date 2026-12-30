# Visual Studio bridge protocol

The [gate plugin](../packages/dsh-plugin-vs-gate/lib/index.js) intercepts file tools
at DSH's `tools/pre-execute` event. [BridgeServer](../src/DeepSeekHarness.Bridge/BridgeServer.cs)
serves the VS review window and IDE tools on `http://127.0.0.1:<port>/`.
All routes require `x-dsh-vs-authorization: <token>`, including `/health`.

## Discovery

The VSIX extracts the plugin under `%LOCALAPPDATA%\DeepSeekHarness\dsh-plugin\`.
The generated `vs-bridge\dsh-patch.yml` mounts the `index.js` **file** by URL. A
directory URL fails module loading. The plugin mounts the MCP client through DSH's
loader. The patch leaves approval and sandbox settings unchanged. A manual
`--patch` mounts the plugin at DSH startup. Restart DSH after an upgrade.
Updating the VSIX does not change a plugin installed in a DSH profile. See
[standalone plugin migration](../README.md#standalone-plugin).

On DSH 0.2.0-rc.2, the standard VS patch uses the same `vs-gate` entry ID
as the profile plugin. Loading the patch last activates the bundled copy for
that launch. Custom IDs can leave both copies active. The current plugin
denies gated edits across the session if it detects an active incompatible
copy, including when disconnected or outside the workspace. With a single
current gate and an explicit bridge, a deny-only DSH guard also stops a
gated edit if an earlier hook ended the waterfall before review could run.
Copies of the current gate share one MCP client per DSH root and identify
duplicate listeners by the DSH execution object. Restart both
Visual Studio and DSH after removing or updating an older copy.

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

Starting in 0.3.0, the plugin also sends `x-dsh-vs-review: continue-v1`.
This declares that accepting a diff continues to downstream DSH checks.
This compatibility signal is independent of authentication. A valid in-workspace
request without this value receives HTTP 200 with `accept: false` and a migration
message before a diff opens. The explicit rejection lets older plugins stop
the edit instead of treating it as an unreachable bridge. This requirement
applies only to `/permission`. It leaves `/mcp` and `/health` unchanged.

| Field | Meaning |
| --- | --- |
| `filePath` | Absolute target path. Relative `write` and `edit` paths resolve against the session directory |
| `currentContents` | Current UTF-8 file text, or an empty string for a new file |
| `newContents` | Full proposed text |
| `cwd` | Session directory used by VS for workspace matching |
| `toolName` | DSH tool name supplied for context |
| `callId` | Optional DSH call identifier. Each request gets an independent decision, even if two sessions use the same ID |

The bridge accepts the session directory when it matches a workspace, contains it or
is inside it. This comparison is case-insensitive and respects directory boundaries.
It routes requests by `cwd` and does not constrain `filePath`. See
[Security](../SECURITY.md) for file access and temporary copies.

### HTTP 200 verdicts

| Body | Meaning | Plugin behavior |
| --- | --- | --- |
| `{"accept":true}` | User accepted the diff | Continue with `next()` so other DSH checks still run |
| `{"accept":false,"reason":"..."}` | User rejected the diff or the review client lacks the required capability | Return `deny` with the reason or a default rejection message |
| `{"ask":true}` | This VS instance declines the workspace | Continue with `next()` and leave ordinary DSH policy in charge |

The bridge's `{"ask":true}` has a different meaning from DSH's `{kind:"ask"}`.
The latter requests a decision from DSH's approval service. Only an approval permits
the call to continue. A policy of `never` or an unavailable approval channel can deny
the request without prompting.

### Failures

| Status | Example |
| --- | --- |
| 400 | Malformed request, duplicate fields, incorrect field types, missing or blank `filePath` or `cwd`, or missing `newContents` |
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
The [tool table](../README.md#mcp-tools) describes the available tools.
Each entry declares `annotations.readOnlyHint` and `_meta["deepseek-harness-vs/kind"]`
(`read` or `action`). Clients may ignore these hints. Requests to start a build or test
require confirmation inside VS even when invoked by another authenticated MCP client.
An id-less `tools/call` notification starts no work.
Check for a JSON-RPC `error` first. For a tool result with `result.isError` set to
`true`, `result.content[0].text` is a plain-text error message. Parse the text
as JSON only for successful calls. A successful call can still report warnings
or a failed job.

### Editor queries in 0.3.0

These three tools take `{}` and now return JSON text on success. Clients that previously split
the human-readable response into lines should read the fields below. All three
include `warnings` (an array) and `truncated` (a boolean).

| Tool | Result fields |
| --- | --- |
| `get_environment` | `ide`, `pid`, `solution`, `folder` and `workspaceFolders`. An unavailable solution or directory is `null`. The workspace list contains up to 200 distinct paths. |
| `get_open_files` | `activeFile` and up to 200 distinct `files` entries with `file` and `active`. A known active file appears first. The active path can be `null`. |
| `get_current_selection` | `kind` (`selection`, `caret` or `unavailable`), `file`, `line`, `column`, `endLine`, `endColumn`, `text` and `maxChars`. Missing paths, coordinates or text can be `null`. |

The text comes from the last active text view and includes unsaved edits. Selection
ranges run from the earlier position to the exclusive end, even for backward selections.
The caret case returns the current line and null end coordinates. Positions use 1-based
lines and UTF-16 columns. Text is limited to 8,000 UTF-16 units. Truncation preserves
the original range and avoids splitting a surrogate pair or CRLF.

### Source queries and navigation

For `find_symbols`, `params.name` identifies the tool and `params.arguments.name`
specifies the exact short symbol name. Use `{"name":"Add","language":"cpp"}` for
the Visual C++ index. Omitting `language` or sending `"managed"` searches C# and
Visual Basic through Roslyn. C# and C++ names are case-sensitive. Visual Basic
names are case-insensitive. Optional `project` limits declarations to that exact project.

`find_references`, `get_document_symbols`, `open_file` and `navigate_to` take an absolute
or solution-relative `file` and an optional `project` for ambiguous documents. These
four tools choose the provider by file extension and reject a `language` argument.
`.c`, `.cpp`, `.cxx`, `.cc`, `.ixx`, `.cppm`, `.h`, `.hpp`, `.hh`, `.hxx` and `.inl`
select C++ regardless of case. Other paths must resolve to a loaded Roslyn document.
`find_references` and `navigate_to` also require positive JSON integers `line` and
`column` in 1-based UTF-16 coordinates. A reference query searches the solution
from the chosen document. Navigation changes focus and reports the resulting
`solution`, `project`, `file`, `line` and `column`.

Managed queries use the current Roslyn snapshot. The C++ target is a loaded
`.vcxproj` in VS 2026 with the **Desktop development with C++** workload.
Declarations and outlines use the Visual C++ index, which can lag edits and
configuration changes. C++ references use the native call hierarchy and omit
declarations and unconfirmed matches. A missing C++ service produces a tool
error. A busy or unavailable index may require retrying after indexing.

Use a C++ identifier composed of letters, digits or underscores. The index
query inspects up to 200 entries before filtering by declaration kind and
project. Reference searches require a complete set of indexed declarations
for that name. Starting from a usage checks at most eight candidates, accepting
only a single native search that confirms the requested position. Start from
a declaration when a usage is ambiguous. Constructors, paired definitions
and declarations, macros and overloaded operators can require manual review.
The native adapter depends on version-specific VS interfaces.

`find_symbols` and `get_document_symbols` return `symbols`. `find_references`
returns `symbol` and `references`. Each list contains at most 200 rows. Check
`warnings` and `truncated`, even when the result is empty. Source operations
request cancellation after 30 seconds.

### Build and test jobs

1. Call `build_solution` or `run_tests` with `{}` or specify an integer `timeoutSeconds`
   from 1 to 3600 (default 600, including approval). Only `run_tests` accepts
   `runner`, either `"dotnet"` (default) or `"test_explorer"`. The bridge returns a JSON
   snapshot immediately with `jobId`, `tool`, `state`, `progress`, `elapsedMs`,
   `timeoutSeconds`, `error` and `result`. A job ID grants no approval.
2. A valid request opens a modeless VS prompt showing the solution and operation.
   Closing or rejecting the prompt prevents execution. Save changes yourself before
   requesting a job. The bridge checks the solution, configuration, unsaved documents
   and build manager before prompting and again after approval.
3. Poll `get_job` every few seconds with `{"jobId":"<id>"}`. Wait while the state is
   `awaiting_approval`, `running` or `cancelling`. Terminal states are `succeeded`,
   `failed`, `rejected`, `cancelled` and `timed_out`. Inspect `error`, `result` and
   warnings. A failed operation is a successful poll with a failed job state.
4. `cancel_job` accepts the same ID, without a second prompt. It can dismiss pending
   approval. A completed job retains its status. Cancellation and timeout stop the
   private `dotnet` test process tree. A global VS build cancellation requires evidence
   of the same active bridge build. Check `result.mayStillBeRunning` if completion
   could not be confirmed.

The VS confirmation applies only to jobs launched through `build_solution` and
`run_tests`. Shell commands remain subject to DSH's permissions. No VS job
prompt is added to manual runs or shell commands.

The bridge keeps one active job and the last 16 snapshots (including the active job)
in memory per VS process. A second simultaneous start, invalid input or an unknown ID
returns an MCP error. Other authenticated clients of the same instance with the job
ID can read or cancel that job. Closing the instance drops the history.

The native build result comes from VS build events. Its optional `errorList` reflects
current filters. The optional `outputDiagnostics` parses common English and Chinese
error lines from the Build pane. Both sources may be incomplete or stale.
`get_output_window` reads only the tail of an existing Build or Test pane. It can
span several runs. Look at `run_tests` with `runner: "dotnet"` for the CLI output,
TRX counts and up to 20 failures. The CLI runs `dotnet test --no-restore` with
the SDK's default test configuration. Restore projects beforehand. A passing run
requires usable reports and at least one executed test.

### Test Explorer jobs

Send `{"runner":"test_explorer","timeoutSeconds":600}` to `run_tests` to request
**Run All Tests** in the IDE. This uses the active solution and installed test
adapters. The bridge matches start and finish events on the same execution request.
Setup and discovery can finish several times before test execution starts.

The result includes `runner`, `solution`, `completed`, `cancelled`, `runSucceeded`,
`canceledOrAborted`, `total`, `passed`, `failed`, `skipped`, `other`, `durationMs` and
`warnings`. Per-run counts come from version-dependent TestWindow response properties.
Unavailable values can be `null`. A successful job requires a confirmed Run All
completion with at least one pass, no failed or unknown outcomes and no cancellation.
An optional `explorerSnapshot` contains global counts that can include earlier runs.
Those counts and localized output never establish success. Inspect Test Explorer
for individual failures or request a separate `dotnet` run for TRX details.

After dispatch, `cancel_job` and timeout stop the bridge's wait. The command exposes
no request-specific cancellation handle. The bridge leaves IDE tests running and
sets `cancellationSent` to `false`. Check `cancellationRequested` and `mayStillBeRunning`
before starting another job. A user cancellation inside VS can instead produce a
native cancellation event.
