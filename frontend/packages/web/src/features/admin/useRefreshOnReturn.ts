import { useEffect, useRef, useState } from 'react';
import { useAdminFormatters } from '../../hooks/useFormatters';
import { t } from '../../i18n';

/**
 * Reads a list again when the person comes back to the tab, instead of a "Refresh" button, and words when it was last read.
 * `items` is whatever a read replaces.
 */
export function useRefreshOnReturn(reload: () => unknown, items: unknown): string {
  const { formatTime } = useAdminFormatters();
  const latest = useRef(reload);
  latest.current = reload;
  const [readAt, setReadAt] = useState(() => new Date().toISOString());
  useEffect(() => { setReadAt(new Date().toISOString()); }, [items]);
  useEffect(() => {
    const onReturn = () => { if (document.visibilityState === 'visible') void latest.current(); };
    document.addEventListener('visibilitychange', onReturn);
    return () => document.removeEventListener('visibilitychange', onReturn);
  }, []);
  return t('Updated at {time}', { time: formatTime(readAt) });
}
