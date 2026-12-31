// Append to the exact generated Probe fixture before opening it in VS, or
// inject a helper into the generated offline Example fixture's existing test.
// --augment <Probe directory> | --augment-mstest <Example directory> | --check <lock>
import assert from 'node:assert/strict';
import { appendFileSync, existsSync, lstatSync, readFileSync, writeFileSync } from 'node:fs';
import { join, resolve } from 'node:path';

function augment(root, real) {
  const path = join(root, real ? 'First/Cases.cs' : 'Consumer.cs');
  const stat = lstatSync(path);
  assert(stat.isFile() && stat.nlink === 1);
  const src = readFileSync(path, 'utf8');
  const expected = real ? [
    'using Microsoft.VisualStudio.TestTools.UnitTesting;',
    '[TestClass] public class FirstCases', '{',
    '    [TestMethod] public void Works() { Assert.AreEqual(4, 2 + 2); }',
    '    [TestMethod, Ignore] public void Skipped() { }', '}'
  ] : [
    'public class Consumer {', '    // return new Sample.Counter().Add(2);',
    '    public int Test() => /* 🧭 */ new Sample.Counter().Add(2);', '}'
  ];
  assert.equal(src.replace(/\r\n/g, '\n').trimEnd(), expected.join('\n'), 'Require pristine generated fixture');
  const sln = readFileSync(join(root, real ? 'Example.sln' : 'Probe.sln'), 'utf8');
  assert(sln.includes(real ? '89A101D0-9638-444A-B5C4-5CBE1A18E6E4' : '38E49841-E747-4DB3-B90A-FAC90C3A43E7'));
  if (real) {
    const text = src.replace('Assert.AreEqual(4, 2 + 2)', 'Assert.AreEqual(4, ProbeValue())');
    writeFileSync(path, text.replace('    [TestMethod, Ignore]', '    private int ProbeValue() => 2 + 2;\r\n    [TestMethod, Ignore]'), 'utf8');
    return;
  }
  appendFileSync(path, [
    'namespace Xunit { public class FactAttribute : System.Attribute {} }',
    'namespace Related { public class Suite {',
    '    private int Value(int n) => n + 1;',
    '    private int Value(string s) => s.Length;',
    '    private int Helper() => Value(3);',
    '    [Xunit.Fact] public void Direct() { Value(1); Value(2); }',
    '    [Xunit.Fact] public void Indirect() { Helper(); }',
    '    [Xunit.Fact] public void Other() { Value("text"); }',
    '    [Xunit.Fact] public void NoCall() { System.Func<int, int> f = Value; }',
    '} }', ''
  ].join('\r\n'));
}

async function check(path) {
  const lock = JSON.parse(readFileSync(path, 'utf8'));
  assert(Number.isInteger(lock.port) && lock.port > 0 && lock.port <= 65535 && lock.authToken);
  assert.equal(lock.workspaceFolders.length, 1);
  const root = resolve(lock.workspaceFolders[0]);
  const real = existsSync(join(root, 'Example.sln'));
  const file = real ? 'First/Cases.cs' : 'Consumer.cs';
  const lines = readFileSync(join(root, file), 'utf8').split(/\r?\n/);
  const at = token => {
    const i = lines.findIndex(s => s.includes(token));
    assert(i >= 0, 'Generate related tests fixture first');
    return { file, line: i + 1, column: lines[i].indexOf(token) + 1 };
  };
  let id = 0;
  async function query(args, error) {
    const response = await fetch('http://127.0.0.1:' + lock.port + '/mcp/v2', {
      method: 'POST', redirect: 'error', signal: AbortSignal.timeout(35000),
      headers: { 'Content-Type': 'application/json', 'x-dsh-vs-authorization': lock.authToken,
        'x-dsh-vs-cwd': encodeURIComponent(lock.workspaceFolders[0]) },
      body: JSON.stringify({ jsonrpc: '2.0', id: ++id, method: 'tools/call',
        params: { name: 'find_related_tests', arguments: args } })
    });
    assert.equal(response.status, 200);
    const rpc = await response.json();
    assert.equal(rpc.id, id);
    assert(!rpc.error, rpc.error?.message);
    const text = rpc.result.content[0].text;
    if (error) {
      assert(rpc.result.isError);
      assert.match(text, error);
      return;
    }
    assert(!rpc.result.isError, text);
    const result = JSON.parse(text);
    assert.equal(result.truncated, false);
    assert.equal(result.maxDepth, 3);
    assert.equal(resolve(result.solution).toLowerCase(), join(root, real ? 'Example.sln' : 'Probe.sln').toLowerCase());
    return result;
  }
  if (real) {
    const report = await query(at('ProbeValue() =>'));
    assert.equal(report.tests.length, 1, JSON.stringify(report));
    const [test] = report.tests;
    assert.equal(test.framework, 'MSTest');
    assert.equal(test.depth, 1);
    assert.equal(test.fullyQualifiedName, 'FirstCases.Works');
    assert.equal(test.runTests?.fullyQualifiedName, test.fullyQualifiedName, JSON.stringify(report));
    assert.match(test.runTests.project, /First\.csproj$/i);
    assert.equal(test.path[0].line, at('ProbeValue())').line);
  } else {
    const report = await query(at('Value(int'));
    assert.deepEqual(report.tests.map(t => t.fullyQualifiedName), ['Related.Suite.Direct', 'Related.Suite.Indirect']);
    assert.deepEqual(report.tests.map(t => t.depth), [1, 2]);
    assert(report.tests.every(t => t.framework === 'xUnit' && t.project === 'Consumer' && !t.runTests));
    assert.deepEqual(report.tests[1].path.map(e => e.line), [at('Helper();').line, at('Value(3)').line]);
    assert.equal(report.tests[1].path[1].column, at('Value(3)').column);
    assert.deepEqual((await query(at('Value(1)'))).tests, report.tests);
    const other = await query(at('Value(string'));
    assert.deepEqual(other.tests.map(t => t.fullyQualifiedName), ['Related.Suite.Other']);
    await query(at('Suite {'), /method/i);
    await query({ file: 'Shared.cs', line: 1, column: 5 }, /multiple|ambiguous/i);
    await query({ ...at('Value(int'), project: 'Probe' }, /document/i);
    await query({ ...at('Value(int'), file: 'Native.cpp' }, /C#|VB/i);
    await query({ ...at('Value(int'), column: 0 }, /column/i);
  }
  console.log('Related test analysis passed (' + id + ' calls, ' + (real ? 'real MSTest' : 'source markers') + ').');
}
const [, , mode, path] = process.argv;
if (mode === '--check' && path) await check(path);
else if ((mode === '--augment' || mode === '--augment-mstest') && path) augment(resolve(path), mode === '--augment-mstest');
else throw Error('Use --augment, --augment-mstest or --check. See file header.');
