import { agentDisplayName } from '../../utils/agentName';
import React, { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { Badge, Button, Checkbox, Descriptions, Flex, Input, Pagination, Select, Space, Tag, Tooltip, Typography } from 'antd';
import type { Dayjs } from 'dayjs';
import { DeleteOutlined, EyeOutlined, FilterOutlined } from '@ant-design/icons';
import { useApiRequest } from '../../hooks/useApiRequest';
import { useAdminFormatters } from '../../hooks/useFormatters';
import { useLariConfirm } from '../../design-system/hooks';
import { LariFilterBar } from '../../design-system/components/LariFilterBar';
import { LariDrawer } from '../../design-system/components/LariDrawer';
import { LariAlert } from '../../design-system/components/LariAlert';
import { LariFormField } from '../../design-system/components/LariForm';
import { LariEmptyState } from '../../design-system/components/LariEmptyState';
import { LariErrorState } from '../../design-system/components/LariErrorState';
import { LariUserFilterSelect } from '../../design-system/components/LariUserFilterSelect';
import { LariDataTable } from '../../design-system/components/LariDataTable';
import { LariDateTimeCell } from '../../design-system/components/LariDateTimeCell';
import { useTenantUserOptions } from '../admin/useTenantUserOptions';
import { useRefreshOnReturn } from '../admin/useRefreshOnReturn';
import { useTestRows } from '../admin/useTestRows';
import { isTestText } from '../../utils/testData';
import { memoryCategoryLabel } from './memoryCategory';
import { userLabelText } from '../../utils/userLabels';
import { msg, t, tn } from '../../i18n';
import '../touchTargets.css';

const PAGE_SIZE = 25;
/** Typing in a text filter requests the list once the typing pauses. */
const TYPING_DEBOUNCE_MS = 300;

/** The value after it has been stable for `delay` ms. The first value is returned at once. */
function useDebounced<T>(value: T, delay: number): T {
  const [debounced, setDebounced] = useState(value);
  useEffect(() => {
    const timer = window.setTimeout(() => setDebounced(value), delay);
    return () => window.clearTimeout(timer);
  }, [value, delay]);
  return debounced;
}

export interface UserMemory {
  id: string;
  userId: string;
  excerpt: string;
  createdAt: string;
  sessionId?: string | null;
  runId?: string | null;
  agentId?: string | null;
  /** The agent the memory is private to; absent or null when every agent of the user recalls it. */
  agentScope?: string | null;
  /** The category the memory was saved with; absent for a memory saved before the audit entry recorded it. */
  category?: string | null;
  /** The tiers the memory was written to; absent for a memory saved before the audit entry recorded them. */
  tiers?: string[] | null;
}

interface BrowseResponse {
  total: number;
  truncated: boolean;
  items: UserMemory[];
}

/** The tiers a memory can be written to, as the filter offers them and the list names them. */
const MEMORY_TIERS = [
  { value: 'FullText', label: msg('By words') },
  { value: 'Vector', label: msg('By meaning') },
  { value: 'Graph', label: msg('By connections') },
];

/** The tier tags of a memory; a dash for a memory saved before the tiers were recorded. */
function tierTags(tiers?: string[] | null): React.ReactNode {
  if (!tiers || tiers.length === 0) return '—';
  return (
    <Space size={4} wrap>
      {tiers.map((tier) => <Tag key={tier}>{t(MEMORY_TIERS.find((option) => option.value === tier)?.label ?? tier)}</Tag>)}
    </Space>
  );
}

/** The list keeps only the start of a memory, so one that filled it is said to go on. */
const excerptText = (excerpt: string) => (excerpt.length >= 200 ? `${excerpt.trimEnd()}…` : excerpt || '—');

type DateRange =[Dayjs | null, Dayjs | null] | null;

/**
 * What the agents remember about each user (administrators only). It lists the live memories of the tenant with the filters the
 * API offers, shows a memory's excerpt and origin, and deletes one or several from every memory backend. The list holds a short
 * excerpt of each memory, not its full content, and nothing here is written to a log.
 */
export default function UserMemoriesPanel({
  onNotice,
  onError, onOpenSettings,
}: {
  onNotice: (message: string) => void;
  onError: (message: string | null) => void;
  onOpenSettings?: () => void;
}) {
  const requestJson = useApiRequest();
  const { formatDate } = useAdminFormatters();
  const { confirm } = useLariConfirm();
  const users = useTenantUserOptions();

  const [agents, setAgents] = useState<{ id: string; name: string }[]>([]);
  const [userId, setUserId] = useState('');
  const [agentId, setAgentId] = useState<string | undefined>();
  const [sessionId, setSessionId] = useState('');
  const [category, setCategory] = useState('');
  const [tier, setTier] = useState<string | undefined>();
  const [text, setText] = useState('');
  const [range, setRange] = useState<DateRange>(null);
  const [page, setPage] = useState(1);
  const [data, setData] = useState<BrowseResponse | null>(null);
  const [isLoading, setIsLoading] = useState(true);
  const [failure, setFailure] = useState<unknown>(null);
  const [selected, setSelected] = useState<string[]>([]);
  const [viewing, setViewing] = useState<UserMemory | null>(null);
  const [isDeleting, setIsDeleting] = useState(false);
  const [moreOpen, setMoreOpen] = useState(false);

  useEffect(() => {
    let cancelled = false;
    requestJson('/api/admin/agents')
      .then((list) => { if (!cancelled && Array.isArray(list)) setAgents((list as { id: string; name: string }[]).map(({ id, name }) => ({ id, name }))); })
      .catch(() => undefined);
    return () => { cancelled = true; };
  }, [requestJson]);

  const debouncedText = useDebounced(text, TYPING_DEBOUNCE_MS);
  const debouncedSession = useDebounced(sessionId, TYPING_DEBOUNCE_MS);
  const debouncedCategory = useDebounced(category, TYPING_DEBOUNCE_MS);

  const query = useMemo(() => {
    const params = new URLSearchParams({ limit: String(PAGE_SIZE), offset: String((page - 1) * PAGE_SIZE) });
    if (userId.trim()) params.set('userId', userId.trim());
    if (agentId) params.set('agentId', agentId);
    if (debouncedSession.trim()) params.set('sessionId', debouncedSession.trim());
    if (debouncedCategory.trim()) params.set('category', debouncedCategory.trim());
    if (tier) params.set('tier', tier);
    if (debouncedText.trim()) params.set('q', debouncedText.trim());
    if (range?.[0]) params.set('from', range[0].startOf('day').toISOString());
    if (range?.[1]) params.set('to', range[1].endOf('day').toISOString());
    return params.toString();
  }, [agentId, debouncedCategory, debouncedSession, debouncedText, page, range, tier, userId]);

  // Only the newest request applies: an older response that returns late must not overwrite a newer list.
  const loadTicket = useRef(0);
  const load = useCallback(async () => {
    const ticket = ++loadTicket.current;
    setIsLoading(true);
    try {
      const result = await requestJson(`/api/lari/memories/browse?${query}`) as BrowseResponse;
      if (ticket !== loadTicket.current) return;
      setData(result);
      setFailure(null);
    } catch (error) {
      if (ticket === loadTicket.current) setFailure(error);
    } finally {
      if (ticket === loadTicket.current) setIsLoading(false);
    }
  }, [query, requestJson]);

  useEffect(() => { void load(); }, [load]);

  const updatedAt = useRefreshOnReturn(load, data);

  // A filter change starts again from the first page and clears the selection.
  const changeFilter = <T,>(set: (value: T) => void) => (value: T) => { set(value); setPage(1); setSelected([]); };

  const agentName = (id?: string | null) => (id ? agentDisplayName(agents.find((agent) => agent.id === id)?.name ?? id) : '—');
  const userLabel = (id: string) => userLabelText(id, users);

  const remove = async (ids: string[]) => {
    if (ids.length === 0) return;
    const message = ids.length === 1
      ? t('Delete this memory? It is removed from every memory backend and the agent will no longer recall it. This cannot be undone.')
      : t('Delete {count} memories? They are removed from every memory backend and the agents will no longer recall them. This cannot be undone.', { count: ids.length });
    if (!(await confirm(message, { title: ids.length === 1 ? t('Delete memory?') : t('Delete memories?'), confirmLabel: ids.length === 1 ? t('Delete memory') : t('Delete {count} memories', { count: ids.length }) }))) return;
    setIsDeleting(true);
    onError(null);
    try {
      const result = await requestJson('/api/lari/memories/delete', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ ids }),
      }) as { deleted: number; skipped: number };
      onNotice(result.skipped > 0
        ? tn(result.deleted, 'Deleted {count} memory; {skipped} could not be deleted (already gone).', 'Deleted {count} memories; {skipped} could not be deleted (already gone).', { count: result.deleted, skipped: result.skipped })
        : tn(result.deleted, 'Deleted {count} memory.', 'Deleted {count} memories.', { count: result.deleted }));
      setSelected([]);
      setViewing(null);
      await load();
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Could not delete the memories.'));
    } finally {
      setIsDeleting(false);
    }
  };

  const total = data?.total ?? 0;
  // The server pages the list, so what is hidden and counted here is the tests of the page on screen.
  const memoryRows = useTestRows(data?.items ?? [], (memory) => [memory.excerpt, userLabelText(memory.userId, users)], isTestText);
  // Session, category and tier are the rarer filters: they sit under "More filters", which opens by itself while one is set.
  const moreActive = [sessionId.trim(), category.trim(), tier].filter(Boolean).length;
  const showMore = moreOpen || moreActive > 0;
  const hasFilter = Boolean(userId || agentId || sessionId.trim() || category.trim() || tier || text.trim() || range?.[0] || range?.[1]);

  return (
    <Flex vertical gap="middle">
      <LariAlert tone="note" heading={t('What are user memories?')}>
        {t('Facts and preferences an agent chose to remember about a user so it can use them in later conversations (for example, a preferred language). Each user can see and erase their own; here an administrator can review and delete them for the whole organization. Only a short excerpt is shown. How long memories are kept, and how they are found, is set in the Settings tab.')}
        {onOpenSettings && <Button type="link" size="small" onClick={onOpenSettings}>{t('Open memory settings')}</Button>}
      </LariAlert>

      <LariFilterBar className="user-memories__filters"
        search={{ value: text, onChange: changeFilter(setText), placeholder: t('Search excerpts'), ariaLabel: t('Search memory excerpts') }}
        dateRange={{ value: range as never, onChange: (value) => changeFilter(setRange)(value as DateRange), ariaLabel: t('Saved between'), presets: true }}
      >
        <div className="lari-u-min-width-160px">
          <LariUserFilterSelect
            value={userId}
            users={users}
            onChange={(value) => { if (!value) changeFilter(setUserId)(''); else setUserId(value); }}
            onCommit={(value) => changeFilter(setUserId)(value)}
          />
        </div>
        <Select
          value={agentId}
          onChange={(value) => changeFilter(setAgentId)(value || undefined)}
          options={agents.map((agent) => ({ value: agent.id, label: agentDisplayName(agent.name) }))}
          placeholder={t('Any agent')}
          aria-label={t('Filter by agent')}
          allowClear
          showSearch
          optionFilterProp="label"
          className="lari-u-min-width-160px"
        />
        <Badge count={moreActive} size="small" offset={[-4, 4]}>
          <Button
            icon={<FilterOutlined aria-hidden />}
            aria-expanded={showMore}
            aria-controls="user-memories-more-filters"
            onClick={() => setMoreOpen(!showMore)}
          >
            {t('More filters')}
          </Button>
        </Badge>
        <Typography.Text type="secondary">{updatedAt}</Typography.Text>
      </LariFilterBar>
      {showMore && (
        <div id="user-memories-more-filters" className="user-memories__more-filters">
          <LariFormField label={t('Session')}>
            <Input
              value={sessionId}
              onChange={(event) => changeFilter(setSessionId)(event.target.value)}
              placeholder={t('Session id')}
              aria-label={t('Filter by session')}
              allowClear
            />
          </LariFormField>
          <LariFormField label={t('Category')}>
            <Input
              value={category}
              onChange={(event) => changeFilter(setCategory)(event.target.value)}
              placeholder={t('Any category')}
              aria-label={t('Filter by category')}
              allowClear
            />
          </LariFormField>
          <LariFormField label={t('How it is found')}>
            <Select
              value={tier}
              onChange={(value) => changeFilter(setTier)(value || undefined)}
              options={MEMORY_TIERS.map((option) => ({ value: option.value, label: t(option.label) }))}
              placeholder={t('Any way of finding')}
              aria-label={t('Filter by how it is found')}
              allowClear
            />
          </LariFormField>
        </div>
      )}

      {failure ? (
        <LariErrorState error={failure} subject={t('User memories')} retry={() => void load()} />
      ) : (
        <>
          <Flex justify="space-between" align="center" wrap gap="small">
            <Typography.Text type="secondary" aria-live="polite">
              {hasFilter
                ? tn(total, '{count} memory match the filters', '{count} memories match the filters', { count: total })
                : tn(total, '{count} memory', '{count} memories', { count: total })}
              {data?.truncated ? ` ${t('(searching the newest 1,000 entries)')}` : ''}
            </Typography.Text>
            {memoryRows.testSwitch}
            <Button
              danger
              icon={<DeleteOutlined aria-hidden />}
              title={selected.length === 0 ? t('Select memories in the list to delete them') : undefined}
              disabled={selected.length === 0 || isDeleting}
              loading={isDeleting}
              onClick={() => void remove(selected)}
            >
              {selected.length > 0 ? t('Delete {count} selected', { count: selected.length }) : t('Delete selected')}
            </Button>
          </Flex>
          <LariDataTable<UserMemory>
            density="compact"
            layout="rows"
            items={memoryRows.visible}
            getKey={(row) => row.id}
            loading={isLoading}
            itemNoun={t('memories')}
            aria-label={t('User memories')}
            pageSize={PAGE_SIZE}
            getRowLabel={(row) => t('memory from {user}', { user: userLabel(row.userId) })}
            emptyState={(
              <LariEmptyState
                title={memoryRows.testSwitch && memoryRows.visible.length === 0 ? t('Only tests here. Turn on "Show tests" to see them.')
                  : hasFilter ? t('No memories match these filters') : t('No memories yet')}
                description={hasFilter || memoryRows.testSwitch ? t('Clear a filter to see more.') : t('Agents save memories when memory is enabled in the memory policy and a user shares something worth remembering.')}
              />
            )}
            rowTitle={(row) => ({ text: excerptText(row.excerpt), onOpen: () => setViewing(row) })}
            rowActions={(row) => [
              { key: 'view', label: t('Show all'), icon: <EyeOutlined aria-hidden />, primary: true, onClick: () => setViewing(row) },
              { key: 'delete', label: t('Delete'), icon: <DeleteOutlined aria-hidden />, danger: true, onClick: () => void remove([row.id]) },
            ]}
            columns={[
              { header: t('Excerpt'), key: 'excerpt', role: 'title', render: (row) => excerptText(row.excerpt) },
              { header: t('Saved'), key: 'saved', kind: 'date', render: (row) => <LariDateTimeCell display value={row.createdAt} /> },
              { header: t('User'), key: 'user', role: 'meta', render: (row) => userLabel(row.userId) },
              {
                header: t('Agent'),
                key: 'agent',
                role: 'meta',
                render: (row) => (row.agentScope ? <>{agentName(row.agentId)} <Tag>{t('Private')}</Tag></> : agentName(row.agentId)),
              },
              { header: t('Category'), key: 'category', role: 'meta', render: (row) => (row.category ? <Tag>{memoryCategoryLabel(row.category)}</Tag> : '—') },
              { header: t('How it is found'), key: 'tier', role: 'meta', render: (row) => tierTags(row.tiers) },
              {
                header: t('Select'),
                key: 'select',
                kind: 'actions',
                render: (row) => (
                  <Checkbox
                    className="user-memories__select"
                    aria-label={t('Select memory from {user}', { user: userLabel(row.userId) })}
                    checked={selected.includes(row.id)}
                    onChange={(event) => setSelected((current) => (event.target.checked ? [...current, row.id] : current.filter((id) => id !== row.id)))}
                  />
                ),
              },
            ]}
          />
          {total > PAGE_SIZE && (
            <Pagination
              current={page}
              pageSize={PAGE_SIZE}
              total={total}
              showSizeChanger={false}
              onChange={(next) => { setPage(next); setSelected([]); }}
            />
          )}
        </>
      )}

      {viewing && (
        <LariDrawer
          title={t('Memory')}
          onClose={() => setViewing(null)}
          footer={(
            <Flex justify="flex-end">
              <Button danger icon={<DeleteOutlined aria-hidden />} loading={isDeleting} onClick={() => void remove([viewing.id])}>{t('Delete memory')}</Button>
            </Flex>
          )}
        >
          <Flex vertical gap="middle">
            <Typography.Paragraph className="lari-u-white-space-pre-wrap lari-u-overflow-wrap-anywhere">{viewing.excerpt}</Typography.Paragraph>
            <Typography.Text type="secondary">{t('Only the first 200 characters of a memory are kept in this list.')}</Typography.Text>
            <Descriptions column={1} size="small" bordered>
              <Descriptions.Item label={t('User')}>{userLabel(viewing.userId)}</Descriptions.Item>
              <Descriptions.Item label={t('Saved')}>{formatDate(viewing.createdAt)}</Descriptions.Item>
              <Descriptions.Item label={t('Agent')}>{agentName(viewing.agentId)}</Descriptions.Item>
              <Descriptions.Item label={t('Recalled by')}>{viewing.agentScope ? t('Only {agent}', { agent: agentName(viewing.agentScope) }) : t('Every agent')}</Descriptions.Item>
              <Descriptions.Item label={t('Category')}>{viewing.category ? memoryCategoryLabel(viewing.category) : '—'}</Descriptions.Item>
              <Descriptions.Item label={t('How it is found')}>{tierTags(viewing.tiers)}</Descriptions.Item>
              <Descriptions.Item label={t('Session')}>{viewing.sessionId || '—'}</Descriptions.Item>
              <Descriptions.Item label={t('Run')}>{viewing.runId || '—'}</Descriptions.Item>
              <Descriptions.Item label={t('Memory id')}><Typography.Text code copyable>{viewing.id}</Typography.Text></Descriptions.Item>
            </Descriptions>
          </Flex>
        </LariDrawer>
      )}
    </Flex>
  );
}
