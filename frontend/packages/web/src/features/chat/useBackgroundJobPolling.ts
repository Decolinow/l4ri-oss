import { useEffect, useMemo, useRef } from 'react';
import { AgentRunEvent, BackgroundJobState, ChatMessage } from '../../types';
import { normalizeAgentRunEvent } from '../../utils/normalizeRunEvent';

export const BACKGROUND_JOB_POLL_INTERVAL_MS = 5_000;

const openStates = new Set<BackgroundJobState>(['waiting_approval', 'queued', 'running']);

/**
 * A background action outlives the run that asked for it, so the run's live subscription has ended by the time the action moves.
 * While a card on screen is not finished, the run's events are read from its history and the card follows them.
 */
export function useBackgroundJobPolling(
  messages: ChatMessage[],
  apiFetch: (path: string, init?: RequestInit) => Promise<Response>,
  onEvent: (event: AgentRunEvent) => void,
  pollIntervalMs: number = BACKGROUND_JOB_POLL_INTERVAL_MS,
): void {
  // "runId:sequence before its oldest open card", as one string so that the timer restarts only when that changes.
  const watched = useMemo(() => messages.flatMap((message) => {
    const open = (message.timeline ?? []).filter((item) => item.job && openStates.has(item.job.state));
    return message.runId && open.length
      ? [`${message.runId}:${Math.max(0, Math.min(...open.map((item) => item.sequence)) - 1)}`]
      : [];
  }).join('|'), [messages]);
  const cursorsRef = useRef(new Map<string, number>());
  const apiFetchRef = useRef(apiFetch);
  apiFetchRef.current = apiFetch;

  useEffect(() => {
    if (!watched) return undefined;
    let stopped = false;
    let inFlight = false;

    const poll = async () => {
      if (stopped || inFlight || document.visibilityState === 'hidden') return;
      inFlight = true;
      try {
        for (const entry of watched.split('|')) {
          const [runId, from] = entry.split(':');
          const after = cursorsRef.current.get(runId) ?? Number(from);
          const response = await apiFetchRef.current(`/api/lari/runs/${runId}/events?afterSequence=${after}`);
          if (stopped) return;
          if (!response.ok) continue;
          const events: unknown = await response.json();
          if (!Array.isArray(events) || stopped) continue;
          for (const payload of events) {
            const event = normalizeAgentRunEvent(payload);
            if (!event) continue;
            cursorsRef.current.set(runId, Math.max(cursorsRef.current.get(runId) ?? after, event.sequence));
            // Only the job's own events: the rest of the run is already on screen.
            if (String(event.type).startsWith('BackgroundAction')) onEvent(event);
          }
        }
      } catch {
        // The next tick tries again; a failed read never shows up in the chat.
      } finally {
        inFlight = false;
      }
    };

    const timer = window.setInterval(() => void poll(), pollIntervalMs);
    return () => {
      stopped = true;
      window.clearInterval(timer);
    };
  }, [watched, onEvent, pollIntervalMs]);
}
