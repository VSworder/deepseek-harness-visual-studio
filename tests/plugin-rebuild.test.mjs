// Unit tests for the VS gate plugin.
//
// The proposal reconstruction decides what the reviewer sees, and a wrong answer there is
// worse than no gate at all: the diff looks plausible, the reviewer approves, and the tool
// writes something else. So every branch is asserted against the bytes the harness would
// actually write.
//
// The plugin's helpers are not exported, so they are exercised through the public seam:
// apply() captures the `tools/pre-execute` listener it registers, and a stub bridge records
// what that listener asks to be reviewed.
//
// Run: node tests/plugin-rebuild.test.mjs

import { createServer } from 'node:http';
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const pluginUrl = pathToFileURL(join(here, '..', 'packages', 'dsh-plugin-vs-gate', 'lib', 'index.js')).href;

// Hermetic. The plugin finds a bridge by scanning %LOCALAPPDATA%\DeepSeekHarness\vs-bridge, so
// these tests point that at a scratch directory of their own. Without this they read whatever
// the machine happens to have, and a real Visual Studio running alongside turns the "no
// bridge" cases into a live bridge answering - which then fails as a denial, nowhere near the
// cause.
const artifacts = join(here, '..', 'artifacts');
mkdirSync(artifacts, { recursive: true });
const workDir = mkdtempSync(join(artifacts, 'vs-gate-test-'));
process.env.LOCALAPPDATA = workDir;
delete process.env.DSH_VS_BRIDGE_PORT;
delete process.env.DSH_VS_BRIDGE_TOKEN;
process.on('exit', () => {
  rmSync(workDir, { recursive: true, force: true, maxRetries: 3 });
});

let failures = 0;
let checks = 0;

function check(label, actual, expected) {
  checks += 1;
  if (actual === expected) {
    console.log(`  [PASS] ${label}`);
    return;
  }
  failures += 1;
  console.log(`  [FAIL] ${label}`);
  console.log(`         expected: ${JSON.stringify(expected)}`);
  console.log(`         actual  : ${JSON.stringify(actual)}`);
}

/** Loads the plugin and returns the pre-execute listener apply() registered. */
async function loadListener(warnings = []) {
  const { apply } = await import(`${pluginUrl}?v=${Math.random()}`);
  let captured = null;
  const ctx = {
    // No loader: this host cannot mount anything, which the plugin has to accept rather than
    // crash on.
    get() { return undefined; },
    effect(fn) {
      // Drive the generator to completion so ctx.on(...) runs and the listener is captured.
      // No value is passed back: the plugin's generator only calls ctx.on and then ends.
      for (const _ of fn()) { /* the effect body registers its own listeners */ }
    },
    on(event, listener) {
      if (event === 'tools/pre-execute') captured = listener;
      return () => {};
    },
    logger: { warn(message) { warnings.push(message); } }
  };
  apply(ctx);
  if (captured === null) throw new Error('apply() did not register a tools/pre-execute listener');
  return captured;
}

/** Runs one review against a loopback bridge that records payloads and answers `verdict`. */
async function review(listener, toolName, args, verdict = { accept: true }, downstream = { kind: 'allow' }, agent) {
  const received = [];
  let reviewMode;
  const server = createServer((req, res) => {
    reviewMode = req.headers['x-dsh-vs-review'];
    let raw = '';
    req.setEncoding('utf8');
    req.on('data', (chunk) => { raw += chunk; });
    req.on('end', () => {
      received.push(raw);
      if (typeof verdict === 'function') return verdict(res);
      res.writeHead(200, { 'content-type': 'application/json' });
      res.end(JSON.stringify(verdict));
    });
  });
  await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve));
  process.env.DSH_VS_BRIDGE_PORT = String(server.address().port);
  process.env.DSH_VS_BRIDGE_TOKEN = 'test-token';

  let decision;
  try {
    decision = await listener(
      { name: toolName, arguments: args, callId: 'call-1', signal: undefined, agent },
      async () => typeof downstream === 'function' ? downstream() : downstream
    );
  } finally {
    await new Promise((resolve) => server.close(resolve));
    delete process.env.DSH_VS_BRIDGE_PORT;
    delete process.env.DSH_VS_BRIDGE_TOKEN;
  }

  return { decision, payload: received.length > 0 ? JSON.parse(received[0]) : null, count: received.length, reviewMode };
}

