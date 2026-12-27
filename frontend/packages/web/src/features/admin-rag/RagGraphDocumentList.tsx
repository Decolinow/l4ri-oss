import React from 'react';
import { t } from '../../i18n';
import { Table, Tag, Tooltip } from 'antd';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import type { RagCollectionGraph, RagGraphDocumentItem } from '../../types';
import { stripFixtureMarkers } from './ragDisplay';

export const RAG_GRAPH_DOCUMENT_PAGE_SIZE = 25;

/**
 * The documents of the collection on the Graph tab: title, status, chunk count and entity count, paged by the API. A Ready document
 * the graph has no entry for says so ("Not in the graph"); the row opens the document's graph.
 */
export function RagGraphDocumentList({
  page,
  graphAvailable,
  selectedId,
  loading,
  onSelect,
  onPage,
}: {
  page: RagCollectionGraph['documents'];
  graphAvailable: boolean;
  selectedId: string;
  loading: boolean;
  onSelect: (documentId: string) => void;
  onPage: (offset: number) => void;
}) {
  return (
    <Table<RagGraphDocumentItem>
      // Fixed widths and a clipped title: the table stays inside its column and never scrolls sideways.
      tableLayout="fixed"
      size="small"
      rowKey="id"
      loading={loading}
      dataSource={page.items}
      locale={{ emptyText: t('This collection has no documents.') }}
      pagination={{
        current: Math.floor(page.offset / page.limit) + 1,
        pageSize: page.limit,
        total: page.total,
        hideOnSinglePage: true,
        showSizeChanger: false,
        onChange: (next) => onPage((next - 1) * page.limit),
      }}
      onRow={(row) => ({
        onClick: () => onSelect(row.id),
        className: row.id === selectedId ? 'lari-data-table__row--active lari-data-table__row--selectable' : 'lari-data-table__row--selectable',
        tabIndex: 0,
        'aria-selected': row.id === selectedId,
        onKeyDown: (event) => {
          if (event.target === event.currentTarget && (event.key === 'Enter' || event.key === ' ')) {
            event.preventDefault();
            onSelect(row.id);
          }
        },
      })}
      columns={[
        { title: t('Document'), dataIndex: 'title', ellipsis: true, render: (value: string) => <Tooltip title={stripFixtureMarkers(value)}><span className="rag-graph-document-title">{stripFixtureMarkers(value)}</span></Tooltip> },
        { title: t('Status'), dataIndex: 'status', width: 110, render: (value: string) => <LariStatusTag status={value} /> },
        { title: t('Chunks'), dataIndex: 'chunkCount', width: 80, align: 'right', responsive: ['sm'] },
        {
          title: t('Entities'),
          dataIndex: 'entityCount',
          width: 110,
          align: 'right',
          render: (value: number, row) => (
            graphAvailable && !row.graphIndexed && row.status === 'Ready'
              ? <Tag>{t('Not in the graph')}</Tag>
              : value
          ),
        },
      ]}
    />
  );
}
