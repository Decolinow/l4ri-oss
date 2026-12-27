// The Lari Grafana dashboard library: turns a dashboard definition (src/*.data.libsonnet, pure data) into one Grafana dashboard.
//
//   jsonnet -J . --ext-str sources=lari-api,cadvisor,prometheus,recording-rules --ext-code includePlanned=false --ext-str chartSet=0.1 src/d1-overview.jsonnet
//
// It is written on plain jsonnet (std only) and emits plain Grafana JSON for the pinned Grafana (schemaVersion 39). It owns everything
// that is shared between the dashboards: palette, units and thresholds, panel types, the grid, variables, annotations, links, and the
// gating of a panel by the metric inventory (metrics.json). jsonnet is the source of truth of the generated dashboards.
//
// External variables (set by build.mjs, never by hand):
//   sources         comma-separated scrape sources that the target install has (default: lari-api,cadvisor,prometheus,recording-rules)
//   includePlanned  true builds the panels whose metric does not exist yet as well (documentation and tests only)
//   chartSet        major.minor of the chart, written into the lari-set tag
local metrics = import '../metrics.json';
local matchers = import 'matchers.json';

local sources = std.split(std.extVar('sources'), ',');
local includePlanned = std.extVar('includePlanned');
local chartSet = std.extVar('chartSet');

// ---------------------------------------------------------------- palette (Okabe and Ito, colour-blind safe)
local palette = {
  blue: '#0072B2',
  orange: '#E69F00',
  vermillion: '#D55E00',
  grey: '#999999',
  sky: '#56B4E9',
  purple: '#CC79A7',
  green: '#009E73',
  yellow: '#F0E442',
  black: '#000000',
};

// A status, direction or class keeps its colour on every dashboard.
local seriesColor = {
  completed: palette.blue,
  input: palette.blue,
  ok: palette.blue,
  '2xx': palette.blue,
  failed: palette.vermillion,
  'error': palette.vermillion,
  exceeded: palette.vermillion,
  lost: palette.vermillion,
  '5xx': palette.vermillion,
  cancelled: palette.grey,
  '3xx': palette.grey,
  timedout: palette.orange,
  capped: palette.yellow,
  output: palette.orange,
  alert: palette.orange,
  parked: palette.orange,
  '4xx': palette.orange,
  waitingforapproval: palette.sky,
  cache_read: palette.sky,
  cache_write: palette.purple,
  reasoning: palette.green,
};

local ds = {
  prom: { type: 'prometheus', uid: '${DS_PROMETHEUS}' },
  loki: { type: 'loki', uid: '${DS_LOKI}' },
  tempo: { type: 'tempo', uid: '${DS_TEMPO}' },
};

// Panel heights on the 24-column grid.
local typeHeight = {
  stat: 4,
  bargauge: 6,
  timeseries: 8,
  'state-timeline': 6,
  table: 9,
  logs: 12,
  heatmap: 9,
  traces: 12,
};

local dashboardTitles = {
  'lari-overview': 'Environment overview',
  'lari-agents': 'Agents and runs',
  'lari-models': 'Models and cost',
  'lari-infra': 'Infrastructure',
  'lari-rag': 'RAG and memory',
  'lari-api': 'API and platform',
  'lari-logs': 'Logs and traces',
  'lari-rightsizing': 'Rightsizing',
};

// ---------------------------------------------------------------- gating by the inventory
local byName = { [m.name]: m for m in metrics.metrics };

local entryAvailable(e) =
  e.status == 'exists' || e.status == 'derived' ||
  (e.status == 'external' && (e.job == 'any' || std.member(sources, e.job)));

// A need is "metric" or "metric.label"; a planned label is not available until it is built.
local needOk(need) =
  local parts = std.split(need, '.');
  local e = byName[parts[0]];
  entryAvailable(e) && (std.length(parts) == 1 || !std.objectHas(std.get(e, 'plannedLabels', {}), parts[1]));

local panelOk(p) = includePlanned || std.all([needOk(n) for n in std.get(p, 'needs', [])]);

