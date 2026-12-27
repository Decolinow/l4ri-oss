import React, { useMemo, useRef, type ReactNode } from 'react';
import './graphExplorer.css';
import { Button } from 'antd';
import type { ColumnsType } from 'antd/es/table';
import { LariEmptyState } from '../../design-system/components/LariEmptyState';
import { LariSkeleton } from '../../design-system/components/LariLoader';
import { GraphCanvas, type GraphCanvasHandle } from './GraphCanvas';
import { GraphDetailPanel } from './GraphDetailPanel';
import { GraphLegend } from './GraphLegend';
import { GraphListView } from './GraphListView';
import { GraphFilterPanel, GraphToolbar } from './GraphToolbar';
import { resolveGraphLabels, type GraphExplorerLabels } from './labels';
import { getLanguage } from '../../i18n';
import { GRAPH_NODE_LIMIT_STEP, connectionsOf, edgeKindOf } from './model';
import { useGraphExplorer, type UseGraphExplorerOptions } from './useGraphExplorer';
import type { GraphConnection, GraphDetailContent, GraphEdge, GraphEdgeStyle, GraphKindStyle, GraphModel, GraphNode } from './types';

export interface GraphNodeDetailContext<N, E> {
  node: GraphNode<N>;
  kindStyle: GraphKindStyle | undefined;
  connections: GraphConnection<N, E>[];
}

export interface GraphEdgeDetailContext<N, E> {
  edge: GraphEdge<E>;
  edgeStyle: GraphEdgeStyle | undefined;
  source: GraphNode<N> | undefined;
  target: GraphNode<N> | undefined;
}

export interface GraphExplorerProps<N = unknown, E = unknown> extends UseGraphExplorerOptions<N, E> {
  model: GraphModel<N, E>;
  /** Overrides of the English texts. */
  labels?: Partial<GraphExplorerLabels>;
  /** The accessible name of the picture. */
  ariaLabel?: string;
  loading?: boolean;
  /** Shown instead of the explorer when the model has no node at all. */
  emptyState?: ReactNode;
  /** What the host adds to the detail panel of a node: properties, sections (evidence), actions. Return null for none. */
  renderNodeDetail?: (context: GraphNodeDetailContext<N, E>) => GraphDetailContent | null;
  renderEdgeDetail?: (context: GraphEdgeDetailContext<N, E>) => GraphDetailContent | null;
  /** The host's own filters, shown at the end of the filters popover. */
  filterExtra?: ReactNode;
  /** Resets the host's own filters; called by "Reset filters" next to the neutral reset. */
  onResetExtraFilters?: () => void;
  /** Controls placed before the search (for example the mode switch of a memory screen) and at the end of the toolbar. */
  toolbarLeading?: ReactNode;
  toolbarTrailing?: ReactNode;
  /** A line under the canvas (the host's note, for example that the store capped its counts). */
  notice?: ReactNode;
  nodeColumns?: ColumnsType<GraphNode<N>>;
  edgeColumns?: ColumnsType<GraphEdge<E>>;
  /** Formats the counts shown in the legend, the badges and the tables (the tenant number formatter). */
  formatCount?: (count: number) => string;
  className?: string;
}

/**
 * The graph explorer: toolbar, legend, the canvas or the list view, the detail panel and the status line, wired to one state. A screen
 * maps its data to a {@link GraphModel}, passes the detail renderers and gets the whole pattern. Build a variant by composing the
 * parts (`GraphCanvas`, `GraphLegend`, `GraphListView`, `GraphDetailPanel`, `GraphToolbar`) around `useGraphExplorer` instead.
 */
