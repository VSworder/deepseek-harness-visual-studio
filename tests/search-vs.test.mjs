// Exercise the real workspace via the authenticated /mcp/v2 endpoint. No model needed.
// Use --create <empty directory>, open Probe.sln in VS, then --check <lock file>.
import assert from 'node:assert/strict';
import { mkdirSync, readdirSync, readFileSync, writeFileSync } from 'node:fs';
import { basename, join, resolve } from 'node:path';

const projects = [
  ['Probe', 'cs', '{CE0E739E-9084-48D4-9257-69C26E29EF24}', ['Example.cs', 'More.cs', 'Shared.cs']],
  ['Consumer', 'cs', '{38E49841-E747-4DB3-B90A-FAC90C3A43E7}', ['Consumer.cs', 'Shared.cs']],
  ['VisualBasic', 'vb', '{77B44869-88CC-4EAB-A862-A56BF7475A38}', ['Consumer.vb']],
];

function create(folder, failVB) {
  mkdirSync(folder, { recursive: true });
  assert.equal(readdirSync(folder).length, 0, 'Choose an empty test directory');
  function write(file, content) {
    writeFileSync(join(folder, file), content.replace(/\r?\n/g, '\r\n'), { flag: 'wx' });
  }
  write('Directory.Build.props', '<Project />\n');
  write('Example.cs', `namespace Sample {
    public partial class Counter {
        public int Add(int value) => value + 1;
        public string Add(string text) => text + "Add(5)";
        public int Read() => Add(4);
    }
}
`);
  write('More.cs', `namespace Sample {
    public partial class Counter {
        public string Label() => Add("value");
    }
    public class Other {
        public int Add(int value) => value;
        public int Test() => Add(8);
    }
}
`);
  write('Shared.cs', 'internal class SharedMarker { public int OnlyHere() => 2; }\n');
  write('Consumer.cs', `public class Consumer {
    // return new Sample.Counter().Add(2);
    public int Test() => /* 🧭 */ new Sample.Counter().Add(2);
}
`);
  write('Consumer.vb', `Public Class Reader
    Public Function Twice() As Integer
        Dim c As New Sample.Counter()
        Return c.add(3)
    End Function
    Public Function Run() As Integer
        Return TWICE()
    End Function
End Class
`);

  let sln = 'Microsoft Visual Studio Solution File, Format Version 12.00\n# Visual Studio Version 17\n';
  let configs = '';
  for (const [name, lang, id, files] of projects) {
    const vb = lang === 'vb';
    const type = vb ? '{F184B08F-C81C-45F6-A57F-5ABD9991F28F}' : '{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}';
    const file = name + '.' + lang + 'proj';
    sln += `Project("${type}") = "${name}", "${file}", "${id}"\nEndProject\n`;
    for (const key of ['ActiveCfg', 'Build.0']) {
      configs += `\t\t${id}.Debug|Any CPU.${key} = Debug|Any CPU\n`;
    }
    write(file, `<Project ToolsVersion="15.0" DefaultTargets="Build" xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
  <PropertyGroup>
    <ProjectGuid>${id}</ProjectGuid>
    <AssemblyName>${name}</AssemblyName>
    <RootNamespace>${name}</RootNamespace>
    <OutputType>Library</OutputType>
    <TargetFrameworkVersion>v4.8</TargetFrameworkVersion>
    <OutputPath>bin\\${name}\\</OutputPath>
    <BaseIntermediateOutputPath>obj\\${name}\\</BaseIntermediateOutputPath>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include="System" />
    ${files.map(path => `<Compile Include="${path}" />`).join('\n    ')}
    ${name === 'Probe' ? '' : `<ProjectReference Include="Probe.csproj"><Project>${projects[0][2]}</Project><Name>Probe</Name></ProjectReference>`}
  </ItemGroup>
  <Import Project="$(MSBuildToolsPath)\\Microsoft.${vb ? 'VisualBasic' : 'CSharp'}.targets" />${name === 'Consumer' && failVB ? `
  <Target Name="DshProbeWarning" BeforeTargets="CoreCompile" Condition="'$(DesignTimeBuild)' != 'true'">
    <Warning Code="DSH6001" Text="Only the Consumer build should report this warning." />
  </Target>` : ''}${vb && failVB ? `
  <Target Name="DshProbeUnrelatedFailure" BeforeTargets="CoreCompile" Condition="'$(DesignTimeBuild)' != 'true'">
    <Error Code="DSH5001" Text="Intentional failure in an unrelated project." />
  </Target>` : ''}
</Project>
`);
  }
  write('Probe.sln', sln + `Global
\tGlobalSection(SolutionConfigurationPlatforms) = preSolution
\t\tDebug|Any CPU = Debug|Any CPU
\tEndGlobalSection
\tGlobalSection(ProjectConfigurationPlatforms) = postSolution
${configs}\tEndGlobalSection
EndGlobal
`);
}

