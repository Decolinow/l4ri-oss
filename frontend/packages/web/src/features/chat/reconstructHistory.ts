import { AgentRunEvent, ChatMessage } from '../../types';
import { reduceRunEvent } from './runEventReducer';
import { normalizeAgentRunEvent } from '../../utils/normalizeRunEvent';
import { getAgentRunEventIdentity } from '../../utils/runEventIdentity';

export interface RawHistoryMessage {
  id: string;
  role: 'user' | 'assistant' | 'system';
  content: string;
  createdAt: string;
  runId?: string;
  attachments?: ChatMessage['attachments'];
  /** Set when the message was saved as a file; `content` is then the preview. */
  largeInput?: ChatMessage['largeInput'];
}

/**
 * Rebuilds full ChatMessage state (toolCalls, nested delegation timeline)
 * for a reloaded session by folding GET .../history/events' AgentRunEvent[]
 * through the same reduceRunEvent reducer the live chat already uses.
 * This keeps the reload path aligned with live reducer behavior
 * to what was shown live, with zero duplicated projection logic: this is
 * the *only* place besides useLari's live SignalR handler that calls
 * reduceRunEvent.
 *
 * `content` on the returned message is always the raw history endpoint's
 * persisted text, never text re-derived from replaying events -- the two
 * paths are independent (ChatMessageRecord.Content vs. the event log) and
 * treating the persisted value as authoritative avoids any drift between
 * them showing up as a flickering/different final answer on reload.
 */
export function reconstructHistory(
  rawMessages: RawHistoryMessage[],
  events: AgentRunEvent[]
): ChatMessage[] {
  const eventsByRunId = new Map<string, AgentRunEvent[]>();
  const seenEventIds = new Set<string>();
  for (const payload of events) {
    const event = normalizeAgentRunEvent(payload);
    if (!event) continue;

    // The history endpoint can include the durable replay plus a projected
    // copy from the live stream. Keep one immutable event per identity before
    // folding, otherwise a valid one-character delta can be applied twice.
    const identity = getAgentRunEventIdentity(event);
    if (seenEventIds.has(identity)) continue;
    seenEventIds.add(identity);

    // Native delegated events carry the root correlation in rootRunId while
    // projected events already use the root as runId. Group both forms by
    // the same root so reload produces the same tree as the live stream.
    const rootRunId = event.rootRunId || event.runId;
    const list = eventsByRunId.get(rootRunId);
    if (list) list.push(event);
    else eventsByRunId.set(rootRunId, [event]);
  }
  eventsByRunId.forEach((list) => {
    list.sort((left, right) => left.sequence - right.sequence);
  });

  // A turn that calls tools is persisted as several assistant messages that
  // share one runId (the tool-round message, usually without text, and the
  // final reply), while the event log is keyed by run. Replaying the run onto
  // every one of them showed the activity card and the reply once per message.
  // The last assistant message of a run carries the whole replay.
  const lastAssistantIndexByRun = new Map<string, number>();
  rawMessages.forEach((raw, index) => {
    if (raw.role === 'assistant' && raw.runId) lastAssistantIndexByRun.set(raw.runId, index);
  });

  // Persisted text and text re-derived from streamed deltas can differ in
  // whitespace only (leading blanks, paragraph breaks), so compare collapsed.
  const collapse = (value: string): string => value.replace(/\s+/g, ' ').trim();
  const replayedText = (message: ChatMessage): string => collapse((message.timeline ?? [])
    .filter((item) => item.kind === 'content')
    .map((item) => item.content ?? '')
    .join('\n'));

  const reconstructed = rawMessages.map((raw, index) => {
    const base: ChatMessage = {
      id: raw.id,
      role: raw.role,
      content: raw.content,
      createdAt: raw.createdAt,
      runId: raw.runId,
      attachments: raw.attachments,
      ...(raw.largeInput ? { largeInput: raw.largeInput } : {}),
      toolCalls: [],
      timeline: [],
    };

    if (raw.role !== 'assistant' || !raw.runId) return base;

    const runEvents = eventsByRunId.get(raw.runId);
    if (!runEvents?.length) return base;

    // Earlier messages of the run are decided below, once the carrier is known.
    if (lastAssistantIndexByRun.get(raw.runId) !== index) return base;

    const replayed = runEvents.reduce(reduceRunEvent, base);
    return { ...replayed, content: raw.content };
  });

  // An earlier message of a replayed run is folded into the carrier only when
  // the replay already shows everything it said: it has no text, or its text is
  // in the carrier's timeline. Anything else stays visible instead of being lost.
  return reconstructed.filter((_message, index) => {
    const raw = rawMessages[index];
    if (raw.role !== 'assistant' || !raw.runId || !eventsByRunId.get(raw.runId)?.length) return true;
    const carrierIndex = lastAssistantIndexByRun.get(raw.runId);
    if (carrierIndex === undefined || carrierIndex === index) return true;
    const text = collapse(raw.content);
    return text.length > 0 && !replayedText(reconstructed[carrierIndex]).includes(text);
  });
}
