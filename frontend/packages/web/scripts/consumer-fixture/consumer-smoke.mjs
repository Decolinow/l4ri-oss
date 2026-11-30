import assert from 'node:assert/strict';
import { FrontendModuleRegistry, humanize, statusTone, useFormatters, useLariLocale, useNavigationTrail } from '@lari/web/sdk';
import { LariPageContainer, LariPageHeader } from '@lari/web/ui';
import { AuthProvider, useAuth } from '@lari/web/auth';

const extensionModule = {
  id: 'extension-runtime-probe',
  version: '1.0.0',
  label: 'Extension runtime probe',
  navigationGroups: [{ id: 'extension-runtime', label: 'Extension', order: 100 }],
  routes: [{ id: 'extension-runtime-home', path: '/extension/runtime', screen: () => null }],
  navigation: [{
    id: 'extension-runtime-home-nav',
    label: 'Runtime probe',
    group: 'extension-runtime',
    routeId: 'extension-runtime-home',
  }],
};

const registry = new FrontendModuleRegistry([extensionModule]);
const context = {
  tenantId: 'consumer-tenant',
  roles: [],
  permissions: [],
  enabledBackendModules: [],
};

assert.equal(registry.resolveRoute('/extension/runtime', context)?.route.moduleId, extensionModule.id);
assert.equal(registry.getNavigation(context)[0]?.items[0]?.id, 'extension-runtime-home-nav');
assert.deepEqual(registry.getNavigationTrail('/extension/runtime', context), [
  { label: 'Extension' },
  { label: 'Runtime probe' },
]);
assert.equal(typeof useNavigationTrail, 'function');
assert.equal(typeof LariPageHeader, 'function');
assert.equal(typeof LariPageContainer, 'function');
assert.equal(typeof AuthProvider, 'function');
assert.equal(typeof useAuth, 'function');
assert.equal(typeof useLariLocale, 'function');
assert.equal(typeof useFormatters, 'function');
assert.equal(humanize('NotDiscovered'), 'Not discovered');
assert.equal(statusTone('failed'), 'error');
