import { AgentRunEvent, AgentRunEventType, BackgroundJob, BackgroundJobState, ChatMessage, ChatTimelineItem, ToolCall } from '../../types';
import { agentDisplayName } from '../../utils/agentName';
import { mergeStreamingText } from '../../utils/formatting';
import { parseQuestionOutcome, parseQuestionStatus, parseUserQuestions, settleUserQuestion, updateQuestion } from './userQuestions';
import { t } from '../../i18n';
import { localizeRunStop } from '../../utils/runStopMessage';

type Timeline = ChatTimelineItem[];
type DelegationStatus = 'running' | 'completed' | 'failed' | 'rejected';

/** A failure of the model provider arrives in the provider's own words (English, with request ids), which help nobody in the chat. */
function providerRefused(event: AgentRunEvent): boolean {
  const kind = event.type === AgentRunEventType.RunFailed ? event.error?.kind : undefined;
  return kind === 'ProviderError' || kind === 'ModelUnavailable' || kind === 'RateLimited'
    || (kind === 'InvalidRequest' && /\bHTTP \d{3}\b/.test(event.message ?? ''));
}

const eventCorrelationIds = (event: AgentRunEvent): string[] => [
  event.runId,
  event.rootRunId,
  event.parentRunId,
  event.sourceRunId,
].filter((value): value is string => typeof value === 'string' && value.length > 0);

const timelineContainsRunId = (items: Timeline | undefined, ids: Set<string>): boolean =>
  items?.some((item) =>
    (item.runId !== undefined && ids.has(item.runId))
    || (item.children?.length ? timelineContainsRunId(item.children, ids) : false)
  ) === true;

/**
 * Returns true when an event belongs to this assistant message, including
 * native child-run events that carry rootRunId/parentRunId instead of the
 * projected root stream's sourceRunId. Events without any correlation id are
 * deliberately rejected here so malformed payloads cannot update every
 * message in the transcript.
 */
export const messageContainsRunEvent = (message: ChatMessage, event: AgentRunEvent): boolean => {
  // A reloaded prompt carries the run id too, and comes before the reply in the transcript.
  if (message.role === 'user') return false;

  const ids = new Set(eventCorrelationIds(event));
  if (ids.size === 0) return false;

  return (message.runId !== undefined && ids.has(message.runId))
    || message.toolCalls?.some((tool) => tool.runId !== undefined && ids.has(tool.runId)) === true
    || timelineContainsRunId(message.timeline, ids);
};

/**
 * SignalR normally delivers events in order, but reconnects and parallel tool
 * work can make a later sequence arrive first. Keep the original order as a
 * stable tie-breaker for events that share a sequence.
 */
export const sortTimelineItems = (items: Timeline): Timeline => items
  .map((item, index) => ({ item, index }))
  .sort((left, right) => left.item.sequence - right.item.sequence || left.index - right.index)
  .map(({ item }) => item);

/**
 * Render adjacent text segments as one card. The reducer keeps segments
 * separate when they arrive out of order, while the view still presents one
 * readable response/thinking block for each uninterrupted run of text.
 */
export const mergeAdjacentTimelineText = (items: Timeline): Timeline => {
  const merged: Timeline = [];
  for (const item of sortTimelineItems(items)) {
    const previous = merged[merged.length - 1];
    if (
      previous
      && previous.kind === item.kind
      && (item.kind === 'content' || item.kind === 'thinking')
      && item.content
    ) {
      merged[merged.length - 1] = {
        ...previous,
        content: mergeStreamingText(previous.content || '', item.content),
      };
    } else if ((item.kind === 'content' || item.kind === 'thinking') && item.content) {
      // Strip transport-only leading blank lines at the start of each text
      // block, including blocks that follow a tool card.
      merged.push({ ...item, content: mergeStreamingText('', item.content) });
    } else {
      merged.push(item);
    }
  }
  return merged;
};

const activityEventTypes = new Set<AgentRunEventType>([
  AgentRunEventType.RunCreated,
  AgentRunEventType.RunStarted,
  AgentRunEventType.AgentStarted,
  AgentRunEventType.ContextAssemblyStarted,
  AgentRunEventType.RetrievalCompleted,
  AgentRunEventType.ModelRequestStarted,
  AgentRunEventType.OutputCheckStarted,
  AgentRunEventType.OutcomeEvaluated,
  AgentRunEventType.ToolCallRequested,
  AgentRunEventType.SkillActivated,
  AgentRunEventType.SkillSearchPerformed,
  AgentRunEventType.ContextCompacted,
]);

// The runtime writes these two sentences in English and names the agent by its internal name, so the card says it itself.
const RUNTIME_LIFECYCLE_SENTENCE = /^Run (started|completed) for (agent )?'.*'( without tool execution)?\.$/;

const activityText = (message: string | null | undefined): string => {
  const content = message?.trim() ?? '';
  // The runtime's count of the tools the model asked for names internal tools; the tool cards say what is happening.
  if (/^Model requested \d+ tool calls?:/.test(content)) return t('Preparing the response.');
  const lifecycle = RUNTIME_LIFECYCLE_SENTENCE.exec(content);
  if (!lifecycle) return content;
  return lifecycle[1] === 'completed' ? t('Run completed') : t('Preparing the response.');
};

const updateActivity = (
  message: ChatMessage,
  event: AgentRunEvent,
  status: 'running' | 'completed' | 'failed' | 'cancelled' | 'rejected' = 'running'
): ChatMessage => {
  const content = activityText(event.message);
  const timeline = [...(message.timeline || [])];
  const activityIndex = timeline.findIndex((item) => item.kind === 'activity');
  const existingActivity = activityIndex >= 0 ? timeline[activityIndex] : undefined;
  const item: ChatTimelineItem = {
    id: existingActivity?.id || 'agent-activity',
    kind: 'activity',
    // Activity is one persistent status card. Anchor it at its first event so
    // RunCompleted/RunFailed does not move it below the final response.
    sequence: existingActivity ? Math.min(existingActivity.sequence, event.sequence) : event.sequence,
    content: content || existingActivity?.content || t('Preparing the response.'),
    status,
  };

  if (activityIndex >= 0) {
    timeline[activityIndex] = item;
  } else {
    timeline.push(item);
  }

  return { ...message, timeline };
};

