#!/usr/bin/env node
// Reads the CSV written by monitor-resources.sh and prints, per container, the p50 / p95 / max CPU and memory, a recommended
// Kubernetes requests/limits table and a values.yaml snippet for helm/l4ri-app. No dependencies; Node 20 or later.
//
//   node scripts/observability/summarize-resources.mjs resources.csv [--json] [--request-headroom 0.2] [--limit-headroom 0.5]
//
// Rules (a starting point, not a guarantee; measure under the load you expect):
//   requests = p95 with 20% headroom (cpu rounded up to 10m, memory to 16Mi)
//   limits   = maximum with 50% headroom (cpu rounded up to 50m, memory to 32Mi), never below the request
// Services whose chart values live elsewhere (loki, prometheus, grafana, cadvisor, tempo) are listed but not put in the snippet.
import fs from 'node:fs';
import { parseArgs } from 'node:util';

const { values: opt, positionals } = parseArgs({
  allowPositionals: true,
  options: {
    json: { type: 'boolean', default: false },
    'request-headroom': { type: 'string', default: '0.2' },
    'limit-headroom': { type: 'string', default: '0.5' },
    help: { type: 'boolean', short: 'h', default: false },
  },
});
if (opt.help || positionals.length !== 1) {
  console.log('node scripts/observability/summarize-resources.mjs resources.csv [--json] [--request-headroom 0.2] [--limit-headroom 0.5]');
  process.exit(opt.help ? 0 : 2);
}
const reqHead = Number(opt['request-headroom']);
const limHead = Number(opt['limit-headroom']);

const text = fs.readFileSync(positionals[0], 'utf8').trim().split(/\r?\n/);
const header = text.shift().split(',');
const col = (name) => header.indexOf(name);
const iC = col('container'); const iCpu = col('cpu_percent'); const iMem = col('mem_usage_bytes'); const iLim = col('mem_limit_bytes');
if ([iC, iCpu, iMem].includes(-1)) { console.error('Not a monitor-resources.sh CSV (missing columns).'); process.exit(2); }

// "obstest-api-1" -> "api"; "lari-api-5d9c7-x2k4p/api" -> "api".
function serviceOf(container) {
  if (container.includes('/')) return container.split('/').pop();
  const parts = container.replace(/-\d+$/, '').split('-');
  return parts.length > 1 ? parts.slice(1).join('-') : parts[0];
}

const groups = new Map();
for (const line of text) {
  const f = line.split(',');
  if (f.length < 4) continue;
  const svc = serviceOf(f[iC]);
  const g = groups.get(svc) ?? { cpu: [], mem: [], memLimit: 0 };
  g.cpu.push(Number(f[iCpu]) / 100); // cores
  g.mem.push(Number(f[iMem]));
  g.memLimit = Math.max(g.memLimit, Number(f[iLim] ?? 0));
  groups.set(svc, g);
}

const pct = (arr, p) => {
  const s = [...arr].sort((a, b) => a - b);
  return s.length ? s[Math.min(s.length - 1, Math.ceil(p * s.length) - 1)] : 0;
};
const roundUp = (v, step) => Math.max(step, Math.ceil(v / step) * step);
const MiB = 1024 * 1024;
const fmtCpu = (cores) => `${Math.round(cores * 1000)}m`;
const fmtMem = (bytes) => `${Math.round(bytes / MiB)}Mi`;

const valuesKey = { api: 'api', frontend: 'web', web: 'web', mongo: 'mongodb', mongodb: 'mongodb', redis: 'redis', qdrant: 'qdrant', neo4j: 'neo4j' };
const notes = {
  neo4j: 'Neo4j: the memory limit must cover heap max + page cache + about 25% native overhead. Keep neo4j.memory.heapMax and pagecache below it (chart defaults 512m + 256m).',
  mongo: 'MongoDB: mongodb.wiredTigerCacheSizeGB should stay near half of the memory limit; the working set grows with the cache.',
  mongodb: 'MongoDB: mongodb.wiredTigerCacheSizeGB should stay near half of the memory limit; the working set grows with the cache.',
  qdrant: 'Qdrant: memory grows with indexed vectors (dimensions x points x 4 bytes plus HNSW). Re-measure after ingesting a realistic corpus.',
  redis: 'Redis: locks and cache only; redis.maxmemory (chart default 64mb) bounds it. Keep the limit above maxmemory plus overhead.',
  api: 'API: .NET adds GC headroom; a limit near the maximum risks OOM kills under bursts. Watch GC pause and thread pool queue on the Resources dashboard.',
};

const rows = [];
for (const [svc, g] of [...groups.entries()].sort()) {
  const cpuP95 = pct(g.cpu, 0.95); const cpuMax = Math.max(...g.cpu);
  const memP95 = pct(g.mem, 0.95); const memMax = Math.max(...g.mem);
  const reqCpu = roundUp(cpuP95 * (1 + reqHead), 0.01);
  const reqMem = roundUp(memP95 * (1 + reqHead), 16 * MiB);
  const limCpu = Math.max(reqCpu, roundUp(cpuMax * (1 + limHead), 0.05));
  const limMem = Math.max(reqMem, roundUp(memMax * (1 + limHead), 32 * MiB));
  rows.push({
    service: svc, samples: g.cpu.length,
    cpuP50: pct(g.cpu, 0.5), cpuP95, cpuMax, memP50: pct(g.mem, 0.5), memP95, memMax,
    request: { cpu: fmtCpu(reqCpu), memory: fmtMem(reqMem) }, limit: { cpu: fmtCpu(limCpu), memory: fmtMem(limMem) }, key: valuesKey[svc],
  });
}

if (opt.json) {
  console.log(JSON.stringify(rows, null, 2));
  process.exit(0);
}

console.log(`Resource summary of ${positionals[0]} (${text.length} samples)\n`);
console.table(rows.map((r) => ({
  service: r.service, samples: r.samples,
  'cpu p50': r.cpuP50.toFixed(3), 'cpu p95': r.cpuP95.toFixed(3), 'cpu max': r.cpuMax.toFixed(3),
  'mem p50': fmtMem(r.memP50), 'mem p95': fmtMem(r.memP95), 'mem max': fmtMem(r.memMax),
})));
console.log('CPU is in cores (1.0 = one full core). Memory is the working set reported by docker stats or kubectl top.\n');
console.log('RECOMMENDED Kubernetes requests and limits (p95 + ' + reqHead * 100 + '% for requests, max + ' + limHead * 100 + '% for limits):');
console.table(rows.map((r) => ({ service: r.service, 'request cpu': r.request.cpu, 'request memory': r.request.memory, 'limit cpu': r.limit.cpu, 'limit memory': r.limit.memory })));
for (const r of rows) if (notes[r.service]) console.log('- ' + notes[r.service]);

console.log('\n# values.yaml snippet for helm/l4ri-app (services without a chart key are skipped)');
for (const r of rows) {
  if (!r.key) continue;
  console.log(`${r.key}:`);
  console.log('  resources:');
  console.log('    requests:');
  console.log(`      cpu: ${r.request.cpu}`);
  console.log(`      memory: ${r.request.memory}`);
  console.log('    limits:');
  console.log(`      cpu: ${r.limit.cpu}`);
  console.log(`      memory: ${r.limit.memory}`);
}
const skipped = rows.filter((r) => !r.key).map((r) => r.service);
if (skipped.length) console.log(`# not in the snippet: ${skipped.join(', ')}`);
