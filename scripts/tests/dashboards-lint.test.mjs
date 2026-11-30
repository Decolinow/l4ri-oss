// One negative fixture per rule of scripts/observability/dashboards/lint.mjs, and the committed dashboards must pass it.
import assert from 'node:assert/strict';
import { test } from 'node:test';
import { lintDashboard, lintDirectory, SHARED_ANNOTATIONS } from '../observability/dashboards/lint.mjs';

const prom = { type: 'prometheus', uid: '${DS_PROMETHEUS}' };

function panel(id, x, y, w, extra = {}) {
  return {
    id,
    type: 'stat',
    title: `Panel ${id}`,
    description: 'A description that is long enough to pass the length rule of the lint.',
    gridPos: { x, y, w, h: 4 },
    datasource: prom,
    targets: [{ datasource: prom, expr: 'sum(increase(lari_agent_runs_total[$__range]))', refId: 'A' }],
    fieldConfig: { defaults: { unit: 'short', thresholds: { mode: 'absolute', steps: [{ color: '#0072B2', value: null }, { color: '#E69F00', value: 1 }] } }, overrides: [] },
    ...extra,
  };
}

function valid() {
  return {
    uid: 'lari-test',
    title: 'Test',
    tags: ['lari'],
    graphTooltip: 1,
    refresh: '30s',
    time: { from: 'now-6h', to: 'now' },
    templating: { list: ['DS_PROMETHEUS', 'DS_LOKI', 'DS_TEMPO'].map((name) => ({ name })) },
    annotations: { list: SHARED_ANNOTATIONS.map((name) => ({ name })) },
    panels: [panel(1, 0, 0, 12), panel(2, 12, 0, 12)],
  };
}

const lint = (dashboard, context) => lintDashboard(dashboard, context);
const has = (errors, text) => assert.ok(errors.some((error) => error.includes(text)), `expected "${text}" in:\n${errors.join('\n')}`);

test('a valid dashboard has no findings', () => {
  assert.deepEqual(lint(valid()), []);
});

test('structure: duplicate ids and titles, a missing or short description, a missing unit, a bad panel type', () => {
  const dashboard = valid();
  dashboard.panels[1].id = 1;
  dashboard.panels[1].title = dashboard.panels[0].title;
  has(lint(dashboard), 'duplicate panel id');
  has(lint(dashboard), 'duplicate panel title');
  const short = valid();
  short.panels[0].description = 'too short';
  has(lint(short), 'description needs at least 30 characters');
  const noUnit = valid();
  delete noUnit.panels[0].fieldConfig.defaults.unit;
  has(lint(noUnit), 'needs a unit');
  const type = valid();
  type.panels[0].type = 'piechart';
  has(lint(type), 'panel type piechart is not allowed');
});

test('structure: thresholds must ascend, the grid stays inside 24 columns, rows add up to 24, panels never overlap', () => {
  const thresholds = valid();
  thresholds.panels[0].fieldConfig.defaults.thresholds.steps.push({ color: '#D55E00', value: 0.5 });
  has(lint(thresholds), 'thresholds must ascend');
  const wide = valid();
  wide.panels[1].gridPos.w = 16;
  has(lint(wide), 'outside the 24 columns');
  const short = valid();
  short.panels[1].gridPos.w = 8;
  has(lint(short), 'add up to 20 columns, not 24');
  const overlapping = valid();
  overlapping.panels[1].gridPos = { x: 6, y: 0, w: 12, h: 4 };
  has(lint(overlapping), 'overlap');
});

