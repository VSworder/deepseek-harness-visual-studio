// Windows integration test. Requires the installed DSH runtime, the C# bridge
// harness and the v0.2.2 and v0.3.0 tags. No model, user profile or real write tool.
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
const runtime = JSON.parse(readFileSync(join(dsh,'package.json'),'utf8')).version;
// The released 0.3 gate uses ctx.root without declaring the service.
// DSH 0.4 rejects this entry before it can mount anything.
const incompatibleRoot = scenario === 'legacy-030' && runtime === '0.4.0-rc.2';
const gate = '@deepseek-harness-vs/dsh-plugin-vs-gate';
const dir = 'packages/dsh-plugin-vs-gate';
const current = join(repo, dir, 'lib', 'index.js');
const cases = ['current', 'standard', 'upgrade-030', 'legacy-030', 'legacy', 'legacy-first', 'legacy-last', 'two-current', 'aliased-current'];
assert(cases.includes(scenario));
const artifacts = join(repo, 'artifacts');
// Windows keeps native modules loaded in the DSH process until exit.
// Clean up in the parent, which only ever removes its own scratch folder.
if (!process.argv[4]) {
  const scratch = mkdtempSync(join(artifacts, 'mixed-gate-'));
  try {
    const child = spawnSync(process.execPath, [fileURLToPath(import.meta.url), harness, scenario, scratch],
      {stdio:incompatibleRoot ? ['ignore','inherit','pipe'] : 'inherit',windowsHide:true,timeout:45000});
    if (child.error) throw child.error;
    if (incompatibleRoot) {
      if (child.status !== 0) process.stderr.write(child.stderr);
      assert.match(child.stderr.toString(), /vs-gate .*cannot get property "root" without inject/);
    }
    assert.equal(child.status,0,'DSH test child failed');
  } finally {
    rmSync(scratch, {recursive:true,force:true,maxRetries:5});
  }
  process.exit(0);
}
const temp = resolve(process.argv[4]);
const require = createRequire(join(dsh,'package.json'));
function installedPackage(name) {
  try { require.resolve(name); return true; }
  catch (error) { if (error.code === 'MODULE_NOT_FOUND') return false; throw error; }
}
const sessionData = installedPackage('@deepseek-ai/dsh-session-data-persisted');
const patchProbe = scenario === 'current' && sessionData && installedPackage('@deepseek-ai/dsh-fs-patch');
// Optional stock, version-matched module source for installations with a
// customized approval service. Keep imports relative to the installed copy.
// Only this test process sees the source override, never the user's profile.
const stock = process.env.DSH_TEST_STOCK_ROOT && resolve(process.env.DSH_TEST_STOCK_ROOT);
const loaded = new Set();
if (stock) {
  const {registerHooks} = await import('node:module');
  const modules = new Map();
  for (const name of ['dsh-tools','dsh-user-approval']) {
    const pkg = JSON.parse(readFileSync(join(stock,name,'package.json'),'utf8'));
    assert.equal(pkg.name, '@deepseek-ai/' + name);
    assert.equal(pkg.version, runtime);
    const dir = dirname(require.resolve(pkg.name));
    modules.set(pathToFileURL(dir).href + '/', name);
  }
  registerHooks({
    load(specifier, context, nextLoad) {
      for (const [prefix, name] of modules) {
        if (!specifier.startsWith(prefix)) continue;
        const file = specifier.slice(prefix.length);
        assert.match(file, /^[a-zA-Z0-9_-]+\.js$/);
        const source = readFileSync(join(stock,name,'lib',file),'utf8');
        if (file === 'index.js') loaded.add(name);
        return {format:'module', source, shortCircuit:true};
      }
      return nextLoad(specifier, context);
    }
  });
}
assert.equal(dirname(temp),artifacts);
assert.match(basename(temp), /^mixed-gate-[a-zA-Z0-9]{6}$/);
const home = join(temp, 'home');
const profile = join(home, 'profiles', 'probe');
const installed = join(profile, 'node_modules', gate);
const overlay = join(temp, 'probe.patch.yml');
const previous = scenario.endsWith('-030') ? '0.3.0' : '0.2.2';
const old = file => execFileSync('git', ['show', 'v' + previous + ':' + dir + '/' + file], {cwd:repo});
const url = file => pathToFileURL(file).href;
const entry = (id, name) => "    - id: " + id + "\n      name: '" + name.replaceAll("'", "''") + "'\n";
const write = (file, data) => {
  mkdirSync(dirname(file), {recursive:true});
  writeFileSync(file, data, {flag:'wx'});
};
const bundle = ['standard', 'upgrade-030', 'legacy-030', 'legacy','legacy-first','two-current','aliased-current'].includes(scenario);
const version = scenario.endsWith('current') ? '0.6.0' : previous;
const profileText = JSON.stringify({name:'dsh-profile-probe',private:true,
  dependencies:bundle ? {[gate]:version} : {},dsh:{profile:{bundles:bundle ? [gate] : []}}});
