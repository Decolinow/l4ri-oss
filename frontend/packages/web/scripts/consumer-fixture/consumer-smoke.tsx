import React from 'react';
import {
  LariApplication,
  adminFrontendModule,
  coreFrontendModule,
  coreFrontendModules,
} from '@lari/web/app';
import {
  AuthProvider,
  useAuth,
  type AuthContextValue,
  type AuthProviderProps,
} from '@lari/web/auth';
import {
  FrontendModuleRegistry,
  getApiBaseUrl,
  humanize,
  statusTone,
  useFormatters,
  useLariLocale,
  useNavigationTrail,
  type FrontendContext,
  type LariNavigationTrailItem,
  type LariFrontendModule,
} from '@lari/web/sdk';
import {
  LariAlert,
  LariBadgeCount,
  LariPageContainer,
  LariPageHeader,
  LariStatusTag,
  type LariPageHeaderProps,
} from '@lari/web/ui';

const extensionScreen: React.ComponentType = () => React.createElement('div', null, 'Extension screen');
const extensionModule: LariFrontendModule = {
  id: 'extension-probe',
  version: '1.0.0',
  label: 'Extension probe',
  navigationGroups: [{ id: 'extension', label: 'Extension', order: 100 }],
  routes: [{ id: 'extension-probe-home', path: '/extension/probe', screen: extensionScreen }],
  navigation: [{
    id: 'extension-probe-home-nav',
    label: 'Probe',
    group: 'extension',
    routeId: 'extension-probe-home',
  }],
};

const modules: readonly LariFrontendModule[] = [...coreFrontendModules, extensionModule];
const context: FrontendContext = {
  tenantId: 'consumer-tenant',
  roles: [],
  permissions: [],
  enabledBackendModules: [],
};
const registry = new FrontendModuleRegistry(modules);
const apiBaseUrl: string = getApiBaseUrl();
const authProvider: React.ComponentType<AuthProviderProps> = AuthProvider;
const useAuthHook: () => AuthContextValue = useAuth;
const useTrail: () => readonly LariNavigationTrailItem[] = useNavigationTrail;
// The previous header shape (required eyebrow) and the new optional slots must both type-check.
const legacyHeader: LariPageHeaderProps = { eyebrow: 'Extension', title: 'Probe' };
const modernHeader: LariPageHeaderProps = {
  title: 'Probe',
  breadcrumb: [{ label: 'Extension', path: '/extension' }, { label: 'Probe' }],
  primaryAction: null,
  tabs: null,
  back: { label: 'Back', onClick: () => undefined },
};

if (typeof LariApplication !== 'function'
  || typeof authProvider !== 'function'
  || typeof useAuthHook !== 'function'
  || typeof LariAlert !== 'function'
  || typeof LariStatusTag !== 'function'
  || typeof LariBadgeCount !== 'function'
  || typeof useLariLocale !== 'function'
  || typeof useFormatters !== 'function'
  || typeof useTrail !== 'function'
  || typeof LariPageHeader !== 'function'
  || typeof LariPageContainer !== 'function'
  || legacyHeader.title !== modernHeader.title
  || humanize('NotDiscovered') !== 'Not discovered'
  || statusTone('failed') !== 'error'
  || typeof apiBaseUrl !== 'string'
  || !modules.includes(coreFrontendModule)
  || !modules.includes(adminFrontendModule)
  || registry.resolveRoute('/extension/probe', context)?.route.moduleId !== 'extension-probe') {
  throw new Error('The public app, sdk, and ui entrypoints did not compose the extension module.');
}
