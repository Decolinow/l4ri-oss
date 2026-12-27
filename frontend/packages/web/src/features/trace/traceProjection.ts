import { AgentRunEvent, AgentRunEventType } from '../../types/chat';
import { EVENT_TYPE_OUTCOME, RunTrace, TraceStep } from '../../types/trace';
import { getAgentRunEventIdentity } from '../../utils/runEventIdentity';
import { toolLabel } from '../../utils/toolName';
import { isRawUserId } from '../../utils/userLabels';
import { isPausedDelegation } from '../chat/runEventReducer';
import { parseQuestionStatus, parseUserQuestions } from '../chat/userQuestions';
import { msg, t } from '../../i18n';

const terminalTypes = new Set<AgentRunEventType>([
  AgentRunEventType.RunCompleted,
  AgentRunEventType.RunFailed,
  AgentRunEventType.RunCancelled,
  AgentRunEventType.BudgetExceeded,
  AgentRunEventType.ContextLimitExceeded,
]);

const stateForType = (type: AgentRunEventType): RunTrace['state'] | undefined => {
  switch (type) {
    case AgentRunEventType.ApprovalRequested:
      return 'awaiting-approval';
    case AgentRunEventType.UserQuestionAsked:
      return 'awaiting-input';
    case AgentRunEventType.UserQuestionAnswered:
    case AgentRunEventType.ToolCallStarted:
      return 'streaming';
    case AgentRunEventType.RunCompleted:
      return 'completed';
    case AgentRunEventType.RunFailed:
    case AgentRunEventType.BudgetExceeded:
    case AgentRunEventType.ContextLimitExceeded:
      return 'failed';
    case AgentRunEventType.RunCancelled:
      return 'cancelled';
    default:
      return undefined;
  }
};

const toolNameOf = (event: AgentRunEvent): string | undefined => {
  const name = event.data?.toolName ?? event.data?.name;
  return typeof name === 'string' && name.trim() ? name : undefined;
};

/** An identifier, not a name: a guid or a long hex string. A tool the runtime knows only by its id arrives like this. */
const OPAQUE_ID = /^(?:[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}|[0-9a-f]{20,})$/i;

export const isOpaqueToolId = (value: string): boolean => OPAQUE_ID.test(value.trim());

/**
 * The name a screen prints for a tool: the name as it is when it is one ("search", "web.fetch"), and "Tool 3f2a9c1d" (the first eight
 * characters) when the runtime only knew the tool by its id. The full id belongs in a tooltip or a copy chip, never in a title.
 */
export const friendlyToolName = (name: string): string => {
  const trimmed = name.trim();
  return isOpaqueToolId(trimmed) ? t('Tool {id}', { id: trimmed.slice(0, 8) }) : toolLabel(trimmed);
};

/** The raw id behind a friendly tool name, when the event only carried an id; `undefined` for a real name. */
export const opaqueToolIdOf = (event: AgentRunEvent): string | undefined => {
  const name = toolNameOf(event);
  return name && isOpaqueToolId(name) ? name.trim() : undefined;
};

/** "Tool requested: search" when the tool is known, plain "Tool requested" otherwise. */
const toolTitle = (label: string, event: AgentRunEvent): string => {
  const name = toolNameOf(event);
  return name ? `${t(label)}: ${friendlyToolName(name)}` : t(label);
};

const backgroundTitle = (title: string, event: AgentRunEvent): string => {
  const tool = typeof event.data?.toolName === 'string' ? friendlyToolName(event.data.toolName) : '';
  return tool ? `${t(title)}: ${tool}` : t(title);
};

const hookTitle = (title: string, event: AgentRunEvent): string => {
  const name = typeof event.data?.hookName === 'string' ? event.data.hookName : '';
  return name ? `${t(title)}: ${name}` : t(title);
};

/**
 * The compact detail of a hook event: what the hook runs, what triggered it, how long it took and, for a failure, the
 * safe summary the runtime reports. The runtime never reports command text or tool arguments, so nothing else is shown.
 */
