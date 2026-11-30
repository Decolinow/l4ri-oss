import React, { useCallback, useEffect, useRef, useState } from 'react';
import { Button, Progress, Space, Table, Tag } from 'antd';
import { useApiRequest } from '../../hooks/useApiRequest';
import { useFormatters } from '../../hooks/useFormatters';
import { useLariConfirm } from '../../design-system/hooks';
import {
  LARI_TABLE_SCROLL_PROPS,
  LariAdminCard,
  LariAlert,
  LariLoading,
  LariStatusTag,
  lariIcons,
} from '../../design-system/components';
import { ApiRequestError } from '../../services/http/apiError';
import {
  EMBEDDING_STATUS_URL,
  JOBS_REQUEUE_URL,
  REINDEX_CANCEL_URL,
  REINDEX_URL,
  attentionJobsUrl,
  describeProfile,
  formatAge,
  isRunActive,
  type MemoryEmbeddingStatus,
  type ReindexRun,
  type VectorJob,
} from './memoryEmbeddingApi';

/** How often the status is read while a run is active. Nothing is polled when no run is active. */
export const REINDEX_POLL_MS = 5000;

const RUN_TONES: Record<string, 'success' | 'info' | 'warning' | 'error' | 'neutral'> = {
  Pending: 'info',
  Running: 'info',
  Completed: 'success',
  Cancelled: 'neutral',
  Failed: 'error',
};

const ERROR_TEXTS: Record<string, string> = {
  jobs_dead: 'Some memories could not be embedded after several attempts. Fix the cause (for example the provider settings or the budget), then requeue the failed jobs below.',
  vector_store_unavailable: 'The vector store was not reachable.',
};

const PolicyIcon = lariIcons.policy;

/**
 * Status and control of the re-embedding of the memories of the tenant (and of the backfill of memories that never reached the vector
 * tier): progress, start, cancel, the vector job queue and the failed jobs with their error codes. It reads the status once, then
 * every few seconds only while a run is active. Hidden when the server has no memory embedding API.
 */
