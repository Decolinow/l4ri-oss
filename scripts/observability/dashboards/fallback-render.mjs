import { readFileSync, writeFileSync, mkdirSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { pathToFileURL } from 'node:url';
// FALLBACK RENDERER: a Node port of lib/lari.libsonnet for machines without the pinned jsonnet. It is NOT the source of truth.
//
// The jsonnet library is the source of truth (design decision). This port exists so that the committed JSON stays
// reproducible where jsonnet cannot be installed, and so that a test can notice when the port and the committed files drift. It
// must be kept line-for-line equivalent with the library; when jsonnet is available, `build.mjs --check` is the authority and this file
// should be fixed to match it (or deleted once nobody needs it).
//
//   node scripts/observability/dashboards/fallback-render.mjs [--out <dir>] [--planned] [--sources a,b] [--chart 0.1]
//
// The default output directory is the committed dashboards directory; the default chart set is read from Chart.yaml.
import { fileURLToPath } from 'node:url';
const repo = join(dirname(fileURLToPath(import.meta.url)), '..', '..', '..');
const args = process.argv.slice(2);
const outDir = args.includes('--out') ? args[args.indexOf('--out') + 1] : join(repo, 'helm', 'l4ri-app', 'files', 'observability', 'grafana', 'dashboards');
const includePlanned = args.includes('--planned');
const chartSet = args.includes('--chart') ? args[args.indexOf('--chart') + 1] : /^version:\s*(\d+)\.(\d+)/m.exec(readFileSync(join(repo, 'helm', 'l4ri-app', 'Chart.yaml'), 'utf8')).slice(1, 3).join('.');
const base = join(repo, 'scripts', 'observability', 'dashboards');
const { loadAllSpecs } = await import(pathToFileURL(join(base, 'lib', 'load-spec.mjs')).href);
const metrics = JSON.parse(readFileSync(join(base, 'metrics.json'), 'utf8'));
const sources = args.includes('--sources') ? args[args.indexOf('--sources') + 1].split(',') : metrics.defaultSources;
const matchers = JSON.parse(readFileSync(join(base, 'lib', 'matchers.json'), 'utf8'));

const palette = { blue: '#0072B2', orange: '#E69F00', vermillion: '#D55E00', grey: '#999999', sky: '#56B4E9', purple: '#CC79A7', green: '#009E73', yellow: '#F0E442', black: '#000000' };
const seriesColor = {
  completed: palette.blue, input: palette.blue, ok: palette.blue, '2xx': palette.blue,
  failed: palette.vermillion, error: palette.vermillion, exceeded: palette.vermillion, lost: palette.vermillion, '5xx': palette.vermillion,
  cancelled: palette.grey, '3xx': palette.grey,
  timedout: palette.orange, capped: palette.yellow, output: palette.orange, alert: palette.orange, parked: palette.orange, '4xx': palette.orange,
  waitingforapproval: palette.sky, cache_read: palette.sky, cache_write: palette.purple, reasoning: palette.green,
};
const ds = {
  prom: { type: 'prometheus', uid: '${DS_PROMETHEUS}' },
  loki: { type: 'loki', uid: '${DS_LOKI}' },
  tempo: { type: 'tempo', uid: '${DS_TEMPO}' },
};
const typeHeight = { stat: 4, bargauge: 6, timeseries: 8, 'state-timeline': 6, table: 9, logs: 12, heatmap: 9, traces: 12 };
const dashboardTitles = { 'lari-overview': 'Environment overview', 'lari-agents': 'Agents and runs', 'lari-models': 'Models and cost', 'lari-infra': 'Infrastructure', 'lari-rag': 'RAG and memory', 'lari-api': 'API and platform', 'lari-logs': 'Logs and traces', 'lari-rightsizing': 'Rightsizing' };

const byName = Object.fromEntries(metrics.metrics.map((m) => [m.name, m]));
const entryAvailable = (e) => e.status === 'exists' || e.status === 'derived' || (e.status === 'external' && (e.job === 'any' || sources.includes(e.job)));
const needOk = (need) => {
  const parts = need.split('.');
  const e = byName[parts[0]];
  if (!e) throw new Error('unknown need ' + need);
  return entryAvailable(e) && (parts.length === 1 || !(parts[1] in (e.plannedLabels ?? {})));
};
const panelOk = (p) => includePlanned || (p.needs ?? []).every(needOk);

const sub = (e) => Object.keys(matchers).sort().reduce((acc, k) => acc.split(k).join(matchers[k]), e);
const dsKind = (q) => q.ds ?? 'prom';
const target = (q, i) => {
  const kind = dsKind(q);
  const b = { refId: String.fromCharCode(65 + i), datasource: ds[kind] };
  if (kind === 'prom') return { ...b, expr: sub(q.e), legendFormat: q.l ?? '', instant: q.instant ?? false, range: !(q.instant ?? false), editorMode: 'code', ...(q.fmt !== undefined ? { format: q.fmt } : {}), ...(q.e.includes('[$interval]') ? { interval: '$interval' } : {}) };
  if (kind === 'loki') return { ...b, expr: sub(q.e), queryType: q.instant ? 'instant' : 'range', legendFormat: q.l ?? '', editorMode: 'code' };
  return { ...b, queryType: 'traceql', query: q.e, limit: q.limit ?? 20, tableType: 'traces' };
};
const has = (o, k) => Object.hasOwn(o, k);
const steps = (p) => {
  if (has(p, 'inv')) return [{ color: palette.vermillion, value: null }, ...(p.inv.length > 1 ? [{ color: palette.orange, value: p.inv[0] }, { color: palette.blue, value: p.inv[1] }] : [{ color: palette.blue, value: p.inv[0] }])];
  if (has(p, 'thr')) return [{ color: palette.blue, value: null }, ...(p.thr[0] !== null ? [{ color: palette.orange, value: p.thr[0] }] : []), ...(p.thr.length > 1 && p.thr[1] !== null ? [{ color: palette.vermillion, value: p.thr[1] }] : [])];
  if (has(p, 'line')) return [{ color: palette.blue, value: null }, { color: palette.vermillion, value: p.line }];
  return [{ color: palette.blue, value: null }];
};
const field = (p, key, name) => (has(p, key) ? { [name]: p[key] } : {});
const baseDefaults = (p) => ({ unit: p.unit ?? 'short', thresholds: { mode: 'absolute', steps: steps(p) }, mappings: p.mappings ?? [], ...field(p, 'decimals', 'decimals'), ...field(p, 'max', 'max'), ...field(p, 'noValue', 'noValue') });
const colorOverride = (name) => ({ matcher: { id: 'byName', options: name }, properties: [{ id: 'color', value: { mode: 'fixed', fixedColor: seriesColor[name] } }] });
const dashOverride = (regex) => ({ matcher: { id: 'byRegexp', options: regex }, properties: [{ id: 'custom.lineStyle', value: { fill: 'dash', dash: [10, 10] } }] });
const overrides = (p) => [...(p.colors ?? []).map(colorOverride), ...(has(p, 'dashed') ? [dashOverride(p.dashed)] : []), ...(p.overrides ?? [])];
const legend = (p) => {
  const mode = p.legend ?? 'table';
  if (mode === 'table') return { displayMode: 'table', placement: 'bottom', showLegend: true, calcs: ['mean', 'max', 'lastNotNull'] };
  if (mode === 'list') return { displayMode: 'list', placement: 'bottom', showLegend: true, calcs: [] };
  return { displayMode: 'list', placement: 'bottom', showLegend: false, calcs: [] };
};
const reduce = () => ({ calcs: ['lastNotNull'], fields: '', values: false });

const typeConfig = (p) => {
  if (p.type === 'stat') return {
    fieldConfig: { defaults: { ...baseDefaults(p), color: { mode: 'thresholds' } }, overrides: overrides(p) },
    options: { reduceOptions: reduce(), colorMode: 'value', graphMode: p.graph ?? 'none', textMode: p.text ?? 'auto', justifyMode: 'auto', orientation: 'auto', ...(p.valueSize ? { text: { valueSize: p.valueSize } } : {}) },
  };
  if (p.type === 'timeseries') return {
    fieldConfig: {
      defaults: {
        ...baseDefaults(p), min: p.min ?? 0, color: { mode: 'palette-classic' },
        custom: {
          drawStyle: p.bars ? 'bars' : 'line', lineWidth: 1, fillOpacity: p.bars ? 60 : p.stack ? 20 : 0,
          stacking: { mode: p.stack ? 'normal' : 'none', group: 'A' }, showPoints: 'auto', spanNulls: false, lineInterpolation: 'linear', axisPlacement: 'auto',
          thresholdsStyle: { mode: has(p, 'line') ? 'line' : 'off' },
        },
      },
      overrides: overrides(p),
    },
    options: { legend: legend(p), tooltip: { mode: 'multi', sort: 'desc' } },
  };
  if (p.type === 'bargauge') return {
    fieldConfig: { defaults: { ...baseDefaults(p), min: p.min ?? 0, color: { mode: 'thresholds' } }, overrides: overrides(p) },
    options: { reduceOptions: reduce(), orientation: 'horizontal', displayMode: 'gradient', valueMode: 'color', showUnfilled: true, namePlacement: 'auto', sizing: 'auto', minVizHeight: 10, minVizWidth: 0 },
  };
  if (p.type === 'table') return {
    fieldConfig: { defaults: { ...baseDefaults(p), custom: { align: 'auto', cellOptions: { type: 'auto' }, inspect: false } }, overrides: overrides(p) },
    options: { showHeader: true, cellHeight: 'sm', footer: { show: false, reducer: ['sum'], fields: '' } },
  };
  if (p.type === 'state-timeline') return {
    fieldConfig: { defaults: { ...baseDefaults(p), color: { mode: 'fixed', fixedColor: '#0072B2' }, custom: { fillOpacity: 70, lineWidth: 0 } }, overrides: overrides(p) },
    options: { showValue: 'auto', mergeValues: true, rowHeight: 0.9, alignValue: 'left', legend: { displayMode: 'list', placement: 'bottom', showLegend: true }, tooltip: { mode: 'single', sort: 'none' } },
  };
  if (p.type === 'heatmap') return {
    fieldConfig: { defaults: baseDefaults(p), overrides: [] },
    options: { calculate: false, cellGap: 1, color: { mode: 'scheme', scheme: 'Blues', fill: 'dark-blue', scale: 'exponential', exponent: 0.5, steps: 64, reverse: false }, yAxis: { axisPlacement: 'left', reverse: false }, legend: { show: true }, tooltip: { show: true, yHistogram: false } },
  };
  return {
    fieldConfig: { defaults: {}, overrides: [] },
    options: { showTime: true, showLabels: false, wrapLogMessage: true, prettifyLogMessage: false, enableLogDetails: true, sortOrder: 'Descending', dedupStrategy: 'none' },
  };
};
const numericId = (id) => { const parts = id.slice(1).split('-'); return parseInt(parts[0], 10) * 100 + parseInt(parts[1], 10); };
const panelLinks = (p) => (p.links ?? []).map((uid) => ({ title: 'Open ' + dashboardTitles[uid], url: '/d/' + uid + '?${__url_time_range}&${__all_variables}', targetBlank: true }));
const build = (p, grid) => ({
  id: numericId(p.id), type: p.type, title: p.title, description: p.desc, gridPos: grid, datasource: ds[dsKind(p.q[0])],
  targets: p.q.map((q, i) => target(q, i)), links: panelLinks(p), ...typeConfig(p), ...(has(p, 'transformations') ? { transformations: p.transformations } : {}),
});
const sumOf = (arr) => arr.reduce((a, b) => a + b, 0);
const placeRow = (ps, y) => {
  const n = ps.length;
  const total = sumOf(ps.map((p) => p.w));
  const shares = ps.map((p) => Math.floor((p.w * 24) / total));
  const spare = 24 - sumOf(shares);
  const widths = shares.map((s, i) => s + (i < spare ? 1 : 0));
  const xs = widths.map((_, i) => sumOf(widths.slice(0, i)));
  return ps.map((p, i) => build(p, { x: xs[i], y, w: widths[i], h: p.h ?? typeHeight[p.type] }));
};
const layout = (panels, y0) => {
  const rows = [...new Set(panels.map((p) => p.row))].sort((a, b) => a - b);
  const heights = rows.map((r) => Math.max(0, ...panels.filter((p) => p.row === r).map((p) => p.h ?? typeHeight[p.type])));
  const ys = rows.map((_, i) => y0 + sumOf(heights.slice(0, i)));
  return { panels: rows.flatMap((r, i) => placeRow(panels.filter((p) => p.row === r), ys[i])), height: sumOf(heights) };
};
const rowPanel = (section, index, y, children, collapsed) => ({ id: 900 + index, type: 'row', title: section.title, collapsed, gridPos: { x: 0, y, w: 24, h: 1 }, panels: children });
const layoutSections = (sections) => {
  const present = sections.map((s) => ({ ...s, panels: s.panels.filter(panelOk) })).filter((s) => s.panels.length > 0);
  let acc = { y: 0, panels: [] };
  present.forEach((s, i) => {
    const titled = (s.title ?? null) !== null;
    const placed = layout(s.panels, titled ? acc.y + 1 : acc.y);
    if (!titled) acc = { y: acc.y + placed.height, panels: [...acc.panels, ...placed.panels] };
    else if (s.collapsed ?? true) acc = { y: acc.y + 1, panels: [...acc.panels, rowPanel(s, i, acc.y, placed.panels, true)] };
    else acc = { y: acc.y + 1 + placed.height, panels: [...acc.panels, rowPanel(s, i, acc.y, [], false), ...placed.panels] };
  });
  return acc.panels;
};
const datasourceVariable = (name, label, type, current) => ({ name, label, type: 'datasource', query: type, hide: 2, refresh: 1, regex: '', multi: false, includeAll: false, options: [], current: { selected: false, text: current.text, value: current.uid }, skipUrlSync: false });
const queryVariable = (name, label, query, extra) => ({
  name, label, type: 'query', datasource: ds.prom, definition: query, query: { qryType: 1, query, refId: 'PrometheusVariableQueryEditor-VariableQuery' },
  refresh: 1, sort: 1, regex: '', multi: true, includeAll: true, allValue: '.*', current: { selected: true, text: ['All'], value: ['$__all'] }, hide: 0, options: [], skipUrlSync: false, ...extra,
});
const variableTable = {
  environment: queryVariable('environment', 'Environment', 'label_values(up{job="lari-api"}, environment)', {}),
  agent: queryVariable('agent', 'Agent', 'label_values(lari_agent_runs_total{environment=~"$environment"}, agent)', {}),
  tool: queryVariable('tool', 'Tool', 'label_values(lari_tool_invocations_total{environment=~"$environment"}, tool)', {}),
  provider: queryVariable('provider', 'Provider', 'label_values(lari_model_calls_total{environment=~"$environment"}, provider)', {}),
  model: queryVariable('model', 'Model', 'label_values(lari_model_calls_total{environment=~"$environment", provider=~"$provider"}, model)', {}),
  currency: queryVariable('currency', 'Currency', 'label_values(lari_model_cost_total{environment=~"$environment"}, currency)', { multi: false, includeAll: false, current: {} }),
  project: queryVariable('project', 'Project or namespace', 'label_values(container_memory_working_set_bytes, compose_project)', {}),
  service: queryVariable('service', 'Service', 'label_values(container_memory_working_set_bytes{compose_project=~"$project", service!="POD", service!~"(.*-)?kubelet"}, service)', {}),
  status: { name: 'status', label: 'Status', type: 'custom', query: 'completed,failed,cancelled,timedout,capped,waitingforapproval', multi: true, includeAll: true, allValue: '.*', current: { selected: true, text: ['All'], value: ['$__all'] }, hide: 0, options: [], skipUrlSync: false },
  route_group: { name: 'route_group', label: 'Route group', type: 'custom', query: 'Runs : (?i)/?api/lari/runs.*,Approvals : (?i)/?api/lari/(approvals|cli-approvals).*,Budgets : (?i)/?api/lari/budgets.*,Memories : (?i)/?api/lari/memories.*,Agents and sessions : (?i)/?api/lari/(agents|sessions|chat|status).*,Administration : (?i)/?api/admin.*,Authentication : (?i)/?api/auth.*,Modules : (?i)/?api/modules.*,Uploads : (?i)/?api/fileupload.*,Run hub : (?i)/?hubs/lari/runs.*,Demos : (?i)/?api/demo.*,Health : (?i)/?health.*', multi: false, includeAll: true, allValue: '.*', current: { selected: true, text: 'All', value: '$__all' }, hide: 0, options: [], skipUrlSync: false },
  window: { name: 'window', label: 'Window', type: 'custom', query: '1d,3d,7d,14d', multi: false, includeAll: false, current: { selected: false, text: '1d', value: '1d' }, hide: 0, options: [], skipUrlSync: false },
  tenant_hash: { name: 'tenant_hash', label: 'Tenant hash (12 hex characters)', type: 'textbox', query: '.*', current: { selected: false, text: '.*', value: '.*' }, hide: 0, options: [{ selected: true, text: '.*', value: '.*' }], skipUrlSync: false },
  user_hash: { name: 'user_hash', label: 'User hash (16 hex characters)', type: 'textbox', query: '.*', current: { selected: false, text: '.*', value: '.*' }, hide: 0, options: [{ selected: true, text: '.*', value: '.*' }], skipUrlSync: false },
  session_id: { name: 'session_id', label: 'Session id', type: 'textbox', query: '.*', current: { selected: false, text: '.*', value: '.*' }, hide: 0, options: [{ selected: true, text: '.*', value: '.*' }], skipUrlSync: false },
  run_id: { name: 'run_id', label: 'Run id', type: 'textbox', query: '', current: { selected: false, text: '', value: '' }, hide: 0, options: [{ selected: true, text: '', value: '' }], skipUrlSync: false },
  interval: { name: 'interval', label: 'Step', type: 'interval', query: '1m,5m,15m,1h', auto: true, auto_count: 30, auto_min: '10s', current: { selected: false, text: 'auto', value: '$__auto_interval_interval' }, hide: 0, options: [], refresh: 2, skipUrlSync: false },
};
const variablesFor = (spec) => [
  datasourceVariable('DS_PROMETHEUS', 'Prometheus', 'prometheus', { text: 'Prometheus', uid: 'lari-prometheus' }),
  datasourceVariable('DS_LOKI', 'Loki', 'loki', { text: 'Loki', uid: 'lari-loki' }),
  datasourceVariable('DS_TEMPO', 'Tempo', 'tempo', { text: 'Tempo', uid: 'lari-tempo' }),
  ...spec.variables.map((name) => variableTable[name]),
];
const annotationsFor = (spec) => {
  const hasEnv = spec.variables.includes('environment');
  const lokiEnv = hasEnv ? ', deployment_environment=~"$environment"' : '';
  const promEnv = hasEnv ? ', environment=~"$environment"' : '';
  return [
    { name: 'API started', datasource: ds.loki, enable: true, iconColor: palette.sky, expr: '{service_name="lari-api"' + lokiEnv + '} |= "Application started"', titleFormat: 'API started' },
    { name: 'Container restarted', datasource: ds.prom, enable: true, iconColor: palette.orange, expr: 'changes(container_start_time_seconds{service=~"api|mongodb|redis|qdrant|neo4j"}[$__interval]) > 0', titleFormat: '{{service}} restarted', step: '1m' },
    { name: 'Budget exceeded', datasource: ds.prom, enable: true, iconColor: palette.vermillion, expr: 'increase(lari_budget_outcomes_total{outcome="exceeded"' + promEnv + '}[$__interval]) > 0', titleFormat: 'Budget exceeded', step: '1m' },
    { name: 'Alert firing', datasource: ds.prom, enable: true, iconColor: palette.purple, expr: 'ALERTS{alertstate="firing", alertname=~"Lari.*"}', titleFormat: '{{alertname}}', step: '1m' },
  ];
};
const dashboard = (spec) => ({
  id: null, uid: spec.uid, title: spec.title, description: spec.description, tags: ['lari', 'lari-set-' + chartSet, ...(spec.tags ?? [])],
  schemaVersion: 39, version: 1, editable: false, graphTooltip: 1, liveNow: false, fiscalYearStartMonth: 0, timezone: 'browser', refresh: '30s',
  time: { from: 'now-6h', to: 'now' },
  timepicker: { refresh_intervals: ['30s', '1m', '5m', '15m'], time_options: ['5m', '15m', '1h', '6h', '12h', '24h', '2d', '7d', '14d', '30d'] },
  links: [{ type: 'dashboards', title: 'Lari dashboards', tags: ['lari'], asDropdown: true, includeVars: true, keepTime: true, targetBlank: false, icon: 'external link', tooltip: '', url: '' }],
  templating: { list: variablesFor(spec) }, annotations: { list: annotationsFor(spec) }, panels: layoutSections(spec.sections),
});

// go-jsonnet prints a number with 17 significant digits ("%.17g"): 0.05 is written 0.050000000000000003. Integers print plainly.
function jsonnetNumber(n) {
  if (Number.isInteger(n) && Math.abs(n) < 1e17) return String(n);
  let t = n.toPrecision(17);
  if (t.includes('e')) {
    const [m, e] = t.split('e');
    const mant = m.includes('.') ? m.replace(/0+$/, '').replace(/\.$/, '') : m;
    const sign = e.startsWith('-') ? '-' : '+';
    return mant + 'e' + sign + e.replace(/^[+-]/, '').padStart(2, '0');
  }
  return t.includes('.') ? t.replace(/0+$/, '').replace(/\.$/, '') : t;
}

// jsonnet's manifest format: 3-space indent, sorted keys, "[ ]" and "{ }" for empty containers, a trailing newline.
function ser(v, ind) {
  if (v === null) return 'null';
  if (typeof v === 'boolean') return String(v);
  // go-jsonnet prints a number that is not an integer with 17 significant digits (0.05 is 0.050000000000000003), trailing zeros removed.
  if (typeof v === 'number') return Number.isInteger(v) ? String(v) : v.toPrecision(17).replace(/(\.\d*?)0+$/, '$1').replace(/\.$/, '');
  if (typeof v === 'string') return JSON.stringify(v);
  const inner = ind + '   ';
  if (Array.isArray(v)) return v.length === 0 ? '[ ]' : '[\n' + v.map((x) => inner + ser(x, inner)).join(',\n') + '\n' + ind + ']';
  const keys = Object.keys(v).sort();
  return keys.length === 0 ? '{ }' : '{\n' + keys.map((k) => inner + JSON.stringify(k) + ': ' + ser(v[k], inner)).join(',\n') + '\n' + ind + '}';
}

mkdirSync(outDir, { recursive: true });
for (const { spec } of loadAllSpecs(join(base, 'src'))) {
  const text = ser(dashboard(spec), '') + '\n';
  writeFileSync(join(outDir, spec.uid + '.json'), text);
  const flat = JSON.parse(text).panels.flatMap((p) => [p, ...(p.panels ?? [])]).filter((p) => p.type !== 'row');
  console.log(spec.uid, flat.length, 'panels', text.length, 'bytes');
}
