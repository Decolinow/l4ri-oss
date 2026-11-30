import { useCallback, useEffect, useMemo, useState } from 'react';
import { useAuth } from '../../app/AuthContext';
import type { PermissionCatalogEntry, PermissionCatalogue } from '../../types';
import { useAccessProfilesApi } from './accessProfilesApi';
import { catalogueLabel, indexCatalogue } from './accessCatalog';

/**
 * The permission catalogue of `GET /api/admin/permissions`, loaded once per session and tenant and again when the signed-in
 * person's own access changes (the `grantable` flags depend on what they hold, so the cache key carries their permissions).
 * It is the single source of ids, labels, descriptions and areas: the console has no list of its own.
 */
const cache = new Map<string, PermissionCatalogue>();
const inFlight = new Map<string, Promise<PermissionCatalogue>>();

/** Forgets what was loaded. Tests call it between cases; the app never needs it (the key changes with the session). */
export function resetAccessCatalogCache(): void {
  cache.clear();
  inFlight.clear();
}

export interface AccessCatalogState {
  catalogue: PermissionCatalogue | null;
  isLoading: boolean;
  error: unknown;
  reload: () => void;
  index: ReadonlyMap<string, PermissionCatalogEntry>;
  /** The catalogue's label for an id, or the fallback reading of the id (`permissionLabel`) when the host does not list it. */
  labelFor: (id: string) => string;
  /** True when the catalogue lists the id (false while it is loading). */
  isKnown: (id: string) => boolean;
}

export function useAccessCatalog(enabled = true): AccessCatalogState {
  const api = useAccessProfilesApi();
  const { profile, accessToken } = useAuth();
  const cacheKey = useMemo(
    () => [
      accessToken ?? '',
      profile?.tenantId ?? '',
      profile?.userId ?? '',
      [...(profile?.permissions ?? [])].map((value) => value.toLowerCase()).sort().join(','),
    ].join('|'),
    [accessToken, profile?.permissions, profile?.tenantId, profile?.userId],
  );
  const [catalogue, setCatalogue] = useState<PermissionCatalogue | null>(() => cache.get(cacheKey) ?? null);
  const [error, setError] = useState<unknown>(null);
  const [isLoading, setIsLoading] = useState(enabled && !cache.has(cacheKey));
  const [attempt, setAttempt] = useState(0);

  useEffect(() => {
    if (!enabled) {
      setIsLoading(false);
      return undefined;
    }
    const cached = cache.get(cacheKey);
    if (cached && attempt === 0) {
      setCatalogue(cached);
      setIsLoading(false);
      return undefined;
    }
    let cancelled = false;
    setIsLoading(true);
    setError(null);
    let request = inFlight.get(cacheKey);
    if (!request || attempt > 0) {
      request = api.catalogue();
      inFlight.set(cacheKey, request);
    }
    request
      .then((loaded) => {
        cache.set(cacheKey, loaded);
        if (!cancelled) setCatalogue(loaded);
      })
      .catch((loadError) => {
        if (!cancelled) setError(loadError);
      })
      .finally(() => {
        if (inFlight.get(cacheKey) === request) inFlight.delete(cacheKey);
        if (!cancelled) setIsLoading(false);
      });
    return () => { cancelled = true; };
  }, [api, attempt, cacheKey, enabled]);

  const index = useMemo(() => indexCatalogue(catalogue), [catalogue]);
  const labelFor = useCallback((id: string) => catalogueLabel(index, id), [index]);
  const isKnown = useCallback((id: string) => index.has(id.trim().toLowerCase()), [index]);
  const reload = useCallback(() => {
    cache.delete(cacheKey);
    setAttempt((value) => value + 1);
  }, [cacheKey]);

  return { catalogue, isLoading, error, reload, index, labelFor, isKnown };
}
