import { Grid, Pagination, Spin, Table } from 'antd';
import type { TableProps } from 'antd';
import { Key, ReactNode, RefObject, useCallback, useLayoutEffect, useMemo, useRef, useState } from 'react';

/**
 * A table inside a container narrower than this (pixels) that would still scroll sideways is shown as stacked cards. Above it the
 * table keeps scrolling inside its own container, as before: a full-width table on a laptop is not a clipped one.
 */
export const LARI_TABLE_CARD_CONTAINER_MAX_WIDTH = 720;

/** The element antd scrolls horizontally: `.ant-table-content`, or `.ant-table-body` when the table has a vertical scroll. */
const scrollerOf = (host: HTMLElement): HTMLElement | null => {
  const candidates = host.querySelectorAll<HTMLElement>('.ant-table-content, .ant-table-body');
  for (const candidate of Array.from(candidates)) {
    if (candidate.scrollWidth > candidate.clientWidth + 1) return candidate;
  }
  return null;
};

/**
 * Tracks whether the table inside `hostRef` is clipped by a narrow container: its scroll area is wider than the container and the
 * container is below {@link LARI_TABLE_CARD_CONTAINER_MAX_WIDTH}. While the cards are shown there is no table to measure, so the
 * width the table needed is remembered and the table comes back once the container is at least that wide. Without layout (a
 * server render, a test environment with no `ResizeObserver`) the answer stays "not clipped".
 */
function useClippedByContainer(hostRef: RefObject<HTMLDivElement | null>, enabled: boolean, remeasureKey: unknown): boolean {
  const [neededWidth, setNeededWidth] = useState<number | null>(null);

  const measure = useCallback(() => {
    const host = hostRef.current;
    if (!host) return;
    const width = host.clientWidth;
    setNeededWidth((needed) => {
      if (needed !== null) {
        // The cards are shown: the table returns when the container has grown to the width it needed.
        return width >= needed ? null : needed;
      }
      if (width <= 0 || width >= LARI_TABLE_CARD_CONTAINER_MAX_WIDTH) return null;
      const scroller = scrollerOf(host);
      return scroller ? scroller.scrollWidth : null;
    });
  }, [hostRef]);

  useLayoutEffect(() => {
    if (!enabled) return undefined;
    measure();
    const host = hostRef.current;
    if (!host || typeof ResizeObserver === 'undefined') return undefined;
    const observer = new ResizeObserver(() => measure());
    observer.observe(host);
    return () => observer.disconnect();
  }, [enabled, hostRef, measure, remeasureKey]);

  return enabled && neededWidth !== null;
}

export type LariTableProps<T> = TableProps<T> & {
  /**
   * `auto` (the default) switches to stacked cards on a phone and in a narrow container. `never` keeps the table and lets it
   * scroll sideways inside its own container: use it for reporting tables whose columns are meant to be compared.
   */
  cardLayout?: 'auto' | 'never';
};

/**
 * Drop-in replacement for antd's `Table` for admin lists. On a wide screen it renders the antd table untouched.
 * A horizontally scrolling table hides every column past the first screenful, so below the places where that happens it renders
 * one stacked card per row instead: the first column is the card title, the other columns are label and value pairs, and the
 * actions column sits at the bottom of the card. That applies on a phone (below antd's `sm` breakpoint, 576 px) and, by the width
 * of its own container rather than the viewport, to a table that sits in a narrow card (a half-width card of a dashboard, a side
 * pane) and would otherwise scroll sideways.
 *
 * Tables with row selection fall back to the scrolling table, because cards have no selection column.
 */
export function LariTable<T extends object>({ cardLayout = 'auto', ...props }: LariTableProps<T>) {
  const screens = Grid.useBreakpoint();
  const hostRef = useRef<HTMLDivElement>(null);
  // Reporting tables (usage, cost) are compared across columns: stacked cards destroy that, so they stay a scrolling table.
  const allowCards = cardLayout === 'auto' && !props.rowSelection;
  // `xs` is true only when the viewport matches antd's (max-width: 575px) query.
  const phone = screens.xs === true && allowCards;
  const clipped = useClippedByContainer(hostRef, !phone && allowCards, props.dataSource);
  const cards = phone || clipped;
  return (
    <div ref={hostRef} className="lari-table-host" data-table-mode={cards ? 'cards' : 'table'}>
      {cards ? <LariTableCards {...props} /> : <Table<T> {...props} />}
    </div>
  );
}

type AnyColumn<T> = {
  key?: Key;
  title?: unknown;
  dataIndex?: string | number | readonly (string | number)[];
  render?: (value: unknown, item: T, index: number) => ReactNode;
  sorter?: unknown;
  defaultSortOrder?: 'ascend' | 'descend' | null;
  fixed?: unknown;
};

