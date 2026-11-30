#!/usr/bin/env node
// Telemetry quality audit of the logs in Loki: label cardinality, level distribution, volume, secret and personal-data patterns,
// correlation coverage, unstable message templates, probe noise and duplicate failures. Prints a PASS/WARN/FAIL table and exits 1 on
// any FAIL. No dependencies; Node 20 or later.
//
//   node scripts/observability/audit-logs.mjs --url http://127.0.0.1:3100 --since 1h [--service lari-api] [--json]
//
// --url       Loki base URL, or a Grafana datasource proxy such as http://127.0.0.1:3001/api/datasources/proxy/uid/lari-loki
//             (then give --user admin:PASSWORD or env OBS_BASIC_AUTH). Default http://127.0.0.1:3100 (or env LOKI_URL).
// --since     window: 15m, 2h, 1d (default 1h)
// --service   service_name label value (default lari-api)
// --max-lines at most this many lines are read (default 20000)
// --allow-labels comma list of index labels that are acceptable (default service_name,deployment_environment,level)
// The report never prints a matching secret: findings show the pattern name, the template and a count only.
import { parseArgs } from 'node:util';

const { values: o } = parseArgs({
  options: {
    url: { type: 'string', default: process.env.LOKI_URL ?? 'http://127.0.0.1:3100' },
    since: { type: 'string', default: '1h' },
    service: { type: 'string', default: 'lari-api' },
    user: { type: 'string' },
    json: { type: 'boolean', default: false },
    'max-lines': { type: 'string', default: '20000' },
    'allow-labels': { type: 'string', default: 'service_name,deployment_environment,level' },
    help: { type: 'boolean', short: 'h', default: false },
  },
});
if (o.help) {
  console.log('node scripts/observability/audit-logs.mjs --url URL --since 1h [--service lari-api] [--user user:pass] [--json]');
  process.exit(0);
}

const base = o.url.replace(/\/$/, '');
const headers = {};
const auth = o.user ?? process.env.OBS_BASIC_AUTH;
if (auth) headers.authorization = 'Basic ' + Buffer.from(auth).toString('base64');
const m = /^(\d+)([smhd])$/.exec(o.since);
if (!m) {
  console.error('bad --since');
  process.exit(2);
}
const endNs = BigInt(Date.now()) * 1000000n;
const startNs = endNs - BigInt(Number(m[1]) * { s: 1, m: 60, h: 3600, d: 86400 }[m[2]]) * 1000000000n;
const windowMin = Number(m[1]) * { s: 1 / 60, m: 1, h: 60, d: 1440 }[m[2]];
const maxLines = Number(o['max-lines']);

async function get(path, params = {}) {
  const u = new URL(base + path);
  for (const [k, v] of Object.entries(params)) u.searchParams.set(k, v);
  const r = await fetch(u, { headers });
  if (!r.ok) throw new Error(`${path}: HTTP ${r.status}`);
  return r.json();
}

