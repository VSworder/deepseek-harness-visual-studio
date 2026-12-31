// Create a disposable Probe.sln or Native.sln using search-vs or cpp-vs.
// Optionally run --augment <fixture directory> before opening in Visual Studio.
// Run --check <lock file> once the solution is loaded and indexing is complete.
import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { appendFileSync, existsSync, lstatSync, readFileSync } from 'node:fs';
import { basename, join, resolve } from 'node:path';

function augment(root) {
  const cpp = existsSync(join(root, 'Native.sln'));
  const file = join(root, cpp ? 'One.cpp' : 'More.cs');
  const stat = lstatSync(file);
  assert(stat.isFile() && stat.nlink === 1);
  // Only append to these exact, pristine generated sources.
  assert.equal(createHash('sha256').update(readFileSync(file)).digest('hex'), cpp
    ? '252814bb1c9131f1f217c909bce6dd2b84e55e081607c188b8fcebdb6b19ea1f'
    : 'b304ba99e2d585eb716742bfa3506cf920a4f37fedd3514485b30f519c84aa3a');
  const extra = cpp ? [
    'struct DshBase {};',
    'struct DshLeaf : public DshBase {};'
  ] : [
    'public interface IDshProbe { int Compute(); }',
    '/// <summary>Semantic probe contract.</summary>',
    'public abstract class DshBase : IDshProbe {',
    '    public abstract int Compute();',
    '}',
    'public class DshLeaf : DshBase {',
    '    public override int Compute() => 42;',
    '}',
    'public class DshChain {',
    '    public DshChain Next() => this;',
    '    public DshChain Walk() => this.Next().Next();',
    '}'
  ];
  appendFileSync(file, extra.join('\r\n') + '\r\n');
}

