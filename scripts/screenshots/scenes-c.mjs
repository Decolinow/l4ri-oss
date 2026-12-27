// Scenes, part C: Administration (users, integrations, storage, analytics, system, tenants, secrets, pricing, placeholders, budgets, audit), sidebar and responsive. They read the live community stack.
import { shot, fit, settle, WEB, inMultiTenant, tokenFor, DEMO } from './lib.mjs';
import { maskNames } from './display-names.mjs';
import { USAGE_TENANT } from './live-usage-data.mjs';
import { open, tab, click, done, boxShot, editRow, ROW } from './scenes-b.mjs';

const rowButton = async (p, rowText, name) => { await p.locator(ROW, { hasText: maskNames(rowText) }).filter({ visible: true }).first().getByRole('button', { name: new RegExp(name, 'i') }).first().click(); await p.waitForTimeout(1500); };
const inModal = (p, text) => p.locator('.ant-modal').getByText(text).first().evaluate(e => e.scrollIntoView({ block: 'center' })).catch(() => {});

/**
 * The Users screen with the active people first (the Status column sorted by a click on its header). The host cannot delete a user, so the deactivated accounts of
 * the real tests (`lari-demo-tmp-*`) stay in the list: they follow the active people, and the picture ends below the last active row (`endAfterActive`).
 */
export const activeFirst = async (p) => {
  // The adaptive list has no column headers (the sort is a select in the toolbar), and a host with only active people needs no sorting: sort by the header only where there is one.
  const h = p.getByRole('columnheader', { name: /Status/ }).first();
  if (await h.count()) { await h.click(); await p.waitForTimeout(300); await h.click(); }
  await p.mouse.move(700, 8); await p.waitForTimeout(900);
};
/** The phone list is searched for the company's address domain when the stack lists many people (the people of `live-fixtures.mjs`); a short list of the synthetic host is shown as it is. */
export const byCompany = async (p) => { if ((await p.locator(ROW).filter({ visible: true }).count()) <= 8) return; await p.getByPlaceholder(/^Search/).first().fill('northwind.example.test'); await p.waitForTimeout(1200); };
export async function endAfterActive(p, { min = 500, pad = 1 } = {}) {
  if (!(await p.locator('tr.ant-table-row').count())) return; // the adaptive list is not a table: the page ends where its content ends
  const width = p.viewportSize().width; await p.setViewportSize({ width, height: 4000 }); await p.waitForTimeout(500);
  const bottom = await p.evaluate(() => { let m = 0; document.querySelectorAll('tr.ant-table-row').forEach((r) => { if (/Active/.test(r.textContent || '') && !/Inactive/.test(r.textContent || '')) m = Math.max(m, r.getBoundingClientRect().bottom); }); return m; });
  await p.setViewportSize({ width, height: Math.max(min, Math.ceil(bottom + pad)) }); await p.waitForTimeout(500);
}

/** The tenant of the analytics pictures: the one of live-usage.mjs on a live stack; on the synthetic host the default tenant is the fictional company itself. */
const usageTenant = async () => { try { await tokenFor(DEMO.login, USAGE_TENANT.id); return USAGE_TENANT.id; } catch { return 'default'; } };