const hookDetail = (event: AgentRunEvent): string | undefined => {
  const data = event.data;
  if (!data || typeof data !== 'object') return event.message || undefined;
  const parts: string[] = [];
  if (typeof data.actionType === 'string') {
    parts.push(typeof data.target === 'string' && data.target ? `${data.actionType} ${friendlyToolName(data.target)}` : data.actionType);
  }
  if (typeof data.triggerEventType === 'string') parts.push(t('on {event}', { event: data.triggerEventType }));
  if (typeof data.durationMs === 'number') parts.push(`${data.durationMs} ms`);
  if (typeof data.error === 'string' && data.error) parts.push(data.error);
  return parts.length > 0 ? parts.join(' · ') : event.message || undefined;
};

/** The decision an `ApprovalDecided` event records: `approved` or `rejected`; anything else the runtime might add is `decided`. */
export const approvalDecisionOf = (event: AgentRunEvent): 'approved' | 'rejected' | 'decided' => {
  const decision = typeof event.data?.decision === 'string' ? event.data.decision.trim().toLowerCase() : '';
  return decision === 'approved' || decision === 'rejected' ? decision : 'decided';
};

/**
 * "Approved by ada. Reason: ..." for a tool approval decision. The person is named only when the event carries a readable
 * name: a raw user id is never printed (the screen cannot resolve it), and a missing reason is left out.
 */
const approvalDecidedDetail = (event: AgentRunEvent): string | undefined => {
  const decision = approvalDecisionOf(event);
  const who = typeof event.data?.decidedBy === 'string' ? event.data.decidedBy.trim() : '';
  const reason = typeof event.data?.reason === 'string' ? event.data.reason.trim() : '';
  const named = who && !isRawUserId(who);
  const head = decision === 'approved'
    ? (named ? t('Approved by {who}', { who }) : t('Approved'))
    : decision === 'rejected'
      ? (named ? t('Rejected by {who}', { who }) : t('Rejected'))
      : (named ? t('Decided by {who}', { who }) : t('Decided'));
  return reason ? t('{decision}. Reason: {reason}', { decision: head, reason }) : head;
};

