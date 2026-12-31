/**
 * Visual Studio review gate for DeepSeek Harness.
 *
 * Intercepts the file-writing tools before their body runs and asks the Visual Studio
 * extension to show the change in its own diff window. The verdict becomes this call's
 * pre-execute decision: accept continues through DSH's other checks, reject fails the
 * call with the reviewer's reason attached, so the model sees why.
 *
 * This is a DeepSeek Harness plugin, not a Claude Code hook. The earlier arrangement
 * borrowed `@deepseek-ai/dsh-hooks-claude-code` and spoke Claude Code's
 * `hookSpecificOutput` contract through a PowerShell script; that package would not load
 * from outside the dsh installation, and the failure was silent, so the gate was simply
 * absent while every other part of the integration looked healthy. Speaking the harness's
 * own `tools/pre-execute` contract removes the translation layer and the silent failure
 * with it.
 *
 * Running in-process is the other reason this is a plugin. The script could only guess at
 * the result of an edit from the tool's arguments, which is why reconstructing
 * `str_replace_editor` and CRLF handling produced so many near-misses. A plugin reads the
 * file itself, so the diff is built from the same bytes the tool will write.
 *
 * @module @deepseek-harness-vs/dsh-plugin-vs-gate
 */

import { readFileSync, readdirSync, lstatSync, realpathSync } from 'node:fs';
import { randomUUID } from 'node:crypto';
import { dirname, join, relative, resolve, isAbsolute } from 'node:path';
import { request } from 'node:http';

/** Cordis plugin name, used by loader diagnostics. */
const name = 'vs-gate';

/**
 * Services required before this plugin may load.
 *
 * `tools` is the waterfall this hooks. Nothing else is needed: the proposal is computed
 * from the call's own arguments and the file on disk, and the verdict is a return value
 * rather than an approval request, so this plugin never touches the approval channel and
 * cannot disturb the user's approval policy.
 */
const inject = ['tools'];

/** Tools whose body writes a file, and which therefore need review. */
const GATED_TOOLS = new Set(['write', 'edit', 'str_replace_editor', 'apply_patch']);

/**
 * Commands of `str_replace_editor` that do not write. `view` reads a file; gating it
 * would put a diff in front of the user for a read, and rejecting that diff would deny a
 * read. DSH's own permission handling covers reads.
 */
const READ_ONLY_COMMANDS = new Set(['view']);

/**
 * Decision when the extension cannot be reached at all.
 *
 * `ask` rather than `allow`. The hook this replaces failed open - a missing bridge meant
 * every edit landed unreviewed and nothing said so - and that is the one failure mode this
 * whole component exists to prevent. `ask` hands the call back to the harness's own
 * permission flow, which is the honest answer to "I cannot show you this change".
 */
const UNAVAILABLE = Object.freeze({ kind: 'ask', reason: 'the Visual Studio review window is unavailable' });

/** How long to wait for a verdict before giving up on the user having seen it. */
const REVIEW_TIMEOUT_MS = 24 * 60 * 60 * 1000;

// The profile and the VS patch can load two copies of this module. They see the same
// execution object during next(), even when their module paths and contexts differ.
const reviewing = globalThis[Symbol.for('dsh-plugin-vs-gate.reviewing')] ??= new WeakSet();
const checked = globalThis[Symbol.for('dsh-plugin-vs-gate.checked')] ??= new WeakSet();
const approved = globalThis[Symbol.for('dsh-plugin-vs-gate.approved-v2')] ??= new WeakMap();
const mcpOwners = globalThis[Symbol.for('dsh-plugin-vs-gate.mcpOwners')] ??= new WeakMap();
const mcpBindings = globalThis[Symbol.for('dsh-plugin-vs-gate.mcpBindings')] ??= new WeakMap();

// A package installed in a profile can also be active under a custom entry
// id. Compare live callbacks, not files on disk: the normal same-id overlay
// replaces the profile entry for this launch and needs no intervention.
const compatible = Symbol.for('dsh-plugin-vs-gate.continue-v2');
Object.defineProperty(apply, compatible, { value: true });
const CONFLICT = 'Incompatible VS gate. Update or remove the standalone dsh-plugin-vs-gate in the active DSH profile, then restart Visual Studio and DSH.';

function needsReview(exec) {
	return GATED_TOOLS.has(exec.name) &&
		!(exec.name === 'str_replace_editor' && READ_ONLY_COMMANDS.has(exec.arguments?.command));
}

function hasLegacyGate(ctx) {
	for (const runtime of ctx.registry?.values?.() ?? []) {
		if (runtime.name !== name || runtime.callback?.[compatible]) continue;
		for (const fiber of runtime.fibers) {
			if (fiber.state === 2) return true; // Cordis 4 active
		}
	}
	return false;
}

