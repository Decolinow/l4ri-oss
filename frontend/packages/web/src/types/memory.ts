/** What the tenant memory policy says about the memory graph extraction: follow the host, turn it on, or turn it off. */
export type MemoryGraphExtractionSwitch = 'inherit' | 'on' | 'off';

export type MemoryGraphVerificationMode = 'Off' | 'Relations' | 'All';

/**
 * The memory graph extraction section of the tenant memory policy. Every field is optional: an empty one follows the host default
 * (`Memory:Graph:*`), and without a provider the default chat provider of the tenant serves. The host switch stays the master.
 */
export interface MemoryGraphExtractionPolicy {
  enabled: MemoryGraphExtractionSwitch;
  provider: string | null;
  model: string | null;
  verificationProvider: string | null;
  verificationModel: string | null;
  verificationMode: MemoryGraphVerificationMode | null;
  minConfidence: number | null;
}

export interface MemoryGovernancePolicy {
  tenantId: string;
  agentId?: string | null;
  isEnabled: boolean;
  retentionDays: number | null;
  /** Who may recall the memories saved from now on: every agent of the user, or only the one that saved them. */
  scope?: 'Shared' | 'Agent';
  updatedAt: string;
  updatedBy: string;
  /** Tenant scope only; an agent-scoped policy has none. */
  graphExtraction?: MemoryGraphExtractionPolicy | null;
  /** Tenant scope only: the embedding of the vector tier with what is in effect now (absent on a server that does not offer it). */
  embedding?: MemoryEmbeddingPolicyView | null;
}

/** The weight of each memory tier in the fusion strategies, by tier key. A tier without a value takes the default of the strategy. */
export type MemoryTierWeights = Partial<Record<'fulltext' | 'vector' | 'graph', number>>;

/** One embedding profile as the API describes it. */
export interface MemoryEmbeddingProfile {
  module: string | null;
  model: string | null;
  dimensions: number;
  generation?: number;
  description?: string;
}

export type MemoryEmbeddingSource = 'active' | 'policy' | 'host' | string;

/** The embedding section of the tenant memory policy: the stored choice and what the vector tier uses now. */
export interface MemoryEmbeddingPolicyView {
  module: string | null;
  model: string | null;
  dimensions: number | null;
  effective?: { module: string | null; model: string | null; dimensions: number; generation?: number; source: MemoryEmbeddingSource } | null;
  /** The profile the policy asks for when it differs from the one in use: a re-embedding is needed. */
  pending?: MemoryEmbeddingProfile | null;
  hostDefault?: { module: string | null; dimensions: number } | null;
  hostDefaultChanged?: boolean;
  hasVectorData?: boolean;
}

/** What the server fills in for the retrieval settings a policy leaves empty (every field optional). */
export interface MemoryRankingEffective {
  autoInjectTokenBudget?: number;
  rrfK?: number;
  rerankCandidates?: number;
  tierWeights?: MemoryTierWeights;
}

/** The limits the server enforces on the retrieval settings. */
export interface MemoryRankingLimits {
  maxTopKPerBackend?: number;
  maxFinalTopK?: number;
  maxRerankCandidates?: number;
  maxAutoInjectTokenBudget?: number;
  minRrfK?: number;
  maxRrfK?: number;
}

export interface MemoryRankingPolicy {
  tenantId: string;
  agentId?: string | null;
  strategy: MemoryRankingStrategyKind;
  topKPerBackend: number;
  finalTopK: number;
  minScore: number | null;
  recencyHalfLifeHours: number;
  importanceWeight: number;
  enableCrossEncoderRerank: boolean;
  rerankModelId: string | null;
  autoInjectIntoContext: boolean;
  autoInjectTokenBudget: number | null;
  tierWeights?: MemoryTierWeights | null;
  rrfK?: number | null;
  rerankCandidates?: number | null;
  autoInjectUsePreviousMessage?: boolean;
  autoInjectMinScore?: number | null;
  effective?: MemoryRankingEffective | null;
  limits?: MemoryRankingLimits | null;
  /** Optional: whether the host memory graph recall is on (the graph-boosted strategy degrades to score merge without it). */
  graphRecall?: { enabled: boolean } | null;
  /** Optional: the names of the registered chat clients a rerank model can be chosen from. */
  rerankClients?: string[] | null;
  updatedAt: string;
  updatedBy: string;
}

export type MemoryTierKind = 'FullText' | 'Vector' | 'Graph';

export type MemoryRankingStrategyKind =
  | 'ScoreMerge'
  | 'RecencyImportance'
  | 'WeightedFusion'
  | 'ReciprocalRankFusion'
  | 'GraphBoosted';

export interface MemoryConfig {
  activeTiers: MemoryTierKind[];
  strategy: MemoryRankingStrategyKind;
  topKPerBackend: number;
  finalTopK: number;
  minScore?: number | null;
  recencyHalfLifeHours: number;
  importanceWeight: number;
  enableCrossEncoderRerank: boolean;
  rerankModelId?: string | null;
  autoInjectIntoContext: boolean;
  autoInjectTokenBudget?: number | null;
  tierWeights?: MemoryTierWeights | null;
  rrfK?: number | null;
  rerankCandidates?: number | null;
  autoInjectUsePreviousMessage?: boolean | null;
}

export interface MemoryPolicy {
  id: string;
  tenantId: string;
  name: string;
  description: string;
  config: MemoryConfig;
  updatedAt: string;
  updatedBy: string;
}

export type MemoryAuditAction = 'Write' | 'Search' | 'Delete';

export interface MemoryAuditEntry {
  id: string;
  tenantId: string;
  userId: string;
  action: MemoryAuditAction;
  detail: string;
  timestamp: string;
  memoryId?: string | null;
  sessionId?: string | null;
  runId?: string | null;
  deletedAt?: string | null;
}