const titleForEvent = (event: AgentRunEvent): string => {
  switch (event.type) {
    case AgentRunEventType.RunCreated: return t('Run created');
    case AgentRunEventType.RunStarted: return t('Run started');
    case AgentRunEventType.AgentStarted: return t('Agent started');
    case AgentRunEventType.ContextAssemblyStarted: return t('Assembling context');
    case AgentRunEventType.RetrievalCompleted: return t('Retrieval completed');
    case AgentRunEventType.ModelRequestStarted: return t('Model request started');
    case AgentRunEventType.OutputCheckStarted: return t('Checking the answer');
    case AgentRunEventType.OutcomeEvaluated: return t('Answer reviewed');
    case AgentRunEventType.OutputDeltaProduced: return t('Output produced');
    case AgentRunEventType.ReasoningDeltaProduced: return t('Reasoning');
    case AgentRunEventType.ToolCallRequested: return toolTitle(msg('Tool requested'), event);
    case AgentRunEventType.ApprovalRequested: return toolTitle(msg('Approval requested'), event);
    case AgentRunEventType.ToolCallStarted: return toolTitle(msg('Tool started'), event);
    case AgentRunEventType.ToolCallProgressed: return toolTitle(msg('Tool progress'), event);
    case AgentRunEventType.ToolCallCompleted: return toolTitle(msg('Tool completed'), event);
    case AgentRunEventType.DelegationStarted: return t('Delegation started');
    case AgentRunEventType.DelegationCompleted: return isPausedDelegation(event) ? t('Delegation paused') : t('Delegation completed');
    case AgentRunEventType.UsageRecorded: return t('Usage recorded');
    case AgentRunEventType.ArtifactProduced: return t('Artifact produced');
    case AgentRunEventType.GenerationRecorded: return t('Media generated: {kind}', { kind: event.data?.kind ?? t('media') });
    case AgentRunEventType.RunCompleted: return t('Run completed');
    case AgentRunEventType.RunFailed: return t('Run failed');
    case AgentRunEventType.RunCancelled: return t('Run cancelled');
    case AgentRunEventType.ToolAuthorizationDenied: return toolTitle(msg('Tool authorization denied'), event);
    case AgentRunEventType.BudgetExceeded: return t('Budget exceeded');
    case AgentRunEventType.BudgetAlert: return t('Budget alert');
    case AgentRunEventType.ContextCompacted: return t('Context compacted');
    case AgentRunEventType.ContextLimitExceeded: return t('Context limit exceeded');
    case AgentRunEventType.SkillActivated: return t('Skill activated: {skill}', { skill: event.data?.skillKey ?? t('skill') });
    case AgentRunEventType.SkillSearchPerformed: return t('Skill search performed');
    case AgentRunEventType.SkillRestored: {
      const restored = Array.isArray(event.data?.restored) ? event.data.restored.length : 0;
      const dropped = Array.isArray(event.data?.dropped) ? event.data.dropped.length : 0;
      return dropped > 0
        ? t('Skills restored: {restored}, dropped: {dropped}', { restored, dropped })
        : t('Skills restored: {restored}', { restored });
    }
    case AgentRunEventType.DomainStageCompleted:
      return t('Stage completed: {stage}', { stage: event.data?.domainEventType ?? t('domain stage') });
    case AgentRunEventType.CitationsRecorded: return t('Sources recorded');
    case AgentRunEventType.AttachmentsStaged: return t('Attachments staged');
    case AgentRunEventType.BackgroundActionRequested: return backgroundTitle(msg('Background action requested'), event);
    case AgentRunEventType.BackgroundActionApproved: return backgroundTitle(msg('Background action approved'), event);
    case AgentRunEventType.BackgroundActionRejected: return backgroundTitle(msg('Background action denied'), event);
    case AgentRunEventType.BackgroundActionStarted: return backgroundTitle(msg('Background action started'), event);
    case AgentRunEventType.BackgroundActionSucceeded: return backgroundTitle(msg('Background action succeeded'), event);
    case AgentRunEventType.BackgroundActionFailed: return backgroundTitle(msg('Background action failed'), event);
    case AgentRunEventType.BackgroundActionCancelled: return backgroundTitle(msg('Background action cancelled'), event);
    case AgentRunEventType.BackgroundActionExpired: return backgroundTitle(msg('Background action expired'), event);
    case AgentRunEventType.BackgroundActionProgress: {
      const percent = typeof event.data?.percent === 'number' ? ` (${Math.round(event.data.percent)}%)` : '';
      return `${backgroundTitle(msg('Background action progress'), event)}${percent}`;
    }
    case AgentRunEventType.HookStarted: return hookTitle(msg('Hook started'), event);
    case AgentRunEventType.HookCompleted: return hookTitle(msg('Hook completed'), event);
    case AgentRunEventType.HookFailed: return hookTitle(msg('Hook failed'), event);
    case AgentRunEventType.ApprovalDecided: {
      const decision = approvalDecisionOf(event);
      return decision === 'approved' ? t('Approval granted') : decision === 'rejected' ? t('Approval rejected') : t('Approval decided');
    }
    case AgentRunEventType.UserQuestionAsked: return t('Question asked');
    case AgentRunEventType.UserQuestionAnswered: {
      const status = parseQuestionStatus(event.data?.status);
      if (status === 'answered') return t('Question answered');
      if (status === 'dismissed') return t('Question dismissed');
      if (status === 'expired') return t('Question expired');
      return t('Question closed');
    }
    default: return event.type;
  }
};

/** The message without the markers a module wraps around it for the model, such as `<SOME_CONTEXT>`. */
export const withoutContextTags = (input: string): string =>
  input.replace(/<\/?[A-Z][A-Z0-9]*(?:_[A-Z0-9]+)+>/g, ' ').replace(/\s{2,}/g, ' ').trim();

/** The line under the title: the runtime message, and for the start of a run the message the user sent. */
const detailForEvent = (event: AgentRunEvent): string | undefined => {
  if (event.type === AgentRunEventType.HookStarted
    || event.type === AgentRunEventType.HookCompleted
    || event.type === AgentRunEventType.HookFailed) {
    return hookDetail(event);
  }
  if (event.type === AgentRunEventType.ApprovalDecided) return approvalDecidedDetail(event);
  if (event.type === AgentRunEventType.UserQuestionAsked) {
    const questions = parseUserQuestions(event.data?.questions).map((question) => question.question);
    if (questions.length > 0) return questions.join(' · ');
  }
  if (event.type === AgentRunEventType.RunStarted && typeof event.data?.input === 'string' && event.data.input.trim()) {
    return event.data.inputTruncated === true
      ? t('User message (clipped): {input}', { input: withoutContextTags(event.data.input) })
      : t('User message: {input}', { input: withoutContextTags(event.data.input) });
  }
  return event.message || undefined;
};