function fileWith(contents) {
  const path = join(workDir, `case-${Math.random().toString(36).slice(2)}.txt`);
  writeFileSync(path, contents, 'utf8');
  return path;
}

console.log('VS gate plugin: proposal reconstruction\n');
const warnings = [];
const listener = await loadListener(warnings);

// --- write -----------------------------------------------------------------------
{
  const path = fileWith('old\n');
  const r = await review(listener, 'write', { file_path: path, content: 'brand new\n' });
  check('write: accepted', r.decision.kind, 'allow');
  check('write: continues DSH approval after review', r.reviewMode, 'continue-v2');
  check('write: proposed bytes', r.payload.newContents, 'brand new\n');
  check('write: current bytes', r.payload.currentContents, 'old\n');
  const args = { file_path: path, content: 'reviewed' };
  const changed = await review(listener, 'write', args, res => {
    args.content = 'replacement while waiting';
    res.end(JSON.stringify({ accept: true }));
  });
  check('write: review captured original bytes', changed.payload.newContents, 'reviewed');
  check('write: approval cannot follow a changed request', changed.decision.kind, 'deny');
}

// --- edit, LF --------------------------------------------------------------------
{
  const path = fileWith('aaa\nccc\n');
  const r = await review(listener, 'edit', { file_path: path, old_string: 'aaa', new_string: 'bbb' });
  check('edit lf: proposed', r.payload.newContents, 'bbb\nccc\n');
}

// --- edit, CRLF: the case the script version got wrong ----------------------------
{
  const path = fileWith('aaa\r\nccc\r\n');
  const r = await review(listener, 'edit', { file_path: path, old_string: 'aaa\r\nccc', new_string: 'bbb\r\nccc' });
  check('edit crlf: proposed keeps CRLF', r.payload.newContents, 'bbb\r\nccc\r\n');
}

// DSH matches again after its own approval. A failed preview cannot pass
// through even if a concurrent writer would make the native edit succeed.
{
  const path = fileWith('aaa\n');
  const r = await review(listener, 'edit', { file_path: path, old_string: 'zzz', new_string: 'yyy' },
    { accept: true }, () => {
      writeFileSync(path, 'zzz\n');
      return { kind: 'allow' };
    });
  check('edit no match: bridge not asked', r.payload, null);
  check('edit no match: denied before downstream', r.decision.kind, 'deny');
  check('edit no match: advise retry', /read.*retry/i.test(r.decision.reason), true);
  check('edit no match: approval callback never ran', readFileSync(path, 'utf8'), 'aaa\n');
}

// --- an ambiguous edit, which the harness refuses without replace_all -------------
{
  const path = fileWith('dup\ndup\n');
  const r = await review(listener, 'edit', { file_path: path, old_string: 'dup', new_string: 'x' });
  check('edit ambiguous: bridge not asked', r.payload, null);
  check('edit ambiguous: refused', r.decision.kind, 'deny');
  const all = await review(listener, 'edit', { file_path: path, old_string: 'dup', new_string: 'x', replace_all: true });
  check('edit explicit replace_all: still reviewed', all.payload.newContents, 'x\nx\n');
  for (const args of [
    { command: 'str_replace', old_str: 'missing', new_str: 'x' },
    { command: 'str_replace', old_str: 'dup', new_str: 'x' },
    { command: 'insert', insert_line: 9, new_str: 'x' }
  ]) {
    const result = await review(listener, 'str_replace_editor', { ...args, path });
    check('editor invalid proposal: refused ' + JSON.stringify(args), result.decision.kind, 'deny');
    check('editor invalid proposal: no diff', result.count, 0);
  }
}

// --- str_replace_editor: create ---------------------------------------------------
{
  const path = join(workDir, 'created.txt');
  const r = await review(listener, 'str_replace_editor', { command: 'create', path, file_text: 'fresh\n' });
  check('create: proposed', r.payload.newContents, 'fresh\n');
  check('create: current is empty', r.payload.currentContents, '');
}