const PATTERNS = {
  'API key (sk-...)': /\bsk-[A-Za-z0-9_-]{16,}/,
  JWT: /\beyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}/,
  'Bearer/Basic credential': /\b(Bearer|Basic)\s+[A-Za-z0-9._~+/=-]{16,}/,
  'e-mail address': /[A-Za-z0-9._%+-]+@(?!example\.(test|invalid|com))[A-Za-z0-9.-]+\.[a-z]{2,}/i,
  'password/secret/token key=value': /\b(password|passwd|pwd|secret|apikey|api_key|access_token|token)\s*[=:]\s*(?!\[?(redacted|\*+)|"?\*)[^\s"',;&]{6,}/i,
  'connection string with credentials': /\b(mongodb(\+srv)?|postgres(ql)?|redis|amqp):\/\/[^\s/@:]+:[^\s@]+@/i,
  'private key': /-----BEGIN [A-Z ]*PRIVATE KEY-----/,
  CPF: /\b\d{3}\.\d{3}\.\d{3}-\d{2}\b/,
  'payment card number (Luhn valid)': /\b(?:\d[ -]?){15,16}\b/g,
};

const luhn = (digits) => {
  let sum = 0;
  for (let i = 0; i < digits.length; i++) {
    let d = Number(digits[digits.length - 1 - i]);
    if (i % 2 === 1) { d *= 2; if (d > 9) d -= 9; }
    sum += d;
  }
  return sum % 10 === 0;
};
const matches = (name, re, text) => {
  if (!name.startsWith('payment card')) return re.test(text);
  for (const c of text.matchAll(re)) {
    const d = c[0].replace(/[^0-9]/g, '');
    if (!/^(\d)\1+$/.test(d) && luhn(d)) return true;
  }
  return false;
};

const results = [];
const add = (area, name, status, detail) => results.push({ area, check: name, status, detail });
let labelNames;
let series;
const lines = [];
try {
  labelNames = (await get('/loki/api/v1/labels', { start: String(startNs), end: String(endNs) })).data;
  series = (await get('/loki/api/v1/series', { match: `{service_name="${o.service}"}`, start: String(startNs), end: String(endNs) })).data;
  let cursor = startNs;
  while (lines.length < maxLines) {
    const j = await get('/loki/api/v1/query_range', {
      query: `{service_name="${o.service}"}`, start: String(cursor), end: String(endNs), limit: '5000', direction: 'forward',
    });
    const batch = [];
    for (const s of j.data.result) for (const [ts, line] of s.values) batch.push({ ts: BigInt(ts), line, stream: s.stream });
    if (!batch.length) break;
    batch.sort((a, b) => (a.ts < b.ts ? -1 : 1));
    lines.push(...batch);
    const last = batch.at(-1).ts;
    if (batch.length < 5000 || last + 1n >= endNs) break;
    cursor = last + 1n;
  }
} catch (e) {
  console.error('Cannot query Loki: ' + e.message);
  process.exit(2);
}
if (!lines.length) {
  console.error(`No lines for service_name="${o.service}" in the last ${o.since}.`);
  process.exit(2);
}

const parsed = lines.map((l) => {
  let b;
  try { b = JSON.parse(l.line); } catch { b = { message: l.line, template: l.line, unparsed: true }; }
  return { ...l, b, level: l.stream.level ?? 'unknown' };
});
const total = parsed.length;
const bytes = parsed.reduce((n, p) => n + Buffer.byteLength(p.line), 0);

// 1. Labels
const allowed = new Set(o['allow-labels'].split(','));
const extra = labelNames.filter((l) => !allowed.has(l) && l !== '__stream_shard__');
add('labels', 'only low-cardinality index labels', extra.length ? 'FAIL' : 'PASS', extra.length ? `unexpected labels: ${extra.join(', ')}` : `labels: ${labelNames.join(', ')}`);
add('labels', 'stream count', series.length > 50 ? 'FAIL' : series.length > 20 ? 'WARN' : 'PASS', `${series.length} streams in the window`);
const perLabel = {};
for (const s of series) for (const [k, v] of Object.entries(s)) (perLabel[k] ??= new Set()).add(v);
for (const [k, set] of Object.entries(perLabel)) if (set.size > 12 && k !== 'service_name') add('labels', `values of label ${k}`, 'FAIL', `${set.size} distinct values`);

// 2. Levels
const levels = {};
for (const p of parsed) levels[p.level] = (levels[p.level] ?? 0) + 1;
const errRatio = ((levels.error ?? 0) + (levels.fatal ?? 0)) / total;
add('levels', 'level distribution', 'INFO', Object.entries(levels).map(([k, v]) => `${k}=${v}`).join(' '));
add('levels', 'error share of all lines', errRatio > 0.05 ? 'WARN' : 'PASS', `${(errRatio * 100).toFixed(1)}%`);
const dbg = (levels.debug ?? 0) + (levels.trace ?? 0) + (levels.verbose ?? 0);
add('levels', 'debug/trace lines shipped', dbg ? 'WARN' : 'PASS', `${dbg} lines (Debug content should not ship at the default level)`);

// 3. Volume
add('volume', 'lines and bytes', 'INFO', `${total} lines, ${(bytes / 1024).toFixed(1)} KiB, avg ${(bytes / total).toFixed(0)} B/line, ${(total / windowMin).toFixed(1)} lines/min over the window`);
const byTemplate = new Map();
for (const p of parsed) {
  const t = p.b.template ?? p.b.message ?? '?';
  const e = byTemplate.get(t) ?? { n: 0, level: p.level, bytes: 0 };
  e.n++;
  e.bytes += Buffer.byteLength(p.line);
  byTemplate.set(t, e);
}
const top = [...byTemplate.entries()].sort((a, b) => b[1].n - a[1].n);
add('volume', 'top template share', top[0][1].n / total > 0.4 ? 'WARN' : 'PASS', `"${top[0][0].slice(0, 70)}" is ${((100 * top[0][1].n) / total).toFixed(0)}% of lines`);
const probe = parsed.filter((p) => /^\/(health|metrics)/.test(String(p.b.RequestPath ?? '')) || /GET \/(health|metrics)/.test(p.b.message ?? '')).length;
add('volume', 'probe and scrape noise', probe > total * 0.1 ? 'FAIL' : probe ? 'WARN' : 'PASS', `${probe} lines come from /health or /metrics requests`);

// 4. Secrets and personal data (scan the whole line: message, exception and every property; never print the match)
const hits = new Map();
for (const p of parsed) {
  for (const [name, re] of Object.entries(PATTERNS)) {
    if (matches(name, re, p.line)) {
      const k = name + ' | ' + (p.b.template ?? '').slice(0, 80);
      hits.set(k, (hits.get(k) ?? 0) + 1);
    }
  }
}
add('redaction', 'secret and personal-data patterns', hits.size ? 'FAIL' : 'PASS',
  hits.size ? [...hits].map(([k, n]) => `${k} x${n}`).join('; ') : `${Object.keys(PATTERNS).length} patterns, no match in ${total} lines`);

// 5. Correlation
const runtime = parsed.filter((p) => String(p.stream.source_context ?? '').startsWith('Lari.AI.Runtime.Agents'));
const withTrace = runtime.filter((p) => p.stream.trace_id).length;
const withRun = runtime.filter((p) => p.b.run_id).length;
const hasTenant = runtime.filter((p) => p.stream.tenant_id || p.b.tenant_id).length;
if (runtime.length) {
  add('correlation', 'runtime lines with trace id', withTrace === runtime.length ? 'PASS' : 'WARN', `${withTrace}/${runtime.length}`);
  add('correlation', 'runtime lines with run id', withRun === runtime.length ? 'PASS' : 'WARN', `${withRun}/${runtime.length}`);
  add('correlation', 'runtime lines with tenant', hasTenant === runtime.length ? 'PASS' : 'WARN', `${hasTenant}/${runtime.length}`);
}
const names = new Set(parsed.flatMap((p) => Object.keys(p.b)).filter((k) => /^run_?id$/i.test(k) || /^tenant_?id$/i.test(k)));
add('correlation', 'consistent field names', names.size > 2 ? 'WARN' : 'PASS', `run/tenant field spellings seen: ${[...names].sort().join(', ')}`);

// 6. Template stability
const unstable = top.filter(([t]) => /\b[0-9a-f]{8}-[0-9a-f]{4}-|\b\d{5,}\b/i.test(t));
add('templates', 'no ids or long numbers inside templates', unstable.length ? 'FAIL' : 'PASS',
  unstable.length ? unstable.slice(0, 3).map(([t]) => t.slice(0, 70)).join(' | ') : `${byTemplate.size} distinct templates`);
const unparsed = parsed.filter((p) => p.b.unparsed).length;
add('templates', 'lines are structured JSON', unparsed ? 'WARN' : 'PASS', `${unparsed} unparsed lines`);

// 7. Duplicate failures: one run with more than one error line
const errByRun = new Map();
for (const p of parsed.filter((q) => ['error', 'fatal'].includes(q.level))) {
  const r = p.b.run_id;
  if (r) errByRun.set(r, (errByRun.get(r) ?? 0) + 1);
}
const dupRuns = [...errByRun.values()].filter((n) => n > 1).length;
add('duplicates', 'runs with several error lines', dupRuns ? 'WARN' : 'PASS', `${dupRuns} of ${errByRun.size} failing runs log more than one error`);
const redundant = parsed.filter((p) => 'service.version' in p.b || 'deployment.environment' in p.b).length;
add('volume', 'resource attributes repeated in every body', redundant > total / 2 ? 'WARN' : 'PASS', `${redundant}/${total} lines repeat service.version and deployment.environment`);

const failed = results.some((r) => r.status === 'FAIL');
if (o.json) {
  console.log(JSON.stringify({ service: o.service, since: o.since, lines: total, bytes, results, topTemplates: top.slice(0, 10).map(([t, e]) => ({ template: t, ...e })) }, null, 2));
} else {
  console.table(results);
  console.log('Top templates:');
  for (const [t, e] of top.slice(0, 8)) console.log(`  ${String(e.n).padStart(6)}  ${e.level.padEnd(6)} ${t.slice(0, 110)}`);
  console.log(failed ? 'RESULT: FAIL' : 'RESULT: PASS (warnings are findings to review)');
}
process.exit(failed ? 1 : 0);
