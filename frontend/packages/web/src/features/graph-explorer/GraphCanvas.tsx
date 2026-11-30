import React, { memo, useCallback, useEffect, useId, useImperativeHandle, useMemo, useRef, useState } from 'react';
import './graphExplorer.css';
import type { Ref } from 'react';
import { clipLabel, edgeKindOf, nodeRadiusScale } from './model';
import { shapePath } from './palette';
import {
  edgeGeometry,
  fitViewport,
  layoutGraph,
  nearestInDirection,
  pickVisibleLabels,
  screenRadius,
  zoomAt,
  type LabelCandidate,
  type Point,
  type Viewport,
} from './layout';
import type { GraphExplorerLabels } from './labels';
import type { GraphEdge, GraphEdgeStyle, GraphKindStyle, GraphLayoutMode, GraphNode, GraphSelection } from './types';

export interface GraphCanvasHandle {
  zoomIn: () => void;
  zoomOut: () => void;
  fit: () => void;
}

export interface GraphCanvasProps<N = unknown, E = unknown> {
  nodes: readonly GraphNode<N>[];
  edges: readonly GraphEdge<E>[];
  nodeStyles: ReadonlyMap<string, GraphKindStyle>;
  edgeStyles: ReadonlyMap<string, GraphEdgeStyle>;
  /** Edge count per node over the whole model, so a node keeps its size while filters change. */
  degree: ReadonlyMap<string, number>;
  layout: GraphLayoutMode;
  selection: GraphSelection | null;
  onSelect: (selection: GraphSelection | null) => void;
  /** With a search: the nodes that match; the others are drawn as context. */
  matchedIds?: ReadonlySet<string> | null;
  labels: GraphExplorerLabels;
  /** The accessible name of the picture. */
  ariaLabel?: string;
  /** Zoom and fit for the toolbar. */
  handleRef?: Ref<GraphCanvasHandle>;
}

const DEFAULT_SIZE = { width: 800, height: 520 };
const NODE_LABEL_CHARS = 20;
const FOCUS_LABEL_CHARS = 34;
const EDGE_LABEL_CHARS = 28;

interface NodeProps {
  id: string;
  x: number;
  y: number;
  radius: number;
  path: string;
  slot: number;
  variant: number;
  label: string;
  title: string;
  selected: boolean;
  dimmed: boolean;
  context: boolean;
  tabbable: boolean;
  register: (id: string, element: SVGGElement | null) => void;
  onActivate: (id: string) => void;
  onHover: (id: string | null) => void;
  onFocusNode: (id: string | null) => void;
}

const CanvasNode = memo(function CanvasNode({ id, x, y, radius, path, slot, variant, label, title, selected, dimmed, context, tabbable, register, onActivate, onHover, onFocusNode }: NodeProps) {
  const className = ['lari-graph-node', selected ? 'lari-graph-node--selected' : '', dimmed ? 'lari-graph-node--dim' : '', context ? 'lari-graph-node--context' : ''].filter(Boolean).join(' ');
  return (
    <g
      ref={(element) => register(id, element)}
      className={className}
      data-slot={slot}
      data-variant={variant}
      data-node-id={id}
      transform={`translate(${x} ${y})`}
      role="button"
      tabIndex={tabbable ? 0 : -1}
      aria-pressed={selected}
      aria-label={label}
      onClick={(event) => { event.stopPropagation(); onActivate(id); }}
      onKeyDown={(event) => {
        if (event.key === 'Enter' || event.key === ' ') {
          event.preventDefault();
          onActivate(id);
        }
      }}
      onPointerEnter={(event) => { if (event.pointerType !== 'touch') onHover(id); }}
      onPointerLeave={() => onHover(null)}
      onFocus={() => onFocusNode(id)}
      onBlur={() => onFocusNode(null)}
    >
      <circle className="lari-graph-node__ring" r={radius + 5} />
      <path className="lari-graph-node__shape" d={path} />
      <title>{title}</title>
    </g>
  );
});

/** Splits parallel edges (same pair, same direction or the opposite one) so they do not draw on top of each other. */
function curveIndexes<E>(edges: readonly GraphEdge<E>[]): Map<string, number> {
  const groups = new Map<string, number>();
  const directed = new Set(edges.map((edge) => `${edge.source}>${edge.target}`));
  const result = new Map<string, number>();
  for (const edge of edges) {
    const key = `${edge.source}>${edge.target}`;
    const position = groups.get(key) ?? 0;
    groups.set(key, position + 1);
    const base = position === 0 ? 0 : position % 2 === 1 ? (position + 1) / 2 : -(position / 2);
    result.set(edge.id, base === 0 && directed.has(`${edge.target}>${edge.source}`) && edge.source !== edge.target ? 1 : base);
  }
  return result;
}

