// Regression tests for the defects the screenshot gallery work found in the committed Grafana dashboards (commits 50329a7e, 0547db5c, e1e4fb24, a758e2ae):
// the Dependency health timeline drew -inf+ instead of Up and Down, the failure and error ratios read "No data" while nothing failed, the Kubernetes-only
// tiles carried a long "No data" sentence, the no-result panel read a histogram bucket (`le="0"`) that OpenTelemetry names `0.0`, and the ingestion success
// ratio read 0 percent while nothing was ingested. Node alone: the JSON is read from the chart, no Grafana and no Prometheus (the live side is the
// observability suite of the real tests). Helpers: scripts/real-tests/lib/dashboard-queries.mjs.
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import { recordingGroups } from '../observability/dashboards/rules.mjs';
import { exprOf, findPanel, isFiniteSample, loadDashboards, sampleValues, splitGuardedRatio, substitute, withEmptyNumerator } from '../real-tests/lib/dashboard-queries.mjs';

const dashboards = loadDashboards();
const everyPanel = dashboards.flatMap(({ uid, panels }) => panels.map((panel) => ({ uid, panel })));
const exprs = (panel) => (panel.targets ?? []).map((target) => target.expr).filter(Boolean);
const label = ({ uid, panel }) => `${uid} ${panel.id} "${panel.title}"`;

test('Dependency health is a state timeline in a fixed colour with the value mappings Up and Down; no state timeline uses the threshold colour mode', () => {
  for (const entry of everyPanel.filter(({ panel }) => panel.type === 'state-timeline')) {
    assert.notEqual(entry.panel.fieldConfig?.defaults?.color?.mode, 'thresholds', `${label(entry)}: a state timeline in threshold colour mode ignores its value mappings and draws -inf+`);
  }
  const health = findPanel(dashboards, 'lari-infra', 501);
  assert.equal(health.type, 'state-timeline');
  assert.equal(health.fieldConfig.defaults.color.mode, 'fixed');
  const text = JSON.stringify(health.fieldConfig.defaults.mappings);
  assert.match(text, /Up/);
  assert.match(text, /Down/);
  assert.equal(exprOf(health), 'max by (dependency) (lari_dependency_up)');
});

test('no threshold step of any panel starts at -Infinity or an infinite value', () => {
  for (const entry of everyPanel) {
    const steps = entry.panel.fieldConfig?.defaults?.thresholds?.steps ?? [];
    for (const step of steps) assert.ok(step.value === null || Number.isFinite(step.value), `${label(entry)}: threshold step ${JSON.stringify(step)}`);
  }
});

// Ratios without a guard on purpose: the divisor is an aggregate that is absent (so the answer is empty, drawn as No data) or a configured limit, never a
// counter that can sit at 0 next to a non-empty numerator. A new unguarded ratio must be guarded or listed here with its reason.
const UNGUARDED = new Map([
  ['lari-infra:519', 'divides by the configured WiredTiger cache size of the exporter (a constant above 0)'],
  ['lari-models:310', 'share of a currency total: the total exists whenever a cost exists'],
  ['lari-models:311', 'cost per 1,000 output tokens: a model with a cost has output tokens; a model without any is an empty answer'],
  ['lari-rightsizing:804', 'Kubernetes only: the tile says so while kube-state-metrics is off'],
  ['lari-rightsizing:805', 'Kubernetes only: the tile says so while kube-state-metrics is off']
]);

test('every ratio of a stat or time series panel has a guarded denominator, so it cannot divide by zero into +Inf or NaN', () => {
  const guard = /clamp_min\(|clamp_max\(|> 0\)|> 0 *\)|\bor vector\(0\)/;
  const unguarded = [];
  for (const entry of everyPanel.filter(({ panel }) => ['stat', 'timeseries', 'gauge', 'bargauge'].includes(panel.type))) {
    for (const expr of exprs(entry.panel)) {
      // Only a division between two aggregations of metrics is a ratio worth guarding: unit conversions divide by a number.
      if (/\)\s*\/\s*(?!\d)[a-z(]/i.test(expr) && !guard.test(expr)) !UNGUARDED.has(`${entry.uid}:${entry.panel.id}`) && unguarded.push(`${label(entry)}: ${expr.slice(0, 140)}`);
    }
  }
  assert.deepEqual(unguarded, []);
});

