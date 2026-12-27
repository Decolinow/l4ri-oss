import { useCallback, useEffect, useState } from 'react';
import { message } from 'antd';
import { t } from '../../i18n';

const PATH = '/api/lari/memories/choices';

type ApiFetch = (url: string, init?: RequestInit) => Promise<Response>;

/**
 * Whether the open conversation is kept out of the memory. Asked only when the menu opens; null (nothing offered) until
 * the server answers, and on a server without the choice.
 */
export function useConversationMemory(apiFetch: ApiFetch, sessionId: string | null) {
  const [excluded, setExcluded] = useState<boolean | null>(null);
  useEffect(() => { setExcluded(null); }, [sessionId]);

  const refresh = useCallback(async () => {
    if (!sessionId) return;
    try {
      const response = await apiFetch(`${PATH}?sessionId=${encodeURIComponent(sessionId)}`);
      if (!response.ok) return;
      const body = (await response.json()) as { excluded?: unknown };
      if (typeof body.excluded === 'boolean') setExcluded(body.excluded);
    } catch {
      // The choice is not offered.
    }
  }, [apiFetch, sessionId]);

  const toggle = useCallback(async () => {
    if (!sessionId || excluded === null) return;
    try {
      const response = await apiFetch(PATH, {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ sessionId, excluded: !excluded }),
      });
      if (!response.ok) throw new Error(String(response.status));
      setExcluded(!excluded);
      void message.success(excluded
        ? t('This conversation can be remembered again.')
        : t('Nothing more from this conversation is remembered. What already was stays in Preferences.'));
    } catch {
      void message.error(t('Could not save your choices. Try again.'));
    }
  }, [apiFetch, sessionId, excluded]);

  return { excluded, refresh, toggle };
}
