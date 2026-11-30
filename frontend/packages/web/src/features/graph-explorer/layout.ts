import type { GraphLayoutMode } from './types';

export interface LayoutNodeInput {
  id: string;
  kind: string;
  radius: number;
  weight: number;
}

export interface LayoutEdgeInput {
  source: string;
  target: string;
}

export interface Point {
  x: number;
  y: number;
}

/** The world the layouts work in; the viewport maps it to the screen. */
export const GRAPH_WORLD = { width: 1000, height: 640 } as const;

const GOLDEN_ANGLE = 2.399963229728653;
const round = (value: number) => Math.round(value * 10) / 10;

/** Pushes overlapping nodes apart (keeping room for a label under each) until none overlap or the passes run out. */
function separate(ids: string[], points: Map<string, Point>, radii: Map<string, number>, gap: number, passes: number): void {
  for (let pass = 0; pass < passes; pass += 1) {
    let moved = false;
    for (let a = 0; a < ids.length; a += 1) {
      const pa = points.get(ids[a])!;
      for (let b = a + 1; b < ids.length; b += 1) {
        const pb = points.get(ids[b])!;
        const minimum = (radii.get(ids[a]) ?? 8) + (radii.get(ids[b]) ?? 8) + gap;
        let dx = pb.x - pa.x;
        let dy = pb.y - pa.y;
        let distance = Math.hypot(dx, dy);
        if (distance >= minimum) continue;
        if (distance < 0.01) {
          dx = Math.cos(a + b);
          dy = Math.sin(a + b);
          distance = 1;
        }
        const push = (minimum - distance) / 2 / distance;
        pa.x -= dx * push;
        pa.y -= dy * push;
        pb.x += dx * push;
        pb.y += dy * push;
        moved = true;
      }
    }
    if (!moved) return;
  }
}

/** Force layout (Fruchterman-Reingold, fixed iteration count, deterministic start): linked nodes attract, all nodes repel. */
function forceLayout(nodes: LayoutNodeInput[], edges: LayoutEdgeInput[], aspect: number): Map<string, Point> {
  const count = nodes.length;
  // The world grows with the node count (room for the labels) and has the shape of the canvas.
  const area = Math.max(GRAPH_WORLD.width * GRAPH_WORLD.height, count * 9000);
  const width = Math.sqrt(area * aspect);
  const height = width / aspect;
  const k = Math.sqrt(area / count) * 1.1;
  const ids = nodes.map((node) => node.id);
  const radii = new Map(nodes.map((node) => [node.id, node.radius] as const));
  const points = new Map<string, Point>();
  // Heavier nodes start nearer the middle, so hubs settle in the centre.
  const ordered = [...nodes].sort((a, b) => b.weight - a.weight || a.id.localeCompare(b.id));
  ordered.forEach((node, index) => {
    const distance = k * 0.7 * Math.sqrt(index + 0.5);
    points.set(node.id, { x: width / 2 + distance * Math.cos(index * GOLDEN_ANGLE), y: height / 2 + distance * Math.sin(index * GOLDEN_ANGLE) });
  });

  const iterations = count <= 60 ? 260 : count <= 200 ? 180 : 110;
  const displacement = new Map<string, Point>(ids.map((id) => [id, { x: 0, y: 0 }] as const));
  for (let step = 0; step < iterations; step += 1) {
    const temperature = (Math.max(width, height) / 8) * (1 - step / iterations) + 0.5;
    for (const d of displacement.values()) { d.x = 0; d.y = 0; }
    for (let a = 0; a < count; a += 1) {
      const pa = points.get(ids[a])!;
      const da = displacement.get(ids[a])!;
      for (let b = a + 1; b < count; b += 1) {
        const pb = points.get(ids[b])!;
        const db = displacement.get(ids[b])!;
        let dx = pa.x - pb.x;
        let dy = pa.y - pb.y;
        let distance = Math.hypot(dx, dy);
        if (distance < 0.01) { dx = Math.cos(a * 7 + b); dy = Math.sin(a * 7 + b); distance = 0.01; }
        const force = (k * k) / distance;
        const fx = (dx / distance) * force;
        const fy = (dy / distance) * force;
        da.x += fx; da.y += fy; db.x -= fx; db.y -= fy;
      }
    }
    // Linked nodes pull together.
    for (const edge of edges) {
      if (edge.source === edge.target) continue;
      const ds = displacement.get(edge.source);
      const dt = displacement.get(edge.target);
      const ps = points.get(edge.source);
      const pt = points.get(edge.target);
      if (!ds || !dt || !ps || !pt) continue;
      const dx = ps.x - pt.x;
      const dy = ps.y - pt.y;
      const distance = Math.max(0.01, Math.hypot(dx, dy));
      const force = (distance * distance) / k;
      const fx = (dx / distance) * force;
      const fy = (dy / distance) * force;
      ds.x -= fx; ds.y -= fy; dt.x += fx; dt.y += fy;
    }
    for (const id of ids) {
      const p = points.get(id)!;
      const d = displacement.get(id)!;
      // A light pull to the centre keeps disconnected pieces from drifting apart.
      d.x += (width / 2 - p.x) * 0.05 * k * 0.1;
      d.y += (height / 2 - p.y) * 0.05 * k * 0.1;
      const length = Math.hypot(d.x, d.y);
      if (length > 0) {
        const limited = Math.min(length, temperature);
        p.x += (d.x / length) * limited;
        p.y += (d.y / length) * limited;
      }
    }
  }
  separate(ids, points, radii, 16, 60);
  return points;
}

