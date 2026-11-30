import { describe, expect, test } from 'vitest';
import { clipLabel, entityRadius, layoutGraph } from '../../../../dist/features/admin-memory-policy/graph/memoryGraphLayout.js';
import { graphQuery } from '../../../../dist/features/admin-memory-policy/graph/memoryGraphApi.js';
import { DEFAULT_MEMORY_GRAPH_FILTERS } from '../../../../dist/features/admin-memory-policy/graph/memoryGraphTypes.js';

const nodes = [
  { id: 'user', kind: 'user', label: 'You' },
  { id: 'e1', kind: 'entity', label: 'Lisbon', type: 'place', mentions: 3 },
  { id: 'e2', kind: 'entity', label: 'Ana', type: 'person', mentions: 1 },
  { id: 'e3', kind: 'entity', label: 'Acme', type: 'organization', mentions: 2 },
];
const edges = [
  { id: 'r1', source: 'user', target: 'e1', kind: 'relation', type: 'lives_in' },
  { id: 'r2', source: 'e2', target: 'e3', kind: 'relation', type: 'works_at', polarity: 'negated' },
  { id: 'dangling', source: 'e2', target: 'missing', kind: 'relation' },
];

describe('layoutGraph', () => {
  test('gives the same positions for the same input', () => {
    const first = layoutGraph(nodes, edges, { width: 900, height: 560 });
    const second = layoutGraph([...nodes].reverse(), edges, { width: 900, height: 560 });
    expect(second.nodes.map((n) => [n.id, n.x, n.y])).toEqual(first.nodes.map((n) => [n.id, n.x, n.y]));
  });

  test('keeps every node inside the frame, pins the user to the centre and drops edges to unknown nodes', () => {
    const layout = layoutGraph(nodes, edges, { width: 900, height: 560 });
    for (const node of layout.nodes) {
      expect(node.x).toBeGreaterThanOrEqual(0);
      expect(node.x).toBeLessThanOrEqual(900);
      expect(node.y).toBeGreaterThanOrEqual(0);
      expect(node.y).toBeLessThanOrEqual(560);
    }
    const user = layout.nodes.find((n) => n.id === 'user')!;
    expect([user.x, user.y]).toEqual([450, 280]);
    expect(layout.edges.map((e) => e.id)).toEqual(['r1', 'r2']);
  });

  test('does not stack two nodes on one point', () => {
    const layout = layoutGraph(nodes, edges, { width: 900, height: 560 });
    for (let i = 0; i < layout.nodes.length; i += 1) {
      for (let j = i + 1; j < layout.nodes.length; j += 1) {
        const distance = Math.hypot(layout.nodes[i].x - layout.nodes[j].x, layout.nodes[i].y - layout.nodes[j].y);
        expect(distance).toBeGreaterThan(10);
      }
    }
  });

  test('lays out an empty graph and a graph of one node', () => {
    expect(layoutGraph([], [], { width: 100, height: 100 }).nodes).toEqual([]);
    expect(layoutGraph([nodes[0]], [], { width: 100, height: 100 }).nodes).toHaveLength(1);
  });
});

describe('helpers', () => {
  test('clipLabel shortens long names with an ellipsis', () => {
    expect(clipLabel('Short')).toBe('Short');
    expect(clipLabel('A very long entity name that does not fit', 12)).toBe('A very long…');
  });

  test('entityRadius grows with mentions inside bounds', () => {
    expect(entityRadius(1)).toBeLessThan(entityRadius(9));
    expect(entityRadius(100000)).toBeLessThanOrEqual(22);
  });
});

describe('graphQuery', () => {
  test('sends only what is set and the entity filters only in entities mode', () => {
    expect(graphQuery(DEFAULT_MEMORY_GRAPH_FILTERS)).toBe('mode=map');
    const filters = { ...DEFAULT_MEMORY_GRAPH_FILTERS, mode: 'entities' as const, userId: ' u2 ', entityType: 'place', minConfidence: 0.7, verifiedOnly: true, q: 'lis' };
    const params = new URLSearchParams(graphQuery(filters));
    expect(params.get('userId')).toBe('u2');
    expect(params.get('entityType')).toBe('place');
    expect(params.get('minConfidence')).toBe('0.7');
    expect(params.get('verifiedOnly')).toBe('true');
    expect(new URLSearchParams(graphQuery({ ...filters, mode: 'map' })).has('entityType')).toBe(false);
  });
});
