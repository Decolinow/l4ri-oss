// The retrieval-quality report of the memory search: precision@k, recall@k and MRR per ranking strategy and per language, computed from the
// ranked lists the strategy matrix collected, rendered as Markdown and JSON. The metric functions are pure (no network, no file system); only
// `writeRetrievalReport` touches the disk. Unit-tested in scripts/tests/real-tests-memory-search.test.mjs.
//
// THRESHOLDS. No floor is built in: how good a strategy must be depends on the embedding model and the full-text language of the host, so the
// numbers are measured by the owner on the real host and written into the configuration (LARI_MEMORY_QUALITY_THRESHOLDS, inline JSON or a
// path to a JSON file). A cell without a threshold is reported as "measured-by-owner", never as passed.
import { mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { dedupeRanked, hitAtK, markdownTable, precisionAtK, recallAtK, reciprocalRank, round } from './metrics.mjs';

/** The metrics that can carry a threshold, with their label. */
export const REPORT_METRICS = [['precision', 'precision@k'], ['recall', 'recall@k'], ['mrr', 'MRR'], ['hit', 'hit@k']];

/** The cut-off k of the report (LARI_MEMORY_QUALITY_K, default 5, at most 20: the largest result list). */
export function cutoffFrom(value, fallback = 5) {
  const k = Number(value);
  return Number.isInteger(k) && k >= 1 && k <= 20 ? k : fallback;
}

/**
 * The metrics of one query: `ranked` is a list of memory keys (best first; a key twice counts once), `gold` the relevant keys.
 * Returns { precision, recall, rr, hit } at `k`.
 */
export function queryMetrics(ranked, gold, k = 5) {
  const list = dedupeRanked(ranked);
  return { precision: precisionAtK(list, gold, k), recall: recallAtK(list, gold, k), rr: reciprocalRank(list, gold), hit: hitAtK(list, gold, k) };
}

/** The mean of the per-query metrics of one cell: { n, precision, recall, mrr, hit } (all 0 for no query). */
export function aggregateCell(perQuery, k = 5) {
  const metrics = perQuery.map((entry) => queryMetrics(entry.ranked, entry.gold, k));
  const n = metrics.length;
  const mean = (pick) => (n === 0 ? 0 : metrics.reduce((sum, entry) => sum + pick(entry), 0) / n);
  return { n, precision: mean((m) => m.precision), recall: mean((m) => m.recall), mrr: mean((m) => m.rr), hit: mean((m) => m.hit) };
}

/**
 * Builds the report from the matrix results. `rows` is a list of `{ strategy, language, requested?, resolved?, skipped?, queries: [{ id, kind, ranked, gold }] }`:
 * `resolved` is the strategy the host says it ran (from the audit entry of a search), `skipped` a reason when the row could not be measured.
 * A row that ran a strategy other than the one it names is flagged `degraded` and is NOT counted as a measurement of the named strategy.
 * Returns { k, generatedAt, languages, strategies, cells, skipped, degraded } with one cell per measured (strategy, language).
 */
export function buildRetrievalReport(rows, { k = 5, generatedAt = new Date().toISOString() } = {}) {
  const cells = [];
  const skipped = [];
  const degraded = [];
  for (const row of rows) {
    if (row.skipped) {
      skipped.push({ strategy: row.strategy, language: row.language, reason: row.skipped });
      continue;
    }
    if (row.resolved && row.requested && row.resolved !== row.requested) {
      degraded.push({ strategy: row.strategy, language: row.language, requested: row.requested, resolved: row.resolved });
      continue;
    }
    const perQuery = row.queries.map((query) => ({ id: query.id, kind: query.kind, ...queryMetrics(query.ranked, query.gold, k) }));
    const cell = { strategy: row.strategy, language: row.language, ...aggregateCell(row.queries, k), resolved: row.resolved ?? null, perQuery };
    const kinds = {};
    for (const kind of new Set(row.queries.map((query) => query.kind))) kinds[kind] = aggregateCell(row.queries.filter((query) => query.kind === kind), k);
    cell.byKind = kinds;
    cells.push(cell);
  }
  const strategies = [...new Set(rows.map((row) => row.strategy))];
  const languages = [...new Set(rows.map((row) => row.language))];
  return { k, generatedAt, languages, strategies, cells, skipped, degraded };
}

// ---- thresholds ------------------------------------------------------------------------------------------------------------------

/**
 * Reads the thresholds from a text: a JSON object `{ "<language or *>": { "<strategy or *>": { "mrr": 0.5, "precision": 0.2, "recall": 0.6, "hit": 0.7 } } }`.
 * Returns { thresholds } (possibly empty) or { error }. Values must be numbers from 0 to 1; an unknown metric name is an error (a typo would
 * otherwise turn a guard off silently).
 */
export function parseThresholds(text) {
  if (text === undefined || text === null || String(text).trim() === '') return { thresholds: {} };
  let parsed;
  try {
    parsed = JSON.parse(String(text));
  } catch {
    return { error: 'the thresholds are not valid JSON' };
  }
  if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) return { error: 'the thresholds must be a JSON object keyed by language' };
  const names = new Set(REPORT_METRICS.map(([name]) => name));
  for (const [language, byStrategy] of Object.entries(parsed)) {
    if (!byStrategy || typeof byStrategy !== 'object' || Array.isArray(byStrategy)) return { error: `the thresholds of '${language}' must be an object keyed by strategy` };
    for (const [strategy, metrics] of Object.entries(byStrategy)) {
      if (!metrics || typeof metrics !== 'object' || Array.isArray(metrics)) return { error: `the thresholds of '${language}' / '${strategy}' must be an object of metrics` };
      for (const [metric, value] of Object.entries(metrics)) {
        if (!names.has(metric)) return { error: `unknown metric '${metric}' for '${language}' / '${strategy}' (known: ${[...names].join(', ')})` };
        if (typeof value !== 'number' || !(value >= 0 && value <= 1)) return { error: `the threshold ${metric} of '${language}' / '${strategy}' must be a number from 0 to 1` };
      }
    }
  }
  return { thresholds: parsed };
}

