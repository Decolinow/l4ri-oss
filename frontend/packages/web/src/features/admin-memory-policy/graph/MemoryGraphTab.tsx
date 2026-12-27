import React, { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { Button, Flex, Input, Segmented, Space, Table, Tag, Typography } from 'antd';
import { GraphStatusTag } from './GraphStatusTag';
import './memoryGraph.css';
import { ReloadOutlined } from '@ant-design/icons';
import { useApiRequest } from '../../../hooks/useApiRequest';
import { LariAlert } from '../../../design-system/components/LariAlert';
import { LariEmptyState } from '../../../design-system/components/LariEmptyState';
import { LariErrorState } from '../../../design-system/components/LariErrorState';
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
import { LariSectionTitle } from '../../../design-system/components/LariSectionTitle';
import { msg, t, tn } from '../../../i18n';

const TYPING_DEBOUNCE_MS = 300;

const JOB_STATE_LABELS: Record<string, string> = {
  Failed: msg('Failed'),
  Dead: msg('Dead'),
  SkippedBudget: msg('Skipped (budget)'),
};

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
    ? t('The extraction is off on the server (Memory:Graph:Enabled).')
    : t('The extraction is switched off in the memory policy of this organization (Administration, Memory, Settings, Memory graph extraction).');
}

/** Why the entities view is empty, in words the person can act on. */
export function emptyEntitiesReason(status: MemoryGraphStatus | null, totals: MemoryGraphResponse['totals'] | null): string {
  if (status && !status.entitiesAvailable) {
    return t('No graph storage module is active, so entities and relations cannot be stored. The memory map still works.');
  }
  if (status && !status.extractionEnabled) {
    return `${extractionOffReason(status)} ${t('Turn it on to extract entities from memories saved from then on; memories saved earlier are not extracted.')}`;
  }
  if (totals && totals.memoriesPending > 0) return t('Memories are waiting to be extracted. Check again in a moment.');
  return t('No entities were found yet. Entities appear as memories that mention people, places or organizations are saved.');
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
      onNotice(tn(result.queued, '{count} job queued again.', '{count} jobs queued again.', { count: result.queued }));
      await loadSide();
    } catch (error) {
      onError(error instanceof Error ? error.message : t('The jobs could not be retried.'));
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
      onError(error instanceof Error ? error.message : t('The extraction could not be tested.'));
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
        <LariAlert tone="note">{t('You are viewing the graph of another user. Each view is recorded in the audit trail.')}</LariAlert>
      ) : null}

      {data?.mode === 'entities' && status && !status.extractionEnabled ? (
        <LariAlert tone="warning">{extractionOffReason(status)} {t('No new entities are being extracted.')}</LariAlert>
      ) : null}

      {status?.extractionEnabled && status.extraction ? (
        <Typography.Text type="secondary" aria-label={t('Effective extraction settings')}>
          {status.verification && status.verification.mode !== 'Off'
            ? t('Extraction by {target}; verification {mode} by {verifier}. Change it in Settings, Memory graph extraction.', {
              target: describeTarget(status.extraction),
              mode: t(status.verification.mode),
              verifier: status.verification.inheritsExtraction ? t('the extraction provider and model') : describeTarget(status.verification.target),
            })
            : t('Extraction by {target}; no verification. Change it in Settings, Memory graph extraction.', { target: describeTarget(status.extraction) })}
        </Typography.Text>
      ) : null}

      {loading && !data ? <Typography.Text type="secondary">{t('Loading the graph…')}</Typography.Text> : null}
      {failure ? <LariErrorState error={failure} retry={() => void load()} subject={t('the memory graph')} /> : null}

      {data && !failure ? (
        <>
          <Flex justify="space-between" align="center" wrap gap="small">
            <Space size={4} wrap>
              <Tag>{tn(totals?.memories ?? 0, '{count} memories', '{count} memories', { count: totals?.memories ?? 0 })}</Tag>
              {data.mode === 'entities' ? <Tag>{tn(totals?.entities ?? 0, '{count} entities', '{count} entities', { count: totals?.entities ?? 0 })}</Tag> : null}
              {data.mode === 'entities' ? <Tag>{tn(totals?.relations ?? 0, '{count} relations', '{count} relations', { count: totals?.relations ?? 0 })}</Tag> : null}
              {data.mode === 'entities' && (totals?.memoriesPending ?? 0) > 0 ? <GraphStatusTag text={tn(totals?.memoriesPending ?? 0, '{count} waiting', '{count} waiting', { count: totals?.memoriesPending ?? 0 })} tone="info" /> : null}
              {data.mode === 'entities' && (totals?.memoriesFailed ?? 0) > 0 ? <GraphStatusTag text={tn(totals?.memoriesFailed ?? 0, '{count} failed', '{count} failed', { count: totals?.memoriesFailed ?? 0 })} tone="error" /> : null}
            </Space>
            <Space>
              <Segmented<'graph' | 'list'>
                aria-label={t('Graph view')}
                value={view}
                onChange={setView}
                options={[{ value: 'graph', label: t('Graph') }, { value: 'list', label: t('List') }]}
              />
              <Button icon={<ReloadOutlined aria-hidden />} onClick={() => void load()} aria-label={t('Reload the graph')}>{t('Reload')}</Button>
            </Space>
          </Flex>

          {data.truncated ? (
            <LariAlert tone="info">{t('The picture shows part of the graph. Narrow it with a filter to see the rest.')}</LariAlert>
          ) : null}

          {empty ? (
            <LariEmptyState
              title={data.mode === 'map' ? t('No memories yet') : t('No entities yet')}
              description={data.mode === 'map' ? (filters.userId ? t('This user has no saved memories that match the filters.') : t('You have no saved memories. Choose another person above.')) : emptyEntitiesReason(status, totals)}
            />
          ) : view === 'graph' ? (
            <MemoryGraphCanvas nodes={nodes} edges={edges} selectedId={selected?.id} onSelect={setSelected} />
          ) : (
            <MemoryGraphList nodes={nodes} edges={edges} onSelect={setSelected} />
          )}
        </>
      ) : null}

      {jobs.length > 0 ? (
        <section aria-label={t('Extraction jobs that need attention')}>
          <Flex justify="space-between" align="center">
            <LariSectionTitle>{t('Extraction jobs that need attention ({count})', { count: jobs.length })}</LariSectionTitle>
            <Button onClick={() => void retry()}>{t('Retry these jobs')}</Button>
          </Flex>
          <Table<MemoryGraphJob>
            size="small"
            rowKey="id"
            pagination={{ pageSize: 10, hideOnSinglePage: true }}
            dataSource={jobs}
            className="lari-memory-graph__table"
            columns={[
              { title: t('Memory'), dataIndex: 'memoryId' },
              { title: t('State'), dataIndex: 'state', render: (state: string) => <GraphStatusTag text={t(JOB_STATE_LABELS[state] ?? state)} tone={state === "Dead" ? "error" : "warning"} /> },
              { title: t('Attempts'), dataIndex: 'attempts' },
              { title: t('Error'), dataIndex: 'errorCode', render: (code?: string | null) => code ?? '—' },
            ]}
          />
        </section>
      ) : null}

      {status?.extractionEnabled ? (
        <section aria-label={t('Test extraction')}>
          <LariSectionTitle>{t('Test extraction')}</LariSectionTitle>
          <Typography.Paragraph type="secondary">
            {t('Runs the extraction on a text you paste (at most 4000 characters) and shows what it would keep. Nothing is saved. The call is billed like an extraction.')}
          </Typography.Paragraph>
          <Input.TextArea
            aria-label={t('Text to test')}
            rows={3}
            maxLength={4000}
            value={previewText}
            onChange={(event) => setPreviewText(event.target.value)}
          />
          <Button className="lari-memory-graph__preview-button" loading={previewing} disabled={!previewText.trim()} onClick={() => void runPreview()}>
            {t('Test extraction')}
          </Button>
          {preview ? (
            <div className="lari-memory-graph__preview-result">
              <Typography.Text type="secondary">
                {t('{entities} entities, {relations} relations', { entities: preview.entities.length, relations: preview.relations.length })}
                {preview.extraction ? ` · ${describeTarget(preview.extraction)}` : ''}
              </Typography.Text>
              <Flex gap={4} wrap className="lari-memory-graph__preview-tags">
                {preview.entities.map((entity) => <Tag key={entity.id}>{entity.name} · {t(entity.type)}</Tag>)}
                {preview.relations.map((relation) => (
                  <GraphStatusTag key={relation.id} text={relation.polarity === "negated" ? t('{relation} (denied)', { relation: relation.type.replaceAll("_", " ") }) : relation.type.replaceAll("_", " ")} tone={relation.polarity?.toLowerCase() === "negated" ? "error" : "neutral"} />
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
