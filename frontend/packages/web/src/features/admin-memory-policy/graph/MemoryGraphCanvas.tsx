import React, { useMemo } from 'react';
import type { MemoryGraphEdge, MemoryGraphNode } from './memoryGraphTypes';
import './memoryGraph.css';
import { clipLabel, entityRadius, layoutGraph } from './memoryGraphLayout';
import { msg, t } from '../../../i18n';

const WIDTH = 900;
const HEIGHT = 560;

const KIND_COLOUR: Record<string, string> = {
  user: 'var(--ant-color-primary, #1677ff)',
  memory: 'var(--ant-color-text-tertiary, #8c8c8c)',
  entity: 'var(--ant-color-success, #52c41a)',
  category: 'var(--ant-color-warning, #faad14)',
  tag: 'var(--ant-color-info, #13c2c2)',
  agent: 'var(--ant-color-purple, #722ed1)',
};

export interface MemoryGraphCanvasProps {
  nodes: MemoryGraphNode[];
  edges: MemoryGraphEdge[];
  selectedId?: string | null;
  onSelect: (node: MemoryGraphNode) => void;
}

/** The node kinds in words; an unknown kind is shown as sent. */
export const NODE_KIND_LABELS: Record<string, string> = {
  user: msg('user'),
  memory: msg('memory'),
  entity: msg('entity'),
  category: msg('category'),
  tag: msg('tag'),
  agent: msg('agent'),
};

/** The text a screen reader and the tooltip read for an edge. */
export function edgeDescription(edge: MemoryGraphEdge, labels: Map<string, string>): string {
  const from = labels.get(edge.source) ?? edge.source;
  const to = labels.get(edge.target) ?? edge.target;
  const type = edge.type ?? edge.kind;
  const verb = edge.polarity === 'negated' ? t('does not: {type}', { type }) : type;
  return edge.hint ? t('{from} may be the same as {to}', { from, to }) : `${from} ${verb.replaceAll('_', ' ')} ${to}`;
}

/**
 * The graph as SVG: a circle per node with its label under it and a title element for assistive technology, a line per edge.
 * A denied relation (negative polarity) is drawn dashed in the error colour with a bar through it, a possible duplicate is dotted
 * and thin, a relation the second check confirmed is solid. Nodes are keyboard operable (Enter or Space selects).
 */
export default function MemoryGraphCanvas({ nodes, edges, selectedId, onSelect }: MemoryGraphCanvasProps) {
  const layout = useMemo(() => layoutGraph(nodes, edges, { width: WIDTH, height: HEIGHT }), [nodes, edges]);
  const labels = useMemo(() => new Map(nodes.map((node) => [node.id, node.label])), [nodes]);
  const positions = useMemo(() => new Map(layout.nodes.map((node) => [node.id, node])), [layout]);

  return (
    <svg
      role="group"
      aria-label={t('Memory graph')}
      viewBox={`0 0 ${WIDTH} ${HEIGHT}`}
      width="100%"
      className="lari-memory-graph__canvas"
    >
      <g>
        {layout.edges.map((edge) => {
          const a = positions.get(edge.source)!;
          const b = positions.get(edge.target)!;
          const negated = edge.polarity === 'negated';
          const hint = edge.hint === true;
          const stroke = negated ? 'var(--ant-color-error, #ff4d4f)' : 'var(--ant-color-border, #bfbfbf)';
          const mx = (a.x + b.x) / 2;
          const my = (a.y + b.y) / 2;
          return (
            <g key={edge.id} data-edge-kind={edge.kind} data-polarity={edge.polarity ?? undefined} data-hint={hint ? 'true' : undefined}>
              <title>{edgeDescription(edge, labels)}</title>
              <line
                x1={a.x}
                y1={a.y}
                x2={b.x}
                y2={b.y}
                stroke={stroke}
                strokeWidth={hint ? 1 : edge.verified ? 2.2 : 1.6}
                strokeDasharray={hint ? '2 4' : negated ? '7 4' : undefined}
              />
              {negated ? <line x1={mx - 5} y1={my - 5} x2={mx + 5} y2={my + 5} stroke={stroke} strokeWidth={2} /> : null}
            </g>
          );
        })}
      </g>
      <g>
        {layout.nodes.map((node) => {
          const r = node.kind === 'entity' ? entityRadius(node.mentions) : node.r;
          const selected = selectedId === node.id;
          return (
            <g
              key={node.id}
              role="button"
              tabIndex={0}
              aria-label={`${t(NODE_KIND_LABELS[node.kind] ?? node.kind)} ${node.label}`}
              aria-pressed={selected}
              data-node-kind={node.kind}
              className="lari-memory-graph__node"
              onClick={() => onSelect(node)}
              onKeyDown={(event) => {
                if (event.key === 'Enter' || event.key === ' ') {
                  event.preventDefault();
                  onSelect(node);
                }
              }}
            >
              <title>{node.label}</title>
              <circle
                cx={node.x}
                cy={node.y}
                r={r}
                fill={KIND_COLOUR[node.kind] ?? KIND_COLOUR.memory}
                stroke={selected ? 'var(--ant-color-text, #000)' : 'var(--ant-color-bg-container, #fff)'}
                strokeWidth={selected ? 3 : 1.5}
              />
              <text x={node.x} y={node.y + r + 12} textAnchor="middle" fontSize={11} fill="var(--ant-color-text, #262626)">
                {clipLabel(node.label)}
              </text>
            </g>
          );
        })}
      </g>
    </svg>
  );
}
