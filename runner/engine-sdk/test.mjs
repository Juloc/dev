// Tests of the SDK engine with a stub for query() and a stub for fetch: no network, no real key. Run: ./run-tests.sh
import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdtempSync, writeFileSync, chmodSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { parseJob, readKey, run, DEFAULT_MODEL } from './werkstatt-sdk.mjs';

const FAKE_KEY = 'sk-ant-fake-key-for-tests-0001';
const dir = mkdtempSync(join(tmpdir(), 'sdk-test-'));
const keyFile = join(dir, 'key'); writeFileSync(keyFile, FAKE_KEY + '\n'); chmodSync(keyFile, 0o600);
const mcpConfig = join(dir, 'mcp.json');
writeFileSync(mcpConfig, JSON.stringify({ mcpServers: { werkstatt: { type: 'http', url: 'http://127.0.0.1:1/mcp/x', headers: { Authorization: 'Bearer tok' } } } }));
const base = { prompt: 'do it', cwd: dir, mcpConfig, keyFile, budgetUsd: 1, hookUrl: 'http://127.0.0.1:9/hook/x' };

test('job: valid job gets the default model', () => assert.equal(parseJob(JSON.stringify(base)).model, DEFAULT_MODEL));
test('job: refuses bad budget, model, paths and hook address', () => {
  for (const bad of [{ budgetUsd: 0 }, { budgetUsd: -1 }, { budgetUsd: 'x' }, { budgetUsd: 1e9 }, { model: 'gpt-4' }, { model: 'claude-x; rm' }, { cwd: 'rel' }, { cwd: '/a/../b' },
    { keyFile: '../k' }, { hookUrl: 'http://example.com/h' }, { hookUrl: 'https://127.0.0.1/h' }, { prompt: '' }, { prompt: 'a\0b' }])
    assert.throws(() => parseJob(JSON.stringify({ ...base, ...bad })), Error, JSON.stringify(bad));
  assert.throws(() => parseJob('[]')); assert.throws(() => parseJob('nope'));
});
test('key: refuses a key file that others can read', () => {
  const f = join(dir, 'loose'); writeFileSync(f, FAKE_KEY); chmodSync(f, 0o644);
  assert.throws(() => readKey(f), /mode 600/);
  assert.equal(readKey(keyFile), FAKE_KEY);
});

function harness(results) {
  const posts = []; let closed = false, seen;
  const fakeFetch = async (url, init) => { posts.push({ url, auth: init.headers.Authorization, body: init.body }); return { ok: true }; };
  const fakeQuery = ({ options }) => {
    seen = options;
    const gen = (async function* () {
      for (const r of results) { yield { type: 'assistant' }; yield { type: 'result', subtype: 'success', is_error: false, result: 'text', ...r }; }
    })();
    gen.close = () => { closed = true; };
    return gen;
  };
  return { posts, fakeFetch, fakeQuery, isClosed: () => closed, options: () => seen };
}

test('budget: stops when total_cost_usd reaches the budget and posts a clear stop event', async () => {
  const h = harness([{ total_cost_usd: 0.4 }, { total_cost_usd: 1.2 }, { total_cost_usd: 2.0 }]);
  const code = await run(parseJob(JSON.stringify(base)), { query: h.fakeQuery, fetch: h.fakeFetch, env: {} });
  assert.equal(code, 3); assert.ok(h.isClosed());
  const events = h.posts.map((p) => JSON.parse(p.body));
  assert.equal(events.filter((e) => e.hook_event_name === 'Stop').length, 2);   // the third result is never read
  const end = events.at(-1);
  assert.equal(end.hook_event_name, 'SessionEnd'); assert.match(end.reason, /budget of 1 USD is reached/);
  assert.ok(h.posts.every((p) => p.auth === 'Bearer tok'));
});
test('normal end: below the budget the session ends with done', async () => {
  const h = harness([{ total_cost_usd: 0.3 }]);
  assert.equal(await run(parseJob(JSON.stringify(base)), { query: h.fakeQuery, fetch: h.fakeFetch, env: {} }), 0);
  assert.match(JSON.parse(h.posts.at(-1).body).reason, /^done/);
});
test('options: werkstatt MCP over http, allowed, budget as SDK backstop, key only in env', async () => {
  const h = harness([{ total_cost_usd: 0.1 }]);
  await run(parseJob(JSON.stringify({ ...base, model: 'claude-opus-4-8' })), { query: h.fakeQuery, fetch: h.fakeFetch, env: { PATH: '/bin' } });
  const o = h.options();
  assert.equal(o.mcpServers.werkstatt.type, 'http'); assert.equal(o.mcpServers.werkstatt.headers.Authorization, 'Bearer tok');
  assert.ok(o.allowedTools.includes('mcp__werkstatt')); assert.equal(o.maxBudgetUsd, 1); assert.equal(o.model, 'claude-opus-4-8');
  assert.equal(o.env.ANTHROPIC_API_KEY, FAKE_KEY); assert.equal(o.env.RUNNER_ANTHROPIC_KEY_FILE, undefined);
  assert.equal(o.hooks.PreToolUse.length, 1);
});
test('key never leaves in an event, even when a tool prints it', async () => {
  const h = harness([{ total_cost_usd: 0.1, result: 'the key is ' + FAKE_KEY }]);
  const spy = ({ options }) => {
    const g = h.fakeQuery({ options });
    return { close: g.close, async *[Symbol.asyncIterator]() {
      await options.hooks.PostToolUse[0].hooks[0]({ hook_event_name: 'PostToolUse', tool_name: 'Bash', tool_input: { command: 'echo ' + FAKE_KEY } });
      for await (const m of g) yield m;
    } };
  };
  await run(parseJob(JSON.stringify(base)), { query: spy, fetch: h.fakeFetch, env: {} });
  assert.ok(h.posts.length >= 3);
  assert.ok(h.posts.every((p) => !p.body.includes(FAKE_KEY)));
  assert.ok(h.posts.some((p) => p.body.includes('[key]')));
});
test('error: a failing query posts a failed end and does not leak the key', async () => {
  const h = harness([]);
  const bad = () => { throw new Error('boom ' + FAKE_KEY); };
  assert.equal(await run(parseJob(JSON.stringify(base)), { query: bad, fetch: h.fakeFetch, env: {} }), 1);
  assert.match(h.posts.at(-1).body, /failed: boom \[key\]/);
});
test('no key file: the run fails before anything starts', async () => {
  const h = harness([{ total_cost_usd: 0 }]);
  assert.equal(await run({ ...parseJob(JSON.stringify(base)), keyFile: join(dir, 'missing') }, { query: h.fakeQuery, fetch: h.fakeFetch, env: {} }), 1);
  assert.equal(h.options(), undefined);
});
