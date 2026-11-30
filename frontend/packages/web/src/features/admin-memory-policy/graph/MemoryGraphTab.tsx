import React, { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { Button, Flex, Input, Segmented, Space, Table, Tag, Typography } from 'antd';
import { GraphStatusTag } from './GraphStatusTag';
import './memoryGraph.css';
import { ReloadOutlined } from '@ant-design/icons';
import { useApiRequest } from '../../../hooks/useApiRequest';
import { LariAlert } from '../../../design-system/components/LariAlert';
import { LariEmptyState } from '../../../design-system/components/LariEmptyState';
import { LariErrorState } from '../../../design-system/components/LariErrorState';
import { LARI_TABLE_SCROLL_PROPS } from '../../../design-system/components/LariDataTable';
import { useTenantUserOptions } from '../../admin/useTenantUserOptions';
import MemoryGraphCanvas from './MemoryGraphCanvas';
import MemoryGraphDrawer from './MemoryGraphDrawer';
import MemoryGraphFiltersBar from './MemoryGraphFilters';
import MemoryGraphList from './MemoryGraphList';
import { graphUrl, jobsUrl, PREVIEW_URL, RETRY_URL, STATUS_URL } from './memoryGraphApi';
import { describeTarget } from '../memoryGraphPolicy';
import {
  DEFAULT_MEMORY_GRAPH_FILTERS,
  type MemoryGraphFilters,
  type MemoryGraphJob,
  type MemoryGraphNode,
  type MemoryGraphResponse,
  type MemoryGraphStatus,
} from './memoryGraphTypes';

const TYPING_DEBOUNCE_MS = 300;

function useDebounced<T>(value: T, delay: number): T {
  const [debounced, setDebounced] = useState(value);
  useEffect(() => {
    const timer = window.setTimeout(() => setDebounced(value), delay);
    return () => window.clearTimeout(timer);
  }, [value, delay]);
  return debounced;
}

interface PreviewResult {
  extractorVersion: string;
  extraction?: { provider?: string | null; model?: string | null; source: 'policy' | 'host' | 'tenant-default' } | null;
  entities: { id: string; name: string; type: string; confidence: number }[];
  relations: { id: string; type: string; sourceId: string; targetId: string; polarity: string; verified: boolean }[];
}

/** Why the extraction is off for the tenant: the host switch, or the memory policy of the tenant. */
export function extractionOffReason(status: MemoryGraphStatus): string {
  return status.hostEnabled !== true
    ? 'The extraction is off on the host (Memory:Graph:Enabled).'
    : 'The extraction is switched off in the memory policy of this tenant (Administration, Memory, Governance, Memory graph extraction).';
}

/** Why the entities view is empty, in words the person can act on. */
export function emptyEntitiesReason(status: MemoryGraphStatus | null, totals: MemoryGraphResponse['totals'] | null): string {
  if (status && !status.entitiesAvailable) {
    return 'No graph storage module is active, so entities and relations cannot be stored. The memory map still works.';
  }
  if (status && !status.extractionEnabled) {
    return `${extractionOffReason(status)} Turn it on to extract entities from memories saved from then on; memories saved earlier are not extracted.`;
  }
  if (totals && totals.memoriesPending > 0) return 'Memories are waiting to be extracted. Check again in a moment.';
  return 'No entities were found yet. Entities appear as memories that mention people, places or organizations are saved.';
}

/**
 * The Graph tab of Administration, Memory. Two modes: the memory map (from the audit store, no extraction needed) and the
 * entities and relations graph. Every user sees their own graph; choosing another user needs lari.memories.read_all and is audited
 * by the server. Failed extraction jobs are listed and can be retried; a pasted text can be test-extracted without writing anything.
 */
export default function MemoryGraphTab({
  canReadOtherUsers,
  onNotice,
  onError,
}: {
  canReadOtherUsers: boolean;
  onNotice: (message: string) => void;
  onError: (message: string | null) => void;
}) {
  const requestJson = useApiRequest();
  const users = useTenantUserOptions(canReadOtherUsers);
  const [filters, setFilters] = useState<MemoryGraphFilters>(DEFAULT_MEMORY_GRAPH_FILTERS);
  const [view, setView] = useState<'graph' | 'list'>('graph');
  const [data, setData] = useState<MemoryGraphResponse | null>(null);
  const [status, setStatus] = useState<MemoryGraphStatus | null>(null);
  const [loading, setLoading] = useState(true);
  const [failure, setFailure] = useState<unknown>(null);
  const [selected, setSelected] = useState<MemoryGraphNode | null>(null);
  const [jobs, setJobs] = useState<MemoryGraphJob[]>([]);
  const [previewText, setPreviewText] = useState('');
  const [preview, setPreview] = useState<PreviewResult | null>(null);
  const [previewing, setPreviewing] = useState(false);

  const debounced = useDebounced(filters, TYPING_DEBOUNCE_MS);
  const ticket = useRef(0);

  const load = useCallback(async () => {
    const mine = ++ticket.current;
    setLoading(true);
    try {
      const result = await requestJson(graphUrl(debounced)) as MemoryGraphResponse;
      if (mine !== ticket.current) return;
      setData(result);
      setFailure(null);
    } catch (error) {
      if (mine === ticket.current) setFailure(error);
    } finally {
      if (mine === ticket.current) setLoading(false);
    }
  }, [debounced, requestJson]);

  useEffect(() => { void load(); }, [load]);

  const loadSide = useCallback(async () => {
    try {
      setStatus(await requestJson(STATUS_URL) as MemoryGraphStatus);
      const list = await requestJson(jobsUrl(debounced.userId, 'Failed,Dead,SkippedBudget')) as { items?: MemoryGraphJob[] };
      setJobs(list.items ?? []);
    } catch {
      // The status and the job list are a convenience; the graph itself reports its own errors.
    }
  }, [debounced.userId, requestJson]);

  useEffect(() => { void loadSide(); }, [loadSide]);

  const retry = async () => {
    onError(null);
    try {
      const result = await requestJson(RETRY_URL, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ jobIds: jobs.map((job) => job.id), userId: filters.userId.trim() || null }),
      }) as { queued: number };
      onNotice(`${result.queued} ${result.queued === 1 ? 'job' : 'jobs'} queued again.`);
      await loadSide();
    } catch (error) {
      onError(error instanceof Error ? error.message : 'The jobs could not be retried.');
    }
  };

  const runPreview = async () => {
    onError(null);
    setPreviewing(true);
    try {
      setPreview(await requestJson(PREVIEW_URL, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ content: previewText }),
      }) as PreviewResult);
    } catch (error) {
      setPreview(null);
      onError(error instanceof Error ? error.message : 'The extraction could not be tested.');
    } finally {
      setPreviewing(false);
    }
  };

  const nodes = data?.nodes ?? [];
  const edges = data?.edges ?? [];
  const onlyUser = nodes.length <= 1;
  const empty = data !== null && onlyUser;
  const otherUser = filters.userId.trim().length > 0;
  const totals = useMemo(() => data?.totals ?? null, [data]);

  return (
    <Flex vertical gap="middle">
      <MemoryGraphFiltersBar filters={filters} onChange={setFilters} canPickUser={canReadOtherUsers} users={users} />

      {otherUser ? (
        <LariAlert tone="note">You are viewing the graph of another user. Each view is recorded in the audit trail.</LariAlert>
      ) : null}

      {data?.mode === 'entities' && status && !status.extractionEnabled ? (
        <LariAlert tone="warning">{extractionOffReason(status)} No new entities are being extracted.</LariAlert>
      ) : null}

      {status?.extractionEnabled && status.extraction ? (
        <Typography.Text type="secondary" aria-label="Effective extraction settings">
          Extraction by {describeTarget(status.extraction)}
          {status.verification && status.verification.mode !== 'Off'
            ? `; verification ${status.verification.mode} by ${status.verification.inheritsExtraction ? 'the extraction provider and model' : describeTarget(status.verification.target)}`
            : '; no verification'}
          . Change it in Governance, Memory graph extraction.
        </Typography.Text>
      ) : null}

      {loading && !data ? <Typography.Text type="secondary">Loading the graph…</Typography.Text> : null}
      {failure ? <LariErrorState error={failure} retry={() => void load()} subject="the memory graph" /> : null}

      {data && !failure ? (
        <>
          <Flex justify="space-between" align="center" wrap gap="small">
            <Space size={4} wrap>
              <Tag>{totals?.memories ?? 0} memories</Tag>
              {data.mode === 'entities' ? <Tag>{totals?.entities ?? 0} entities</Tag> : null}
              {data.mode === 'entities' ? <Tag>{totals?.relations ?? 0} relations</Tag> : null}
              {data.mode === 'entities' && (totals?.memoriesPending ?? 0) > 0 ? <GraphStatusTag text={`${totals?.memoriesPending} waiting`} tone="info" /> : null}
              {data.mode === 'entities' && (totals?.memoriesFailed ?? 0) > 0 ? <GraphStatusTag text={`${totals?.memoriesFailed} failed`} tone="error" /> : null}
            </Space>
            <Space>
              <Segmented<'graph' | 'list'>
                aria-label="Graph view"
                value={view}
                onChange={setView}
                options={[{ value: 'graph', label: 'Graph' }, { value: 'list', label: 'List' }]}
              />
              <Button icon={<ReloadOutlined />} onClick={() => void load()} aria-label="Reload the graph">Reload</Button>
            </Space>
          </Flex>

          {data.truncated ? (
            <LariAlert tone="info">The picture shows part of the graph. Narrow it with a filter to see the rest.</LariAlert>
          ) : null}

          {empty ? (
            <LariEmptyState
              title={data.mode === 'map' ? 'No memories yet' : 'No entities yet'}
              description={data.mode === 'map' ? 'This user has no saved memories that match the filters.' : emptyEntitiesReason(status, totals)}
            />
          ) : view === 'graph' ? (
            <MemoryGraphCanvas nodes={nodes} edges={edges} selectedId={selected?.id} onSelect={setSelected} />
          ) : (
            <MemoryGraphList nodes={nodes} edges={edges} onSelect={setSelected} />
          )}
        </>
      ) : null}

      {jobs.length > 0 ? (
        <section aria-label="Extraction jobs that need attention">
          <Flex justify="space-between" align="center">
            <Typography.Title level={5}>Extraction jobs that need attention ({jobs.length})</Typography.Title>
            <Button onClick={() => void retry()}>Retry these jobs</Button>
          </Flex>
          <Table<MemoryGraphJob>
            size="small"
            rowKey="id"
            pagination={{ pageSize: 10, hideOnSinglePage: true }}
            dataSource={jobs}
            {...LARI_TABLE_SCROLL_PROPS}
            columns={[
              { title: 'Memory', dataIndex: 'memoryId' },
              { title: 'State', dataIndex: 'state', render: (state: string) => <GraphStatusTag text={state} tone={state === "Dead" ? "error" : "warning"} /> },
              { title: 'Attempts', dataIndex: 'attempts' },
              { title: 'Error', dataIndex: 'errorCode', render: (code?: string | null) => code ?? '—' },
            ]}
          />
        </section>
      ) : null}

      {status?.extractionEnabled ? (
        <section aria-label="Test extraction">
          <Typography.Title level={5}>Test extraction</Typography.Title>
          <Typography.Paragraph type="secondary">
            Runs the extraction on a text you paste (at most 4000 characters) and shows what it would keep. Nothing is saved. The call is billed like an extraction.
          </Typography.Paragraph>
          <Input.TextArea
            aria-label="Text to test"
            rows={3}
            maxLength={4000}
            value={previewText}
            onChange={(event) => setPreviewText(event.target.value)}
          />
          <Button className="lari-memory-graph__preview-button" loading={previewing} disabled={!previewText.trim()} onClick={() => void runPreview()}>
            Test extraction
          </Button>
          {preview ? (
            <div className="lari-memory-graph__preview-result">
              <Typography.Text type="secondary">
                {preview.entities.length} entities, {preview.relations.length} relations
                {preview.extraction ? ` · ${describeTarget(preview.extraction)}` : ''}
              </Typography.Text>
              <Flex gap={4} wrap className="lari-memory-graph__preview-tags">
                {preview.entities.map((entity) => <Tag key={entity.id}>{entity.name} · {entity.type}</Tag>)}
                {preview.relations.map((relation) => (
                  <GraphStatusTag key={relation.id} text={`${relation.type.replaceAll("_", " ")}${relation.polarity === "negated" ? " (denied)" : ""}`} tone={relation.polarity?.toLowerCase() === "negated" ? "error" : "neutral"} />
                ))}
              </Flex>
            </div>
          ) : null}
        </section>
      ) : null}

      {selected ? (
        <MemoryGraphDrawer node={selected} userId={filters.userId} isOtherUser={otherUser} onClose={() => setSelected(null)} />
      ) : null}
    </Flex>
  );
}
