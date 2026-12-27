import { Button, Input, Pagination, Select, Tooltip } from 'antd';
import type { TableColumnsType } from 'antd';
import { ArrowDownOutlined, ArrowUpOutlined, DeleteOutlined, EditOutlined, PlusOutlined } from '@ant-design/icons';
import { useEffect, useId, useMemo, useRef, useState } from 'react';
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
  tableFits,
  tierFor,
} from './dataTable/columnPlan';
import { DataTableRows, FieldValue } from './dataTable/DataTableRows';
import { DataTableTable, columnKeyOf, type SortState } from './dataTable/DataTableTable';
import type { LariDataTableColumn, LariDataTableProps, RowContext } from './dataTable/types';
import { useContainerWidth } from './dataTable/useContainerWidth';
import { useTableUrlState } from './dataTable/urlState';

export { LariUrlStateProvider, useLariUrlState } from './dataTable/urlState';
export type { LariUrlState } from './dataTable/urlState';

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
import { t, tn } from '../../i18n';
export type { LariColumnPriority, LariColumnRole, LariTableLayout } from './dataTable/columnPlan';

/** One page holds up to 25 rows; a list that fits on one page shows no pager. */
const DEFAULT_PAGE_SIZE = 25;

/** A shorter list is read at a glance, so it gets no search. */
const DEFAULT_SEARCH_MIN_ITEMS = 10;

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
/** The singular of a regular English plural ("runs" gives "run", "memories" gives "memory"); a noun with no plural ending stays as it is. */
function singularOf(noun: string): string {
  if (/[^aeiou]ies$/i.test(noun)) return `${noun.slice(0, -3)}y`;
  if (/[^s]s$/i.test(noun)) return noun.slice(0, -1);
  return noun;
}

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
  searchPlaceholder = t('Search…'),
  getSearchText,
  searchMinItems = DEFAULT_SEARCH_MIN_ITEMS,
  pageSize = DEFAULT_PAGE_SIZE,
  loading = false,
  density: densityProp,
  narrowLayout,
  layout = 'auto',
  rowTitle,
  detail,
  chipFilter,
  defaultChip,
  groupBy,
  state,
  defaultSort,
  sortSelect = 'auto',
  itemNoun = 'items',
  itemNounSingular,
  stateKey,
  'aria-label': ariaLabel,
  containerWidth,
}: LariDataTableProps<T>) {
  const ambientDensity = useLariDensity();
  const density = densityProp ?? ambientDensity;
  const rootRef = useRef<HTMLDivElement>(null);
  const sortHintId = useId();
  const width = useContainerWidth(rootRef, containerWidth);
  const tier = tierFor(width);
  const docked = Boolean(detail) && width >= TIER_LG_MIN;

  const urlState = useTableUrlState(stateKey);
  const [localQuery, setLocalQuery] = useState('');
  const [localChip, setLocalChip] = useState<string | null>(defaultChip ?? null);
  const [sort, setSort] = useState<SortState | null>(defaultSort ?? null);
  const [localPage, setLocalPage] = useState(1);
  const [selectedKey, setSelectedKey] = useState<string | null>(null);

  // With a `stateKey` and a host that provides the URL, the search, the chip filter and the page live in the address bar.
  const query = urlState ? urlState.query : localQuery;
  const chipValue = urlState ? urlState.chip : localChip;
  const chip = chipFilter && chipValue !== null && !chipFilter.options.some((option) => option.value === chipValue) ? null : chipValue;
  const requestedPage = urlState ? urlState.page : localPage;
  const setQuery = (next: string) => (urlState ? urlState.write({ query: next, page: null }) : setLocalQuery(next));
  const setChip = (next: string | null) => (urlState ? urlState.write({ chip: next, page: null }) : setLocalChip(next));
  const setCurrentPage = (next: number) => (urlState ? urlState.write({ page: next }) : setLocalPage(next));

  const status = state?.status ?? (loading ? 'loading' : 'ready');

  useEffect(() => {
    // A new result can have fewer pages than the previous one. Keep the user on a valid page. A list that keeps its page in the
    // URL must not reset it when the first result arrives, so there the page is clamped at render and reset only by the controls.
    if (!urlState) setLocalPage(1);
  }, [items, query, chip, sort, urlState]);

  const previousSort = useRef(sort);
  useEffect(() => {
    if (previousSort.current === sort) return;
    previousSort.current = sort;
    // Only a change of the sort resets the page of a list that keeps it in the URL.
    if (urlState) urlState.write({ page: null });
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [sort]);

  const resolved = useMemo(() => resolveColumns(columns), [columns]);
  const hasBuiltInActions = Boolean(onEdit || onDelete || rowActions);
  const listWidth = docked ? width - DETAIL_PANEL_WIDTH - DETAIL_PANEL_GAP : width;
  const dataEntries = useMemo(() => resolved.filter((entry) => entry.role !== 'actions'), [resolved]);
  const actionColumns = useMemo(() => resolved.filter((entry) => entry.role === 'actions'), [resolved]);
  const reserved = (hasBuiltInActions ? KIND_MIN_WIDTH.actions : 0) + actionColumns.length * KIND_MIN_WIDTH.actions + EXPAND_COLUMN_WIDTH;
  // The numeric table never scrolls sideways and never starves its title: when the columns that must stay (priority 1) do not
  // fit the container, the list is shown as record rows, where the fields stack under the title.
  const requestedLayout = chooseLayout(narrowLayout === 'scroll' && layout === 'auto' ? 'table' : layout, columns, Boolean(detail));
  const effectiveLayout = requestedLayout === 'table' && !tableFits(dataEntries, listWidth, reserved) ? 'rows' : requestedLayout;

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

  const lastPage = Math.max(1, Math.ceil(ordered.length / pageSize));
  const currentPage = Math.min(requestedPage, lastPage);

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

  const actionsOf = (item: T): LariRowAction[] => {
    const actions: LariRowAction[] = [];
    if (onEdit && (canEdit ? canEdit(item) : true)) {
      actions.push({ key: 'edit', label: t('Edit'), icon: <EditOutlined aria-hidden />, primary: true, onClick: () => onEdit(item) });
    }
    if (rowActions) actions.push(...rowActions(item));
    if (onDelete && (canDelete ? canDelete(item) : true)) {
      actions.push({ key: 'delete', label: t('Delete'), icon: <DeleteOutlined aria-hidden />, danger: true, onClick: () => onDelete(item) });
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

  const detailColumns = resolved.filter((entry) => entry.role === 'detail');
  const plan = useMemo(() => planColumns(dataEntries, listWidth, reserved), [dataEntries, listWidth, reserved]);

  const sortable = columns.filter((column) => column.sortValue);
  const demotedSortable = plan.demoted.some((entry) => entry.column.sortValue);
  // One or two rows read at a glance: a sort control would be noise, unless a sort is already in force.
  const showSortSelect = sortable.length > 0 && (items.length > 2 || sort !== null)
    && (effectiveLayout === 'rows' || demotedSortable || (sortSelect === 'multiple' && sortable.length >= 2));

  const toggleSort = (key: string) => setSort((previous) => {
    const first = columns.find((column) => columnKeyOf(column) === key)?.firstSort ?? 'ascend';
    if (previous?.key !== key) return { key, direction: first };
    if (previous.direction === first) return { key, direction: first === 'ascend' ? 'descend' : 'ascend' };
    return null;
  });

  // Without a chosen column the button starts the sort on the first sortable column, so it is never inert.
  const firstSortable = sortable[0];
  const sortHint = sort
    ? (sort.direction === 'descend' ? t('Descending. Activate to reverse.') : t('Ascending. Activate to reverse.'))
    : t("Showing the list's own order. Activate to sort by {column}.", { column: firstSortable?.header ?? t('a column') });

  const filtersActive = query.trim() !== '' || chip !== null;
  const countedNoun = items.length === 1 ? itemNounSingular ?? singularOf(itemNoun) : itemNoun;
  const liveText = filtersActive
    ? t('{shown} of {total} {noun} shown', { shown: ordered.length, total: items.length, noun: t(countedNoun) })
    : `${items.length} ${t(countedNoun)}`;

  // A toolbar whose only filter is the sort control keeps it on the line of the search instead of giving it a line of its own.
  const sortOnly = !chipFilter && !filters && showSortSelect;
  // A search that is already filtering (typed, or read from the address) stays, so it can be cleared.
  const searchShown = Boolean(getSearchText) && (items.length >= searchMinItems || query !== '');
  const toolbarVisible = searchShown || toolbarExtra || filters || (canCreate && onNew && newLabel);

  const clearFilters = () => {
    setQuery('');
    setChip(null);
  };

  const emptyNode = (() => {
    if (items.length > 0) {
      return (
        <LariEmptyState
          title={t('Nothing matches')}
          description={query.trim() ? t('No results for "{query}".', { query }) : t('No item matches the selected filter.')}
          action={{ label: t('Clear filters'), onClick: clearFilters }}
        />
      );
    }
    if (state?.empty) {
      return (
        <LariEmptyState title={state.empty.title} description={state.empty.description} action={state.empty.action} />
      );
    }
    if (emptyState) return <>{emptyState}</>;
    return <LariEmptyState>{t('No data')}</LariEmptyState>;
  })();

  const body = (() => {
    if (status === 'loading') {
      return (
        <ul className="lari-dt-skeleton" aria-busy="true" aria-label={t('Loading')}>
          {[0, 1, 2].map((index) => <li key={index} className="lari-dt-skeleton__row" />)}
        </ul>
      );
    }
    if (status === 'error') {
      return (
        <div role="alert" className="lari-dt-error">
          <div className="lari-dt-error__text">{state?.error ?? t('The list could not be loaded.')}</div>
          {state?.onRetry ? <Button onClick={state.onRetry}>{t('Retry')}</Button> : null}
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
          group={groupBy && query.trim() ? { get: groupBy.get, label: groupBy.label } : groupBy}
          groupCounts={groupCounts}
        />
        {summary ? <div className="lari-dt-summary">{summary(pageRows)}</div> : null}
      </>
    );
  })();

  const detailView = detail && selectedItem !== undefined ? detail.render(selectedItem) : null;
  const DetailHeading = `h${detail?.headingLevel ?? 2}` as const;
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
          {searchShown || toolbarExtra || (canCreate && onNew && newLabel) ? (
            <div className="lari-dt-toolbar__main">
              {searchShown ? (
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
                    <Button type="primary" icon={<PlusOutlined aria-hidden />} onClick={onNew}>{newLabel}</Button>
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
                    {t('All')} <span className="lari-dt-chip__count">{searched.length}</span>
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
                    aria-label={t('Sort by')}
                    placeholder={t('Sort by')}
                    allowClear
                    className="lari-dt-sort-control__select"
                    value={sort?.key}
                    options={sortable.map((column) => ({ value: columnKeyOf(column), label: column.header }))}
                    onChange={(value: string | undefined) => setSort(value ? { key: value, direction: sort?.direction ?? 'ascend' } : null)}
                  />
                  <Tooltip title={sortHint} trigger={['hover', 'focus']}>
                    <Button
                      icon={sort?.direction === 'descend' ? <ArrowDownOutlined aria-hidden /> : <ArrowUpOutlined aria-hidden />}
                      aria-label={t('Sort direction')}
                      aria-describedby={sortHintId}
                      onClick={() => setSort((previous) => {
                        if (previous) return { key: previous.key, direction: previous.direction === 'ascend' ? 'descend' : 'ascend' };
                        return firstSortable ? { key: columnKeyOf(firstSortable), direction: firstSortable.firstSort ?? 'ascend' } : previous;
                      })}
                    />
                  </Tooltip>
                  <span id={sortHintId} className="sr-only">{sortHint}</span>
                </div>
              ) : null}
            </div>
          ) : null}
        </div>
      ) : null}

      <div role="status" className="sr-only">{liveText}</div>
      {status === 'partial' ? (
        <LariAlert tone="warning" action={state?.onRetry ? { label: t('Retry'), onClick: state.onRetry } : undefined}>
          {state?.error ?? t('Some data could not be loaded. The list below may be incomplete.')}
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
              showTotal={(total) => tn(total, '{count} item', '{count} items', { count: total })}
              onChange={(page) => setCurrentPage(page)}
            />
          ) : null}
        </div>
        {docked ? (
          <aside className="lari-dt-detail" aria-label={t('Details')}>
            {detailView ? <DetailHeading className="lari-dt-detail__title" tabIndex={-1}>{detailView.title}</DetailHeading> : null}
            {detailBody ?? <p className="lari-dt-detail__hint">{detail?.emptyHint ?? t('Select a row to see its details.')}</p>}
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