export default function MemoryReindexPanel({
  onNotice,
  onError,
  refreshKey = 0,
  onChanged,
  onStatusChange,
  pollMs = REINDEX_POLL_MS,
}: {
  onNotice: (message: string) => void;
  onError: (message: string | null) => void;
  /** Changes when the parent saved the policy: the status is read again. */
  refreshKey?: number;
  /** Called after a run started or was cancelled, so the policy screen shows the new state. */
  onChanged?: () => void;
  /** Reports each status read, so the policy screen knows whether a run is active. */
  onStatusChange?: (status: MemoryEmbeddingStatus | null) => void;
  pollMs?: number;
}) {
  const requestJson = useApiRequest();
  const { confirm } = useLariConfirm();
  const { formatDate, formatNumber } = useFormatters();
  const [status, setStatus] = useState<MemoryEmbeddingStatus | null>(null);
  const [jobs, setJobs] = useState<VectorJob[]>([]);
  const [isLoading, setIsLoading] = useState(true);
  const [failure, setFailure] = useState<string | null>(null);
  const [unavailable, setUnavailable] = useState(false);
  const [busy, setBusy] = useState(false);
  const mounted = useRef(true);

  useEffect(() => { mounted.current = true; return () => { mounted.current = false; }; }, []);

  const load = useCallback(async () => {
    try {
      const next = await requestJson(EMBEDDING_STATUS_URL) as MemoryEmbeddingStatus;
      if (!mounted.current) return;
      setStatus(next);
      setFailure(null);
      if ((next.queue?.failed ?? 0) + (next.queue?.dead ?? 0) > 0) {
        try {
          const list = await requestJson(attentionJobsUrl()) as { items?: VectorJob[] };
          if (mounted.current) setJobs(list.items ?? []);
        } catch { if (mounted.current) setJobs([]); }
      } else {
        setJobs([]);
      }
    } catch (error) {
      if (!mounted.current) return;
      if (error instanceof ApiRequestError && (error.status === 404 || error.status === 403)) setUnavailable(true);
      else setFailure(error instanceof Error ? error.message : 'The re-embedding status could not be loaded.');
    }
  }, [requestJson]);

  useEffect(() => {
    setIsLoading(true);
    void load().finally(() => { if (mounted.current) setIsLoading(false); });
  }, [load, refreshKey]);

  useEffect(() => { onStatusChange?.(status); }, [onStatusChange, status]);

  const active = isRunActive(status?.run);
  useEffect(() => {
    if (!active) return undefined;
    const timer = window.setTimeout(() => { void load(); }, pollMs);
    return () => window.clearTimeout(timer);
    // Each answer re-arms the timer (status changes identity), so the polling stops by itself when the run ends.
  }, [active, load, pollMs, status]);

  const post = async (url: string, body: unknown, success: (result: unknown) => string, changesPolicyView = true) => {
    setBusy(true);
    onError(null);
    try {
      const result = await requestJson(url, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(body),
      });
      onNotice(success(result));
      await load();
      if (changesPolicyView) onChanged?.();
    } catch (error) {
      onError(error instanceof Error ? error.message : 'The request failed.');
    } finally {
      if (mounted.current) setBusy(false);
    }
  };

  const start = (mode: 'reindex' | 'backfill') => post(
    REINDEX_URL,
    { mode },
    () => (mode === 'reindex' ? 'Re-embedding started.' : 'Backfill started.'),
  );

  const cancel = async () => {
    const message = 'Cancel this run? Work already done on the new embedding is dropped. The tenant keeps the embedding it has now, and no memory is lost.';
    if (!(await confirm(message, { title: 'Cancel the run', confirmLabel: 'Cancel the run', cancelLabel: 'Keep running' }))) return;
    await post(REINDEX_CANCEL_URL, {}, () => 'The run was cancelled.');
  };

  const requeue = (ids?: string[]) => post(
    JOBS_REQUEUE_URL,
    ids ? { jobIds: ids } : {},
    (result) => {
      const queued = (result as { queued?: number }).queued ?? 0;
      return `${queued} ${queued === 1 ? 'job' : 'jobs'} queued again.`;
    },
    false,
  );

  if (unavailable) return null;
  if (isLoading && !status) return <LariLoading className="admin-loading-inline" label="Loading the re-embedding status..." />;
  if (failure || !status) {
    return (
      <LariAlert tone="error" action={{ label: 'Retry', onClick: () => { setIsLoading(true); void load().finally(() => setIsLoading(false)); } }}>
        {failure ?? 'The re-embedding status could not be loaded.'}
      </LariAlert>
    );
  }

  const run: ReindexRun | null = status.run;
  const progress = status.progress;
  const queue = status.queue;
  const runActive = isRunActive(run);
  // A run that stopped on dead jobs can be cancelled too: the service then drops what it built (jobs and collections).
  const cancellable = runActive || run?.state === 'Failed';
  const percent = Math.max(0, Math.min(100, Math.round(progress?.percent ?? 0)));
  const attention = (queue.failed ?? 0) + (queue.dead ?? 0);

  return (
    <LariAdminCard
      title={<Space><PolicyIcon /> Re-embedding and backfill</Space>}
      description="Embeds the memories again with the embedding of the policy (re-embedding), or embeds the memories that never reached the vector tier (backfill). It runs in the background, one run at a time, and can be cancelled."
    >
      {run ? (
        <section aria-label="Current run" className="memory-policy__stack">
          <Space wrap>
            <strong>{run.mode === 'backfill' ? 'Backfill' : 'Re-embedding'}</strong>
            <LariStatusTag status={run.state} tone={RUN_TONES[run.state] ?? 'neutral'} />
            {run.cancelRequested && runActive ? <Tag>Cancelling</Tag> : null}
            <span className="admin-card__meta">to {describeProfile(run.target)}</span>
          </Space>
          <Progress
            percent={percent}
            status={run.state === 'Failed' ? 'exception' : run.state === 'Completed' ? 'success' : 'active'}
            aria-label={`Re-embedding progress, ${percent}% done`}
          />
          {progress ? (
            <p className="admin-card__meta" aria-label="Run counts">
              Queued {formatNumber(progress.enqueued)} · done {formatNumber(progress.done)} · waiting {formatNumber(progress.pending)} · running {formatNumber(progress.running)} · failed {formatNumber(progress.failed)} · dead {formatNumber(progress.dead)}
            </p>
          ) : null}
          {runActive && !run.enumerationDone ? <p className="admin-card__meta">Still reading the memories to queue.</p> : null}
          {run.errorCode ? (
            <LariAlert tone="error" heading={`Run stopped: ${run.errorCode}`}>
              {ERROR_TEXTS[run.errorCode] ?? 'The run stopped on an error. Cancel it and start it again once the cause is fixed.'}
            </LariAlert>
          ) : null}
          <p className="admin-card__meta">
            Started {run.createdAt ? formatDate(run.createdAt) : '—'}
            {run.completedAt ? ` · ended ${formatDate(run.completedAt)}` : ''}
          </p>
        </section>
      ) : (
        <p className="admin-card__meta">No re-embedding or backfill has run for this tenant.</p>
      )}

      <Space wrap>
        {!runActive && status.pending ? (
          <Button type="primary" disabled={busy} onClick={() => void start('reindex')}>Start re-embedding</Button>
        ) : null}
        {!runActive ? (
          <Button disabled={busy} onClick={() => void start('backfill')}>Start backfill</Button>
        ) : null}
        {cancellable ? <Button danger disabled={busy || Boolean(run?.cancelRequested)} onClick={() => void cancel()}>Cancel the run</Button> : null}
      </Space>
      {!runActive && !status.pending ? (
        <p className="admin-card__meta">There is nothing to re-embed: the policy uses the embedding the memories already have. A backfill embeds the memories whose vector is missing.</p>
      ) : null}

      <section aria-label="Vector queue" className="memory-policy__stack">
        <strong>Vector queue</strong>
        <p className="admin-card__meta">
          Waiting {formatNumber(queue.pending)} · running {formatNumber(queue.running)} · failed {formatNumber(queue.failed)} · dead {formatNumber(queue.dead)}
          {queue.oldestPendingAgeSeconds !== null && queue.oldestPendingAgeSeconds !== undefined
            ? ` · oldest waiting job ${formatAge(queue.oldestPendingAgeSeconds)} (whole host)`
            : ''}
        </p>
        <p className="admin-card__meta">Dead jobs, the ones that ran out of attempts, are kept for {queue.deadRetentionDays ?? 7} days, then removed. Requeue them before that when the cause is fixed.</p>
      </section>

      {attention > 0 ? (
        <section aria-label="Jobs that need attention">
          <Space>
            <strong>Jobs that need attention ({formatNumber(attention)})</strong>
            <Button disabled={busy} onClick={() => void requeue()}>Requeue all failed and dead jobs</Button>
          </Space>
          <Table<VectorJob>
            size="small"
            rowKey="id"
            pagination={{ pageSize: 10, hideOnSinglePage: true }}
            dataSource={jobs}
            {...LARI_TABLE_SCROLL_PROPS}
            columns={[
              { title: 'Memory', dataIndex: 'memoryId', render: (id?: string | null) => id ?? '—' },
              { title: 'State', dataIndex: 'state', render: (state: string) => <Tag>{state}</Tag> },
              { title: 'Attempts', dataIndex: 'attempts' },
              { title: 'Error code', dataIndex: 'errorCode', render: (code?: string | null) => code ?? '—' },
              {
                title: 'Actions',
                key: 'actions',
                render: (_: unknown, job: VectorJob) => <Button size="small" disabled={busy} onClick={() => void requeue([job.id])}>Requeue</Button>,
              },
            ]}
          />
        </section>
      ) : null}
    </LariAdminCard>
  );
}
