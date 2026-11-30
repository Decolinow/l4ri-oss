import { describe, expect, test } from 'vitest';
import {
  EMPTY_GRAPH_FILTERS, GRAPH_SLOT_COUNT, activeFilterCount, capGraph, clipLabel, connectionsOf, edgeGeometry, filterGraph, fitViewport, indexGraph,
  layoutGraph, legendEntries, nearestInDirection, nodeKindCounts, nodeRadiusScale, pickVisibleLabels, resolveEdgeStyles, resolveKindStyles, sanitizeGraph,
  shapePath, zoomAt, GRAPH_SHAPES,
} from '../../../../dist/features/graph-explorer/index.js';
import { smallGraph, syntheticGraph } from './graphFixtures';

describe('graph model', () => {
  test('sanitize drops duplicate ids and edges to missing nodes', () => {
    const graph = smallGraph();
    const { nodes, edges, droppedEdges } = sanitizeGraph({
      nodes: [...graph.nodes, graph.nodes[0]],
      edges: [...graph.edges, { id: 'bad', source: 'ana', target: 'ghost' }, graph.edges[0]],
    });
    expect(nodes).toHaveLength(6);
    expect(edges).toHaveLength(6);
    expect(droppedEdges).toBe(2);
  });

  test('filters by hidden kind, minimum weight and a host predicate, and keeps only edges whose ends stay', () => {
    const { nodes, edges } = smallGraph();
    const hiddenPlace = filterGraph(nodes, edges, { ...EMPTY_GRAPH_FILTERS, hiddenNodeKinds: ['Place'] });
    expect(hiddenPlace.nodes.map((node) => node.id)).not.toContain('sp');
    expect(hiddenPlace.edges.map((edge) => edge.id)).toEqual(['e1', 'e2', 'e3', 'e6']);

    const heavy = filterGraph(nodes, edges, { ...EMPTY_GRAPH_FILTERS, minWeight: 5 });
    expect(heavy.nodes.map((node) => node.id).sort()).toEqual(['acme', 'ana', 'sp']);

    const hiddenEdgeKind = filterGraph(nodes, edges, { ...EMPTY_GRAPH_FILTERS, hiddenEdgeKinds: ['located_in'] });
    expect(hiddenEdgeKind.edges.every((edge) => edge.kind === 'works_at')).toBe(true);
    expect(hiddenEdgeKind.nodes).toHaveLength(6);

    const predicate = filterGraph(nodes, edges, EMPTY_GRAPH_FILTERS, { nodePredicate: (node) => node.kind === 'Person' });
    expect(predicate.nodes).toHaveLength(3);
    expect(predicate.edges.map((edge) => edge.id)).toEqual(['e6']);
  });

  test('a search ignores case and accents, keeps the neighbours as context and reports the matches', () => {
    const { nodes, edges } = smallGraph();
    const byAccent = filterGraph(nodes, edges, { ...EMPTY_GRAPH_FILTERS, search: 'joao' });
    expect(Array.from(byAccent.matchedIds ?? [])).toEqual(['joao']);
    expect(byAccent.nodes.map((node) => node.id).sort()).toEqual(['acme', 'ana', 'joao']);
    expect(byAccent.edges.map((edge) => edge.id).sort()).toEqual(['e1', 'e2', 'e6']);

    expect(Array.from(filterGraph(nodes, edges, { ...EMPTY_GRAPH_FILTERS, search: 'sao paulo' }).matchedIds ?? [])).toEqual(['sp']);
    // The description is searched too.
    expect(Array.from(filterGraph(nodes, edges, { ...EMPTY_GRAPH_FILTERS, search: 'ANVILS' }).matchedIds ?? [])).toEqual(['acme']);
    expect(filterGraph(nodes, edges, { ...EMPTY_GRAPH_FILTERS, search: 'zzz' }).nodes).toEqual([]);
  });

  test('legend counts follow the other filters but a hidden kind keeps its count', () => {
    const { nodes, edges } = smallGraph();
    const styles = resolveKindStyles(nodeKindCounts(nodes).map((entry) => entry.kind));
    const all = legendEntries(nodes, edges, EMPTY_GRAPH_FILTERS, styles);
    expect(all.map((entry) => [entry.kind, entry.count, entry.hidden])).toEqual([['Person', 3, false], ['Organization', 2, false], ['Place', 1, false]]);

    const hidden = legendEntries(nodes, edges, { ...EMPTY_GRAPH_FILTERS, hiddenNodeKinds: ['Person'] }, styles);
    expect(hidden.find((entry) => entry.kind === 'Person')).toMatchObject({ count: 3, hidden: true });

    const heavy = legendEntries(nodes, edges, { ...EMPTY_GRAPH_FILTERS, minWeight: 5 }, styles);
    expect(heavy.map((entry) => [entry.kind, entry.count])).toEqual(expect.arrayContaining([['Person', 1], ['Organization', 1], ['Place', 1]]));

    const searched = legendEntries(nodes, edges, { ...EMPTY_GRAPH_FILTERS, search: 'acme' }, styles);
    expect(searched.find((entry) => entry.kind === 'Organization')?.count).toBe(1);
    expect(searched.find((entry) => entry.kind === 'Person')?.count).toBe(0);
  });

  test('the cap keeps the forced node, then the matches, then the heaviest, and drops the edges that lose an end', () => {
    const graph = syntheticGraph(300);
    const index = indexGraph(graph.nodes, graph.edges);
    const view = filterGraph(graph.nodes, graph.edges, EMPTY_GRAPH_FILTERS);
    const capped = capGraph(view, 50, index.degree, new Set(['n299']));
    expect(capped.nodes).toHaveLength(50);
    expect(capped.hiddenCount).toBe(250);
    expect(capped.total).toBe(300);
    expect(capped.nodes.map((node) => node.id)).toContain('n299');
    const kept = new Set(capped.nodes.map((node) => node.id));
    expect(capped.edges.every((edge) => kept.has(edge.source) && kept.has(edge.target))).toBe(true);
    // Deterministic.
    expect(capGraph(view, 50, index.degree, new Set(['n299'])).nodes.map((node) => node.id)).toEqual(capped.nodes.map((node) => node.id));
    // Under the limit nothing is dropped.
    expect(capGraph(view, 300, index.degree).hiddenCount).toBe(0);

    const searched = filterGraph(graph.nodes, graph.edges, { ...EMPTY_GRAPH_FILTERS, search: 'Node number 7 ' });
    const cappedSearch = capGraph(searched, 3, index.degree);
    expect(cappedSearch.nodes.every((node) => searched.matchedIds?.has(node.id))).toBe(true);
  });

  test('connections list the other end of each edge with its direction', () => {
    const { nodes, edges } = smallGraph();
    const index = indexGraph(nodes, edges);
    const connections = connectionsOf(index, 'acme');
    expect(connections.map((connection) => [connection.node.id, connection.direction]).sort()).toEqual([['ana', 'in'], ['joao', 'in'], ['sp', 'out']]);
    expect(index.degree.get('acme')).toBe(3);
  });

  test('node radius follows the weight, or the degree when no node has a weight, between fixed bounds', () => {
    const { nodes, edges } = smallGraph();
    const index = indexGraph(nodes, edges);
    const byWeight = nodeRadiusScale(nodes, index.degree);
    expect(byWeight(nodes[0])).toBeGreaterThan(byWeight(nodes[2]));
    const unweighted = nodes.map(({ weight: _weight, ...node }) => node);
    const byDegree = nodeRadiusScale(unweighted, index.degree);
    expect(byDegree(unweighted[3])).toBeGreaterThan(byDegree(unweighted[2]));
    expect(byWeight(nodes[0])).toBeLessThanOrEqual(19);
    expect(byWeight(nodes[2])).toBeGreaterThanOrEqual(7);
  });

  test('small helpers', () => {
    expect(clipLabel('short', 10)).toBe('short');
    expect(clipLabel('a very long label indeed', 10)).toBe('a very lo…');
    expect(activeFilterCount({ ...EMPTY_GRAPH_FILTERS, hiddenNodeKinds: ['a'], hiddenEdgeKinds: ['b'], minWeight: 2 }, 1)).toBe(4);
    expect(activeFilterCount(EMPTY_GRAPH_FILTERS)).toBe(0);
  });
});