function apply(ctx) {
	const seenTools = new WeakMap();
	ctx.effect(function* () {
		// A deny-only guard also runs after an earlier listener short-circuits
		// the waterfall. Never infer approval from a shared model call ID.
		const tools = ctx.get?.('tools');
		if (typeof tools?.guard === 'function') {
			yield tools.guard(exec => {
				if (!needsReview(exec)) return;
				if (hasLegacyGate(ctx)) return CONFLICT;
				if (explicitBridge() && !checked.has(exec))
					return 'Visual Studio review was skipped by an earlier DSH hook. Check the active profile and retry.';
			});
		}
		yield ctx.on('tools/pre-execute', async (exec, next) => {
			if (reviewing.has(exec)) return next();
			if (exec.name.startsWith('mcp__vs__') && !await inMountedWorkspace(ctx, exec))
				return { kind: 'deny', reason: WORKSPACE_CHANGED };
			if (needsReview(exec) && hasLegacyGate(ctx)) {
				ctx.logger.warn(CONFLICT);
				return { kind: 'deny', reason: CONFLICT };
			}
			reviewing.add(exec);
			try {
				// One DSH web process can host sessions in different directories.
				const needsCwd = needsReview(exec) || SHELL_TOOLS.has(exec.name);
				const activeDir = needsCwd && exec.agent && !exec.host
					? await ctx.get?.('workingDirectory')?.ensure?.(exec.agent, exec.signal) : undefined;
				const cwd = activeDir ?? exec.agent?.session?.header?.cwd ?? process.cwd();
				const decision = exec.host && needsCwd
					? (explicitBridge() ? { kind: 'ask', reason: 'Visual Studio cannot preview operations on another host.' } : undefined)
					: GATED_TOOLS.has(exec.name)
					? await review(ctx, exec, cwd)
					: extraReview(ctx, exec, cwd, seenTools);
				if (decision?.kind === 'deny' || decision?.kind === 'cancel') return decision;
				if (needsReview(exec)) checked.add(exec);
				// A VS acceptance must not bypass another hook. Our ask may only
				// strengthen an allow, never replace a denial or cancellation.
				const downstream = await next();
				return decision?.kind === 'ask' && (!downstream || downstream.kind === 'allow') ? decision : downstream;
			} finally {
				reviewing.delete(exec);
			}
		}, { prepend: true });

		// This stage runs after DSH's own approval. A synchronous tools.guard
		// cannot ask the IDE about edits made during that second prompt.
		const inFlight = new WeakMap();
		yield ctx.on('tools/execute', async (exec, next) => {
			if (exec.name.startsWith('mcp__vs__') && !await inMountedWorkspace(ctx, exec))
				throw new Error(WORKSPACE_CHANGED);
			const proposal = approved.get(exec);
			if (!proposal) return next();
			approved.delete(exec);
			await recheck(ctx, exec, proposal, proposal.payload);
			inFlight.set(exec, { proposal, seen: new Set() });
			try {
				return await next();
			} finally {
				inFlight.delete(exec);
			}
		});

		// DSH's filesystem tools may still await sandbox approval inside
		// execute(). The intent waterfall runs after that wait and receives
		// the resolved target and the original execution on both DSH versions.
		for (const event of ['fs/write-intent', 'fs/edit-intent', 'fs/delete-intent']) {
			yield ctx.on(event, async (target, exec, next) => {
				const active = inFlight.get(exec);
				if (!active) return next();
				const intent = await next(); // Preserve native version guards and refusals.
				const path = processPath(ctx.get?.('fs'), target);
				const payload = intentPayload(active, path);
				await recheck(ctx, exec, active.proposal, payload);
				return intent;
			}, { prepend: true });
		}

		yield mountVisualStudioTools(ctx);
	}, 'vs-gate lifecycle');
}

/**
 * Mounts the MCP client that gives the agent the Visual Studio tools, and returns a
 * disposer.
 *
 * The tools are a second plugin - `@deepseek-ai/dsh-mcp-client` pointed at the extension's
 * loopback endpoint - and nothing else mounts it. The extension's generated patch used to
 * carry the entry itself, which meant a session started any other way had the diff gate and
 * none of the tools. Owning it here instead gives every route the same set, and leaves one
 * place that can mount it, so there is no way to end up with each tool registered twice.
 *
 * The client needs a concrete URL up front, so unlike the gate - which rediscovers the
 * bridge on every call - this can only be pointed at a Visual Studio that already exists.
 * Hence the retry: starting the session first and Visual Studio second is an ordinary order
 * to do things in.
 */