/**
 * True when the event data says nothing worth showing: no value, JSON `null`, a blank string, or an empty object or array.
 * A runtime event can carry such a value (a `RunCompleted` event, for one, has no payload of its own), and a block headed
 * "Event data" that reads `null` is noise.
 */
export const isEmptyEventData = (data: unknown): boolean => {
  if (data === undefined || data === null) return true;
  if (typeof data === 'string') return data.trim() === '';
  if (Array.isArray(data)) return data.length === 0;
  if (typeof data === 'object') return Object.keys(data as object).length === 0;
  return false;
};

/**
 * The event data the generic "Event data" block shows, or `undefined` when it would add nothing: empty data, or a text
 * that only repeats the line already shown (a streamed delta carries its own text as both message and data).
 */
export const eventDataToShow = (step: TraceStep): unknown => {
  const data = step.event.data;
  if (isEmptyEventData(data)) return undefined;
  if (typeof data === 'string' && (data === step.event.message || data === step.detail)) return undefined;
  return data;
};

/** The text of one streamed delta step (an output or reasoning delta). */
export const streamTextOf = (step: TraceStep): string => {
  const data = step.event.data;
  if (typeof data === 'string') return data;
  if (typeof data?.delta === 'string') return data.delta;
  if (typeof data?.text === 'string') return data.text;
  if (typeof data?.content === 'string') return data.content;
  return step.detail ?? step.event.message ?? '';
};

/** The output text assembled from the output delta steps of one run, in sequence order. */
export const assembleOutputText = (steps: TraceStep[]): string =>
  steps.filter((step) => step.type === AgentRunEventType.OutputDeltaProduced).map(streamTextOf).join('');

/** The final response of a run, as the trace shows it. */
export interface FinalResponse {
  text: string;
  /** The full length of the response, which can exceed the length of `text` when it was clipped. */
  characters: number;
  /** The runtime clipped the response on the event (the chat keeps the whole text). */
  truncated: boolean;
  /** The model stopped at its output or context limit, so the answer itself is incomplete. */
  cutOff?: boolean;
  /** The text was assembled from the output events because the completion event carries none (a run completed before it did). */
  assembled: boolean;
}

/**
 * The final response of a completed run: the `output` its `RunCompleted` event carries, or, for a run completed before the
 * event carried it, the text assembled from the run's own output deltas (`assembledOutput`). `undefined` for any other step
 * or when the run produced no text.
 */
export function finalResponseOf(step: TraceStep, assembledOutput = ''): FinalResponse | undefined {
  if (step.type !== AgentRunEventType.RunCompleted) return undefined;
  const data = step.event.data;
  const cutOff = step.event.finishReason === 'length' ? { cutOff: true } : {};
  if (typeof data?.output === 'string' && data.output.trim()) {
    const characters = typeof data.outputCharacters === 'number' ? data.outputCharacters : data.output.length;
    return {
      text: data.output,
      characters,
      // `outputTruncated` is also set for an answer the model did not finish; only a shorter text here was clipped.
      truncated: data.outputTruncated === true && characters > data.output.length,
      assembled: false,
      ...cutOff,
    };
  }
  return assembledOutput.trim()
    ? { text: assembledOutput, characters: assembledOutput.length, truncated: false, assembled: true, ...cutOff }
    : undefined;
}

/** The outcome of an event: its type's, except that a tool approval is a success when granted and a denial when rejected. */
const outcomeForEvent = (event: AgentRunEvent): TraceStep['outcome'] => {
  if (event.type === AgentRunEventType.ApprovalDecided) {
    const decision = approvalDecisionOf(event);
    if (decision === 'approved') return 'success';
    if (decision === 'rejected') return 'denied';
  }
  if (event.type === AgentRunEventType.UserQuestionAnswered && parseQuestionStatus(event.data?.status) === 'answered') return 'success';
  if (isPausedDelegation(event)) return event.data?.status === 'WaitingForInput' ? 'awaiting-input' : 'awaiting-approval';
  return EVENT_TYPE_OUTCOME[event.type] ?? 'info';
};

