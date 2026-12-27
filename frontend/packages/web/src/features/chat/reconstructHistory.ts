import { AgentRunEvent, AgentRunEventType, ChatMessage } from '../../types';
import { reduceRunEvent } from './runEventReducer';
import { normalizeAgentRunEvent } from '../../utils/normalizeRunEvent';
import { getAgentRunEventIdentity } from '../../utils/runEventIdentity';
import { mediaTimelineItems, readMediaParts } from './media/mediaParts';

export interface RawHistoryMessage {
  id: string;
  role: 'user' | 'assistant' | 'system';
  content: string;
  createdAt: string;
  runId?: string;
  feedback?: 'up' | 'down' | null;
  attachments?: ChatMessage['attachments'];
  /** Set when the message was saved as a file; `content` is then the preview. */
  largeInput?: ChatMessage['largeInput'];
  /**
   * Media the message carries (an array or a JSON string), or the same under `metadata.mediaParts`. Optional: a host that
   * does not store media sends neither. See `readMediaParts`.
   */
  mediaParts?: unknown;
  metadata?: Record<string, unknown> | null;
  /** The message's cursor in its conversation (`GET .../history?after=` and the session channel). An order, not a count. */
  sequence?: number;
  /** Set on a message a host module published into the conversation: the job id it answers. */
  correlationId?: string;
  /** Set on a spoken message (see `VoiceNote.origin`). */
  inputOrigin?: number | null;
  /** The kept recording of a spoken message. */
  voiceAudioId?: string | null;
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

  // Messages that carry media. They must stay visible even when a run's replay would otherwise absorb them.
  const mediaByMessage = new Map(rawMessages.map((raw) => [raw.id, readMediaParts(raw)] as const));
  const withMedia = (message: ChatMessage): ChatMessage => {
    const parts = mediaByMessage.get(message.id) ?? [];
    if (!parts.length) return message;
    const timeline = message.timeline ?? [];
    const lastSequence = timeline.reduce((highest, item) => Math.max(highest, item.sequence), -1);
    // An assistant message shown through its timeline would lose its text, so the text becomes the first item.
    const text = message.role === 'assistant' && !timeline.length && message.content
      ? [{ id: `${message.id}-content`, kind: 'content' as const, sequence: 0, content: message.content }]
      : [];
    const start = text.length ? 0 : lastSequence;
    return { ...message, timeline: [...timeline, ...text, ...mediaTimelineItems(parts, start, message.id)] };
  };

  const reconstructed = rawMessages.map((raw, index) => {
    const base: ChatMessage = {
      id: raw.id,
      role: raw.role,
      content: raw.content,
      createdAt: raw.createdAt,
      runId: raw.runId,
      ...(raw.correlationId ? { correlationId: raw.correlationId } : {}),
      feedback: raw.feedback,
      attachments: raw.attachments,
      ...(raw.largeInput ? { largeInput: raw.largeInput } : {}),
      ...(raw.inputOrigin ? { voice: { origin: raw.inputOrigin, audioMediaId: raw.voiceAudioId ?? undefined } } : {}),
      toolCalls: [],
      timeline: [],
    };

    if (raw.role !== 'assistant' || !raw.runId) return withMedia(base);

    const runEvents = eventsByRunId.get(raw.runId);
    if (!runEvents?.length) return withMedia(base);

    // Earlier messages of the run are decided below, once the carrier is known.
    if (lastAssistantIndexByRun.get(raw.runId) !== index) return withMedia(base);

    const replayed = runEvents.reduce(reduceRunEvent, base);
    return withMedia({ ...replayed, content: raw.content });
  });

  // An earlier message of a replayed run is folded into the carrier only when
  // the replay already shows everything it said: it has no text, or its text is
  // in the carrier's timeline. Anything else stays visible instead of being lost.
  const kept = reconstructed.filter((_message, index) => {
    const raw = rawMessages[index];
    if (raw.role !== 'assistant' || !raw.runId || !eventsByRunId.get(raw.runId)?.length) return true;
    if (mediaByMessage.get(raw.id)?.length) return true;
    const carrierIndex = lastAssistantIndexByRun.get(raw.runId);
    if (carrierIndex === undefined || carrierIndex === index) return true;
    const text = collapse(raw.content);
    return text.length > 0 && !replayedText(reconstructed[carrierIndex]).includes(text);
  });

  // A run that ended without an answer saved no assistant message, only the question it was given. Its events still say how it
  // ended, so the turn is shown with its reason instead of disappearing on reload.
  const answered = kept.flatMap((message) => {
    if (message.role !== 'user' || !message.runId || lastAssistantIndexByRun.has(message.runId)) return [message];
    const runEvents = eventsByRunId.get(message.runId);
    if (!runEvents?.some((event) => endedWithoutAnswer.has(event.type) && event.runId === message.runId && !event.sourceRunId)) {
      return [message];
    }
    const turn: ChatMessage = {
      id: `run-${message.runId}`, role: 'assistant', content: '', runId: message.runId, toolCalls: [], timeline: [],
    };
    return [message, runEvents.reduce(reduceRunEvent, turn)];
  });

  // Retry replaces a failed turn on screen; the history keeps both, so the replaced one is left out here as well.
  const replaced = new Set<string>();
  answered.forEach((message, index) => {
    const turn = answered[index + 1];
    const again = answered[index + 2];
    if (message.role === 'user' && turn?.role === 'assistant' && turn.status === 'failed' && !turn.toolCalls?.length
      && again?.role === 'user' && questionKey(again) === questionKey(message)) {
      replaced.add(message.id);
      replaced.add(turn.id);
    }
  });
  return answered.filter((message) => !replaced.has(message.id));
}

const endedWithoutAnswer = new Set<AgentRunEventType>([
  AgentRunEventType.RunFailed,
  AgentRunEventType.RunCancelled,
  AgentRunEventType.BudgetExceeded,
  AgentRunEventType.ContextLimitExceeded,
]);

const questionKey = (message: ChatMessage): string => JSON.stringify([
  message.content,
  message.largeInput?.characters ?? null,
  (message.attachments ?? []).map((file) => file.fileName),
]);
