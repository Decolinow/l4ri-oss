import { expect, test } from 'vitest';
import { coreFrontendModules } from '../../../../dist/app/index.js';
import { resolveScreenTitle } from '../../../../dist/app/frontend/documentTitle.js';
import { FrontendModuleRegistry } from '../../../../dist/app/frontend/frontendModuleRegistry.js';
import type { FrontendContext } from '../../../../dist/app/frontend/frontendContracts.js';

// An administrator who holds every permission the gates ask for, with every optional category on.
const context: FrontendContext = {
  tenantId: 't',
  tenantMode: 'MultiTenant',
  roles: ['Administrator'],
  permissions: ['lari.system.configure', 'lari.runs.read_all', 'lari.tenants.manage'],
  enabledBackendModules: [],
  featureFlags: { 'admin.category.VectorStorage': true, 'admin.category.Storage': true, 'admin.category.Prompts': true, 'admin.category.GraphStorage': true },
};

test('every route the shell ships names its screen in the browser tab, so no tab reads just "Lari"', () => {
  const registry = new FrontendModuleRegistry(coreFrontendModules);
  const unnamed = registry.getRoutes(context)
    .filter((route) => route.path !== '/oauth/mcp/callback')
    .filter((route) => !resolveScreenTitle(registry, route.path.replace(/:[A-Za-z]+/g, 'sample'), context))
    .map((route) => route.path);
  expect(unnamed).toEqual([]);
});

test("everyone's runs are the Run history screen in the tab", () => {
  const registry = new FrontendModuleRegistry(coreFrontendModules);
  expect(resolveScreenTitle(registry, '/admin/runs', context)).toBe('Run history');
});
