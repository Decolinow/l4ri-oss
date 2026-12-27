import { expect, test } from 'vitest';
import { createCoreFrontendModuleRegistry } from '../../../../dist/app/frontend/coreFrontendModules.js';
import type { FrontendContext } from '../../../../dist/app/frontend/frontendContracts.js';

const administrator: FrontendContext = {
  tenantId: 'tenant-a',
  roles: ['Administrator'],
  permissions: ['lari.system.configure'],
  enabledBackendModules: [],
};
const regularUser: FrontendContext = { ...administrator, roles: ['Viewer'], permissions: [] };

const registry = createCoreFrontendModuleRegistry();
const find = (context: FrontendContext, label: string) => {
  for (const group of registry.getNavigation(context)) {
    const item = group.items.find((candidate) => candidate.label === label);
    if (item) return { group, item };
  }
  return null;
};

test('has no top-level Graph entry even while a GraphStorage module is enabled (it is a tab of RAG)', () => {
  expect(find(administrator, 'Graph')).toBeNull();
  const enabled: FrontendContext = { ...administrator, featureFlags: { 'admin.category.GraphStorage': true } };
  expect(find(enabled, 'Graph')).toBeNull();
  expect(registry.resolveRoute('/admin/graph', enabled)?.route.id).not.toBe('admin-graph');
});

test('offers Approvals to every signed-in user, beside Run history', () => {
  const found = find(regularUser, 'Approvals');
  expect(found?.group.id).toBe('knowledge-ai');
  expect(registry.resolveRoute('/approvals', regularUser)?.route.id).toBe('approvals');
  const labels = found!.group.items.map((item) => item.label);
  expect(labels.indexOf('Approvals')).toBe(labels.indexOf('Run history') + 1);
});