function cellValue<T extends object>(column: AnyColumn<T>, item: T, index: number): ReactNode {
  const path = column.dataIndex === undefined ? [] : Array.isArray(column.dataIndex) ? column.dataIndex : [column.dataIndex];
  let value: unknown = item;
  for (const segment of path) value = (value as Record<string | number, unknown> | undefined)?.[segment];
  const content = column.render ? column.render(path.length ? value : undefined, item, index) : (value as ReactNode);
  // antd allows render to return { children, props } for spans; cards only need the children.
  if (content && typeof content === 'object' && !Array.isArray(content) && 'children' in content && !('$$typeof' in content)) {
    return (content as { children: ReactNode }).children;
  }
  return content;
}

function isActionsColumn<T>(column: AnyColumn<T>) {
  return column.fixed === 'right' || column.key === 'actions';
}

function LariTableCards<T extends object>({
  dataSource = [],
  columns = [],
  rowKey,
  pagination,
  locale,
  loading,
  onRow,
  expandable,
  rowClassName,
}: TableProps<T>) {
  const [internalPage, setInternalPage] = useState(1);
  const allColumns = columns as AnyColumn<T>[];
  const actionsColumn = allColumns.find(isActionsColumn);
  const dataColumns = allColumns.filter((column) => !isActionsColumn(column));
  const [titleColumn, ...detailColumns] = dataColumns;

  const keyOf = (item: T, index: number): Key => {
    if (typeof rowKey === 'function') return rowKey(item);
    if (typeof rowKey === 'string') return String((item as Record<string, unknown>)[rowKey]);
    return index;
  };

  const sorted = useMemo(() => {
    const sortColumn = dataColumns.find((column) => column.defaultSortOrder && typeof column.sorter === 'function');
    if (!sortColumn) return [...dataSource];
    const compare = sortColumn.sorter as (a: T, b: T) => number;
    const direction = sortColumn.defaultSortOrder === 'descend' ? -1 : 1;
    return [...dataSource].sort((a, b) => direction * compare(a, b));
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [dataSource, columns]);

  const paging = pagination === false ? null : pagination ?? {};
  const pageSize = paging?.pageSize ?? paging?.defaultPageSize ?? 25;
  const total = paging?.total ?? sorted.length;
  // A total larger than the rows in hand means the server pages: show the rows as delivered.
  const serverPaged = paging?.total != null && paging.total > sorted.length;
  const page = paging?.current ?? internalPage;
  const visible = paging && !serverPaged ? sorted.slice((page - 1) * pageSize, page * pageSize) : sorted;

  const emptyText = (locale?.emptyText ?? 'No data') as ReactNode;

  return (
    <Spin spinning={Boolean(loading)}>
      <div className="lari-table-cards">
        {visible.length === 0 ? <div className="lari-table-cards__empty">{emptyText}</div> : null}
        {visible.map((item, index) => {
          const rowProps = onRow?.(item, index) ?? {};
          const extra = rowClassName
            ? typeof rowClassName === 'function' ? rowClassName(item, index, 0) : rowClassName
            : '';
          const expanded = expandable?.expandedRowRender && (expandable.rowExpandable ? expandable.rowExpandable(item) : true)
            ? expandable.expandedRowRender(item, index, 0, true)
            : null;
          return (
            <article
              key={keyOf(item, index)}
              className={['lari-table-cards__card', rowProps.onClick ? 'lari-table-cards__card--selectable' : '', extra].filter(Boolean).join(' ')}
              onClick={rowProps.onClick as never}
              onKeyDown={rowProps.onKeyDown as never}
              tabIndex={rowProps.tabIndex}            >
              {titleColumn ? <div className="lari-table-cards__title">{cellValue(titleColumn, item, index)}</div> : null}
              {detailColumns.length > 0 ? (
                <dl className="lari-table-cards__fields">
                  {detailColumns.map((column, columnIndex) => (
                    <div key={String(column.key ?? columnIndex)} className="lari-table-cards__field">
                      <dt>{column.title as ReactNode}</dt>
                      <dd>{cellValue(column, item, index)}</dd>
                    </div>
                  ))}
                </dl>
              ) : null}
              {expanded ? <div className="lari-table-cards__expanded">{expanded}</div> : null}
              {actionsColumn ? (
                <div className="lari-table-cards__actions" onClick={(event) => event.stopPropagation()}>
                  {cellValue(actionsColumn, item, index)}
                </div>
              ) : null}
            </article>
          );
        })}
        {paging ? (
          <Pagination
            className="lari-table-cards__pagination"
            size="small"
            current={page}
            pageSize={pageSize}
            total={total}
            showSizeChanger={false}
            hideOnSinglePage
            onChange={(next, size) => {
              setInternalPage(next);
              paging.onChange?.(next, size);
            }}
          />
        ) : null}
      </div>
    </Spin>
  );
}
