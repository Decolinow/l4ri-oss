import { msg } from '../../i18n';
export const ADMIN_ROUTE_TO_TAB = {
  'admin-settings': 'settings',
  'admin-users': 'users',
  'admin-access-profiles': 'access-profiles',
  'admin-tenants': 'tenants',
  'admin-agents': 'agents',
  'admin-budgets': 'budgets',
  'admin-pricing': 'pricing',
  'admin-rag': 'rag',
  'admin-integrations': 'integrations',
  'admin-skills': 'skills',
  'admin-prompts': 'prompts',
  'admin-placeholders': 'placeholders',
  'admin-secrets': 'secrets',
  'admin-whatsapp': 'whatsapp',
  'admin-telegram': 'telegram',
  'admin-home': 'home',
  'admin-voice': 'voice',
  'admin-memory': 'memory',
  'admin-storage': 'storage',
  'admin-analytics': 'analytics',
  'admin-security-audit': 'security-audit',
} as const;

export type AdminFrontendRouteId = keyof typeof ADMIN_ROUTE_TO_TAB;

/**
 * The one name of each admin screen. The sidebar entry, the last breadcrumb item and the page heading (h1) all read it,
 * so a screen is never called one thing in the menu and another in its title; the longer idea belongs in the page
 * description. `System` is the title of its default view; its Regional, Context and Status views carry their own title
 * under a breadcrumb that links back to System.
 */
export const ADMIN_TAB_TITLES = {
  settings: msg('System'),
  users: msg('Users'),
  'access-profiles': msg('Access profiles'),
  tenants: msg('Organizations'),
  agents: msg('Agents'),
  budgets: msg('Spend'),
  pricing: msg('Pricing'),
  rag: msg('RAG'),
  integrations: msg('Integrations'),
  skills: msg('Skills'),
  prompts: msg('Prompt catalog'),
  placeholders: msg('Placeholders'),
  secrets: msg('Secrets'),
  whatsapp: msg('WhatsApp'),
  telegram: msg('Telegram'),
  home: msg('Smart home'),
  voice: msg('Voice'),
  memory: msg('Memory'),
  storage: msg('Storage'),
  analytics: msg('Spend'),
  'security-audit': msg('Audit'),
} as const satisfies Record<(typeof ADMIN_ROUTE_TO_TAB)[AdminFrontendRouteId], string>;

/** The menu label, breadcrumb item and heading of an admin route. */
export function adminRouteTitle(routeId: AdminFrontendRouteId): string {
  return ADMIN_TAB_TITLES[ADMIN_ROUTE_TO_TAB[routeId]];
}

const ADMIN_TABS_WITH_OWN_ROUTE: ReadonlySet<string> = new Set(
  Object.values(ADMIN_ROUTE_TO_TAB).filter((tab) => tab !== 'settings'),
);

/**
 * The path the shell resolves its route, sidebar entry and breadcrumb from. The admin console also
 * opens from the query form `/admin?tab=users`; that URL belongs to the same entry as `/admin/users`,
 * so it resolves to the canonical path. Sub-views of System (`regional`, `context`, `status`) and
 * unknown tabs stay on `/admin`. Every other URL is returned unchanged.
 */
export function resolveShellPath(pathname: string, search: string): string {
  // Model pricing was merged into the single Pricing screen; its old address keeps working.
  if (pathname.replace(/\/+$/, '') === '/admin/model-pricing') return '/admin/pricing';
  if (pathname.replace(/\/+$/, '') !== '/admin') return pathname;
  const rawTab = new URLSearchParams(search).get('tab');
  const tab = rawTab === 'model-pricing' ? 'pricing' : rawTab;
  return tab && ADMIN_TABS_WITH_OWN_ROUTE.has(tab) ? `/admin/${tab}` : pathname;
}

/**
 * The address a bookmark of a removed admin screen should open instead, or null when the address is current. The Graph menu entry
 * (`/admin/graph`, `/admin?tab=graph`) was merged into the Graph tab of the RAG screen; an `entity` parameter is kept and opens the
 * Entities mode on that entity.
 */
export function legacyAdminRedirect(pathname: string, search: string): string | null {
  const params = new URLSearchParams(search);
  const isGraphPath = pathname.replace(/\/+$/, '') === '/admin/graph';
  const isGraphTab = pathname.replace(/\/+$/, '') === '/admin' && params.get('tab') === 'graph';
  if (!isGraphPath && !isGraphTab) return null;
  const target = new URLSearchParams({ view: 'graph', mode: 'entities' });
  const entity = params.get('entity')?.trim() ?? '';
  if (entity && entity.length <= 200 && ![...entity].some((char) => char.charCodeAt(0) < 32)) target.set('entity', entity);
  return `/admin/rag?${target.toString()}`;
}

/** Replaces a removed admin address in the browser's history with the one that took its place; true when it did. */
export function applyLegacyAdminRedirect(): boolean {
  const target = legacyAdminRedirect(window.location.pathname, window.location.search);
  if (target === null) return false;
  window.history.replaceState(null, '', target);
  return true;
}
