#!/usr/bin/env node
// Concurrent load of `local-echo` runs against a Lari host (resource measurement). Logs in once with the test administrator, then
// starts N workers; each worker starts a run of an agent that uses the offline `local-echo` provider, follows it to its end and starts the next,
// until --seconds have passed. It costs nothing: no real model is called. Node 20 or later, built-ins only; it reads (never edits)
// scripts/real-tests/lib/client.mjs, runs.mjs and util.mjs.
//
//   LARI_TEST_USER=... LARI_TEST_PASSWORD=... node scripts/load-local-echo-runs.mjs --url http://localhost:8080 --clients 5 --seconds 600
//
// The host needs Lari__Providers__LocalEcho__Enabled=true and a run rate limit above the load (the k3d verification profile sets
// api.config.rateLimiting.runs.permitPerMinute: 600; the default is 30 runs per user per minute and the workers share one user).
// Prints runs, failures, 429 answers and the p50 and p95 latency (milliseconds from the start request to the terminal event).
import { pathToFileURL } from 'node:url';
import { ApiClient } from './real-tests/lib/client.mjs';
import { waitForRun } from './real-tests/lib/runs.mjs';
import { sleep } from './real-tests/lib/util.mjs';

export const USAGE = `Usage: node scripts/load-local-echo-runs.mjs --url <url> [--clients N] [--seconds S] [--agent NAME] [--input TEXT] [--keep-agent]

  --url <url>      Host to load (or LARI_URL). Required; there is no default. Use a test host.
  --clients N      Concurrent workers, 1 to 100 (default 5).
  --seconds S      Duration of the load in seconds, 1 to 86400 (default 60). Runs in flight at the end are allowed to finish.
  --agent NAME     Agent to run (it must use the local-echo provider). Default: the agent "lari-load-local-echo", which the tool
                   creates through the admin API when it is missing and deletes at the end unless --keep-agent is given.
  --input TEXT     Message of every run (default "load test").
  --keep-agent     Do not delete the agent the tool created.
  -h, --help       Show this text.

Environment: LARI_URL, LARI_TEST_USER, LARI_TEST_PASSWORD, LARI_TENANT (default "default"). The credentials are never printed.`;

export class UsageError extends Error {}

export function parseArgs(argv) {
  const args = { clients: 5, seconds: 60, agent: null, input: 'load test', keepAgent: false, help: false, url: null };
  const need = (index, name) => {
    if (index >= argv.length || argv[index].startsWith('--')) throw new UsageError(`${name} needs a value.`);
    return argv[index];
  };
  for (let i = 0; i < argv.length; i++) {
    const arg = argv[i];
    switch (arg) {
      case '-h': case '--help': args.help = true; break;
      case '--url': args.url = need(++i, arg); break;
      case '--clients': args.clients = Number(need(++i, arg)); break;
      case '--seconds': args.seconds = Number(need(++i, arg)); break;
      case '--agent': args.agent = need(++i, arg); break;
      case '--input': args.input = need(++i, arg); break;
      case '--keep-agent': args.keepAgent = true; break;
      default: throw new UsageError(`Unknown argument '${arg}'.`);
    }
  }
  if (!Number.isInteger(args.clients) || args.clients < 1 || args.clients > 100) throw new UsageError('--clients must be a whole number from 1 to 100.');
  if (!Number.isInteger(args.seconds) || args.seconds < 1 || args.seconds > 86_400) throw new UsageError('--seconds must be a whole number from 1 to 86400.');
  return args;
}

/** Nearest-rank percentile of a list of numbers (0 for an empty list). */
export function percentile(values, p) {
  if (values.length === 0) return 0;
  const sorted = [...values].sort((a, b) => a - b);
  return sorted[Math.max(0, Math.ceil((p / 100) * sorted.length) - 1)];
}

const AGENT_NAME = 'lari-load-local-echo';

async function ensureAgent(client, name, { explicit, keepAgent }) {
  const list = await client.get('/api/admin/agents', { expect: 200 });
  const existing = (list.json ?? []).find((agent) => agent.name === name);
  if (existing) return { name, created: false };
  if (explicit) throw new Error(`The agent '${name}' does not exist. Create it with the local-echo provider or omit --agent.`);
  await client.post('/api/admin/agents', {
    name, description: 'Created by scripts/load-local-echo-runs.mjs for a load run; safe to delete.', systemPrompt: 'Answer briefly.',
    chatClientName: 'local-echo', modelId: 'local-echo-1', temperature: 0.2, topP: 1.0, topK: 40, maxOutputTokens: 256,
    isEnabled: true, toolNames: [], knowledgeBases: [], tags: ['load'],
  }, { expect: [200, 201] });
  return { name, created: !keepAgent };
}