const manifest = join(profile, 'package.json');
const fixture = join(temp, 'fixture.txt');
const legacyOnly = scenario === 'legacy' || scenario === 'legacy-030';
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
  // This temporary profile exercises both answers regardless of the host's
  // default policy. The generated extension patch never sets an approval policy.
  write(join(profile, 'cordis.patch.yml'), '- insert:\n' +
    (sessionData ? entry('session-data','@deepseek-ai/dsh-session-data-persisted') +
      entry('session-projection','@deepseek-ai/dsh-session-projection') : '') +
    (patchProbe ? entry('filesystem','@deepseek-ai/dsh-fs-local') +
      entry('working-directory','@deepseek-ai/dsh-working-directory') : '') +
    entry('system-prompt','@deepseek-ai/dsh-system-prompt') + entry('tools','@deepseek-ai/dsh-tools') +
    (installedPackage('@deepseek-ai/dsh-tool-registry-native')
      ? entry('tool-registry-native','@deepseek-ai/dsh-tool-registry-native') : '') +
    entry('approval','@deepseek-ai/dsh-user-approval') + '      config:\n        policy: ask\n');
  let patch = '- insert:\n';
  if (!legacyOnly) patch += entry(['legacy-first','aliased-current'].includes(scenario) ? 'another-gate' : 'vs-gate',url(current));
  if (scenario === 'legacy-last') {
    const copy = join(temp, 'legacy.mjs');
    write(copy, old('lib/index.js'));
    patch += entry('legacy',url(copy));
  }
  if (!legacyOnly) write(overlay,patch);

  const port = (await lines.next()).value?.match(/^PORT (\d+)$/)?.[1];
  const token = (await lines.next()).value?.match(/^TOKEN (.+)$/)?.[1];
  assert(port && token, 'Bridge failed to start: ' + diagnostics);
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
      headers:{'content-type':'application/json', 'x-dsh-vs-authorization':token, 'x-dsh-vs-review':'continue-v2'}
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
    for (const headers of [{}, {'x-dsh-vs-review':'unknown'}, {'x-dsh-vs-review':'continue-v1'}]) {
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
  const {loadLayeredEnv} = await import(url(require.resolve('@deepseek-ai/dsh-app-boot')));
  const {runProfile} = await import(url(join(dsh,'lib','profile-boot.js')));
  app = await runProfile({profile:'probe',patchFiles:legacyOnly? [] : [overlay],
    args:[],environment:loadLayeredEnv('dsh')});
  await verifyProfile(port, token);
} finally {
  try { if (app) await app.ctx.fiber.dispose(); } finally {
    // ReadLine also returns on EOF. Writing to an already exited harness
    // would turn a startup error into an unhandled EPIPE in this cleanup.
    if (!host.stdin.writableEnded) host.stdin.end();
    await closed;
    process.chdir(previousCwd);
  }
}

