#!/usr/bin/env node
// Queries Loki for error and fatal logs in a time window and groups them by message template and exception type, with counts and first
// and last seen. Prints a table and can write a Markdown or JSON report. Anything that looks like a secret is redacted before it is
// printed. No dependencies; Node 20 or later.
//
//   node scripts/observability/loki-errors.mjs --url http://127.0.0.1:3100 --since 1h
//   node scripts/observability/loki-errors.mjs --url http://127.0.0.1:3001/api/datasources/proxy/uid/lari-loki --user admin:PASSWORD \
//        --since 6h --format md --out errors.md
//
// --url      Loki base URL, or a Grafana datasource proxy URL (then --user user:password or env OBS_BASIC_AUTH). Default env LOKI_URL or
//            http://127.0.0.1:3100
// --since    window such as 30m, 2h, 1d (default 1h); --from / --to accept ISO timestamps instead
// --service  service_name label (default lari-api)
// --levels   comma list of level label values (default error,fatal,Error,Fatal)
// --format   table (default), md or json;  --out FILE writes the report there (md/json) instead of stdout
// --limit    maximum lines to fetch (default 5000)
// Exit code: 0 when no errors were found, 1 when there are errors, 2 on usage or connection problems (so a harness can gate on it).
import fs from 'node:fs';
import { parseArgs } from 'node:util';

const { values: o } = parseArgs({
  options: {
    url: { type: 'string', default: process.env.LOKI_URL ?? 'http://127.0.0.1:3100' },
    since: { type: 'string', default: '1h' }, from: { type: 'string' }, to: { type: 'string' },
    service: { type: 'string', default: 'lari-api' }, levels: { type: 'string', default: 'error,fatal,Error,Fatal' },
    format: { type: 'string', default: 'table' }, out: { type: 'string' }, user: { type: 'string' }, limit: { type: 'string', default: '5000' },
    help: { type: 'boolean', short: 'h', default: false },
  },
});
if (o.help) {
  console.log('node scripts/observability/loki-errors.mjs --url URL --since 1h [--service lari-api] [--format table|md|json] [--out FILE] [--user user:pass]');
  process.exit(0);
}

