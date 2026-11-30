import { useCallback, useEffect, useState } from 'react';
import type { AccessProfile, AccessProfileLimits } from '../../types';
import { useAccessProfilesApi } from './accessProfilesApi';
import { sortProfiles } from './accessCatalog';

const DEFAULT_LIMITS: AccessProfileLimits = { maxProfiles: 100, maxPerUser: 10 };

export interface AccessProfilesState {
  /** Built-in profiles first, then custom ones by name. Empty until loaded. */
  profiles: AccessProfile[];
  limits: AccessProfileLimits;
  isLoading: boolean;
  /** The failure of the last load, or null. */
  error: unknown;
  /** Loads the list again (after a save, or the Retry of an error state). */
  reload: () => Promise<void>;
}

/**
 * The access profiles of the tenant (`GET /api/admin/access-profiles`). The list needs the permission to manage users and
 * access profiles, so a screen passes `enabled: false` when the person lacks it and nothing is requested.
 */
export function useAccessProfiles(enabled = true): AccessProfilesState {
  const api = useAccessProfilesApi();
  const [profiles, setProfiles] = useState<AccessProfile[]>([]);
  const [limits, setLimits] = useState<AccessProfileLimits>(DEFAULT_LIMITS);
  const [isLoading, setIsLoading] = useState(enabled);
  const [error, setError] = useState<unknown>(null);

  const load = useCallback(async (signal?: AbortSignal) => {
    setIsLoading(true);
    setError(null);
    try {
      const list = await api.list(signal);
      if (signal?.aborted) return;
      setProfiles(sortProfiles(list.items ?? []));
      if (list.limits) setLimits(list.limits);
    } catch (loadError) {
      if (!signal?.aborted) setError(loadError);
    } finally {
      if (!signal?.aborted) setIsLoading(false);
    }
  }, [api]);

  useEffect(() => {
    if (!enabled) {
      setIsLoading(false);
      return undefined;
    }
    const controller = new AbortController();
    void load(controller.signal);
    return () => controller.abort();
  }, [enabled, load]);

  const reload = useCallback(() => load(), [load]);
  return { profiles, limits, isLoading, error, reload };
}
