// Scenes, part J: access profiles (custom profiles, the editor, the review step, the delete guard) and the screens that changed with them.
// They need custom profiles, one held by a user and an empty second tenant: seed7.mjs makes them on the synthetic stack, `node live-fixtures.mjs up` on a
// live one (names `lari-demo-tmp-shots-*`; `down` removes them again). The empty state is taken from that second tenant (LARI_EMPTY_TENANT).
import { api, tokenFor, shot, DEMO, STAFF } from './lib.mjs';
import { open, done, boxShot, click } from './scenes-b.mjs';
import { PROFILE, USER, EMPTY_TENANT } from './live-fixtures.mjs';

const ROUTE = '/admin/access-profiles';
/** Clicks an action of the row of a profile: View, Clone or Edit are icon buttons named "<Action> <profile>"; Delete sits in the row menu. */
const rowAction = async (p, name, action) => {
  if (action === 'Delete') {
    await p.getByRole('button', { name: 'More actions for ' + name, exact: true }).click();
    await p.getByRole('menuitem', { name: /Delete/ }).first().click();
  } else await p.getByRole('button', { name: action + ' ' + name, exact: true }).click();
  await p.waitForTimeout(1200);
};
const storedProfile = async (name) => {
  const t = await tokenFor(DEMO.login);
  const list = await api('GET', '/api/admin/access-profiles', t);
  return list.items.find((item) => item.name === name);
};

async function inEmptyTenant(fn) {
  const t = await tokenFor(DEMO.login);
  const before = (await api('GET', '/api/admin/tenants', t)).tenantMode;
  if (before !== 'MultiTenant') await api('PUT', '/api/admin/tenants/mode', t, { tenantMode: 'MultiTenant' });
  try { await fn(); }
  finally { if (before !== 'MultiTenant') await api('PUT', '/api/admin/tenants/mode', t, { tenantMode: before }); }
}

