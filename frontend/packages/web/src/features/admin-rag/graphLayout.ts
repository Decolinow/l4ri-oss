export interface GraphEntitySummary {
  id: string;
  name: string;
  type: string;
  normalizedName: string;
  mentions: number;
}

export interface GraphNeighbor {
  entity: GraphEntitySummary;
  sharedChunks: number;
}

export interface GraphSource {
  documentId?: string | null;
  documentTitle?: string | null;
  chunkId: string;
  chunkIndex: number;
  excerpt: string;
  /** The RAG collection and the vector point of the chunk, when the catalog knows the document (the link to the RAG screen). */
  collectionId?: string | null;
  vectorPointId?: string | null;
}

export interface GraphEntityDetail {
  entity: GraphEntitySummary;
  neighbors: GraphNeighbor[];
  totalNeighbors: number;
  sources: GraphSource[];
  totalSources: number;
  /** True when the store capped the counts (at 1000): the totals are lower bounds. */
  truncated?: boolean;
}

export interface GraphSummary {
  entities: number;
  relationships: number;
  documents: number;
  chunks: number;
  entityTypes: { type: string; count: number }[];
}
