import React, { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { Badge, Button, Descriptions, Flex, Input, Select, Space, Table, Tag, Tooltip, Typography } from 'antd';
import type { Dayjs } from 'dayjs';
import { DeleteOutlined, EyeOutlined, FilterOutlined, ReloadOutlined } from '@ant-design/icons';
import { useApiRequest } from '../../hooks/useApiRequest';
import { useFormatters } from '../../hooks/useFormatters';
import { useLariConfirm } from '../../design-system/hooks';
import { LariFilterBar } from '../../design-system/components/LariFilterBar';
import { LariDrawer } from '../../design-system/components/LariDrawer';
import { LariAlert } from '../../design-system/components/LariAlert';
import { LariFormField } from '../../design-system/components/LariForm';
import { LariRowActions } from '../../design-system/components/LariRowActions';
import { LariEmptyState } from '../../design-system/components/LariEmptyState';
import { LariErrorState } from '../../design-system/components/LariErrorState';
import { LariUserFilterSelect } from '../../design-system/components/LariUserFilterSelect';
import { LARI_TABLE_SCROLL_PROPS } from '../../design-system/components/LariDataTable';
import { LariDateTimeCell } from '../../design-system/components/LariDateTimeCell';
import { useTenantUserOptions } from '../admin/useTenantUserOptions';
import { userLabelText } from '../../utils/userLabels';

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
  { value: 'FullText', label: 'Full text' },
  { value: 'Vector', label: 'Vector' },
  { value: 'Graph', label: 'Graph' },
];

/** The tier tags of a memory; a dash for a memory saved before the tiers were recorded. */
function tierTags(tiers?: string[] | null): React.ReactNode {
  if (!tiers || tiers.length === 0) return '—';
  return (
    <Space size={4} wrap>
      {tiers.map((tier) => <Tag key={tier}>{MEMORY_TIERS.find((option) => option.value === tier)?.label ?? tier}</Tag>)}
    </Space>
  );
}

type DateRange =[Dayjs | null, Dayjs | null] | null;

/**
 * What the agents remember about each user (administrators only). It lists the live memories of the tenant with the filters the
 * API offers, shows a memory's excerpt and origin, and deletes one or several from every memory backend. The list holds a short
 * excerpt of each memory, not its full content, and nothing here is written to a log.
 */
