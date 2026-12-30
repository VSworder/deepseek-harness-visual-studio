// Windows integration test. Requires the installed DSH runtime, the C# bridge
// harness and the v0.2.2 Git tag. No model, user profile or real write tool.
import assert from 'node:assert/strict';
import { execFileSync, spawn, spawnSync } from 'node:child_process';
import { once } from 'node:events';
import { createInterface } from 'node:readline';
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { basename, join, dirname, resolve } from 'node:path';
import { pathToFileURL, fileURLToPath } from 'node:url';
import { createRequire } from 'node:module';

const repo = dirname(dirname(fileURLToPath(import.meta.url)));
const dsh = resolve(process.env.DSH_TEST_ROOT);
const harness = resolve(process.argv[2]);
const scenario = process.argv[3];
const gate = '@deepseek-harness-vs/dsh-plugin-vs-gate';
const dir = 'packages/dsh-plugin-vs-gate';
const current = join(repo, dir, 'lib', 'index.js');
const cases = ['current', 'standard', 'legacy', 'legacy-first', 'legacy-last', 'two-current', 'aliased-current'];
assert(cases.includes(scenario));
const artifacts = join(repo, 'artifacts');
// Windows keeps native modules loaded in the DSH process until exit.
// Clean up in the parent, which only ever removes its own scratch folder.
if (!process.argv[4]) {
  const scratch = mkdtempSync(join(artifacts, 'mixed-gate-'));
  try {
    const child = spawnSync(process.execPath, [fileURLToPath(import.meta.url), harness, scenario, scratch],
      {stdio:'inherit',windowsHide:true,timeout:45000});
    if (child.error) throw child.error;
    assert.equal(child.status,0,'DSH test child failed');
  } finally {
    rmSync(scratch, {recursive:true,force:true,maxRetries:5});
  }
  process.exit(0);
}
const temp = resolve(process.argv[4]);
assert.equal(dirname(temp),artifacts);
assert.match(basename(temp), /^mixed-gate-[a-zA-Z0-9]{6}$/);
const home = join(temp, 'home');
const profile = join(home, 'profiles', 'probe');
const installed = join(profile, 'node_modules', gate);
const overlay = join(temp, 'probe.patch.yml');
const old = file => execFileSync('git', ['show', 'v0.2.2:' + dir + '/' + file], {cwd:repo});
const url = file => pathToFileURL(file).href;
const entry = (id, name) => "    - id: " + id + "\n      name: '" + name.replaceAll("'", "''") + "'\n";
const write = (file, data) => {
  mkdirSync(dirname(file), {recursive:true});
  writeFileSync(file, data, {flag:'wx'});
};
const bundle = ['standard', 'legacy','legacy-first','two-current','aliased-current'].includes(scenario);
const version = scenario.endsWith('current') ? '0.3.0' : '0.2.2';
const profileText = JSON.stringify({name:'dsh-profile-probe',private:true,
  dependencies:bundle ? {[gate]:version} : {},dsh:{profile:{bundles:bundle ? [gate] : []}}});
