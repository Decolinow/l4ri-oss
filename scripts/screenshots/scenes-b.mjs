// Scenes, part B: Knowledge & AI (runs, approvals, agents, RAG, memory, skills, prompts). They read the live community stack.
import { maskNames } from './display-names.mjs';
import { authedPage, shot, fit, settle, WEB, DEMO, api, tokenFor } from './lib.mjs';

/** A data row of the adaptive list: a table row where all columns fit, a record row (li) where they do not. */
export const ROW = 'tr, li.lari-dt-row';
export async function open(browser, path, { user = DEMO.login, tenant = 'default', dark = false, width = 1440, height = 900, wait = 1500 } = {}) {
  const p = await authedPage(browser, user, { tenant, theme: dark ? 'dark' : undefined, dark: false, width, height });
  await p.goto(WEB + path); await settle(p, wait);
  return p;
}
export const tab = async (p, name, wait = 1200) => { await p.getByRole('tab', { name: new RegExp(name) }).first().click(); await settle(p, wait); };
export const click = async (p, text, wait = 900) => { await p.getByRole('button', { name: new RegExp(text) }).first().click(); await p.waitForTimeout(wait); };
export async function done(p, slug, fitOpts) { if (fitOpts !== false) await fit(p, fitOpts ?? {}); await shot(p, slug); await p.context().close(); }
export const editRow = async (p, name) => {
  const shown = maskNames(name); // the page shows the display name of the base data (display-names.mjs)
  if (!(await p.locator(ROW, { hasText: shown }).filter({ visible: true }).count())) { await p.getByPlaceholder(/^Search/).first().fill(name); await p.waitForTimeout(1200); } // the table is paged: search for the row
  const row = p.locator(ROW, { hasText: shown }).filter({ visible: true }).first(); await row.getByRole('button', { name: /edit/i }).first().click().catch(async () => { await row.locator('button').first().click(); }); await p.waitForTimeout(1500); };
// The agent editor has a section navigation that repeats the section names, so a heading is looked for first.
export const scrollModalTo = async (p, text) => {
  await p.waitForTimeout(1200);
  const heading = p.locator('.ant-modal-body :is(.lari-form-section__title, .agent-editor__group-title)', { hasText: text }).first();
  const target = (await heading.count()) > 0 ? heading : p.locator('.ant-modal-body, .ant-modal-content').getByText(text, { exact: false }).first();
  await target.evaluate(e => e.scrollIntoView({ block: 'start' })).catch(() => {});
  await p.waitForTimeout(900);
};
/** A screenshot of a dialog or drawer only (with a margin), as tall as its content up to the window. */
export const boxShot = async (p, slug, selector = '.ant-modal', pad = 14) => {
  const el = p.locator(selector).last(); const b = await el.boundingBox();
  const vp = p.viewportSize(); const y = Math.max(0, b.y - pad);
  await shot(p, slug, { clip: { x: Math.max(0, b.x - pad), y, width: Math.min(b.width + pad * 2, vp.width), height: Math.min(b.height + pad * 2, vp.height - y) } });
};

