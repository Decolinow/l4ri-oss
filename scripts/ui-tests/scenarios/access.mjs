// Access profiles as an administrator and as a person with a narrow profile use them: the Access profiles screen (Governance), the profile
// choice in the Users dialog with the effective permissions, the guard that refuses to delete a profile that is in use, the version conflict of
// two editors, the permission-based menu and the 403 state, and the Access cache card of the System status. Transient objects only:
// `lari-ui-tmp-` profiles and accounts (the accounts are deactivated when a scenario ends, the profiles are deleted; the sweep removes what a
// stopped run left, after taking the profile away from its holders).
import { ensureAccount, findUser, loginAs } from '../../real-tests/lib/accounts.mjs';
import { clip } from '../../real-tests/lib/util.mjs';
import { uiTmpName } from '../lib/names.mjs';
import { chooseOption, openPath, settle, visibleDialog } from '../lib/ui.mjs';

export const suite = 'access';

const AUDIT = 'lari.audit.read';
const USAGE = 'lari.usage.read';
const escape = (text) => text.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
const rows = (response) => (Array.isArray(response.json) ? response.json : response.json?.items ?? []);
const profilesOf = async (client) => rows(await client.get('/api/admin/access-profiles'));
const profileNamed = async (client, name) => (await profilesOf(client)).find((entry) => entry.name === name);
const sameSet = (left, right) => left.length === right.length && [...left].map((id) => id.toLowerCase()).sort().join(',') === [...right].map((id) => id.toLowerCase()).sort().join(',');

/** The catalogue entries (id, label, grantable) of the permissions a scenario ticks; labels come from the API, never from a literal. */
async function catalogueEntries(t, client, ids) {
  const catalogue = (await client.get('/api/admin/permissions', { expect: 200 })).json ?? {};
  const all = [...(catalogue.areas ?? []).flatMap((area) => area.permissions ?? []), ...(catalogue.hostLevel ?? [])];
  const found = ids.map((id) => all.find((entry) => entry.id.toLowerCase() === id));
  if (found.some((entry) => !entry)) t.skip(`the permission catalogue of this host lacks ${ids.filter((id, index) => !found[index]).join(', ')}`);
  if (found.some((entry) => entry.grantable === false)) t.skip(`the harness administrator cannot grant ${found.filter((entry) => entry.grantable === false).map((entry) => entry.id).join(', ')}`);
  return { entries: found, labelOf: (id) => all.find((entry) => entry.id.toLowerCase() === id.toLowerCase())?.label ?? id };
}

/** Ticks (or unticks) one permission in the editor: the search field narrows the list to it, the checkbox is named by its label. */
async function setPermission(dialog, entry, checked) {
  await dialog.getByLabel('Search permissions').fill(entry.id);
  const box = dialog.getByRole('checkbox', { name: new RegExp(`^${escape(entry.label)}`) }).first();
  await box.waitFor({ state: 'visible', timeout: 10_000 });
  if ((await box.isChecked()) !== checked) await box.click({ force: true });
  await dialog.getByLabel('Search permissions').fill('');
}

const profileRow = (page, name) => page.getByRole('row', { name: new RegExp(escape(name)) }).first();