export default function UserMemoriesPanel({
  onNotice,
  onError,
}: {
  onNotice: (message: string) => void;
  onError: (message: string | null) => void;
}) {
  const requestJson = useApiRequest();
  const { formatDate } = useFormatters();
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

  // A filter change starts again from the first page and clears the selection.
  const changeFilter = <T,>(set: (value: T) => void) => (value: T) => { set(value); setPage(1); setSelected([]); };

  const agentName = (id?: string | null) => (id ? agents.find((agent) => agent.id === id)?.name ?? id : '—');
  const userLabel = (id: string) => userLabelText(id, users);

  const remove = async (ids: string[]) => {
    if (ids.length === 0) return;
    const message = ids.length === 1
      ? 'Delete this memory? It is removed from every memory backend and the agent will no longer recall it. This cannot be undone.'
      : `Delete ${ids.length} memories? They are removed from every memory backend and the agents will no longer recall them. This cannot be undone.`;
    if (!(await confirm(message, { title: ids.length === 1 ? 'Delete memory?' : 'Delete memories?', confirmLabel: ids.length === 1 ? 'Delete memory' : `Delete ${ids.length} memories` }))) return;
    setIsDeleting(true);
    onError(null);
    try {
      const result = await requestJson('/api/lari/memories/delete', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ ids }),
      }) as { deleted: number; skipped: number };
      onNotice(result.skipped > 0
        ? `Deleted ${result.deleted} ${result.deleted === 1 ? 'memory' : 'memories'}; ${result.skipped} could not be deleted (already gone).`
        : `Deleted ${result.deleted} ${result.deleted === 1 ? 'memory' : 'memories'}.`);
      setSelected([]);
      setViewing(null);
      await load();
    } catch (error) {
      onError(error instanceof Error ? error.message : 'Could not delete the memories.');
    } finally {
      setIsDeleting(false);
    }
  };

  const total = data?.total ?? 0;
  // Session, category and tier are the rarer filters: they sit under "More filters", which opens by itself while one is set.
  const moreActive = [sessionId.trim(), category.trim(), tier].filter(Boolean).length;
  const showMore = moreOpen || moreActive > 0;
  const hasFilter = Boolean(userId || agentId || sessionId.trim() || category.trim() || tier || text.trim() || range?.[0] || range?.[1]);

  return (
    <Flex vertical gap="middle">
      <LariAlert tone="note" heading="What are user memories?">
        Facts and preferences an agent chose to remember about a user so it can use them in later conversations (for example, a
        preferred language). Each user can see and erase their own; here an administrator can review and delete them for the whole
        tenant. Only a short excerpt is shown. How long memories are kept, and in which tier they are stored, is set under Governance.
      </LariAlert>

      <LariFilterBar className="user-memories__filters"
        search={{ value: text, onChange: changeFilter(setText), placeholder: 'Search excerpts', ariaLabel: 'Search memory excerpts' }}
        dateRange={{ value: range as never, onChange: (value) => changeFilter(setRange)(value as DateRange), ariaLabel: 'Saved between', presets: true }}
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
          options={agents.map((agent) => ({ value: agent.id, label: agent.name }))}
          placeholder="Any agent"
          aria-label="Filter by agent"
          allowClear
          showSearch
          optionFilterProp="label"
          className="lari-u-min-width-160px"
        />
        <Badge count={moreActive} size="small" offset={[-4, 4]}>
          <Button
            icon={<FilterOutlined />}
            aria-expanded={showMore}
            aria-controls="user-memories-more-filters"
            onClick={() => setMoreOpen(!showMore)}
          >
            More filters
          </Button>
        </Badge>
        <Button icon={<ReloadOutlined />} onClick={() => void load()} loading={isLoading}>Refresh</Button>
      </LariFilterBar>
      {showMore && (
        <div id="user-memories-more-filters" className="user-memories__more-filters">
          <LariFormField label="Session">
            <Input
              value={sessionId}
              onChange={(event) => changeFilter(setSessionId)(event.target.value)}
              placeholder="Session id"
              aria-label="Filter by session"
              allowClear
            />
          </LariFormField>
          <LariFormField label="Category">
            <Input
              value={category}
              onChange={(event) => changeFilter(setCategory)(event.target.value)}
              placeholder="Any category"
              aria-label="Filter by category"
              allowClear
            />
          </LariFormField>
          <LariFormField label="Tier">
            <Select
              value={tier}
              onChange={(value) => changeFilter(setTier)(value || undefined)}
              options={MEMORY_TIERS}
              placeholder="Any tier"
              aria-label="Filter by tier"
              allowClear
            />
          </LariFormField>
        </div>
      )}

      {failure ? (
        <LariErrorState error={failure} subject="User memories" retry={() => void load()} />
      ) : (
        <>
          <Flex justify="space-between" align="center" wrap gap="small">
            <Typography.Text type="secondary" aria-live="polite">
              {total} {total === 1 ? 'memory' : 'memories'}{hasFilter ? ' match the filters' : ''}
              {data?.truncated ? ' (searching the newest 1,000 entries)' : ''}
            </Typography.Text>
            <Button
              danger
              icon={<DeleteOutlined />}
              disabled={selected.length === 0 || isDeleting}
              loading={isDeleting}
              onClick={() => void remove(selected)}
            >
              {selected.length > 0 ? `Delete ${selected.length} selected` : 'Delete selected'}
            </Button>
          </Flex>
          <Table<UserMemory>
            {...LARI_TABLE_SCROLL_PROPS}
            size="middle"
            rowKey="id"
            loading={isLoading}
            dataSource={data?.items ?? []}
            rowSelection={{ selectedRowKeys: selected, onChange: (keys) => setSelected(keys as string[]), getCheckboxProps: (row) => ({ 'aria-label': `Select memory from ${userLabel(row.userId)}` } as never) }}
            locale={{
              emptyText: (
                <LariEmptyState
                  title={hasFilter ? 'No memories match these filters' : 'No memories yet'}
                  description={hasFilter ? 'Clear a filter to see more.' : 'Agents save memories when memory is enabled in the memory policy and a user shares something worth remembering.'}
                />
              ),
            }}
            pagination={{
              current: page,
              pageSize: PAGE_SIZE,
              total,
              showSizeChanger: false,
              hideOnSinglePage: true,
              onChange: (next) => { setPage(next); setSelected([]); },
            }}
            columns={[
              { title: 'Saved', dataIndex: 'createdAt', width: 120, render: (value: string) => <LariDateTimeCell value={value} /> },
              { title: 'User', dataIndex: 'userId', width: 180, render: (value: string) => userLabel(value) },
              { title: 'Agent', dataIndex: 'agentId', width: 160, render: (value?: string | null) => agentName(value) },
              { title: 'Category', dataIndex: 'category', width: 130, render: (value?: string | null) => (value ? <Tag>{value}</Tag> : '—') },
              { title: 'Tier', dataIndex: 'tiers', width: 150, render: (value?: string[] | null) => tierTags(value) },
              { title: 'Excerpt', dataIndex: 'excerpt', render: (value?: string | null) => value ? <Tooltip title={value}><span className="lari-cell-clamp lari-cell-clamp--wide">{value}</span></Tooltip> : '—' },
              {
                title: 'Actions',
                key: 'actions',
                fixed: 'right',
                width: 92,
                render: (_value, row) => (
                  <LariRowActions
                    rowLabel={`memory from ${userLabel(row.userId)}`}
                    actions={[
                      { key: 'view', label: 'View', icon: <EyeOutlined />, primary: true, onClick: () => setViewing(row) },
                      { key: 'delete', label: 'Delete', icon: <DeleteOutlined />, danger: true, onClick: () => void remove([row.id]) },
                    ]}
                  />
                ),
              },
            ]}
          />
        </>
      )}

      {viewing && (
        <LariDrawer
          title="Memory"
          onClose={() => setViewing(null)}
          footer={(
            <Flex justify="flex-end">
              <Button danger icon={<DeleteOutlined />} loading={isDeleting} onClick={() => void remove([viewing.id])}>Delete memory</Button>
            </Flex>
          )}
        >
          <Flex vertical gap="middle">
            <Typography.Paragraph className="lari-u-white-space-pre-wrap lari-u-overflow-wrap-anywhere">{viewing.excerpt}</Typography.Paragraph>
            <Typography.Text type="secondary">Only the first 200 characters of a memory are kept in this list.</Typography.Text>
            <Descriptions column={1} size="small" bordered>
              <Descriptions.Item label="User">{userLabel(viewing.userId)}</Descriptions.Item>
              <Descriptions.Item label="Saved">{formatDate(viewing.createdAt)}</Descriptions.Item>
              <Descriptions.Item label="Agent">{agentName(viewing.agentId)}</Descriptions.Item>
              <Descriptions.Item label="Category">{viewing.category || '—'}</Descriptions.Item>
              <Descriptions.Item label="Tier">{tierTags(viewing.tiers)}</Descriptions.Item>
              <Descriptions.Item label="Session">{viewing.sessionId || '—'}</Descriptions.Item>
              <Descriptions.Item label="Run">{viewing.runId || '—'}</Descriptions.Item>
              <Descriptions.Item label="Memory id"><Typography.Text code copyable>{viewing.id}</Typography.Text></Descriptions.Item>
            </Descriptions>
          </Flex>
        </LariDrawer>
      )}
    </Flex>
  );
}
