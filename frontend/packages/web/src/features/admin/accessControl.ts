import type { AdminPermissionGroup } from '../../app/frontend/frontendContracts';
import { ADMIN_TAB_LANDING_ORDER, canOpenAdminTab } from './adminPermissions';
import { humanize } from '../../utils/labels';
import { msg, t } from '../../i18n';
import { moduleLabel } from '../admin-agents/moduleNames';

export const ROLES = ['Administrator', 'Developer', 'Operator', 'Viewer'];
export const TENANTS_MANAGE_PERMISSION = 'lari.tenants.manage';
export const SYSTEM_CONFIGURE_PERMISSION = 'lari.system.configure';
export const PLATFORM_VIEW_PERMISSION = 'lari.platform.view';
/** Lists the runs of every user of the tenant (Administration, Governance, Runs). Held explicitly: the Administrator role alone does not grant it. */
export const RUNS_READ_ALL_PERMISSION = 'lari.runs.read_all';

export const SYSTEM_PERMISSIONS = [
  'lari.runs.execute',
  'lari.runs.read_all',
  'lari.tools.execute',
  'lari.tools.privileged',
  'lari.profiles.manage',
  'lari.agents.manage',
  'lari.system.configure',
  TENANTS_MANAGE_PERMISSION,
  PLATFORM_VIEW_PERMISSION,
];

/** Backwards-compatible name; core exposes system permissions only. */
export const PERMISSIONS = [...SYSTEM_PERMISSIONS];

/** System permissions plus installed module contributions and known stored values. */
export function getAdminPermissionIds(
  groups: readonly AdminPermissionGroup[],
  additionalPermissions: readonly string[] = []
): string[] {
  const unique = new Map<string, string>();
  for (const permission of [
    ...SYSTEM_PERMISSIONS,
    ...groups.flatMap((group) => group.permissions),
    ...additionalPermissions,
  ]) {
    const normalized = permission.trim().toLowerCase();
    if (normalized && !unique.has(normalized)) unique.set(normalized, permission);
  }
  return Array.from(unique.values());
}

/** Replaces one known permission group while retaining values owned by other groups. */
export function replaceAdminPermissionGroupSelection(
  currentPermissions: readonly string[],
  groupPermissions: readonly string[],
  selectedPermissions: readonly string[]
): string[] {
  const normalize = (permission: string) => permission.trim().toLowerCase();
  const replaced = new Set(groupPermissions.map(normalize));
  const next = currentPermissions.filter((permission) => !replaced.has(normalize(permission)));
  const included = new Set(next.map(normalize));

  for (const permission of selectedPermissions) {
    const normalized = normalize(permission);
    if (normalized && !included.has(normalized)) {
      next.push(permission.trim());
      included.add(normalized);
    }
  }

  return next;
}

export const toggleValue = (
  values: string[],
  value: string,
  enabled: boolean
): string[] => enabled
  ? [...values, value].filter((item, index, all) =>
      all.findIndex((candidate) => candidate.toLowerCase() === item.toLowerCase())
      === index)
  : values.filter((item) => item.toLowerCase() !== value.toLowerCase());

export const hasPermission = (permissions: string[] | undefined, required: string) =>
  permissions?.some((permission) => permission.trim().toLowerCase() === required.toLowerCase()) === true;

/**
 * True when the person can open at least one Administration screen: they hold the permission of one of them (a custom
 * profile never carries the Administrator role, so the role alone is not the test). The runs history is one more screen,
 * with its own permission.
 */
export const canAccessAdmin = (
  roles: readonly string[] | undefined,
  permissions: readonly string[] | undefined
) => ADMIN_TAB_LANDING_ORDER.some((tab) => canOpenAdminTab(tab, roles, permissions))
  || hasPermission(permissions as string[] | undefined, RUNS_READ_ALL_PERMISSION);

/**
 * The labels of the platform permissions, for a screen that has no catalogue at hand (and the fallback of one that has:
 * the catalogue from GET /api/admin/permissions wins when it lists the id).
 */
const PERMISSION_LABELS: Readonly<Record<string, string>> = {
  'lari.runs.execute': msg('Run agents'),
  'lari.runs.fork': msg('Repeat a run from a step'),
  'lari.runs.read_all': msg('Read every user\'s runs'),
  'lari.runs.manage_all': msg('Act on other users\' runs'),
  'lari.memories.manage_all': msg('Manage other users\' memories'),
  'lari.memories.read_all': msg('Read the memory graph of other users'),
  'lari.media.manage_all': msg('Manage other users\' media'),
  'lari.tools.execute': msg('Use tools'),
  'lari.tools.privileged': msg('Approve privileged tools'),
  'lari.tools.files.write': msg('Write and edit files'),
  'lari.tools.files.manage': msg('Delete and move files'),
  'lari.agents.manage': msg('Manage agents'),
  'lari.knowledge.manage': msg('Manage knowledge'),
  'lari.integrations.manage': msg('Manage integrations'),
  'lari.profiles.manage': msg('Manage users and access profiles'),
  'lari.audit.read': msg('Read the security audit trail'),
  'lari.billing.manage': msg('Manage budgets and pricing'),
  'lari.plans.manage': msg('Manage plans'),
  'lari.usage.read': msg('Read usage analytics'),
  'lari.system.configure': msg('Configure the system'),
  'lari.secrets.manage': msg('Manage secrets'),
  'lari.channels.manage': msg('Manage channels'),
  'lari.status.view': msg('View system status'),
  'lari.channels.simulate': msg('Use the channel simulator'),
  'lari.tenants.manage': msg('Manage organizations'),
  'lari.platform.view': msg('View platform health'),
};

/**
 * A permission id for a person to read ("Run agents", not `lari.runs.execute`). A system permission has a fixed label; a
 * permission contributed by a module is its id without the `lari.` prefix, with dots and underscores read as spaces.
 * The id itself stays the stored value.
 */
export function permissionLabel(permission: string): string {
  const key = permission.trim();
  const known = PERMISSION_LABELS[key.toLowerCase()];
  if (known) return t(known);
  // A module outside `lari.` names its permissions <vendor>.<area>.read or .manage.
  const product = /^(?!lari\.)[a-z][a-z0-9-]*\.(.+)\.(read|manage)$/i.exec(key);
  if (product) {
    const area = moduleLabel(product[1], humanize(product[1].replace(/[._-]+/g, '_')));
    return product[2].toLowerCase() === 'read' ? t('{area}: view', { area }) : t('{area}: manage', { area });
  }
  const words = key.replace(/^lari\./i, '').split(/[._-]+/).filter(Boolean).join('_');
  return words ? humanize(words) : key;
}
