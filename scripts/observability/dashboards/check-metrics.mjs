#!/usr/bin/env node
// Checks every metric name that a dashboard uses against the inventory (metrics.json), and the inventory against the code.
//
//   node scripts/observability/dashboards/check-metrics.mjs [--url <prometheus> [--user user:password] [--update]]
//
// No network by default (it runs in CI). It checks:
//   1. every metric name in every query of every definition (src/*.data.libsonnet) and of every generated dashboard
//      (helm/l4ri-app/files/observability/grafana/dashboards/*.json) is an inventory entry (a *_bucket, *_sum or *_count series
//      resolves to its histogram family);
//   2. a panel's `needs` list equals what its queries use (metric families, plus every planned label such as a not yet built outcome);
//   3. every label a query selects or groups by is a label of the metric, never a forbidden label, and a free-text label (agent, tool)
//      is grouped only inside topk;
//   4. every `exists` or `derived` entry names a source file that contains its instrument, and the Prometheus name recomputed from the
//      instrument, kind and unit by the OpenTelemetry exporter rules equals the declared name;
//   5. every instrument the code creates (lari.* and rag.*) has an inventory entry;
//   6. every `specced` or `missing` entry names the spec that covers it, every `external` entry its scrape job.
// With --url it also asks a running Prometheus (through /api/v1/label/__name__/values) which `derived` and `external` series do not
// exist yet; --update rewrites `derived` to `exists` for the product series it finds.
import { existsSync, readdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, join, relative } from 'node:path';
import { fileURLToPath } from 'node:url';
import { loadAllSpecs } from './lib/load-spec.mjs';
import { analyze, boundOf, expandPlaceholders, labelsOf, loadInventory, requiredNeeds } from './lib/promql.mjs';

const here = dirname(fileURLToPath(import.meta.url));
export const repoRoot = join(here, '..', '..', '..');
export const dashboardDirectory = join(repoRoot, 'helm', 'l4ri-app', 'files', 'observability', 'grafana', 'dashboards');
export const specDirectory = join(here, 'src');

export function prometheusName(instrument, kind, unit) {
  let name = instrument.replaceAll('.', '_');
  const suffix = { s: 'seconds', By: 'bytes', ms: 'milliseconds' }[unit];
  // The exporter appends the unit only when the name does not already contain it (verified against OpenTelemetry.Exporter.Prometheus.AspNetCore
  // 1.18.0-beta.1: lari.redis.memory.used_bytes with unit By is lari_redis_memory_used_bytes, not ..._bytes_bytes).
  if (suffix && !name.includes(suffix)) name += `_${suffix}`;
  if (unit === '1' && kind === 'gauge') name += '_ratio';
  if (kind === 'counter') name += '_total';
  return name;
}

function codeInstruments(root) {
  const found = [];
  const skip = new Set(['obj', 'bin', 'node_modules', '.git', '.claude']);
  const walk = (directory) => {
    for (const entry of readdirSync(directory, { withFileTypes: true })) {
      if (skip.has(entry.name) || entry.name.endsWith('.Tests') || entry.name.includes('.Samples.')) continue;
      const path = join(directory, entry.name);
      if (entry.isDirectory()) walk(path);
      else if (entry.name.endsWith('.cs')) {
        const text = readFileSync(path, 'utf8');
        for (const match of text.matchAll(/Create(?:Counter|Histogram|ObservableGauge|ObservableCounter|ObservableUpDownCounter|UpDownCounter|Gauge)(?:<[^>]+>)?\(\s*(?:name:\s*)?"([^"]+)"/g)) {
          found.push({ instrument: match[1], file: relative(root, path).replaceAll('\\', '/') });
        }
      }
    }
  };
  walk(join(root, 'Lari'));
  return found.filter((item) => /^(lari|rag)\./.test(item.instrument));
}

