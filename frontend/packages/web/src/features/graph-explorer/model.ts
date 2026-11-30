import {
  GRAPH_DEFAULT_EDGE_KIND,
  type GraphConnection,
  type GraphEdge,
  type GraphFilters,
  type GraphKindStyle,
  type GraphLegendEntry,
  type GraphModel,
  type GraphNode,
  type GraphView,
} from './types';

/** Nodes the canvas draws before "Show more"; the list view is not capped. */
export const GRAPH_DEFAULT_NODE_LIMIT = 120;
/** Nodes added by one "Show more". */
export const GRAPH_NODE_LIMIT_STEP = 80;
/** The canvas never draws more than this: past it the readable answer is a filter or the list. */
export const GRAPH_HARD_NODE_LIMIT = 400;

export const edgeKindOf = (edge: Pick<GraphEdge, 'kind'>): string => edge.kind || GRAPH_DEFAULT_EDGE_KIND;

/** Lower case without accents, so "Joao" finds "João". */
export function normalizeText(value: string): string {
  return value.normalize('NFD').replace(/\p{M}/gu, '').toLowerCase().trim();
}

export function matchesSearch(node: Pick<GraphNode, 'label' | 'description'>, query: string): boolean {
  const needle = normalizeText(query);
  if (!needle) return true;
  return normalizeText(node.label).includes(needle) || (node.description ? normalizeText(node.description).includes(needle) : false);
}

/** The model without duplicate ids and without edges that point at a node the model does not have. */
export function sanitizeGraph<N, E>(model: GraphModel<N, E>): { nodes: GraphNode<N>[]; edges: GraphEdge<E>[]; droppedEdges: number } {
  const nodes: GraphNode<N>[] = [];
  const ids = new Set<string>();
  for (const node of model.nodes) {
    if (ids.has(node.id)) continue;
    ids.add(node.id);
    nodes.push(node);
  }
  const edges: GraphEdge<E>[] = [];
  const edgeIds = new Set<string>();
  let droppedEdges = 0;
  for (const edge of model.edges) {
    if (edgeIds.has(edge.id) || !ids.has(edge.source) || !ids.has(edge.target)) {
      droppedEdges += 1;
      continue;
    }
    edgeIds.add(edge.id);
    edges.push(edge);
  }
  return { nodes, edges, droppedEdges };
}

export interface GraphIndex<N = unknown, E = unknown> {
  nodeById: ReadonlyMap<string, GraphNode<N>>;
  edgeById: ReadonlyMap<string, GraphEdge<E>>;
  /** The edges that touch a node (either end). */
  edgesOf: ReadonlyMap<string, GraphEdge<E>[]>;
  /** The number of edges that touch a node (a self-loop counts once). */
  degree: ReadonlyMap<string, number>;
}

export function indexGraph<N, E>(nodes: readonly GraphNode<N>[], edges: readonly GraphEdge<E>[]): GraphIndex<N, E> {
  const nodeById = new Map(nodes.map((node) => [node.id, node] as const));
  const edgeById = new Map(edges.map((edge) => [edge.id, edge] as const));
  const edgesOf = new Map<string, GraphEdge<E>[]>(nodes.map((node) => [node.id, []] as const));
  for (const edge of edges) {
    edgesOf.get(edge.source)?.push(edge);
    if (edge.target !== edge.source) edgesOf.get(edge.target)?.push(edge);
  }
  const degree = new Map(Array.from(edgesOf, ([id, list]) => [id, list.length] as const));
  return { nodeById, edgeById, edgesOf, degree };
}

/** The connections of a node: the other end of each edge, with the direction. Edges to the node itself are left out. */
export function connectionsOf<N, E>(index: GraphIndex<N, E>, nodeId: string): GraphConnection<N, E>[] {
  const result: GraphConnection<N, E>[] = [];
  for (const edge of index.edgesOf.get(nodeId) ?? []) {
    if (edge.source === edge.target) continue;
    const otherId = edge.source === nodeId ? edge.target : edge.source;
    const node = index.nodeById.get(otherId);
    if (node) result.push({ edge, node, direction: edge.source === nodeId ? 'out' : 'in' });
  }
  return result;
}

