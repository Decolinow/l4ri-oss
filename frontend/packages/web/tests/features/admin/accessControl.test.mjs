import assert from 'node:assert/strict';
import { describe, it } from 'node:test';
import {
  canAccessAdmin,
  getAdminPermissionIds,
  hasPermission,
  PERMISSIONS,
  replaceAdminPermissionGroupSelection,
  SYSTEM_PERMISSIONS,
} from '../../../dist/features/admin/accessControl.js';

describe('admin access control', () => {
  it('matches permissions case-insensitively and ignores surrounding whitespace', () => {
    assert.equal(hasPermission([' LARI.SYSTEM.CONFIGURE '], 'lari.system.configure'), true);
    assert.equal(hasPermission(['lari.agents.manage'], 'lari.system.configure'), false);
  });

  it('opens the console to anyone who can open at least one of its screens', () => {
    // The Administrator role holds every tenant-level permission; any other profile needs the permission of a screen.
    assert.equal(canAccessAdmin(['administrator'], []), true);
    assert.equal(canAccessAdmin(['Developer'], ['lari.system.configure']), true);
    assert.equal(canAccessAdmin([], ['lari.audit.read']), true);
    assert.equal(canAccessAdmin(['Viewer'], ['lari.runs.execute']), false);
    assert.equal(canAccessAdmin([], []), false);
  });

  it('keeps the core permission list generic and adds installed module options at runtime', () => {
    assert.deepEqual(PERMISSIONS, SYSTEM_PERMISSIONS);
    assert.deepEqual(getAdminPermissionIds([
      { id: 'sample-module', label: 'Sample module', permissions: ['sample.module.read'] },
    ], ['sample.module.read', 'unknown.saved.permission']), [
      ...SYSTEM_PERMISSIONS,
      'sample.module.read',
      'unknown.saved.permission',
    ]);
  });

  it('replaces only the edited permission group and preserves other and legacy values', () => {
    assert.deepEqual(replaceAdminPermissionGroupSelection(
      ['lari.system.configure', ' LARI.REPORTS.READ ', 'lari.billing.read', 'unknown.saved.permission'],
      ['lari.reports.read', 'lari.reports.write'],
      ['lari.reports.write']
    ), [
      'lari.system.configure',
      'lari.billing.read',
      'unknown.saved.permission',
      'lari.reports.write',
    ]);
  });
});
