// Use the disposable fixtures from search-vs or cpp-vs. Before opening
// Native.sln you can opt into the stronger per-file compile context checks:
//   node tests/project-vs.test.mjs --prepare-native <cpp-vs-fixture-root>
//   node tests/project-vs.test.mjs --check <lock> [--missing-cpp]
// Use --check-build only with a fresh "search-vs --create <dir> --fail-vb" fixture.
// Reject the first project request. Verify and approve the following three.
//   node tests/project-vs.test.mjs --start-reopen <lock>
// Close the saved fixture document in VS, then use the integer printed above:
//   node tests/project-vs.test.mjs --check-reopened <lock> <previous-version>
import assert from 'node:assert/strict';
import { basename, join, resolve } from 'node:path';
import { existsSync, lstatSync, readFileSync, writeFileSync } from 'node:fs';
import { setTimeout as delay } from 'node:timers/promises';

async function checkBuild(root, call) {
  assert(readFileSync(join(root, 'VisualBasic.vbproj'), 'utf8').includes('DshProbeUnrelatedFailure'));
  const output = name => existsSync(join(root, 'bin', name, name + '.dll'));
  const clean = () => assert(!output('Probe') && !output('Consumer') && !output('VisualBasic'),
    'Expected a fresh disposable fixture with no build outputs.');
  clean();
  const { owningProjects: [project] } = await call('get_project_dependencies', { file: 'Consumer.cs' });
  assert.equal(basename(project), 'Consumer.csproj');
  const finish = async (job, state) => {
    assert.equal(job.state, 'awaiting_approval');
    const until = Date.now() + 100000;
    do {
      await delay(200);
      job = await call('get_job', { jobId: job.jobId });
    } while (['awaiting_approval', 'running', 'cancelling'].includes(job.state) && Date.now() < until);
    assert.equal(job.state, state, JSON.stringify(job));
    return job;
  };
  const build = args => call('build_solution', { timeoutSeconds: 90, ...args });
  await call('build_solution', { project: '' }, /project/i);
  await call('build_solution', { project: 5 }, /string/i);
  await call('build_solution', { project, runner: 'dotnet' }, /project|unexpected/i);
  const missing = await finish(await build({ project: 'NoSuchProject' }), 'failed');
  assert.match(missing.error, /project/i);
  const cancel = await build({ project });
  await call('cancel_job', { jobId: cancel.jobId });
  await finish(cancel, 'cancelled');
  await finish(await build({ project, timeoutSeconds: 1 }), 'timed_out');
  console.log('Reject Consumer and its dependency Probe.');
  await finish(await build({ project: 'Consumer' }), 'rejected');
  clean();
  console.log('Approve Consumer and its dependency Probe.');
  const ok = await finish(await build({ project }), 'succeeded');
  assert.equal(ok.result.project, project);
  assert.equal(basename(ok.result.projectPath), 'Consumer.csproj');
  assert.match(ok.result.projectConfiguration, /Debug/i);
  assert.deepEqual(ok.result.dependencies.map(p => basename(p)), ['Probe.csproj']);
  assert.equal(ok.result.projectObserved, true);
  assert.deepEqual(ok.result.observedProjects.map(row => basename(row.project)).sort(), ['Consumer.csproj', 'Probe.csproj']);
  assert(ok.result.observedProjects.every(row => row.completed && row.succeeded && row.inScope && !row.cancelled));
  assert(ok.result.completed && ok.result.succeeded);
  assert(ok.result.jobDiagnostics?.diagnostics.some(d => d.code === 'DSH6001' && d.severity === 'warning'), JSON.stringify(ok.result));
  assert(output('Consumer') && output('Probe') && !output('VisualBasic'));
  console.log('Approve VisualBasic. Its target must fail.');
  const broken = await finish(await build({ project: 'VisualBasic' }), 'failed');
  assert.match(JSON.stringify(broken.result), /DSH5001/, JSON.stringify(broken));
  assert(broken.result.jobDiagnostics?.diagnostics.some(d => d.code === 'DSH5001' && d.severity === 'error'), JSON.stringify(broken.result));
  assert(!JSON.stringify(broken.result.jobDiagnostics).includes('DSH6001'));
  assert.deepEqual((await call('get_job', { jobId: ok.jobId })).result.jobDiagnostics, ok.result.jobDiagnostics);
  assert.equal(basename(broken.result.project), 'VisualBasic.vbproj');
  assert.equal(broken.result.projectObserved, true);
  assert(broken.result.observedProjects.every(row => row.inScope && basename(row.project) !== 'Consumer.csproj'));
  assert(broken.result.observedProjects.some(row => row.project === broken.result.project && row.succeeded === false));
  assert(broken.result.completed && broken.result.succeeded === false && !output('VisualBasic'));
  console.log('Approve the solution. The same failure must be visible.');
  const full = await finish(await build({}), 'failed');
  assert.match(JSON.stringify(full.result), /DSH5001/, JSON.stringify(full));
  assert.equal(full.result.project, null);
  assert(!JSON.stringify(full.result.jobDiagnostics).includes('DSH6001'));
  assert(full.result.completed && full.result.succeeded === false && !output('VisualBasic'));
  console.log('Project build checks passed, including the intentionally failing sibling and full build.');
}

