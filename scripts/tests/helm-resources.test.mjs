// Source-level checks of the default resource requests and limits of both Helm charts (no Helm needed): every workload has requests and
// limits, requests do not exceed limits, the smaller profile stays below the defaults, the sums of the requests of the whole stack stay within
// the documented budget (60 percent of a 12 GiB VM and of 4 CPUs), the Neo4j heap and page cache fit inside the Neo4j limit, and the sizing page
// (docs/operations/resource-sizing.md) quotes the same totals. scripts/validate-l4ri-app.sh asserts that every rendered container has resources.
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';

const root = join(dirname(fileURLToPath(import.meta.url)), '..', '..');
const read = (path) => readFileSync(join(root, path), 'utf8');

// A minimal parser for the block-mapping values files: nested objects, scalars as strings; list items and block scalars are skipped.
function parse(text) {
  const rootObject = {};
  const stack = [{ indent: -1, node: rootObject }];
  let skipAbove = null;
  for (const raw of text.split(/\r?\n/)) {
    const trimmed = raw.trim();
    if (trimmed === '' || trimmed.startsWith('#')) continue;
    const indent = raw.length - raw.trimStart().length;
    if (skipAbove !== null) {
      if (indent > skipAbove) continue;
      skipAbove = null;
    }
    if (trimmed.startsWith('- ') || trimmed === '-') {
      skipAbove = indent - 1;
      continue;
    }
    const match = /^([A-Za-z0-9_.-]+):(?:\s+(.*?))?\s*$/.exec(trimmed);
    if (!match) continue;
    while (stack.length > 1 && stack[stack.length - 1].indent >= indent) stack.pop();
    const parent = stack[stack.length - 1].node;
    const value = (match[2] ?? '').replace(/\s+#.*$/, '');
    if (value === '' ) {
      parent[match[1]] = {};
      stack.push({ indent, node: parent[match[1]] });
    } else {
      parent[match[1]] = value.replace(/^["']|["']$/g, '');
      if (/^[|>]/.test(value)) skipAbove = indent;
    }
  }
  return rootObject;
}

function merge(base, over) {
  const out = { ...base };
  for (const [key, value] of Object.entries(over)) {
    out[key] = typeof value === 'object' && typeof out[key] === 'object' ? merge(out[key], value) : value;
  }
  return out;
}

const at = (object, path) => path.split('.').reduce((node, key) => (node === undefined ? undefined : node[key]), object);
const mem = (text) => {
  const m = /^(\d+(?:\.\d+)?)(Ki|Mi|Gi)?$/.exec(String(text));
  assert.ok(m, `not a memory quantity: ${text}`);
  return Number(m[1]) * { Ki: 1 / 1024, Mi: 1, Gi: 1024, undefined: 1 / 1024 / 1024 }[m[2]];
};
const cpu = (text) => {
  const m = /^(\d+(?:\.\d+)?)(m)?$/.exec(String(text));
  assert.ok(m, `not a CPU quantity: ${text}`);
  return m[2] ? Number(m[1]) : Number(m[1]) * 1000;
};

const app = parse(read('helm/l4ri-app/values.yaml'));
const small = merge(app, parse(read('helm/l4ri-app/values-examples/small.yaml')));
const infra = parse(read('helm/l4ri-infra/values.yaml'));
const infraLocal = merge(infra, parse(read('helm/l4ri-infra/values-local.yaml')));

const appWorkloads = {
  api: 'api.resources',
  web: 'web.resources',
  mongodb: 'mongodb.resources',
  'mongodb init': 'mongodb.init.resources',
  'mongodb backup': 'mongodb.backup.resources',
  redis: 'redis.resources',
  'redis event bus': 'redis.eventBus.resources',
  qdrant: 'qdrant.resources',
  neo4j: 'neo4j.resources',
  loki: 'observability.stack.loki.resources',
  prometheus: 'observability.stack.prometheus.resources',
  grafana: 'observability.stack.grafana.resources',
  tempo: 'observability.stack.tempo.resources',
  // Optional (off by default) and not part of the running stack the totals below sum.
  collector: 'observability.stack.collector.resources'
};
const infraWorkloads = {
  mongodb: 'mongodb.resources',
  redis: 'redis.resources',
  qdrant: 'qdrant.resources',
  kafka: 'kafka.resources',
  'object storage': 'objectStorage.resources'
};

function checkWorkloads(label, values, workloads) {
  for (const [name, path] of Object.entries(workloads)) {
    const resources = at(values, path);
    assert.ok(resources, `${label}: ${name} has no ${path}`);
    for (const field of ['requests.cpu', 'requests.memory', 'limits.cpu', 'limits.memory']) {
      assert.ok(at(resources, field), `${label}: ${name} has no ${path}.${field}`);
    }
    assert.ok(cpu(resources.requests.cpu) <= cpu(resources.limits.cpu), `${label}: ${name} CPU request above the limit`);
    assert.ok(mem(resources.requests.memory) <= mem(resources.limits.memory), `${label}: ${name} memory request above the limit`);
  }
}

test('every workload of l4ri-app has requests and limits, requests not above limits', () => {
  checkWorkloads('l4ri-app', app, appWorkloads);
});

test('every workload of l4ri-infra has requests and limits (the local profile merged), requests not above limits', () => {
  checkWorkloads('l4ri-infra', infra, infraWorkloads);
  checkWorkloads('l4ri-infra with values-local', infraLocal, infraWorkloads);
});

test('the small profile has requests and limits and stays at or below the defaults', () => {
  const names = ['api', 'web', 'mongodb', 'redis', 'qdrant', 'neo4j', 'loki', 'prometheus', 'grafana', 'tempo'];
  checkWorkloads('small', small, Object.fromEntries(names.map((name) => [name, appWorkloads[name]])));
  for (const name of names) {
    const defaults = at(app, appWorkloads[name]);
    const profile = at(small, appWorkloads[name]);
    for (const kind of ['requests', 'limits']) {
      assert.ok(cpu(profile[kind].cpu) <= cpu(defaults[kind].cpu), `small ${name} ${kind} CPU above the default`);
      assert.ok(mem(profile[kind].memory) <= mem(defaults[kind].memory), `small ${name} ${kind} memory above the default`);
    }
  }
});

// The budget: 12 GiB Docker host and a floor of 4 CPUs; the requests of the whole stack stay at or below 60 percent of both.
const budgetMemory = 0.6 * 12 * 1024;
const budgetCpu = 0.6 * 4 * 1000;
const running = ['api', 'web', 'mongodb', 'redis', 'qdrant', 'neo4j', 'loki', 'prometheus', 'grafana', 'tempo'];

function totals(replicated) {
  const sum = { requestsMemory: 0, requestsCpu: 0, limitsMemory: 0, limitsCpu: 0 };
  for (const name of running) {
    const key = replicated && name === 'redis' ? 'redis event bus' : name;
    const resources = at(app, appWorkloads[key]);
    const copies = replicated && (name === 'api' || name === 'web') ? 2 : 1;
    sum.requestsMemory += copies * mem(resources.requests.memory);
    sum.requestsCpu += copies * cpu(resources.requests.cpu);
    sum.limitsMemory += copies * mem(resources.limits.memory);
    sum.limitsCpu += copies * cpu(resources.limits.cpu);
  }
  return sum;
}

test('the request sums of the full stack stay within 60 percent of 12 GiB and of 4 CPUs, single replica and two replicas', () => {
  for (const [label, replicated] of [['single replica', false], ['two replicas', true]]) {
    const sum = totals(replicated);
    assert.ok(sum.requestsMemory <= budgetMemory, `${label}: ${sum.requestsMemory} Mi of memory requests above ${budgetMemory} Mi`);
    assert.ok(sum.requestsCpu <= budgetCpu, `${label}: ${sum.requestsCpu}m of CPU requests above ${budgetCpu}m`);
    // The limits are not reserved, but a whole stack at its limits should still fit a 12 GiB VM.
    assert.ok(sum.limitsMemory <= 12 * 1024, `${label}: ${sum.limitsMemory} Mi of memory limits above 12 GiB`);
  }
});

test('Neo4j heap and page cache fit inside the memory limit with room for the off-heap memory', () => {
  const heapMax = mem(at(app, 'neo4j.memory.heapMax').replace(/m$/, 'Mi').replace(/g$/, 'Gi'));
  const heapInitial = mem(at(app, 'neo4j.memory.heapInitial').replace(/m$/, 'Mi').replace(/g$/, 'Gi'));
  const pagecache = mem(at(app, 'neo4j.memory.pagecache').replace(/m$/, 'Mi').replace(/g$/, 'Gi'));
  const limit = mem(at(app, 'neo4j.resources.limits.memory'));
  assert.ok(limit >= 2048, 'the Neo4j limit is at least 2Gi');
  assert.ok(heapInitial <= heapMax);
  assert.ok(heapMax + pagecache + 400 <= limit, `heap ${heapMax} + page cache ${pagecache} + 400 Mi off-heap above the limit ${limit}`);
  assert.ok(heapMax + pagecache <= mem(at(app, 'neo4j.resources.requests.memory')) + 256, 'the request covers the configured memory');
});

test('the Qdrant limit is at least 2Gi in both charts and the API and MongoDB CPU limits are 2', () => {
  assert.ok(mem(at(app, 'qdrant.resources.limits.memory')) >= 2048);
  assert.ok(mem(at(infra, 'qdrant.resources.limits.memory')) >= 2048);
  assert.ok(mem(at(infraLocal, 'qdrant.resources.limits.memory')) >= 2048);
  assert.equal(cpu(at(app, 'api.resources.limits.cpu')), 2000);
  assert.equal(cpu(at(app, 'mongodb.resources.limits.cpu')), 2000);
});

test('the MongoDB WiredTiger cache fits inside the MongoDB limit, and the Redis limits stay above maxmemory', () => {
  assert.ok(Number(at(app, 'mongodb.wiredTigerCacheSizeGB')) * 1024 <= mem(at(app, 'mongodb.resources.limits.memory')) / 2);
  const maxmemory = (value) => mem(value.replace(/mb$/, 'Mi'));
  assert.ok(mem(at(app, 'redis.resources.limits.memory')) >= 1.5 * maxmemory(at(app, 'redis.maxmemory')));
  assert.ok(mem(at(app, 'redis.eventBus.resources.limits.memory')) >= 1.5 * maxmemory(at(app, 'redis.eventBus.maxmemory')));
});

test('the sizing page quotes the totals computed from the values', () => {
  const page = read('docs/operations/resource-sizing.md');
  const fmtMem = (mi) => `${Math.round(mi)} Mi`;
  const fmtCpu = (m) => `${Math.round(m)}m`;
  for (const replicated of [false, true]) {
    const sum = totals(replicated);
    const row = `| ${replicated ? 'Total, two API replicas' : 'Total, single replica'} | ${fmtCpu(sum.requestsCpu)} | ${fmtMem(sum.requestsMemory)} | ${fmtCpu(sum.limitsCpu)} | ${fmtMem(sum.limitsMemory)} |`;
    assert.ok(page.includes(row), `the sizing page has no row: ${row}`);
  }
});
