# Testing the extension

Use this checklist for the **0.2.4 local preview**. Record the exact VS and DSH versions,
VSIX hash, launch mode and outcome for each host. Leave untested cases marked *pending*.
A successful build or a test against a simulated bridge cannot establish IDE compatibility.

---

## 0. Before you start

Build once using the [build instructions](../README.md#build-and-test) and test the same
x64 VSIX on both targets. Check that VS 18.0–18.9 are excluded in the packaged manifest.

| Target | Expected window for the session |
| --- | --- |
| VS 2022 17.14 | Separate console |
| VS 2026 18.10 or later within 18.x | Integrated terminal tab |

Use .NET Framework 4.8, a configured `dsh.cmd` and a disposable saved solution with a
small text file. Start with Web. Test `dsh-tui.cmd` separately if installed. Restart
VS after installing the VSIX. When using an experimental VS instance, check the runtime
directory for that instance in **Status…**.

---

## 1. Commands and status

> **Tools → DeepSeek Harness**

**Expect** five commands, each with its own label and action. Check the editor's
right-click menu for **Start DeepSeek Harness session** as well.

| Command | Expected action |
| --- | --- |
| **Start session** | Launch DSH Web |
| **Start TUI session** | Launch the optional TUI or explain why it is unavailable |
| **Status…** | Show the bridge port, plugin and patch paths, both launcher states, tool counts and recent log |
| **Open log** | Open `vs-extension.log` in VS |
| **Clean up installed files…** | Ask before deleting runtime files. Cancel this check |

**Failure** includes a missing menu, a command invoking the wrong action or a package
load error. Check the VS activity log and the extension log. The normal extension log is
`%LOCALAPPDATA%\DeepSeekHarness\vs-extension.log`. Redact paths and rejection reasons
before sharing logs. Keep lock files, launch scripts and tokens private.

---

## 2. Start Web first

Choose **Start session**. Confirm that a terminal starts in the solution directory,
shows the DSH Web URL and stays open. Check that the default browser opens the local
Web UI. If you have to open the URL manually, record the browser launch separately.
Confirm the selected workspace in DSH and keep the terminal running through the next
checks. Use Ctrl+C there to stop the Web server afterwards.

**Failure** includes a bare shell prompt, `entry did not activate`, a launcher error or
a session connected to the wrong solution. Check the DSH terminal and **Open log**.
If the active solution no longer matches the bridge, reopen it in a new VS instance.
A working browser alone does not prove the plugin loaded.

Repeat the launch using the editor shortcut. Verify Web still starts when the optional
TUI is absent. With the TUI installed, **Start TUI session** should open the TUI in the
window listed in step 0 and attach to the same VS instance.

---

## 3. Review a real edit

Ask DSH for one change in the disposable solution.

```text
Use edit to replace one occurrence of "before" with "after" in Demo.txt.
Try only once. Do not use a shell command.
```

**Expect** one native diff with *Current (on disk)* on the left, *Proposed (DeepSeek
Harness)* on the right and a companion decision dialog. Inspect the target on disk
while the dialog is open. The original content must still be there.

1. **Reject** with a distinctive reason. Confirm the file stays unchanged and the tool
   result contains the reason. Check for `rejected:` in the log.
2. Repeat and **Accept**. Check for `accepted:`. DSH's remaining checks still apply.
   If permitted, verify the exact replacement on disk. If another policy denies the
   call, verify the file remains untouched.
3. Ask `write` to create a file under a new subdirectory. Reject the proposal and check
   that neither the target nor its parent directory appeared.
4. Ask for a read. Check that no diff opens. If `str_replace_editor` is available,
   exercise `view`, `create`, `insert` and `str_replace`. Only the mutations get diffs.

**Failure** includes a write before acceptance, identical panes for a real edit,
duplicate dialogs or a successful tool result after rejection. Capture the tool name,
a synthetic input and the relevant log lines.

---

## 4. Check DSH approvals

Use a VS-launched test session with a working interactive approval channel. Reject test
writes and restrict all commands to disposable files. Confirm the tool DSH actually used.

| Case | Expected behavior from the gate |
| --- | --- |
| `pwsh` calling `Set-Content .\Demo.txt test` or `bash` redirecting output to `Demo.txt` | Request DSH approval and log a `vs-gate:` warning. No native diff |
| `git status`, ordinary `dotnet build` or `dotnet test`, output under `bin` or `obj` | No extra gate prompt. Existing DSH permissions still apply |
| A new write-like tool such as `apply_patch`, if available | Request approval and warn on first use per tool name and session |
| Bridge unavailable or diff presentation fails with HTTP 503 | Request DSH approval when downstream checks would allow the call |
| Bridge declines an unrelated workspace with HTTP 200 and `{"ask":true}` | Continue through normal DSH policy |

DSH can deny an approval request without prompting when policy or channel availability
prevents interaction. For cases that cannot be induced safely, use the isolated tests
below and keep live coverage marked pending. See the [protocol](protocol.md).

---

## 5. Exercise the seven read-only tools

Have DSH call each tool explicitly and compare the result with the IDE. Check **Status…**
for increased counts and **Open log** for call timings and errors.

| Tool | Check |
| --- | --- |
| `mcp__vs__get_environment` | Match the VS process, workspace and solution path |
| `mcp__vs__get_open_files` | Open two files, activate one and verify its marker |
| `mcp__vs__get_current_selection` | Compare the caret line, then select text including an unsaved edit and compare again |
| `mcp__vs__get_solution_info` | Compare project names, startup projects, configuration, platform, target frameworks and reference names with the solution. Inspect `warnings` and `truncated` |
| `mcp__vs__get_errors` | Introduce a temporary error, compare visible filtered rows with the Error List, then pass `{"file":"App/Program.cs"}` using a real solution-relative path. Verify exact filtering, code, severity, message and 1-based positions |
| `mcp__vs__find_symbols` | Compare the declaration locations and signatures of overloads and partial types with the editor |
| `mcp__vs__find_references` | Compare uses of a specific overload with VS **Find All References**. Exclude declaration rows from the comparison |

An empty Error List does not establish build success. Verify the tool itself starts no
build. Repeat with two VS instances and different solutions. Each menu-launched session
should report its own environment and send its diff to the corresponding window.

### Check Roslyn search against a saved solution

In a disposable C# class library named `Demo`, save the following as `Demo/Reader.cs`
relative to the solution. Keep the four-space indentation for the sample coordinates.

```csharp
public partial class Reader
{
    public void Parse(int value) { }
    public void Parse(string value) { }
}
```

Add a second file in the same project with this code.

```csharp
public partial class Reader
{
    public void Run()
    {
        Parse(7);
        Parse("7");
    }
}
```

1. After the solution loads, call `find_symbols` with `{"name":"Parse","project":"Demo"}`.
   Expect two signatures in `symbols`. Try `{"name":"Reader"}` and check for both partial
   declarations. Confirm a lowercase `parse` query misses these C# methods. In a Visual
   Basic project with a method named `Parse`, verify that `parse` matches.
2. Call `find_references` with `{"file":"Demo/Reader.cs","line":3,"column":17}`.
   Check that `symbol.signature` identifies the integer overload and `references` includes
   only `Parse(7)` in this example. Change the line to 4 and check for `Parse("7")`.
   Repeat with the absolute file path from `symbols`. Lines and UTF-16 columns start at 1.
3. Change `Parse(7)` to `Parse("8")` without saving. Repeat the integer search and
   expect no uses. Undo the edit and verify the call returns. Check that neither search
   saved the file or opened a review dialog.
4. In a solution with a linked document, try a position in the shared file. Expect a
   clear error if several loaded projects match. Repeat with the exact `project` name
   to select the starting document. Confirm callers in other projects still appear.
   Test an out-of-range line and a column in whitespace. Each should yield an error.
5. Inspect `project`, `language`, `file`, `line`, `column`, `kind` and `signature` on each
   row. Check `warnings` for skipped locations. With over 200 distinct hits, expect at
   most 200 rows and `truncated: true`. If a query times out, record the error and retry
   after the solution finishes loading.

---

## 6. Check manual discovery

From a separate terminal in the solution directory, use the [manual patch command](../README.md#launch-from-your-own-terminal)
without the VS launcher's bridge environment variables. With one matching VS instance
open, repeat a rejection and `get_environment`. The same checks apply to a matching
standalone plugin installation. Without a reachable bridge, DSH's normal policy applies.
Lock-only discovery should add no shell or first-use prompts.

---

## Repeat the live search checks

Run `node tests/search-vs.test.mjs --create artifacts/search-demo` from the repository
root. This requires an empty destination and creates a .NET Framework 4.8 solution.
Open its `Probe.sln` in a test instance with the extension, wait for all three projects
to load, then build. Use the bridge lock for that instance, as listed in the extension
log. Keep its contents private.

```powershell
node tests/search-vs.test.mjs --check "<full path to the test instance's .lock file>"
```

The test sends 20 read-only MCP calls. It checks partial classes, overloaded methods,
linked files, C# and Visual Basic callers, and invalid requests. Run it before editing
the generated files, as the assertions depend on the original line numbers.

## What the automated suites cover

Run from the repository root in Windows PowerShell with Node.js and the Visual Studio
Roslyn compiler. The launcher test runs local command stubs. The report tests use
synthetic project, diagnostic and search data. The search suite checks query validation,
path handling, deduplication and result limits. Use step 5 for Roslyn symbol resolution
in a live workspace. The plugin test uses isolated loopback servers.

```powershell
node tests/plugin-rebuild.test.mjs
if ($LASTEXITCODE -ne 0) { throw 'Gate tests failed' }

$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$csc = & $vswhere -latest -products * -requires Microsoft.Component.MSBuild -find 'MSBuild\Current\Bin\Roslyn\csc.exe' |
    Select-Object -First 1
if (-not $csc) { throw 'Visual Studio Roslyn compiler missing' }
New-Item -ItemType Directory -Force -Path artifacts | Out-Null

& $csc /nologo /out:artifacts\LauncherTests.exe tests\LauncherTests.cs `
    src\DeepSeekHarness.Setup\BridgeInstaller.cs src\DeepSeekHarness.Setup\DshLocator.cs
if ($LASTEXITCODE -ne 0) { throw 'Launcher test compilation failed' }
& .\artifacts\LauncherTests.exe
if ($LASTEXITCODE -ne 0) { throw 'Launcher tests failed' }

& $csc /nologo /out:artifacts\IdeReportsTests.exe /reference:System.Web.Extensions.dll `
    tests\IdeReportsTests.cs src\DeepSeekHarness.VS\IdeReports.cs
if ($LASTEXITCODE -ne 0) { throw 'Report test compilation failed' }
& .\artifacts\IdeReportsTests.exe
if ($LASTEXITCODE -ne 0) { throw 'Report tests failed' }

& $csc /nologo /out:artifacts\SearchReportsTests.exe /reference:System.Web.Extensions.dll `
    tests\SearchReportsTests.cs src\DeepSeekHarness.VS\SearchReports.cs
if ($LASTEXITCODE -ne 0) { throw 'Search report test compilation failed' }
& .\artifacts\SearchReportsTests.exe
if ($LASTEXITCODE -ne 0) { throw 'Search report tests failed' }
```

For an optional MCP transport check, compile `tests/BridgeHarness.cs` with the C# files
in `src/DeepSeekHarness.Bridge` and start that executable. With `@modelcontextprotocol/client`
available to Node, run `node tests/mcp-sdk-test.mjs <port> <token>` in another terminal
using the temporary harness credentials. Check every output line for failures and stop
the harness afterwards. Its two simulated tools test transport only. Use step 5 for the
actual Visual Studio tools.
