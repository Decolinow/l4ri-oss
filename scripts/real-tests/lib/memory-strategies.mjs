// The strategy rows of quality.memory-matrix: each row sets the TENANT ranking policy to one of the five ranking strategies, reads the policy back
// (the strategy and the values that belong to it), runs the queries of every language lane, and reads the audit entries of those searches to
// assert that the strategy the host RAN is the one the row names (a strategy the host cannot run degrades visibly, never silently). The
// ranked lists feed the retrieval-quality report (lib/memory-quality-report.mjs). Network: used by scenarios/quality.mjs only.
import { round } from './metrics.mjs';
import { buildRetrievalReport, checkThresholds, cutoffFrom, loadThresholds, renderMarkdown, summaryRows, writeRetrievalReport } from './memory-quality-report.mjs';
import { STRATEGY_ROWS, rankingBodyFor, rankingDifferences } from './memory-search-cases.mjs';
import { getTenantRanking, graphStatus, putTenantRanking, ranStrategies, runQueries, useTenantRanking } from './memory-lab.mjs';
import { clip } from './util.mjs';

const messageOf = (response) => response.json?.message ?? response.text ?? '';

/** The tenant body of a row: the row's own knobs over the documented base, with the final top-k the report reads (k = 5). */
export const strategyBody = (row) => rankingBodyFor(row, { topKPerBackend: 20, finalTopK: 5 });

/**
 * Checks what GET returns after the PUT of a row: the strategy by name, every field the PUT sent, and the effective values of the knobs of the
 * strategy (RrfK, TierWeights). Returns the failed details (an empty list when the policy was kept as sent).
 */
export function readBackProblems(row, sent, stored) {
  const problems = [];
  if (stored?.strategy !== row.strategy) problems.push(`strategy ${stored?.strategy} instead of ${row.strategy}`);
  const differences = rankingDifferences(sent, stored ?? {});
  if (differences.length > 0) problems.push(`fields not kept: ${differences.join(', ')}`);
  const effective = stored?.effective ?? {};
  // What the host says it WILL run for the stored policy: the strategy as stored, the strategy it resolves to (a strategy it cannot run degrades, with a reason).
  if (effective.strategy !== row.strategy) problems.push(`effective.strategy ${effective.strategy} instead of ${row.strategy}`);
  if (effective.resolvedStrategy === undefined) problems.push('the policy response has no effective.resolvedStrategy');
  else if (effective.resolvedStrategy !== row.strategy) problems.push(`effective.resolvedStrategy ${effective.resolvedStrategy} instead of ${row.strategy} (${effective.strategyDegradedReason ?? 'no reason given'})`);
  if (effective.strategyDegradedReason) problems.push(`effective.strategyDegradedReason ${effective.strategyDegradedReason}`);
  if (effective.source !== undefined && effective.source !== 'tenant') problems.push(`effective.source ${effective.source} instead of tenant (a template or an agent row wins over the tenant policy)`);
  if (row.policy.rrfK !== undefined && effective.rrfK !== row.policy.rrfK) problems.push(`effective.rrfK ${effective.rrfK} instead of ${row.policy.rrfK}`);
  if (row.policy.tierWeights) {
    for (const [tier, weight] of Object.entries(row.policy.tierWeights)) if (Math.abs(Number(effective.tierWeights?.[tier]) - weight) > 1e-9) problems.push(`effective.tierWeights.${tier} ${effective.tierWeights?.[tier]} instead of ${weight}`);
  }
  return problems;
}

/**
 * Runs the five strategy rows for every lane (`lanes`: language lanes that already hold their corpus). A row that needs the graph recall is skipped
 * with the reason when the host says it is off. Returns { rows, report }: `rows` are the inputs of buildRetrievalReport, `report` its result;
 * the report is written into the report folder of the run.
 */
