import assert from 'node:assert/strict';
import { describe, it } from 'node:test';
import {
  contextHasPermission,
  hasModulePermission,
  isAdministrator,
} from '../../../dist/app/frontend/frontendAccess.js';

describe('frontend access policy', () => {
  it('matches an explicitly granted permission case-insensitively', () => {
    assert.equal(hasModulePermission([], [' LARI.AUDIT.WRITE '], 'lari.audit.write'), true);
    assert.equal(hasModulePermission([], ['lari.audit.read'], 'lari.audit.write'), false);
  });

  it('grants an administrator every module permission, as the backend policy does', () => {
    assert.equal(isAdministrator([' Administrator ']), true);
    assert.equal(hasModulePermission(['Administrator'], [], 'lari.audit.privileged'), true);
    assert.equal(hasModulePermission(['Operator'], [], 'lari.audit.privileged'), false);
  });

  it('reads roles and permissions off a frontend context', () => {
    assert.equal(contextHasPermission({ roles: ['administrator'], permissions: [] }, 'lari.audit.write'), true);
    assert.equal(contextHasPermission({ roles: ['Viewer'], permissions: ['lari.audit.read'] }, 'lari.audit.write'), false);
  });

  it('tolerates a context whose roles or permissions were never populated', () => {
    assert.equal(hasModulePermission(undefined, undefined, 'lari.audit.read'), false);
  });
});
