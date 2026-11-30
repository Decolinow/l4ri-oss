// The dashboard sources (jsonnet library and definitions), the committed output and the build.
//
// The golden test needs the pinned jsonnet (scripts/observability/dashboards/tools.json, installed by fetch-tools.mjs). Where it is not
// installed it is skipped, visibly, and never passes by itself. Everything else here runs with Node alone: the committed JSON is checked
// against the definitions, the gating oracle, the variables, the design decisions and the panel tables of the spec page.
import assert from 'node:assert/strict';
import { existsSync, mkdtempSync, readdirSync, readFileSync, writeFileSync } from 'node:fs';
import { spawnSync } from 'node:child_process';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { buildAll, chartSet, compare, findJsonnet, jsonnetVersion, listSkipped, sourceFiles, tools } from '../observability/dashboards/build.mjs';
import { dashboardDirectory, specDirectory } from '../observability/dashboards/check-metrics.mjs';
import { expectedPanels } from '../observability/dashboards/lib/gating.mjs';
import { loadAllSpecs, loadSpec } from '../observability/dashboards/lib/load-spec.mjs';
import { expandPlaceholders, loadInventory, matchers } from '../observability/dashboards/lib/promql.mjs';

const root = join(dirname(fileURLToPath(import.meta.url)), '..', '..');
const inventory = loadInventory();
const specs = loadAllSpecs(specDirectory);
const committed = new Map(specs.map(({ spec }) => [spec.uid, JSON.parse(readFileSync(join(dashboardDirectory, `${spec.uid}.json`), 'utf8'))]));
const flat = (dashboard) => dashboard.panels.flatMap((panel) => [panel, ...(panel.panels ?? [])]).filter((panel) => panel.type !== 'row');
const numericId = (id) => Number(id.slice(1).split('-')[0]) * 100 + Number(id.split('-')[1]);

test('every dashboard has a definition, a jsonnet main file and a committed output, and nothing else is shipped', () => {
  assert.deepEqual(specs.map(({ file }) => file.replace('.data.libsonnet', '.jsonnet')), sourceFiles());
  const uids = specs.map(({ spec }) => spec.uid).sort();
  assert.deepEqual(uids, ['lari-agents', 'lari-api', 'lari-infra', 'lari-logs', 'lari-models', 'lari-overview', 'lari-rag', 'lari-rightsizing']);
  const shipped = readdirSync(dashboardDirectory).filter((name) => name.endsWith('.json')).sort();
  assert.deepEqual(shipped, uids.map((uid) => `${uid}.json`));
});

test('the committed dashboards are exactly the panels the gating oracle generates, with the queries of the definitions', () => {
  for (const { spec } of specs) {
    const dashboard = committed.get(spec.uid);
    const { generated } = expectedPanels(spec, { inventory });
    assert.deepEqual(flat(dashboard).map((panel) => panel.id).sort((a, b) => a - b), generated.map((panel) => numericId(panel.id)).sort((a, b) => a - b), `${spec.uid}: panel ids`);
    for (const definition of generated) {
      const panel = flat(dashboard).find((candidate) => candidate.id === numericId(definition.id));
      assert.equal(panel.title, definition.title);
      assert.equal(panel.type, definition.type);
      assert.deepEqual(panel.targets.map((target) => target.expr ?? target.query), definition.q.map((query) => (query.ds === 'tempo' ? query.e : expandPlaceholders(query.e))), `${definition.id} queries`);
    }
  }
});

test('the committed dashboards keep their stable identity: uid, tags, variables, annotations, no hand-set ids', () => {
  for (const { spec } of specs) {
    const dashboard = committed.get(spec.uid);
    assert.equal(dashboard.title, spec.title);
    assert.equal(dashboard.id, null);
    assert.equal(dashboard.version, 1);
    assert.equal(dashboard.schemaVersion, 39);
    assert.equal(dashboard.editable, false);
    assert.ok(dashboard.tags.includes('lari') && dashboard.tags.includes(`lari-set-${chartSet()}`), `${spec.uid}: tags ${dashboard.tags}`);
    assert.deepEqual(dashboard.templating.list.map((variable) => variable.name), ['DS_PROMETHEUS', 'DS_LOKI', 'DS_TEMPO', ...spec.variables]);
  }
});