const probeMacro = 'DSH_CONTEXT_PROBE=42';

function prepareNative(root) {
  // Refuse real projects and non-local files. Only the generated One.cpp
  // compile item is edited. A second invocation fails instead of appending.
  const file = join(resolve(root), 'Native.vcxproj');
  const stat = lstatSync(file);
  assert(stat.isFile() && stat.nlink === 1);
  const original = readFileSync(file, 'utf8');
  assert(original.includes('<ProjectGuid>{E596956C-7809-44F9-80AE-6DB808BE5DC6}</ProjectGuid>'));
  assert(readFileSync(join(root, 'One.cpp'), 'utf8').includes('Sample::Counter item;'));
  const tag = '<ClCompile Include="One.cpp" />';
  assert.equal(original.split(tag).length, 2);
  const configured = '<ClCompile Include="One.cpp">' +
    '<PreprocessorDefinitions>' + probeMacro + ';DSH_MASKED=private_probe;%(PreprocessorDefinitions)</PreprocessorDefinitions>' +
    '<AdditionalIncludeDirectories>$(ProjectDir)ProbeInclude;%(AdditionalIncludeDirectories)</AdditionalIncludeDirectories>' +
    '<LanguageStandard>stdcpp20</LanguageStandard></ClCompile>';
  writeFileSync(file, original.replace(tag, configured), 'utf8');
}

