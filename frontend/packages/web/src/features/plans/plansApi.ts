import { msg, t, tn } from '../../i18n';
import { PERMISSIONS } from '../admin/adminPermissions';

export { PERMISSIONS };

export type PlanStatus =
  | 'Drafting' | 'Draft' | 'AwaitingApproval' | 'Running' | 'Paused' | 'Verifying' | 'Completed' | 'Failed' | 'Cancelled';
export type TaskStatus =
  | 'Pending' | 'Ready' | 'Running' | 'WaitingForInput' | 'Verifying' | 'Done' | 'Failed' | 'Blocked' | 'Skipped' | 'Cancelled';
export type DoneCheckKind = 'Rubric' | 'ToolCheck' | 'Artifact' | 'Human';

export interface PlanLimits {
  maxPlanCostUsd: number;
  /** A .NET TimeSpan: `[d.]hh:mm:ss`. */
  maxPlanDuration: string;
  maxTasks: number;
  maxParallelTasks: number;
  maxAttemptsPerTask: number;
  maxContinuationsPerAttempt: number;
  maxInfraRetries: number;
  maxReplans: number;
  taskStallTimeout: string;
  questionTimeout: string;
  plannerModel: string;
  verifierModel?: string | null;
  autoApproveUnderUsd: number;
  /** Empty or null: no advisor. */
  advisorModel?: string | null;
  advisorMaxUsesPerTask?: number;
  [key: string]: unknown;
}

export interface DoneCheck {
  kind: DoneCheckKind;
  description: string;
  criteria?: { name: string; description?: string }[];
  toolName?: string | null;
  artifactKind?: string;
  minCount?: number;
}

export interface CriterionVerdict { criterion: string; passed: boolean; reason: string; score?: number | null }

export interface TaskAttempt {
  number: number;
  startedAt: string;
  finishedAt?: string | null;
  runIds?: string[];
  costUsd?: number;
  verdict?: string | null;
  verdictReasons?: CriterionVerdict[];
  endReason?: string | null;
}

export interface PlanArtifact { kind: 'File' | 'Media' | 'Record'; id: string; name?: string | null; mediaType?: string | null }

export interface PlanTask {
  id: string;
  title: string;
  instructions: string;
  status: TaskStatus;
  assignee?: { kind: 'Agent' | 'Self' | 'Human'; agentId?: string | null; role?: string | null };
  assigneeName?: string | null;
  dependsOn?: string[];
  doneWhen?: DoneCheck[];
  estimatedUsd?: number;
  attempts?: TaskAttempt[];
  outputs?: { summary: string; artifacts?: PlanArtifact[] } | null;
  notes?: { at: string; text: string }[];
  skippedReason?: string | null;
  manualCompletion?: { by: string; reason: string; at: string } | null;
  /** Null when the agent reaches more than the server can list. */
  writeTools?: string[] | null;
  /** From the server: the task waits for a person, and whether this person may answer. */
  needsHumanCheck?: boolean;
  canVerify?: boolean;
}

export interface Plan {
  id: string;
  title: string;
  goal: string;
  status: PlanStatus;
  version: number;
  limits?: PlanLimits;
  tasks: PlanTask[];
  spentUsd?: number;
  estimatedUsd?: number;
  pausedReason?: string | null;
  statusReason?: string | null;
  problems?: { code: string; message: string; taskId?: string | null }[];
  createdAt?: string;
  startedAt?: string | null;
  finishedAt?: string | null;
  finalReport?: string | null;
  sessionId?: string | null;
  writeTools?: string[];
  /** List answers give the counts, the cost limit and the tasks that need someone instead of the tasks. */
  doneCount?: number;
  taskCount?: number;
  maxPlanCostUsd?: number;
  attentionTasks?: string[];
  canManage?: boolean;
  canApprove?: boolean;
}

export interface PlanEvent { sequence: number; kind: string; at: string; summary: string; taskId?: string | null }

export const PLAN_STATUS_LABELS: Record<PlanStatus, string> = {
  Drafting: msg('Being planned'),
  Draft: msg('Draft'),
  AwaitingApproval: msg('Awaiting approval'),
  Running: msg('Running'),
  Paused: msg('Paused'),
  Verifying: msg('Checking the result'),
  Completed: msg('Completed'),
  Failed: msg('Failed'),
  Cancelled: msg('Cancelled'),
};

export const PLAN_STATUS_TONES = {
  Drafting: 'info', Draft: 'neutral', AwaitingApproval: 'warning', Running: 'info', Paused: 'warning', Verifying: 'info',
  Completed: 'success', Failed: 'error', Cancelled: 'neutral',
} as const;