/**
 * Maps one raw `AgentRunEvent` to a `TraceStep`. Total function over
 * `AgentRunEventType` — every event type produces exactly one step with a
 * timestamp and an outcome, with the original event kept verbatim so
 * nothing is lost even if `title`/`detail` don't fully capture `data`.
 */
export function projectEventToStep(event: AgentRunEvent): TraceStep {
  return {
    id: getAgentRunEventIdentity(event),
    type: event.type,
    sequence: event.sequence,
    timestamp: event.timestamp,
    outcome: outcomeForEvent(event),
    title: titleForEvent(event),
    detail: detailForEvent(event),
    toolCallId: event.data?.toolCallId,
    delegatedRunId: event.data?.childRunId || event.data?.runId,
    event,
  };
}

export function createEmptyTrace(runId: string): RunTrace {
  return {
    runId,
    steps: [],
    state: 'idle',
    lastSequence: 0,
  };
}

/**
 * Pure reducer: folds one event into the trace's projected timeline. Steps
 * are de-duplicated by immutable event identity so replaying from
 * `afterSequence` (reconnects) never produces duplicate steps or accidentally
 * removes two distinct events that happen to share a sequence/type pair.
 */
export function reduceTraceEvent(trace: RunTrace, event: AgentRunEvent): RunTrace {
  const eventId = getAgentRunEventIdentity(event);
  if (trace.steps.some((step) => step.id === eventId)) {
    return trace;
  }

  const step = projectEventToStep(event);
  const steps = [...trace.steps, step].sort(compareTraceSteps);
  const nextState = stateForType(event.type) ?? (trace.state === 'idle' ? 'streaming' : trace.state);

  return {
    ...trace,
    rootRunId: event.rootRunId || trace.rootRunId,
    parentRunId: event.parentRunId || trace.parentRunId,
    tenantId: event.tenantId || trace.tenantId,
    steps,
    state: terminalTypes.has(event.type)
      ? nextState
      : (nextState ?? (trace.state === 'idle' ? 'streaming' : trace.state)),
    lastSequence: Math.max(trace.lastSequence, event.sequence),
  };
}

const compareTraceSteps = (left: TraceStep, right: TraceStep): number => {
  const sequenceOrder = left.sequence - right.sequence;
  if (sequenceOrder !== 0) return sequenceOrder;

  const timestampOrder = left.timestamp.localeCompare(right.timestamp);
  if (timestampOrder !== 0) return timestampOrder;

  return left.id.localeCompare(right.id);
};

/** One rendered row of the trace: a single step, a streaming segment, or a correlated tool call. */
export type TraceStepGroup =
  | { kind: 'single'; steps: [TraceStep] }
  | { kind: 'group'; steps: TraceStep[] }
  | { kind: 'tool'; steps: TraceStep[] };

const collapsibleTypes = new Set<AgentRunEventType>([
  AgentRunEventType.OutputDeltaProduced,
  AgentRunEventType.ReasoningDeltaProduced,
]);

const toolCallTypes = new Set<AgentRunEventType>([
  AgentRunEventType.ToolCallRequested,
  AgentRunEventType.ToolCallStarted,
  AgentRunEventType.ToolCallProgressed,
  AgentRunEventType.ToolCallCompleted,
  AgentRunEventType.ApprovalRequested,
  AgentRunEventType.ToolAuthorizationDenied,
]);

/**
 * Collapses consecutive streaming deltas into one segment, even when reasoning
 * and output events interleave. The view can then render each stream as joined
 * text instead of one card per delta.
 * Pure view helper: it never drops or alters a step, and `RunTrace.steps`
 * (and the JSON export) stay complete.
 */
