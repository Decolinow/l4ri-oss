export type FusionStrategyKind = 'ReciprocalRankFusion' | 'WeightedLinear' | 'GraphVector';

export type RerankerKind = 'None' | 'Heuristic' | 'ChatModel';

export type ChunkingStrategyKind =
  | 'MarkdownAware'
  | 'SemanticSimilarity'
  | 'RecursiveCharacter';

export interface HybridSearchConfig {
  vectorEnabled: boolean;
  keywordEnabled: boolean;
  graphEnabled: boolean;
  fusionType: FusionStrategyKind;
  rrfK: number;
  weightVector: number;
  weightKeyword: number;
  weightGraph: number;
  maxResults: number;
  rerankerEnabled: boolean;
  rerankerKind: RerankerKind;
  rerankModelId?: string | null;
  /** Optional relevance floor; results scoring below it are dropped. Absent or null means no floor. */
  minScore?: number | null;
  graphRescoreWeight?: number;
  candidatePoolSize?: number | null;
  /** Query expansion by hypothetical answers; only works on a server that offers it. */
  hyDEEnabled?: boolean;
  hyDECount?: number;
  hyDEAnswersAsDocuments?: boolean;
  graphTimeoutMilliseconds?: number;
  keywordDropStopWords?: boolean;
  lexicalIncludesContent?: boolean;
  rerankTimeoutMilliseconds?: number | null;
  rerankCandidateLimit?: number | null;
  rerankBoundedOutput?: boolean;
  rerankLanguageNeutralPrompt?: boolean;
  compactPassages?: boolean;
}

export const defaultHybridSearchConfig: HybridSearchConfig = {
  vectorEnabled: true,
  keywordEnabled: false,
  graphEnabled: false,
  fusionType: 'ReciprocalRankFusion',
  rrfK: 60,
  weightVector: 0.5,
  weightKeyword: 0.25,
  weightGraph: 0.25,
  maxResults: 5,
  rerankerEnabled: false,
  rerankerKind: 'None',
  rerankModelId: null,
};

export interface ChunkingOptions {
  strategy: ChunkingStrategyKind;
  maxTokensPerChunk: number;
  overlapTokens: number;
  semanticBreakpointPercentile: number;
}

export const defaultChunkingOptions: ChunkingOptions = {
  strategy: 'MarkdownAware',
  maxTokensPerChunk: 500,
  overlapTokens: 0,
  semanticBreakpointPercentile: 0.85,
};

/** A collection a module keeps by itself: read only on this screen. */
export interface RagCollectionKeeper {
  collectionId: string;
  /** The current name of what it belongs to, such as a channel. */
  name: string;
  path?: string | null;
}

export interface RagCollection {
  id: string;
  tenantId: string;
  name: string;
  description: string;
  vectorStoreName: string;
  embeddingDimensions: number;
  /** The model provider module that embeds this collection; absent or null means the host default. Fixed while it has documents. */
  embeddingModuleName?: string | null;
  /** Embedding model id requested from the module; absent or null means the module default. */
  embeddingModel?: string | null;
  isEnabled: boolean;
  createdAt: string;
  updatedAt: string;
  hybridConfig?: HybridSearchConfig | null;
  queryLogEnabled: boolean;
  /** The scope the collection belongs to; absent or null means shared. */
  scopeLabel?: string | null;
}

export interface RagPolicy {
  id: string;
  tenantId: string;
  name: string;
  description: string;
  hybridSearch: HybridSearchConfig;
  chunking?: ChunkingOptions | null;
  queryLogEnabled: boolean;
  /** The organization's search rule; at most one. */
  isTenantDefault?: boolean;
  updatedAt: string;
  updatedBy: string;
}

export interface RagPolicyUsage {
  policyId: string;
  agents: string[];
}

export type RagSearchSettingsOrigin = 'agent' | 'collection' | 'tenant-default' | 'module-default';

export interface RagSearchSettings {
  hybridSearch: HybridSearchConfig;
  origin: RagSearchSettingsOrigin;
  policyName?: string | null;
  hyDEAvailable: boolean;
}

export type RagSearchSourceName = 'vector' | 'keyword' | 'graph';