export const TASK_STATUS_LABELS: Record<TaskStatus, string> = {
  WaitingForInput: msg('Needs you'),
  Failed: msg('Failed'),
  Running: msg('Running'),
  Verifying: msg('Being checked'),
  Ready: msg('Ready to start'),
  Pending: msg('Waiting for other tasks'),
  Blocked: msg('Blocked'),
  Done: msg('Completed'),
  Skipped: msg('Skipped'),
  Cancelled: msg('Cancelled'),
};

export const TASK_STATUS_TONES = {
  WaitingForInput: 'warning', Failed: 'error', Running: 'info', Verifying: 'info', Ready: 'neutral', Pending: 'neutral',
  Blocked: 'warning', Done: 'success', Skipped: 'neutral', Cancelled: 'neutral',
} as const;

/** The order of the task groups: what needs a person first, what is finished last. */
export const TASK_GROUP_ORDER = Object.keys(TASK_STATUS_LABELS) as TaskStatus[];

export const EVENT_LABELS: Record<string, string> = {
  Created: msg('Plan created'), Validated: msg('Plan checked'), Approved: msg('Plan approved'), Rejected: msg('Plan rejected'),
  TaskReleased: msg('Task ready'), TaskStarted: msg('Task started'), TaskReported: msg('Task reported'),
  TaskVerified: msg('Task checked'), TaskRetried: msg('Task retried'), Replanned: msg('Plan changed by the planner'),
  Edited: msg('Plan edited'), Paused: msg('Plan paused'), Resumed: msg('Plan resumed'), LimitReached: msg('Limit reached'),
  Completed: msg('Plan completed'), Failed: msg('Plan failed'), Cancelled: msg('Plan cancelled'),
};

export const VERDICT_LABELS: Record<string, string> = {
  Satisfied: msg('Passed'), NeedsRevision: msg('Needs changes'), Failed: msg('Cannot be checked as written'),
  MaxAttemptsReached: msg('No attempts left'), Interrupted: msg('Check interrupted'), NeedsHuman: msg('A person has to check it'),
};

/** The fixed sentences the server writes in the plan journal; anything else is shown as written. */
const EVENT_SENTENCES = new Set<string>([
  msg('Plan created.'),
  msg('The plan was approved.'),
  msg('Resumed.'),
  msg('Cancelled.'),
  msg('The plan was changed as many times as allowed.'),
  msg('A question got no answer in time.'),
  msg('The assignee finished; checking.'),
  msg('The run was cancelled.'),
  msg('A spending budget stopped the run.'),
  msg('The run failed; the attempt was used.'),
  msg('The run was lost or the provider failed.'),
  msg('The task made no progress.'),
  msg('A run stopped at a limit is continued.'),
  msg('The assignee cannot be used.'),
  msg('The plan could not be changed; a person has to decide.'),
  msg('Completed.'),
  msg('A person has to check the result of the plan.'),
  msg('Planning failed.'),
  msg('The plan has problems and stays a draft.'),
  msg('The planner could not be called. Check the AI provider of the default agent.'),
  msg('The planner call failed.'),
  msg('Planning was cancelled.'),
  msg('The planner could not be called to change the plan; a person has to decide.'),
  msg('Paused, stopping the running tasks.'),
  msg('Paused; the running tasks finish.'),
  msg('Checked by a person'),
  msg('Waiting for a person.'),
  msg('The tool shows it.'),
  msg('The tool did not answer; check it by hand.'),
  msg('The tool did not answer with JSON.'),
]);

const PAUSE_SENTENCES: Record<string, string> = {
  Budget: msg('Cost limit reached'), Duration: msg('Time limit reached'), User: msg('Paused by a person'),
  NeedsInput: msg('Needs a decision from you'), ReplansExhausted: msg('Changed too many times: needs you'),
};

/** The task of a journal line: its id, or the one the server's own "Task t4 reported." names. */
export const eventTaskId = (event: PlanEvent): string | undefined =>
  event.taskId ?? /^Task (\S+) (?:reported|noted)\.$/.exec(event.summary)?.[1];

const FINAL_CHECK_FAILED = msg('The result did not pass the final check. Resume accepts it as it is; cancel the plan to discard it.');

