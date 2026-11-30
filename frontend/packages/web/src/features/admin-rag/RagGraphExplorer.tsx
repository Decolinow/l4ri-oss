import React, { useMemo } from 'react';
import { Button } from 'antd';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { useFormatters } from '../../hooks/useFormatters';
import { GraphExplorer, type GraphNodeDetailContext } from '../graph-explorer';
import type { RagDocumentGraph } from '../../types';
import { RAG_GRAPH_EDGE_KINDS, RAG_GRAPH_KINDS, buildRagGraphModel, type RagEdgeMeta, type RagNodeMeta } from './ragGraphModel';

const RAG_LABELS = { propWeight: 'Mentions', nodeCount: (count: number, formatted: string) => `${formatted} ${count === 1 ? 'node' : 'nodes'} (the document and its entities)` };

/**
 * The picture of the Graph tab: the shared graph explorer fed with one document and the entities extracted from it. This file is the
 * RAG adapter, it only maps the data (`buildRagGraphModel`) and supplies the RAG detail of a node: the document's status and counts,
 * an entity's mentions and the button that opens the entity in the graph explorer.
 */
export function RagGraphExplorer({
  view,
  onOpenGraphEntity,
}: {
  view: RagDocumentGraph;
  /** Opens an entity in the graph explorer; without it the detail panel has no such button. */
  onOpenGraphEntity?: (entityId: string) => void;
}) {
  const { formatNumber } = useFormatters();
  const model = useMemo(() => buildRagGraphModel(view), [view]);

  const renderNodeDetail = ({ node }: GraphNodeDetailContext<RagNodeMeta, RagEdgeMeta>) => {
    const meta = node.meta;
    if (meta?.type === 'document') {
      return {
        properties: [
          { label: 'Status', value: <LariStatusTag status={meta.document.status} /> },
          { label: 'Chunks', value: formatNumber(meta.document.chunkCount) },
          { label: 'Entities', value: formatNumber(meta.entityCount) },
        ],
      };
    }
    if (meta?.type === 'entity') {
      return {
        properties: [
          { label: 'Normalized name', value: meta.entity.normalizedName },
        ],
        actions: onOpenGraphEntity ? (
          <Button size="small" type="primary" onClick={() => onOpenGraphEntity(meta.entity.id)} aria-label={`Open ${node.label} in the graph explorer`}>
            Open in the graph explorer
          </Button>
        ) : undefined,
      };
    }
    return null;
  };

  return (
    <GraphExplorer<RagNodeMeta, RagEdgeMeta>
      model={model}
      kinds={RAG_GRAPH_KINDS}
      edgeKinds={RAG_GRAPH_EDGE_KINDS}
      ariaLabel={`${view.document.title} and its entities`}
      formatCount={formatNumber}
      renderNodeDetail={renderNodeDetail}
      labels={RAG_LABELS}
    />
  );
}