function mountVisualStudioTools(ctx) {
	// A context with no service resolver has no loader, and a host with no loader has no way
	// to mount anything. That is a reason to skip this, not to fail the session.
	const loader = ctx.get?.('loader');
	if (loader === undefined || typeof loader.import !== 'function') return () => {};

	// Newer Cordis exposes the shared root as Context.root. Accessing a
	// missing named service through the context proxy is an error.
	const root = ctx[Symbol.for('cordis.root')] ?? ctx.root ?? ctx;
	if (mcpOwners.has(root)) return () => {};
	mcpOwners.set(root, ctx);
	const launchDirectory = process.cwd();
	let reported = false;
	let timer;
	let giveUp;
	let settled = false;

	const attempt = async () => {
		if (settled) return;

		// Whichever bridge is best right now. This client needs a concrete URL up front, so
		// unlike the gate - which rediscovers on every call - it can only be pointed at a
		// Visual Studio that already exists.
		const candidates = bridgeCandidates(launchDirectory);
		const target = candidates[0];
		if (!target) return;
		// A parent containing several solutions does not identify one IDE.
		// Only an exact workspace or one enclosing the startup directory
		// qualifies for discovery. A tie needs the explicit VS launcher.
		if (!uniqueBridge(candidates)) {
			if (!reported) ctx.logger?.warn?.('vs-gate: no unique matching VS workspace. Start from the intended VS instance.');
			reported = true;
			return;
		}

		settled = true;
		clearInterval(timer);
		clearTimeout(giveUp);
		timer = undefined;
		giveUp = undefined;

		try {
			// Loaded through the loader rather than imported here: this file sits outside any
			// node_modules when the extension mounts it, and even a package install would have
			// to rely on hoisting to reach a sibling. The loader resolves plugin names for a
			// living, which is exactly what this is.
			const client = await loader.import('@deepseek-ai/dsh-mcp-client');
			// A 0.2.2 gate always registers its own "vs" client. Let it own
			// that name until upgraded. Current copies reserve one client
			// per DSH root before starting the asynchronous import.
			if (mcpOwners.get(root) !== ctx) return;
			if (hasLegacyGate(ctx)) {
				ctx.logger.warn(CONFLICT);
				return;
			}
			mcpBindings.set(root, { directory: realpathSync(launchDirectory), target });
			await ctx.plugin(client, {
				serverName: 'vs',
				transport: 'streamable-http',
				// A legacy VSIX cannot rotate the endpoint when switching solutions.
				// Use a distinct route so it cannot silently accept this mount.
				url: `http://127.0.0.1:${target.port}/mcp/v2`,
				headers: { 'x-dsh-vs-authorization': target.token, 'x-dsh-vs-cwd': encodeURIComponent(launchDirectory) },
				// Visual Studio can close while the session lives on, and a client that refused
				// to start without its server would take the session down with it.
				failOnStartupError: false
			});
			if (ctx.get('tools')?.get?.('mcp__vs__get_environment')) {
				ctx.logger?.info?.(`vs-gate: Visual Studio tools mounted from port ${target.port}`);
			} else {
				ctx.logger?.warn?.('vs-gate: Visual Studio tools are not yet available. Check the MCP connection.');
			}
		} catch (error) {
			// Losing the tools is not a reason to lose the session, and it is not something to
			// keep quiet about either. One warning, once.
			ctx.logger?.warn?.(`vs-gate: could not mount the Visual Studio tools: ${error?.message ?? error}`);
		}
	};

	// Visual Studio is allowed to start after the session does. That is an ordinary order to
	// do things in, and the alternative is an agent with no tools until the user thinks to
	// restart. Bounded rather than endless: after ten minutes the session has been running
	// without an IDE, and polling a directory forever is not worth the tidiness.
	timer = setInterval(attempt, 10000);
	giveUp = setTimeout(() => {
		settled = true;
		clearInterval(timer);
		timer = undefined;
	}, 10 * 60 * 1000);
	attempt();

	return () => {
		if (mcpOwners.get(root) === ctx) {
			mcpOwners.delete(root);
			mcpBindings.delete(root);
		}
		clearInterval(timer);
		clearTimeout(giveUp);
	};
}

const WORKSPACE_CHANGED = 'VS tools are bound to a different workspace. Reconnect from the intended solution.';

function sameBridge(a, b) {
	return !!a && !!b && a.port === b.port && a.token === b.token;
}

// The MCP client is process-wide, whereas a web host can switch workspaces
// between calls, or while an action is waiting for the user's decision.
async function inMountedWorkspace(ctx, exec) {
	const root = ctx[Symbol.for('cordis.root')] ?? ctx.root ?? ctx;
	if (!mcpOwners.has(root)) return true; // No MCP client mounted by this gate.
	const bound = mcpBindings.get(root);
	if (!bound || exec.host) return false;
	try {
		const active = exec.agent && await ctx.get?.('workingDirectory')?.ensure?.(exec.agent, exec.signal);
		const cwd = active ?? exec.agent?.session?.header?.cwd ?? (exec.agent ? undefined : process.cwd());
		return typeof cwd === 'string' && isAbsolute(cwd) && normalise(realpathSync(cwd)) === normalise(bound.directory)
			&& sameBridge(bound.target, uniqueBridge(bridgeCandidates(cwd)));
	} catch (error) {
		ctx.logger?.warn?.('vs-gate: could not verify active workspace: ' + error.name);
		return false;
	}
}

// Extra checks are opt-in through the extension's launcher. A discovered lock
// alone says nothing about whether a standalone user wants shell prompts.
const SHELL_TOOLS = new Set(['bash', 'pwsh', 'shell', 'powershell', 'cmd']);

