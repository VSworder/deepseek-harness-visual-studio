# Security and data boundaries

This community extension connects DeepSeek Harness (DSH) to the active Visual Studio
instance. It adds a review step for supported file operations. **Keep DSH's permission and
sandbox policies in place.** The gate cannot enforce a boundary around every file write.

## Local services and credentials

[BridgeServer](src/DeepSeekHarness.Bridge/BridgeServer.cs) listens on
`http://127.0.0.1:<port>/`. Every route, including `/health`, `/permission` and `/mcp`,
requires the `x-dsh-vs-authorization` header. The extension generates a fresh token for
each bridge instance.

[BridgeInstaller](src/DeepSeekHarness.Setup/BridgeInstaller.cs) and
[BridgeLock](src/DeepSeekHarness.Bridge/BridgeLock.cs) normally write runtime files
under `%LOCALAPPDATA%\DeepSeekHarness\`. For an experimental Visual Studio instance
started with `/RootSuffix <suffix>`, the extension uses a separate
`%LOCALAPPDATA%\DeepSeekHarness.<suffix>\` directory.

| File | Contents |
| --- | --- |
| `vs-bridge\<port>.lock` | Port, token, VS process ID and workspace paths |
| `vs-bridge\start-<pid>.cmd` | Launch commands and bridge credentials passed to DSH through environment variables |
| `vs-bridge\dsh-patch.yml` | A mount for the plugin entry file |
| `dsh-plugin\index.js` and `package.json` | Executable plugin code and metadata extracted from the VSIX |
| `vs-extension.log` | Startup and error details, paths, review decisions, rejection reasons, tool counts and timings |

Treat lock files, launchers and inherited environment variables as sensitive. Other processes
running under your account may read them or modify the plugin that runs inside DSH.
On shutdown the extension attempts to remove its lock and launcher. A crash can leave files
behind. Avoid sharing the directory, terminal environment or unredacted logs.

**Start session** starts a separate DSH Web server on loopback using an automatically
assigned port. Keep its terminal open while working and press Ctrl+C to stop it.
**Start TUI session** uses the optional TUI launcher. Neither menu command changes the
DSH profile or its approval and sandbox policies. A
[standalone installation](README.md#standalone-plugin) adds a dependency to the
selected DSH profile. Updating the VSIX leaves that dependency unchanged.

The 0.2.2 standalone plugin can skip later DSH checks after an accepted diff.
Before reviewing edits, remove any older copy or update it to the matching
release in every affected profile, then restart Visual Studio and DSH.
Already running processes can keep the old code loaded.

Regular VS installations share the extracted plugin. Update them together.
The 0.3.0 plugin denies gated edits throughout a session when it detects an
incompatible active copy, even without a bridge. Review decisions are never
reused between HTTP requests based on a model-supplied call ID.
The 0.3.0 bridge rejects in-workspace review requests that lack
`x-dsh-vs-review: continue-v1`. This header identifies expected review
behavior. It cannot verify a client's implementation or ensure that an edit
was submitted to the bridge at all. An old plugin talking to an old bridge
has neither safeguard.

## What an authenticated client can access

- `/health` reports the listener's status and port.
- The [MCP tools](README.md#mcp-tools) expose solution and project metadata,
  diagnostic messages and Output pane text that can include earlier runs. Treat
  project output as untrusted data. An authenticated client can query the VS
  instance even if its own working directory differs. DSH may include tool results
  and rejection reasons in session history and send them to its configured model provider.
- `/permission` can display a proposed diff and return a verdict. The bridge compares the
  caller-supplied session directory with its workspace for routing. That check does not
  establish that the target file is inside the workspace. The DSH tool performs the actual
  edit after the remaining checks pass.

### Editor and source access in 0.3.0

`get_environment` and `get_open_files` return JSON that can identify the VS process,
workspace roots, open document paths and the active file. `get_current_selection`
can return up to 8,000 UTF-16 units from the last active editor, including unsaved
text. With no selection it reads the caret line. Moving focus to a terminal may
leave that editor accessible. These reads require no separate VS prompt.

Roslyn and Visual C++ queries can expose symbol names, signatures, source paths and
usage locations. The loaded project may include linked files outside the solution
directory. Managed queries can see unsaved changes. C++ reference lookup can use
an invisible editor buffer, and the native index may lag changes. The C++ target
is a loaded `.vcxproj` in VS 2026 with the C++ workload. Missing language services
can prevent a query from running.

`open_file` and `navigate_to` can bring a loaded C#, VB or C++ source document into
focus and move the caret. The DSH gate requests approval for this in explicitly
connected sessions. A direct authenticated client can navigate without this gate.

## Running project code

Only approve builds or tests for trusted solutions. VS asks before each run through
`build_solution` or `run_tests`, including direct MCP calls. This prompt does not
cover shell commands or manual runs. The prompt shows the target, and closing it
rejects the operation.
The bridge has no command-line passthrough. A build can run arbitrary project targets,
generators, analyzers and scripts. Tests execute project code too. They run with your
account permissions outside DSH's tool sandbox. They may change files without a diff,
access local credentials or use the network. Check the project and working tree again
if files changed while the request was pending.

The default `run_tests` runner starts `dotnet test --no-restore` in a separate
process. Restore dependencies first. Its results can include output, file paths,
failure messages and stack traces. Temporary TRX files are removed after parsing
when possible. Check warnings for cleanup failures.

With `{"runner":"test_explorer"}`, approval authorizes **Run All Tests** through
the IDE using its configuration and installed adapters. This can build projects,
run test hosts and update the IDE's test results. The bridge reads execution events
and version-dependent result properties. An optional global snapshot can include
earlier runs. See the [result boundaries](docs/protocol.md#test-explorer-jobs).

Any authenticated client with the job ID can inspect or request cancellation of
that job. The bridge retains the last 16 jobs in memory. **Cancelling a Test
Explorer job or letting it time out stops the bridge's wait. Tests may continue
running in VS.** The bridge avoids sending a global stop that could affect another
run. Check `mayStillBeRunning` and inspect the IDE before retrying a build or test.
Stopping work cannot roll back side effects. MCP read/action hints enforce no policy.

## Review limits

The [gate plugin](packages/dsh-plugin-vs-gate/lib/index.js) reads the target from disk
before the tool body applies its filesystem policy. It can therefore read a path that DSH
would later refuse to modify. A diff reflects the disk snapshot, which may differ from an
unsaved editor buffer or a subsequent file revision. The plugin sends the current and
proposed contents to the local VS bridge.
[VsDiffPresenter](src/DeepSeekHarness.VS/VsDiffPresenter.cs) stages both sides under
`%TEMP%\DeepSeekHarness\proposed\` and attempts to delete them after review. Temporary
files may remain after a crash or a failed deletion.

VS acceptance continues through DSH's other checks. A rejection stops that call.
If an explicitly selected bridge is unavailable or returns an invalid response, the
plugin requests DSH approval. DSH can deny the request without displaying a prompt.
A workspace mismatch, or an unreachable bridge discovered solely through lock files,
leaves ordinary DSH policy in charge. See the [protocol](docs/protocol.md).

Extra checks for shell writes and previously unseen file tools apply only with an
explicit bridge. They use heuristics, and a new tool's warning applies only on first use
per name and session. Commands, scripts and other tools can change files without a VS diff.
Check review with a disposable edit before relying on it. A running bridge alone cannot
confirm that a particular DSH process loaded the plugin.

## Reporting

For a reproducible issue, include the VS, extension and DSH versions, launch method,
expected behavior and a minimal example using synthetic files. Remove tokens, personal
paths, source text and other sensitive data before submitting a public report.