export const scenarios = [
  {
    id: 'ui.admin.access-profiles',
    title: 'Access profiles: create a transient profile with two permissions, assign it to a transient user and see its effective permissions, a profile in use cannot be deleted, a second editor causes a version conflict, then it is deleted without leaving a grant',
    routes: ['/admin/access-profiles', '/admin/users'],
    async run(t, ctx) {
      const { client } = ctx;
      const PROFILE = uiTmpName('profile');
      const USER = uiTmpName('user');
      const { entries, labelOf } = await catalogueEntries(t, client, [AUDIT, USAGE]);
      const viewer = (await client.get('/api/admin/access-profiles/viewer')).json;
      for (const left of (await profilesOf(client)).filter((entry) => entry.name === PROFILE)) await client.del(`/api/admin/access-profiles/${left.id}`);
      const user = await ensureAccount(t, ctx, USER, { profileIds: ['viewer'] });
      // Registered after the account's own cleanup, so it runs first: the profile leaves the user, then it is deleted.
      ctx.defer(`take ${PROFILE} from ${USER} and delete it`, async () => {
        const current = await findUser(ctx, USER);
        const mine = await profileNamed(client, PROFILE);
        if (current && mine && (current.profileIds ?? []).includes(mine.id)) { const kept = current.profileIds.filter((id) => id !== mine.id); await client.put(`/api/admin/users/${current.userId}`, { isActive: current.isActive, profileIds: kept.length > 0 ? kept : ['viewer'] }); }
        if (mine) await client.del(`/api/admin/access-profiles/${mine.id}`);
      }, { always: true, scenario: true });
      // The version conflict is answered 409 and the browser logs it; so is the refused delete of a profile in use if the screen sent it.
      t.allow('console', /409/, 'a second editor saved the profile first: the API answers 409 version_conflict and the editor shows the conflict');

      const session = await t.open({});
      const { page } = session;
      await openPath(session, '/admin/access-profiles');
      t.check('the screen lists the built-in profiles with their Built-in tag', /Administrator/.test(await page.locator('main').innerText()) && (await page.getByText('Built-in', { exact: true }).count()) >= 4, clip(await page.locator('main').innerText(), 160));

      // Create: name, description and two permissions in the checklist.
      await page.getByRole('button', { name: 'New access profile' }).first().click();
      let dialog = visibleDialog(page);
      await dialog.waitFor({ state: 'visible' });
      t.check('the editor opens as New access profile with Create profile unavailable until there is a name', /New access profile/.test(await dialog.innerText()) && await dialog.getByRole('button', { name: 'Create profile' }).isDisabled(), clip(await dialog.innerText(), 120));
      await dialog.getByLabel('Name', { exact: true }).fill(PROFILE);
      await dialog.getByLabel('Description').fill('UI validation profile. Safe to delete.');
      for (const entry of entries) await setPermission(dialog, entry, true);
      await dialog.getByRole('button', { name: 'Create profile' }).click();
      await dialog.waitFor({ state: 'hidden', timeout: 15_000 }).catch(() => {});
      await settle(page);
      const created = await ctx.until(async () => profileNamed(client, PROFILE), { timeoutMs: 10_000, intervalMs: 500 });
      t.must('the editor created the profile (it exists in the API)', Boolean(created), `no profile named ${PROFILE}`);
      t.addEvidence('profileId', created.id);
      t.check('the profile holds exactly the two permissions that were ticked', sameSet(created.permissions ?? [], [AUDIT, USAGE]), JSON.stringify(created.permissions));
      t.check('the notice says the profile was created', /created/i.test(await page.locator('main').innerText()), 'no notice');
      await t.noInlineErrors('after creating the profile');
      let row = profileRow(page, PROFILE);
      const cells = await row.getByRole('cell').allInnerTexts().catch(() => []);
      t.check('the row shows the profile with 2 permissions and 0 users', await row.isVisible() && cells.some((cell) => cell.trim() === '2') && cells.some((cell) => cell.trim() === '0'), cells.join(' | '));
      t.check('a custom profile has no Built-in tag', !/Built-in/.test(await row.innerText()), clip(await row.innerText(), 120));

      // Assign it to the transient user in the Users dialog and read the effective permissions.
      await openPath(session, '/admin/users');
      // Earlier runs leave accounts behind, so the user is searched for instead of expected on the first page of the list.
      await page.getByPlaceholder(/Search users/).fill(USER);
      await page.keyboard.press('Enter');
      await settle(page);
      await page.getByRole('button', { name: `Edit ${USER}`, exact: true }).click();
      dialog = visibleDialog(page);
      await dialog.waitFor({ state: 'visible' });
      const before = await dialog.getByText(/Effective permissions: \d+/).innerText();
      await chooseOption(page, dialog.getByRole('combobox', { name: 'Access profiles' }), PROFILE);
      await page.keyboard.press('Escape'); // closes the open list (the select takes the key; the dialog stays)
      await page.locator('.ant-select-dropdown:visible').first().waitFor({ state: 'hidden', timeout: 5000 }).catch(() => {});
      const after = await dialog.getByText(/Effective permissions: \d+/).innerText();
      const count = (text) => Number(/(\d+)/.exec(text)?.[1] ?? NaN);
      t.check('choosing the profile adds its permissions to the effective ones', count(after) > count(before), `${before} -> ${after}`);
      await dialog.getByRole('button', { name: 'Show list' }).click();
      const popover = page.locator('.ant-popover:visible').last();
      await popover.waitFor({ state: 'visible', timeout: 5000 }).catch(() => {});
      const listed = await popover.innerText().catch(() => '');
      t.check('the effective list names both permissions of the profile', entries.every((entry) => listed.includes(entry.label)), clip(listed, 200));
      await page.keyboard.press('Escape'); // closes the open list (the select takes the key; the dialog stays)
      await page.locator('.ant-select-dropdown:visible').first().waitFor({ state: 'hidden', timeout: 5000 }).catch(() => {});
      await dialog.getByRole('button', { name: 'Save user' }).click();
      await dialog.waitFor({ state: 'hidden', timeout: 15_000 }).catch(() => {});
      await settle(page);
      const assigned = await ctx.until(async () => { const current = await findUser(ctx, USER); return (current?.profileIds ?? []).includes(created.id) ? current : null; }, { timeoutMs: 10_000, intervalMs: 500 });
      t.must('the user holds the profile in the API', Boolean(assigned), 'the profile was not saved');
      const effective = new Set(assigned.permissions.map((id) => labelOf(id)));
      t.check('the API effective permissions hold both permissions of the profile plus the viewer ones', assigned.permissions.some((id) => id.toLowerCase() === AUDIT) && assigned.permissions.some((id) => id.toLowerCase() === USAGE) && (viewer?.permissions ?? []).every((id) => assigned.permissions.some((held) => held.toLowerCase() === id.toLowerCase())), JSON.stringify(assigned.permissions).slice(0, 200));
      const userRow = page.getByRole('row', { name: new RegExp(escape(USER)) }).first();
      t.check('the Users table shows the profile as a tag of the user', (await userRow.innerText()).includes(PROFILE), clip(await userRow.innerText(), 160));
      await page.getByRole('button', { name: `Edit ${USER}`, exact: true }).click();
      dialog = visibleDialog(page);
      await dialog.waitFor({ state: 'visible' });
      t.check('reopened, the dialog shows the profile selected and the same effective count as the API', (await dialog.innerText()).includes(PROFILE) && count(await dialog.getByText(/Effective permissions: \d+/).innerText()) === effective.size, `${await dialog.getByText(/Effective permissions: \d+/).innerText()} vs ${effective.size} distinct labels`);
      await page.keyboard.press('Escape');
      await dialog.waitFor({ state: 'hidden', timeout: 5000 }).catch(() => {});

      // A profile in use cannot be deleted: the dialog says who holds it and Delete profile is disabled; the API refuses the same.
      await openPath(session, '/admin/access-profiles');
      row = profileRow(page, PROFILE);
      const usersCell = await row.getByRole('cell').allInnerTexts().catch(() => []);
      t.check('the row now counts 1 user', usersCell.some((cell) => cell.trim() === '1'), usersCell.join(' | '));
      await page.getByRole('button', { name: `More actions for ${PROFILE}` }).click();
      await page.getByRole('menuitem', { name: 'Delete' }).click();
      dialog = visibleDialog(page);
      await dialog.waitFor({ state: 'visible' });
      await dialog.getByText(/is in use/).waitFor({ state: 'visible', timeout: 10_000 }).catch(() => {});
      t.check('the delete dialog says the profile is in use and names its user', /is in use/.test(await dialog.innerText()) && (await dialog.innerText()).includes(USER), clip(await dialog.innerText(), 200));
      t.check('Delete profile is disabled while the profile is in use', await dialog.getByRole('button', { name: 'Delete profile' }).isDisabled(), 'Delete profile is enabled');
      const refused = await client.del(`/api/admin/access-profiles/${created.id}`);
      t.check('the API refuses the same delete (409 profile_in_use)', refused.status === 409 && refused.json?.code === 'profile_in_use', `HTTP ${refused.status} ${refused.json?.code ?? ''}`);
      await dialog.getByRole('button', { name: 'Cancel' }).click();
      await dialog.waitFor({ state: 'hidden', timeout: 5000 }).catch(() => {});
      t.check('the profile still exists after the refused delete', Boolean(await profileNamed(client, PROFILE)), 'the profile vanished');

      // The version conflict: another editor saves the profile while this editor is open; saving here shows the conflict, Reload keeps the draft.
      await page.getByRole('button', { name: `Edit ${PROFILE}`, exact: true }).click();
      dialog = visibleDialog(page);
      await dialog.waitFor({ state: 'visible' });
      const current = await profileNamed(client, PROFILE);
      const elsewhere = await client.put(`/api/admin/access-profiles/${current.id}`, { name: PROFILE, description: 'Changed by a second editor.', permissions: [AUDIT, USAGE], version: current.version });
      t.must('the second editor saves first (HTTP 200)', elsewhere.status === 200, `HTTP ${elsewhere.status}`);
      await setPermission(dialog, entries[1], false);
      await dialog.getByRole('button', { name: 'Review changes' }).click();
      t.check('the review step lists the removed permission and how many users it applies to', /Removed \(1\)/.test(await dialog.innerText()) && (await dialog.innerText()).includes(entries[1].label) && /Applies to 1 user/.test(await dialog.innerText()), clip(await dialog.innerText(), 260));
      await dialog.getByRole('button', { name: 'Save changes' }).click();
      await dialog.getByText('Someone else changed this profile.').waitFor({ state: 'visible', timeout: 10_000 }).catch(() => {});
      t.check('saving over a newer version shows the conflict and keeps the editor open', await dialog.getByText('Someone else changed this profile.').isVisible() && await dialog.isVisible(), clip(await dialog.innerText(), 200));
      t.check('nothing was saved by the conflicting request', sameSet((await profileNamed(client, PROFILE)).permissions, [AUDIT, USAGE]), 'the permissions changed');
      await dialog.getByRole('button', { name: 'Reload' }).click();
      await dialog.getByText(/Showing the latest version/).waitFor({ state: 'visible', timeout: 10_000 }).catch(() => {});
      t.check('Reload shows the latest version and keeps the unsaved choice', /Showing the latest version/.test(await dialog.innerText()), clip(await dialog.innerText(), 200));
      await dialog.getByRole('button', { name: 'Review changes' }).click();
      await dialog.getByRole('button', { name: 'Save changes' }).click();
      await dialog.waitFor({ state: 'hidden', timeout: 15_000 }).catch(() => {});
      await settle(page);
      const saved = await ctx.until(async () => { const latest = await profileNamed(client, PROFILE); return sameSet(latest?.permissions ?? [], [AUDIT]) ? latest : null; }, { timeoutMs: 10_000, intervalMs: 500 });
      t.check('after the reload the save goes through: the profile holds only the audit permission', Boolean(saved), JSON.stringify((await profileNamed(client, PROFILE))?.permissions));

      // Delete without leaving a grant: the profile is taken from the user first, then deleted from its dialog.
      await client.put(`/api/admin/users/${user.userId}`, { isActive: true, profileIds: ['viewer'] }, { expect: 200 });
      await openPath(session, '/admin/access-profiles');
      await page.getByRole('button', { name: `More actions for ${PROFILE}` }).click();
      await page.getByRole('menuitem', { name: 'Delete' }).click();
      dialog = visibleDialog(page);
      await dialog.waitFor({ state: 'visible' });
      const confirmDelete = dialog.getByRole('button', { name: 'Delete profile' });
      await ctx.until(async () => confirmDelete.isEnabled(), { timeoutMs: 10_000, intervalMs: 300 });
      t.check('with no holder left the delete dialog asks for a confirmation and enables Delete profile', /cannot be undone/.test(await dialog.innerText()) && await confirmDelete.isEnabled(), clip(await dialog.innerText(), 200));
      await confirmDelete.click();
      await dialog.waitFor({ state: 'hidden', timeout: 15_000 }).catch(() => {});
      await settle(page);
      await ctx.until(async () => !(await profileNamed(client, PROFILE)), { timeoutMs: 10_000, intervalMs: 500 });
      t.check('the profile is gone from the API', !(await profileNamed(client, PROFILE)), 'still there');
      t.check('the profile is gone from the list', (await page.getByRole('row', { name: new RegExp(escape(PROFILE)) }).count()) === 0, 'still listed');
      const clean = await findUser(ctx, USER);
      t.check('the user keeps no stale grant: no profile of the deleted one and no audit or usage permission beyond the viewer profile', clean && !(clean.profileIds ?? []).includes(created.id) && [AUDIT, USAGE].every((id) => !clean.permissions.some((held) => held.toLowerCase() === id) || (viewer?.permissions ?? []).some((held) => held.toLowerCase() === id)), JSON.stringify(clean?.permissions).slice(0, 200));
      await t.noInlineErrors('after deleting the profile');
    }
  },
  {
    id: 'ui.admin.access-gating',
    title: 'Permission-based screens: a user whose only permission is lari.audit.read sees only Audit in the menu, lands on it from the console address and gets the permission-denied state (and a 403 from the API) on Users and Access profiles',
    routes: ['/admin/security-audit', '/admin/access-profiles'],
    async run(t, ctx) {
      const { client } = ctx;
      const PROFILE = uiTmpName('audit-only');
      const USER = uiTmpName('audit-user');
      for (const left of (await profilesOf(client)).filter((entry) => entry.name === PROFILE)) await client.del(`/api/admin/access-profiles/${left.id}`);
      await catalogueEntries(t, client, [AUDIT]);
      const made = await client.post('/api/admin/access-profiles', { name: PROFILE, description: 'UI validation profile. Safe to delete.', permissions: [AUDIT] }, { expect: 201 });
      const profile = made.json;
      t.addEvidence('profileId', profile.id);
      await ensureAccount(t, ctx, USER, { profileIds: [profile.id] });
      ctx.defer(`take ${PROFILE} from ${USER} and delete it`, async () => {
        const current = await findUser(ctx, USER);
        if (current && (current.profileIds ?? []).includes(profile.id)) await client.put(`/api/admin/users/${current.userId}`, { isActive: current.isActive, profileIds: ['viewer'] });
        await client.del(`/api/admin/access-profiles/${profile.id}`);
      }, { always: true, scenario: true });
      const stored = await findUser(ctx, USER);
      t.check('the user holds only the audit permission through the profile', sameSet(stored?.permissions ?? [], [AUDIT]), JSON.stringify(stored?.permissions));

      const signedIn = await loginAs(ctx, USER);
      t.must('the transient user signs in through the API', Boolean(signedIn.json?.accessToken), `HTTP ${signedIn.status}`);
      const own = { token: signedIn.json.accessToken };
      t.check('the API answers the user list with 403 permission_required for this user', await (async () => { const answer = await client.get('/api/admin/users', own); return answer.status === 403 && answer.json?.code === 'permission_required'; })(), 'the API did not refuse');
      t.allow('console', /403|Forbidden/i, 'the user lacks lari.profiles.manage: the admin calls of the screens they may not open answer 403');

      const session = await t.open({ token: signedIn.json.accessToken });
      const { page } = session;
      await openPath(session, '/admin/security-audit');
      t.check('Audit opens with its heading and no permission-denied state', (await page.getByRole('heading', { level: 1 }).first().innerText().catch(() => '')) === 'Audit' && (await page.getByText('You do not have access').count()) === 0, (await page.locator('main').innerText().catch(() => '')).slice(0, 120));
      const entries = (await page.locator('[role="menuitem"]').evaluateAll((nodes) => nodes.map((node) => (node.getAttribute('aria-label') || node.innerText || '').trim()).filter(Boolean)));
      t.addEvidence('menu', entries.join(', ').slice(0, 200));
      t.check('the Administration menu offers Audit', entries.includes('Audit'), entries.join(', '));
      // Only entries whose name is specific to Administration (a name such as Agents or Memory may also be a chat or knowledge entry).
      const hidden = ['System', 'Users', 'Access profiles', 'Tenants', 'Budgets', 'Pricing', 'Integrations', 'Placeholders', 'Secrets', 'Analytics'];
      t.check('no other Administration entry is offered (the menu follows the permissions)', hidden.every((label) => !entries.includes(label)), `offered: ${hidden.filter((label) => entries.includes(label)).join(', ')}`);

      // An address the user may not open shows the permission-denied state in place (no Not found, no empty screen).
      for (const path of ['/admin/users', '/admin/access-profiles']) {
        await openPath(session, path);
        t.check(`${path} shows "You do not have access"`, await page.getByText('You do not have access').first().isVisible(), (await page.locator('main').innerText().catch(() => '')).slice(0, 120));
        t.check(`${path} does not show the screen's data (no table of users or profiles)`, (await page.getByRole('table').count()) === 0, 'a table is shown');
      }
      // The console address lands on the first screen the user may open.
      await openPath(session, '/admin');
      t.check('the bare console address lands on Audit, the only screen this user may open', new URL(page.url()).pathname === '/admin/security-audit', new URL(page.url()).pathname);
    }
  },
  {
    id: 'ui.admin.status-access-cache',
    title: 'System status, Services: the Access cache card shows the cache mode, circuit, feed and entries (only with the platform permission; recorded as skipped without it)',
    routes: ['/admin?tab=status&view=services'],
    async run(t) {
      const session = await t.open({});
      const { page } = session;
      await openPath(session, '/admin?tab=status&view=services');
      const card = page.getByTestId('status-card-access-cache');
      await card.waitFor({ state: 'visible', timeout: 10_000 }).catch(() => {});
      if (!(await card.isVisible())) {
        const withheld = /lari\.platform\.view/.test(await page.locator('main').innerText());
        t.skipCheck('the Access cache card shows the mode, circuit, feed and entries', withheld ? 'host details are withheld from this account (lari.platform.view is a host-level grant): grant it to the harness administrator to cover the card' : 'this host does not report the access cache');
        return;
      }
      const text = await card.innerText();
      t.check('the card is titled Access cache and shows a mode (Mode: ...)', /Access cache/.test(text) && /Mode: \S+/.test(text), clip(text, 160));
      t.check('the card shows the feed and the number of cached entries', /Feed: \S+/.test(text) && /\d+ cached entr(y|ies)/.test(text), clip(text, 160));
      t.check('the circuit is shown as the state tag of the card', (await card.locator('[data-tone]').count()) > 0, clip(text, 160));
      t.check('a circuit that is open or degraded is drawn as a warning, any other as information', ['warning', 'info'].includes(await card.getAttribute('data-tone')), `tone ${await card.getAttribute('data-tone')}`);
      await t.noInlineErrors('on the Services view');
    }
  },
  {
    id: 'ui.admin.access-profile-pickers',
    title: 'The other places that choose access profiles: System settings (Default access profiles), the agent editor (Access profiles, optional) and the tenant access form (profiles and host-level permissions); read only, nothing is saved',
    routes: ['/admin', '/admin/agents', '/admin/tenants?view=access'],
    async run(t) {
      const session = await t.open({});
      const { page } = session;

      await openPath(session, '/admin');
      const defaults = page.getByRole('combobox', { name: 'Default access profiles' });
      t.check('System settings has a Default access profiles choice', await defaults.isVisible().catch(() => false), 'no Default access profiles combobox');
      await defaults.click().catch(() => {});
      await page.locator('.ant-select-dropdown:visible .ant-select-item-option').first().waitFor({ state: 'visible', timeout: 8000 }).catch(() => {});
      const options = await page.locator('.ant-select-dropdown:visible .ant-select-item-option').allInnerTexts().catch(() => []);
      t.check('the choice offers profiles but never Administrator', options.length > 0 && !options.some((option) => /^Administrator/.test(option)), options.join(' | '));
      await page.keyboard.press('Escape');

      await openPath(session, '/admin/agents');
      await page.getByRole('button', { name: 'New agent' }).first().click();
      const editor = visibleDialog(page);
      await editor.waitFor({ state: 'visible' });
      // The New agent dialog is three steps; the governance settings are on the last one.
      await editor.getByRole('button', { name: '3. Advanced' }).click();
      const picker = editor.getByRole('combobox', { name: 'Access profiles' });
      await picker.scrollIntoViewIfNeeded().catch(() => {});
      t.check('the agent editor has Access profiles (optional) under Governance and security', /Access profiles \(optional\)/.test(await editor.innerText()) && await picker.count() === 1, 'no Access profiles field');
      await page.keyboard.press('Escape');
      await editor.waitFor({ state: 'hidden', timeout: 5000 }).catch(() => {});

      await openPath(session, '/admin/tenants?view=access');
      const tenantChoice = page.getByRole('combobox', { name: 'Tenant to grant access' });
      if (!(await tenantChoice.isVisible().catch(() => false))) {
        t.skipCheck('the tenant access form shows the profiles and the host-level permissions', 'the form is not offered to this account (it needs lari.tenants.manage, a host-level grant) or the install has no tenant');
        return;
      }
      await chooseOptionFirst(page, tenantChoice);
      const userChoice = page.getByRole('combobox', { name: 'User to grant access' });
      if (await userChoice.isEnabled().catch(() => false)) {
        await chooseOptionFirst(page, userChoice);
        t.check('the tenant access form offers the tenant access profiles', await page.getByRole('combobox', { name: 'Tenant access profiles' }).isVisible().catch(() => false), 'no profiles choice');
        t.check('the tenant access form has Host-level permissions, granted to the person and not through a profile', /Host-level permissions/.test(await page.locator('main').innerText()), 'no host-level permissions');
      } else {
        t.skipCheck('the tenant access form shows the profiles and the host-level permissions', 'the selected tenant has no user to grant access to');
      }
    }
  }
];

async function chooseOptionFirst(page, combobox) {
  await combobox.click();
  await page.locator('.ant-select-dropdown:visible .ant-select-item-option').first().click();
  await settle(page);
}
