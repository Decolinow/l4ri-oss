import React from 'react';
import { Table, Tag } from 'antd';
import { GraphStatusTag } from './GraphStatusTag';
import './memoryGraph.css';
import { LARI_TABLE_SCROLL_PROPS } from '../../../design-system/components/LariDataTable';
import type { MemoryGraphEdge, MemoryGraphNode } from './memoryGraphTypes';

/** The same graph as tables, for keyboard and screen reader use: one table of nodes and one of relations. */
export default function MemoryGraphList({
  nodes,
  edges,
  onSelect,
}: {
  nodes: MemoryGraphNode[];
  edges: MemoryGraphEdge[];
  onSelect: (node: MemoryGraphNode) => void;
}) {
  const labels = new Map(nodes.map((node) => [node.id, node.label]));
  const relations = edges.filter((edge) => edge.kind === 'relation' || edge.hint === true);
  return (
    <>
      <Table<MemoryGraphNode>
        size="small"
        rowKey="id"
        aria-label="Graph nodes"
        pagination={{ pageSize: 25, hideOnSinglePage: true }}
        dataSource={nodes}
        {...LARI_TABLE_SCROLL_PROPS}
        columns={[
          {
            title: 'Name',
            dataIndex: 'label',
            sorter: (a, b) => a.label.localeCompare(b.label),
            render: (label: string, node) => (
              <a
                href="#"
                onClick={(event) => {
                  event.preventDefault();
                  onSelect(node);
                }}
              >
                {label}
              </a>
            ),
          },
          { title: 'Kind', dataIndex: 'kind', sorter: (a, b) => a.kind.localeCompare(b.kind) },
          { title: 'Type', dataIndex: 'type', render: (type?: string | null) => type ?? '—' },
          { title: 'Mentions', dataIndex: 'mentions', sorter: (a, b) => (a.mentions ?? 0) - (b.mentions ?? 0), render: (value?: number | null) => value ?? '—' },
        ]}
      />
      {relations.length > 0 ? (
        <Table<MemoryGraphEdge>
          size="small"
          rowKey="id"
          aria-label="Graph relations"
          className="lari-memory-graph__relations-table"
          pagination={{ pageSize: 25, hideOnSinglePage: true }}
          dataSource={relations}
          {...LARI_TABLE_SCROLL_PROPS}
          columns={[
            { title: 'From', dataIndex: 'source', render: (id: string) => labels.get(id) ?? id },
            {
              title: 'Relation',
              dataIndex: 'type',
              render: (type: string | null | undefined, edge) => (
                <>
                  {(type ?? edge.kind).replaceAll('_', ' ')}{' '}
                  {edge.polarity === 'negated' ? <GraphStatusTag text="denied" tone="error" /> : null}
                  {edge.hint ? <Tag>possibly the same</Tag> : null}
                  {edge.verified ? <GraphStatusTag text="checked" tone="success" /> : null}
                </>
              ),
            },
            { title: 'To', dataIndex: 'target', render: (id: string) => labels.get(id) ?? id },
            { title: 'Evidence', dataIndex: 'evidenceCount', sorter: (a, b) => (a.evidenceCount ?? 0) - (b.evidenceCount ?? 0), render: (value?: number | null) => value ?? '—' },
          ]}
        />
      ) : null}
    </>
  );
}
