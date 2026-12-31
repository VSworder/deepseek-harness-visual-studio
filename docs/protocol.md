# Visual Studio bridge protocol

The [gate plugin](../packages/dsh-plugin-vs-gate/lib/index.js) intercepts file tools
at DSH's `tools/pre-execute` event. [BridgeServer](../src/DeepSeekHarness.Bridge/BridgeServer.cs)
serves the VS review window and IDE tools on `http://127.0.0.1:<port>/`.
All routes require `x-dsh-vs-authorization: <token>`, including `/health`.

## Discovery

The VSIX extracts the plugin under `%LOCALAPPDATA%\DeepSeekHarness\vs-bridge\gates\0.6.0\`.
The adjacent `dsh-patch.yml` mounts the `index.js` **file** by URL. A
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

- **VS menu launch.** A fresh `start-<pid>-<id>.cmd` per solution sets `DSH_VS_BRIDGE_PORT`
  and `DSH_VS_BRIDGE_TOKEN`. With a valid pair the plugin contacts only this bridge.
  DSH Web and the optional TUI use the same patch and bridge.
- **Discovery by lock file.** Without that pair, a manual patch or standalone plugin
  scans `%LOCALAPPDATA%\DeepSeekHarness\vs-bridge\*.lock`. A lock contains `port`,
  `authToken`, `pid` and `workspaceFolders`. Visual Studio reaps stale process IDs
  on startup. The plugin accepts UTF-8 with or without a BOM and uses the actual
  review request to test availability.

Discovery requires a unique highest score. An exact match outranks a containing
workspace. A session in a parent of a solution cannot identify that solution.
When several instances tie or only child workspaces match, the gate refuses
review and skips automatic MCP binding. Launch from the intended VS instance.
The gate sends file contents only to the selected instance. No matching lock
before the initial binding leaves ordinary DSH policy in effect. After binding,
a disappeared or changed candidate in the same directory requires a reconnect. Review uses DSH's current working directory,
then the session header or process directory if the host has no current directory.

## POST /permission

The plugin sends UTF-8 JSON with `Content-Type: application/json; charset=utf-8`.
It reconstructs supported `write`, `edit`, `str_replace_editor` and `apply_patch` mutations.
Reads and shell commands never use this endpoint.

In 0.6.0 the plugin sends `x-dsh-vs-review: continue-v2` for both single and batch requests.
The previous `continue-v1` header is insufficient.
This declares that accepting a diff continues to downstream DSH checks.
This compatibility signal is independent of authentication. A valid in-workspace
request without this value receives HTTP 200 with `accept: false` and a migration
message before a diff opens. The explicit rejection lets older plugins stop
the edit instead of treating it as an unreachable bridge. This requirement
applies only to `/permission`. It leaves `/mcp/v2` and `/health` unchanged.

| Field | Meaning |
| --- | --- |
| `filePath` | Absolute target path. Relative `write` and `edit` paths resolve against the session directory |
| `currentContents` | Current UTF-8 file text, or an empty string for a new file |
| `newContents` | Full proposed text |
| `cwd` | Session directory used by VS for workspace matching |
| `toolName` | DSH tool name supplied for context |
| `callId` | Optional DSH call identifier. Each request gets an independent decision, even if two sessions use the same ID |

The plugin sends `operation` (`create`, `update` or `delete`). For `apply_patch`
the body contains `cwd`, `toolName`, `callId` and `changes`, an array of 1–64
unique paths. Each item contains `filePath`, `operation`, `currentContents` and
`newContents`. New files have empty current text. Deletions have empty proposed
text. Moves use a deletion and a creation. The gate asks the installed DSH
parser to match the hunks. It rejects unsupported targets, paths outside the
session directory and ambiguous repeated paths in explicitly bridged sessions.

VS checks every disk preimage and running document before displaying the
first comparison and again after acceptance. Unsaved changes or a changed
preimage reject the entire request. The decision covers all files.
When DSH reaches `tools/execute`, the plugin verifies the workspace and
arguments again. It sends the same proposal to the same authenticated
bridge at `POST /permission/check`. Only `{"valid":true}` passes this
non-interactive check. If the host is gone or a file changed while DSH
was waiting for approval, the tool body does not start.

`write` and `edit` use the host filesystem's `resolve` and `processPath`. This
preserves the host's interpretation of `~`. If the gate cannot verify home
expansion it rejects that shorthand. Patches do not support home shorthand.
For a reviewed call the gate also checks resolved targets at `fs/write-intent`,
`fs/edit-intent` and `fs/delete-intent` after downstream intent handlers. This
covers sandbox prompts inside the built-in tools. The first batch intent and
start of commit check the whole proposal. Later checks cover the operation
still pending. DSH controls actual writes. There is no transaction or rollback,
and a change after the last check can still race a write.

For each attempt the plugin sends a fresh UUID in `x-dsh-vs-request-id`.
On abort or timeout it sends an authenticated `POST /permission/cancel` with
the same header and no file contents. This can withdraw a queued request or
close the current comparison. A cancellation racing the original POST can
arrive first. The server keeps a bounded set of recent cancellation IDs.
Cancellation cannot undo work already dispatched by DSH.

The bridge accepts the session directory when it matches a workspace, contains it or
is inside it. This comparison is case-insensitive and respects directory boundaries.
The bridge routes requests by `cwd` and does not constrain `filePath`. Lock discovery applies the stricter selection rules above. See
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

The plugin logs failed requests, including non-200 responses, invalid verdicts,
connection failures and the 24-hour timeout. With an explicit bridge, it requests
DSH approval if the remaining checks would allow the call. It preserves `ask`,
`deny` and `cancel`. After unique discovery it requests DSH approval for a failed review request,
an unreadable file or an `apply_patch` preview failure. Aborted reviews return `cancel`.
Once a bridge is selected, an unmatched or ambiguous replacement or an
out-of-range insertion is denied before downstream approval. Read the current
text and retry. A later filesystem change cannot authorize an unreviewed edit.

## POST /mcp/v2

The plugin registers the `vs` server with `@deepseek-ai/dsh-mcp-client` over Streamable
HTTP. The client uses the explicit pair or discovers a unique match for the
process startup directory. Without a match it retries every ten seconds for up
to ten minutes. Send the percent-encoded absolute startup directory in
`x-dsh-vs-cwd`. The bridge requires that directory to equal the solution root
or lie below it. A missing or mismatched header returns HTTP 403. The former
`/mcp` route returns HTTP 409 to authenticated clients. The new client never
falls back to that route on older servers.

At pre-execution and dispatch the plugin checks the current session directory,
selected port and token against the original MCP binding. In that directory
file reviews must use the same instance. Closing the solution revokes its bridge and jobs.
Opening another solution creates new credentials, even in the same VS process.
Restart DSH from the new solution and verify `mcp__vs__get_environment`.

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

### Read-only tools added since 0.3.0

| Tool | Request and result |
| --- | --- |
| `get_symbol_info` | `file`, `line`, `column` at a declaration or use. Returns signature and definition locations, with type and documentation when available. |
| `find_implementations` | Same position. C# and VB report implementations, overrides and derived types. C++ supports derived classes and structs. |
| `get_call_hierarchy` | Same position at a method or call. Reports one level of callers and callees with source locations. Indirect calls can be missing. |
| `get_code_actions` | Pass `file`, `line` and `column` in the active document. Lists titles, VS preview availability and optional `actionId` values. Rejects C++ files registered in multiple loaded projects. Scans up to 200 actions. Check provider warnings. |
| `preview_changes` | Read-only C# or VB text changes. Supply a position and `newName` for a rename or pass only an `actionId`. |
| `get_document_text` | Read a source `file` around a `line`, or page through an open buffer including unsaved edits. For any nonzero `offset`, supply the opaque integer `version` from the first page. Changing the file, project or snapshot, or reopening the document, requires a fresh read. |
| `preview_compile` | Pass `edits` for C# or VB. Compare compiler diagnostics in memory for the changed projects and loaded dependents. |
| `find_related_tests` | Pass `file`, `line`, `column` on a C# or VB method. Returns candidate test methods and their static call paths. |
| `get_source_origin` | Specify `project`, `file` or both. Check `origin` and `evidence` for each candidate before deciding where to make a change. |
| `get_nuget_dependencies` | Specify `project` and optionally an exact `target` key from `availableTargets`. Reads resolved versions, constraints and possible conflicts by target. |
| `get_cpp_compile_context` | C++ project `file`. Active configuration, toolset, language standard, include paths and filtered macros. Headers can use project defaults. |
| `get_cpp_includes` | C++ project `file` and optional `project`. Direct includes, direct includers and downstream files in the selected configuration. |
| `get_project_dependencies` | `{}` for solution edges, `project` for one project's dependents or `file` or `files` for document owners and their dependents. |
| `list_tests` | Up to 200 cached tests. Optional `name` substring or retained `jobId` from a completed dotnet run. Assertion messages and stacks are excluded. |
| `get_test_failures` | Same arguments. Up to 20 failures, including available messages and stacks. |

Test queries without a job ID use the current Test Explorer cache, which can
include earlier runs. They never initiate discovery, build or execute tests.
Only a dotnet job ID selects that job's TRX results. Check `source`, `warnings`
and `truncated` before treating the results as complete.

### Inspect a diagnostic and try a fix

Pass `{"file":"src/Model.cs","line":42,"contextLines":3}` to `get_document_text`.
Lines are 1-based. The context on each side defaults to 3 and ranges from 0
to 100. Omit `offset` and `version`. This reads the editor snapshot when open.
For a closed file, VS must confirm project ownership and the file must be
under the solution directory on a fixed local drive. Disk reads reject
reparse points and files over 4 MiB. They require UTF-8 or a recognized BOM.

For example, send this to `preview_compile` before requesting a reviewed edit.

```json
{"edits":[{"file":"src/Model.cs","oldText":"return count.ToStr();","newText":"return count.ToString();"}]}
```

Provide 1–128 non-overlapping replacements in at most 16 files and 65,536
combined UTF-16 units of old and new text. All edits refer to the original
snapshot. Supply a zero-based UTF-16 `offset` for repeated text. Insertion
requires both `offset` and `originalSha256` of the original UTF-8 text without
a BOM. Check `complete`, `skippedProjects`, `warnings` and `truncated`.
Matching uses positions and messages. A large rewrite can report a moved
error as both added and resolved. Roslyn can populate its original compilation
cache. The preview reuses baseline generated code and does not send proposed
edits to generators. Verify generator effects, analyzers, signing and build
targets separately with an approved build.

`find_related_tests` follows at most three static calls to candidate xUnit,
NUnit and MSTest methods. Dynamic dispatch and reflection can hide calls.
Compare optional `runTests` arguments with test discovery. This query neither
executes tests nor establishes coverage.

`get_source_origin` inspects cached Roslyn generator outputs, file names
and source headers. A name alone is a hint. Project scans examine up to 500
documents and report up to 200 candidates. Missing cache data and inspection
limits can hide results. `get_nuget_dependencies` uses the last local
`obj/project.assets.json` (up to 8 MiB). It skips restore and network access.
Inspect `conflicts`, `restoreIssues`, `warnings` and `truncated`. The snapshot
can be stale or missing, and separate target frameworks may resolve different
versions legitimately.

### Check the impact of editing a file

Call `get_project_dependencies` with `{"file":"src/Model.cs"}`. VS must confirm
the file belongs to at least one inspected project. Absolute paths also work
for linked documents. Omit `project` when specifying a file. The compact file
result lists all confirmed `owningProjects` and their downstream
`affectedProjects` separately. Both lists contain project unique names. A
project that also owns the file appears only in the first list.

For a batch, use `{"files":["src/Model.cs","src/Parser.cs"]}` with 1–32
distinct documents. Each file must have a confirmed owner. The response
groups owners per file, deduplicates affected projects and returns dependency
edges and `suggestedBuilds`. Only `build_solution` starts a build after review.

File and project queries include `impact` steps. Starting at a downstream
`uniqueName`, follow `via` back to a root with `depth: 0` to see one shortest
path. These are candidates for verification. The VS build graph includes
explicit ordering constraints and can miss runtime usage, packages and
unloaded projects. Affected projects need not all recompile. Check `warnings`
and `truncated`. The scan covers up to 200 loaded projects and 2,000 edges.

For a C++ header, call `get_cpp_includes` once for each owning project.
Use `{"file":"Shared.h","project":"Native.vcxproj"}` to disambiguate.
`includes` lists direct directives and `includedBy` lists direct includers.
Each `line` belongs to the file containing the directive. Only resolved
project edges contribute to `affectedFiles`, which includes direct and
transitive includers with one shortest `via` path per file. Inspect
`resolution`, `unresolved`, `outsideScan`, `dirtyFiles`, `warnings` and
`truncated`. Results use the active Visual C++ browsing index. Unsaved edits,
macros, forced includes and conditional compilation can differ from a build.
The scan limits are 512 project items, 4,096 directives and 200 rows per list.

### Preview changes without editing

Use `{"file":"Model.cs","line":3,"column":20,"newName":"Increment"}` on a
source identifier. Add `project` for a linked file. Use 1-based lines and UTF-16
columns. Supply a plain identifier valid in the declaration language. Rename
does not request changes to comments, strings, filenames or other overloads.
It checks Roslyn conflict annotations and new compiler errors in changed
projects. This cannot detect every change in meaning and does not replace a build.

For a suggestion, pass `{"actionId":"<id>"}` alone. `hasPreview` describes VS's
own UI capabilities. Only supported built-in Roslyn actions receive an ID.
The bridge keeps up to 64 recent actions for at most two minutes per solution
bridge. Repeat the lookup after an edit, a project change or expiry. A preview
must yield one Roslyn changes operation containing supported source text edits.
Interactive actions, additional files, file creation, moves and project changes
are unsupported. C++ suggestions still provide titles only.

The response contains `previewOnly`, `kind`, `title`, `fileCount`, `editCount`
and `files`. For each file compare `originalSha256` with the SHA-256 of the
original text encoded as UTF-8 without a BOM, preserving line endings. The
snapshot can include unsaved changes. Each edit has 1-based `line` and `column`,
zero-based UTF-16 `offset`, UTF-16 `length`, `oldText` and `newText`. Offsets are
relative to the original. Reconstruct from the end toward the beginning.
A mismatch requires a fresh read. The tool never applies edits or approves a write.
Submit edits through DSH's usual review flow. Previews reject plans exceeding
32 files, 256 edits, 65,536 changed UTF-16 units or 2 Mi UTF-16 units per document.

### Compare visible diagnostics

Call `get_errors` with an optional `file`. Keep the returned `snapshotId`, then
pass it as `since` with the same file scope. The bridge retains up to 16 complete
views. A successful comparison returns a fresh ID, `diagnostics: null` and
`delta` with `status: "compared"`, `added`, `resolved` and the `unchanged` count.
Rows match on normalized path, location, severity, code, message and project.
Duplicate rows count separately. A moved row may appear as removed and added.
Resolved means absent from this view. Check active filters and allow time for VS
to refresh before interpreting changes.

A detected filter change or incomplete current view yields `status: "unavailable"`
with the reason and the current rows. Incomplete or oversized views have no
snapshot ID. Unknown or expired IDs and mismatched file scopes return errors.

### Editor queries in 0.3.0

These three tools take `{}` and now return JSON text on success. Clients that previously split
the human-readable response into lines should read the fields below. All three
include `warnings` (an array) and `truncated` (a boolean).

| Tool | Result fields |
| --- | --- |
| `get_environment` | `ide`, `pid`, `solution`, `folder` and `workspaceFolders`. An unavailable field may be `null`. Closing the solution or workspace revokes the bridge, so reconnect after opening another one. The workspace list contains up to 200 distinct paths. |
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
declarations and unconfirmed matches. After an edit is discarded, a declaration
can reappear before its references do. An empty native result includes a warning.
Recheck the index before removing a symbol. A missing C++ service produces a tool
error. A busy or unavailable index may require retrying after indexing.

Use a C++ identifier composed of letters, digits or underscores. The index
query inspects up to 4,096 entries for paged searches before filtering by declaration kind and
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

`find_symbols` and `find_references` accept `pageSize` from 1 to 200
(default 200). Repeat the original arguments including page size and set
`cursor` to `nextCursor` until it is null. A page belongs to an earlier
snapshot. Restart from page one after editing or if the cursor expires.
The bridge retains at most eight paged snapshots for two minutes each.
`snapshotCount` counts retained matches, up to 4,096. `truncated` also
covers pending pages. `incomplete` signals a limit even after the last page.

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

For a project build, pass `{"project":"Consumer.csproj"}` to `build_solution`.
Use a project unique name from `get_project_dependencies` or an unambiguous
loaded project name. Omitting it requests the entire solution. VS may also
build prerequisites of the target. Downstream dependents need separate requests.
Check the target, configuration and VS dependencies in the prompt. They are
verified again after approval. Missing or ambiguous targets, a changed scope
or an incomplete dependency scan fail the request. The bound is 200 projects
and 2,000 dependency edges. There is no automatic retry on the whole solution.

For targeted builds, compare `project`, `projectPath`, `projectConfiguration`
and `dependencies` against `observedProjects` from VS events. A successful
targeted job requires a matching completion event (`projectObserved`), a
successful build and no unverified or out-of-scope events. VS can skip an
up-to-date project. When no matching completion is reported, the job fails
with a warning. Check the build output before retrying. These observations
do not constrain the commands that project targets can execute.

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
`result.jobDiagnostics` compares bounded Build pane samples taken during
an observed job, including successful builds. Prefer these messages when
explaining a particular job. A replaced pane omits repeated lines. A late
initial sample can lose early output. Unavailable, unchanged or unverifiable
samples yield no attributed diagnostics. This includes tails over 32,768
characters. Delayed or concurrent output can still affect attribution.
Use the VS completion events for the outcome.
`get_output_window` reads only the tail of an existing Build or Test pane. It can
span several runs. Look at `run_tests` with `runner: "dotnet"` for the CLI output,
TRX counts and up to 20 failures. The CLI runs `dotnet test --no-restore` with
the SDK's default test configuration. Restore projects beforehand. A passing run
requires usable reports and at least one executed test.

### Targeted dotnet tests

- Pass `project` using a loaded .NET project name or unique name. VS resolves
  it to a saved csproj, fsproj or vbproj before and after approval.
- Optionally pass `fullyQualifiedName`, a plain dotted method name from a test
  report, up to 512 characters. Arbitrary VSTest filters are not accepted.
  Without a project, matching methods across the solution can run.
- Alternatively, pass `failedJobId` for a retained dotnet job in this solution
  with 1–20 fully identified failures. The bridge reuses its original project
  scope. Omit both explicit selectors. Incomplete or ambiguous failure records
  require a new explicit selection.
- Every launch needs confirmation. A matching method can run multiple data rows
  or target frameworks. An adapter can ignore a filter. Compare the observed
  TRX rows with `result.selection.methods` and inspect `warnings`. Unmet or
  unexpected method selections fail validation after execution.
- Per-job queries expose `exitCode` and optional `fullyQualifiedName` on retained
  test rows. A filtered empty result does not prove success. Inspect `get_job`,
  especially if results are truncated or some projects failed before running.
  Test Explorer rejects all three selectors.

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