export interface RagExplainedResult extends RagSearchResult {
  sources: { source: RagSearchSourceName; rank: number; score: number }[];
  vectorScore?: number | null;
  keywordScore?: number | null;
  graphScore?: number | null;
  rerankScore?: number | null;
  section?: string | null;
  page?: string | null;
}

export interface RagSearchSummary {
  sourcesRequested: string[];
  sourcesAnswered: string[];
  /** `stage:reason`, such as `reranker:failed`. */
  degradations: string[];
  removedByScoreFloor: number;
  scoreFloorSkipped: boolean;
}

export interface RagExplainedOutcome {
  results: RagExplainedResult[];
  summary: RagSearchSummary;
  settings: RagSearchSettings;
}

export interface RagImportSettings {
  tenantId: string;
  maxUploadBatchSize: number;
  maxFileSizeMb: number;
  allowedExtensions: string[];
}

export interface RagImportResult {
  fileName: string;
  succeeded: boolean;
  documentId?: string | null;
  chunkCount: number;
  warning?: string | null;
  error?: string | null;
  /** `Processing` when background ingestion only queued the file; absent or `Ready` when it was indexed. */
  status?: RagDocumentStatus | null;
}

export type RagDocumentStatus = 'Processing' | 'Ready' | 'Failed' | 'Deleting';

/** Whether the original file of a document may be downloaded. */
export type RagSourceAccess = 'FollowTenant' | 'ReferenceOnly';

export interface RagDocument {
  id: string;
  tenantId: string;
  collectionId: string;
  title: string;
  description: string;
  tags: string[];
  importance: number;
  fileName: string;
  contentType: string;
  status: RagDocumentStatus;
  chunkCount: number;
  /** Chunks written by the current ingestion attempt (progress while `Processing`). */
  chunksDone?: number;
  /** Chunks the current attempt will write; 0 until the document is chunked. */
  chunksTotal?: number;
  /** Ingestion attempts made so far by the recovery worker. */
  attempt?: number;
  error?: string | null;
  /** Non-fatal note on a Ready document, e.g. `graph_incomplete` (searchable, but the knowledge graph misses its entities); absent when none. */
  warning?: string | null;
  /** True while a knowledge-graph rebuild of this Ready document runs in the background (`POST .../rebuild-graph`). */
  graphRebuildRunning?: boolean;
  createdAt: string;
  updatedAt: string;
  /** SHA-256 of the content; absent on documents stored before the hash existed. */
  contentHash?: string | null;
  /** `ReferenceOnly` documents are never downloadable; the others follow the tenant setting. */
  sourceAccess?: RagSourceAccess;
  /** False when no original file is stored (text documents and documents added before files were kept). */
  hasSourceFile?: boolean;
  /** Add responses only: true when `?replace=true` updated the existing document that held the same content (it keeps its id). */
  replaced?: boolean;
}

export interface RagSearchResult {
  content: string;
  score: number;
  metadata: Record<string, string | number | boolean>;
}

export type RagDescriptionSource = 'none' | 'heuristic' | 'llm';

export interface RagChunkPreview {
  index: number;
  content: string;
  tokenCount: number;
  sectionPath?: string | null;
  isTruncated: boolean;
}

export interface RagMetadataSuggestions {
  suggestedTitle: string;
  suggestedKeywords: string[];
  suggestedDescription?: string | null;
  descriptionSource: RagDescriptionSource;
  llmAvailable: boolean;
}

export interface RagDocumentPreview {
  previewId: string;
  tenantId: string;
  fileName: string;
  contentType: string;
  fileSizeBytes: number;
  extractedCharacterCount: number;
  estimatedTokenCount: number;
  contentTruncated: boolean;
  chunkCount: number;
  chunks: RagChunkPreview[];
  suggestions: RagMetadataSuggestions;
  warnings: string[];
  expiresAt: string;
}

export interface RagDescriptionSuggestionResponse {
  previewId: string;
  description: string;
  confidence: number;
  evidence: string[];
  model: string;
  source: RagDescriptionSource;
  usage: { inputTokens: number; outputTokens: number };
}
