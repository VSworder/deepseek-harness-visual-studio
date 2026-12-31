// Append to a disposable search-vs or cpp-vs fixture immediately after
// semantic-vs --augment. Use --check <lock> after indexing completes.
import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { appendFileSync, existsSync, lstatSync, readFileSync } from 'node:fs';
import { basename, join, resolve } from 'node:path';

const count = 207;
const fileName = cpp => cpp ? 'One.cpp' : 'More.cs';

function augment(root) {
  const cpp = existsSync(join(root, 'Native.sln'));
  const file = join(root, fileName(cpp));
  const stat = lstatSync(file);
  assert(stat.isFile() && stat.nlink === 1);
  assert.equal(createHash('sha256').update(readFileSync(file)).digest('hex'), cpp
    ? 'fdbdbb9485c02d38118b0112eb45aa7fc6c6f66700f653db4853f324851bc9ac'
    : '00110248ff3683a2c62eda19de90aeede8f0c3b55c30b674d35f7edb3f38ba9e',
    'Expected a freshly generated, augmented paging fixture');
  const rows = [];
  for (let i = 0; i < count; ++i)
    rows.push((cpp ? 'struct ' : 'class ') + 'DshPageType' + i +
      ' { int PageMethod() { return 1; } }' + (cpp ? ';' : ''));
  if (!cpp) rows.push('class DshPaging {');
  rows.push('int PageAnchor() { return 1; }', 'int PageConsumer() { int n = 0;');
  for (let i = 0; i < count; ++i) rows.push('n += PageAnchor();');
  rows.push('return n; }');
  if (!cpp) rows.push('}');
  appendFileSync(file, rows.join('\r\n') + '\r\n');
}

async function check(lockFile) {
  const lock = JSON.parse(readFileSync(lockFile, 'utf8'));
  assert(Number.isInteger(lock.port) && lock.port > 0 && lock.port < 65536 && lock.authToken);
  assert.equal(lock.workspaceFolders.length, 1);
  const root = resolve(lock.workspaceFolders[0]);
  let id = 0;
  async function call(name, args, error) {
    const response = await fetch('http://127.0.0.1:' + lock.port + '/mcp/v2', {
      method: 'POST', redirect: 'error', signal: AbortSignal.timeout(40000),
      headers: { 'Content-Type': 'application/json', 'x-dsh-vs-authorization': lock.authToken,
        'x-dsh-vs-cwd': encodeURIComponent(lock.workspaceFolders[0]) },
      body: JSON.stringify({ jsonrpc: '2.0', id: ++id, method: 'tools/call', params: { name, arguments: args } })
    });
    assert.equal(response.status, 200);
    const rpc = await response.json();
    assert.equal(rpc.id, id);
    assert(!rpc.error, rpc.error?.message);
    const text = rpc.result.content[0].text;
    if (error) {
      assert(rpc.result.isError, 'Expected tool error from ' + name);
      assert.match(text, error);
      return;
    }
    assert(!rpc.result.isError, name + ' failed: ' + text);
    return JSON.parse(text);
  }
  const env = await call('get_environment', {});
  assert.equal(env.pid, lock.pid);
  const cpp = basename(env.solution) === 'Native.sln';
  assert.equal(resolve(env.solution).toLowerCase(), join(root, cpp ? 'Native.sln' : 'Probe.sln').toLowerCase());
  const file = fileName(cpp);
  const lines = readFileSync(join(root, file), 'utf8').split(/\r?\n/);
  const line = lines.findIndex(row => row.startsWith('int PageAnchor()')) + 1;
  assert(line > 0, 'Use paging-vs --augment before opening the solution.');
  const lookup = { name: 'PageMethod', language: cpp ? 'cpp' : 'managed' };
  const anchor = { file, line, column: 5 };
  await call('find_symbols', { ...lookup, pageSize: '2' }, /integer/);
  await call('find_symbols', { ...lookup, pageSize: 201 }, /pageSize/);
  await call('get_document_symbols', { file, pageSize: 2 }, /pageSize/);
  for (const field of ['symbols', 'references']) {
    const method = 'find_' + field;
    const refs = field === 'references';
    const args = refs ? { ...anchor, pageSize: 101 } : lookup;
    const first = await call(method, args);
    assert.equal(first.snapshotCount, count, JSON.stringify(first.warnings));
    assert.equal(first[field].length, args.pageSize ?? 200);
    assert.equal(first.offset, 0);
    const cursor = first.nextCursor;
    assert.match(cursor, /^[0-9a-f]{32}$/);
    await call(method, { ...args, cursor, pageSize: 1 }, /cursor/i);
    await call(refs ? 'find_symbols' : 'find_references', { ...(refs ? lookup : anchor), cursor }, /cursor/i);
    await call(method, { ...args, cursor, ...(refs ? { line: line + 1 } : { name: 'PageAnchor' }) }, /cursor/i);
    let part = first;
    const found = [];
    while (true) {
      assert.equal(part.incomplete, false);
      assert.equal(part.capturedAtUtc, first.capturedAtUtc);
      assert.equal(part.offset, found.length);
      if (refs) assert.deepEqual(part.symbol, first.symbol);
      assert(part[field].every(row => basename(row.file).toLowerCase() === file.toLowerCase()));
      found.push(...part[field].map(row => row.line));
      assert(found.length <= count);
      assert.equal(part.truncated, part.nextCursor !== null);
      if (!part.nextCursor) break;
      const next = { ...args, cursor: part.nextCursor };
      part = await call(method, next);
      assert.deepEqual(await call(method, next), part);
    }
    const expected = lines.flatMap((row, i) => row.includes(refs ? 'n += PageAnchor();' : 'int PageMethod()') ? [i + 1] : []);
    assert.deepEqual(found, expected);
  }
  console.log('Paged 207 declarations and 207 references in ' + file + ' (' + id + ' live calls).');
}

const [, , mode, path] = process.argv;
if (mode === '--augment' && path) augment(resolve(path));
else if (mode === '--check' && path) await check(resolve(path));
else throw new Error('Use --augment <disposable fixture directory> or --check <bridge lock file>.');
