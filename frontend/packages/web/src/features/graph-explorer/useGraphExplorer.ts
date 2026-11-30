import { useCallback, useMemo, useState } from 'react';
import {
  GRAPH_DEFAULT_NODE_LIMIT,
  GRAPH_HARD_NODE_LIMIT,
  GRAPH_NODE_LIMIT_STEP,
  activeFilterCount,
  capGraph,
  edgeKindCounts,
  filterGraph,
  indexGraph,
  legendEntries,
  nodeKindCounts,
  sanitizeGraph,
  type GraphCapResult,
  type GraphIndex,
} from './model';
import { resolveEdgeStyles, resolveKindStyles } from './palette';
import {
  EMPTY_GRAPH_FILTERS,
  type GraphEdge,
  type GraphEdgeStyle,
  type GraphFilters,
  type GraphKindDefinitions,
  type GraphKindStyle,
  type GraphLayoutMode,
  type GraphLegendEntry,
  type GraphModel,
  type GraphNode,
  type GraphSelection,
  type GraphView,
  type GraphViewMode,
} from './types';

export interface UseGraphExplorerOptions<N, E> {
  /** Names and pins for the node kinds (`{ Person: { label: 'People', slot: 0 } }`). Kinds without a definition are assigned. */
  kinds?: GraphKindDefinitions;
  /** Names and line patterns for the edge kinds. */
  edgeKinds?: GraphKindDefinitions;
  /** Host filters on top of the neutral ones. Pass a stable function (`useCallback`), a new one re-filters the graph. */
  nodePredicate?: (node: GraphNode<N>) => boolean;
  edgePredicate?: (edge: GraphEdge<E>) => boolean;
  /** How many host filters are active, added to the badge of the Filters button. */
  extraFilterCount?: number;
  initialView?: GraphViewMode;
  initialLayout?: GraphLayoutMode;
  /** Nodes drawn before "Show more". Defaults to {@link GRAPH_DEFAULT_NODE_LIMIT}. */
  nodeLimit?: number;
  /** Controlled selection; omit it to let the hook keep the selection. */
  selection?: GraphSelection | null;
  onSelectionChange?: (selection: GraphSelection | null) => void;
}

export interface GraphExplorerState<N, E> {
  /** The model without duplicate ids and dangling edges. */
  nodes: GraphNode<N>[];
  edges: GraphEdge<E>[];
  droppedEdges: number;
  index: GraphIndex<N, E>;
  nodeStyles: ReadonlyMap<string, GraphKindStyle>;
  edgeStyles: ReadonlyMap<string, GraphEdgeStyle>;

  filters: GraphFilters;
  setSearch: (search: string) => void;
  toggleNodeKind: (kind: string) => void;
  showOnlyNodeKind: (kind: string) => void;
  toggleEdgeKind: (kind: string) => void;
  setMinWeight: (weight: number) => void;
  resetFilters: () => void;
  /** Hidden kinds + minimum weight + host filters; the number on the Filters button. */
  filterCount: number;
  /** The largest node weight, for the minimum-weight slider (0 when no node has a weight). */
  maxWeight: number;

  /** The model after the filters (all nodes, not capped): the list view and the counts read this. */
  view: GraphView<N, E>;
  /** What the canvas draws: the view capped at `limit` nodes. */
  drawn: GraphCapResult<N, E>;
  legend: GraphLegendEntry[];
  edgeLegend: { kind: string; label: string; count: number; hidden: boolean; style: GraphEdgeStyle }[];
  limit: number;
  canShowMore: boolean;
  showMore: () => void;

  selection: GraphSelection | null;
  select: (selection: GraphSelection | null) => void;
  clearSelection: () => void;

  viewMode: GraphViewMode;
  setViewMode: (mode: GraphViewMode) => void;
  layout: GraphLayoutMode;
  setLayout: (mode: GraphLayoutMode) => void;
}

/**
 * The state of a graph explorer: the filters, the selection, the view and layout, the node cap and everything derived from them (the
 * styles of the kinds, the filtered view, the legend with its counts, the capped drawing). Pure React state over the pure functions of
 * `model.ts`, so a screen can use the shared components as they are or compose its own around this hook.
 */
