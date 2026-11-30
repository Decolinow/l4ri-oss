#!/usr/bin/env node
// Structural and design rules for the generated Grafana dashboards.
//
//   node scripts/observability/dashboards/lint.mjs [--dir <dashboards directory>]
//
// It reads the committed JSON, so it runs without jsonnet (CI). Each rule has a negative fixture in scripts/tests/dashboards-lint.test.mjs.
import { readdirSync, readFileSync, statSync } from 'node:fs';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { dashboardDirectory } from './check-metrics.mjs';

export const PALETTE = new Set(['#0072B2', '#E69F00', '#D55E00', '#999999', '#56B4E9', '#CC79A7', '#009E73', '#F0E442', '#000000']);
export const PANEL_TYPES = new Set(['stat', 'timeseries', 'bargauge', 'table', 'heatmap', 'state-timeline', 'logs', 'traces', 'row']);
export const DATASOURCE_UIDS = new Set(['${DS_PROMETHEUS}', '${DS_LOKI}', '${DS_TEMPO}']);
export const SHARED_ANNOTATIONS = ['API started', 'Container restarted', 'Budget exceeded', 'Alert firing'];
const FIXED_WINDOWS = new Set(['5m', '15m', '6h', '24h']);
const MAX_FILE_BYTES = 300 * 1024;
const COST_METRICS = /\blari_(model|generation)_cost_total\b/;

function flatten(dashboard) {
  const all = [];
  for (const panel of dashboard.panels ?? []) {
    all.push({ panel, parent: null });
    for (const child of panel.panels ?? []) all.push({ panel: child, parent: panel });
  }
  return all;
}

function balanced(text, open) {
  let depth = 0;
  for (let i = open; i < text.length; i++) {
    if (text[i] === '(') depth++;
    else if (text[i] === ')' && --depth === 0) return text.slice(open + 1, i);
  }
  return text.slice(open + 1);
}

function overlap(a, b) {
  return a.x < b.x + b.w && b.x < a.x + a.w && a.y < b.y + b.h && b.y < a.y + a.h;
}

