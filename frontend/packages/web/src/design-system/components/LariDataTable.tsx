import { Button, Input, Pagination, Select, Tooltip } from 'antd';
import type { TableColumnsType } from 'antd';
import { ArrowDownOutlined, ArrowUpOutlined, DeleteOutlined, EditOutlined, PlusOutlined } from '@ant-design/icons';
import { useEffect, useMemo, useRef, useState } from 'react';
import { LariDensity, useLariDensity } from '../theme/LariDensity';
import { LariAlert } from './LariAlert';
import { LariDrawer } from './LariDrawer';
import { LariEmptyState } from './LariEmptyState';
import { LariRowActions } from './LariRowActions';
import type { LariRowAction } from './LariRowActions';
import {
  TIER_LG_MIN,
  chooseLayout,
  compareSortValues,
  EXPAND_COLUMN_WIDTH,
  KIND_MIN_WIDTH,
  planColumns,
  resolveColumns,
  rowsTierFor,
  tierFor,
} from './dataTable/columnPlan';
import { DataTableRows, FieldValue } from './dataTable/DataTableRows';
import { DataTableTable, columnKeyOf, type SortState } from './dataTable/DataTableTable';
import type { LariDataTableColumn, LariDataTableProps, RowContext } from './dataTable/types';
import { useContainerWidth } from './dataTable/useContainerWidth';

export type {
  LariDataTableChipFilter,
  LariDataTableColumn,
  LariDataTableColumnKind,
  LariDataTableDetail,
  LariDataTableGroupBy,
  LariDataTableProps,
  LariDataTableRowTitle,
  LariDataTableState,
} from './dataTable/types';
export type { LariColumnPriority, LariColumnRole, LariTableLayout } from './dataTable/columnPlan';

/** One page holds up to 25 rows; a list that fits on one page shows no pager. */
const DEFAULT_PAGE_SIZE = 25;

/** Width of the docked detail panel and the space between it and the list. */
const DETAIL_PANEL_WIDTH = 360;
const DETAIL_PANEL_GAP = 16;

/**
 * Props that make an antd table scroll horizontally inside its own container with a sticky header.
 *
 * @deprecated Scrolling sideways is not the console's pattern any more. `LariDataTable` no longer uses these props; they stay
 * only so that a screen still on a raw antd `Table` keeps compiling until it moves to `LariDataTable`.
 */
export const LARI_TABLE_SCROLL_PROPS = {
  scroll: { x: 'max-content' },
  tableLayout: 'auto',
  sticky: true,
} as const;

/**
 * Maps a LariDataTable column definition (kind, preferred width, sortValue) to an antd column, for the screens that still render a
 * raw antd `Table` (the audit trail panel). `LariDataTable` itself does not use it.
 */
export function toTableColumn<T>(column: LariDataTableColumn<T>): TableColumnsType<T>[number] {
  const { kind } = column;
  const minWidth = column.minWidth ?? (kind ? KIND_MIN_WIDTH[kind] : undefined);
  return {
    title: column.header,
    key: column.key ?? column.header,
    align: column.align ?? (kind === 'money' || kind === 'number' ? 'right' : undefined),
    width: column.width ?? (kind === 'actions' ? 92 : minWidth),
    fixed: kind === 'actions' ? ('right' as const) : undefined,
    className: kind ? `lari-data-table__cell--${kind}` : undefined,
    render: (_value, item) => {
      const content = column.render(item);
      if (kind !== 'text') return content;
      const text = typeof content === 'string' || typeof content === 'number' ? String(content) : null;
      const node = <span className="lari-data-table__text">{content}</span>;
      return text ? <Tooltip title={text}>{node}</Tooltip> : node;
    },
    ...(column.sortValue
      ? { sorter: (a: T, b: T) => compareSortValues(column.sortValue!(a), column.sortValue!(b)) }
      : {}),
  };
}

const sortRows = <T,>(rows: readonly T[], column: LariDataTableColumn<T> | undefined, direction: SortState['direction']): T[] => {
  if (!column?.sortValue) return [...rows];
  const factor = direction === 'descend' ? -1 : 1;
  const sortValue = column.sortValue;
  return [...rows].sort((left, right) => factor * compareSortValues(sortValue(left), sortValue(right)));
};

