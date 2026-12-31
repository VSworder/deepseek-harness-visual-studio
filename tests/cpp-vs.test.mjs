// A tiny native solution with distinct overloads, another owner and non-code matches.
import assert from 'node:assert/strict';
import { mkdirSync, readdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join, basename, resolve } from 'node:path';

function create(root) {
  mkdirSync(root, { recursive: true });
  assert.equal(readdirSync(root).length, 0, 'Choose an empty directory');
  const write = (file, text) => writeFileSync(join(root, file), text.replace(/\r?\n/g, '\r\n'), {flag: 'wx'});
  write('Directory.Build.props', '<Project />\n');
  write('Sample.h', `#pragma once
namespace Sample {
struct Counter {
    int Add(int value) const { return value + 1; }
    double Add(double value) const { return value + 0.5; }
};
struct Other { int Add(int value) const { return value; } };
}
#include "SharedHeader.h"
`);
  write('One.cpp', `#include "Sample.h"
int Read() {
    Sample::Counter item;
    // item.Add(7);
    const char* hint = "item.Add(4)";
    return item.Add(3);
}
double ReadFraction() { return Sample::Counter().Add(0.5); }
int OtherRead() { return Sample::Other().Add(4); }
`);
  write('Two.cpp', `#include "Sample.h"
int Again() { return Sample::Counter().Add(7); }
#if 0
int Disabled() { return Sample::Counter().Add(8); }
#endif
`);
  const guid = '{E596956C-7809-44F9-80AE-6DB808BE5DC6}';
  const peer = '{60A93C38-C611-433D-A433-542B8D3ED979}';
  write('SharedHeader.h', '#pragma once\nstruct DshShared {};\n');
  const vcProject = (id, items) => `<Project DefaultTargets="Build" xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
  <ItemGroup Label="ProjectConfigurations">
    <ProjectConfiguration Include="Debug|x64"><Configuration>Debug</Configuration><Platform>x64</Platform></ProjectConfiguration>
  </ItemGroup>
  <PropertyGroup Label="Globals"><ProjectGuid>${id}</ProjectGuid><Keyword>Win32Proj</Keyword><WindowsTargetPlatformVersion>10.0</WindowsTargetPlatformVersion></PropertyGroup>
  <Import Project="$(VCTargetsPath)\\Microsoft.Cpp.Default.props" />
  <PropertyGroup Label="Configuration"><ConfigurationType>StaticLibrary</ConfigurationType><PlatformToolset>v145</PlatformToolset></PropertyGroup>
  <Import Project="$(VCTargetsPath)\\Microsoft.Cpp.props" />
  <ItemGroup><ClInclude Include="SharedHeader.h" />${items}</ItemGroup>
  <Import Project="$(VCTargetsPath)\\Microsoft.Cpp.targets" />
</Project>
`;
  write('Native.vcxproj', vcProject(guid,
    '<ClInclude Include="Sample.h" /><ClCompile Include="One.cpp" /><ClCompile Include="Two.cpp" />'));
  write('Peer.vcxproj', vcProject(peer, ''));
  write('Native.sln', `Microsoft Visual Studio Solution File, Format Version 12.00
# Visual Studio Version 18
Project("{8BC9CEB8-8B4A-11D0-8D11-00A0C91BC942}") = "Native", "Native.vcxproj", "${guid}"
EndProject
Project("{8BC9CEB8-8B4A-11D0-8D11-00A0C91BC942}") = "Peer", "Peer.vcxproj", "${peer}"
EndProject
Global
\tGlobalSection(SolutionConfigurationPlatforms) = preSolution
\t\tDebug|x64 = Debug|x64
\tEndGlobalSection
\tGlobalSection(ProjectConfigurationPlatforms) = postSolution
\t\t${guid}.Debug|x64.ActiveCfg = Debug|x64
\t\t${guid}.Debug|x64.Build.0 = Debug|x64
\t\t${peer}.Debug|x64.ActiveCfg = Debug|x64
\tEndGlobalSection
EndGlobal
`);
}