async function deleteAgent(client, name) {
  const list = await client.get('/api/admin/agents');
  const agent = (list.json ?? []).find((item) => item.name === name);
  if (agent?.id) await client.del(`/api/admin/agents/${agent.id}`);
}

/** Runs the load and returns { runs, failures, rateLimited, p50, p95, max, seconds }. */
export async function runLoad({ url, tenant, user, password, clients, seconds, agent, input, keepAgent = false, log = () => {} }) {
  const base = new ApiClient({ url, tenant, user, password });
  const token = await base.login();
  const target = await ensureAgent(base, agent ?? AGENT_NAME, { explicit: Boolean(agent), keepAgent });
  const deadline = Date.now() + seconds * 1000;
  const latencies = [];
  const stats = { runs: 0, failures: 0, rateLimited: 0 };
  const failureSamples = new Set();
  const root = url.replace(/\/+$/, '');

  async function worker() {
    // The token is shared (one login for the whole load: the login route is limited to 10 per minute); the client only reads events.
    const poller = new ApiClient({ url, tenant, user, password });
    poller.tokens = base.tokens;
    while (Date.now() < deadline) {
      const started = Date.now();
      let response;
      try {
        response = await fetch(`${root}/api/lari/runs`, {
          method: 'POST',
          headers: { 'Content-Type': 'application/json', Accept: 'application/json', Authorization: `Bearer ${token}` },
          body: JSON.stringify({ input, agentName: target.name }),
          signal: AbortSignal.timeout(60_000),
        });
      } catch (error) {
        stats.runs++; stats.failures++; failureSamples.add(`start: ${error.cause?.code ?? error.message}`);
        await sleep(500);
        continue;
      }
      if (response.status === 429) {
        stats.rateLimited++;
        const wait = Number(response.headers.get('retry-after')) * 1000 || 1000;
        await response.text();
        await sleep(Math.min(wait, 5_000));
        continue;
      }
      stats.runs++;
      const body = await response.json().catch(() => null);
      if (!response.ok || !body?.runId) {
        stats.failures++; failureSamples.add(`start answered HTTP ${response.status}`);
        await sleep(250);
        continue;
      }
      try {
        const result = await waitForRun(poller, body.runId, { timeoutMs: 120_000, intervalMs: 200 });
        if (result.state === 'Completed') latencies.push(Date.now() - started);
        else { stats.failures++; failureSamples.add(`run ended ${result.state}`); }
      } catch (error) {
        stats.failures++; failureSamples.add(`follow: ${error.message}`);
      }
    }
  }

  const began = Date.now();
  log(`Load: ${clients} client(s), ${seconds} s, agent '${target.name}' on ${root}`);
  try {
    await Promise.all(Array.from({ length: clients }, () => worker()));
  } finally {
    if (target.created) await deleteAgent(base, target.name).catch(() => {});
  }
  return {
    runs: stats.runs, failures: stats.failures, rateLimited: stats.rateLimited,
    p50: percentile(latencies, 50), p95: percentile(latencies, 95), max: latencies.length ? Math.max(...latencies) : 0,
    seconds: Math.round((Date.now() - began) / 1000), failureSamples: [...failureSamples].slice(0, 5),
  };
}

async function main() {
  let args;
  try {
    args = parseArgs(process.argv.slice(2));
  } catch (error) {
    if (error instanceof UsageError) { console.error(`Error: ${error.message}\n\n${USAGE}`); process.exit(2); }
    throw error;
  }
  if (args.help) { console.log(USAGE); return; }
  const url = args.url ?? process.env.LARI_URL;
  const user = process.env.LARI_TEST_USER;
  const password = process.env.LARI_TEST_PASSWORD;
  if (!url) { console.error(`Error: no host: pass --url or set LARI_URL (there is no default).\n\n${USAGE}`); process.exit(2); }
  if (!user || !password) { console.error('Error: set LARI_TEST_USER and LARI_TEST_PASSWORD (a dedicated test administrator).'); process.exit(2); }
  const result = await runLoad({
    url, user, password, tenant: process.env.LARI_TENANT || 'default', clients: args.clients, seconds: args.seconds,
    agent: args.agent, input: args.input, keepAgent: args.keepAgent, log: (line) => console.log(line),
  });
  console.log(`runs=${result.runs} failures=${result.failures} rate_limited_429=${result.rateLimited} p50_ms=${result.p50} p95_ms=${result.p95} max_ms=${result.max} seconds=${result.seconds}`);
  for (const sample of result.failureSamples) console.log(`failure sample: ${sample}`);
  process.exitCode = result.failures > 0 ? 1 : 0;
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  main().catch((error) => { console.error(`Error: ${error.message}`); process.exit(1); });
}