export function useGraphExplorer<N = unknown, E = unknown>(model: GraphModel<N, E>, options: UseGraphExplorerOptions<N, E> = {}): GraphExplorerState<N, E> {
  const { kinds, edgeKinds, nodePredicate, edgePredicate, extraFilterCount = 0, initialView = 'graph', initialLayout = 'force', nodeLimit = GRAPH_DEFAULT_NODE_LIMIT } = options;
  const [filters, setFilters] = useState<GraphFilters>(EMPTY_GRAPH_FILTERS);
  const [ownSelection, setOwnSelection] = useState<GraphSelection | null>(null);
  const [viewMode, setViewMode] = useState<GraphViewMode>(initialView);
  const [layout, setLayout] = useState<GraphLayoutMode>(initialLayout);
  const [extraNodes, setExtraNodes] = useState(0);

  const sanitized = useMemo(() => sanitizeGraph(model), [model]);
  const index = useMemo(() => indexGraph(sanitized.nodes, sanitized.edges), [sanitized]);

  // The styles come from the whole model, so a kind keeps its colour while the filters change.
  const nodeStyles = useMemo(() => resolveKindStyles(nodeKindCounts(sanitized.nodes).map((entry) => entry.kind), kinds), [sanitized.nodes, kinds]);
  const edgeStyles = useMemo(() => resolveEdgeStyles(edgeKindCounts(sanitized.edges).map((entry) => entry.kind), edgeKinds), [sanitized.edges, edgeKinds]);

  const filterOptions = useMemo(() => ({ nodePredicate, edgePredicate }), [nodePredicate, edgePredicate]);
  const view = useMemo(() => filterGraph(sanitized.nodes, sanitized.edges, filters, filterOptions), [sanitized, filters, filterOptions]);
  const legend = useMemo(() => legendEntries(sanitized.nodes, sanitized.edges, filters, nodeStyles, filterOptions), [sanitized, filters, nodeStyles, filterOptions]);
  const edgeLegend = useMemo(() => {
    const counted = filterGraph(sanitized.nodes, sanitized.edges, { ...filters, hiddenEdgeKinds: [] }, filterOptions);
    const counts = new Map(edgeKindCounts(counted.edges).map((entry) => [entry.kind, entry.count] as const));
    const hidden = new Set(filters.hiddenEdgeKinds);
    return Array.from(edgeStyles.values()).map((style) => ({ kind: style.kind, label: style.label, count: counts.get(style.kind) ?? 0, hidden: hidden.has(style.kind), style }))
      .sort((a, b) => b.count - a.count || a.label.localeCompare(b.label));
  }, [sanitized, filters, edgeStyles, filterOptions]);

  const maxWeight = useMemo(() => sanitized.nodes.reduce((largest, node) => Math.max(largest, node.weight ?? 0), 0), [sanitized.nodes]);

  const selection = options.selection !== undefined ? options.selection : ownSelection;
  const effectiveSelection = useMemo<GraphSelection | null>(() => {
    if (!selection) return null;
    if (selection.type === 'node') return view.nodes.some((node) => node.id === selection.id) ? selection : null;
    return view.edges.some((edge) => edge.id === selection.id) ? selection : null;
  }, [selection, view]);

  const limit = Math.min(GRAPH_HARD_NODE_LIMIT, nodeLimit + extraNodes);
  const forced = useMemo(() => {
    const ids = new Set<string>();
    if (effectiveSelection?.type === 'node') ids.add(effectiveSelection.id);
    if (effectiveSelection?.type === 'edge') {
      const edge = index.edgeById.get(effectiveSelection.id);
      if (edge) { ids.add(edge.source); ids.add(edge.target); }
    }
    return ids;
  }, [effectiveSelection, index]);
  const drawn = useMemo(() => capGraph(view, limit, index.degree, forced), [view, limit, index, forced]);
  const canShowMore = drawn.hiddenCount > 0 && limit < GRAPH_HARD_NODE_LIMIT;

  const select = useCallback((next: GraphSelection | null) => {
    setOwnSelection(next);
    options.onSelectionChange?.(next);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [options.onSelectionChange]);

  const toggle = (list: readonly string[], value: string) => (list.includes(value) ? list.filter((item) => item !== value) : [...list, value]);

  return {
    nodes: sanitized.nodes,
    edges: sanitized.edges,
    droppedEdges: sanitized.droppedEdges,
    index,
    nodeStyles,
    edgeStyles,
    filters,
    setSearch: (search) => setFilters((current) => ({ ...current, search })),
    toggleNodeKind: (kind) => setFilters((current) => ({ ...current, hiddenNodeKinds: toggle(current.hiddenNodeKinds, kind) })),
    showOnlyNodeKind: (kind) => setFilters((current) => ({ ...current, hiddenNodeKinds: Array.from(nodeStyles.keys()).filter((other) => other !== kind) })),
    toggleEdgeKind: (kind) => setFilters((current) => ({ ...current, hiddenEdgeKinds: toggle(current.hiddenEdgeKinds, kind) })),
    setMinWeight: (weight) => setFilters((current) => ({ ...current, minWeight: weight })),
    resetFilters: () => setFilters(EMPTY_GRAPH_FILTERS),
    filterCount: activeFilterCount(filters, extraFilterCount),
    maxWeight,
    view,
    drawn,
    legend,
    edgeLegend,
    limit,
    canShowMore,
    showMore: () => setExtraNodes((current) => current + GRAPH_NODE_LIMIT_STEP),
    selection: effectiveSelection,
    select,
    clearSelection: () => select(null),
    viewMode,
    setViewMode,
    layout,
    setLayout,
  };
}