export function GraphExplorer<N = unknown, E = unknown>(props: GraphExplorerProps<N, E>) {
  const {
    model, labels: labelOverrides, ariaLabel, loading, emptyState, renderNodeDetail, renderEdgeDetail, filterExtra, onResetExtraFilters,
    toolbarLeading, toolbarTrailing, notice, nodeColumns, edgeColumns, formatCount = String, className, ...options
  } = props;
  const language = getLanguage();
  // eslint-disable-next-line react-hooks/exhaustive-deps -- the default labels depend on the language.
  const labels = useMemo(() => resolveGraphLabels(labelOverrides), [labelOverrides, language]);
  const state = useGraphExplorer<N, E>(model, options);
  const canvasRef = useRef<GraphCanvasHandle | null>(null);
  const rootRef = useRef<HTMLDivElement | null>(null);
  const { selection, index, nodeStyles, edgeStyles } = state;

  const visibleEdgeIds = useMemo(() => new Set(state.view.edges.map((edge) => edge.id)), [state.view.edges]);
  const selectedNode = selection?.type === 'node' ? index.nodeById.get(selection.id) : undefined;
  const selectedEdge = selection?.type === 'edge' ? index.edgeById.get(selection.id) : undefined;
  const connections = useMemo(
    () => (selectedNode ? connectionsOf(index, selectedNode.id).filter((connection) => visibleEdgeIds.has(connection.edge.id)) : []),
    [selectedNode, index, visibleEdgeIds],
  );

  const closeDetail = () => {
    const previous = selection;
    state.clearSelection();
    if (previous?.type === 'node') window.requestAnimationFrame(() => Array.from(rootRef.current?.querySelectorAll<HTMLElement>('[data-node-id]') ?? []).find((element) => element.dataset.nodeId === previous.id)?.focus());
  };

  if (loading) {
    return (
      <div className={`lari-graph-explorer lari-graph-explorer--loading${className ? ` ${className}` : ''}`} aria-busy="true">
        <LariSkeleton rows={6} label={labels.loading} />
      </div>
    );
  }
  if (state.nodes.length === 0) {
    return <div className={`lari-graph-explorer${className ? ` ${className}` : ''}`}>{emptyState ?? <LariEmptyState description={labels.noMatches} />}</div>;
  }

  const dirty = state.filterCount > 0 || state.filters.search.trim().length > 0;
  const resetAll = () => { state.resetFilters(); onResetExtraFilters?.(); };
  const filterPanel = (
    <GraphFilterPanel
      filters={state.filters}
      nodeKinds={state.legend}
      edgeKinds={state.edgeLegend}
      maxWeight={state.maxWeight}
      onToggleNodeKind={state.toggleNodeKind}
      onToggleEdgeKind={state.toggleEdgeKind}
      onMinWeight={state.setMinWeight}
      onReset={resetAll}
      extra={filterExtra}
      dirty={dirty}
      labels={labels}
      formatCount={(count) => formatCount(count)}
      layout={state.viewMode === 'graph' ? state.layout : undefined}
      onLayout={state.setLayout}
    />
  );

  const nodeContent = selectedNode ? renderNodeDetail?.({ node: selectedNode, kindStyle: nodeStyles.get(selectedNode.kind), connections }) ?? null : null;
  const edgeContent = selectedEdge ? renderEdgeDetail?.({ edge: selectedEdge, edgeStyle: edgeStyles.get(edgeKindOf(selectedEdge)), source: index.nodeById.get(selectedEdge.source), target: index.nodeById.get(selectedEdge.target) }) ?? null : null;

  let detail: ReactNode = null;
  if (selectedNode) {
    const properties = [
      ...(typeof selectedNode.weight === 'number' ? [{ label: labels.propWeight, value: formatCount(selectedNode.weight) }] : []),
      { label: labels.propConnections, value: formatCount(index.degree.get(selectedNode.id) ?? 0) },
      ...(selectedNode.description ? [{ label: '', value: selectedNode.description }] : []),
      ...(nodeContent?.properties ?? []),
    ].filter((property) => property.label !== '' || property.value);
    detail = (
      <GraphDetailPanel
        title={selectedNode.label}
        kindStyle={nodeStyles.get(selectedNode.kind)}
        subtitle={nodeContent?.subtitle}
        properties={properties}
        sections={nodeContent?.sections}
        connections={connections}
        nodeStyles={nodeStyles}
        onSelectNode={(id) => state.select({ type: 'node', id })}
        onSelectEdge={(id) => state.select({ type: 'edge', id })}
        actions={nodeContent?.actions}
        onClose={closeDetail}
        labels={labels}
      />
    );
  } else if (selectedEdge) {
    const style = edgeStyles.get(edgeKindOf(selectedEdge));
    const source = index.nodeById.get(selectedEdge.source);
    const target = index.nodeById.get(selectedEdge.target);
    const properties = [
      { label: labels.relationFrom, value: source?.label ?? selectedEdge.source },
      { label: labels.relationTo, value: target?.label ?? selectedEdge.target },
      ...(typeof selectedEdge.weight === 'number' ? [{ label: labels.propWeight, value: formatCount(selectedEdge.weight) }] : []),
      ...(edgeContent?.properties ?? []),
    ];
    detail = (
      <GraphDetailPanel
        title={selectedEdge.label ?? style?.label ?? edgeKindOf(selectedEdge)}
        edgeStyle={style}
        subtitle={edgeContent?.subtitle}
        properties={properties}
        sections={edgeContent?.sections}
        nodeStyles={nodeStyles}
        onSelectNode={(id) => state.select({ type: 'node', id })}
        onSelectEdge={(id) => state.select({ type: 'edge', id })}
        actions={edgeContent?.actions}
        onClose={closeDetail}
        labels={labels}
      />
    );
  }

  const nothingVisible = state.view.nodes.length === 0;
  const shownCount = state.drawn.nodes.length;
  const nextBatch = Math.min(GRAPH_NODE_LIMIT_STEP, state.drawn.hiddenCount);

  return (
    <div ref={rootRef} className={`lari-graph-explorer${className ? ` ${className}` : ''}`}>
      <GraphToolbar
        labels={labels}
        search={state.filters.search}
        onSearch={state.setSearch}
        filterCount={state.filterCount}
        filterPanel={filterPanel}
        viewMode={state.viewMode}
        onViewMode={state.setViewMode}
        layout={state.layout}
        onLayout={state.setLayout}
        onZoomIn={() => canvasRef.current?.zoomIn()}
        onZoomOut={() => canvasRef.current?.zoomOut()}
        onFit={() => canvasRef.current?.fit()}
        leading={toolbarLeading}
        trailing={toolbarTrailing}
      />
      <GraphLegend entries={state.legend} onToggle={state.toggleNodeKind} onSolo={state.showOnlyNodeKind} title={labels.legend} hint={labels.legendHint} formatCount={formatCount} />
      <div className="lari-graph-explorer__stage" data-view={state.viewMode} data-detail={detail ? 'open' : 'closed'}>
        <div className="lari-graph-explorer__main">
          {nothingVisible ? (
            <LariEmptyState title={labels.noMatches} description={labels.noMatchesHint} action={{ label: labels.resetFilters, onClick: resetAll }} />
          ) : state.viewMode === 'graph' ? (
            <GraphCanvas<N, E>
              nodes={state.drawn.nodes}
              edges={state.drawn.edges}
              nodeStyles={nodeStyles}
              edgeStyles={edgeStyles}
              degree={index.degree}
              layout={state.layout}
              selection={selection}
              onSelect={state.select}
              matchedIds={state.view.matchedIds}
              labels={labels}
              ariaLabel={ariaLabel}
              handleRef={canvasRef}
            />
          ) : (
            <GraphListView<N, E>
              nodes={state.view.nodes}
              edges={state.view.edges}
              matchedIds={state.view.matchedIds}
              nodeStyles={nodeStyles}
              edgeStyles={edgeStyles}
              degree={index.degree}
              selection={selection}
              onSelect={state.select}
              labels={labels}
              formatCount={formatCount}
              nodeColumns={nodeColumns}
              edgeColumns={edgeColumns}
            />
          )}
        </div>
        {detail}
      </div>
      <div className="lari-graph-explorer__status" role="status" aria-live="polite">
        <span>
          {state.viewMode === 'graph' && state.drawn.hiddenCount > 0
            ? `${labels.showing(formatCount(shownCount), formatCount(state.drawn.total))} `
            : `${labels.nodeCount(state.view.nodes.length, formatCount(state.view.nodes.length))}, ${labels.relationCount(state.view.edges.length, formatCount(state.view.edges.length))}. `}
          {state.viewMode === 'graph' && state.drawn.hiddenCount > 0 && !state.canShowMore ? labels.moreInList(formatCount(state.drawn.hiddenCount)) : null}
        </span>
        {state.viewMode === 'graph' && state.canShowMore ? <Button size="small" onClick={state.showMore}>{labels.showMore(formatCount(nextBatch))}</Button> : null}
        {state.viewMode === 'graph' && state.drawn.hiddenCount > 0 ? <Button size="small" type="link" onClick={() => state.setViewMode('list')}>{labels.viewList}</Button> : null}
        {notice ? <span className="lari-graph-explorer__notice">{notice}</span> : null}
        <span className="lari-graph-sr-only">{selectedNode ? labels.selected(selectedNode.label) : ''}</span>
      </div>
    </div>
  );
}
