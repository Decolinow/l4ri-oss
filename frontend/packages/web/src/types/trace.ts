import { AgentRunEvent, AgentRunEventType } from './chat';

/**
 * Outcome bucket for a trace step. Every `AgentRunEventType` maps to exactly
 * one outcome so the timeline can render a consistent status affordance
 * (icon/color) without special-casing individual event types.
 */
export type TraceStepOutcome =
  | 'info'
  | 'progress'
  | 'success'
  | 'failure'
  | 'cancelled'
  | 'awaiting-approval'
  | 'awaiting-input'
  | 'denied'
  | 'budget-alert'
  | 'budget-exceeded'
  | 'delegation'
  | 'skill'
  | 'warning';

/**
 * One projected step in a run trace. Wraps the raw `AgentRunEvent` (kept
 * verbatim in `event`, so no information is ever dropped) plus derived,
 * render-friendly fields.
 */
export interface TraceStep {
  id: string;
  type: AgentRunEventType;
  sequence: number;
  timestamp: string;
  outcome: TraceStepOutcome;
  title: string;
  detail?: string;
  toolCallId?: string;
  delegatedRunId?: string;
  event: AgentRunEvent;
}

/**
 * Full projection of a run's event stream: ordered steps plus fields
 * derived from lifecycle/delegation events, kept in sync as events arrive.
 */
export interface RunTrace {
  runId: string;
  rootRunId?: string;
  parentRunId?: string;
  tenantId?: string;
  steps: TraceStep[];
  state: 'idle' | 'loading' | 'streaming' | 'awaiting-approval' | 'awaiting-input' | 'completed' | 'failed' | 'cancelled' | 'finished';
  lastSequence: number;
}

export const EVENT_TYPE_OUTCOME: Record<AgentRunEventType, TraceStepOutcome> = {
  [AgentRunEventType.RunCreated]: 'info',
  [AgentRunEventType.RunStarted]: 'progress',
  [AgentRunEventType.AgentStarted]: 'progress',
  [AgentRunEventType.ContextAssemblyStarted]: 'progress',
  [AgentRunEventType.RetrievalCompleted]: 'success',
  [AgentRunEventType.ModelRequestStarted]: 'progress',
  [AgentRunEventType.OutputCheckStarted]: 'progress',
  [AgentRunEventType.OutcomeEvaluated]: 'info',
  [AgentRunEventType.OutputDeltaProduced]: 'progress',
  [AgentRunEventType.ReasoningDeltaProduced]: 'progress',
  [AgentRunEventType.ToolCallRequested]: 'progress',
  [AgentRunEventType.ApprovalRequested]: 'awaiting-approval',
  [AgentRunEventType.ToolCallStarted]: 'progress',
  [AgentRunEventType.ToolCallProgressed]: 'progress',
  [AgentRunEventType.ToolCallCompleted]: 'success',
  [AgentRunEventType.DelegationStarted]: 'delegation',
  [AgentRunEventType.DelegationCompleted]: 'delegation',
  [AgentRunEventType.UsageRecorded]: 'info',
  [AgentRunEventType.ArtifactProduced]: 'success',
  [AgentRunEventType.RunCompleted]: 'success',
  [AgentRunEventType.RunFailed]: 'failure',
  [AgentRunEventType.RunCancelled]: 'cancelled',
  [AgentRunEventType.ToolAuthorizationDenied]: 'denied',
  [AgentRunEventType.BudgetExceeded]: 'budget-exceeded',
  [AgentRunEventType.BudgetAlert]: 'budget-alert',
  [AgentRunEventType.ContextCompacted]: 'info',
  [AgentRunEventType.ContextLimitExceeded]: 'failure',
  [AgentRunEventType.SkillActivated]: 'skill',
  [AgentRunEventType.SkillSearchPerformed]: 'info',
  [AgentRunEventType.DomainStageCompleted]: 'info',
  [AgentRunEventType.CitationsRecorded]: 'info',
  [AgentRunEventType.AttachmentsStaged]: 'info',
  [AgentRunEventType.BackgroundActionRequested]: 'info',
  [AgentRunEventType.BackgroundActionApproved]: 'info',
  [AgentRunEventType.BackgroundActionRejected]: 'denied',
  [AgentRunEventType.BackgroundActionStarted]: 'progress',
  [AgentRunEventType.BackgroundActionSucceeded]: 'success',
  [AgentRunEventType.BackgroundActionFailed]: 'failure',
  [AgentRunEventType.BackgroundActionCancelled]: 'cancelled',
  [AgentRunEventType.BackgroundActionExpired]: 'info',
  [AgentRunEventType.BackgroundActionProgress]: 'progress',
  // A hook that fails only skips: it is a warning, never a failure of the run.
  [AgentRunEventType.HookStarted]: 'info',
  [AgentRunEventType.HookCompleted]: 'success',
  [AgentRunEventType.HookFailed]: 'warning',
  [AgentRunEventType.ApprovalDecided]: 'info',
  [AgentRunEventType.SkillRestored]: 'skill',
  [AgentRunEventType.GenerationRecorded]: 'info',
  [AgentRunEventType.UserQuestionAsked]: 'awaiting-input',
  [AgentRunEventType.UserQuestionAnswered]: 'info',
};
