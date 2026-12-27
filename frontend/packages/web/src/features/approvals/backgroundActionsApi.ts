/** Shapes and helpers of the background actions API (`/api/lari/approvals/background`): durable tool calls that run outside the agent run. */
import { isAlreadyDecidedMessage, type DecidedApproval, type PendingApproval } from './approvalsApi';
import { t, msg } from '../../i18n';

export type BackgroundActionStatus =
  | 'PendingApproval' | 'Approved' | 'Running' | 'Succeeded' | 'Failed' | 'Rejected' | 'Expired' | 'Cancelled';

export const BACKGROUND_STATUSES: readonly BackgroundActionStatus[] = [
  'PendingApproval', 'Approved', 'Running', 'Succeeded', 'Failed', 'Rejected', 'Expired', 'Cancelled',
];

export const BACKGROUND_STATUS_LABELS: Readonly<Record<BackgroundActionStatus, string>> = {
  PendingApproval: msg('Pending approval'),
  Approved: msg('Approved, queued'),
  Running: msg('Running'),
  Succeeded: msg('Succeeded'),
  Failed: msg('Failed'),
  Rejected: msg('Denied'),
  Expired: msg('Expired'),
  Cancelled: msg('Cancelled'),
};

export const BACKGROUND_STATUS_TONES = {
  PendingApproval: 'warning',
  Approved: 'info',
  Running: 'info',
  Succeeded: 'success',
  Failed: 'error',
  Rejected: 'error',
  Expired: 'neutral',
  Cancelled: 'neutral',
} as const;

/** One background action as the API returns it. */
export interface BackgroundAction {
  id: string;
  kind: 'background';
  status: BackgroundActionStatus;
  toolName: string;
  risk?: string | null;
  annotation?: string | null;
  argumentsSummary?: string | null;
  /** The message that originated the call; only for a pending action. */
  request?: string | null;
  /** The full arguments, redacted by the runtime (`***` is a hidden value); null when the tool does not share them. */
  arguments?: Record<string, unknown> | null;
  /** True when the runtime cut a value of `arguments` to fit. */
  argumentsTruncated?: boolean;
  /** Paths of the cut values (`sections[2].instruction`). */
  argumentsTruncatedFields?: string[] | null;
  agentId: string;
  agentName?: string | null;
  runId: string;
  rootRunId?: string | null;
  sessionId?: string | null;
  requestedBy: string;
  requestedByName?: string | null;
  requestedAt: string;
  expiresAt?: string | null;
  requiresApproval: boolean;
  decidedBy?: string | null;
  decidedByName?: string | null;
  decidedAt?: string | null;
  decisionReason?: string | null;
  startedAt?: string | null;
  finishedAt?: string | null;
  attempts: number;
  result?: string | null;
  resultTruncated?: boolean;
  resultReference?: string | null;
  error?: string | null;
  errorCode?: string | null;
  requiresPrivilege: boolean;
  canApprove: boolean;
  /** The caller holds the permission but asked for this, so another person has to approve it. */
  requiresAnotherPerson?: boolean;
  canSelfApproveWithCode?: boolean;
  canCancel: boolean;
}

export interface BackgroundTimelineEntry {
  event: string;
  at: string;
  detail?: string | null;
  by?: string | null;
}

export interface BackgroundActionDetail {
  action: BackgroundAction;
  timeline: BackgroundTimelineEntry[];
}

export interface BackgroundActionPage {
  items: BackgroundAction[];
  hasMore: boolean;
  limit: number;
  offset: number;
}

export type BackgroundView = 'pending' | 'history';

export const BACKGROUND_BASE = '/api/lari/approvals/background';

/** The list URL for one view. */
export function backgroundListUrl(view: BackgroundView, limit: number): string {
  return `${BACKGROUND_BASE}?view=${view}&limit=${limit}`;
}

export function backgroundActionUrl(id: string, verb?: 'approve' | 'deny' | 'cancel'): string {
  const base = `${BACKGROUND_BASE}/${encodeURIComponent(id)}`;
  return verb ? `${base}/${verb}` : base;
}

/** True while a background action has not reached a final status. */
export function isActiveBackgroundStatus(status: BackgroundActionStatus): boolean {
  return status === 'PendingApproval' || status === 'Approved' || status === 'Running';
}

/** The sentence shown when a decision on a background action failed (400/403/404/409 are the API's documented answers). */
export function backgroundDecisionFailureMessage(
  status: number,
  serverMessage: string | undefined,
  action: 'approve' | 'deny' | 'cancel',
): string {
  switch (status) {
    case 400:
      return serverMessage || t('A reason is required to deny a background action.');
    case 403:
      return t('Only an Administrator or Operator profile, or someone with “Approve privileged tools”, can approve this action. Ask one of them, or deny it.');
    case 404:
      return t('This background action is no longer available to you: it was removed, or it belongs to another user or workspace.');
    case 409:
      return action === 'cancel'
        ? t('This action already started or finished, so it cannot be cancelled. The list has been refreshed.')
        : serverMessage && /expire/i.test(serverMessage)
          ? t('This action expired before it was decided.')
          : serverMessage && !isAlreadyDecidedMessage(serverMessage)
            ? serverMessage
            : t('Someone already decided this action, or it is no longer pending. The list has been refreshed.');
    case 401:
      return t('Your session has expired. Sign in again to continue.');
    default:
      if (serverMessage) return serverMessage;
      if (action === 'approve') return t('Could not approve the background action ({status}).', { status });
      if (action === 'deny') return t('Could not deny the background action ({status}).', { status });
      return t('Could not cancel the background action ({status}).', { status });
  }
}