test('the failure and error ratios read 0, not No data: the numerator ends in or vector(0) and the denominator is clamped to at least 1', () => {
  const ratios = [['lari-overview', 103], ['lari-overview', 104], ['lari-overview', 105], ['lari-api', 601], ['lari-api', 603], ['lari-agents', 206]];
  for (const [uid, id] of ratios) {
    const panel = findPanel(dashboards, uid, id);
    assert.equal(panel.type, 'stat', `${uid} ${id}`);
    const parts = splitGuardedRatio(exprOf(panel));
    assert.ok(parts, `${uid} ${id} ${panel.title}: ${exprOf(panel)}`);
    assert.match(parts.denominator, /^clamp_min\(.*, 1\)$/s, `${uid} ${id}`);
    assert.match(withEmptyNumerator(parts), /^\(.* or vector\(0\)\) \/ clamp_min\(/s);
  }
  // The counts of failures read 0 as well (a count of nothing is no data otherwise).
  for (const [uid, id] of [['lari-agents', 203], ['lari-logs', 704], ['lari-logs', 705], ['lari-logs', 706], ['lari-models', 305], ['lari-api', 606]]) {
    assert.match(exprOf(findPanel(dashboards, uid, id)), /or vector\(0\)$/, `${uid} ${id}`);
  }
});

test('the throttling and memory-search ratios are clamped to 1, and the ingestion success ratio has no data (not 0) while nothing was ingested', () => {
  for (const [uid, id] of [['lari-infra', 510], ['lari-rag', 426]]) assert.match(exprOf(findPanel(dashboards, uid, id)), /^clamp_max\(.*, 1\)$/s, `${uid} ${id}`);
  const ingestion = findPanel(dashboards, 'lari-rag', 401);
  assert.match(exprOf(ingestion), / \/ \(sum\(increase\(rag_ingest_documents_total\{environment=~"\$environment"\}\[\$__range\]\)\) > 0\)$/, 'the denominator drops an empty window instead of clamping it to 1');
  assert.doesNotMatch(exprOf(ingestion), /clamp_min/);
  assert.equal(ingestion.fieldConfig.defaults.noValue, 'No ingestion');
});

test('every stat that shows a latency quantile drops the NaN of an empty window and says what no data means (no NaN allowance in the live check)', () => {
  const quantiles = everyPanel.filter(({ panel }) => panel.type === 'stat' && exprs(panel).some((query) => /histogram_quantile/.test(query)));
  assert.deepEqual(quantiles.map(({ uid, panel }) => `${uid}:${panel.id}`).sort(), ['lari-api:602', 'lari-rag:406']);
  for (const entry of quantiles) {
    for (const query of exprs(entry.panel)) assert.match(query, /\) >= 0$/, `${label(entry)}: a quantile of a window without observations is NaN; >= 0 drops it`);
    assert.match(entry.panel.fieldConfig.defaults.noValue ?? '', /^No (searches|requests) in range$/, label(entry));
  }
});

