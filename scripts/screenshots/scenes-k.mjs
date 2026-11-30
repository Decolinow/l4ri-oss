// Scenes, part K: the memory graph (Administration, Memory, Graph) and the memory policy screens (retrieval, embedding, graph extraction, re-embedding, agent override, template).
// They need Memory:Graph:Enabled on the host and a few memories of the signed-in administrator with finished extraction jobs (node live-memories.mjs up).
// Every scene opens forms and changes values only to photograph them: nothing is saved (the embedding change is refused by the server with the 409 that the picture shows).
import { maskNames } from './display-names.mjs';
import { shot, fit, settle, WEB } from './lib.mjs';
import { open, tab } from './scenes-b.mjs';

/** The window as tall as the picture needs, with the heading of a section scrolled to the top of the content. */
async function focusOn(p, locator, { height = 900, above = 90 } = {}) {
  const w = p.viewportSize().width; await p.setViewportSize({ width: w, height }); await p.waitForTimeout(500);
  await locator.first().evaluate((el, off) => {
    el.scrollIntoView({ block: 'start' });
    let done = false;
    for (let a = el.parentElement; a && a !== document.body && !done; a = a.parentElement) { if (a.scrollHeight > a.clientHeight + 4 && /(auto|scroll)/.test(getComputedStyle(a).overflowY)) { a.scrollBy(0, -off); done = true; } }
    if (!done) window.scrollBy(0, -off);
  }, above);
  await p.waitForTimeout(700);
}
async function finish(p, slug, opts) { await shot(p, slug, opts); await p.context().close(); }
const graphTab = async (p, mode) => {
  await tab(p, 'Graph', 2500);
  if (mode === 'entities') { await p.getByText('Entities and relations', { exact: true }).click(); await settle(p, 2500); }
};
const governance = async (browser, height = 1000) => { const p = await open(browser, '/admin/memory', { height, wait: 2500 }); return p; };
/** Chooses an option of an ant select by the text of the option. */
const select = async (p, label, text) => {
  await p.getByLabel(label, { exact: true }).click({ force: true }); await p.waitForTimeout(400);
  await p.locator('.ant-select-item-option', { hasText: text }).first().click(); await p.waitForTimeout(700);
};

