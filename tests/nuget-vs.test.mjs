// Run --check <lock> with the Example.sln produced by test-fixture.ps1.
// Optionally verify the no-restore diagnostic on the legacy Probe.sln.
import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { existsSync, readFileSync } from 'node:fs';
import { join, resolve } from 'node:path';

async function check(lockFile) {
  const lock = JSON.parse(readFileSync(lockFile, 'utf8'));
  assert(Number.isInteger(lock.port) && lock.port > 0 && lock.port <= 65535 && lock.authToken);
  assert.equal(lock.workspaceFolders.length, 1);
  const root = resolve(lock.workspaceFolders[0]);
  let id = 0;
  async function query(args, error) {
    const response = await fetch('http://127.0.0.1:' + lock.port + '/mcp/v2', {
      method: 'POST', redirect: 'error', signal: AbortSignal.timeout(30000),
      headers: { 'Content-Type': 'application/json', 'x-dsh-vs-authorization': lock.authToken,
        'x-dsh-vs-cwd': encodeURIComponent(lock.workspaceFolders[0]) },
      body: JSON.stringify({ jsonrpc: '2.0', id: ++id, method: 'tools/call',
        params: { name: 'get_nuget_dependencies', arguments: args } })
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
    assert.equal(resolve(result.solution).toLowerCase(), join(root, 'Example.sln').toLowerCase());
    assert.equal(result.truncated, false);
    assert.deepEqual(result.availableTargets, ['net9.0']);
    assert.deepEqual(result.conflicts, []);
    assert.equal(result.targets.length, 1);
    assert.equal(result.targets[0].target, 'net9.0');
    assert(!result.warnings.some(w => /unavailable|could not be checked/i.test(w)), text);
    assert(!/packagesPath|packageFolders|NuGet\.config|offline|https?:\/\//i.test(text));
    return result;
  }

  await query({}, /project/i);
  await query({ project: 'First', target: 42 }, /string/i);
  await query({ project: '../First/First.csproj' }, /project/i);
  await query({ project: 'First', path: 'obj/project.assets.json' }, /project|unexpected/i);
  if (existsSync(join(root, 'Example.sln'))) {
    const path = join(root, 'First/obj/project.assets.json');
    const digest = () => createHash('sha256').update(readFileSync(path)).digest('hex');
    const before = digest();
    const report = await query({ project: 'First' });
    const { packages, constraints } = report.targets[0];
    const direct = packages.filter(p => p.direct).map(p => p.id).sort();
    assert.deepEqual(direct, ['MSTest.TestAdapter', 'MSTest.TestFramework', 'Microsoft.NET.Test.Sdk'].sort());
    assert(packages.some(p => p.id === 'MSTest.TestFramework' && p.version === '3.1.1'));
    assert(packages.some(p => p.id === 'Newtonsoft.Json' && !p.direct));
    assert(constraints.some(e => e.by === 'Microsoft.NET.Test.Sdk' && e.id === 'Microsoft.TestPlatform.TestHost'));
    const only = await query({ project: report.project, target: 'net9.0' });
    assert.deepEqual(only.targets, report.targets);
    await query({ project: 'First', target: 'no-such-framework' }, /target/i);
    assert.equal(digest(), before);
    console.log('NuGet restore snapshot verified. ' + packages.length + ' package rows including ' + direct.length + ' direct dependencies.');
  } else {
    assert(existsSync(join(root, 'Probe.sln')));
    assert(!existsSync(join(root, 'obj/project.assets.json')));
    await query({ project: 'Probe' }, /restore|assets/i);
    console.log('Missing NuGet restore snapshot reported.');
  }
}
const [, , mode, file] = process.argv;
if (mode !== '--check' || !file) throw Error('Use --check <lock>');
await check(file);
