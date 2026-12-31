// Set DSH_TEST_ROOT to the @deepseek-ai/dsh package of a patch-capable DSH installation.
import assert from 'node:assert/strict';
import { once } from 'node:events';
import { createServer } from 'node:http';
import { createRequire } from 'node:module';
import { mkdtempSync, readFileSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { basename, dirname, join } from 'node:path';
import { pathToFileURL } from 'node:url';
import { apply } from '../packages/dsh-plugin-vs-gate/lib/index.js';

const host = createRequire(join(process.env.DSH_TEST_ROOT, 'package.json'));
const parser = await import(pathToFileURL(host.resolve('@deepseek-ai/dsh-fs-patch')));
const parent = realpathSync(tmpdir());
const cwd = mkdtempSync(join(parent, 'dsh-proposal-'));
const server = createServer();
let review, execute, pending, mutate, lastId, cancelId, data, count = 0, checks = 0;
const token = 'private-fixture';
server.on('request', async (req, res) => {
  assert.equal(req.headers['x-dsh-vs-authorization'], token);
  assert.equal(req.headers['x-dsh-vs-review'], 'continue-v2');
  const id = req.headers['x-dsh-vs-request-id'];
  assert.match(id, /^[a-f0-9-]{36}$/);
  if (req.url === '/permission/cancel') {
    cancelId = id;
    res.end('{}');
    return;
  }
  if (req.url === '/permission/check') {
    let body = '';
    for await (const chunk of req) body += chunk;
    assert.deepEqual(JSON.parse(body), data);
    res.end(JSON.stringify(++checks === 1 ? { valid: true } : { accept: false, reason: 'Unsaved changes' }));
    return;
  }
  assert.equal(req.url, '/permission');
  assert.notEqual(lastId, id);
  lastId = id;
  count++;
  let body = '';
  for await (const chunk of req) body += chunk;
  data = JSON.parse(body);
  mutate?.();
  if (pending) pending.abort();
  else res.end(JSON.stringify({ accept: count !== 2 }));
});
try {
  server.listen(0, '127.0.0.1');
  await once(server, 'listening');
  process.env.DSH_VS_BRIDGE_TOKEN = token;
  process.env.DSH_VS_BRIDGE_PORT = String(server.address().port);
  const ctx = {
    logger: { warn() {} },
    effect(fn) { const stages = fn(); stages.next(); stages.next(); },
    on(event, handler) {
      if (event === 'tools/pre-execute') review = handler;
      else if (event === 'tools/execute') execute = handler;
    },
    get(name) {
      if (name === 'workingDirectory') return { ensure: async () => cwd };
      if (name === 'loader') return { import(id) { assert.equal(id, '@deepseek-ai/dsh-fs-patch'); return parser; } };
    }
  };
  apply(ctx);
  const run = (input, next = () => assert.fail('unexpected continuation')) =>
    review({ name: 'apply_patch', arguments: { input }, callId: 'repeat', agent: {},
      signal: pending?.signal }, next);
  const write = (file, text) => writeFileSync(join(cwd, file), text, { flag: 'wx' });
  write('one.txt', 'a\r\nb\r\nc\r\n');
  write('old.txt', 'old\n');
  write('gone.txt', 'bye\n');
  const patch = ['*** Begin Patch', '*** Update File: one.txt', '@@', '-a', '+A', ' b', '-c', '+C',
    '*** Add File: new.txt', '+new', '*** Delete File: gone.txt', '*** Update File: old.txt',
    '*** Move to: moved.txt', '@@', '-old', '+moved', '*** End Patch'].join('\n');
  const downstream = { kind: 'deny', reason: 'later hook' };
  assert.equal(await run(patch, () => downstream), downstream);
  assert.equal(data.cwd, cwd);
  assert.deepEqual(data.changes.map(c => [basename(c.filePath), c.operation, c.currentContents, c.newContents]), [
    ['one.txt', 'update', 'a\r\nb\r\nc\r\n', 'A\r\nb\r\nC\r\n'],
    ['new.txt', 'create', '', 'new\n'], ['gone.txt', 'delete', 'bye\n', ''],
    ['old.txt', 'delete', 'old\n', ''], ['moved.txt', 'create', '', 'moved\n']
  ]);
  assert.equal((await run(patch)).kind, 'deny');
  for (const bad of ['invalid', patch.replace('-a', '-missing'), patch.replace('new.txt', '../outside.txt'),
    patch.replace('new.txt', 'one.txt'), patch.replace('new.txt', 'moved.txt')])
    assert.equal((await run(bad)).kind, 'deny');
  assert.equal(count, 2);
  assert.equal(readFileSync(join(cwd, 'one.txt'), 'utf8'), 'a\r\nb\r\nc\r\n');
  pending = new AbortController();
  assert.equal((await run(patch)).kind, 'cancel');
  for (let i = 0; !cancelId && i < 100; i++) await new Promise(resolve => setTimeout(resolve, 20));
  assert.equal(cancelId, lastId);
  assert.equal(count, 3);
  pending = undefined;
  const approved = async () => {
    const exec = { name: 'apply_patch', arguments: { input: patch }, callId: 'repeat', agent: {} };
    assert.equal((await review(exec, () => ({ kind: 'allow' }))).kind, 'allow');
    return exec;
  };
  let runs = 0;
  await execute(await approved(), () => ++runs);
  await assert.rejects(execute(await approved(), () => ++runs), /Unsaved changes/);
  const modified = await approved();
  modified.arguments.input = patch.replace('+A', '+other');
  await assert.rejects(execute(modified, () => ++runs), /request or workspace changed/);
  assert.equal(checks, 2);
  assert.equal(runs, 1);
  const waiting = { name: 'apply_patch', arguments: { input: patch }, agent: {}, callId: 'repeat' };
  mutate = () => { waiting.arguments.input = patch.replace('+A', '+altered'); };
  const rejected = await review(waiting, () => assert.fail('Changed request escaped review.'));
  assert.equal(rejected.kind, 'deny');
  assert.match(rejected.reason, /changed/);
  console.log('Host parser, batch review, downstream denial, withdrawal and dispatch recheck passed.');
} finally {
  server.close();
  server.closeAllConnections();
  if (dirname(realpathSync(cwd)) === parent) rmSync(cwd, { recursive: true });
}
