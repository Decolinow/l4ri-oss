import React, {
  createContext,
  useCallback,
  useContext,
  useEffect,
  useMemo,
  useRef,
  useState,
} from 'react';
import {
  AuthenticationResult,
  AuthenticationStatus,
  isMfaChallenge,
  LoginResponse,
  TenantAccess,
  UserAccessProfile,
} from '../types';
import { API_URL } from '../services/http/api';
import { createApiFetch } from '../services/http/apiFetch';
import { parseRetryAfter, RateLimitError } from '../services/http/retryAfter';
import { formatDate } from '../utils/formatting';
import { msg, t } from '../i18n';
import { authContextObject } from './authContextObject';

const TOKEN_KEY = 'lari.access_token';
const TENANT_KEY = 'lari.tenant';
/** When the person last used the console, shared by its tabs. */
const ACTIVITY_KEY = 'lari.last_activity';
const ACTIVITY_EVENTS = ['pointerdown', 'keydown', 'wheel', 'touchstart'] as const;

/** How often the profile is reloaded in the background, and the shortest gap between two reloads. */
const ACCESS_RELOAD_INTERVAL_MS = 5 * 60 * 1000;
const ACCESS_RELOAD_MIN_INTERVAL_MS = 5000;
/** Coming back to the window reads the profile again only when the last read is older than this. A refused call always reads. */
const ACCESS_FRESH_MS = 30_000;

const SESSION_EXPIRED_MESSAGE = msg('Your session has expired. Sign in again.');
const SESSION_RESTORE_FAILED_MESSAGE = msg('Your previous session could not be restored. Sign in again.');

async function fetchAuthStatus(tenantId?: string): Promise<AuthenticationStatus> {
  const query = tenantId?.trim()
    ? `?tenantId=${encodeURIComponent(tenantId.trim())}`
    : '';
  const response = await fetch(`${API_URL}/api/auth/status${query}`);
  if (!response.ok) {
    throw new Error(t('Could not check access options.'));
  }
  return await response.json() as AuthenticationStatus;
}

/** A throttled login shows when it may retry, instead of a generic message. */
function describeAuthError(error: Error, presentation?: AuthenticationStatus): string {
  if (error instanceof RateLimitError) {
    return error.retryAt
      ? t('Too many attempts. Please try again after {time}.', { time: formatDate(error.retryAt, presentation?.locale ?? undefined, 'time', presentation?.timeZone ?? undefined) })
      : error.message;
  }
  // The server answers in English; a sentence the catalog knows is shown translated.
  return t(error.message);
}

const emptyStatus: AuthenticationStatus = {
  requiresBootstrap: false,
  tenantMode: 'MultiTenant',
  registrationEnabled: false,
  passwordRegistrationEnabled: false,
  googleAuthenticationEnabled: false,
  gitHubAuthenticationEnabled: false,
  googleConfigured: false,
  gitHubConfigured: false,
};

export interface AuthContextValue {
  profile: UserAccessProfile | null;
  accessToken: string | null;
  isLoading: boolean;
  authStatus: AuthenticationStatus;
  availableTenants: TenantAccess[];
  error: string | null;
  login: (tenantId: string, identifier: string, password: string, challengeToken?: string) => Promise<void>;
  /** Set while the server asks the person to pass a human challenge before the next sign-in. */
  humanChallenge: { siteKey: string } | null;
  mfaChallengeCode: string | null;
  verifyMfaChallenge: (code: string) => Promise<void>;
  cancelMfaChallenge: () => void;
  bootstrap: (
    tenantId: string,
    userName: string,
    email: string,
    displayName: string,
    password: string,
    bootstrapCode?: string
  ) => Promise<void>;
  /** Resolves to true when the server created no session and the person has to sign in. */
  register: (
    tenantId: string,
    userName: string,
    email: string,
    displayName: string,
    password: string
  ) => Promise<boolean>;
  startExternalLogin: (provider: 'google' | 'github', tenantId: string) => void;
  refreshAuthStatus: (tenantId?: string) => Promise<void>;
  refreshTenants: () => Promise<void>;
  /** Reloads the signed-in profile, for example after the tenant presentation settings change. */
  refreshProfile: () => Promise<void>;
  /**
   * Reloads the signed-in profile quietly so menus follow a change of access without signing in again: on window focus,
   * every 5 minutes and after a `permission_required` 403. The profile object is replaced only when it changed, and calls
   * closer than a few seconds apart are merged.
   */
  reloadAccess: () => Promise<void>;
  /** Adopts a session the API just issued, for example after a password change revoked the previous one. */
  adoptSession: (result: AuthenticationResult) => void;
  switchTenant: (tenantId: string) => Promise<void>;
  logout: () => Promise<void>;
  /** Ends every session of the account in this organization, this one included. */
  logoutAll: () => Promise<void>;
  /**
   * Ends a session the API no longer accepts. The user lands on the first-access page when the server
   * says bootstrap is required, otherwise on sign-in with a session-expired message.
   */
  expireSession: () => Promise<void>;
  apiFetch: (path: string, init?: RequestInit) => Promise<Response>;
}