async function check(lockFile, navigate) {
  const lock = JSON.parse(readFileSync(lockFile, 'utf8'));
  assert(Number.isInteger(lock.port) && lock.port > 0 && lock.port < 65536 && lock.authToken);
  assert.equal(lock.workspaceFolders.length, 1);
  const root = lock.workspaceFolders[0];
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
      assert(rpc.result.isError, 'Expected tool error from ' + name);
      assert.match(text, error);
      return;
    }
    assert(!rpc.result.isError, name + ' failed: ' + text);
    return JSON.parse(text);
  }
  const env = await call('get_environment');
  assert.equal(env.pid, lock.pid);
  assert.equal(resolve(env.solution).toLowerCase(), join(root, 'Native.sln').toLowerCase());
  assert.match(readFileSync(join(root, 'Sample.h'), 'utf8'), /struct Counter/);
  const report = await call('find_symbols', { name: 'Add', project: 'Native', language: 'cpp' });
  assert.equal(report.truncated, false);
  assert.deepEqual(report.symbols.map(s => [basename(s.file).toLowerCase(), s.line, s.column]), [
    ['sample.h', 4, 9], ['sample.h', 5, 12], ['sample.h', 7, 20]
  ]);
  assert(report.symbols.every(s => s.language === 'C++' && s.project === 'Native'));
  assert.equal((await call('find_symbols', { name: 'add', language: 'cpp' })).symbols.length, 0);
  await call('find_symbols', { name: 'Add', language: 'other' }, /language/i);
  const file = 'Sample.h';
  const names = rows => rows.map(r => basename(r.file).toLowerCase()).sort();
  const shared = 'SharedHeader.h';
  const direct = await call('get_cpp_includes', { file: 'One.cpp' });
  assert.equal(direct.configuration, 'Debug');
  assert.equal(direct.platform, 'x64');
  assert.equal(direct.truncated, false);
  assert.deepEqual(names(direct.includes), ['sample.h'], JSON.stringify(direct));
  assert.equal(direct.includes[0].line, 1);
  assert.equal(direct.includes[0].resolution, 'project');
  assert.deepEqual(direct.includedBy, []);
  const sample = await call('get_cpp_includes', { file });
  assert.deepEqual(names(sample.includes), ['sharedheader.h']);
  assert.deepEqual(names(sample.includedBy), ['one.cpp', 'two.cpp']);
  assert.deepEqual(sample.includedBy.map(r => r.line), [1, 1]);
  await call('get_cpp_includes', { file: shared }, /more than one project/i);
  const indirect = await call('get_cpp_includes', { file: shared, project: 'Native.vcxproj' });
  assert.equal(indirect.project, 'Native');
  assert.equal(indirect.truncated, false);
  assert.deepEqual(names(indirect.includedBy), ['sample.h']);
  assert.deepEqual(names(indirect.affectedFiles), ['one.cpp', 'sample.h', 'two.cpp']);
  assert.deepEqual(indirect.affectedFiles.map(r => r.depth), [1, 2, 2]);
  assert.equal(basename(indirect.affectedFiles[1].via).toLowerCase(), 'sample.h');
  const peer = await call('get_cpp_includes', { file: shared, project: 'Peer' });
  assert.equal(peer.project, 'Peer');
  assert.deepEqual(peer.affectedFiles, [], JSON.stringify(peer));
  await call('get_cpp_includes', { file: 'One.cpp', project: 'Peer' }, /project/i);
  await call('get_cpp_includes', { file: '../outside.cpp' }, /project|document/i);
  await call('get_cpp_includes', { file: 'Native.sln' }, /C\+\+ file/i);
  const outline = await call('get_document_symbols', { file });
  assert.deepEqual(outline.symbols.map(s => s.name), ['Sample', 'Counter', 'Add', 'Add', 'Other', 'Add']);
  assert.equal(outline.symbols[2].container, 'Sample::Counter');
  await call('get_document_symbols', { file, language: 'cpp' }, /language/i);
  await call('get_document_symbols', { file: '../outside.cpp' }, /project|document/i);
  const location = row => ({ file: row.file, line: row.line, column: row.column });
  async function references(at, signature, expected) {
    const result = await call('find_references', location(at));
    assert.match(result.symbol.signature, signature);
    assert.equal(result.truncated, false);
    assert.deepEqual(result.references.map(r => [basename(r.file).toLowerCase(), r.line, r.column]), expected);
    return result.references;
  }
  const [integer, double, other] = report.symbols;
  const ints = [['one.cpp', 6, 17], ['two.cpp', 2, 40]];
  const sig = /Counter::Add\(int/;
  const [first] = await references(integer, sig, ints);
  await references(double, /Counter::Add\(double/, [['one.cpp', 8, 50]]);
  await references(other, /Other::Add\(int/, [['one.cpp', 9, 42]]);
  const unused = await call('find_references', { file: 'One.cpp', line: 2, column: 5 });
  assert.deepEqual(unused.references, []);
  assert(unused.warnings.some(w => /reference index/i.test(w)));
  await references(first, sig, ints);
  await call('find_references', { file: 'One.cpp', line: 4, column: 13 }, /confirmed|identifier/i);
  await call('find_references', { file, line: 50, column: 1 }, /line/i);
  if (navigate) {
    await call('open_file', { file });
    const opened = await call('get_open_files');
    assert.equal(basename(opened.activeFile).toLowerCase(), 'sample.h');
    await call('navigate_to', { file, line: 4, column: 256 }, /column/i);
    await call('navigate_to', location(first));
    const caret = await call('get_current_selection');
    assert.equal(basename(caret.file).toLowerCase(), 'one.cpp');
    assert.deepEqual([caret.line, caret.column], [6, 17]);
  }
  console.log('Visual C++ semantic checks passed (' + id + ' calls).');
}

const [, , mode, path, option] = process.argv;
if (mode === '--create' && path) create(resolve(path));
else if (mode === '--check' && path) await check(path, option === '--navigate');
else throw Error('Use --create <empty directory> or --check <bridge lock> [--navigate].');