export const scenes = {
  async 'memory-graph-map'({ browser }) {
    const p = await open(browser, '/admin/memory', { height: 1000 }); await graphTab(p, 'map');
    await fit(p, { max: 1500 }); await finish(p, 'memory-graph');
  },
  async 'memory-graph-entities-mode'({ browser }) {
    const p = await open(browser, '/admin/memory', { height: 1000 }); await graphTab(p, 'entities');
    await fit(p, { max: 1500 }); await finish(p, 'memory-graph-entities');
  },
  async 'memory-graph-relations-list'({ browser }) {
    const p = await open(browser, '/admin/memory', { height: 1000 }); await graphTab(p, 'entities');
    await p.getByText('List', { exact: true }).first().click(); await p.waitForTimeout(900);
    await fit(p, { max: 1600 }); await finish(p, 'memory-graph-relations-list');
  },
  async 'memory-graph-entity-drawer'({ browser }) {
    const p = await open(browser, '/admin/memory', { height: 1000 }); await graphTab(p, 'entities');
    await p.getByText('List', { exact: true }).first().click(); await p.waitForTimeout(900);
    await p.getByRole('button', { name: 'MongoDB' }).first().click().catch(async () => { await p.getByText('MongoDB', { exact: true }).first().click(); });
    await p.waitForTimeout(2500); await finish(p, 'memory-graph-entity-drawer');
  },
  async 'memory-graph-memory-drawer'({ browser }) {
    const p = await open(browser, '/admin/memory', { height: 1000 }); await graphTab(p, 'map');
    await p.getByText('List', { exact: true }).first().click(); await p.waitForTimeout(900);
    await p.getByText(/^Trabalho na Northwind/).first().click(); await p.waitForTimeout(2500); await finish(p, 'memory-graph-memory-drawer');
  },
  async 'memory-graph-test-extraction'({ browser }) {
    const p = await open(browser, '/admin/memory', { height: 1000 }); await graphTab(p, 'entities');
    await p.getByLabel('Text to test').fill('Na semana passada a Helena Prado, da Orquestra Digital, apresentou o projeto Farol em Recife. Eu não uso mais Oracle.');
    await p.getByRole('button', { name: 'Test extraction' }).click();
    await p.getByText(/\d+ entities, \d+ relations/).waitFor({ timeout: 90000 }); await p.waitForTimeout(800);
    await focusOn(p, p.getByText('Test extraction', { exact: true }).first(), { height: 760, above: 24 }); await finish(p, 'memory-graph-test-extraction');
  },
  // needs a failed extraction job: `node live-memories.mjs failing` before, `recover` after (run this scene alone: the other graph scenes show the finished jobs)
  async 'memory-graph-failed-jobs'({ browser }) {
    const p = await open(browser, '/admin/memory', { height: 1000 }); await graphTab(p, 'entities');
    await p.getByLabel('Extraction jobs that need attention').waitFor({ timeout: 20000 });
    await focusOn(p, p.getByText(/^Extraction jobs that need attention/).first(), { height: 700, above: 140 }); await finish(p, 'memory-graph-failed-jobs');
  },
  async 'memory-policy-ranking'({ browser }) {
    const p = await governance(browser);
    await select(p, 'Strategy', 'Reciprocal rank fusion');
    await focusOn(p, p.getByText('Ranking strategy', { exact: true }), { height: 900, above: 90 }); await finish(p, 'memory-policy-ranking');
  },
  async 'memory-policy-retrieval'({ browser }) {
    const p = await governance(browser);
    await p.getByRole('switch', { name: /Rerank with a model/ }).click().catch(() => p.getByText('Rerank with a model', { exact: true }).last().click()); await p.waitForTimeout(700);
    await p.getByRole('switch', { name: /Auto-inject into context/ }).click().catch(() => {}); await p.waitForTimeout(700);
    await focusOn(p, p.getByText('Results and relevance', { exact: true }), { height: 1100, above: 90 }); await finish(p, 'memory-policy-retrieval');
  },
  async 'memory-policy-embedding'({ browser }) {
    const p = await governance(browser);
    await p.getByLabel('Embedding model', { exact: true }).fill('text-embedding-3-large'); await p.waitForTimeout(400);
    await p.getByRole('button', { name: /Save tenant policy/ }).click(); await p.waitForTimeout(2500);
    await focusOn(p, p.getByText('Memory embedding', { exact: true }), { height: 1000, above: 90 }); await finish(p, 'memory-policy-embedding');
  },
  async 'memory-policy-graph-extraction'({ browser }) {
    const p = await governance(browser);
    await select(p, 'Extraction provider', 'anthropic'); await p.waitForTimeout(800);
    await focusOn(p, p.getByText('Memory graph extraction', { exact: true }), { height: 1000, above: 90 }); await finish(p, 'memory-policy-graph-extraction');
  },
  async 'memory-policy-reindex'({ browser }) {
    const p = await governance(browser);
    await focusOn(p, p.getByText('Re-embedding and backfill', { exact: true }), { height: 800, above: 90 }); await finish(p, 'memory-policy-reindex');
  },
  async 'memory-agent-override'({ browser }) {
    const p = await governance(browser); await p.getByRole('tab', { name: /Agent override/ }).first().click(); await settle(p, 1200);
    await select(p, 'Agent policy target', maskNames('lari-demo-docs-assistant')); await settle(p, 2000);
    await fit(p, { max: 2400 }); await finish(p, 'memory-agent-override');
  },
  async 'memory-template-editor'({ browser }) {
    const p = await open(browser, '/admin/memory', { height: 1350 }); await tab(p, 'Templates');
    await p.getByRole('button', { name: /New policy/ }).first().click(); await p.waitForTimeout(900);
    await p.getByLabel('Name').first().fill('lari-demo-graph-boosted').catch(() => {});
    await p.getByText('Customize memory configuration', { exact: true }).click(); await p.waitForTimeout(900);
    for (const t of ['Vector', 'Graph']) await p.locator('label', { hasText: new RegExp('^' + t + '$') }).first().click(); await p.waitForTimeout(500);
    await select(p, 'Strategy', 'Graph-boosted');
    await shot(p, 'memory-template-editor'); await p.context().close();
  },
};
