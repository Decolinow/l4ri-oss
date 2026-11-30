// The metric inventory and the metric-name check of the Grafana dashboards (scripts/observability/dashboards/check-metrics.mjs).
import assert from 'node:assert/strict';
import { mkdirSync, mkdtempSync, readFileSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { test } from 'node:test';
import { checkDashboards, checkExpression, checkInventory, checkSpecs, prometheusName } from '../observability/dashboards/check-metrics.mjs';
import { analyze, expandPlaceholders, loadInventory, requiredNeeds } from '../observability/dashboards/lib/promql.mjs';

const inventory = loadInventory();
const root = join(dirname(fileURLToPath(import.meta.url)), '..', '..');
const problems = (expression) => checkExpression(expression, 'test', inventory).errors;

test('the inventory matches the code: names, instruments, units and every created instrument', () => {
  assert.deepEqual(checkInventory({ inventory }), []);
});

test('the Prometheus name follows the exporter rules', () => {
  assert.equal(prometheusName('lari.model.call.duration', 'histogram', 's'), 'lari_model_call_duration_seconds');
  assert.equal(prometheusName('lari.agent.runs', 'counter', '{run}'), 'lari_agent_runs_total');
  assert.equal(prometheusName('lari.logs.loki.queue_depth', 'gauge', '{event}'), 'lari_logs_loki_queue_depth');
  assert.equal(prometheusName('lari.model.cost', 'counter', '{currency}'), 'lari_model_cost_total');
  assert.equal(prometheusName('lari.redis.memory.used_bytes', 'gauge', 'By'), 'lari_redis_memory_used_bytes');
  assert.equal(prometheusName('lari.redis.memory.used_ratio', 'gauge', null), 'lari_redis_memory_used_ratio');
});

test('the metric names of the Redis alert rules and their guide are inventory entries that exist', () => {
  const text = ['helm/l4ri-app/templates/obs-alert-rules.yaml', 'docs/operations/redis-alerts.md'].map((file) => readFileSync(join(root, file), 'utf8')).join('\n');
  const names = [...new Set(text.match(/\blari_[a-z_]+\b/g))];
  assert.ok(names.length >= 10);
  for (const name of names) {
    const entry = inventory.byName.get(name);
    assert.ok(entry, `${name} is not in the inventory`);
    assert.ok(['exists', 'derived'].includes(entry.status), `${name} is ${entry.status}`);
  }
});

test('an instrument the code creates without an inventory entry is reported', () => {
  const root = mkdtempSync(join(tmpdir(), 'lari-inventory-'));
  mkdirSync(join(root, 'Lari', 'Lari.Example'), { recursive: true });
  writeFileSync(join(root, 'Lari', 'Lari.Example', 'Metrics.cs'), 'var c = meter.CreateCounter<long>("lari.example.thing", "{x}");\n');
  const errors = checkInventory({ root, inventory: { doc: { metrics: [] }, byName: new Map() } });
  assert.ok(errors.some((error) => error.includes('lari.example.thing')), errors.join('\n'));
});

test('a derived name that disagrees with the exporter rules, or an instrument missing from its file, is reported', () => {
  const root = mkdtempSync(join(tmpdir(), 'lari-inventory-'));
  mkdirSync(join(root, 'src'), { recursive: true });
  writeFileSync(join(root, 'src', 'A.cs'), 'x.CreateCounter<long>("lari.a.b", "{x}");\n');
  const doc = { metrics: [
    { name: 'lari_a_b', instrument: 'lari.a.b', kind: 'counter', unit: '{x}', job: 'lari-api', labels: {}, status: 'exists', source: 'src/A.cs' },
    { name: 'lari_c_d_total', instrument: 'lari.c.d', kind: 'counter', unit: '{x}', job: 'lari-api', labels: {}, status: 'exists', source: 'src/A.cs' },
  ] };
  const errors = checkInventory({ root, scanCode: false, inventory: { doc, byName: new Map(doc.metrics.map((entry) => [entry.name, entry])) } });
  assert.ok(errors.some((error) => error.includes('exporter rules give lari_a_b_total')), errors.join('\n'));
  assert.ok(errors.some((error) => error.includes('"lari.c.d" does not appear')), errors.join('\n'));
});

test('the tokenizer names metric families, resolves histogram suffixes and ignores functions, keywords, ranges and strings', () => {
  const expression = 'histogram_quantile(0.95, sum by (le, provider) (rate(lari_model_call_duration_seconds_bucket{outcome="ok"}[$__rate_interval]))) > 1e-9 or vector(0)';
  const result = analyze(expression, inventory.byName);
  assert.deepEqual([...result.metrics], ['lari_model_call_duration_seconds']);
  assert.deepEqual(result.unknown, []);
  const labelled = analyze('sum by (class) (label_replace(rate(http_server_request_duration_seconds_count[5m]), "class", "${1}xx", "http_response_status_code", "(.).."))', inventory.byName);
  assert.deepEqual(labelled.unknown, []);
});

test('placeholders expand to the matchers of lib/matchers.json', () => {
  assert.equal(expandPlaceholders('m{@env, @project}'), 'm{environment=~"$environment", compose_project=~"$project"}');
});

test('an unknown metric, an unknown label and a forbidden label are reported', () => {
  assert.ok(problems('sum(lari_not_a_metric_total)').some((error) => error.includes('lari_not_a_metric_total is not in the inventory')));
  assert.ok(problems('sum(lari_agent_runs_total{nonsense="x"})').some((error) => error.includes('no label nonsense')));
  assert.ok(problems('sum by (tenant) (increase(rag_preview_created_total[$__range]))').some((error) => error.includes('forbidden label tenant')));
  assert.ok(problems('sum(rag_preview_created_total{tenant="t1"})').some((error) => error.includes('forbidden label tenant')));
  assert.ok(problems('sum by (user_id) (lari_agent_runs_total)').some((error) => error.includes('forbidden label user_id')));
});

test('a free-text label may be grouped only inside topk', () => {
  assert.ok(problems('sum by (agent) (rate(lari_agent_runs_total[$__rate_interval]))').some((error) => error.includes('free-text label agent outside topk')));
  assert.deepEqual(problems('topk(10, sum by (agent) (rate(lari_agent_runs_total[$__rate_interval])))'), []);
  assert.deepEqual(problems('topk(10, histogram_quantile(0.95, sum by (le, agent) (rate(lari_agent_run_duration_seconds_bucket[$__rate_interval]))))'), []);
});

test('a label that the metric does not carry cannot be grouped by (the inventory decides, not the variable)', () => {
  assert.ok(problems('sum by (agent) (lari_model_calls_total)').some((error) => error.includes('groups by agent')));
});

test('needs include planned labels: a not yet built label makes the panel wait for the work that adds it, a built one does not', () => {
  const needs = requiredNeeds(['sum by (purpose) (rate(lari_model_cost_total[$__rate_interval]))', 'sum(lari_model_cost_total{provider="x"})'], inventory.byName);
  // The cost purpose label is built: purpose is a real label of the cost counter, so using it adds no need beyond the metric itself.
  assert.deepEqual([...needs].sort(), ['lari_model_cost_total']);
  assert.deepEqual(inventory.byName.get('lari_model_cost_total').labels.purpose, 'fixed:chat,compaction,embedding,entity_extraction,query_expansion,reranking');
  assert.equal(inventory.byName.get('lari_model_cost_total').plannedLabels, undefined);
  // A label that is only planned still adds its own need, so the panel waits until the label is built.
  const planned = loadInventory();
  const entry = planned.byName.get('lari_model_cost_total');
  delete entry.labels.purpose;
  entry.plannedLabels = { purpose: { bound: 'fixed:chat', spec: 'GD-X' } };
  assert.deepEqual([...requiredNeeds(['sum by (purpose) (rate(lari_model_cost_total[$__rate_interval]))'], planned.byName)].sort(), ['lari_model_cost_total', 'lari_model_cost_total.purpose']);
  // The tool outcome label is built: outcome is a real label of the tool counter, so using it adds no need beyond the metric itself.
  const built = requiredNeeds(['sum by (outcome) (rate(lari_tool_invocations_total[$__rate_interval]))'], inventory.byName);
  assert.deepEqual([...built], ['lari_tool_invocations_total']);
  assert.equal(inventory.byName.get('lari_tool_invocations_total').plannedLabels, undefined);
  assert.ok(inventory.byName.get('lari_tool_invocations_total').labels.outcome.includes('not_visible'));
});
test('every query of every definition and every generated dashboard names inventory metrics and labels only', () => {
  assert.deepEqual(checkSpecs({ inventory }), []);
  assert.deepEqual(checkDashboards({ inventory }), []);
});
