import React, { type ReactNode } from 'react';
import './graphExplorer.css';
import { Badge, Button, Input, Popover, Segmented, Slider, Tooltip } from 'antd';
import { FilterOutlined, FullscreenOutlined, ZoomInOutlined, ZoomOutOutlined } from '@ant-design/icons';
import { GraphEdgeSample, GraphKindSwatch } from './GraphLegend';
import type { GraphExplorerLabels } from './labels';
import type { GraphEdgeStyle, GraphFilters, GraphLayoutMode, GraphLegendEntry, GraphViewMode } from './types';

export interface GraphFilterPopoverProps {
  filters: GraphFilters;
  nodeKinds: readonly GraphLegendEntry[];
  edgeKinds: readonly { kind: string; label: string; count: number; hidden: boolean; style: GraphEdgeStyle }[];
  maxWeight: number;
  onToggleNodeKind: (kind: string) => void;
  onToggleEdgeKind: (kind: string) => void;
  onMinWeight: (weight: number) => void;
  onReset: () => void;
  /** The host's own filters (user, agent, date range, confidence...), rendered after the neutral ones. */
  extra?: ReactNode;
  /** Whether anything differs from "show everything", the host's filters included; enables the reset button. */
  dirty: boolean;
  labels: GraphExplorerLabels;
  formatCount?: (count: number) => string;
  /** The layout switch; shown in the popover on a phone, where the toolbar has no room for it. */
  layout?: GraphLayoutMode;
  onLayout?: (mode: GraphLayoutMode) => void;
}

/** The content of the filters popover: chips for node kinds and relation kinds, a minimum weight, and the host's own filters. */
export function GraphFilterPanel({ filters, nodeKinds, edgeKinds, maxWeight, onToggleNodeKind, onToggleEdgeKind, onMinWeight, onReset, extra, dirty, labels, formatCount = String, layout, onLayout }: GraphFilterPopoverProps) {
  return (
    <div className="lari-graph-filters">
      {layout && onLayout ? (
        <div className="lari-graph-filters__group lari-graph-filters__layout">
          <div className="lari-graph-filters__title">{labels.layoutSwitch}</div>
          <Segmented<GraphLayoutMode> value={layout} onChange={onLayout} block options={[{ value: 'force', label: labels.layoutForce }, { value: 'clusters', label: labels.layoutClusters }]} />
        </div>
      ) : null}
      {nodeKinds.length > 1 ? (
        <fieldset className="lari-graph-filters__group">
          <legend className="lari-graph-filters__title">{labels.nodeTypes}</legend>
          <div className="lari-graph-filters__chips">
            {nodeKinds.map((entry) => (
              <button
                key={entry.kind}
                type="button"
                className={`lari-graph-chip${entry.hidden ? ' lari-graph-chip--off' : ''}`}
                aria-pressed={!entry.hidden}
                onClick={() => onToggleNodeKind(entry.kind)}
              >
                <GraphKindSwatch kindStyle={entry.style} size={14} />
                {entry.label}
                <span className="lari-graph-chip__count">{formatCount(entry.count)}</span>
              </button>
            ))}
          </div>
        </fieldset>
      ) : null}
      {edgeKinds.length > 1 ? (
        <fieldset className="lari-graph-filters__group">
          <legend className="lari-graph-filters__title">{labels.relationTypes}</legend>
          <div className="lari-graph-filters__chips">
            {edgeKinds.map((entry) => (
              <button
                key={entry.kind}
                type="button"
                className={`lari-graph-chip${entry.hidden ? ' lari-graph-chip--off' : ''}`}
                aria-pressed={!entry.hidden}
                onClick={() => onToggleEdgeKind(entry.kind)}
              >
                <GraphEdgeSample edgeStyle={entry.style} />
                {entry.label}
                <span className="lari-graph-chip__count">{formatCount(entry.count)}</span>
              </button>
            ))}
          </div>
        </fieldset>
      ) : null}
      {maxWeight > 0 ? (
        <div className="lari-graph-filters__group">
          <div className="lari-graph-filters__title" id="lari-graph-min-weight">{labels.minimumWeight}: {formatCount(filters.minWeight)}</div>
          <Slider
            min={0}
            max={Math.max(1, Math.ceil(maxWeight))}
            step={maxWeight <= 1 ? 0.05 : 1}
            value={filters.minWeight}
            onChange={onMinWeight}
            aria-labelledby="lari-graph-min-weight"
          />
        </div>
      ) : null}
      {extra ? <div className="lari-graph-filters__group">{extra}</div> : null}
      <Button size="small" onClick={onReset} disabled={!dirty}>{labels.resetFilters}</Button>
    </div>
  );
}

