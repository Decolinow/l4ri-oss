import type { MemoryEmbeddingPolicyView, MemoryEmbeddingProfile } from '../../types';
import { msg, t } from '../../i18n';

/** The shapes of the memory embedding API (`api/admin/memory/embedding`): status, re-embedding runs and the vector job queue. */

export const EMBEDDING_BASE = '/api/admin/memory/embedding';
export const EMBEDDING_STATUS_URL = `${EMBEDDING_BASE}/status`;
export const REINDEX_URL = `${EMBEDDING_BASE}/reindex`;
export const REINDEX_CANCEL_URL = `${EMBEDDING_BASE}/reindex/cancel`;
export const JOBS_REQUEUE_URL = `${EMBEDDING_BASE}/jobs/requeue`;
export const attentionJobsUrl = (limit = 25) => `${EMBEDDING_BASE}/jobs?state=Failed,Dead&limit=${limit}`;

/** The error code of a policy save that would change the embedding of memories that are already stored. */
export const EMBEDDING_CHANGE_REQUIRES_REINDEX = 'memory_embedding_change_requires_reindex';

export type ReindexState = 'Pending' | 'Running' | 'Completed' | 'Cancelled' | 'Failed';

export interface ReindexRun {
  id: string;
  mode: 'reindex' | 'backfill';
  state: ReindexState;
  target: MemoryEmbeddingProfile;
  startedBy?: string | null;
  createdAt?: string | null;
  updatedAt?: string | null;
  completedAt?: string | null;
  enqueued: number;
  enumerationDone: boolean;
  catchUpDone?: boolean;
  cancelRequested?: boolean;
  errorCode?: string | null;
}

export interface ReindexProgress {
  enqueued: number;
  pending: number;
  running: number;
  failed: number;
  dead: number;
  done: number;
  percent: number;
}

export interface VectorQueueTotals {
  pending: number;
  running: number;
  failed: number;
  dead: number;
  oldestPendingAgeSeconds?: number | null;
  deadRetentionDays?: number | null;
}

export interface MemoryEmbeddingStatus {
  /** The embedding in use; null until the first vector is written. */
  active: MemoryEmbeddingProfile | null;
  policy: { module: string | null; model: string | null; dimensions: number | null };
  effective: NonNullable<MemoryEmbeddingPolicyView['effective']>;
  pending: MemoryEmbeddingProfile | null;
  hostDefault: { module: string | null; dimensions: number };
  hostDefaultChanged: boolean;
  hostDefaultWarning?: string | null;
  hasVectorData: boolean;
  run: ReindexRun | null;
  progress: ReindexProgress | null;
  queue: VectorQueueTotals;
}

export interface VectorJob {
  id: string;
  userId?: string | null;
  /** Null unless the caller has lari.memories.read_all (the owner and the memory of a job are not shown without it). */
  memoryId?: string | null;
  generation: number;
  kind: string;
  state: string;
  attempts: number;
  nextAttemptAt?: string | null;
  createdAt?: string | null;
  updatedAt?: string | null;
  errorCode?: string | null;
  reason?: string | null;
}

export const isRunActive = (run: ReindexRun | null | undefined) => run?.state === 'Pending' || run?.state === 'Running';

/** The form state of the embedding section: empty fields follow the host default. */
export interface EmbeddingDraft {
  module: string;
  model: string;
  dimensions: string;
}

export const toEmbeddingDraft = (view: Pick<MemoryEmbeddingPolicyView, 'module' | 'model' | 'dimensions'> | null | undefined): EmbeddingDraft => ({
  module: view?.module ?? '',
  model: view?.model ?? '',
  dimensions: view?.dimensions !== null && view?.dimensions !== undefined ? String(view.dimensions) : '',
});

/** The request section of a draft; an empty field is null (the host default). */
export const toEmbeddingRequest = (draft: EmbeddingDraft) => ({
  module: draft.module.trim() || null,
  model: draft.model.trim() || null,
  dimensions: draft.dimensions.trim() ? Number(draft.dimensions) : null,
});

export const sameEmbeddingDraft = (a: EmbeddingDraft, b: EmbeddingDraft) =>
  a.module.trim().toLowerCase() === b.module.trim().toLowerCase()
  && a.model.trim().toLowerCase() === b.model.trim().toLowerCase()
  && a.dimensions.trim() === b.dimensions.trim();

/** The same limits and words as the server (MemoryEmbeddingSelectionValidator). */
export function validateEmbeddingDraft(draft: EmbeddingDraft): string | null {
  if (!draft.dimensions.trim()) return null;
  const dimensions = Number(draft.dimensions);
  if (!Number.isInteger(dimensions) || dimensions < 1 || dimensions > 8192) return t('dimensions must be between 1 and 8192.');
  return null;
}

export const describeProfile = (profile: { module?: string | null; model?: string | null; dimensions: number }) =>
  t('{module} / {model} / {dimensions} dimensions', {
    module: profile.module?.trim() ? profile.module : t('server default'),
    model: profile.model?.trim() ? profile.model : t('module default model'),
    dimensions: profile.dimensions,
  });

const SOURCE_LABELS: Record<string, string> = {
  active: msg('the vectors already stored'),
  policy: msg('this policy'),
  host: msg('the server default'),
};
export const describeSource = (source: string) => (SOURCE_LABELS[source] ? t(SOURCE_LABELS[source]) : source);

/** An age in seconds as a short text: 40 s, 5 min, 3 h, 2 d. */
export function formatAge(seconds: number): string {
  if (seconds < 60) return `${Math.round(seconds)} s`;
  if (seconds < 3600) return `${Math.round(seconds / 60)} min`;
  if (seconds < 86400) return `${Math.round(seconds / 3600)} h`;
  return `${Math.round(seconds / 86400)} d`;
}
