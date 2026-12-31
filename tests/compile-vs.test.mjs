// Open the disposable search-vs Probe.sln, then run --check <bridge lock>.
// The negative probes intentionally introduce compiler errors only in memory.
import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { basename, join, resolve } from 'node:path';

const [, , mode, file] = process.argv;
if (mode !== '--check' || !file) throw Error('Use --check <bridge lock> on the Probe.sln fixture.');
const lock = JSON.parse(readFileSync(file, 'utf8'));
assert(Number.isInteger(lock.port) && lock.port > 0 && lock.port <= 65535 && lock.authToken);
assert.equal(lock.workspaceFolders.length, 1);
const root = resolve(lock.workspaceFolders[0]);
let id = 0;
async function call(name, args = {}, error) {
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
    return assert.match(text, error);
  }
  assert(!rpc.result.isError, name + ' failed: ' + text);
  return JSON.parse(text);
}

const env = await call('get_environment');
assert.equal(env.pid, lock.pid);
assert.equal(resolve(env.solution).toLowerCase(), join(root, 'Probe.sln').toLowerCase());
const files = ['Example.cs', 'More.cs', 'Consumer.cs', 'Consumer.vb', 'Shared.cs'];
const read = name => readFileSync(join(root, name), 'utf8');
const fingerprint = text => createHash('sha256').update(text, 'utf8').digest('hex');
const contents = new Map(files.map(name => [name, read(name)]));
assert(contents.get('Example.cs').includes('partial class Counter'));
const preview = (edits, error) => call('preview_compile', { edits }, error);
const anchors = files.slice(0, 2).map(file => ({ file, oldText: 'partial class Counter', newText: 'partial class RenamedCounter' }));
const broken = await preview(anchors);
assert(broken.previewOnly && broken.complete && !broken.truncated, JSON.stringify(broken));
assert(broken.added.some(d => basename(d.file || '') === 'Consumer.cs' && d.severity === 'error' && d.line === 3),
  JSON.stringify(broken));
assert(broken.added.some(d => basename(d.file || '') === 'Consumer.vb' && d.severity === 'error' && d.line === 3),
  JSON.stringify(broken));
assert(broken.after.errors >= broken.before.errors + 2);
assert.equal(broken.editCount, 2);
for (const row of broken.files) assert.equal(row.originalSha256, fingerprint(contents.get(basename(row.file))));
const use = 'new Sample.Counter()';
const fixed = await preview([...anchors,
  { file: 'Consumer.cs', oldText: use, newText: 'new Sample.RenamedCounter()',
    offset: contents.get('Consumer.cs').lastIndexOf(use), originalSha256: fingerprint(contents.get('Consumer.cs')) },
  { file: 'Consumer.vb', oldText: 'New Sample.Counter()', newText: 'New Sample.RenamedCounter()' }
]);
assert(fixed.complete && !fixed.added.some(row => row.severity === 'error'), JSON.stringify(fixed));
assert.equal(fixed.editCount, 4);
const linked = await preview([{ file: 'Shared.cs', oldText: '=> 2;', newText: '=> MissingSymbol;' }]);
assert.equal(linked.files[0].owners, 2);
assert.deepEqual(linked.added.filter(r => r.code === 'CS0103').map(r => r.project).sort(), ['Consumer', 'Probe']);
const insertion = { file: 'Consumer.cs', offset: 0, oldText: '', newText: '#warning dsh_preview\r\n',
  originalSha256: fingerprint(contents.get('Consumer.cs')) };
const warning = await preview([insertion]);
assert(warning.added.some(r => r.code === 'CS1030' && r.line === 1));
await preview([{ ...insertion, originalSha256: '0'.repeat(64) }], /sha256/i);
await preview([{ ...anchors[0], oldText: 'stale_token' }], /oldText/i);
await preview([{ ...anchors[0], file: 'Native.cpp' }], /existing|C\+\+/i);
await preview([{ ...anchors[0], file: '../outside.cs' }], /solution/i);
await preview([{ ...anchors[0], oldText: 'Add' }], /ambiguous/i);
await preview([anchors[0], anchors[0]], /overlap/i);
await preview([], /edits/i);
await preview(JSON.stringify(anchors), /array/i);
await preview([{ ...anchors[0], offset: '0' }], /integer/i);
await preview([{ ...anchors[0], oldText: false }], /string/i);
await preview([{ ...anchors[0], apply: true }], /unknown|only|unexpected/i);
const after = await preview(anchors);
assert.equal(after.addedCount, broken.addedCount);
for (const [file, original] of contents) assert.equal(read(file), original);
console.log('Compile preview passed (' + id + ' calls). C# and VB diagnosed in memory. All five files unchanged.');