async function verifyProfile(port, token) {
  const {ctx} = app;
  if (stock) assert.equal(loaded.size, 2, 'Expected both stock modules to load.');
  const active = [...ctx.registry.values()].filter(r => r.name === 'vs-gate' && [...r.fibers].some(f => f.state === 2));
  if (incompatibleRoot) {
    assert.equal(active.length, 0);
    assert(!ctx.tools.get('mcp__vs__get_environment'));
    assert(!existsSync(fixture));
    console.log(JSON.stringify({runtime,scenario,active:0,reason:'unsupported ctx.root'}));
    return;
  }
  assert.equal(active.length, twoActive ? 2 : 1);
  assert.equal(active.filter(r => !r.callback[Symbol.for('dsh-plugin-vs-gate.continue-v2')]).length, conflict ? 1 : 0);
  // Wait for the real MCP client, including its initial tools/list request.
  for (let i = 0; i < (conflict ? 20 : 200) && !ctx.tools.get('mcp__vs__get_environment'); ++i) {
    await new Promise(resolve => setTimeout(resolve, 40));
  }
  assert.equal(Boolean(ctx.tools.get('mcp__vs__get_environment')), !conflict,
    'Only a workspace-aware gate should load VS tools');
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
  const call = async (name, args, agent) => {
    const callId = 'gate-probe';
    const signal = AbortSignal.timeout(10000);
    if (!sessionData) return ctx.tools.execute({name, arguments:args, agent, callId, signal});
    const {results} = await ctx.tools.execute({
      calls:[{type:'tool_call', id:callId, name, arguments:JSON.stringify(args)}], agent, signal
    });
    assert.equal(results.length, 1);
    assert.equal(results[0].callId, callId);
    return results[0].result;
  };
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
    // The harness explicitly rejects a different proposal. This is a deny,
    // independent of (and earlier than) any DSH approval-policy decision.
    assert(!diagnostics.includes('[fixture] diff False'));
    const cancelled = await call('write', {...proposal, content:'rejected-by-vs'});
    assert.equal(cancelled.error?.message, 'unexpected test proposal');
    assert.equal(downstream, 3);
    assert.equal(dispatched, 1);
    console.log('Explicit Visual Studio denial stopped dispatch.');
    // Exercise the approval service. Only the session log and the
    // user's two responses are in memory. The real write tool is absent.
    const {Session} = await import(url(require.resolve(sessionData
      ? '@deepseek-ai/dsh-session-store' : '@deepseek-ai/dsh-session')));
    const session = sessionData
      ? Session.fromData(await ctx.sessionData.create('probe', {cwd:temp}), {mode:'create'})
      : Session.create('probe', undefined, {...Session.create('probe').header, cwd:temp});
    session.append('turn/start', {turn:1});
    const responses = ['allowed-once', 'rejected'];
    const agent = {session, ctx};
    ctx.on('approval/request', async () => responses.shift());
    ask = true;
    const approved = await call('write', proposal, agent);
    assert(!approved.isError, approved.error?.message);
    const rejected = await call('write', proposal, agent);
    session.append('turn/end', {turn:1, reason:{kind:'completed'}});
    const events = session.snapshotEvents();
    assert.equal(rejected.error?.message, 'the user rejected tool "write"',
      'DSH must honor the approval service rejection. Check for a customized approval runtime.');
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
    if (scenario === 'current') {
      const base = 'http://127.0.0.1:' + port + '/mcp';
      const legacyRequest = {method:'POST', headers:{'x-dsh-vs-authorization':token},
        body: JSON.stringify({jsonrpc:'2.0',id:1,method:'tools/list'})};
      assert.equal((await fetch(base, legacyRequest)).status, 409, 'Reject the old unbound endpoint');
      assert.equal((await fetch(base + '/v2', legacyRequest)).status, 403, 'Reject a missing workspace');
      const probe = await fetch(base + '/v2', {
        method: 'POST', headers: {'x-dsh-vs-authorization':token, 'x-dsh-vs-cwd': encodeURIComponent(repo)},
        body: JSON.stringify({jsonrpc:'2.0',id:1,method:'tools/list'})
      });
      assert.equal(probe.status, 403, 'Even an explicit mount must match the VS directory');
      ask = false;
      const local = await call('mcp__vs__get_environment', {}, agent);
      assert(!local.isError, local.error?.message);
      assert.equal(downstream, 6);
    }
    if (patchProbe) {
      // Only the current working directory has the source file. Falling
      // back to the session header or host cwd cannot produce a valid diff.
      const project = join(temp, 'session-project');
      const file = join(project, 'sample.txt');
      write(file, 'before\n');
      session.append('workspace-root/change', {cwd:project});
      session.append('turn/start', {turn:2});
      let accesses = 0;
      ctx.on('working-directory/access', async (request, next) => {
        if (request.agent === agent) ++accesses;
        return next();
      });
      ctx.tools.register({
        name:'apply_patch', description:'Inert patch probe',
        parameters:{type:'object', properties:{input:{type:'string'}}, required:['input']},
        output:{schema:{type:'string'}, render:(_args, text) => [{type:'text',text}]},
        execute() { dispatched++; return 'probe only'; }
      });
      const input = ['*** Begin Patch','*** Update File: sample.txt','@@','-before','+after','*** End Patch'].join('\n');
      const refusal = await call('apply_patch', {input}, agent);
      assert.equal(refusal.error?.message, 'unexpected test proposal');
      assert.equal(accesses, 1);
      assert.equal(dispatched, 2);
      assert.equal(downstream, 6);
      const wrong = await call('mcp__vs__get_environment', {}, agent);
      assert.match(wrong.error?.message, /different workspace/);
      assert.equal(downstream, 6);
      assert.equal(readFileSync(file,'utf8'), 'before\n');
      session.append('turn/end', {turn:2, reason:{kind:'completed'}});
      console.log('Host apply_patch preview reached the bridge at the live session cwd and was denied.');
    }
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
  if (!legacyOnly) {
    // A listener ahead of the normal waterfall can return early. The
    // independent deny-only guard still has to block the mixed pair.
    ctx.on('tools/pre-execute', async () => ({kind:'allow'}), {prepend:true});
    assert.match((await call('write', proposal)).error.message, conflict ? upgrade : /review was skipped/);
    assert.equal(dispatched, conflict ? 0 : 2);
  }
  assert.deepEqual(clients().map(f => f.state), [2], 'Expected a single active VS client and no duplicates');
  host.stdin.end();
  const [exitCode] = await closed;
  assert.equal(exitCode, 0, 'Bridge harness failed: ' + diagnostics);
  const reviews = (diagnostics.match(/\[fixture\] diff True/g) || []).length;
  const rechecks = (diagnostics.match(/\[fixture\] check True/g) || []).length;
  assert.equal(rechecks, dispatched, 'Each dispatch requires exactly one successful final VS check');
  assert(!diagnostics.includes('[fixture] check False'), 'Unexpected final VS check proposal');
  assert.equal(reviews, conflict ? 0 : scenario === 'current' ? 8 : 4);
  assert.equal((diagnostics.match(/\[fixture\] diff False/g) || []).length, conflict ? 0 : patchProbe ? 2 : 1);
  assert.equal(readFileSync(manifest,'utf8'),profileText);
  assert(!existsSync(fixture),'The dispatch probe must never touch disk.');
  console.log(JSON.stringify({runtime,approval:stock?'stock':'installed',
    scenario,active:active.length,downstream,reviews,rechecks,dispatched}));
}