test('the no-result panel reads the OpenTelemetry bucket label 0.0 (and 0), and no query selects only le="0"', () => {
  const expr = exprOf(findPanel(dashboards, 'lari-rag', 411));
  assert.match(expr, /lari_rag_query_results_bucket\{le=~"0\|0\.0"/);
  for (const entry of everyPanel) for (const query of exprs(entry.panel)) {
    assert.doesNotMatch(query, /_bucket\{[^}]*\ble="0"/, `${label(entry)} selects the bucket le="0", which OpenTelemetry names 0.0`);
  }
});

test('the Kubernetes-only tiles say "Kubernetes only", carry the explanation in the description and use a smaller value size', () => {
  const tiles = [['lari-infra', 503], ['lari-infra', 505], ['lari-infra', 506], ['lari-rightsizing', 802], ['lari-rightsizing', 804], ['lari-rightsizing', 805], ['lari-rightsizing', 806]];
  for (const [uid, id] of tiles) {
    const panel = findPanel(dashboards, uid, id);
    const where = `${uid} ${id} ${panel.title}`;
    assert.equal(panel.type, 'stat', where);
    assert.equal(panel.fieldConfig.defaults.noValue, 'Kubernetes only', where);
    assert.equal(panel.options.text.valueSize, 20, where);
    assert.match(panel.description, /observability\.stack\.(prometheus\.kubeletScrape|kubeStateMetrics)\.enabled/, `${where}: the description names the chart value that turns it on`);
    assert.match(panel.description, /Compose has no equivalent|Compose cAdvisor runs with oom_event disabled/, `${where}: the description says why Compose has no data`);
  }
  // Any other stat that reads a Kubernetes-only source must be one of them.
  const k8sSource = /kube_pod_|kubelet_volume|container_oom_events_total|lari:container_(cpu|memory)_request/;
  const known = new Set(tiles.map(([uid, id]) => `${uid}:${id}`));
  for (const entry of everyPanel.filter(({ panel }) => panel.type === 'stat' && exprs(panel).some((expr) => k8sSource.test(expr)))) {
    assert.ok(known.has(`${entry.uid}:${entry.panel.id}`), `${label(entry)} reads a Kubernetes-only source: give it the "Kubernetes only" text and the explanation`);
  }
});

test('the placeholders of a dashboard query are substituted so that an instant query can run it', () => {
  assert.equal(substitute('rate(x{environment=~"$environment", r=~"${route_group:raw}"}[$__rate_interval])'), 'rate(x{environment=~".*", r=~".*"}[5m])');
  assert.equal(substitute('increase(x[$__range]) / y[$window]', { range: '15m', window: '2h' }), 'increase(x[15m]) / y[2h]');
  for (const { uid, panel } of everyPanel) for (const expr of exprs(panel)) assert.doesNotMatch(substitute(expr), /\$/, `${uid} ${panel.id}`);
});

test('the guarded-ratio helpers split, empty and read samples as the live scenarios expect', () => {
  const parts = splitGuardedRatio('(sum(increase(a{status="x", environment=~"$environment"}[15m])) or vector(0)) / clamp_min(sum(increase(a{environment=~"$environment"}[15m])), 1)');
  assert.ok(parts);
  assert.equal(withEmptyNumerator(parts), '(sum(increase(a{status="x", environment="lari-no-such-environment"}[15m])) or vector(0)) / clamp_min(sum(increase(a{environment=~"$environment"}[15m])), 1)');
  assert.equal(splitGuardedRatio('sum(a) / clamp_min(sum(b), 1)'), null);
  assert.deepEqual(sampleValues([{ value: [1, '0'] }, { value: [1, '-Inf'] }]), ['0', '-Inf']);
  assert.ok(isFiniteSample('0.25'));
  for (const bad of ['NaN', '+Inf', '-Inf']) assert.ok(!isFiniteSample(bad), bad);
});

test('a line panel shows an isolated sample: bursty traffic leaves single points between gaps (quantiles, ratios), which a line with points never draws', () => {
  for (const entry of everyPanel.filter(({ panel }) => panel.type === 'timeseries' && panel.fieldConfig?.defaults?.custom?.drawStyle === 'line')) {
    assert.notEqual(entry.panel.fieldConfig.defaults.custom.showPoints, 'never', `${label(entry)}: showPoints never hides a lone sample, the panel reads as empty`);
  }
});

test('the Rightsizing table shows the suggested requests and limits next to the measured figures, before the Kubernetes-only request and limit columns', () => {
  const table = findPanel(dashboards, 'lari-rightsizing', 809);
  const organize = table.transformations.find((step) => step.id === 'organize').options;
  const names = Object.entries(organize.indexByName).sort((a, b) => a[1] - b[1]).map(([key]) => organize.renameByName[key] ?? key);
  const at = (name) => names.indexOf(name);
  for (const suggested of ['Suggested CPU request', 'Suggested CPU limit', 'Suggested memory request', 'Suggested memory limit']) {
    assert.ok(at(suggested) >= 0 && at(suggested) < at('CPU request'), `${suggested} must come before the Kubernetes-only CPU request column`);
  }
});

// Whether a selector keeps a series with this `service` label: every matcher on `service` must accept it, as in PromQL (regexes are anchored).
function keepsService(selector, value) {
  return [...selector.matchAll(/(?<![\w])service(=~|!~|!=|=)"([^"]*)"/g)].every(([, operator, pattern]) => {
    const text = pattern.replace('$service', '.*');
    const hit = operator.endsWith('~') ? new RegExp(`^(?:${text})$`).test(value) : text === value;
    return operator.startsWith('!') ? !hit : hit;
  });
}

test('the infrastructure scrape job of the kubelet is not listed as a service: recording rules, service variable and container panels', () => {
  // With a Prometheus Operator, a cAdvisor series without a container keeps the name of the scrape target in `service`.
  const rules = recordingGroups.flatMap((group) => group.rules).flatMap((rule) => [...rule.expr.matchAll(/(?<![\w])container_[a-z_]+(\{[^}]*\})/g)].map((match) => [rule.record, match[1]]));
  const variables = dashboards.filter(({ uid }) => ['lari-infra', 'lari-rightsizing'].includes(uid))
    .map(({ uid }) => [`${uid} service variable`, JSON.parse(readFileSync(new URL(`../../helm/l4ri-app/files/observability/grafana/dashboards/${uid}.json`, import.meta.url), 'utf8'))
      .templating.list.find((variable) => variable.name === 'service').definition]);
  const panels = everyPanel.flatMap((entry) => exprs(entry.panel).flatMap((expr) => [...expr.matchAll(/container_[a-z_]+(\{[^}]*\$service[^}]*\})/g)].map((match) => [label(entry), match[1]])));
  assert.ok(rules.length >= 7 && variables.length === 2 && panels.length >= 5);
  for (const [where, selector] of [...rules, ...variables, ...panels]) {
    for (const job of ['lari-prometheus-kubelet', 'kube-prometheus-stack-kubelet', 'kubelet']) assert.equal(keepsService(selector, job), false, `${where} lists ${job}: ${selector}`);
    for (const service of ['api', 'mongodb']) assert.equal(keepsService(selector, service), true, `${where} drops ${service}: ${selector}`);
  }
});

test('the container filesystem panel says why it is empty on Kubernetes, where the kubelet publishes no usage per container', () => {
  const panel = findPanel(dashboards, 'lari-infra', 515);
  assert.equal(panel.title, 'Container filesystem usage');
  assert.match(panel.fieldConfig.defaults.noValue ?? '', /kubelet/i);
});
