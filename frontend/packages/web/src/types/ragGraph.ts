import type { RagDocumentStatus } from './rag';

/** The responses of the RAG inspection routes (`/api/admin/rag/collections/{id}/graph`, `documents/{id}/graph`, `documents/{id}/chunks/{index}`). */

export interface RagGraphEntity {
  id: string;
  name: string;
  type: string;
  normalizedName: string;
  mentions: number;
}

export interface RagInspectionPage<T> {
  total: number;
  offset: number;
  limit: number;
  items: T[];
}

export interface RagGraphDocumentItem {
  id: string;
  title: string;
  status: RagDocumentStatus;
  chunkCount: number;
  entityCount: number;
  graphIndexed: boolean;
}

export interface RagCollectionGraph {
  collection: {
    id: string;
    name: string;
    vectorStoreName: string;
    embeddingDimensions: number;
    embeddingModuleName?: string | null;
    embeddingModel?: string | null;
  };
  graphAvailable: boolean;
  /** Whether entity extraction is registered on the host (the `host` status section is withheld from a tenant administrator). */
  extractionEnabled: boolean;
  /** Null when no graph store can answer. */
  summary: { documents: number; chunks: number; entities: number; relationships: number } | null;
  documents: RagInspectionPage<RagGraphDocumentItem>;
}

export interface RagGraphChunkItem {
  index: number;
  graphChunkId: string;
  vectorPointId: string;
  /** False when the vector store holds no point for the chunk id. */
  found: boolean;
  sectionPath?: string | null;
  excerpt: string;
  entityCount: number;
}

export interface RagDocumentGraph {
  document: { id: string; title: string; collectionId: string; status: RagDocumentStatus; indexed: boolean; chunkCount: number };
  graphAvailable: boolean;
  /** False when the graph holds no entry for the document (graph indexing failed or never ran). */
  graphIndexed: boolean;
  chunks: RagInspectionPage<RagGraphChunkItem>;
  entities: RagGraphEntity[];
}

export interface RagEmbeddingRecord {
  vectorStoreName: string;
  pointId: string;
  dimensions: number;
  distance: string;
  embeddingModuleName?: string | null;
  embeddingModel?: string | null;
  payloadKeys: string[];
  found: boolean;
  /** Present only after the explicit "Show vector" request. */
  vector?: number[] | null;
}

export interface RagChunkDetail {
  index: number;
  graphAvailable: boolean;
  text: string;
  sectionPath?: string | null;
  pageStart?: number | null;
  pageEnd?: number | null;
  charStart?: number | null;
  charEnd?: number | null;
  embedding: RagEmbeddingRecord;
  entities: RagGraphEntity[];
  previous?: { index: number; excerpt: string } | null;
  next?: { index: number; excerpt: string } | null;
  related: { index: number; documentId?: string | null; excerpt: string; sharedEntities: number }[];
}
