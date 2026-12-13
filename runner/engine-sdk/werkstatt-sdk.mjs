// The second engine of the werkstatt-runner: one session on the official Claude Agent SDK, billed to the API credit.
// Started by the runner in tmux as "node werkstatt-sdk.mjs <job.json>" (docs/RUNNER.md). Plain ESM, no build.
// The job file holds no secret: the API key is read here from the key file the job names (mode 600), kept in memory only,
// handed to the SDK's process in its environment and removed from every text that leaves this program.
import { readFileSync, statSync } from 'node:fs';
import { isAbsolute } from 'node:path';
import { pathToFileURL } from 'node:url';

export const DEFAULT_MODEL = 'claude-sonnet-5-5';   // C-20: builds on Sonnet
export const MAX_BUDGET_USD = 1000;
export const MAX_TURNS = 200;
const MODEL_RE = /^claude-[a-z0-9][a-z0-9.-]{0,62}$/;
const HOOKS = ['SessionStart', 'UserPromptSubmit', 'PreToolUse', 'PostToolUse', 'Notification', 'Stop', 'SessionEnd'];
// the tools a build session may use without a question (nobody can answer one here); the rest of Claude Code's tools stay asked-for, so denied
const ALLOWED_TOOLS = ['mcp__werkstatt', 'Read', 'Glob', 'Grep', 'Edit', 'Write', 'Bash'];

/** Checks the job file text. Throws an Error with a plain reason; returns the clean job. */
export function parseJob(text) {
  let j;
  try { j = JSON.parse(text); } catch { throw new Error('the job file is not JSON'); }
  if (j === null || typeof j !== 'object' || Array.isArray(j)) throw new Error('the job file is not an object');
  const str = (k, max) => {
    const v = j[k];
    if (typeof v !== 'string' || v.length === 0 || v.length > max || v.includes('\0')) throw new Error(`job.${k} is missing or not a short text`);
    return v;
  };
  const path = (k) => { const v = str(k, 4096); if (!isAbsolute(v) || v.split('/').includes('..')) throw new Error(`job.${k} must be an absolute path without ..`); return v; };
  const job = { prompt: str('prompt', 8000), cwd: path('cwd'), mcpConfig: path('mcpConfig'), keyFile: path('keyFile'), model: DEFAULT_MODEL };
  if (j.model !== undefined) { if (typeof j.model !== 'string' || !MODEL_RE.test(j.model)) throw new Error('job.model is not a claude model name'); job.model = j.model; }
  if (typeof j.budgetUsd !== 'number' || !Number.isFinite(j.budgetUsd) || j.budgetUsd <= 0 || j.budgetUsd > MAX_BUDGET_USD) throw new Error(`job.budgetUsd must be a number above 0 and at most ${MAX_BUDGET_USD}`);
  job.budgetUsd = j.budgetUsd;
  if (j.skillsDir !== undefined && j.skillsDir !== null) job.skillsDir = path('skillsDir');
  let u;
  try { u = new URL(str('hookUrl', 2048)); } catch { throw new Error('job.hookUrl is not a URL'); }
  if (u.protocol !== 'http:' || !['127.0.0.1', 'localhost', '[::1]'].includes(u.hostname)) throw new Error('job.hookUrl must be an http address on this machine');
  job.hookUrl = u.href;
  return job;
}

/** The key file: owner-only (mode 600) and not empty. Returns the key. */
export function readKey(keyFile) {
  const st = statSync(keyFile);
  if (!st.isFile() || (st.mode & 0o077) !== 0) throw new Error('the key file must be a plain file with mode 600');
  const key = readFileSync(keyFile, 'utf8').trim();
  if (key.length < 8 || /\s/.test(key)) throw new Error('the key file is empty or malformed');
  return key;
}

/** The werkstatt MCP server and its bearer token (also the token of the hook endpoint), taken from the runner's MCP config file. */
export function readMcp(path) {
  const cfg = JSON.parse(readFileSync(path, 'utf8'))?.mcpServers?.werkstatt;
  const auth = cfg?.headers?.Authorization;
  if (cfg?.type !== 'http' || typeof cfg.url !== 'string' || typeof auth !== 'string') throw new Error('the MCP config has no http server "werkstatt"');
  return { server: { type: 'http', url: cfg.url, headers: { Authorization: auth } }, auth };
}

const cut = (s, n) => (typeof s === 'string' ? s.slice(0, n) : undefined);