/** Checks 4, 5 and 6: the inventory against itself and against the code. */
export function checkInventory({ root = repoRoot, inventory = loadInventory(), scanCode = true } = {}) {
  const errors = [];
  const { doc } = inventory;
  const seen = new Set();
  for (const entry of doc.metrics) {
    if (seen.has(entry.name)) errors.push(`inventory: duplicate entry ${entry.name}`);
    seen.add(entry.name);
    if (!['exists', 'derived', 'external', 'specced', 'missing'].includes(entry.status)) errors.push(`inventory: ${entry.name} has the unknown status ${entry.status}`);
    if ((entry.status === 'specced' || entry.status === 'missing') && !entry.spec) errors.push(`inventory: ${entry.name} is ${entry.status} but names no spec`);
    if (entry.status === 'external' && !entry.job) errors.push(`inventory: ${entry.name} is external but names no scrape job`);
    for (const [label, bound] of Object.entries(entry.labels ?? {})) {
      if (!/^(fixed:.+|capped:\d+|template|free-text|forbidden)$/.test(bound)) errors.push(`inventory: ${entry.name} label ${label} has the unknown bound ${bound}`);
    }
    if ((entry.status === 'exists' || entry.status === 'derived') && entry.kind === 'log-fields') {
      // A set of log field names is not an instrument: it is built when the file that decides the names exists.
      if (!entry.source || !existsSync(join(root, entry.source))) errors.push(`inventory: ${entry.name} is ${entry.status} but its source file ${entry.source ?? '(none)'} does not exist`);
      continue;
    }
    if (entry.status === 'exists' || entry.status === 'derived') {
      if (!entry.source || !entry.instrument) {
        errors.push(`inventory: ${entry.name} is ${entry.status} but has no instrument or source file`);
        continue;
      }
      const file = join(root, entry.source);
      if (!existsSync(file)) {
        errors.push(`inventory: ${entry.name}: source file ${entry.source} does not exist`);
        continue;
      }
      if (!readFileSync(file, 'utf8').includes(`"${entry.instrument}"`)) errors.push(`inventory: ${entry.name}: the instrument "${entry.instrument}" does not appear in ${entry.source}`);
      const computed = prometheusName(entry.instrument, entry.kind, entry.unit);
      if (computed !== entry.name) errors.push(`inventory: ${entry.name}: the exporter rules give ${computed} for ${entry.instrument} (${entry.kind}, ${entry.unit})`);
    }
  }
  if (scanCode) {
    const known = new Set(doc.metrics.map((entry) => entry.instrument).filter(Boolean));
    for (const item of codeInstruments(root)) {
      if (!known.has(item.instrument)) errors.push(`inventory: the code creates ${item.instrument} (${item.file}) but the inventory has no entry for it`);
    }
  }
  return errors;
}

/** Checks 1 and 3 for one Prometheus expression. `context` names the place in the messages. */
export function checkExpression(expression, context, inventory) {
  const errors = [];
  const result = analyze(expandPlaceholders(expression), inventory.byName);
  for (const name of result.unknown) errors.push(`${context}: ${name} is not in the inventory`);
  const forbidden = new Set(inventory.doc.forbiddenLabels);
  for (const selector of result.selectors) {
    if (!selector.entry) continue;
    const allowed = labelsOf(selector.entry, inventory.doc);
    for (const label of selector.labels) {
      if (label === 'le' && selector.entry.kind === 'histogram') continue;
      if (forbidden.has(label) || boundOf(selector.entry, label) === 'forbidden') errors.push(`${context}: ${selector.name} is selected by the forbidden label ${label}`);
      else if (!allowed.has(label)) errors.push(`${context}: ${selector.name} has no label ${label} in the inventory`);
    }
  }
  for (const grouping of result.groupings) {
    for (const label of grouping.labels) {
      if (label === 'le' && grouping.entries.some((entry) => entry.kind === 'histogram')) continue;
      if (forbidden.has(label)) {
        errors.push(`${context}: groups by the forbidden label ${label}`);
        continue;
      }
      if (['on', 'ignoring', 'group_left', 'group_right'].includes(grouping.kind)) {
        const anywhere = result.selectors.some((selector) => selector.entry && labelsOf(selector.entry, inventory.doc).has(label));
        if (!anywhere && !result.literals.includes(label)) errors.push(`${context}: ${grouping.kind} (${label}) names a label no metric of the expression has`);
        continue;
      }
      const owners = grouping.entries.filter((entry) => labelsOf(entry, inventory.doc).has(label));
      if (owners.length === 0 && !result.literals.includes(label)) {
        errors.push(`${context}: groups by ${label}, which none of ${grouping.entries.map((entry) => entry.name).join(', ') || 'its metrics'} has`);
        continue;
      }
      if (owners.some((entry) => boundOf(entry, label) === 'forbidden')) errors.push(`${context}: groups by the forbidden label ${label}`);
      if (owners.some((entry) => boundOf(entry, label) === 'free-text') && !grouping.topk) errors.push(`${context}: groups by the free-text label ${label} outside topk`);
    }
  }
  return { errors, result };
}