/**
 * Shared list primitive for management and reporting screens. It adapts to the width of its own container and never scrolls
 * sideways:
 * - `rows` (a record row: title, status, label/value fields, one primary action) for lists of entities;
 * - `table` (a real table whose columns leave by priority into a row detail) for numbers compared across rows;
 * - `detail` adds a master-detail panel (docked from 960 px of container width, a drawer below) for investigative screens.
 * Call sites written for the earlier table contract (`columns`, `onEdit`, `onDelete`, `rowActions`, `getSearchText`, ...) keep
 * working: roles and priorities are derived from each column's `kind`.
 */
export function LariDataTable<T>({
  newLabel,
  onNew,
  toolbarExtra,
  filters,
  canCreate = true,
  items,
  getKey,
  columns,
  onEdit,
  onSelect,
  isActive,
  onDelete,
  canDelete,
  canEdit,
  getRowLabel,
  rowActions,
  maxRowActions,
  expandedRow,
  emptyState,
  rowClassName,
  summary,
  searchPlaceholder = 'Search…',
  getSearchText,
  pageSize = DEFAULT_PAGE_SIZE,
  loading = false,
  density: densityProp,
  narrowLayout,
  layout = 'auto',
  rowTitle,
  detail,
  chipFilter,
  groupBy,
  state,
  defaultSort,
  itemNoun = 'items',
  'aria-label': ariaLabel,
  containerWidth,
}: LariDataTableProps<T>) {
  const ambientDensity = useLariDensity();
  const density = densityProp ?? ambientDensity;
  const rootRef = useRef<HTMLDivElement>(null);
  const width = useContainerWidth(rootRef, containerWidth);
  const tier = tierFor(width);
  const docked = Boolean(detail) && width >= TIER_LG_MIN;

  const [query, setQuery] = useState('');
  const [chip, setChip] = useState<string | null>(null);
  const [sort, setSort] = useState<SortState | null>(defaultSort ?? null);
  const [currentPage, setCurrentPage] = useState(1);
  const [selectedKey, setSelectedKey] = useState<string | null>(null);

  const status = state?.status ?? (loading ? 'loading' : 'ready');

  useEffect(() => {
    // A new result can have fewer pages than the previous one. Keep the user on a valid page.
    setCurrentPage(1);
  }, [items, query, chip, sort]);

  const resolved = useMemo(() => resolveColumns(columns), [columns]);
  const effectiveLayout = chooseLayout(narrowLayout === 'scroll' && layout === 'auto' ? 'table' : layout, columns, Boolean(detail));

  const searched = useMemo(() => {
    if (!getSearchText || !query.trim()) return items;
    const needle = query.trim().toLowerCase();
    return items.filter((item) => getSearchText(item).toLowerCase().includes(needle));
  }, [getSearchText, items, query]);

  const chipCounts = useMemo(() => {
    const counts = new Map<string, number>();
    if (!chipFilter) return counts;
    for (const item of searched) counts.set(chipFilter.get(item), (counts.get(chipFilter.get(item)) ?? 0) + 1);
    return counts;
  }, [chipFilter, searched]);

  const filtered = useMemo(
    () => (chipFilter && chip !== null ? searched.filter((item) => chipFilter.get(item) === chip) : searched),
    [chip, chipFilter, searched],
  );

  const sortColumn = sort ? columns.find((column) => columnKeyOf(column) === sort.key) : undefined;
  const ordered = useMemo(
    () => (sort ? sortRows(filtered, sortColumn, sort.direction) : filtered),
    [filtered, sort, sortColumn],
  );

  const pageRows = useMemo(
    () => (ordered.length > pageSize ? ordered.slice((currentPage - 1) * pageSize, currentPage * pageSize) : ordered),
    [currentPage, ordered, pageSize],
  );

  const groupCounts = useMemo(() => {
    const counts = new Map<string, number>();
    if (!groupBy) return counts;
    for (const item of ordered) counts.set(groupBy.get(item), (counts.get(groupBy.get(item)) ?? 0) + 1);
    return counts;
  }, [groupBy, ordered]);

  const groupedRows = useMemo(() => {
    if (!groupBy || effectiveLayout !== 'rows') return pageRows;
    const order: string[] = [];
    const byGroup = new Map<string, T[]>();
    for (const item of pageRows) {
      const key = groupBy.get(item);
      if (!byGroup.has(key)) {
        byGroup.set(key, []);
        order.push(key);
      }
      byGroup.get(key)!.push(item);
    }
    return order.flatMap((key) => byGroup.get(key)!);
  }, [effectiveLayout, groupBy, pageRows]);

  const selectedItem = selectedKey === null ? undefined : items.find((item) => getKey(item) === selectedKey);

  const open = onSelect || onEdit || detail
    ? (item: T) => {
      if (detail) setSelectedKey(getKey(item));
      (onSelect ?? onEdit)?.(item);
    }
    : undefined;

  const hasBuiltInActions = Boolean(onEdit || onDelete || rowActions);
  const actionsOf = (item: T): LariRowAction[] => {
    const actions: LariRowAction[] = [];
    if (onEdit && (canEdit ? canEdit(item) : true)) {
      actions.push({ key: 'edit', label: 'Edit', icon: <EditOutlined />, primary: true, onClick: () => onEdit(item) });
    }
    if (rowActions) actions.push(...rowActions(item));
    if (onDelete && (canDelete ? canDelete(item) : true)) {
      actions.push({ key: 'delete', label: 'Delete', icon: <DeleteOutlined />, danger: true, onClick: () => onDelete(item) });
    }
    return actions;
  };

  const ctx: RowContext<T> = {
    keyOf: getKey,
    label: (item) => getRowLabel?.(item),
    titleOf: rowTitle,
    open,
    opensWithKeyboardOnly: Boolean(onSelect || detail),
    actionsOf,
    maxRowActions,
    isActive: (item) => Boolean(isActive?.(item)) || (detail !== undefined && selectedKey === getKey(item)),
    rowClassName,
    expandedRow,
    tier,
  };

  const listWidth = docked ? width - DETAIL_PANEL_WIDTH - DETAIL_PANEL_GAP : width;
  const dataEntries = resolved.filter((entry) => entry.role !== 'actions');
  const actionColumns = resolved.filter((entry) => entry.role === 'actions');
  const detailColumns = resolved.filter((entry) => entry.role === 'detail');
  const reserved = (hasBuiltInActions ? KIND_MIN_WIDTH.actions : 0) + actionColumns.length * KIND_MIN_WIDTH.actions + EXPAND_COLUMN_WIDTH;
  const plan = useMemo(() => planColumns(dataEntries, listWidth, reserved), [dataEntries, listWidth, reserved]);

  const sortable = columns.filter((column) => column.sortValue);
  const demotedSortable = plan.demoted.some((entry) => entry.column.sortValue);
  const showSortSelect = sortable.length > 0 && (effectiveLayout === 'rows' || demotedSortable);

  const toggleSort = (key: string) => setSort((previous) => {
    const first = columns.find((column) => columnKeyOf(column) === key)?.firstSort ?? 'ascend';
    if (previous?.key !== key) return { key, direction: first };
    if (previous.direction === first) return { key, direction: first === 'ascend' ? 'descend' : 'ascend' };
    return null;
  });

  const filtersActive = query.trim() !== '' || chip !== null;
  const liveText = filtersActive
    ? `${ordered.length} of ${items.length} ${itemNoun} shown`
    : `${items.length} ${itemNoun}`;

  // A toolbar whose only filter is the sort control keeps it on the line of the search instead of giving it a line of its own.
  const sortOnly = !chipFilter && !filters && showSortSelect;
  const toolbarVisible = getSearchText || toolbarExtra || filters || (canCreate && onNew && newLabel);

  const clearFilters = () => {
    setQuery('');
    setChip(null);
  };

  const emptyNode = (() => {
    if (items.length > 0) {
      return (
        <LariEmptyState
          title="Nothing matches"
          description={query.trim() ? `No results for "${query}".` : 'No item matches the selected filter.'}
          action={{ label: 'Clear filters', onClick: clearFilters }}
        />
      );
    }
    if (state?.empty) {
      return (
        <LariEmptyState title={state.empty.title} description={state.empty.description} action={state.empty.action} />
      );
    }
    if (emptyState) return <>{emptyState}</>;
    return <LariEmptyState>No data</LariEmptyState>;
  })();

  const body = (() => {
    if (status === 'loading') {
      return (
        <ul className="lari-dt-skeleton" aria-busy="true" aria-label="Loading">
          {[0, 1, 2].map((index) => <li key={index} className="lari-dt-skeleton__row" />)}
        </ul>
      );
    }
    if (status === 'error') {
      return (
        <div role="alert" className="lari-dt-error">
          <div className="lari-dt-error__text">{state?.error ?? 'The list could not be loaded.'}</div>
          {state?.onRetry ? <Button onClick={state.onRetry}>Retry</Button> : null}
        </div>
      );
    }
    if (ordered.length === 0) return <div className="lari-dt-empty">{emptyNode}</div>;
    return effectiveLayout === 'table' ? (
      <DataTableTable<T>
        rows={pageRows}
        plan={plan}
        actionColumns={actionColumns}
        detailColumns={detailColumns}
        hasBuiltInActions={hasBuiltInActions}
        ctx={ctx}
        ariaLabel={ariaLabel}
        sort={sort}
        onSort={toggleSort}
        summary={summary ? summary(pageRows) : undefined}
      />
    ) : (
      <>
        <DataTableRows<T>
          rows={groupedRows}
          columns={resolved}
          ctx={ctx}
          ariaLabel={ariaLabel}
          group={groupBy}
          groupCounts={groupCounts}
        />
        {summary ? <div className="lari-dt-summary">{summary(pageRows)}</div> : null}
      </>
    );
  })();

  const detailView = detail && selectedItem !== undefined ? detail.render(selectedItem) : null;
  const detailBody = detailView && selectedItem !== undefined ? (
    <div className="lari-dt-detail__body">
      <dl className="lari-dt-fields">
        {detailView.fields.map(([label, value]) => (
          <div key={label} className="lari-dt-fields__pair">
            <dt>{label}</dt>
            <dd><FieldValue>{value}</FieldValue></dd>
          </div>
        ))}
      </dl>
      <div className="lari-dt-detail__actions">
        <LariRowActions actions={actionsOf(selectedItem)} rowLabel={getRowLabel?.(selectedItem)} max={Number.MAX_SAFE_INTEGER} />
      </div>
    </div>
  ) : null;

  const content = (
    <div
      ref={rootRef}
      className={['lari-data-table', 'lari-dt', density === 'compact' ? 'lari-dt--compact' : ''].filter(Boolean).join(' ')}
      data-layout={effectiveLayout}
      data-tier={tier}
      data-list-tier={rowsTierFor(listWidth, resolved.filter((entry) => entry.role === 'meta').length)}
      data-docked={docked ? 'true' : undefined}
      data-state={status}
    >
      {toolbarVisible || chipFilter || showSortSelect ? (
        <div className="lari-dt-toolbar">
          {getSearchText || toolbarExtra || (canCreate && onNew && newLabel) ? (
            <div className="lari-dt-toolbar__main">
              {getSearchText ? (
                <Input.Search
                  value={query}
                  onChange={(event) => setQuery(event.target.value)}
                  placeholder={searchPlaceholder}
                  aria-label={searchPlaceholder}
                  allowClear
                  className="lari-dt-search"
                />
              ) : <span />}
              {toolbarExtra || (canCreate && onNew && newLabel) ? (
                <div className={['lari-dt-toolbar__actions lari-data-table__toolbar-actions', sortOnly ? 'lari-dt-toolbar__actions--last' : ''].filter(Boolean).join(' ')}>
                  {toolbarExtra}
                  {canCreate && onNew && newLabel ? (
                    <Button type="primary" icon={<PlusOutlined />} onClick={onNew}>{newLabel}</Button>
                  ) : null}
                </div>
              ) : null}
            </div>
          ) : null}
          {chipFilter || filters || showSortSelect ? (
            <div className={sortOnly ? 'lari-dt-toolbar__filters lari-dt-toolbar__filters--sort-only' : 'lari-dt-toolbar__filters'}>
              {chipFilter ? (
                <div role="group" aria-label={chipFilter.label} className="lari-dt-chips">
                  <button type="button" className="lari-dt-chip" aria-pressed={chip === null} onClick={() => setChip(null)}>
                    All <span className="lari-dt-chip__count">{searched.length}</span>
                  </button>
                  {chipFilter.options.map((option) => (
                    <button
                      key={option.value}
                      type="button"
                      className="lari-dt-chip"
                      aria-pressed={chip === option.value}
                      onClick={() => setChip(chip === option.value ? null : option.value)}
                    >
                      {option.label} <span className="lari-dt-chip__count">{chipCounts.get(option.value) ?? 0}</span>
                    </button>
                  ))}
                </div>
              ) : null}
              {filters}
              {showSortSelect ? (
                <div className="lari-dt-sort-control">
                  <Select
                    aria-label="Sort by"
                    placeholder="Sort by"
                    allowClear
                    className="lari-dt-sort-control__select"
                    value={sort?.key}
                    options={sortable.map((column) => ({ value: columnKeyOf(column), label: column.header }))}
                    onChange={(value: string | undefined) => setSort(value ? { key: value, direction: sort?.direction ?? 'ascend' } : null)}
                  />
                  <Button
                    icon={sort?.direction === 'descend' ? <ArrowDownOutlined /> : <ArrowUpOutlined />}
                    disabled={!sort}
                    aria-label={`Sort direction: ${sort?.direction === 'descend' ? 'descending' : 'ascending'}. Activate to reverse.`}
                    onClick={() => setSort((previous) => (previous ? { key: previous.key, direction: previous.direction === 'ascend' ? 'descend' : 'ascend' } : previous))}
                  />
                </div>
              ) : null}
            </div>
          ) : null}
        </div>
      ) : null}

      <div role="status" className="sr-only">{liveText}</div>
      {status === 'partial' ? (
        <LariAlert tone="warning" action={state?.onRetry ? { label: 'Retry', onClick: state.onRetry } : undefined}>
          {state?.error ?? 'Some data could not be loaded. The list below may be incomplete.'}
        </LariAlert>
      ) : null}

      <div className={docked ? 'lari-dt-layout lari-dt-layout--docked' : 'lari-dt-layout'}>
        <div className="lari-dt-list" aria-busy={status === 'loading' ? true : undefined}>
          {body}
          {status !== 'loading' && status !== 'error' && ordered.length > pageSize ? (
            <Pagination
              className="lari-dt-pagination"
              size="small"
              current={currentPage}
              pageSize={pageSize}
              total={ordered.length}
              showSizeChanger={false}
              showTotal={(total) => `${total} item${total === 1 ? '' : 's'}`}
              onChange={(page) => setCurrentPage(page)}
            />
          ) : null}
        </div>
        {docked ? (
          <aside className="lari-dt-detail" aria-label="Details">
            {detailView ? <h3 className="lari-dt-detail__title" tabIndex={-1}>{detailView.title}</h3> : null}
            {detailBody ?? <p className="lari-dt-detail__hint">{detail?.emptyHint ?? 'Select a row to see its details.'}</p>}
          </aside>
        ) : null}
      </div>
      {detail && !docked && detailView ? (
        <LariDrawer title={detailView.title} onClose={() => setSelectedKey(null)} width={tier === 'xs' ? '100%' : 420}>
          {detailBody}
        </LariDrawer>
      ) : null}
    </div>
  );

  return densityProp && densityProp !== ambientDensity
    ? <LariDensity density={densityProp}>{content}</LariDensity>
    : content;
}

