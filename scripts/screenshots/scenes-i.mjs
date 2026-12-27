// Scenes, part I: the Grafana dashboards of the observability overlay taken from the local Grafana (default http://127.0.0.1:3001).
// Grafana is signed in with HTTP basic auth on every request, so no login form is ever drawn and no avatar appears (the kiosk view has no header).
// The admin password comes from the environment (GRAFANA_ADMIN_PASSWORD) or, when that is unset, is read once from the state file of the local stack
// ($LARI_STATE_DIR/env, default ~/.local/state/lari-local/env). It is held in memory only: never printed, logged or written to a file, and it is not part of any picture.
import { readFileSync } from 'node:fs';
import { homedir } from 'node:os';
import { join } from 'node:path';
import { shot, maskNamesIn } from './lib.mjs';

export const GRAFANA = (process.env.GRAFANA_URL || 'http://127.0.0.1:3001').replace(/\/$/, '');
const GRAFANA_USER = process.env.GRAFANA_ADMIN_USER || 'admin';
/** One range for every dashboard so that the images can be compared. */
export const RANGE = { from: process.env.GRAFANA_FROM || 'now-30m', to: process.env.GRAFANA_TO || 'now' };
/** The uid prefix of the dashboards: a shared Grafana that keeps them in a folder of their own can give them another one. */
const PREFIX = process.env.GRAFANA_DASHBOARD_PREFIX || 'lari-';
const TRACE_RANGE = { from: 'now-3h', to: 'now' };

let secret;
function grafanaPassword() {
  if (secret) return secret;
  secret = process.env.GRAFANA_ADMIN_PASSWORD;
  if (!secret) {
    const stateFile = join(process.env.LARI_STATE_DIR || join(homedir(), '.local', 'state', 'lari-local'), 'env');
    try {
      const line = readFileSync(stateFile, 'utf8').split('\n').map((l) => l.trim()).find((l) => l.startsWith('GRAFANA_ADMIN_PASSWORD='));
      secret = line ? line.slice('GRAFANA_ADMIN_PASSWORD='.length) : undefined;
    } catch { /* reported below, without any detail of the command output */ }
  }
  if (!secret) throw new Error('Grafana password not available: set GRAFANA_ADMIN_PASSWORD or make the state file of the local stack readable.');
  return secret;
}

/** A page of a fresh context that carries the basic-auth header for the Grafana origin only. */
async function grafanaPage(browser, { width = 1440, height = 1000, dark = false } = {}) {
  const ctx = await browser.newContext({
    viewport: { width, height }, deviceScaleFactor: 1, colorScheme: dark ? 'dark' : 'light', locale: 'en-US', timezoneId: 'UTC',
  });
  ctx.setDefaultTimeout(20000);
  const auth = 'Basic ' + Buffer.from(`${GRAFANA_USER}:${grafanaPassword()}`).toString('base64');
  // The header goes to Grafana only (the page loads nothing else, but a route keeps it from ever reaching another origin).
  await ctx.route(`${GRAFANA}/**`, (route) => route.continue({ headers: { ...route.request().headers(), authorization: auth } }));
  // the profile picture of the admin account (Grafana's own avatar service) is never drawn
  await ctx.addInitScript(() => { const css = 'img[src*="avatar"], [aria-label="Profile"], [data-testid*="Profile"] { visibility: hidden !important; }'; const add = () => { const st = document.createElement('style'); st.textContent = css; document.head.appendChild(st); }; if (document.head) add(); else document.addEventListener('DOMContentLoaded', add); });
  await maskNamesIn(ctx);
  return ctx.newPage();
}

/** Calls the Grafana HTTP API with the same credentials (used to find the uids and a trace id; nothing is changed). */
async function grafanaApi(path) {
  const res = await fetch(GRAFANA + path, { headers: { authorization: 'Basic ' + Buffer.from(`${GRAFANA_USER}:${grafanaPassword()}`).toString('base64') } });
  if (!res.ok) throw new Error(`Grafana ${path} -> ${res.status}`);
  return res.json();
}

/** Waits until the panels stopped loading (no spinner, no loading bar) or the timeout, then a short pause for the last repaint. */
async function panelsSettled(page, ms = 1500) {
  await page.waitForLoadState('networkidle').catch(() => {});
  await page.waitForFunction(() => !document.querySelector('[aria-label="Panel loading bar"], [data-testid="Spinner"], .panel-loading'), null, { timeout: 25000 }).catch(() => {});
  await page.waitForTimeout(ms);
}

/** Sizes the window to the dashboard (its scroll container) so the picture is the whole dashboard, up to max. Lazy panels draw when they are in view. */
async function growToContent(page, { max = 4200 } = {}) {
  const width = page.viewportSize().width;
  for (let i = 0; i < 3; i++) {
    const h = await page.evaluate(() => {
      const els = [document.scrollingElement, ...document.querySelectorAll('[data-testid="data-testid Dashboard canvas scroll"], .scrollbar-view, main, [class*="scrollbar-view"]')];
      return Math.max(...els.filter(Boolean).map((e) => e.scrollHeight));
    });
    const next = Math.min(max, Math.max(900, h + 4));
    await page.setViewportSize({ width, height: next });
    await panelsSettled(page, 1800);
    if (next >= h || next >= max) break;
  }
}

const DASHBOARDS = [
  ['grafana-overview', 'lari-overview'], ['grafana-agents', 'lari-agents'], ['grafana-models', 'lari-models'], ['grafana-rag', 'lari-rag'],
  ['grafana-api', 'lari-api'], ['grafana-infra', 'lari-infra'], ['grafana-logs', 'lari-logs'], ['grafana-rightsizing', 'lari-rightsizing'],
];