/** Which kinds of approval the inbox shows. */
export type InboxKindFilter = 'all' | 'inline' | 'background';

/**
 * One row of the merged inbox. Inline approvals (a run waiting for a tool call decision) and background actions come from two
 * endpoints with different shapes; the page merges them into rows so one table, one filter bar and one ordering serve both.
 *
 * Paging approach: each source is read once, newest page first, up to a fixed limit; the rows are merged and sorted newest first
 * by `at` (the request time while pending, the end of the action or the decision time in the history). A source that had more
 * items than it returned is reported by the page, so the screen can say the list is partial instead of silently cutting it.
 */
export interface InboxRow {
  key: string;
  source: 'inline' | 'background';
  toolName: string;
  risk?: string | null;
  argumentsSummary?: string | null;
  agentId?: string | null;
  agentName?: string | null;
  runId: string;
  requestedBy?: string | null;
  requestedByName?: string | null;
  /** Sort time: requested time while pending, decision or finish time in the history. */
  at: string;
  inlinePending?: PendingApproval;
  inlineDecided?: DecidedApproval;
  background?: BackgroundAction;
}

const byNewest = (left: InboxRow, right: InboxRow) => {
  const order = new Date(right.at).getTime() - new Date(left.at).getTime();
  return Number.isNaN(order) || order === 0 ? left.key.localeCompare(right.key) : order;
};

// The pending queue keeps the order it always had: the call that has waited longest is first.
const byOldest = (left: InboxRow, right: InboxRow) => {
  const order = new Date(left.at).getTime() - new Date(right.at).getTime();
  return Number.isNaN(order) || order === 0 ? left.key.localeCompare(right.key) : order;
};

function backgroundRow(item: BackgroundAction): InboxRow {
  return {
    key: `background:${item.id}`,
    source: 'background',
    toolName: item.toolName,
    risk: item.risk,
    argumentsSummary: item.argumentsSummary,
    agentId: item.agentId,
    agentName: item.agentName,
    runId: item.runId,
    requestedBy: item.requestedBy,
    requestedByName: item.requestedByName,
    at: item.finishedAt ?? item.decidedAt ?? item.requestedAt,
    background: item,
  };
}

export function pendingRows(inline: readonly PendingApproval[], background: readonly BackgroundAction[]): InboxRow[] {
  const rows: InboxRow[] = [
    ...inline.map((item): InboxRow => ({
      key: `inline:${item.runId}:${item.toolCallId}`,
      source: 'inline',
      toolName: item.toolName,
      risk: item.risk,
      argumentsSummary: item.argumentsSummary,
      agentId: item.agentId,
      agentName: item.agentName,
      runId: item.runId,
      requestedBy: item.requestedBy,
      requestedByName: item.requestedByName,
      at: item.requestedAt,
      inlinePending: item,
    })),
    // A pending action is still waiting: its time is when it was requested.
    ...background.filter((item) => item.status === 'PendingApproval').map((item) => ({ ...backgroundRow(item), at: item.requestedAt })),
  ];
  return rows.sort(byOldest);
}

export function historyRows(inline: readonly DecidedApproval[], background: readonly BackgroundAction[]): InboxRow[] {
  const rows: InboxRow[] = [
    ...inline.map((item): InboxRow => ({
      key: `inline:${item.runId}:${item.toolCallId}:${item.decidedAt}`,
      source: 'inline',
      toolName: item.toolName ?? '',
      risk: item.risk,
      argumentsSummary: item.argumentsSummary,
      agentId: item.agentId,
      agentName: item.agentName,
      runId: item.runId,
      requestedBy: item.requestedBy,
      requestedByName: item.requestedByName,
      at: item.decidedAt,
      inlineDecided: item,
    })),
    ...background.filter((item) => item.status !== 'PendingApproval').map(backgroundRow),
  ];
  return rows.sort(byNewest);
}

export interface InboxFilters {
  kind: InboxKindFilter;
  /** A background status; choosing one hides inline approvals, which have no such status. */
  status?: BackgroundActionStatus;
  risk?: string;
  agentId?: string;
  tool?: string;
  /** `approved` or `rejected`; a background action matches by the outcome of its decision. */
  decision?: string;
  inRange?: (at: string) => boolean;
}

export function filterRows(rows: readonly InboxRow[], filters: InboxFilters): InboxRow[] {
  const tool = (filters.tool ?? '').trim().toLowerCase();
  return rows.filter((row) => {
    if (filters.kind === 'inline' && row.source !== 'inline') return false;
    if (filters.kind === 'background' && row.source !== 'background') return false;
    if (filters.status && row.background?.status !== filters.status) return false;
    if (filters.risk && row.risk !== filters.risk) return false;
    if (filters.agentId && row.agentId !== filters.agentId) return false;
    if (tool && !row.toolName.toLowerCase().includes(tool)) return false;
    if (filters.decision) {
      if (row.inlineDecided && row.inlineDecided.decision !== filters.decision) return false;
      if (row.background) {
        const denied = row.background.status === 'Rejected';
        // Cancelled and expired actions were never decided either way.
        const approved = ['Approved', 'Running', 'Succeeded', 'Failed'].includes(row.background.status);
        if (filters.decision === 'rejected' ? !denied : !approved) return false;
      }
    }
    if (filters.inRange && !filters.inRange(row.at)) return false;
    return true;
  });
}
