import { AgentRunEvent, AgentRunEventType, ChatMessage, ChatTimelineItem, ToolCall } from '../../types';
import { mergeStreamingText } from '../../utils/formatting';

type Timeline = ChatTimelineItem[];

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
  AgentRunEventType.ToolCallRequested,
  AgentRunEventType.SkillActivated,
  AgentRunEventType.SkillSearchPerformed,
  AgentRunEventType.ContextCompacted,
]);

const updateActivity = (
  message: ChatMessage,
  event: AgentRunEvent,
  status: 'running' | 'completed' | 'failed' | 'cancelled' = 'running'
): ChatMessage => {
  const content = event.message?.trim();
  const timeline = [...(message.timeline || [])];
  const activityIndex = timeline.findIndex((item) => item.kind === 'activity');
  const existingActivity = activityIndex >= 0 ? timeline[activityIndex] : undefined;
  const item: ChatTimelineItem = {
    id: existingActivity?.id || 'agent-activity',
    kind: 'activity',
    // Activity is one persistent status card. Anchor it at its first event so
    // RunCompleted/RunFailed does not move it below the final response.
    sequence: existingActivity ? Math.min(existingActivity.sequence, event.sequence) : event.sequence,
    content: content || existingActivity?.content || 'Preparing the response.',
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
    && ['completed', 'failed', 'pending_approval'].includes(existing.status);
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
  status: 'running' | 'completed' | 'failed',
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
  status: 'running' | 'completed' | 'failed' = 'running',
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
        || (data.targetAgentName ? `Delegating to ${data.targetAgentName}` : undefined),
      arguments: serializeToolValue({ task: data.task }),
      sequence: event.sequence,
      status,
      result,
      runId: childRunId || eventRunId,
      agentName: data.targetAgentName || event.agentName,
    };
  };

  switch (event.type) {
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
          status: event.data.isError ? 'failed' : 'completed',
          // A background tool returns at once with an action id: say that instead of echoing the raw reply.
          result: typeof event.data.backgroundActionId === 'string' && event.data.backgroundActionId
            ? `Requested as background action ${event.data.backgroundActionId}${event.data.backgroundStatus ? ` (${event.data.backgroundStatus})` : ''}`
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
          sequence: event.sequence,
          status: 'pending_approval',
          runId: identity.runId,
          agentName: existing?.agentName || (isProjectedChild ? event.agentName : undefined),
        }, isProjectedChild ? childRunId : undefined);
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
      const status = data.isError
        || ['Failed', 'Cancelled', 'TimedOut'].includes(String(data.status))
        ? 'failed'
        : 'completed';
      next = upsertToolCall(
        next,
        delegationTool(status === 'failed' ? 'failed' : 'completed', event.message),
        isProjectedChild ? childRunId : undefined
      );
      next = upsertDelegationTimeline(next, event, event.sequence, status, undefined, isProjectedChild ? childRunId : undefined);
      break;
    }
    case AgentRunEventType.RunFailed:
    case AgentRunEventType.RunCancelled:
    case AgentRunEventType.BudgetExceeded:
    case AgentRunEventType.ContextLimitExceeded: {
      const reason = event.message?.trim()
        || (event.type === AgentRunEventType.RunCancelled
          ? 'The run was cancelled.'
          : 'The run failed without a reason. Try again.');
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
        }
      }
      next.createdAt ??= event.timestamp;
      if (!isProjectedChild && !next.content) {
        next = appendContentToTimeline(next, reason, event.sequence);
      }
      break;
    }
    case AgentRunEventType.RunCompleted:
      if (!isProjectedChild) {
        next = updateActivity(next, event, 'completed');
      }
      next.createdAt ??= event.timestamp;
      break;
    case AgentRunEventType.BudgetAlert:
      next.createdAt ??= event.timestamp;
      break;
  }

  return next;
}