const AuthContext = authContextObject as React.Context<AuthContextValue | null>;

export interface AuthProviderProps {
  children: React.ReactNode;
}

export function AuthProvider({ children }: AuthProviderProps) {
  const [profile, setProfile] = useState<UserAccessProfile | null>(null);
  const [accessToken, setAccessToken] = useState<string | null>(
    () => sessionStorage.getItem(TOKEN_KEY)
  );
  const [isLoading, setIsLoading] = useState(true);
  const [authStatus, setAuthStatus] =
    useState<AuthenticationStatus>(emptyStatus);
  const [availableTenants, setAvailableTenants] = useState<TenantAccess[]>([]);
  const [error, setError] = useState<string | null>(null);
  const [mfaChallengeCode, setMfaChallengeCode] = useState<string | null>(null);
  const [humanChallenge, setHumanChallenge] = useState<{ siteKey: string } | null>(null);
  // Read when formatting a throttled-login message, without re-creating the sign-in callbacks.
  const authStatusRef = useRef(authStatus);
  authStatusRef.current = authStatus;

  const applyAuthentication = useCallback((result: AuthenticationResult) => {
    sessionStorage.setItem(TOKEN_KEY, result.accessToken);
    sessionStorage.setItem(TENANT_KEY, result.profile.tenantId);
    setAccessToken(result.accessToken);
    setProfile(result.profile);
    setError(null);
  }, []);

  const expiringSessionRef = useRef(false);
  const expireSession = useCallback(async () => {
    if (expiringSessionRef.current) return;
    expiringSessionRef.current = true;
    try {
      const tenantId = sessionStorage.getItem(TENANT_KEY) || undefined;
      sessionStorage.removeItem(TOKEN_KEY);

      // Ask the server before choosing the screen: an API that restarted with empty
      // state needs the first-access page, not a sign-in for an account that is gone.
      let requiresBootstrap = false;
      try {
        const status = await fetchAuthStatus(tenantId);
        requiresBootstrap = status.requiresBootstrap;
        setAuthStatus(status);
      } catch {
        // Keep the last known status; sign-in with the expiry message is the safe fallback.
      }

      if (requiresBootstrap) {
        // The stored tenant belongs to an environment that no longer exists.
        sessionStorage.removeItem(TENANT_KEY);
        setError(null);
      } else {
        setError(t(SESSION_EXPIRED_MESSAGE));
      }
      setMfaChallengeCode(null);
      setProfile(null);
      setAccessToken(null);
      setAvailableTenants([]);
    } finally {
      expiringSessionRef.current = false;
    }
  }, []);

  // When the profile was last asked for or received.
  const profileReadAt = useRef(0);
  const reloadAccessRef = useRef<() => Promise<void>>(async () => undefined);
  const expireSessionRef = useRef(expireSession);
  expireSessionRef.current = expireSession;
  // The identity of apiFetch follows the access token and nothing else: screens list it as an effect dependency, so
  // every change of identity makes them request their data again. The callbacks it needs are read through refs, so a
  // callback that is rebuilt (or a future dependency) can never change it without a new token.
  const apiFetch = useMemo(
    () => createApiFetch(accessToken, () => {
      // A late 401 from a token that was already replaced must not end the new session.
      if (accessToken && sessionStorage.getItem(TOKEN_KEY) === accessToken) {
        void expireSessionRef.current();
      }
    }, () => void reloadAccessRef.current()),
    [accessToken]
  );

  const refreshTenants = useCallback(async (tokenOverride?: string) => {
    const token = tokenOverride ?? accessToken;
    if (!token) {
      setAvailableTenants([]);
      return;
    }

    const response = await fetch(`${API_URL}/api/auth/tenants`, {
      headers: { Authorization: `Bearer ${token}` },
    });
    if (response.status === 401) {
      setAvailableTenants([]);
      return;
    }
    if (!response.ok) {
      throw new Error(t('Could not load available organizations.'));
    }

    setAvailableTenants((await response.json()) as TenantAccess[]);
  }, [accessToken]);

  const refreshAuthStatus = useCallback(async (tenantId?: string) => {
    setAuthStatus(await fetchAuthStatus(tenantId));
  }, []);

  useEffect(() => {
    let cancelled = false;

    const initialize = async () => {
      setIsLoading(true);
      try {
        const params = new URLSearchParams(window.location.search);
        const oauthCode = new URLSearchParams(window.location.hash.slice(1)).get('oauthCode');
        const oauthError = params.get('oauthError');
        if (oauthError) {
          setError(oauthError);
        }

        let token = sessionStorage.getItem(TOKEN_KEY);
        if (oauthCode) {
          const exchange = await fetch(`${API_URL}/api/auth/external/exchange`, {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ code: oauthCode }),
          });
          const result = await exchange.json().catch(() => ({}));
          if (!exchange.ok) {
            throw new Error(result.message || t('Could not complete the external login.'));
          }
          if (!cancelled) {
            applyAuthentication(result as AuthenticationResult);
            token = (result as AuthenticationResult).accessToken;
          }
        }

        if (oauthCode || oauthError) {
          window.history.replaceState({}, document.title, window.location.pathname);
        }

        // The sign-in options and the profile do not depend on each other, so they are requested together: the page
        // waits for the slower of the two, not for both in turn. (The tenants list is requested by its own effect.)
        const tenantId = sessionStorage.getItem(TENANT_KEY) || undefined;
        if (token) profileReadAt.current = Date.now();
        const [status, response] = await Promise.all([
          fetchAuthStatus(tenantId),
          token
            ? fetch(`${API_URL}/api/auth/me`, { headers: { Authorization: `Bearer ${token}` } })
            : Promise.resolve(null),
        ]);
        if (!cancelled) setAuthStatus(status);

        if (token && response) {
          if (response.ok && !cancelled) {
            setProfile(await response.json());
          } else if (!response.ok) {
            // The API does not know this session (expired, or it restarted with empty state).
            sessionStorage.removeItem(TOKEN_KEY);
            if (status.requiresBootstrap) {
              // First access is offered; the stored tenant belongs to an environment that is gone.
              sessionStorage.removeItem(TENANT_KEY);
            } else if (!oauthError) {
              if (!cancelled) {
                setError(t(response.status === 401 ? SESSION_EXPIRED_MESSAGE : SESSION_RESTORE_FAILED_MESSAGE));
              }
            }
            if (!cancelled) setAccessToken(null);
          }
        }
      } catch (initializationError) {
        if (!cancelled) {
          setError(
            initializationError instanceof Error
              ? initializationError.message
              : t('Could not connect to the authentication service.')
          );
        }
      } finally {
        if (!cancelled) setIsLoading(false);
      }
    };

    initialize();
    return () => {
      cancelled = true;
    };
  }, [applyAuthentication]);

  const postAnonymous = useCallback(async (path: string, body: object) => {
    setError(null);
    const response = await fetch(`${API_URL}${path}`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(body),
    });
    if (response.status === 429) {
      // Surface the throttled wait instead of a generic error.
      const retryAt = parseRetryAfter(response.headers.get('Retry-After'));
      throw new RateLimitError(t('Too many attempts. Please wait before trying again.'), retryAt);
    }
    const data = await response.json().catch(() => ({}));
    if (data.code === 'human_challenge_required' && typeof data.siteKey === 'string') {
      setHumanChallenge({ siteKey: data.siteKey });
    }
    if (!response.ok) {
      throw new Error(data.message || t('Could not complete the operation.'));
    }
    return data;
  }, []);

  const login = useCallback(
    async (tenantId: string, identifier: string, password: string, challengeToken?: string) => {
      try {
        const result = (await postAnonymous('/api/auth/login', {
          tenantId,
          identifier,
          password,
          ...(challengeToken ? { challengeToken } : {}),
        })) as LoginResponse;
        setHumanChallenge(null);
        if (isMfaChallenge(result)) {
          setMfaChallengeCode(result.mfaChallengeCode);
          return;
        }
        applyAuthentication(result);
        await refreshTenants(result.accessToken).catch(() => undefined);
      } catch (loginError) {
        setError(loginError instanceof Error ? describeAuthError(loginError, authStatusRef.current) : t('Login failed.'));
        throw loginError;
      }
    },
    [applyAuthentication, postAnonymous, refreshTenants]
  );

  const verifyMfaChallenge = useCallback(
    async (code: string) => {
      if (!mfaChallengeCode) {
        return;
      }
      try {
        const result = await postAnonymous('/api/auth/mfa/verify', {
          mfaChallengeCode,
          code,
        });
        applyAuthentication(result as AuthenticationResult);
        await refreshTenants((result as AuthenticationResult).accessToken).catch(() => undefined);
        setMfaChallengeCode(null);
      } catch (verifyError) {
        setError(
          verifyError instanceof Error
            ? describeAuthError(verifyError, authStatusRef.current)
            : t('Invalid code or expired challenge.')
        );
        throw verifyError;
      }
    },
    [applyAuthentication, mfaChallengeCode, postAnonymous, refreshTenants]
  );

  const cancelMfaChallenge = useCallback(() => {
    setMfaChallengeCode(null);
    setError(null);
  }, []);

  const bootstrap = useCallback(
    async (
      tenantId: string,
      userName: string,
      email: string,
      displayName: string,
      password: string,
      bootstrapCode?: string
    ) => {
      try {
        await postAnonymous('/api/auth/bootstrap', {
          tenantId,
          userName,
          email,
          displayName,
          password,
          ...(bootstrapCode ? { bootstrapCode } : {}),
        });
        await login(tenantId, userName, password);
      } catch (bootstrapError) {
        setError(
          bootstrapError instanceof Error
            ? bootstrapError.message
            : t('Registration failed.')
        );
        throw bootstrapError;
      }
    },
    [login, postAnonymous]
  );

  const register = useCallback(
    async (
      tenantId: string,
      userName: string,
      email: string,
      displayName: string,
      password: string
    ) => {
      try {
        const result = await postAnonymous('/api/auth/register', {
          tenantId,
          userName,
          email,
          displayName,
          password,
        });
        // A host that emails reset links does not say whether the address was new: there is no session to adopt.
        if ((result as { signInRequired?: boolean }).signInRequired) return true;
        applyAuthentication(result as AuthenticationResult);
        await refreshTenants((result as AuthenticationResult).accessToken).catch(() => undefined);
        return false;
      } catch (registrationError) {
        setError(
          registrationError instanceof Error
            ? registrationError.message
            : t('Registration failed.')
        );
        throw registrationError;
      }
    },
    [applyAuthentication, postAnonymous, refreshTenants]
  );

  const startExternalLogin = useCallback(
    (provider: 'google' | 'github', tenantId: string) => {
      const normalizedTenantId = tenantId.trim();
      const query = normalizedTenantId
        ? `?tenantId=${encodeURIComponent(normalizedTenantId)}`
        : '';
      if (normalizedTenantId) {
        sessionStorage.setItem(TENANT_KEY, normalizedTenantId);
      } else {
        sessionStorage.removeItem(TENANT_KEY);
      }
      window.location.assign(`${API_URL}/api/auth/external/${provider}${query}`);
    },
    []
  );

  const switchTenant = useCallback(
    async (tenantId: string) => {
      try {
        const response = await apiFetch('/api/auth/switch-tenant', {
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({ tenantId }),
        });
        const result = await response.json().catch(() => ({}));
        if (!response.ok) {
          throw new Error(result.message || t('Could not switch organization.'));
        }

        applyAuthentication(result as AuthenticationResult);
        await refreshTenants((result as AuthenticationResult).accessToken).catch(() => undefined);
        await refreshAuthStatus((result as AuthenticationResult).profile.tenantId);
      } catch (switchError) {
        setError(
          switchError instanceof Error
            ? switchError.message
            : t('Could not switch organization.')
        );
        throw switchError;
      }
    },
    [apiFetch, applyAuthentication, refreshAuthStatus, refreshTenants]
  );

  const refreshProfile = useCallback(async () => {
    if (!accessToken) return;
    profileReadAt.current = Date.now();
    const response = await fetch(`${API_URL}/api/auth/me`, {
      headers: { Authorization: `Bearer ${accessToken}` },
    });
    if (!response.ok) {
      throw new Error(t('Could not refresh the profile.'));
    }
    setProfile(await response.json());
  }, [accessToken]);

  const lastAccessReload = useRef(0);
  const reloadAccess = useCallback(async () => {
    if (!accessToken) return;
    const now = Date.now();
    // A screen that fails several calls at once asks once.
    if (now - lastAccessReload.current < ACCESS_RELOAD_MIN_INTERVAL_MS) return;
    lastAccessReload.current = now;
    profileReadAt.current = now;
    try {
      const response = await fetch(`${API_URL}/api/auth/me`, {
        headers: { Authorization: `Bearer ${accessToken}` },
      });
      if (!response.ok) return;
      const next = await response.json() as UserAccessProfile;
      // Keep the same object when nothing changed: the shell derives its menus from it and must not rebuild them for nothing.
      setProfile((current) => (current && JSON.stringify(current) === JSON.stringify(next) ? current : next));
    } catch {
      // A failed quiet reload keeps the profile the screen already has.
    }
  }, [accessToken]);
  reloadAccessRef.current = reloadAccess;

  useEffect(() => {
    if (!accessToken) return undefined;
    const reloadWhenVisible = () => {
      if (document.visibilityState === 'hidden' || Date.now() - profileReadAt.current < ACCESS_FRESH_MS) return;
      void reloadAccess();
    };
    window.addEventListener('focus', reloadWhenVisible);
    document.addEventListener('visibilitychange', reloadWhenVisible);
    const timer = window.setInterval(() => void reloadAccess(), ACCESS_RELOAD_INTERVAL_MS);
    return () => {
      window.removeEventListener('focus', reloadWhenVisible);
      document.removeEventListener('visibilitychange', reloadWhenVisible);
      window.clearInterval(timer);
    };
  }, [accessToken, reloadAccess]);

  useEffect(() => {
    refreshTenants().catch(() => setAvailableTenants([]));
  }, [refreshTenants]);

  const clearSession = useCallback(() => {
    sessionStorage.removeItem(TOKEN_KEY);
    sessionStorage.removeItem(TENANT_KEY);
    setProfile(null);
    setAccessToken(null);
    setAvailableTenants([]);
  }, []);

  const logout = useCallback(async () => {
    if (accessToken) {
      await apiFetch('/api/auth/logout', { method: 'POST' }).catch(() => undefined);
    }
    clearSession();
  }, [accessToken, apiFetch, clearSession]);

  const logoutAll = useCallback(async () => {
    const response = await apiFetch('/api/auth/logout-all', { method: 'POST' });
    if (!response.ok) {
      throw new Error(t('Could not sign out of all devices. Try again.'));
    }
    clearSession();
  }, [apiFetch, clearSession]);

  // The console's own requests keep the session alive, so a person who walked away is signed out here.
  const idleMinutes = authStatus.sessionIdleTimeoutMinutes ?? 0;
  useEffect(() => {
    if (!accessToken || idleMinutes <= 0) return undefined;
    const limit = idleMinutes * 60_000;
    let lastSeen = Date.now();
    let ended = false;
    window.localStorage.setItem(ACTIVITY_KEY, String(lastSeen));
    const idleFor = () => Date.now() - Math.max(lastSeen, Number(window.localStorage.getItem(ACTIVITY_KEY)) || 0);
    const end = () => {
      if (ended) return;
      ended = true;
      void logout().then(() => setError(t(SESSION_EXPIRED_MESSAGE)));
    };
    const mark = () => {
      // The first input after a long sleep of the machine must not revive the session.
      if (idleFor() >= limit) {
        end();
        return;
      }
      if (Date.now() - lastSeen < 10_000) return;
      lastSeen = Date.now();
      window.localStorage.setItem(ACTIVITY_KEY, String(lastSeen));
    };
    ACTIVITY_EVENTS.forEach((name) => window.addEventListener(name, mark, true));
    const timer = window.setInterval(() => { if (idleFor() >= limit) end(); }, 30_000);
    return () => {
      ACTIVITY_EVENTS.forEach((name) => window.removeEventListener(name, mark, true));
      window.clearInterval(timer);
    };
  }, [accessToken, idleMinutes, logout]);

  const value = useMemo(
    () => ({
      profile,
      accessToken,
      isLoading,
      authStatus,
      availableTenants,
      error,
      login,
      humanChallenge,
      mfaChallengeCode,
      verifyMfaChallenge,
      cancelMfaChallenge,
      bootstrap,
      register,
      startExternalLogin,
      refreshAuthStatus,
      refreshTenants,
      refreshProfile,
      reloadAccess,
      adoptSession: applyAuthentication,
      switchTenant,
      logout,
      logoutAll,
      expireSession,
      apiFetch,
    }),
    [
      profile,
      accessToken,
      isLoading,
      authStatus,
      availableTenants,
      error,
      login,
      humanChallenge,
      mfaChallengeCode,
      verifyMfaChallenge,
      cancelMfaChallenge,
      bootstrap,
      register,
      startExternalLogin,
      refreshAuthStatus,
      refreshTenants,
      refreshProfile,
      reloadAccess,
      applyAuthentication,
      switchTenant,
      logout,
      logoutAll,
      expireSession,
      apiFetch,
    ]
  );

  return <AuthContext.Provider value={value}>{children}</AuthContext.Provider>;
}

export function useAuth(): AuthContextValue {
  const context = useContext(AuthContext);
  if (!context) {
    throw new Error('useAuth must be used inside AuthProvider.');
  }
  return context;
}