export const scenes = {
  async 'users'({ browser }) { const p = await open(browser, '/admin/users'); await activeFirst(p); await endAfterActive(p); await done(p, 'users', false); },
  // the multi-tenant sidebar: every group open and the tenant select listing the tenants of the host (the host is switched to the multi-tenant mode for the length of the scene)
  async 'sidebar-tenant-switcher'({ browser }) {
    await inMultiTenant(async () => {
      const p = await open(browser, '/admin/users', { height: 1000 });
      for (const g of ['Platform setup', 'Governance']) await p.getByText(g, { exact: true }).first().click().catch(() => {});
      await p.locator('.ant-select').first().click(); await p.waitForTimeout(900);
      await shot(p, 'sidebar-tenant-switcher'); await p.context().close();
    });
  },
  async 'users-edit-dialog'({ browser }) { const p = await open(browser, '/admin/users', { height: 1000 }); await p.getByPlaceholder(/^Search/).first().fill('dev.patel'); await p.waitForTimeout(1500); await editRow(p, 'dev.patel'); await shot(p, 'users-edit-dialog'); await p.context().close(); },
  async 'integrations-api-tools'({ browser }) { const p = await open(browser, '/admin/integrations'); await done(p, 'integrations-api-tools'); },
  async 'integrations-api-tool-activity-execution'({ browser }) {
    const p = await open(browser, '/admin/integrations', { height: 1100 }); await rowButton(p, 'lari_demo_echo_background', 'edit');
    await inModal(p, 'Activity label'); await p.waitForTimeout(700);
    await shot(p, 'integrations-api-tool-activity-execution'); await p.context().close();
  },
  async 'integrations-api-tool-options'({ browser }) {
    const p = await open(browser, '/admin/integrations', { height: 1100 }); await rowButton(p, 'lari_demo_echo_approval', 'edit');
    await inModal(p, 'Timeout'); await p.waitForTimeout(700);
    await shot(p, 'integrations-api-tool-options'); await p.context().close();
  },
  async 'integrations-api-tool-authentication'({ browser }) {
    const p = await open(browser, '/admin/integrations', { height: 1100 }); await click(p, 'New API tool');
    await inModal(p, 'Authentication'); await p.waitForTimeout(500);
    await p.locator('.ant-modal').getByRole('combobox', { name: 'Authentication type' }).click(); await p.waitForTimeout(500);
    await p.locator('.ant-select-item-option', { hasText: /Bearer/ }).first().click().catch(() => {}); await p.waitForTimeout(700);
    await p.locator('.ant-modal').getByLabel(/Secret/i).first().click().catch(() => {}); await p.waitForTimeout(600);
    await shot(p, 'integrations-api-tool-authentication'); await p.context().close();
  },
  async 'integrations-mcp-servers'({ browser }) { const p = await open(browser, '/admin/integrations'); await tab(p, 'MCP Servers'); await done(p, 'integrations-mcp-servers', { max: 1500 }); },
  async 'integrations-mcp-edit'({ browser }) {
    const p = await open(browser, '/admin/integrations', { height: 1100 }); await tab(p, 'MCP Servers'); await rowButton(p, 'lari_demo_mcp_learn', 'edit');
    await shot(p, 'integrations-mcp-edit'); await p.context().close();
  },
  async 'integrations-mcp-transports'({ browser }) {
    const p = await open(browser, '/admin/integrations'); await tab(p, 'MCP Servers'); await click(p, 'New MCP server');
    await p.locator('.ant-modal').getByLabel(/Transport/).first().click().catch(() => {}); await p.waitForTimeout(700);
    await shot(p, 'integrations-mcp-transports'); await p.context().close();
  },
  async 'integrations-mcp-http-form'({ browser }) {
    const p = await open(browser, '/admin/integrations'); await tab(p, 'MCP Servers'); await click(p, 'New MCP server');
    await p.locator('.ant-modal').getByLabel(/Transport/).first().click().catch(() => {}); await p.waitForTimeout(500);
    await p.locator('.ant-select-item-option', { hasText: /HTTP/ }).first().click().catch(() => {}); await p.waitForTimeout(600);
    await p.locator('.ant-modal').getByLabel(/^Name|Name/).first().fill('docs-search').catch(() => {});
    await p.locator('.ant-modal').getByLabel(/URL/).first().fill('https://learn.microsoft.com/api/mcp').catch(() => {}); await p.waitForTimeout(400);
    await shot(p, 'integrations-mcp-http-form'); await p.context().close();
  },
  async 'storage-preferences'({ browser }) { const p = await open(browser, '/admin/storage', { width: 1800 }); await done(p, 'storage-preferences', { max: 3600 }); },
  // The usage ledger of the main tenant keeps the rows of the real tests (test agents, test users: the ledger cannot be edited), so the analytics pictures are taken in the
  // tenant of live-usage.mjs: a fictional company with four agents, four people and a short history of real runs.
  async 'analytics-usage'({ browser }) { await inMultiTenant(async () => { const p = await open(browser, '/admin/analytics', { width: 1800, wait: 2500, tenant: await usageTenant() }); await done(p, 'analytics-usage', { max: 3400 }); }); },
  async 'analytics-costs'({ browser }) { await inMultiTenant(async () => { const p = await open(browser, '/admin/analytics', { width: 1800, wait: 2000, tenant: await usageTenant() }); await tab(p, 'Costs', 2500); await done(p, 'analytics-costs', { max: 4400 }); }); },
  async 'system-settings'({ browser }) { const p = await open(browser, '/admin?tab=settings'); await done(p, 'system-settings'); },
  async 'system-regional'({ browser }) { const p = await open(browser, '/admin?tab=settings'); await tab(p, 'Regional'); await done(p, 'system-regional'); },
  async 'system-context'({ browser }) { const p = await open(browser, '/admin?tab=settings'); await tab(p, 'Context'); await done(p, 'system-context'); },
  async 'tenants-list'({ browser }) { const p = await open(browser, '/admin/tenants'); await done(p, 'tenants-list'); },
  async 'tenants-add-modal'({ browser }) {
    const p = await open(browser, '/admin/tenants'); await click(p, 'Add tenant');
    await p.locator('.ant-modal').getByLabel(/Display name/).first().fill('Docs support desk').catch(() => {}); await p.locator('.ant-modal').getByLabel(/Tenant ID/).first().click().catch(() => {}); await p.keyboard.press('Tab'); await p.waitForTimeout(600);
    await shot(p, 'tenants-add-modal'); await p.context().close();
  },
  async 'tenants-access'({ browser }) { const p = await open(browser, '/admin/tenants?view=access&tenant=default'); await done(p, 'tenants-access'); },
  async 'secrets'({ browser }) { const p = await open(browser, '/admin/secrets'); await done(p, 'secrets'); },
  async 'pricing-model-prices'({ browser }) { const p = await open(browser, '/admin/pricing', { wait: 2500 }); await p.getByRole('switch', { name: /Used by agents/ }).first().click().catch(() => {}); await settle(p, 1500); await done(p, 'pricing-model-prices', { max: 1800 }); },
  async 'pricing-overrides'({ browser }) { const p = await open(browser, '/admin/pricing?view=overrides', { wait: 2500 }); if (!(await p.getByRole('tab', { selected: true }).filter({ hasText: /Overrides/ }).count())) await tab(p, 'Overrides'); await done(p, 'pricing-overrides'); },
  async 'pricing-how-resolved'({ browser }) { const p = await open(browser, '/admin/pricing', { wait: 2000 }); await tab(p, 'How prices'); await done(p, 'pricing-how-resolved'); },
  async 'placeholders'({ browser }) { const p = await open(browser, '/admin/placeholders'); await done(p, 'placeholders', { max: 3000 }); },
  async 'budgets'({ browser }) { const p = await open(browser, '/admin/budgets', { wait: 2500 }); await done(p, 'budgets', { max: 1900 }); },
  async 'budgets-dialog'({ browser }) {
    const p = await open(browser, '/admin/budgets', { wait: 2000, height: 1000 }); await p.locator(ROW, { hasText: 'Support Ops' }).filter({ visible: true }).first().getByRole('button', { name: /edit/i }).first().click().catch(() => {}); await p.waitForTimeout(1500);
    await shot(p, 'budgets-dialog'); await p.context().close();
  },
  async 'audit'({ browser }) { const p = await open(browser, '/admin/security-audit', { wait: 2000 }); await done(p, 'audit'); },
  async 'audit-all-events'({ browser }) {
    const p = await open(browser, '/admin/security-audit', { wait: 2000 });
    await p.getByRole('switch').first().click(); await settle(p, 1800);
    await done(p, 'audit-all-events');
  },
  // sidebar and responsive
  async 'sidebar-dark'({ browser }) {
    const p = await open(browser, '/admin/users', { dark: true }); await activeFirst(p); for (const g of ['Platform setup', 'Governance']) await p.getByText(g, { exact: true }).first().click().catch(() => {});
    await p.waitForTimeout(700); await shot(p, 'sidebar-dark'); await p.context().close();
  },
  async 'responsive-admin-users-phone'({ browser }) { const p = await open(browser, '/admin/users', { width: 390, height: 844 }); await byCompany(p); await fit(p, { min: 844, max: 1800 }); await shot(p, 'responsive-admin-users-phone'); await p.context().close(); },
  async 'responsive-admin-menu-phone'({ browser }) {
    const p = await open(browser, '/admin/users', { width: 390, height: 844 }); await byCompany(p); await p.getByRole('button', { name: /menu|navigation/i }).first().click().catch(() => {}); await p.waitForTimeout(900);
    await shot(p, 'responsive-admin-menu-phone'); await p.context().close();
  },
};