export function eventText(summary: string): string {
  if (EVENT_SENTENCES.has(summary)) return t(summary);
  if (summary.startsWith(FINAL_CHECK_FAILED)) return t(FINAL_CHECK_FAILED) + summary.slice(FINAL_CHECK_FAILED.length);
  // The title of the event already names the task.
  // Likewise for an edit, and for what a task's own run says about itself.
  const paused = /^Paused: (\w+?)(?: limit reached)?\.$/.exec(summary)?.[1];
  if (paused && PAUSE_SENTENCES[paused]) return t(PAUSE_SENTENCES[paused]);
  const missing = /^(\S+) does not show what is expected at (.+)\.$/.exec(summary);
  if (missing) return t('{tool} does not show what is expected at {path}.', { tool: missing[1], path: missing[2] });
  const delivered = /^(\d+) of (\d+) \w+ artifacts delivered\.$/.exec(summary);
  if (delivered) return t('{count} of {min} deliveries received.', { count: delivered[1], min: delivered[2] });
  // The title of the event says the task is done again.
  if (/^Task [\s\S]*? is done again\.$/.test(summary)) return '';
  if (summary.startsWith('Started: ') || summary.startsWith('Edited: ') || /^Task \S+ (reported|noted)\.$/.test(summary)) return '';
  const person = /^Task [\s\S]*? was (approved|rejected) by a person\.$/.exec(summary)?.[1];
  if (person) return person === 'approved' ? t('Approved by a person.') : t('Rejected by a person.');
  const validated = /^Plan validated with (\d+) tasks\.$/.exec(summary)?.[1];
  if (validated) return tn(Number(validated), 'Plan validated with {count} task.', 'Plan validated with {count} tasks.');
  const verdict = /^Checked: (\w+)\.$/.exec(summary)?.[1];
  if (verdict && VERDICT_LABELS[verdict]) return t(VERDICT_LABELS[verdict]);
  const count = /^Plan created with (\d+) tasks\.$/.exec(summary)?.[1];
  if (count) return tn(Number(count), 'Plan created with {count} task.', 'Plan created with {count} tasks.');
  const reason = /^(?:The plan was rejected|Cancelled|Task .*? was (?:marked done|skipped)): ([\s\S]*)$/.exec(summary)?.[1];
  return reason ? t('Reason: {reason}', { reason }) : summary;
}

export const isFinished = (status: PlanStatus) => status === 'Completed' || status === 'Failed' || status === 'Cancelled';

/** A task a replan or an edit may still change (same rule as the server). */
export const isEditableTask = (status: TaskStatus) =>
  status === 'Pending' || status === 'Ready' || status === 'Blocked' || status === 'Failed';

/** Enums travel as names; an answer written in another casing (or snake case) still reads. */
function canonical<T extends string>(value: unknown, known: readonly T[]): T {
  const key = String(value ?? '').replace(/[_-]/g, '').toLowerCase();
  return known.find((candidate) => candidate.toLowerCase() === key) ?? (String(value ?? '') as T);
}

/** A list item is the summary itself; a detail keeps the summary under `plan` beside the limits and the tasks. */
export function readPlan(data: unknown): Plan {
  const { plan: summary, ...rest } = (data ?? {}) as Record<string, unknown> & { plan?: object };
  const plan = { ...summary, ...rest } as unknown as Plan;
  return {
    ...plan,
    status: canonical(plan.status, Object.keys(PLAN_STATUS_LABELS) as PlanStatus[]),
    limits: plan.limits ?? (plan.maxPlanCostUsd === undefined ? undefined : { maxPlanCostUsd: plan.maxPlanCostUsd } as PlanLimits),
    tasks: (plan.tasks ?? []).map((task) => ({
      ...task,
      assigneeName: task.assigneeName ?? (task.assignee as { name?: string | null } | undefined)?.name,
      status: canonical(task.status, TASK_GROUP_ORDER),
      doneWhen: (task.doneWhen ?? []).map((check) => ({
        ...check,
        kind: canonical(check.kind, ['Rubric', 'ToolCheck', 'Artifact', 'Human'] as const),
      })),
    })),
  };
}

export function readItems<T>(data: unknown): T[] {
  if (Array.isArray(data)) return data as T[];
  const items = (data as { items?: unknown })?.items;
  return Array.isArray(items) ? (items as T[]) : [];
}

export function progressOf(plan: Plan): { done: number; total: number } {
  if (!plan.tasks.length) return { done: plan.doneCount ?? 0, total: plan.taskCount ?? 0 };
  const live = plan.tasks.filter((task) => task.status !== 'Skipped');
  return { done: live.filter((task) => task.status === 'Done').length, total: live.length };
}

/** The task that waits for a person: an approval or a question, or a human criterion to confirm. */
export function needsPerson(task: PlanTask): boolean {
  return task.status === 'WaitingForInput' || humanCheckPending(task);
}

