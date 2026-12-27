import { useEffect, useState } from 'react';
import { PERMISSIONS, holdsPermission } from '../../features/admin/adminPermissions';

/** Set in the host context when this installation can link voices to people. */
export const VOICE_LINKING_FLAG = 'alexa.voiceLinking';

/**
 * Asks once whether voice linking is on, for someone whose Alexa entry depends on it. The server answers 204 while it is
 * off. Until it answers, and on any failure, it counts as off.
 */
export function useVoiceLinking(
  apiFetch: (path: string) => Promise<Response>,
  profile: { userId?: string; roles?: readonly string[]; permissions?: readonly string[] } | null | undefined,
): boolean {
  const [on, setOn] = useState(false);
  const asks = !!profile
    && holdsPermission(profile.roles, profile.permissions, 'lari.tools.execute')
    && !holdsPermission(profile.roles, profile.permissions, PERMISSIONS.channelsManage);
  const userId = profile?.userId;

  useEffect(() => {
    setOn(false);
    if (!asks) return undefined;
    let current = true;
    Promise.resolve(apiFetch('/api/me/alexa/voice-links')).then(
      (response) => { if (current) setOn(response?.status === 200); },
      () => undefined,
    );
    return () => { current = false; };
  }, [apiFetch, asks, userId]);

  return on;
}