function extraReview(ctx, exec, cwd, seenTools) {
	if (!explicitBridge()) return;
	const tool = exec.name;
	// Builds and tests have their own per-run prompt inside VS. Let DSH
	// ask before a navigation action moves the user's editor focus.
	if (tool === 'mcp__vs__open_file' || tool === 'mcp__vs__navigate_to') {
		return { kind: 'ask', reason: 'Open a source file or move the caret in Visual Studio?' };
	}
	if (SHELL_TOOLS.has(tool)) {
		const args = exec.arguments;
		if (typeof args?.command !== 'string') return;
		const dir = typeof args.workdir === 'string' ? resolve(cwd, args.workdir) : cwd;
		if (!shellWrites(args.command, cwd, dir)) return;
		ctx.logger.warn(`vs-gate: possible workspace write via ${tool}, requesting DSH approval`);
		return { kind: 'ask', reason: 'This command may change workspace files. Use write/edit for Visual Studio diff review.' };
	}

	// Match common spellings such as multiEdit and mcp__server__write_file.
	// Do not warn for every new read-only MCP server or for ordinary job tools.
	if (!possibleFileTool(tool, exec.arguments)) return;
	const session = exec.agent?.session ?? ctx;
	if (!seenTools.has(session)) seenTools.set(session, new Set());
	const seen = seenTools.get(session);
	if (seen.has(tool)) return;
	seen.add(tool);
	ctx.logger.warn(`vs-gate: possible new write tool ${tool}, requesting DSH approval on first use`);
	return { kind: 'ask', reason: `Visual Studio cannot preview ${tool}. Use write/edit for diff review.` };
}

function possibleFileTool(tool, args) {
	const verb = tool.split('__').at(-1).replace(/([a-z])([A-Z])/g, '$1_$2').toLowerCase().replace(/[.-]/g, '_');
	if (/^(?:get|list|read|view|show|preview|check|search)_/.test(verb)) return false;
	if (/^(?:apply_(?:diff|patch)|multi_?edit|patch|write|edit|str_replace)$/.test(verb)) return true;
	// DSH's todo_write, and e.g. an MCP delete_issue, do not edit files.
	const file = /(?:^|_)(?:files?|path|directory|document|code|text|content|workspace)(?:_|$)/.test(verb)
		|| typeof args?.file_path === 'string' || typeof args?.path === 'string';
	return file && /(?:^|_)(?:write|overwrite|append|edit|patch|replace|delete|remove|rename|move|copy|save|create|update)(?:_|$)/.test(verb);
}

// Recognise explicit file operations only. This is not a shell interpreter:
// scripts, aliases and computed paths remain subject to DSH's own policies.
function shellWrites(command, cwd, dir, depth = 0) {
	const writes = (path) => {
		if (!path || /^(?:nul:?|\$null|\/dev\/null|&\d+)$/i.test(path)) return false;
		const target = relative(cwd, resolve(dir, path.replaceAll('\\', '/')));
		return !isAbsolute(target) && !/^\.\.(?:[\\/]|$)/.test(target)
			&& !/(?:^|[\\/])(?:bin|obj)(?:[\\/]|$)/i.test(target);
	};
	// Keep quoted paths together and avoid treating echo "rm file" or 2>&1
	// as writes. Inspect each pipeline stage and each chained command separately.
	const tokens = command.match(/"[^"]*"|'[^']*'|#[^\n]*|>&\d+|>>?|[;|&\r\n]|[^\s;|&>"']+/g) ?? [];
	let words = [];
	for (let i = 0; i <= tokens.length; i++) {
		const token = tokens[i];
		if (!token || /^[;|&\r\n]$/.test(token)) {
			if (words.length && writesFiles(words, writes, cwd, dir, depth)) return true;
			if (/^(?:cd|set-location)$/i.test(words[0]) && words[1]) dir = resolve(dir, words.at(-1));
			words = [];
		} else if (token === '>' || token === '>>') {
			if (writes(unquote(tokens[++i]))) return true;
		} else if (!token.startsWith('>&') && !token.startsWith('#')) {
			words.push(unquote(token));
		}
	}
	return false;
}