// ---------------------------------------------------------------- queries
local sub(e) = std.foldl(function(acc, k) std.strReplace(acc, k, matchers[k]), std.objectFields(matchers), e);

local dsKind(q) = std.get(q, 'ds', 'prom');

local target(q, i) =
  local kind = dsKind(q);
  local base = { refId: std.char(65 + i), datasource: ds[kind] };
  if kind == 'prom' then
    base {
      expr: sub(q.e),
      legendFormat: std.get(q, 'l', ''),
      instant: std.get(q, 'instant', false),
      range: !std.get(q, 'instant', false),
      editorMode: 'code',
    } + (if std.objectHas(q, 'fmt') then { format: q.fmt } else {})
    // A query over [$interval] is one bar per step: the minimum step of the target is the variable.
    + (if std.length(std.findSubstr('[$interval]', q.e)) > 0 then { interval: '$interval' } else {})
  else if kind == 'loki' then
    // A stat or a table over a whole range is an instant query; a timeseries or a logs panel is a range query.
    base { expr: sub(q.e), queryType: if std.get(q, 'instant', false) then 'instant' else 'range', legendFormat: std.get(q, 'l', ''), editorMode: 'code' }
  else
    base { queryType: 'traceql', query: q.e, limit: std.get(q, 'limit', 20), tableType: 'traces' };

// ---------------------------------------------------------------- thresholds and field defaults
local steps(p) =
  if std.objectHas(p, 'inv') then
    [{ color: palette.vermillion, value: null }]
    + (if std.length(p.inv) > 1
       then [{ color: palette.orange, value: p.inv[0] }, { color: palette.blue, value: p.inv[1] }]
       else [{ color: palette.blue, value: p.inv[0] }])
  else if std.objectHas(p, 'thr') then
    [{ color: palette.blue, value: null }]
    + (if p.thr[0] != null then [{ color: palette.orange, value: p.thr[0] }] else [])
    + (if std.length(p.thr) > 1 && p.thr[1] != null then [{ color: palette.vermillion, value: p.thr[1] }] else [])
  else if std.objectHas(p, 'line') then
    [{ color: palette.blue, value: null }, { color: palette.vermillion, value: p.line }]
  else
    [{ color: palette.blue, value: null }];

local field(p, key, name) = if std.objectHas(p, key) then { [name]: p[key] } else {};

local baseDefaults(p) =
  { unit: std.get(p, 'unit', 'short'), thresholds: { mode: 'absolute', steps: steps(p) }, mappings: std.get(p, 'mappings', []) }
  + field(p, 'decimals', 'decimals')
  + field(p, 'max', 'max')
  + field(p, 'noValue', 'noValue');

local colorOverride(name) = {
  matcher: { id: 'byName', options: name },
  properties: [{ id: 'color', value: { mode: 'fixed', fixedColor: seriesColor[name] } }],
};

local dashOverride(regex) = {
  matcher: { id: 'byRegexp', options: regex },
  properties: [{ id: 'custom.lineStyle', value: { fill: 'dash', dash: [10, 10] } }],
};

local overrides(p) =
  [colorOverride(n) for n in std.get(p, 'colors', [])]
  + (if std.objectHas(p, 'dashed') then [dashOverride(p.dashed)] else [])
  + std.get(p, 'overrides', []);

local legend(p) =
  local mode = std.get(p, 'legend', 'table');
  if mode == 'table' then { displayMode: 'table', placement: 'bottom', showLegend: true, calcs: ['mean', 'max', 'lastNotNull'] }
  else if mode == 'list' then { displayMode: 'list', placement: 'bottom', showLegend: true, calcs: [] }
  else { displayMode: 'list', placement: 'bottom', showLegend: false, calcs: [] };

local reduce = { calcs: ['lastNotNull'], fields: '', values: false };