/** Loads the thresholds from the environment value: JSON inline when it starts with `{`, else a path to a JSON file. Never throws. */
export function loadThresholds(value, read = (path) => readFileSync(path, 'utf8')) {
  const text = String(value ?? '').trim();
  if (text === '') return { thresholds: {} };
  if (text.startsWith('{')) return parseThresholds(text);
  try {
    return parseThresholds(read(text));
  } catch {
    return { error: `the thresholds file '${text}' could not be read` };
  }
}

/** The metrics a cell is bound to: the entry of its language and strategy, with `*` as a wildcard on either level (the exact entry wins). */
export function thresholdsFor(thresholds, language, strategy) {
  const merged = {};
  for (const byStrategy of [thresholds?.['*'], thresholds?.[language]]) {
    if (!byStrategy) continue;
    Object.assign(merged, byStrategy['*'] ?? {}, byStrategy[strategy] ?? {});
  }
  return merged;
}

/**
 * Checks every measured cell against the thresholds. Returns { checks: [{ strategy, language, metric, threshold, value, ok }], unbound: [{ strategy, language }] }:
 * `unbound` lists the cells without any threshold (the numbers are measured-by-owner for them).
 */
export function checkThresholds(report, thresholds) {
  const checks = [];
  const unbound = [];
  for (const cell of report.cells) {
    const bound = thresholdsFor(thresholds, cell.language, cell.strategy);
    const metrics = Object.entries(bound);
    if (metrics.length === 0) unbound.push({ strategy: cell.strategy, language: cell.language });
    for (const [metric, threshold] of metrics) {
      const value = Number(cell[metric] ?? 0);
      checks.push({ strategy: cell.strategy, language: cell.language, metric, threshold, value, ok: value >= threshold - 1e-9 });
    }
  }
  return { checks, unbound };
}

// ---- rendering -------------------------------------------------------------------------------------------------------------------

const fixed = (value) => (Number.isFinite(value) ? value.toFixed(3) : String(value));

