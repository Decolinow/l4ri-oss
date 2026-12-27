import React, { useContext, useEffect, useState } from 'react';
import { authContextObject } from '../../app/authContextObject';
import { t } from '../../i18n';

type ApiFetch = (url: string) => Promise<Response>;

/** The memory a `delete_memory` call is about to forget, so it is never approved unseen. */
export function MemoryTarget({ memoryId }: { memoryId: string }) {
  const apiFetch = (useContext(authContextObject) as { apiFetch?: ApiFetch } | null)?.apiFetch;
  // undefined while loading, null when the text cannot be shown.
  const [text, setText] = useState<string | null | undefined>(undefined);
  const available = !!apiFetch;
  useEffect(() => {
    if (!apiFetch) return;
    let current = true;
    setText(undefined);
    void (async () => {
      try {
        const response = await apiFetch('/api/lari/memories');
        if (!response.ok) throw new Error(String(response.status));
        const entries = await response.json() as Array<{ id?: string; excerpt?: string }>;
        if (current) setText(entries.find((entry) => entry.id === memoryId)?.excerpt?.trim() || null);
      } catch {
        if (current) setText(null);
      }
    })();
    return () => { current = false; };
    // The fetch function changes identity with every token refresh; the memory asked about does not.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [available, memoryId]);

  if (!available || text === undefined) return <p className="approval__hint">{t('Loading the memory…')}</p>;
  return text === null
    ? <p className="approval__error" role="alert">{t('The text of this memory could not be shown. Deny it if you are not sure what it is.')}</p>
    : <div className="approval__hint"><strong>{t('What will be forgotten')}</strong><blockquote>{text}</blockquote></div>;
}