// ---------------------------------------------------------------- panel types
local typeConfig(p) =
  if p.type == 'stat' then {
    fieldConfig: { defaults: baseDefaults(p) { color: { mode: 'thresholds' } }, overrides: overrides(p) },
    options: {
      reduceOptions: reduce,
      colorMode: 'value',
      graphMode: std.get(p, 'graph', 'none'),
      textMode: std.get(p, 'text', 'auto'),
      justifyMode: 'auto',
      orientation: 'auto',
    } + (if std.objectHas(p, 'valueSize') then { text: { valueSize: p.valueSize } } else {}),
  }
  else if p.type == 'timeseries' then {
    fieldConfig: {
      defaults: baseDefaults(p) {
        min: std.get(p, 'min', 0),
        color: { mode: 'palette-classic' },
        custom: {
          drawStyle: if std.get(p, 'bars', false) then 'bars' else 'line',
          lineWidth: 1,
          fillOpacity: if std.get(p, 'bars', false) then 60 else if std.get(p, 'stack', false) then 20 else 0,
          stacking: { mode: if std.get(p, 'stack', false) then 'normal' else 'none', group: 'A' },
          showPoints: 'auto',
          spanNulls: false,
          lineInterpolation: 'linear',
          axisPlacement: 'auto',
          thresholdsStyle: { mode: if std.objectHas(p, 'line') then 'line' else 'off' },
        },
      },
      overrides: overrides(p),
    },
    options: { legend: legend(p), tooltip: { mode: 'multi', sort: 'desc' } },
  }
  else if p.type == 'bargauge' then {
    fieldConfig: { defaults: baseDefaults(p) { min: std.get(p, 'min', 0), color: { mode: 'thresholds' } }, overrides: overrides(p) },
    options: {
      reduceOptions: reduce,
      orientation: 'horizontal',
      displayMode: 'gradient',
      valueMode: 'color',
      showUnfilled: true,
      namePlacement: 'auto',
      sizing: 'auto',
      minVizHeight: 10,
      minVizWidth: 0,
    },
  }
  else if p.type == 'table' then {
    fieldConfig: { defaults: baseDefaults(p) { custom: { align: 'auto', cellOptions: { type: 'auto' }, inspect: false } }, overrides: overrides(p) },
    options: { showHeader: true, cellHeight: 'sm', footer: { show: false, reducer: ['sum'], fields: '' } },
  }
  else if p.type == 'state-timeline' then {
    fieldConfig: {
      defaults: baseDefaults(p) { color: { mode: 'fixed', fixedColor: '#0072B2' }, custom: { fillOpacity: 70, lineWidth: 0 } },
      overrides: overrides(p),
    },
    options: {
      showValue: 'auto',
      mergeValues: true,
      rowHeight: 0.9,
      alignValue: 'left',
      legend: { displayMode: 'list', placement: 'bottom', showLegend: true },
      tooltip: { mode: 'single', sort: 'none' },
    },
  }
  else if p.type == 'heatmap' then {
    fieldConfig: { defaults: baseDefaults(p), overrides: [] },
    options: {
      calculate: false,
      cellGap: 1,
      color: { mode: 'scheme', scheme: 'Blues', fill: 'dark-blue', scale: 'exponential', exponent: 0.5, steps: 64, reverse: false },
      yAxis: { axisPlacement: 'left', reverse: false },
      legend: { show: true },
      tooltip: { show: true, yHistogram: false },
    },
  }
  else {
    // logs
    fieldConfig: { defaults: {}, overrides: [] },
    options: {
      showTime: true,
      showLabels: false,
      wrapLogMessage: true,
      prettifyLogMessage: false,
      enableLogDetails: true,
      sortOrder: 'Descending',
      dedupStrategy: 'none',
    },
  };

// Panel ids come from the definition id (D3-07 becomes 307), so a diff of the generated files shows exactly the definitions that changed.
local numericId(id) =
  local parts = std.split(id[1:], '-');
  std.parseInt(parts[0]) * 100 + std.parseInt(parts[1]);

local panelLinks(p) = [
  {
    title: 'Open ' + dashboardTitles[uid],
    url: '/d/' + uid + '?${__url_time_range}&${__all_variables}',
    targetBlank: true,
  }
  for uid in std.get(p, 'links', [])
];

