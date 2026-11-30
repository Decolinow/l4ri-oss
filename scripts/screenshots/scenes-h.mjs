// Scenes, part H: the header, the account menu, Preferences, the connection indicator, the agent selector, the chat settings popover,
// the five sub-tabs of System status, the merged Neo4j card, the nested tab bar of Memory and the Platform setup menu.
// They read the live stack and create nothing. The signed-in person's display name, e-mail address and avatar initials are always masked (see authedPage in lib.mjs).
// The chat scenes open an existing conversation of the live stack (the "favourite tea" one of `chat-tool-call`, else the newest), so run them after the chat scenes of part A.
import { authedPage, shot, fit, settle, WEB, DEMO } from './lib.mjs';
import { open, tab } from './scenes-b.mjs';

const RECENT = 'nav[aria-label="Recent conversations"]';
/** Opens an existing conversation (never starts a run): the tool-call one when it exists, else the first of the recent list. */
async function openConversation(p, preferred = 'favourite tea') {
  await p.goto(WEB); await settle(p, 1500);
  const list = p.locator(RECENT);
  const pick = (await list.getByText(preferred, { exact: false }).count()) ? list.getByText(preferred, { exact: false }).first() : list.getByRole('button').or(list.locator('a, li')).first();
  await pick.click(); await settle(p, 2200);
}
/** The hub of live run events: a socket whose handshake is never answered (the indicator stays on Connecting), or one that is closed at once (Offline with Reconnect). */
const HUB = '**/hubs/lari/runs*'; // the app connects with WebSockets only (no negotiate request), so the socket itself is replaced

export const scenes = {
  // ----- header and account
  async 'header-account-menu'({ browser }) {
    const p = await authedPage(browser, DEMO.login, { height: 640 }); await p.goto(WEB); await settle(p, 1500);
    await p.getByRole('button', { name: /Account menu for/ }).click(); await p.waitForTimeout(700);
    await shot(p, 'header-account-menu'); await p.context().close();
  },
  async 'preferences'({ browser }) {
    const p = await authedPage(browser, DEMO.login); await p.goto(WEB + '/preferences'); await settle(p, 1800);
    await fit(p, { max: 3200 }); await shot(p, 'preferences'); await p.context().close();
  },
  async 'preferences-dark'({ browser }) {
    const p = await authedPage(browser, DEMO.login, { theme: 'dark', dark: true }); await p.goto(WEB + '/preferences'); await settle(p, 1800);
    await fit(p, { max: 3200 }); await shot(p, 'preferences-dark'); await p.context().close();
  },
  async 'preferences-phone'({ browser }) {
    const p = await authedPage(browser, DEMO.login, { width: 390, height: 844 }); await p.goto(WEB + '/preferences'); await settle(p, 1800);
    await fit(p, { min: 844, max: 3200 }); await shot(p, 'preferences-phone'); await p.context().close();
  },
  // ----- chat header, connection, composer, settings
  async 'chat-header-title'({ browser }) {
    const p = await authedPage(browser, DEMO.login, { height: 640 }); await openConversation(p);
    await shot(p, 'chat-header-title'); await p.context().close();
  },
  async 'chat-connection-connecting'({ browser }) {
    const p = await authedPage(browser, DEMO.login, { height: 520 });
    await p.routeWebSocket(HUB, () => { /* no server behind it: the SignalR handshake is never answered */ });
    await p.goto(WEB); await settle(p, 600); await p.getByRole('status').filter({ hasText: /Connecting/ }).first().waitFor({ timeout: 10000 }).catch(() => {});
    await shot(p, 'chat-connection-connecting', { clip: { x: 264, y: 0, width: 1176, height: 120 } }); await p.context().close();
  },
  async 'chat-connection-offline'({ browser }) {
    const p = await authedPage(browser, DEMO.login, { height: 520 });
    await p.routeWebSocket(HUB, (ws) => ws.close());
    await p.goto(WEB); await settle(p, 600);
    await p.getByRole('button', { name: 'Reconnect' }).waitFor({ timeout: 30000 });
    await p.waitForTimeout(500);
    await shot(p, 'chat-connection-offline', { clip: { x: 264, y: 0, width: 1176, height: 120 } }); await p.context().close();
  },
  async 'chat-composer-agent-selector'({ browser }) {
    const p = await authedPage(browser, DEMO.login, { height: 760 }); await openConversation(p);
    const box = (await p.getByLabel('Choose agent').boundingBox());
    const vp = p.viewportSize(); const top = Math.max(0, box.y - 120);
    await shot(p, 'chat-composer-agent-selector', { clip: { x: 264, y: top, width: vp.width - 264, height: vp.height - top } }); await p.context().close();
  },
  async 'chat-settings-popover'({ browser }) {
    const p = await authedPage(browser, DEMO.login, { height: 760 }); await openConversation(p);
    await p.getByRole('button', { name: 'Chat display settings' }).click(); await p.waitForTimeout(900);
    await shot(p, 'chat-settings-popover'); await p.context().close();
  },
  // ----- System status, one image per sub-tab (Status, Storage and health and Modules are images 54, 83 and 84)
  async 'system-services'({ browser }) {
    const p = await open(browser, '/admin?tab=settings', { wait: 1500 }); await tab(p, 'Status', 2500); await tab(p, 'Services', 2500);
    await fit(p, { max: 2300 }); await shot(p, 'system-services'); await p.context().close();
  },
  async 'system-operations'({ browser }) {
    const p = await open(browser, '/admin?tab=settings', { wait: 1500 }); await tab(p, 'Status', 2500); await tab(p, 'Operations', 2500);
    await fit(p, { max: 2300 }); await shot(p, 'system-operations'); await p.context().close();
  },
  // the Neo4j card: the tenant's and the install-wide figures of the service in one card (the service picker above it)
  async 'system-storage-neo4j'({ browser }) {
    const p = await open(browser, '/admin?tab=settings', { wait: 1500 }); await tab(p, 'Status', 2500); await tab(p, 'Storage and health', 3000);
    await p.locator('.lari-storage-services').getByText('Neo4j', { exact: true }).first().click(); await p.waitForTimeout(1200);
    await fit(p, { max: 2600 }); await shot(p, 'system-storage-neo4j'); await p.context().close();
  },
  // ----- navigation
  async 'memory-nested-tabs'({ browser }) {
    const p = await open(browser, '/admin/memory', { height: 520 }); await tab(p, 'Governance', 1500); await tab(p, 'Agent override', 1800);
    await shot(p, 'memory-nested-tabs', { clip: { x: 264, y: 56, width: 1176, height: 280 } }); await p.context().close();
  },
  // the sidebar with Platform setup (System, Tenants, Secrets, Pricing, Placeholders, Storage) and Governance (Budgets, Audit, Runs) open
  async 'sidebar-platform-setup'({ browser }) {
    const p = await open(browser, '/admin/storage', { height: 900 });
    for (const [group, item] of [['Platform setup', 'Storage'], ['Governance', 'Runs']]) { if (!(await p.getByRole('link', { name: item, exact: true }).first().isVisible().catch(() => false))) await p.getByText(group, { exact: true }).first().click().catch(() => {}); await p.waitForTimeout(400); }
    await p.waitForTimeout(800);
    await shot(p, 'sidebar-platform-setup', { clip: { x: 0, y: 0, width: 264, height: 900 } }); await p.context().close();
  },
};
