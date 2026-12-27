// Scenes, part L: states that only the synthetic demo host can show (a customized host agent, a duplicate upload, provider modules without a key,
// an override of the offline chat model, a model that is still reasoning). Run them by their full name against the synthetic host; a run without arguments or by a prefix skips them.
// The module scenes enable the three key-less providers and the last one stores a placeholder key that no provider accepts: never run them on a real stack.
import fs from 'node:fs';
import { shot, settle, api, tokenFor, DEMO } from './lib.mjs';
import { open, click, editRow, ROW } from './scenes-b.mjs';

/** The documents of seed2.mjs, read from its text: importing the seed would run it. */
const DOCS = [...fs.readFileSync(new URL('./seed2.mjs', import.meta.url), 'utf8').matchAll(/title: '([^']+)'[\s\S]*?content: '((?:[^'\\]|\\.)*)'/g)].slice(0, 1).map((m) => ({ title: m[1], content: m[2].replaceAll('\\n', '\n') }));
const modal = (p) => p.locator('.ant-modal').last();
const centre = async (p, locator) => { await locator.first().evaluate((e) => e.scrollIntoView({ block: 'center' })).catch(() => {}); await p.waitForTimeout(600); };
const enableProviders = async () => {
  const t = await tokenFor(DEMO.login);
  for (const name of ['anthropic', 'google-gemini', 'openrouter']) await api('PUT', `/api/admin/modules/${name}`, t, { isEnabled: true });
};
const modules = async (browser, opts = {}) => {
  await enableProviders();
  return open(browser, '/admin?tab=status', { wait: 2000, ...opts });
};
const modulesTable = async (p) => { await p.getByRole('tab', { name: /^Modules/ }).first().click().catch(() => {}); await p.getByText(/^Modules \(/).first().click().catch(() => {}); await p.waitForTimeout(1500); };
const configure = async (p, name) => {
  await modulesTable(p);
  await p.locator(ROW, { hasText: name }).filter({ visible: true }).first().getByRole('button', { name: /Configure/ }).click(); await p.waitForTimeout(1800);
};
const field = (p, label) => modal(p).getByLabel(label).first();
const advanced = async (p) => { await modal(p).getByText(/^Advanced settings/).first().click(); await p.waitForTimeout(900); };
const defaultAgent = async (browser) => { const p = await open(browser, '/admin/agents', { height: 1000 }); await editRow(p, 'DefaultAgent'); return p; };

export const manual = true;
export const scenes = {
  async 'chat-thinking-slow'({ browser }) {
    const p = await open(browser, '/', { height: 760 });
    const box = p.getByLabel('Message', { exact: true }).first();
    await box.fill('Which boots would you recommend for a wet autumn hike? think: Wet ground favors a waterproof membrane and a lugged sole. slow:60000'); await box.press('Enter');
    await p.getByText('Thinking through the next step').first().click({ timeout: 30000 }); await p.getByText(/^Thinking$/).first().waitFor({ timeout: 30000 }); await p.waitForTimeout(1500);
    await shot(p, 'chat-thinking'); await p.getByRole('button', { name: /Cancel run/ }).first().click().catch(() => {}); await p.waitForTimeout(1500); await p.context().close();
  },
  async 'agents-host-agent-editor'({ browser }) {
    const p = await defaultAgent(browser);
    await shot(p, 'agents-host-agent-editor'); await p.context().close();
  },
  async 'agents-host-agent-reset-confirm'({ browser }) {
    const p = await defaultAgent(browser);
    await modal(p).getByRole('button', { name: /Reset to default/ }).first().click(); await p.waitForTimeout(1200);
    await shot(p, 'agents-host-agent-reset-confirm'); await p.context().close(); // not confirmed
  },
  async 'rag-duplicate-notice'({ browser }) {
    const p = await open(browser, '/admin/rag', { height: 1000, wait: 2000 });
    await click(p, 'Add knowledge', 1200);
    const doc = DOCS[0]; // the first document of the seed, pasted again
    await p.getByLabel(/^Title/).first().fill(doc.title);
    await p.locator('textarea').last().fill(doc.content);
    await p.getByRole('button', { name: /Index document/ }).click(); await p.waitForTimeout(2500);
    await shot(p, 'rag-duplicate-notice'); await p.context().close(); // not confirmed
  },
  async 'system-module-needs-configuration'({ browser }) {
    const p = await modules(browser); await modulesTable(p);
    await centre(p, p.getByText('API key missing'));
    await shot(p, 'system-module-needs-configuration'); await p.context().close();
  },
  async 'system-module-configure-typed-fields'({ browser }) {
    const p = await modules(browser, { height: 1100 }); await configure(p, 'Anthropic'); await advanced(p);
    await shot(p, 'system-module-configure-typed-fields'); await p.context().close();
  },
  async 'system-module-configure-model'({ browser }) {
    const p = await modules(browser, { height: 1100 }); await configure(p, 'Anthropic');
    await field(p, /Default model/).click(); await p.waitForTimeout(1200);
    await shot(p, 'system-module-configure-model'); await p.context().close();
  },
  async 'system-module-configure-api-version-dark'({ browser }) {
    const p = await modules(browser, { height: 1100, dark: true }); await configure(p, 'Anthropic'); await advanced(p);
    await centre(p, modal(p).getByText('API version', { exact: true })); await field(p, /API version/).click(); await p.waitForTimeout(1200);
    await shot(p, 'system-module-configure-api-version-dark'); await p.context().close();
  },
  async 'system-module-configure-version-format'({ browser }) {
    const p = await modules(browser, { height: 1100 }); await configure(p, 'Anthropic'); await advanced(p);
    await centre(p, modal(p).getByText('API version', { exact: true })); await field(p, /API version/).click(); await p.waitForTimeout(900);
    await p.locator('.ant-select-item-option').filter({ hasText: /Custom/ }).first().click(); await p.waitForTimeout(700);
    await modal(p).getByLabel(/API version/).last().fill('v2'); await p.keyboard.press('Tab'); await p.waitForTimeout(900);
    await shot(p, 'system-module-configure-version-format'); await p.context().close();
  },
  // last: it changes what the table says about Anthropic
  async 'system-module-key-saved'({ browser }) {
    const t = await tokenFor(DEMO.login);
    await enableProviders();
    await api('PUT', '/api/admin/modules/anthropic/parameters/ApiKey', t, { value: 'placeholder-not-a-real-key' });
    const p = await open(browser, '/admin?tab=status', { wait: 2000 }); await modulesTable(p);
    await centre(p, p.getByText('API key missing'));
    await shot(p, 'system-module-key-saved'); await p.context().close();
  },
  async 'pricing-override-dialog-chat'({ browser }) {
    const p = await open(browser, '/admin/pricing?view=overrides', { wait: 2500, height: 1100 });
    await p.locator(ROW, { hasText: 'local-echo' }).filter({ visible: true }).first().getByRole('button', { name: /edit/i }).first().click(); await p.waitForTimeout(1800);
    await shot(p, 'pricing-override-dialog-chat'); await p.context().close();
  },
};
