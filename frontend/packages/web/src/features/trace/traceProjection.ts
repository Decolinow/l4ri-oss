import { AgentRunEvent, AgentRunEventType } from '../../types/chat';
import { EVENT_TYPE_OUTCOME, RunTrace, TraceStep } from '../../types/trace';
import { getAgentRunEventIdentity } from '../../utils/runEventIdentity';
import { isRawUserId } from '../../utils/userLabels';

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
  return isOpaqueToolId(trimmed) ? `Tool ${trimmed.slice(0, 8)}` : trimmed;
};

/** The raw id behind a friendly tool name, when the event only carried an id; `undefined` for a real name. */
export const opaqueToolIdOf = (event: AgentRunEvent): string | undefined => {
  const name = toolNameOf(event);
  return name && isOpaqueToolId(name) ? name.trim() : undefined;
};

/** "Tool requested: search" when the tool is known, plain "Tool requested" otherwise. */
const toolTitle = (label: string, event: AgentRunEvent): string => {
  const name = toolNameOf(event);
  return name ? `${label}: ${friendlyToolName(name)}` : label;
};

const backgroundTitle = (verb: string, event: AgentRunEvent): string => {
  const tool = typeof event.data?.toolName === 'string' ? friendlyToolName(event.data.toolName) : '';
  return tool ? `Background action ${verb}: ${tool}` : `Background action ${verb}`;
};

const hookTitle = (verb: string, event: AgentRunEvent): string => {
  const name = typeof event.data?.hookName === 'string' ? event.data.hookName : '';
  return name ? `Hook ${verb}: ${name}` : `Hook ${verb}`;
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
  if (typeof data.triggerEventType === 'string') parts.push(`on ${data.triggerEventType}`);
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
  const verb = decision === 'decided' ? 'Decided' : decision === 'approved' ? 'Approved' : 'Rejected';
  const head = who && !isRawUserId(who) ? `${verb} by ${who}` : verb;
  return reason ? `${head}. Reason: ${reason}` : head;
};