/** Cluster layout: one cluster per kind (sunflower packing inside), the clusters on a ring. Edges do not move anything. */
function clusterLayout(nodes: LayoutNodeInput[]): Map<string, Point> {
  const groups = new Map<string, LayoutNodeInput[]>();
  for (const node of nodes) {
    const list = groups.get(node.kind) ?? [];
    list.push(node);
    groups.set(node.kind, list);
  }
  const ordered = Array.from(groups.entries()).sort((a, b) => b[1].length - a[1].length || a[0].localeCompare(b[0]));
  const spacing = 44;
  const clusterRadius = (size: number) => spacing * Math.sqrt(size) * 0.62 + spacing * 0.5;
  const maxRadius = Math.max(...ordered.map(([, members]) => clusterRadius(members.length)));
  const ringRadius = ordered.length === 1 ? 0 : (maxRadius / Math.sin(Math.PI / ordered.length)) * 1.05;
  const points = new Map<string, Point>();
  ordered.forEach(([, members], groupIndex) => {
    const angle = -Math.PI / 2 + (2 * Math.PI * groupIndex) / ordered.length;
    const centre = { x: GRAPH_WORLD.width / 2 + ringRadius * Math.cos(angle), y: GRAPH_WORLD.height / 2 + ringRadius * Math.sin(angle) };
    [...members].sort((a, b) => b.weight - a.weight || a.id.localeCompare(b.id)).forEach((node, index) => {
      const distance = spacing * 0.62 * Math.sqrt(index);
      points.set(node.id, { x: centre.x + distance * Math.cos(index * GOLDEN_ANGLE), y: centre.y + distance * Math.sin(index * GOLDEN_ANGLE) });
    });
  });
  separate(nodes.map((node) => node.id), points, new Map(nodes.map((node) => [node.id, node.radius] as const)), 14, 40);
  return points;
}

/** Stretches the shorter side of the layout (never shrinks, so nothing moves closer) until the picture has the canvas's shape, up to 2.5 times. */
function stretchToAspect(points: Map<string, Point>, aspect: number): void {
  let minX = Infinity; let minY = Infinity; let maxX = -Infinity; let maxY = -Infinity;
  for (const point of points.values()) { minX = Math.min(minX, point.x); minY = Math.min(minY, point.y); maxX = Math.max(maxX, point.x); maxY = Math.max(maxY, point.y); }
  const width = Math.max(1, maxX - minX);
  const height = Math.max(1, maxY - minY);
  const ratio = width / height;
  const factor = Math.min(2.5, ratio < aspect ? aspect / ratio : ratio / aspect);
  const centreX = (minX + maxX) / 2;
  const centreY = (minY + maxY) / 2;
  for (const point of points.values()) {
    if (ratio < aspect) point.x = centreX + (point.x - centreX) * factor;
    else point.y = centreY + (point.y - centreY) * factor;
  }
}

/**
 * Positions for the nodes in world coordinates. Pure and deterministic (the same input gives the same picture), with a fixed number
 * of iterations that shrinks as the graph grows, so 400 nodes lay out in well under a second without a worker.
 */
