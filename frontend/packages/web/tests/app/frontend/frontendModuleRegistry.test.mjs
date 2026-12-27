import assert from 'node:assert/strict';
import { describe, it } from 'node:test';
import { FrontendModuleRegistry } from '../../../dist/app/frontend/frontendModuleRegistry.js';

function moduleDefinition(overrides = {}) {
  const screen = () => null;
  return {
    id: 'insights-hub',
    version: '1.0.0',
    label: 'Insights Hub',
    navigationGroups: [{ id: 'insights', label: 'Insights', order: 20 }],
    routes: [
      { id: 'insights-overview', path: '/insights', screen },
      { id: 'insights-run', path: '/insights/runs/:runId', screen },
    ],
    navigation: [{
      id: 'insights-overview-nav',
      label: 'Overview',
      group: 'insights',
      routeId: 'insights-overview',
      order: 10,
    }],
    ...overrides,
  };
}

function context(overrides = {}) {
  return {
    tenantId: 'tenant-a',
    roles: [],
    permissions: [],
    enabledBackendModules: [],
    ...overrides,
  };
}

function permissionModule(id, adminPermissionGroups) {
  const screen = () => null;
  return {
    id,
    version: '1.0.0',
    label: id,
    navigationGroups: [{ id: `${id}-navigation`, label: id }],
    routes: [{ id: `${id}-route`, path: `/${id}`, screen }],
    navigation: [{ id: `${id}-nav`, label: id, group: `${id}-navigation`, routeId: `${id}-route` }],
    adminPermissionGroups,
  };
}

