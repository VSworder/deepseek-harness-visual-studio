English | [中文](README.zh.md)

# DeepSeek Harness for Visual Studio

Review supported DeepSeek Harness (DSH) edits in Visual Studio's native diff window.
DSH can inspect your selection, solution, diagnostics and output, locate declarations
and references in C#, Visual Basic and C++, and request a build or test run.

This unofficial community extension targets **Visual Studio** on Windows. It is independent
of DeepSeek. VS Code has its own extensions.

## Install and launch

**0.3.0** uses one x64 VSIX and requires .NET Framework 4.8.
The table lists installation targets. The manifest excludes VS 2026 18.0–18.9.

| Target host | Session window |
| --- | --- |
| Visual Studio 2026 18.10 or later within 18.x | Integrated terminal tab |
| Visual Studio 2022 17.14 | Separate console window |

We [tested](docs/testing.md) VS 2022 17.14 and VS 2026 18.13 with DSH 0.2.0-rc.2.
For C++, we verified overloads and cross-file references on VS 2026 with the
C++ workload. On VS 2022 we checked the missing-workload message and verified
that C# and Visual Basic queries still worked.

> **Upgrading?** Close related sessions and update all regular VS installations
> that use this extension together. They share plugin files. Starting an older
> installation can replace the shared copy. Updating the VSIX leaves the plugin in your
> DSH profile unchanged. The 0.3.0 bridge rejects reviews using the old protocol,
> including those from earlier previews. In each affected profile,
> [remove the old copy or install the matching version](#standalone-plugin).
> Restart Visual Studio and DSH before reviewing edits. If you only use the
> plugin bundled with the VSIX, skip the standalone steps.

1. Install and configure DSH. You can use `npm install -g @deepseek-ai/dsh`. Make sure
   Visual Studio can find `dsh.cmd`.
2. Close Visual Studio and double-click the release asset `DeepSeekHarness.VisualStudio-0.3.0.vsix`.
   Restart Visual Studio and open a saved solution.
3. Choose **Tools → DeepSeek Harness → Start session**. DSH Web opens in your default
   browser. **Keep the terminal running** and press Ctrl+C there to stop the server.
   If the browser stays closed, open the local URL printed in the terminal.

For a terminal interface, install `npm install -g @deepseek-harness-tui/dsh-tui` and choose
**Start TUI session**. The Web launcher works without the optional TUI.

### Try a review

Select some code in a throwaway solution and ask DSH to do the following.

> Use `mcp__vs__get_current_selection` to explain my selection. Use `write` to create
> `review-demo.txt` in the solution directory with a one-line summary. Try once and avoid
> shell commands.

Compare the current file on the left with the proposal on the right. Choose **Reject**,
give a reason and check that the file stays absent and DSH receives the reason.
**Accept** lets DSH continue through its other permission and sandbox checks. The DSH tool
performs the write.

If no diff appears, check **Status…** for the bridge, plugin path, launchers and tool call
counts in this VS process. **Open log** shows startup details, decisions, tool timings and
errors in `%LOCALAPPDATA%\DeepSeekHarness\vs-extension.log`. Check DSH output for
`entry did not activate` or `vs-gate:` warnings. Verify review with an actual test edit
even when the browser opens and MCP tools work.

## MCP tools

| Tool | When to use it |
| --- | --- |
| `mcp__vs__get_environment` | Check the connected VS process, solution path and workspace |
| `mcp__vs__get_open_files` | List open documents and identify the active file |
| `mcp__vs__get_current_selection` | Read the selection with file and line range, or the caret line. Includes unsaved edits |
| `mcp__vs__get_solution_info` | Before choosing a build target or changing dependencies, inspect configuration, platform, startup projects, loaded projects, target frameworks and reference names |
| `mcp__vs__get_errors` | Read the currently filtered VS Error List. Optionally pass `{"file":"App/Program.cs"}` for an exact solution-relative or absolute path |
| `mcp__vs__find_symbols` | Find type and member declarations by exact short name and compare overloads by signature |
| `mcp__vs__find_references` | Find uses of the symbol at a specific source position across the solution |
| `mcp__vs__get_document_symbols` | Inspect up to 200 declarations from the managed document or C++ index |
| `mcp__vs__get_output_window` | Read the tail of the Build or Test Explorer pane with e.g. `{"source":"test","maxChars":2000}`. Defaults to `build` and 8192 UTF-16 units, maximum 32768 |
| `mcp__vs__get_job` | Poll for progress, results and errors by job ID without another prompt |
| `mcp__vs__open_file` | Bring a loaded C#, VB or C++ source file into focus in the editor |
| `mcp__vs__navigate_to` | Move the caret to a specific source position |
| `mcp__vs__build_solution` | Request a VS build of the saved solution in its current configuration |
| `mcp__vs__run_tests` | Request `dotnet test --no-restore` (default) or Test Explorer's Run All Tests |
| `mcp__vs__cancel_job` | Request cancellation of one job, even while awaiting approval, without a second prompt |

**Breaking change in 0.3.0** — All 15 tools return JSON in MCP text on success.
Handle any JSON-RPC error first, then check `result.isError`. If true,
`result.content[0].text` contains a plain-text error. Otherwise, parse it as
JSON. Clients parsing the first three tools must switch to the
[editor report fields](docs/protocol.md#editor-queries-in-030).

Check `warnings` and `truncated` when present. The project report lists up to 200
loaded projects and 100 reference names per project where the project system
exposes them. The diagnostics report returns up to 200
matching entries with 1-based positions and `null` for missing fields. It never starts a
build. An empty list does not establish that a build passed.

For the outline and editor tools, supply `file` and, for navigation, 1-based `line` and
UTF-16 `column`. Only loaded C#, VB or C++ project documents are eligible. Use `project` for
ambiguous linked files. With an explicit bridge the plugin asks DSH before either
focus-changing operation. Read-only calls add no approval step.

### Request a build or test run

Save changes first. Each run through `build_solution` or `run_tests` needs separate
approval in VS. Check the solution and operation before choosing **Allow once**.
Closing the prompt rejects the request. This VS prompt does not cover shell commands
or manual runs. Only run trusted projects. Project code can read or write files and
access the network outside diff review.

By default `run_tests` uses `dotnet test --no-restore`. Restore the projects first.
This runner uses the system .NET SDK's default test configuration and requires an
adapter that produces TRX.

For native **Run All Tests**, pass `{"runner":"test_explorer"}`. VS must have the
relevant test adapters. Results summarize the observed run. Check Test Explorer
for individual failures. Cancellation or timeout stops observation and leaves any
ongoing native run under your control. Use Stop in Test Explorer to end it.

Pass `{}` or `{"timeoutSeconds":600}`. The limit is 1–3600 seconds including approval.
Poll `get_job` every few seconds with `{"jobId":"…"}` while the state is
`awaiting_approval`, `running` or `cancelling`. One job can run per instance. The bridge
retains the last 16 in memory. VS can take time to cancel. Check VS if the result says
`mayStillBeRunning`.

VS build events determine the outcome. The Error List can lag or hide items. Output
panes can span multiple runs. Check `status` and `warning` when a buffer is unavailable.
The separate CLI test process returns its output with the job. See the
[job protocol](docs/protocol.md#build-and-test-jobs) for states and limitations.

### Find the callers of one overload

Managed searches use the current Visual Studio workspace snapshot for C# and Visual Basic,
including unsaved edits. Suppose you want to find calls to `Reader.Parse(int)` in a
solution with a project named `Demo`.

1. Call `mcp__vs__find_symbols` with `{"name":"Parse","project":"Demo"}`. Use a short
   name without qualifiers, parentheses or wildcards. C# matches case exactly. Visual
   Basic ignores case. Supply an exact project name or omit `project` to search all
   supported projects.
2. In `symbols`, choose the row whose `signature` takes an integer. Pass its position to
   `mcp__vs__find_references`, for example
   `{"file":"Demo/Reader.cs","line":3,"column":17,"project":"Demo"}`.
   Use an absolute or solution-relative file path. Lines and columns start at 1.
   Columns count UTF-16 code units. For a linked file, `project` selects the starting
   document by exact project name. The search can still return uses in other projects.

The reference report identifies the resolved `symbol` and lists its `references`,
excluding declarations.
Each `symbols` or `references` row includes `project`, `language`, `file`, `line`, `column`,
`kind` and `signature`. A partial class can have several declaration locations.
Each search returns up to 200 rows. Check `truncated` and `warnings` before using the
results to estimate the impact of a change.

## What gets reviewed

- The plugin handles `write`, `edit` and the `create`, `insert` and `str_replace` commands
  of `str_replace_editor` at DSH's `tools/pre-execute` stage. It reconstructs the proposal
  from the file on disk and the arguments. Reads such as `view` skip the diff. DSH handles
  unmatched and ambiguous replacements itself.
- The VS menu launchers supply a specific bridge port and token. If that bridge fails,
  sends an invalid reply or cannot show a diff, the plugin requests DSH approval.
  A bridge that declines an unrelated workspace leaves the decision to normal DSH policy.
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
`--patch` applies at startup. Restart DSH to pick up changes to the plugin. This
command leaves your DSH profile unchanged.

```powershell
$patch = Join-Path $env:LOCALAPPDATA 'DeepSeekHarness\vs-bridge\dsh-patch.yml'
dsh.cmd --profile web --patch "$patch" --host 127.0.0.1 --port 0
```

### Standalone plugin

If you installed the plugin separately, stop DSH and check the profile your
launcher uses. The commands below use `pnpm` and the `web` profile. Substitute
the actual profile name if needed.

```powershell
dsh plugin --profile web list "@deepseek-harness-vs/dsh-plugin-vs-gate"
```

For a `link:` entry, check the linked package's `package.json` for its version.
Remove older copies from that profile. If an old and a new gate are both active
under different IDs, the plugin blocks supported write tools throughout the
session, even without a connected VS instance. Reads remain available.

```powershell
dsh plugin --profile web remove "@deepseek-harness-vs/dsh-plugin-vs-gate"
```

To use only the VSIX copy, restart Visual Studio and start DSH from its menu
or with the `--patch` command above.

To keep a standalone installation, use the source tree that matches your
0.3.0 VSIX. Run the following command at the root of that tree. It changes
the selected profile and can link to the local plugin directory. Keep the
directory in place and restart Visual Studio and DSH.

```powershell
dsh plugin --profile web add ".\packages\dsh-plugin-vs-gate"
```

Both terminal launch methods normally discover the VS bridge through lock files
for diff review and MCP tools. Without explicit bridge environment variables,
the extra shell, navigation and new-tool checks stay off. The build and test
tools still require confirmation in VS.
If no bridge is reachable, normal DSH policy applies. With multiple VS instances,
start from the intended window's menu and confirm the connection with `get_environment`.

## Visual C++ queries

Use VS 2026 with **Desktop development with C++**. Load a `.vcxproj` and wait
for indexing. Pass `{"name":"Add","language":"cpp"}`
to `find_symbols`, then use the selected overload's `file`, `line` and `column`
for `find_references` or `navigate_to`. File-based tools infer C++ from the
extension. The Visual C++ index can lag edits. Only confirmed native references
are returned. Start at a declaration if a usage is ambiguous or the name has
more than eight candidates. Unsupported names and incomplete indexes can yield
a tool error. See the [protocol](docs/protocol.md) for limits.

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
