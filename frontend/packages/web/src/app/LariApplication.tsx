import React, { useCallback, useEffect, useMemo, useState } from 'react';
import { AuthProvider, useAuth } from './AuthContext';
import LoginPage from '../pages/LoginPage/LoginPage';
import { Alert } from 'antd';
import './App.css';
import { holdsPermission, PERMISSIONS } from '../features/admin/adminPermissions';
import type {
  FrontendContext,
  FrontendModuleRegistrationError,
  LariFrontendModule,
} from './frontend/frontendContracts';
import { FrontendModuleRegistry } from './frontend/frontendModuleRegistry';
import { FrontendModuleBoundary } from './frontend/FrontendModuleBoundary';
import { FrontendHostProvider } from './frontend/frontendHostContext';
import { FrontendApplicationLayout } from './frontend/FrontendApplicationLayout';
import ErrorBoundary from './ErrorBoundary';
import { NotFoundScreen, type NotFoundScreenProps } from './NotFoundScreen';
import { LariThemeProvider, type LariDensityValue } from '../design-system/theme';
import { PreferenceEffects } from './preferences/PreferenceEffects';
import { ServerPreferencesSync } from './preferences/ServerPreferencesSync';
import { resolveDensity, useUserPreferences } from './preferences/userPreferences';
import { TenantLocale } from './TenantLocale';
import { LariLoader } from '../design-system/components/LariLoader';
import { useSplashDismissal } from './splash';
import { applyLegacyAdminRedirect, resolveShellPath } from './frontend/adminFrontendRouteManifest';

function readShellPath() {
  // A bookmark of a removed admin screen (the Graph menu entry) is rewritten to the screen that took its place before it resolves.
  applyLegacyAdminRedirect();
  return resolveShellPath(window.location.pathname, window.location.search);
}

function useFrontendNavigation() {
  const [path, setPath] = useState(readShellPath);
  useEffect(() => {
    const onPopState = () => setPath(readShellPath());
    window.addEventListener('popstate', onPopState);
    return () => window.removeEventListener('popstate', onPopState);
  }, []);

  const navigate = useCallback((nextPath: string, options?: { replace?: boolean }) => {
    if (options?.replace) window.history.replaceState(null, '', nextPath);
    else window.history.pushState(null, '', nextPath);
    setPath(readShellPath());
    window.dispatchEvent(new PopStateEvent('popstate'));
  }, []);

  return { path, navigate };
}

/** A landing path is a same-origin absolute path: it starts with one slash, never two (a protocol-relative address). */
function isLandingPath(value: string | undefined): value is string {
  return typeof value === 'string' && /^\/(?!\/)/.test(value) && value !== '/';
}

function AuthenticatedApplication({
  registry,
  notFound: NotFound = NotFoundScreen,
  landingPath,
}: {
  registry: FrontendModuleRegistry;
  notFound?: React.ComponentType<NotFoundScreenProps>;
  landingPath?: string;
}) {
  const { profile, isLoading, apiFetch, authStatus } = useAuth();
  const { path, navigate: navigateToPath } = useFrontendNavigation();
  useSplashDismissal(!isLoading);
  const [enabledBackendModules, setEnabledBackendModules] = useState<string[]>([]);
  const [enabledModuleCategories, setEnabledModuleCategories] = useState<string[]>([]);
  const tenantId = profile?.tenantId;
  // The module list of the console is a system-configuration call: only a boolean, so a reloaded profile with the same
  // access never refetches it.
  const canLoadAdminModules = holdsPermission(profile?.roles, profile?.permissions, PERMISSIONS.systemConfigure);

  useEffect(() => {
    let cancelled = false;

    if (!tenantId) {
      setEnabledBackendModules([]);
      return () => {
        cancelled = true;
      };
    }

    apiFetch('/api/modules/enabled')
      .then(async (response) => {
        if (!response.ok) throw new Error('Could not load enabled modules.');
        return response.json() as Promise<unknown>;
      })
      .then((value) => {
        if (cancelled) return;
        setEnabledBackendModules(
          Array.isArray(value)
            ? value.filter((module): module is string => typeof module === 'string')
            : []
        );
      })
      .catch(() => {
        if (!cancelled) setEnabledBackendModules([]);
      });

    return () => {
      cancelled = true;
    };
  }, [apiFetch, tenantId]);

  useEffect(() => {
    let cancelled = false;

    if (!tenantId || !canLoadAdminModules) {
      setEnabledModuleCategories([]);
      return () => {
        cancelled = true;
      };
    }

    apiFetch('/api/admin/modules')
      .then(async (response) => {
        if (!response.ok) throw new Error('Could not load module categories.');
        return response.json() as Promise<unknown>;
      })
      .then((value) => {
        if (cancelled) return;
        setEnabledModuleCategories(
          Array.isArray(value)
            ? value
              .filter((module): module is { category: string; isEnabled: boolean } =>
                typeof module === 'object'
                && module !== null
                && typeof (module as { category?: unknown }).category === 'string'
                && typeof (module as { isEnabled?: unknown }).isEnabled === 'boolean')
              .filter((module) => module.isEnabled)
              .map((module) => module.category)
            : []
        );
      })
      .catch(() => {
        if (!cancelled) setEnabledModuleCategories([]);
      });

    return () => {
      cancelled = true;
    };
  }, [apiFetch, canLoadAdminModules, tenantId]);

  const context = useMemo<FrontendContext>(() => ({
    tenantId: profile?.tenantId ?? null,
    tenantMode: authStatus.tenantMode,
    roles: profile?.roles ?? [],
    permissions: profile?.permissions ?? [],
    enabledBackendModules,
    featureFlags: {
      // The module list needs lari.system.configure. Without it the categories are unknown, not off: the entries stay and
      // the server decides what each screen may read.
      'admin.category.VectorStorage': !canLoadAdminModules || enabledModuleCategories.includes('VectorStorage'),
      'admin.category.Storage': !canLoadAdminModules || enabledModuleCategories.includes('Storage'),
      'admin.category.Prompts': !canLoadAdminModules || enabledModuleCategories.includes('Prompts'),
      'admin.category.GraphStorage': !canLoadAdminModules || enabledModuleCategories.includes('GraphStorage'),
    },
  }), [authStatus.tenantMode, canLoadAdminModules, enabledBackendModules, enabledModuleCategories, profile]);

  // The landing route replaces the chat as the root address only when this user can open it.
  const homePath = useMemo(
    () => (profile && isLandingPath(landingPath) && registry.resolveRoute(landingPath, context) ? landingPath : undefined),
    [context, landingPath, profile, registry],
  );
  const navigate = useCallback((nextPath: string, options?: { replace?: boolean }) => {
    navigateToPath(nextPath === '/' && homePath ? homePath : nextPath, options);
  }, [homePath, navigateToPath]);
  const redirectingToLanding = Boolean(homePath) && path === '/';
  useEffect(() => {
    if (homePath && redirectingToLanding) navigateToPath(homePath, { replace: true });
  }, [homePath, navigateToPath, redirectingToLanding]);

  if (isLoading || redirectingToLanding) {
    return <LariLoader variant="screen" label="Preparing your workspace" delayMs={0} />;
  }

  if (!profile) return <LoginPage />;

  const resolvedRoute = registry.resolveRoute(path, context);
  if (!resolvedRoute) {
    // An unknown URL is a real not-found screen inside the shell, never a
    // silent fallback to the chat home.
    return (
      <FrontendHostProvider value={{ context, path, registry, homePath }}>
        <FrontendApplicationLayout moduleId="core" layout="page" navigate={navigate}>
          <NotFound path={path} navigate={navigate} />
        </FrontendApplicationLayout>
      </FrontendHostProvider>
    );
  }

  const Screen = resolvedRoute.route.screen;
  return (
    <FrontendHostProvider value={{ context, path, registry, homePath }}>
      <FrontendApplicationLayout
        moduleId={resolvedRoute.route.moduleId}
        layout={resolvedRoute.route.layout}
        navigate={navigate}
      >
        <FrontendModuleBoundary moduleId={resolvedRoute.route.moduleId}>
          <Screen
            context={context}
            params={resolvedRoute.params}
            navigate={navigate}
          />
        </FrontendModuleBoundary>
      </FrontendApplicationLayout>
    </FrontendHostProvider>
  );
}

