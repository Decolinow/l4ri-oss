import React, { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { Alert, Badge, Button, Flex, Grid, Select, Tag, Tooltip, Typography } from 'antd';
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
import { LariLoader } from '../../design-system/components/LariLoader';
import { LariEmptyState } from '../../design-system/components/LariEmptyState';
import { LariDrawer } from '../../design-system/components/LariDrawer';
import { LariTable } from '../../design-system/components/LariTable';
import { LariRowActions, type LariRowAction } from '../../design-system/components/LariRowActions';
import { toTableColumn } from '../../design-system/components/LariDataTable';
import { lariIcons } from '../../design-system/icons/lariIcons';
import { useFormatters } from '../../hooks/useFormatters';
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

const ChatIcon = lariIcons.conversation;
const TraceIcon = lariIcons.inspect;

const PAGE_SIZE = 50;
const SEARCH_DEBOUNCE_MS = 400;
const TYPE_AHEAD_DEBOUNCE_MS = 300;

/**
 * The width of each column of the run table, in pixels. The Message column has none: it takes what the others leave (and is clamped to two
 * lines). The others are fixed so that the State tag never wraps ("Comp / leted"), an agent name is cut with an ellipsis and a tooltip
 * instead of being squeezed into a column of letters, and the table scrolls inside its container below {@link runTableMinWidth}. The widths add
 * up to less than the content area of a 1440 px window (sidebar open) in both views, so the Cost column is never hidden behind the sticky
 * actions column there; the delegated-runs and approval tags sit under the state tag instead of in a column of their own.
 */
export const RUN_COLUMN_WIDTHS: Readonly<Record<string, number | undefined>> = {
  agent: 180,
  owner: 130,
  summary: undefined,
  state: 140,
  created: 112,
  duration: 132,
  cost: 116,
  // Two icon-only 24 px buttons (View trace, More actions: the name is the tooltip and the accessible name), the gap and the cell padding take 84 px, so 112 leaves room and the sticky column never overflows.
  actions: 112,
};

/** The width the Message column needs at least; the table is as wide as the fixed columns plus this. */
export const RUN_MESSAGE_MIN_WIDTH = 200;

/** The narrowest the run table gets before it scrolls inside its container: the fixed columns of the given view plus the Message column. */
export const runTableMinWidth = (isAdminView: boolean): number => Object.entries(RUN_COLUMN_WIDTHS)
  .filter(([key]) => isAdminView || key !== 'owner')
  .reduce((sum, [, width]) => sum + (width ?? 0), RUN_MESSAGE_MIN_WIDTH);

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
}

/** The label of an agent: its name, never a raw id. A name that is unknown says so and offers the short id. */
export function describeRunAgent(run: Pick<RunHistoryItem, 'agent' | 'agentName'>): {
  text: string; deleted: boolean; unknown: boolean; shortId: string;
} {
  const agent = run.agent;
  const name = (agent?.name ?? '').trim();
  const fallback = (run.agentName ?? '').trim();
  const shortId = (agent?.shortId ?? (agent?.id ?? '').slice(0, 8)) || '';
  if (name) return { text: name, deleted: agent?.deleted === true, unknown: false, shortId };
  if (!agent && fallback && fallback.toLowerCase() !== 'unknown agent') {
    return { text: fallback, deleted: false, unknown: false, shortId };
  }
  return { text: 'Unknown agent', deleted: true, unknown: true, shortId };
}

function ownerName(owner: RunHistoryOwner | null | undefined): { text: string; deleted: boolean } {
  const name = (owner?.name ?? '').trim();
  if (name) return { text: name, deleted: owner?.deleted === true };
  return { text: 'Unknown user', deleted: true };
}

function readFiltersFromUrl(): RunHistoryFilters {
  try {
    return parseRunFilters(window.location.search);
  } catch {
    return EMPTY_RUN_FILTERS;
  }
}

