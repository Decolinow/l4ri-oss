#!/usr/bin/env node
// Audits the traces in a Tempo (or any server with the Tempo HTTP API): span names and counts per trace, attribute keys per span
// name, error spans, secret-like or oversized attribute values, the longest spans, and the model-call spans (one "chat <model>" span per
// model request: required GenAI and Lari attributes, usage on successful calls, a run span as parent, a hashed tenant, no prompt or
// response content unless content capture is on). No dependencies; Node 20 or later.
//
//   node scripts/observability/audit-traces.mjs --url http://127.0.0.1:3200 [--limit 200] [--since 1h] [--json]
//
// --url      Tempo base URL (the compose "tracing" profile publishes 127.0.0.1:3200). Default http://127.0.0.1:3200.
// --user     optional "user:password" for basic auth (or env OBS_BASIC_AUTH), for a Grafana datasource proxy URL.
// --limit    number of traces to fetch (default 200)
// --since    search window, for example 30m, 2h, 1d (default 1h)
// Exit code: 0 on pass, 1 when a check fails (secret-like attribute values, a raw tenant id or an incomplete model-call span), 2 on usage or connection errors.
import { parseArgs } from 'node:util';

const { values: opt } = parseArgs({
  options: {
    url: { type: 'string', default: 'http://127.0.0.1:3200' }, user: { type: 'string' }, limit: { type: 'string', default: '200' },
    since: { type: 'string', default: '1h' }, json: { type: 'boolean', default: false }, help: { type: 'boolean', short: 'h', default: false },
  },
});
if (opt.help) { console.log(fs_help()); process.exit(0); }
function fs_help() { return 'node scripts/observability/audit-traces.mjs --url http://127.0.0.1:3200 [--limit 200] [--since 1h] [--user user:pass] [--json]'; }

const headers = { accept: 'application/json' };
const auth = opt.user ?? process.env.OBS_BASIC_AUTH;
if (auth) headers.authorization = 'Basic ' + Buffer.from(auth).toString('base64');
const base = opt.url.replace(/\/$/, '');
const seconds = (s) => { const m = /^(\d+)([smhd])$/.exec(s); if (!m) { console.error('bad --since ' + s); process.exit(2); } return Number(m[1]) * { s: 1, m: 60, h: 3600, d: 86400 }[m[2]]; };

const SECRET = [/sk-[A-Za-z0-9_-]{16,}/, /eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}/, /Bearer\s+[A-Za-z0-9._~+/=-]{16,}/i,
  /[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[a-z]{2,}/i, /(password|secret|apikey|api_key|token)=\S+/i, /mongodb(\+srv)?:\/\/[^\s]*:[^\s@]+@/i];

async function get(path) {
  const r = await fetch(base + path, { headers });
  if (!r.ok) throw new Error(`${path}: HTTP ${r.status}`);
  return r.json();
}
const val = (v) => v.stringValue ?? v.intValue ?? v.doubleValue ?? v.boolValue ?? JSON.stringify(v);

let search;
try {
  const end = Math.floor(Date.now() / 1000);
  search = await get(`/api/search?limit=${opt.limit}&start=${end - seconds(opt.since)}&end=${end}`);
} catch (e) { console.error('Cannot query Tempo: ' + e.message); process.exit(2); }