export async function runStrategyRows(t, ctx, lanes, { env = process.env } = {}) {
  const original = await useTenantRanking(t, ctx);
  // The ranking policy route reports the host fact (graphRecall.enabled); the graph status route is the fallback of an older host.
  const graph = typeof original?.graphRecall?.enabled === 'boolean' ? { recallEnabled: original.graphRecall.enabled } : await graphStatus(ctx);
  const graphRecall = graph?.recallEnabled === true;
  const rows = [];
  for (const row of STRATEGY_ROWS) {
    const label = `strategy ${row.strategy}`;
    if (row.needs.includes('graphRecall') && !graphRecall) {
      const reason = graph === null
        ? 'the graph status of the host is not readable by this account, so graph recall cannot be confirmed (it needs Memory:Graph:Recall:Enabled on the host)'
        : 'the host has the memory graph recall off (Memory:Graph:Recall:Enabled): GraphBoosted would run as ScoreMerge, which is a different measurement';
      t.skipCheck(`${label}: matrix row`, reason);
      for (const lane of lanes) rows.push({ strategy: row.strategy, language: lane.language, skipped: reason });
      continue;
    }
    const body = strategyBody(row);
    const put = await putTenantRanking(ctx, body);
    if (!t.check(`${label}: the tenant ranking policy accepts the row`, put.status === 200, `HTTP ${put.status} ${clip(messageOf(put), 200)}`)) {
      for (const lane of lanes) rows.push({ strategy: row.strategy, language: lane.language, skipped: `the host refused the policy (HTTP ${put.status})` });
      continue;
    }
    const stored = (await getTenantRanking(ctx)).json;
    const problems = readBackProblems(row, body, stored);
    t.check(`${label}: reading the policy back returns the strategy and its values (strategy ${row.strategy}, effective knobs)`, problems.length === 0, problems);

    for (const lane of lanes) {
      const queries = await runQueries(t, ctx, lane);
      if (!t.check(`${label}, ${lane.language}: the model made every search_memory call (a model decision, retried once)`, queries !== null, lane.queries.map((query) => query.id))) {
        rows.push({ strategy: row.strategy, language: lane.language, skipped: 'the model did not make every search call' });
        continue;
      }
      const ran = await ranStrategies(ctx, lane, queries.length);
      const wrong = ran.filter((name) => name !== row.strategy);
      const resolved = ran.length > 0 && wrong.length === 0 ? row.strategy : (wrong[0] ?? null);
      // No audit entries at all (the host keeps no memory audit) is not a silent fallback: the check cannot be made, so it is skipped.
      if (ran.length === 0) t.skipCheck(`${label}, ${lane.language}: the strategy that ran is the strategy of the row`, 'the memory audit returned no search entry for the user');
      else t.check(`${label}, ${lane.language}: the audit says the host RAN ${row.strategy} for all ${ran.length} searches (no silent fallback)`, wrong.length === 0, { ran: [...new Set(ran)], expected: row.strategy });
      rows.push({ strategy: row.strategy, language: lane.language, requested: row.strategy, resolved: ran.length === 0 ? null : resolved, queries: queries.map((query) => ({ id: query.id, kind: query.kind, ranked: query.ranked, gold: query.gold })) });
    }
  }

  const k = cutoffFrom(env.LARI_MEMORY_QUALITY_K);
  const loaded = loadThresholds(env.LARI_MEMORY_QUALITY_THRESHOLDS);
  if (loaded.error) t.note(`LARI_MEMORY_QUALITY_THRESHOLDS is ignored: ${loaded.error}.`);
  const thresholds = loaded.thresholds ?? {};
  const report = buildRetrievalReport(rows, { k });
  const { checks, unbound } = checkThresholds(report, thresholds);
  for (const check of checks) t.check(`retrieval quality ${check.strategy}, ${check.language}: ${check.metric}@${report.k} ${round(check.value)} is at least the configured threshold ${check.threshold}`, check.ok, { value: check.value, threshold: check.threshold });
  if (unbound.length > 0) t.skipCheck('retrieval quality thresholds', `measured-by-owner: no threshold is configured for ${unbound.length} of ${report.cells.length} measured cells (LARI_MEMORY_QUALITY_THRESHOLDS); the numbers are in the report tables and files`);
  t.check('every strategy row that ran measured the strategy it names (none degraded)', report.degraded.length === 0, report.degraded);
  t.table(`Retrieval quality per strategy and language (k = ${report.k}; strategy rows of the tenant ranking policy)`, ['Strategy', 'Language', 'Queries', `precision@${report.k}`, `recall@${report.k}`, 'MRR', `hit@${report.k}`], summaryRows(report));
  t.metric('retrievalQuality', Object.fromEntries(report.cells.map((cell) => [`${cell.strategy}/${cell.language}`, { n: cell.n, precision: round(cell.precision), recall: round(cell.recall), mrr: round(cell.mrr), hit: round(cell.hit) }])));
  if (ctx.reportDir) {
    try {
      const paths = writeRetrievalReport(ctx.reportDir, report, { thresholds });
      t.note(`The retrieval-quality report was written to ${paths.markdown} and ${paths.json}.`);
    } catch (error) {
      t.note(`The retrieval-quality report could not be written: ${clip(error?.message ?? error, 200)}`);
    }
  }
  return { rows, report, markdown: renderMarkdown(report, { thresholds }) };
}
