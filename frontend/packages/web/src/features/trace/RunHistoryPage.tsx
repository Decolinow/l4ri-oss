import React, { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { Alert, Badge, Button, Flex, Grid, Segmented, Select, Tag, Tooltip, Typography } from 'antd';
import {
  CheckCircleOutlined,
  CloseOutlined,
  FilterOutlined,
  ReloadOutlined,
} from '@ant-design/icons';
import { useAuth } from '../../app/AuthContext';
import { useNavigationTrail } from '../../app/frontend/useNavigationTrail';
import { LariPageHeader } from '../../design-system/layouts';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { LariMoney } from '../../design-system/components/LariMoney';
import { LariEmptyState } from '../../design-system/components/LariEmptyState';
import { LariDrawer } from '../../design-system/components/LariDrawer';
import { LariDataTable, type LariDataTableColumn, type LariDataTableRowTitle } from '../../design-system/components/LariDataTable';
import type { LariRowAction } from '../../design-system/components/LariRowActions';
import { lariIcons } from '../../design-system/icons/lariIcons';
import { useAdminFormatters } from '../../hooks/useFormatters';
import {
  RunHistoryFilterBar,
  MODEL_VALUE_SEPARATOR,
  type RunFilterChoice,
  type RunModelChoice,
} from './RunHistoryFilterBar';
import {
  EMPTY_RUN_FILTERS,
  RUN_SORT_LABELS,
  RUN_STATE_LABELS,
  RUN_STATE_TONES,
  buildRunFilterChips,
  buildRunsQuery,
  countMoreFilters,
  formatRelativeTime,
  formatRunDuration,
  hasActiveFilters,
  isSearchTextUsable,
  nonObviousRunFilterChips,
  parseRunFilters,
  removeRunFilter,
  serializeRunFilters,
  type RunFilterChip,
  type RunHistoryFilters,
  type RunSort,
} from './runHistoryQuery';
import { agentDisplayName, localizeTraceDetail } from './TraceEventRow';
import { FailureReason } from './FailureReason';
import { actionTitle, answeredRequest } from './runOutcome';
import { NAMES_RECORDED_SINCE, noRecordOfWho } from '../../utils/userLabels';
import { LariPageSkeleton } from '../../design-system/components/LariPageSkeleton';
import { useTestRows } from '../admin/useTestRows';
import { isTestText } from '../../utils/testData';
import { t, tn } from '../../i18n';
import { AgentRunEventType } from '../../types';

const ChatIcon = lariIcons.conversation;
const TraceIcon = lariIcons.inspect;

const PAGE_SIZE = 50;
const SEARCH_DEBOUNCE_MS = 400;
const TYPE_AHEAD_DEBOUNCE_MS = 300;

export interface RunHistoryAgent {
  id: string;
  name?: string | null;
  deleted?: boolean;
  shortId?: string | null;
}

export interface RunHistoryOwner {
  id?: string | null;
  name?: string | null;
  deleted?: boolean;
}

export interface RunHistoryItem {
  runId: string;
  sessionId?: string | null;
  agent?: RunHistoryAgent | null;
  /** The label as one string; used only when `agent` is missing. */
  agentName?: string | null;
  owner?: RunHistoryOwner | null;
  summary?: string | null;
  state: string;
  /** Why a failed run failed, in one line. */
  failureReason?: string | null;
  /** The worker executing a running run stopped reporting; the run is ended as interrupted shortly after. */
  heartbeatOverdue?: boolean;
  createdAt: string;
  startedAt?: string | null;
  completedAt?: string | null;
  durationMs?: number | null;
  executionMode?: string | null;
  provider?: string | null;
  model?: string | null;
  parentRunId?: string | null;
  isDelegated?: boolean;
  childCount?: number;
  cost?: { amount: number; currency?: string | null; estimated?: boolean } | null;
  hasApproval?: boolean;
}

interface RunHistoryCount {
  value: number;
  capped?: boolean;
  approximate?: boolean;
}

interface RunHistoryResponse {
  items: RunHistoryItem[];
  limit?: number;
  hasMore?: boolean;
  nextCursor?: string | null;
  count?: RunHistoryCount | null;
}

interface AdminFilterChoices {
  agents?: { id: string; name?: string | null; deleted?: boolean; shortId?: string | null; runs?: number }[];
  users?: { id: string; name?: string | null; deleted?: boolean; runs?: number }[];
  truncated?: boolean;
  agentsTruncated?: boolean;
  usersTruncated?: boolean;
}

export interface RunHistoryPageProps {
  onOpenRun: (runId: string) => void;
  /** Opens the chat of a session (`/chat/:sessionId`). Without it the session is shown as text. */
  onOpenSession?: (sessionId: string) => void;
  /** `own` lists the caller's runs; `all` is the administrator view over every user of the tenant. */
  scope?: 'own' | 'all';
  /** Offers the "Mine / Everyone" choice; given only to a person who may read every run. */
  onScopeChange?: (scope: 'own' | 'all') => void;
}

/** The label of an agent: its name, never a raw id. A name that is unknown says so and offers the short id. */
export function describeRunAgent(run: Pick<RunHistoryItem, 'agent' | 'agentName'>): {
  text: string; deleted: boolean; unknown: boolean; shortId: string;
} {
  const agent = run.agent;
  const name = (agent?.name ?? '').trim();
  const fallback = (run.agentName ?? '').trim();
  const shortId = (agent?.shortId ?? (agent?.id ?? '').slice(0, 8)) || '';
  if (name) return { text: agentDisplayName(name), deleted: agent?.deleted === true, unknown: false, shortId };
  if (!agent && fallback && fallback.toLowerCase() !== 'unknown agent') {
    return { text: agentDisplayName(fallback), deleted: false, unknown: false, shortId };
  }
  return { text: t('Unknown agent'), deleted: true, unknown: true, shortId };
}

function ownerName(owner: RunHistoryOwner | null | undefined, at?: string | null): { text: string; deleted: boolean; unknown: boolean } {
  const name = (owner?.name ?? '').trim();
  if (name) return { text: name, deleted: owner?.deleted === true, unknown: false };
  return { text: noRecordOfWho(at), deleted: true, unknown: true };
}

/** Accounts the automated checks create and delete; their runs are tests. */
const DISPOSABLE_USER = /^disposable(?![\p{L}\p{N}])/iu;

function readFiltersFromUrl(): RunHistoryFilters {
  try {
    return parseRunFilters(window.location.search);
  } catch {
    return EMPTY_RUN_FILTERS;
  }
}

function writeFiltersToUrl(filters: RunHistoryFilters) {
  try {
    const params = new URLSearchParams(serializeRunFilters(filters));
    // Which list is open is not a filter: it stays in the address so a reload keeps it.
    const scope = new URLSearchParams(window.location.search).get('scope');
    if (scope) params.set('scope', scope);
    const query = params.toString();
    const next = `${window.location.pathname}${query ? `?${query}` : ''}${window.location.hash}`;
    if (next !== `${window.location.pathname}${window.location.search}${window.location.hash}`) {
      window.history.replaceState(window.history.state, '', next);
    }
  } catch {
    // The address is a convenience; the filters still work without it.
  }
}

async function readError(response: Response, fallback: string): Promise<string> {
  const payload = await response.json().catch(() => null) as { code?: string; message?: string } | null;
  if (payload?.code === 'invalid_cursor') return t('The list changed while you were reading it. Reload it to continue.');
  if (response.status === 403) return t('You do not have access to this run history.');
  return payload?.message || fallback;
}

function agentChoice(agent: { id: string; name?: string | null; deleted?: boolean; shortId?: string | null }): RunFilterChoice {
  const name = (agent.name ?? '').trim();
  const shortId = agent.shortId ?? agent.id.slice(0, 8);
  return name
    ? { value: agent.id, label: agentDisplayName(name), deleted: agent.deleted === true }
    : { value: agent.id, label: t('Unknown agent {id}', { id: shortId }), deleted: true };
}

function modelChoice(provider: string, model: string): RunModelChoice {
  return {
    value: `${provider}${MODEL_VALUE_SEPARATOR}${model}`,
    label: [provider, model].filter(Boolean).join(' / '),
  };
}

export function RunHistoryPage({ onOpenRun, onOpenSession, scope = 'own', onScopeChange }: RunHistoryPageProps) {
  const { apiFetch } = useAuth();
  const { formatDate, formatNumber, formatTime, locale } = useAdminFormatters();
  const screens = Grid.useBreakpoint();
  const isPhone = screens.xs === true;
  const isAdminView = scope === 'all';
  const baseUrl = isAdminView ? '/api/admin/runs' : '/api/lari/runs';
  // The navigation registry names the group the entry lives in; without a host the page names itself.
  const trail = useNavigationTrail();
  const title = t('Run history');

  const [filters, setFiltersState] = useState<RunHistoryFilters>(readFiltersFromUrl);
  const [searchDraft, setSearchDraft] = useState(filters.q);
  const [items, setItems] = useState<RunHistoryItem[]>([]);
  const runTests = useTestRows(items, (run) => {
    const owner = (run.owner?.name ?? '').trim();
    // The shared rule reads names; a disposable account is marked so it counts as a test with them.
    return [describeRunAgent(run).text, run.summary, owner, DISPOSABLE_USER.test(owner) ? 'livetest' : null];
  }, isTestText);
  // Said once above the list, instead of under every row that predates the record of who asked.
  const ownerNotRecorded = scope === 'all' && runTests.visible.some((run) => !(run.owner?.name ?? '').trim() && new Date(run.createdAt) < NAMES_RECORDED_SINCE);
  const [nextCursor, setNextCursor] = useState<string | null>(null);
  const [hasMore, setHasMore] = useState(false);
  const [count, setCount] = useState<RunHistoryCount | null>(null);
  const [isLoading, setIsLoading] = useState(true);
  const [isLoadingMore, setIsLoadingMore] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [loadMoreError, setLoadMoreError] = useState<string | null>(null);
  const [drawerOpen, setDrawerOpen] = useState(false);
  const [moreFiltersOpen, setMoreFiltersOpen] = useState(false);
  const [reloadToken, setReloadToken] = useState(0);
  const [agentChoices, setAgentChoices] = useState<Record<string, RunFilterChoice>>({});
  const [userChoices, setUserChoices] = useState<Record<string, RunFilterChoice>>({});
  const [choicesComplete, setChoicesComplete] = useState(false);
  const [now, setNow] = useState(() => Date.now());
  const requestSequence = useRef(0);
  const committedSearch = useRef(filters.q);
  const cursorRef = useRef<string | null>(null);

  const setFilters = useCallback((patch: Partial<RunHistoryFilters>) => {
    setFiltersState((current) => ({ ...current, ...patch }));
  }, []);

  // The address always shows the filters, so a link or a reload brings the same list back.
  useEffect(() => { writeFiltersToUrl(filters); }, [filters]);

  // The text box commits after a pause (or on Enter); a single character is not a search.
  const commitSearch = useCallback((text: string) => {
    const usable = isSearchTextUsable(text) ? text : (text.trim() === '' ? '' : null);
    if (usable === null) return;
    committedSearch.current = usable;
    setFiltersState((current) => (current.q === usable ? current : { ...current, q: usable }));
  }, []);
  useEffect(() => {
    if (searchDraft.trim() === filters.q.trim()) return undefined;
    const timer = window.setTimeout(() => commitSearch(searchDraft), SEARCH_DEBOUNCE_MS);
    return () => window.clearTimeout(timer);
  }, [searchDraft, filters.q, commitSearch]);
  // A chip or Clear filters empties the filter: the text box follows.
  useEffect(() => {
    if (filters.q === committedSearch.current) return;
    committedSearch.current = filters.q;
    setSearchDraft(filters.q);
  }, [filters.q]);

  const query = serializeRunFilters(filters);

  // First page of the current filters. A newer request wins over a slower older one.
  useEffect(() => {
    const sequence = ++requestSequence.current;
    setIsLoading(true);
    setError(null);
    setLoadMoreError(null);
    (async () => {
      try {
        const params = buildRunsQuery(filters, { limit: PAGE_SIZE, count: 'estimate' });
        const response = await apiFetch(`${baseUrl}?${params.toString()}`);
        if (!response.ok) throw new Error(await readError(response, t('Could not load the run history.')));
        const payload = await response.json() as RunHistoryResponse;
        if (sequence !== requestSequence.current) return;
        const rows = Array.isArray(payload.items) ? payload.items : [];
        setItems(rows);
        cursorRef.current = payload.nextCursor ?? null;
        setNextCursor(payload.nextCursor ?? null);
        setHasMore(payload.hasMore === true && Boolean(payload.nextCursor));
        setCount(payload.count ?? null);
        setNow(Date.now());
      } catch (loadError) {
        if (sequence !== requestSequence.current) return;
        setItems([]);
        setNextCursor(null);
        setHasMore(false);
        setCount(null);
        setError(loadError instanceof Error ? loadError.message : t('Could not load the run history.'));
      } finally {
        if (sequence === requestSequence.current) setIsLoading(false);
      }
    })();
    // `query` is the serialised form of `filters`: the request depends on it, not on the object identity.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [apiFetch, baseUrl, query, reloadToken]);

  // The list reads again when the person comes back to the tab, so the header says when it last read instead of offering a button.
  useEffect(() => {
    const readAgain = () => {
      if (document.visibilityState === 'visible') setReloadToken((token) => token + 1);
    };
    document.addEventListener('visibilitychange', readAgain);
    return () => document.removeEventListener('visibilitychange', readAgain);
  }, []);

  const loadMore = useCallback(async () => {
    const cursor = cursorRef.current;
    if (!cursor) return;
    const sequence = requestSequence.current;
    setIsLoadingMore(true);
    setLoadMoreError(null);
    try {
      const params = buildRunsQuery(filters, { limit: PAGE_SIZE, cursor });
      const response = await apiFetch(`${baseUrl}?${params.toString()}`);
      if (!response.ok) throw new Error(await readError(response, t('Could not load more runs.')));
      const payload = await response.json() as RunHistoryResponse;
      if (sequence !== requestSequence.current) return;
      const rows = Array.isArray(payload.items) ? payload.items : [];
      setItems((current) => {
        const seen = new Set(current.map((item) => item.runId));
        return [...current, ...rows.filter((row) => !seen.has(row.runId))];
      });
      cursorRef.current = payload.nextCursor ?? null;
      setNextCursor(payload.nextCursor ?? null);
      setHasMore(payload.hasMore === true && Boolean(payload.nextCursor));
    } catch (loadError) {
      if (sequence === requestSequence.current) {
        setLoadMoreError(loadError instanceof Error ? loadError.message : t('Could not load more runs.'));
      }
    } finally {
      if (sequence === requestSequence.current) setIsLoadingMore(false);
    }
  }, [apiFetch, baseUrl, filters]);

  // The choices of the Agent and User selects. The administrator route lists what the tenant's runs hold; a member's
  // agent list is the agents they can run, completed by the agents their runs name.
  const mergeChoices = useCallback((payload: AdminFilterChoices) => {
    setAgentChoices((current) => {
      const next = { ...current };
      for (const agent of payload.agents ?? []) next[agent.id] = agentChoice(agent);
      return next;
    });
    setUserChoices((current) => {
      const next = { ...current };
      for (const user of payload.users ?? []) {
        const name = (user.name ?? '').trim();
        next[user.id] = name
          ? { value: user.id, label: name, deleted: user.deleted === true }
          : { value: user.id, label: noRecordOfWho(), deleted: true };
      }
      return next;
    });
  }, []);

  useEffect(() => {
    let cancelled = false;
    (async () => {
      try {
        if (isAdminView) {
          const response = await apiFetch('/api/admin/runs/filters');
          if (!response.ok) return;
          const payload = await response.json() as AdminFilterChoices;
          if (cancelled) return;
          mergeChoices(payload);
          setChoicesComplete(payload.truncated !== true && payload.agentsTruncated !== true && payload.usersTruncated !== true);
        } else {
          const response = await apiFetch('/api/lari/agents');
          if (!response.ok) return;
          const payload = await response.json() as { id: string; name?: string | null }[];
          if (cancelled || !Array.isArray(payload)) return;
          mergeChoices({ agents: payload.map((agent) => ({ id: agent.id, name: agent.name, deleted: false })) });
        }
      } catch {
        // The selects still offer what the loaded runs name.
      }
    })();
    return () => { cancelled = true; };
  }, [apiFetch, isAdminView, mergeChoices]);

  const typeAheadTimer = useRef<number | undefined>(undefined);
  const searchChoices = useCallback((text: string) => {
    if (!isAdminView || text.trim().length < 1) return;
    window.clearTimeout(typeAheadTimer.current);
    typeAheadTimer.current = window.setTimeout(async () => {
      try {
        const response = await apiFetch(`/api/admin/runs/filters?q=${encodeURIComponent(text.trim().slice(0, 100))}`);
        if (response.ok) mergeChoices(await response.json() as AdminFilterChoices);
      } catch {
        // Type-ahead is best effort.
      }
    }, TYPE_AHEAD_DEBOUNCE_MS);
  }, [apiFetch, isAdminView, mergeChoices]);
  useEffect(() => () => window.clearTimeout(typeAheadTimer.current), []);

  const agentOptions = useMemo(() => {
    const merged: Record<string, RunFilterChoice> = { ...agentChoices };
    for (const run of items) {
      if (run.agent?.id) merged[run.agent.id] = agentChoice(run.agent);
    }
    if (filters.agentId && !merged[filters.agentId]) {
      merged[filters.agentId] = { value: filters.agentId, label: t('Unknown agent {id}', { id: filters.agentId.slice(0, 8) }), deleted: true };
    }
    return Object.values(merged).sort((a, b) => a.label.localeCompare(b.label));
  }, [agentChoices, items, filters.agentId]);

  const userOptions = useMemo(() => {
    if (!isAdminView) return undefined;
    const merged: Record<string, RunFilterChoice> = { ...userChoices };
    for (const run of items) {
      if (run.owner?.id) merged[run.owner.id] = { value: run.owner.id, label: ownerName(run.owner, run.createdAt).text, deleted: ownerName(run.owner).deleted };
    }
    if (filters.userId && !merged[filters.userId]) {
      merged[filters.userId] = { value: filters.userId, label: noRecordOfWho(), deleted: true };
    }
    return Object.values(merged).sort((a, b) => a.label.localeCompare(b.label));
  }, [isAdminView, userChoices, items, filters.userId]);

  const modelOptions = useMemo(() => {
    const merged = new Map<string, RunModelChoice>();
    for (const run of items) {
      if (run.provider || run.model) merged.set(`${run.provider ?? ''}${MODEL_VALUE_SEPARATOR}${run.model ?? ''}`, modelChoice(run.provider ?? '', run.model ?? ''));
    }
    if (filters.provider || filters.model) {
      const selected = modelChoice(filters.provider, filters.model);
      merged.set(selected.value, selected);
    }
    return Array.from(merged.values()).sort((a, b) => a.label.localeCompare(b.label));
  }, [items, filters.provider, filters.model]);

  const chips = useMemo(() => buildRunFilterChips(filters, {
    agent: agentOptions.find((choice) => choice.value === filters.agentId)?.label,
    user: userOptions?.find((choice) => choice.value === filters.userId)?.label,
  }), [filters, agentOptions, userOptions]);
  const active = hasActiveFilters(filters);
  // On a wide screen the row shows the value of search, agent, state and period: a chip repeats it. The phone shows every filter as a chip.
  const shownChips = isPhone ? chips : nonObviousRunFilterChips(chips, moreFiltersOpen);

  const clearFilters = useCallback(() => {
    setFiltersState((current) => ({ ...EMPTY_RUN_FILTERS, sort: current.sort }));
    setSearchDraft('');
  }, []);

  const removeChip = (chip: RunFilterChip) => setFiltersState((current) => removeRunFilter(current, chip));

  // A chosen agent or user that the choices of the tenant do not hold (a removed one, an old link).
  const missingOption = isAdminView && choicesComplete && !isLoading && items.length === 0 && !error
    ? (filters.agentId && !agentChoices[filters.agentId] ? 'agent'
      : filters.userId && !userChoices[filters.userId] ? 'user' : null)
    : null;

  const countText = useMemo(() => {
    const shown = items.length;
    const base = tn(shown, '{count} run shown', '{count} runs shown', { count: formatNumber(shown) });
    if (!count) return base;
    if (count.approximate) return t('{shown}, about {count} matching', { shown: base, count: formatNumber(count.value) });
    return count.capped
      ? t('{shown}, more than {count} matching', { shown: base, count: formatNumber(count.value) })
      : t('{shown} of {count} matching', { shown: base, count: formatNumber(count.value) });
  }, [items.length, count, formatNumber]);

  const filterBar = (
    <RunHistoryFilterBar
      filters={filters}
      onChange={setFilters}
      searchDraft={searchDraft}
      onSearchDraftChange={setSearchDraft}
      onSearchCommit={() => commitSearch(searchDraft)}
      agents={agentOptions}
      users={userOptions}
      models={modelOptions}
      onAgentSearch={searchChoices}
      onUserSearch={searchChoices}
      layout={isPhone ? 'stacked' : 'row'}
      moreOpen={moreFiltersOpen}
      onMoreOpenChange={setMoreFiltersOpen}
      moreActiveCount={countMoreFilters(filters)}
    />
  );

  const agentText = (run: RunHistoryItem) => {
    const label = describeRunAgent(run);
    return { label, full: label.deleted && !label.unknown ? t('{name} (deleted)', { name: label.text }) : label.text };
  };

  // A request that names its action is titled by it, and a bare "yes" says what it answers; the message stays underneath.
  const titleOf = (run: RunHistoryItem) => actionTitle(run.summary) ?? (run.summary || t('Run without a text prompt'));
  const underTitle = (run: RunHistoryItem) => {
    if (actionTitle(run.summary)) return run.summary ?? undefined;
    const request = answeredRequest(run, items);
    return request ? t('In reply to: {request}', { request }) : undefined;
  };

  // Record rows: the message is the title (the delegation tag and the parent link sit under it), the state is the status, and the
  // agent, owner, time, duration and cost are fields. Nothing scrolls sideways at any width.
  const columns: LariDataTableColumn<RunHistoryItem>[] = [
    { header: t('Message'), key: 'summary', role: 'title', minWidth: 260, render: (run) => titleOf(run) },
    {
      header: t('State'),
      key: 'state',
      kind: 'status',
      render: (run) => (
        <Flex vertical gap={4} align="flex-start">
          <LariStatusTag status={run.state} labels={RUN_STATE_LABELS} toneMap={RUN_STATE_TONES} />
          {run.heartbeatOverdue
            ? <Tooltip title={t('The server running it has stopped reporting. If it does not come back, the run ends as interrupted.')}><LariStatusTag status="NoResponse" tone="warning" labels={{ NoResponse: t('No response') }} /></Tooltip>
            : null}
          {run.childCount && run.childCount > 0
            ? <Tag>{tn(run.childCount, '{count} delegated run', '{count} delegated runs', { count: run.childCount })}</Tag>
            : null}
          {run.failureReason
            ? <FailureReason reason={localizeTraceDetail({ type: AgentRunEventType.RunFailed, detail: run.failureReason }) ?? run.failureReason} />
            : null}
          {run.hasApproval
            ? <Tooltip title={t('This run asked for a tool approval')}><Tag icon={<CheckCircleOutlined aria-hidden />}>{t('Approval')}</Tag></Tooltip>
            : null}
        </Flex>
      ),
    },
    { header: t('Agent'), key: 'agent', role: 'meta', render: (run) => agentText(run).full },
    ...(isAdminView ? [{
      header: t('User'),
      key: 'owner',
      role: 'meta' as const,
      render: (run: RunHistoryItem) => {
        const owner = ownerName(run.owner, run.createdAt);
        if (owner.unknown) return <Typography.Text type="secondary" className="run-history-muted">—</Typography.Text>;
        return owner.deleted
          ? <Typography.Text type="secondary" className="run-history-muted">{t('{name} (deleted)', { name: owner.text })}</Typography.Text>
          : <Typography.Text>{owner.text}</Typography.Text>;
      },
    }] : []),
    {
      header: t('Created'),
      key: 'created',
      kind: 'date',
      render: (run) => (
        <Tooltip title={formatDate(run.createdAt)}>
          <time dateTime={run.createdAt}>{formatRelativeTime(run.createdAt, locale, now)}</time>
        </Tooltip>
      ),
    },
    { header: t('Duration'), key: 'duration', kind: 'number', render: (run) => formatRunDuration(run.durationMs) || '-' },
    {
      header: t('Cost'),
      key: 'cost',
      kind: 'money',
      render: (run) => (run.cost
        ? <LariMoney amount={run.cost.amount} currency={run.cost.currency} prefix={run.cost.estimated ? '~' : undefined} />
        : '-'),
    },
  ];

  // "View trace" is the one inline action (the name is the tooltip and the accessible name) and "Open chat" is in the menu.
  const runActions = (run: RunHistoryItem): LariRowAction[] => {
    const actions: LariRowAction[] = [
      { key: 'trace', label: t('View trace'), icon: <TraceIcon aria-hidden />, primary: true, onClick: () => onOpenRun(run.runId) },
    ];
    if (run.sessionId && onOpenSession) {
      actions.push({ key: 'chat', label: t('Open chat'), icon: <ChatIcon aria-hidden />, onClick: () => onOpenSession(run.sessionId as string) });
    }
    return actions;
  };

  const runTitle = (run: RunHistoryItem): LariDataTableRowTitle => {
    const under = underTitle(run);
    const delegated = run.isDelegated || run.parentRunId;
    return {
    text: titleOf(run),
    subtitle: under || delegated ? (
      <Flex vertical gap={4} align="flex-start">
        {under ? <Typography.Text type="secondary" className="lari-u-overflow-wrap-anywhere">{under}</Typography.Text> : null}
        {delegated ? (
          <Flex gap="small" align="center" wrap>
            <Tag>{t('Delegated')}</Tag>
            {run.parentRunId ? (
              <Button
                type="link"
                size="small"
                className="run-history-inline-link"
                onClick={(event) => { event.stopPropagation(); onOpenRun(run.parentRunId as string); }}
              >
                {t('Open parent run')}
              </Button>
            ) : null}
          </Flex>
        ) : null}
      </Flex>
    ) : undefined,
    // The row is a real link to the run: a plain click stays in the application, a modified click opens a tab.
    href: `/runs/${encodeURIComponent(run.runId)}`,
    onOpen: () => onOpenRun(run.runId),
    };
  };

  const emptyState = missingOption ? (
    <LariEmptyState
      title={missingOption === 'agent' ? t('This agent is no longer in the list') : t('This user is no longer in the list')}
      description={t('The filter points to a choice that no longer exists (it has no runs in the last 30 days or it was removed). Clear the filters to see runs again.')}
      action={{ label: t('Clear filters'), onClick: clearFilters }}
    />
  ) : active ? (
    <LariEmptyState
      title={t('No run matches these filters')}
      description={t('Try fewer filters or a longer period.')}
      action={{ label: t('Clear filters'), onClick: clearFilters }}
    />
  ) : (
    <LariEmptyState
      title={t('No runs yet')}
      action={onScopeChange && !isAdminView ? { label: t("View everyone's runs"), onClick: () => onScopeChange('all') } : undefined}
      description={isAdminView ? t('No run has been recorded for this organization yet.') : t('Runs you start will appear here.')}
    />
  );

  return (
    <Flex vertical gap="large" className="run-history-page">
      <LariPageHeader
        breadcrumb={trail.length > 0 ? trail : [{ label: title }]}
        title={title}
        subtitle={isAdminView
          ? t('Review the runs of every user of this organization and open a detailed execution trace.')
          : t('Review agent activity and open a detailed execution trace.')}
        extra={<Typography.Text type="secondary" className="run-history-updated" data-testid="run-history-updated">{t('Updated at {time}', { time: formatTime(new Date(now).toISOString()) })}</Typography.Text>}
      />

      {onScopeChange ? (
        <Segmented
          aria-label={t('Whose runs')}
          className="lari-u-align-self-flex-start"
          value={scope}
          options={[{ value: 'own', label: t('Mine') }, { value: 'all', label: t('Everyone') }]}
          onChange={(value) => onScopeChange(value as 'own' | 'all')}
        />
      ) : null}

      {isPhone ? (
        <Flex gap="small" wrap>
          <Badge count={chips.length} size="small">
            <Button icon={<FilterOutlined aria-hidden />} onClick={() => setDrawerOpen(true)}>{t('Filters')}</Button>
          </Badge>
          {active ? <Button onClick={clearFilters}>{t('Clear filters')}</Button> : null}
        </Flex>
      ) : (
        <Flex vertical gap="small">
          {filterBar}
        </Flex>
      )}

      {isPhone ? (
        <LariDrawer title={t('Filters')} open={drawerOpen} onClose={() => setDrawerOpen(false)} width="100%" footer={(
          <Flex gap="small" justify="space-between">
            <Button onClick={clearFilters} disabled={!active}>{t('Clear filters')}</Button>
            <Button type="primary" onClick={() => setDrawerOpen(false)}>{t('Show runs')}</Button>
          </Flex>
        )}>
          {filterBar}
        </LariDrawer>
      ) : null}

      {shownChips.length > 0 ? (
        <Flex gap="small" wrap align="center" role="group" aria-label={t('Active filters')} className="run-history-chips">
          {shownChips.map((chip) => (
            <Button
              key={`${chip.key}:${chip.state ?? ''}`}
              size="small"
              shape="round"
              icon={<CloseOutlined aria-hidden />}
              iconPlacement="end"
              aria-label={t('Remove filter {filter}', { filter: chip.label })}
              onClick={() => removeChip(chip)}
            >
              {chip.label}
            </Button>
          ))}
        </Flex>
      ) : null}

      <Flex justify="space-between" align="center" gap="middle" wrap>
        <Flex align="center" gap="small" wrap>
          <Typography.Text type="secondary" role="status" aria-live="polite" data-testid="run-history-count">
            {isLoading ? t('Loading runs') : error || items.length === 0 ? '' : countText}
          </Typography.Text>
          {runTests.testSwitch}
          {active && !isPhone ? <Button size="small" type="link" onClick={clearFilters}>{t('Clear filters')}</Button> : null}
        </Flex>
        <Select
          aria-label={t('Sort runs')}
          className="run-history-sort"
          value={filters.sort}
          options={(Object.keys(RUN_SORT_LABELS) as RunSort[]).map((sort) => ({ value: sort, label: t(RUN_SORT_LABELS[sort]) }))}
          onChange={(sort) => setFilters({ sort })}
        />
      </Flex>

      {ownerNotRecorded && (
        <Typography.Text type="secondary">
          {t('Runs before {date} do not record who asked.', { date: NAMES_RECORDED_SINCE.toLocaleDateString(locale) })}
        </Typography.Text>
      )}

      {error && (
        <Alert
          type="error"
          showIcon
          role="alert"
          title={error}
          action={<Button size="small" icon={<ReloadOutlined aria-hidden />} onClick={() => setReloadToken((token) => token + 1)}>{t('Retry')}</Button>}
        />
      )}

      {isLoading && items.length === 0 ? (
        <LariPageSkeleton label={t('Loading run history')} rows={6} card />
      ) : error && items.length === 0 ? null
      : items.length === 0 ? (
        emptyState
      ) : (
        <Flex vertical gap="middle">
          <div role="region" aria-label={t('Runs')} data-testid="run-history-table">
          <LariDataTable<RunHistoryItem>
            items={runTests.visible}
            getKey={(run) => run.runId}
            columns={columns}
            layout="rows"
            density="compact"
            itemNoun="runs"
            aria-label={t('Run list')}
            pageSize={Math.max(PAGE_SIZE, items.length)}
            getRowLabel={(run) => t('{agent} run', { agent: describeRunAgent(run).text })}
            rowTitle={runTitle}
            rowActions={runActions}
            maxRowActions={1}
            rowClassName={(run) => (describeRunAgent(run).deleted ? 'run-history-row run-history-row--muted' : 'run-history-row')}
          />
          </div>
          {loadMoreError && <Alert type="error" showIcon role="alert" title={loadMoreError} />}
          {hasMore && nextCursor ? (
            <Flex justify="center">
              <Button onClick={() => void loadMore()} loading={isLoadingMore}>{t('Load more')}</Button>
            </Flex>
          ) : null}
        </Flex>
      )}
    </Flex>
  );
}

export default RunHistoryPage;
