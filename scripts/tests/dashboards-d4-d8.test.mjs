// The RAG, API, Logs and Rightsizing dashboards. Runs with Node alone (no jsonnet, no Prometheus).
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { dashboardDirectory, specDirectory } from '../observability/dashboards/check-metrics.mjs';
import { expectedPanels } from '../observability/dashboards/lib/gating.mjs';
import { loadAllSpecs } from '../observability/dashboards/lib/load-spec.mjs';
import { loadInventory } from '../observability/dashboards/lib/promql.mjs';

const root = join(dirname(fileURLToPath(import.meta.url)), '..', '..');
const inventory = loadInventory();
const specs = loadAllSpecs(specDirectory);
const committed = new Map(specs.map(({ spec }) => [spec.uid, JSON.parse(readFileSync(join(dashboardDirectory, `${spec.uid}.json`), 'utf8'))]));
const flat = (dashboard) => dashboard.panels.flatMap((panel) => [panel, ...(panel.panels ?? [])]).filter((panel) => panel.type !== 'row');
const allTargets = (dashboard) => flat(dashboard).flatMap((panel) => panel.targets.map((target) => ({ panel, target })));
const specOf = (uid) => specs.find(({ spec }) => spec.uid === uid).spec;
const generatedIds = (uid) => new Set(expectedPanels(specOf(uid), { inventory }).generated.map((panel) => panel.id));

