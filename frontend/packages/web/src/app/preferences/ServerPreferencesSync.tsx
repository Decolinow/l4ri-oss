import { useEffect, useRef, useState } from 'react';
import { useAuth } from '../AuthContext';
import { useOptionalLariTheme } from '../../design-system/theme/LariThemeProvider';
import {
  DEFAULT_PREFERENCES,
  updatePreferences,
  useUserPreferences,
} from './userPreferences';
import {
  SERVER_PREFERENCES_PATH,
  documentSignature,
  fromServerDocument,
  isRouteUnavailable,
  setPreferencesSyncStatus,
  toServerDocument,
} from './serverPreferences';

/** How long a change waits for further changes before it is sent, so a burst of clicks is one request. */
export const PREFERENCES_SYNC_DEBOUNCE_MS = 800;

/**
 * Keeps the preferences of the signed-in user on the server, so they follow the user across browsers
 * The local store stays the first-paint and offline cache:
 *
 * - after sign-in (and after a tenant switch) the server document is read and merged over the local values: the server wins;
 * - when the server has nothing yet, the local choices that differ from the defaults are saved as the first document;
 * - every later change is sent after a short debounce, as the whole document (last write wins);
 * - a host without the route (404, 405 or 501) keeps the preferences in this browser only, and the Preferences screen says so.
 *
 * It renders nothing and must sit inside the authentication and theme providers.
 */
export function ServerPreferencesSync() {
  const { profile, apiFetch } = useAuth();
  const theme = useOptionalLariTheme();
  const [preferences] = useUserPreferences();
  const [ready, setReady] = useState(false);

  const apiFetchRef = useRef(apiFetch);
  apiFetchRef.current = apiFetch;
  const themeRef = useRef(theme);
  themeRef.current = theme;
  const preferencesRef = useRef(preferences);
  preferencesRef.current = preferences;
  const lastSynced = useRef<string | null>(null);

  const identity = profile ? `${profile.tenantId}:${profile.userId}` : null;
  const themePreference = theme?.preference ?? 'system';

  // Read and merge the server document whenever the signed-in user (or the tenant) changes.
  useEffect(() => {
    setReady(false);
    lastSynced.current = null;
    if (!identity) {
      setPreferencesSyncStatus('local');
      return undefined;
    }

    let cancelled = false;
    setPreferencesSyncStatus('syncing');
    (async () => {
      try {
        const response = await apiFetchRef.current(SERVER_PREFERENCES_PATH);
        if (cancelled) return;
        if (isRouteUnavailable(response.status)) {
          setPreferencesSyncStatus('unavailable');
          return;
        }
        if (!response.ok) {
          setPreferencesSyncStatus('error');
          return;
        }

        const body = (await response.json().catch(() => ({}))) as { preferences?: unknown };
        if (cancelled) return;
        const { theme: serverTheme, ...serverPreferences } = fromServerDocument(body.preferences);
        const hasServerDocument = serverTheme !== undefined || Object.keys(serverPreferences).length > 0;
        if (hasServerDocument) {
          updatePreferences(serverPreferences);
          if (serverTheme !== undefined) themeRef.current?.setPreference(serverTheme);
          // What the state will be once the merge is applied: nothing to send until the user changes something.
          lastSynced.current = documentSignature({
            ...toServerDocument(preferencesRef.current, themeRef.current?.preference ?? 'system'),
            ...fromServerDocument(body.preferences) as Record<string, string>,
          });
        } else {
          // Nothing stored yet: local choices that differ from the defaults become the first document.
          lastSynced.current = documentSignature(toServerDocument(DEFAULT_PREFERENCES, 'system'));
        }
        setPreferencesSyncStatus('synced');
        setReady(true);
      } catch {
        if (!cancelled) setPreferencesSyncStatus('error');
      }
    })();

    return () => {
      cancelled = true;
    };
  }, [identity]);

  // Send a change after the debounce.
  useEffect(() => {
    if (!ready || !identity) return undefined;
    const document = toServerDocument(preferences, themePreference);
    const signature = documentSignature(document);
    if (signature === lastSynced.current) return undefined;

    let cancelled = false;
    const timer = window.setTimeout(async () => {
      setPreferencesSyncStatus('syncing');
      try {
        const response = await apiFetchRef.current(SERVER_PREFERENCES_PATH, {
          method: 'PUT',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({ preferences: document }),
        });
        if (cancelled) return;
        if (isRouteUnavailable(response.status)) {
          setPreferencesSyncStatus('unavailable');
          setReady(false);
        } else if (response.ok) {
          lastSynced.current = signature;
          setPreferencesSyncStatus('synced');
        } else {
          setPreferencesSyncStatus('error');
        }
      } catch {
        if (!cancelled) setPreferencesSyncStatus('error');
      }
    }, PREFERENCES_SYNC_DEBOUNCE_MS);

    return () => {
      cancelled = true;
      window.clearTimeout(timer);
    };
  }, [ready, identity, preferences, themePreference]);

  return null;
}