/** Checks 1 to 3 on the definitions: includes the panels that are not generated yet, so a planned panel cannot name a missing metric by typo. */
export function checkSpecs({ directory = specDirectory, inventory = loadInventory() } = {}) {
  const errors = [];
  for (const { file, spec } of loadAllSpecs(directory)) {
    const ids = new Set();
    for (const section of spec.sections) {
      for (const panel of section.panels) {
        const where = `${file} ${panel.id}`;
        if (ids.has(panel.id)) errors.push(`${where}: duplicate panel id`);
        ids.add(panel.id);
        const expressions = (panel.q ?? []).filter((query) => !query.ds || query.ds === 'prom').map((query) => query.e);
        for (const [index, expression] of expressions.entries()) errors.push(...checkExpression(expression, `${where} query ${index + 1}`, inventory).errors);
        const required = requiredNeeds(expressions, inventory.byName);
        const declared = new Set(panel.needs ?? []);
        for (const need of declared) {
          if (!inventory.byName.has(need.split('.')[0])) errors.push(`${where}: needs ${need}, which is not in the inventory`);
        }
        for (const need of required) if (!declared.has(need)) errors.push(`${where}: the queries use ${need} but the panel does not declare it in needs`);
        for (const need of declared) {
          const isLogFields = ['log-fields', 'gate'].includes(inventory.byName.get(need.split('.')[0])?.kind);
          if (!required.has(need) && !isLogFields) errors.push(`${where}: needs lists ${need}, which no query uses`);
        }
      }
    }
  }
  return errors;
}

/** Check 1 and 3 on the generated JSON, so a hand-edited or stale dashboard file cannot name an unknown metric. */
export function checkDashboards({ directory = dashboardDirectory, inventory = loadInventory() } = {}) {
  const errors = [];
  for (const file of readdirSync(directory).filter((name) => name.endsWith('.json')).sort()) {
    const dashboard = JSON.parse(readFileSync(join(directory, file), 'utf8'));
    const panels = (dashboard.panels ?? []).flatMap((panel) => [panel, ...(panel.panels ?? [])]);
    for (const panel of panels) {
      for (const [index, target] of (panel.targets ?? []).entries()) {
        const datasource = target.datasource ?? panel.datasource;
        if (typeof target.expr !== 'string' || datasource?.type !== 'prometheus') continue;
        errors.push(...checkExpression(target.expr, `${file} panel ${panel.id} "${panel.title}" query ${index + 1}`, { ...inventory }).errors);
      }
    }
    for (const annotation of dashboard.annotations?.list ?? []) {
      if (typeof annotation.expr === 'string' && annotation.datasource?.type === 'prometheus') {
        errors.push(...checkExpression(annotation.expr, `${file} annotation "${annotation.name}"`, inventory).errors);
      }
    }
  }
  return errors;
}

/** Check against a running Prometheus: which derived and external series it does not have, optionally rewriting derived to exists. */
export async function checkLive({ url, user, update = false, inventory = loadInventory(), inventoryPath = join(here, 'metrics.json') }) {
  const headers = user ? { Authorization: `Basic ${Buffer.from(user).toString('base64')}` } : {};
  const response = await fetch(`${url.replace(/\/$/, '')}/api/v1/label/__name__/values`, { headers });
  const body = await response.json();
  if (body.status !== 'success') throw new Error(`Prometheus answered ${response.status}: ${body.error ?? 'no detail'}`);
  const present = new Set(body.data);
  const hasSeries = (entry) => (entry.kind === 'histogram' ? present.has(`${entry.name}_bucket`) : present.has(entry.name));
  const missing = [];
  const promote = [];
  for (const entry of inventory.doc.metrics) {
    if (entry.status !== 'derived' && entry.status !== 'external') continue;
    if (entry.status === 'external' && entry.job !== 'any' && !inventory.doc.defaultSources.includes(entry.job)) continue;
    if (hasSeries(entry)) {
      if (entry.status === 'derived') promote.push(entry.name);
    } else missing.push(`${entry.name} (${entry.status})`);
  }
  if (update && promote.length) {
    const lines = readFileSync(inventoryPath, 'utf8').split('\n').map((line) => {
      const match = /^\s*\{"name":"([^"]+)"/.exec(line);
      return match && promote.includes(match[1]) ? line.replace('"status":"derived"', '"status":"exists"') : line;
    });
    writeFileSync(inventoryPath, lines.join('\n'));
  }
  return { missing, promote };
}

async function main() {
  const args = process.argv.slice(2);
  const option = (name) => {
    const index = args.indexOf(name);
    return index >= 0 ? args[index + 1] : undefined;
  };
  const inventory = loadInventory();
  const errors = [...checkInventory({ inventory }), ...checkSpecs({ inventory }), ...checkDashboards({ inventory })];
  for (const error of errors) console.error(error);
  const live = option('--url');
  if (live) {
    const { missing, promote } = await checkLive({ url: live, user: option('--user'), update: args.includes('--update'), inventory });
    for (const name of missing) console.log(`not on the live scrape: ${name}`);
    for (const name of promote) console.log(`seen on the live scrape: ${name}${args.includes('--update') ? ' (now exists)' : ''}`);
  }
  console.log(`${inventory.doc.metrics.length} inventory entries, ${errors.length} problems.`);
  process.exit(errors.length > 0 ? 1 : 0);
}

if (process.argv[1] && fileURLToPath(import.meta.url) === process.argv[1]) await main();