// --- str_replace_editor: str_replace ----------------------------------------------
{
  const path = fileWith('one\nthree\n');
  const r = await review(listener, 'str_replace_editor', { command: 'str_replace', path, old_str: 'one', new_str: 'two' });
  check('str_replace: proposed', r.payload.newContents, 'two\nthree\n');
}

// --- str_replace_editor: insert ---------------------------------------------------
{
  const path = fileWith('L1\nL2\n');
  const r = await review(listener, 'str_replace_editor', { command: 'insert', path, insert_line: 1, new_str: 'MID' });
  check('insert: proposed', r.payload.newContents, 'L1\nMID\nL2\n');
}
{
  const path = fileWith('L1\nL2\n');
  const r = await review(listener, 'str_replace_editor', { command: 'insert', path, insert_line: 0, new_str: 'FIRST' });
  check('insert at 0: proposed', r.payload.newContents, 'FIRST\nL1\nL2\n');
}
{
  const path = fileWith('L1\r\nL2\r\n');
  const r = await review(listener, 'str_replace_editor', { command: 'insert', path, insert_line: 3, new_str: 'LAST' });
  check('insert after final empty line', r.payload.newContents, 'L1\r\nL2\r\n\nLAST');
  const replaced = await review(listener, 'str_replace_editor',
    { command: 'str_replace', path, old_str: 'L1\r\n', new_str: '$&\n' });
  check('str_replace keeps raw line endings and literal replacement', replaced.payload.newContents, '$&\nL2\r\n');
  const unknown = await review(listener, 'str_replace_editor', { command: 'rewrite', path });
  check('unrecognised editor command asks', unknown.decision.kind, 'ask');
}

// --- a deletion -------------------------------------------------------------------
{
  const path = fileWith('keep\ngone\n');
  const r = await review(listener, 'str_replace_editor', { command: 'str_replace', path, old_str: 'gone', new_str: '' });
  check('delete: proposed', r.payload.newContents, 'keep\n\n');
}

// --- view is a read, not a change -------------------------------------------------
{
  const path = fileWith('L1\n');
  const r = await review(listener, 'str_replace_editor', { command: 'view', path });
  check('view: not reviewed', r.payload, null);
  check('view: passes through', r.decision.kind, 'allow');
}

// --- unhandled tool ---------------------------------------------------------------
{
  const r = await review(listener, 'shell', { command: 'dir' });
  check('unhandled tool: not reviewed', r.payload, null);
  check('unhandled tool: passes through', r.decision.kind, 'allow');
}

// --- rejection carries the reviewer's reason --------------------------------------
{
  const path = fileWith('aaa\n');
  const r = await review(listener, 'edit', { file_path: path, old_string: 'aaa', new_string: 'bbb' },
    { accept: false, reason: 'not this way' });
  check('reject: denied', r.decision.kind, 'deny');
  check('reject: reason carried', r.decision.reason, 'not this way');
}

