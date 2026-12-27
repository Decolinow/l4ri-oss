import { TOOL_RISK_LABELS, toolRiskLabel } from '../../utils/labels';
import { useTestRows } from '../admin/useTestRows';
import React, { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { Alert, Button, Checkbox, Flex, Input, Select, Space, Tabs, Tag, Tooltip, Typography } from 'antd';
import { ApprovalSummary } from './ApprovalSummary';
import { BackupApprovals } from './BackupApprovals';
import { SoleApproverModal } from './SoleApproverModal';
import { ApprovalChanges, ApprovalRequest } from './ApprovalChanges';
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
import { LariList, LariListRow } from '../../design-system/components/LariListRow';
import type { LariRowAction } from '../../design-system/components/LariRowActions';
import { LariFilterBar } from '../../design-system/components/LariFilterBar';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { LariDateTimeCell, useShortDateTime } from '../../design-system/components/LariDateTimeCell';
import { ToolNameText, plainToolLabel } from './toolDisplay';
import { toolPreview } from './toolPreview';
import { ApprovalTarget, NoPreview, approvalIsBlind, hidesItsTarget } from './ApprovalTarget';
import { useMediaQuery } from '../../hooks/useMediaQuery';
import { canApproveInBatch, describeRequest, isTypingTarget, moveFocus, shortcutFor, showFilters } from './approvalsInbox';
import { LariModal } from '../../design-system/components/LariModal';
import { ApprovalAttestationFields, approvalComplete, unreviewedArguments } from './ApprovalAttestationFields';
import { ApprovalExtra } from './ApprovalExtra';
import type { ApprovalValues } from '../../types/chat';
import { LariEmptyState } from '../../design-system/components/LariEmptyState';
import { LariErrorState } from '../../design-system/components/LariErrorState';
import {
  LariFormField as FormField,
  LariFormFooter as FormFooter,
  describeMissingFields,
} from '../../design-system/components/LariForm';
import { useTenantUserOptions } from '../admin/useTenantUserOptions';
import { describeUser, isRawUserId, noRecordOfWho } from '../../utils/userLabels';
import {
  MAX_DENY_REASON_LENGTH,
  MIN_DENY_REASON_LENGTH,
  RISK_TONES,
  approveBlockedText,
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
import { t, tn, msg } from '../../i18n';
import { agentDisplayName } from '../../utils/agentName';
import { useFrontendHost } from '../../app/frontend/frontendHostContext';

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
  ReadOnly: msg('Risk: read only'),
  Write: msg('Risk: changes data'),
  Destructive: msg('Risk: destructive'),
  Privileged: msg('Risk: privileged'),
};
const RISK_VALUES = ['ReadOnly', 'Write', 'Destructive', 'Privileged'];
const translated = (labels: Readonly<Record<string, string>>): Record<string, string> =>
  Object.fromEntries(Object.entries(labels).map(([key, value]) => [key, t(value)]));
const KIND_OPTIONS: Array<{ value: InboxKindFilter; label: string }> = [
  { value: 'all', label: msg('All kinds') },
  { value: 'inline', label: msg('Inline') },
  { value: 'background', label: msg('Background') },
];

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
  continuing: msg('Continuing run…'),
  completed: msg('Run completed'),
  failed: msg('Run failed'),
  cancelled: msg('Run cancelled'),
  waiting: msg('Run is waiting for another approval'),
  asking: msg('Run is waiting for an answer to a question'),
  unknown: msg('Still running: check the trace'),
};
const FOLLOW_TONES = { continuing: 'info', completed: 'success', failed: 'error', cancelled: 'neutral', waiting: 'warning', asking: 'warning', unknown: 'neutral' } as const;

function inRange(value: string | null | undefined, range: DateRange): boolean {
  if (!range || (!range[0] && !range[1])) return true;
  if (!value) return false;
  const at = new Date(value).getTime();
  if (range[0] && at < range[0].startOf('day').valueOf()) return false;
  if (range[1] && at > range[1].endOf('day').valueOf()) return false;
  return true;
}

function RiskTag({ risk, prefixed = false }: { risk?: string | null; prefixed?: boolean }) {
  if (!risk) return <Typography.Text type="secondary">{prefixed ? t('Risk: unknown') : t('Unknown')}</Typography.Text>;
  return <LariStatusTag status={risk} toneMap={RISK_TONES} labels={prefixed ? { ...translated(RISK_TAG_LABELS), [risk]: RISK_TAG_LABELS[risk] ? t(RISK_TAG_LABELS[risk]) : t('Risk: {level}', { level: t(toolRiskLabel(risk)).toLowerCase() }) } : { ...translated(TOOL_RISK_LABELS), Write: t('Changes data') }} />;
}

/** The risk level as words for a sentence: "read only", never the stored enum. */
const riskPhrase = (risk?: string | null): string => (risk ? t('risk: {level}', { level: t(risk === 'Write' ? 'Changes data' : toolRiskLabel(risk)).toLowerCase() }) : t('unknown risk'));

/** What the deny dialog is about: an inline approval (run waiting) or a background action. */
type DenyTarget = PendingApproval | BackgroundAction;
const isBackground = (target: DenyTarget): target is BackgroundAction => target.kind === 'background';