export function groupTraceSteps(steps: TraceStep[]): TraceStepGroup[] {
  const result: TraceStepGroup[] = [];
  // The backend may emit a generic request marker with no call id or name.
  // It cannot be tied to a real call and only creates an empty card;
  // the raw event remains available in the trace and JSON export.
  const visibleSteps = steps.filter((step) => !(
    step.type === AgentRunEventType.ToolCallRequested
    && !step.toolCallId
    && !toolNameOf(step.event)
  ));
  const toolCalls = new Map<string, TraceStep[]>();
  for (const step of visibleSteps) {
    if (!toolCallTypes.has(step.type) || !step.toolCallId) continue;
    const related = toolCalls.get(step.toolCallId) ?? [];
    related.push(step);
    toolCalls.set(step.toolCallId, related);
  }

  const emittedToolCalls = new Set<string>();
  let run: TraceStep[] = [];

  const flush = () => {
    if (run.length > 1) result.push({ kind: 'group', steps: run });
    else if (run.length === 1) result.push({ kind: 'single', steps: [run[0]] });
    run = [];
  };

  for (const step of visibleSteps) {
    if (toolCallTypes.has(step.type) && step.toolCallId && (toolCalls.get(step.toolCallId)?.length ?? 0) > 1) {
      flush();
      if (!emittedToolCalls.has(step.toolCallId)) {
        result.push({ kind: 'tool', steps: toolCalls.get(step.toolCallId)! });
        emittedToolCalls.add(step.toolCallId);
      }
      continue;
    }
    if (!collapsibleTypes.has(step.type)) {
      flush();
      result.push({ kind: 'single', steps: [step] });
      continue;
    }
    run.push(step);
  }
  flush();
  return result;
}

export function isTerminalTraceState(state: RunTrace['state']): boolean {
  return state === 'completed' || state === 'failed' || state === 'cancelled' || state === 'finished';
}

export interface TraceTreeNode {
  /** The run id that produced this node's own steps (root run id for the top node). */
  runId: string;
  agentName?: string;
  /** This agent's own steps, excluding anything produced by a nested delegation. */
  steps: TraceStep[];
  /** One child per delegation this node started, in delegation order. */
  children: TraceTreeNode[];
}

/**
 * A step's content, independent of `sequence`. Backend delegation
 * projection can currently publish the same underlying occurrence more
 * than once at a given level (each with its own fresh sequence) for a
 * delegation nested two or more levels deep. Grouping by this signature
 * before rendering keeps the tree from showing the same
 * tool call or content chunk twice; fixing the duplication at the source
 * is tracked separately.
 */
const stepSignature = (step: TraceStep): string =>
  [
    step.type,
    step.event.sourceRunId ?? '',
    step.toolCallId ?? '',
    step.detail ?? '',
    JSON.stringify(step.event.data ?? null),
  ].join('|');

/**
 * Groups a flat, sequence-ordered step list into the delegation tree the
 * backend already correlates (`AgentRunEvent.sourceRunId`/`parentRunId`/
 * `data.childRunId`) but the flat `RunTrace.steps` array does not surface
 * those relationships directly. Pure function, no event-order assumptions beyond what
 * `reduceTraceEvent` already guarantees (steps sorted by `sequence`).
 */
export function buildTraceTree(steps: TraceStep[], rootRunId: string): TraceTreeNode {
  const byOwner = new Map<string, TraceStep[]>();
  for (const step of steps) {
    const owner = step.event.sourceRunId || step.event.runId || rootRunId;
    const existing = byOwner.get(owner);
    if (existing) existing.push(step);
    else byOwner.set(owner, [step]);
  }

  const dedupe = (ownerSteps: TraceStep[]): TraceStep[] => {
    const seen = new Set<string>();
    const result: TraceStep[] = [];
    for (const step of ownerSteps) {
      const signature = stepSignature(step);
      if (seen.has(signature)) continue;
      seen.add(signature);
      result.push(step);
    }
    return result;
  };

  const buildNode = (runId: string, visited: Set<string>): TraceTreeNode => {
    const ownSteps = dedupe(byOwner.get(runId) ?? []);
    const agentName = ownSteps.find((step) => step.event.agentName)?.event.agentName;

    const children: TraceTreeNode[] = [];
    const seenChildRunIds = new Set<string>();
    for (const step of ownSteps) {
      if (step.type !== AgentRunEventType.DelegationStarted) continue;
      const childRunId = step.event.data?.childRunId as string | undefined;
      if (!childRunId || seenChildRunIds.has(childRunId) || visited.has(childRunId)) continue;
      seenChildRunIds.add(childRunId);
      const nextVisited = new Set(visited);
      nextVisited.add(childRunId);
      children.push(buildNode(childRunId, nextVisited));
    }

    return { runId, agentName, steps: ownSteps, children };
  };

  return buildNode(rootRunId, new Set([rootRunId]));
}

