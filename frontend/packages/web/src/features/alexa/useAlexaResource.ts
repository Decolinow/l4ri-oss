import { useCallback, useEffect, useState } from 'react';
import { useAuth } from '../../app/AuthContext';

/** `off` is a server with the feature off (204) or without the route: the part of the page it feeds says so or is left out. */
export type AlexaState<T> = { status: 'loading' | 'off' | 'failed' } | { status: 'ready'; data: T };

export function useAlexaResource<T>(path: string, enabled = true) {
  const { apiFetch } = useAuth();
  const [state, setState] = useState<AlexaState<T>>({ status: 'loading' });

  const load = useCallback(async () => {
    try {
      const response = await apiFetch(path);
      if ([204, 404, 405, 501].includes(response.status)) setState({ status: 'off' });
      else if (!response.ok) setState({ status: 'failed' });
      else setState({ status: 'ready', data: (await response.json()) as T });
    } catch {
      setState({ status: 'failed' });
    }
  }, [apiFetch, path]);

  useEffect(() => { if (enabled) void load(); }, [enabled, load]);

  return { state, reload: load };
}