async function check(lockPath, mode, option) {
  const lock = JSON.parse(readFileSync(lockPath, 'utf8'));
  assert(Number.isInteger(lock.port) && lock.port > 0 && lock.port <= 65535 && lock.authToken);
  assert.equal(lock.workspaceFolders.length, 1);
  const root = resolve(lock.workspaceFolders[0]);
  let id = 0;
  async function call(name, args = {}, error) {
    const response = await fetch('http://127.0.0.1:' + lock.port + '/mcp/v2', {
      method: 'POST', redirect: 'error', signal: AbortSignal.timeout(35000),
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
      assert(rpc.result.isError, 'Expected failure from ' + name);
      assert.match(text, error);
      return;
    }
    assert(!rpc.result.isError, name + ' failed: ' + text);
    return JSON.parse(text);
  }
  const env = await call('get_environment');
  assert.equal(env.pid, lock.pid);
  const native = basename(env.solution) === 'Native.sln';
  assert.equal(resolve(env.solution).toLowerCase(), join(root, native ? 'Native.sln' : 'Probe.sln').toLowerCase());
  const file = native ? 'One.cpp' : 'Consumer.cs';
  const original = readFileSync(join(root, file), 'utf8');
  assert(original.includes(native ? 'Sample::Counter item;' : '/* 🧭 */ new Sample.Counter().Add(2);'));
  if (mode === '--check-build') {
    assert(!native);
    return checkBuild(root, call);
  }
  const project = native ? 'Native' : 'Consumer';
  if (mode === '--check-lines') {
    const before = await call('get_open_files');
    const doc = native ? 'Two.cpp' : 'Consumer.vb';
    const lines = readFileSync(join(root, doc), 'utf8').split('\r\n');
    const remote = await call('get_document_text', { file: doc, line: 2, contextLines: 1 });
    assert.equal(remote.text, lines.slice(0, 3).join('\r\n') + '\r\n');
    assert.equal(remote.startLine, 1);
    assert.equal(remote.endLine, 3);
    assert.equal(remote.source, 'disk');
    assert.equal(remote.dirty, false);
    await call('get_document_text', { file: doc, line: 50000 }, /outside/i);
    await call('get_document_text', { file: doc, line: 2, offset: 0 }, /line/i);
    await call('get_document_text', { file: doc, contextLines: 2 }, /requires/i);
    await call('get_document_text', { file: doc, line: 2, contextLines: 101 }, /contextLines/i);
    await call('get_document_text', { file: '../unowned.cs', line: 1 }, /document|project/i);
    assert.deepEqual(await call('get_open_files'), before);
    console.log('Line context passed for a closed document, no tab or focus changes.');
    return;
  }
  if (mode === '--start-reopen' || mode === '--check-reopened') {
    const reopen = mode === '--check-reopened';
    if (reopen) {
      assert(/^[1-9][0-9]*$/.test(option) && Number(option) <= 2147483647, 'Expected previous version');
      await call('get_document_text', { file }, /no open text buffer/i);
    }
    await call('open_file', { file, project });
    const page = await call('get_document_text', { file, maxChars: 8 });
    assert.equal(page.dirty, false);
    assert.equal(page.text, original.slice(0, 8));
    assert.equal(page.nextOffset, 8);
    if (!reopen) {
      console.log(page.version);
      return;
    }
    assert.notEqual(page.version, Number(option));
    await call('get_document_text', { file, offset: 8, version: Number(option) }, /version changed/i);
    const rest = await call('get_document_text', { file, offset: 8, version: page.version });
    assert.equal(page.text + rest.text, original);
    console.log('Reopened snapshot rejected the previous version and accepted a new one.');
    return;
  }
  const graph = await call('get_project_dependencies');
  const node = graph.projects.find(p => p.name === project);
  assert(node);
  assert.equal(graph.truncated, false);
  assert.equal(new Set(graph.projects.map(n => n.uniqueName)).size, graph.projects.length);
  const own = await call('get_project_dependencies', { file: join(root, file) });
  assert.deepEqual(own.owningProjects, [node.uniqueName]);
  assert.deepEqual(own.affectedProjects, []);
  assert.deepEqual(own.impact, [{ uniqueName: node.uniqueName, depth: 0, via: null }]);
  assert.equal(own.truncated, false);
  assert.equal(own.file.toLowerCase(), join(root, file).toLowerCase());
  const shared = await call('get_project_dependencies', { file: native ? 'SharedHeader.h' : 'Shared.cs' });
  assert.deepEqual(shared.owningProjects.map(n => basename(n)).sort(),
    native ? ['Native.vcxproj', 'Peer.vcxproj'] : ['Consumer.csproj', 'Probe.csproj']);
  assert.deepEqual(shared.affectedProjects.map(n => basename(n)), native ? [] : ['VisualBasic.vbproj']);
  assert.equal(shared.impact.filter(step => step.depth === 0 && step.via === null).length, 2);
  await call('get_project_dependencies', { project, file }, /either/i);
  await call('get_project_dependencies', { file: 'Directory.Build.props' }, /owner|project/i);
  await call('get_project_dependencies', { file: '../outside.cs' }, /owner|project/i);
  await call('get_project_dependencies', { file: '' }, /file/i);
  await call('get_project_dependencies', { file: 3 }, /string/i);
  if (!native) {
    const probe = graph.projects.find(p => p.name === 'Probe');
    assert(probe && node.dependencies.includes(probe.uniqueName));
    assert(probe.dependents.includes(node.uniqueName));
    const impact = await call('get_project_dependencies', { project: probe.uniqueName });
    assert.deepEqual(impact.affectedProjects.map(n => basename(n)).sort(), ['Consumer.csproj', 'VisualBasic.vbproj']);
    assert(!impact.affectedProjects.includes(probe.uniqueName));
    const byFile = await call('get_project_dependencies', { file: 'Example.cs' });
    assert.deepEqual(byFile.owningProjects, [probe.uniqueName]);
    assert.deepEqual(byFile.impact, impact.impact);
    assert.deepEqual(byFile.affectedProjects, impact.affectedProjects);
    assert(byFile.impact.slice(1).every(step => step.depth === 1 && step.via === probe.uniqueName));
  }
  await call('get_project_dependencies', { project: 'NO_SUCH_PROJECT' }, /no matching/i);
  await call('get_project_dependencies', { project: '' }, /project/i);
  await call('get_project_dependencies', { files: 'any' }, /array/i);
  await call('get_project_dependencies', { files: [] }, /files/i);
  await call('get_project_dependencies', { files: [file, './' + file] }, /duplicate/i);
  await call('get_project_dependencies', { files: [file, 'unowned.cs'] }, /owner/i);
  const group = await call('get_project_dependencies', { files: [file, native ? 'SharedHeader.h' : 'Shared.cs'] });
  assert.equal(group.files.length, 2);
  assert.deepEqual(group.owningProjects, shared.owningProjects);
  assert.deepEqual(group.affectedProjects, shared.affectedProjects);
  assert.equal(group.suggestedBuilds.length, native ? 2 : 3);
  assert.equal(group.dependencies.length, native ? 0 : 2);
  assert(group.suggestedBuilds.some(b => b.project === node.uniqueName));
  await call('get_project_dependencies', { files: [file, 3] }, /string/i);
  await call('get_document_text', { file: '../outside.cs' }, /project|document/i);
  await call('get_document_text', { file: 'x.config' }, /supported/i);
  await call('get_document_text', { file, project: 'OtherProject' }, /project/i);
  await call('get_document_text', { file, maxChars: 1 }, /maxChars/i);
  await call('get_document_text', { file, offset: -1 }, /offset/i);
  await call('get_document_text', { file, maxChars: '4' }, /integer/i);
  await call('open_file', { file, project });
  const text = await call('get_document_text');
  const window = await call('get_document_text', { file, line: 3, contextLines: 0 });
  assert.equal(window.source, 'editor');
  assert.equal(window.version, text.version);
  assert.equal(window.text, original.split('\r\n')[2] + '\r\n');
  assert.equal(text.text, original);
  assert.equal(text.dirty, false);
  assert.equal(text.totalChars, original.length);
  assert.equal(text.truncated, false);
  assert.equal(text.nextOffset, null);
  const page = await call('get_document_text', { file, project, maxChars: original.indexOf('\r') + 1 });
  assert.equal(page.text, original.slice(0, original.indexOf('\r')));
  assert.equal(page.nextOffset, page.text.length);
  assert.equal(page.truncated, true);
  assert(Number.isInteger(page.version) && page.version > 0);
  assert.equal(text.version, page.version);
  const rest = await call('get_document_text', { file, offset: page.nextOffset, version: page.version });
  assert.equal(page.text + rest.text, original);
  assert.equal(rest.version, page.version);
  await call('get_document_text', { file, offset: page.nextOffset, version: page.version + 1 }, /version changed/i);
  await call('get_document_text', { file, offset: page.nextOffset }, /requires.*version/i);
  await call('get_document_text', { file, offset: page.nextOffset + 1, version: page.version }, /CRLF/i);
  await call('get_document_text', { file, offset: original.length + 1, version: page.version }, /offset/i);
  assert.equal((await call('get_document_text', { file, offset: original.length, version: page.version })).text, '');
  // Two fresh editor buffers often both report native version 1. Switching tabs
  // must not allow a page to be appended from the wrong document.
  const first = await call('get_document_text', { maxChars: 8 });
  assert.equal(first.version, page.version);
  const otherFile = native ? 'Two.cpp' : 'Example.cs';
  await call('open_file', { file: otherFile });
  const continuation = { offset: first.nextOffset, version: first.version };
  await call('get_document_text', continuation, /version changed/i);
  await call('get_document_text', { ...continuation, file: otherFile }, /version changed/i);
  const otherPage = await call('get_document_text', { maxChars: 8 });
  assert.notEqual(otherPage.version, first.version);
  assert.equal(basename(otherPage.file).toLowerCase(), otherFile.toLowerCase());
  const continued = await call('get_document_text', { ...continuation, file });
  assert.equal(first.text + continued.text, original);
  await call('open_file', { file, project });
  if (!native) {
    await call('get_document_text', { file: 'Shared.cs' }, /more than one project/i);
    const split = original.indexOf('🧭') + 1;
    await call('get_document_text', { file, offset: split, version: page.version }, /surrogate/i);
    assert.equal((await call('get_document_text', { file, maxChars: split })).nextOffset, split - 1);
    if (option === '--missing-cpp') {
      await call('get_cpp_compile_context', { file: 'One.cpp' }, /C\+\+ workload/i);
      await call('get_cpp_includes', { file: 'One.cpp' }, /C\+\+ workload/i);
    }
  } else {
    const cpp = await call('get_cpp_compile_context', { file, project });
    assert.equal(cpp.scope, 'file');
    assert.equal(cpp.configuration, 'Debug');
    assert.equal(cpp.platform, 'x64');
    assert.equal(cpp.platformToolset, 'v145');
    assert.equal(cpp.truncated, false);
    assert(cpp.includePath.length > 0);
    const header = await call('get_cpp_compile_context', { file: 'Sample.h' });
    assert.equal(header.scope, 'project');
    assert(header.warnings.some(w => /header/i.test(w)));
    const prepared = readFileSync(join(root, 'Native.vcxproj'), 'utf8').includes(probeMacro);
    if (prepared) {
      assert(cpp.preprocessorDefinitions.includes(probeMacro));
      assert(cpp.preprocessorDefinitions.includes('DSH_MASKED=<redacted>'));
      assert(!JSON.stringify(cpp).includes('private_probe'));
      assert(cpp.additionalIncludeDirectories.some(d => resolve(d).toLowerCase() === join(root, 'ProbeInclude').toLowerCase()));
      assert.equal(cpp.languageStandard, 'stdcpp20');
      const other = await call('get_cpp_compile_context', { file: 'Two.cpp' });
      assert(!other.preprocessorDefinitions?.includes(probeMacro));
    }
    console.log('Per-file override fixture: ' + (prepared ? 'verified' : 'not requested'));
    await call('get_cpp_compile_context', { file: '../outside.cpp' }, /project|document/i);
    await call('get_cpp_compile_context', { file, project: 'Other' }, /project/i);
  }
  await call('get_cpp_compile_context', { file: 'Consumer.cs' }, /C\+\+/i);
  console.log('Project/document/compile-context VS checks passed (' + id + ' calls).');
}

const [, , mode, target, option] = process.argv;
if (['--check', '--check-lines', '--check-build', '--start-reopen', '--check-reopened'].includes(mode) && target) await check(target, mode, option);
else if (mode === '--prepare-native' && target) prepareNative(target);
else throw Error('Use --check, --check-build, --start-reopen, --check-reopened or --prepare-native. See usage above.');
