import { useCallback, useEffect, useState } from 'react';
import type { AccessProfileUsage } from '../../types';
import { useAccessProfilesApi } from './accessProfilesApi';
import type { UsageStatus } from './AccessProfileUsagePanel';

/** What references a profile (`GET .../usage`). Pass null for a profile that does not exist yet and nothing is requested. */
export function useAccessProfileUsage(profileId: string | null): {
  usage: AccessProfileUsage | null;
  status: UsageStatus;
  reload: () => void;
} {
  const api = useAccessProfilesApi();
  const [usage, setUsage] = useState<AccessProfileUsage | null>(null);
  const [status, setStatus] = useState<UsageStatus>(profileId ? 'loading' : 'ready');
  const [attempt, setAttempt] = useState(0);

  useEffect(() => {
    if (!profileId) {
      setUsage(null);
      setStatus('ready');
      return undefined;
    }
    const controller = new AbortController();
    setStatus('loading');
    api.usage(profileId, controller.signal)
      .then((loaded) => {
        if (controller.signal.aborted) return;
        setUsage(loaded);
        setStatus('ready');
      })
      .catch(() => {
        if (!controller.signal.aborted) setStatus('error');
      });
    return () => controller.abort();
  }, [api, attempt, profileId]);

  const reload = useCallback(() => setAttempt((value) => value + 1), []);
  return { usage, status, reload };
}
