import React, { useMemo, useState } from 'react';
import './graphExplorer.css';
import { Segmented, Table } from 'antd';
import type { ColumnsType } from 'antd/es/table';
import { LARI_TABLE_SCROLL_PROPS } from '../../design-system/components/LariDataTable';
import { GraphKindSwatch } from './GraphLegend';
import { edgeKindOf } from './model';
import type { GraphExplorerLabels } from './labels';
import type { GraphEdge, GraphEdgeStyle, GraphKindStyle, GraphNode, GraphSelection } from './types';

export interface GraphListViewProps<N = unknown, E = unknown> {
  /** The filtered view (not capped). With a search, pass `matchedIds` so only the matches are listed. */
  nodes: readonly GraphNode<N>[];
  edges: readonly GraphEdge<E>[];
  matchedIds?: ReadonlySet<string> | null;
  nodeStyles: ReadonlyMap<string, GraphKindStyle>;
  edgeStyles: ReadonlyMap<string, GraphEdgeStyle>;
  degree: ReadonlyMap<string, number>;
  selection: GraphSelection | null;
  onSelect: (selection: GraphSelection) => void;
  labels: GraphExplorerLabels;
  formatCount?: (count: number) => string;
  /** Extra columns of the nodes table (a memory screen adds the owner and the date). */
  nodeColumns?: ColumnsType<GraphNode<N>>;
  /** Extra columns of the relations table (confidence, date). */
  edgeColumns?: ColumnsType<GraphEdge<E>>;
  pageSize?: number;
}

const rowKeyboard = (activate: () => void) => ({
  tabIndex: 0,
  onClick: activate,
  onKeyDown: (event: React.KeyboardEvent<HTMLElement>) => {
    if (event.target === event.currentTarget && (event.key === 'Enter' || event.key === ' ')) {
      event.preventDefault();
      activate();
    }
  },
});

/**
 * The keyboard and screen-reader path to the same data as the canvas: a table of the nodes and a table of the relations, behind the
 * same filters, sortable, paged, with a selectable row that opens the same detail panel. Every row is one tab stop and Enter selects.
 */