test('every @matcher a query uses has its variable on the dashboard, and every data link points at a shipped dashboard', () => {
  const variableOf = { '@env': 'environment', '@agent': 'agent', '@provider': 'provider', '@model': 'model', '@currency': 'currency', '@tool': 'tool', '@status': 'status', '@project': 'project', '@service': 'service' };
  // The @f_ tokens are the log field names of the Loki panels (snake case, as the Loki and OTLP sinks write them), not variables.
  assert.deepEqual(Object.keys(matchers).filter((token) => token.startsWith('@f_')).sort(), ['@f_agent_a', '@f_agent_b', '@f_error_code', '@f_run_id', '@f_session_id', '@f_tenant_hash', '@f_user_hash']);
  assert.deepEqual(Object.keys(variableOf).sort(), Object.keys(matchers).filter((token) => !token.startsWith('@f_')).sort());
  for (const { spec } of specs) {
    for (const section of spec.sections) {
      for (const panel of section.panels) {
        for (const query of panel.q) {
          for (const [token, variable] of Object.entries(variableOf)) {
            if (query.e.includes(token)) assert.ok(spec.variables.includes(variable), `${spec.uid} ${panel.id} uses ${token} but the dashboard has no ${variable} variable`);
          }
          if (query.ds === 'loki' || query.ds === 'tempo') {
            for (const variable of (query.e.match(/\$[a-z_]+/g) ?? []).filter((name) => !name.startsWith('$__'))) assert.ok(spec.variables.includes(variable.slice(1)), `${spec.uid} ${panel.id}: ${variable} is not a variable of the dashboard`);
          }
        }
        for (const uid of panel.links ?? []) assert.ok(committed.has(uid), `${panel.id} links to ${uid}`);
      }
    }
  }
});

test('design decisions: no agent label on lari.model.*, no Infinity datasource, no cost by tenant or user, never summed across currencies', () => {
  for (const entry of inventory.doc.metrics.filter((metric) => /^lari_model_/.test(metric.name))) {
    assert.ok(!('agent' in (entry.labels ?? {})) && !('agent' in (entry.plannedLabels ?? {})), `${entry.name} must not carry an agent label`);
  }
  assert.ok('purpose' in inventory.doc.metrics.find((metric) => metric.name === 'lari_model_cost_total').labels, 'the purpose label is built on the cost counter');
  const ids = specs.flatMap(({ spec }) => spec.sections.flatMap((section) => section.panels.map((panel) => panel.id)));
  for (const dropped of ['D2-23', 'D3-09', 'D3-22', 'D3-23', 'D3-24']) assert.ok(!ids.includes(dropped), `${dropped} is dropped by the design decisions`);
  for (const [uid, dashboard] of committed) {
    const text = JSON.stringify(dashboard);
    assert.ok(!/infinity|lari-usage/i.test(text));
    assert.ok(!/tenant_id|user_id/.test(text), `${uid}: never a raw id`);
    // The user hash is a log filter of the Logs and traces dashboard only, like the tenant hash.
    if (uid !== 'lari-logs') assert.ok(!/user_hash|session_id/.test(text), `${uid}: user_hash and session_id belong to the Logs and traces dashboard`);
    // The tenant hash is a filter of the Logs and traces dashboard only (spec 3.2): never a metric selector, never on another dashboard.
    if (uid !== 'lari-logs') assert.ok(!/tenant_hash/.test(text), `${uid}: tenant_hash belongs to the Logs and traces dashboard`);
  }
  const logs = committed.get('lari-logs');
  for (const name of ['tenant_hash', 'user_hash', 'session_id']) assert.ok(logs.templating.list.some((variable) => variable.name === name && variable.type === 'textbox'), name);
  for (const panel of flat(logs)) for (const target of panel.targets) if (target.datasource.type === 'prometheus') assert.ok(!/tenant_hash|user_hash|session_id/i.test(target.expr), `${panel.id}: tenant, user and session are never a Prometheus selector`);
});