const manifest = join(profile, 'package.json');
const fixture = join(temp, 'fixture.txt');
const conflict = scenario.startsWith('legacy');
const twoActive = ['legacy-first', 'legacy-last', 'aliased-current'].includes(scenario);
const upgrade = /^Incompatible VS gate\. Update or remove .*restart Visual Studio and DSH\.$/;
const host = spawn(harness, [temp, '--review-fixture'], {
  windowsHide:true, cwd:temp, stdio:['pipe','pipe','pipe']
});
const closed = once(host, 'close');
let diagnostics = '';
host.stderr.setEncoding('utf8').on('data', s => diagnostics+=s);
const lines = createInterface({input:host.stdout})[Symbol.asyncIterator]();
const previousCwd = process.cwd();
let app;
try {
  write(manifest, profileText);
  if (bundle) for (const f of ['package.json', 'cordis.patch.yml', 'lib/index.js']) {
    write(join(installed, f), scenario.endsWith('current') ? readFileSync(join(repo,dir,f)) : old(f));
  }
  write(join(profile, 'cordis.patch.yml'), '- insert:\n' +
    entry('system-prompt','@deepseek-ai/dsh-system-prompt') + entry('tools','@deepseek-ai/dsh-tools') +
    entry('approval','@deepseek-ai/dsh-user-approval'));
  let patch = '- insert:\n';
  if (scenario !== 'legacy') patch += entry(['legacy-first','aliased-current'].includes(scenario) ? 'another-gate' : 'vs-gate',url(current));
  if (scenario === 'legacy-last') {
    const copy = join(temp, 'legacy.mjs');
    write(copy, old('lib/index.js'));
    patch += entry('legacy',url(copy));
  }
  if (scenario !== 'legacy') write(overlay,patch);

  const port = (await lines.next()).value?.match(/^PORT (\d+)$/)?.[1];
  const token = (await lines.next()).value?.match(/^TOKEN (.+)$/)?.[1];
  assert(port && token, 'Bridge failed to start');
  if (scenario === 'current') {
    // An incompatible request must not bypass authentication or claim a
    // different workspace. An explicit denial is understood even by 0.2.2.
    const permission = (headers, cwd = temp, auth = token) => fetch('http://127.0.0.1:' + port + '/permission', {
      method:'POST', signal:AbortSignal.timeout(5000),
      headers:{'content-type':'application/json', 'x-dsh-vs-authorization':auth, ...headers},
      body:JSON.stringify({cwd, filePath:fixture, callId:'gate-probe', newContents:'probe'})
    });
    assert.equal((await permission({}, temp, 'wrong')).status, 401);
    assert.deepEqual(await (await permission({}, join(repo, 'src'))).json(), {ask:true});
    const post = body => fetch('http://127.0.0.1:' + port + '/permission', {
      method:'POST', signal:AbortSignal.timeout(5000), body,
      headers:{'content-type':'application/json', 'x-dsh-vs-authorization':token, 'x-dsh-vs-review':'continue-v1'}
    });
    const fields = {filePath:fixture, currentContents:'cwd', newContents:'probe', toolName:'write', callId:'gate-probe', cwd:temp};
    for (const invalid of [
      {...fields, cwd:null}, {...fields, newContents:42}, {...fields, filePath:[]},
      {...fields, callId:false}, {...fields, cwd:undefined, nested:{cwd:temp}}
    ]) assert.equal((await post(JSON.stringify(invalid))).status, 400);
    const body = JSON.stringify(fields);
    for (const bad of [body + 'x', body.slice(0,-1), body.slice(0,-1) + ',"cwd":"other"}']) {
      assert.equal((await post(bad)).status, 400);
    }
    for (const currentContents of ['cwd', 'callId', 'newContents', 'a\\b\n"quoted"']) {
      assert.deepEqual(await (await post(JSON.stringify({...fields, currentContents}))).json(), {accept:true});
    }
    for (const headers of [{}, {'x-dsh-vs-review':'unknown'}]) {
      const reply = await permission(headers);
      assert.equal(reply.status, 200);
      const verdict = await reply.json();
      assert.equal(verdict.accept, false);
      assert.match(verdict.reason, upgrade);
    }
  }
  process.chdir(temp);
  Object.assign(process.env,{DSH_HOME:home,LOCALAPPDATA:temp,DSH_TELEMETRY_DISABLED:'1',
    DSH_VS_BRIDGE_PORT:port,DSH_VS_BRIDGE_TOKEN:token});
  const require = createRequire(join(dsh,'package.json'));
  const {loadLayeredEnv} = await import(url(require.resolve('@deepseek-ai/dsh-app-boot')));
  const {runProfile} = await import(url(join(dsh,'lib','profile-boot.js')));
  app = await runProfile({profile:'probe',patchFiles:scenario === 'legacy'? [] : [overlay],
    args:[],environment:loadLayeredEnv('dsh')});
  const {ctx} = app;
  const active = [...ctx.registry.values()].filter(r => r.name === 'vs-gate' && [...r.fibers].some(f => f.state === 2));
  assert.equal(active.length, twoActive ? 2 : 1);
  assert.equal(active.filter(r => !r.callback[Symbol.for('dsh-plugin-vs-gate.continue-v1')]).length, conflict ? 1 : 0);
  // Wait for the real MCP client, including its initial tools/list request.
  for (let i = 0; i < 200 && !ctx.tools.get('mcp__vs__get_environment'); ++i) {
    await new Promise(resolve => setTimeout(resolve, 40));
  }
  assert(ctx.tools.get('mcp__vs__get_environment'), 'VS MCP tool did not load');
  const clients = () => [...ctx.registry.values()].filter(r => r.name === 'mcp-client')
    .flatMap(r => [...r.fibers]).filter(f => f.config?.serverName === 'vs');
  let dispatched = 0;
  ctx.tools.register({
    name:'write', description:'Inert dispatch probe',
    parameters:{type:'object', properties:{file_path:{type:'string'}, content:{type:'string'}}},
    output:{schema:{type:'string'}, render:(_args, text) => [{type:'text',text}]},
    execute() { dispatched++; return 'probe only'; }
  });
  let allow = false;
  let ask = false;
  let downstream = 0;
  ctx.on('tools/pre-execute', async () => {
    downstream++;
    if (ask) return {kind:'ask', reason:'fixture approval'};
    return allow ? {kind:'allow'} : {kind:'deny',reason:'fixture policy says no'};
  });
  const call = (name, args, agent) => ctx.tools.execute({
    name, arguments:args, agent, callId:'gate-probe', signal:AbortSignal.timeout(10000)
  });
  const proposal = {file_path:fixture,content:'probe'};
  const denied = await call('write', proposal);
  assert.equal(denied.isError, true);
  if (conflict) assert.match(denied.error.message, upgrade);
  else assert.equal(denied.error.message, 'fixture policy says no');
  assert.equal(downstream, conflict ? 0 : 1);
  assert.equal(dispatched, 0);
  const view = await call('str_replace_editor', {command:'view', path:fixture});
  assert.equal(view.error.message, 'fixture policy says no');
  assert.equal(downstream, conflict ? 1 : 2);
  allow = true;
  const permitted = await call('write', proposal);
  if (conflict) assert.match(permitted.error.message, upgrade);
  else assert(!permitted.isError, permitted.error?.message);
  assert.equal(downstream, conflict ? 1 : 3);
  assert.equal(dispatched, conflict ? 0 : 1);
  if (!conflict) {
    // Exercise the installed approval service. Only the session log and the
    // user's two responses are in memory. The real write tool is absent.
    const {Session} = await import(url(require.resolve('@deepseek-ai/dsh-session')));
    const session = Session.create('probe');
    session.append('turn/start', {turn:1});
    const responses = ['allowed-once', 'rejected'];
    const agent = {session};
    ctx.on('approval/request', async () => responses.shift());
    ask = true;
    const approved = await call('write', proposal, agent);
    assert(!approved.isError, approved.error?.message);
    const rejected = await call('write', proposal, agent);
    session.append('turn/end', {turn:1, reason:{kind:'completed'}});
    const events = session.snapshotEvents();
    assert.equal(rejected.error.message, 'the user rejected tool "write"');
    assert.equal(dispatched, 2);
    assert.equal(responses.length, 0);
    assert.deepEqual(events.slice(1,-1).map(e => e.type), [
      'approval/asked', 'approval/decided', 'approval/asked', 'approval/decided'
    ]);
    assert.equal(events[1].data.id, events[2].data.id);
    assert.equal(events[3].data.id, events[4].data.id);
    assert.notEqual(events[1].data.id, events[3].data.id);
    assert.equal(events[2].data.outcome, 'allowed-once');
    assert.equal(events[4].data.outcome, 'rejected');
  }
  if (conflict && twoActive) {
    const here = process.cwd();
    try {
      process.chdir(join(repo,'src'));
      assert.match((await call('write', proposal)).error.message, upgrade);
      delete process.env.DSH_VS_BRIDGE_PORT;
      delete process.env.DSH_VS_BRIDGE_TOKEN;
      assert.match((await call('write', proposal)).error.message, upgrade);
    } finally {
      process.chdir(here);
      Object.assign(process.env, {DSH_VS_BRIDGE_PORT:port, DSH_VS_BRIDGE_TOKEN:token});
    }
  }
  if (scenario !== 'legacy') {
    // A listener ahead of the normal waterfall can return early. The
    // independent deny-only guard still has to block the mixed pair.
    ctx.on('tools/pre-execute', async () => ({kind:'allow'}), {prepend:true});
    assert.match((await call('write', proposal)).error.message, conflict ? upgrade : /review was skipped/);
    assert.equal(dispatched, conflict ? 0 : 2);
  }
  assert.deepEqual(clients().map(f => f.state), [2], 'Expected a single active VS client and no duplicates');
  host.stdin.end('\n');
  await closed;
  const reviews = (diagnostics.match(/\[fixture\] diff True/g) || []).length;
  assert.equal(reviews, conflict ? 0 : scenario === 'current' ? 8 : 4);
  assert(!diagnostics.includes('[fixture] diff False'));
  assert.equal(readFileSync(manifest,'utf8'),profileText);
  assert(!existsSync(fixture),'The dispatch probe must never touch disk.');
  console.log(JSON.stringify({scenario,active:active.length,downstream,reviews,dispatched}));
} finally {
  try { if (app) await app.ctx.fiber.dispose(); } finally {
    if (!host.stdin.writableEnded) host.stdin.end('\n');
    await closed;
    process.chdir(previousCwd);
  }
}