async function check(lockPath, navigate) {
  const lock = JSON.parse(readFileSync(lockPath, 'utf8'));
  assert(Number.isInteger(lock.port) && lock.port > 0 && lock.port <= 65535);
  const root = lock.workspaceFolders[0];
  const solution = join(root, 'Probe.sln');
  let id = 0;
  async function call(name, args = {}, expectedError) {
    // The MCP tool name and the argument for find_symbols are both called "name".
    const params = id % 2 ? { arguments: args, name } : { name, arguments: args };
    const body = { jsonrpc: '2.0', id: ++id, method: 'tools/call', params };
    const response = await fetch(`http://127.0.0.1:${lock.port}/mcp/v2`, {
      method: 'POST', redirect: 'error', signal: AbortSignal.timeout(40000),
      headers: { 'Content-Type': 'application/json', 'x-dsh-vs-authorization': lock.authToken,
        'x-dsh-vs-cwd': encodeURIComponent(lock.workspaceFolders[0]) },
      body: JSON.stringify(body)
    });
    assert.equal(response.status, 200);
    const { result, error } = await response.json();
    assert(!error, error?.message);
    const value = result.content[0].text;
    if (expectedError) {
      assert.equal(result.isError, true, name);
      assert.match(value, expectedError);
      return;
    }
    assert(!result.isError, name + ': ' + value);
    const data = JSON.parse(value);
    assert.equal(data.solution, solution);
    if (!['open_file', 'navigate_to'].includes(name)) assert.equal(data.truncated, false);
    return data;
  }
  const symbols = async (name, project) => (await call('find_symbols', { name, project })).symbols;
  const refs = async ({ file, line, column, project }) =>
    (await call('find_references', { file, line, column, project })).references;
  const locations = hits => hits.map(row => basename(row.file) + ':' + row.line).sort();

  const info = await call('get_solution_info');
  assert.deepEqual(info.projects.map(p => p.name).sort(), projects.map(p => p[0]).sort(), 'Load all three projects');
  const overloads = await symbols('Add');
  assert.deepEqual(locations(overloads), ['Example.cs:3', 'Example.cs:4', 'More.cs:6']);
  assert.equal(new Set(overloads.map(h => h.signature)).size, 3);
  assert.deepEqual(locations(await symbols('Counter')), ['Example.cs:2', 'More.cs:2']);
  assert.deepEqual(await symbols('counter'), []);
  assert.deepEqual(await symbols('Add', 'Consumer'), []);
  const integer = overloads.find(h => h.line === 3);
  const callers = await refs(integer);
  assert.deepEqual(locations(callers), ['Consumer.cs:3', 'Consumer.vb:4', 'Example.cs:5']);
  assert.deepEqual(locations(await refs(callers.find(h => h.project === 'Consumer'))), locations(callers));
  assert.deepEqual(locations(await refs(overloads.find(h => h.line === 4))), ['More.cs:3']);
  assert.deepEqual(locations(await refs(overloads.find(h => h.line === 6))), ['More.cs:7']);
  const [vb] = await symbols('twice', 'VisualBasic');
  assert.deepEqual(locations(await refs(vb)), ['Consumer.vb:7']);
  const shared = await symbols('OnlyHere');
  assert.equal(shared.length, 2);
  const { line, column } = shared[0];
  await call('find_references', { file: 'Shared.cs', line, column }, /multiple|ambiguous/i);
  assert.deepEqual(await refs(shared[0]), []);
  await call('find_references', { file: 'Missing.cs', line: 1, column: 1 }, /document/i);
  await call('find_references', { file: 'Example.cs', line: 999, column: 1 }, /line/i);
  await call('find_references', { file: 'Example.cs', line: 2, column: 2 }, /symbol/i);
  await call('find_references', { file: 'Example.cs', line: '3', column: 20 }, /integer/i);
  await call('find_symbols', { name: null }, /string/i);
  await call('find_symbols', { name: { name: 'Add' } }, /string/i);
  const outline = async (file, project) => (await call('get_document_symbols', { file, project })).symbols;
  const members = await outline('Example.cs');
  assert.deepEqual(members.map(row => row.name), ['Counter', 'Add', 'Add', 'Read']);
  assert.equal(members[1].column, integer.column);
  assert.deepEqual((await outline('Consumer.vb')).map(row => row.name), ['Reader', 'Twice', 'Run']);
  assert.deepEqual((await outline('Shared.cs', 'Probe')).map(row => row.name), ['SharedMarker', 'OnlyHere']);
  await call('get_document_symbols', { file: 'Shared.cs' }, /multiple|ambiguous/i);
  await call('get_document_symbols', { file: 'Probe.sln' }, /document/i);
  if (navigate) {
    const opened = await call('open_file', { file: 'Consumer.vb' });
    assert.equal(basename(opened.file), 'Consumer.vb');
    await call('open_file', { file: 'Probe.sln' }, /document/i);
    await call('open_file', { file: 'Shared.cs' }, /multiple|ambiguous/i);
    await call('navigate_to', { file: 'Consumer.cs', line: 999, column: 1 }, /line/i);
    await call('navigate_to', { file: 'Example.cs', line: 3, column: 2000 }, /column/i);
    const use = callers.find(row => row.project === 'Consumer');
    const at = await call('navigate_to', { file: use.file, line: use.line, column: use.column });
    assert.equal(at.file, use.file);
    assert.equal(at.line, use.line);
    assert.equal(at.column, use.column);
    console.log('Navigation reached Consumer.cs at ' + at.line + ',' + at.column);
  }
  console.log(`PASS: ${id} MCP calls on the live C# and VB solution`);
}

const [, , mode, path] = process.argv;
if (mode === '--create' && path) create(resolve(path), process.argv[4] === '--fail-vb');
else if (mode === '--check' && path) await check(resolve(path), process.argv[4] === '--navigate');
else throw new Error('Use --create <empty directory> or --check <bridge lock path> [--navigate]');