describe('FrontendModuleRegistry', () => {
  it('registers a module and exposes grouped navigation and deep-link routes', () => {
    const registry = new FrontendModuleRegistry([moduleDefinition()]);
    const groups = registry.getNavigation(context());
    const route = registry.resolveRoute('/insights/runs/run%2F1', context());

    assert.equal(registry.errors.length, 0);
    assert.deepEqual(groups.map(({ id, label, order, items }) => ({
      id,
      label,
      order,
      items: items.map(({ id: itemId, moduleId }) => ({ id: itemId, moduleId })),
    })), [{
      id: 'insights',
      label: 'Insights',
      order: 20,
      items: [{ id: 'insights-overview-nav', moduleId: 'insights-hub' }],
    }]);
    assert.equal(route?.route.id, 'insights-run');
    assert.equal(route?.route.moduleId, 'insights-hub');
    assert.deepEqual(route?.params, { runId: 'run/1' });
  });

  it('passes the optional route layout through and leaves it undefined by default', () => {
    const registry = new FrontendModuleRegistry([moduleDefinition({
      routes: [
        { id: 'insights-overview', path: '/insights', screen: () => null },
        { id: 'insights-run', path: '/insights/runs/:runId', screen: () => null, layout: 'workspace' },
      ],
    })]);

    assert.equal(registry.errors.length, 0);
    assert.equal(registry.resolveRoute('/insights', context())?.route.layout, undefined);
    assert.equal(registry.resolveRoute('/insights/runs/1', context())?.route.layout, 'workspace');
  });

  it('applies module, navigation, route and permission gates case-insensitively', () => {
    const registry = new FrontendModuleRegistry([moduleDefinition({
      requiredPermissions: ['insights.read'],
      requiredBackendModule: 'insights-hub',
      navigation: [{
        id: 'insights-overview-nav',
        label: 'Overview',
        group: 'insights',
        routeId: 'insights-overview',
        requiredPermissions: ['insights.read'],
      }],
      routes: [{
        id: 'insights-overview',
        path: '/insights',
        screen: () => null,
        requiredPermissions: ['insights.read'],
      }],
    })]);

    assert.equal(registry.getNavigation(context({ permissions: ['insights.read'] })).length, 0);
    assert.equal(registry.getNavigation(context({
      permissions: ['INSIGHTS.READ'],
      enabledBackendModules: ['Insights-Hub'],
    })).length, 1);
    assert.notEqual(registry.resolveRoute('/insights', context({
      permissions: ['insights.read'],
      enabledBackendModules: ['insights-hub'],
    })), null);
  });

  it('treats the Administrator role as satisfying frontend permission gates', () => {
    const registry = new FrontendModuleRegistry([moduleDefinition({ requiredPermissions: ['lari.insights.read'] })]);

    assert.equal(registry.getNavigation(context({ roles: ['administrator'] })).length, 1);
    assert.notEqual(registry.resolveRoute('/insights', context({ roles: ['Administrator'] })), null);
  });

  it('isolates invalid modules and keeps valid modules available', () => {
    const registry = new FrontendModuleRegistry([
      moduleDefinition({
        id: 'broken',
        navigation: [{ id: 'broken-nav', label: 'Broken', group: 'insights', routeId: 'missing-route' }],
      }),
      moduleDefinition({ id: 'valid', label: 'Valid' }),
    ]);

    assert.deepEqual(registry.registeredModules.map((module) => module.id), ['valid']);
    assert.equal(registry.errors.length, 1);
    assert.equal(registry.errors[0].moduleId, 'broken');
    assert.match(registry.errors[0].message, /unknown route/);
  });

  it('rejects duplicate modules and routes deterministically', () => {
    const registry = new FrontendModuleRegistry([moduleDefinition()]);

    assert.equal(registry.register(moduleDefinition()), false);
    assert.equal(registry.register(moduleDefinition({ id: 'other', label: 'Other' })), false);
    const messages = registry.errors.map((error) => error.message);
    assert.ok(messages.includes("Module 'insights-hub' is already registered."));
    assert.ok(messages.includes("Route 'insights-overview' is already registered by another module."));
    assert.ok(messages.includes("Route path '/insights' is already registered by another module."));
  });

  it('sorts navigation items by order and then label', () => {
    const registry = new FrontendModuleRegistry([moduleDefinition({
      navigation: [
        { id: 'z', label: 'Zulu', group: 'insights', routeId: 'insights-overview', order: 20 },
        { id: 'a', label: 'Alpha', group: 'insights', routeId: 'insights-overview', order: 10 },
        { id: 'b', label: 'Beta', group: 'insights', routeId: 'insights-overview', order: 10 },
      ],
    })]);

    assert.deepEqual(registry.getNavigation(context())[0].items.map((item) => item.label), ['Alpha', 'Beta', 'Zulu']);
  });

  it('allows independent modules to contribute compatible groups and sections', () => {
    const sharedGroup = { id: 'partner-tools', label: 'Partner tools', order: 35 };
    const registry = new FrontendModuleRegistry([
      moduleDefinition({
        id: 'partner-reports',
        label: 'Partner Reports',
        navigationGroups: [{ ...sharedGroup, sections: [{ id: 'accounts', label: 'Accounts', order: 10 }] }],
        routes: [{ id: 'partner-reports-home', path: '/partner/reports', screen: () => null }],
        navigation: [{ id: 'partner-reports-nav', label: 'Reports', group: sharedGroup.id, section: 'accounts', routeId: 'partner-reports-home', order: 10 }],
      }),
      moduleDefinition({
        id: 'partner-analytics',
        label: 'Partner analytics',
        navigationGroups: [{ ...sharedGroup, sections: [{ id: 'reports', label: 'Reports', order: 20 }] }],
        routes: [{ id: 'partner-analytics-home', path: '/partner/analytics', screen: () => null }],
        navigation: [{ id: 'partner-analytics-nav', label: 'Analytics', group: sharedGroup.id, section: 'reports', routeId: 'partner-analytics-home', order: 20 }],
      }),
    ]);
    const [group] = registry.getNavigation(context());

    assert.equal(registry.errors.length, 0);
    assert.deepEqual(group.sections.map(({ id, label }) => ({ id, label })), [
      { id: 'accounts', label: 'Accounts' },
      { id: 'reports', label: 'Reports' },
    ]);
    assert.deepEqual(group.items.map(({ id, moduleId }) => ({ id, moduleId })), [
      { id: 'partner-reports-nav', moduleId: 'partner-reports' },
      { id: 'partner-analytics-nav', moduleId: 'partner-analytics' },
    ]);
  });

  it('rejects incompatible labels when modules contribute the same group', () => {
    const registry = new FrontendModuleRegistry([moduleDefinition({
      id: 'partner-reports',
      navigationGroups: [{ id: 'partner-tools', label: 'Partner tools', order: 35 }],
      routes: [{ id: 'partner-reports-home', path: '/partner/reports', screen: () => null }],
      navigation: [{ id: 'partner-reports-nav', label: 'Reports', group: 'partner-tools', routeId: 'partner-reports-home' }],
    })]);
    const registered = registry.register(moduleDefinition({
      id: 'partner-analytics',
      navigationGroups: [{ id: 'partner-tools', label: 'Partner modules', order: 35 }],
      routes: [{ id: 'partner-analytics-home', path: '/partner/analytics', screen: () => null }],
      navigation: [{ id: 'partner-analytics-nav', label: 'Analytics', group: 'partner-tools', routeId: 'partner-analytics-home' }],
    }));

    assert.equal(registered, false);
    assert.equal(registry.errors.length, 1);
    assert.equal(registry.errors[0].message, "Navigation group 'partner-tools' conflicts with module 'partner-reports'.");
  });

  it('exposes installed module permission groups even when the tenant disables the module', () => {
    const registry = new FrontendModuleRegistry([moduleDefinition({
      requiredBackendModule: 'insights-hub',
      adminPermissionGroups: [{
        id: 'insights', label: 'Insights Hub', order: 20, permissions: ['sample.insights.read'],
      }],
    })]);

    assert.equal(registry.getActiveModules(context()).length, 0);
    assert.deepEqual(registry.getAdminPermissionGroups(), [{
      id: 'insights',
      label: 'Insights Hub',
      order: 20,
      permissions: ['sample.insights.read'],
      moduleId: 'insights-hub',
    }]);
  });

  it('rejects duplicate admin group IDs and permission IDs across installed modules', () => {
    const registry = new FrontendModuleRegistry([
      permissionModule('module-a', [{
        id: 'module-a-permissions', label: 'Module A', permissions: ['sample.a.read'],
      }]),
    ]);

    assert.equal(registry.register(permissionModule('module-b', [{
      id: 'module-a-permissions', label: 'Module B', permissions: ['sample.b.read'],
    }])), false);
    assert.equal(registry.register(permissionModule('module-c', [{
      id: 'module-c-permissions', label: 'Module C', permissions: ['sample.a.read'],
    }])), false);
    assert.ok(registry.errors.some(({ message }) => message.includes("Admin permission group 'module-a-permissions' conflicts with module 'module-a'.")));
    assert.ok(registry.errors.some(({ message }) => message.includes("Permission 'sample.a.read' is already contributed by module 'module-a'.")));
  });

  it('rejects core permissions and malformed contributed permission groups', () => {
    const registry = new FrontendModuleRegistry();
    assert.equal(registry.register(permissionModule('invalid-module', [
      { id: 'system', label: 'System', permissions: ['lari.system.configure'] },
      { id: 'empty', label: 'Empty', permissions: [''] },
      null,
      { id: 'BAD-group', label: ' Bad label ', permissions: ['sample.bad.read'] },
    ])), false);
    assert.ok(registry.errors.some(({ message }) => message.includes('cannot be contributed by module')));
    assert.ok(registry.errors.some(({ message }) => message.includes('empty or untrimmed permission')));
    assert.ok(registry.errors.some(({ message }) => message.includes('must be an object')));
    assert.ok(registry.errors.some(({ message }) => message.includes('lowercase, trimmed id')));
    assert.ok(registry.errors.some(({ message }) => message.includes('trimmed label')));
  });

  describe('navigation trail', () => {
    function trailModule() {
      const screen = () => null;
      return {
        id: 'ops',
        version: '1.0.0',
        label: 'Operations',
        navigationGroups: [{
          id: 'ops',
          label: 'Operations',
          order: 10,
          sections: [{ id: 'governance', label: 'Governance' }],
        }],
        routes: [
          { id: 'ops-home', path: '/ops', screen },
          { id: 'ops-audit', path: '/ops/audit', screen },
          { id: 'ops-audit-entry', path: '/ops/audit/:entryId', screen, navigationRouteId: 'ops-audit' },
          { id: 'ops-orphan', path: '/ops/orphan', screen },
          { id: 'ops-policies', path: '/ops/policies', screen },
        ],
        navigation: [
          { id: 'ops-home-nav', label: 'Overview', group: 'ops', routeId: 'ops-home' },
          { id: 'ops-audit-nav', label: 'Audit', group: 'ops', section: 'governance', routeId: 'ops-audit' },
          // A section is a step of the trail only while the menu shows it, which takes a second entry.
          { id: 'ops-policies-nav', label: 'Policies', group: 'ops', section: 'governance', routeId: 'ops-policies' },
        ],
      };
    }

    it('finds a route that exists but is hidden by a permission, and not one that is simply absent', () => {
      const screen = () => null;
      const registry = new FrontendModuleRegistry([{
        id: 'finance',
        version: '1.0.0',
        label: 'Finance',
        navigationGroups: [{ id: 'finance', label: 'Finance' }],
        routes: [{ id: 'finance-budgets', path: '/finance/budgets', screen, title: 'Budgets', requiredPermissions: ['budgets.read'] }],
        navigation: [],
      }]);

      assert.ok(!registry.resolveRoute('/finance/budgets', context()));
      assert.deepEqual(registry.findRestrictedRoute('/finance/budgets', context()), {
        moduleId: 'finance', label: 'Budgets', missingPermissions: ['budgets.read'], needsAdministrator: false,
      });
      assert.equal(registry.findRestrictedRoute('/finance/budgets', context({ permissions: ['budgets.read'] })), undefined);
      assert.equal(registry.findRestrictedRoute('/finance/nothing', context()), undefined);
    });

    it('keeps the menu on the fallback entry when the parent entry is hidden for this person', () => {
      const screen = () => null;
      const module = {
        id: 'runs',
        version: '1.0.0',
        label: 'Runs',
        navigationGroups: [{ id: 'runs', label: 'Runs' }],
        routes: [
          { id: 'runs-mine', path: '/runs', screen },
          { id: 'runs-all', path: '/admin/runs', screen },
          { id: 'runs-detail', path: '/runs/:runId', screen, navigationRouteId: 'runs-mine', navigationFallbackRouteIds: ['runs-all'] },
        ],
        navigation: [
          { id: 'runs-mine-nav', label: 'Agent Runs', group: 'runs', routeId: 'runs-mine', visibleWhen: (ctx) => !ctx.roles.includes('administrator') },
          { id: 'runs-all-nav', label: 'Runs', group: 'runs', routeId: 'runs-all' },
        ],
      };
      const registry = new FrontendModuleRegistry([module]);

      assert.equal(registry.resolveNavigationRouteId('/runs/abc', context({ roles: [] })), 'runs-mine');
      assert.equal(registry.resolveNavigationRouteId('/runs/abc', context({ roles: ['administrator'] })), 'runs-all');
      assert.deepEqual(registry.getNavigationTrail('/runs/abc', context({ roles: ['administrator'] })), [
        { label: 'Runs' },
        { label: 'Runs', path: '/admin/runs' },
      ]);
      assert.deepEqual(registry.getNavigationTrail('/runs/abc', context({ roles: [] })), [
        { label: 'Runs' },
        { label: 'Agent Runs', path: '/runs' },
      ]);
    });

    it('returns group, section and item labels for a navigation route, the item being the current page', () => {
      const registry = new FrontendModuleRegistry([trailModule()]);
      assert.deepEqual(registry.getNavigationTrail('/ops/audit', context()), [
        { label: 'Operations' },
        { label: 'Governance' },
        { label: 'Audit' },
      ]);
    });

    it('omits the section when the item has none', () => {
      const registry = new FrontendModuleRegistry([trailModule()]);
      assert.deepEqual(registry.getNavigationTrail('/ops', context()), [
        { label: 'Operations' },
        { label: 'Overview' },
      ]);
    });

    it('resolves a detail route to its parent navigation item, which then links back to its path', () => {
      const registry = new FrontendModuleRegistry([trailModule()]);
      assert.deepEqual(registry.getNavigationTrail('/ops/audit/e-1', context()), [
        { label: 'Operations' },
        { label: 'Governance' },
        { label: 'Audit', path: '/ops/audit' },
      ]);
    });

    it('drops a section that repeats its group or its item label', () => {
      const module = trailModule();
      module.navigationGroups[0].sections = [{ id: 'governance', label: 'Audit' }];
      assert.deepEqual(new FrontendModuleRegistry([module]).getNavigationTrail('/ops/audit', context()), [
        { label: 'Operations' },
        { label: 'Audit' },
      ]);
      module.navigationGroups[0].sections = [{ id: 'governance', label: 'operations' }];
      assert.deepEqual(new FrontendModuleRegistry([module]).getNavigationTrail('/ops/audit', context()), [
        { label: 'Operations' },
        { label: 'Audit' },
      ]);
    });

    it('links the group and the section when they declare a landing path', () => {
      const module = trailModule();
      module.navigationGroups[0].path = '/ops';
      module.navigationGroups[0].sections = [{ id: 'governance', label: 'Governance', path: '/ops/governance' }];
      assert.deepEqual(new FrontendModuleRegistry([module]).getNavigationTrail('/ops/audit', context()), [
        { label: 'Operations', path: '/ops' },
        { label: 'Governance', path: '/ops/governance' },
        { label: 'Audit' },
      ]);
    });

    it('returns an empty trail for unknown paths and routes without a navigation item', () => {
      const registry = new FrontendModuleRegistry([trailModule()]);
      assert.deepEqual(registry.getNavigationTrail('/nowhere', context()), []);
      assert.deepEqual(registry.getNavigationTrail('/ops/orphan', context()), []);
    });

    it('exposes the navigation route id that selects the sidebar entry', () => {
      const registry = new FrontendModuleRegistry([trailModule()]);
      assert.equal(registry.resolveNavigationRouteId('/ops/audit/e-1', context()), 'ops-audit');
      assert.equal(registry.resolveNavigationRouteId('/ops/audit', context()), 'ops-audit');
      assert.equal(registry.resolveNavigationRouteId('/nowhere', context()), undefined);
    });

    it('rejects a navigationRouteId that names no route of the module', () => {
      const screen = () => null;
      const registry = new FrontendModuleRegistry();
      assert.equal(registry.register(moduleDefinition({
        routes: [
          { id: 'insights-overview', path: '/insights', screen },
          { id: 'insights-run', path: '/insights/runs/:runId', screen, navigationRouteId: 'missing' },
        ],
      })), false);
      assert.ok(registry.errors.some(({ message }) => message.includes("Route 'insights-run' references unknown navigation route 'missing'.")));
    });
  });
  describe('chat message actions', () => {
    const action = (id, extra = {}) => ({ id, render: () => null, ...extra });

    it('collects the actions of the active modules in order', () => {
      const registry = new FrontendModuleRegistry([
        moduleDefinition({ chatMessageActions: [action('b', { order: 2 }), action('a', { order: 1 })] }),
        moduleDefinition({ id: 'other', label: 'Other', navigationGroups: [], routes: [], navigation: [], requiredBackendModule: 'other', chatMessageActions: [action('c', { order: 0 })] }),
      ]);
      assert.deepEqual(registry.getChatMessageActions(context()).map(({ id }) => id), ['a', 'b']);
      assert.deepEqual(registry.getChatMessageActions(context({ enabledBackendModules: ['other'] })).map(({ id }) => id), ['c', 'a', 'b']);
    });

    it('rejects an action without an id or a render function, and a duplicated id across modules', () => {
      const registry = new FrontendModuleRegistry();
      assert.equal(registry.register(moduleDefinition({ chatMessageActions: [{ id: '', render: () => null }] })), false);
      assert.equal(registry.register(moduleDefinition({ chatMessageActions: [{ id: 'x' }] })), false);
      assert.equal(registry.register(moduleDefinition({ chatMessageActions: [action('x')] })), true);
      assert.equal(registry.register(moduleDefinition({ id: 'second', label: 'Second', routes: [], navigation: [], navigationGroups: [], chatMessageActions: [action('x')] })), false);
      assert.ok(registry.errors.some(({ message }) => message.includes("Chat message action 'x' is already registered.")));
    });
  });
});
