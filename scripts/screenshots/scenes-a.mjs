// Scenes, part A: sign-in, loading, chat, runs and trace. They read the live community stack (agents `lari-demo-*`, the Lari Docs Support Desk).
// The chat scenes start real runs (a few short messages with the cheap default models): run them one at a time, in the order of the file.
import fs from 'node:fs'; import path from 'node:path';
import { maskNames } from './display-names.mjs';
import { newPage, authedPage, shot, fit, settle, WEB, api, tokenFor, DEMO, SHOWN_PASSWORD } from './lib.mjs';

export const DOCS_AGENT = 'lari-demo-docs-assistant-anthropic';
/** The exposed name of the managed echo tool that needs approval (its suffix changes with every seeding, so it is read from the host). */
export async function echoToolName() {
  const t = await tokenFor(DEMO.login); const list = await api('GET', '/api/admin/integrations/api-tools', t);
  return (list.items ?? list).find((x) => x.name === 'lari_demo_echo_approval').exposedName;
}
export const hold = (page, pattern) => page.route(pattern, () => { /* never answered: the request stays pending */ });
export async function pickAgent(page, name) {
  await page.getByLabel('Choose agent').click(); await page.waitForTimeout(500);
  await page.locator('.ant-select-item-option, [role=option]').filter({ hasText: new RegExp('^' + maskNames(name).replace(/[.*+?^${}()|[\]\\]/g, '\\$&') + '(\\s|$)') }).first().click(); await page.waitForTimeout(600);
}
/** Types a message, sends it and waits until the run stopped streaming (the cancel button is gone) or the timeout. */
export async function send(page, text, { timeout = 120000, settleMs = 2500 } = {}) {
  const box = page.getByLabel('Message', { exact: true }).or(page.getByPlaceholder(/Ask Lari\.AI anything/i)).first();
  await box.click(); await box.fill(text); await box.press('Enter');
  await page.getByRole('button', { name: /Cancel run/ }).first().waitFor({ timeout: 15000 }).catch(() => {});
  await page.getByRole('button', { name: /Cancel run/ }).first().waitFor({ state: 'detached', timeout }).catch(() => {});
  await page.waitForTimeout(settleMs);
}
export async function expandActivity(page) {
  const c = page.getByText(/Agent activity/).first(); if (await c.count()) { await c.click().catch(() => {}); await page.waitForTimeout(600); }
}
const session = async (p, text) => { await p.locator('nav[aria-label="Recent conversations"]').getByText(text, { exact: false }).first().click(); await settle(p, 2200); };
const setTheme = async (p, mode) => { await p.evaluate((m) => localStorage.setItem('lari.theme-mode', m), mode); await p.reload(); await settle(p, 2000); };
const lines = (n) => (fs.readFileSync(path.resolve('../../docs/runtime/long-chat-input.md'), 'utf8')).split('\n').slice(0, n).join('\n');