function unquote(token) {
	return token?.replace(/^(['"])(.*)\1$/s, '$2');
}

function writesFiles([command, ...args], writes, cwd, dir, depth) {
	const verb = command.split(/[\\/]/).at(-1).toLowerCase().replace(/\.exe$/, '');
	const lower = args.map(arg => arg.toLowerCase());
	if (/^\[(?:System\.)?IO\.File\]::(?:WriteAll(?:Text|Lines|Bytes)|AppendAll(?:Text|Lines)|Delete)\($/i.test(command)) {
		return writes(args[0]);
	}
	if (/^(?:bash|sh|cmd|powershell|pwsh)$/.test(verb) && depth < 3) {
		const index = lower.findIndex(arg => /^(?:-l?c|-command|\/[ck])$/.test(arg));
		return index >= 0 && shellWrites(args.slice(index + 1).join(' '), cwd, dir, depth + 1);
	}
	if (verb === 'git') {
		const offset = args[0] === '-C' ? 2 : 0;
		const action = lower[offset];
		const separator = args.indexOf('--');
		if (action === 'checkout' && separator < 0) return false;
		const files = args.slice(separator < 0 ? offset + 1 : separator + 1);
		return /^(?:checkout|restore|rm|mv)$/.test(action)
			&& files.some(arg => !arg.startsWith('-') && writes(offset ? resolve(dir, args[1], arg) : arg));
	}
	const operands = args.filter((arg, i) => !arg.startsWith('-') && !/^\/[a-z]$/i.test(arg)
		&& !/^-(?:encoding|value|itemtype|type|width)$/.test(lower[i - 1]));
	if (verb === 'sed') {
		if (!args.some(arg => /^-(?:[Enr]*i|-in-place)/.test(arg))) return false;
		return operands.slice(1).some(writes);
	}
	if (/^(?:set-content|add-content|out-file|tee-object|new-item|sc|ac)$/.test(verb)) {
		const index = lower.findIndex(arg => /^-(?:literalpath|path|filepath)$/.test(arg));
		return writes(index < 0 ? operands[0] : args[index + 1]);
	}
	if (/^(?:copy-item|copy|cp|cpi)$/.test(verb)) {
		const index = lower.findIndex(arg => arg === '-destination' || arg === '-t');
		return writes(index < 0 ? operands.at(-1) : args[index + 1]);
	}
	return /^(?:move-item|move|mv|mi|rename-item|ren|remove-item|rm|ri|del|erase|clear-content|tee)$/.test(verb)
		&& operands.some(writes);
}

// Parse and match hunks with the host's own version of DSH. No filesystem
// mutations or temporary targets are needed to produce the entire preview.
async function patchChanges(ctx, input, cwd) {
	if (typeof input !== 'string' || input.length > 4 * 1024 * 1024) throw new Error('Invalid patch');
	const { parsePatch, applyHunks } = await ctx.get('loader').import('@deepseek-ai/dsh-fs-patch');
	const changes = [];
	const visited = new Set();
	let size = 0;
	const root = realpathSync(cwd);
	function preview(path, operation, proposed) {
		if (!path || /^~|^\\\\|^\/\/|\0/.test(path)) throw new Error('Unsupported patch path');
		const filePath = resolve(cwd, path);
		const rel = relative(cwd, filePath);
		if (!rel || isAbsolute(rel) || /^\.\.(?:[\\/]|$)/.test(rel) || rel.includes(':'))
			throw new Error('Patch is outside the session directory');
		const key = normalise(filePath);
		if (visited.has(key) || visited.size >= 64) throw new Error('Duplicate or excessive patch paths');
		visited.add(key);
		const stat = lstatSync(filePath, { throwIfNoEntry: false });
		if (operation === 'create' ? stat : (!stat?.isFile() || stat.size > 4 * 1024 * 1024))
			throw new Error('Unexpected patch target');
		let parent = dirname(filePath);
		while (parent !== cwd && !lstatSync(parent, { throwIfNoEntry: false })) {
			if (dirname(parent) === parent) throw new Error('Missing workspace');
			parent = dirname(parent);
		}
		if (normalise(realpathSync(parent)) !== normalise(resolve(root, relative(cwd, parent))))
			throw new Error('Patch traverses a link');
		const currentContents = stat ? new TextDecoder('utf-8', { fatal: true }).decode(readFileSync(filePath)) : '';
		if (currentContents.includes('\0')) throw new Error('Binary patch source');
		const newContents = proposed(currentContents);
		if (typeof newContents !== 'string' || newContents.includes('\0') ||
			(size += currentContents.length + newContents.length) > 8 * 1024 * 1024)
			throw new Error('Invalid or excessive patch content');
		changes.push({ operation, filePath, currentContents, newContents });
	}
	for (const op of parsePatch(input)) {
		if (op.kind === 'add') preview(op.path, 'create', () => op.content);
		else if (op.kind === 'delete') preview(op.path, 'delete', () => '');
		else if (op.kind === 'update') {
			const updated = current => {
				const result = applyHunks(toLf(current), op.hunks);
				if (!result.ok) throw new Error('Hunk mismatch');
				return restoreLineEndings(result.after, usesCrlf(current));
			};
			if (op.moveTo === undefined) preview(op.path, 'update', updated);
			else {
				let moved;
				preview(op.path, 'delete', current => { moved = updated(current); return ''; });
				preview(op.moveTo, 'create', () => moved);
			}
		} else throw new Error('Unknown patch operation');
	}
	if (!changes.length) throw new Error('Empty patch');
	return changes;
}

// DSH 0.2 treats "~" as a literal path segment. DSH 0.4 expands it on
// the local host. Only the active provider knows which file it will touch.
function processPath(fs, target) {
	const path = fs?.processPath?.(target);
	if (typeof path !== 'string' || !isAbsolute(path))
		throw new Error('Visual Studio cannot verify this filesystem target.');
	return path;
}

async function reviewPath(ctx, exec, cwd, path) {
	const fs = ctx.get?.('fs');
	if ((exec.name === 'write' || exec.name === 'edit') && typeof fs?.resolve === 'function') {
		const target = await fs.resolve(path, { cwd, signal: exec.signal });
		return processPath(fs, target);
	}
	// Third-party adapters may implement their own path grammar.
	if (/^~(?:[\\/]|$)/.test(path)) throw new Error('Ambiguous home directory.');
	return resolve(cwd, path);
}

async function recheck(ctx, exec, proposal, payload) {
	const cwd = exec.agent && !exec.host
		? await ctx.get?.('workingDirectory')?.ensure?.(exec.agent, exec.signal) : undefined;
	const directory = cwd ?? exec.agent?.session?.header?.cwd ?? process.cwd();
	if (exec.host || normalise(directory) !== normalise(proposal.payload.cwd) ||
		exec.name !== proposal.payload.toolName || JSON.stringify(exec.arguments) !== proposal.args)
		throw new Error('The reviewed request or workspace changed. Retry the edit.');
	const result = await ask(proposal.target, payload, exec.signal, true);
	if (exec.signal?.aborted) throw exec.signal.reason;
	if (result?.valid !== true)
		throw new Error(result?.reason || 'Visual Studio could not revalidate the approved edit.');
}

function intentPayload({ proposal, seen }, path) {
	const payload = proposal.payload;
	const key = normalise(path);
	const change = (payload.changes ?? [payload]).find(item => normalise(item.filePath) === key);
	if (!change) throw new Error('The filesystem target changed after Visual Studio review. Retry the edit.');
	if (!payload.changes) return payload;
	// DSH preflights the batch and then commits one operation at a time.
	// Recheck the entire batch at the first intent and at the start of
	// commit. Later intents must not compare already committed preimages.
	const first = seen.size === 0 || (seen.size === payload.changes.length && seen.values().next().value === key);
	seen.add(key);
	return first ? payload : { ...payload, changes: [change] };
}

/** The decision for one call, or undefined when this plugin has no opinion. */
async function review(ctx, exec, cwd) {
	if (!needsReview(exec) || exec.arguments === null || typeof exec.arguments !== 'object') return undefined;
	if (exec.signal?.aborted) return { kind: 'cancel' };
	const candidates = reviewCandidates(cwd);
	const target = uniqueBridge(candidates);
	// A more specific VS instance can open while a standalone MCP client
	// is running. Never split a single workspace's reads and reviews.
	const bound = mcpBindings.get(ctx[Symbol.for('cordis.root')] ?? ctx.root ?? ctx);
	if (bound && !sameBridge(bound.target, target)) {
		let sameDirectory;
		try { sameDirectory = normalise(realpathSync(cwd)) === normalise(bound.directory); }
		catch { return { kind: 'deny', reason: WORKSPACE_CHANGED }; }
		if (sameDirectory) return { kind: 'deny', reason: WORKSPACE_CHANGED };
	}
	if (!candidates.length) return undefined; // No relevant VS instance. Keep normal DSH policy.
	if (!target) {
		const reason = 'No unique Visual Studio workspace for this review. Start from the intended VS instance.';
		ctx.logger?.warn?.('vs-gate: ' + reason);
		return { kind: 'deny', reason };
	}

	// Capture the exact arguments before awaiting the parser, path resolver
	// or reviewer. Never grant approval to an object changed while waiting.
	const toolName = exec.name;
	const serialized = JSON.stringify(exec.arguments);
	const args = JSON.parse(serialized);
	if (toolName === 'apply_patch') {
		try {
			const changes = await patchChanges(ctx, args.input, cwd);
			return await submit(ctx, exec, target, { changes, cwd, callId: exec.callId, toolName }, serialized);
		} catch (error) {
			const reason = 'Cannot preview this patch in Visual Studio. Check paths and patch syntax or use write/edit.';
			ctx.logger?.warn?.('vs-gate: ' + reason + ' (' + error.name + ')');
			return target.expected ? {kind:'deny', reason} : UNAVAILABLE;
		}
	}

	const path = toolName === 'str_replace_editor' ? args.path : args.file_path;
	if (typeof path !== 'string' || path.length === 0) return undefined;

	let filePath;
	try {
		filePath = await reviewPath(ctx, exec, cwd, path);
	} catch (error) {
		if (exec.signal?.aborted) return { kind: 'cancel' };
		const reason = 'Cannot resolve the exact file for Visual Studio review. Use an explicit local file path.';
		ctx.logger?.warn?.('vs-gate: ' + reason + ' (' + error.name + ')');
		return { kind: 'deny', reason };
	}

	// Only a missing file can safely be shown as a new file.
	let current = '';
	let operation = 'update';
	try {
		current = new TextDecoder('utf-8', { fatal: true }).decode(readFileSync(filePath));
	} catch (error) {
		operation = 'create';
		if (error.code !== 'ENOENT') {
			ctx.logger.warn(`vs-gate: cannot read file for review (${error.code})`);
			return UNAVAILABLE;
		}
	}

	const proposed = rebuild(toolName, args, current);
	if (proposed === undefined) {
		if (toolName === 'str_replace_editor' && !['create', 'str_replace', 'insert'].includes(args.command)) {
			ctx.logger.warn('vs-gate: unknown str_replace_editor command, requesting DSH approval');
			return UNAVAILABLE;
		}
		// DSH matches against the file again after its own permission checks.
		// A later edit could turn a miss into a write with no reviewed snapshot.
		const reason = 'Cannot preview this edit in Visual Studio. Read the file again, check the match or insertion line and retry.';
		ctx.logger?.warn?.('vs-gate: ' + reason);
		return { kind: 'deny', reason };
	}

	const payload = {
		filePath,
		operation,
		currentContents: current,
		newContents: proposed,
		toolName,
		callId: exec.callId,
		cwd
	};

	return submit(ctx, exec, target, payload, serialized);
}

async function submit(ctx, exec, target, payload, serialized) {
	// File contents belong only to the selected instance, even if it closes.
	if (exec.signal?.aborted) return { kind: 'cancel' };
	let verdict;
	try {
		verdict = await ask(target, payload, exec.signal);
		if (exec.signal?.aborted) return { kind: 'cancel' };
		if (verdict?.ask === true && verdict.accept === undefined) return undefined;
		if (typeof verdict?.accept !== 'boolean' || verdict.ask !== undefined)
			throw new Error('invalid /permission verdict');
	} catch (error) {
		if (exec.signal?.aborted) return { kind: 'cancel' };
		ctx.logger?.warn?.('vs-gate: review request failed: ' + (error?.message ?? error));
		return UNAVAILABLE;
	}
	if (!verdict.accept) {
		const reason = typeof verdict.reason === 'string' && verdict.reason.trim();
		return { kind: 'deny', reason: reason || 'Rejected in the Visual Studio diff' };
	}
	if (exec.name !== payload.toolName || JSON.stringify(exec.arguments) !== serialized)
		return { kind: 'deny', reason: 'The request changed during Visual Studio review. Retry the edit.' };
	approved.set(exec, { target, payload, args: serialized });
	return undefined;
}

// --- the proposal ----------------------------------------------------------------

/**
 * The bytes the tool is about to write, or undefined when they cannot be worked out.
 *
 * Undefined is a real answer, not a failure to paper over: every branch below mirrors what
 * the harness itself does, and a branch that cannot be reproduced must not be approximated.
 */
function rebuild(tool, args, current) {
	if (tool === 'write') {
		return typeof args.content === 'string' ? args.content : undefined;
	}

	if (tool === 'edit') {
		return applyLiteral(current, args.old_string, args.new_string, args.replace_all === true);
	}

	if (tool === 'str_replace_editor') {
		// Unlike edit, this tool uses readText/writeText and retains raw CRLF.
		const command = args.command;

		if (command === 'create') {
			// `create` refuses to overwrite, so the result is exactly `file_text`.
			return typeof args.file_text === 'string' ? args.file_text : undefined;
		}

		if (command === 'str_replace') {
			if (typeof args.old_str !== 'string' || !args.old_str || args.new_str === null) return undefined;
			const pieces = current.split(args.old_str);
			return pieces.length === 2 ? pieces.join(args.new_str ?? '') : undefined;
		}

		if (command === 'insert') {
			const lines = current.split('\n');
			const at = args.insert_line;
			if (!Number.isInteger(at) || at < 0 || at > lines.length || typeof args.new_str !== 'string') return undefined;
			lines.splice(at, 0, args.new_str);
			return lines.join('\n');
		}

		return undefined;
	}

	return undefined;
}

/** Normalise line endings the way the harness does before matching. */
function toLf(text) {
	return typeof text === 'string' ? text.replaceAll('\r\n', '\n') : '';
}

/**
 * The file's dominant line ending. Mirrors the harness's own detector so the bytes offered
 * for review match the bytes written.
 */
function usesCrlf(raw) {
	const sample = raw.slice(0, 4096);
	const lf = sample.split('\n').length - 1;
	const crlf = sample.split('\r\n').length - 1;
	return crlf > lf - crlf;
}

function restoreLineEndings(text, crlf) {
	return crlf ? text.replaceAll('\n', '\r\n') : text;
}

/**
 * A literal replacement: normalise to LF, replace every occurrence, restore the file's own
 * line endings.
 *
 * Returns undefined when the harness would refuse the edit, so the reviewer is never shown
 * a change that cannot happen, and never asked to approve one that differs from what runs.
 */
function applyLiteral(current, oldText, newText, replaceAll) {
	const oldNorm = toLf(oldText);
	if (oldNorm.length === 0) return undefined;

	const crlf = usesCrlf(current);
	const body = toLf(current);
	const newNorm = toLf(newText);

	const occurrences = body.split(oldNorm).length - 1;
	if (occurrences === 0) return undefined;
	// Ambiguous edits require explicit replace_all.
	if (!replaceAll && occurrences > 1) return undefined;

	return restoreLineEndings(body.split(oldNorm).join(newNorm), crlf);
}

// --- finding the bridge ----------------------------------------------------------

function explicitBridge() {
	const port = Number(process.env.DSH_VS_BRIDGE_PORT);
	const token = process.env.DSH_VS_BRIDGE_TOKEN;
	if (Number.isInteger(port) && port > 0 && port <= 65535 && token?.trim()) {
		return { port, token, expected: true };
	}
}

/**
 * Every bridge worth trying, best first. Empty means no Visual Studio is reachable.
 *
 * Two ways in, and they exist for different reasons:
 *
 * - The environment, when the extension starts the session itself. That is the ordinary
 *   path and it wins outright: the port and token were chosen for *this* session, so
 *   falling back to a scanned lock file could route a change to a different Visual Studio
 *   than the one the user is looking at, which is worse than failing.
 * - The lock files the extension writes, when the plugin was installed on its own and
 *   somebody started DeepSeek Harness themselves. Nothing here needs the extension to have
 *   launched the session - only for Visual Studio to be open, because that is where the
 *   window comes from.
 */
function bridgeCandidates(cwd = process.cwd()) {
	const target = explicitBridge();
	return target ? [target] : scanLockFiles(cwd);
}

// A proposal includes full file contents. Never send it to an unrelated
// discovered IDE, including when the matching instance has just closed.
function reviewCandidates(cwd) {
	return bridgeCandidates(cwd).filter(target => target.expected || target.score > 0);
}

// A session in a shared parent cannot identify an IDE. Equally ranked
// workspaces also require an explicit choice via the VS launcher.
function uniqueBridge(candidates) {
	const [first, second] = candidates;
	if (first?.expected || (first?.score >= 2 && first.score !== second?.score)) return first;
}

/**
 * Rank the advertised workspace roots. A failed request to the chosen bridge
 * never authorizes sending the proposal to a less specific workspace.
 */
function scanLockFiles(sessionDir) {
	const base = process.env.LOCALAPPDATA;
	if (typeof base !== 'string' || base.length === 0) return [];

	const directory = join(base, 'DeepSeekHarness', 'vs-bridge');
	let names;
	try {
		names = readdirSync(directory).filter((entry) => entry.endsWith('.lock'));
	} catch {
		// No directory means the extension has never run here, which is the ordinary case
		// for someone who installed this plugin on its own and has no Visual Studio open.
		return [];
	}

	const cwd = normalise(sessionDir);
	const found = [];
	for (const entry of names) {
		try {
			// A leading byte-order mark is stripped before parsing. The extension writes
			// these files without one, but anything else writing UTF-8 on Windows may add
			// it - and JSON.parse rejects a BOM outright, which would make this plugin skip
			// a perfectly good lock and silently route nothing.
			const raw = readFileSync(join(directory, entry), 'utf8').replace(/^\uFEFF/, '');
			const lock = JSON.parse(raw);
			const port = Number(lock.port);
			const token = lock.authToken;
			if (!Number.isInteger(port) || port <= 0 || typeof token !== 'string' || token.length === 0) continue;
			found.push({ port, token, expected: false, score: workspaceScore(lock.workspaceFolders, cwd) });
		} catch {
			// A lock file we cannot read is one we skip; it is not a reason to refuse to
			// review anything else.
		}
	}

	// Keep ties visible to uniqueBridge.
	return found.sort((left, right) => right.score - left.score);
}

/** Lower-case, forward-slashed, without a trailing separator, for comparison. */
function normalise(value) {
	return String(value).replace(/\\/g, '/').replace(/\/+$/, '').toLowerCase();
}

/**
 * How well a lock's workspace folders match the session directory: exact beats enclosing
 * beats enclosed, and anything unrelated scores zero.
 *
 * Contains rather than equality, because a session routinely runs in a subdirectory of the
 * folder Visual Studio has open - and separator-aware, so `work/app` does not match a
 * sibling `work/app-service`.
 */
function workspaceScore(folders, cwd) {
	if (!Array.isArray(folders)) return 0;

	let best = 0;
	for (const folder of folders) {
		if (typeof folder !== 'string') continue;
		const workspace = normalise(folder);
		if (workspace.length === 0) continue;

		if (workspace === cwd) best = Math.max(best, 3);
		else if (cwd.startsWith(workspace + '/')) best = Math.max(best, 2);
		else if (workspace.startsWith(cwd + '/')) best = Math.max(best, 1);
	}
	return best;
}

/** Ask the extension to review one proposal and resolve to its verdict. */
function ask(target, payload, signal, recheck = false) {
	return new Promise((resolvePromise, rejectPromise) => {
		const id = randomUUID();
		const headers = {
			'x-dsh-vs-authorization': target.token,
			'x-dsh-vs-review': 'continue-v2',
			'x-dsh-vs-request-id': id
		};
		const body = Buffer.from(JSON.stringify(payload), 'utf8');
		const req = request({
			host: '127.0.0.1',
			port: target.port,
			path: recheck ? '/permission/check' : '/permission',
			method: 'POST',
			headers: {
				'content-type': 'application/json; charset=utf-8',
				'content-length': body.length,
				...headers
			}
		}, (res) => {
			const chunks = [];
			res.on('error', rejectPromise);
			res.on('data', (chunk) => chunks.push(chunk));
			res.on('end', () => {
				const text = Buffer.concat(chunks).toString('utf8');
				if (res.statusCode !== 200) {
					rejectPromise(new Error(`bridge answered ${res.statusCode}`));
					return;
				}
				try {
					resolvePromise(JSON.parse(text));
				} catch {
					rejectPromise(new Error('bridge answer was not JSON'));
				}
			});
		});

		// A user reading a diff can take arbitrarily long, so the wait is generous; the
		// caller's signal still wins, because a cancelled call must not hold a request open.
		// Closing a socket alone cannot wake an HttpListener handler waiting on a UI task.
		const abort = () => {
			if (req.destroyed) return;
			const cancel = request({ host: '127.0.0.1', port: target.port, path: '/permission/cancel',
				method: 'POST', headers, agent: false, timeout: 3000 }, res => res.resume());
			cancel.on('timeout', () => cancel.destroy(new Error('cancel timed out')));
			cancel.on('error', error => console.warn('vs-gate: could not withdraw review: ' + error.message));
			cancel.end();
			req.destroy(new Error('review cancelled or timed out'));
		};
		const timeout = setTimeout(abort, recheck ? 15000 : REVIEW_TIMEOUT_MS);
		signal?.addEventListener('abort', abort, { once: true });

		req.on('error', (error) => {
			clearTimeout(timeout);
			signal?.removeEventListener('abort', abort);
			rejectPromise(error);
		});
		req.on('close', () => {
			clearTimeout(timeout);
			signal?.removeEventListener('abort', abort);
		});

		req.end(body);
		if (signal?.aborted) abort();
	});
}

export { apply, inject, name };