describe('graph palette', () => {
  test('colours are stable, pinned slots are kept, and a ninth kind is hollow with a shape of its own', () => {
    const kinds = Array.from({ length: 10 }, (_, index) => `k${index}`);
    const styles = resolveKindStyles(kinds, { k3: { label: 'Three', slot: 0 } });
    expect(styles.get('k3')).toMatchObject({ slot: 0, label: 'Three', variant: 0 });
    expect(styles.get('k0')?.slot).not.toBe(0);
    const slots = Array.from(styles.values()).filter((style) => style.variant === 0).map((style) => style.slot);
    expect(new Set(slots).size).toBe(slots.length);
    expect(Array.from(styles.values()).some((style) => style.variant > 0)).toBe(true);
    expect(resolveKindStyles(kinds, { k3: { label: 'Three', slot: 0 } })).toEqual(styles);
    for (const style of styles.values()) {
      expect(style.slot).toBeLessThan(GRAPH_SLOT_COUNT);
      expect(GRAPH_SHAPES).toContain(style.shape);
    }
    expect(new Set(Array.from(styles.values()).filter((style) => style.variant === 0).map((style) => style.shape)).size).toBe(slots.length);
  });

  test('edge kinds cycle through four line patterns', () => {
    const styles = resolveEdgeStyles(['a', 'b', 'c', 'd', 'e']);
    expect(Array.from(styles.values(), (style) => style.pattern)).toEqual([0, 1, 2, 3, 0]);
  });

  test('every shape has a closed path', () => {
    for (const shape of GRAPH_SHAPES) expect(shapePath(shape, 10)).toMatch(/^M.*Z$/);
  });
});