export const DOCS = 'lari-demo-docs';
export const scenes = {
  async 'approvals-pending'({ browser }) { const p = await open(browser, '/approvals'); await done(p, 'approvals-pending'); },
  async 'approvals-history'({ browser }) { const p = await open(browser, '/approvals', { width: 1800 }); await tab(p, 'History'); await done(p, 'approvals-history'); },
  async 'approvals-deny-dialog'({ browser }) {
    const p = await open(browser, '/approvals');
    await p.getByRole('button', { name: /Deny/ }).first().click(); await p.waitForTimeout(900);
    await p.locator('textarea').last().fill('The 30-day return window has passed. Offer store credit instead.'); await p.waitForTimeout(300);
    await shot(p, 'approvals-deny-dialog'); await p.context().close();
  },
  async 'approvals-background-details'({ browser }) {
    const p = await open(browser, '/approvals'); await tab(p, 'History');
    const d = p.locator(ROW, { hasText: 'Succeeded' }).filter({ visible: true }).getByRole('button', { name: /^Details/ }).first(); await d.click(); await p.waitForTimeout(1500);
    await shot(p, 'approvals-background-details'); await p.context().close();
  },
  // the hook events of a real run: the scene makes an agent with four hooks (two of them fail on purpose), runs it once with the cheap default model, photographs the
  // trace and removes the agent and its conversation again (a conversation is deleted with its runs, so there is nothing to keep a link to)
  async 'runs-trace-hooks'({ browser }) {
    const t = await tokenFor(DEMO.login); const name = 'northwind-order-desk';
    const hook = (hookName, args) => ({ name: hookName, eventType: 'RunStarted', actionType: 'ExecuteTool', target: args ? 'get_random_number' : 'get_current_datetime', isEnabled: true, ...(args ? { arguments: args } : {}) });
    const listed = await api('GET', '/api/admin/agents?pageSize=200', t); const stale = (listed.items ?? listed).find((a) => a.name === name); if (stale) await api('DELETE', `/api/admin/agents/${stale.id}`, t);
    const provider = (await api('GET', '/api/lari/agents', t)).find((a) => a.isDefault)?.resolvedProvider; if (!provider) throw new Error('the default agent has no provider');
    const agent = await api('POST', '/api/admin/agents', t, {
      name, description: 'Answers order questions for the Northwind support desk and logs a few facts when a run starts.', isEnabled: true, tags: [], knowledgeBases: [],
      systemPrompt: 'You are the order desk assistant of Northwind Outfitters. Answer briefly.', chatClientName: provider.provider, modelId: provider.model, toolNames: ['get_current_datetime'],
      hooks: [hook('ticket-number', { min: 50, max: 10 }), hook('priority-score', { min: 'not-a-number' }), hook('start-time'), hook('working-hours')],
    });
    let sessionId;
    try {
      const run = await api('POST', '/api/lari/runs', t, { input: 'What is the current date and time? Answer in one short sentence.', agentName: name }); sessionId = run.sessionId;
      for (let i = 0; i < 90; i++) { const ev = await api('GET', `/api/lari/runs/${run.runId}/events?afterSequence=0`, t); if (Array.isArray(ev) && ev.some((e) => ['RunCompleted', 'RunFailed', 'RunCancelled'].includes(e.type))) break; await new Promise((r) => setTimeout(r, 1000)); }
      const p = await open(browser, `/runs/${run.runId}`, { wait: 2500 });
      await p.getByText(/Hook (failed|started|completed)/).first().click().catch(() => {}); await p.waitForTimeout(800);
      await done(p, 'runs-trace-hooks', { max: 2600 });
    } finally {
      await api('DELETE', `/api/admin/agents/${agent.id}`, t).catch(() => {}); if (sessionId) await api('DELETE', `/api/lari/sessions/${sessionId}`, t).catch(() => {});
    }
  },
  // Agents
  async 'agents-list'({ browser }) { const p = await open(browser, '/admin/agents'); await done(p, 'agents-list'); },
  async 'agents-hierarchy'({ browser }) { const p = await open(browser, '/admin/agents?view=hierarchy'); await done(p, 'agents-hierarchy'); },
  async 'agents-list-dark'({ browser }) { const p = await open(browser, '/admin/agents', { dark: true }); await done(p, 'agents-list-dark'); },
  async 'agents-editor-identity'({ browser }) {
    const p = await open(browser, '/admin/agents', { height: 1000 }); await editRow(p, 'lari-demo-docs-assistant-anthropic');
    await shot(p, 'agents-editor-identity'); await p.context().close();
  },
  async 'agents-editor-capabilities'({ browser }) {
    const p = await open(browser, '/admin/agents', { height: 1000 }); await editRow(p, 'lari-demo-triage'); await scrollModalTo(p, 'Capabilities');
    await shot(p, 'agents-editor-capabilities'); await p.context().close();
  },
  async 'agents-editor-response-schema'({ browser }) {
    const p = await open(browser, '/admin/agents', { height: 1000 }); await editRow(p, 'lari-demo-extractor'); await p.locator('.ant-modal').getByText('Response schema', { exact: true }).first().click(); await scrollModalTo(p, 'Response schema');
    await shot(p, 'agents-editor-response-schema'); await p.context().close();
  },
  async 'agents-editor-hooks'({ browser }) {
    const p = await open(browser, '/admin/agents', { height: 1000 }); await editRow(p, 'lari-demo-docs-assistant-anthropic'); await p.locator('.ant-modal').getByText('Hooks', { exact: true }).first().click(); await scrollModalTo(p, 'Hooks');
    await p.locator('.ant-modal').getByRole('button', { name: /Add hook/ }).first().click().catch(() => {}); await p.waitForTimeout(900);
    await shot(p, 'agents-editor-hooks'); await p.context().close();
  },
  async 'agents-editor-provider-settings'({ browser }) {
    const p = await open(browser, '/admin/agents', { height: 1000 }); await editRow(p, 'lari-demo-docs-assistant-anthropic'); await scrollModalTo(p, 'Provider settings for this agent');
    await shot(p, 'agents-editor-provider-settings'); await p.context().close();
  },
  async 'agents-editor-governance'({ browser }) {
    const p = await open(browser, '/admin/agents', { height: 1000 }); await editRow(p, 'lari-demo-ops-assistant'); await scrollModalTo(p, 'Governance and security');
    await shot(p, 'agents-editor-governance'); await p.context().close();
  },
  async 'agents-host-agent-editor-default'({ browser }) {
    const p = await open(browser, '/admin/agents', { height: 1000 }); await editRow(p, 'DefaultAgent');
    await shot(p, 'agents-host-agent-editor-default'); await p.context().close();
  },
  // RAG
  async 'rag-collections'({ browser }) { const p = await open(browser, '/admin/rag'); await done(p, 'rag-collections', { max: 1900 }); },
  async 'rag-policies'({ browser }) { const p = await open(browser, '/admin/rag'); await tab(p, 'Policies'); await done(p, 'rag-policies'); },
  async 'rag-graph-tab'({ browser }) {
    const p = await open(browser, '/admin/rag', { height: 1100 }); await tab(p, 'Graph', 1500);
    await p.getByText('Loading collection').waitFor({ state: 'detached', timeout: 60000 }).catch(() => {}); await p.waitForTimeout(1500);
    await p.getByText('docs/core/agents-and-runs.md', { exact: true }).first().click(); await p.waitForTimeout(1500); await p.getByText('Loading document').waitFor({ state: 'detached', timeout: 30000 }).catch(() => {}); await p.waitForTimeout(2500);
    await fit(p, { max: 1800 }); await shot(p, 'rag-graph-tab');
    await p.locator('tbody tr, li.lari-dt-row').filter({ visible: true, hasText: /Agents & Runs >/ }).first().click(); await p.waitForTimeout(2500);
    await shot(p, 'rag-graph-chunk-drawer'); await p.context().close();
  },
  async 'rag-document-editor'({ browser }) {
    const p = await open(browser, '/admin/rag', { height: 1100 });
    await p.getByText('docs/runtime/long-chat-input.md', { exact: false }).first().click(); await p.waitForTimeout(2000);
    await fit(p, { max: 1900 }); await shot(p, 'rag-document-editor'); await p.context().close();
  },
  async 'rag-import-dialog'({ browser }) {
    const p = await open(browser, '/admin/rag', { height: 1100 }); await click(p, 'Import', 1500);
    await shot(p, 'rag-import-dialog'); await p.context().close();
  },
  // Memory
  async 'memory-governance'({ browser }) { const p = await open(browser, '/admin/memory'); await done(p, 'memory-governance'); },
  async 'memory-templates'({ browser }) { const p = await open(browser, '/admin/memory'); await tab(p, 'Templates'); await done(p, 'memory-templates'); },
  async 'memory-user-memories'({ browser }) { const p = await open(browser, '/admin/memory', { width: 1800 }); await tab(p, 'User memories', 2200); await done(p, 'memory-user-memories'); },
  async 'memory-user-memory-drawer'({ browser }) {
    const p = await open(browser, '/admin/memory'); await tab(p, 'User memories', 2200);
    await p.locator(ROW).filter({ visible: true }).first().getByRole('button', { name: /^View/ }).first().click(); await p.waitForTimeout(1500);
    await shot(p, 'memory-user-memory-drawer'); await p.context().close();
  },
  async 'skills'({ browser }) { const p = await open(browser, '/admin/skills'); await done(p, 'skills'); },
  async 'prompts'({ browser }) { const p = await open(browser, '/admin/prompts'); await done(p, 'prompts'); },
  // The graph explorer is the Entities mode of the RAG Graph tab (the Graph menu entry was removed).
  async 'rag-graph-entities'({ browser }) {
    const p = await open(browser, '/admin/rag?view=graph&mode=entities', { wait: 2500 });
    await p.getByText('Qdrant', { exact: true }).first().click().catch(() => {}); await p.waitForTimeout(2200);
    await done(p, 'rag-graph-entities', { max: 2000 });
  },
};