// --- VS accepts and declines both preserve other pre-execute hooks -------------------
{
  const args = { file_path: fileWith('aaa'), content: 'bbb' };
  for (const verdict of [{ accept: true }, { ask: true }]) {
    for (const kind of ['allow', 'ask', 'deny', 'cancel']) {
      const policy = { kind, reason: 'existing user policy' };
      const r = await review(listener, 'write', args, verdict, policy);
      check(`${JSON.stringify(verdict)}: preserves downstream ${kind}`, r.decision, policy);
    }
  }
  const second = await loadListener();
  const both = (exec, next) => listener(exec, () => second(exec, next));
  const r = await review(both, 'write', args);
  check('profile plus patch: one diff only', r.count, 1);
  for (const invalid of [null, {}, { accept: 'true' }, { accept: true, ask: true },
    res => res.end('bad json'), res => { res.writeHead(503); res.end('{}'); }]) {
    const before = warnings.length;
    const result = await review(listener, 'write', args, invalid);
    check('invalid bridge answer: request DSH approval', result.decision.kind, 'ask');
    check('invalid bridge answer: warning', warnings.length, before + 1);
  }
  const blocked = await review(listener, 'write', args, {}, { kind: 'deny', reason: 'policy' });
  check('fallback cannot override an existing denial', blocked.decision.reason, 'policy');
  const cancelled = await review((exec, next) => listener({ ...exec, signal: AbortSignal.abort() }, next), 'write', args);
  check('cancelled review does not reach the bridge', cancelled.count, 0);
  check('cancelled review does not fall back to approval', cancelled.decision.kind, 'cancel');
  const unreadable = await review(listener, 'write', { ...args, file_path: workDir });
  check('unreadable source is not shown as a new file', unreadable.payload, null);
  check('unreadable source asks', unreadable.decision.kind, 'ask');
  const binary = await review(listener, 'write', { ...args, file_path: fileWith(Buffer.from([0xff, 0xfe])) });
  check('invalid UTF-8 asks', binary.decision.kind, 'ask');
  const agent = { session: { header: { cwd: workDir } } };
  const relative = await review(listener, 'write',
    { file_path: 'relative.cs', content: 'aaa' }, { accept: true }, undefined, agent);
  check('new file in a web session uses session cwd', relative.payload.filePath, join(workDir, 'relative.cs'));
  writeFileSync(join(workDir, 'relative.cs'), 'aaa');
  const edit = await review(listener, 'edit',
    { file_path: 'relative.cs', old_string: 'aaa', new_string: '$&' }, { accept: true }, undefined, agent);
  check('session working directory for the bridge', edit.payload.cwd, workDir);
  check('relative paths resolved within the session', edit.payload.filePath, join(workDir, 'relative.cs'));
  check('replacement text is literal', edit.payload.newContents, '$&');
}

