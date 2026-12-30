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

import { readFileSync, readdirSync } from 'node:fs';
import { join, relative, resolve, isAbsolute } from 'node:path';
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
const GATED_TOOLS = new Set(['write', 'edit', 'str_replace_editor']);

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
const mcpOwners = globalThis[Symbol.for('dsh-plugin-vs-gate.mcpOwners')] ??= new WeakMap();

// A package installed in a profile can also be active under a custom entry
// id. Compare live callbacks, not files on disk: the normal same-id overlay
// replaces the profile entry for this launch and needs no intervention.
const compatible = Symbol.for('dsh-plugin-vs-gate.continue-v1');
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
			if (needsReview(exec) && hasLegacyGate(ctx)) {
				ctx.logger.warn(CONFLICT);
				return { kind: 'deny', reason: CONFLICT };
			}
			reviewing.add(exec);
			try {
				// One DSH web process can host sessions in different directories.
				const cwd = exec.agent?.session?.header?.cwd ?? process.cwd();
				const decision = GATED_TOOLS.has(exec.name)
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

	const root = ctx.root ?? ctx;
	if (mcpOwners.has(root)) return () => {};
	mcpOwners.set(root, ctx);
	let timer;
	let giveUp;
	let settled = false;

	const attempt = async () => {
		if (settled) return;

		// Whichever bridge is best right now. This client needs a concrete URL up front, so
		// unlike the gate - which rediscovers on every call - it can only be pointed at a
		// Visual Studio that already exists.
		const target = bridgeCandidates()[0];
		if (target === undefined) return;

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
			await ctx.plugin(client, {
				serverName: 'vs',
				transport: 'streamable-http',
				url: `http://127.0.0.1:${target.port}/mcp`,
				headers: { 'x-dsh-vs-authorization': target.token },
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
		if (mcpOwners.get(root) === ctx) mcpOwners.delete(root);
		clearInterval(timer);
		clearTimeout(giveUp);
	};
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

	// Match common spellings such as apply_patch, multiEdit and mcp__server__write_file.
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

/** The decision for one call, or undefined when this plugin has no opinion. */
async function review(ctx, exec, cwd) {
	const args = exec.arguments;
	if (args === null || typeof args !== 'object') return undefined;

	// `str_replace_editor` addresses its target as `path`; `write` and `edit` use `file_path`.
	const path = exec.name === 'str_replace_editor' ? args.path : args.file_path;
	if (typeof path !== 'string' || path.length === 0) return undefined;
	const filePath = resolve(cwd, path);

	if (exec.name === 'str_replace_editor' && READ_ONLY_COMMANDS.has(args.command)) return undefined;

	const candidates = bridgeCandidates(cwd);
	if (candidates.length === 0) {
		// No Visual Studio is reachable. Mounted by the extension, this cannot happen; found
		// through a lock file, it means no instance is open. Either way this plugin's whole
		// job is to route a change to that window, and with no window there is nothing to
		// say - so it says nothing and the harness decides, exactly as if it were not
		// installed. Answering `ask` here would put a prompt in front of every edit for a
		// plugin the user installed to review edits, which is worse than useless.
		return undefined;
	}

	// Only a missing file can safely be shown as a new file.
	let current = '';
	try {
		current = new TextDecoder('utf-8', { fatal: true }).decode(readFileSync(filePath));
	} catch (error) {
		if (error.code !== 'ENOENT') {
			ctx.logger.warn(`vs-gate: cannot read file for review (${error.code})`);
			return candidates[0].expected ? UNAVAILABLE : undefined;
		}
	}

	const proposed = rebuild(exec.name, args, current);
	if (proposed === undefined) {
		// DSH itself refuses empty, unmatched or ambiguous edits. A new editor
		// command, on the other hand, might write in a way we cannot preview.
		if (candidates[0].expected && exec.name === 'str_replace_editor'
			&& !['create', 'str_replace', 'insert'].includes(args.command)) {
			ctx.logger.warn('vs-gate: unknown str_replace_editor command, requesting DSH approval');
			return UNAVAILABLE;
		}
		return undefined;
	}

	const payload = {
		filePath,
		currentContents: current,
		newContents: proposed,
		toolName: exec.name,
		callId: exec.callId,
		cwd
	};

	// Try each candidate until one answers. Discovery cannot test liveness without a
	// request, so the request is the test: a lock file left by a closed Visual Studio
	// simply fails and the next candidate is tried, and a lock file is therefore never
	// worth deleting to stay correct.
	let lastError;
	for (const target of candidates) {
		if (exec.signal?.aborted) return { kind: 'cancel' };
		try {
			const verdict = await ask(target, payload, exec.signal);
			// The bridge's "ask" means this workspace is not its own. It is
			// neither a rejection nor a request to force an approval prompt.
			if (verdict?.ask === true && verdict.accept === undefined) return undefined;
			if (typeof verdict?.accept !== 'boolean' || verdict.ask !== undefined) {
				throw new Error('invalid /permission verdict');
			}
			if (verdict.accept) return undefined;
			const reason = typeof verdict.reason === 'string' && verdict.reason.trim();
			return { kind: 'deny', reason: reason || 'Rejected in the Visual Studio diff' };
		} catch (error) {
			if (exec.signal?.aborted) return { kind: 'cancel' };
			lastError = error;
		}
	}

	ctx.logger?.warn?.(`vs-gate: review request failed: ${lastError?.message ?? lastError}`);

	// Every candidate failed. What that means depends on who put this plugin here. The
	// extension started this session expecting a window, so a user who asked for review and
	// silently did not get one must be told - hence `ask`. A standalone install that found a
	// Visual Studio and then lost it is back to "no window", which is not its business.
	return candidates[0].expected === true ? UNAVAILABLE : undefined;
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
	// The harness rejects an ambiguous edit unless replace_all is set, so it would write
	// nothing; there is no change to review.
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

/**
 * Bridges advertised by lock files, ranked by how well their workspace matches this
 * process's directory.
 *
 * Liveness is deliberately not checked here. Node cannot open a socket synchronously, and a
 * failed request is the same evidence an explicit probe would produce - so the request *is*
 * the probe, and the caller moves to the next candidate. That also means a lock file left
 * behind by a Visual Studio that has since closed costs one refused connection and nothing
 * else, which is why nothing needs to clean them up for this to stay correct.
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

	// Highest score first. Ties keep discovery order, which is fine: the first that answers
	// is the one the user gets, and a second Visual Studio is a rare configuration.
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
function ask(target, payload, signal) {
	return new Promise((resolvePromise, rejectPromise) => {
		const body = Buffer.from(JSON.stringify(payload), 'utf8');
		const req = request({
			host: '127.0.0.1',
			port: target.port,
			path: '/permission',
			method: 'POST',
			headers: {
				'content-type': 'application/json; charset=utf-8',
				'content-length': body.length,
				'x-dsh-vs-authorization': target.token,
				'x-dsh-vs-review': 'continue-v1'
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
		const timeout = setTimeout(() => {
			req.destroy(new Error('review timed out'));
		}, REVIEW_TIMEOUT_MS);

		const abort = () => req.destroy(new Error('call cancelled'));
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
	});
}

export { apply, inject, name };
