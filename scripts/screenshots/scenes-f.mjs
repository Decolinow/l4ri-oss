// Scenes, part F: images that read an existing conversation or open a dialog without saving (no run, no write).
import fs from 'node:fs'; import path from 'node:path';
import { authedPage, shot, fit, settle, WEB, DEMO, ADMIN_USER } from './lib.mjs';
import { open } from './scenes-b.mjs';
import { expandActivity } from './scenes-a.mjs';

const session = async (p, text) => { await p.locator('nav[aria-label="Recent conversations"]').getByText(text, { exact: false }).first().click(); await settle(p, 2200); };
const darkMode = async (p) => { await p.evaluate(() => localStorage.setItem('lari.theme-mode', 'dark')); await p.reload(); await settle(p, 2000); };

export const scenes = {
  async 'runs-trace'({ browser }) {
    const p = await authedPage(browser, DEMO.login, { height: 1000 }); await p.goto(WEB); await settle(p, 1500);
    await session(p, 'favourite tea'); await p.getByText('View trace').first().click(); await settle(p, 2500);
    await fit(p, { max: 1900 }); await shot(p, 'runs-trace');
    await darkMode(p); await fit(p, { max: 1900 }); await shot(p, 'runs-trace-dark'); await p.context().close();
  },
  async 'chat-tool-call-dark'({ browser }) {
    const p = await authedPage(browser, DEMO.login, { height: 900 }); await p.goto(WEB); await settle(p, 1500);
    await darkMode(p); await session(p, 'favourite tea'); await expandActivity(p); await p.waitForTimeout(600);
    await shot(p, 'chat-tool-call-dark'); await p.context().close();
  },
  async 'chat-long-input-composer'({ browser }) {
    const p = await authedPage(browser, DEMO.login, { height: 860 }); await p.goto(WEB); await settle(p, 1200);
    const base = ['docs/runtime/long-chat-input.md', 'docs/runtime/built-in-tools.md', 'docs/rag/index.md'].map((f) => fs.readFileSync(path.resolve('../..', f), 'utf8')).join('\n\n');
    const box = p.locator('textarea').first(); await box.click(); await box.fill(('Summarize the section headings of the text below in one sentence.\n\n' + base).slice(0, 30000)); await p.waitForTimeout(1200);
    await shot(p, 'chat-long-input'); await p.context().close();
  },
  async 'rag-new-collection'({ browser }) {
    const p = await open(browser, '/admin/rag', { height: 1100 }); await p.getByRole('button', { name: /New collection/ }).first().click(); await p.waitForTimeout(1500);
    await p.locator('.ant-modal').getByLabel(/Embedding module/).first().click().catch(() => {}); await p.waitForTimeout(700);
    await shot(p, 'rag-new-collection'); await p.context().close();
  },
  async 'memory-audit'({ browser }) {
    const p = await open(browser, '/admin/memory', { height: 1000 }); await p.getByRole('tab', { name: /Audit trail/ }).first().click(); await settle(p, 2500);
    // the audit trail also holds the erasures of test accounts: the entries of the signed-in administrator are chosen in the user filter
    await p.getByLabel(/Filter by user/i).first().click(); await p.keyboard.type(ADMIN_USER, { delay: 30 }); await p.waitForTimeout(700); // the option list is filtered by the real login (the page shows the fictional one)
    await p.locator('.ant-select-item-option').first().click(); await settle(p, 1500);
    // the synthetic host (seed4.mjs) writes the memory entries of the shop's customers, not of the administrator: choose the first customer that has entries
    if (await p.getByText(/No audit events found/).count()) { await p.getByLabel(/Filter by user/i).first().click(); await p.keyboard.press('Control+A'); await p.keyboard.type('ben', { delay: 30 }); await p.waitForTimeout(700); await p.locator('.ant-select-item-option').first().click(); await settle(p, 1500); }
    await fit(p, { max: 1000 }); await shot(p, 'memory-audit'); // the newest entries only: the memories that `live-memories.mjs up` saved just before the capture await p.context().close();
  },
  async 'pricing-override-dialog-media'({ browser }) {
    const p = await open(browser, '/admin/pricing?view=overrides', { wait: 2500, height: 1000 });
    await p.getByRole('button', { name: /Add override/ }).first().click(); await p.waitForTimeout(1500);
    // the media kinds offer the per-megapixel price: choose the image kind, then show the price block
    await p.locator('.ant-modal').getByLabel(/Kind/).first().click(); await p.waitForTimeout(600);
    await p.locator('.ant-select-item-option').filter({ hasText: /Image/ }).first().click(); await p.waitForTimeout(900);
    await p.locator('.ant-modal').getByText(/megapixel/i).first().evaluate((e) => e.scrollIntoView({ block: 'center' })).catch(() => {}); await p.waitForTimeout(700);
    await shot(p, 'pricing-override-dialog-media'); await p.context().close();
  },
};
