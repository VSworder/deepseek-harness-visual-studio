// Open the search-vs.test.mjs fixture in Visual Studio and activate its saved Example.cs.
// Use a caret or selection. This check never moves the caret or modifies the workspace.
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';

const args = process.argv.slice(2);
if (args[0] === '--check') args.shift();
assert(args.length === 1, 'Use node tests/editor-vs.test.mjs --check <bridge lock file>');

function parse(text, label) {
  try { return JSON.parse(text); }
  catch { throw new Error(label + ' did not contain valid JSON'); }
}

const lock = parse(readFileSync(args[0], 'utf8'), 'Bridge lock');
assert(Number.isInteger(lock.port) && lock.port > 0 && lock.port <= 65535);
assert(Number.isInteger(lock.pid) && lock.pid > 0 && typeof lock.authToken === 'string' && lock.authToken);
assert(Array.isArray(lock.workspaceFolders) && lock.workspaceFolders.length);
const key = path => resolve(path).toLowerCase();
const root = lock.workspaceFolders[0];
const file = join(root, 'Example.cs');
let id = 0;
async function read(name) {
  const request = { jsonrpc: '2.0', id: ++id, method: 'tools/call', params: { name, arguments: {} } };
  const response = await fetch('http://127.0.0.1:' + lock.port + '/mcp/v2', {
    method: 'POST', redirect: 'error', signal: AbortSignal.timeout(30000),
    headers: { 'Content-Type': 'application/json', 'x-dsh-vs-authorization': lock.authToken,
        'x-dsh-vs-cwd': encodeURIComponent(lock.workspaceFolders[0]) },
    body: JSON.stringify(request)
  });
  assert.equal(response.status, 200, name);
  const rpc = parse(await response.text(), name);
  assert(rpc.id === id && !rpc.error && rpc.result && !rpc.result.isError, name + ' failed');
  const data = parse(rpc.result.content[0].text, name);
  assert(Array.isArray(data.warnings) && !data.warnings.length, name + ' returned warnings');
  assert.equal(typeof data.truncated, 'boolean', name + ' truncation flag');
  return data;
}

const env = await read('get_environment');
assert(env.ide === 'Visual Studio' && env.pid === lock.pid && !env.truncated, 'Unexpected VS instance');
assert(/\.sln$/i.test(env.solution) && key(dirname(env.solution)) === key(root) && key(env.folder) === key(root),
  'Open the saved test solution in this workspace');
assert(Array.isArray(env.workspaceFolders) && env.workspaceFolders.length === lock.workspaceFolders.length &&
  env.workspaceFolders.every((path, i) => key(path) === key(lock.workspaceFolders[i])), 'Workspace mismatch');

const open = await read('get_open_files');
assert(open.activeFile && key(open.activeFile) === key(file), 'Activate Example.cs');
assert(Array.isArray(open.files) && open.files.length && open.files.length <= 200 && !open.truncated);
assert(open.files.every((row, i) => typeof row.file === 'string' && row.file && row.active === (i === 0)),
  'Expected exactly one active marker on the first file');
assert(open.files[0].file === open.activeFile &&
  new Set(open.files.map(row => row.file.toLowerCase())).size === open.files.length, 'Invalid document list');

const selected = await read('get_current_selection');
assert(selected.file && key(selected.file) === key(file), 'The current text view must be Example.cs');
assert.equal(selected.maxChars, 8000);
const source = readFileSync(file, 'utf8').replace(/^\uFEFF/, '');
const lines = source.split(/\r\n|\r|\n/);
const starts = [0, ...Array.from(source.matchAll(/\r\n|\r|\n/g), match => match.index + match[0].length)];
function offset(line, column) {
  assert(Number.isInteger(line) && line >= 1 && line <= lines.length, 'Invalid line');
  assert(Number.isInteger(column) && column >= 1 && column <= lines[line - 1].length + 1, 'Invalid column');
  return starts[line - 1] + column - 1;
}

const start = offset(selected.line, selected.column);
let expected;
if (selected.kind === 'caret') {
  assert(selected.endLine === null && selected.endColumn === null);
  expected = lines[selected.line - 1];
} else {
  assert.equal(selected.kind, 'selection');
  const end = offset(selected.endLine, selected.endColumn);
  assert(end > start, 'Expected a nonempty forward range');
  expected = source.slice(start, end);
}
let prefix = expected.slice(0, selected.maxChars).replace(/[\uD800-\uDBFF]$/, '');
if (prefix.endsWith('\r') && expected[prefix.length] === '\n') prefix = prefix.slice(0, -1);
assert.equal(selected.truncated, prefix.length < expected.length);
assert(selected.text === prefix, 'Editor text differs from the saved fixture at the returned location');
console.log('PASS: 3 read-only MCP calls with a live ' + selected.kind);