const SECRET_PATTERNS = [
  [/\bsk-[A-Za-z0-9_-]{12,}/g, 'sk-***'],
  [/\beyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}/g, '[jwt]'],
  [/\b(Bearer|Basic)\s+[A-Za-z0-9._~+/=-]{12,}/gi, '$1 ***'],
  [/\b(mongodb(?:\+srv)?|postgres(?:ql)?|redis|amqp):\/\/[^\s/@:]+:[^\s@]+@/gi, '$1://***:***@'],
  [/\b(password|passwd|pwd|secret|apikey|api_key|access_token|token)(\s*[=:]\s*)[^\s"',;&]{4,}/gi, '$1$2***'],
  [/[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[a-z]{2,}/gi, '[email]'],
];
const redact = (text) => SECRET_PATTERNS.reduce((t, [re, to]) => t.replace(re, to), String(text ?? ''));

const base = o.url.replace(/\/$/, '');
const headers = {};
const auth = o.user ?? process.env.OBS_BASIC_AUTH;
if (auth) headers.authorization = 'Basic ' + Buffer.from(auth).toString('base64');

function window() {
  if (o.from) return { start: BigInt(Date.parse(o.from)) * 1000000n, end: BigInt(o.to ? Date.parse(o.to) : Date.now()) * 1000000n };
  const m = /^(\d+)([smhd])$/.exec(o.since);
  if (!m) { console.error('bad --since (use 30m, 2h, 1d)'); process.exit(2); }
  const end = BigInt(Date.now()) * 1000000n;
  return { start: end - BigInt(Number(m[1]) * { s: 1, m: 60, h: 3600, d: 86400 }[m[2]]) * 1000000000n, end };
}
const { start, end } = window();
const levelRe = o.levels.split(',').map((l) => l.trim()).filter(Boolean).join('|');
const query = `{service_name="${o.service}", level=~"${levelRe}"}`;
const maxLines = Number(o.limit);

const entries = [];
try {
  let cursor = start;
  while (entries.length < maxLines) {
    const u = new URL(base + '/loki/api/v1/query_range');
    for (const [k, v] of Object.entries({ query, start: String(cursor), end: String(end), limit: '5000', direction: 'forward' })) u.searchParams.set(k, v);
    const r = await fetch(u, { headers });
    if (!r.ok) throw new Error(`HTTP ${r.status}`);
    const batch = [];
    for (const s of (await r.json()).data.result) for (const [ts, line] of s.values) batch.push({ ts: BigInt(ts), line, stream: s.stream });
    if (!batch.length) break;
    batch.sort((a, b) => (a.ts < b.ts ? -1 : 1));
    entries.push(...batch);
    if (batch.length < 5000) break;
    cursor = batch.at(-1).ts + 1n;
  }
} catch (e) {
  console.error('Cannot query Loki: ' + e.message);
  process.exit(2);
}

const groups = new Map();
for (const e of entries) {
  let b;
  try { b = JSON.parse(e.line); } catch { b = { message: e.line }; }
  const template = b.template ?? b.message ?? '(no template)';
  const exType = /^([\w.]+(?:Exception|Error))\b/m.exec(b.exception ?? '')?.[1] ?? '';
  const key = `${template}\u0000${exType}`;
  const g = groups.get(key) ?? { template, exception: exType, level: e.stream.level ?? '', count: 0, first: e.ts, last: e.ts, sample: b.message ?? '', source: e.stream.source_context ?? '' };
  g.count++;
  if (e.ts < g.first) g.first = e.ts;
  if (e.ts > g.last) g.last = e.ts;
  groups.set(key, g);
}
const iso = (ns) => new Date(Number(ns / 1000000n)).toISOString();
const rows = [...groups.values()].sort((a, b) => b.count - a.count).map((g) => ({
  count: g.count, level: g.level, template: redact(g.template), exception: g.exception, source: g.source.split('.').slice(-2).join('.'),
  firstSeen: iso(g.first), lastSeen: iso(g.last), sample: redact(g.sample).slice(0, 200),
}));
const report = { service: o.service, query, from: iso(start), to: iso(end), totalLines: entries.length, groups: rows.length, rows };

let outText;
if (o.format === 'json') outText = JSON.stringify(report, null, 2);
else if (o.format === 'md') {
  outText = [`# Error logs of ${o.service}`, '', `Window: ${report.from} to ${report.to}  `, `Lines: ${report.totalLines}, distinct templates: ${rows.length}`, '',
    '| Count | Level | Template | Exception | First seen | Last seen |', '| ---: | --- | --- | --- | --- | --- |',
    ...rows.map((r) => `| ${r.count} | ${r.level} | ${r.template.replace(/\|/g, '\\|')} | ${r.exception} | ${r.firstSeen} | ${r.lastSeen} |`), ''].join('\n');
} else outText = null;

if (outText !== null) {
  if (o.out) { fs.writeFileSync(o.out, outText); console.error(`Report written to ${o.out}`); } else console.log(outText);
} else {
  console.log(`Error logs of ${o.service}, ${report.from} to ${report.to}: ${report.totalLines} lines, ${rows.length} distinct templates`);
  if (rows.length) console.table(rows.map((r) => ({ count: r.count, level: r.level, template: r.template.slice(0, 70), exception: r.exception, firstSeen: r.firstSeen, lastSeen: r.lastSeen })));
  else console.log('No error or fatal lines in the window.');
  if (o.out) { fs.writeFileSync(o.out, JSON.stringify(report, null, 2)); console.error(`JSON report written to ${o.out}`); }
}
process.exit(entries.length ? 1 : 0);