/** The rows of the summary table: one per measured cell, in the order of the strategies then the languages. */
export function summaryRows(report) {
  const order = (list, value) => list.indexOf(value);
  return [...report.cells]
    .sort((a, b) => order(report.strategies, a.strategy) - order(report.strategies, b.strategy) || order(report.languages, a.language) - order(report.languages, b.language))
    .map((cell) => [cell.strategy, cell.language, cell.n, fixed(cell.precision), fixed(cell.recall), fixed(cell.mrr), fixed(cell.hit)]);
}

/** The report as Markdown (a summary table, the skipped and degraded rows, the thresholds and the per-kind readings). */
export function renderMarkdown(report, { thresholds = {} } = {}) {
  const lines = [`# Memory retrieval quality`, '', `Generated ${report.generatedAt}. Cut-off k = ${report.k}. Relevance is binary (a memory is relevant when it is labelled for the query); a memory counts once.`, ''];
  lines.push(markdownTable(['Strategy', 'Language', 'Queries', `precision@${report.k}`, `recall@${report.k}`, 'MRR', `hit@${report.k}`], summaryRows(report)), '');
  const { checks, unbound } = checkThresholds(report, thresholds);
  if (checks.length > 0) {
    lines.push('## Thresholds', '', markdownTable(['Strategy', 'Language', 'Metric', 'Threshold', 'Measured', 'Result'], checks.map((check) => [check.strategy, check.language, check.metric, fixed(check.threshold), fixed(check.value), check.ok ? 'met' : 'BELOW'])), '');
  }
  if (unbound.length > 0) {
    lines.push('## Measured by the owner', '', 'No threshold is configured for these cells (LARI_MEMORY_QUALITY_THRESHOLDS): the numbers above are measurements, not a pass or a fail. The thresholds depend on the embedding model and the full-text language of the host and are set from a run on the real host.', '', unbound.map((cell) => `- ${cell.strategy}, ${cell.language}`).join('\n'), '');
  }
  if (report.skipped.length > 0) lines.push('## Not measured', '', markdownTable(['Strategy', 'Language', 'Reason'], report.skipped.map((row) => [row.strategy, row.language, row.reason])), '');
  if (report.degraded.length > 0) lines.push('## Ran another strategy', '', 'The host ran a different strategy than the one the row names, so the row is not counted as a measurement of the named strategy.', '', markdownTable(['Strategy', 'Language', 'Requested', 'Ran'], report.degraded.map((row) => [row.strategy, row.language, row.requested, row.resolved])), '');
  const kindRows = [];
  for (const cell of report.cells) for (const [kind, agg] of Object.entries(cell.byKind ?? {})) kindRows.push([cell.strategy, cell.language, kind, agg.n, fixed(agg.recall), fixed(agg.mrr)]);
  if (kindRows.length > 0) lines.push('## By kind of query', '', markdownTable(['Strategy', 'Language', 'Kind', 'Queries', `recall@${report.k}`, 'MRR'], kindRows), '');
  return `${lines.join('\n').trimEnd()}\n`;
}

/** The report as a JSON-ready object (numbers rounded to 4 decimals), with the thresholds and their results. */
export function toJson(report, { thresholds = {} } = {}) {
  const { checks, unbound } = checkThresholds(report, thresholds);
  const trim = (cell) => ({ ...cell, precision: round(cell.precision, 4), recall: round(cell.recall, 4), mrr: round(cell.mrr, 4), hit: round(cell.hit, 4), perQuery: cell.perQuery.map((entry) => ({ ...entry, precision: round(entry.precision, 4), recall: round(entry.recall, 4), rr: round(entry.rr, 4) })) });
  return { ...report, cells: report.cells.map(trim), thresholds, thresholdChecks: checks.map((check) => ({ ...check, value: round(check.value, 4) })), measuredByOwner: unbound };
}

/** Writes `memory-retrieval-quality.md` and `.json` into `directory` and returns the two paths. */
export function writeRetrievalReport(directory, report, options = {}) {
  mkdirSync(directory, { recursive: true });
  const markdown = join(directory, 'memory-retrieval-quality.md');
  const json = join(directory, 'memory-retrieval-quality.json');
  writeFileSync(markdown, renderMarkdown(report, options), 'utf8');
  writeFileSync(json, `${JSON.stringify(toJson(report, options), null, 2)}\n`, 'utf8');
  return { markdown, json };
}