local build(p, grid) =
  {
    id: numericId(p.id),
    type: p.type,
    title: p.title,
    description: p.desc,
    gridPos: grid,
    datasource: ds[dsKind(p.q[0])],
    targets: [target(p.q[i], i) for i in std.range(0, std.length(p.q) - 1)],
    links: panelLinks(p),
  }
  + typeConfig(p)
  + (if std.objectHas(p, 'transformations') then { transformations: p.transformations } else {});

// ---------------------------------------------------------------- layout
local sumOf(arr) = std.foldl(function(a, b) a + b, arr, 0);

// The panels of one row share the 24 columns. When a gated panel drops out of a row, the remaining ones are widened in proportion
// (floor of the share, the columns left over go one each to the first panels), so a row always adds up to 24.
local placeRow(ps, y) =
  local n = std.length(ps);
  local total = sumOf([p.w for p in ps]);
  local shares = [std.floor(ps[i].w * 24 / total) for i in std.range(0, n - 1)];
  local spare = 24 - sumOf(shares);
  local widths = [shares[i] + (if i < spare then 1 else 0) for i in std.range(0, n - 1)];
  local xs = [sumOf(widths[0:i]) for i in std.range(0, n - 1)];
  [build(ps[i], { x: xs[i], y: y, w: widths[i], h: std.get(ps[i], 'h', typeHeight[ps[i].type]) }) for i in std.range(0, n - 1)];

local layout(panels, y0) =
  local rows = std.uniq(std.sort([p.row for p in panels]));
  local heights = [
    std.foldl(function(a, p) std.max(a, std.get(p, 'h', typeHeight[p.type])), [p for p in panels if p.row == r], 0)
    for r in rows
  ];
  local ys = [y0 + sumOf(heights[0:i]) for i in std.range(0, std.length(rows) - 1)];
  {
    panels: std.flattenArrays([placeRow([p for p in panels if p.row == rows[i]], ys[i]) for i in std.range(0, std.length(rows) - 1)]),
    height: sumOf(heights),
  };

local rowPanel(section, index, y, children, collapsed) = {
  id: 900 + index,
  type: 'row',
  title: section.title,
  collapsed: collapsed,
  gridPos: { x: 0, y: y, w: 24, h: 1 },
  panels: children,
};

local layoutSections(sections) =
  local live = [
    s { panels: [p for p in s.panels if panelOk(p)] }
    for s in sections
  ];
  local present = [s for s in live if std.length(s.panels) > 0];
  local step(acc, i) =
    local s = present[i];
    local titled = std.get(s, 'title', null) != null;
    local placed = layout(s.panels, if titled then acc.y + 1 else acc.y);
    if !titled then
      { y: acc.y + placed.height, panels: acc.panels + placed.panels }
    else if std.get(s, 'collapsed', true) then
      { y: acc.y + 1, panels: acc.panels + [rowPanel(s, i, acc.y, placed.panels, true)] }
    else
      { y: acc.y + 1 + placed.height, panels: acc.panels + [rowPanel(s, i, acc.y, [], false)] + placed.panels };
  std.foldl(step, std.range(0, std.length(present) - 1), { y: 0, panels: [] }).panels;

// ---------------------------------------------------------------- variables
local datasourceVariable(name, label, type, current) = {
  name: name,
  label: label,
  type: 'datasource',
  query: type,
  hide: 2,
  refresh: 1,
  regex: '',
  multi: false,
  includeAll: false,
  options: [],
  current: { selected: false, text: current.text, value: current.uid },
  skipUrlSync: false,
};

local queryVariable(name, label, query, extra) = {
  name: name,
  label: label,
  type: 'query',
  datasource: ds.prom,
  definition: query,
  query: { qryType: 1, query: query, refId: 'PrometheusVariableQueryEditor-VariableQuery' },
  refresh: 1,
  sort: 1,
  regex: '',
  multi: true,
  includeAll: true,
  allValue: '.*',
  current: { selected: true, text: ['All'], value: ['$__all'] },
  hide: 0,
  options: [],
  skipUrlSync: false,
} + extra;

