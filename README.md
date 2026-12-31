# DeepSeek Harness for Visual Studio

**English** · [中文](README.zh.md) · [Marketplace](https://marketplace.visualstudio.com/items?itemName=VSworder.deepseek-harness-vs) · [Download the 0.6.0 VSIX](https://github.com/VSworder/deepseek-harness-visual-studio/releases/download/v0.6.0/DeepSeekHarness.VisualStudio-0.6.0.vsix) · [Changelog](CHANGELOG.md)

**Which parts of your solution call `Parse(int)`?** Before you change the method, select its declaration in Visual Studio and ask DeepSeek Harness (DSH) to trace an argument.

> Group references to the selected overload by project. Open one caller and explain where its argument comes from. Leave the code unchanged for now.

DSH can use Visual Studio to tell `Parse(int)` apart from `Parse(string)` and take you straight to a call site. Once you know what to change, ask DSH for an edit. Review supported edits line by line in the native Visual Studio diff window. Reject a proposal with feedback or accept it to continue through DSH's permission checks.

> **New in [0.6.0](https://github.com/VSworder/deepseek-harness-visual-studio/releases/tag/v0.6.0)** · Read the lines around an error, preview a fix in memory and find related tests before you edit. If Marketplace lists an older version, use the VSIX above.

[Start a session](#start-a-session) · [Try a review](#try-rejecting-a-write) · [30 MCP tools](#mcp-tools) · [Use your own terminal](#launch-from-your-own-terminal) · [Troubleshooting](#troubleshooting)

This unofficial community extension for **Visual Studio** on Windows x64 is independent of DeepSeek.

## Start a session

One VSIX supports both generations of Visual Studio and requires .NET Framework 4.8. The DSH server runs in the terminal listed below. By default, DSH Web opens in your browser.

| Visual Studio | Server window | [Tested version](docs/testing.md) |
| --- | --- | --- |
| 2022 17.14 | Separate console | 17.14 |
| 2026 18.10 and later 18.x releases | Integrated terminal tab | 18.13 |

> **Upgrading to 0.6.0?** Stop related sessions and update every VS installation that uses this extension. If you installed `dsh-plugin-vs-gate` separately, [update or remove it](#standalone-plugin) in each affected profile, then restart VS and DSH. The VSIX leaves standalone plugins untouched. The bundled plugin and patch now live in a versioned directory. Use the new path below for manual launches. Older MCP clients cannot connect to the new bridge.

1. **Set up DSH.** Install and configure it locally, for example with `npm install -g @deepseek-ai/dsh`. Make sure Visual Studio can find `dsh.cmd`. The compatibility tests cover DSH `0.2.0-rc.2` and `0.4.0-rc.2`.
2. **Install the extension.** Use [Marketplace](https://marketplace.visualstudio.com/items?itemName=VSworder.deepseek-harness-vs) or close Visual Studio and double-click the [0.6.0 VSIX](https://github.com/VSworder/deepseek-harness-visual-studio/releases/download/v0.6.0/DeepSeekHarness.VisualStudio-0.6.0.vsix). Restart Visual Studio and open a saved solution.
3. **Start DSH Web.** Choose **Tools → DeepSeek Harness → Start session**. If the browser stays closed, open the local URL printed in the terminal. Keep the terminal running. Press Ctrl+C there to stop the server.

**Web works without `dsh-tui`.** For a terminal interface, run `npm install -g @deepseek-harness-tui/dsh-tui` and choose **Start TUI session**.

### Try rejecting a write

Select a few lines in a disposable solution. Check that `review-demo.txt` doesn't exist in the solution directory, then send this prompt to DSH.

> Read my selection with `mcp__vs__get_current_selection`. Use only `write` to create `review-demo.txt` in the solution directory with a one-line summary. Try once and avoid shell commands.

Visual Studio shows the on-disk text on the left and the proposal on the right. For a new file, the left pane is empty. Enter “Skip this file for now” in **Reason**, then choose **Reject**. Check that DSH received your feedback and that the file is still absent.

**Accept** lets DSH continue its other permission and sandbox checks. The DSH tool performs the write. The diff uses the file on disk, which may differ from unsaved edits in the editor.

## From references to tests

### Find the callers of one overload

Suppose the `Demo` project defines two overloads of `Reader.Parse`. To trace just `Reader.Parse(int)`, ask DSH to follow three steps.

| Step | Tool and input | What to look for |
| --- | --- | --- |
| Find the declaration | `find_symbols` with `{"name":"Parse","project":"Demo"}` | Choose the integer overload by `signature` |
| Find its uses | `find_references` with that declaration's `file`, `line` and `column` | Verify the resolved `symbol`, then read `references`. The list excludes declarations |
| Inspect a caller | `navigate_to` with the position of one reference | VS opens the file and moves the caret to the call site |

Pass the exact short name `Parse`. Omit `project` to find declarations across projects. A position might look like `{"file":"Demo/Reader.cs","line":3,"column":17,"project":"Demo"}`. Use the coordinates from your own result. Paths can be absolute or solution-relative. Lines and columns start at 1. Columns count UTF-16 code units. For linked files, use an exact `project` name to select the starting document. References can still come from other projects.

**C# and Visual Basic** use the current Roslyn workspace by default, including unsaved edits. C# names are case-sensitive. VB ignores case. Partial classes can have multiple declaration sites.

**Visual C++** requires a loaded `.vcxproj` in VS 2026 with **Desktop development with C++**. Wait for indexing, then pass `{"name":"Add","language":"cpp"}` to `find_symbols`. Omit `language` for file queries and navigation. Those tools infer it from the file extension. The index can lag edits. Results include only references confirmed by VS. Starting from a usage checks at most eight candidates. If a result is ambiguous, start from a declaration. [See C++ limits](docs/protocol.md#source-queries-and-navigation).

We verified C++ overloads and cross-file references on VS 2026. On VS 2022 we checked the missing-workload message and verified that C# and VB queries still worked.

### Preview and verify a change

> What would change if we renamed `Counter.Add(int)` to `Increment`? Show the proposed edits with `preview_changes`. Check that the string overload and comments are untouched. Leave the files as they are.

For a C# or VB rename, pass `file`, `line`, `column` and `newName` to `preview_changes`. For a supported VS quick fix, call `get_code_actions` first and pass only the returned `actionId`. Both paths return text edits and may include unsaved changes. Verify the original text before requesting edits through DSH review.

Before editing, call `get_errors` and keep the `snapshotId`. After editing, use the same file scope and pass the ID as `since` to compare visible diagnostics. A row can disappear because of a filter or an analysis refresh.

Save your changes first. After editing `Parse`, for example, try asking DSH to diagnose a build.

> Use `build_solution` to build the current solution and wait for the job to finish. If it fails, use the build output and Error List to explain the first error. Don't fix anything or switch to shell commands.

To narrow the scope, pass `{"file":"src/Model.cs"}` to `get_project_dependencies`.
Choose a project from `owningProjects` or `affectedProjects` and pass its unique
name to `build_solution`, for example `{"project":"App.csproj"}`. This requests
App and its prerequisites. Other downstream projects need separate requests.
If VS skips an up-to-date target and sends no completion event, the job reports
failure with a warning. Check `projectObserved` and the build output.

Check the solution and operation in Visual Studio. Choose **Allow once** to proceed. **Visual Studio asks again for every new build or test run through these tools.** Closing the prompt rejects the request. This prompt doesn't cover manual runs or shell commands. Project code can change files and access the network outside the DSH sandbox. **Approve only trusted projects.**

| Operation | How it runs | Where to look |
| --- | --- | --- |
| Build | `build_solution` uses the active VS configuration. Pass `project` to target a loaded project and its VS dependencies | Check the build events. The Error List can lag or hide items |
| .NET tests | `run_tests` defaults to `dotnet test --no-restore`. Restore dependencies first | The system .NET SDK uses its default test configuration and needs an adapter that produces TRX reports. The job includes CLI output and test counts |
| Native VS tests | `run_tests` with `{"runner":"test_explorer"}` runs all tests with the installed adapters | The job summarizes this run. Check Test Explorer for individual failures |

For `dotnet`, try `{"project":"Core.Tests","fullyQualifiedName":"Demo.ParserTests.Empty"}`. Either selector can also be used alone. To retry failed methods, pass `{"failedJobId":"<previous job ID>"}` instead. VS shows the scope and asks again. All parameterized rows of a matching method may run. Test Explorer supports full runs only. Check `get_job` for the overall result.

Starting a job returns a `jobId` immediately. Poll `get_job` every few seconds with `{"jobId":"…"}` while the state is `awaiting_approval`, `running` or `cancelling`. The default timeout is 600 seconds including approval. You can pass `{"timeoutSeconds":600}` with a value from 1 to 3600. Each VS process allows one active extension job and keeps the last 16 jobs in memory.

**Cancellation depends on the runner.** Call `cancel_job` with the same ID to withdraw a pending request. Cancellation or timeout stops the private `dotnet` test process tree. Once Test Explorer receives the command, cancellation or timeout only stops the bridge's wait. Use Stop in Test Explorer to end the run. A VS build can also take time to stop. Check `result.mayStillBeRunning` and the IDE before retrying. [See the job protocol](docs/protocol.md#build-and-test-jobs).

## MCP tools

DSH prefixes each tool name with `mcp__vs__`. These 25 read-only calls add no approval step.

| Read-only tool | What it returns |
| --- | --- |
| `mcp__vs__get_environment` | VS process, solution path and workspace |
| `mcp__vs__get_open_files` | Open documents and the active file |
| `mcp__vs__get_current_selection` | Selection path, range and text, or the caret line. Includes unsaved edits |
| `mcp__vs__get_solution_info` | Configuration, platform, startup projects, loaded projects, target frameworks and reference names |
| `mcp__vs__get_document_symbols` | Types, members and signatures in a file |
| `mcp__vs__find_symbols` | Declarations matching an exact short name. Pass `pageSize` and repeat the query with `cursor` from `nextCursor`. |
| `mcp__vs__find_references` | The symbol at a source position and its uses. Supports the same paging for C#, VB and Visual C++. |
| `mcp__vs__find_related_tests` | Trace up to three static calls from a C# or VB method to candidate xUnit, NUnit and MSTest tests. Check discovery before running. |
| `mcp__vs__get_symbol_info` | Signature and definitions. C# and VB include type and XML documentation. |
| `mcp__vs__find_implementations` | Implementations, overrides and derived types. C++ supports derived types. |
| `mcp__vs__get_call_hierarchy` | One level of calls into and out of a method, with call sites |
| `mcp__vs__get_document_text` | Read an open buffer with unsaved edits. Nonzero `offset` requires the original `version`. Use `line` and optional `contextLines` to read nearby lines, even in a closed local project file. |
| `mcp__vs__get_source_origin` | Inspect generated source evidence for a file or project, including cached generator metadata when available. |
| `mcp__vs__get_cpp_compile_context` | Active MSVC configuration, language standard, include paths and filtered macros |
| `mcp__vs__get_cpp_includes` | Direct includes, includers and downstream files in one project's C++ browsing index. Check unsaved files and warnings. |
| `mcp__vs__get_project_dependencies` | Pass `file` or up to 32 `files` for owners and downstream paths, `project` for its dependents or omit all for the graph. |
| `mcp__vs__get_nuget_dependencies` | Inspect direct and transitive dependencies, constraints and possible conflicts from the last local restore of a project. |
| `mcp__vs__list_tests` | Test Explorer cache or the results of a completed `dotnet` job by `jobId` |
| `mcp__vs__get_test_failures` | Failed tests with available messages and stacks, from the same sources |
| `mcp__vs__get_code_actions` | List suggestions for the active document. Supported Roslyn suggestions include an `actionId` for preview. |
| `mcp__vs__preview_changes` | Preview a C# or VB rename or a selected action as text edits without applying or saving them. |
| `mcp__vs__preview_compile` | Compare C# or VB compiler diagnostics before and after proposed text replacements in memory. No writes, builds or tests. |
| `mcp__vs__get_errors` | Filter the VS Error List by `file` or compare with a previous snapshot using `since`. |
| `mcp__vs__get_output_window` | Tail of the Build or Test Explorer pane. Try `{"source":"test","maxChars":2000}` |
| `mcp__vs__get_job` | Job progress, state, result and errors |

| Action tool | Effect | Additional approval |
| --- | --- | --- |
| `mcp__vs__open_file` | Focus a source file in the editor | Requests DSH approval with an explicit VS connection |
| `mcp__vs__navigate_to` | Open the file and move the caret to a line and column | Requests DSH approval with an explicit VS connection |
| `mcp__vs__build_solution` | Build the saved solution or one project and its VS dependencies. Check `result.jobDiagnostics` for messages observed during the job. | VS asks on every run |
| `mcp__vs__run_tests` | Run all, selected or previously failed .NET tests, or run all tests in Test Explorer | VS asks on every run |
| `mcp__vs__cancel_job` | Request cancellation by job ID | No second prompt |

Outlines, reference queries and navigation require C#, VB or C++ source files in loaded projects. Project, diagnostic and outline reports return up to 200 rows. Project reports include up to 100 reference names per project. Symbol and reference searches return up to 200 rows per page and retain up to 4,096 matches per snapshot. Follow `nextCursor` and check `incomplete`, `warnings` and `truncated`. Output defaults to the last 8192 UTF-16 units of the `build` pane, with a maximum of 32768. It can span several runs. Check `status` and `warning` if a buffer is unavailable.

> **Clients upgrading from before 0.3.0** Success responses for `get_environment`, `get_open_files` and `get_current_selection` now use [JSON fields](docs/protocol.md#editor-queries-in-030). For all tools, handle any JSON-RPC error first, then check `result.isError`. When true, `result.content[0].text` contains a plain-text error. Parse the text as JSON only on success. A successful poll can still report a failed job.

## What gets reviewed

- For `apply_patch`, the gate uses the parser supplied by DSH. Review additions, updates, deletions and moves together. A move shows both paths. Open each comparison before accepting the batch. Rejection blocks the entire request. DSH performs the actual writes.
- VS checks disk contents and unsaved changes before review, on acceptance and before tool execution. For `write` and `edit`, the gate resolves paths through DSH's file service. It checks the target and pending changes again when built-in tools emit file intents after an internal approval wait. Conflicts stop the operation. Completed writes are not rolled back. Cancelling a call withdraws its queued or open review. DSH policy and plugins determine whether `ask` shows a prompt.
- The plugin handles `write`, `edit` and the `create`, `insert` and `str_replace` commands
  of `str_replace_editor` at DSH's `tools/pre-execute` stage. It reconstructs the proposal
  from the file on disk and the arguments. Reads such as `view` skip the diff. When a
  bridge is selected, the gate rejects unmatched or ambiguous replacements and
  out-of-range insertions. Read the file again and retry.
- The VS menu launchers supply a specific bridge port and token. If that bridge fails,
  sends an invalid reply or cannot show a diff, the plugin requests DSH approval.
  After a unique match, a failed review request or patch preview also requests DSH approval. If the selected instance changes, reconnect. A bridge that declines an unrelated workspace leaves the decision to normal DSH policy.
- Only sessions with an explicit bridge get additional DSH approval requests for likely
  workspace writes such as `Set-Content`, output redirection, `sed -i` and `git checkout --`.
  A newly encountered tool that appears to write files also triggers a request on first use
  per tool name and session. Both checks log warnings in DSH and produce no VS diff.
- Ordinary shell reads, builds, tests and `bin` or `obj` outputs generally pass through these
  extra checks. The heuristics can misclassify commands and miss writes inside scripts,
  computed paths or directory changes in a persistent shell. Keep DSH permissions in place.

## Launch from your own terminal

Open the solution in Visual Studio with the extension installed. From the solution
directory, run this in PowerShell to start DSH Web with the bundled plugin.
If several instances tie or the solution is below your launch directory, start from the intended VS menu. After changing solutions or DSH workspaces, restart DSH in the intended directory. `--patch` applies only at startup. This
command leaves your DSH profile unchanged.

```powershell
$patch = Join-Path $env:LOCALAPPDATA 'DeepSeekHarness\vs-bridge\gates\0.6.0\dsh-patch.yml'
dsh.cmd --profile web --patch "$patch" --host 127.0.0.1 --port 0
```

### Standalone plugin

If you installed `dsh-plugin-vs-gate` separately, stop DSH and check the profile your
launcher uses. The commands below use `pnpm` and the `web` profile. Substitute
the actual profile name if needed.

```powershell
dsh plugin --profile web list "@deepseek-harness-vs/dsh-plugin-vs-gate"
```

For a `link:` entry, check the linked package's `package.json` for its version.
Remove older copies from that profile. If an old and a new gate are both active
under different IDs, the plugin blocks supported write tools throughout the
session, even without a connected VS instance. VS tools may also be unavailable.

```powershell
dsh plugin --profile web remove "@deepseek-harness-vs/dsh-plugin-vs-gate"
```

To use only the VSIX copy, restart Visual Studio and start DSH from its menu
or with the `--patch` command above.

To keep a standalone installation, use the source tree that matches your
0.6.0 VSIX. Run the following command at the root of that tree. It changes
the selected profile and can link to the local plugin directory. Keep the
directory in place and restart Visual Studio and DSH.

```powershell
dsh plugin --profile web add ".\packages\dsh-plugin-vs-gate"
```

Both terminal launch methods normally discover the VS bridge through lock files
for diff review and MCP tools. Without explicit bridge environment variables,
the extra shell, navigation and new-tool checks stay off. The build and test
tools still require confirmation in VS.
Before the first binding, normal DSH policy applies when no related lock exists. With multiple VS instances,
start from the intended window's menu and confirm the connection with `get_environment`.

## Troubleshooting

| Symptom | First check |
| --- | --- |
| DSH connects to a different VS window | Start a new session from the intended window's menu. Check the process and solution with `get_environment` |
| Queries work but no diff appears | Check the bridge, plugin path, launchers and tool counts in **Status…**. Look for `entry did not activate` or `vs-gate:` in DSH output, then [try rejecting a write](#try-rejecting-a-write) |
| Writes are blocked after upgrading | Check your other VS installations and look for an [older standalone plugin](#standalone-plugin) in the DSH profile |
| The Error List is empty but the build failed | Check the state returned by `get_job` and read the build output. Reading the Error List neither starts a build nor verifies success |

**Open log** shows startup details, review decisions, tool timings and errors in `%LOCALAPPDATA%\DeepSeekHarness\vs-extension.log`. [Learn what data the extension can read](SECURITY.md).

## Uninstall

Remove the VSIX in **Extensions → Manage Extensions**. For optional cleanup, first stop
related sessions and close other VS instances. Before uninstalling, choose **Clean up
installed files…** to remove shared runtime files under `%LOCALAPPDATA%\DeepSeekHarness\`
after confirmation. Logging can recreate the folder and log. Running DSH sessions
can retain the loaded plugin. Manage a [standalone plugin](#standalone-plugin)
separately through DSH.

## Build and test

Building requires local VS 2022 17.14 **Visual Studio extension development** components
and the .NET Framework 4.8 targeting pack. `build.ps1` uses `vswhere` to locate the 17.14
reference assemblies. VS 2026 MSBuild can drive the build. Use `-VsInstallRoot` to specify
the 17.14 installation root. Install the Test Explorer components there and the
C++ IDE components in a local VS installation. Override C++ metadata discovery
with `-CppInstallRoot`. Release builds check the VSIX before installation.

```powershell
.\tests\run-tests.ps1
.\build.ps1
```

The VSIX goes into `artifacts\`. Use `.\build.ps1 -Install` to also install it locally.
The plugin tests use an isolated loopback bridge. Follow the [manual checklist](docs/testing.md)
for live IDE behavior and host compatibility.

[Changelog](CHANGELOG.md) · [Security](SECURITY.md) · [Bridge protocol](docs/protocol.md) · [MIT license](LICENSE.txt)