const BASE_AGENTS = ['DefaultAgent', 'lari-demo-triage', 'lari-demo-docs-assistant', 'lari-demo-ops-assistant', 'lari-demo-analyst', 'lari-demo-extractor', 'lari-demo-minimal'];

/** GRAFANA_AGENTS (comma separated) chooses other agents on a stack that does not hold the base data. */
const AGENTS = process.env.GRAFANA_AGENTS ? process.env.GRAFANA_AGENTS.split(',') : BASE_AGENTS;

export const scenes = {};
for (const [slug, uid] of DASHBOARDS) {
  scenes[slug] = async ({ browser }) => {
    const p = await grafanaPage(browser);
    // kiosk: no menu, no search bar, no user avatar; a fixed range; the dashboard variables keep their defaults
    // the Agent variable of the agents dashboard lists the agents the real tests created for a few minutes (`lari-demo-tmp-*`): the picture chooses the agents of the base data
    const agents = uid === 'lari-agents' ? AGENTS.map((a) => '&var-agent=' + encodeURIComponent(a)).join('') : '';
    await p.goto(`${GRAFANA}/d/${uid.replace('lari-', PREFIX)}?orgId=1&from=${RANGE.from}&to=${RANGE.to}${agents}&kiosk`, { waitUntil: 'domcontentloaded' });
    await panelsSettled(p, 2500);
    await growToContent(p, { max: uid === 'lari-infra' ? 6500 : 4800 });
    await shot(p, slug); await p.context().close();
  };
}

/** The RAG dashboard with the row "Memory retrieval" opened (the rows of a dashboard start collapsed). */
scenes['grafana-rag-memory'] = async ({ browser }) => {
  const p = await grafanaPage(browser);
  await p.goto(`${GRAFANA}/d/${PREFIX}rag?orgId=1&from=${RANGE.from}&to=${RANGE.to}&kiosk`, { waitUntil: 'domcontentloaded' });
  await panelsSettled(p, 2500);
  await p.getByText('Memory retrieval', { exact: true }).first().click(); await p.waitForTimeout(800);
  await growToContent(p, { max: 4800 });
  await p.getByText('Memory retrieval', { exact: true }).first().evaluate((e) => e.scrollIntoView({ block: 'start' })).catch(() => {});
  await p.waitForTimeout(1500);
  await shot(p, 'grafana-rag-memory'); await p.context().close();
};

/** The data sources list and the test of the metrics source (Save & test only reads: "Data source is working"). */
scenes['grafana-datasources'] = async ({ browser }) => {
  const p = await grafanaPage(browser, { height: 760 });
  await p.goto(`${GRAFANA}/connections/datasources`, { waitUntil: 'domcontentloaded' });
  await panelsSettled(p, 1500);
  await shot(p, 'grafana-datasources'); await p.context().close();
};
scenes['grafana-datasource-health'] = async ({ browser }) => {
  const sources = await grafanaApi('/api/datasources');
  const prom = sources.find((s) => s.type === 'prometheus');
  if (!prom) throw new Error('No Prometheus data source');
  const p = await grafanaPage(browser, { height: 1000 });
  await p.goto(`${GRAFANA}/connections/datasources/edit/${prom.uid}`, { waitUntil: 'domcontentloaded' });
  await panelsSettled(p, 1000);
  await p.getByRole('button', { name: /Save & test|Test/ }).first().click();
  await p.getByText(/successfully|is working|Successfully/i).first().waitFor({ timeout: 20000 }).catch(() => {});
  await p.getByText(/successfully|is working/i).first().evaluate((e) => e.scrollIntoView({ block: 'center' })).catch(() => {});
  await p.waitForTimeout(800);
  await shot(p, 'grafana-datasource-health'); await p.context().close();
};
/** One Tempo trace (the newest trace of the API service in the last three hours), opened in Explore. Skipped when Tempo is not installed or has no trace. */
scenes['grafana-tempo-trace'] = async ({ browser }) => {
  const sources = await grafanaApi('/api/datasources');
  const tempo = sources.find((s) => s.type === 'tempo');
  if (!tempo) { console.log('SKIP grafana-tempo-trace: no Tempo data source'); return; }
  const now = Math.floor(Date.now() / 1000);
  const found = await grafanaApi(`/api/datasources/proxy/uid/${tempo.uid}/api/search?limit=20&start=${now - 10800}&end=${now}&minDuration=1s`);
  // among the newest traces take the one with the most spans (up to 24), so that the trace view shows a real tree
  let hit, spans = 0;
  for (const t of (found.traces || []).slice(0, 12)) {
    try {
      const full = await grafanaApi(`/api/datasources/proxy/uid/${tempo.uid}/api/traces/${t.traceID}`);
      const n = JSON.stringify(full).split('"spanId"').length - 1;
      if (n > spans && n <= 24) { hit = t; spans = n; }
    } catch { /* a trace that cannot be read is skipped */ }
  }
  if (!hit) { console.log('SKIP grafana-tempo-trace: no trace in the last 3 hours'); return; }
  const left = encodeURIComponent(JSON.stringify({ datasource: tempo.uid, queries: [{ refId: 'A', queryType: 'traceql', query: hit.traceID }], range: TRACE_RANGE }));
  const p = await grafanaPage(browser, { height: 1500 });
  await p.goto(`${GRAFANA}/explore?orgId=1&left=${left}`, { waitUntil: 'domcontentloaded' });
  await panelsSettled(p, 3000);
  // the picture is the query and the trace tree (no Grafana menu, no profile)
  const height = Math.min(1400, 740 + spans * 32 + 24);
  await p.waitForTimeout(500);
  await shot(p, 'grafana-tempo-trace', { clip: { x: 300, y: 40, width: 1140, height } }); await p.context().close();
};
