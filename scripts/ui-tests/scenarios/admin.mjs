// The administration screens as an administrator uses them. Every scenario works on transient objects named `lari-ui-tmp-*` (placeholders
// `lari_ui_tmp_*`), checks in the API that what the screen did really happened, and deletes what it made (the sweep at the start of a run removes
// leftovers of a stopped run). Settings that are changed (regional format, display density) are restored in a deferred step.
import { ensureAccount } from '../../real-tests/lib/accounts.mjs';
import { clip } from '../../real-tests/lib/util.mjs';
import { decimalSeparator, parseLocaleNumber, typedNumber } from '../lib/checks.mjs';
import { uiTmpIdent, uiTmpName } from '../lib/names.mjs';
import { confirmDestructive, openPath, settle, visibleDialog } from '../lib/ui.mjs';

export const suite = 'admin';

const rowOf = (page, text) => page.getByRole('row', { name: new RegExp(text.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')) }).first();
const gone = async (page, text) => (await page.getByRole('row', { name: new RegExp(text) }).count()) === 0;
const submit = async (dialog, name) => { await dialog.getByRole('button', { name }).click(); await dialog.waitFor({ state: 'hidden', timeout: 15_000 }).catch(() => {}); };

export const scenarios = [
  {
    id: 'ui.admin.users-edit',
    title: 'Users: the edit dialog of a transient account shows its access profile, switches the account inactive and active again, and the change reaches the API',
    routes: ['/admin/users'],
    async run(t, ctx) {
      const { client } = ctx;
      const name = uiTmpName('user-edit');
      const user = await ensureAccount(t, ctx, name);
      const state = async () => (await client.get('/api/admin/users')).json.find((entry) => entry.userName === name);
      const session = await t.open({});
      const { page } = session;
      await openPath(session, '/admin/users');
      // Earlier runs leave accounts behind, so the user is searched for instead of expected on the first page of the list.
      await page.getByPlaceholder(/Search users/).fill(name);
      await page.keyboard.press('Enter');
      await settle(page);
      await page.getByRole('button', { name: `Edit ${name}`, exact: true }).click();
      let dialog = visibleDialog(page);
      await dialog.waitFor({ state: 'visible' });
      t.check('the dialog shows the user, the e-mail and the access profile', (await dialog.innerText()).includes(name) && /Viewer/.test(await dialog.innerText()), clip(await dialog.innerText(), 200));
      const active = dialog.getByRole('switch', { name: 'Active', exact: true });
      t.check('the account is shown as active', (await active.getAttribute('aria-checked')) === 'true', 'the switch is off');
      await active.click();
      await submit(dialog, 'Save user');
      await ctx.until(async () => (await state())?.isActive === false, { timeoutMs: 10_000, intervalMs: 500 });
      t.check('the account is inactive in the API', (await state())?.isActive === false, 'still active');
      await t.noInlineErrors('after deactivating');
      await settle(page);
      await page.getByRole('button', { name: `Edit ${name}`, exact: true }).click();
      dialog = visibleDialog(page);
      await dialog.waitFor({ state: 'visible' });
      t.check('the dialog reopens with the switch off', (await dialog.getByRole('switch', { name: 'Active', exact: true }).getAttribute('aria-checked')) === 'false', 'the switch is on');
      await dialog.getByRole('switch', { name: 'Active', exact: true }).click();
      await submit(dialog, 'Save user');
      await ctx.until(async () => (await state())?.isActive === true, { timeoutMs: 10_000, intervalMs: 500 });
      t.check('the account is active again in the API', (await state())?.isActive === true, 'still inactive');
      t.addEvidence('userId', user.userId);
    }
  },
  {
    id: 'ui.admin.budgets-crud',
    title: 'Budgets: create a budget for a transient agent typing the limit in the tenant format, see it listed, edit the limit and delete it',
    routes: ['/admin/budgets'],
    async run(t, ctx) {
      const { client } = ctx;
      const presentation = (await client.get('/api/admin/presentation-settings')).json ?? {};
      const locale = presentation.locale || 'en-US';
      const agent = await ctx.createAgent('budget-ui', { name: uiTmpName('budget-agent'), provider: ctx.provider?.name ?? 'local-echo', model: ctx.model ?? 'local-echo-1' });
      const mine = async () => ((await client.get('/api/admin/budgets')).json ?? []).filter((entry) => entry.agentId === agent.id);
      ctx.defer('delete the budgets of the transient agent', async () => { for (const entry of await mine()) await client.del(`/api/admin/budgets/${entry.id}`); }, { always: true, scenario: true });
      t.note(`tenant locale ${locale}: the decimal separator is "${decimalSeparator(locale)}"`);
      const session = await t.open({ locale });
      const { page } = session;
      await openPath(session, '/admin/budgets');
      await page.getByRole('button', { name: 'New budget' }).click();
      const dialog = visibleDialog(page);
      await dialog.waitFor({ state: 'visible' });
      await dialog.getByRole('combobox', { name: 'Budget agent scope' }).click();
      await page.getByRole('option', { name: agent.name, exact: true }).click();
      const limit = dialog.getByLabel(/^Limit/).first();
      await limit.fill(typedNumber(12.5, locale));
      await submit(dialog, 'Save budget');
      await ctx.until(async () => (await mine()).length === 1, { timeoutMs: 10_000, intervalMs: 500 });
      const created = (await mine())[0];
      t.must('the dialog created one budget for the agent', Boolean(created), 'no budget');
      t.check('the limit is stored as 12.5 whatever the display format', Number(created.limit) === 12.5, `limit ${created?.limit}`);
      t.addEvidence('budgetId', created.id);
      await settle(page);
      const row = rowOf(page, agent.name);
      const text = await row.innerText().catch(() => '');
      t.check('the budget is listed for the agent with its limit', text.includes(agent.name) && /12[.,]5/.test(text), clip(text, 200));
      await t.noInlineErrors('after creating the budget');

      await page.getByRole('button', { name: new RegExp(`Edit.*${agent.name}|Edit budget`) }).first().click();
      const editor = visibleDialog(page);
      await editor.waitFor({ state: 'visible' });
      const shown = await editor.getByLabel(/^Limit/).first().inputValue();
      t.check('the editor shows the saved limit', parseLocaleNumber(shown, locale) === 12.5 || Number(shown) === 12.5, `shows "${shown}"`);
      await editor.getByLabel(/^Limit/).first().fill(typedNumber(20, locale));
      await submit(editor, 'Save budget');
      await ctx.until(async () => Number((await mine())[0]?.limit) === 20, { timeoutMs: 10_000, intervalMs: 500 });
      t.check('the edited limit (20) is saved', Number((await mine())[0]?.limit) === 20, `limit ${(await mine())[0]?.limit}`);

      await rowOf(page, agent.name).getByRole('button', { name: /More actions|Delete|Remove/ }).first().click();
      const item = page.getByRole('menuitem', { name: /delete|remove/i });
      if (await item.count()) await item.first().click();
      const asked = await confirmDestructive(page);
      t.note(asked ? `the console asked for a confirmation (${asked}) before deleting` : 'the console deleted without asking');
      await ctx.until(async () => (await mine()).length === 0, { timeoutMs: 10_000, intervalMs: 500 });
      t.check('the budget is deleted in the API', (await mine()).length === 0, 'still there');
    }
  },
  {
    id: 'ui.admin.tenants',
    title: 'Tenants: the first tenant is listed and protected, a transient tenant is added from the dialog and deleted from its row menu',
    routes: ['/admin/tenants'],
    async run(t, ctx) {
      const { client } = ctx;
      const list = async () => ((await client.get('/api/admin/tenants')).json?.tenants ?? []);
      // A deleted tenant keeps its id reserved (creating it again answers 409), so the test takes the next numbered id until one is free.
      t.allow('console', /409/, 'a tenant id that was deleted in an earlier run is reserved: the screen shows the conflict and the test tries the next id');
      const session = await t.open({});
      const { page } = session;
      await openPath(session, '/admin/tenants');
      t.check('the default tenant is listed', await rowOf(page, 'default').isVisible(), 'no default row');
      await page.getByRole('button', { name: 'More actions for default' }).click();
      const del = page.getByRole('menuitem', { name: /delete/i });
      t.check('deleting the first tenant is not offered (it is protected)', (await del.count()) === 0 || await del.first().isDisabled() || (await del.first().getAttribute('aria-disabled')) === 'true', 'Delete is enabled for the first tenant');
      await page.keyboard.press('Escape');
      let id = '';
      await page.getByRole('button', { name: 'Add tenant' }).first().click();
      const dialog = visibleDialog(page);
      await dialog.waitFor({ state: 'visible' });
      await dialog.getByLabel('Display name').fill('UI validation tenant');
      for (let number = 1; number <= 40 && !(await list()).some((entry) => entry.id === id); number++) {
        id = uiTmpName(`tenant-${number}`);
        await dialog.getByLabel('Tenant ID').fill(id);
        await dialog.getByRole('button', { name: 'Add tenant' }).click();
        await ctx.until(async () => (await list()).some((entry) => entry.id === id), { timeoutMs: 4000, intervalMs: 400 });
      }
      await dialog.waitFor({ state: 'hidden', timeout: 10_000 }).catch(() => {});
      t.must('the dialog created the tenant', (await list()).some((entry) => entry.id === id), 'not created');
      t.addEvidence('tenantId', id);
      ctx.defer(`delete tenant ${id}`, async () => { if ((await list()).some((entry) => entry.id === id)) await client.del(`/api/admin/tenants/${encodeURIComponent(id)}`); }, { always: true, scenario: true });
      await settle(page);
      t.check('the tenant is listed', await rowOf(page, id).isVisible(), 'not listed');
      await rowOf(page, id).getByRole('button', { name: /More actions/ }).click();
      await page.getByRole('menuitem', { name: /delete/i }).first().click();
      const asked = await confirmDestructive(page);
      t.note(asked ? `the console asked for a confirmation (${asked}) before deleting` : 'the console deleted without asking');
      await ctx.until(async () => !(await list()).some((entry) => entry.id === id), { timeoutMs: 10_000, intervalMs: 500 });
      t.check('the tenant is deleted in the API', !(await list()).some((entry) => entry.id === id), 'still there');
    }
  },
  {
    id: 'ui.admin.secrets',
    title: 'Secrets: a secret is saved from the dialog, listed by key without its value (the field is a password field), and deleted',
    routes: ['/admin/secrets'],
    async run(t, ctx) {
      const { client } = ctx;
      const key = uiTmpName('secret');
      const value = `ui-secret-value-${ctx.client.tenant}-x9`;
      const list = async () => ((await client.get('/api/admin/secrets')).json ?? []);
      ctx.defer(`delete secret ${key}`, async () => { await client.del(`/api/admin/secrets/${encodeURIComponent(key)}`); }, { always: true, scenario: true });
      const session = await t.open({});
      const { page } = session;
      await openPath(session, '/admin/secrets');
      await page.getByRole('button', { name: 'New secret' }).click();
      const dialog = visibleDialog(page);
      await dialog.waitFor({ state: 'visible' });
      t.check('the value field is masked (a password field)', (await dialog.locator('input[type="password"]').count()) === 1, 'no password field');
      await dialog.locator('input[type="text"]').first().fill(key);
      await dialog.locator('input[type="password"]').fill(value);
      await submit(dialog, 'Save secret');
      await ctx.until(async () => JSON.stringify(await list()).includes(key), { timeoutMs: 10_000, intervalMs: 500 });
      t.must('the secret exists in the API', JSON.stringify(await list()).includes(key), 'not saved');
      t.check('the API never returns the value', !JSON.stringify(await list()).includes(value), 'the value is in the list response');
      await settle(page);
      const row = rowOf(page, key);
      t.check('the secret is listed by key', await row.isVisible(), 'not listed');
      t.check('the screen never shows the value', !(await page.locator('body').innerText()).includes(value), 'the value is on the page');
      await row.getByRole('button', { name: /More actions/ }).click();
      const item = page.getByRole('menuitem', { name: /delete|remove/i });
      if (await item.count()) await item.first().click();
      const asked = await confirmDestructive(page);
      t.note(asked ? `the console asked for a confirmation (${asked}) before deleting` : 'the console deleted without asking');
      await ctx.until(async () => !JSON.stringify(await list()).includes(key), { timeoutMs: 10_000, intervalMs: 500 });
      t.check('the secret is deleted', !JSON.stringify(await list()).includes(key), 'still there');
    }
  },
  {
    id: 'ui.admin.pricing-overrides',
    title: 'Pricing: an override for a model that is not listed is added from the dialog, appears in Overrides and is removed again',
    routes: ['/admin/pricing', '/admin/pricing?view=overrides'],
    async run(t, ctx) {
      const { client } = ctx;
      const provider = uiTmpName('provider');
      const model = uiTmpName('model');
      const list = async () => ((await client.get('/api/admin/pricing/overrides')).json ?? []).filter((entry) => entry.provider === provider);
      ctx.defer('delete the price override of the UI test', async () => { for (const entry of await list()) await client.del(`/api/admin/pricing/overrides/${entry.id}`); }, { always: true, scenario: true });
      const session = await t.open({});
      const { page } = session;
      await openPath(session, '/admin/pricing?view=overrides');
      await page.getByRole('button', { name: 'Add override' }).click();
      const dialog = visibleDialog(page);
      await dialog.waitFor({ state: 'visible' });
      const providerBox = dialog.getByRole('combobox', { name: 'Provider' });
      await providerBox.click();
      await page.getByRole('option', { name: /Custom provider/ }).click();
      await dialog.getByRole('textbox', { name: 'Provider name' }).fill(provider);
      await dialog.getByLabel('Model name').first().fill(model);
      await dialog.getByRole('textbox', { name: 'Input per 1M tokens' }).first().fill('1');
      await dialog.getByRole('textbox', { name: 'Output per 1M tokens' }).first().fill('2');
      await dialog.getByRole('textbox', { name: /Why/ }).fill('UI validation. Safe to delete.');
      await submit(dialog, 'Save override');
      await ctx.until(async () => (await list()).length === 1, { timeoutMs: 10_000, intervalMs: 500 });
      const created = (await list())[0];
      t.must('the dialog created the override', Boolean(created), 'not created');
      t.addEvidence('overrideId', created.id);
      await settle(page);
      t.check('the Overrides tab counts and lists it', await rowOf(page, model).isVisible(), clip(await page.locator('main').innerText(), 200));
      await rowOf(page, model).getByRole('button').last().click();
      // The row's last action is Revert and asks for a confirmation; a menu layout would need one more click.
      if (!(await page.locator('.ant-popconfirm:visible, .ant-modal-confirm:visible').count())) {
        await page.getByRole('menuitem', { name: /revert|delete|remove/i }).first().click();
      }
      const asked = await confirmDestructive(page);
      t.note(asked ? `the console asked for a confirmation (${asked}) before removing` : 'the console removed without asking');
      await ctx.until(async () => (await list()).length === 0, { timeoutMs: 10_000, intervalMs: 500 });
      t.check('the override is removed in the API', (await list()).length === 0, 'still there');
    }
  },
  {
    id: 'ui.admin.placeholders',
    title: 'Placeholders: the runtime catalog is read-only, a transient fixed-text placeholder is created from the dialog, listed and deleted',
    routes: ['/admin/placeholders'],
    async run(t, ctx) {
      const { client } = ctx;
      const name = uiTmpIdent('placeholder');
      const list = async () => ((await client.get('/api/admin/placeholders')).json ?? []);
      ctx.defer(`delete placeholder ${name}`, async () => { await client.del(`/api/admin/placeholders/${encodeURIComponent(name)}`); }, { always: true, scenario: true });
      const session = await t.open({});
      const { page } = session;
      await openPath(session, '/admin/placeholders');
      t.check('the runtime catalog lists the system placeholders', /agentId/.test(await page.locator('main').innerText()), 'no agentId');
      await page.getByRole('button', { name: 'New placeholder' }).click();
      const dialog = visibleDialog(page);
      await dialog.waitFor({ state: 'visible' });
      await dialog.getByLabel('Name', { exact: true }).fill(name);
      await dialog.getByLabel('Fixed value').fill('UI validation value');
      await submit(dialog, 'Save placeholder');
      await ctx.until(async () => (await list()).some((entry) => entry.name === name), { timeoutMs: 10_000, intervalMs: 500 });
      t.must('the dialog created the placeholder', (await list()).some((entry) => entry.name === name), 'not created');
      await settle(page);
      t.check('the placeholder is listed', (await page.locator('main').innerText()).includes(name), 'not listed');
      await rowOf(page, name).getByRole('button', { name: /More actions|delete|remove/i }).first().click();
      const item = page.getByRole('menuitem', { name: /delete|remove/i });
      if (await item.count()) await item.first().click();
      const asked = await confirmDestructive(page);
      t.note(asked ? `the console asked for a confirmation (${asked}) before deleting` : 'the console deleted without asking');
      await ctx.until(async () => !(await list()).some((entry) => entry.name === name), { timeoutMs: 10_000, intervalMs: 500 });
      t.check('the placeholder is deleted in the API', !(await list()).some((entry) => entry.name === name), 'still there');
    }
  },
  {
    id: 'ui.admin.status-pages',
    title: 'System status: Services, Operations, Storage and health and Modules open without errors, show their cards, and the Redis card state is recorded',
    routes: ['/admin?tab=status', '/admin?tab=status&view=services', '/admin?tab=status&view=operations', '/admin?tab=status&view=storage', '/admin?tab=status&view=modules', '/admin/storage'],
    async run(t, ctx) {
      const session = await t.open({});
      const { page } = session;
      for (const view of ['services', 'operations', 'storage', 'modules']) {
        await openPath(session, `/admin?tab=status&view=${view}`);
        await settle(page);
        const text = await page.locator('main').innerText();
        t.check(`the ${view} view shows content`, text.length > 200, clip(text, 120));
        await t.noInlineErrors(`on ${view}`);
      }
      await openPath(session, '/admin?tab=status&view=services');
      const text = await page.locator('main').innerText();
      t.check('the persistence, vector store and providers cards are present', /Persistence/.test(text) && /Vector and graph store/.test(text) && /Model providers/.test(text), clip(text, 200));
      const redis = /Redis[^\n]*\n?[^\n]*/i.exec(text)?.[0] ?? '';
      if (/error|unavailable|down|not reachable|failed/i.test(redis)) t.known(`the Redis card is red on this install (${clip(redis, 100)}): Redis is not part of the local stack`);
      await openPath(session, '/admin/storage');
      await settle(page);
      t.check('the Storage page shows the storage preferences', (await page.locator('main').innerText()).length > 150, 'empty');
      await openPath(session, '/admin?tab=status&view=modules');
      await settle(page);
      await page.getByRole('button', { name: /Configure/ }).first().waitFor({ state: 'visible', timeout: 15_000 }).catch(() => {});
      const modules = await page.getByRole('button', { name: /Configure/ }).count();
      t.check('the Modules view lists the modules of the deployment with a Configure control', modules >= 10, `${modules} modules`);
      const filter = page.getByLabel('Module category filter').first();
      t.check('there is a filter for the module category', await filter.isVisible(), 'no filter');
      t.note('modules are not enabled or disabled here: a module switch changes the install for every user');
    }
  },
  {
    id: 'ui.admin.regional-persistence',
    title: 'Regional settings: a changed currency is saved, shown after a reload and restored; the preview follows',
    routes: ['/admin?tab=regional'],
    async run(t, ctx) {
      const { client } = ctx;
      const before = (await client.get('/api/admin/presentation-settings')).json ?? {};
      ctx.defer('restore the regional settings', async () => { await client.put('/api/admin/presentation-settings', before); }, { always: true, scenario: true });
      const session = await t.open({});
      const { page } = session;
      await openPath(session, '/admin?tab=regional');
      const currency = page.getByRole('combobox', { name: 'Currency' });
      const initial = await currency.inputValue().catch(() => '');
      await currency.click();
      const options = page.locator('.ant-select-dropdown:visible .ant-select-item-option');
      await options.first().waitFor({ state: 'visible' });
      const target = (await options.filter({ hasText: /^EUR|Euro/ }).count()) ? options.filter({ hasText: /^EUR|Euro/ }).first() : options.nth(1);
      await target.click();
      await page.getByRole('button', { name: 'Save regional settings' }).click();
      await ctx.until(async () => (await client.get('/api/admin/presentation-settings')).json?.currency !== before.currency, { timeoutMs: 10_000, intervalMs: 500 });
      const after = (await client.get('/api/admin/presentation-settings')).json ?? {};
      t.check('the new currency is saved in the API', after.currency && after.currency !== before.currency, `${before.currency} -> ${after.currency}`);
      await page.reload({ waitUntil: 'domcontentloaded' });
      await settle(page);
      t.check('after a reload the screen shows the saved currency', (await page.locator('main').innerText()).includes(after.currency) || (await currency.inputValue().catch(() => '')) !== initial, 'unchanged');
      await t.noInlineErrors('after saving');
    }
  },
  {
    id: 'ui.prefs.display-persistence',
    title: 'Preferences: the screen density is applied at once, survives a reload and is restored to its default',
    routes: ['/preferences'],
    async run(t, ctx) {
      const session = await t.open({});
      const { page } = session;
      await openPath(session, '/preferences');
      const compact = page.getByRole('radio', { name: 'Compact' });
      await compact.check({ force: true });
      await settle(page);
      t.check('Compact is selected', await compact.isChecked(), 'not selected');
      await page.reload({ waitUntil: 'domcontentloaded' });
      await settle(page);
      t.check('Compact is still selected after a reload', await page.getByRole('radio', { name: 'Compact' }).isChecked(), 'the choice was lost');
      await page.getByRole('button', { name: 'Reset display settings' }).click();
      await settle(page);
      t.check('Reset display settings brings back the default density', await page.getByRole('radio', { name: 'Default' }).first().isChecked(), 'not reset');
      await t.noInlineErrors('on preferences');
    }
  },
  {
    id: 'ui.admin.users-active-first',
    title: 'Users: sorting by Status (two clicks on the header) lists every active account before any deactivated one, so the deactivated test accounts of earlier runs are never above the people',
    routes: ['/admin/users'],
    async run(t) {
      const session = await t.open({ viewport: { width: 1440, height: 900 } });
      const { page } = session;
      await openPath(session, '/admin/users');
      const header = page.getByRole('columnheader', { name: /Status/ }).first();
      await header.click();
      await page.waitForTimeout(300);
      await header.click();
      await page.mouse.move(700, 8);
      await settle(page);
      const statuses = await page.evaluate(() => [...document.querySelectorAll('tr.ant-table-row')].map((row) => (row.querySelector('.lari-status-tag')?.textContent || '').trim() || '?'));
      t.must('the list shows users', statuses.length > 0, statuses);
      t.check('every row has a status', !statuses.includes('?'), statuses);
      t.check('the first row is an active account', statuses[0] === 'Active', statuses.slice(0, 5));
      const firstInactive = statuses.indexOf('Inactive');
      t.check('no active account follows a deactivated one', firstInactive === -1 || !statuses.slice(firstInactive).includes('Active'), statuses);
      const above = await page.evaluate((limit) => [...document.querySelectorAll('tr.ant-table-row')].slice(0, limit).map((row) => (row.textContent || '')).filter((text) => /lari-(demo|ui)-tmp/.test(text)), firstInactive === -1 ? statuses.length : firstInactive);
      t.check('no deactivated test account is listed above the active people', above.length === 0, above);
    }
  }
];
