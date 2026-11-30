import type { GraphEdgeStyle, GraphKindDefinitions, GraphKindStyle, GraphShape } from './types';

/** Colour slots of the node kinds. The colours are in `graphExplorer.css` (light and dark), after the Okabe-Ito colour-blind safe set. */
export const GRAPH_SLOT_COUNT = 8;
export const GRAPH_EDGE_PATTERN_COUNT = 4;

/** One shape per slot: a node kind stays recognisable without its colour. */
export const GRAPH_SHAPES: readonly GraphShape[] = ['circle', 'square', 'diamond', 'triangle', 'cross', 'hexagon', 'star', 'pentagon'];

const round = (value: number) => Math.round(value * 100) / 100;

function polygon(sides: number, radius: number, startAngle: number): string {
  const points = Array.from({ length: sides }, (_, index) => {
    const angle = startAngle + (2 * Math.PI * index) / sides;
    return `${round(radius * Math.cos(angle))} ${round(radius * Math.sin(angle))}`;
  });
  return `M${points.join('L')}Z`;
}

/** The outline of a shape centred on (0, 0) with a visual size equal to a circle of `radius`. Pure; used as the `d` of a `<path>`. */
export function shapePath(shape: GraphShape, radius: number): string {
  const r = round(radius);
  switch (shape) {
    case 'circle':
      return `M${-r} 0a${r} ${r} 0 1 0 ${2 * r} 0a${r} ${r} 0 1 0 ${-2 * r} 0Z`;
    case 'square': {
      const half = round(r * 0.88);
      return `M${-half} ${-half}H${half}V${half}H${-half}Z`;
    }
    case 'diamond':
      return polygon(4, r * 1.2, -Math.PI / 2);
    case 'triangle':
      return polygon(3, r * 1.22, -Math.PI / 2);
    case 'hexagon':
      return polygon(6, r * 1.06, 0);
    case 'pentagon':
      return polygon(5, r * 1.1, -Math.PI / 2);
    case 'cross': {
      const arm = round(r * 1.1);
      const half = round(r * 0.4);
      return `M${-half} ${-arm}H${half}V${-half}H${arm}V${half}H${half}V${arm}H${-half}V${half}H${-arm}V${-half}H${-half}Z`;
    }
    case 'star': {
      const outer = r * 1.28;
      const inner = r * 0.58;
      const points = Array.from({ length: 10 }, (_, index) => {
        const radiusAt = index % 2 === 0 ? outer : inner;
        const angle = -Math.PI / 2 + (Math.PI * index) / 5;
        return `${round(radiusAt * Math.cos(angle))} ${round(radiusAt * Math.sin(angle))}`;
      });
      return `M${points.join('L')}Z`;
    }
    default:
      return shapePath('circle', radius);
  }
}

/**
 * Gives every node kind its colour slot, variant and shape. Pinned slots (`definitions[kind].slot`) are kept; the other kinds take the
 * free slots in the order given (the caller passes the kinds by descending count, so the commonest kinds get the first colours). With
 * more kinds than slots the next ones reuse the slots as a hollow variant. The result depends only on the arguments, so the colour of
 * a kind does not change while filters change.
 */
export function resolveKindStyles(kinds: readonly string[], definitions: GraphKindDefinitions = {}): Map<string, GraphKindStyle> {
  const styles = new Map<string, GraphKindStyle>();
  const used = new Map<number, number>();
  const take = (slot: number) => {
    const variant = used.get(slot) ?? 0;
    used.set(slot, variant + 1);
    return variant;
  };
  const put = (kind: string, slot: number) => {
    styles.set(kind, { kind, label: definitions[kind]?.label ?? kind, slot, variant: take(slot), shape: definitions[kind]?.shape ?? GRAPH_SHAPES[slot] });
  };
  for (const kind of kinds) {
    const pinned = definitions[kind]?.slot;
    if (typeof pinned === 'number' && Number.isInteger(pinned)) put(kind, ((pinned % GRAPH_SLOT_COUNT) + GRAPH_SLOT_COUNT) % GRAPH_SLOT_COUNT);
  }
  const pinnedSlots = new Set(Array.from(styles.values(), (style) => style.slot));
  const free = Array.from({ length: GRAPH_SLOT_COUNT }, (_, slot) => slot).filter((slot) => !pinnedSlots.has(slot));
  const order = free.length > 0 ? free : Array.from({ length: GRAPH_SLOT_COUNT }, (_, slot) => slot);
  let cursor = 0;
  for (const kind of kinds) {
    if (styles.has(kind)) continue;
    put(kind, order[cursor % order.length]);
    cursor += 1;
  }
  return styles;
}

/** Gives every edge kind a line pattern (solid, dashed, dotted, dash-dot), in the order given. */
export function resolveEdgeStyles(kinds: readonly string[], definitions: GraphKindDefinitions = {}): Map<string, GraphEdgeStyle> {
  const styles = new Map<string, GraphEdgeStyle>();
  kinds.forEach((kind, index) => {
    const pinned = definitions[kind]?.slot;
    const pattern = typeof pinned === 'number' && Number.isInteger(pinned) ? pinned % GRAPH_EDGE_PATTERN_COUNT : index % GRAPH_EDGE_PATTERN_COUNT;
    styles.set(kind, { kind, label: definitions[kind]?.label ?? kind, pattern });
  });
  return styles;
}
