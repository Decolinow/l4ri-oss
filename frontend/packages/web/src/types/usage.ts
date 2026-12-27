export interface UsageDailyBucket {
  date: string;
  sessionCount: number;
  totalTokens: number;
  totalCost: number;
}

/**
 * The usage of the ledger rows that are not chat completions: embeddings (RAG ingestion and search, chunking, memory) and the
 * supporting model calls (entity extraction, query expansion, reranking, context summarization). It is part of the owning
 * summary's `totalTokens` and `totalCost`; the chat part is the difference.
 */
export interface SupportingUsage {
  tokens: number;
  cost: number;
  calls: number;
  /** Calls whose token count is an estimate because the provider reported none, so tokens and cost are approximate. */
  estimatedCalls: number;
  /** Calls with no stored cost (no price was known when the call was made), so `cost` is a lower bound when this is above zero. */
  unpricedCalls: number;
}

/** `agentId` is null for usage that no agent caused: the unattributed bucket. `totalTokens` and `totalCost` include `supporting`. */
export interface AgentUsageSummary {
  agentId: string | null;
  /** The agent's current name, or the name its usage rows carried when it no longer exists; null when nobody knows it. */
  agentName?: string | null;
  /** True when the agent is no longer in the agent store. */
  deleted?: boolean;
  sessionCount: number;
  totalTokens: number;
  totalCost: number;
  cacheReadTokens?: number;
  /** Uncached input plus cache reads and writes; `cacheReadTokens` over this is the share of the prompt read from the cache. */
  promptTokens?: number;
  supporting?: SupportingUsage;
}

/** `userId` is null for usage without a user (a system re-index, sessions without a user): the unattributed bucket. */
export interface UserUsageSummary {
  userId: string | null;
  sessionCount: number;
  totalTokens: number;
  totalCost: number;
  supporting?: SupportingUsage;
}

/** Chat and, for embedding and supporting models, ledger usage of one provider and model. */
export interface ModelUsageSummary {
  provider: string;
  modelId: string;
  totalTokens: number;
  totalCost: number;
  supporting?: SupportingUsage;
}

export interface EmbeddingUsageSummary {
  purpose: string;
  tokens: number;
  cost: number;
  unavailableCalls?: number;
  estimatedCalls?: number;
}

/**
 * Image, speech, video and avatar generation of one kind, billed unit, provider and model. A row of calls that could not
 * be priced has no unit and no cost and only counts in `unpricedRecords`.
 */
export interface GenerationUsageSummary {
  kind: string;
  /** A price unit such as `per_image`, `per_second` or `per_1k_characters`; null for the unpriced row. */
  unit: string | null;
  provider: string;
  modelId: string | null;
  units: number;
  cost: number;
  records: number;
  unpricedRecords: number;
  currency: string;
}

/**
 * Chat and agent executions of the ledger: one row per executor (`lari` for the native loop, `claude-code`, `codex`, `opencode`
 * for a CLI attempt), provider of the priced model, model and agent.
 */
export interface ExecutionUsageSummary {
  executor: string;
  provider?: string | null;
  model: string | null;
  agentId: string | null;
  /** The agent's current name, or the name its usage rows carried when it no longer exists; null when nobody knows it. */
  agentName?: string | null;
  /** True when the agent is no longer in the agent store. */
  deleted?: boolean;
  records: number;
  tokens: number;
  cost: number;
  /** Records whose cost is unknown, so `cost` is a lower bound when this is above zero. */
  unpricedRecords: number;
  /** Records of calls that reported no usage (zero tokens, no cost). */
  unavailableRecords?: number;
}

export interface UsageAnalyticsReport {
  since: string;
  until: string;
  sessionCount: number;
  totalTokens: number;
  totalCost: number;
  currency: string;
  dailyBuckets: UsageDailyBucket[];
  byAgent: AgentUsageSummary[];
  byUser: UserUsageSummary[];
  byModel: ModelUsageSummary[];
  embeddingByPurpose: EmbeddingUsageSummary[];
  /** Embedding and supporting-call usage; already part of `totalTokens` and `totalCost`. */
  supporting?: SupportingUsage;
  /** The chat and agent executions of the ledger, by executor, provider, model and agent. */
  byExecution?: ExecutionUsageSummary[];
  /** Calls that reported no usage at all; the tokens and the cost are a lower bound when this is above zero. */
  unavailableCalls?: number;
  /** Days of the range read from the daily rollups; `rolledDays + rawDays` is the number of UTC days the range touches. */
  rolledDays?: number;
  /** Days of the range read from the raw rows (edge days, today, days not rolled yet). */
  rawDays?: number;
  /** True when a store without in-database aggregation stopped at the configured row bound. */
  ledgerTruncated?: boolean;
  /** Generation usage; its cost is already part of `totalCost`, its units are never part of `totalTokens`. */
  byGeneration?: GenerationUsageSummary[];
}