const names = new Map(); // span name -> { count, kind, attrs:Set, maxAttrBytes, errors, maxDurMs }
// The run span has either name (LariDiagnostics.UseGenAiSpanNames).
const isRunSpan = (name) => name === 'AgentRun' || name.startsWith('invoke_agent ');
const perTrace = []; let secretHits = []; let total = 0;
const model = { spans: 0, errors: 0, withUsage: 0, withFirstToken: 0, withRetries: 0, contentCaptured: 0, providers: new Set(), models: new Set(), problems: [], warnings: [] };
const MODEL_REQUIRED = ['gen_ai.operation.name', 'gen_ai.provider.name', 'gen_ai.request.model', 'lari.agent.name', 'lari.tenant.hash'];
let runSpans = 0;
for (const t of search.traces ?? []) {
  let tr; try { tr = await get('/api/traces/' + t.traceID); } catch { continue; }
  let n = 0; const flat = [];
  for (const b of tr.batches ?? tr.resourceSpans ?? []) for (const ss of b.scopeSpans ?? b.instrumentationLibrarySpans ?? []) for (const sp of ss.spans ?? []) {
    n++; total++;
    const e = names.get(sp.name) ?? { count: 0, scope: ss.scope?.name ?? '', attrs: new Set(), maxAttrBytes: 0, errors: 0, maxDurMs: 0, events: 0 };
    e.count++;
    const dur = (Number(BigInt(sp.endTimeUnixNano) - BigInt(sp.startTimeUnixNano))) / 1e6;
    e.maxDurMs = Math.max(e.maxDurMs, dur);
    if (sp.status?.code === 2 || sp.status?.code === 'STATUS_CODE_ERROR') e.errors++;
    e.events += (sp.events ?? []).length;
    const attrMap = new Map(); flat.push({ id: sp.spanId, parent: sp.parentSpanId, name: sp.name, attrs: attrMap, events: (sp.events ?? []).map((ev) => ev.name), error: sp.status?.code === 2 || sp.status?.code === 'STATUS_CODE_ERROR' });
    for (const a of sp.attributes ?? []) {
      attrMap.set(a.key, val(a.value)); e.attrs.add(a.key); const v = String(val(a.value));
      e.maxAttrBytes = Math.max(e.maxAttrBytes, Buffer.byteLength(v));
      if (SECRET.some((re) => re.test(v))) secretHits.push(`${sp.name}: attribute ${a.key} looks like a secret or personal data`);
    }
    names.set(sp.name, e);
  }
  perTrace.push(n);
  const byId = new Map(flat.map((f) => [f.id, f]));
  for (const f of flat) {
    if (isRunSpan(f.name)) runSpans++;
    if (f.attrs.get('gen_ai.operation.name') !== 'chat') continue;
    model.spans++; if (f.error) model.errors++;
    model.providers.add(f.attrs.get('gen_ai.provider.name')); model.models.add(f.attrs.get('gen_ai.request.model'));
    for (const key of MODEL_REQUIRED) if (!f.attrs.has(key)) model.problems.push(`chat span without ${key}`);
    if (f.attrs.has('lari.tenant.hash') && !/^[0-9a-f]{12}$|^none$/.test(String(f.attrs.get('lari.tenant.hash')))) model.problems.push('lari.tenant.hash is not a 12 character hash (a raw tenant id?)');
    if (f.attrs.has('gen_ai.usage.input_tokens')) model.withUsage++; else if (!f.error) model.warnings.push('a successful chat span has no gen_ai.usage.input_tokens (the provider reported no usage)');
    if (f.attrs.has('lari.model.time_to_first_token_s')) model.withFirstToken++;
    if (f.attrs.has('lari.model.retries')) model.withRetries++;
    if (f.error && !f.events.includes('exception')) model.problems.push('an errored chat span has no exception event');
    if (f.events.some((ev) => ev === 'gen_ai.input' || ev === 'gen_ai.output')) model.contentCaptured++;
    const parent = byId.get(f.parent);
    if (!parent || !isRunSpan(parent.name)) model.warnings.push('a chat span is not a child of an AgentRun span');
  }
}
perTrace.sort((a, b) => a - b);
const pct = (p) => perTrace.length ? perTrace[Math.min(perTrace.length - 1, Math.floor(p * perTrace.length))] : 0;
const rows = [...names.entries()].sort((a, b) => b[1].count - a[1].count).map(([name, e]) => ({
  span: name, scope: e.scope, count: e.count, errors: e.errors, events: e.events, maxDurMs: Math.round(e.maxDurMs), maxAttrBytes: e.maxAttrBytes, attributes: [...e.attrs].sort().join(',') }));
if (runSpans > 0 && model.spans === 0) model.warnings.push(`${runSpans} AgentRun spans but no model-call (chat) span: no model was called, or the host runs a build without model-call telemetry`);
if (model.contentCaptured > 0) model.warnings.push(`${model.contentCaptured} chat spans carry prompt or response content (Lari:Observability:CaptureContent is on)`);
const modelReport = { spans: model.spans, errors: model.errors, withUsage: model.withUsage, withFirstToken: model.withFirstToken, withRetries: model.withRetries, providers: [...model.providers].sort(), models: [...model.models].sort(), problems: [...new Set(model.problems)], warnings: [...new Set(model.warnings)] };
const report = { traces: perTrace.length, spans: total, spansPerTrace: { p50: pct(0.5), p95: pct(0.95), max: perTrace.at(-1) ?? 0 }, spanNames: rows, modelCalls: modelReport, secretFindings: [...new Set(secretHits)] };
const failed = report.secretFindings.length > 0 || modelReport.problems.length > 0;
if (opt.json) console.log(JSON.stringify(report, null, 2));
else {
  console.log(`Traces: ${report.traces}  spans: ${total}  spans/trace p50=${pct(0.5)} p95=${pct(0.95)} max=${report.spansPerTrace.max}`);
  console.table(rows.map(({ attributes, ...r }) => r));
  for (const r of rows) console.log(`- ${r.span}: ${r.attributes || '(no attributes)'}`);
  console.log(`Model calls: ${modelReport.spans} chat spans (${modelReport.errors} errors, ${modelReport.withUsage} with token usage, ${modelReport.withFirstToken} with time to first token, ${modelReport.withRetries} retried); providers: ${modelReport.providers.join(', ') || '-'}; models: ${modelReport.models.join(', ') || '-'}`);
  for (const w of modelReport.warnings) console.log('WARN ' + w);
  console.log(modelReport.problems.length ? 'FAIL model-call spans:\n  ' + modelReport.problems.join('\n  ') : 'PASS model-call spans carry the required attributes');
  console.log(report.secretFindings.length ? 'FAIL secret/PII-like attribute values:\n  ' + report.secretFindings.join('\n  ') : 'PASS no secret-like attribute values');
}
process.exit(failed ? 1 : 0);
