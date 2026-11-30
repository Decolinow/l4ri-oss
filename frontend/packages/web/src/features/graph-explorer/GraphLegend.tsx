import React from 'react';
import './graphExplorer.css';
import { shapePath } from './palette';
import type { GraphEdgeStyle, GraphKindStyle, GraphLegendEntry } from './types';

/** The mark of a node kind (its colour and its shape), the same one the canvas draws. Decorative: the label next to it names the kind. */
export function GraphKindSwatch({ kindStyle, size = 16 }: { kindStyle: GraphKindStyle; size?: number }) {
  const half = size / 2;
  return (
    <svg className="lari-graph-swatch" width={size} height={size} viewBox={`${-half} ${-half} ${size} ${size}`} data-slot={kindStyle.slot} data-variant={kindStyle.variant} aria-hidden="true" focusable="false">
      <path className="lari-graph-swatch__shape" d={shapePath(kindStyle.shape, size * 0.34)} />
    </svg>
  );
}

/** A sample of the line pattern of an edge kind. */
export function GraphEdgeSample({ edgeStyle }: { edgeStyle: GraphEdgeStyle }) {
  return (
    <svg className="lari-graph-edge-sample" width="28" height="10" viewBox="0 0 28 10" data-pattern={edgeStyle.pattern} aria-hidden="true" focusable="false">
      <path className="lari-graph-edge-sample__line" d="M1 5H27" />
    </svg>
  );
}

export interface GraphLegendProps {
  entries: readonly GraphLegendEntry[];
  /** Shows or hides a kind. */
  onToggle: (kind: string) => void;
  /** Shows only this kind (a double click on the entry). */
  onSolo?: (kind: string) => void;
  /** Formats a count; defaults to the plain number. */
  formatCount?: (count: number) => string;
  title: string;
  hint?: string;
  className?: string;
}

/**
 * The legend and the type filter in one: an entry per node kind with its mark and its count; selecting it shows or hides that kind in
 * the canvas and the list. The state is in `aria-pressed`, so it reads without the colour or the strike-through.
 */
export function GraphLegend({ entries, onToggle, onSolo, formatCount = String, title, hint, className }: GraphLegendProps) {
  return (
    <ul className={`lari-graph-legend${className ? ` ${className}` : ''}`} aria-label={title}>
      {entries.map((entry) => (
        <li key={entry.kind} className="lari-graph-legend__item">
          <button
            type="button"
            className={`lari-graph-legend__button${entry.hidden ? ' lari-graph-legend__button--off' : ''}`}
            aria-pressed={!entry.hidden}
            title={hint}
            onClick={() => onToggle(entry.kind)}
            onDoubleClick={onSolo ? () => onSolo(entry.kind) : undefined}
          >
            <GraphKindSwatch kindStyle={entry.style} />
            <span className="lari-graph-legend__label">{entry.label}</span>
            <span className="lari-graph-legend__count">{formatCount(entry.count)}</span>
          </button>
        </li>
      ))}
    </ul>
  );
}
