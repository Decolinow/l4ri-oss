// The PromQL of the committed Grafana dashboards (helm/l4ri-app/files/observability/grafana/dashboards/*.json), read from the JSON itself so
// that a change to a dashboard is what the observability scenarios and the static tests check. Pure: no host, no Prometheus. The live part
// (a Prometheus behind Grafana) is in scenarios/observability-dashboards.mjs.
import { readFileSync, readdirSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

export const DASHBOARD_DIR = resolve(dirname(fileURLToPath(import.meta.url)), '..', '..', '..', 'helm', 'l4ri-app', 'files', 'observability', 'grafana', 'dashboards');

/** Every dashboard as { uid, dashboard, panels } with the panels of the collapsed rows flattened and the row headers dropped. */
export function loadDashboards(dir = DASHBOARD_DIR) {
  return readdirSync(dir).filter((file) => file.endsWith('.json')).sort().map((file) => {
    const dashboard = JSON.parse(readFileSync(join(dir, file), 'utf8'));
    const panels = dashboard.panels.flatMap((panel) => [panel, ...(panel.panels ?? [])]).filter((panel) => panel.type !== 'row');
    return { uid: dashboard.uid, dashboard, panels };
  });
}

/** One panel of a dashboard by its uid and its numeric id; throws when it is gone, so a renumbered dashboard fails loudly. */
export function findPanel(dashboards, uid, id) {
  const panel = dashboards.find((entry) => entry.uid === uid)?.panels.find((candidate) => candidate.id === id);
  if (!panel) throw new Error(`panel ${id} of dashboard ${uid} not found`);
  return panel;
}

/** The first query of a panel (a Prometheus `expr`), or throws. */
export function exprOf(panel, index = 0) {
  const expr = panel.targets?.[index]?.expr;
  if (!expr) throw new Error(`panel ${panel.id} (${panel.title}) has no PromQL query ${index}`);
  return expr;
}

/** Replaces the Grafana variables and built-ins with values an instant query can evaluate: every dashboard variable matches everything. */
export function substitute(expr, { range = '15m', rateInterval = '5m', window = '1h' } = {}) {
  return expr
    .replaceAll('$__range', range)
    .replaceAll('$__rate_interval', rateInterval)
    .replaceAll('$__interval', rateInterval)
    .replaceAll('$window', window)
    .replace(/\$\{(\w+)(?::\w+)?\}|\$(\w+)/g, '.*');
}

/**
 * Splits a guarded ratio `(NUMERATOR or vector(0)) / DENOMINATOR` into its two parts, or returns null for any other shape. The guard is what
 * makes a failure ratio read 0 (and not "No data") while nothing failed.
 */
export function splitGuardedRatio(expr) {
  const match = /^\((.*) or vector\(0\)\) \/ (clamp_min\(.*\))$/s.exec(expr.trim());
  return match ? { numerator: match[1], denominator: match[2] } : null;
}

/** The same ratio with a numerator that cannot match any series (its first `environment` matcher names an environment that does not exist). */
export function withEmptyNumerator(parts) {
  const emptied = parts.numerator.replace(/environment=~"[^"]*"/, 'environment="lari-no-such-environment"');
  if (emptied === parts.numerator) throw new Error('the numerator has no environment matcher to empty');
  return `(${emptied} or vector(0)) / ${parts.denominator}`;
}

/** The numbers of an instant-query answer as strings, exactly as Prometheus prints them ("NaN", "+Inf", "-Inf" included). */
export const sampleValues = (result) => (result ?? []).map((sample) => String(sample.value?.[1]));

export const isFiniteSample = (text) => Number.isFinite(Number(text)) && !/inf|nan/i.test(text);