/**
 * Recursively finds the `kind: 'delegation'` item whose `runId` matches
 * `targetRunId` at any nesting depth and replaces its `children` with
 * `updater(children)`. Returns `{ items, found }` so callers can fall back
 * to a top-level insertion when the delegation card hasn't arrived yet
 * (defense against out-of-order delivery -- DelegationStarted should
 * always precede anything the delegated agent does, but the UI must not
 * silently drop an event if it doesn't).
 */
const updateDelegationChildren = (
  items: Timeline,
  targetRunId: string,
  updater: (children: Timeline) => Timeline
): { items: Timeline; found: boolean } => {
  let found = false;
  const next = items.map((item) => {
    if (item.kind !== 'delegation') return item;
    if (item.runId === targetRunId) {
      found = true;
      return { ...item, children: updater(item.children || []) };
    }
    if (item.children?.length) {
      const nested = updateDelegationChildren(item.children, targetRunId, updater);
      if (nested.found) {
        found = true;
        return { ...item, children: nested.items };
      }
    }
    return item;
  });
  return { items: next, found };
};

/**
 * Recursively finds the `kind: 'delegation'` item itself (not its
 * children) whose `runId` matches `targetRunId`, at any nesting depth, and
 * replaces it with `updater(item)`. Companion to `updateDelegationChildren`
 * above: that one locates a *parent* slot to insert a new card into, this
 * one locates an *existing* card to update in place (e.g. streaming more
 * output text into an agent's own card, wherever in the tree it lives).
 */
const updateDelegationItem = (
  items: Timeline,
  targetRunId: string,
  updater: (item: ChatTimelineItem) => ChatTimelineItem
): { items: Timeline; found: boolean } => {
  let found = false;
  const next = items.map((item) => {
    if (item.kind === 'delegation' && item.runId === targetRunId) {
      found = true;
      return updater(item);
    }
    if (item.children?.length) {
      const nested = updateDelegationItem(item.children, targetRunId, updater);
      if (nested.found) {
        found = true;
        return { ...item, children: nested.items };
      }
    }
    return item;
  });
  return { items: next, found };
};

/** The summary line and the cut markers an approval request carries next to the arguments; what an earlier event of the call set is kept. */
const readApprovalArgumentFields = (data: Record<string, unknown> | undefined, existing: ToolCall | undefined) => {
  const summary = typeof data?.argumentsSummary === 'string' && data.argumentsSummary ? data.argumentsSummary : existing?.argumentsSummary;
  const fields = Array.isArray(data?.argumentsTruncatedFields)
    ? data.argumentsTruncatedFields.filter((path): path is string => typeof path === 'string' && path.trim() !== '')
    : existing?.argumentsTruncatedFields;
  const truncated = data?.argumentsTruncated === true || (fields?.length ?? 0) > 0 || existing?.argumentsTruncated === true;
  return {
    ...(summary ? { argumentsSummary: summary } : {}),
    ...(truncated ? { argumentsTruncated: true } : {}),
    ...(fields && fields.length > 0 ? { argumentsTruncatedFields: fields } : {}),
  };
};

const serializeToolValue = (value: unknown, fallback = '{}') => {
  if (value === undefined || value === null) return fallback;
  return typeof value === 'string' ? value : JSON.stringify(value, null, 2);
};

const normalizeRunId = (value: unknown): string | undefined => {
  if (typeof value === 'string') return value;
  if (!value || typeof value !== 'object') return undefined;

  const candidate = (value as { value?: unknown; Value?: unknown }).value
    ?? (value as { Value?: unknown }).Value;
  return typeof candidate === 'string' ? candidate : undefined;
};

// These helpers are pure: each returns a new timeline/message instead of
// mutating the one it was given. Streaming updates fire several times per
// event batch, and mutating a message object that's still referenced by an
// earlier React state snapshot corrupts that snapshot's rendered output —
// React expects state values to be immutable once committed.
const upsertToolInList = (
  list: Timeline,
  toolCallId: string,
  sequence: number,
  runId?: string
): Timeline => {
  const existing = list.find((item) => item.kind === 'tool' && item.toolCallId === toolCallId);
  return existing
    ? list.map((item) =>
        item === existing
          ? {
              ...item,
              sequence: Math.min(item.sequence, sequence),
              ...(runId && !item.runId ? { runId } : {}),
            }
          : item
      )
    : [...list, { id: `tool-${toolCallId}`, kind: 'tool' as const, sequence, toolCallId, runId }];
};

/**
 * `sourceRunId` set means this tool call was made by a delegated agent, not
 * the message's own top-level agent: nest it under that delegation card's
 * `children` instead of the flat top-level
 * timeline, so a subagent's tool calls read as belonging to that subagent
 * rather than as sibling cards indistinguishable from the root agent's own.
 */
const addToolToTimeline = (
  timeline: ChatMessage['timeline'],
  toolCallId: string,
  sequence: number,
  sourceRunId?: string
): NonNullable<ChatMessage['timeline']> => {
  const current = timeline || [];

  if (sourceRunId) {
    const { items, found } = updateDelegationChildren(
      current,
      sourceRunId,
      (children) => upsertToolInList(children, toolCallId, sequence, sourceRunId)
    );
    if (found) return items;
    // No delegation card yet. Create a lightweight placeholder so an
    // out-of-order child tool is already scoped to its agent; a later
    // DelegationStarted event upserts this same card with the real metadata.
    return [
      ...current,
      {
        id: `delegation-${sourceRunId}`,
        kind: 'delegation' as const,
        sequence,
        runId: sourceRunId,
        agentName: 'Delegated agent',
        status: 'running' as const,
        children: [
          {
            id: `tool-${toolCallId}`,
            kind: 'tool' as const,
            sequence,
            toolCallId,
            runId: sourceRunId,
          },
        ],
      },
    ];
  }

  return upsertToolInList(current, toolCallId, sequence, sourceRunId);
};