export function layoutGraph(nodes: LayoutNodeInput[], edges: LayoutEdgeInput[], mode: GraphLayoutMode, aspect = 1.6): Map<string, Point> {
  if (nodes.length === 0) return new Map();
  if (nodes.length === 1) return new Map([[nodes[0].id, { x: GRAPH_WORLD.width / 2, y: GRAPH_WORLD.height / 2 }]]);
  const points = mode === 'clusters' ? clusterLayout(nodes) : forceLayout(nodes, edges, aspect);
  stretchToAspect(points, aspect);
  for (const point of points.values()) {
    point.x = round(point.x);
    point.y = round(point.y);
  }
  return points;
}

export interface Viewport {
  /** Screen pixels per world unit. */
  k: number;
  /** Screen position of the world origin. */
  x: number;
  y: number;
}

export const GRAPH_MIN_ZOOM = 0.08;
export const GRAPH_MAX_ZOOM = 5;

export const clampZoom = (k: number) => Math.min(GRAPH_MAX_ZOOM, Math.max(GRAPH_MIN_ZOOM, k));

/** The viewport that shows every point with `padding` pixels around, centred. A lone node is not blown up (zoom at most `maxZoom`). */
export function fitViewport(points: Iterable<Point>, size: { width: number; height: number }, padding = 48, maxZoom = 1.4): Viewport {
  let minX = Infinity;
  let minY = Infinity;
  let maxX = -Infinity;
  let maxY = -Infinity;
  for (const point of points) {
    minX = Math.min(minX, point.x);
    minY = Math.min(minY, point.y);
    maxX = Math.max(maxX, point.x);
    maxY = Math.max(maxY, point.y);
  }
  if (!Number.isFinite(minX)) return { k: 1, x: size.width / 2, y: size.height / 2 };
  const spanX = Math.max(1, maxX - minX);
  const spanY = Math.max(1, maxY - minY);
  const k = clampZoom(Math.min(maxZoom, (size.width - 2 * padding) / spanX, (size.height - 2 * padding) / spanY));
  return { k, x: size.width / 2 - ((minX + maxX) / 2) * k, y: size.height / 2 - ((minY + maxY) / 2) * k };
}

/** Zooms by `factor` keeping the screen point (`anchorX`, `anchorY`) fixed. */
export function zoomAt(viewport: Viewport, factor: number, anchorX: number, anchorY: number): Viewport {
  const k = clampZoom(viewport.k * factor);
  const ratio = k / viewport.k;
  return { k, x: anchorX - (anchorX - viewport.x) * ratio, y: anchorY - (anchorY - viewport.y) * ratio };
}

/** The radius a node is drawn with at a zoom: it grows with the zoom, but slower, so a zoomed-out hairball stays legible. */
export const screenRadius = (radius: number, k: number) => Math.max(3.5, radius * Math.pow(k, 0.6));

export interface EdgeGeometry {
  d: string;
  /** The middle of the line, for the label of the relation. */
  mid: Point;
}

/**
 * The path of an edge between two circles on screen: it starts and ends at the circle's border (the arrow tip touches the target),
 * and `curve` (0, then 1, -1, 2...) bends parallel edges apart. A self-loop is a small ring on the top of the node.
 */
