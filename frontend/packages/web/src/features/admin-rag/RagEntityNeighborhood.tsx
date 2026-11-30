import React, { useMemo } from 'react';
import { Button } from 'antd';
import { useFormatters } from '../../hooks/useFormatters';
import { GraphExplorer, type GraphNodeDetailContext } from '../graph-explorer';
import type { GraphEntityDetail } from './graphLayout';
import { RAG_GRAPH_EDGE_KINDS, buildRagEntityModel, type RagEdgeMeta, type RagNodeMeta } from './ragGraphModel';

const LABELS = {
  propWeight: 'Mentions',
  nodeCount: (count: number, formatted: string) => `${formatted} ${count === 1 ? 'entity' : 'entities'} (the entity and its neighbours)`,
};

/**
 * The picture of an entity in the Entities mode: the shared graph explorer fed with the entity and its strongest neighbours. It is a
 * supplement to the Neighbors table beside it (the table and the explorer's list view show every neighbour); a neighbour opens
 * from the detail panel with the "Open this entity" button.
 */
export function RagEntityNeighborhood({ detail, onSelect }: { detail: GraphEntityDetail; onSelect: (entityId: string) => void }) {
  const { formatNumber } = useFormatters();
  const model = useMemo(() => buildRagEntityModel(detail), [detail]);

  const renderNodeDetail = ({ node }: GraphNodeDetailContext<RagNodeMeta, RagEdgeMeta>) => {
    const meta = node.meta;
    if (meta?.type !== 'entity') return null;
    return {
      properties: [{ label: 'Normalized name', value: meta.entity.normalizedName }],
      actions: meta.centre ? undefined : (
        <Button size="small" type="primary" onClick={() => onSelect(node.id)}>
          Open this entity
        </Button>
      ),
    };
  };

  return (
    <GraphExplorer<RagNodeMeta, RagEdgeMeta>
      model={model}
      edgeKinds={RAG_GRAPH_EDGE_KINDS}
      ariaLabel={`Neighbors of ${detail.entity.name}`}
      formatCount={formatNumber}
      renderNodeDetail={renderNodeDetail}
      labels={LABELS}
    />
  );
}
