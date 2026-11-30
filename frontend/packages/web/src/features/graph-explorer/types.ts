import type { ReactNode } from 'react';

/**
 * The neutral graph model of the graph explorer. A screen maps its own data (RAG entities, memory facts, anything else) to these
 * two shapes and keeps what is specific to it in `meta`; nothing in this module knows a domain.
 */
export interface GraphNode<TMeta = unknown> {
  /** Unique in the model. */
  id: string;
  /** What is drawn on the node and listed in the table. Long labels are cut on the canvas and complete everywhere else. */
  label: string;
  /** The node type (entity type, memory type, document...). Drives the colour, the shape and the legend. */
  kind: string;
  /** How much the node matters (mentions, confidence, chunks). Sizes the node; without any weight the degree is used. */
  weight?: number;
  /** Overrides the weight for the drawn size only (a hub that should read larger than its neighbours without claiming their weight). */
  size?: number;
  /** A short second line for the list and the detail panel. */
  description?: string;
  /** Domain data, handed back untouched to the host's detail renderers. */
  meta?: TMeta;
}

export interface GraphEdge<TMeta = unknown> {
  /** Unique in the model. */
  id: string;
  source: string;
  target: string;
  /** The relation type. Drives the line pattern and the relation filter. Defaults to {@link GRAPH_DEFAULT_EDGE_KIND}. */
  kind?: string;
  /** The text of the relation ("works at"); shown when the edge is hovered or selected, and in the relations list. */
  label?: string;
  /** Line thickness. */
  weight?: number;
  /** False draws a plain line without an arrow. Defaults to true. */
  directed?: boolean;
  meta?: TMeta;
}

export interface GraphModel<TNodeMeta = unknown, TEdgeMeta = unknown> {
  nodes: readonly GraphNode<TNodeMeta>[];
  edges: readonly GraphEdge<TEdgeMeta>[];
}

export const GRAPH_DEFAULT_EDGE_KIND = 'related';

export type GraphShape = 'circle' | 'square' | 'diamond' | 'triangle' | 'hexagon' | 'pentagon' | 'cross' | 'star';

/** How a node kind or an edge kind is named and drawn. Everything is optional: a kind without a definition is assigned automatically. */
export interface GraphKindDefinition {
  /** The name shown in the legend and the filters; defaults to the kind itself. */
  label?: string;
  /** Pins the colour slot (0 to 7) of a node kind, or the line pattern (0 to 3) of an edge kind. */
  slot?: number;
  /** Pins the shape (node kinds only). */
  shape?: GraphShape;
}

export type GraphKindDefinitions = Readonly<Record<string, GraphKindDefinition>>;

/** The resolved look of one node kind. */
export interface GraphKindStyle {
  kind: string;
  label: string;
  /** Colour slot 0 to 7 (CSS `data-slot`). */
  slot: number;
  /** 0 for the first use of the slot; 1 and up draw a hollow variant so a ninth kind is still told apart without colour. */
  variant: number;
  shape: GraphShape;
}

/** The resolved look of one edge kind. */
export interface GraphEdgeStyle {
  kind: string;
  label: string;
  /** Line pattern 0 to 3 (solid, dashed, dotted, dash-dot). */
  pattern: number;
}

export type GraphSelection = { type: 'node'; id: string } | { type: 'edge'; id: string };

export type GraphViewMode = 'graph' | 'list';
export type GraphLayoutMode = 'force' | 'clusters';

export interface GraphFilters {
  /** Free text matched against label and description, ignoring case and accents. */
  search: string;
  hiddenNodeKinds: readonly string[];
  hiddenEdgeKinds: readonly string[];
  /** Nodes lighter than this are left out; a node without a weight is kept. 0 keeps all. */
  minWeight: number;
}

export const EMPTY_GRAPH_FILTERS: GraphFilters = { search: '', hiddenNodeKinds: [], hiddenEdgeKinds: [], minWeight: 0 };

/** The model after the filters: what the canvas and the list draw. */
export interface GraphView<TNodeMeta = unknown, TEdgeMeta = unknown> {
  nodes: GraphNode<TNodeMeta>[];
  edges: GraphEdge<TEdgeMeta>[];
  /** With a search: the ids that match it (the other nodes are kept only as context, so the matches keep their links). Null without one. */
  matchedIds: ReadonlySet<string> | null;
}

export interface GraphLegendEntry {
  kind: string;
  label: string;
  count: number;
  hidden: boolean;
  style: GraphKindStyle;
}

export interface GraphDetailProperty {
  label: string;
  value: ReactNode;
}

export interface GraphDetailSectionContent {
  key: string;
  title: string;
  content: ReactNode;
}

/** What a host adds to the detail panel of a node or an edge. The panel itself adds the kind, the weight and the connections. */
export interface GraphDetailContent {
  subtitle?: ReactNode;
  properties?: GraphDetailProperty[];
  /** Extra sections, for example the evidence quote or the source snippet. */
  sections?: GraphDetailSectionContent[];
  /** Buttons at the foot of the panel. */
  actions?: ReactNode;
}

export interface GraphConnection<TNodeMeta = unknown, TEdgeMeta = unknown> {
  edge: GraphEdge<TEdgeMeta>;
  node: GraphNode<TNodeMeta>;
  /** `out` when the selected node is the source. */
  direction: 'out' | 'in';
}