local variableTable = {
  environment: queryVariable('environment', 'Environment', 'label_values(up{job="lari-api"}, environment)', {}),
  agent: queryVariable('agent', 'Agent', 'label_values(lari_agent_runs_total{environment=~"$environment"}, agent)', {}),
  tool: queryVariable('tool', 'Tool', 'label_values(lari_tool_invocations_total{environment=~"$environment"}, tool)', {}),
  provider: queryVariable('provider', 'Provider', 'label_values(lari_model_calls_total{environment=~"$environment"}, provider)', {}),
  model: queryVariable('model', 'Model', 'label_values(lari_model_calls_total{environment=~"$environment", provider=~"$provider"}, model)', {}),
  // Currencies are never added together: one currency at a time.
  currency: queryVariable('currency', 'Currency', 'label_values(lari_model_cost_total{environment=~"$environment"}, currency)', {
    multi: false,
    includeAll: false,
    current: {},
  }),
  project: queryVariable('project', 'Project or namespace', 'label_values(container_memory_working_set_bytes, compose_project)', {}),
  service: queryVariable('service', 'Service', 'label_values(container_memory_working_set_bytes{compose_project=~"$project", service!="POD", service!~"(.*-)?kubelet"}, service)', {}),
  status: {
    name: 'status',
    label: 'Status',
    type: 'custom',
    query: 'completed,failed,cancelled,timedout,capped,waitingforapproval',
    multi: true,
    includeAll: true,
    allValue: '.*',
    current: { selected: true, text: ['All'], value: ['$__all'] },
    hide: 0,
    options: [],
    skipUrlSync: false,
  },
  // A custom variable with regex values. Grafana escapes the regex characters of a multi selection, so it is a single select and the
  // queries read it as ${route_group:raw}. The values start with (?i) because a [controller] route keeps the class name ("api/lari/Runs").
  route_group: {
    name: 'route_group',
    label: 'Route group',
    type: 'custom',
    query: 'Runs : (?i)/?api/lari/runs.*,Approvals : (?i)/?api/lari/(approvals|cli-approvals).*,Budgets : (?i)/?api/lari/budgets.*,Memories : (?i)/?api/lari/memories.*,Agents and sessions : (?i)/?api/lari/(agents|sessions|chat|status).*,Administration : (?i)/?api/admin.*,Authentication : (?i)/?api/auth.*,Modules : (?i)/?api/modules.*,Uploads : (?i)/?api/fileupload.*,Run hub : (?i)/?hubs/lari/runs.*,Demos : (?i)/?api/demo.*,Health : (?i)/?health.*',
    multi: false,
    includeAll: true,
    allValue: '.*',
    current: { selected: true, text: 'All', value: '$__all' },
    hide: 0,
    options: [],
    skipUrlSync: false,
  },
  window: {
    name: 'window',
    label: 'Window',
    type: 'custom',
    query: '1d,3d,7d,14d',
    multi: false,
    includeAll: false,
    current: { selected: false, text: '1d', value: '1d' },
    hide: 0,
    options: [],
    skipUrlSync: false,
  },
  tenant_hash: {
    name: 'tenant_hash',
    label: 'Tenant hash (12 hex characters)',
    type: 'textbox',
    query: '.*',
    current: { selected: false, text: '.*', value: '.*' },
    hide: 0,
    options: [{ selected: true, text: '.*', value: '.*' }],
    skipUrlSync: false,
  },
  user_hash: {
    name: 'user_hash',
    label: 'User hash (16 hex characters)',
    type: 'textbox',
    query: '.*',
    current: { selected: false, text: '.*', value: '.*' },
    hide: 0,
    options: [{ selected: true, text: '.*', value: '.*' }],
    skipUrlSync: false,
  },
  session_id: {
    name: 'session_id',
    label: 'Session id',
    type: 'textbox',
    query: '.*',
    current: { selected: false, text: '.*', value: '.*' },
    hide: 0,
    options: [{ selected: true, text: '.*', value: '.*' }],
    skipUrlSync: false,
  },
  run_id: {
    name: 'run_id',
    label: 'Run id',
    type: 'textbox',
    query: '',
    current: { selected: false, text: '', value: '' },
    hide: 0,
    options: [{ selected: true, text: '', value: '' }],
    skipUrlSync: false,
  },
  interval: {
    name: 'interval',
    label: 'Step',
    type: 'interval',
    query: '1m,5m,15m,1h',
    auto: true,
    auto_count: 30,
    auto_min: '10s',
    current: { selected: false, text: 'auto', value: '$__auto_interval_interval' },
    hide: 0,
    options: [],
    refresh: 2,
    skipUrlSync: false,
  },
};

