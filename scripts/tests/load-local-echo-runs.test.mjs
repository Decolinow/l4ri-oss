// Tests of scripts/load-local-echo-runs.mjs against a mock host: argument parsing, percentiles, the creation and removal of the agent,
// one login for all workers, the counting of 429 answers and of failed runs.
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { createServer } from 'node:http';
import { dirname, join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { UsageError, parseArgs, percentile, runLoad } from '../load-local-echo-runs.mjs';

const script = join(dirname(fileURLToPath(import.meta.url)), '..', 'load-local-echo-runs.mjs');

test('parseArgs reads the options and rejects bad values', () => {
  const args = parseArgs(['--url', 'http://h', '--clients', '20', '--seconds', '30', '--agent', 'a', '--input', 'x', '--keep-agent']);
  assert.deepEqual(args, { clients: 20, seconds: 30, agent: 'a', input: 'x', keepAgent: true, help: false, url: 'http://h' });
  assert.equal(parseArgs([]).clients, 5);
  assert.throws(() => parseArgs(['--clients', '0']), UsageError);
  assert.throws(() => parseArgs(['--clients', '2.5']), UsageError);
  assert.throws(() => parseArgs(['--seconds', '0']), UsageError);
  assert.throws(() => parseArgs(['--clients']), UsageError);
  assert.throws(() => parseArgs(['--nope']), UsageError);
});

test('percentile is the nearest rank', () => {
  assert.equal(percentile([], 50), 0);
  assert.equal(percentile([5], 95), 5);
  const hundred = Array.from({ length: 100 }, (_, i) => i + 1);
  assert.equal(percentile(hundred, 50), 50);
  assert.equal(percentile(hundred, 95), 95);
  assert.equal(percentile([3, 1, 2], 100), 3);
});

test('--help prints the usage and exits 0; missing credentials exit 2 without printing them', () => {
  const help = spawnSync(process.execPath, [script, '--help'], { encoding: 'utf8' });
  assert.equal(help.status, 0);
  assert.match(help.stdout, /--clients N/);
  assert.match(help.stdout, /--seconds S/);
  assert.match(help.stdout, /--agent NAME/);
  const noCreds = spawnSync(process.execPath, [script, '--url', 'http://127.0.0.1:9'], { encoding: 'utf8', env: { PATH: process.env.PATH } });
  assert.equal(noCreds.status, 2);
  assert.match(noCreds.stderr, /LARI_TEST_USER/);
});

function mockHost({ rateLimitEvery = 0, failEvery = 0 } = {}) {
  const state = { logins: 0, starts: 0, created: [], deleted: [], agents: [], runs: new Map() };
  const server = createServer((req, res) => {
    const chunks = [];
    req.on('data', (c) => chunks.push(c));
    req.on('end', () => {
      const body = chunks.length ? JSON.parse(Buffer.concat(chunks).toString('utf8')) : undefined;
      const send = (status, json, headers = {}) => { res.writeHead(status, { 'Content-Type': 'application/json', ...headers }); res.end(json === undefined ? '' : JSON.stringify(json)); };
      const path = req.url.split('?')[0];
      if (req.method === 'POST' && path === '/api/auth/login') { state.logins++; return send(200, { accessToken: 'tok' }); }
      if (req.headers.authorization !== 'Bearer tok') return send(401, {});
      if (req.method === 'GET' && path === '/api/admin/agents') return send(200, state.agents);
      if (req.method === 'POST' && path === '/api/admin/agents') { state.created.push(body); state.agents.push({ id: 'a1', name: body.name }); return send(201, { id: 'a1' }); }
      if (req.method === 'DELETE' && path.startsWith('/api/admin/agents/')) { state.deleted.push(path); state.agents = []; return send(204); }
      if (req.method === 'POST' && path === '/api/lari/runs') {
        state.starts++;
        if (rateLimitEvery && state.starts % rateLimitEvery === 0) return send(429, {}, { 'Retry-After': '0' });
        const id = `r${state.starts}`;
        state.runs.set(id, failEvery && state.starts % failEvery === 0 ? 'RunFailed' : 'RunCompleted');
        return send(200, { runId: id, sessionId: `s${state.starts}` });
      }
      const events = /^\/api\/lari\/runs\/([^/]+)\/events$/.exec(path);
      if (req.method === 'GET' && events) return send(200, [{ type: state.runs.get(events[1]), sequence: 1 }]);
      return send(404, {});
    });
  });
  return new Promise((resolve) => server.listen(0, '127.0.0.1', () => resolve({ server, state, url: `http://127.0.0.1:${server.address().port}` })));
}

const credentials = { tenant: 'default', user: 'admin', password: 'p4ss-never-printed', input: 'load test' };

test('a load logs in once, creates and removes its agent and counts the runs', async () => {
  const { server, state, url } = await mockHost();
  try {
    const result = await runLoad({ url, ...credentials, clients: 4, seconds: 1 });
    assert.equal(state.logins, 1, 'one login for every worker');
    assert.equal(state.created.length, 1);
    assert.equal(state.created[0].chatClientName, 'local-echo');
    assert.deepEqual(state.deleted, ['/api/admin/agents/a1']);
    assert.ok(result.runs >= 4, `runs: ${result.runs}`);
    assert.equal(result.failures, 0);
    assert.equal(result.rateLimited, 0);
    assert.ok(result.p95 >= result.p50);
  } finally { server.close(); }
});

test('429 answers and failed runs are counted, and --keep-agent leaves the agent', async () => {
  const { server, state, url } = await mockHost({ rateLimitEvery: 3, failEvery: 4 });
  try {
    const result = await runLoad({ url, ...credentials, clients: 2, seconds: 1, keepAgent: true });
    assert.ok(result.rateLimited >= 1, `429: ${result.rateLimited}`);
    assert.ok(result.failures >= 1, `failures: ${result.failures}`);
    assert.deepEqual(state.deleted, []);
  } finally { server.close(); }
});

test('an explicit agent that does not exist stops the load', async () => {
  const { server, url } = await mockHost();
  try {
    await assert.rejects(() => runLoad({ url, ...credentials, clients: 1, seconds: 1, agent: 'nope' }), /does not exist/);
  } finally { server.close(); }
});