async function check(lockFile) {
  const lock = JSON.parse(readFileSync(lockFile, 'utf8'));
  assert(Number.isInteger(lock.port) && lock.port > 0 && lock.port < 65536 && lock.authToken);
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
      assert.match(text, error);
      return;
    }
    assert(!rpc.result.isError, name + ' failed: ' + text);
    return JSON.parse(text);
  }
  const env = await call('get_environment');
  assert.equal(env.pid, lock.pid);
  const cpp = basename(env.solution) === 'Native.sln';
  assert.equal(resolve(env.solution).toLowerCase(), join(root, cpp ? 'Native.sln' : 'Probe.sln').toLowerCase());
  const read = file => readFileSync(join(root, file), 'utf8');
  const at = (file, line, word) => {
    const column = read(file).split(/\r?\n/)[line - 1].indexOf(word) + 1;
    assert(column > 0, 'Check fixture text at ' + file + ':' + line);
    return { file, line, column };
  };
  const locations = rows => rows.map(r => basename(r.file).toLowerCase() + ':' + r.line).sort();
  const use = cpp ? at('One.cpp', 6, 'Add(3)') : at('Consumer.cs', 3, 'Add(2)');
  const add = cpp ? at('Sample.h', 4, 'Add(int') : at('Example.cs', 3, 'Add(int');
  const type = cpp ? at('Sample.h', 3, 'Counter') : at('Example.cs', 2, 'Counter');
  const info = await call('get_symbol_info', use);
  assert.equal(info.name, 'Add');
  assert.equal(info.truncated, false);
  assert.deepEqual(locations(info.definitions), [cpp ? 'sample.h:4' : 'example.cs:3']);
  assert.equal(info.definitions[0].column, add.column);
  assert.deepEqual((await call('find_implementations', type)).implementations, []);
  await call('get_call_hierarchy', type, /method|function/i);
  await call('find_implementations', add, /class|interface|override/i);
  await call('get_symbol_info', { ...use, column: 0 }, /column/i);
  await call('get_symbol_info', { ...use, line: 888 }, /line/i);
  const more = cpp ? 'One.cpp' : 'More.cs';
  const augmented = read(more).includes('DshBase');
  if (augmented) {
    const base = cpp ? at(more, 10, 'DshBase') : at(more, 12, 'DshBase');
    const derived = await call('find_implementations', base);
    assert.deepEqual(locations(derived.implementations), [cpp ? 'one.cpp:11' : 'more.cs:15'], JSON.stringify(derived));
    if (!cpp) {
      const docs = await call('get_symbol_info', base);
      assert.match(docs.documentation, /Semantic probe contract/);
      const impl = await call('find_implementations', at(more, 10, 'IDshProbe'));
      assert(locations(impl.implementations).includes('more.cs:12'), JSON.stringify(impl));
      const overrides = await call('find_implementations', at(more, 13, 'Compute'));
      assert.deepEqual(locations(overrides.implementations), ['more.cs:16']);
      if (read(more).includes('DshChain')) {
        const chain = await call('get_call_hierarchy', at(more, 20, 'Walk()'));
        const source = read(more).split(/\r?\n/)[19];
        assert.equal(chain.truncated, false);
        assert.deepEqual(chain.callees.map(c => c.column).sort((a, b) => a - b),
          [source.indexOf('Next()') + 1, source.lastIndexOf('Next()') + 1], JSON.stringify(chain));
      }
    }
  }
  const incoming = await call('get_call_hierarchy', add);
  assert.deepEqual(locations(incoming.callers), cpp ? ['one.cpp:6', 'two.cpp:2'] :
    ['consumer.cs:3', 'consumer.vb:4', 'example.cs:5'], JSON.stringify(incoming));
  const readMethod = cpp ? at('One.cpp', 2, 'Read()') : at('Example.cs', 5, 'Read()');
  const outgoing = await call('get_call_hierarchy', readMethod);
  assert(outgoing.callees.some(c => c.line === (cpp ? 6 : 5) && /Add/.test(c.signature)), JSON.stringify(outgoing));
  if (!cpp) {
    assert.equal(info.type, 'int');
    const vb = await call('get_symbol_info', at('Consumer.vb', 4, 'add(3)'));
    assert.deepEqual(locations(vb.definitions), ['example.cs:3']);
    const run = await call('get_call_hierarchy', at('Consumer.vb', 6, 'Run'));
    assert(run.callees.some(c => c.line === 7 && /twice/i.test(c.signature)), JSON.stringify(run));
    await call('get_symbol_info', at('Shared.cs', 1, 'OnlyHere'), /project/i);
  }
  if (cpp && existsSync(join(root, 'SharedHeader.h'))) {
    await call('open_file', { file: 'SharedHeader.h', project: 'Native' });
    const shared = at('SharedHeader.h', 2, 'DshShared');
    for (const project of ['Native', 'Peer']) {
      await call('get_code_actions', { ...shared, project }, /shared|project context/i);
    }
  }
  await call('navigate_to', add);
  const before = await call('get_current_selection');
  const text = read(add.file);
  await call('get_code_actions', use, /active/i);
  const suggestions = await call('get_code_actions', add);
  assert(suggestions.providers > 0 && Array.isArray(suggestions.actions));
  assert(suggestions.actions.every(a => a.title && typeof a.hasPreview === 'boolean'));
  if (!cpp) {
    assert(!suggestions.warnings.some(w => /SuggestedActionsSource failed/.test(w)), JSON.stringify(suggestions));
    assert(suggestions.actions.length > 0, 'Expected C# refactorings: ' + JSON.stringify(suggestions));
    const checkPreview = plan => {
      assert(plan.previewOnly && !plan.truncated && plan.fileCount > 0 && plan.editCount > 0);
      const changed = new Map();
      for (const row of plan.files) {
        const name = basename(row.file);
        const source = read(name);
        assert.equal(createHash('sha256').update(source).digest('hex'), row.originalSha256);
        let next = source;
        for (const edit of [...row.edits].reverse()) {
          assert.equal(source.slice(edit.offset, edit.offset + edit.length), edit.oldText);
          next = next.slice(0, edit.offset) + edit.newText + next.slice(edit.offset + edit.length);
        }
        assert.notEqual(next, source);
        changed.set(name, next);
      }
      return changed;
    };
    const item = suggestions.actions.find(a => a.actionId);
    assert(item, 'Expected a previewable built-in action: ' + JSON.stringify(suggestions));
    const quickFix = await call('preview_changes', { actionId: item.actionId });
    assert.equal(quickFix.kind, 'codeAction');
    assert(checkPreview(quickFix).has(add.file));
    await call('preview_changes', { actionId: item.actionId, newName: 'Other' }, /alone/i);
    const rename = await call('preview_changes', { ...use, newName: 'Increment' });
    const changes = checkPreview(rename);
    assert.equal(rename.kind, 'rename');
    assert.equal(changes.size, 3);
    assert.match(changes.get('Example.cs'), /int Increment\(int/);
    assert.match(changes.get('Example.cs'), /string Add\(string/);
    assert.match(changes.get('Example.cs'), /"Add\(5\)"/);
    assert.match(changes.get('Consumer.cs'), /Increment\(2\)/);
    assert.match(changes.get('Consumer.vb'), /Increment\(3\)/i);
    await call('preview_changes', { ...add, newName: 'class' }, /identifier/i);
    const baseline = await call('get_errors', { file: add.file });
    assert(baseline.snapshotId, JSON.stringify(baseline));
    const delta = await call('get_errors', { file: add.file, since: baseline.snapshotId });
    assert.equal(delta.delta.status, 'compared');
    assert.notEqual(delta.snapshotId, baseline.snapshotId);
    await call('get_errors', { since: baseline.snapshotId }, /scope/i);
    console.log('Verified VS action, 3-file rename, original text hashes and scoped diagnostic delta.');
  } else {
    assert(suggestions.actions.every(a => !a.actionId));
    await call('preview_changes', { ...add, newName: 'Increment' }, /C# and VB/);
  }
  assert.deepEqual(await call('get_current_selection'), before);
  const document = await call('get_document_text', { file: add.file });
  assert.equal(document.text, text);
  assert.equal(document.dirty, false);
  assert.equal(read(add.file), text);
  console.log('Semantic checks passed', { cpp, augmented, callers: incoming.callers.length,
    callees: outgoing.callees.length, providers: suggestions.providers, actions: suggestions.actions.length,
    warnings: suggestions.warnings });
}

const [mode, path] = process.argv.slice(2);
assert(path && ['--augment', '--check'].includes(mode), 'Use --augment <fixture directory> or --check <lock>');
if (mode === '--augment') augment(resolve(path));
else await check(path);
