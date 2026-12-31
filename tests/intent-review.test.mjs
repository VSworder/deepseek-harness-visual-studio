// DSH_TEST_ROOT is the @deepseek-ai/dsh package directory. Only the path
// resolver and read side are real. No tool can mutate a file in this fixture.
import assert from 'node:assert/strict';
import { once } from 'node:events';
import { mkdirSync, mkdtempSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { createServer } from 'node:http';
import { createRequire } from 'node:module';
import { homedir, tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { pathToFileURL } from 'node:url';
import { apply } from '../packages/dsh-plugin-vs-gate/lib/index.js';

const host = createRequire(join(process.env.DSH_TEST_ROOT, 'package.json'));
const load = name => import(pathToFileURL(host.resolve('@deepseek-ai/' + name)));
const parent = realpathSync(tmpdir());
const root = mkdtempSync(join(parent, 'dsh-intent-'));
const cwd = join(root, 'project');
const home = join(root, 'home');
const server = createServer();
try {
  process.env.HOME = process.env.USERPROFILE = home;
  process.env.LOCALAPPDATA = root;
  assert.equal(homedir(), home);
  mkdirSync(join(cwd, '~'), { recursive: true });
  mkdirSync(home);
  writeFileSync(join(cwd, '~', 'sample.txt'), 'literal\n');
  writeFileSync(join(home, 'sample.txt'), 'expanded\n');
  writeFileSync(join(cwd, 'sample.txt'), 'before\n');
  const { Context } = await load('cordis');
  const { LocalFileSystem } = await load('dsh-fs-local');
  const fileTools = await load('dsh-tool-fs');
  const bus = new Context();
  const local = new LocalFileSystem(bus, { cwd, diffBasisMaxBytes: 64000 });
  const tools = new Map();
  const events = [], batchChecks = [];
  let dirty, received, changeDuringApproval, changeDuringIntent, refuse, redirect, serving, simulateBatch;
  const observation = { kind: 'replaceIfVersion', version: 'opaque' };
  function record(target, content, intent) {
    if (simulateBatch) {
      events.push('simulate add');
      return { before: null, after: content, version: 'fixture' };
    }
    assert.equal(intent, observation);
    events.push('file call');
    throw new Error('inert backend');
  }
  const fs = {
    sandboxMode: 'read-only',
    resolve: (path, options) => local.resolve(redirect ? 'other.txt' : path, options),
    processPath: target => local.processPath(target),
    stat: (...args) => local.stat(...args),
    lstat: (...args) => local.lstat(...args),
    writeText: record, editText: record, patchText: record,
    readText: (...args) => local.readText(...args),
    moveFile() {
      assert(simulateBatch);
      events.push('simulate move');
      return { destination: { before: null, after: 'after\n', version: 'fixture' },
        sourceBefore: 'before\n', sourceDeleted: true };
    },
    deleteFile() {
      assert(simulateBatch);
      events.push('simulate delete');
      return { before: 'before\n' };
    }
  };
  const ctx = {
    fs, tools: { register(tool) { tools.set(tool.name, tool); } },
    systemPrompt: { section() {}, getSectionOrder() { return 1; } },
    workingDirectory: { ensure: async () => cwd },
    inject() {}, effect(fn) { for (const _ of fn()) {} },
    on: bus.on.bind(bus), waterfall: bus.waterfall.bind(bus), emit: bus.emit.bind(bus),
    logger: { warn() {} },
    get(name) {
      if (name === 'fs') return fs;
      if (name === 'workingDirectory') return this.workingDirectory;
      if (name === 'sandboxPolicy') return { resolve: () => ({ mode: 'read-only', workspaceRoot: cwd }) };
      if (name === 'approval') return { request: async () => {
        events.push('sandbox');
        await Promise.resolve();
        dirty = changeDuringApproval;
        redirect = changeDuringApproval === 'redirect';
        return 'allowed-once';
      } };
      if (name === 'loader' && serving) return { import: () => load('dsh-fs-patch') };
    }
  };
  server.on('request', async (req, res) => {
    assert.equal(req.headers['x-dsh-vs-authorization'], 'intent-probe');
    let raw = '';
    for await (const chunk of req) raw += chunk;
    const payload = JSON.parse(raw);
    if (req.url === '/permission') {
      events.push('review');
      received = payload;
      res.end(JSON.stringify({ accept: true }));
    } else {
      assert.equal(req.url, '/permission/check');
      events.push('check');
      if (simulateBatch) batchChecks.push(payload.changes.map(c => c.filePath));
      else assert.deepEqual(payload, received);
      res.end(JSON.stringify(dirty ? { accept: false, reason: 'Unsaved changes' } : { valid: true }));
    }
  });
  server.listen(0, '127.0.0.1');
  await once(server, 'listening');
  process.env.DSH_VS_BRIDGE_PORT = String(server.address().port);
  process.env.DSH_VS_BRIDGE_TOKEN = 'intent-probe';
  const config = { read: false, readImage: false, write: true, edit: true, readLimit: 200,
    readMaxLineLength: 1000, readMaxBytes: 65536, readStreamMinSize: 512 };
  await fileTools.apply(ctx, config);
  for (const event of ['fs/write-intent', 'fs/edit-intent', 'fs/delete-intent']) {
    bus.on(event, async () => {
      events.push(event);
      if (refuse) throw new Error('native policy refusal');
      if (changeDuringIntent) dirty = true;
      return simulateBatch ? undefined : observation;
    });
  }
  apply(ctx);
  serving = true;

  async function run(name, args) {
    events.length = 0;
    dirty = redirect = false;
    const exec = { name, callId: 'repeat', agent: { session: { header: { cwd } } },
      signal: AbortSignal.timeout(15000), arguments: { ...args,
        sandbox_permissions: 'workspace-write', justification: 'isolated intent fixture' } };
    const decision = await bus.waterfall('tools/pre-execute', exec, async () => ({ kind: 'allow' }));
    assert.equal(decision.kind, 'allow', decision.reason);
    return bus.waterfall('tools/execute', exec, () => tools.get(name).execute(exec.arguments, exec));
  }
  for (const path of ['~/sample.txt', ...(process.platform === 'win32' ? ['~\\sample.txt'] : [])]) {
    const resolved = local.processPath(await local.resolve(path, { cwd }));
    const content = resolved === join(home, 'sample.txt') ? 'expanded' : 'literal';
    for (const name of ['write', 'edit']) {
      const request = name === 'write' ? { content: 'new\n' } : { old_string: content, new_string: 'new' };
      const args = { file_path: path, ...request };
      changeDuringApproval = true;
      await assert.rejects(run(name, args), /Unsaved changes/);
      assert.equal(received.filePath, resolved);
      assert.equal(received.currentContents, content + '\n');
      assert.deepEqual(events, ['review', 'check', 'sandbox', 'fs/' + name + '-intent', 'check']);
      changeDuringApproval = false;
      await assert.rejects(run(name, args), /inert backend/);
      assert.equal(events.at(-1), 'file call');
    }
  }
  const write = { file_path: 'sample.txt', content: 'after\n' };
  const adapter = await bus.waterfall('tools/pre-execute', {
    name: 'str_replace_editor', agent: { session: { header: { cwd } } },
    arguments: { command: 'create', path: '~/sample.txt', file_text: 'new' }
  }, () => assert.fail('Adapter-specific home expansion cannot be verified.'));
  assert.equal(adapter.kind, 'deny');
  changeDuringIntent = true;
  await assert.rejects(run('write', write), /Unsaved changes/);
  changeDuringIntent = false;
  refuse = true;
  await assert.rejects(run('write', write), /native policy refusal/);
  assert.equal(events.at(-1), 'fs/write-intent');
  refuse = false;
  changeDuringApproval = 'redirect';
  await assert.rejects(run('write', write), /filesystem target changed/);
  if (tools.has('apply_patch')) {
    changeDuringApproval = true;
    for (const operation of ['*** Delete File: sample.txt', '*** Add File: new.txt\n+new',
      '*** Update File: sample.txt\n@@\n-before\n+after']) {
      const input = ['*** Begin Patch', operation, '*** End Patch'].join('\n');
      await assert.rejects(run('apply_patch', { input }), /Unsaved changes/);
      assert.equal(events.at(-1), 'check');
      assert.equal(events.includes('file call'), false);
    }
    changeDuringApproval = false;
    simulateBatch = true;
    await run('apply_patch', { input: [
      '*** Begin Patch', '*** Add File: new.txt', '+new',
      '*** Delete File: sample.txt', '*** End Patch'
    ].join('\n') });
    const pair = [join(cwd, 'new.txt'), join(cwd, 'sample.txt')];
    assert.deepEqual(batchChecks, [pair, pair, pair.slice(1), pair, pair.slice(1)]);
    assert.deepEqual(events.filter(e => e.startsWith('simulate')), ['simulate add', 'simulate delete']);
    batchChecks.length = 0;
    await run('apply_patch', { input: [
      '*** Begin Patch', '*** Update File: sample.txt', '*** Move to: moved.txt', '@@',
      '-before', '+after', '*** Add File: another.txt', '+next', '*** End Patch'
    ].join('\n') });
    const all = ['sample.txt', 'moved.txt', 'another.txt'].map(file => join(cwd, file));
    const phase = [all, [all[1]], [all[2]]];
    assert.deepEqual(batchChecks, [all, ...phase, ...phase]);
    assert.deepEqual(events.filter(e => e.startsWith('fs/') || e.startsWith('simulate')), [
      'fs/edit-intent', 'fs/write-intent', 'fs/write-intent', 'fs/edit-intent',
      'fs/write-intent', 'simulate move', 'fs/write-intent', 'simulate add'
    ]);
  }
  console.log('Host path resolution and post-sandbox intent checks passed, patch=' + tools.has('apply_patch'));
} finally {
  server.close();
  server.closeAllConnections();
  if (dirname(realpathSync(root)) === parent) rmSync(root, { recursive: true, maxRetries: 2 });
}
