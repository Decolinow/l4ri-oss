import { expect, test } from 'vitest';
import { createCoreFrontendModuleRegistry } from '../../../../dist/app/frontend/coreFrontendModules.js';
import { ADMIN_ROUTE_TO_TAB, resolveShellPath } from '../../../../dist/app/frontend/adminFrontendRouteManifest.js';
import type { FrontendContext } from '../../../../dist/app/frontend/frontendContracts.js';

const administrator: FrontendContext = {
  tenantId: 'tenant-a',
  roles: ['Administrator'],
  permissions: ['lari.system.configure'],
  enabledBackendModules: [],
};
const platformAdministrator: FrontendContext = {
  ...administrator,
  permissions: ['lari.system.configure', 'lari.tenants.manage'],
};
const regularUser: FrontendContext = { ...administrator, roles: ['Viewer'], permissions: [] };

const registry = createCoreFrontendModuleRegistry();
const navigation = (context: FrontendContext) => registry.getNavigation(context);
const find = (context: FrontendContext, label: string) => {
  for (const group of navigation(context)) {
    const item = group.items.find((candidate) => candidate.label === label);
    if (item) return { group, item };
  }
  return null;
};

test('registers every route and menu entry without errors', () => {
  expect(registry.errors).toEqual([]);
  const routeIds = new Set(registry.getRoutes(platformAdministrator).map((route) => route.id));
  for (const routeId of Object.keys(ADMIN_ROUTE_TO_TAB)) expect(routeIds.has(routeId)).toBe(true);
  for (const group of navigation(platformAdministrator)) {
    for (const item of group.items) expect(routeIds.has(item.routeId)).toBe(true);
  }
});

test('puts Agent Runs in Knowledge & AI for administrators and for ordinary users', () => {
  for (const context of [administrator, regularUser]) {
    const found = find(context, 'Agent Runs');
    expect(found?.group.id).toBe('knowledge-ai');
    expect(found?.group.label).toBe('Knowledge & AI');
    expect(found?.item.routeId).toBe('run-history');
  }
  expect(find(administrator, 'Runs')).toBeNull();
  expect(navigation(regularUser).map((group) => group.label)).toEqual(['Knowledge & AI']);
  expect(registry.getNavigationTrail('/runs', administrator)).toEqual([
    { label: 'Knowledge & AI' },
    { label: 'Agent Runs' },
  ]);
});

test('lists Tenants under Platform setup only for profiles that may manage tenants', () => {
  expect(find(administrator, 'Tenants')).toBeNull();
  // The route itself resolves (the admin page sends the user to System with a notice); only the menu entry is hidden.
  expect(registry.resolveRoute('/admin/tenants', administrator)?.route.id).toBe('admin-tenants');

  const found = find(platformAdministrator, 'Tenants');
  expect(found?.group.id).toBe('administration');
  expect(found?.item.section).toBe('system');
  expect(found?.group.sections.find((section) => section.id === 'system')?.label).toBe('Platform setup');
  expect(registry.resolveRoute('/admin/tenants', platformAdministrator)?.route.id).toBe('admin-tenants');
  expect(registry.getNavigationTrail('/admin/tenants', platformAdministrator)).toEqual([
    { label: 'Administration' },
    { label: 'Platform setup' },
    { label: 'Tenants' },
  ]);
});

test('lists one Pricing entry under Platform setup and keeps the old Model pricing address working', () => {
  const found = find(administrator, 'Pricing');
  expect(found?.group.id).toBe('administration');
  expect(found?.item.section).toBe('system');
  expect(found?.group.sections.find((section) => section.id === 'system')?.label).toBe('Platform setup');
  expect(found?.item.routeId).toBe('admin-pricing');
  expect(find(administrator, 'Model pricing')).toBeNull();
  expect(find(administrator, 'Embedding pricing')).toBeNull();
  expect(registry.resolveRoute('/admin/pricing', administrator)?.route.id).toBe('admin-pricing');
  expect(registry.getNavigationTrail('/admin/pricing', administrator)).toEqual([
    { label: 'Administration' },
    { label: 'Platform setup' },
    { label: 'Pricing' },
  ]);
  expect(resolveShellPath('/admin/model-pricing', '')).toBe('/admin/pricing');
  expect(resolveShellPath('/admin', '?tab=model-pricing')).toBe('/admin/pricing');
  expect(resolveShellPath('/admin/pricing', '?view=overrides')).toBe('/admin/pricing');
});

test('orders Platform setup as System, Tenants, Secrets, Pricing, Placeholders', () => {
  const administration = navigation(platformAdministrator).find((group) => group.id === 'administration');
  const setup = administration?.items.filter((item) => item.section === 'system').map((item) => item.label);
  expect(setup).toEqual(['System', 'Tenants', 'Secrets', 'Pricing', 'Placeholders']);
});

test('lists Knowledge & AI as one flat group without a submenu', () => {
  const everything: FrontendContext = {
    ...administrator,
    featureFlags: { 'admin.category.VectorStorage': true, 'admin.category.Prompts': true, 'admin.category.GraphStorage': true },
  };
  const knowledge = navigation(everything).find((group) => group.id === 'knowledge-ai');
  expect(knowledge?.sections).toEqual([]);
  expect(knowledge?.items.every((item) => !item.section)).toBe(true);
  expect(knowledge?.items.map((item) => item.label)).toEqual(
    ['Agents', 'Agent Runs', 'Approvals', 'RAG', 'Memory', 'Skills', 'Prompt catalog'],
  );
});