/** Runs the job. deps (tests): query, fetch, env. Returns the exit code: 0 done, 3 budget reached, 1 error. */
export async function run(job, deps = {}) {
  const query = deps.query ?? (await import('@anthropic-ai/claude-agent-sdk')).query;
  const doFetch = deps.fetch ?? fetch;
  let key = '';
  const redact = (s) => (key ? s.split(key).join('[key]') : s);
  const post = async (body, auth) => {
    try {
      await doFetch(job.hookUrl, { method: 'POST', headers: { Authorization: auth, 'Content-Type': 'application/json' }, body: redact(JSON.stringify(body)), signal: AbortSignal.timeout(5000) });
    } catch { /* a lost event never stops the session */ }
  };
  let auth = '';
  const ended = async (reason) => post({ hook_event_name: 'SessionEnd', reason: cut(reason, 280) }, auth);
  let q, finished = false;
  const onSignal = () => { if (!finished) { finished = true; try { q?.close(); } catch { } ended('stopped by the owner').finally(() => process.exit(0)); } };
  try {
    key = readKey(job.keyFile);
    const mcp = readMcp(job.mcpConfig);
    auth = mcp.auth;
    if (!deps.query) { process.once('SIGTERM', onSignal); process.once('SIGINT', onSignal); }
    // one callback for every hook event: the input is cut to what the runner shows, never the transcript
    const forward = async (input) => {
      await post({
        hook_event_name: input.hook_event_name, tool_name: cut(input.tool_name, 80), tool_input: input.tool_input === undefined ? undefined : cutInput(input.tool_input),
        message: cut(input.message, 300), prompt: cut(input.prompt, 200), last_assistant_message: cut(input.last_assistant_message, 300), reason: cut(input.reason, 280),
      }, auth);
      return {};
    };
    const hooks = Object.fromEntries(HOOKS.filter((h) => h !== 'SessionEnd').map((h) => [h, [{ hooks: [forward] }]]));
    const options = {
      cwd: job.cwd, model: job.model, mcpServers: { werkstatt: mcp.server }, allowedTools: ALLOWED_TOOLS, permissionMode: 'default',
      maxTurns: MAX_TURNS, maxBudgetUsd: job.budgetUsd, settingSources: ['project'], hooks,
      env: { ...(deps.env ?? process.env), ANTHROPIC_API_KEY: key, CLAUDE_CODE_SUBPROCESS_ENV_SCRUB: '1', RUNNER_ANTHROPIC_KEY_FILE: undefined },
    };
    if (job.skillsDir) { options.additionalDirectories = [job.skillsDir]; options.skills = 'all'; }
    q = query({ prompt: job.prompt, options });
    let cost = 0, last = '';
    for await (const msg of q) {
      if (msg.type !== 'result') continue;
      cost = typeof msg.total_cost_usd === 'number' ? msg.total_cost_usd : cost;
      last = typeof msg.result === 'string' ? msg.result : last;
      const overBudget = cost >= job.budgetUsd || msg.subtype === 'error_max_budget_usd';
      await post({ hook_event_name: 'Stop', last_assistant_message: overBudget ? `budget reached (${cost.toFixed(2)} of ${job.budgetUsd} USD)` : cut(last, 300) }, auth);
      if (overBudget) {
        finished = true;
        try { q.close(); } catch { }
        await ended(`stopped: the budget of ${job.budgetUsd} USD is reached (cost ${cost.toFixed(2)} USD)`);
        return 3;
      }
      if (msg.is_error) { finished = true; await ended(`failed: ${msg.subtype ?? 'error'}`); return 1; }
    }
    finished = true;
    await ended(`done (cost ${cost.toFixed(2)} USD)`);
    return 0;
  } catch (e) {
    finished = true;
    await ended('failed: ' + (e instanceof Error ? e.message : 'unknown error'));
    return 1;
  }
}

// tool inputs are shown with at most 200 characters per field (the runner cuts again); only the fields the runner reads are kept
function cutInput(t) {
  if (t === null || typeof t !== 'object') return undefined;
  const out = {};
  for (const k of ['command', 'file_path', 'path', 'pattern', 'url', 'description']) if (typeof t[k] === 'string') out[k] = t[k].slice(0, 200);
  return out;
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  let job;
  try { job = parseJob(readFileSync(process.argv[2] ?? '', 'utf8')); } catch (e) { console.error('werkstatt-sdk: ' + (e instanceof Error ? e.message : 'bad job')); process.exit(2); }
  process.exit(await run(job));
}