/** What the summary strip of a trace says about the whole run. Every figure is derived from the events; a figure no event carries is left out. */
export interface TraceSummary {
  /** The first event of the run. */
  startedAt?: string;
  /** From the first to the last event, in milliseconds. */
  durationMs?: number;
  /** The estimated cost of the model calls the events record, per currency (usually one). */
  costs: { amount: number; currency: string }[];
  /** The models the events name, each once, in the order they first appear. */
  models: string[];
  /** The distinct tool calls of the run (a call's started, progress and completed events count once). */
  toolCalls: number;
}

const flattenTraceTree = (node: TraceTreeNode): TraceStep[] => [...node.steps, ...node.children.flatMap(flattenTraceTree)];

/**
 * The summary strip of a run: duration, cost, models and tool calls. The cost and the tool count come from the delegation tree, so an
 * event that the backend repeats for a nested delegation is counted once.
 */
export function summarizeTrace(steps: TraceStep[], rootRunId: string): TraceSummary {
  const unique = flattenTraceTree(buildTraceTree(steps, rootRunId));
  const times = steps.map((step) => Date.parse(step.timestamp)).filter((value) => Number.isFinite(value));
  const first = times.length > 0 ? Math.min(...times) : undefined;
  const last = times.length > 0 ? Math.max(...times) : undefined;

  const costByCurrency = new Map<string, number>();
  for (const step of unique) {
    if (step.type !== AgentRunEventType.UsageRecorded) continue;
    const cost = step.event.data?.estimatedCost;
    if (typeof cost !== 'number' || !Number.isFinite(cost)) continue;
    const currency = typeof step.event.data?.currency === 'string' && step.event.data.currency ? step.event.data.currency : 'USD';
    costByCurrency.set(currency, (costByCurrency.get(currency) ?? 0) + cost);
  }

  const models: string[] = [];
  for (const step of steps) {
    const model = step.event.data?.model;
    if (typeof model === 'string' && model.trim() && !models.includes(model.trim())) models.push(model.trim());
  }

  const callIds = new Set<string>();
  let anonymousStarted = 0;
  let anonymousCompleted = 0;
  for (const step of unique) {
    if (!toolCallTypes.has(step.type)) continue;
    if (step.toolCallId) callIds.add(step.toolCallId);
    else if (step.type === AgentRunEventType.ToolCallStarted) anonymousStarted += 1;
    else if (step.type === AgentRunEventType.ToolCallCompleted) anonymousCompleted += 1;
  }

  return {
    startedAt: first === undefined ? undefined : new Date(first).toISOString(),
    durationMs: first === undefined || last === undefined ? undefined : last - first,
    costs: Array.from(costByCurrency, ([currency, amount]) => ({ currency, amount })),
    models,
    toolCalls: callIds.size + Math.max(anonymousStarted, anonymousCompleted),
  };
}

/** What the usage events of a run add up to: tokens by kind, the budget tokens they count for and the cache-read weight. */
export interface TraceUsage {
  /** The model calls the usage events record. */
  calls: number;
  inputTokens: number;
  outputTokens: number;
  cacheReadTokens: number;
  cacheWriteTokens: number;
  reasoningTokens: number;
  /** Tokens counted against a token budget (cache reads at their weight); only events that carry the figure add to it. */
  budgetTokens?: number;
  /** The weights of the cache reads of the run, each once, sorted: one value when every model weighs the same. */
  cacheReadWeights: number[];
  /** The estimated cost per currency; a call without a price adds nothing. */
  costs: { amount: number; currency: string }[];
  /** Calls that had no price. */
  unpricedCalls: number;
  /** Calls whose event carries no token at all (a provider that reported no usage): zero there means "not reported", not "free". */
  unreportedCalls: number;
}

const finiteNumber = (value: unknown): number | undefined => (typeof value === 'number' && Number.isFinite(value) ? value : undefined);

/**
 * A count of the `tokens` object of a usage event, read by its camelCase name and by the capitalised name an older server stored
 * (`InputTokens`): the event normaliser lower-cases only the first level of the data, so the nested counts of a stored history keep
 * the capital and would read as zero next to the usage message that states them.
 */
