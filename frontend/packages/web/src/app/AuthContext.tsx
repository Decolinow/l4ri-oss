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

const TOKEN_KEY = 'lari.access_token';
const TENANT_KEY = 'lari.tenant';

/** How often the profile is reloaded in the background, and the shortest gap between two reloads. */
const ACCESS_RELOAD_INTERVAL_MS = 5 * 60 * 1000;
const ACCESS_RELOAD_MIN_INTERVAL_MS = 5000;

const SESSION_EXPIRED_MESSAGE = 'Your session has expired. Sign in again.';
const SESSION_RESTORE_FAILED_MESSAGE = 'Your previous session could not be restored. Sign in again.';

async function fetchAuthStatus(tenantId?: string): Promise<AuthenticationStatus> {
  const query = tenantId?.trim()
    ? `?tenantId=${encodeURIComponent(tenantId.trim())}`
    : '';
  const response = await fetch(`${API_URL}/api/auth/status${query}`);
  if (!response.ok) {
    throw new Error('Could not check access options.');
  }
  return await response.json() as AuthenticationStatus;
}

/** A throttled login shows when it may retry, instead of a generic message. */
function describeAuthError(error: Error, presentation?: AuthenticationStatus): string {
  if (error instanceof RateLimitError) {
    return error.retryAt
      ? `Too many attempts. Please try again after ${formatDate(error.retryAt, presentation?.locale ?? undefined, 'time', presentation?.timeZone ?? undefined)}.`
      : error.message;
  }
  return error.message;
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
  login: (tenantId: string, identifier: string, password: string) => Promise<void>;
  mfaChallengeCode: string | null;
  verifyMfaChallenge: (code: string) => Promise<void>;
  cancelMfaChallenge: () => void;
  bootstrap: (
    tenantId: string,
    userName: string,
    email: string,
    displayName: string,
    password: string
  ) => Promise<void>;
  register: (
    tenantId: string,
    userName: string,
    email: string,
    displayName: string,
    password: string
  ) => Promise<void>;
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
  /**
   * Ends a session the API no longer accepts. The user lands on the first-access page when the server
   * says bootstrap is required, otherwise on sign-in with a session-expired message.
   */
  expireSession: () => Promise<void>;
  apiFetch: (path: string, init?: RequestInit) => Promise<Response>;
}

const AuthContext = createContext<AuthContextValue | null>(null);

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
        setError(SESSION_EXPIRED_MESSAGE);
      }
      setMfaChallengeCode(null);
      setProfile(null);
      setAccessToken(null);
      setAvailableTenants([]);
    } finally {
      expiringSessionRef.current = false;
    }
  }, []);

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
      throw new Error('Could not load available tenants.');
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
        const oauthCode = params.get('oauthCode');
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
            throw new Error(result.message || 'Could not complete the external login.');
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
                setError(response.status === 401 ? SESSION_EXPIRED_MESSAGE : SESSION_RESTORE_FAILED_MESSAGE);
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
              : 'Could not connect to the authentication service.'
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
      throw new RateLimitError('Too many attempts. Please wait before trying again.', retryAt);
    }
    const data = await response.json().catch(() => ({}));
    if (!response.ok) {
      throw new Error(data.message || 'Could not complete the operation.');
    }
    return data;
  }, []);

  const login = useCallback(
    async (tenantId: string, identifier: string, password: string) => {
      try {
        const result = (await postAnonymous('/api/auth/login', {
          tenantId,
          identifier,
          password,
        })) as LoginResponse;
        if (isMfaChallenge(result)) {
          setMfaChallengeCode(result.mfaChallengeCode);
          return;
        }
        applyAuthentication(result);
        await refreshTenants(result.accessToken).catch(() => undefined);
      } catch (loginError) {
        setError(loginError instanceof Error ? describeAuthError(loginError, authStatusRef.current) : 'Login failed.');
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
            : 'Invalid code or expired challenge.'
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
      password: string
    ) => {
      try {
        await postAnonymous('/api/auth/bootstrap', {
          tenantId,
          userName,
          email,
          displayName,
          password,
        });
        await login(tenantId, userName, password);
      } catch (bootstrapError) {
        setError(
          bootstrapError instanceof Error
            ? bootstrapError.message
            : 'Registration failed.'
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
        applyAuthentication(result as AuthenticationResult);
        await refreshTenants((result as AuthenticationResult).accessToken).catch(() => undefined);
      } catch (registrationError) {
        setError(
          registrationError instanceof Error
            ? registrationError.message
            : 'Registration failed.'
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
          throw new Error(result.message || 'Could not switch tenant.');
        }

        applyAuthentication(result as AuthenticationResult);
        await refreshTenants((result as AuthenticationResult).accessToken).catch(() => undefined);
        await refreshAuthStatus((result as AuthenticationResult).profile.tenantId);
      } catch (switchError) {
        setError(
          switchError instanceof Error
            ? switchError.message
            : 'Could not switch tenant.'
        );
        throw switchError;
      }
    },
    [apiFetch, applyAuthentication, refreshAuthStatus, refreshTenants]
  );

  const refreshProfile = useCallback(async () => {
    if (!accessToken) return;
    const response = await fetch(`${API_URL}/api/auth/me`, {
      headers: { Authorization: `Bearer ${accessToken}` },
    });
    if (!response.ok) {
      throw new Error('Could not refresh the profile.');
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
      if (document.visibilityState !== 'hidden') void reloadAccess();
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

  const logout = useCallback(async () => {
    if (accessToken) {
      await apiFetch('/api/auth/logout', { method: 'POST' }).catch(() => undefined);
    }
    sessionStorage.removeItem(TOKEN_KEY);
    sessionStorage.removeItem(TENANT_KEY);
    setProfile(null);
    setAccessToken(null);
    setAvailableTenants([]);
  }, [accessToken, apiFetch]);

  const value = useMemo(
    () => ({
      profile,
      accessToken,
      isLoading,
      authStatus,
      availableTenants,
      error,
      login,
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