/** The node and everything one edge away from it. */
export function neighbourhoodOf<N, E>(index: GraphIndex<N, E>, nodeId: string): { nodeIds: Set<string>; edgeIds: Set<string> } {
  const nodeIds = new Set<string>([nodeId]);
  const edgeIds = new Set<string>();
  for (const edge of index.edgesOf.get(nodeId) ?? []) {
    edgeIds.add(edge.id);
    nodeIds.add(edge.source);
    nodeIds.add(edge.target);
  }
  return { nodeIds, edgeIds };
}

/** The distinct kinds with their node counts, the commonest first (ties by name). */
export function nodeKindCounts(nodes: readonly Pick<GraphNode, 'kind'>[]): { kind: string; count: number }[] {
  const counts = new Map<string, number>();
  for (const node of nodes) counts.set(node.kind, (counts.get(node.kind) ?? 0) + 1);
  return Array.from(counts, ([kind, count]) => ({ kind, count })).sort((a, b) => b.count - a.count || a.kind.localeCompare(b.kind));
}

export function edgeKindCounts(edges: readonly Pick<GraphEdge, 'kind'>[]): { kind: string; count: number }[] {
  const counts = new Map<string, number>();
  for (const edge of edges) counts.set(edgeKindOf(edge), (counts.get(edgeKindOf(edge)) ?? 0) + 1);
  return Array.from(counts, ([kind, count]) => ({ kind, count })).sort((a, b) => b.count - a.count || a.kind.localeCompare(b.kind));
}

export interface GraphFilterOptions<N, E> {
  /** A host filter on top of the neutral ones (user, agent, date range, confidence...). Return false to leave a node out. */
  nodePredicate?: (node: GraphNode<N>) => boolean;
  edgePredicate?: (edge: GraphEdge<E>) => boolean;
  /** Counting for the legend: apply every filter except the hidden node kinds, so a hidden kind still shows its count. */
  ignoreHiddenNodeKinds?: boolean;
}

/**
 * Applies the filters. A node stays when its kind is not hidden, it reaches the minimum weight and the host predicate keeps it. A
 * search keeps the nodes that match and, as context, their direct neighbours among the nodes that passed the other filters; the
 * result lists the matches in `matchedIds`. An edge stays when both ends stay, its kind is not hidden and the host predicate keeps it.
 */
export function filterGraph<N, E>(
  nodes: readonly GraphNode<N>[],
  edges: readonly GraphEdge<E>[],
  filters: GraphFilters,
  options: GraphFilterOptions<N, E> = {},
): GraphView<N, E> {
  const hiddenNodeKinds = options.ignoreHiddenNodeKinds ? new Set<string>() : new Set(filters.hiddenNodeKinds);
  const hiddenEdgeKinds = new Set(filters.hiddenEdgeKinds);
  const passing = nodes.filter((node) => (
    !hiddenNodeKinds.has(node.kind)
    && (filters.minWeight <= 0 || node.weight === undefined || node.weight >= filters.minWeight)
    && (!options.nodePredicate || options.nodePredicate(node))
  ));
  const passingIds = new Set(passing.map((node) => node.id));
  const keptEdges = edges.filter((edge) => (
    passingIds.has(edge.source) && passingIds.has(edge.target)
    && !hiddenEdgeKinds.has(edgeKindOf(edge))
    && (!options.edgePredicate || options.edgePredicate(edge))
  ));
  const query = filters.search.trim();
  if (!query) return { nodes: passing, edges: keptEdges, matchedIds: null };

  const matched = new Set(passing.filter((node) => matchesSearch(node, query)).map((node) => node.id));
  const visible = new Set(matched);
  for (const edge of keptEdges) {
    if (matched.has(edge.source)) visible.add(edge.target);
    if (matched.has(edge.target)) visible.add(edge.source);
  }
  return {
    nodes: passing.filter((node) => visible.has(node.id)),
    edges: keptEdges.filter((edge) => visible.has(edge.source) && visible.has(edge.target)),
    matchedIds: matched,
  };
}

/** The legend: one entry per node kind with the number of nodes of that kind that pass the other filters. */
export function legendEntries<N, E>(
  nodes: readonly GraphNode<N>[],
  edges: readonly GraphEdge<E>[],
  filters: GraphFilters,
  styles: ReadonlyMap<string, GraphKindStyle>,
  options: GraphFilterOptions<N, E> = {},
): GraphLegendEntry[] {
  const counted = filterGraph(nodes, edges, filters, { ...options, ignoreHiddenNodeKinds: true });
  const visibleNodes = counted.matchedIds ? counted.nodes.filter((node) => counted.matchedIds!.has(node.id)) : counted.nodes;
  const hidden = new Set(filters.hiddenNodeKinds);
  const counts = new Map(nodeKindCounts(visibleNodes).map(({ kind, count }) => [kind, count] as const));
  return Array.from(styles.values())
    .map((style) => ({ kind: style.kind, label: style.label, count: counts.get(style.kind) ?? 0, hidden: hidden.has(style.kind), style }))
    .sort((a, b) => b.count - a.count || a.label.localeCompare(b.label));
}