const tokenCount = (tokens: Record<string, unknown>, name: string): number | undefined =>
  finiteNumber(tokens[name]) ?? finiteNumber(tokens[name.charAt(0).toUpperCase() + name.slice(1)]);

/**
 * The usage panel of a run: the sum of its usage events, delegations included once. Null when no event carries tokens, so a run
 * without usage shows no panel.
 */
export function summarizeTraceUsage(steps: TraceStep[], rootRunId: string): TraceUsage | null {
  const usage: TraceUsage = {
    calls: 0, inputTokens: 0, outputTokens: 0, cacheReadTokens: 0, cacheWriteTokens: 0, reasoningTokens: 0,
    cacheReadWeights: [], costs: [], unpricedCalls: 0, unreportedCalls: 0,
  };
  const costByCurrency = new Map<string, number>();
  const weights = new Set<number>();
  for (const step of flattenTraceTree(buildTraceTree(steps, rootRunId))) {
    if (step.type !== AgentRunEventType.UsageRecorded) continue;
    const data = step.event.data as Record<string, unknown> | undefined;
    const tokens = data?.tokens as Record<string, unknown> | undefined;
    if (!tokens) continue;
    usage.calls += 1;
    const input = tokenCount(tokens, 'inputTokens') ?? 0;
    const output = tokenCount(tokens, 'outputTokens') ?? 0;
    const cacheRead = tokenCount(tokens, 'cacheReadTokens') ?? 0;
    const cacheWrite = tokenCount(tokens, 'cacheWriteTokens') ?? 0;
    const reasoning = tokenCount(tokens, 'reasoningTokens') ?? 0;
    usage.inputTokens += input;
    usage.outputTokens += output;
    usage.cacheReadTokens += cacheRead;
    usage.cacheWriteTokens += cacheWrite;
    usage.reasoningTokens += reasoning;
    if (input + output + cacheRead + cacheWrite + reasoning === 0) usage.unreportedCalls += 1;
    const budget = finiteNumber(data?.budgetTokens);
    if (budget !== undefined) usage.budgetTokens = (usage.budgetTokens ?? 0) + budget;
    const weight = finiteNumber(data?.cacheReadWeight);
    if (weight !== undefined) weights.add(weight);
    const cost = finiteNumber(data?.estimatedCost);
    if (cost === undefined) {
      usage.unpricedCalls += 1;
      continue;
    }
    const currency = typeof data?.currency === 'string' && data.currency ? data.currency : 'USD';
    costByCurrency.set(currency, (costByCurrency.get(currency) ?? 0) + cost);
  }
  if (usage.calls === 0) return null;
  usage.cacheReadWeights = [...weights].sort((a, b) => a - b);
  usage.costs = Array.from(costByCurrency, ([currency, amount]) => ({ currency, amount }));
  return usage;
}

/**
 * The name of the agent a run belongs to, read from its start event ("Run started for agent 'Support Bot'."), so the trace is titled
 * by what ran and not by its id. Undefined when the run has no start event or it carries no name.
 */
export function traceAgentName(steps: TraceStep[], runId: string): string | undefined {
  const own = steps.filter((step) => step.type === AgentRunEventType.RunStarted && (!step.event.runId || step.event.runId === runId));
  for (const step of own.length > 0 ? own : steps.filter((candidate) => candidate.type === AgentRunEventType.RunStarted)) {
    const match = /agent '(.+)'\.?$/.exec(step.event.message ?? '');
    if (match?.[1].trim()) return match[1].trim();
  }
  return undefined;
}

/**
 * The answer of the run itself (not of a delegated agent): the final response of its completion event, or the text of its own
 * output events. Undefined while the run has not completed with a text.
 */
export function rootFinalResponse(steps: TraceStep[], runId: string): FinalResponse | undefined {
  const completed = [...steps].reverse().find((step) => step.type === AgentRunEventType.RunCompleted && (!step.event.runId || step.event.runId === runId));
  if (!completed) return undefined;
  const own = steps.filter((step) => !step.event.runId || step.event.runId === runId);
  return finalResponseOf(completed, assembleOutputText(own));
}
