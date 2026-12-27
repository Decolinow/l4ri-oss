import React from 'react';
import { t } from '../../i18n';
import { Typography } from 'antd';
import { LariEmptyState } from '../../design-system/components/LariEmptyState';
import { LariTechnicalDetails } from '../../design-system/components/LariTechnicalDetails';
import { useAdminFormatters } from '../../hooks/useFormatters';

/** Where the graph is filled from; shown in the empty state. */
export const GRAPH_DOCS_URL = 'https://github.com/Decolinow/l4ri-oss/blob/main/docs/rag/index.md';

/**
 * The empty state of the graph, shared by the Entities and Documents modes of the Graph tab of the RAG screen: one short line on how the graph fills,
 * then, when the counts are known, what it holds right now. The setting that turns extraction on stays in "Technical details".
 * `extractionEnabled === false` adds that entity extraction is off.
 */
export function GraphEmptyState({
  documents,
  chunks,
  extractionEnabled,
  scope = 'graph',
}: {
  documents?: number;
  chunks?: number;
  extractionEnabled?: boolean;
  /** `collection` words the counts as the collection's. */
  scope?: 'graph' | 'collection';
}) {
  const { formatNumber } = useAdminFormatters();
  const counts = documents !== undefined && chunks !== undefined
    ? scope === 'collection'
      ? t('This collection holds {documents} documents and {chunks} chunks in the graph but no entities.', { documents: formatNumber(documents), chunks: formatNumber(chunks) })
      : t('Right now it holds {documents} documents and {chunks} chunks in the graph but no entities.', { documents: formatNumber(documents), chunks: formatNumber(chunks) })
    : '';
  return (
    <LariEmptyState
      title={t('The graph is empty')}
      description={<>{t('Index documents with entity extraction to fill it.')}{extractionEnabled === false ? ` ${t('Entity extraction is off.')}` : ''}</>}
      action={{ label: t('Read how entity extraction works'), href: GRAPH_DOCS_URL }}
    >
      {counts ? <div>{counts}</div> : null}
      <LariTechnicalDetails>
        <div>
          {t('Entity extraction is set with')} <Typography.Text code>Rag:EntityExtraction</Typography.Text> {t('and fills a graph storage module.')}{' '}
          {t('Memories kept in the graph tier are stored separately and are not shown here.')}
        </div>
      </LariTechnicalDetails>
    </LariEmptyState>
  );
}