test('layout: more than 12 panels above the fold, an unexpanded first section, a missing annotation or datasource variable, the wrong refresh', () => {
  const crowded = valid();
  crowded.panels = [];
  for (let row = 0; row < 4; row++) for (let column = 0; column < 4; column++) crowded.panels.push(panel(row * 4 + column + 1, column * 6, row * 4, 6));
  has(lint(crowded), '16 panels sit above the fold');
  const collapsed = valid();
  collapsed.panels.unshift({ id: 900, type: 'row', title: 'Detail', collapsed: true, gridPos: { x: 0, y: 0, w: 24, h: 1 }, panels: [] });
  has(lint(collapsed), 'first section must be expanded');
  const noAnnotation = valid();
  noAnnotation.annotations.list.pop();
  has(lint(noAnnotation), 'shared annotation "Alert firing" is missing');
  const noVariable = valid();
  noVariable.templating.list.pop();
  has(lint(noVariable), 'datasource variable DS_TEMPO is missing');
  const refresh = valid();
  refresh.refresh = '5s';
  has(lint(refresh), 'refresh must be 30s');
});

test('datasources: every uid is one of the three variables', () => {
  const dashboard = valid();
  dashboard.panels[0].targets[0].datasource = { type: 'prometheus', uid: 'lari-prometheus' };
  has(lint(dashboard), 'datasource uid lari-prometheus is not one of the datasource variables');
});

test('design: a colour outside the palette and an explicit text colour are rejected', () => {
  const dashboard = valid();
  dashboard.panels[0].fieldConfig.defaults.thresholds.steps[1].color = '#FF0000';
  has(lint(dashboard), 'colour #FF0000 is outside the palette');
  const text = valid();
  text.panels[0].fieldConfig.overrides = [{ matcher: { id: 'byName', options: 'x' }, properties: [{ id: 'custom.textColor', value: '#000000' }] }];
  has(lint(text), 'text and background colours are never set explicitly');
});

test('design: cost panels use 6 decimals and stay per currency', () => {
  const dashboard = valid();
  dashboard.panels[0].targets[0].expr = 'sum by (currency) (increase(lari_model_cost_total[$__range]))';
  has(lint(dashboard), 'cost panels use 6 decimals');
  dashboard.panels[0].fieldConfig.defaults.decimals = 6;
  assert.deepEqual(lint(dashboard), []);
  dashboard.panels[0].targets[0].expr = 'sum(increase(lari_model_cost_total[$__range]))';
  has(lint(dashboard), 'must stay per currency');
});

test('queries: a literal range, a histogram_quantile without sum by (le) of a bucket rate, an unbounded topk, the raw tenant label', () => {
  const range = valid();
  range.panels[0].targets[0].expr = 'sum(increase(lari_agent_runs_total[10m]))';
  has(lint(range), 'increase over [10m]');
  const quantile = valid();
  quantile.panels[0].targets[0].expr = 'histogram_quantile(0.95, sum(rate(lari_agent_run_duration_seconds_count[$__rate_interval])))';
  has(lint(quantile), 'histogram_quantile must take sum by (le');
  const topk = valid();
  topk.panels[0].targets[0].expr = 'topk($n, sum by (agent) (rate(lari_agent_runs_total[$__rate_interval])))';
  has(lint(topk), 'topk needs a numeric limit');
  const tenant = valid();
  tenant.panels[0].targets[0].expr = 'sum by (tenant) (rate(rag_preview_created_total[$__rate_interval]))';
  has(lint(tenant), 'raw tenant label');
});

test('privacy: a legend that names a user id is rejected; data links must point at generated dashboards', () => {
  const legend = valid();
  legend.panels[0].targets[0].legendFormat = '{{user_id}}';
  has(lint(legend), 'names tenant_id, user_id, email or prompt');
  const link = valid();
  link.panels[0].links = [{ title: 'Open', url: '/d/lari-missing?${__url_time_range}' }];
  has(lint(link, { knownUids: new Set(['lari-test']) }), 'lari-missing, which is not a generated dashboard');
});

test('size and encoding: a file over 300 KB and a non-ASCII character are rejected', () => {
  has(lint(valid(), { bytes: 400 * 1024 }), 'limit is 307200');
  const dashboard = valid();
  dashboard.panels[0].description = 'A description with a non-ASCII character é that is long enough.';
  has(lint(dashboard), 'non-ASCII');
});

test('the committed dashboards pass the lint', () => {
  const { files, errors } = lintDirectory();
  assert.ok(files.length > 0);
  assert.deepEqual(errors, []);
});