const getToolCallIdentity = (event: AgentRunEvent, data: any) => {
  const toolCallId = String(data?.toolCallId ?? '');
  const sourceRunId = normalizeRunId(event.sourceRunId);
  const eventRunId = normalizeRunId(event.runId) || '';
  const rootRunId = normalizeRunId(event.rootRunId);
  // A native child event can be delivered with runId=child and
  // rootRunId=root, without sourceRunId. Treat that child id like the
  // projected event's sourceRunId so its tool card remains nested.
  const childRunId = sourceRunId || (rootRunId && rootRunId !== eventRunId ? eventRunId : undefined);
  const runId = childRunId || eventRunId;

  // Child runs have their own sequence and tool-call ids. Namespace the UI
  // key while preserving the original id for approval API calls.
  return {
    id: childRunId ? `${childRunId}:${toolCallId}` : toolCallId,
    toolCallId,
    runId,
  };
};

const upsertToolCall = (message: ChatMessage, incoming: ToolCall, sourceRunId?: string): ChatMessage => {
  const toolCalls = message.toolCalls || [];
  const existing = toolCalls.find((toolCall) => toolCall.id === incoming.id);
  const keepTerminalState =
    incoming.status === 'executing'
    && existing
    && ['completed', 'failed', 'pending_approval', 'rejected', 'cancelled'].includes(existing.status);
  const merged = existing
    ? {
        ...existing,
        ...incoming,
        sequence: Math.min(existing.sequence, incoming.sequence),
        ...(keepTerminalState
          ? { status: existing.status, result: existing.result }
          : {}),
      }
    : incoming;

  const nextToolCalls = [
    ...toolCalls.filter((toolCall) => toolCall.id !== incoming.id),
    merged,
  ].sort((left, right) => left.sequence - right.sequence);

  return {
    ...message,
    toolCalls: nextToolCalls,
    timeline: addToolToTimeline(message.timeline, incoming.id, merged.sequence, sourceRunId),
  };
};

const appendContentToTimeline = (
  message: ChatMessage,
  value: unknown,
  sequence: number,
  kind: 'content' | 'thinking' = 'content'
): ChatMessage => {
  const chunk = typeof value === 'string' ? value : '';
  if (!chunk) return message;

  const timeline = [...(message.timeline || [])];
  const sameSequenceIndex = timeline.findIndex(
    (item) => item.kind === kind && item.sequence === sequence
  );
  const lastItem = timeline[timeline.length - 1];

  if (sameSequenceIndex >= 0) {
    const existing = timeline[sameSequenceIndex];
    const normalizedChunk = chunk.trimStart();
    // A duplicate delivery with the same sequence is the same event. If its
    // text is already contained in the segment, do not append it again. A
    // longer cumulative snapshot is still allowed through the normal merge.
    if (
      normalizedChunk
      && existing.content
      && existing.content.includes(normalizedChunk)
      && !chunk.startsWith(existing.content)
    ) {
      return message;
    }
    timeline[sameSequenceIndex] = {
      ...existing,
      content: mergeStreamingText(existing.content || '', chunk),
    };
  } else if (lastItem?.kind === kind && sequence >= lastItem.sequence) {
    timeline[timeline.length - 1] = {
      ...lastItem,
      content: mergeStreamingText(lastItem.content || '', chunk),
    };
  } else {
    timeline.push({
      id: `${kind}-${sequence}`,
      kind,
      sequence,
      // Normalize only the first segment. Later segments retain their leading
      // spaces because they can be held while an earlier sequence is pending.
      content: timeline.some((item) => item.kind === kind)
        ? chunk
        : mergeStreamingText('', chunk),
    });
  }

  const orderedTimeline = sortTimelineItems(timeline);

  // Only 'content' items feed the flattened answer text — 'thinking' items
  // stream separately (see ReasoningDeltaProduced below) and must never leak
  // into the rendered final answer, copy-to-clipboard, or persisted content.
  const content = orderedTimeline
    .filter((item) => item.kind === 'content' && item.content)
    .reduce((current, item, index) => (
      index === 0
        ? mergeStreamingText('', item.content!)
        : mergeStreamingText(current, item.content!)
    ), '');

  return { ...message, timeline: orderedTimeline, content };
};

/**
 * Keeps delegated output as sequence-aware child items while retaining the
 * aggregate `content` field for history compatibility. Rendering the
 * aggregate before `children` was the reason an agent answer could appear
 * before the tools that actually produced it.
 */
