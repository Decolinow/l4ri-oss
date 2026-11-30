import { TOOL_RISK_LABELS, toolRiskLabel } from '../../utils/labels';
import React, { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { Alert, Button, Flex, Input, Select, Space, Tabs, Tag, Tooltip, Typography } from 'antd';
import { LariLoader } from '../../design-system/components/LariLoader';
import type { Dayjs } from 'dayjs';
import {
  CheckOutlined,
  CloseOutlined,
  InfoCircleOutlined,
  ReloadOutlined,
  StopOutlined,
} from '@ant-design/icons';
import { lariIcons } from '../../design-system/icons/lariIcons';
import { LariTechnicalDetails } from '../../design-system/components/LariTechnicalDetails';
import { useAuth } from '../../app/AuthContext';
import { isAdministrator } from '../../app/frontend/frontendAccess';
import { useNavigationTrail } from '../../app/frontend/useNavigationTrail';
import { useApiRequest } from '../../hooks/useApiRequest';
import { useFormatters } from '../../hooks/useFormatters';
import { LariPageHeader } from '../../design-system/layouts';
import { useLariConfirm } from '../../design-system/hooks';
import { LariDataTable } from '../../design-system/components/LariDataTable';
import { LariFilterBar } from '../../design-system/components/LariFilterBar';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { LariDateTimeCell } from '../../design-system/components/LariDateTimeCell';
import { ToolNameText, toolLabel } from './toolDisplay';
import { LariModal } from '../../design-system/components/LariModal';
import { LariEmptyState } from '../../design-system/components/LariEmptyState';
import { LariErrorState } from '../../design-system/components/LariErrorState';
import {
  LariFormField as FormField,
  LariFormFooter as FormFooter,
  describeMissingFields,
} from '../../design-system/components/LariForm';
import { useTenantUserOptions } from '../admin/useTenantUserOptions';
import { userLabelText } from '../../utils/userLabels';
import {
  MAX_DENY_REASON_LENGTH,
  MIN_DENY_REASON_LENGTH,
  RISK_TONES,
  decisionFailureMessage,
  followedRunOutcome,
  needsApprovalConfirmation,
  type ApprovalPage,
  type DecidedApproval,
  type FollowedRunState,
  type PendingApproval,
} from './approvalsApi';
import {
  BACKGROUND_STATUSES,
  BACKGROUND_STATUS_LABELS,
  backgroundActionUrl,
  backgroundDecisionFailureMessage,
  backgroundListUrl,
  filterRows,
  historyRows,
  isActiveBackgroundStatus,
  pendingRows,
  type BackgroundAction,
  type BackgroundActionDetail,
  type BackgroundActionPage,
  type BackgroundActionStatus,
  type InboxKindFilter,
  type InboxRow,
} from './backgroundActionsApi';
import {
  BackgroundActionDrawer,
  BackgroundKindBadge,
  BackgroundStatusTag,
  CopyActionId,
} from './BackgroundActionParts';

const PAGE_LIMIT = 100;
const POLL_MS = 10_000;
const FOLLOW_MS = 2_000;
const FOLLOW_GIVE_UP_MS = 5 * 60_000;
/** The panel keeps the most recent decided runs only; older ones are dropped, finished ones can be dismissed. */
const MAX_FOLLOWED = 5;
const InspectIcon = lariIcons.inspect;
const ConversationIcon = lariIcons.conversation;
/** In the tool cell the tag stands beside a name, so it says what it is: "Risk: read only". The Risk column of the history uses the plain labels. */
const RISK_TAG_LABELS: Readonly<Record<string, string>> = {
  ReadOnly: 'Risk: read only',
  Write: 'Risk: writes data',
  Destructive: 'Risk: destructive',
  Privileged: 'Risk: privileged',
};
const RISK_OPTIONS = ['ReadOnly', 'Write', 'Destructive', 'Privileged'].map((value) => ({ value, label: toolRiskLabel(value) }));
const KIND_OPTIONS: Array<{ value: InboxKindFilter; label: string }> = [
  { value: 'all', label: 'All kinds' },
  { value: 'inline', label: 'Inline' },
  { value: 'background', label: 'Background' },
];
const STATUS_OPTIONS = BACKGROUND_STATUSES.map((value) => ({ value, label: BACKGROUND_STATUS_LABELS[value] }));

type DateRange = [Dayjs | null, Dayjs | null] | null;

interface FollowedRun {
  runId: string;
  /** The chat session of the run, when the server knows it: the chat opens on it. */
  sessionId?: string;
  /** The events of a delegated child run are read under its root run. */
  eventsRunId: string;
  toolName: string;
  toolCallId: string;
  decision: 'approved' | 'rejected';
  state: FollowedRunState;
  /** Why a run ended in `failed` (a budget or context limit, or the failure message). */
  reason?: string;
  startedAt: number;
}

const FOLLOW_LABELS: Readonly<Record<FollowedRunState, string>> = {
  continuing: 'Continuing run…',
  completed: 'Run completed',
  failed: 'Run failed',
  cancelled: 'Run cancelled',
  waiting: 'Run is waiting for another approval',
  unknown: 'Still running: check the trace',
};
const FOLLOW_TONES = { continuing: 'info', completed: 'success', failed: 'error', cancelled: 'neutral', waiting: 'warning', unknown: 'neutral' } as const;

function inRange(value: string | null | undefined, range: DateRange): boolean {
  if (!range || (!range[0] && !range[1])) return true;
  if (!value) return false;
  const at = new Date(value).getTime();
  if (range[0] && at < range[0].startOf('day').valueOf()) return false;
  if (range[1] && at > range[1].endOf('day').valueOf()) return false;
  return true;
}

function RiskTag({ risk, prefixed = false }: { risk?: string | null; prefixed?: boolean }) {
  if (!risk) return <Typography.Text type="secondary">{prefixed ? 'Risk: unknown' : 'Unknown'}</Typography.Text>;
  return <LariStatusTag status={risk} toneMap={RISK_TONES} labels={prefixed ? { ...RISK_TAG_LABELS, [risk]: RISK_TAG_LABELS[risk] ?? `Risk: ${toolRiskLabel(risk).toLowerCase()}` } : TOOL_RISK_LABELS} />;
}

/** The risk level as words for a sentence: "read only", never the stored enum. */
const riskPhrase = (risk?: string | null): string => (risk ? `risk: ${toolRiskLabel(risk).toLowerCase()}` : 'unknown risk');

/** What the deny dialog is about: an inline approval (run waiting) or a background action. */
type DenyTarget = PendingApproval | BackgroundAction;
const isBackground = (target: DenyTarget): target is BackgroundAction => target.kind === 'background';

/**
 * The approvals inbox: tool calls that wait for a human decision, and the decisions already taken. A decision on an inline call is
 * sent through the run-level approve and reject endpoints, the same calls the chat and the run trace make, so it has the same
 * effect: the run continues in the background and the answer is stored in the chat session whether or not a chat tab is open.
 * Background actions (tools that run outside the agent run) share the screen: they are decided and cancelled through
 * `/api/lari/approvals/background`, and deciding one never resumes a run.
 */
export function ApprovalsPage({
  onOpenRun,
  onOpenChat,
}: {
  onOpenRun: (runId: string) => void;
  /** Opens the chat; with a session id, on that conversation. */
  onOpenChat?: (sessionId?: string) => void;
}) {
  const { apiFetch, profile } = useAuth();
  const requestJson = useApiRequest();
  const { formatDate } = useFormatters();
  const { confirm } = useLariConfirm();
  const trail = useNavigationTrail();
  // The user list is an administrator endpoint: other users see the ids the approvals carry.
  const users = useTenantUserOptions(isAdministrator(profile?.roles));

  const [tab, setTab] = useState<'pending' | 'history'>('pending');
  const [pending, setPending] = useState<PendingApproval[]>([]);
  const [pendingTotal, setPendingTotal] = useState(0);
  const [history, setHistory] = useState<DecidedApproval[]>([]);
  const [historyTotal, setHistoryTotal] = useState(0);
  const [bgPending, setBgPending] = useState<BackgroundAction[]>([]);
  const [bgPendingMore, setBgPendingMore] = useState(false);
  const [bgHistory, setBgHistory] = useState<BackgroundAction[]>([]);
  const [bgHistoryMore, setBgHistoryMore] = useState(false);
  const [isLoading, setIsLoading] = useState(true);
  const [error, setError] = useState<unknown>(null);
  const [notice, setNotice] = useState<{ tone: 'success' | 'error' | 'info'; text: string } | null>(null);
  const [updatedAt, setUpdatedAt] = useState<Date | null>(null);
  const [busyKeys, setBusyKeys] = useState<ReadonlySet<string>>(() => new Set());
  const [denyError, setDenyError] = useState<string | null>(null);
  const [bgFailed, setBgFailed] = useState<{ pending?: string; history?: string }>({});
  const [denying, setDenying] = useState<DenyTarget | null>(null);
  const [denyReason, setDenyReason] = useState('');
  const [followed, setFollowed] = useState<FollowedRun[]>([]);
  const [drawerAction, setDrawerAction] = useState<BackgroundAction | null>(null);
  const [drawerDetail, setDrawerDetail] = useState<BackgroundActionDetail | null>(null);
  const [drawerError, setDrawerError] = useState<string | null>(null);

  const [kindFilter, setKindFilter] = useState<InboxKindFilter>('all');
  const [statusFilter, setStatusFilter] = useState<BackgroundActionStatus | undefined>();
  const [riskFilter, setRiskFilter] = useState<string | undefined>();
  const [agentFilter, setAgentFilter] = useState<string | undefined>();
  const [toolFilter, setToolFilter] = useState('');
  const [decisionFilter, setDecisionFilter] = useState<string | undefined>();
  const [dateRange, setDateRange] = useState<DateRange>(null);

  const userName = useMemo(
    () => (id?: string | null) => userLabelText(id, users) || '—',
    [users],
  );

  const markBusy = useCallback((key: string, busy: boolean) => {
    setBusyKeys((current) => {
      const next = new Set(current);
      if (busy) next.add(key); else next.delete(key);
      return next;
    });
  }, []);

  const loadRef = useRef(0);
  const followTickRef = useRef(false);
  const tabRef = useRef(tab);
  tabRef.current = tab;
  const followedRef = useRef<FollowedRun[]>([]);
  followedRef.current = followed;
  const drawerRef = useRef<BackgroundAction | null>(null);
  drawerRef.current = drawerAction;

  // The background list is read beside the inline one. A host without background actions (404) is normal and reads as an empty
  // list; any other failure (403, 5xx, network) must not hide the inline approvals, but it is reported so the pending count is
  // not silently under-reported.
  const readBackground = useCallback(async (view: 'pending' | 'history'): Promise<{ page: BackgroundActionPage | null; failure?: string }> => {
    try {
      const page = await requestJson(backgroundListUrl(view, PAGE_LIMIT)) as BackgroundActionPage;
      return { page: Array.isArray(page?.items) ? page : null };
    } catch (readError) {
      const status = (readError as { status?: number } | null)?.status;
      if (status === 404) return { page: null };
      const detail = status === 403
        ? 'You do not have access to background actions.'
        : (readError instanceof Error && readError.message) || 'The request failed.';
      return { page: null, failure: detail };
    }
  }, [requestJson]);

  // The history is read on a full load, after a decision, and while its tab is open; the quiet poll of the pending tab skips it.
  const load = useCallback(async (quiet = false, withHistory = true) => {
    const ticket = ++loadRef.current;
    if (!quiet) setIsLoading(true);
    try {
      const [pendingPage, historyPage, bgPendingRead, bgHistoryRead] = await Promise.all([
        requestJson(`/api/lari/approvals/pending?limit=${PAGE_LIMIT}`) as Promise<ApprovalPage<PendingApproval>>,
        withHistory
          ? requestJson(`/api/lari/approvals/history?limit=${PAGE_LIMIT}`) as Promise<ApprovalPage<DecidedApproval>>
          : Promise.resolve(null),
        readBackground('pending'),
        withHistory ? readBackground('history') : Promise.resolve(null),
      ]);
      const bgPendingPage = bgPendingRead.page;
      const bgHistoryPage = bgHistoryRead?.page ?? null;
      if (ticket !== loadRef.current) return;
      setPending(Array.isArray(pendingPage.items) ? pendingPage.items : []);
      setPendingTotal(pendingPage.total ?? 0);
      if (bgPendingPage) {
        setBgPending(bgPendingPage.items);
        setBgPendingMore(Boolean(bgPendingPage.hasMore));
      }
      if (historyPage) {
        setHistory(Array.isArray(historyPage.items) ? historyPage.items : []);
        setHistoryTotal(historyPage.total ?? 0);
      }
      if (bgHistoryPage) {
        setBgHistory(bgHistoryPage.items);
        setBgHistoryMore(Boolean(bgHistoryPage.hasMore));
      }
      setBgFailed((previous) => ({
        pending: bgPendingRead.failure,
        history: bgHistoryRead ? bgHistoryRead.failure : previous.history,
      }));
      setError(null);
      setUpdatedAt(new Date());
    } catch (loadError) {
      if (ticket === loadRef.current && !quiet) setError(loadError);
    } finally {
      if (ticket === loadRef.current) setIsLoading(false);
    }
  }, [readBackground, requestJson]);

  const loadDetail = useCallback(async (id: string) => {
    try {
      const detail = await requestJson(backgroundActionUrl(id)) as BackgroundActionDetail;
      if (drawerRef.current?.id !== id) return;
      setDrawerDetail(detail);
      setDrawerError(null);
    } catch (detailError) {
      if (drawerRef.current?.id !== id) return;
      const status = (detailError as { status?: number } | null)?.status;
      setDrawerError(status === 404
        ? backgroundDecisionFailureMessage(404, undefined, 'approve')
        : 'The latest details could not be loaded.');
    }
  }, [requestJson]);

  useEffect(() => {
    const previous = document.title;
    document.title = 'Approvals · Lari.AI';
    return () => { document.title = previous; };
  }, []);

  useEffect(() => { void load(); }, [load]);

  // Live refresh: poll while the tab is visible and no dialog is open. An open drawer of an action still in flight refreshes too.
  useEffect(() => {
    const timer = window.setInterval(() => {
      if (document.visibilityState !== 'visible' || denying) return;
      void load(true, tabRef.current === 'history');
      const open = drawerRef.current;
      if (open && isActiveBackgroundStatus(open.status)) void loadDetail(open.id);
    }, POLL_MS);
    return () => window.clearInterval(timer);
  }, [denying, load, loadDetail]);

  // After a decision, follow the run until it ends (or pauses on another call).
  const hasContinuing = followed.some((run) => run.state === 'continuing');
  useEffect(() => {
    if (!hasContinuing) return undefined;
    let cancelled = false;
    const timer = window.setInterval(async () => {
      // A slow events request must not overlap the next tick.
      if (followTickRef.current) return;
      followTickRef.current = true;
      try {
        const current = followedRef.current.filter((run) => run.state === 'continuing');
        const updates = await Promise.all(current.map(async (run) => {
          if (Date.now() - run.startedAt > FOLLOW_GIVE_UP_MS) return { run, state: 'unknown' as FollowedRunState, reason: undefined as string | undefined };
          try {
            const events = await requestJson(`/api/lari/runs/${encodeURIComponent(run.eventsRunId)}/events`);
            const outcome = followedRunOutcome(Array.isArray(events) ? events : [], run.toolCallId);
            return { run, state: outcome.state, reason: outcome.reason };
          } catch {
            return { run, state: 'continuing' as FollowedRunState, reason: undefined };
          }
        }));
        if (cancelled) return;
        const changed = updates.filter((update) => update.state !== 'continuing');
        if (changed.length > 0) {
          setFollowed((all) => all.map((run) => {
            const update = changed.find((candidate) => candidate.run.runId === run.runId && candidate.run.toolCallId === run.toolCallId);
            return update ? { ...run, state: update.state, reason: update.reason } : run;
          }));
          void load(true);
        }
      } finally {
        followTickRef.current = false;
      }
    }, FOLLOW_MS);
    return () => { cancelled = true; window.clearInterval(timer); };
  }, [hasContinuing, requestJson, load]);

  const decide = useCallback(async (approval: PendingApproval, approved: boolean, reason?: string, reportInDialog?: (text: string) => void) => {
    const key = `${approval.runId}:${approval.toolCallId}`;
    markBusy(key, true);
    setNotice(null);
    // A decision taken from the deny dialog reports its failure inside the dialog: a notice would sit behind the mask.
    const fail = (text: string) => (reportInDialog ? reportInDialog(text) : setNotice({ tone: 'error', text }));
    const base = `/api/lari/runs/${encodeURIComponent(approval.runId)}/approvals/${encodeURIComponent(approval.toolCallId)}`;
    try {
      const response = await apiFetch(
        approved ? `${base}/approve` : `${base}/reject?reason=${encodeURIComponent((reason ?? '').trim())}`,
        { method: 'POST' },
      );
      if (!response.ok) {
        const payload = await response.json().catch(() => null) as { message?: string } | null;
        fail(decisionFailureMessage(response.status, payload?.message, approved ? 'approve' : 'deny'));
        void load(true);
        return false;
      }
      setNotice({ tone: 'success', text: approved ? `Approved ${toolLabel(approval.toolName)}. The run is continuing.` : `Denied ${toolLabel(approval.toolName)}. The agent is told why.` });
      setFollowed((all) => [
        { runId: approval.runId, sessionId: approval.sessionId ?? undefined, eventsRunId: approval.rootRunId || approval.runId, toolName: approval.toolName, toolCallId: approval.toolCallId, decision: approved ? 'approved' as const : 'rejected' as const, state: 'continuing' as FollowedRunState, startedAt: Date.now() },
        ...all.filter((run) => !(run.runId === approval.runId && run.toolCallId === approval.toolCallId)),
      ].slice(0, MAX_FOLLOWED));
      setPending((all) => all.filter((item) => !(item.runId === approval.runId && item.toolCallId === approval.toolCallId)));
      void load(true);
      return true;
    } catch (decisionError) {
      fail(decisionError instanceof Error ? decisionError.message : 'Could not record the decision.');
      return false;
    } finally {
      markBusy(key, false);
    }
  }, [apiFetch, load, markBusy]);

  /** A decision on a background action: approve, deny (with a reason) or cancel. It never resumes the agent run. */
  const decideBackground = useCallback(async (action: BackgroundAction, verb: 'approve' | 'deny' | 'cancel', reason?: string, reportInDialog?: (text: string) => void) => {
    markBusy(action.id, true);
    setNotice(null);
    const fail = (text: string) => (reportInDialog ? reportInDialog(text) : setNotice({ tone: 'error', text }));
    try {
      const response = await apiFetch(backgroundActionUrl(action.id, verb), verb === 'approve'
        ? { method: 'POST' }
        : { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ reason: (reason ?? '').trim() || undefined }) });
      if (!response.ok) {
        const payload = await response.json().catch(() => null) as { message?: string } | null;
        fail(backgroundDecisionFailureMessage(response.status, payload?.message, verb));
        void load(true);
        if (drawerRef.current?.id === action.id) void loadDetail(action.id);
        return false;
      }
      setNotice({
        tone: 'success',
        text: verb === 'approve'
          ? `Approved ${toolLabel(action.toolName)}. It will run in the background; the agent can read the result with get_background_action.`
          : verb === 'deny' ? `Denied ${toolLabel(action.toolName)}. It will not run.` : `Cancelled ${toolLabel(action.toolName)}. It will not run.`,
      });
      void load(true);
      if (drawerRef.current?.id === action.id) void loadDetail(action.id);
      return true;
    } catch (decisionError) {
      fail(decisionError instanceof Error ? decisionError.message : 'Could not record the decision.');
      return false;
    } finally {
      markBusy(action.id, false);
    }
  }, [apiFetch, load, loadDetail, markBusy]);

  const approve = useCallback(async (approval: PendingApproval) => {
    if (needsApprovalConfirmation(approval)) {
      const detail = approval.argumentsSummary ? ` Arguments: ${approval.argumentsSummary}.` : '';
      const ok = await confirm(
        `Approve ${toolLabel(approval.toolName)} (${riskPhrase(approval.risk)}) for ${approval.agentName || 'the agent'}? It will run now.${detail}`,
        { title: 'Approve this tool call?', confirmLabel: 'Approve', cancelLabel: 'Cancel', danger: true },
      );
      if (!ok) return;
    }
    await decide(approval, true);
  }, [confirm, decide]);

  const approveBackground = useCallback(async (action: BackgroundAction) => {
    if (needsApprovalConfirmation({ risk: action.risk, requiresPrivilege: action.requiresPrivilege })) {
      const detail = action.argumentsSummary ? ` Arguments: ${action.argumentsSummary}.` : '';
      const ok = await confirm(
        `Approve ${toolLabel(action.toolName)} (${riskPhrase(action.risk)}) for ${action.agentName || 'the agent'}? It will run in the background.${detail}`,
        { title: 'Approve this background action?', confirmLabel: 'Approve', cancelLabel: 'Cancel', danger: true },
      );
      if (!ok) return;
    }
    await decideBackground(action, 'approve');
  }, [confirm, decideBackground]);

  const cancelBackground = useCallback(async (action: BackgroundAction) => {
    const ok = await confirm(
      `Cancel ${toolLabel(action.toolName)}? It has not started and will not run.`,
      { title: 'Cancel this background action?', confirmLabel: 'Cancel action', cancelLabel: 'Keep it', danger: true },
    );
    if (ok) await decideBackground(action, 'cancel');
  }, [confirm, decideBackground]);

  const openDrawer = useCallback((action: BackgroundAction) => {
    setDrawerAction(action);
    drawerRef.current = action;
    setDrawerDetail(null);
    setDrawerError(null);
    void loadDetail(action.id);
  }, [loadDetail]);

  const denyKey = denying ? (isBackground(denying) ? denying.id : `${denying.runId}:${denying.toolCallId}`) : null;
  const denyBusy = denyKey !== null && busyKeys.has(denyKey);
  const openDeny = (target: DenyTarget) => { setDenyReason(''); setDenyError(null); setDenying(target); };
  const closeDeny = () => { if (!denyBusy) { setDenying(null); setDenyError(null); } };

  const submitDeny = async () => {
    if (!denying) return;
    setDenyError(null);
    const ok = isBackground(denying)
      ? await decideBackground(denying, 'deny', denyReason, setDenyError)
      : await decide(denying, false, denyReason, setDenyError);
    if (ok) {
      setDenying(null);
      setDenyReason('');
    }
  };

  const agentOptions = useMemo(() => {
    const names = new Map<string, string>();
    [...pending, ...history, ...bgPending, ...bgHistory].forEach((item) => { if (item.agentId) names.set(item.agentId, item.agentName || item.agentId); });
    return [...names.entries()].map(([value, label]) => ({ value, label })).sort((a, b) => a.label.localeCompare(b.label));
  }, [bgHistory, bgPending, history, pending]);

  const filters = (isPending: boolean) => ({
    kind: kindFilter,
    status: statusFilter,
    risk: riskFilter,
    agentId: agentFilter,
    tool: toolFilter,
    decision: isPending ? undefined : decisionFilter,
    inRange: (at: string) => inRange(at, dateRange),
  });
  const visiblePending = filterRows(pendingRows(pending, bgPending), filters(true));
  const visibleHistory = filterRows(historyRows(history, bgHistory), filters(false));
  const bgPendingCount = bgPending.filter((item) => item.status === 'PendingApproval').length;
  const bgHistoryCount = bgHistory.filter((item) => item.status !== 'PendingApproval').length;

  const filterBar = (
    <LariFilterBar
      className="approvals-filters"
      dateRange={{ value: dateRange as never, onChange: (value) => setDateRange(value as DateRange), ariaLabel: tab === 'pending' ? 'Requested between' : 'Decided between', presets: true }}
      select={{ value: riskFilter, onChange: (value) => setRiskFilter(value || undefined), options: RISK_OPTIONS, placeholder: 'Any risk', ariaLabel: 'Filter by risk' }}
    >
      <Select
        value={kindFilter}
        onChange={(value) => setKindFilter(value ?? 'all')}
        options={KIND_OPTIONS}
        aria-label="Filter by kind"
        className="lari-u-min-width-160px"
      />
      {kindFilter !== 'inline' && (
        <Select
          value={statusFilter}
          onChange={(value) => setStatusFilter(value || undefined)}
          options={STATUS_OPTIONS}
          placeholder="Any background status"
          aria-label="Filter by background status"
          allowClear
          className="lari-u-min-width-160px"
        />
      )}
      <Select
        value={agentFilter}
        onChange={(value) => setAgentFilter(value || undefined)}
        options={agentOptions}
        placeholder="Any agent"
        aria-label="Filter by agent"
        allowClear
        showSearch
        optionFilterProp="label"
        className="lari-u-min-width-160px"
      />
      <Input.Search
        value={toolFilter}
        onChange={(event) => setToolFilter(event.target.value)}
        placeholder="Tool name"
        aria-label="Filter by tool"
        allowClear
      />
      {tab === 'history' && (
        <Select
          value={decisionFilter}
          onChange={(value) => setDecisionFilter(value || undefined)}
          options={[{ value: 'approved', label: 'Approved' }, { value: 'rejected', label: 'Denied' }]}
          placeholder="Any decision"
          aria-label="Filter by decision"
          allowClear
        />
      )}
    </LariFilterBar>
  );

  const missingReason = describeMissingFields([denyReason.trim().length < MIN_DENY_REASON_LENGTH && 'Reason']);
  const denyingBackground = denying !== null && isBackground(denying);

  const toolCell = (row: InboxRow, showRisk = true) => (
    <Space orientation="vertical" size={2}>
      <ToolNameText toolName={row.toolName} strong />
      <Space size={4} wrap>
        {showRisk && <RiskTag risk={row.risk} prefixed />}
        {row.background && <BackgroundKindBadge />}
        {row.inlinePending?.kind === 'cli' && <Tag>CLI operation</Tag>}
        {row.risk !== 'Privileged' && (row.inlinePending?.requiresPrivilege || row.background?.requiresPrivilege) && <LariStatusTag status="Privileged" tone="warning" />}
      </Space>
      {row.background && <span className="approvals-row-id"><CopyActionId id={row.background.id} /></span>}
    </Space>
  );

  /** One line of free text that is cut with an ellipsis; the full text is the tooltip, so a long summary never widens the table. */
  const clamped = (text?: string | null, extra = '') => text
    ? <Tooltip title={<span className="lari-u-white-space-pre-wrap lari-u-overflow-wrap-anywhere">{text}</span>}><span className={`lari-cell-clamp ${extra}`}>{text}</span></Tooltip>
    : '—';

  /** The row action that opens the chat on the conversation a call belongs to; none when the chat link or the session is unknown. */
  const chatAction = (sessionId?: string | null) => (onOpenChat && sessionId
    ? [{ key: 'chat', label: 'Open chat', icon: <ConversationIcon />, onClick: () => onOpenChat(sessionId) }]
    : []);

  const agentCell = (row: InboxRow) => (
    <Space orientation="vertical" size={0}>
      <span>{row.agentName || '—'}</span>
      <Button type="link" size="small" onClick={() => onOpenRun(row.runId)} aria-label={`View run of ${toolLabel(row.toolName) || 'tool call'}`}>
        View run
      </Button>
    </Space>
  );

  return (
    <Flex vertical gap="large" className="approvals-page">
      <LariPageHeader
        breadcrumb={trail.length > 0 ? trail : [{ label: 'Approvals' }]}
        title="Approvals"
        subtitle="Tool calls that wait for your decision, and the decisions already taken."
        extra={(
          <Space>
            {updatedAt && <Typography.Text type="secondary">Updated {formatDate(updatedAt, 'time')}</Typography.Text>}
            <Button icon={<ReloadOutlined />} onClick={() => void load()} loading={isLoading}>Refresh</Button>
          </Space>
        )}
      />

      {notice && (
        <Alert type={notice.tone} showIcon closable role={notice.tone === 'error' ? 'alert' : 'status'} title={notice.text} onClose={() => setNotice(null)} />
      )}

      {followed.length > 0 && (
        <Flex vertical gap="small" aria-label="Runs you decided" role="region">
          {followed.map((run) => (
            <Alert
              key={`${run.runId}:${run.toolCallId}`}
              type={run.state === 'completed' ? 'success' : run.state === 'failed' ? 'error' : run.state === 'continuing' ? 'info' : 'warning'}
              showIcon={run.state !== 'continuing'}
              role="status"
              closable={run.state !== 'continuing'}
              onClose={() => setFollowed((all) => all.filter((item) => !(item.runId === run.runId && item.toolCallId === run.toolCallId)))}
              title={(
                <Space wrap>
                  {run.state === 'continuing' && <LariLoader variant="inline" hiddenLabel="Continuing run" delayMs={0} />}
                  <LariStatusTag status={run.state} labels={FOLLOW_LABELS} toneMap={FOLLOW_TONES} />
                  <Typography.Text>{run.decision === 'approved' ? 'Approved' : 'Denied'} {toolLabel(run.toolName)}</Typography.Text>
                </Space>
              )}
              description={(
                <Space wrap>
                  {run.reason && <Typography.Text>{run.reason}</Typography.Text>}
                  <Button size="small" icon={<InspectIcon />} onClick={() => onOpenRun(run.runId)} aria-label={`Open trace of the ${toolLabel(run.toolName)} run`}>View trace</Button>
                  {onOpenChat && <Button size="small" onClick={() => onOpenChat(run.sessionId)}>Open chat</Button>}
                </Space>
              )}
            />
          ))}
        </Flex>
      )}

      {error ? (
        <LariErrorState error={error} subject="Approvals" retry={() => void load()} />
      ) : isLoading && pending.length === 0 && history.length === 0 && bgPending.length === 0 && bgHistory.length === 0 ? (
        <LariLoader variant="page" label="Loading approvals" />
      ) : (
        <Tabs
          activeKey={tab}
          onChange={(key) => setTab(key as 'pending' | 'history')}
          items={[
            {
              key: 'pending',
              label: `Pending (${pendingTotal + bgPendingCount}${bgPendingMore || bgFailed.pending ? '+' : ''})`,
              children: (
                <Flex vertical gap="middle">
                  {filterBar}
                  <LariTechnicalDetails summary="How approvals work" className="approvals-how-it-works">
                    Operations an external CLI agent asks to run are listed while their run waits; approving one resumes the run with a
                    new attempt. A request with no waiting run is decided in the chat. Background actions run outside the conversation:
                    approving one does not resume the run, and the agent reads the result later.
                  </LariTechnicalDetails>
                  {pendingTotal > pending.length && (
                    <Alert type="info" showIcon title={`Showing the oldest ${pending.length} of ${pendingTotal} pending approvals.`} />
                  )}
                  {bgFailed.pending && (
                    <Alert
                      type="warning"
                      showIcon
                      role="alert"
                      title="Background actions could not be loaded"
                      description={`${bgFailed.pending} The pending count covers inline approvals and the background actions loaded earlier; refresh to try again.`}
                    />
                  )}
                  {bgPendingMore && (
                    <Alert type="info" showIcon title="Showing the newest background actions only; decide some to see the rest." />
                  )}
                  <LariDataTable<InboxRow>
                    items={visiblePending}
                    getKey={(item) => item.key}
                    loading={isLoading && pending.length === 0 && bgPending.length === 0}
                    getRowLabel={(item) => toolLabel(item.toolName) || 'tool call'}
                    maxRowActions={3}
                    actionsColumnWidth={280}
                    rowActions={(row) => {
                      if (row.background) {
                        const action = row.background;
                        const busy = busyKeys.has(action.id);
                        return [
                          {
                            key: 'approve', label: 'Approve', icon: <CheckOutlined />, primary: true, showLabel: true,
                            disabled: !action.canApprove || busy,
                            disabledReason: action.canApprove ? undefined : 'Approving this privileged tool needs the privileged-approval permission.',
                            onClick: () => void approveBackground(action),
                          },
                          { key: 'details', label: 'Details', icon: <InfoCircleOutlined />, onClick: () => openDrawer(action) },
                          { key: 'deny', label: 'Deny', icon: <CloseOutlined />, danger: true, keepInline: true, showLabel: true, disabled: busy, onClick: () => openDeny(action) },
                          ...(action.canCancel
                            ? [{ key: 'cancel', label: 'Cancel', icon: <StopOutlined />, danger: true, disabled: busy, onClick: () => void cancelBackground(action) }]
                            : []),
                          { key: 'trace', label: 'View trace', icon: <InspectIcon />, onClick: () => onOpenRun(action.runId) },
                          ...chatAction(action.sessionId),
                        ];
                      }
                      const item = row.inlinePending!;
                      return [
                        {
                          key: 'approve', label: 'Approve', icon: <CheckOutlined />, primary: true, showLabel: true,
                          disabled: !item.canApprove || busyKeys.has(`${item.runId}:${item.toolCallId}`),
                          disabledReason: item.canApprove ? undefined : 'Approving this privileged tool needs the privileged-approval permission.',
                          onClick: () => void approve(item),
                        },
                        { key: 'trace', label: 'View trace', icon: <InspectIcon />, onClick: () => onOpenRun(item.runId) },
                        ...chatAction(item.sessionId),
                        { key: 'deny', label: 'Deny', icon: <CloseOutlined />, danger: true, keepInline: true, showLabel: true, disabled: busyKeys.has(`${item.runId}:${item.toolCallId}`), onClick: () => openDeny(item) },
                      ];
                    }}
                    emptyState={(
                      <LariEmptyState title="Nothing is waiting for you" description="When an agent asks to use a tool that needs approval, it appears here." />
                    )}
                    columns={[
                      { header: 'Tool', key: 'tool', sortValue: (item) => item.toolName, render: (item) => toolCell(item) },
                      { header: 'Arguments', minWidth: 140, render: (item) => clamped(item.argumentsSummary, 'lari-cell-clamp--narrow') },
                      { header: 'Agent', key: 'agent', sortValue: (item) => item.agentName ?? '', render: agentCell },
                      {
                        header: 'Requested', key: 'requested', minWidth: 160, sortValue: (item) => item.at,
                        render: (item) => (
                          <Space orientation="vertical" size={0}>
                            <span className="lari-cell-clamp lari-cell-clamp--narrow">{userName(item.requestedBy)}</span>
                            <LariDateTimeCell value={item.at} />
                            {(() => {
                              const expires = item.inlinePending?.expiresAt ?? item.background?.expiresAt;
                              if (!expires) return null;
                              return new Date(expires).getTime() < Date.now()
                                ? <LariStatusTag status="Expired" tone="error" />
                                : <Typography.Text type="secondary" className="pricing-source-line">{`Expires ${formatDate(expires, 'date')}`}</Typography.Text>;
                            })()}
                          </Space>
                        ),
                      },
                    ]}
                  />
                </Flex>
              ),
            },
            {
              key: 'history',
              label: `History (${historyTotal + bgHistoryCount}${bgHistoryMore || bgFailed.history ? '+' : ''})`,
              children: (
                <Flex vertical gap="middle">
                  {filterBar}
                  {historyTotal > history.length && (
                    <Alert type="info" showIcon title={`Showing the newest ${history.length} of ${historyTotal} recorded decisions.`} />
                  )}
                  {bgFailed.history && (
                    <Alert
                      type="warning"
                      showIcon
                      role="alert"
                      title="Background action history could not be loaded"
                      description={bgFailed.history}
                    />
                  )}
                  {bgHistoryMore && (
                    <Alert type="info" showIcon title="Showing the newest background actions only." />
                  )}
                  <LariDataTable<InboxRow>
                    items={visibleHistory}
                    maxRowActions={3}
                    getKey={(item) => item.key}
                    getRowLabel={(item) => toolLabel(item.toolName) || 'tool call'}
                    rowActions={(row) => (row.background
                      ? [
                          { key: 'details', label: 'Details', icon: <InfoCircleOutlined />, primary: true, onClick: () => openDrawer(row.background!) },
                          ...(row.background.canCancel
                            ? [{ key: 'cancel', label: 'Cancel', icon: <StopOutlined />, danger: true, disabled: busyKeys.has(row.background.id), onClick: () => void cancelBackground(row.background!) }]
                            : []),
                          { key: 'trace', label: 'View trace', icon: <InspectIcon />, onClick: () => onOpenRun(row.runId) },
                          ...chatAction(row.background.sessionId),
                        ]
                      : [
                          { key: 'trace', label: 'View trace', icon: <InspectIcon />, primary: true, onClick: () => onOpenRun(row.runId) },
                          ...chatAction(row.inlineDecided?.sessionId),
                        ])}
                    emptyState={<LariEmptyState title="No decisions yet" description="Approved and denied tool calls are listed here, with who decided and why." />}
                    columns={[
                      { header: 'Decided', kind: 'date', sortValue: (item) => item.at, render: (item) => <LariDateTimeCell value={item.at} /> },
                      {
                        header: 'Decision', kind: 'status', minWidth: 124, sortValue: (item) => item.inlineDecided?.decision ?? item.background?.status ?? '',
                        render: (item) => item.background
                          ? <BackgroundStatusTag status={item.background.status} />
                          : <LariStatusTag status={item.inlineDecided!.decision} labels={{ approved: 'Approved', rejected: 'Denied' }} tone={item.inlineDecided!.decision === 'approved' ? 'success' : 'error'} />,
                      },
                      { header: 'Tool', key: 'tool', sortValue: (item) => item.toolName, render: (item) => toolCell(item, false) },
                      { header: 'Risk', kind: 'status', render: (item) => <RiskTag risk={item.risk} /> },
                      { header: 'Agent', key: 'agent', sortValue: (item) => item.agentName ?? '', render: agentCell },
                      {
                        header: 'Decided by', kind: 'text',
                        sortValue: (item) => userName(item.inlineDecided?.decidedBy ?? item.background?.decidedBy),
                        render: (item) => userName(item.inlineDecided?.decidedBy ?? item.background?.decidedBy),
                      },
                      { header: 'Reason', minWidth: 160, render: (item) => clamped(item.inlineDecided?.reason || item.background?.decisionReason || item.background?.error) },
                    ]}
                  />
                </Flex>
              ),
            },
          ]}
        />
      )}

      {denying && (
        <LariModal
          title={`Deny ${toolLabel(denying.toolName)}`}
          subtitle={denyingBackground
            ? 'The tool will not run. The agent sees your reason when it checks the action, and the reason is recorded in the audit trail.'
            : 'The agent receives your reason as the result of the tool call and can adapt. The reason is also recorded in the audit trail.'}
          icon={<CloseOutlined />}
          onClose={closeDeny}
          error={denyError}
          footer={(
            <FormFooter onCancel={closeDeny} cancelDisabled={denyBusy} blockedReason={missingReason}>
              <Button type="primary" danger onClick={() => void submitDeny()} disabled={Boolean(missingReason) || denyBusy} loading={denyBusy}>
                {denyingBackground ? 'Deny action' : 'Deny tool call'}
              </Button>
            </FormFooter>
          )}
        >
          <FormField label="Reason" required hint={`At least ${MIN_DENY_REASON_LENGTH} characters, at most ${MAX_DENY_REASON_LENGTH}.`}>
            <Input.TextArea
              value={denyReason}
              onChange={(event) => setDenyReason(event.target.value)}
              maxLength={MAX_DENY_REASON_LENGTH}
              rows={4}
              aria-label="Reason for denying"
              placeholder="For example: wrong recipient, ask the user to confirm first."
            />
          </FormField>
        </LariModal>
      )}

      {drawerAction && (
        <BackgroundActionDrawer
          action={bgPending.concat(bgHistory).find((item) => item.id === drawerAction.id) ?? drawerAction}
          detail={drawerDetail}
          loadError={drawerError}
          userName={userName}
          busy={busyKeys.has(drawerAction.id)}
          onClose={() => { setDrawerAction(null); setDrawerDetail(null); setDrawerError(null); }}
          onApprove={(action) => void approveBackground(action)}
          onDeny={openDeny}
          onCancel={(action) => void cancelBackground(action)}
          onOpenRun={onOpenRun}
        />
      )}
    </Flex>
  );
}

export default ApprovalsPage;
