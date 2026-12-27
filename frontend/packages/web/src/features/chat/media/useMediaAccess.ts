import { useCallback, useEffect, useRef, useState } from 'react';
import { MediaAccessClient, MediaAccessError, MediaDisposition, resolveMediaUrl } from './mediaClient';

/** `error` is a failed grant; `unplayable` is a granted access whose element failed twice (for example an unsupported codec), so the file itself is fine. */
export type MediaAccessPhase = 'loading' | 'ready' | 'expired' | 'deleted' | 'error' | 'unplayable';

export interface MediaAccessState {
  phase: MediaAccessPhase;
  /** The URL to give to the element; set when `phase` is `ready`. */
  url?: string;
}

/** How long a grant may take before the viewer gives up and offers Retry: an unresponsive server never settles the request. */
export const MEDIA_ACCESS_TIMEOUT_MS = 30_000;

/**
 * Asks the client for a short access to one media file and keeps the answer. Nothing is requested while `enabled` is false.
 * `elementFailed` is for the element that loaded the URL: the access is short-lived, so the first failure asks for a new one
 * and only a second failure in a row ends in `unplayable`, which keeps the URL so the file can still be downloaded. `reload` is the user's Retry.
 */
export function useMediaAccess(
  client: MediaAccessClient | null,
  mediaId: string,
  enabled: boolean,
  disposition: MediaDisposition = 'inline',
) {
  const [state, setState] = useState<MediaAccessState>({ phase: 'loading' });
  const [attempt, setAttempt] = useState(0);
  const retriedRef = useRef(false);

  useEffect(() => {
    if (!enabled) return undefined;
    if (!client) {
      setState({ phase: 'error' });
      return undefined;
    }
    const controller = new AbortController();
    setState({ phase: 'loading' });
    const timeout = setTimeout(() => {
      controller.abort();
      setState({ phase: 'error' });
    }, MEDIA_ACCESS_TIMEOUT_MS);
    client.requestAccess(mediaId, disposition, controller.signal).then(
      (access) => {
        if (controller.signal.aborted) return;
        clearTimeout(timeout);
        const url = resolveMediaUrl(access.url);
        setState(url ? { phase: 'ready', url } : { phase: 'error' });
      },
      (error: unknown) => {
        if (controller.signal.aborted) return;
        clearTimeout(timeout);
        const reason = error instanceof MediaAccessError ? error.reason : 'error';
        setState({ phase: reason });
      },
    );
    return () => {
      clearTimeout(timeout);
      controller.abort();
    };
  }, [client, mediaId, enabled, disposition, attempt]);

  useEffect(() => { retriedRef.current = false; }, [mediaId]);

  const reload = useCallback(() => {
    retriedRef.current = false;
    setAttempt((value) => value + 1);
  }, []);

  const elementFailed = useCallback(() => {
    if (retriedRef.current) {
      setState((current) => ({ phase: 'unplayable', url: current.url }));
      return;
    }
    retriedRef.current = true;
    setAttempt((value) => value + 1);
  }, []);

  const elementLoaded = useCallback(() => { retriedRef.current = false; }, []);

  return { ...state, reload, elementFailed, elementLoaded };
}