const appendDelegatedContentToItem = (
  item: ChatTimelineItem,
  cardRunId: string,
  sequence: number,
  chunk: string
): ChatTimelineItem => {
  if (!chunk) return item;

  let children = [...(item.children || [])];
  const contentChildren = children.filter((child) => child.kind === 'content');

  // Older/replayed state may only have the aggregate field. Seed one segment
  // so the next delta can still be placed relative to the child's tools.
  if (contentChildren.length === 0 && item.content) {
    children.push({
      id: `content-${cardRunId}-${item.sequence}`,
      kind: 'content',
      sequence: item.sequence,
      content: item.content,
    });
  }

  const sameSequenceIndex = children.findIndex(
    (child) => child.kind === 'content' && child.sequence === sequence
  );
  if (sameSequenceIndex >= 0) {
    const existing = children[sameSequenceIndex];
    const normalizedChunk = chunk.trimStart();
    if (
      normalizedChunk
      && existing.content
      && existing.content.includes(normalizedChunk)
      && !chunk.startsWith(existing.content)
    ) {
      return item;
    }
    children[sameSequenceIndex] = {
      ...existing,
      content: mergeStreamingText(existing.content || '', chunk),
    };
    return {
      ...item,
      content: children
        .filter((child) => child.kind === 'content' && child.content)
        .sort((left, right) => left.sequence - right.sequence)
        .map((child) => child.content || '')
        .reduce((current, value, index) => (
          index === 0 ? mergeStreamingText('', value) : mergeStreamingText(current, value)
        ), ''),
      children,
    };
  }

  const ordered = children
    .map((child, index) => ({ child, index }))
    .sort((left, right) => left.child.sequence - right.child.sequence || left.index - right.index)
    .map(({ child }) => child);
  const previousContent = [...ordered]
    .reverse()
    .find((child) => child.kind === 'content' && child.sequence < sequence);
  const hasNonContentBetween = previousContent
    ? ordered.some(
        (child) => child.sequence > previousContent.sequence
          && child.sequence < sequence
          && child.kind !== 'content'
      )
    : false;

  if (previousContent && !hasNonContentBetween) {
    children = children.map((child) =>
      child.id === previousContent.id
        ? { ...child, content: mergeStreamingText(child.content || '', chunk) }
        : child
    );
  } else {
    children = [
      ...children,
      {
        id: `content-${cardRunId}-${sequence}`,
        kind: 'content' as const,
        sequence,
        content: chunk,
      },
    ];
  }

  const aggregate = children
    .filter((child) => child.kind === 'content' && child.content)
    .sort((left, right) => left.sequence - right.sequence)
    .map((child) => child.content)
    .join('');

  return { ...item, content: aggregate, children };
};

const upsertDelegationInList = (
  list: Timeline,
  childRunId: string | undefined,
  toolCallId: string | undefined,
  sequence: number,
  status: DelegationStatus,
  chunk: string,
  agentName: string | undefined
): Timeline => {
  const existingIndex = list.findIndex(
    (item) => item.kind === 'delegation'
      && ((childRunId && item.runId === childRunId)
        || (!childRunId && toolCallId && item.toolCallId === toolCallId))
  );

  if (existingIndex >= 0) {
    const existing = list[existingIndex];
    return list.map((item, index) =>
      index === existingIndex
        ? {
            ...existing,
            sequence: Math.min(existing.sequence, sequence),
            status: status === 'running' && existing.status && existing.status !== 'running'
              ? existing.status
              : status,
            ...(chunk ? { content: mergeStreamingText(existing.content || '', chunk) } : {}),
            ...(agentName
              ? {
                  agentName: !existing.agentName || existing.agentName === 'Delegated agent'
                    ? agentName
                    : existing.agentName,
                }
              : {}),
          }
        : item
    );
  }

  return [
    ...list,
    {
      id: `delegation-${childRunId || toolCallId || sequence}`,
      kind: 'delegation' as const,
      sequence,
      content: chunk || undefined,
      runId: childRunId,
      toolCallId,
      agentName: agentName || 'Delegated agent',
      status,
    },
  ];
};

/**
 * `sourceRunId` set means the delegation itself was started/completed *by*
 * a delegated agent -- a grandchild-or-deeper handoff --
 * so the new delegation card nests under the parent delegation's `children`
 * instead of the top-level timeline, keeping multi-level chains a real
 * tree instead of flattening every level into one list.
 */
const upsertDelegationTimeline = (
  message: ChatMessage,
  event: AgentRunEvent,
  sequence: number,
  status: DelegationStatus = 'running',
  content?: unknown,
  sourceRunId?: string
): ChatMessage => {
  const data = event.data || {};
  const childRunId = data.childRunId
    ? String(data.childRunId)
    : normalizeRunId(event.sourceRunId);
  const toolCallId = data.toolCallId ? String(data.toolCallId) : undefined;
  const chunk = typeof content === 'string' ? content : '';
  const agentName = data.targetAgentName || event.agentName;
  const current = message.timeline || [];

  if (sourceRunId) {
    const { items, found } = updateDelegationChildren(
      current,
      sourceRunId,
      (children) => upsertDelegationInList(children, childRunId, toolCallId, sequence, status, chunk, agentName)
    );
    if (found) return { ...message, timeline: items };
  }

  return {
    ...message,
    timeline: upsertDelegationInList(current, childRunId, toolCallId, sequence, status, chunk, agentName),
  };
};

/**
 * Streams more output text into `cardRunId`'s own delegation card, wherever
 * in the tree it currently lives (found via `updateDelegationItem` --
 * unlike `upsertDelegationTimeline`, this never changes *where* the card
 * lives, only its content: the card's position was already decided when
 * DelegationStarted created it). Falls back to creating a top-level card if
 * none exists yet (out-of-order delivery), so content is never silently
 * dropped.
 */
const appendToDelegationCard = (
  message: ChatMessage,
  cardRunId: string,
  sequence: number,
  content: unknown,
  agentName?: string
): ChatMessage => {
  const chunk = typeof content === 'string' ? content : '';
  const current = message.timeline || [];

  const { items, found } = updateDelegationItem(current, cardRunId, (item) => ({
    ...appendDelegatedContentToItem(item, cardRunId, sequence, chunk),
    sequence: Math.min(item.sequence, sequence),
    ...(agentName
      ? {
          agentName: !item.agentName || item.agentName === 'Delegated agent'
            ? agentName
            : item.agentName,
        }
      : {}),
  }));
  if (found) return { ...message, timeline: items };

  return {
    ...message,
    timeline: [
      ...current,
      {
        id: `delegation-${cardRunId}`,
        kind: 'delegation' as const,
        sequence,
        content: chunk ? mergeStreamingText('', chunk) : undefined,
        runId: cardRunId,
        agentName: agentName || 'Delegated agent',
        status: 'running' as const,
        children: chunk
          ? [{
              id: `content-${cardRunId}-${sequence}`,
              kind: 'content' as const,
              sequence,
              content: chunk,
            }]
          : undefined,
      },
    ],
  };
};