const titleForEvent = (event: AgentRunEvent): string => {
  switch (event.type) {
    case AgentRunEventType.RunCreated: return 'Run created';
    case AgentRunEventType.RunStarted: return 'Run started';
    case AgentRunEventType.AgentStarted: return 'Agent started';
    case AgentRunEventType.ContextAssemblyStarted: return 'Assembling context';
    case AgentRunEventType.RetrievalCompleted: return 'Retrieval completed';
    case AgentRunEventType.ModelRequestStarted: return 'Model request started';
    case AgentRunEventType.OutputDeltaProduced: return 'Output produced';
    case AgentRunEventType.ReasoningDeltaProduced: return 'Reasoning';
    case AgentRunEventType.ToolCallRequested: return toolTitle('Tool requested', event);
    case AgentRunEventType.ApprovalRequested: return toolTitle('Approval requested', event);
    case AgentRunEventType.ToolCallStarted: return toolTitle('Tool started', event);
    case AgentRunEventType.ToolCallProgressed: return toolTitle('Tool progress', event);
    case AgentRunEventType.ToolCallCompleted: return toolTitle('Tool completed', event);
    case AgentRunEventType.DelegationStarted: return 'Delegation started';
    case AgentRunEventType.DelegationCompleted: return 'Delegation completed';
    case AgentRunEventType.UsageRecorded: return 'Usage recorded';
    case AgentRunEventType.ArtifactProduced: return 'Artifact produced';
    case AgentRunEventType.RunCompleted: return 'Run completed';
    case AgentRunEventType.RunFailed: return 'Run failed';
    case AgentRunEventType.RunCancelled: return 'Run cancelled';
    case AgentRunEventType.ToolAuthorizationDenied: return toolTitle('Tool authorization denied', event);
    case AgentRunEventType.BudgetExceeded: return 'Budget exceeded';
    case AgentRunEventType.BudgetAlert: return 'Budget alert';
    case AgentRunEventType.ContextCompacted: return 'Context compacted';
    case AgentRunEventType.ContextLimitExceeded: return 'Context limit exceeded';
    case AgentRunEventType.SkillActivated: return `Skill activated: ${event.data?.skillKey ?? 'skill'}`;
    case AgentRunEventType.SkillSearchPerformed: return 'Skill search performed';
    case AgentRunEventType.SkillRestored: {
      const restored = Array.isArray(event.data?.restored) ? event.data.restored.length : 0;
      const dropped = Array.isArray(event.data?.dropped) ? event.data.dropped.length : 0;
      return dropped > 0 ? `Skills restored: ${restored}, dropped: ${dropped}` : `Skills restored: ${restored}`;
    }
    case AgentRunEventType.DomainStageCompleted:
      return `Stage completed: ${event.data?.domainEventType ?? 'domain stage'}`;
    case AgentRunEventType.CitationsRecorded: return 'Sources recorded';
    case AgentRunEventType.AttachmentsStaged: return 'Attachments staged';
    case AgentRunEventType.BackgroundActionRequested: return backgroundTitle('requested', event);
    case AgentRunEventType.BackgroundActionApproved: return backgroundTitle('approved', event);
    case AgentRunEventType.BackgroundActionRejected: return backgroundTitle('denied', event);
    case AgentRunEventType.BackgroundActionStarted: return backgroundTitle('started', event);
    case AgentRunEventType.BackgroundActionSucceeded: return backgroundTitle('succeeded', event);
    case AgentRunEventType.BackgroundActionFailed: return backgroundTitle('failed', event);
    case AgentRunEventType.BackgroundActionCancelled: return backgroundTitle('cancelled', event);
    case AgentRunEventType.BackgroundActionExpired: return backgroundTitle('expired', event);
    case AgentRunEventType.HookStarted: return hookTitle('started', event);
    case AgentRunEventType.HookCompleted: return hookTitle('completed', event);
    case AgentRunEventType.HookFailed: return hookTitle('failed', event);
    case AgentRunEventType.ApprovalDecided: {
      const decision = approvalDecisionOf(event);
      return decision === 'approved' ? 'Approval granted' : decision === 'rejected' ? 'Approval rejected' : 'Approval decided';
    }
    default: return event.type;
  }
};

/** The line under the title: the runtime message, and for the start of a run the message the user sent. */
const detailForEvent = (event: AgentRunEvent): string | undefined => {
  if (event.type === AgentRunEventType.HookStarted
    || event.type === AgentRunEventType.HookCompleted
    || event.type === AgentRunEventType.HookFailed) {
    return hookDetail(event);
  }
  if (event.type === AgentRunEventType.ApprovalDecided) return approvalDecidedDetail(event);
  if (event.type === AgentRunEventType.RunStarted && typeof event.data?.input === 'string' && event.data.input.trim()) {
    const clipped = event.data.inputTruncated === true ? ' (clipped)' : '';
    return `User message${clipped}: ${event.data.input}`;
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
  if (typeof data?.output === 'string' && data.output.trim()) {
    return {
      text: data.output,
      characters: typeof data.outputCharacters === 'number' ? data.outputCharacters : data.output.length,
      truncated: data.outputTruncated === true,
      assembled: false,
    };
  }
  return assembledOutput.trim()
    ? { text: assembledOutput, characters: assembledOutput.length, truncated: false, assembled: true }
    : undefined;
}

/** The outcome of an event: its type's, except that a tool approval is a success when granted and a denial when rejected. */
const outcomeForEvent = (event: AgentRunEvent): TraceStep['outcome'] => {
  if (event.type === AgentRunEventType.ApprovalDecided) {
    const decision = approvalDecisionOf(event);
    if (decision === 'approved') return 'success';
    if (decision === 'rejected') return 'denied';
  }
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
