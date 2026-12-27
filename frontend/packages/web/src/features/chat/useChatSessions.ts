import { useCallback, useEffect, useRef, useState } from 'react';
import type { ChatSession } from '../../types';
import { t } from '../../i18n';

/** Where the next page of a list starts, or null when the response says the list is complete. */
const readNextOffset = (response: Response): string | null =>
  response.headers?.get?.('X-Lari-Has-More') === 'true' ? response.headers.get('X-Lari-Next-Offset') : null;

/** The conversation list of the chat: its pages, the archived view, the search text and renaming. */
export function useChatSessions(
  apiFetch: (path: string, init?: RequestInit) => Promise<Response>,
  tenantId: string | undefined,
) {
  const [sessions, setSessions] = useState<ChatSession[]>([]);
  // Where the next page of the conversation list starts, or null when the list is complete.
  const [sessionsNextOffset, setSessionsNextOffset] = useState<string | null>(null);
  const [showArchived, setShowArchived] = useState(false);
  const [isLoadingMoreSessions, setIsLoadingMoreSessions] = useState(false);
  const [isSessionsLoading, setIsSessionsLoading] = useState(true);
  const [sessionError, setSessionError] = useState<string | null>(null);
  const [sessionQuery, setSessionQuery] = useState('');
  const sessionsRequestRef = useRef<AbortController | null>(null);
  const sessionsRequestIdRef = useRef(0);
  const loadMoreSessions = async () => {
    if (!sessionsNextOffset || isLoadingMoreSessions) return;
    setIsLoadingMoreSessions(true);
    try {
      const archived = showArchived ? '&archived=true' : '';
      const response = await apiFetch(`/api/lari/Sessions?offset=${encodeURIComponent(sessionsNextOffset)}${archived}`);
      if (!response.ok) throw new Error(`Sessions request failed with status ${response.status}`);
      const more: ChatSession[] = await response.json();
      setSessions((current) => [...current, ...more.filter((item) => !current.some((known) => known.id === item.id))]);
      setSessionsNextOffset(readNextOffset(response));
    } catch (moreError) {
      console.error('Error fetching more sessions', moreError);
      setSessionError(t('Could not load more conversations. Please try again.'));
    } finally {
      setIsLoadingMoreSessions(false);
    }
  };

  const fetchSessions = useCallback(async () => {
    sessionsRequestRef.current?.abort();
    const controller = new AbortController();
    const requestId = sessionsRequestIdRef.current + 1;
    sessionsRequestIdRef.current = requestId;
    sessionsRequestRef.current = controller;
    setIsSessionsLoading(true);
    try {
      const response = await apiFetch(showArchived ? '/api/lari/Sessions?archived=true' : '/api/lari/Sessions', { signal: controller.signal });
      if (!response.ok) {
        throw new Error(`Sessions request failed with status ${response.status}`);
      }
      if (requestId === sessionsRequestIdRef.current && !controller.signal.aborted) {
        setSessions(await response.json());
        setSessionsNextOffset(readNextOffset(response));
        setSessionError(null);
      }
    } catch (requestError) {
      if (!controller.signal.aborted) {
        console.error('Error fetching sessions', requestError);
        setSessionError(t('Could not load your conversations. Please try again.'));
      }
    } finally {
      if (sessionsRequestRef.current === controller) {
        sessionsRequestRef.current = null;
        setIsSessionsLoading(false);
      }
    }
  }, [apiFetch, showArchived]);

  useEffect(() => {
    fetchSessions();
  }, [fetchSessions, tenantId]);

  const renameSession = async (id: string, name: string) => {
    const response = await apiFetch(`/api/lari/Sessions/${id}`, {
      method: 'PATCH',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ title: name }),
    });
    if (!response.ok) {
      const payload = await response.json().catch(() => null) as { message?: string } | null;
      throw new Error(payload?.message || (response.status === 404
        ? t('This conversation no longer exists.')
        : t('Could not rename this conversation ({status}).', { status: response.status })));
    }
    const renamed = await response.json().catch(() => null) as { title?: string | null } | null;
    setSessions((current) => current.map((session) => (
      session.id === id ? { ...session, title: renamed?.title ?? name } : session)));
  };

  /** Drops the answer of a list request still on its way: it belongs to a tenant that was left. */
  const discardSessionsRequest = useCallback(() => {
    sessionsRequestRef.current?.abort();
    sessionsRequestIdRef.current += 1;
  }, []);

  return {
    sessions, setSessions, sessionsNextOffset, showArchived, setShowArchived, isSessionsLoading, isLoadingMoreSessions,
    sessionQuery, setSessionQuery, sessionError, setSessionError, loadMoreSessions, fetchSessions, renameSession,
    discardSessionsRequest,
  };
}