test('every query of the generated dashboards has balanced brackets, braces and quotes', () => {
  for (const [uid, dashboard] of committed) {
    for (const { panel, target } of allTargets(dashboard)) {
      const text = target.expr ?? target.query;
      const stripped = text.replace(/"(?:[^"\\]|\\.)*"/g, '""');
      for (const [open, close] of [['(', ')'], ['[', ']'], ['{', '}']]) {
        assert.equal(stripped.split(open).length, stripped.split(close).length, `${uid} ${panel.id}: unbalanced ${open}${close} in ${text.slice(0, 80)}`);
      }
      assert.equal((text.match(/"/g) ?? []).length % 2, 0, `${uid} ${panel.id}: odd number of quotes`);
    }
  }
});

test('the default build generates what the spec expects of D4, D6, D7 and D8 and skips the panels of metrics that do not exist', () => {
  // The opt-in sources kubelet and kube-state-metrics are build sources: D8 has all 17 panels, the request ones say what they need when the source is off.
  assert.equal(generatedIds('lari-rightsizing').size, 17);
  assert.equal(generatedIds('lari-infra').size, 36);
  // The RAG metrics and the Qdrant scrape are built: every panel of D4 is generated.
  const rag = generatedIds('lari-rag');
  assert.equal(rag.size, 37);
  for (const id of ['D4-13', 'D4-14', 'D4-15']) assert.ok(rag.has(id), `${id} reads the Qdrant scrape (default source)`);
  for (const id of ['D4-01', 'D4-02', 'D4-03', 'D4-04', 'D4-07', 'D4-08', 'D4-20', 'D4-21', 'D4-22', 'D4-24', 'D4-26', 'D4-29', 'D4-33', 'D4-35', 'D4-36', 'D4-37']) assert.ok(rag.has(id), `${id} is generated`);
  const api = generatedIds('lari-api');
  assert.ok(api.has('D6-05') && api.has('D6-13'), 'lari.auth.login is built');
  assert.equal(api.size, 29);
  assert.equal(generatedIds('lari-logs').size, 21, 'the log panels are built with the snake case field names');
  assert.equal(expectedPanels(specOf('lari-rag'), { inventory, includePlanned: true }).generated.length, 37);
  assert.ok(generatedIds('lari-overview').has('D1-13'), 'ALERTS exists once the alert rules ship');
});

test('D6: the route group is one single select read raw, so Grafana cannot escape its regex, and it is case insensitive because [controller] keeps the class name', () => {
  const api = committed.get('lari-api');
  const variable = api.templating.list.find(({ name }) => name === 'route_group');
  assert.equal(variable.multi, false);
  assert.equal(variable.allValue, '.*');
  for (const pair of variable.query.split(/,(?=[A-Z][^:]* : )/)) assert.match(pair, /^[A-Za-z ]+ : \(\?i\)\/\?/);
  const routeQueries = allTargets(api).map(({ target }) => target.expr).filter((expr) => expr.includes('route_group'));
  assert.ok(routeQueries.length >= 4);
  for (const expr of routeQueries) assert.ok(expr.includes('${route_group:raw}'), expr);
  for (const { target } of allTargets(api)) if (target.expr?.includes('hubs/')) assert.ok(target.expr.includes('(?i)/?hubs/'), 'the streaming route exclusion tolerates the leading slash and the case');
});

test('D7: Loki panels use the snake case field names of the log sinks behind the @f_ tokens, stats are instant queries, Tempo panels are TraceQL searches', () => {
  const logs = committed.get('lari-logs');
  const loki = allTargets(logs).filter(({ target }) => target.datasource.type === 'loki');
  assert.ok(loki.length >= 10);
  const text = loki.map(({ target }) => target.expr).join('\n');
  for (const field of ['run_id', 'error_code', 'tenant_hash', 'agent_name', 'user_hash', 'session_id']) assert.ok(text.includes(field), `${field} is a log field name`);
  assert.ok(!/RunId|ErrorCode|TenantHash|AgentName/.test(text), 'the PascalCase names are gone: the sinks write snake case and there is no migration');
  for (const id of [701, 702, 703]) assert.equal(flat(logs).find((panel) => panel.id === id).targets[0].queryType, 'instant');
  for (const { panel, target } of loki) assert.ok(/service_name="lari-api"/.test(target.expr), `${panel.id} selects the API stream`);
  const tempo = allTargets(logs).filter(({ target }) => target.datasource.type === 'tempo');
  assert.equal(tempo.length, 5);
  for (const { target } of tempo) assert.equal(target.queryType, 'traceql');
  assert.equal(new Set(flat(logs).map((panel) => panel.title)).size, flat(logs).length, 'unique panel titles');
  for (const name of ['run_id', 'user_hash', 'session_id', 'tenant_hash']) assert.ok(logs.templating.list.some((variable) => variable.name === name && variable.type === 'textbox'), `${name} is a textbox variable`);
});

test('D8: the suggestion expressions are the rule of summarize-resources.mjs (p95 plus 20 percent, peak plus 50 percent, never below the request; 10m, 50m, 16Mi, 32Mi)', () => {
  const table = flat(committed.get('lari-rightsizing')).find((panel) => panel.id === 809);
  const renames = table.transformations.find((transformation) => transformation.id === 'organize').options.renameByName;
  const columns = Object.keys(renames);
  const expressionOf = (column) => table.targets[columns.findIndex((key) => renames[key] === column)].expr;
  const MiB = 1024 * 1024;
  // The reference is the arithmetic of summarize-resources.mjs; the query does not give a value of zero a minimum step.
  const roundUp = (value, step) => Math.ceil(value / step) * step;
  const reference = ({ cpuP95, cpuMax, memP95, memMax }) => {
    const reqCpu = roundUp(cpuP95 * 1.2, 0.01);
    const reqMem = roundUp(memP95 * 1.2, 16 * MiB);
    return { reqCpu, limCpu: Math.max(reqCpu, roundUp(cpuMax * 1.5, 0.05)), reqMem, limMem: Math.max(reqMem, roundUp(memMax * 1.5, 32 * MiB)) };
  };
  // Evaluates the PromQL text as arithmetic: the four aggregated inputs become numbers and "> bool" a comparison.
  const evaluate = (expression, inputs) => {
    let text = expression;
    const series = [
      [/max by \(service\) \(quantile_over_time\(0\.95, lari:container_cpu_cores:rate5m\{[^}]*\}\[\$window\]\)\)/g, inputs.cpuP95],
      [/max by \(service\) \(max_over_time\(lari:container_cpu_cores:rate5m\{[^}]*\}\[\$window\]\)\)/g, inputs.cpuMax],
      [/max by \(service\) \(quantile_over_time\(0\.95, lari:container_memory_working_set_bytes:sum\{[^}]*\}\[\$window\]\)\)/g, inputs.memP95],
      [/max by \(service\) \(max_over_time\(lari:container_memory_working_set_bytes:sum\{[^}]*\}\[\$window\]\)\)/g, inputs.memMax],
    ];
    for (const [pattern, value] of series) text = text.replace(pattern, String(value));
    text = text.replace(/> bool/g, '>').replace(/\bceil\(/g, 'Math.ceil(');
    assert.ok(!/lari:|max by/.test(text), `an input was not substituted: ${text.slice(0, 120)}`);
    return Function(`return (${text});`)();
  };
  const samples = [
    { cpuP95: 0.034, cpuMax: 0.21, memP95: 180 * MiB, memMax: 410 * MiB },
    { cpuP95: 0.2, cpuMax: 0.18, memP95: 700 * MiB, memMax: 400 * MiB },
    { cpuP95: 0.011, cpuMax: 0.012, memP95: 33 * MiB, memMax: 34 * MiB },
    { cpuP95: 1.3, cpuMax: 2.4, memP95: 1500 * MiB, memMax: 2000 * MiB },
  ];
  for (const sample of samples) {
    const expected = reference(sample);
    const near = (actual, wanted, label) => assert.ok(Math.abs(actual - wanted) <= 1e-9 * Math.max(1, wanted), `${label}: ${actual} != ${wanted} for ${JSON.stringify(sample)}`);
    near(evaluate(expressionOf('Suggested CPU request'), sample), expected.reqCpu, 'CPU request');
    near(evaluate(expressionOf('Suggested CPU limit'), sample), expected.limCpu, 'CPU limit');
    near(evaluate(expressionOf('Suggested memory request'), sample), expected.reqMem, 'memory request');
    near(evaluate(expressionOf('Suggested memory limit'), sample), expected.limMem, 'memory limit');
  }
  // The action column is a bit mask of three conditions, each defaulting to zero for a container without request series (Compose).
  assert.match(expressionOf('Action'), /\(0 \* max by \(service\)/);
});