/** The pending and history tabs, or one of them alone without a tab strip. */
function DecisionViews({ only, activeKey, onChange, items }: {
  only?: 'pending' | 'history';
  activeKey: string;
  onChange: (key: string) => void;
  items: Array<{ key: string; label: string; children: React.ReactNode }>;
}) {
  if (only) return <>{items.find((item) => item.key === only)?.children}</>;
  return <Tabs activeKey={activeKey} onChange={onChange} items={items} />;
}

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
  const shortDate = useShortDateTime();
  const { confirm } = useLariConfirm();
  const trail = useNavigationTrail();
  // The user list is an administrator endpoint: other users see the ids the approvals carry.
  const users = useTenantUserOptions(isAdministrator(profile?.roles));

  // `?tab=history` opens the decisions already taken, which a host can link to on its own.
  // `&only=history` leaves the pending queue out, for a host that decides elsewhere. `?request=` is the review of one waiting
  // request (a `runId:toolCallId`, or the id of a background action).
  const [address] = useState(() => {
    const query = new URLSearchParams(window.location.search);
    const request = query.get('request');
    return { request, historyOnly: !request && query.get('only') === 'history' };
  });
  const [tab, setTab] = useState<'pending' | 'history'>(() => (address.historyOnly || (!address.request && new URLSearchParams(window.location.search).get('tab') === 'history') ? 'history' : 'pending'));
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
  const [attesting, setAttesting] = useState<PendingApproval | null>(null);
  const nameArgument = useFrontendHost().chat?.nameApprovalArgument;
  // The pending call whose arguments are open in full.
  const [inspecting, setInspecting] = useState<PendingApproval | null>(null);
  const [attestation, setAttestation] = useState<ApprovalValues>({});
  const [attestError, setAttestError] = useState<string | null>(null);
  const [denying, setDenying] = useState<DenyTarget | null>(null);
  const [denyReason, setDenyReason] = useState('');
  const [followed, setFollowed] = useState<FollowedRun[]>([]);
  const [drawerAction, setDrawerAction] = useState<BackgroundAction | null>(null);
  const [drawerDetail, setDrawerDetail] = useState<BackgroundActionDetail | null>(null);
  const [drawerError, setDrawerError] = useState<string | null>(null);

  const narrow = useMediaQuery('(max-width: 640px)');
  const [filtersOpen, setFiltersOpen] = useState(false);
  const [kindFilter, setKindFilter] = useState<InboxKindFilter>('all');
  const [statusFilter, setStatusFilter] = useState<BackgroundActionStatus | undefined>();
  const [riskFilter, setRiskFilter] = useState<string | undefined>();
  const [agentFilter, setAgentFilter] = useState<string | undefined>();
  const [toolFilter, setToolFilter] = useState('');
  const [decisionFilter, setDecisionFilter] = useState<string | undefined>();
  const [dateRange, setDateRange] = useState<DateRange>(null);
  // The call the keyboard (j and k) or a click points at, and the calls ticked for "Approve selected".
  const [focusedKey, setFocusedKey] = useState<string | null>(null);
  const [selectedKeys, setSelectedKeys] = useState<ReadonlySet<string>>(() => new Set());
  const [batchBusy, setBatchBusy] = useState(false);

  const userName = useMemo(
    () => (id?: string | null, at?: string | null) => {
      // With the list of users in hand, an id that is not in it belongs to an account that was deleted; without it the person may exist.
      const label = describeUser(id, users);
      if (!label.known && isRawUserId(id)) return users ? noRecordOfWho(at) : t('Name not available to you');
      return label.text || '—';
    },
    [users],
  );

  // The server names who decided, so a person without the list of users does not read an id.
  const channelName = (channel: string) => ({ whatsapp: 'WhatsApp', telegram: 'Telegram' })[channel] ?? channel;
  // A request sent by message says through which channel it left and how it was decided.
  const decidedBy = (item: InboxRow) => {
    const name = deciderName(item);
    const decided = item.inlineDecided;
    if (decided?.decidedVia) return t('{name} by {channel}', { name, channel: channelName(decided.decidedVia) });
    if (decided?.sentVia) return t('{name} on screen (request sent by {channel})', { name, channel: channelName(decided.sentVia) });
    return name;
  };
  const deciderName = (item: InboxRow) => item.inlineDecided?.decidedByName || item.background?.decidedByName
    || userName(item.inlineDecided?.decidedBy ?? item.background?.decidedBy, item.at);

  // The name the server kept wins over the user list, which lacks deleted accounts and which not everyone may read.
  const requesterName = (row: InboxRow) => row.requestedByName || userName(row.requestedBy, row.at);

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
        ? t('You do not have access to background actions.')
        : (readError instanceof Error && readError.message) || t('The request failed.');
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
        : t('The latest details could not be loaded.'));
    }
  }, [requestJson]);

  useEffect(() => {
    const previous = document.title;
    document.title = t('Approvals · Lari.AI');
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

  const decide = useCallback(async (approval: PendingApproval, approved: boolean, reason?: string, reportInDialog?: (text: string) => void, values?: ApprovalValues, ownRequest?: { code: string }) => {
    const key = `${approval.runId}:${approval.toolCallId}`;
    markBusy(key, true);
    setNotice(null);
    // A decision taken from the deny dialog reports its failure inside the dialog: a notice would sit behind the mask.
    const fail = (text: string) => (reportInDialog ? reportInDialog(text) : setNotice({ tone: 'error', text }));
    const base = `/api/lari/runs/${encodeURIComponent(approval.runId)}/approvals/${encodeURIComponent(approval.toolCallId)}`;
    try {
      const response = await apiFetch(
        approved ? `${base}/approve` : `${base}/reject?reason=${encodeURIComponent((reason ?? '').trim())}`,
        values || ownRequest
          ? { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(ownRequest ? { code: ownRequest.code, reason } : { values }) }
          : { method: 'POST' },
      );
      if (!response.ok) {
        const payload = await response.json().catch(() => null) as { message?: string } | null;
        fail(decisionFailureMessage(response.status, payload?.message, approved ? 'approve' : 'deny'));
        void load(true);
        return false;
      }
      setNotice({ tone: 'success', text: approved ? t('Approved {tool}. The run is continuing.', { tool: plainToolLabel(approval.toolName) }) : t('Denied {tool}. The agent is told why.', { tool: plainToolLabel(approval.toolName) }) });
      setFollowed((all) => [
        { runId: approval.runId, sessionId: approval.sessionId ?? undefined, eventsRunId: approval.rootRunId || approval.runId, toolName: approval.toolName, toolCallId: approval.toolCallId, decision: approved ? 'approved' as const : 'rejected' as const, state: 'continuing' as FollowedRunState, startedAt: Date.now() },
        ...all.filter((run) => !(run.runId === approval.runId && run.toolCallId === approval.toolCallId)),
      ].slice(0, MAX_FOLLOWED));
      setPending((all) => all.filter((item) => !(item.runId === approval.runId && item.toolCallId === approval.toolCallId)));
      void load(true);
      return true;
    } catch (decisionError) {
      fail(decisionError instanceof Error ? decisionError.message : t('Could not record the decision.'));
      return false;
    } finally {
      markBusy(key, false);
    }
  }, [apiFetch, load, markBusy]);

  /** A decision on a background action: approve, deny (with a reason) or cancel. It never resumes the agent run. */
  const decideBackground = useCallback(async (action: BackgroundAction, verb: 'approve' | 'deny' | 'cancel', reason?: string, reportInDialog?: (text: string) => void, ownRequest?: { code: string }) => {
    markBusy(action.id, true);
    setNotice(null);
    const fail = (text: string) => (reportInDialog ? reportInDialog(text) : setNotice({ tone: 'error', text }));
    try {
      const response = await apiFetch(backgroundActionUrl(action.id, verb), ownRequest
        ? { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ code: ownRequest.code, reason }) }
        : verb === 'approve'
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
          ? t('Approved {tool}. It will run in the background; the agent can read the result later.', { tool: plainToolLabel(action.toolName) })
          : verb === 'deny' ? t('Denied {tool}. It will not run.', { tool: plainToolLabel(action.toolName) }) : t('Cancelled {tool}. It will not run.', { tool: plainToolLabel(action.toolName) }),
      });
      void load(true);
      if (drawerRef.current?.id === action.id) void loadDetail(action.id);
      return true;
    } catch (decisionError) {
      fail(decisionError instanceof Error ? decisionError.message : t('Could not record the decision.'));
      return false;
    } finally {
      markBusy(action.id, false);
    }
  }, [apiFetch, load, loadDetail, markBusy]);

  const [selfApproving, setSelfApproving] = useState<PendingApproval | null>(null);
  const [selfError, setSelfError] = useState<string | null>(null);

  const approve = useCallback(async (approval: PendingApproval) => {
    if (approval.canSelfApproveWithCode && !approval.approvalRequirement) {
      setSelfError(null);
      setSelfApproving(approval);
      return;
    }
    // A call that needs statements is confirmed by the dialog that collects them.
    if (approval.approvalRequirement) {
      setAttestation({});
      setAttestError(null);
      setAttesting(approval);
      return;
    }
    if (approvalIsBlind(approval) || (approval.risk !== 'ReadOnly' && approval.arguments)) {
      // Nothing that changes data is approved unseen: the whole request opens first, with the approve button under it.
      setInspecting(approval);
      return;
    }
    if (needsApprovalConfirmation(approval)) {
      const detail = approval.argumentsSummary ? ` ${t('Arguments: {summary}.', { summary: approval.argumentsSummary })}` : '';
      const ok = await confirm(
        `${t('Approve {tool} ({risk}) for {agent}? It will run now.', { tool: plainToolLabel(approval.toolName), risk: riskPhrase(approval.risk), agent: agentDisplayName(approval.agentName) || t('the agent') })}${detail}`,
        { title: t('Approve this tool call?'), confirmLabel: t('Approve'), cancelLabel: t('Cancel'), danger: true },
      );
      if (!ok) return;
    }
    await decide(approval, true);
  }, [confirm, decide]);

  const openDrawerRef = useRef<(action: BackgroundAction) => void>(() => undefined);
  const [selfBackground, setSelfBackground] = useState<BackgroundAction | null>(null);
  const approveBackground = useCallback(async (action: BackgroundAction) => {
    if (action.canSelfApproveWithCode) {
      setSelfError(null);
      setSelfBackground(action);
      return;
    }
    if (action.risk !== 'ReadOnly' && drawerRef.current?.id !== action.id) {
      openDrawerRef.current(action);
      return;
    }
    if (needsApprovalConfirmation({ risk: action.risk, requiresPrivilege: action.requiresPrivilege })) {
      const detail = action.argumentsSummary ? ` ${t('Arguments: {summary}.', { summary: action.argumentsSummary })}` : '';
      const ok = await confirm(
        `${t('Approve {tool} ({risk}) for {agent}? It will run in the background.', { tool: plainToolLabel(action.toolName), risk: riskPhrase(action.risk), agent: agentDisplayName(action.agentName) || t('the agent') })}${detail}`,
        { title: t('Approve this background action?'), confirmLabel: t('Approve'), cancelLabel: t('Cancel'), danger: true },
      );
      if (!ok) return;
    }
    await decideBackground(action, 'approve');
  }, [confirm, decideBackground]);

  const cancelBackground = useCallback(async (action: BackgroundAction) => {
    const ok = await confirm(
      action.status === 'Running'
        ? t('Cancel {tool}? It is running: it will be asked to stop, and part of its effect may already have happened.', { tool: plainToolLabel(action.toolName) })
        : t('Cancel {tool}? It has not started and will not run.', { tool: plainToolLabel(action.toolName) }),
      { title: t('Cancel this background action?'), confirmLabel: t('Cancel action'), cancelLabel: t('Keep it'), danger: true },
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

  openDrawerRef.current = openDrawer;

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
  const isRequested = (row: InboxRow) => (row.background
    ? row.background.id === address.request
    : `${row.inlinePending!.runId}:${row.inlinePending!.toolCallId}` === address.request);
  // Requests of tests stay out of the queue by the same choice; a request opened by its address is always shown.
  const testNames = (row: InboxRow) => [requesterName(row), row.agentName, row.toolName];
  const allPending = pendingRows(pending, bgPending);
  const pendingTests = useTestRows(allPending, testNames);
  const hiddenPending = allPending.length - pendingTests.visible.length;
  const visiblePending = address.request
    ? allPending.filter(isRequested)
    : filterRows(pendingTests.visible, filters(true));
  const visibleHistory = filterRows(historyRows(history, bgHistory), filters(false));
  // Decisions on test records stay out of the history until the person asks for them, by the one name rule.
  const historyTests = useTestRows(visibleHistory, testNames);
  const anyFilterActive = kindFilter !== 'all' || Boolean(statusFilter || riskFilter || agentFilter || toolFilter || decisionFilter || dateRange?.[0] || dateRange?.[1]);
  // A short list is read at a glance: the filters appear when there is something to narrow down (or one is already set).
  const filtersVisible = anyFilterActive || showFilters(tab === 'pending' ? pendingRows(pending, bgPending).length : historyRows(history, bgHistory).length);
  const bgPendingCount = bgPending.filter((item) => item.status === 'PendingApproval').length;
  const bgHistoryCount = bgHistory.filter((item) => item.status !== 'PendingApproval').length;

  // The review of one request opens what it asks as soon as it is read, so nothing is decided unseen.
  const requestedRow = address.request ? visiblePending[0] : undefined;
  const openedRef = useRef(false);
  useEffect(() => {
    if (!requestedRow || openedRef.current) return;
    openedRef.current = true;
    if (requestedRow.background) openDrawer(requestedRow.background);
    else if (requestedRow.inlinePending!.approvalRequirement) setAttesting(requestedRow.inlinePending!);
    else setInspecting(requestedRow.inlinePending!);
  }, [requestedRow, openDrawer]);

  const pendingKeys = visiblePending.map((row) => row.key);
  const focusedRow = tab === 'pending' ? visiblePending.find((row) => row.key === focusedKey) : undefined;
  const batchRows = visiblePending.filter((row) => selectedKeys.has(row.key) && canApproveInBatch(row));
  const toggleSelected = (key: string, on: boolean) => setSelectedKeys((current) => {
    const next = new Set(current);
    if (on) next.add(key); else next.delete(key);
    return next;
  });

  const approveSelected = async () => {
    if (batchRows.length === 0 || batchBusy) return;
    setBatchBusy(true);
    let approved = 0;
    // One at a time through the same endpoint a single approval uses; a refusal stops nothing but is counted and reported.
    for (const row of batchRows) {
      if (await decide(row.inlinePending!, true)) approved += 1;
    }
    setSelectedKeys(new Set());
    setBatchBusy(false);
    const failed = batchRows.length - approved;
    setNotice(failed === 0
      ? { tone: 'success', text: tn(approved, 'Approved {count} tool call. The runs are continuing.', 'Approved {count} tool calls. The runs are continuing.') }
      : { tone: 'error', text: t('Approved {approved} of {total} tool calls; {failed} could not be approved. The list has been refreshed.', { approved, total: batchRows.length, failed }) });
  };

  const decideFocused = (verb: 'approve' | 'deny') => {
    if (!focusedRow) return;
    const target = focusedRow.background ?? focusedRow.inlinePending!;
    if (verb === 'deny') { openDeny(target); return; }
    if (focusedRow.background) void approveBackground(focusedRow.background);
    else void approve(focusedRow.inlinePending!);
  };
  const decideFocusedRef = useRef(decideFocused);
  decideFocusedRef.current = decideFocused;
  const pendingKeysRef = useRef(pendingKeys);
  pendingKeysRef.current = pendingKeys;

  // j and k move through the waiting calls, a approves and d denies the one in focus (the same paths as the buttons, so a risky
  // call still asks for its confirmation). Nothing happens while a field, a button or a dialog has the keyboard.
  useEffect(() => {
    if (tab !== 'pending') return undefined;
    const onKey = (event: KeyboardEvent) => {
      if (event.defaultPrevented || isTypingTarget(event.target) || denying || attesting || inspecting) return;
      const shortcut = shortcutFor(event);
      if (!shortcut) return;
      if (shortcut === 'next' || shortcut === 'previous') {
        setFocusedKey((current) => moveFocus(pendingKeysRef.current, current, shortcut === 'next' ? 1 : -1));
      } else {
        decideFocusedRef.current(shortcut);
      }
    };
    document.addEventListener('keydown', onKey);
    return () => document.removeEventListener('keydown', onKey);
  }, [attesting, denying, inspecting, tab]);

  // On a phone the filters fold behind one button that says how many are set, so the first decision stays on the screen.
  const activeFilters = [kindFilter !== 'all', Boolean(statusFilter), Boolean(riskFilter), Boolean(agentFilter), Boolean(toolFilter), tab === 'history' && Boolean(decisionFilter), Boolean(dateRange?.[0] || dateRange?.[1])].filter(Boolean).length;

  const filterFields = (
    <LariFilterBar
      className="approvals-filters"
      dateRange={{ value: dateRange as never, onChange: (value) => setDateRange(value as DateRange), ariaLabel: tab === 'pending' ? t('Requested between') : t('Decided between'), presets: true }}
      select={{ value: riskFilter, onChange: (value) => setRiskFilter(value || undefined), options: RISK_VALUES.map((value) => ({ value, label: t(toolRiskLabel(value)) })), placeholder: t('Any risk'), ariaLabel: t('Filter by risk') }}
    >
      <Select
        value={kindFilter}
        onChange={(value) => setKindFilter(value ?? 'all')}
        options={KIND_OPTIONS.map((option) => ({ ...option, label: t(option.label) }))}
        aria-label={t('Filter by kind')}
        className="lari-u-min-width-160px"
      />
      {kindFilter !== 'inline' && (
        <Select
          value={statusFilter}
          onChange={(value) => setStatusFilter(value || undefined)}
          options={BACKGROUND_STATUSES.map((value) => ({ value, label: t(BACKGROUND_STATUS_LABELS[value]) }))}
          placeholder={t('Any background status')}
          aria-label={t('Filter by background status')}
          allowClear
          className="lari-u-min-width-160px"
        />
      )}
      <Select
        value={agentFilter}
        onChange={(value) => setAgentFilter(value || undefined)}
        options={agentOptions}
        placeholder={t('Any agent')}
        aria-label={t('Filter by agent')}
        allowClear
        showSearch
        optionFilterProp="label"
        className="lari-u-min-width-160px"
      />
      <Input.Search
        value={toolFilter}
        onChange={(event) => setToolFilter(event.target.value)}
        placeholder={t('Tool name')}
        aria-label={t('Filter by tool')}
        allowClear
      />
      {tab === 'history' && (
        <Select
          value={decisionFilter}
          onChange={(value) => setDecisionFilter(value || undefined)}
          options={[{ value: 'approved', label: t('Approved') }, { value: 'rejected', label: t('Denied') }]}
          placeholder={t('Any decision')}
          aria-label={t('Filter by decision')}
          allowClear
        />
      )}
    </LariFilterBar>
  );

  const filterBar = narrow ? (
    <Flex vertical gap="small" align="flex-start">
      <Button aria-expanded={filtersOpen} onClick={() => setFiltersOpen((open) => !open)}>
        {activeFilters > 0 ? t('Filters ({count})', { count: activeFilters }) : t('Filters')}
      </Button>
      {filtersOpen && filterFields}
    </Flex>
  ) : filterFields;

  const missingReason = describeMissingFields([denyReason.trim().length < MIN_DENY_REASON_LENGTH && t('Reason')]);
  const denyingBackground = denying !== null && isBackground(denying);

  const toolCell = (row: InboxRow, showRisk = true) => (
    <Space orientation="vertical" size={2}>
      {showRisk && canApproveInBatch(row) && (
        <Checkbox
          checked={selectedKeys.has(row.key)}
          onChange={(event) => toggleSelected(row.key, event.target.checked)}
          aria-label={t('Select {tool} to approve with the others', { tool: plainToolLabel(row.toolName) || t('tool call') })}
        >
          {t('Select')}
        </Checkbox>
      )}
      <ToolNameText toolName={row.toolName} strong plain />
      <Space size={4} wrap>
        {showRisk && <RiskTag risk={row.risk} prefixed />}
        {row.background && <BackgroundKindBadge />}
        {row.inlinePending?.kind === 'cli' && <Tag>{t('CLI operation')}</Tag>}
        {row.risk !== 'Privileged' && (row.inlinePending?.requiresPrivilege || row.background?.requiresPrivilege) && <LariStatusTag status="Privileged" labels={{ Privileged: t('Privileged') }} tone="warning" />}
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
    ? [{ key: 'chat', label: t('Open chat'), icon: <ConversationIcon aria-hidden />, onClick: () => onOpenChat(sessionId) }]
    : []);

  const agentCell = (row: InboxRow) => (
    <Space orientation="vertical" size={0}>
      <span>{agentDisplayName(row.agentName) || '—'}</span>
      <Button type="link" size="small" onClick={() => onOpenRun(row.runId)} aria-label={t('View run of {tool}', { tool: plainToolLabel(row.toolName) || t('tool call') })}>
        {t('View run')}
      </Button>
    </Space>
  );

  const requestedCell = (row: InboxRow) => {
    const expires = row.inlinePending?.expiresAt ?? row.background?.expiresAt;
    return (
      <Space orientation="vertical" size={0}>
        <span className="lari-cell-clamp lari-cell-clamp--narrow">{requesterName(row)}</span>
        <LariDateTimeCell value={row.at} display />
        {expires && (new Date(expires).getTime() < Date.now()
          ? <LariStatusTag status="Expired" labels={{ Expired: t('Expired') }} tone="error" />
          : <Typography.Text type="secondary" className="pricing-source-line">{t('Expires {date}', { date: shortDate(expires) })}</Typography.Text>)}
      </Space>
    );
  };

  const pendingActions = (row: InboxRow): LariRowAction[] => {
    if (row.background) {
      const action = row.background;
      const busy = busyKeys.has(action.id);
      return [
        {
          key: 'approve', label: t('Review'), icon: <CheckOutlined aria-hidden />, primary: true, needsDecision: true, showLabel: true,
          disabled: !(action.canApprove || action.canSelfApproveWithCode) || busy,
          disabledReason: action.canApprove || action.canSelfApproveWithCode ? undefined : approveBlockedText(action),
          onClick: () => void approveBackground(action),
        },
        { key: 'details', label: t('Details'), icon: <InfoCircleOutlined aria-hidden />, onClick: () => openDrawer(action) },
        { key: 'deny', label: t('Deny'), icon: <CloseOutlined aria-hidden />, danger: true, keepInline: true, showLabel: true, disabled: busy, onClick: () => openDeny(action) },
        ...(action.canCancel
          ? [{ key: 'cancel', label: t('Cancel'), icon: <StopOutlined aria-hidden />, danger: true, disabled: busy, onClick: () => void cancelBackground(action) }]
          : []),
        { key: 'trace', label: t('View trace'), icon: <InspectIcon aria-hidden />, onClick: () => onOpenRun(action.runId) },
        ...chatAction(action.sessionId),
      ];
    }
    const item = row.inlinePending!;
    return [
      {
        key: 'approve', label: t('Review'), icon: <CheckOutlined aria-hidden />, primary: true, needsDecision: true, showLabel: true,
        disabled: !(item.canApprove || (item.canSelfApproveWithCode && !item.approvalRequirement)) || busyKeys.has(`${item.runId}:${item.toolCallId}`),
        disabledReason: item.canApprove || (item.canSelfApproveWithCode && !item.approvalRequirement) ? undefined : approveBlockedText(item),
        onClick: () => void approve(item),
      },
      { key: 'trace', label: t('View trace'), icon: <InspectIcon aria-hidden />, onClick: () => onOpenRun(item.runId) },
      ...chatAction(item.sessionId),
      { key: 'deny', label: t('Deny'), icon: <CloseOutlined aria-hidden />, danger: true, keepInline: true, showLabel: true, disabled: busyKeys.has(`${item.runId}:${item.toolCallId}`), onClick: () => openDeny(item) },
    ];
  };

  return (
    <Flex vertical gap="large" className="approvals-page">
      <LariPageHeader
        breadcrumb={trail.length > 0 ? trail : [{ label: t('Approvals') }]}
        title={tab === 'history' ? t('Decision history') : t('Approvals')}
        subtitle={tab === 'history' ? t('What was approved or denied, by whom and why.') : t('Requests that wait for your decision, and the decisions already taken.')}
        extra={(
          <Space>
            {updatedAt && <Typography.Text type="secondary">{t('Updated {time}', { time: formatDate(updatedAt, 'time') })}</Typography.Text>}
            {/* The record of what was decided reads itself while open: only the waiting requests are refreshed by hand. */}
            {tab !== 'history' && <Button icon={<ReloadOutlined aria-hidden />} onClick={() => void load()} loading={isLoading}>{t('Refresh')}</Button>}
          </Space>
        )}
      />

      {notice && (
        <Alert type={notice.tone} showIcon closable role={notice.tone === 'error' ? 'alert' : 'status'} title={notice.text} onClose={() => setNotice(null)} />
      )}

      {tab !== 'history' && <BackupApprovals apiFetch={apiFetch} />}

      {followed.length > 0 && (
        <Flex vertical gap="small" aria-label={t('Runs you decided')} role="region">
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
                  {run.state === 'continuing' && <LariLoader variant="inline" hiddenLabel={t('Continuing run')} delayMs={0} />}
                  <LariStatusTag status={run.state} labels={translated(FOLLOW_LABELS)} toneMap={FOLLOW_TONES} />
                  <Typography.Text>{run.decision === 'approved' ? t('Approved {tool}', { tool: plainToolLabel(run.toolName) }) : t('Denied {tool}', { tool: plainToolLabel(run.toolName) })}</Typography.Text>
                </Space>
              )}
              description={(
                <Space wrap>
                  {run.reason && <Typography.Text>{run.reason}</Typography.Text>}
                  <Button size="small" icon={<InspectIcon aria-hidden />} onClick={() => onOpenRun(run.runId)} aria-label={t('Open trace of the {tool} run', { tool: plainToolLabel(run.toolName) })}>{t('View trace')}</Button>
                  {onOpenChat && <Button size="small" onClick={() => onOpenChat(run.sessionId)}>{t('Open chat')}</Button>}
                </Space>
              )}
            />
          ))}
        </Flex>
      )}

      {error ? (
        <LariErrorState error={error} subject={t('Approvals')} retry={() => void load()} />
      ) : isLoading && pending.length === 0 && history.length === 0 && bgPending.length === 0 && bgHistory.length === 0 ? (
        <LariLoader variant="page" label={t('Loading approvals')} />
      ) : (
        <DecisionViews
          only={address.historyOnly ? 'history' : address.request ? 'pending' : undefined}
          activeKey={tab}
          onChange={(key) => setTab(key as 'pending' | 'history')}
          items={[
            {
              key: 'pending',
              label: t('Pending ({count})', { count: `${Math.max(0, pendingTotal + bgPendingCount - hiddenPending)}${bgPendingMore || bgFailed.pending ? '+' : ''}` }),
              children: (
                <Flex vertical gap="middle">
                  {!address.request && filtersVisible && filterBar}
                  {!address.request && pendingTests.testSwitch}
                  {!address.request && hiddenPending > 0 && (
                    <Typography.Text type="secondary">{tn(hiddenPending, '{count} test request is hidden.', '{count} test requests are hidden.')}</Typography.Text>
                  )}
                  <LariTechnicalDetails summary={t('How approvals work')} className="approvals-how-it-works">
                    {t('Operations an external CLI agent asks to run are listed while their run waits; approving one resumes the run with a new attempt. A request with no waiting run is decided in the chat. Background actions run outside the conversation: approving one does not resume the run, and the agent reads the result later.')}
                  </LariTechnicalDetails>
                  {pendingTotal > pending.length && (
                    <Alert type="info" showIcon title={t('Showing the oldest {shown} of {total} pending approvals.', { shown: pending.length, total: pendingTotal })} />
                  )}
                  {bgFailed.pending && (
                    <Alert
                      type="warning"
                      showIcon
                      role="alert"
                      title={t('Background actions could not be loaded')}
                      description={`${bgFailed.pending} ${t('The pending count covers inline approvals and the background actions loaded earlier; refresh to try again.')}`}
                    />
                  )}
                  {bgPendingMore && (
                    <Alert type="info" showIcon title={t('Showing the newest background actions only; decide some to see the rest.')} />
                  )}
                  {batchRows.length > 0 && (
                    <Flex align="center" gap="small" wrap role="region" aria-label={t('Selected tool calls')}>
                      <Typography.Text>{tn(batchRows.length, '{count} selected', '{count} selected')}</Typography.Text>
                      <Button type="primary" icon={<CheckOutlined aria-hidden />} loading={batchBusy} onClick={() => void approveSelected()}>
                        {t('Approve selected')}
                      </Button>
                      <Button onClick={() => setSelectedKeys(new Set())} disabled={batchBusy}>{t('Clear selection')}</Button>
                      <ul className="approvals-batch-summary" aria-label={t('What will be approved')}>
                        {batchRows.map((row) => <li key={row.key}>{describeRequest(row)}</li>)}
                      </ul>
                    </Flex>
                  )}
                  {isLoading && pending.length === 0 && bgPending.length === 0 ? (
                    <LariLoader variant="inline" label={t('Loading approvals')} />
                  ) : visiblePending.length === 0 ? (
                    <LariEmptyState title={t('Nothing is waiting for you')} description={t('When an agent asks to use a tool that needs approval, it appears here.')} />
                  ) : (
                    <LariList label={t('Requests waiting for a decision')}>
                      {visiblePending.map((row) => (
                        <LariListRow
                          key={row.key}
                          title={toolCell(row)}
                          description={(
                            <Space orientation="vertical" size={0}>
                              <span className="approvals-request">{describeRequest(row)}</span>
                              <ApprovalRequest request={row.inlinePending?.request ?? row.background?.request} missingAccess={row.inlinePending?.missingAccess} />
                              {row.inlinePending && <ApprovalTarget toolName={row.inlinePending.toolName} preview={row.inlinePending.preview} />}
                              {row.inlinePending && (row.inlinePending.arguments || row.inlinePending.argumentsTruncated) && (
                                <Button type="link" size="small" onClick={() => setInspecting(row.inlinePending!)}>
                                  {row.inlinePending.argumentsTruncated ? t('View arguments (cut)') : t('View arguments')}
                                </Button>
                              )}
                            </Space>
                          )}
                          fields={[
                            { label: t('Agent'), value: agentCell(row) },
                            { label: t('Requested'), value: requestedCell(row) },
                          ]}
                          actions={pendingActions(row)}
                          rowLabel={plainToolLabel(row.toolName) || t('tool call')}
                          maxActions={3}
                          active={row.key === focusedKey}
                          onSelect={() => setFocusedKey(row.key)}
                        />
                      ))}
                    </LariList>
                  )}
                </Flex>
              ),
            },
            {
              key: 'history',
              label: t('History ({count})', { count: `${historyTotal + bgHistoryCount}${bgHistoryMore || bgFailed.history ? '+' : ''}` }),
              children: (
                <Flex vertical gap="middle">
                  {filtersVisible && filterBar}
                  {historyTotal > history.length && (
                    <Alert type="info" showIcon title={t('Showing the newest {shown} of {total} recorded decisions.', { shown: history.length, total: historyTotal })} />
                  )}
                  {bgFailed.history && (
                    <Alert
                      type="warning"
                      showIcon
                      role="alert"
                      title={t('Background action history could not be loaded')}
                      description={bgFailed.history}
                    />
                  )}
                  {bgHistoryMore && (
                    <Alert type="info" showIcon title={t('Showing the newest background actions only.')} />
                  )}
                  {historyTests.testSwitch}
                  <LariDataTable<InboxRow>
                    items={historyTests.visible}
                    maxRowActions={3}
                    getKey={(item) => item.key}
                    getRowLabel={(item) => plainToolLabel(item.toolName) || t('tool call')}
                    rowActions={(row) => (row.background
                      ? [
                          { key: 'details', label: t('Details'), icon: <InfoCircleOutlined aria-hidden />, primary: true, onClick: () => openDrawer(row.background!) },
                          ...(row.background.canCancel
                            ? [{ key: 'cancel', label: t('Cancel'), icon: <StopOutlined aria-hidden />, danger: true, disabled: busyKeys.has(row.background.id), onClick: () => void cancelBackground(row.background!) }]
                            : []),
                          { key: 'trace', label: t('View trace'), icon: <InspectIcon aria-hidden />, onClick: () => onOpenRun(row.runId) },
                          ...chatAction(row.background.sessionId),
                        ]
                      : [
                          { key: 'trace', label: t('View trace'), icon: <InspectIcon aria-hidden />, primary: true, onClick: () => onOpenRun(row.runId) },
                          ...chatAction(row.inlineDecided?.sessionId),
                        ])}
                    emptyState={<LariEmptyState title={t('No decisions yet')} description={t('Approved and denied tool calls are listed here, with who decided and why.')} />}
                    columns={[
                      { header: t('Decided'), kind: 'date', sortValue: (item) => item.at, render: (item) => <LariDateTimeCell value={item.at} display /> },
                      {
                        header: t('Decision'), kind: 'status', minWidth: 124, sortValue: (item) => item.inlineDecided?.decision ?? item.background?.status ?? '',
                        render: (item) => item.background
                          ? <BackgroundStatusTag status={item.background.status} />
                          : <LariStatusTag status={item.inlineDecided!.decision} labels={{ approved: t('Approved'), rejected: t('Denied') }} tone={item.inlineDecided!.decision === 'approved' ? 'success' : 'error'} />,
                      },
                      { header: t('What was asked'), key: 'tool', minWidth: 240, sortValue: (item) => item.toolName, render: (item) => toolCell(item, false) },
                      { header: t('Risk'), kind: 'status', render: (item) => <RiskTag risk={item.risk} /> },
                      { header: t('Agent'), key: 'agent', sortValue: (item) => item.agentName ?? '', render: agentCell },
                      {
                        header: t('Decided by'), kind: 'text',
                        sortValue: (item) => deciderName(item),
                        render: (item) => decidedBy(item),
                      },
                      { header: t('Reason'), minWidth: 160, render: (item) => { const reason = item.inlineDecided?.reason || item.background?.decisionReason || item.background?.error; return reason ? clamped(reason) : null; } },
                    ]}
                  />
                </Flex>
              ),
            },
          ]}
        />
      )}

      {focusedRow && (
        <div className="approvals-decision-bar" role="region" aria-label={t('Decision for the selected request')}>
          <Typography.Text className="approvals-decision-bar__text">{describeRequest(focusedRow)}</Typography.Text>
          <Space>
            <Button danger onClick={() => decideFocused('deny')}>{t('Deny')}</Button>
            <Button
              type="primary"
              onClick={() => decideFocused('approve')}
              disabled={focusedRow.background ? !(focusedRow.background.canApprove || focusedRow.background.canSelfApproveWithCode) : !focusedRow.inlinePending?.canApprove}
            >
              {t('Approve')}
            </Button>
          </Space>
        </div>
      )}

      {attesting?.approvalRequirement && (
        <LariModal
          title={t('Approve {tool}', { tool: plainToolLabel(attesting.toolName) })}
          subtitle={attesting.argumentsSummary ? t('Arguments: {summary}', { summary: attesting.argumentsSummary }) : t('The tool runs once you approve.')}
          icon={<CheckOutlined aria-hidden />}
          onClose={() => setAttesting(null)}
          error={attestError}
          footer={(
            <FormFooter onCancel={() => setAttesting(null)} cancelDisabled={busyKeys.has(`${attesting.runId}:${attesting.toolCallId}`)}>
              <Button
                type="primary"
                disabled={!approvalComplete(attesting.approvalRequirement, attestation)}
                loading={busyKeys.has(`${attesting.runId}:${attesting.toolCallId}`)}
                onClick={() => {
                  setAttestError(null);
                  void decide(attesting, true, undefined, setAttestError, attestation).then((ok) => { if (ok) setAttesting(null); });
                }}
              >
                {t('Approve tool call')}
              </Button>
            </FormFooter>
          )}
        >
          <Flex vertical gap="middle">
            <ApprovalRequest request={attesting.request} missingAccess={attesting.missingAccess} />
            <ApprovalChanges changes={attesting.changes} />
            <ApprovalTarget toolName={attesting.toolName} preview={attesting.preview} />
            {toolPreview(attesting.toolName, attesting.arguments)}
            <ApprovalSummary
              arguments={attesting.argumentsTruncated ? attesting.arguments : unreviewedArguments(attesting.approvalRequirement, attesting.arguments)}
              summary={attesting.argumentsSummary}
              truncated={attesting.argumentsTruncated}
              truncatedFields={attesting.argumentsTruncatedFields}
            />
            <ApprovalAttestationFields requirement={attesting.approvalRequirement} values={attestation} onChange={setAttestation} arguments={attesting.arguments ?? null} />
            <ApprovalExtra toolName={attesting.toolName} arguments={attesting.arguments ?? null} values={attestation} />
          </Flex>
        </LariModal>
      )}

      {selfApproving && (
        <SoleApproverModal
          approval={selfApproving}
          busy={busyKeys.has(`${selfApproving.runId}:${selfApproving.toolCallId}`)}
          error={selfError}
          onClose={() => setSelfApproving(null)}
          onApprove={(code, reason) => {
            setSelfError(null);
            void decide(selfApproving, true, reason, setSelfError, undefined, { code }).then((ok) => { if (ok) setSelfApproving(null); });
          }}
        />
      )}

      {selfBackground && (
        <SoleApproverModal
          approval={selfBackground}
          busy={busyKeys.has(selfBackground.id)}
          error={selfError}
          onClose={() => setSelfBackground(null)}
          onApprove={(code, reason) => {
            setSelfError(null);
            void decideBackground(selfBackground, 'approve', reason, setSelfError, { code }).then((ok) => { if (ok) setSelfBackground(null); });
          }}
        />
      )}

      {inspecting && (
        <LariModal
          title={plainToolLabel(inspecting.toolName)}
          subtitle={t('{risk} · asked by {agent}', { risk: riskPhrase(inspecting.risk), agent: agentDisplayName(inspecting.agentName) || t('the agent') })}
          icon={<InfoCircleOutlined aria-hidden />}
          onClose={() => setInspecting(null)}
          footer={(
            <Space>
              <Button onClick={() => setInspecting(null)}>{t('Close')}</Button>
              {inspecting.canApprove && !inspecting.approvalRequirement && (
                <Button
                  type="primary"
                  danger={needsApprovalConfirmation(inspecting)}
                  disabled={hidesItsTarget(inspecting.toolName, inspecting.preview)}
                  loading={busyKeys.has(`${inspecting.runId}:${inspecting.toolCallId}`)}
                  onClick={() => void decide(inspecting, true).then((ok) => { if (ok) setInspecting(null); })}
                >
                  {t('Approve this request')}
                </Button>
              )}
            </Space>
          )}
        >
          <Typography.Title level={5}>{describeRequest({ ...inspecting, inlinePending: inspecting, background: undefined })}</Typography.Title>
          <Typography.Paragraph strong>{t('If you approve: {tool} runs now.', { tool: plainToolLabel(inspecting.toolName) })}</Typography.Paragraph>
          <ApprovalRequest request={inspecting.request} missingAccess={inspecting.missingAccess} />
          <ApprovalChanges changes={inspecting.changes} />
          {toolPreview(inspecting.toolName, inspecting.arguments)}
          <ApprovalTarget toolName={inspecting.toolName} preview={inspecting.preview} />
          {approvalIsBlind(inspecting) && <NoPreview />}
          <ApprovalSummary
            arguments={inspecting.arguments}
            summary={inspecting.argumentsSummary}
            truncated={inspecting.argumentsTruncated}
            truncatedFields={inspecting.argumentsTruncatedFields}
            nameValue={nameArgument ? (key, value) => nameArgument({ toolName: inspecting.toolName, key, value }) : undefined}
          />
        </LariModal>
      )}

      {denying && (
        <LariModal
          title={t('Deny {tool}', { tool: plainToolLabel(denying.toolName) })}
          subtitle={denyingBackground
            ? t('The tool will not run. The agent sees your reason when it checks the action, and the reason is recorded in the audit trail.')
            : t('The agent receives your reason as the result of the tool call and can adapt. The reason is also recorded in the audit trail.')}
          icon={<CloseOutlined aria-hidden />}
          onClose={closeDeny}
          error={denyError}
          footer={(
            <FormFooter onCancel={closeDeny} cancelDisabled={denyBusy} blockedReason={missingReason}>
              <Button type="primary" danger onClick={() => void submitDeny()} disabled={Boolean(missingReason) || denyBusy} loading={denyBusy}>
                {denyingBackground ? t('Deny action') : t('Deny tool call')}
              </Button>
            </FormFooter>
          )}
        >
          <FormField label={t('Reason')} required hint={t('At least {min} characters, at most {max}.', { min: MIN_DENY_REASON_LENGTH, max: MAX_DENY_REASON_LENGTH })}>
            <Input.TextArea
              value={denyReason}
              onChange={(event) => setDenyReason(event.target.value)}
              maxLength={MAX_DENY_REASON_LENGTH}
              rows={4}
              aria-label={t('Reason for denying')}
              placeholder={t('For example: wrong recipient, ask the user to confirm first.')}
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
          onClose={() => { drawerRef.current = null; setDrawerAction(null); setDrawerDetail(null); setDrawerError(null); }}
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
