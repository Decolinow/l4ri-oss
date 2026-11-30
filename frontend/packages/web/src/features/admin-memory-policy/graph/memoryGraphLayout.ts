import type { MemoryGraphEdge, MemoryGraphNode, PositionedNode } from './memoryGraphTypes';

/** Copied from the RAG graph on purpose, so the two screens can evolve apart. */
export function clipLabel(label: string, max = 22): string {
  const text = label.trim();
  return text.length <= max ? text : `${text.slice(0, Math.max(1, max - 1)).trimEnd()}…`;
}

export interface GraphLayoutOptions {
  width: number;
  height: number;
  /** Relaxation passes; the result is the same for the same input at any value. */
  iterations?: number;
}

export interface GraphLayout {
  nodes: PositionedNode[];
  edges: MemoryGraphEdge[];
}

const RADIUS: Record<string, number> = { user: 16, memory: 9, entity: 11, category: 12, tag: 9, agent: 12 };

/** A small deterministic hash so the start position of a node depends only on its id. */
function hash(text: string): number {
  let h = 2166136261;
  for (let i = 0; i < text.length; i += 1) {
    h ^= text.charCodeAt(i);
    h = Math.imul(h, 16777619);
  }
  return (h >>> 0) / 4294967295;
}

/**
 * A deterministic force layout: nodes start on a ring ordered by id, repel each other, and are pulled together along edges.
 * The same nodes and edges always give the same positions (no randomness, no clock), the user node is pinned to the centre,
 * and every node stays inside the frame. Edges that name an unknown node are dropped.
 */
export function layoutGraph(inputNodes: MemoryGraphNode[], inputEdges: MemoryGraphEdge[], options: GraphLayoutOptions): GraphLayout {
  const { width, height } = options;
  const iterations = options.iterations ?? 220;
  const cx = width / 2;
  const cy = height / 2;
  const ordered = [...inputNodes].sort((a, b) => (a.id < b.id ? -1 : a.id > b.id ? 1 : 0));
  const known = new Set(ordered.map((node) => node.id));
  const edges = inputEdges.filter((edge) => known.has(edge.source) && known.has(edge.target) && edge.source !== edge.target);

  const nodes: PositionedNode[] = ordered.map((node, index) => {
    const angle = (index / Math.max(1, ordered.length)) * Math.PI * 2 + hash(node.id) * 0.5;
    const ring = Math.min(width, height) * (0.25 + 0.2 * hash(`${node.id}:r`));
    const pinned = node.kind === 'user';
    return {
      ...node,
      x: pinned ? cx : cx + Math.cos(angle) * ring,
      y: pinned ? cy : cy + Math.sin(angle) * ring,
      r: RADIUS[node.kind] ?? 10,
    };
  });
  const byId = new Map(nodes.map((node) => [node.id, node]));
  const margin = 28;
  const ideal = Math.max(40, Math.sqrt((width * height) / Math.max(1, nodes.length)) * 0.8);

  for (let step = 0; step < iterations; step += 1) {
    const cooling = 1 - step / iterations;
    const force = new Map<string, { x: number; y: number }>(nodes.map((node) => [node.id, { x: 0, y: 0 }]));
    for (let i = 0; i < nodes.length; i += 1) {
      for (let j = i + 1; j < nodes.length; j += 1) {
        const a = nodes[i];
        const b = nodes[j];
        let dx = a.x - b.x;
        let dy = a.y - b.y;
        let distance = Math.hypot(dx, dy);
        if (distance < 0.01) {
          dx = hash(a.id) - 0.5;
          dy = hash(b.id) - 0.5;
          distance = Math.hypot(dx, dy) || 1;
        }
        const push = (ideal * ideal) / distance;
        const fa = force.get(a.id)!;
        const fb = force.get(b.id)!;
        fa.x += (dx / distance) * push;
        fa.y += (dy / distance) * push;
        fb.x -= (dx / distance) * push;
        fb.y -= (dy / distance) * push;
      }
    }
    for (const edge of edges) {
      const a = byId.get(edge.source)!;
      const b = byId.get(edge.target)!;
      const dx = b.x - a.x;
      const dy = b.y - a.y;
      const distance = Math.hypot(dx, dy) || 1;
      const pull = (distance * distance) / ideal;
      const fa = force.get(a.id)!;
      const fb = force.get(b.id)!;
      fa.x += (dx / distance) * pull;
      fa.y += (dy / distance) * pull;
      fb.x -= (dx / distance) * pull;
      fb.y -= (dy / distance) * pull;
    }
    const limit = 12 * cooling + 0.5;
    for (const node of nodes) {
      const f = force.get(node.id)!;
      // A gentle pull to the centre keeps disconnected nodes in view.
      f.x += (cx - node.x) * 0.02;
      f.y += (cy - node.y) * 0.02;
      const magnitude = Math.hypot(f.x, f.y) || 1;
      const move = Math.min(limit, magnitude);
      if (node.kind === 'user') {
        node.x = cx;
        node.y = cy;
      } else {
        node.x += (f.x / magnitude) * move;
        node.y += (f.y / magnitude) * move;
      }
      node.x = Math.min(width - margin, Math.max(margin, node.x));
      node.y = Math.min(height - margin, Math.max(margin, node.y));
    }
  }

  return { nodes, edges };
}

/** The radius of an entity node grows with its mentions, inside bounds. */
export function entityRadius(mentions: number | null | undefined): number {
  return Math.min(22, 9 + Math.sqrt(Math.max(0, mentions ?? 1)) * 3);
}
