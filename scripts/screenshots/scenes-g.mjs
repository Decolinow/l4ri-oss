// Scenes, part G: the usage maintenance dialogs, the export card and the module Configure dialogs that show host-only (read-only) settings.
// They open dialogs and save nothing. Provider modules are not photographed here: their dialogs sit next to key fields.
import { shot, fit, settle } from './lib.mjs';
import { open, tab, boxShot, ROW } from './scenes-b.mjs';

const moduleDialog = async (browser, slug, name, page2 = false) => {
  const p = await open(browser, '/admin?tab=settings', { wait: 1500, height: 1100 });
  await tab(p, 'Status', 2000); await tab(p, 'Modules', 2000);
  if (page2 && (await p.locator('.ant-pagination-item-2').count())) { await p.locator('.ant-pagination-item-2').click(); await p.waitForTimeout(1000); } // all 16 modules fit on one page now
  await p.locator(ROW, { hasText: name }).filter({ visible: true }).filter({ has: p.getByRole('button', { name: /Configure/ }) }).first().getByRole('button', { name: /Configure/ }).click(); await p.waitForTimeout(1800);
  await shot(p, slug); await p.context().close();
};

export const scenes = {
  // the Reprice interval dialog (the cost of past ledger rows is recomputed from the current price catalog; nothing is saved here)
  async 'analytics-reprice-dialog'({ browser }) {
    const p = await open(browser, '/admin/analytics', { wait: 2500, height: 1000 });
    await p.getByRole('button', { name: /Reprice interval/ }).first().click(); await p.waitForTimeout(1500);
    await shot(p, 'analytics-reprice-dialog'); await p.context().close();
  },
  async 'analytics-recompute-dialog'({ browser }) {
    const p = await open(browser, '/admin/analytics', { wait: 2500, height: 1000 });
    await p.getByRole('button', { name: /Recompute rollups/ }).first().click(); await p.waitForTimeout(1500);
    await shot(p, 'analytics-recompute-dialog'); await p.context().close();
  },
  // the Parquet export card on its own (the page is long: the card is scrolled into view)
  async 'analytics-export-card'({ browser }) {
    const p = await open(browser, '/admin/analytics', { wait: 2500, height: 800 });
    const card = p.locator('.ant-card', { hasText: 'Parquet export' }).last(); await card.scrollIntoViewIfNeeded(); await p.waitForTimeout(600);
    await shot(p, 'analytics-export-card', { clip: await card.boundingBox().then((b) => ({ x: b.x - 12, y: b.y - 12, width: b.width + 24, height: b.height + 24 })) });
    await p.context().close();
  },
  async 'system-module-configure-mongodb'({ browser }) { await moduleDialog(browser, 'system-module-configure-mongodb', 'MongoDB'); },
  async 'system-module-configure-usage-export'({ browser }) { await moduleDialog(browser, 'system-module-configure-usage-export', 'Usage export', true); },
  async 'system-module-configure-local-disk'({ browser }) { await moduleDialog(browser, 'system-module-configure-local-disk', 'Local Disk', true); },
};