export function humanCheckPending(task: PlanTask): boolean {
  if (task.needsHumanCheck !== undefined) return task.needsHumanCheck;
  if (task.status !== 'Verifying') return false;
  const last = task.attempts?.[task.attempts.length - 1];
  return last?.verdict === 'NeedsHuman' || (task.doneWhen ?? []).some((check) => check.kind === 'Human');
}

export const estimatedOf = (plan: Plan) => plan.estimatedUsd ?? plan.tasks.reduce((sum, task) => sum + (task.estimatedUsd ?? 0), 0);

/** A plan stopped until a person says what to do, or one with a task that waits for them. */
export function needsDecision(plan: Plan): boolean {
  if (isFinished(plan.status) || plan.status === 'AwaitingApproval' || plan.status === 'Draft') return false;
  return plan.tasks.some(needsPerson)
    || (plan.status === 'Paused' && (plan.pausedReason === 'NeedsInput' || plan.pausedReason === 'ReplansExhausted'));
}

export const PLAN_BADGE_LABELS: Record<PlanStatus | 'NeedsDecision', string> = { ...PLAN_STATUS_LABELS, NeedsDecision: msg('Needs a decision') };
export const PLAN_BADGE_TONES = { ...PLAN_STATUS_TONES, NeedsDecision: 'warning' } as const;
export const badgeOf = (plan: Plan): PlanStatus | 'NeedsDecision' => (needsDecision(plan) ? 'NeedsDecision' : plan.status);

/** The journal line that says why a paused or cancelled plan stopped: a limit pauses with its own kind of event. */
export function stopEvent(status: PlanStatus, events: readonly PlanEvent[]): PlanEvent | undefined {
  if (status !== 'Paused' && status !== 'Cancelled') return undefined;
  return [...events]
    .filter((event) => event.kind === status || (status === 'Paused' && event.kind === 'LimitReached'))
    .sort((a, b) => b.sequence - a.sequence)[0];
}

/** Why a plan needs attention, in words; empty when it does not. */
export function attentionOf(plan: Plan): string {
  if (plan.status === 'AwaitingApproval') return t('Waiting for your approval');
  if (plan.status === 'Draft') return plan.problems?.length ? t('Draft with a problem') : plan.statusReason ?? '';
  if (plan.status === 'Failed') return plan.statusReason ?? '';
  const title = plan.tasks.find(needsPerson)?.title ?? plan.attentionTasks?.[0];
  if (title) return t('The task {task} needs you', { task: title });
  if (plan.status === 'Paused') {
    switch (plan.pausedReason) {
      case 'Budget': return t('Cost limit reached');
      case 'Duration': return t('Time limit reached');
      case 'NeedsInput': return t('Needs a decision from you');
      case 'ReplansExhausted': return t('Changed too many times: needs you');
      default: return t('Paused by a person');
    }
  }
  return '';
}

/** Parses `[d.]hh:mm:ss` into minutes. */
export function spanMinutes(span: string | undefined): number {
  const match = /^(?:(\d+)\.)?(\d{1,2}):(\d{2})(?::(\d{2}))?/.exec(span ?? '');
  if (!match) return 0;
  return Number(match[1] ?? 0) * 1440 + Number(match[2]) * 60 + Number(match[3]);
}

export function minutesToSpan(minutes: number): string {
  const whole = Math.max(0, Math.round(minutes));
  const days = Math.floor(whole / 1440);
  const pad = (value: number) => String(value).padStart(2, '0');
  const clock = `${pad(Math.floor((whole % 1440) / 60))}:${pad(whole % 60)}:00`;
  return days ? `${days}.${clock}` : clock;
}

/** The time a plan has run, `1 d 2 h` / `3 h 5 min` / `4 min`. */
export function elapsedText(plan: Plan, now = Date.now()): string {
  if (!plan.startedAt) return '';
  const end = plan.finishedAt ? Date.parse(plan.finishedAt) : now;
  const minutes = Math.max(0, Math.round((end - Date.parse(plan.startedAt)) / 60000));
  if (minutes >= 1440) return `${Math.floor(minutes / 1440)} d ${Math.floor((minutes % 1440) / 60)} h`;
  if (minutes >= 60) return `${Math.floor(minutes / 60)} h ${minutes % 60} min`;
  return `${minutes} min`;
}

export const planUrl = (planId: string, suffix = '') => `/api/lari/plans/${encodeURIComponent(planId)}${suffix}`;

export const jsonBody = (method: string, body?: unknown): RequestInit => ({
  method,
  ...(body === undefined ? {} : { headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) }),
});