export function edgeGeometry(from: Point, to: Point, fromRadius: number, toRadius: number, curve: number, arrowGap: number): EdgeGeometry {
  if (from.x === to.x && from.y === to.y) {
    const r = fromRadius;
    const loop = 14 + Math.abs(curve) * 6;
    const x1 = round(from.x - r * 0.5);
    const x2 = round(from.x + r * 0.5);
    const y = round(from.y - r * 0.85);
    return { d: `M${x1} ${y}C${round(x1 - loop)} ${round(y - loop * 1.6)} ${round(x2 + loop)} ${round(y - loop * 1.6)} ${x2} ${y}`, mid: { x: from.x, y: round(from.y - r - loop * 1.2) } };
  }
  const dx = to.x - from.x;
  const dy = to.y - from.y;
  const length = Math.hypot(dx, dy);
  const ux = dx / length;
  const uy = dy / length;
  const bend = curve === 0 ? 0 : Math.ceil(Math.abs(curve) / 1) * 0.18 * Math.sign(curve) * Math.min(length, 260);
  const control = { x: (from.x + to.x) / 2 - uy * bend, y: (from.y + to.y) / 2 + ux * bend };
  const start = { x: from.x + ux * fromRadius, y: from.y + uy * fromRadius };
  // Aim the ends at the control point so a bent edge leaves and enters the circles at the bend angle.
  const toControl = { x: control.x - to.x, y: control.y - to.y };
  const controlLength = Math.max(0.01, Math.hypot(toControl.x, toControl.y));
  const end = bend === 0
    ? { x: to.x - ux * (toRadius + arrowGap), y: to.y - uy * (toRadius + arrowGap) }
    : { x: to.x + (toControl.x / controlLength) * (toRadius + arrowGap), y: to.y + (toControl.y / controlLength) * (toRadius + arrowGap) };
  const mid = bend === 0 ? { x: (start.x + end.x) / 2, y: (start.y + end.y) / 2 } : { x: (start.x + 2 * control.x + end.x) / 4, y: (start.y + 2 * control.y + end.y) / 4 };
  const d = bend === 0
    ? `M${round(start.x)} ${round(start.y)}L${round(end.x)} ${round(end.y)}`
    : `M${round(start.x)} ${round(start.y)}Q${round(control.x)} ${round(control.y)} ${round(end.x)} ${round(end.y)}`;
  return { d, mid: { x: round(mid.x), y: round(mid.y) } };
}

export interface LabelCandidate {
  id: string;
  x: number;
  y: number;
  radius: number;
  text: string;
  /** Higher is placed first. Labels with `force` are drawn even when they collide. */
  priority: number;
  force?: boolean;
}

export const GRAPH_LABEL_CHAR_WIDTH = 6.6;
export const GRAPH_LABEL_HEIGHT = 16;

/**
 * Chooses the labels to draw: the forced ones, then by priority while a label's box (under its node) does not overlap one already
 * chosen. This is what keeps labels from overlapping on a dense graph; the rest stay in the node's accessible name and tooltip.
 */
export function pickVisibleLabels(candidates: LabelCandidate[], maxLabels = 90): Set<string> {
  const chosen = new Set<string>();
  const boxes: { left: number; right: number; top: number; bottom: number }[] = [];
  const boxOf = (candidate: LabelCandidate) => {
    const half = (candidate.text.length * GRAPH_LABEL_CHAR_WIDTH) / 2 + 3;
    const top = candidate.y + candidate.radius + 2;
    return { left: candidate.x - half, right: candidate.x + half, top, bottom: top + GRAPH_LABEL_HEIGHT };
  };
  const ordered = [...candidates].sort((a, b) => Number(!!b.force) - Number(!!a.force) || b.priority - a.priority || a.id.localeCompare(b.id));
  for (const candidate of ordered) {
    if (!candidate.text) continue;
    const box = boxOf(candidate);
    if (!candidate.force) {
      if (chosen.size >= maxLabels) continue;
      if (boxes.some((other) => box.left < other.right && other.left < box.right && box.top < other.bottom && other.top < box.bottom)) continue;
    }
    chosen.add(candidate.id);
    boxes.push(box);
  }
  return chosen;
}

/** The node nearest to `from` in a direction (an arrow key), within a 50 degree cone of the direction; null when none lies that way. */
export function nearestInDirection(from: string, positions: ReadonlyMap<string, Point>, direction: 'left' | 'right' | 'up' | 'down'): string | null {
  const origin = positions.get(from);
  if (!origin) return null;
  const vector = { left: { x: -1, y: 0 }, right: { x: 1, y: 0 }, up: { x: 0, y: -1 }, down: { x: 0, y: 1 } }[direction];
  let best: string | null = null;
  let bestScore = Infinity;
  for (const [id, point] of positions) {
    if (id === from) continue;
    const dx = point.x - origin.x;
    const dy = point.y - origin.y;
    const along = dx * vector.x + dy * vector.y;
    if (along <= 0) continue;
    const distance = Math.hypot(dx, dy);
    if (along / distance < Math.cos((50 * Math.PI) / 180)) continue;
    // The perpendicular offset counts double, so a node straight ahead beats a nearer one at an angle.
    const score = along + 2 * Math.abs(dx * vector.y - dy * vector.x);
    if (score < bestScore || (score === bestScore && best !== null && id < best)) {
      bestScore = score;
      best = id;
    }
  }
  return best;
}