test('the gating oracle: a planned label or a missing source drops a panel, a flipped inventory entry brings it back', () => {
  const overview = specs.find(({ spec }) => spec.uid === 'lari-overview').spec;
  const base = expectedPanels(overview, { inventory });
  // The dependency gauge is built: D1-02 is generated. A metric that is missing drops it and a flipped entry brings it back.
  assert.ok(base.generated.some((panel) => panel.id === 'D1-02'));
  const unbuilt = loadInventory();
  unbuilt.byName.get('lari_dependency_up').status = 'missing';
  unbuilt.byName.get('lari_dependency_up').spec = 'dependency-health-metrics';
  const dropped = expectedPanels(overview, { inventory: unbuilt });
  assert.ok(dropped.skipped.some((item) => item.id === 'D1-02'));
  assert.equal(dropped.generated.length, base.generated.length - 1);
  assert.equal(expectedPanels(overview, { inventory: unbuilt, includePlanned: true }).skipped.length, 0);
  unbuilt.byName.get('lari_dependency_up').status = 'exists';
  assert.equal(expectedPanels(overview, { inventory: unbuilt }).generated.length, base.generated.length);
  const infra = specs.find(({ spec }) => spec.uid === 'lari-infra').spec;
  for (const id of ['D5-19', 'D5-20', 'D5-21', 'D5-22', 'D5-23', 'D5-33']) assert.ok(expectedPanels(infra, { inventory }).generated.some((panel) => panel.id === id), `${id} is generated by default (Qdrant, MongoDB exporter and Npgsql sources)`);
  const bare = ['lari-api', 'cadvisor', 'prometheus', 'recording-rules'];
  for (const id of ['D5-19', 'D5-21', 'D5-23', 'D5-33']) assert.ok(!expectedPanels(infra, { inventory, sources: bare }).generated.some((panel) => panel.id === id), `${id} needs its scrape source`);
  assert.ok(expectedPanels(infra, { inventory, sources: [...bare, 'qdrant'] }).generated.some((panel) => panel.id === 'D5-23'));
  // A planned label drops the panel that needs it; the same panel returns when the label is built.
  const models = specs.find(({ spec }) => spec.uid === 'lari-models').spec;
  assert.ok(expectedPanels(models, { inventory }).generated.some((panel) => panel.id === 'D3-20'), 'the purpose panel is generated');
  const labelPlanned = { sections: [{ panels: [{ id: 'X-1', needs: ['lari_model_cost_total', 'lari_model_cost_total.purpose'], q: [] }] }] };
  const planned = loadInventory();
  planned.byName.get('lari_model_cost_total').plannedLabels = { purpose: { bound: 'fixed:chat', spec: 'GD-X' } };
  assert.equal(expectedPanels(labelPlanned, { inventory: planned }).generated.length, 0, 'a planned label drops the panel that needs it');
  assert.equal(expectedPanels(labelPlanned, { inventory }).generated.length, 1, 'and a built label brings it back');
  // The approval, store and tool metrics are built: their panels are generated and the tool outcome panels query the outcome label.
  const agents = specs.find(({ spec }) => spec.uid === 'lari-agents').spec;
  const generatedAgents = expectedPanels(agents, { inventory }).generated;
  for (const id of ['D2-05', 'D2-06', 'D2-13', 'D2-15', 'D2-16', 'D2-17']) assert.ok(generatedAgents.some((panel) => panel.id === id), id);
  for (const id of ['D2-06', 'D2-13']) assert.match(generatedAgents.find((panel) => panel.id === id).q[0].e, /outcome/);
  assert.ok(!listSkipped().some((line) => /O01-[123]/.test(line)), 'nothing waits for the tool, approval or store metrics any more');
  // A metric that is not built drops its panel and a flipped entry brings it back.
  for (const [name, uid, id] of [['lari_rag_query_duration_seconds', 'lari-rag', 'D4-06'], ['lari_store_duration_seconds', 'lari-infra', 'D5-32'], ['lari_approval_wait_duration_seconds', 'lari-agents', 'D2-16']]) {
    const unbuilt = loadInventory();
    const entry = unbuilt.byName.get(name);
    entry.status = 'specced';
    entry.spec = 'O01-X';
    const spec = specs.find((item) => item.spec.uid === uid).spec;
    assert.ok(!expectedPanels(spec, { inventory: unbuilt }).generated.some((panel) => panel.id === id), `${id} waits for ${name}`);
    entry.status = 'exists';
    assert.ok(expectedPanels(spec, { inventory: unbuilt }).generated.some((panel) => panel.id === id), `${id} returns`);
  }
});

test('a definition file is data only: a call or an import is refused', () => {
  const directory = mkdtempSync(join(tmpdir(), 'lari-spec-'));
  const file = join(directory, 'x.data.libsonnet');
  writeFileSync(file, "{ uid: 'x', f: std.length([]) }\n");
  assert.throws(() => loadSpec(file), /data only/);
  writeFileSync(file, "{ uid: 'x', e: 'sum(rate(a[1m]))', n: [1, 2,], }\n");
  assert.deepEqual(loadSpec(file), { uid: 'x', e: 'sum(rate(a[1m]))', n: [1, 2] });
});