/**
 * Pure reducer: given the current assistant message and one SignalR run
 * event, returns the next message state. Does not handle RunCreated's
 * session-id side effect — that's not a message-content change and stays in
 * the caller, which has access to the session state/fetchSessions.
 */
/** Adds the documents of a `CitationsRecorded` event to the message, once each. */
const addCitedSources = (message: ChatMessage, event: AgentRunEvent): ChatMessage => {
  const citations: any[] = Array.isArray(event.data?.citations) ? event.data.citations : [];
  const sources = [...(message.ragSources ?? [])];
  citations.forEach((citation) => {
    const documentId = String(citation?.documentId ?? '');
    if (documentId && !sources.some((source) => source.documentId === documentId)) {
      sources.push({ documentId, title: String(citation.title ?? '') });
    }
  });
  return sources.length === (message.ragSources?.length ?? 0) ? message : { ...message, ragSources: sources };
};

const jobTerminalStates = new Set<BackgroundJobState>(['succeeded', 'failed', 'rejected', 'cancelled', 'expired']);

/** The state a `BackgroundAction*` event moves its job to; `null` for an event that is not one. */
const jobStateOfEvent = (event: AgentRunEvent): BackgroundJobState | null => {
  switch (event.type) {
    case AgentRunEventType.BackgroundActionRequested:
      // `status` is what the action was when recorded: a tool that needs approval waits, one that does not is queued at once.
      return String(event.data?.status ?? '').toLowerCase() === 'pendingapproval' || event.data?.requiresApproval === true
        ? 'waiting_approval'
        : 'queued';
    case AgentRunEventType.BackgroundActionApproved: return 'queued';
    case AgentRunEventType.BackgroundActionStarted:
    case AgentRunEventType.BackgroundActionProgress: return 'running';
    case AgentRunEventType.BackgroundActionSucceeded: return 'succeeded';
    case AgentRunEventType.BackgroundActionFailed: return 'failed';
    case AgentRunEventType.BackgroundActionRejected: return 'rejected';
    case AgentRunEventType.BackgroundActionCancelled: return 'cancelled';
    case AgentRunEventType.BackgroundActionExpired: return 'expired';
    default: return null;
  }
};

const textOrUndefined = (value: unknown): string | undefined =>
  typeof value === 'string' && value.trim() ? value.trim() : undefined;

/**
 * Follows one background action as a single `job` card of the timeline, keyed by its action id: the card is created by the first
 * event of the action and updated by the next ones, whatever order they arrive in. A card that reached an end is never moved
 * back (a late progress event of a finished job is dropped), and a figure the tool reported stays when a later event carries none.
 */
const applyBackgroundJobEvent = (message: ChatMessage, event: AgentRunEvent): ChatMessage => {
  const state = jobStateOfEvent(event);
  const data = event.data || {};
  const actionId = textOrUndefined(data.actionId);
  if (!state || !actionId) return message;

  const timeline = [...(message.timeline || [])];
  const index = timeline.findIndex((item) => item.kind === 'job' && item.job?.actionId === actionId);
  const existing = index >= 0 ? timeline[index] : undefined;
  const previous = existing?.job;
  const keepsState = previous !== undefined && jobTerminalStates.has(previous.state) && !jobTerminalStates.has(state);

  const percent = typeof data.percent === 'number' && Number.isFinite(data.percent)
    ? Math.min(100, Math.max(0, Math.round(data.percent)))
    : previous?.percent;
  const job: BackgroundJob = {
    actionId,
    toolName: textOrUndefined(data.toolName) ?? previous?.toolName,
    state: keepsState ? previous.state : state,
    percent: state === 'succeeded' ? 100 : percent,
    message: keepsState
      ? previous.message
      : event.type === AgentRunEventType.BackgroundActionProgress
        ? textOrUndefined(data.message) ?? previous?.message
        : previous?.message,
    reason: keepsState
      ? previous.reason
      : textOrUndefined(data.error) ?? textOrUndefined(data.reason) ?? previous?.reason,
  };
  const item: ChatTimelineItem = {
    id: existing?.id ?? `job-${actionId}`,
    kind: 'job',
    sequence: existing ? Math.min(existing.sequence, event.sequence) : event.sequence,
    runId: existing?.runId ?? event.runId,
    job,
  };
  if (index >= 0) timeline[index] = item;
  else timeline.push(item);

  return { ...message, timeline: sortTimelineItems(timeline), createdAt: message.createdAt ?? event.timestamp };
};

const removeToolFromTimeline = (items: Timeline, toolCallId: string): Timeline => items
  .filter((item) => !(item.kind === 'tool' && item.toolCallId === toolCallId))
  .map((item) => (item.children?.length ? { ...item, children: removeToolFromTimeline(item.children, toolCallId) } : item));

const findQuestionItem = (message: ChatMessage, toolCallId: string): ChatTimelineItem | undefined =>
  message.timeline?.find((item) => item.kind === 'question' && item.toolCallId === toolCallId);

/** The result of the ask call is where the chosen answers are: the answered event carries only the status. */
const applyQuestionResult = (message: ChatMessage, toolCallId: string, result: unknown, isError: boolean): ChatMessage => {
  const outcome = parseQuestionOutcome(result);
  const status = outcome.status ?? (isError ? 'closed' : undefined);
  if (!status) return message;
  return updateQuestion(message, toolCallId, (question) => ({
    ...question,
    status,
    answers: outcome.answers ?? question.answers,
  }));
};

/**
 * Turns the ask call into its own top-level `question` card, also when a delegated agent asked, so it is never folded away
 * with the steps around it. A repeated event never reopens a question that was already closed.
 */