// --- shell and unknown-tool checks must never execute the command -------------------
{
  const agent = { session: { header: { cwd: workDir } } };
  const downstream = { kind: 'allow' };
  const invoke = (name, args, policy = downstream, caller = agent) =>
    listener({ name, arguments: args, agent: caller }, async () => policy);
  const write = { command: 'Set-Content src/Foo.cs private-value' };
  const patch = { file_path: 'src/Foo.cs', patch: 'private-value' };
  check('standalone shell: no prompt', await invoke('pwsh', write), downstream);
  check('standalone new tool: no prompt', await invoke('apply_patch', patch), downstream);
  process.env.DSH_VS_BRIDGE_PORT = '12345';
  check('port without token: no new shell prompt', await invoke('pwsh', write), downstream);
  process.env.DSH_VS_BRIDGE_TOKEN = 'test-token';
  const start = warnings.length;
  try {
    for (const [name, command, workdir] of [
      ['pwsh', write.command],
      ['pwsh', 'Set-Content -Value x -LiteralPath "src\\two words.cs"'],
      ['pwsh', 'Write-Output x | Out-File -FilePath src/Foo.cs'],
      ['pwsh', 'dotnet test; Add-Content src/test.cs value'],
      ['pwsh', 'Remove-Item -Force -Path .\\Foo.cs'],
      ['pwsh', '[System.IO.File]::WriteAllText("Foo.cs", "test")'],
      ['pwsh', "Set-Location obj; Set-Content ..\\Foo.cs x"],
      ['pwsh', 'Copy-Item -Destination src/X.cs -Path obj/X.cs'],
      ['pwsh', 'cmd.exe /c "echo x>>src\\Bar.cs"'],
      ['cmd', 'del /Q src\\Foo.cs'],
      ['cmd', 'copy /Y obj\\Foo.cs src\\Foo.cs'],
      ['bash', 'echo x>src/x.js'],
      ['bash', 'git status && sed -i "s/foo/bar/g" src/Foo.cs'],
      ['bash', 'sed --in-place=.bak "s/a/b/" Foo.cs'],
      ['bash', 'cp bin/a.cs src/a.cs'],
      ['bash', 'mv src/a.cs obj/a.cs'],
      ['bash', 'rm -f bin/output.txt src/main.c'],
      ['bash', 'git checkout -- src/Foo.cs'],
      ['bash', 'git checkout HEAD -- src/Foo.cs'],
      ['bash', 'git -C src checkout -- Foo.cs'],
      ['bash', 'git restore -- src/Foo.cs'],
      ['bash', 'dotnet build || echo x > src/Missing.cs'],
      ['bash', 'echo done\nrm src/main.c'],
      ['bash', 'cd bin && rm ../src/Bar.cs'],
      ['bash', 'rm ../src/Bar.cs', 'obj'],
      ['shell', 'bash -lc "rm src/Foo.cs"'],
      ['pwsh', `Set-Content "${join(workDir, 'absolute.cs')}" x`]
    ]) {
      const decision = await invoke(name, { command, workdir });
      check(`${name} asks: ${command}`, decision.kind, 'ask');
    }
    for (const [name, command, workdir] of [
      ['pwsh', 'Get-Content src/Foo.cs | Select-String "Set-Content"'],
      ['pwsh', 'Write-Host "rm src/x > src/y"'],
      ['pwsh', 'Set-Content -Path .\\bin\\debug\\Foo.cs -Value hi'],
      ['pwsh', 'Set-Content -Encoding UTF8 .\\bin\\debug\\Foo.cs hi'],
      ['pwsh', '[IO.File]::WriteAllText("obj/Foo.cs", "test")'],
      ['pwsh', 'Add-Content obj/foo.cs x; dotnet test'],
      ['pwsh', 'dotnet build *> $null'],
      ['cmd', 'msbuild App.sln >NUL 2>&1'],
      ['bash', 'git status && git diff -- src/a.cs && git log'],
      ['bash', 'git status # echo x > Foo.cs'],
      ['bash', 'cd bin && rm foo.tmp'],
      ['bash', 'git checkout other-branch'],
      ['bash', 'git -C obj restore artifact.cs'],
      ['bash', 'dotnet build && dotnet test > obj/result.txt'],
      ['bash', 'cat src/Foo.cs > /dev/null'],
      ['bash', 'cp src/Foo.cs bin/Foo.cs'],
      ['bash', 'sed -i "s/foo/bar/" project/obj/Foo.cs'],
      ['bash', 'rm -rf bin obj'],
      ['bash', 'echo x > ../outside.cs'],
      ['bash', 'rm file.cs', 'obj'],
      ['bash', 'rm file.cs', '../sibling']
    ]) {
      check(`${name} passes through: ${command}`, await invoke(name, { command, workdir }), downstream);
    }
    check('shell still asks without a downstream decision',
      (await listener({ name: 'pwsh', arguments: write, agent }, async () => undefined)).kind, 'ask');
    for (const kind of ['deny', 'cancel', 'ask']) {
      const policy = { kind, reason: 'existing policy' };
      check(`shell keeps downstream ${kind}`, await invoke('pwsh', write, policy), policy);
    }
    for (const name of ['read', 'get_patch', 'read_file', 'mcp__vs__get_environment',
      'mcp__vs__get_project_dependencies', 'mcp__vs__get_cpp_includes',
      'mcp__vs__preview_compile', 'mcp__vs__get_source_origin', 'mcp__vs__get_nuget_dependencies', 'mcp__vs__find_related_tests',
      'mcp__vs__find_symbols', 'mcp__vs__find_references', 'mcp__vs__get_errors', 'mcp__vs__get_document_symbols',
      'mcp__vs__get_output_window', 'mcp__vs__get_job', 'mcp__vs__cancel_job', 'mcp__vs__build_solution',
      'mcp__vs__run_tests', 'run_tests', 'todo_write', 'mcp__other__delete_issue']) {
      check(`unrelated tool: ${name}`, await invoke(name, {}), downstream);
    }
    for (const name of ['mcp__vs__open_file', 'mcp__vs__navigate_to']) {
      check(name + ' asks before moving focus', (await invoke(name, {})).kind, 'ask');
      check(name + ' asks again', (await invoke(name, {})).kind, 'ask');
      const deny = { kind: 'deny', reason: 'existing policy' };
      check(name + ' keeps deny', await invoke(name, {}, deny), deny);
    }
    check('unsupported patch never passes as an unknown tool', (await invoke('apply_patch', patch)).kind, 'deny');
    for (const name of ['multiEdit', 'mcp__other__write_file', 'update_file']) {
      const before = warnings.length;
      check(`${name} asks on first use`, (await invoke(name, patch)).kind, 'ask');
      check(`${name} delegates on repeat`, await invoke(name, patch), downstream);
      check(`${name} logs once`, warnings.length, before + 1);
      check(`${name} identified in warning`, warnings.at(-1).includes(name), true);
      check(`${name} asks in a new session`, (await invoke(name, patch, downstream, { session: {} })).kind, 'ask');
    }
    check('log identifies shell', warnings.slice(start).some(message => message.includes('pwsh')), true);
    check('log omits private arguments', warnings.join('').includes('private-value'), false);
  } finally {
    delete process.env.DSH_VS_BRIDGE_PORT;
    delete process.env.DSH_VS_BRIDGE_TOKEN;
  }
}