test('the build compares newline-insensitively and reports a missing, changed or retired file', () => {
  const directory = mkdtempSync(join(tmpdir(), 'lari-build-'));
  writeFileSync(join(directory, 'a.json'), '{\r\n   "x": 1\r\n}\r\n');
  writeFileSync(join(directory, 'old.json'), '{ }\n');
  const differences = compare(new Map([['a', '{\n   "x": 1\n}\n'], ['b', '{ }\n']]), directory);
  assert.deepEqual(differences.sort(), ['b.json is missing', 'old.json is not produced by any source (a retired dashboard must be deleted)']);
  writeFileSync(join(directory, 'a.json'), '{\n   "x": 2\n}\n');
  assert.ok(compare(new Map([['a', '{\n   "x": 1\n}\n']]), directory).includes('a.json differs from a fresh build'));
});

test('the toolchain is pinned: jsonnet and jsonnet-bundler have a version and an asset for every supported platform', () => {
  assert.match(tools.jsonnet.version, /^v\d+\.\d+\.\d+$/);
  assert.match(tools['jsonnet-bundler'].version, /^v\d+\.\d+\.\d+$/);
  for (const [name, entry] of [['jsonnet', tools.jsonnet], ['jsonnet-bundler', tools['jsonnet-bundler']]]) {
    for (const platform of ['linux-x64', 'darwin-arm64', 'win32-x64']) {
      assert.ok(entry.assets[platform].url.includes(entry.version), `${name} ${platform} asset is not for ${entry.version}`);
    }
  }
});

test('the fallback renderer reproduces the committed dashboards exactly', () => {
  const out = mkdtempSync(join(tmpdir(), 'lari-fallback-'));
  const run = spawnSync(process.execPath, [join(root, 'scripts', 'observability', 'dashboards', 'fallback-render.mjs'), '--out', out], { encoding: 'utf8' });
  assert.equal(run.status, 0, run.stderr);
  const built = new Map(specs.map(({ spec }) => [spec.uid, readFileSync(join(out, `${spec.uid}.json`), 'utf8')]));
  assert.deepEqual(compare(built, dashboardDirectory), []);
});

const jsonnet = findJsonnet();
const skipReason = jsonnet ? false : 'jsonnet is not installed (node scripts/observability/dashboards/fetch-tools.mjs); the golden comparison did not run';

test('golden: a fresh jsonnet build equals the committed dashboards, byte for byte (newlines aside)', { skip: skipReason }, () => {
  assert.ok(jsonnetVersion(jsonnet).includes(tools.jsonnet.version), `jsonnet ${tools.jsonnet.version} is pinned, found ${jsonnetVersion(jsonnet)}`);
  const built = buildAll({ jsonnet });
  assert.deepEqual(compare(built, dashboardDirectory), []);
});

test('golden: the build is deterministic and a planned build contains every defined panel', { skip: skipReason }, () => {
  const first = buildAll({ jsonnet });
  const second = buildAll({ jsonnet });
  assert.deepEqual([...first], [...second]);
  const planned = buildAll({ jsonnet, includePlanned: true });
  for (const { spec } of specs) {
    const ids = spec.sections.flatMap((section) => section.panels.map((panel) => numericId(panel.id))).sort((a, b) => a - b);
    assert.deepEqual(flat(JSON.parse(planned.get(spec.uid))).map((panel) => panel.id).sort((a, b) => a - b), ids);
  }
});

const pagePath = join(root, 'docs', 'roadmap', 'specs', 'grafana-dashboards.md');
test('the panel tables of the spec page and the definitions agree on id, row, width and title (panels that were deliberately dropped excepted)', { skip: existsSync(pagePath) ? false : 'the internal spec page is not part of this checkout (it is not published)' }, () => {
  const page = readFileSync(pagePath, 'utf8');
  const rows = new Map();
  for (const match of page.matchAll(/^\| (D\d+-\d+) \| (\d+):(\d+) \| ([^|]+?) \| ([^|]+?) \|/gm)) rows.set(match[1], { row: Number(match[2]), w: Number(match[3]), title: match[4] });
  assert.ok(rows.size > 100, 'the page tables were not found');
  const dropped = new Set(['D2-23', 'D3-09', 'D3-22', 'D3-23', 'D3-24']);
  for (const { spec } of specs) {
    const prefix = `D${spec.sections[0].panels[0].id.slice(1, 2)}-`;
    const defined = new Set();
    for (const section of spec.sections) {
      for (const panel of section.panels) {
        const documented = rows.get(panel.id);
        assert.ok(documented, `${panel.id} is not in the spec page`);
        assert.deepEqual({ row: panel.row, w: panel.w, title: panel.title }, documented, panel.id);
        defined.add(panel.id);
      }
    }
    for (const id of rows.keys()) if (id.startsWith(prefix) && !defined.has(id)) assert.ok(dropped.has(id), `${id} is on the spec page but not defined`);
  }
});