const addQuestion = (message: ChatMessage, event: AgentRunEvent, childRunId: string | undefined): ChatMessage => {
  const identity = getToolCallIdentity(event, event.data);
  const questions = parseUserQuestions(event.data?.questions);
  if (!identity.toolCallId || !questions.length || findQuestionItem(message, identity.id)) return message;

  const call = message.toolCalls?.find((tool) => tool.id === identity.id);
  const item: ChatTimelineItem = {
    id: `question-${identity.id}`,
    kind: 'question',
    sequence: event.sequence,
    toolCallId: identity.id,
    runId: identity.runId,
    question: {
      toolCallId: identity.toolCallId,
      runId: identity.runId,
      agentName: childRunId ? event.agentName : undefined,
      questions,
      expiresAt: typeof event.data?.expiresAt === 'string' ? event.data.expiresAt : undefined,
      askedSequence: event.sequence,
      status: 'pending',
    },
  };
  const next: ChatMessage = {
    ...message,
    toolCalls: message.toolCalls?.filter((tool) => tool.id !== identity.id),
    timeline: sortTimelineItems([...removeToolFromTimeline(message.timeline ?? [], identity.id), item]),
    createdAt: message.createdAt ?? event.timestamp,
  };
  return call && call.status !== 'executing'
    ? applyQuestionResult(next, identity.id, call.result, call.status === 'failed')
    : next;
};

const toolEventTypes = new Set<AgentRunEventType>([
  AgentRunEventType.ToolCallStarted,
  AgentRunEventType.ToolCallProgressed,
  AgentRunEventType.ToolCallCompleted,
]);

const closeQuestions = (message: ChatMessage): ChatMessage => (message.timeline ?? [])
  .filter((item) => item.kind === 'question')
  .reduce((current, item) => settleUserQuestion(current, item.toolCallId!, 'closed'), message);

/** The report that a delegated run paused (for an answer or an approval), which is not the end of the delegation. */
export const isPausedDelegation = (event: AgentRunEvent): boolean =>
  event.type === AgentRunEventType.DelegationCompleted
  && ['WaitingForInput', 'WaitingForApproval'].includes(String(event.data?.status));

const failRunningDelegations = (items: Timeline): Timeline => items.map((item) => (item.kind === 'delegation'
  ? {
      ...item,
      status: item.status === 'running' ? 'failed' as const : item.status,
      ...(item.children ? { children: failRunningDelegations(item.children) } : {}),
    }
  : item));

/**
 * A run that is over waits for nobody: a call of it that still reads as awaiting approval (its resolution was never received)
 * was not run. `runId` limits this to the calls of one delegated run.
 */
const settlePendingApprovals = (message: ChatMessage, runId?: string): ChatMessage => {
  const isStale = (call: ToolCall) => call.status === 'pending_approval' && (runId === undefined || call.runId === runId);
  if (!message.toolCalls?.some(isStale)) return message;
  return { ...message, toolCalls: message.toolCalls.map((call) => (isStale(call) ? { ...call, status: 'cancelled' as const } : call)) };
};

/** A run that ended without success takes the delegations it was still waiting on with it. */
const closeDelegations = (message: ChatMessage): ChatMessage => ({
  ...message,
  timeline: failRunningDelegations(message.timeline ?? []),
  toolCalls: message.toolCalls?.map((call) => (
    call.status === 'executing' && call.toolName.startsWith('delegate_to_') ? { ...call, status: 'failed' as const } : call
  )),
});