function writeFiltersToUrl(filters: RunHistoryFilters) {
  try {
    const query = serializeRunFilters(filters);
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
  if (payload?.code === 'invalid_cursor') return 'The list changed while you were reading it. Reload it to continue.';
  if (response.status === 403) return 'You do not have access to this run history.';
  return payload?.message || fallback;
}

function agentChoice(agent: { id: string; name?: string | null; deleted?: boolean; shortId?: string | null }): RunFilterChoice {
  const name = (agent.name ?? '').trim();
  const shortId = agent.shortId ?? agent.id.slice(0, 8);
  return name
    ? { value: agent.id, label: name, deleted: agent.deleted === true }
    : { value: agent.id, label: `Unknown agent ${shortId}`, deleted: true };
}

function modelChoice(provider: string, model: string): RunModelChoice {
  return {
    value: `${provider}${MODEL_VALUE_SEPARATOR}${model}`,
    label: [provider, model].filter(Boolean).join(' / '),
  };
}

export function RunHistoryPage({ onOpenRun, onOpenSession, scope = 'own' }: RunHistoryPageProps) {
  const { apiFetch } = useAuth();
  const { formatDate, formatPreciseMoney, formatNumber, locale } = useFormatters();
  const screens = Grid.useBreakpoint();
  const isPhone = screens.xs === true;
  const isAdminView = scope === 'all';
  const baseUrl = isAdminView ? '/api/admin/runs' : '/api/lari/runs';
  // The navigation registry names the group the entry lives in; without a host the page names itself.
  const trail = useNavigationTrail();
  const title = isAdminView ? 'Runs' : 'Agent Runs';

  const [filters, setFiltersState] = useState<RunHistoryFilters>(readFiltersFromUrl);
  const [searchDraft, setSearchDraft] = useState(filters.q);
  const [items, setItems] = useState<RunHistoryItem[]>([]);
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
        if (!response.ok) throw new Error(await readError(response, 'Could not load the run history.'));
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
        setError(loadError instanceof Error ? loadError.message : 'Could not load the run history.');
      } finally {
        if (sequence === requestSequence.current) setIsLoading(false);
      }
    })();
    // `query` is the serialised form of `filters`: the request depends on it, not on the object identity.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [apiFetch, baseUrl, query, reloadToken]);

  const loadMore = useCallback(async () => {
    const cursor = cursorRef.current;
    if (!cursor) return;
    const sequence = requestSequence.current;
    setIsLoadingMore(true);
    setLoadMoreError(null);
    try {
      const params = buildRunsQuery(filters, { limit: PAGE_SIZE, cursor });
      const response = await apiFetch(`${baseUrl}?${params.toString()}`);
      if (!response.ok) throw new Error(await readError(response, 'Could not load more runs.'));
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
        setLoadMoreError(loadError instanceof Error ? loadError.message : 'Could not load more runs.');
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
          : { value: user.id, label: 'Unknown user', deleted: true };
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
      merged[filters.agentId] = { value: filters.agentId, label: `Unknown agent ${filters.agentId.slice(0, 8)}`, deleted: true };
    }
    return Object.values(merged).sort((a, b) => a.label.localeCompare(b.label));
  }, [agentChoices, items, filters.agentId]);

  const userOptions = useMemo(() => {
    if (!isAdminView) return undefined;
    const merged: Record<string, RunFilterChoice> = { ...userChoices };
    for (const run of items) {
      if (run.owner?.id) merged[run.owner.id] = { value: run.owner.id, label: ownerName(run.owner).text, deleted: ownerName(run.owner).deleted };
    }
    if (filters.userId && !merged[filters.userId]) {
      merged[filters.userId] = { value: filters.userId, label: 'Unknown user', deleted: true };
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
    const base = `${formatNumber(shown)} ${shown === 1 ? 'run' : 'runs'} shown`;
    if (!count) return base;
    if (count.approximate) return `${base}, about ${formatNumber(count.value)} matching`;
    return count.capped ? `${base}, more than ${formatNumber(count.value)} matching` : `${base} of ${formatNumber(count.value)} matching`;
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

  const columns = [
    {
      key: 'agent',
      title: 'Agent',
      width: RUN_COLUMN_WIDTHS.agent,
      ellipsis: { showTitle: false },
      render: (_: unknown, run: RunHistoryItem) => {
        const label = describeRunAgent(run);
        const full = `${label.text}${label.deleted && !label.unknown ? ' (deleted)' : ''}`;
        const text = label.deleted
          ? <Typography.Text type="secondary" className="run-history-muted run-history-ellipsis">{full}</Typography.Text>
          : <Typography.Text strong className="run-history-ellipsis">{full}</Typography.Text>;
        return (
          <Flex vertical gap={2}>
            <Tooltip title={label.unknown && label.shortId ? `${full}. Agent id starts with ${label.shortId}` : full}>{text}</Tooltip>
            {run.isDelegated || run.parentRunId ? (
              <Flex gap="small" align="center" wrap>
                <Tag>Delegated</Tag>
                {run.parentRunId ? (
                  <Button
                    type="link"
                    size="small"
                    className="run-history-inline-link"
                    onClick={(event) => { event.stopPropagation(); onOpenRun(run.parentRunId as string); }}
                  >
                    Open parent run
                  </Button>
                ) : null}
              </Flex>
            ) : null}
          </Flex>
        );
      },
    },
    ...(isAdminView ? [{
      key: 'owner',
      title: 'User',
      width: RUN_COLUMN_WIDTHS.owner,
      ellipsis: true,
      render: (_: unknown, run: RunHistoryItem) => {
        const owner = ownerName(run.owner);
        return owner.deleted
          ? <Typography.Text type="secondary" className="run-history-muted">{owner.text}{owner.text === 'Unknown user' ? '' : ' (deleted)'}</Typography.Text>
          : <Typography.Text>{owner.text}</Typography.Text>;
      },
    }] : []),
    {
      key: 'summary',
      title: 'Message',
      width: RUN_COLUMN_WIDTHS.summary,
      render: (_: unknown, run: RunHistoryItem) => (
        <Typography.Paragraph ellipsis={{ rows: 2 }} className="lari-u-margin-0">
          {run.summary || 'Run without a text prompt'}
        </Typography.Paragraph>
      ),
    },
    {
      key: 'state',
      title: 'State',
      width: RUN_COLUMN_WIDTHS.state,
      className: 'run-history-nowrap',
      render: (_: unknown, run: RunHistoryItem) => (
        <Flex vertical gap={4} align="flex-start">
          <LariStatusTag status={run.state} labels={RUN_STATE_LABELS} toneMap={RUN_STATE_TONES} />
          {run.childCount && run.childCount > 0
            ? <Tag>{run.childCount} delegated {run.childCount === 1 ? 'run' : 'runs'}</Tag>
            : null}
          {run.hasApproval
            ? <Tooltip title="This run asked for a tool approval"><Tag icon={<CheckCircleOutlined />}>Approval</Tag></Tooltip>
            : null}
        </Flex>
      ),
    },
    {
      key: 'created',
      title: 'Created',
      width: RUN_COLUMN_WIDTHS.created,
      className: 'run-history-nowrap',
      render: (_: unknown, run: RunHistoryItem) => (
        <Tooltip title={formatDate(run.createdAt)}>
          <time dateTime={run.createdAt}>{formatRelativeTime(run.createdAt, locale, now)}</time>
        </Tooltip>
      ),
    },
    // Numbers are right-aligned with tabular figures (the shared column kinds), so a column of durations or costs reads as a column.
    toTableColumn<RunHistoryItem>({
      header: 'Duration',
      key: 'duration',
      kind: 'number',
      width: RUN_COLUMN_WIDTHS.duration,
      render: (run) => formatRunDuration(run.durationMs) || '-',
    }),
    toTableColumn<RunHistoryItem>({
      header: 'Cost',
      key: 'cost',
      kind: 'money',
      width: RUN_COLUMN_WIDTHS.cost,
      render: (run) => (run.cost
        ? <span>{run.cost.estimated ? '~' : ''}{formatPreciseMoney(run.cost.amount, run.cost.currency)}</span>
        : '-'),
    }),
    // The row itself opens the trace; "View trace" is the one inline action (a link, not a solid button on every row) and
    // "Open chat" is in the menu.
    toTableColumn<RunHistoryItem>({
      header: '',
      key: 'actions',
      kind: 'actions',
      width: RUN_COLUMN_WIDTHS.actions,
      render: (run) => {
        const actions: LariRowAction[] = [
          { key: 'trace', label: 'View trace', icon: <TraceIcon />, primary: true, onClick: () => onOpenRun(run.runId) },
        ];
        if (run.sessionId && onOpenSession) {
          actions.push({ key: 'chat', label: 'Open chat', icon: <ChatIcon />, onClick: () => onOpenSession(run.sessionId as string) });
        }
        return <LariRowActions actions={actions} rowLabel={`${describeRunAgent(run).text} run`} max={1} />;
      },
    }),
  ];

  const emptyState = missingOption ? (
    <LariEmptyState
      title={missingOption === 'agent' ? 'This agent is no longer in the list' : 'This user is no longer in the list'}
      description="The filter points to a choice that no longer exists (it has no runs in the last 30 days or it was removed). Clear the filters to see runs again."
      action={{ label: 'Clear filters', onClick: clearFilters }}
    />
  ) : active ? (
    <LariEmptyState
      title="No run matches these filters"
      description="Try fewer filters or a longer period."
      action={{ label: 'Clear filters', onClick: clearFilters }}
    />
  ) : (
    <LariEmptyState
      title="No runs yet"
      description={isAdminView ? 'No run has been recorded for this tenant yet.' : 'Runs you start will appear here.'}
    />
  );

  return (
    <Flex vertical gap="large" className="run-history-page">
      <LariPageHeader
        breadcrumb={trail.length > 0 ? trail : [{ label: title }]}
        title={title}
        subtitle={isAdminView
          ? 'Review the runs of every user of this tenant and open a detailed execution trace.'
          : 'Review agent activity and open a detailed execution trace.'}
        extra={<Button icon={<ReloadOutlined />} onClick={() => setReloadToken((token) => token + 1)} loading={isLoading}>Refresh</Button>}
      />

      {isPhone ? (
        <Flex gap="small" wrap>
          <Badge count={chips.length} size="small">
            <Button icon={<FilterOutlined />} onClick={() => setDrawerOpen(true)}>Filters</Button>
          </Badge>
          {active ? <Button onClick={clearFilters}>Clear filters</Button> : null}
        </Flex>
      ) : (
        <Flex vertical gap="small">
          {filterBar}
        </Flex>
      )}

      {isPhone ? (
        <LariDrawer title="Filters" open={drawerOpen} onClose={() => setDrawerOpen(false)} width="100%" footer={(
          <Flex gap="small" justify="space-between">
            <Button onClick={clearFilters} disabled={!active}>Clear filters</Button>
            <Button type="primary" onClick={() => setDrawerOpen(false)}>Show runs</Button>
          </Flex>
        )}>
          {filterBar}
        </LariDrawer>
      ) : null}

      {shownChips.length > 0 ? (
        <Flex gap="small" wrap align="center" role="group" aria-label="Active filters" className="run-history-chips">
          {shownChips.map((chip) => (
            <Button
              key={`${chip.key}:${chip.state ?? ''}`}
              size="small"
              shape="round"
              icon={<CloseOutlined />}
              iconPlacement="end"
              aria-label={`Remove filter ${chip.label}`}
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
            {isLoading ? 'Loading runs' : error ? '' : countText}
          </Typography.Text>
          {active && !isPhone ? <Button size="small" type="link" onClick={clearFilters}>Clear filters</Button> : null}
        </Flex>
        <Select
          aria-label="Sort runs"
          className="run-history-sort"
          value={filters.sort}
          options={(Object.keys(RUN_SORT_LABELS) as RunSort[]).map((sort) => ({ value: sort, label: RUN_SORT_LABELS[sort] }))}
          onChange={(sort) => setFilters({ sort })}
        />
      </Flex>

      {error && (
        <Alert
          type="error"
          showIcon
          role="alert"
          title={error}
          action={<Button size="small" icon={<ReloadOutlined />} onClick={() => setReloadToken((token) => token + 1)}>Retry</Button>}
        />
      )}

      {isLoading && items.length === 0 ? (
        <LariLoader variant="page" label="Loading run history" />
      ) : error && items.length === 0 ? null
      : items.length === 0 ? (
        emptyState
      ) : (
        <Flex vertical gap="middle">
          <div role="region" aria-label="Runs" data-testid="run-history-table">
          <LariTable<RunHistoryItem>
            dataSource={items}
            columns={columns as never}
            tableLayout="fixed"
            scroll={{ x: runTableMinWidth(isAdminView) }}
            rowKey="runId"
            pagination={false}
            onRow={(run) => ({
              onClick: () => onOpenRun(run.runId),
              // The row is the primary target: reachable by keyboard like the link it replaces.
              tabIndex: 0,
              onKeyDown: (event: React.KeyboardEvent<HTMLTableRowElement>) => {
                if (event.target !== event.currentTarget || (event.key !== 'Enter' && event.key !== ' ')) return;
                event.preventDefault();
                onOpenRun(run.runId);
              },
            })}
            rowClassName={() => 'run-history-row'}
          />
          </div>
          {loadMoreError && <Alert type="error" showIcon role="alert" title={loadMoreError} />}
          {hasMore && nextCursor ? (
            <Flex justify="center">
              <Button onClick={() => void loadMore()} loading={isLoadingMore}>Load more</Button>
            </Flex>
          ) : null}
        </Flex>
      )}
    </Flex>
  );
}

export default RunHistoryPage;