export const scenes = {
  async 'access-sign-in'({ browser }) {
    const p = await newPage(browser); await p.goto(WEB); await p.getByLabel('Username or email').waitFor();
    await p.getByLabel('Username or email').fill(DEMO.login); await p.getByLabel('Password').fill(SHOWN_PASSWORD); await p.waitForTimeout(600);
    await shot(p, 'access-sign-in'); await p.context().close();
  },
  async 'access-sign-in-dark'({ browser }) {
    const p = await newPage(browser, { theme: 'dark', dark: true }); await p.goto(WEB); await p.getByLabel('Username or email').waitFor();
    await p.getByLabel('Username or email').fill(DEMO.login); await p.getByLabel('Password').fill(SHOWN_PASSWORD); await p.waitForTimeout(1500);
    await shot(p, 'access-sign-in-dark'); await p.context().close();
  },
  async 'loading-splash-light'({ browser }) {
    const p = await newPage(browser); await hold(p, '**/assets/*.js'); await p.goto(WEB, { waitUntil: 'commit' }); await p.waitForTimeout(1800);
    await shot(p, 'loading-splash-light', { cdp: true }); await p.context().close();
  },
  async 'loading-splash-dark'({ browser }) {
    const p = await newPage(browser, { theme: 'dark' }); await hold(p, '**/assets/*.js'); await p.goto(WEB, { waitUntil: 'commit' }); await p.waitForTimeout(1800);
    await shot(p, 'loading-splash-dark', { cdp: true }); await p.context().close();
  },
  async 'loading-admin-tab'({ browser }) {
    const p = await authedPage(browser, DEMO.login); await hold(p, '**/api/admin/skills*'); await p.goto(WEB + '/admin/skills', { waitUntil: 'commit' }); await p.waitForTimeout(3500);
    await shot(p, 'loading-admin-tab'); await p.context().close();
  },
  async 'chat-home-agent-selector'({ browser }) {
    const p = await authedPage(browser, DEMO.login); await p.goto(WEB); await settle(p, 1500);
    await p.getByLabel('Choose agent').click(); await p.waitForTimeout(800); // the compact selector of the composer (the chip of the old header is gone)
    await shot(p, 'chat-home-agent-selector'); await p.context().close();
  },
  // ----- real runs (one scene each, so that a failure costs one run)
  async 'chat-streamed-reply'({ browser }) {
    const p = await authedPage(browser, DEMO.login); await p.goto(WEB); await settle(p, 1200);
    await send(p, 'In two sentences: what is Lari.AI and what can an administrator configure in it?'); await fit(p, { max: 1100 });
    await shot(p, 'chat-streamed-reply'); await p.context().close();
  },
  async 'chat-thinking'({ browser }) {
    const p = await authedPage(browser, DEMO.login, { height: 820 }); await p.goto(WEB); await settle(p, 1200);
    await pickAgent(p, 'lari-demo-analyst');
    const box = p.getByLabel('Message', { exact: true }).first(); await box.fill('A train leaves at 9:40 and the trip takes 2 hours 35 minutes. At what time does it arrive? Think it through, then answer in one line.'); await box.press('Enter');
    await p.getByText(/Thinking|Reasoning/).first().waitFor({ timeout: 30000 }).catch(() => {});
    await p.getByText(/Thinking through the next step|Thinking|Reasoning/).first().click().catch(() => {}); await p.waitForTimeout(700);
    await shot(p, 'chat-thinking-live');
    await p.getByRole('button', { name: /Cancel run/ }).first().waitFor({ state: 'detached', timeout: 90000 }).catch(() => {}); await p.waitForTimeout(2500);
    await expandActivity(p); await p.getByText(/Thinking|Reasoning/).first().click().catch(() => {}); await p.waitForTimeout(800);
    await shot(p, 'chat-thinking'); await p.context().close();
  },
  async 'chat-tool-call'({ browser }) {
    const p = await authedPage(browser, DEMO.login, { height: 900 }); await p.goto(WEB); await settle(p, 1200);
    await pickAgent(p, 'lari-demo-docs-assistant');
    await send(p, 'Please remember for later: my favourite tea is lapsang-souchong. Then search the documentation: what is the default value of the Rag:EmbeddingDimensions setting? Answer in two short sentences.');
    await expandActivity(p); await p.waitForTimeout(800);
    await shot(p, 'chat-tool-call');
    await setTheme(p, 'dark'); await session(p, 'favourite tea'); await expandActivity(p); await p.waitForTimeout(600);
    await shot(p, 'chat-tool-call-dark');
    await setTheme(p, 'light'); await session(p, 'favourite tea');
    await p.getByText('View trace').first().click(); await settle(p, 2500);
    await fit(p, { max: 1500 }); await shot(p, 'runs-trace');
    await setTheme(p, 'dark'); await fit(p, { max: 1500 }); await shot(p, 'runs-trace-dark');
    await p.context().close();
  },
  // reads the tool-call conversation again (no new run): the result of the search step, shown as the tool wrote it
  async 'chat-tool-result'({ browser }) {
    const p = await authedPage(browser, DEMO.login, { height: 1400 }); await p.goto(WEB); await settle(p, 1500);
    await session(p, 'favourite tea'); await expandActivity(p);
    await p.getByText(/^Searching the knowledge base/).last().click(); /* the second row of the activity list (the first is its header) */ await p.waitForTimeout(1500);
    await p.getByText('Result').first().scrollIntoViewIfNeeded().catch(() => {}); await p.waitForTimeout(600);
    await p.mouse.move(700, 8); await p.waitForTimeout(900); // away from the row: no tooltip in the picture
    await shot(p, 'chat-tool-result');await p.context().close();
  },
  // the sent long message, read again from the conversation list (no new run): scrolled so that the Saved as file badge is whole
  async 'chat-long-input-reopen'({ browser }) {
    const p = await authedPage(browser, DEMO.login, { height: 860 }); await p.goto(WEB); await settle(p, 1500);
    await session(p, 'Summarize the section'); await p.waitForTimeout(800);
    await p.getByText(/Saved as file/).first().evaluate(e => e.scrollIntoView({ block: 'center' })).catch(() => {}); await p.waitForTimeout(600);
    await shot(p, 'chat-long-input-sent'); await p.context().close();
  },
  // the trace of the tool-call conversation with the search step opened (parameters and result)
  async 'runs-trace-expanded'({ browser }) {
    const p = await authedPage(browser, DEMO.login, { height: 1000 }); await p.goto(WEB); await settle(p, 1500);
    await session(p, 'favourite tea'); await p.getByText('View trace').first().click(); await settle(p, 2500);
    const b = await p.getByText(/Tool completed: search_knowledge_base/).first().boundingBox(); await p.mouse.click(1299, b.y + b.height / 2); await p.waitForTimeout(1500);
    await fit(p, { max: 2200 }); await shot(p, 'runs-trace-expanded'); await p.context().close();
  },
  async 'chat-approval-pending'({ browser }) {
    const p = await authedPage(browser, DEMO.login, { height: 1000 }); await p.goto(WEB); await settle(p, 1200);
    await pickAgent(p, DOCS_AGENT);
    const box = p.getByLabel('Message', { exact: true }).first(); await box.fill('Please run the echo connectivity check for the support desk once and tell me what it returned.'); await box.press('Enter');
    await p.getByRole('button', { name: /^Approve$/ }).first().waitFor({ timeout: 90000 }); await p.waitForTimeout(1500);
    await expandActivity(p); await p.waitForTimeout(700);
    const latest = p.getByRole('button', { name: /Latest/ }); if (await latest.count()) await latest.first().click(); await p.waitForTimeout(700);
    await shot(p, 'chat-approval-pending');
    // the decision request is held and never sent: the approval stays pending on the host
    await p.route('**/approvals/**/approve', () => { });
    await p.getByRole('button', { name: /^Approve$/ }).first().click(); await p.waitForTimeout(1800);
    await shot(p, 'chat-approval-continuing'); await p.context().close();
  },
  // a run that pauses to ask the user: the question card with its options, nothing answered yet
  async 'chat-user-question'({ browser }) {
    const p = await authedPage(browser, DEMO.login, { height: 1440 }); await p.goto(WEB); await settle(p, 1200);
    const box = p.getByLabel('Message', { exact: true }).first();
    await box.fill('I need the quarterly support summary. Before you write it, use ask_user_question to ask me two questions: which period it covers, and which format I want (give three options each, with a short description).'); await box.press('Enter');
    await p.getByRole('button', { name: 'Send answers' }).waitFor({ timeout: 90000 }); await p.waitForTimeout(1800);
    await p.mouse.move(700, 8); await p.waitForTimeout(500);
    const latest = p.getByRole('button', { name: /Latest/ }); if (await latest.count()) await latest.first().click(); await p.waitForTimeout(700);
    await shot(p, 'chat-user-question');
    await p.getByRole('button', { name: 'Skip' }).click(); await p.waitForTimeout(6000); // no run is left waiting
    await p.context().close();
  },
  async 'chat-long-input'({ browser }) {
    const p = await authedPage(browser, DEMO.login, { height: 860 }); await p.goto(WEB); await settle(p, 1200);
    const base = [lines(400), fs.readFileSync(path.resolve('../../docs/runtime/background-tools.md'), 'utf8'), fs.readFileSync(path.resolve('../../docs/runtime/built-in-tools.md'), 'utf8'), fs.readFileSync(path.resolve('../../docs/rag/index.md'), 'utf8')].join('\n\n');
    const text = ('Summarize the section headings of the text below in one sentence.\n\n' + base).slice(0, 30000);
    const box = p.locator('textarea').first(); await box.click(); await box.fill(text); await p.waitForTimeout(1200);
    await shot(p, 'chat-long-input');
    await box.press('Enter');
    await p.getByRole('button', { name: /Cancel run/ }).first().waitFor({ state: 'detached', timeout: 120000 }).catch(() => {}); await p.waitForTimeout(2500);
    await p.getByText(/Saved as file/).first().scrollIntoViewIfNeeded().catch(() => {}); await p.waitForTimeout(500);
    await shot(p, 'chat-long-input-sent'); await p.context().close();
  },
  async 'responsive-chat-tablet'({ browser }) {
    const p = await authedPage(browser, DEMO.login, { width: 820, height: 900 }); await p.goto(WEB); await settle(p, 1500);
    await p.locator('button.menu-button').first().click({ force: true }).catch(() => {}); await p.waitForTimeout(600);
    await session(p, 'favourite tea').catch(() => {}); await expandActivity(p);
    await shot(p, 'responsive-chat-tablet'); await p.context().close();
  },
  async 'responsive-chat-phone'({ browser }) {
    const p = await authedPage(browser, DEMO.login, { width: 390, height: 844 }); await p.goto(WEB); await settle(p, 1500);
    await p.locator('button.menu-button').first().click({ force: true }); await p.waitForTimeout(900);
    await shot(p, 'responsive-chat-phone'); await p.context().close();
  },
};
