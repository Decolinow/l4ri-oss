/**
 * The graph explorer: a domain-neutral graph screen kit (canvas, legend, filters, detail panel, list view and the state behind them).
 * A screen maps its data to a `GraphModel` and renders `GraphExplorer`, or composes the parts around `useGraphExplorer`.
 * The contract and the patterns are in docs/frontend/graph-explorer.md.
 */
import './graphExplorer.css';

export { GraphExplorer } from './GraphExplorer';
export type { GraphExplorerProps, GraphNodeDetailContext, GraphEdgeDetailContext } from './GraphExplorer';
export { GraphCanvas } from './GraphCanvas';
export type { GraphCanvasHandle, GraphCanvasProps } from './GraphCanvas';
export { GraphLegend, GraphKindSwatch, GraphEdgeSample } from './GraphLegend';
export type { GraphLegendProps } from './GraphLegend';
export { GraphToolbar, GraphFilterPanel } from './GraphToolbar';
export type { GraphToolbarProps, GraphFilterPopoverProps } from './GraphToolbar';
export { GraphDetailPanel, GraphDetailSection } from './GraphDetailPanel';
export type { GraphDetailPanelProps, GraphDetailSectionProps } from './GraphDetailPanel';
export { GraphListView } from './GraphListView';
export type { GraphListViewProps } from './GraphListView';
export { useGraphExplorer } from './useGraphExplorer';
export type { GraphExplorerState, UseGraphExplorerOptions } from './useGraphExplorer';
export { DEFAULT_GRAPH_LABELS, resolveGraphLabels } from './labels';
export type { GraphExplorerLabels } from './labels';
export {
  GRAPH_DEFAULT_NODE_LIMIT, GRAPH_HARD_NODE_LIMIT, GRAPH_NODE_LIMIT_STEP,
  activeFilterCount, capGraph, clipLabel, connectionsOf, edgeKindCounts, edgeKindOf, filterGraph, indexGraph, legendEntries, matchesSearch,
  neighbourhoodOf, nodeKindCounts, nodeRadiusScale, normalizeText, sanitizeGraph,
} from './model';
export type { GraphCapResult, GraphFilterOptions, GraphIndex } from './model';
export { GRAPH_SHAPES, GRAPH_SLOT_COUNT, resolveEdgeStyles, resolveKindStyles, shapePath } from './palette';
export { edgeGeometry, fitViewport, layoutGraph, nearestInDirection, pickVisibleLabels, zoomAt } from './layout';
export type { LabelCandidate, Point, Viewport } from './layout';
export { EMPTY_GRAPH_FILTERS, GRAPH_DEFAULT_EDGE_KIND } from './types';
export type {
  GraphConnection, GraphDetailContent, GraphDetailProperty, GraphDetailSectionContent, GraphEdge, GraphEdgeStyle, GraphFilters, GraphKindDefinition,
  GraphKindDefinitions, GraphKindStyle, GraphLayoutMode, GraphLegendEntry, GraphModel, GraphNode, GraphSelection, GraphShape, GraphView, GraphViewMode,
} from './types';