test('keeps the order of the Knowledge & AI group stable', () => {
  const knowledge = navigation(administrator).find((group) => group.id === 'knowledge-ai');
  expect(knowledge?.items.map((item) => item.label)).toEqual(
    ['Agents', 'Agent Runs', 'Approvals', 'Memory', 'Skills'],
  );
});

test('offers the Prompt catalog only while the Prompts module category is enabled', () => {
  expect(find(administrator, 'Prompt catalog')).toBeNull();
  const enabled: FrontendContext = { ...administrator, featureFlags: { 'admin.category.Prompts': true } };
  const found = find(enabled, 'Prompt catalog');
  expect(found?.group.id).toBe('knowledge-ai');
  expect(registry.resolveRoute('/admin/prompts', administrator)?.route.id).toBe('admin-prompts');
});

test('has no Graph menu entry or route: its screen is the Graph tab of RAG', () => {
  const everything: FrontendContext = {
    ...administrator,
    featureFlags: { 'admin.category.VectorStorage': true, 'admin.category.Prompts': true, 'admin.category.GraphStorage': true },
  };
  expect(find(everything, 'Graph')).toBeNull();
  expect(registry.getRoutes(everything).some((route) => route.id === 'admin-graph')).toBe(false);
  expect(Object.keys(ADMIN_ROUTE_TO_TAB)).not.toContain('admin-graph');
  expect(find(everything, 'RAG')?.group.id).toBe('knowledge-ai');
});

test('gives every menu entry its own icon', () => {
  const everything: FrontendContext = {
    ...platformAdministrator,
    featureFlags: { 'admin.category.VectorStorage': true, 'admin.category.Storage': true, 'admin.category.Prompts': true, 'admin.category.GraphStorage': true },
  };
  const entries = navigation(everything).flatMap((group) => group.items);
  expect(entries.length).toBeGreaterThan(15);
  const byIcon = new Map<string, string[]>();
  for (const entry of entries) {
    expect(entry.icon, `${entry.label} has no icon`).toBeTruthy();
    byIcon.set(entry.icon!, [...(byIcon.get(entry.icon!) ?? []), entry.label]);
  }
  const shared = [...byIcon.entries()].filter(([, labels]) => labels.length > 1);
  expect(shared).toEqual([]);
});

test('lists Runs under Governance only for an administrator that holds lari.runs.read_all', () => {
  const withPermission: FrontendContext = {
    ...administrator,
    permissions: ['lari.system.configure', 'lari.runs.read_all'],
  };
  // The Administrator role alone is not enough: the API refuses the caller without the permission itself.
  expect(find(administrator, 'Runs')).toBeNull();
  expect(registry.resolveRoute('/admin/runs', administrator)).toBeNull();
  expect(find(regularUser, 'Runs')).toBeNull();

  const found = find(withPermission, 'Runs');
  expect(found?.group.id).toBe('administration');
  expect(found?.item.section).toBe('governance');
  expect(found?.item.routeId).toBe('admin-runs');
  expect(registry.resolveRoute('/admin/runs', withPermission)?.route.id).toBe('admin-runs');
  expect(registry.getNavigationTrail('/admin/runs', withPermission)).toEqual([
    { label: 'Administration' },
    { label: 'Governance' },
    { label: 'Runs' },
  ]);
  // One entry, not two: the all-users history includes the administrator's own runs, so Agent Runs is not offered twice.
  expect(find(withPermission, 'Agent Runs')).toBeNull();
  // An ordinary member, and an administrator without the permission, keep it.
  expect(find(administrator, 'Agent Runs')?.item.routeId).toBe('run-history');
  expect(find(regularUser, 'Agent Runs')?.item.routeId).toBe('run-history');
  // The permission alone, without the Administrator role, does not hide it (the Governance entry is not offered then).
  const memberWithPermission: FrontendContext = { ...regularUser, permissions: ['lari.runs.read_all'] };
  expect(find(memberWithPermission, 'Agent Runs')?.item.routeId).toBe('run-history');
});

test('lists Storage under Platform setup while the Storage module category is enabled', () => {
  const enabled: FrontendContext = { ...administrator, featureFlags: { 'admin.category.Storage': true } };
  const found = find(enabled, 'Storage');
  expect(found?.group.id).toBe('administration');
  expect(found?.item.section).toBe('system');
  expect(find(administrator, 'Storage')).toBeNull();
  expect(registry.getNavigationTrail('/admin/storage', enabled)).toEqual([
    { label: 'Administration' },
    { label: 'Platform setup' },
    { label: 'Storage' },
  ]);
});

test('keeps the hierarchy glyph for the agent tree: Tenants has its own', () => {
  const tenants = find(platformAdministrator, 'Tenants');
  expect(tenants?.item.icon).toBe('bank');
  const everyIcon = navigation(platformAdministrator).flatMap((group) => group.items).map((item) => item.icon);
  expect(everyIcon).not.toContain('building');
});
