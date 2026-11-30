import { describe, expect, test, vi } from 'vitest';
import {
  canOpenAdminTab,
  firstOpenableAdminTab,
  holdsPermission,
} from '../../../../dist/features/admin/adminPermissions.js';
import { canAccessAdmin } from '../../../../dist/features/admin/accessControl.js';
import { createApiFetch } from '../../../../dist/services/http/apiFetch.js';
import {
  catalogueLabel,
  diffPermissions,
  indexCatalogue,
  isStrongerThanCaller,
  sortProfiles,
} from '../../../../dist/features/admin-access-profiles/accessCatalog.js';
import { catalogue, auditor, viewer, administrator } from './fixtures';

describe('which screen a person may open', () => {
  test('an Administrator holds every tenant-level permission but neither host-level one', () => {
    expect(holdsPermission(['Administrator'], [], 'lari.profiles.manage')).toBe(true);
    expect(holdsPermission(['Administrator'], [], 'lari.tenants.manage')).toBe(false);
    expect(holdsPermission(['Administrator'], ['lari.tenants.manage'], 'lari.tenants.manage')).toBe(true);
  });

  test.each([
    ['users', 'lari.profiles.manage'],
    ['access-profiles', 'lari.profiles.manage'],
    ['agents', 'lari.agents.manage'],
    ['budgets', 'lari.billing.manage'],
    ['rag', 'lari.knowledge.manage'],
    ['integrations', 'lari.integrations.manage'],
    ['secrets', 'lari.secrets.manage'],
    ['analytics', 'lari.usage.read'],
    ['security-audit', 'lari.audit.read'],
    ['tenants', 'lari.tenants.manage'],
    ['settings', 'lari.status.view'],
  ])('%s opens with %s and not with an unrelated permission', (tab, permission) => {
    expect(canOpenAdminTab(tab, ['Viewer'], [permission])).toBe(true);
    expect(canOpenAdminTab(tab, ['Viewer'], ['lari.runs.execute'])).toBe(false);
  });

  test('a person with only the audit permission lands on the audit screen', () => {
    expect(firstOpenableAdminTab([], ['lari.audit.read'])).toBe('security-audit');
    expect(canAccessAdmin([], ['lari.audit.read'])).toBe(true);
  });

  test('a person with no console permission cannot open it', () => {
    expect(firstOpenableAdminTab(['Viewer'], ['lari.runs.execute'])).toBeNull();
    expect(canAccessAdmin(['Viewer'], ['lari.runs.execute'])).toBe(false);
  });
});

describe('permission_required answers', () => {
  const answer = (status: number, body: unknown) => ({ status, ok: status < 400, clone: () => ({ json: async () => body }) }) as unknown as Response;

  test('reloads the access once when a request is refused with permission_required', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => answer(403, { code: 'permission_required', permission: 'lari.audit.read' })));
    const onPermissionRequired = vi.fn();
    await createApiFetch('token', undefined, onPermissionRequired)('/api/admin/audit');
    expect(onPermissionRequired).toHaveBeenCalledTimes(1);
    vi.unstubAllGlobals();
  });

  test('does not reload on a 403 without that code', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => answer(403, { code: 'grant_not_allowed' })));
    const onPermissionRequired = vi.fn();
    await createApiFetch('token', undefined, onPermissionRequired)('/api/admin/access-profiles');
    expect(onPermissionRequired).not.toHaveBeenCalled();
    vi.unstubAllGlobals();
  });
});

describe('catalogue helpers', () => {
  const index = indexCatalogue(catalogue);

  test('labels come from the catalogue, with a readable fallback for an unknown id', () => {
    expect(catalogueLabel(index, 'lari.audit.read')).toBe('Read the audit log');
    expect(catalogueLabel(index, 'lari.something.new')).not.toBe('');
  });

  test('diffs two permission sets', () => {
    expect(diffPermissions(['a', 'b'], ['b', 'c'])).toEqual({ added: ['c'], removed: ['a'] });
  });

  test('a profile is stronger than the caller when it grants a permission they cannot grant', () => {
    expect(isStrongerThanCaller(index, administrator.permissions)).toBe(true);
    expect(isStrongerThanCaller(index, auditor.permissions)).toBe(false);
  });

  test('puts built-in profiles first, in the order the server gave, then custom ones by name', () => {
    expect(sortProfiles([auditor, viewer, administrator]).map((profile) => profile.id)).toEqual(['viewer', 'administrator', 'apf_auditor']);
  });
});
