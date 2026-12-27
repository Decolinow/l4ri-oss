import React, { useEffect, useRef, useState, type ReactNode } from 'react';
import './graphExplorer.css';
import { Button } from 'antd';
import { ArrowLeftOutlined, ArrowRightOutlined, CloseOutlined } from '@ant-design/icons';
import { GraphKindSwatch } from './GraphLegend';
import { edgeKindOf } from './model';
import type { GraphExplorerLabels } from './labels';
import type { GraphConnection, GraphDetailProperty, GraphDetailSectionContent, GraphEdgeStyle, GraphKindStyle } from './types';

const CONNECTIONS_SHOWN = 20;

export interface GraphDetailSectionProps {
  title: string;
  children: ReactNode;
  className?: string;
}

/** A titled block of the detail panel; a host uses it for its own sections (the evidence quote, the source snippet). */
export function GraphDetailSection({ title, children, className }: GraphDetailSectionProps) {
  return (
    <section className={`lari-graph-detail__section${className ? ` ${className}` : ''}`}>
      <h4 className="lari-graph-detail__section-title">{title}</h4>
      {children}
    </section>
  );
}

export interface GraphDetailPanelProps {
  /** What is open: the node or relation label. */
  title: string;
  /** The kind mark and name of a node; an edge passes `edgeStyle` instead. */
  kindStyle?: GraphKindStyle;
  edgeStyle?: GraphEdgeStyle;
  subtitle?: ReactNode;
  properties?: readonly GraphDetailProperty[];
  /** The host's sections (evidence, source...), shown between the properties and the connections. */
  sections?: readonly GraphDetailSectionContent[];
  /** The other ends of the node's edges. Omit for an edge. */
  connections?: readonly GraphConnection[];
  nodeStyles: ReadonlyMap<string, GraphKindStyle>;
  onSelectNode: (id: string) => void;
  onSelectEdge: (id: string) => void;
  actions?: ReactNode;
  onClose: () => void;
  labels: GraphExplorerLabels;
  className?: string;
}

/**
 * The detail panel of a selection: the header (kind mark, name, close), the properties, the host's sections, the connected nodes
 * (each one selects that node, the relation selects the edge) and the actions. A right-hand column on a wide explorer, an overlay on
 * a medium one and a bottom sheet on a phone, decided by the width of the explorer. Escape closes it.
 */
export function GraphDetailPanel({
  title, kindStyle, edgeStyle, subtitle, properties = [], sections = [], connections, nodeStyles, onSelectNode, onSelectEdge, actions, onClose, labels, className,
}: GraphDetailPanelProps) {
  const [showAll, setShowAll] = useState(false);
  const bodyRef = useRef<HTMLDivElement | null>(null);
  useEffect(() => { setShowAll(false); bodyRef.current?.scrollTo?.({ top: 0 }); }, [title]);
  const shown = connections && !showAll ? connections.slice(0, CONNECTIONS_SHOWN) : connections;

  return (
    <aside
      className={`lari-graph-detail${className ? ` ${className}` : ''}`}
      aria-label={title}
      onKeyDown={(event) => { if (event.key === 'Escape') { event.stopPropagation(); onClose(); } }}
    >
      <header className="lari-graph-detail__header">
        {kindStyle ? <GraphKindSwatch kindStyle={kindStyle} size={20} /> : null}
        <div className="lari-graph-detail__heading">
          <h3 className="lari-graph-detail__title" title={title}>{title}</h3>
          {subtitle ? <div className="lari-graph-detail__subtitle">{subtitle}</div> : null}
        </div>
        <Button type="text" icon={<CloseOutlined aria-hidden />} aria-label={labels.close} onClick={onClose} />
      </header>
      <div className="lari-graph-detail__body" ref={bodyRef}>
        <GraphDetailSection title={labels.properties}>
          <dl className="lari-graph-detail__properties">
            {kindStyle ? (
              <div className="lari-graph-detail__property">
                <dt>{labels.propType}</dt>
                <dd>{kindStyle.label}</dd>
              </div>
            ) : null}
            {edgeStyle ? (
              <div className="lari-graph-detail__property">
                <dt>{labels.propType}</dt>
                <dd>{edgeStyle.label}</dd>
              </div>
            ) : null}
            {properties.map((property) => (
              <div key={property.label} className="lari-graph-detail__property">
                <dt>{property.label}</dt>
                <dd>{property.value}</dd>
              </div>
            ))}
          </dl>
        </GraphDetailSection>
        {sections.map((section) => (
          <GraphDetailSection key={section.key} title={section.title}>{section.content}</GraphDetailSection>
        ))}
        {connections ? (
          <GraphDetailSection title={`${labels.connections} (${connections.length})`}>
            {connections.length === 0 ? <p className="lari-graph-detail__empty">{labels.connectionsNone}</p> : (
              <ul className="lari-graph-detail__connections">
                {shown!.map((connection) => {
                  const style = nodeStyles.get(connection.node.kind);
                  const relation = connection.edge.label || edgeKindOf(connection.edge);
                  return (
                    <li key={connection.edge.id} className="lari-graph-detail__connection">
                      <span className="lari-graph-detail__direction" aria-hidden="true">{connection.direction === 'out' ? <ArrowRightOutlined aria-hidden /> : <ArrowLeftOutlined aria-hidden />}</span>
                      <button type="button" className="lari-graph-detail__relation" onClick={() => onSelectEdge(connection.edge.id)} title={relation}>
                        <span className="lari-graph-sr-only">{connection.direction === 'out' ? labels.outgoing : labels.incoming} </span>
                        {relation}
                      </button>
                      <button type="button" className="lari-graph-detail__node" onClick={() => onSelectNode(connection.node.id)} title={connection.node.label}>
                        {style ? <GraphKindSwatch kindStyle={style} size={14} /> : null}
                        <span className="lari-graph-detail__node-label">{connection.node.label}</span>
                      </button>
                    </li>
                  );
                })}
              </ul>
            )}
            {connections.length > CONNECTIONS_SHOWN && !showAll ? (
              <Button type="link" size="small" onClick={() => setShowAll(true)}>{labels.showAllConnections(String(connections.length))}</Button>
            ) : null}
          </GraphDetailSection>
        ) : null}
      </div>
      {actions ? <footer className="lari-graph-detail__actions">{actions}</footer> : null}
    </aside>
  );
}