test('D8: the recorded series the panels read are exactly the series of the rules file, and the request panels carry the kube-state-metrics gate', () => {
  const rules = readFileSync(join(root, 'helm', 'l4ri-app', 'files', 'observability', 'rules', 'lari-rightsizing.rules.yaml'), 'utf8');
  const recorded = [...rules.matchAll(/record: (\S+)/g)].map((match) => match[1]);
  const used = new Set();
  for (const { spec } of specs) for (const section of spec.sections) for (const panel of section.panels) for (const need of panel.needs) if (need.startsWith('lari:')) used.add(need);
  assert.deepEqual([...used].sort(), [...recorded].sort());
  for (const name of recorded) assert.equal(inventory.byName.get(name).job, 'recording-rules');
  const gated = ['D8-02', 'D8-04', 'D8-05', 'D8-06'];
  for (const section of specOf('lari-rightsizing').sections) for (const panel of section.panels) assert.equal(panel.needs.includes('kube_state_metrics_enabled'), gated.includes(panel.id), panel.id);
});

const optIn = { 'lari-infra': ['D5-05', 'D5-06', 'D5-14'], 'lari-rightsizing': ['D8-02', 'D8-04', 'D8-05', 'D8-06', 'D8-15', 'D8-16'] };

test('opt-in sources: the nine panels of kubelet and kube-state-metrics are generated, name their switch when empty and never show a false zero', () => {
  for (const [uid, ids] of Object.entries(optIn)) {
    const panels = flat(committed.get(uid));
    for (const id of ids) {
      const title = specOf(uid).sections.flatMap((section) => section.panels).find((panel) => panel.id === id).title;
      const panel = panels.find((candidate) => candidate.title === title);
      assert.ok(panel, `${id} is generated`);
      const noValue = `${panel.fieldConfig.defaults.noValue ?? ''} ${panel.description ?? ''}`;
      assert.match(noValue, /observability\.stack\.(kubeStateMetrics\.enabled|prometheus\.kubeletScrape\.enabled)/, `${id} names the switch`);
      for (const target of panel.targets) {
        // 'or vector(0)' would show 0 for "no volumes" and "no kube-state-metrics" alike: it must be guarded by a count of the source series.
        if (target.expr.includes('or vector(0)')) assert.match(target.expr, /and on \(\) \(count\(/, `${id} guards the zero with the source`);
      }
    }
  }
});

test('opt-in sources: a build without kubelet and kube-state-metrics drops exactly those nine panels', () => {
  const sources = inventory.doc.defaultSources.filter((source) => source !== 'kubelet' && source !== 'kube-state-metrics');
  for (const [uid, ids] of Object.entries(optIn)) {
    const { skipped } = expectedPanels(specOf(uid), { inventory, sources });
    assert.deepEqual(skipped.map((item) => item.id).sort(), ids);
  }
});
