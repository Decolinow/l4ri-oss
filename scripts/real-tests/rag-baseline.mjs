#!/usr/bin/env node
// Retrieval baseline of a TEST host: runs the quality suite and the keyword evaluation on the documentation and the Portuguese
// question sets, and writes one table with the commit, the embedding provider and the date.
//
//   node scripts/real-tests/rag-baseline.mjs --url <test host> [--out <folder>] [--options] [--chunking]
//
// Credentials come from the environment, as for run.mjs. --options also compares every optional search setting; --chunking repeats the Portuguese
// run with chunks of 300, 500 and 800 tokens, each with 0 and 50 tokens of overlap. Costs embeddings and
// chat calls; the host needs a durable keyword backend and a real embedding provider.
import { execFileSync, spawnSync } from 'node:child_process';
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { parseArgs } from 'node:util';

const here = dirname(fileURLToPath(import.meta.url));
const COLUMNS = ['hit1', 'hit5', 'mrr', 'sourceRecall5', 'factRecall5', 'p50Ms', 'p95Ms'];

export const RUNS = [
  { id: 'quality', args: ['--suite', 'quality'], env: {} },
  { id: 'keyword-en', args: ['--scenarios-dir', join(here, 'extra'), '--suite', 'keyword-eval'], env: { LARI_RAG_CORPUS: 'full', LARI_RAG_QUESTIONS: 'en' } },
  { id: 'keyword-pt', args: ['--scenarios-dir', join(here, 'extra'), '--suite', 'keyword-eval'], env: { LARI_RAG_QUESTIONS: 'pt' } }
];

/** The Portuguese questions once per chunk size and overlap: what the choice of the default chunking is read from. */
export const CHUNKING_RUNS = [300, 500, 800].flatMap((tokens) => [0, 50].map((overlap) => ({
  id: `chunks-${tokens}-overlap-${overlap}`,
  args: ['--scenarios-dir', join(here, 'extra'), '--suite', 'keyword-eval'],
  env: { LARI_RAG_QUESTIONS: 'pt', LARI_RAG_CHUNK_TOKENS: String(tokens), LARI_RAG_OVERLAP_TOKENS: String(overlap) }
})));

/** The Markdown of a baseline from the report.json of each run (null for a run that wrote none). */
export function baselineMarkdown({ commit, date, url, reports }) {
  const lines = ['# Retrieval baseline', '', `- Commit: ${commit}`, `- Date: ${date}`, `- Host: ${url}`, ''];
  for (const { id, report } of reports) {
    lines.push(`## ${id}`, '');
    if (!report) {
      lines.push('No report: the run failed before writing one.', '');
      continue;
    }
    lines.push(`Scenarios: ${report.totals.passed} passed, ${report.totals.failed} failed, ${report.totals.skipped} skipped.`, '');
    for (const scenario of report.scenarios) {
      const metrics = scenario.metrics ?? {};
      if (metrics.corpus) lines.push(`Embedding: ${metrics.corpus.embedding}; ${metrics.corpus.files} files, ${metrics.corpus.chunks} chunks, ${metrics.corpus.questions} questions.`, '');
      const rows = Object.entries(metrics).filter(([, value]) => value && typeof value.hit1 === 'number');
      if (rows.length) {
        lines.push(`| configuration | ${COLUMNS.join(' | ')} |`, `| --- |${' --- |'.repeat(COLUMNS.length)}`);
        for (const [name, value] of rows) lines.push(`| ${name} | ${COLUMNS.map((column) => value[column] ?? '').join(' | ')} |`);
        lines.push('');
      }
      if (metrics.matrix) lines.push(`### ${scenario.id}`, '', '```json', JSON.stringify(metrics.matrix, null, 1), '```', '');
    }
  }
  return lines.join('\n');
}

function main() {
  const { values } = parseArgs({
    options: { url: { type: 'string' }, out: { type: 'string' }, options: { type: 'boolean', default: false }, chunking: { type: 'boolean', default: false } }
  });
  const url = values.url ?? process.env.LARI_URL;
  if (!url) throw new Error('Give --url or LARI_URL: the test host to measure.');
  const date = new Date().toISOString();
  const out = resolve(values.out ?? join(here, 'reports', `baseline-${date.replace(/[:.]/g, '-')}`));
  mkdirSync(out, { recursive: true });
  const commit = execFileSync('git', ['rev-parse', 'HEAD'], { cwd: here, encoding: 'utf8' }).trim();
  const reports = (values.chunking ? [...RUNS, ...CHUNKING_RUNS] : RUNS).map(({ id, args, env }) => {
    const folder = join(out, id);
    spawnSync(process.execPath, [join(here, 'run.mjs'), '--url', url, '--report', folder, ...args], {
      stdio: 'inherit',
      env: { ...process.env, ...env, ...(values.options ? { LARI_RAG_OPTIONS: '1' } : {}) }
    });
    const file = join(folder, 'report.json');
    return { id, report: existsSync(file) ? JSON.parse(readFileSync(file, 'utf8')) : null };
  });
  writeFileSync(join(out, 'baseline.md'), baselineMarkdown({ commit, date, url, reports }));
  console.log(`Baseline written to ${join(out, 'baseline.md')}`);
  if (reports.some(({ report }) => !report || report.totals.failed > 0)) process.exitCode = 1;
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) main();
