import React, { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { systemStatusViewPath } from '../pages/AdminPage/adminNavigation';
import { AuthProvider, useAuth } from './AuthContext';
import LoginPage from '../pages/LoginPage/LoginPage';
import ResetPasswordPage from '../pages/ResetPasswordPage/ResetPasswordPage';
import { RequiredEnrollment } from '../features/account-security/RequiredEnrollment';
import { RESET_PASSWORD_PATH } from '../services/passwordRecovery';
import { Alert } from 'antd';
import './App.css';
import './chat.css';
import { holdsPermission, PERMISSIONS } from '../features/admin/adminPermissions';
import type {
  FrontendContext,
  FrontendModuleRegistrationError,
  LariFrontendModule,
  LariChatOptions,
  LariNavigationOptions,
} from './frontend/frontendContracts';
import { DocumentTitle, DocumentTitleProvider, resolveScreenTitle } from './frontend/documentTitle';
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
import { useVoiceLinking, VOICE_LINKING_FLAG } from './frontend/voiceLinking';
import { LariLoader } from '../design-system/components/LariLoader';
import { useSplashDismissal } from './splash';
import { ADMIN_MODULES_KEY, sharedLoad } from '../services/http/sharedLoad';
import { applyLegacyAdminRedirect, resolveShellPath } from './frontend/adminFrontendRouteManifest';
import { t } from '../i18n';
import { LanguageGate } from './LanguageGate';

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
  navigationOptions,
  chatOptions,
}: {
  registry: FrontendModuleRegistry;
  notFound?: React.ComponentType<NotFoundScreenProps>;
  landingPath?: string;
  navigationOptions?: LariNavigationOptions;
  chatOptions?: LariChatOptions;
}) {
  const { profile, isLoading, apiFetch, authStatus } = useAuth();
  const { path, navigate: navigateToPath } = useFrontendNavigation();
  useSplashDismissal(!isLoading);
  const [enabledBackendModules, setEnabledBackendModules] = useState<string[]>([]);
  const [enabledModuleCategories, setEnabledModuleCategories] = useState<string[]>([]);
  // Stays on until the person confirms the recovery codes, even if a background reload already says the factor is on.
  const mustEnrollNow = profile?.mfaRequired === true && profile.mfaEnabled !== true;
  const [enrolling, setEnrolling] = useState(false);
  if (mustEnrollNow && !enrolling) setEnrolling(true);
  if (!profile && enrolling) setEnrolling(false);
  const mustEnroll = Boolean(profile) && (mustEnrollNow || enrolling);
  // Nothing else is asked of the server until then: it would refuse.
  const tenantId = mustEnroll ? undefined : profile?.tenantId;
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

    sharedLoad(apiFetch, ADMIN_MODULES_KEY, async () => {
      const response = await apiFetch('/api/admin/modules');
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

  const voiceLinking = useVoiceLinking(apiFetch, profile);

  const context = useMemo<FrontendContext>(() => ({
    tenantId: profile?.tenantId ?? null,
    tenantMode: authStatus.tenantMode,
    roles: profile?.roles ?? [],
    permissions: profile?.permissions ?? [],
    enabledBackendModules,
    featureFlags: {
      [VOICE_LINKING_FLAG]: voiceLinking,
      // The module list needs lari.system.configure. Without it the categories are unknown, not off: the entries stay and
      // the server decides what each screen may read.
      'admin.category.VectorStorage': !canLoadAdminModules || enabledModuleCategories.includes('VectorStorage'),
      'admin.category.Storage': !canLoadAdminModules || enabledModuleCategories.includes('Storage'),
      'admin.category.Prompts': !canLoadAdminModules || enabledModuleCategories.includes('Prompts'),
      'admin.category.GraphStorage': !canLoadAdminModules || enabledModuleCategories.includes('GraphStorage'),
    },
  }), [authStatus.tenantMode, canLoadAdminModules, enabledBackendModules, enabledModuleCategories, profile, voiceLinking]);

  // The landing route replaces the chat as the root address only when this user can open it.
  const homePath = useMemo(
    () => (profile && isLandingPath(landingPath) && registry.resolveRoute(landingPath, context) ? landingPath : undefined),
    [context, landingPath, profile, registry],
  );
  const navigate = useCallback((nextPath: string, options?: { replace?: boolean }) => {
    navigateToPath(nextPath === '/' && homePath ? homePath : nextPath, options);
  }, [homePath, navigateToPath]);
  // Someone who signed in on a `/login` address is still on it: it is not a screen, so it goes home.
  const leavingSignIn = Boolean(profile) && path === '/login';
  const redirectingToLanding = leavingSignIn || (Boolean(homePath) && path === '/');
  useEffect(() => {
    if (redirectingToLanding) navigateToPath(homePath ?? '/', { replace: true });
  }, [homePath, navigateToPath, redirectingToLanding]);

  // Everything that reads the host is redrawn when this value changes, so it changes only with its content.
  const host = useMemo(
    () => ({ context, path, registry, homePath, navigation: navigationOptions, chat: chatOptions }),
    [chatOptions, context, homePath, navigationOptions, path, registry],
  );

  // A reset link works signed in or not, and before the session is known.
  if (window.location.pathname === RESET_PASSWORD_PATH) {
    return (
      <>
        <DocumentTitle screen={t('Set a new password')} />
        <ResetPasswordPage />
      </>
    );
  }

  if (isLoading || redirectingToLanding) {
    return <LariLoader variant="screen" label={t('Preparing your workspace')} delayMs={0} />;
  }

  if (!profile) {
    return (
      <>
        <DocumentTitle screen={t('Sign in')} />
        <LoginPage />
      </>
    );
  }

  if (mustEnroll) {
    return (
      <>
        <DocumentTitle screen={t('Two-step verification')} />
        <RequiredEnrollment onDone={() => setEnrolling(false)} />
      </>
    );
  }

  const resolvedRoute = registry.resolveRoute(path, context);
  if (!resolvedRoute) {
    // An unknown URL is a real not-found screen inside the shell, never a
    // silent fallback to the chat home.
    const disabled = registry.findDisabledModule(path, context);
    const disabledModule = disabled?.label;
    const restricted = disabledModule ? undefined : registry.findRestrictedRoute(path, context);
    const restrictedPage = restricted?.label;
    return (
      <FrontendHostProvider value={host}>
        <DocumentTitle screen={restrictedPage ? t(restrictedPage) : t('Page not found')} />
        <FrontendApplicationLayout moduleId="core" layout="page" navigate={navigate}>
          <NotFound path={path} navigate={navigate} disabledModule={disabledModule} disabledModuleDescription={disabled?.description}
            modulesPath={canLoadAdminModules ? systemStatusViewPath('modules') : undefined} restrictedPage={restrictedPage}
            missingPermissions={restricted?.missingPermissions} needsAdministrator={restricted?.needsAdministrator} />
        </FrontendApplicationLayout>
      </FrontendHostProvider>
    );
  }

  const Screen = resolvedRoute.route.screen;
  return (
    <FrontendHostProvider value={host}>
      <DocumentTitle screen={resolveScreenTitle(registry, path, context)} />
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
        message={t('Frontend module registration failed')}
        description={(
          <>
            <p>{t('The application did not start because one or more frontend modules are invalid.')}</p>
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
  navigation,
  chat,
  documentTitleBase,
}: {
  modules: readonly LariFrontendModule[];
  /**
   * Optional behaviour of the navigation menu: `persistOpenGroups` (a `localStorage` key; the menu then remembers the groups
   * the user opened), `alwaysOpenGroups` (group ids that stay open) and `homeLabel` (the text of "Back to home", for
   * example "Chat" when the landing route is not the chat), `hideHomeButton` and `mobileBar` (see `LariNavigationOptions`).
   */
  navigation?: LariNavigationOptions;
  /**
   * Optional chat behaviour of the host. `getRunHeaders` adds headers to the request that starts a run (for example the
   * active brand); the package's own `Authorization` and `Content-Type` win.
   */
  chat?: LariChatOptions;
  /**
   * The last part of the browser tab title, "<Screen> · <Base>" (default "Lari"). A host component can add a part in the
   * middle with `useDocumentTitleSegment` from `@lari/web/sdk`, for example the active brand.
   */
  documentTitleBase?: string;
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
  // A host often passes an object literal: only its fields matter, so the context value changes only with them.
  const persistOpenGroups = navigation?.persistOpenGroups;
  const alwaysOpenKey = JSON.stringify(navigation?.alwaysOpenGroups ?? []);
  const homeLabel = navigation?.homeLabel;
  const hideHomeButton = navigation?.hideHomeButton;
  const mobileBarKey = JSON.stringify(navigation?.mobileBar ?? []);
  const navigationOptions = useMemo<LariNavigationOptions>(() => ({
    persistOpenGroups,
    alwaysOpenGroups: JSON.parse(alwaysOpenKey) as string[],
    homeLabel,
    hideHomeButton,
    mobileBar: JSON.parse(mobileBarKey) as string[],
  }), [alwaysOpenKey, hideHomeButton, homeLabel, mobileBarKey, persistOpenGroups]);
  // A host often passes an object literal: only the function matters, so the context value changes only with it.
  const getRunHeaders = chat?.getRunHeaders;
  const getReturnLink = chat?.getReturnLink;
  const onCancelMediaJob = chat?.onCancelMediaJob;
  const nameApprovalArgument = chat?.nameApprovalArgument;
  const renderApprovalExtra = chat?.renderApprovalExtra;
  const suggestions = chat?.suggestions;
  const getContextLabel = chat?.getContextLabel;
  const isAutomaticTest = chat?.isAutomaticTest;
  const agentChoice = chat?.agentChoice;
  // `suggestions` may be a getter that depends on who the chat screen found out it is drawing for, so it is read when the
  // chat renders and not here.
  const chatRef = useRef(chat);
  chatRef.current = chat;
  const chatOptions = useMemo<LariChatOptions>(
    () => ({ getRunHeaders, getReturnLink, onCancelMediaJob, nameApprovalArgument, renderApprovalExtra, isAutomaticTest, getContextLabel, agentChoice,
      get suggestions() { return chatRef.current?.suggestions; } }),
    [agentChoice, getContextLabel, getReturnLink, getRunHeaders, isAutomaticTest, nameApprovalArgument, onCancelMediaJob, renderApprovalExtra, suggestions],
  );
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
              <DocumentTitleProvider base={documentTitleBase}>
                <LanguageGate language={preferences.language}>
                  {(shownLanguage) => (
                    <AuthProvider>
                      <ServerPreferencesSync />
                      {/* A language change remounts the screens, so every text is read again. */}
                      <TenantLocale key={shownLanguage} locale={locale}>
                        <AuthenticatedApplication
                          registry={registry}
                          notFound={notFound}
                          landingPath={landingPath}
                          navigationOptions={navigationOptions}
                          chatOptions={chatOptions}
                        />
                      </TenantLocale>
                    </AuthProvider>
                  )}
                </LanguageGate>
              </DocumentTitleProvider>
            )}
        </ErrorBoundary>
      </LariThemeProvider>
    </React.StrictMode>
  );
}