describe('graph layout', () => {
  test('is deterministic and keeps nodes apart, for a medium graph in both layouts', () => {
    const graph = syntheticGraph(150);
    const nodes = graph.nodes.map((node) => ({ id: node.id, kind: node.kind, radius: 7 + (node.weight ?? 0) / 12, weight: node.weight ?? 0 }));
    const edges = graph.edges.map((edge) => ({ source: edge.source, target: edge.target }));
    for (const mode of ['force', 'clusters'] as const) {
      const first = layoutGraph(nodes, edges, mode);
      const second = layoutGraph(nodes, edges, mode);
      expect(Array.from(first)).toEqual(Array.from(second));
      expect(first.size).toBe(150);
      const points = nodes.map((node) => ({ node, point: first.get(node.id)! }));
      let overlaps = 0;
      for (let a = 0; a < points.length; a += 1) {
        for (let b = a + 1; b < points.length; b += 1) {
          const distance = Math.hypot(points[a].point.x - points[b].point.x, points[a].point.y - points[b].point.y);
          if (distance < (points[a].node.radius + points[b].node.radius) * 0.9) overlaps += 1;
        }
      }
      expect(overlaps).toBe(0);
    }
  });

  test('one node sits in the middle and an empty graph has no positions', () => {
    expect(layoutGraph([], [], 'force').size).toBe(0);
    expect(layoutGraph([{ id: 'a', kind: 'k', radius: 8, weight: 1 }], [], 'clusters').get('a')).toEqual({ x: 500, y: 320 });
  });

  test('a layout of 400 nodes stays quick enough to run on the main thread', () => {
    const graph = syntheticGraph(400);
    const started = performance.now();
    layoutGraph(graph.nodes.map((node) => ({ id: node.id, kind: node.kind, radius: 9, weight: node.weight ?? 0 })), graph.edges.map((edge) => ({ source: edge.source, target: edge.target })), 'force');
    expect(performance.now() - started).toBeLessThan(4000);
  });

  test('fit centres the points inside the box and zoom keeps the anchor still', () => {
    const viewport = fitViewport([{ x: 0, y: 0 }, { x: 1000, y: 500 }], { width: 800, height: 400 }, 40);
    expect(viewport.k).toBeCloseTo(0.64, 2);
    expect(viewport.x + 500 * viewport.k).toBeCloseTo(400, 1);
    expect(fitViewport([{ x: 5, y: 5 }], { width: 800, height: 400 }).k).toBeLessThanOrEqual(1.4);
    const zoomed = zoomAt({ k: 1, x: 10, y: 20 }, 2, 100, 100);
    expect(zoomed.x + 0 * zoomed.k).toBeCloseTo(-80);
    expect((100 - zoomed.x) / zoomed.k).toBeCloseTo(90);
  });

  test('labels are chosen by priority and never overlap each other, unless forced', () => {
    const candidates = Array.from({ length: 30 }, (_, index) => ({ id: `n${index}`, x: 100 + (index % 6) * 20, y: 100 + Math.floor(index / 6) * 10, radius: 8, text: 'Some label', priority: index }));
    const chosen = pickVisibleLabels(candidates);
    expect(chosen.size).toBeGreaterThan(0);
    expect(chosen.size).toBeLessThan(30);
    expect(chosen.has('n29')).toBe(true);
    const boxes = candidates.filter((candidate) => chosen.has(candidate.id)).map((candidate) => ({ left: candidate.x - 36, right: candidate.x + 36, top: candidate.y + 10, bottom: candidate.y + 26 }));
    for (let a = 0; a < boxes.length; a += 1) {
      for (let b = a + 1; b < boxes.length; b += 1) {
        expect(boxes[a].left < boxes[b].right && boxes[b].left < boxes[a].right && boxes[a].top < boxes[b].bottom && boxes[b].top < boxes[a].bottom).toBe(false);
      }
    }
    const forced = pickVisibleLabels([{ ...candidates[0], force: true }, { ...candidates[1], force: true }]);
    expect(forced.size).toBe(2);
  });

  test('arrow keys pick the nearest node in that direction', () => {
    const positions = new Map([['a', { x: 0, y: 0 }], ['b', { x: 100, y: 5 }], ['c', { x: 300, y: 0 }], ['d', { x: 0, y: 120 }], ['e', { x: -50, y: 0 }]]);
    expect(nearestInDirection('a', positions, 'right')).toBe('b');
    expect(nearestInDirection('a', positions, 'left')).toBe('e');
    expect(nearestInDirection('a', positions, 'down')).toBe('d');
    expect(nearestInDirection('a', positions, 'up')).toBeNull();
  });

  test('parallel and reversed edges are bent apart, a self-loop is a ring, and the arrow stops at the border', () => {
    const straight = edgeGeometry({ x: 0, y: 0 }, { x: 100, y: 0 }, 10, 10, 0, 1);
    expect(straight.d).toBe('M10 0L89 0');
    const bent = edgeGeometry({ x: 0, y: 0 }, { x: 100, y: 0 }, 10, 10, 1, 1);
    expect(bent.d).toContain('Q');
    expect(edgeGeometry({ x: 5, y: 5 }, { x: 5, y: 5 }, 10, 10, 0, 1).d).toContain('C');
  });
});