function FrontendModuleRegistrationFailure({
  errors,
}: {
  errors: readonly FrontendModuleRegistrationError[];
}) {
  return (
    <main className="frontend-module-registration-failure">
      <Alert
        type="error"
        showIcon
        role="alert"
        message="Frontend module registration failed"
        description={(
          <>
            <p>The application did not start because one or more frontend modules are invalid.</p>
            <ul>
              {errors.map((error, index) => (
                <li key={`${error.moduleId}-${index}`}>
                  <strong>{error.moduleId}</strong>: {error.message}
                </li>
              ))}
            </ul>
          </>
        )}
      />
    </main>
  );
}

/**
 * Shared LARI application shell. The host supplies the modules it owns, so an
 * Different hosts use the same shell with their own module catalogs.
 * The catalog is captured for this application instance; change it only by
 * remounting the application to avoid a route/menu transition mid-session.
 */
export function LariApplication({
  modules,
  notFound,
  locale,
  density = 'comfortable',
  landingPath,
}: {
  modules: readonly LariFrontendModule[];
  /**
   * Optional landing route of the host: the address `/` opens this route (for example `/home`) instead of the chat, and
   * "Back to home" goes there. It applies only when the route is registered and visible to the signed-in user; otherwise
   * `/` stays the chat. The chat is always available at `/chat`. Only an absolute path of this origin is accepted.
   */
  landingPath?: string;
  /** Optional host override for the screen shown when the URL matches no route. */
  notFound?: React.ComponentType<NotFoundScreenProps>;
  /** Optional host override of the tenant locale (BCP 47). The tenant's configured locale applies when omitted. */
  locale?: string;
  /** Control density of the whole shell: `comfortable` (default, 40 px controls) or `compact` (32 px). */
  density?: LariDensityValue;
}) {
  const registry = useMemo(() => new FrontendModuleRegistry(modules), [modules]);
  const hasRegistrationErrors = registry.errors.length > 0;
  useSplashDismissal(hasRegistrationErrors);
  // The user's own density choice (Preferences) wins over the host's.
  const [preferences] = useUserPreferences();
  const effectiveDensity = resolveDensity(preferences.density, density);

  return (
    <React.StrictMode>
      <LariThemeProvider density={effectiveDensity}>
        <PreferenceEffects />
        <ErrorBoundary>
          {hasRegistrationErrors
            ? <FrontendModuleRegistrationFailure errors={registry.errors} />
            : (
              <AuthProvider>
                <ServerPreferencesSync />
                <TenantLocale locale={locale}>
                  <AuthenticatedApplication registry={registry} notFound={notFound} landingPath={landingPath} />
                </TenantLocale>
              </AuthProvider>
            )}
        </ErrorBoundary>
      </LariThemeProvider>
    </React.StrictMode>
  );
}
