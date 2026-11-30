import type { MemoryGraphFilters } from './memoryGraphTypes';

/** Reading another user's graph needs this permission; the server enforces it and audits every such view. */
export const MEMORIES_READ_ALL_PERMISSION = 'lari.memories.read_all';

export const MEMORY_GRAPH_BASE = '/api/admin/memory/graph';

/** The query string of a graph request. Only what is set is sent; the user is sent only when another user was chosen. */
export function graphQuery(filters: MemoryGraphFilters, maxNodes?: number): string {
  const params = new URLSearchParams({ mode: filters.mode });
  if (filters.userId.trim()) params.set('userId', filters.userId.trim());
  if (filters.category.trim()) params.set('category', filters.category.trim());
  if (filters.tags.trim()) params.set('tags', filters.tags.trim());
  if (filters.mode === 'entities') {
    if (filters.entityType.trim()) params.set('entityType', filters.entityType.trim());
    if (filters.relationTypes.trim()) params.set('relationTypes', filters.relationTypes.trim());
    if (filters.minConfidence !== null) params.set('minConfidence', String(filters.minConfidence));
    if (filters.verifiedOnly) params.set('verifiedOnly', 'true');
  }
  if (filters.q.trim()) params.set('q', filters.q.trim());
  if (maxNodes) params.set('maxNodes', String(maxNodes));
  return params.toString();
}

export const graphUrl = (filters: MemoryGraphFilters, maxNodes?: number) => `${MEMORY_GRAPH_BASE}?${graphQuery(filters, maxNodes)}`;

export const nodeUrl = (nodeId: string, userId: string) =>
  `${MEMORY_GRAPH_BASE}/nodes/${encodeURIComponent(nodeId)}${userId.trim() ? `?userId=${encodeURIComponent(userId.trim())}` : ''}`;

export const memoryUrl = (memoryId: string, userId: string) =>
  `${MEMORY_GRAPH_BASE}/memories/${encodeURIComponent(memoryId)}${userId.trim() ? `?userId=${encodeURIComponent(userId.trim())}` : ''}`;

export const jobsUrl = (userId: string, state?: string) => {
  const params = new URLSearchParams({ limit: '50' });
  if (userId.trim()) params.set('userId', userId.trim());
  if (state) params.set('state', state);
  return `${MEMORY_GRAPH_BASE}/jobs?${params.toString()}`;
};

export const RETRY_URL = `${MEMORY_GRAPH_BASE}/jobs/retry`;
export const PREVIEW_URL = `${MEMORY_GRAPH_BASE}/extraction/preview`;
export const STATUS_URL = `${MEMORY_GRAPH_BASE}/status`;
