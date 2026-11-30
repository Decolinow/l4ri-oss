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

export interface RagCollection {
  id: string;
  tenantId: string;
  name: string;
  description: string;
  vectorStoreName: string;
  embeddingDimensions: number;
  /** The model provider module that embeds this collection; absent or null means the host default. Fixed while it has documents. */
  embeddingModuleName?: string | null;
  /** Informational model id used with the module; absent or null means the module default. */
  embeddingModel?: string | null;
  isEnabled: boolean;
  createdAt: string;
  updatedAt: string;
  hybridConfig?: HybridSearchConfig | null;
  queryLogEnabled: boolean;
}

export interface RagPolicy {
  id: string;
  tenantId: string;
  name: string;
  description: string;
  hybridSearch: HybridSearchConfig;
  chunking?: ChunkingOptions | null;
  queryLogEnabled: boolean;
  updatedAt: string;
  updatedBy: string;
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
