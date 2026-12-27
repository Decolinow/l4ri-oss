import type { ApprovalChange, ApprovalRequirement } from '../../types/chat';
import { t, msg } from '../../i18n';

/** Shapes and helpers of the approvals inbox API (`/api/lari/approvals`). */

export interface PendingApproval {
  runId: string;
  rootRunId?: string | null;
  sessionId?: string | null;
  agentId: string;
  agentName: string;
  toolCallId: string;
  toolName: string;
  risk?: string | null;
  /** `tool` for a model tool call, `cli` for an operation an external CLI agent asked to run. */
  kind: 'tool' | 'cli';
  argumentsSummary?: string | null;
  /** The full arguments, redacted by the runtime (`***` is a hidden value); null when the tool does not share them. */
  arguments?: Record<string, unknown> | null;
  /** True when the runtime cut a value of `arguments` to fit. */
  argumentsTruncated?: boolean;
  /** Paths of the cut values (`sections[2].instruction`). */
  argumentsTruncatedFields?: string[] | null;
  requestedBy: string;
  /** The name kept for who asked, also after the account is gone. */
  requestedByName?: string | null;
  requestedAt: string;
  expiresAt?: string | null;
  requiresPrivilege: boolean;
  canApprove: boolean;
  /** The caller lacks a permission of the tool's area: the arguments and the request are not given. */
  missingAccess?: boolean;
  /** The caller holds the permission but asked for this, so another person has to approve it. */
  requiresAnotherPerson?: boolean;
  /** Nobody else could approve: the caller may, with an authenticator code and a reason. */
  canSelfApproveWithCode?: boolean;
  approvalRequirement?: ApprovalRequirement | null;
  /** The message that originated the call; null when the run has none. */
  request?: string | null;
  /** What the call changes in the stored record, before and after. */
  changes?: ApprovalChange[] | null;
  /** What the call would make, when the server can preview the tool. */
  preview?: ApprovalPreview | null;
  /** The server previews this tool but could not show it to this reader. */
  previewUnavailable?: boolean;
}

export interface ApprovalPreview {
  subject?: string | null;
  version?: number | null;
  brandId?: string | null;
  lines: string[];
  seconds?: number | null;
  estimatedMinutes?: number | null;
  /** What the call names no longer exists. */
  missing: boolean;
}

export interface DecidedApproval {
  runId: string;
  sessionId?: string | null;
  agentId?: string | null;
  agentName?: string | null;
  toolCallId: string;
  toolName?: string | null;
  risk?: string | null;
  argumentsSummary?: string | null;
  requestedBy?: string | null;
  requestedByName?: string | null;
  decision: 'approved' | 'rejected';
  decidedBy?: string | null;
  decidedByName?: string | null;
  decidedAt: string;
  reason?: string | null;
  /** The channel the decision arrived through; absent for one taken on a screen. */
  decidedVia?: string | null;
  /** The channel the request was sent through; absent when it was only shown on screens. */
  sentVia?: string | null;
}

export interface ApprovalPage<T> {
  total: number;
  truncated: boolean;
  items: T[];
}

/** Risk levels that ask for a second confirmation before an approval is sent. */
export function needsApprovalConfirmation(approval: Pick<PendingApproval, 'risk' | 'requiresPrivilege'>): boolean {
  return approval.requiresPrivilege || approval.risk === 'Destructive' || approval.risk === 'Privileged';
}

export const RISK_TONES = {
  ReadOnly: 'neutral',
  Write: 'warning',
  Destructive: 'error',
  Privileged: 'error',
} as const;

export const MIN_DENY_REASON_LENGTH = 3;
export const MAX_DENY_REASON_LENGTH = 500;

/** True for the runtime messages that mean the call is no longer waiting (already decided, run moved on, expired). */
export function isAlreadyDecidedMessage(message: string | undefined): boolean {
  return !message || /already|no longer|not awaiting|not waiting|not pending|expire|decided/i.test(message);
}

/** Why the person may not approve a call: they asked for it themselves, or they lack the permission. */
export function approveBlockedText(call: { requiresAnotherPerson?: boolean; missingAccess?: boolean }): string {
  if (call.missingAccess) return t('This action needs a permission of its area that your account does not have, so you cannot see or approve it. You can deny it.');
  return call.requiresAnotherPerson
    ? t('You asked for this, so another person has to approve it. You can deny it.')
    : t('Only an Administrator or Operator profile, or someone with “Approve privileged tools”, can approve this action. Ask one of them, or deny it.');
}