/**
 * The picture: an SVG with the nodes (a colour and a shape per kind, sized by weight), the edges (a line pattern per kind, an arrow
 * for the direction, thickness by weight) and the labels (cut, with a halo, and only the ones that do not collide). Hovering or
 * focusing a node dims everything but its neighbourhood; clicking pins the selection. It has one tab stop (roving focus: arrow keys
 * move to the nearest node in that direction), and Ctrl or Cmd with the wheel zooms, so the page still scrolls under the pointer.
 */
export function GraphCanvas<N = unknown, E = unknown>({
  nodes, edges, nodeStyles, edgeStyles, degree, layout, selection, onSelect, matchedIds = null, labels, ariaLabel, handleRef,
}: GraphCanvasProps<N, E>) {
  const uid = useId().replace(/[^a-zA-Z0-9_-]/g, '');
  const wrapperRef = useRef<HTMLDivElement | null>(null);
  const elements = useRef(new Map<string, SVGGElement>());
  const dragRef = useRef<{ x: number; y: number; origin: Viewport; moved: boolean } | null>(null);
  const [size, setSize] = useState(DEFAULT_SIZE);
  const [measured, setMeasured] = useState(false);
  const [viewport, setViewport] = useState<Viewport>({ k: 1, x: 0, y: 0 });
  const [fitted, setFitted] = useState(true);
  const [hoverId, setHoverId] = useState<string | null>(null);
  const [hoverEdgeId, setHoverEdgeId] = useState<string | null>(null);
  const [focusedId, setFocusedId] = useState<string | null>(null);
  const [activeId, setActiveId] = useState<string | null>(null);

  const radiusOf = useMemo(() => nodeRadiusScale(nodes as GraphNode[], degree), [nodes, degree]);
  const aspect = Math.round((size.width / Math.max(1, size.height)) * 4) / 4;
  const layoutKey = `${layout}|${aspect}|${nodes.map((node) => node.id).join(',')}|${edges.map((edge) => edge.id).join(',')}`;
  const positions = useMemo(() => layoutGraph(
    nodes.map((node) => ({ id: node.id, kind: node.kind, radius: radiusOf(node as GraphNode), weight: node.weight ?? degree.get(node.id) ?? 0 })),
    edges.map((edge) => ({ source: edge.source, target: edge.target })),
    layout,
    aspect,
  // The key stands for the content of nodes and edges, which are new arrays whenever the cap or a filter changes them.
  // eslint-disable-next-line react-hooks/exhaustive-deps
  ), [layoutKey, radiusOf, degree]);

  const fit = useCallback(() => {
    setViewport(fitViewport(positions.values(), size));
    setFitted(true);
  }, [positions, size]);

  // Measure the box once and on every resize; fit again when the picture or the box changes while the person has not moved it.
  useEffect(() => {
    const element = wrapperRef.current;
    if (!element || typeof ResizeObserver === 'undefined') return undefined;
    const observer = new ResizeObserver(() => {
      const width = element.clientWidth;
      const height = element.clientHeight;
      if (width > 0 && height > 0) {
        setSize((current) => (current.width === width && current.height === height ? current : { width, height }));
        setMeasured(true);
      }
    });
    observer.observe(element);
    return () => observer.disconnect();
  }, []);

  const lastFit = useRef('');
  useEffect(() => {
    const key = `${layoutKey}|${size.width}x${size.height}|${measured}`;
    if (lastFit.current === key) return;
    const layoutChanged = !lastFit.current.startsWith(`${layoutKey}|`);
    lastFit.current = key;
    if (layoutChanged || fitted) fit();
  }, [layoutKey, size, measured, fitted, fit]);

  useImperativeHandle(handleRef, () => ({
    zoomIn: () => { setViewport((current) => zoomAt(current, 1.3, size.width / 2, size.height / 2)); setFitted(false); },
    zoomOut: () => { setViewport((current) => zoomAt(current, 1 / 1.3, size.width / 2, size.height / 2)); setFitted(false); },
    fit,
  }), [fit, size]);

  // Ctrl or Cmd with the wheel (and a trackpad pinch, which arrives as Ctrl) zooms around the pointer; a plain wheel scrolls the page.
  useEffect(() => {
    const element = wrapperRef.current;
    if (!element) return undefined;
    const onWheel = (event: WheelEvent) => {
      if (!event.ctrlKey && !event.metaKey) return;
      event.preventDefault();
      const rect = element.getBoundingClientRect();
      const factor = Math.exp(-event.deltaY * 0.0022);
      setViewport((current) => zoomAt(current, factor, event.clientX - rect.left, event.clientY - rect.top));
      setFitted(false);
    };
    element.addEventListener('wheel', onWheel, { passive: false });
    return () => element.removeEventListener('wheel', onWheel);
  }, []);

  const adjacency = useMemo(() => {
    const map = new Map<string, { nodeIds: Set<string>; edgeIds: Set<string> }>();
    for (const node of nodes) map.set(node.id, { nodeIds: new Set([node.id]), edgeIds: new Set() });
    for (const edge of edges) {
      for (const [from, to] of [[edge.source, edge.target], [edge.target, edge.source]] as const) {
        const entry = map.get(from);
        if (entry) { entry.nodeIds.add(to); entry.edgeIds.add(edge.id); }
      }
    }
    return map;
  }, [nodes, edges]);

  const selectedNodeId = selection?.type === 'node' ? selection.id : null;
  const selectedEdgeId = selection?.type === 'edge' ? selection.id : null;
  const focusNodeId = hoverId ?? focusedId ?? selectedNodeId;
  const focusSet = focusNodeId ? adjacency.get(focusNodeId) ?? null : null;
  const hoverEdge = hoverEdgeId ?? selectedEdgeId;
  const edgeFocus = useMemo(() => {
    const edge = edges.find((candidate) => candidate.id === hoverEdge);
    return edge ? { id: edge.id, nodeIds: new Set([edge.source, edge.target]) } : null;
  }, [edges, hoverEdge]);

  const screen = useCallback((point: Point) => ({ x: Math.round((viewport.x + point.x * viewport.k) * 10) / 10, y: Math.round((viewport.y + point.y * viewport.k) * 10) / 10 }), [viewport]);

  const tabStopId = useMemo(() => {
    if (activeId && positions.has(activeId)) return activeId;
    if (selectedNodeId && positions.has(selectedNodeId)) return selectedNodeId;
    let best: GraphNode<N> | null = null;
    for (const node of nodes) if (!best || radiusOf(node as GraphNode) > radiusOf(best as GraphNode)) best = node;
    return best?.id ?? null;
  }, [activeId, selectedNodeId, nodes, positions, radiusOf]);

  const register = useCallback((id: string, element: SVGGElement | null) => {
    if (element) elements.current.set(id, element); else elements.current.delete(id);
  }, []);
  const activate = useCallback((id: string) => { setActiveId(id); onSelect({ type: 'node', id }); }, [onSelect]);
  const onFocusNode = useCallback((id: string | null) => { setFocusedId(id); if (id) setActiveId(id); }, []);

  const maxEdgeWeight = useMemo(() => edges.reduce((largest, edge) => Math.max(largest, edge.weight ?? 0), 0), [edges]);
  const curves = useMemo(() => curveIndexes(edges), [edges]);
  const radii = useMemo(() => new Map(nodes.map((node) => [node.id, screenRadius(radiusOf(node as GraphNode), viewport.k)] as const)), [nodes, radiusOf, viewport.k]);

  const edgeShapes = edges.map((edge) => {
    const from = positions.get(edge.source);
    const to = positions.get(edge.target);
    if (!from || !to) return null;
    const geometry = edgeGeometry(screen(from), screen(to), radii.get(edge.source) ?? 8, radii.get(edge.target) ?? 8, curves.get(edge.id) ?? 0, edge.directed === false ? 0 : 1);
    return { edge, geometry };
  });

  const labelText = (node: GraphNode<N>, forced: boolean) => clipLabel(node.label, forced ? FOCUS_LABEL_CHARS : NODE_LABEL_CHARS);
  const labelIds = useMemo(() => {
    const candidates: LabelCandidate[] = [];
    for (const node of nodes) {
      const position = positions.get(node.id);
      if (!position) continue;
      const point = screen(position);
      const radius = radii.get(node.id) ?? 8;
      if (point.x < -40 || point.y < -20 || point.x > size.width + 40 || point.y > size.height + 20) continue;
      const isSelected = node.id === selectedNodeId;
      const isFocus = node.id === focusNodeId || (edgeFocus?.nodeIds.has(node.id) ?? false);
      const inNeighbourhood = focusSet?.nodeIds.has(node.id) ?? false;
      const isMatch = matchedIds?.has(node.id) ?? false;
      candidates.push({
        id: node.id, x: point.x, y: point.y, radius,
        text: labelText(node, isSelected || isFocus),
        priority: radiusOf(node as GraphNode) * 10 + (degree.get(node.id) ?? 0) + (isMatch ? 300 : 0) + (inNeighbourhood ? 500 : 0),
        force: isSelected || isFocus,
      });
    }
    return pickVisibleLabels(candidates);
  // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [nodes, positions, screen, radii, size, selectedNodeId, focusNodeId, focusSet, edgeFocus, matchedIds, degree, radiusOf]);

  const moveFocus = (direction: 'left' | 'right' | 'up' | 'down') => {
    const from = focusedId ?? tabStopId;
    if (!from) return;
    const next = nearestInDirection(from, positions, direction);
    if (!next) return;
    setActiveId(next);
    const point = positions.get(next);
    if (point) {
      const at = screen(point);
      if (at.x < 24 || at.y < 24 || at.x > size.width - 24 || at.y > size.height - 24) {
        setViewport((current) => ({ ...current, x: size.width / 2 - point.x * current.k, y: size.height / 2 - point.y * current.k }));
        setFitted(false);
      }
    }
    elements.current.get(next)?.focus();
  };

  const onKeyDown = (event: React.KeyboardEvent<HTMLDivElement>) => {
    const direction = ({ ArrowLeft: 'left', ArrowRight: 'right', ArrowUp: 'up', ArrowDown: 'down' } as const)[event.key as 'ArrowLeft'];
    if (direction) { event.preventDefault(); moveFocus(direction); return; }
    if (event.key === 'Escape') { if (selection) { event.preventDefault(); onSelect(null); } return; }
    if (event.key === '+' || event.key === '=') { event.preventDefault(); setViewport((current) => zoomAt(current, 1.3, size.width / 2, size.height / 2)); setFitted(false); }
    if (event.key === '-' || event.key === '_') { event.preventDefault(); setViewport((current) => zoomAt(current, 1 / 1.3, size.width / 2, size.height / 2)); setFitted(false); }
    if (event.key === '0') { event.preventDefault(); fit(); }
  };

  const onPointerDown = (event: React.PointerEvent<HTMLDivElement>) => {
    if (event.button !== 0 || (event.target as Element).closest('.lari-graph-node, .lari-graph-edge__hit')) return;
    dragRef.current = { x: event.clientX, y: event.clientY, origin: viewport, moved: false };
    event.currentTarget.setPointerCapture?.(event.pointerId);
  };
  const onPointerMove = (event: React.PointerEvent<HTMLDivElement>) => {
    const drag = dragRef.current;
    if (!drag) return;
    const dx = event.clientX - drag.x;
    const dy = event.clientY - drag.y;
    if (!drag.moved && Math.hypot(dx, dy) < 4) return;
    drag.moved = true;
    setViewport({ ...drag.origin, x: drag.origin.x + dx, y: drag.origin.y + dy });
    setFitted(false);
  };
  const endDrag = (event: React.PointerEvent<HTMLDivElement>) => {
    event.currentTarget.releasePointerCapture?.(event.pointerId);
    window.setTimeout(() => { dragRef.current = null; }, 0);
  };
  const onBackgroundClick = () => {
    if (dragRef.current?.moved) return;
    if (selection) onSelect(null);
  };

  const arrowId = `${uid}-arrow`;
  const arrowActiveId = `${uid}-arrow-active`;

  return (
    <div
      ref={wrapperRef}
      className={`lari-graph-canvas${fitted ? '' : ' lari-graph-canvas--moved'}`}
      role="group"
      aria-label={ariaLabel ?? labels.canvasLabel}
      aria-describedby={`${uid}-help`}
      onKeyDown={onKeyDown}
      onPointerDown={onPointerDown}
      onPointerMove={onPointerMove}
      onPointerUp={endDrag}
      onPointerCancel={endDrag}
    >
      <p id={`${uid}-help`} className="lari-graph-canvas__help">{labels.canvasHelp}</p>
      <svg className="lari-graph-canvas__svg" width={size.width} height={size.height} viewBox={`0 0 ${size.width} ${size.height}`} onClick={onBackgroundClick}>
        <defs>
          <marker id={arrowId} className="lari-graph-arrow" viewBox="0 0 10 10" refX="9" refY="5" markerWidth="9" markerHeight="9" markerUnits="userSpaceOnUse" orient="auto">
            <path d="M0 1L10 5L0 9Z" />
          </marker>
          <marker id={arrowActiveId} className="lari-graph-arrow lari-graph-arrow--active" viewBox="0 0 10 10" refX="9" refY="5" markerWidth="9" markerHeight="9" markerUnits="userSpaceOnUse" orient="auto">
            <path d="M0 1L10 5L0 9Z" />
          </marker>
        </defs>
        <g className="lari-graph-edges" aria-hidden="true">
          {edgeShapes.map((shape) => {
            if (!shape) return null;
            const { edge, geometry } = shape;
            const style = edgeStyles.get(edgeKindOf(edge));
            const active = edge.id === selectedEdgeId || edge.id === hoverEdgeId || (focusSet?.edgeIds.has(edge.id) ?? false);
            const dimmed = (focusSet !== null && !active) || (edgeFocus !== null && edgeFocus.id !== edge.id);
            const width = maxEdgeWeight > 0 ? 1 + 2.2 * Math.sqrt((edge.weight ?? 0) / maxEdgeWeight) : 1.4;
            const className = ['lari-graph-edge', active ? 'lari-graph-edge--active' : '', dimmed ? 'lari-graph-edge--dim' : ''].filter(Boolean).join(' ');
            return (
              <g key={edge.id} className={className} data-pattern={style?.pattern ?? 0}>
                <path className="lari-graph-edge__line" d={geometry.d} strokeWidth={active ? width + 0.8 : width} markerEnd={edge.directed === false ? undefined : `url(#${active ? arrowActiveId : arrowId})`} />
                <path
                  className="lari-graph-edge__hit"
                  d={geometry.d}
                  onPointerEnter={() => setHoverEdgeId(edge.id)}
                  onPointerLeave={() => setHoverEdgeId(null)}
                  onClick={(event) => { event.stopPropagation(); onSelect({ type: 'edge', id: edge.id }); }}
                >
                  <title>{edge.label ?? style?.label ?? edgeKindOf(edge)}</title>
                </path>
              </g>
            );
          })}
        </g>
        <g className="lari-graph-nodes">
          {nodes.map((node) => {
            const position = positions.get(node.id);
            if (!position) return null;
            const point = screen(position);
            const style = nodeStyles.get(node.kind);
            const radius = radii.get(node.id) ?? 8;
            const dimmed = (focusSet !== null && !focusSet.nodeIds.has(node.id)) || (edgeFocus !== null && !edgeFocus.nodeIds.has(node.id));
            return (
              <CanvasNode
                key={node.id}
                id={node.id}
                x={point.x}
                y={point.y}
                radius={radius}
                path={shapePath(style?.shape ?? 'circle', radius)}
                slot={style?.slot ?? 7}
                variant={style?.variant ?? 0}
                label={labels.nodeAria(node.label, style?.label ?? node.kind, degree.get(node.id) ?? 0)}
                title={`${node.label}: ${style?.label ?? node.kind}`}
                selected={node.id === selectedNodeId}
                dimmed={dimmed}
                context={matchedIds !== null && !matchedIds.has(node.id)}
                tabbable={node.id === tabStopId}
                register={register}
                onActivate={activate}
                onHover={setHoverId}
                onFocusNode={onFocusNode}
              />
            );
          })}
        </g>
        <g className="lari-graph-labels" aria-hidden="true">
          {nodes.map((node) => {
            if (!labelIds.has(node.id)) return null;
            const position = positions.get(node.id);
            if (!position) return null;
            const point = screen(position);
            const forced = node.id === selectedNodeId || node.id === focusNodeId;
            const dimmed = focusSet !== null && !focusSet.nodeIds.has(node.id);
            return (
              <text
                key={node.id}
                className={`lari-graph-label${forced ? ' lari-graph-label--strong' : ''}${dimmed ? ' lari-graph-label--dim' : ''}`}
                x={point.x}
                y={point.y + (radii.get(node.id) ?? 8) + 14}
                textAnchor="middle"
              >
                {labelText(node, forced)}
              </text>
            );
          })}
          {edgeShapes.map((shape) => {
            if (!shape) return null;
            const { edge, geometry } = shape;
            if (edge.id !== selectedEdgeId && edge.id !== hoverEdgeId) return null;
            if (!edge.label) return null;
            return (
              <text key={`label-${edge.id}`} className="lari-graph-label lari-graph-label--edge" x={geometry.mid.x} y={geometry.mid.y - 6} textAnchor="middle">
                {clipLabel(edge.label, EDGE_LABEL_CHARS)}
              </text>
            );
          })}
        </g>
      </svg>
    </div>
  );
}