export interface GraphCapResult<N, E> {
  nodes: GraphNode<N>[];
  edges: GraphEdge<E>[];
  /** Nodes of the view that were left out of the drawing. */
  hiddenCount: number;
  total: number;
}

/**
 * Keeps at most `limit` nodes: the forced ones (the selection), then the search matches, then the nodes with the most weight and links. The
 * edges between the kept nodes stay. Deterministic: ties break on the label and the id.
 */
export function capGraph<N, E>(
  view: GraphView<N, E>,
  limit: number,
  degree: ReadonlyMap<string, number>,
  forceIds: ReadonlySet<string> = new Set(),
): GraphCapResult<N, E> {
  const total = view.nodes.length;
  if (total <= limit) return { nodes: view.nodes, edges: view.edges, hiddenCount: 0, total };
  const rank = (node: GraphNode<N>) => (forceIds.has(node.id) ? 2 : view.matchedIds?.has(node.id) ? 1 : 0);
  // Weight and connectivity count the same, so the drawing keeps hubs and the links between them instead of isolated heavy nodes.
  let maxWeight = 0;
  let maxDegree = 0;
  for (const node of view.nodes) {
    maxWeight = Math.max(maxWeight, node.weight ?? 0);
    maxDegree = Math.max(maxDegree, degree.get(node.id) ?? 0);
  }
  const score = (node: GraphNode<N>) => (maxWeight > 0 ? (node.weight ?? 0) / maxWeight : 0) + (maxDegree > 0 ? (degree.get(node.id) ?? 0) / maxDegree : 0);
  const kept = [...view.nodes]
    .sort((a, b) => rank(b) - rank(a) || score(b) - score(a) || a.label.localeCompare(b.label) || a.id.localeCompare(b.id))
    .slice(0, limit);
  const ids = new Set(kept.map((node) => node.id));
  return {
    nodes: view.nodes.filter((node) => ids.has(node.id)),
    edges: view.edges.filter((edge) => ids.has(edge.source) && ids.has(edge.target)),
    hiddenCount: total - kept.length,
    total,
  };
}

export const GRAPH_NODE_MIN_RADIUS = 7;
export const GRAPH_NODE_MAX_RADIUS = 19;

/** A function from a node to its radius: by size or weight when any node has one, else by degree; square-root scaled between the min and max. */
export function nodeRadiusScale(nodes: readonly GraphNode[], degree: ReadonlyMap<string, number>): (node: GraphNode) => number {
  const sizeOf = (node: GraphNode) => node.size ?? node.weight;
  const useWeight = nodes.some((node) => typeof sizeOf(node) === 'number' && (sizeOf(node) as number) > 0);
  const valueOf = (node: GraphNode) => (useWeight ? Math.max(0, sizeOf(node) ?? 0) : degree.get(node.id) ?? 0);
  const max = nodes.reduce((largest, node) => Math.max(largest, valueOf(node)), 0);
  return (node) => {
    if (max <= 0) return (GRAPH_NODE_MIN_RADIUS + GRAPH_NODE_MAX_RADIUS) / 2 - 2;
    const share = Math.sqrt(valueOf(node) / max);
    return Math.round((GRAPH_NODE_MIN_RADIUS + (GRAPH_NODE_MAX_RADIUS - GRAPH_NODE_MIN_RADIUS) * share) * 10) / 10;
  };
}

/** A label cut to `max` characters with an ellipsis. */
export function clipLabel(label: string, max: number): string {
  return label.length <= max ? label : `${label.slice(0, Math.max(1, max - 1)).trimEnd()}…`;
}

/** The number of filters that differ from "show everything": hidden kinds, the minimum weight and the host's own count. */
export function activeFilterCount(filters: GraphFilters, extra = 0): number {
  return filters.hiddenNodeKinds.length + filters.hiddenEdgeKinds.length + (filters.minWeight > 0 ? 1 : 0) + extra;
}