/**
 * The sentence shown when a decision could not be recorded. The statuses are the ones of the run-level approval endpoints:
 * 403 a privileged tool without the privileged approval permission, 404 a run that is gone or not the user's, 409 a call
 * that is no longer waiting (already decided, expired, or the run moved on).
 */
export function decisionFailureMessage(status: number, serverMessage: string | undefined, action: 'approve' | 'deny'): string {
  switch (status) {
    case 403:
      return t('Only an Administrator or Operator profile, or someone with “Approve privileged tools”, can approve this action. Ask one of them, or deny it.');
    case 404:
      return t('This approval is no longer available to you: the run was removed, or it belongs to another user or workspace.');
    case 409:
      if (serverMessage && /expire/i.test(serverMessage)) return t('This approval expired before it was decided, so the run was ended.');
      // A 409 is also the refusal of a rule (the requester of a run may not approve its privileged call): show the server's
      // own sentence then, and the "already decided" wording only when that is what the server says (or says nothing).
      return serverMessage && !isAlreadyDecidedMessage(serverMessage)
        ? serverMessage
        : t('Someone already decided this call, or the run is no longer waiting. The list has been refreshed.');
    case 401:
      return t('Your session has expired. Sign in again to continue.');
    default:
      return serverMessage || (action === 'approve' ? t('Could not approve the tool call ({status}).', { status }) : t('Could not deny the tool call ({status}).', { status }));
  }
}

export type FollowedRunState = 'continuing' | 'completed' | 'failed' | 'cancelled' | 'waiting' | 'asking' | 'unknown';

interface WireEvent {
  type?: unknown;
  sequence?: unknown;
  data?: unknown;
  message?: unknown;
}

export interface FollowedRunOutcome {
  state: FollowedRunState;
  /** For a run that ended on a budget or context limit (or failed with a message): why it stopped. */
  reason?: string;
}

/** Events that end a run without a `RunFailed`: the runtime finishes the run on a lone budget or context-limit event. */
const LIMIT_REASONS: Readonly<Record<string, string>> = {
  BudgetExceeded: msg('The run stopped because a budget limit was reached.'),
  ContextLimitExceeded: msg('The run stopped because the context limit was reached.'),
};

/**
 * Where a run stands after a decision, read from its event list: it keeps "continuing" until a terminal event, or a newer
 * approval request (the run paused again, on another call), appears after the approval request that was decided.
 * `RunCompleted`, `RunFailed`, `RunCancelled`, `BudgetExceeded` and `ContextLimitExceeded` are terminal, as in the run trace.
 */
export function followedRunOutcome(events: readonly WireEvent[], decidedCallId: string): FollowedRunOutcome {
  const sequence = (event: WireEvent) => (typeof event.sequence === 'number' ? event.sequence : 0);
  const requests = events.filter((event) => event.type === 'ApprovalRequested');
  const decided = requests.filter((event) => {
    const data = event.data as { toolCallId?: unknown } | null | undefined;
    return data?.toolCallId === decidedCallId;
  });
  const baseline = decided.length > 0
    ? Math.max(...decided.map(sequence))
    : requests.length > 0 ? Math.max(...requests.map(sequence)) : 0;
  const after = events.filter((event) => sequence(event) > baseline);
  const messageOf = (event: WireEvent) => (typeof event.message === 'string' && event.message.trim() ? event.message.trim() : undefined);
  const failed = after.find((event) => event.type === 'RunFailed');
  if (failed) return { state: 'failed', reason: messageOf(failed) };
  const limit = after.find((event) => typeof event.type === 'string' && event.type in LIMIT_REASONS);
  if (limit) {
    const base = LIMIT_REASONS[limit.type as string];
    const detail = messageOf(limit);
    return { state: 'failed', reason: detail ? `${t(base)} ${detail}` : t(base) };
  }
  if (after.some((event) => event.type === 'RunCancelled')) return { state: 'cancelled' };
  if (after.some((event) => event.type === 'RunCompleted')) return { state: 'completed' };
  if (after.some((event) => event.type === 'ApprovalRequested')) return { state: 'waiting' };
  const count = (type: string) => after.filter((event) => event.type === type).length;
  if (count('UserQuestionAsked') > count('UserQuestionAnswered')) return { state: 'asking' };
  return { state: 'continuing' };
}

export function followedRunState(events: readonly WireEvent[], decidedCallId: string): FollowedRunState {
  return followedRunOutcome(events, decidedCallId).state;
}