export function reduceRunEvent(message: ChatMessage, event: AgentRunEvent): ChatMessage {
  const eventRunId = normalizeRunId(event.runId) || '';
  const rootRunId = normalizeRunId(event.rootRunId);
  const sourceRunId = normalizeRunId(event.sourceRunId);
  const nativeChildRunId = rootRunId && rootRunId !== eventRunId ? eventRunId : undefined;
  const childRunId = sourceRunId || nativeChildRunId;
  const isProjectedChild = Boolean(childRunId);
  let next: ChatMessage = {
    ...message,
    // Projected child events are still part of the parent conversation. Keep
    // the parent run id so trace/cancel links never jump to a child run.
    runId: message.runId || rootRunId || eventRunId,
    agentName: message.agentName || event.agentName,
  };

  // Lifecycle events are intentionally rendered as operational progress, not
  // as model reasoning. The old reducer ignored these events, leaving the
  // user with an empty assistant bubble until a tool or output delta arrived.
  if (!isProjectedChild && activityEventTypes.has(event.type)) {
    next = updateActivity(next, event);
    next.createdAt ??= event.timestamp;
  }

  if (!isProjectedChild && event.type === AgentRunEventType.ContextCompacted && event.data?.historySummarized
    && !next.timeline?.some((item) => item.id === 'history-summarized')) {
    next = {
      ...next,
      timeline: [...(next.timeline ?? []), {
        id: 'history-summarized',
        kind: 'notice',
        sequence: event.sequence,
        content: t('Older messages in this conversation were summarized to fit the model\'s context window.'),
      }],
    };
  }

  const findExistingToolCall = (toolCallId: string) =>
    next.toolCalls?.find((toolCall) => toolCall.id === toolCallId);

  const delegationTool = (status: ToolCall['status'], result?: string): ToolCall => {
    const data = event.data || {};
    const toolCallId = String(data.toolCallId ?? `delegation-${event.sequence}`);
    return {
      id: childRunId ? `${childRunId}:${toolCallId}` : toolCallId,
      toolCallId,
      toolName: data.toolName
        || `delegate_to_${data.targetAgentName || data.targetAgentId || 'agent'}`,
      annotation: data.annotation
        || (data.targetAgentName ? t('Delegating to {agent}', { agent: agentDisplayName(String(data.targetAgentName)) }) : undefined),
      arguments: serializeToolValue({ task: data.task }),
      sequence: event.sequence,
      status,
      result,
      runId: childRunId || eventRunId,
      agentName: data.targetAgentName || event.agentName,
    };
  };

  if (toolEventTypes.has(event.type)) {
    const identity = getToolCallIdentity(event, event.data);
    if (findQuestionItem(next, identity.id)) {
      return event.type === AgentRunEventType.ToolCallCompleted
        ? applyQuestionResult(next, identity.id, event.data.result, event.data.isError === true)
        : next;
    }
  }

  switch (event.type) {
    case AgentRunEventType.UserQuestionAsked:
      next = addQuestion(next, event, childRunId);
      break;
    case AgentRunEventType.UserQuestionAnswered: {
      const status = parseQuestionStatus(event.data?.status);
      if (status) {
        const { id } = getToolCallIdentity(event, event.data);
        next = updateQuestion(next, id, (question) => (question.status === status ? question : { ...question, status }));
      }
      break;
    }
    case AgentRunEventType.OutputDeltaProduced:
      next = isProjectedChild
        ? appendToDelegationCard(
            next,
            childRunId!,
            event.sequence,
            event.data ?? event.message,
            event.agentName
          )
        : appendContentToTimeline(next, event.data ?? event.message, event.sequence);
      next.createdAt ??= event.timestamp;
      break;
    case AgentRunEventType.ReasoningDeltaProduced:
      // Child reasoning stays scoped to the delegation card. The current UI
      // intentionally does not expose internal reasoning, so only output
      // deltas are rendered there.
      if (!isProjectedChild) {
        next = appendContentToTimeline(
          next,
          event.data ?? event.message,
          event.sequence,
          'thinking'
        );
      }
      next.createdAt ??= event.timestamp;
      break;
    case AgentRunEventType.ToolCallRequested:
      // Informational only ("the model chose N tools this turn") -- no
      // per-tool identity to key a card on yet (ToolCallStarted carries
      // that). Previously unhandled entirely (fell through the switch as a
      // silent no-op); recorded here only insofar as it can bump
      // createdAt for a still-empty message, matching every other
      // lifecycle-only case below.
      next.createdAt ??= event.timestamp;
      break;
    case AgentRunEventType.ToolCallStarted:
      {
        const identity = getToolCallIdentity(event, event.data);
        next = upsertToolCall(next, {
        id: identity.id,
        toolCallId: identity.toolCallId,
        toolName: event.data.toolName,
        annotation: event.data.annotation,
        annotationText: event.data.annotationText || undefined,
        arguments: serializeToolValue(event.data.arguments),
        sequence: event.sequence,
        status: 'executing',
        runId: identity.runId,
        agentName: isProjectedChild ? event.agentName : undefined,
        }, isProjectedChild ? childRunId : undefined);
      }
      break;
    case AgentRunEventType.ToolCallProgressed:
      {
        // If this event arrives, refresh the existing tool card instead of
        // creating a second card for the same tool call.
        const identity = getToolCallIdentity(event, event.data);
        const existing = findExistingToolCall(identity.id);
        if (existing) {
          next = upsertToolCall(next, {
            ...existing,
            sequence: event.sequence,
            result: event.message || existing.result,
          }, isProjectedChild ? childRunId : undefined);
        }
      }
      break;
    case AgentRunEventType.ToolCallCompleted:
      {
        const identity = getToolCallIdentity(event, event.data);
        const existing = findExistingToolCall(identity.id);
        next = upsertToolCall(next, {
          id: identity.id,
          toolCallId: identity.toolCallId,
          toolName: existing?.toolName || event.data.toolName || 'Tool',
          annotation: existing?.annotation || event.data.annotation,
          annotationText: existing?.annotationText || event.data.annotationText || undefined,
          arguments: existing?.arguments || serializeToolValue(event.data.arguments),
          sequence: event.sequence,
          status: event.data.rejected === true ? 'rejected' : event.data.isError ? 'failed' : 'completed',
          // A background tool returns at once with an action id: say that instead of echoing the raw reply.
          result: typeof event.data.backgroundActionId === 'string' && event.data.backgroundActionId
            ? `${t('Requested as background action {id}', { id: String(event.data.backgroundActionId) })}${event.data.backgroundStatus ? ` (${event.data.backgroundStatus})` : ''}`
            : event.data.rejected === true
              ? textOrUndefined(event.data.reason) ?? ''
              : serializeToolValue(event.data.result, ''),
          runId: identity.runId,
          agentName: existing?.agentName || (isProjectedChild ? event.agentName : undefined),
        }, isProjectedChild ? childRunId : undefined);
      }
      break;
    case AgentRunEventType.ApprovalRequested:
      {
        const identity = getToolCallIdentity(event, event.data);
        const existing = findExistingToolCall(identity.id);
        next = upsertToolCall(next, {
          id: identity.id,
          toolCallId: identity.toolCallId,
          toolName: existing?.toolName || event.data.toolName || 'Tool',
          // A CLI approval carries a short summary of the operation instead of its arguments.
          annotation: existing?.annotation || event.data.annotation || event.data.summary,
          annotationText: existing?.annotationText || event.data.annotationText || undefined,
          arguments: existing?.arguments || serializeToolValue(event.data.arguments),
          ...readApprovalArgumentFields(event.data, existing),
          sequence: event.sequence,
          status: 'pending_approval',
          approvalRequirement: event.data.approvalRequirement || existing?.approvalRequirement,
          changes: event.data.changes || existing?.changes,
          preview: event.data.preview || existing?.preview,
          previewUnavailable: event.data.previewUnavailable === true || existing?.previewUnavailable,
          fromVoice: event.data.fromVoice === true || existing?.fromVoice,
          requesterMayApprove: event.data.requesterMayApprove === false ? false : existing?.requesterMayApprove,
          runId: identity.runId,
          agentName: existing?.agentName || (isProjectedChild ? event.agentName : undefined),
        }, isProjectedChild ? childRunId : undefined);
      }
      break;
    case AgentRunEventType.ApprovalDecided:
      {
        // The call stops waiting as soon as the person decides; its result arrives with ToolCallCompleted.
        const { id } = getToolCallIdentity(event, event.data);
        if (findExistingToolCall(id)?.status === 'pending_approval') {
          const status = event.data?.decision === 'rejected' ? 'rejected' as const : 'executing' as const;
          next = { ...next, toolCalls: next.toolCalls!.map((tool) => (tool.id === id ? { ...tool, status } : tool)) };
        }
      }
      break;
    case AgentRunEventType.ToolAuthorizationDenied:
      {
        const identity = getToolCallIdentity(event, event.data);
        next = upsertToolCall(next, {
          id: identity.id,
          toolCallId: identity.toolCallId,
          toolName: event.data.toolName || 'Tool',
          annotation: event.data.annotation,
          annotationText: event.data.annotationText || undefined,
          arguments: serializeToolValue(event.data.arguments),
          sequence: event.sequence,
          status: 'failed',
          result: event.data.reason || event.message,
          runId: identity.runId,
          agentName: event.data.targetAgentName
            || (isProjectedChild ? event.agentName : undefined),
        }, isProjectedChild ? childRunId : undefined);
      }
      break;
    case AgentRunEventType.DelegationStarted:
      next = upsertToolCall(next, delegationTool('executing'), isProjectedChild ? childRunId : undefined);
      next = upsertDelegationTimeline(next, event, event.sequence, 'running', undefined, isProjectedChild ? childRunId : undefined);
      break;
    case AgentRunEventType.DelegationCompleted: {
      const data = event.data || {};
      // A specialist that waits for the person has not finished: a later DelegationCompleted says how it ended.
      if (isPausedDelegation(event)) break;
      if (data.cutOff === true) next = { ...next, delegateCutOff: true };
      const delegatedRunId = data.childRunId ? String(data.childRunId) : undefined;
      // A specialist that stopped because the person refused one of its calls did not fail. A refusal does not always resolve
      // the call: one still waiting for the person when its specialist ends cancelled was refused too.
      const refused = data.status === 'Cancelled' && delegatedRunId !== undefined
        && next.toolCalls?.some((tool) => tool.runId === delegatedRunId
          && (tool.status === 'rejected' || tool.status === 'pending_approval')) === true;
      if (delegatedRunId) next = settlePendingApprovals(next, delegatedRunId);
      const status = refused
        ? 'rejected' as const
        : data.isError || ['Failed', 'Cancelled', 'TimedOut', 'Capped'].includes(String(data.status))
          ? 'failed' as const
          : 'completed' as const;
      next = upsertToolCall(
        next,
        delegationTool(status, event.message),
        isProjectedChild ? childRunId : undefined
      );
      next = upsertDelegationTimeline(next, event, event.sequence, status, undefined, isProjectedChild ? childRunId : undefined);
      break;
    }
    case AgentRunEventType.RunFailed:
    case AgentRunEventType.RunCancelled:
    case AgentRunEventType.BudgetExceeded:
    case AgentRunEventType.ContextLimitExceeded: {
      const reason = providerRefused(event)
        ? t('The AI provider could not answer. Try again in a moment; if it keeps happening, tell the technical team.')
        : localizeRunStop(event.message?.trim() ?? '') || event.message?.trim()
        || (event.type === AgentRunEventType.RunCancelled
          ? t('The run was cancelled.')
          : t('The run failed without a reason. Try again.'));
      if (!isProjectedChild) {
        // The activity card keeps the last lifecycle text ("Run started") unless the
        // terminal event replaces it, which left a failed run looking busy.
        next = updateActivity(
          next,
          { ...event, message: reason },
          event.type === AgentRunEventType.RunCancelled ? 'cancelled' : 'failed',
        );
        if (event.type !== AgentRunEventType.RunCancelled) {
          next = { ...next, status: 'failed', failureReason: reason };
          if (event.message?.trim().startsWith('brand_budget_exceeded:')) next = { ...next, spendCeilingReached: true };
          if (event.type === AgentRunEventType.RunFailed && event.data?.canContinue === true) {
            next = { ...next, canContinue: true };
          }
        }
      }
      next.createdAt ??= event.timestamp;
      if (!isProjectedChild) next = settlePendingApprovals(closeDelegations(closeQuestions(next)));
      if (!isProjectedChild && !next.content) {
        next = appendContentToTimeline(next, reason, event.sequence);
      }
      break;
    }
    case AgentRunEventType.RunCompleted:
      if (!isProjectedChild) {
        // A run that ended because the person refused a specialist's call did not "finish": the card says who stopped it, and
        // the refusal sentence stays in the answer only.
        const stoppedByPerson = next.timeline?.some((item) => item.kind === 'delegation' && item.status === 'rejected') === true;
        next = settlePendingApprovals(closeQuestions(stoppedByPerson
          ? updateActivity(next, { ...event, message: t('Nothing was run for the refused action.') }, 'rejected')
          : updateActivity(next, event, 'completed')));
        if (event.finishReason === 'length') next = { ...next, cutOff: true };
      }
      next.createdAt ??= event.timestamp;
      break;
    case AgentRunEventType.BackgroundActionRequested:
    case AgentRunEventType.BackgroundActionApproved:
    case AgentRunEventType.BackgroundActionRejected:
    case AgentRunEventType.BackgroundActionStarted:
    case AgentRunEventType.BackgroundActionProgress:
    case AgentRunEventType.BackgroundActionSucceeded:
    case AgentRunEventType.BackgroundActionFailed:
    case AgentRunEventType.BackgroundActionCancelled:
    case AgentRunEventType.BackgroundActionExpired:
      next = applyBackgroundJobEvent(next, event);
      break;
    case AgentRunEventType.BudgetAlert: {
      next.createdAt ??= event.timestamp;
      const warning = event.message?.trim();
      // The run goes on, so the warning sits next to the answer; a replay of the event adds it once.
      const id = `budget-alert-${event.sequence}`;
      if (!isProjectedChild && warning && !next.timeline?.some((item) => item.id === id)) {
        next = {
          ...next,
          timeline: [...(next.timeline ?? []), { id, kind: 'notice', sequence: event.sequence, content: warning }],
        };
      }
      break;
    }
    case AgentRunEventType.CitationsRecorded:
      // Sources a specialist retrieved are sources of the answer too.
      next = addCitedSources(next, event);
      break;
  }

  return next;
}
