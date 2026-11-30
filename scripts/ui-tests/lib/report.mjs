// The report of a UI run: report.md and report.json (the same shape as the API harness: header, totals, scenarios, findings) plus one JSON
// per scenario. Everything that leaves the process goes through the redactor of the API harness.
import { mkdirSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { totals } from '../../real-tests/lib/report.mjs';
import { clip, ms, redactor } from '../../real-tests/lib/util.mjs';

const cell = (text) => String(text ?? '').replace(/\|/g, '/').replace(/\r?\n/g, ' ');

/** The Markdown text of a report. Pure: the tests render a fixed result set with it. */
export function renderMarkdown(header, results, extra = {}) {
  const t = totals(results);
  const lines = [];
  lines.push('# Real UI validation report', '');
  lines.push(`- Web console: ${header.url}`);
  lines.push(`- API: ${header.api}`);
  lines.push(`- Started: ${header.startedAt}`);
  lines.push(`- Tenant: ${header.tenant}`);
  lines.push(`- Chat provider: ${header.provider ?? 'none'}${header.model ? ` (model ${header.model})` : ''}`);
  lines.push(`- Browser: ${header.headed ? 'headed' : 'headless'} Chrome; locale ${header.locale}`);
  lines.push('- Objects: transient `lari-ui-tmp-...` (removed at the end of every scenario and swept at the start of the next run)');
  lines.push(`- Suites: ${(header.suites ?? []).join(', ')}`);
  lines.push('');
  lines.push(`**${t.passed} passed, ${t.failed} failed, ${t.skipped} skipped, ${t.requiresRealProvider} requires-real-provider** (${t.total} scenarios). Model runs: ${t.runs}.`);
  lines.push('');
  lines.push('| Scenario | Status | Duration | Evidence |');
  lines.push('| --- | --- | --- | --- |');
  for (const r of results) {
    const evidence = [...Object.entries(r.evidence ?? {}).map(([key, values]) => `${key}: ${values.slice(0, 2).join(', ')}`), ...(r.artifacts ?? [])].join('; ');
    lines.push(`| ${r.id} | ${r.status} | ${ms(r.durationMs)} | ${cell(evidence)} |`);
  }
  lines.push('');
  for (const r of results) {
    lines.push(`## ${r.id}: ${r.title}`, '');
    lines.push(`Status: **${r.status}**${r.reason ? ` - ${cell(clip(r.reason, 400))}` : ''}`, '');
    if (r.checks.length > 0) {
      lines.push('| Check | Status | Detail |', '| --- | --- | --- |');
      for (const check of r.checks) lines.push(`| ${cell(check.name)} | ${check.status} | ${cell(check.detail)} |`);
      lines.push('');
    }
    for (const note of r.notes ?? []) lines.push(`- ${cell(note)}`);
    if ((r.notes ?? []).length > 0) lines.push('');
    for (const artifact of r.artifacts ?? []) lines.push(`- Artifact: \`${artifact}\``);
    if ((r.artifacts ?? []).length > 0) lines.push('');
  }
  if (extra.defects?.length) {
    lines.push('## Product defects observed (not counted as failures)', '');
    for (const item of extra.defects) lines.push(`- ${item}`);
    lines.push('');
  }
  if (extra.known?.length) {
    lines.push('## Known states (not failures)', '');
    for (const item of extra.known) lines.push(`- ${item}`);
    lines.push('');
  }
  if (extra.findings?.length) {
    lines.push('## Findings', '');
    for (const finding of extra.findings) lines.push(`- ${finding}`);
    lines.push('');
  }
  return lines.join('\n');
}

export function writeUiReports(dir, header, results, extra = {}) {
  mkdirSync(join(dir, 'scenarios'), { recursive: true });
  const known = [...new Set(results.flatMap((result) => result.known ?? []))];
  const defects = results.flatMap((result) => (result.defects ?? []).map((text) => `${result.id}: ${text}`));
  const merged = { ...extra, known, defects };
  writeFileSync(join(dir, 'report.json'), redactor.redact(JSON.stringify({ header, totals: totals(results), scenarios: results, ...merged }, null, 2)));
  for (const result of results) writeFileSync(join(dir, 'scenarios', `${result.id.replace(/[^a-z0-9._-]/gi, '_')}.json`), redactor.redact(JSON.stringify(result, null, 2)));
  writeFileSync(join(dir, 'report.md'), redactor.redact(renderMarkdown(header, results, merged)));
  return { markdown: join(dir, 'report.md'), json: join(dir, 'report.json') };
}
