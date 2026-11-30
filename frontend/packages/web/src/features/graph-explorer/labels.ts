/**
 * Every text the shared graph components show. The defaults are English; a host overrides what it needs (a Portuguese screen passes
 * its own strings, a memory screen renames "node" to "memory"). Counts arrive already formatted by the host's number formatter.
 */
export interface GraphExplorerLabels {
  search: string;
  searchPlaceholder: string;
  filters: string;
  filtersTitle: string;
  nodeTypes: string;
  relationTypes: string;
  minimumWeight: string;
  resetFilters: string;
  viewGraph: string;
  viewList: string;
  viewSwitch: string;
  layoutSwitch: string;
  layoutForce: string;
  layoutClusters: string;
  zoomIn: string;
  zoomOut: string;
  fit: string;
  legend: string;
  legendHint: string;
  nodesTab: string;
  relationsTab: string;
  colName: string;
  colType: string;
  colConnections: string;
  colWeight: string;
  colFrom: string;
  colRelation: string;
  colTo: string;
  canvasLabel: string;
  canvasHelp: string;
  noMatches: string;
  noMatchesHint: string;
  loading: string;
  close: string;
  properties: string;
  propType: string;
  propWeight: string;
  propConnections: string;
  connections: string;
  connectionsNone: string;
  outgoing: string;
  incoming: string;
  relationFrom: string;
  relationTo: string;
  showMore: (next: string) => string;
  showAllConnections: (count: string) => string;
  showing: (shown: string, total: string) => string;
  moreInList: (hidden: string) => string;
  selected: (label: string) => string;
  nodeAria: (label: string, kind: string, connections: number) => string;
  nodeCount: (count: number, formatted: string) => string;
  relationCount: (count: number, formatted: string) => string;
}

export const DEFAULT_GRAPH_LABELS: GraphExplorerLabels = {
  search: 'Search the graph',
  searchPlaceholder: 'Search by name',
  filters: 'Filters',
  filtersTitle: 'Filter the graph',
  nodeTypes: 'Types',
  relationTypes: 'Relations',
  minimumWeight: 'Minimum weight',
  resetFilters: 'Reset filters',
  viewGraph: 'Graph',
  viewList: 'List',
  viewSwitch: 'View',
  layoutSwitch: 'Layout',
  layoutForce: 'Connected',
  layoutClusters: 'By type',
  zoomIn: 'Zoom in',
  zoomOut: 'Zoom out',
  fit: 'Fit to view',
  legend: 'Types in the graph',
  legendHint: 'Select a type to show or hide it.',
  nodesTab: 'Nodes',
  relationsTab: 'Relations',
  colName: 'Name',
  colType: 'Type',
  colConnections: 'Links',
  colWeight: 'Weight',
  colFrom: 'From',
  colRelation: 'Relation',
  colTo: 'To',
  canvasLabel: 'Graph',
  canvasHelp: 'Arrow keys move between nodes, Enter selects one, Escape clears the selection, plus and minus zoom, zero fits the view. The List view shows the same data as a table.',
  noMatches: 'Nothing matches these filters',
  noMatchesHint: 'Change the search or reset the filters to see the graph again.',
  loading: 'Loading the graph',
  close: 'Close details',
  properties: 'Properties',
  propType: 'Type',
  propWeight: 'Weight',
  propConnections: 'Connections',
  connections: 'Connected to',
  connectionsNone: 'No connections in the current view.',
  outgoing: 'to',
  incoming: 'from',
  relationFrom: 'From',
  relationTo: 'To',
  showMore: (next) => `Show ${next} more`,
  showAllConnections: (count) => `Show all ${count}`,
  showing: (shown, total) => `Showing the ${shown} largest of ${total} nodes.`,
  moreInList: (hidden) => `${hidden} more are in the list view.`,
  selected: (label) => `${label} selected`,
  nodeAria: (label, kind, connections) => `${label}, ${kind}, ${connections} ${connections === 1 ? 'connection' : 'connections'}`,
  nodeCount: (count, formatted) => `${formatted} ${count === 1 ? 'node' : 'nodes'}`,
  relationCount: (count, formatted) => `${formatted} ${count === 1 ? 'relation' : 'relations'}`,
};

export function resolveGraphLabels(overrides?: Partial<GraphExplorerLabels>): GraphExplorerLabels {
  return overrides ? { ...DEFAULT_GRAPH_LABELS, ...overrides } : DEFAULT_GRAPH_LABELS;
}
