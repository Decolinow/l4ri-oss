import { AgentRunEvent } from '../types/chat';

/**
 * Returns a stable identity for one event delivery.
 *
 * EventId is the authoritative key. The fallback keeps older servers and
 * unit-test fixtures safe while still distinguishing projected child events
 * that share a root sequence space.
 */
export const getAgentRunEventIdentity = (event: AgentRunEvent): string => {
  if (event.eventId) return event.eventId;

  let data = '';
  try {
    data = JSON.stringify(event.data ?? null);
  } catch {
    data = String(event.data ?? '');
  }

  return [
    event.runId,
    event.sourceRunId ?? '',
    event.sequence,
    event.type,
    event.message,
    data,
  ].join('\u001f');
};