// --- no bridge anywhere: the plugin has no opinion --------------------------------
// Diverges from the extension-launched case on purpose. Installed standalone with no
// Visual Studio open there is no window to route to, so the plugin stays out of the way
// rather than prompting on every edit.
{
  const path = fileWith('aaa\n');
  const decision = await listener(
    { name: 'edit', arguments: { file_path: path, old_string: 'aaa', new_string: 'bbb' }, callId: 'call-2', signal: undefined },
    async () => ({ kind: 'allow' })
  );
  // The listener returns whatever `next()` gave it, so a pass-through looks like the
  // harness's own allow. What matters is that this plugin contributed nothing: it did not
  // deny, and it did not ask.
  check('no bridge: stays out of the way', decision.kind, 'allow');
  const missing = await listener(
    { name: 'edit', arguments: { file_path: path, old_string: 'zzz', new_string: 'bbb' } },
    async () => ({ kind: 'allow' }));
  check('no bridge: no match still handled by DSH', missing.kind, 'allow');
}


// --- discovery through lock files ------------------------------------------------
// The standalone path: the plugin was installed with `dsh plugin add` and DeepSeek Harness
// was started by the user, so there are no injected variables to read. Visual Studio is
// found the way the extension advertises it.
//
// `review` above always injects the variables, so it cannot exercise this. These cases run
// the listener with the environment clear and a lock file in place.
{
  const { unlinkSync } = await import('node:fs');
  const lockDir = join(process.env.LOCALAPPDATA, 'DeepSeekHarness', 'vs-bridge');
  mkdirSync(lockDir, { recursive: true });

  /**
   * Runs one review with a lock file instead of injected variables, against a bridge on a
   * real port so a request that is attempted can be observed.
   */
  async function reviewViaLock(lockContents, toolName, args) {
    const received = [];
    const targets = [];
    const server = createServer((req, res) => {
      let raw = '';
      req.setEncoding('utf8');
      req.on('data', (chunk) => { raw += chunk; });
      req.on('end', () => {
        const target = req.headers['x-dsh-vs-authorization'];
        targets.push(target);
        received.push(raw);
        if (target === 'unavailable') {
          res.writeHead(503);
          res.end();
          return;
        }
        res.writeHead(200, { 'content-type': 'application/json' });
        res.end(JSON.stringify({ accept: true }));
      });
    });
    await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve));

    const lockPath = join(lockDir, `dsh-gate-test-${server.address().port}.lock`);
    writeFileSync(lockPath, lockContents(server.address().port), 'utf8');
    delete process.env.DSH_VS_BRIDGE_PORT;
    delete process.env.DSH_VS_BRIDGE_TOKEN;

    let decision;
    try {
      decision = await listener(
        { name: toolName, arguments: args, callId: 'call-lock', signal: undefined },
        async () => ({ kind: 'allow' })
      );
    } finally {
      await new Promise((resolve) => server.close(resolve));
      try { unlinkSync(lockPath); } catch { /* already gone */ }
      delete process.env.DSH_VS_BRIDGE_PORT;
      delete process.env.DSH_VS_BRIDGE_TOKEN;
    }
    return { decision, targets, payload: received.length > 0 ? JSON.parse(received[0]) : null };
  }

  // The extension writes these without a byte-order mark, but anything else writing UTF-8
  // on Windows may add one, and JSON.parse rejects a BOM outright - so a lock that is
  // perfectly good would be skipped in silence and nothing would be routed.
  {
    const path = fileWith('aaa\n');
    const r = await reviewViaLock(
      (port) => `\uFEFF${JSON.stringify({ port, authToken: 'tok', workspaceFolders: [process.cwd()] })}`,
      'edit',
      { file_path: path, old_string: 'aaa', new_string: 'bbb' }
    );
    check('lock with a BOM: request reaches the bridge', r.payload !== null, true);
    check('lock with a BOM: verdict applied', r.decision.kind, 'allow');
    check('lock with a BOM: proposed bytes', r.payload.newContents, 'bbb\n');
    const miss = await reviewViaLock(
      port => JSON.stringify({ port, authToken: 'tok', workspaceFolders: [process.cwd()] }),
      'edit', { file_path: path, old_string: 'zzz', new_string: 'bbb' }
    );
    check('unique discovered bridge: invalid edit refused', miss.decision.kind, 'deny');
  }

  for (const [name, args] of [['pwsh', { command: 'Set-Content Foo.cs x' }], ['apply_patch', {}]]) {
    const r = await reviewViaLock(port => JSON.stringify({ port, authToken: 'tok', workspaceFolders: [process.cwd()] }), name, args);
    check(`standalone with live lock: ${name} policy`, r.decision.kind, name === 'apply_patch' ? 'ask' : 'allow');
    check(`standalone with live lock: no ${name} diff request`, r.payload, null);
  }

  for (const [name, args] of [['write', { file_path: fileWith('private'), content: 'replacement' }],
    ['apply_patch', { input: 'unrelated patch' }]]) {
    const r = await reviewViaLock(port => JSON.stringify({
      port, authToken: 'tok', workspaceFolders: [process.cwd() + '-sibling']
    }), name, args);
    check('no review in unrelated workspace: ' + name, r.payload, null);
    check('no added prompt in unrelated workspace: ' + name, r.decision.kind, 'allow');
    for (const [label, dir, tie] of [
      ['parent-only', join(process.cwd(), 'nested'), false],
      ['exact tie', process.cwd(), true],
      ['enclosing tie', dirname(process.cwd()), true]
    ]) {
      const peer = join(lockDir, 'ambiguous.lock');
      try {
        const denied = await reviewViaLock(port => {
          const lock = authToken => JSON.stringify({ port, authToken, workspaceFolders: [dir] });
          if (tie) writeFileSync(peer, lock('peer'));
          return lock('primary');
        }, name, args);
        check(label + ': no review payload for ' + name, denied.payload, null);
        check(label + ': explicitly refused ' + name, denied.decision.kind, 'deny');
        check(label + ': VS launch guidance for ' + name, /intended VS/.test(denied.decision.reason), true);
      } finally {
        if (tie) unlinkSync(peer);
      }
    }
  }

  const secondary = join(lockDir, 'lower-ranked.lock');
  try {
    const r = await reviewViaLock(port => {
      writeFileSync(secondary, JSON.stringify({ port, authToken: 'secondary', workspaceFolders: [dirname(process.cwd())] }));
      return JSON.stringify({ port, authToken: 'unavailable', workspaceFolders: [process.cwd()] });
    }, 'write', { file_path: fileWith('private'), content: 'replacement' });
    check('disconnected exact match never forwards contents to enclosing VS', r.targets.join(','), 'unavailable');
    check('discovered bridge failure requests DSH approval', r.decision.kind, 'ask');
  } finally {
    unlinkSync(secondary);
  }

  // A lock file that is not JSON at all: nothing to route to, so no opinion - the harness
  // handles the call exactly as if this plugin were not installed.
  {
    const path = fileWith('aaa\n');
    const r = await reviewViaLock(() => 'not json at all', 'edit',
      { file_path: path, old_string: 'aaa', new_string: 'bbb' });
    check('unreadable lock: bridge not asked', r.payload, null);
    check('unreadable lock: passes through', r.decision.kind, 'allow');
  }
}
// Discovery is per DSH host, but tool calls are per agent. A non-matching
// session must never receive data from a previously mounted client.
{
  const { apply } = await import(pluginUrl);
  const { unlinkSync } = await import('node:fs');
  const locks = join(workDir, 'DeepSeekHarness', 'vs-bridge');
  const match = join(locks, 'selection.lock');
  const peer = join(locks, 'peer.lock');
  const writeLock = (path, port, dir) => writeFileSync(path, JSON.stringify({
    port, authToken: 'fixture', workspaceFolders: [dir]
  }));
  async function mount() {
    const cleanups = [];
    const events = {};
    let config;
    let cwd = process.cwd();
    const ctx = {
      effect(fn) { for (const cleanup of fn()) if (typeof cleanup === 'function') cleanups.push(cleanup); },
      on(name, listener) { events[name] = listener; },
      logger: { warn() {} },
      get(name) {
        if (name === 'loader') return { import: async () => ({}) };
        if (name === 'workingDirectory') return { ensure: async () => cwd };
      },
      plugin(client, value) { config = value; }
    };
    apply(ctx);
    await new Promise(resolve => setImmediate(resolve));
    return { config, events, change() { cwd = workDir; }, dispose() { for (const fn of cleanups) fn(); } };
  }
  writeLock(match, 10001, process.cwd() + '-other');
  let result = await mount();
  check('MCP skips unrelated lock', result.config, undefined);
  result.dispose();
  writeLock(match, 10001, process.cwd());
  writeLock(peer, 10002, process.cwd());
  result = await mount();
  check('MCP skips ambiguous lock', result.config, undefined);
  result.dispose();
  unlinkSync(peer);
  result = await mount();
  check('MCP binds matching launch directory', result.config.headers['x-dsh-vs-cwd'], encodeURIComponent(process.cwd()));
  check('MCP requires workspace-aware route', result.config.url, 'http://127.0.0.1:10001/mcp/v2');
  const exec = {name:'mcp__vs__get_document_text', arguments:{}, agent:{}};
  const before = result.events['tools/pre-execute'];
  const dispatch = result.events['tools/execute'];
  check('MCP matched session allowed', (await before(exec, () => ({kind:'allow'}))).kind, 'allow');
  result.change();
  let ran = false;
  try { await dispatch(exec, () => { ran = true; }); }
  catch (e) { check('MCP checks again after approval', e.message.includes('different workspace'), true); }
  check('MCP stale session never dispatched', ran, false);
  check('MCP refuses new session cwd', (await before(exec, () => ({kind:'allow'}))).kind, 'deny');
  result.dispose();
  writeLock(match, 10001, dirname(process.cwd()));
  result = await mount();
  const selected = result.events['tools/pre-execute'];
  const write = {name:'write', arguments:{file_path:'private.txt',content:'private'}, agent:{}};
  const downstream = () => ({kind:'allow'});
  check('unique enclosing VS selected', (await selected(exec, downstream)).kind, 'allow');
  writeLock(peer, 10002, process.cwd());
  check('more specific VS requires MCP reconnect', (await selected(exec, downstream)).kind, 'deny');
  check('review cannot move independently to a closer VS', (await selected(write, downstream)).kind, 'deny');
  unlinkSync(peer);
  writeFileSync(match, JSON.stringify({port:10001, authToken:'rotated', workspaceFolders:[dirname(process.cwd())]}));
  check('same port and new credential require reconnect', (await selected(write, downstream)).kind, 'deny');
  unlinkSync(match);
  check('closed bound workspace cannot silently skip review', (await selected(write, downstream)).kind, 'deny');
  result.dispose();
}
console.log('');
if (failures === 0) {
  console.log(`All ${checks} checks passed.`);
  process.exit(0);
}
console.log(`${failures} of ${checks} checks FAILED.`);
process.exit(1);
