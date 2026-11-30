// Assertion and reporting layer: a scenario records checks, evidence and usage; the reporter prints a console summary
// and writes one Markdown and one JSON report. Every string that leaves the process goes through the redactor.
import { mkdirSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { clip, errorMessage, ms, redactor } from './util.mjs';

export const PASSED = 'passed';
export const FAILED = 'failed';
export const SKIPPED = 'skipped';
export const REQUIRES_REAL = 'requires-real-provider';

/** Thrown by `t.skip` and `t.requiresRealProvider` to end a scenario early. */
export class EndScenario extends Error {
  constructor(status, reason) {
    super(reason);
    this.status = status;
  }
}

/** The object a scenario works with. */
export class Scenario {
  constructor(def, ctx) {
    this.def = def;
    this.ctx = ctx;
    this.checks = [];
    this.evidence = {};
    this.notes = [];
    this.usage = { tokens: 0, cost: 0, pricedCalls: 0, unpricedCalls: 0, runs: 0 };
    this.metrics = {};
    this.tables = [];
    this.startedAt = Date.now();
  }

  get offline() {
    return this.ctx.offline;
  }

  /** A soft check: recorded, the scenario goes on. Returns the condition so a caller can branch. */
  check(name, condition, detail) {
    this.checks.push({ name, status: condition ? PASSED : FAILED, detail: condition ? undefined : detail === undefined ? undefined : clip(detail, 600) });
    return Boolean(condition);
  }

  /** A hard check: a failure ends the scenario. */
  must(name, condition, detail) {
    if (!this.check(name, condition, detail)) throw new EndScenario(FAILED, `${name}${detail === undefined ? '' : ': ' + clip(detail, 400)}`);
  }

  /** A check that cannot be made here (a capability is missing): recorded, not a failure. */
  skipCheck(name, reason, status = SKIPPED) {
    this.checks.push({ name, status, detail: reason });
  }

  skip(reason) {
    throw new EndScenario(SKIPPED, reason);
  }

  requiresRealProvider(reason) {
    throw new EndScenario(REQUIRES_REAL, reason);
  }

  /** A check that needs a real model: with the offline provider it is recorded as requires-real-provider. */
  realCheck(name, condition, detail) {
    if (this.offline) return this.skipCheck(name, 'needs a real model (the offline local-echo provider cannot answer it)', REQUIRES_REAL);
    return this.check(name, condition, detail);
  }

  note(text) {
    this.notes.push(clip(text, 500));
  }

  /** Records ids a person can look up: run, session, action ids. */
  addEvidence(key, value) {
    if (value === undefined || value === null) return;
    if (key === 'sessionId') this.ctx.trackSession(value);
    const list = (this.evidence[key] ??= []);
    if (!list.includes(value)) list.push(value);
  }

  /** A table of the report (a benchmark matrix): a title, the column headers and the rows of cells. Rendered as a Markdown table in report.md and kept as data in the scenario JSON. */
  table(title, headers, rows) {
    this.tables.push({ title, headers, rows });
  }

  metric(key, value) {
    this.metrics[key] = value;
  }

  /** Adds the usage of a finished run (see usageOf) and remembers its ids. */
  addRun(result, usage) {
    this.addEvidence('runId', result.runId);
    this.addEvidence('sessionId', result.sessionId);
    if (usage) {
      this.usage.runs++;
      this.usage.tokens += usage.total;
      this.usage.cost += usage.cost;
      this.usage.pricedCalls += usage.priced;
      this.usage.unpricedCalls += usage.unpriced;
    }
  }

  result(status, reason) {
    const failed = this.checks.filter((check) => check.status === FAILED);
    const passed = this.checks.filter((check) => check.status === PASSED);
    const real = this.checks.filter((check) => check.status === REQUIRES_REAL);
    let final = status;
    if (!final) {
      if (failed.length > 0) final = FAILED;
      else if (passed.length > 0) final = PASSED;
      else if (real.length > 0) final = REQUIRES_REAL;
      else final = SKIPPED;
    }
    return {
      id: this.def.id,
      suite: this.def.suite,
      needs: this.def.needs ?? [],
      title: this.def.title,
      status: final,
      reason: reason ?? (final === FAILED ? failed.map((check) => check.name).join('; ') : undefined),
      durationMs: Date.now() - this.startedAt,
      checks: this.checks,
      checkCounts: { passed: passed.length, failed: failed.length, other: this.checks.length - passed.length - failed.length },
      evidence: this.evidence,
      usage: this.usage,
      metrics: this.metrics,
      tables: this.tables,
      notes: this.notes
    };
  }
}

export function failedResult(scenario, error) {
  return scenario.result(FAILED, clip(errorMessage(error), 800));
}

// ---- output --------------------------------------------------------------------------------------------------

const ICON = { [PASSED]: 'PASS', [FAILED]: 'FAIL', [SKIPPED]: 'SKIP', [REQUIRES_REAL]: 'REAL' };

export function printScenario(result) {
  const line = `${ICON[result.status] ?? result.status}  ${result.id.padEnd(34)} ${ms(result.durationMs).padStart(8)}${result.reason ? '  ' + clip(result.reason, 160) : ''}`;
  console.log(redactor.redact(line));
  if (result.status === FAILED) {
    for (const check of result.checks.filter((entry) => entry.status === FAILED)) {
      console.log(redactor.redact(`      - ${check.name}${check.detail ? ': ' + check.detail : ''}`));
    }
  }
}

export function totals(results) {
  const count = (status) => results.filter((result) => result.status === status).length;
  const usage = results.reduce((sum, result) => ({ tokens: sum.tokens + result.usage.tokens, cost: sum.cost + result.usage.cost, runs: sum.runs + result.usage.runs }), { tokens: 0, cost: 0, runs: 0 });
  return { passed: count(PASSED), failed: count(FAILED), skipped: count(SKIPPED), requiresRealProvider: count(REQUIRES_REAL), total: results.length, ...usage };
}

export function printSummary(header, results) {
  const t = totals(results);
  console.log('');
  console.log(`Result: ${t.passed} passed, ${t.failed} failed, ${t.skipped} skipped, ${t.requiresRealProvider} requires-real-provider (${t.total} scenarios)`);
  console.log(`Model usage: ${t.runs} runs, ${t.tokens} tokens, estimated cost ${t.cost.toFixed(6)} ${header.currency ?? 'USD'}`);
}

/** Writes report.md, report.json and one JSON per scenario into dir; returns the paths. */
export function writeReports(dir, header, results, extra = {}) {
  mkdirSync(join(dir, 'scenarios'), { recursive: true });
  const t = totals(results);
  const json = redactor.redact(JSON.stringify({ header, totals: t, scenarios: results, ...extra }, null, 2));
  writeFileSync(join(dir, 'report.json'), json);
  for (const result of results) {
    writeFileSync(join(dir, 'scenarios', `${result.id.replace(/[^a-z0-9._-]/gi, '_')}.json`), redactor.redact(JSON.stringify(result, null, 2)));
  }
  const lines = [];
  lines.push(`# Real-world validation report`, '');
  lines.push(`- Host: ${header.url}`);
  lines.push(`- Started: ${header.startedAt}`);
  lines.push(`- Tenant: ${header.tenant}`);
  lines.push(`- Chat provider: ${header.provider}${header.model ? ` (model ${header.model})` : ''}${header.offline ? ' - OFFLINE local-echo dry run, model-dependent checks are not exercised' : ''}`);
  lines.push(`- Configured providers: ${header.configuredProviders.join(', ') || 'none'}`);
  lines.push('- Objects: base data `lari-demo-...` (kept), transient `lari-demo-tmp-...` (removed at the end), persistence markers `lari-persist-...`');
  lines.push(`- RAG corpus: ${header.corpus ?? 'small'}; base data mode: ${header.fixtureMode ?? 'ensure'}, ${header.fixtureWrites ?? 0} writes to register it`);
  lines.push(`- Suites: ${header.suites.join(', ')}`);
  lines.push('');
  if (extra.fixtures?.length) {
    // The values that make two runs comparable: the ids and versions of the base data this run used.
    const used = extra.fixtures;
    lines.push('Base data used (Lari Docs Support Desk; the same objects every run):', '');
    lines.push('| Fixture | Name | Status | Id | Version | Hash | Detail |', '| --- | --- | --- | --- | --- | --- | --- |');
    for (const f of used) {
      const detail = f.kind === 'documents' ? `${f.documents ?? '?'} documents, ${f.ready ?? '?'} ready, ${f.chunks ?? '?'} chunks` : f.kind === 'collection' ? `${f.embeddingModule ?? '?'}, ${f.embeddingDimensions ?? '?'} dimensions` : f.reason ?? '';
      lines.push(`| ${f.key} | ${f.name} | ${f.status}${f.stale ? ' (stale)' : ''} | ${f.id ?? ''} | ${f.versionId ?? f.version ?? ''} | ${f.hash ?? ''} | ${String(detail).replace(/\|/g, '/')} |`);
    }
    lines.push('');
  }
  lines.push(`**${t.passed} passed, ${t.failed} failed, ${t.skipped} skipped, ${t.requiresRealProvider} requires-real-provider** (${t.total} scenarios). Model usage: ${t.runs} runs, ${t.tokens} tokens, estimated cost ${t.cost.toFixed(6)} USD.`);
  lines.push('');
  lines.push('| Scenario | Status | Duration | Tokens | Cost (USD) | Evidence |');
  lines.push('| --- | --- | --- | --- | --- | --- |');
  for (const r of results) {
    const evidence = Object.entries(r.evidence).map(([key, values]) => `${key}: ${values.slice(0, 3).join(', ')}${values.length > 3 ? ` (+${values.length - 3})` : ''}`).join('; ');
    lines.push(`| ${r.id} | ${r.status} | ${ms(r.durationMs)} | ${r.usage.tokens || ''} | ${r.usage.cost ? r.usage.cost.toFixed(6) : ''} | ${evidence} |`);
  }
  lines.push('');
  for (const r of results) {
    lines.push(`## ${r.id}: ${r.title}`, '');
    lines.push(`Status: **${r.status}**${r.reason ? ` - ${r.reason}` : ''}`, '');
    if (r.checks.length > 0) {
      lines.push('| Check | Status | Detail |', '| --- | --- | --- |');
      for (const check of r.checks) lines.push(`| ${check.name.replace(/\|/g, '/')} | ${check.status} | ${(check.detail ?? '').replace(/\|/g, '/').replace(/\n/g, ' ')} |`);
      lines.push('');
    }
    if (Object.keys(r.metrics).length > 0) {
      lines.push('Metrics:', '', '```json', JSON.stringify(r.metrics, null, 2), '```', '');
    }
    for (const table of r.tables ?? []) {
      const escape = (cell) => String(cell ?? '').split('|').join('/').split('\n').join(' ');
      lines.push(`**${table.title}**`, '', `| ${table.headers.map(escape).join(' | ')} |`, `| ${table.headers.map(() => '---').join(' | ')} |`);
      for (const row of table.rows) lines.push(`| ${row.map(escape).join(' | ')} |`);
      lines.push('');
    }
    for (const note of r.notes) lines.push(`- ${note}`);
    if (r.notes.length > 0) lines.push('');
  }
  if (extra.findings?.length) {
    lines.push('## Findings', '');
    for (const finding of extra.findings) lines.push(`- ${finding}`);
    lines.push('');
  }
  writeFileSync(join(dir, 'report.md'), redactor.redact(lines.join('\n')));
  return { markdown: join(dir, 'report.md'), json: join(dir, 'report.json') };
}
