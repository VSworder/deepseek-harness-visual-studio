# Testing the extension

Use this checklist for **0.3.0**. Record the exact VS and DSH versions,
VSIX hash, launch mode and outcome for each host. Leave untested cases marked *pending*.
A successful build or a test against a simulated bridge cannot establish IDE compatibility.

---

## 0. Before you start

Build once using the [build instructions](../README.md#build-and-test) and test the same
x64 VSIX on both targets. For the release artifact use
`DeepSeekHarness.VisualStudio-0.3.0.vsix`. Check its manifest for 0.3.0, both
installation targets and the exclusion of VS 18.0–18.9. Record only versions
actually exercised as tested. This release was checked on VS 2022 17.14 and
VS 2026 18.13.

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
| `git status`, ordinary `dotnet build` or `dotnet test`, output under `bin` or `obj` | No extra gate prompt or VS job approval for these shell commands. Existing DSH permissions still apply |
| A new write-like tool such as `apply_patch`, if available | Request approval and warn on first use per tool name and session |
| Bridge unavailable or diff presentation fails with HTTP 503 | Request DSH approval when downstream checks would allow the call |
| Bridge declines an unrelated workspace with HTTP 200 and `{"ask":true}` | Continue through normal DSH policy |

DSH can deny an approval request without prompting when policy or channel availability
prevents interaction. For cases that cannot be induced safely, use the isolated tests
below and keep live coverage marked pending. See the [protocol](protocol.md).

---

## 5. Exercise the IDE queries and navigation

Have DSH call each tool explicitly and compare the result with the IDE. Check **Status…**
for increased counts and **Open log** for call timings and errors.

| Tool | Check |
| --- | --- |
| `mcp__vs__get_environment` | Compare `pid` with the VS process and `solution`, `folder` and `workspaceFolders` with the current workspace |
| `mcp__vs__get_open_files` | Open two files. Activate one and verify `activeFile` equals the first `files` entry's `file` and only that entry has `active: true` |
| `mcp__vs__get_current_selection` | Compare the caret line, then select text including an unsaved edit and check the 1-based range |
| `mcp__vs__get_solution_info` | Compare project names, startup projects, configuration, platform, target frameworks and reference names with the solution. Inspect `warnings` and `truncated` |
| `mcp__vs__get_errors` | Introduce a temporary error, compare visible filtered rows with the Error List, then pass `{"file":"App/Program.cs"}` using a real solution-relative path. Verify exact filtering, code, severity, message and 1-based positions |
| `mcp__vs__find_symbols` | Compare the declaration locations and signatures of overloads and partial types with the editor |
| `mcp__vs__find_references` | Compare uses of a specific overload with VS **Find All References**. Exclude declaration rows from the comparison |
| `mcp__vs__get_document_symbols` | Compare the ordered C# and VB type and member declarations with the open editor. Try a linked file with and without `project` |
| `mcp__vs__get_output_window` | Check both `build` and `test` before and after a run. With `maxChars` set to 60, compare the suffix, truncation flag and active editor. An uninitialized pane can report `missing`, `empty` or `unavailable` with a warning |
| `mcp__vs__open_file` | Open an existing source document. Reject a solution file or a path outside the loaded source documents |
| `mcp__vs__navigate_to` | Use a search hit. Check the caret, then try a position outside the text and expect an error |

An empty Error List does not establish build success. Verify the tool itself starts no
build. Repeat with two VS instances and different solutions. Each menu-launched session
should report its own environment and send its diff to the corresponding window.

### Check the editor JSON

Send `{}` to each of the first three tools. Check for a JSON-RPC error or
`result.isError` before parsing `result.content[0].text` as JSON. For a negative
case, call `find_symbols` with an invalid `language` and verify the tool sets
`result.isError` to `true` and returns a plain-text error. For successful calls check
`warnings` and `truncated` against the [field descriptions](protocol.md#editor-queries-in-030).
With no solution open, check for a null `solution`. With a text file active, compare
`kind: "caret"` and its whole line with `kind: "selection"` after selecting backward
across lines. Verify that the start precedes the exclusive end and that a non-BMP
character takes two UTF-16 columns. A selection over 8,000 UTF-16 units should keep
the full range, cap `text` and set `truncated`. If VS has no text view, check for
`kind: "unavailable"` and a warning.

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

From a separate terminal in the solution directory, start a new DSH process
with the [manual patch command](../README.md#launch-from-your-own-terminal)
without the VS launcher's bridge environment variables. With one matching VS instance
open, repeat a rejection and `get_environment`. The same checks apply to a matching
standalone plugin installation. Without a reachable bridge, DSH's normal policy applies.
Lock-only discovery should add no shell, navigation or first-use prompts.

### Check standalone plugin upgrades

To run the optional mixed-version checks, install DSH 0.2.0-rc.2 and make
sure the Git tag `v0.2.2` is available locally. Run this from the repository
root in Windows PowerShell.

```powershell
.\tests\run-tests.ps1 -MixedGate
```

The checks load actual DSH profiles in isolation. They verify that one VS MCP
client connects, use the C# bridge harness with a simulated review decision
and dispatch an inert tool. The installed DSH approval service records a
simulated grant and rejection in an in-memory session for compatible cases.
The tests also cover early returns from other hooks and mixed versions without
a bridge. They do not drive the VS diff UI or write the proposed file.
If DSH is outside the standard npm shim layout, set `DSH_TEST_ROOT` to the
installed `@deepseek-ai/dsh` package directory.

For manual verification, follow the steps below.

Use a disposable DSH home and test profile. Keep the user's profile unchanged.
Check the [review protocol](protocol.md#post-permission) with an authenticated,
in-workspace request. Omit `x-dsh-vs-review`, then try an unknown value. Expect
HTTP 200, `accept: false` and a reason explaining how to upgrade or remove the
old plugin. The bridge should open no diff. Verify `/mcp` still lists the tools.

With the current bridge and a standalone 0.2.2 plugin, check three cases in
DSH 0.2.0-rc.2. Use a disposable target and a downstream hook that denies edits.

1. Start only the old plugin. Check that a review request is denied before any diff.
2. Apply the current VS patch after the profile, keeping the standard `vs-gate`
   ID. Check that only the current plugin is active, a single diff appears and
   acceptance reaches the downstream denial.
3. Activate both versions under distinct IDs, testing both load orders. Expect
   an incompatibility message and denial of the write.

Verify that the target remains untouched in every case. Remove or upgrade the
old plugin in the test profile, restart VS and DSH, then repeat the review.

With the current header and a disposable solution, submit two simultaneous
requests using the same `callId` and different target files. Set the first
`currentContents` to the literal text `cwd` and the second to `callId`. Place
the file text before the actual metadata fields. Leave the first dialog open
while submitting the second request. Accept the first, then reject the second.
Expect distinct responses in that order. No direct HTTP request should change
either target file.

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

The test sends 25 read-only MCP calls. It checks partial classes, overloaded methods,
linked files, C# and Visual Basic callers, and invalid requests. Run it before editing
the generated files, as the assertions depend on the original line numbers.
Add `--navigate` after the lock path to include six editor calls. This intentionally
moves focus in the test instance. Confirm **Consumer.cs** is active at line 3, column 56
after the emoji. Neither call should save anything. Direct calls test the VS endpoint.
Repeat navigation in a menu-launched DSH session to check the DSH approval step.

Activate the fixture's saved **Example.cs** before running the editor checks. Run
once with a caret and again with a selection. The script compares the response
with the saved file, so undo any temporary edits first.

```powershell
node tests/editor-vs.test.mjs --check "<full path to the test instance's .lock file>"
```

## Check Visual C++ in VS 2026

Use the VS 2026 host with the C++ workload and the v145 toolset. Create a fresh
fixture with `node tests/cpp-vs.test.mjs --create artifacts/cpp-demo`. Open
**Native.sln**, confirm **Native.vcxproj** is loaded and allow IntelliSense to index it.
Run `node tests/cpp-vs.test.mjs --check <bridge-lock-path> --navigate` on the
test instance. Omit `--navigate` to leave the editor alone. The script also
checks references from a usage and rejects a comment. To inspect manually,
use the following requests with the same VS bridge.

1. Send `{"name":"Add","language":"cpp","project":"Native"}` to `find_symbols`.
   Look for both `Counter::Add` overloads and `Other::Add` in **Sample.h**.
   Repeat without `language` or `project`. This C++-only solution should report
   that no managed project is loaded. An invalid language must return an error.
2. Use `{"file":"Sample.h"}` with `get_document_symbols` and `open_file`.
   Compare the outline with the header and verify the active text view.
3. Pass `{"file":"Sample.h","line":4,"column":9}` for `Counter::Add(int)` to
   `navigate_to` and `find_references`. Check the caret and look for **One.cpp**
   line 6 and **Two.cpp** line 2. Exclude the double overload, the other type's
   method, the declaration, the comment, the string and the disabled `#if 0` block.
   Check `warnings` for unresolved candidates. The four file-based tools infer
   the provider from the extension and should reject an extra `language` argument.
4. Use the VS 2022 test installation without the C++ workload for the negative
   case. With a saved managed solution loaded, request a C++ declaration and
   expect a clear tool error. Confirm a managed search still works. Record the
   missing workload separately from any C++ compatibility results.

## Check build and test jobs

Use disposable projects only. These operations run project code under your account.
Verify that `tools/list` marks ten queries read-only and the two editor actions,
two start commands and cancellation as actions.

1. In the generated **Probe.sln**, start `build_solution` with `{}`. Poll `get_job`
   with the returned `jobId`. Check the solution and configuration in the prompt.
   Try a second start and expect a busy error. Reject the first one. Expect `rejected`
   and no build. Leave another prompt open with `{"timeoutSeconds":2}` and verify
   `timed_out`. Repeat with `cancel_job` and verify `cancelled`.
2. Change `value + 1` to `MissingSymbol + 1` on line 3 of **Example.cs** without
   saving. A build request must fail without saving. Save the example, start a build
   and choose **Allow once**. Expect `failed`, project `Probe` and a diagnostic for
   `Example.cs`, line 3, column 38, `CS0103`. The Error List may lag. Check the
   Build output too. Restore the line, save, approve a new build and verify success.
3. For a slow build use `cancel_job` and keep polling until terminal. VS may take
   time to acknowledge cancellation. Inspect `cancellationSent`, `cancelled`,
   `mayStillBeRunning` and warnings. Calling cancel again after completion must
   leave an unrelated manual build alone.
4. With .NET SDK 9 and the VS offline NuGet packages installed, run
   `.\tests\test-fixture.ps1 -Destination .\artifacts\test-demo` from the repository.
   Open the generated **Example.sln** in a fresh test instance. Save any VS solution
   upgrades yourself. Confirm the fixture restored dependencies and the VS prompt
   shows `dotnet test --no-restore`. Approve `run_tests` with `{}` or
   `{"runner":"dotnet"}`. Expect
   `failed`, two reports and three cases. Expect one pass, one skipped and one
   failure in `SecondCases.Addition` with a stack trace.
   Check that a second invocation asks again. The CLI output belongs to the job.
5. Generate a new directory with `-Passing` for a passing run, or `-Passing -Slow`
   for a 90-second case. While running, use the editor and poll `get_solution_info`.
   Test cancellation and timeout separately. Check the test host exits and inspect
   the job for cleanup warnings. A no-tests solution must never return success.

### Check the Test Explorer runner

1. Open the failing **Example.sln** in a fresh IDE instance. Before running any
   tests manually, request `run_tests` with `{"runner":"test_explorer"}`. Check
   that the approval names Test Explorer, the solution and the active configuration.
   Reject one request and verify no tests start. Approve the next one.
2. Poll `get_job` through discovery. An early `OperationSetFinished` must leave
   the job pending. Compare the first execution and a repeat with Test Explorer.
   Expect `state: "failed"`, `completed: true`, `total: 3` and one each in `passed`,
   `failed` and `skipped`. Use the IDE for case details. For the `-Passing` fixture,
   expect two passes, one skip and a successful job.
3. With `-Passing -Slow`, cancel via `cancel_job` after execution starts. Repeat
   using a timeout long enough to allow approval and short enough to interrupt
   the slow case. Check the terminal job state, `cancellationSent: false` and
   `mayStillBeRunning`. Verify that the bridge leaves the IDE run alone. Stop it
   in Test Explorer or wait for it to finish before repeating. In a separate run
   use the IDE's Stop command and check the native cancellation result.
4. Verify `build_solution` rejects `runner` and `run_tests` rejects an unknown
   runner. No execution should count as passing on the strength of a prior green
   Test Explorer snapshot. If per-run counts are missing, inspect `warnings` and
   record the result as unconfirmed.

## What the automated suites cover

Run `.\tests\run-tests.ps1` from Windows PowerShell with Node.js and the VS Roslyn
compiler. Use `-VsInstallRoot` to select a VS installation. Add `-Minute` for the
60-second background job and concurrent polling test. The script runs isolated plugin,
launcher, editor JSON, schema, diagnostic, output, build-event, TRX and job checks.
Test Explorer checks use synthetic notifications with the host's TestWindow contracts.
C++ reference checks require the optional C++ IDE component. Check for a skip warning
when it is absent. Document outline checks run on an in-memory Roslyn workspace.
This suite starts no IDE or project build.
The live checks above exercise the actual services.

For an optional MCP transport check, compile `tests/BridgeHarness.cs` with the C# files
in `src/DeepSeekHarness.Bridge` and start that executable. With `@modelcontextprotocol/client`
available to Node, run `node tests/mcp-sdk-test.mjs <port> <token>` in another terminal
using the temporary harness credentials. Check every output line for failures and stop
the harness afterwards. Its two simulated tools test transport only. Use step 5 for the
actual Visual Studio tools.