export function GraphListView<N = unknown, E = unknown>({
  nodes, edges, matchedIds = null, nodeStyles, edgeStyles, degree, selection, onSelect, labels, formatCount = String, nodeColumns = [], edgeColumns = [], pageSize = 20,
}: GraphListViewProps<N, E>) {
  const [tab, setTab] = useState<'nodes' | 'edges'>('nodes');
  const listedNodes = useMemo(() => (matchedIds ? nodes.filter((node) => matchedIds.has(node.id)) : [...nodes]), [nodes, matchedIds]);
  const listedEdges = useMemo(() => (matchedIds ? edges.filter((edge) => matchedIds.has(edge.source) || matchedIds.has(edge.target)) : [...edges]), [edges, matchedIds]);
  const labelOf = useMemo(() => new Map(nodes.map((node) => [node.id, node.label] as const)), [nodes]);

  const nodeTable: ColumnsType<GraphNode<N>> = [
    {
      title: labels.colName,
      dataIndex: 'label',
      key: 'label',
      ellipsis: true,
      sorter: (a, b) => a.label.localeCompare(b.label),
      render: (value: string, row) => {
        const style = nodeStyles.get(row.kind);
        return (
          <span className="lari-graph-list__name">
            {style ? <GraphKindSwatch kindStyle={style} size={14} /> : null}
            <span className="lari-graph-list__name-text" title={value}>{value}</span>
          </span>
        );
      },
    },
    { title: labels.colType, key: 'kind', width: 150, ellipsis: true, sorter: (a, b) => a.kind.localeCompare(b.kind), render: (_: unknown, row) => nodeStyles.get(row.kind)?.label ?? row.kind },
    { title: labels.colConnections, key: 'degree', width: 90, align: 'right', sorter: (a, b) => (degree.get(a.id) ?? 0) - (degree.get(b.id) ?? 0), render: (_: unknown, row) => formatCount(degree.get(row.id) ?? 0) },
    ...(listedNodes.some((node) => typeof node.weight === 'number')
      ? [{ title: labels.colWeight, key: 'weight', width: 100, align: 'right' as const, defaultSortOrder: 'descend' as const, sorter: (a: GraphNode<N>, b: GraphNode<N>) => (a.weight ?? 0) - (b.weight ?? 0), render: (_: unknown, row: GraphNode<N>) => (typeof row.weight === 'number' ? formatCount(row.weight) : '') }]
      : []),
    ...nodeColumns,
  ];

  const edgeTable: ColumnsType<GraphEdge<E>> = [
    { title: labels.colFrom, key: 'source', ellipsis: true, sorter: (a, b) => (labelOf.get(a.source) ?? '').localeCompare(labelOf.get(b.source) ?? ''), render: (_: unknown, row) => labelOf.get(row.source) ?? row.source },
    {
      title: labels.colRelation,
      key: 'relation',
      width: 180,
      ellipsis: true,
      sorter: (a, b) => (a.label ?? edgeKindOf(a)).localeCompare(b.label ?? edgeKindOf(b)),
      render: (_: unknown, row) => <span className="lari-graph-list__relation" title={row.label ?? edgeStyles.get(edgeKindOf(row))?.label}>{row.directed === false ? '—' : '→'} {row.label ?? edgeStyles.get(edgeKindOf(row))?.label ?? edgeKindOf(row)}</span>,
    },
    { title: labels.colTo, key: 'target', ellipsis: true, sorter: (a, b) => (labelOf.get(a.target) ?? '').localeCompare(labelOf.get(b.target) ?? ''), render: (_: unknown, row) => labelOf.get(row.target) ?? row.target },
    ...(listedEdges.some((edge) => typeof edge.weight === 'number')
      ? [{ title: labels.colWeight, key: 'weight', width: 100, align: 'right' as const, sorter: (a: GraphEdge<E>, b: GraphEdge<E>) => (a.weight ?? 0) - (b.weight ?? 0), render: (_: unknown, row: GraphEdge<E>) => (typeof row.weight === 'number' ? formatCount(row.weight) : '') }]
      : []),
    ...edgeColumns,
  ];

  return (
    <div className="lari-graph-list">
      <Segmented<'nodes' | 'edges'>
        className="lari-graph-list__tabs"
        value={tab}
        onChange={setTab}
        aria-label={labels.viewSwitch}
        options={[
          { value: 'nodes', label: `${labels.nodesTab} (${formatCount(listedNodes.length)})` },
          { value: 'edges', label: `${labels.relationsTab} (${formatCount(listedEdges.length)})` },
        ]}
      />
      {tab === 'nodes' ? (
        <Table<GraphNode<N>>
          {...LARI_TABLE_SCROLL_PROPS}
          size="small"
          rowKey="id"
          dataSource={listedNodes}
          columns={nodeTable}
          pagination={{ pageSize, hideOnSinglePage: true, showSizeChanger: false }}
          onRow={(row) => ({
            ...rowKeyboard(() => onSelect({ type: 'node', id: row.id })),
            className: `lari-data-table__row--selectable${selection?.type === 'node' && selection.id === row.id ? ' lari-data-table__row--active' : ''}`,
            'aria-selected': selection?.type === 'node' && selection.id === row.id,
          })}
        />
      ) : (
        <Table<GraphEdge<E>>
          {...LARI_TABLE_SCROLL_PROPS}
          size="small"
          rowKey="id"
          dataSource={listedEdges}
          columns={edgeTable}
          pagination={{ pageSize, hideOnSinglePage: true, showSizeChanger: false }}
          onRow={(row) => ({
            ...rowKeyboard(() => onSelect({ type: 'edge', id: row.id })),
            className: `lari-data-table__row--selectable${selection?.type === 'edge' && selection.id === row.id ? ' lari-data-table__row--active' : ''}`,
            'aria-selected': selection?.type === 'edge' && selection.id === row.id,
          })}
        />
      )}
    </div>
  );
}
