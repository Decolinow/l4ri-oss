/** The shapes of GET /api/admin/memory/graph (docs/api/index.md, "Admin: memory graph"). */

export type MemoryGraphMode = 'map' | 'entities';

export interface MemoryGraphNode {
  id: string;
  /** `user`, `memory`, `category`, `tag`, `agent` (map) or `user`, `memory`, `entity` (entities). */
  kind: string;
  label: string;
  type?: string | null;
  mentions?: number | null;
  memoryCount?: number | null;
  confidence?: number | null;
  aliases?: string[] | null;
  expandable?: boolean | null;
  category?: string | null;
  createdAt?: string | null;
  importance?: number | null;
}

export interface MemoryGraphEdge {
  id: string;
  source: string;
  target: string;
  kind: string;
  type?: string | null;
  evidenceCount?: number | null;
  confidence?: number | null;
  verified?: boolean | null;
  /** `affirmed` or `negated`; absent for edges that are not relations. */
  polarity?: 'affirmed' | 'negated' | null;
  /** A possible duplicate: drawn dotted, never counted. */
  hint?: boolean | null;
}

export interface MemoryGraphTotals {
  memories: number;
  entities: number;
  relations: number;
  memoriesExtracted: number;
  memoriesPending: number;
  memoriesFailed: number;
}

export interface MemoryGraphResponse {
  mode: MemoryGraphMode;
  userId: string;
  nodes: MemoryGraphNode[];
  edges: MemoryGraphEdge[];
  totals: MemoryGraphTotals;
  truncated: boolean;
  extractorVersion?: string | null;
}

/** Where an effective setting comes from: the tenant memory policy, the host configuration, or the default chat provider of the tenant. */
export type MemoryGraphSettingSource = 'policy' | 'host' | 'tenant-default';

export interface MemoryGraphEffectiveTarget {
  provider?: string | null;
  model?: string | null;
  source: MemoryGraphSettingSource;
}

export interface MemoryGraphStatus {
  /** Effective for the tenant: the host has the graph on and the memory policy does not switch it off. */
  extractionEnabled: boolean;
  /** The master switch (`Memory:Graph:Enabled`). */
  hostEnabled?: boolean;
  /** What the tenant memory policy says; null when the host has the graph off. */
  policySwitch?: 'inherit' | 'on' | 'off' | null;
  extraction?: MemoryGraphEffectiveTarget | null;
  verification?: {
    mode: string;
    modeSource: MemoryGraphSettingSource;
    inheritsExtraction: boolean;
    target: MemoryGraphEffectiveTarget;
  } | null;
  minConfidence?: number | null;
  minConfidenceSource?: MemoryGraphSettingSource | null;
  extractorVersion?: string | null;
  graphStore?: string | null;
  entitiesAvailable: boolean;
  recallEnabled: boolean;
  canReadOtherUsers: boolean;
  jobs?: Record<string, number> | null;
}

export interface MemoryGraphEvidence {
  memoryId: string;
  createdAt: string;
  category: string;
  quote: string;
  start: number;
  end: number;
  confidence: number;
  grounding: string;
  relationType?: string | null;
  relationSourceLabel?: string | null;
  relationPolarity?: 'affirmed' | 'negated' | null;
  verified?: boolean | null;
}

export interface MemoryGraphNeighbour {
  node: MemoryGraphNode;
  via: string;
  direction: string;
  evidenceCount: number;
  polarity: 'affirmed' | 'negated';
}

export interface MemoryGraphNodeDetail {
  node: MemoryGraphNode;
  neighbours: MemoryGraphNeighbour[];
  totalNeighbours: number;
  evidence: MemoryGraphEvidence[];
  totalEvidence: number;
}

export interface MemoryGraphMemoryDetail {
  memoryId: string;
  userId: string;
  content?: string | null;
  category?: string | null;
  tags?: string[] | null;
  createdAt?: string | null;
  graph?: {
    memoryId: string;
    extractionState: string;
    extractorVersion?: string | null;
    entities: { id: string; name: string; type: string; quote: string; start: number; end: number }[];
    relations: { id: string; type: string; sourceLabel: string; targetLabel: string; quote: string; start: number; end: number; polarity: string }[];
  } | null;
}

export interface MemoryGraphJob {
  id: string;
  userId: string;
  memoryId: string;
  state: string;
  attempts: number;
  nextAttemptAt: string;
  updatedAt: string;
  errorCode?: string | null;
}

export interface MemoryGraphFilters {
  mode: MemoryGraphMode;
  userId: string;
  category: string;
  tags: string;
  entityType: string;
  relationTypes: string;
  q: string;
  minConfidence: number | null;
  verifiedOnly: boolean;
}

export const DEFAULT_MEMORY_GRAPH_FILTERS: MemoryGraphFilters = {
  mode: 'map',
  userId: '',
  category: '',
  tags: '',
  entityType: '',
  relationTypes: '',
  q: '',
  minConfidence: null,
  verifiedOnly: false,
};

export interface PositionedNode extends MemoryGraphNode {
  x: number;
  y: number;
  r: number;
}