export const scenes = {
  async 'access-profiles-list'({ browser }) { const p = await open(browser, ROUTE); await done(p, 'access-profiles-list'); },
  // A second tenant can only be signed in to in the multi-tenant mode: a single-tenant host (the live community stack) is switched for the length of the scene and put back.
  async 'access-profiles-empty'({ browser }) {
    await inEmptyTenant(async () => { const p = await open(browser, ROUTE, { tenant: EMPTY_TENANT }); await done(p, 'access-profiles-empty'); });
  },
  // the Entities mode of the RAG Graph tab in the same empty tenant: no collection, so no entity
  async 'rag-graph-entities-empty'({ browser }) {
    await inEmptyTenant(async () => {
      // a new tenant has no modules enabled: the RAG screens need vector storage, and the graph a graph storage module (host-configured, shared by the tenants)
      const t = await tokenFor(DEMO.login, EMPTY_TENANT);
      for (const name of ['qdrant', 'neo4j']) await api('PUT', `/api/admin/modules/${name}`, t, { isEnabled: true });
      const p = await open(browser, '/admin/rag?view=graph&mode=entities', { tenant: EMPTY_TENANT, wait: 2500 }); await done(p, 'rag-graph-entities-empty');
    });
  },
  async 'access-profiles-editor'({ browser }) {
    const p = await open(browser, ROUTE, { height: 2400 });
    await click(p, 'New access profile');
    const dialog = p.getByRole('dialog');
    await dialog.locator('input').first().fill('Support lead');
    await dialog.locator('textarea').first().fill('Runs agents and reads the audit trail for the support team.');
    await p.waitForTimeout(500);
    await boxShot(p, 'access-profiles-editor');
    await p.context().close();
  },
  async 'access-profiles-editor-permissions'({ browser }) {
    const p = await open(browser, ROUTE, { height: 1000 });
    await click(p, 'New access profile');
    const dialog = p.getByRole('dialog');
    await dialog.getByRole('checkbox', { name: /^Select all in / }).first().click();
    await dialog.getByRole('checkbox', { name: /^Select all in / }).nth(1).click();
    await dialog.getByRole('textbox', { name: 'Search permissions' }).fill('audit');
    await p.waitForTimeout(600);
    await boxShot(p, 'access-profiles-editor-permissions');
    await p.context().close();
  },
  async 'access-profiles-review-changes'({ browser }) {
    const p = await open(browser, ROUTE, { height: 1000 });
    await rowAction(p, PROFILE.auditor, 'Edit');
    const dialog = p.getByRole('dialog');
    await dialog.getByRole('checkbox', { name: /Read the security audit trail/i }).first().click();
    await dialog.getByRole('checkbox', { name: /Manage knowledge/i }).first().click();
    await click(p, 'Review changes');
    await boxShot(p, 'access-profiles-review-changes');
    await p.context().close();
  },
  async 'access-profiles-version-conflict'({ browser }) {
    const p = await open(browser, ROUTE, { height: 2400 });
    await rowAction(p, PROFILE.curator, 'Edit');
    // The same profile changes through the API while the editor is open: the stored version moves on.
    const t = await tokenFor(DEMO.login);
    const stored = await storedProfile(PROFILE.curator);
    await api('PUT', `/api/admin/access-profiles/${stored.id}`, t, {
      name: stored.name, description: stored.description, permissions: [...stored.permissions, 'lari.usage.read'], version: stored.version,
    });
    await p.getByRole('dialog').locator('textarea').first().fill('Manages collections, memory policies and the graph, and curates the glossary.');
    await click(p, 'Review changes');
    await click(p, 'Save changes', 1500);
    await boxShot(p, 'access-profiles-version-conflict');
    await p.context().close();
  },
  async 'access-profiles-used-by'({ browser }) {
    const p = await open(browser, ROUTE, { height: 2400 });
    await rowAction(p, PROFILE.auditor, 'Edit');
    await p.getByRole('dialog').getByText(/Used by/).first().scrollIntoViewIfNeeded().catch(() => {});
    await p.waitForTimeout(600);
    await boxShot(p, 'access-profiles-used-by');
    await p.context().close();
  },
  async 'access-profiles-builtin-view'({ browser }) {
    const p = await open(browser, ROUTE, { height: 1000 });
    await rowAction(p, 'Viewer', 'View');
    await boxShot(p, 'access-profiles-builtin-view');
    await p.context().close();
  },
  async 'access-profiles-clone'({ browser }) {
    const p = await open(browser, ROUTE);
    await rowAction(p, 'Viewer', 'Clone');
    await boxShot(p, 'access-profiles-clone');
    await p.context().close();
  },
  async 'access-profiles-delete-guard'({ browser }) {
    const p = await open(browser, ROUTE);
    await rowAction(p, PROFILE.auditor, 'Delete');
    await boxShot(p, 'access-profiles-delete-guard');
    await p.context().close();
  },
  async 'access-profiles-delete-confirm'({ browser }) {
    const p = await open(browser, ROUTE);
    await rowAction(p, PROFILE.temporary, 'Delete');
    await boxShot(p, 'access-profiles-delete-confirm');
    await p.context().close();
  },
  // A user that holds no profile with lari.profiles.manage (the staff users hold runs only): the shared "not allowed" state.
  async 'access-profiles-no-permission'({ browser }) { const p = await open(browser, ROUTE, { user: STAFF.login }); await done(p, 'access-profiles-no-permission'); },
  async 'access-profiles-dark'({ browser }) { const p = await open(browser, ROUTE, { dark: true }); await done(p, 'access-profiles-dark'); },
  async 'access-profiles-mobile'({ browser }) { const p = await open(browser, ROUTE, { width: 390, height: 844 }); await done(p, 'access-profiles-mobile'); },
  async 'users-access-profiles-select'({ browser }) {
    const p = await open(browser, '/admin/users', { height: 1000 });
    await p.getByPlaceholder(/^Search/).first().fill(USER.displayName); await p.waitForTimeout(1200);
    await rowAction(p, USER.displayName, 'Edit');
    await p.getByRole('button', { name: 'Show list' }).click().catch(() => {});
    await p.waitForTimeout(500);
    await shot(p, 'users-access-profiles-select'); // the whole window: the effective permissions popover reaches out of the dialog
    await p.context().close();
  },
};
