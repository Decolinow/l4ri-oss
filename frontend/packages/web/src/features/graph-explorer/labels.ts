import { msg, t, tn } from '../../i18n';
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
  search: msg('Search the graph'),
  searchPlaceholder: msg('Search by name'),
  filters: msg('Filters'),
  filtersTitle: msg('Filter the graph'),
  nodeTypes: msg('Types'),
  relationTypes: msg('Relations'),
  minimumWeight: msg('Minimum weight'),
  resetFilters: msg('Reset filters'),
  viewGraph: msg('Graph'),
  viewList: msg('List'),
  viewSwitch: msg('View'),
  layoutSwitch: msg('Layout'),
  layoutForce: msg('Connected'),
  layoutClusters: msg('By type'),
  zoomIn: msg('Zoom in'),
  zoomOut: msg('Zoom out'),
  fit: msg('Fit to view'),
  legend: msg('Types in the graph'),
  legendHint: msg('Select a type to show or hide it.'),
  nodesTab: msg('Nodes'),
  relationsTab: msg('Relations'),
  colName: msg('Name'),
  colType: msg('Type'),
  colConnections: msg('Links'),
  colWeight: msg('Weight'),
  colFrom: msg('From'),
  colRelation: msg('Relation'),
  colTo: msg('To'),
  canvasLabel: msg('Graph'),
  canvasHelp: msg('Arrow keys move between nodes, Enter selects one, Escape clears the selection, plus and minus zoom, zero fits the view. The List view shows the same data as a table.'),
  noMatches: msg('Nothing matches these filters'),
  noMatchesHint: msg('Change the search or reset the filters to see the graph again.'),
  loading: msg('Loading the graph'),
  close: msg('Close details'),
  properties: msg('Properties'),
  propType: msg('Type'),
  propWeight: msg('Weight'),
  propConnections: msg('Connections'),
  connections: msg('Connected to'),
  connectionsNone: msg('No connections in the current view.'),
  outgoing: msg('to'),
  incoming: msg('from'),
  relationFrom: msg('From'),
  relationTo: msg('To'),
  showMore: (next) => t('Show {count} more', { count: next }),
  showAllConnections: (count) => t('Show all {count}', { count }),
  showing: (shown, total) => t('Showing the {shown} largest of {total} nodes.', { shown, total }),
  moreInList: (hidden) => t('{hidden} more are in the list view.', { hidden }),
  selected: (label) => t('{label} selected', { label }),
  nodeAria: (label, kind, connections) => tn(connections, '{label}, {kind}, {count} connection', '{label}, {kind}, {count} connections', { label, kind, count: connections }),
  nodeCount: (count, formatted) => tn(count, '{count} node', '{count} nodes', { count: formatted }),
  relationCount: (count, formatted) => tn(count, '{count} relation', '{count} relations', { count: formatted }),
};

export function resolveGraphLabels(overrides?: Partial<GraphExplorerLabels>): GraphExplorerLabels {
  // The default words are translated at call time; the host's own texts are taken as given.
  const defaults = Object.fromEntries(Object.entries(DEFAULT_GRAPH_LABELS)
    .map(([key, value]) => [key, typeof value === 'string' ? t(value) : value])) as unknown as GraphExplorerLabels;
  return overrides ? { ...defaults, ...overrides } : defaults;
}