export interface GraphToolbarProps {
  labels: GraphExplorerLabels;
  search: string;
  onSearch: (value: string) => void;
  filterCount: number;
  filterPanel: ReactNode;
  viewMode: GraphViewMode;
  onViewMode: (mode: GraphViewMode) => void;
  layout: GraphLayoutMode;
  onLayout: (mode: GraphLayoutMode) => void;
  onZoomIn: () => void;
  onZoomOut: () => void;
  onFit: () => void;
  /** Host controls shown after the search (a mode switch such as "Memory map" and "Entities and relations", a user select...). */
  leading?: ReactNode;
  /** Host controls at the end of the bar. */
  trailing?: ReactNode;
}

/**
 * The toolbar: search, the filters popover (a badge counts the active filters), the Graph and List switch, the layout switch and the
 * zoom controls (the last two only while the canvas is the view). It wraps on a narrow screen instead of scrolling.
 */
export function GraphToolbar({ labels, search, onSearch, filterCount, filterPanel, viewMode, onViewMode, layout, onLayout, onZoomIn, onZoomOut, onFit, leading, trailing }: GraphToolbarProps) {
  return (
    <div className="lari-graph-toolbar" role="toolbar" aria-label={labels.canvasLabel}>
      {leading}
      <Input.Search
        className="lari-graph-toolbar__search"
        value={search}
        onChange={(event) => onSearch(event.target.value)}
        placeholder={labels.searchPlaceholder}
        aria-label={labels.search}
        allowClear
        onSearch={onSearch}
      />
      <Popover trigger="click" placement="bottomLeft" title={labels.filtersTitle} content={filterPanel} destroyOnHidden={false}>
        <Badge count={filterCount} size="small" offset={[-4, 4]}>
          <Button icon={<FilterOutlined aria-hidden />} aria-label={filterCount > 0 ? `${labels.filters} (${filterCount})` : labels.filters}>{labels.filters}</Button>
        </Badge>
      </Popover>
      <Segmented<GraphViewMode>
        value={viewMode}
        onChange={onViewMode}
        aria-label={labels.viewSwitch}
        options={[{ value: 'graph', label: labels.viewGraph }, { value: 'list', label: labels.viewList }]}
      />
      {viewMode === 'graph' ? (
        <>
          <Segmented<GraphLayoutMode>
            className="lari-graph-toolbar__layout"
            value={layout}
            onChange={onLayout}
            aria-label={labels.layoutSwitch}
            options={[{ value: 'force', label: labels.layoutForce }, { value: 'clusters', label: labels.layoutClusters }]}
          />
          <span className="lari-graph-toolbar__zoom" role="group" aria-label={labels.fit}>
            <Tooltip title={labels.zoomOut}><Button icon={<ZoomOutOutlined aria-hidden />} aria-label={labels.zoomOut} onClick={onZoomOut} /></Tooltip>
            <Tooltip title={labels.zoomIn}><Button icon={<ZoomInOutlined aria-hidden />} aria-label={labels.zoomIn} onClick={onZoomIn} /></Tooltip>
            <Tooltip title={labels.fit}><Button icon={<FullscreenOutlined aria-hidden />} aria-label={labels.fit} onClick={onFit} /></Tooltip>
          </span>
        </>
      ) : null}
      {trailing}
    </div>
  );
}