function checkQuery(expr, where, errors) {
  for (const match of expr.matchAll(/\b(rate|increase)\s*\(/g)) {
    const inner = balanced(expr, match.index + match[0].length - 1);
    const range = /\[([^\]]*)\]\s*$/.exec(inner.trim());
    if (!range) continue;
    const value = range[1];
    if (['$__rate_interval', '$interval', '$__interval', '$__range'].includes(value) || FIXED_WINDOWS.has(value)) continue;
    errors.push(`${where}: ${match[1]} over [${value}] (use $__rate_interval, $interval, $__range or a documented fixed window: 5m, 15m, 6h, 24h)`);
  }
  for (const match of expr.matchAll(/\bhistogram_quantile\s*\(/g)) {
    const inner = balanced(expr, match.index + match[0].length - 1);
    if (!/sum by \(le(,[^)]*)?\)/.test(inner) || !/\brate\(/.test(inner) || !/_bucket\b/.test(inner)) {
      errors.push(`${where}: histogram_quantile must take sum by (le, ...) of the rate of a _bucket series`);
    }
  }
  for (const match of expr.matchAll(/\b(topk|bottomk)\s*\(\s*([^,)]*)/g)) {
    if (!/^\d+$/.test(match[2].trim())) errors.push(`${where}: ${match[1]} needs a numeric limit`);
  }
  if (COST_METRICS.test(expr) && !/(by|on)\s*\([^)]*\bcurrency\b/.test(expr)) errors.push(`${where}: a cost query must stay per currency (sum by (currency, ...)); currencies are never added together`);
  if (/\{[^}]*\btenant\b\s*(=|!)/.test(expr) || /by\s*\([^)]*\btenant\b/.test(expr)) errors.push(`${where}: the raw tenant label must not appear in a query`);
}

/** Lints one dashboard object. `context.knownUids` is the set of dashboard uids a data link may point at; `context.bytes` the file size. */
export function lintDashboard(dashboard, { knownUids = new Set([dashboard.uid]), bytes = 0 } = {}) {
  const errors = [];
  const id = dashboard.uid ?? '(no uid)';
  const fail = (message) => errors.push(`${id}: ${message}`);

  if (!dashboard.uid || !dashboard.title) fail('a dashboard needs a uid and a title');
  if (!dashboard.tags?.includes('lari')) fail('a dashboard carries the tag "lari"');
  if (dashboard.graphTooltip !== 1) fail('graphTooltip must be 1 (shared crosshair)');
  if (dashboard.refresh !== '30s') fail('refresh must be 30s');
  if (dashboard.time?.from !== 'now-6h') fail('the default range is the last 6 hours');
  if (bytes > MAX_FILE_BYTES) fail(`the file is ${bytes} bytes; the limit is ${MAX_FILE_BYTES}`);
  const variables = new Set((dashboard.templating?.list ?? []).map((variable) => variable.name));
  for (const name of ['DS_PROMETHEUS', 'DS_LOKI', 'DS_TEMPO']) if (!variables.has(name)) fail(`the datasource variable ${name} is missing`);
  const annotations = new Set((dashboard.annotations?.list ?? []).map((annotation) => annotation.name));
  for (const name of SHARED_ANNOTATIONS) if (!annotations.has(name)) fail(`the shared annotation "${name}" is missing`);

  const entries = flatten(dashboard);
  const ids = new Set();
  const titles = new Set();
  for (const { panel } of entries) {
    const where = `${id} panel ${panel.id} "${panel.title}"`;
    if (panel.id == null) errors.push(`${where}: the panel has no id`);
    else if (ids.has(panel.id)) errors.push(`${where}: duplicate panel id`);
    ids.add(panel.id);
    if (titles.has(panel.title)) errors.push(`${where}: duplicate panel title`);
    titles.add(panel.title);
    if (!PANEL_TYPES.has(panel.type)) errors.push(`${where}: panel type ${panel.type} is not allowed`);
    const grid = panel.gridPos;
    if (!grid || grid.x < 0 || grid.w < 1 || grid.x + grid.w > 24) errors.push(`${where}: gridPos is outside the 24 columns`);
    if (panel.type === 'row') continue;

    if (typeof panel.description !== 'string' || panel.description.length < 30) errors.push(`${where}: the description needs at least 30 characters`);
    const defaults = panel.fieldConfig?.defaults ?? {};
    if (['stat', 'timeseries', 'bargauge'].includes(panel.type) && !defaults.unit) errors.push(`${where}: a ${panel.type} panel needs a unit`);
    const steps = defaults.thresholds?.steps ?? [];
    const numeric = steps.map((step) => step.value).filter((value) => value !== null && value !== undefined);
    if (numeric.some((value, index) => index > 0 && value <= numeric[index - 1])) errors.push(`${where}: thresholds must ascend`);
    if (panel.type === 'timeseries' && defaults.min !== 0) errors.push(`${where}: a timeseries panel needs min: 0`);

    const queries = (panel.targets ?? []).filter((target) => typeof target.expr === 'string');
    const isCost = queries.some((target) => COST_METRICS.test(target.expr));
    if (isCost && defaults.unit !== 'percentunit' && defaults.decimals !== 6) errors.push(`${where}: cost panels use 6 decimals`);
    if (defaults.unit === 'percentunit' && defaults.decimals === undefined && panel.type !== 'table') errors.push(`${where}: a ratio panel sets its decimals`);
    for (const target of panel.targets ?? []) {
      const uid = target.datasource?.uid ?? panel.datasource?.uid;
      if (!DATASOURCE_UIDS.has(uid)) errors.push(`${where}: datasource uid ${uid} is not one of the datasource variables`);
      if (typeof target.expr === 'string' && target.datasource?.type === 'prometheus') checkQuery(target.expr, where, errors);
      for (const text of [target.expr, target.legendFormat, target.query]) {
        if (typeof text === 'string' && /\b(tenant_id|user_id|email|prompt)\b/.test(text)) errors.push(`${where}: a query or legend names tenant_id, user_id, email or prompt`);
      }
    }
    for (const link of panel.links ?? []) {
      const match = /^\/d\/([a-z0-9-]+)/.exec(link.url ?? '');
      if (!match) errors.push(`${where}: a data link must open a dashboard of this set`);
      else if (!knownUids.has(match[1])) errors.push(`${where}: the data link points at ${match[1]}, which is not a generated dashboard`);
    }
  }

  // Layout: no overlap among the panels of one level, bands of one row sum to 24, at most 12 panels above the fold.
  const levels = [{ panels: dashboard.panels ?? [], name: 'the dashboard' }];
  for (const panel of dashboard.panels ?? []) if (panel.type === 'row' && panel.collapsed) levels.push({ panels: panel.panels ?? [], name: `row "${panel.title}"` });
  for (const { panels, name } of levels) {
    for (let i = 0; i < panels.length; i++) {
      for (let j = i + 1; j < panels.length; j++) {
        if (panels[i].gridPos && panels[j].gridPos && overlap(panels[i].gridPos, panels[j].gridPos)) fail(`panels "${panels[i].title}" and "${panels[j].title}" overlap in ${name}`);
      }
    }
    const bands = new Map();
    for (const panel of panels) {
      if (panel.type === 'row') continue;
      bands.set(panel.gridPos.y, (bands.get(panel.gridPos.y) ?? 0) + panel.gridPos.w);
    }
    for (const [y, width] of bands) if (width !== 24) fail(`the panels at y=${y} in ${name} add up to ${width} columns, not 24`);
  }
  const aboveFold = (dashboard.panels ?? []).filter((panel) => panel.type !== 'row' && panel.gridPos.y < 20).length;
  if (aboveFold > 12) fail(`${aboveFold} panels sit above the fold (y < 20); the limit is 12`);
  const first = (dashboard.panels ?? [])[0];
  if (first?.type === 'row' && first.collapsed) fail('the first section must be expanded');

  // Design: colours only from the palette, no explicit text or background colour.
  const text = JSON.stringify(dashboard);
  for (const match of text.matchAll(/"(#[0-9a-fA-F]{3,8})"/g)) if (!PALETTE.has(match[1])) fail(`the colour ${match[1]} is outside the palette`);
  if (/"(textColor|backgroundColor)"/.test(text) || /"custom\.(textColor|backgroundColor)"/.test(text)) fail('text and background colours are never set explicitly');
  if (/[^\x00-\x7F]/.test(text)) fail('the dashboard contains a non-ASCII character');
  return errors;
}

export function lintDirectory(directory = dashboardDirectory) {
  const files = readdirSync(directory).filter((name) => name.endsWith('.json')).sort();
  const dashboards = files.map((file) => ({ file, text: readFileSync(join(directory, file), 'utf8') }));
  const knownUids = new Set(dashboards.map((entry) => JSON.parse(entry.text).uid));
  const errors = [];
  for (const { file, text } of dashboards) {
    const dashboard = JSON.parse(text);
    if (`${dashboard.uid}.json` !== file) errors.push(`${file}: the file name must be the uid (${dashboard.uid}.json)`);
    errors.push(...lintDashboard(dashboard, { knownUids, bytes: statSync(join(directory, file)).size }));
  }
  return { files, errors };
}

if (process.argv[1] && fileURLToPath(import.meta.url) === process.argv[1]) {
  const args = process.argv.slice(2);
  const directory = args.includes('--dir') ? args[args.indexOf('--dir') + 1] : dashboardDirectory;
  const { files, errors } = lintDirectory(directory);
  for (const error of errors) console.error(error);
  console.log(`${files.length} dashboards, ${errors.length} problems.`);
  process.exit(errors.length > 0 ? 1 : 0);
}
