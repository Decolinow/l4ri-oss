import { msg, t } from '../../i18n';
import type { GraphKindDefinitions, GraphModel } from '../graph-explorer';
import type { RagDocumentGraph, RagGraphEntity } from '../../types';
import type { GraphEntityDetail, GraphEntitySummary } from './graphLayout';

/** The node kind of the document in the middle of the picture. Entities keep the type the extraction gave them. */
export const RAG_DOCUMENT_KIND = 'Document';
export const RAG_MENTIONS_KIND = 'mentions';
const UNTYPED_KIND = 'Other';

export type RagNodeMeta =
  | { type: 'document'; document: RagDocumentGraph['document']; entityCount: number }
  | { type: 'entity'; entity: RagGraphEntity | GraphEntitySummary; centre?: boolean };

export interface RagEdgeMeta {
  mentions: number;
}

export const RAG_SHARED_KIND = 'shared';

/** The document is drawn as a grey square so the entity colours stay free; the kinds of the entities are assigned by the explorer. */
export const RAG_GRAPH_KINDS: GraphKindDefinitions = { [RAG_DOCUMENT_KIND]: { label: msg('Document'), slot: 7, shape: 'square' } };
export const RAG_GRAPH_EDGE_KINDS: GraphKindDefinitions = {
  [RAG_MENTIONS_KIND]: { label: msg('Mentions'), slot: 0 },
  [RAG_SHARED_KIND]: { label: msg('Mentioned in the same chunks'), slot: 1 },
};

/**
 * Maps the answer of `GET /api/admin/rag/documents/{id}/graph` to the neutral graph model: the document in the middle, one node per
 * extracted entity (weighted by its mentions) and one "mentions" edge from the document to each. The API returns no links between
 * entities, so the picture is a star; the model itself takes any graph.
 */
export function buildRagGraphModel(view: RagDocumentGraph): GraphModel<RagNodeMeta, RagEdgeMeta> {
  const mostMentioned = view.entities.reduce((largest, entity) => Math.max(largest, entity.mentions), 1);
  return {
    nodes: [
      {
        id: view.document.id,
        label: view.document.title,
        kind: RAG_DOCUMENT_KIND,
        // Drawn larger than any entity so the document reads as the hub; it has no weight of its own.
        size: mostMentioned * 1.5,
        meta: { type: 'document', document: view.document, entityCount: view.entities.length },
      },
      ...view.entities.map((entity) => ({
        id: entity.id,
        label: entity.name,
        kind: entity.type?.trim() || UNTYPED_KIND,
        weight: entity.mentions,
        meta: { type: 'entity' as const, entity },
      })),
    ],
    edges: view.entities.map((entity) => ({
      id: `${view.document.id}->${entity.id}`,
      source: view.document.id,
      target: entity.id,
      kind: RAG_MENTIONS_KIND,
      label: t('mentions'),
      weight: entity.mentions,
      meta: { mentions: entity.mentions },
    })),
  };
}

/**
 * Maps one entity of the Entities mode (`GET /api/admin/graph/entities/{id}`) to the neutral model: the entity in the middle and one
 * undirected edge to each neighbour, weighted by the chunks that mention both. Like the document picture it is a star: the API does
 * not return links between the neighbours.
 */
export function buildRagEntityModel(detail: GraphEntityDetail): GraphModel<RagNodeMeta, RagEdgeMeta> {
  const mostMentioned = detail.neighbors.reduce((largest, neighbor) => Math.max(largest, neighbor.entity.mentions), detail.entity.mentions || 1);
  const kindOf = (entity: GraphEntitySummary) => entity.type?.trim() || UNTYPED_KIND;
  return {
    nodes: [
      { id: detail.entity.id, label: detail.entity.name, kind: kindOf(detail.entity), size: mostMentioned * 1.5, meta: { type: 'entity', entity: detail.entity, centre: true } },
      ...detail.neighbors.map((neighbor) => ({
        id: neighbor.entity.id,
        label: neighbor.entity.name,
        kind: kindOf(neighbor.entity),
        weight: neighbor.entity.mentions,
        meta: { type: 'entity' as const, entity: neighbor.entity },
      })),
    ],
    edges: detail.neighbors.map((neighbor) => ({
      id: `${detail.entity.id}~${neighbor.entity.id}`,
      source: detail.entity.id,
      target: neighbor.entity.id,
      kind: RAG_SHARED_KIND,
      label: t('shares chunks with'),
      weight: neighbor.sharedChunks,
      directed: false,
      meta: { mentions: neighbor.sharedChunks },
    })),
  };
}
