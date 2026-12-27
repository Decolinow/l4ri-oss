import React, { useMemo } from 'react';
import { t, tn } from '../../i18n';
import { Button } from 'antd';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { useAdminFormatters } from '../../hooks/useFormatters';
import { GraphExplorer, type GraphKindDefinitions, type GraphNodeDetailContext } from '../graph-explorer';
import type { RagDocumentGraph } from '../../types';
import { RAG_GRAPH_EDGE_KINDS, RAG_GRAPH_KINDS, buildRagGraphModel, type RagEdgeMeta, type RagNodeMeta } from './ragGraphModel';

const nodeCount = (count: number, formatted: string) =>
  tn(count, '{count} node (the document and its entities)', '{count} nodes (the document and its entities)', { count: formatted });

/** The kind names of the graph in the user's language. */
const translateKinds = (kinds: GraphKindDefinitions): GraphKindDefinitions =>
  Object.fromEntries(Object.entries(kinds).map(([kind, definition]) => [kind, { ...definition, label: definition.label && t(definition.label) }]));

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
  const { formatNumber } = useAdminFormatters();
  const model = useMemo(() => buildRagGraphModel(view), [view]);

  const renderNodeDetail = ({ node }: GraphNodeDetailContext<RagNodeMeta, RagEdgeMeta>) => {
    const meta = node.meta;
    if (meta?.type === 'document') {
      return {
        properties: [
          { label: t('Status'), value: <LariStatusTag status={meta.document.status} /> },
          { label: t('Chunks'), value: formatNumber(meta.document.chunkCount) },
          { label: t('Entities'), value: formatNumber(meta.entityCount) },
        ],
      };
    }
    if (meta?.type === 'entity') {
      return {
        properties: [
          { label: t('Normalized name'), value: meta.entity.normalizedName },
        ],
        actions: onOpenGraphEntity ? (
          <Button size="small" type="primary" onClick={() => onOpenGraphEntity(meta.entity.id)} aria-label={t('Open {name} in the graph explorer', { name: node.label })}>
            {t('Open in the graph explorer')}
          </Button>
        ) : undefined,
      };
    }
    return null;
  };

  return (
    <GraphExplorer<RagNodeMeta, RagEdgeMeta>
      model={model}
      kinds={translateKinds(RAG_GRAPH_KINDS)}
      edgeKinds={translateKinds(RAG_GRAPH_EDGE_KINDS)}
      ariaLabel={t('{title} and its entities', { title: view.document.title })}
      formatCount={formatNumber}
      renderNodeDetail={renderNodeDetail}
      labels={{ propWeight: t('Mentions'), nodeCount }}
    />
  );
}
