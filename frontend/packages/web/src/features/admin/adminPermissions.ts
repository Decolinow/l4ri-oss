/**
 * Which permission opens which Administration screen, in one place. It mirrors the backend (docs/api/index.md, the
 * permission of each area): the menu, the direct address and the data each screen loads all read it, so "can open this
 * screen" and "may call its API" are one fact. A screen is listed under the permissions that open it (any one is enough).
 * This file imports nothing, so the route manifest, the access helpers and the pages can all use it.
 */

export const PERMISSIONS = {
  runsExecute: 'lari.runs.execute',
  runsFork: 'lari.runs.fork',
  runsReadAll: 'lari.runs.read_all',
  agentsManage: 'lari.agents.manage',
  knowledgeManage: 'lari.knowledge.manage',
  integrationsManage: 'lari.integrations.manage',
  profilesManage: 'lari.profiles.manage',
  auditRead: 'lari.audit.read',
  billingManage: 'lari.billing.manage',
  usageRead: 'lari.usage.read',
  systemConfigure: 'lari.system.configure',
  secretsManage: 'lari.secrets.manage',
  statusView: 'lari.status.view',
  tenantsManage: 'lari.tenants.manage',
  platformView: 'lari.platform.view',
  plansRead: 'lari.plans.read',
  plansManage: 'lari.plans.manage',
  plansApprove: 'lari.plans.approve',
  plansSettings: 'lari.plans.settings',
  channelsManage: 'lari.channels.manage',
  channelsSimulate: 'lari.channels.simulate',
} as const;

/** Granted to people on the membership, never by a profile: an Administrator does not hold them implicitly. */
const HOST_LEVEL_PERMISSIONS: ReadonlySet<string> = new Set([PERMISSIONS.tenantsManage, PERMISSIONS.platformView]);

/** The permissions that open each Administration tab (any one). The System tab holds the settings and the status views. */
export const ADMIN_TAB_PERMISSIONS: Readonly<Record<string, readonly string[]>> = {
  settings: [PERMISSIONS.systemConfigure, PERMISSIONS.statusView],
  users: [PERMISSIONS.profilesManage],
  'access-profiles': [PERMISSIONS.profilesManage],
  tenants: [PERMISSIONS.tenantsManage],
  agents: [PERMISSIONS.agentsManage],
  budgets: [PERMISSIONS.billingManage],
  pricing: [PERMISSIONS.billingManage],
  rag: [PERMISSIONS.knowledgeManage],
  integrations: [PERMISSIONS.integrationsManage],
  skills: [PERMISSIONS.agentsManage],
  prompts: [PERMISSIONS.agentsManage],
  placeholders: [PERMISSIONS.agentsManage],
  secrets: [PERMISSIONS.secretsManage],
  whatsapp: [PERMISSIONS.channelsManage],
  telegram: [PERMISSIONS.profilesManage],
  home: [PERMISSIONS.integrationsManage],
  voice: [PERMISSIONS.systemConfigure],
  memory: [PERMISSIONS.knowledgeManage],
  storage: [PERMISSIONS.systemConfigure],
  analytics: [PERMISSIONS.usageRead],
  'security-audit': [PERMISSIONS.auditRead],
};

/**
 * Tabs a permission also opens to read, with nothing to save there: what an agent points to, for who manages agents. The API
 * accepts only the reads.
 */
const ADMIN_TAB_READ_PERMISSIONS: Readonly<Record<string, readonly string[]>> = {
  rag: [PERMISSIONS.agentsManage],
  memory: [PERMISSIONS.agentsManage],
  'access-profiles': [PERMISSIONS.agentsManage],
};

/** The order in which the shell lands on the first screen a person may open. */
export const ADMIN_TAB_LANDING_ORDER: readonly string[] = [
  'settings', 'users', 'access-profiles', 'agents', 'budgets', 'pricing', 'rag', 'integrations', 'skills', 'prompts',
  'placeholders', 'secrets', 'whatsapp', 'telegram', 'home', 'voice', 'memory', 'storage', 'analytics', 'security-audit', 'tenants',
];

const normalize = (value: string) => value.trim().toLowerCase();

/**
 * True when the person holds the permission. A tenant-level permission is also held by the built-in Administrator (the
 * backend's own rule: the Administrator holds every tenant-level permission); a host-level one only when granted.
 */
export function holdsPermission(
  roles: readonly string[] | undefined,
  permissions: readonly string[] | undefined,
  permission: string,
): boolean {
  const wanted = normalize(permission);
  if (permissions?.some((value) => normalize(value) === wanted)) return true;
  if (HOST_LEVEL_PERMISSIONS.has(wanted)) return false;
  return roles?.some((role) => normalize(role) === 'administrator') === true;
}

/** True when the person holds at least one of the permissions that open the tab. */
export function canOpenAdminTab(
  tab: string,
  roles: readonly string[] | undefined,
  permissions: readonly string[] | undefined,
): boolean {
  const required = ADMIN_TAB_PERMISSIONS[tab];
  if (required === undefined) return false;
  return [...required, ...(ADMIN_TAB_READ_PERMISSIONS[tab] ?? [])]
    .some((permission) => holdsPermission(roles, permissions, permission));
}

/** The first tab the person may open, or null when they may open none. */
export function firstOpenableAdminTab(
  roles: readonly string[] | undefined,
  permissions: readonly string[] | undefined,
): string | null {
  // A screen the person manages comes before one they can only read.
  return ADMIN_TAB_LANDING_ORDER.find((tab) => ADMIN_TAB_PERMISSIONS[tab].some((permission) => holdsPermission(roles, permissions, permission)))
    ?? ADMIN_TAB_LANDING_ORDER.find((tab) => canOpenAdminTab(tab, roles, permissions))
    ?? null;
}