local variablesFor(spec) =
  [
    datasourceVariable('DS_PROMETHEUS', 'Prometheus', 'prometheus', { text: 'Prometheus', uid: 'lari-prometheus' }),
    datasourceVariable('DS_LOKI', 'Loki', 'loki', { text: 'Loki', uid: 'lari-loki' }),
    datasourceVariable('DS_TEMPO', 'Tempo', 'tempo', { text: 'Tempo', uid: 'lari-tempo' }),
  ]
  + [variableTable[name] for name in spec.variables];

// ---------------------------------------------------------------- annotations and navigation
local annotationsFor(spec) =
  local hasEnvironment = std.member(spec.variables, 'environment');
  local lokiEnvironment = if hasEnvironment then ', deployment_environment=~"$environment"' else '';
  local promEnvironment = if hasEnvironment then ', environment=~"$environment"' else '';
  [
    {
      name: 'API started',
      datasource: ds.loki,
      enable: true,
      iconColor: palette.sky,
      expr: '{service_name="lari-api"' + lokiEnvironment + '} |= "Application started"',
      titleFormat: 'API started',
    },
    {
      name: 'Container restarted',
      datasource: ds.prom,
      enable: true,
      iconColor: palette.orange,
      expr: 'changes(container_start_time_seconds{service=~"api|mongodb|redis|qdrant|neo4j"}[$__interval]) > 0',
      titleFormat: '{{service}} restarted',
      step: '1m',
    },
    {
      name: 'Budget exceeded',
      datasource: ds.prom,
      enable: true,
      iconColor: palette.vermillion,
      expr: 'increase(lari_budget_outcomes_total{outcome="exceeded"' + promEnvironment + '}[$__interval]) > 0',
      titleFormat: 'Budget exceeded',
      step: '1m',
    },
    {
      name: 'Alert firing',
      datasource: ds.prom,
      enable: true,
      iconColor: palette.purple,
      expr: 'ALERTS{alertstate="firing", alertname=~"Lari.*"}',
      titleFormat: '{{alertname}}',
      step: '1m',
    },
  ];

// ---------------------------------------------------------------- the dashboard
{
  dashboard(spec):: {
    id: null,
    uid: spec.uid,
    title: spec.title,
    description: spec.description,
    tags: ['lari', 'lari-set-' + chartSet] + std.get(spec, 'tags', []),
    schemaVersion: 39,
    version: 1,
    editable: false,
    graphTooltip: 1,
    liveNow: false,
    fiscalYearStartMonth: 0,
    timezone: 'browser',
    refresh: '30s',
    time: { from: 'now-6h', to: 'now' },
    timepicker: { refresh_intervals: ['30s', '1m', '5m', '15m'], time_options: ['5m', '15m', '1h', '6h', '12h', '24h', '2d', '7d', '14d', '30d'] },
    links: [{
      type: 'dashboards',
      title: 'Lari dashboards',
      tags: ['lari'],
      asDropdown: true,
      includeVars: true,
      keepTime: true,
      targetBlank: false,
      icon: 'external link',
      tooltip: '',
      url: '',
    }],
    templating: { list: variablesFor(spec) },
    annotations: { list: annotationsFor(spec) },
    panels: layoutSections(spec.sections),
  },
}
