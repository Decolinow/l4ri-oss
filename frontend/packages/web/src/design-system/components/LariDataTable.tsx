import { Button, Flex, Input, Tooltip } from 'antd';
import type { TableColumnsType } from 'antd';
import { DeleteOutlined, EditOutlined, PlusOutlined } from '@ant-design/icons';
import { KeyboardEvent, ReactNode, useEffect, useMemo, useState } from 'react';
import { LariDensity, useLariDensity } from '../theme/LariDensity';
import { LariRowActions } from './LariRowActions';
import { LariTable } from './LariTable';
import type { LariRowAction } from './LariRowActions';

export interface LariDataTableColumn<T> {
  header: string;
  render: (item: T) => ReactNode;
  className?: string;
  key?: string;
  /** When provided, enables real column sorting using this comparable value. */
  sortValue?: (item: T) => string | number | boolean | null | undefined;
  align?: 'left' | 'right' | 'center';
  width?: number | string;
  /**
   * Column preset. `text` truncates with an ellipsis and a tooltip, `money` and
   * `number` right-align with tabular numerals (a count, a duration, a token
   * total), `date` and `status` never wrap, and
   * `actions` pins the column to the right edge while the table scrolls.
   * Columns without a kind render exactly as before.
   */
  kind?: LariDataTableColumnKind;
  /** Preferred width in pixels; defaults to a sensible value for the `kind`. */
  minWidth?: number;
}

export type LariDataTableColumnKind = 'text' | 'money' | 'number' | 'date' | 'status' | 'actions';

const KIND_MIN_WIDTH: Record<LariDataTableColumnKind, number | undefined> = {
  text: 160,
  money: 112,
  number: 96,
  date: 112,
  status: 96,
  actions: undefined,
};

export interface LariDataTableProps<T> {
  newLabel?: string;
  onNew?: () => void;
  /**
   * Secondary toolbar controls (import, refresh) rendered before the primary
   * "new" button. Keep them default or link buttons: the toolbar has one primary action.
   */
  toolbarExtra?: ReactNode;
  canCreate?: boolean;
  items: T[];
  getKey: (item: T) => string;
  columns: LariDataTableColumn<T>[];
  onEdit?: (item: T) => void;
  onSelect?: (item: T) => void;
  isActive?: (item: T) => boolean;
  onDelete?: (item: T) => void;
  canDelete?: (item: T) => boolean;
  canEdit?: (item: T) => boolean;
  /**
   * Names a row for its action buttons. When provided, the edit and delete
   * buttons read "Edit <label>" and "Delete <label>" (accessible name and
   * tooltip) so they are distinguishable from row to row. Without it they stay
   * plain "Edit" and "Delete".
   */
  getRowLabel?: (item: T) => string;
  /**
   * Extra per-row actions, rendered after Edit and before Delete in the same
   * Actions column. Together with `onEdit`/`onDelete` they follow the
   * LariRowActions rules (inline primary, overflow menu, danger last).
   */
  rowActions?: (item: T) => LariRowAction[];
  /**
   * Secondary details of a row (rarely used prices, long notes) shown in an expandable row under it, so the main
   * columns stay narrow. Return `null` for a row with nothing more to show: it gets no expand control.
   */
  expandedRow?: (item: T) => ReactNode;
  /** Maximum inline controls in the Actions column before the rest move to a menu. Defaults to 2. */
  maxRowActions?: number;
  /** Width of the Actions column in pixels; raise it when an action shows its label. Defaults to 92. */
  actionsColumnWidth?: number;
  emptyState?: ReactNode;
  /** Adds a class to a row, for example to emphasise an overdue item. */
  rowClassName?: (item: T) => string | undefined;
  /** Rendered under the rows (totals, notes); receives the rows currently shown. */
  summary?: (rows: readonly T[]) => ReactNode;
  searchPlaceholder?: string;
  getSearchText?: (item: T) => string;
  pageSize?: number;
  /** Shows the table's built-in loading state while the collection is fetched. */
  loading?: boolean;
  /**
   * `compact` renders tighter rows and 32 px search controls for dense tables. Inherits the
   * ambient density (comfortable unless a `LariDensity` or the provider says otherwise).
   */
  density?: 'comfortable' | 'compact';
  /**
   * `cards` (the default) lets the table turn into stacked cards on a phone and in a narrow container. `scroll` keeps it a table
   * that scrolls sideways inside its own container, for reporting tables whose columns are compared row by row.
   */
  narrowLayout?: 'cards' | 'scroll';
}

/** One page holds up to 25 rows; a table that fits on one page shows no pager. */
const DEFAULT_PAGE_SIZE = 25;

/**
 * Props that make an antd table scroll horizontally inside its own container
 * with a sticky header. Spread them on any antd `Table` that is not rendered
 * through LariDataTable so it behaves the same way.
 */
export const LARI_TABLE_SCROLL_PROPS = {
  scroll: { x: 'max-content' },
  tableLayout: 'auto',
  sticky: true,
} as const;

/** Maps a LariDataTable column definition (kind, preferred width, sortValue) to an antd column. */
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
      ? {
          sorter: (a: T, b: T) => {
            const left = column.sortValue!(a);
            const right = column.sortValue!(b);
            if (left == null && right == null) return 0;
            if (left == null) return -1;
            if (right == null) return 1;
            if (typeof left === 'string' || typeof right === 'string') {
              return String(left).localeCompare(String(right));
            }
            return Number(left) - Number(right);
          },
        }
      : {}),
  };
}


/**
 * Shared table primitive for management and reporting screens. It keeps the
 * old EntityTable contract while delegating rendering and pagination to antd.
 * Read-only consumers only need `items`, `getKey`, and `columns`.
 */
export function LariDataTable<T>({
  newLabel,
  onNew,
  toolbarExtra,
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
  actionsColumnWidth,
  expandedRow,
  emptyState,
  rowClassName,
  summary,
  searchPlaceholder = 'Search…',
  getSearchText,
  pageSize = DEFAULT_PAGE_SIZE,
  loading = false,
  density: densityProp,
  narrowLayout = 'cards',
}: LariDataTableProps<T>) {
  void isActive;
  const ambientDensity = useLariDensity();
  const density = densityProp ?? ambientDensity;
  const [query, setQuery] = useState('');
  const [currentPage, setCurrentPage] = useState(1);

  useEffect(() => {
    // A new filter result can have fewer pages than the previous result. Keep
    // the user on a valid page instead of rendering an apparently empty table.
    setCurrentPage(1);
  }, [items, query]);

  const filtered = useMemo(() => {
    if (!getSearchText || !query.trim()) return items;
    const needle = query.trim().toLowerCase();
    return items.filter((item) => getSearchText(item).toLowerCase().includes(needle));
  }, [getSearchText, items, query]);

  const tableColumns = useMemo<TableColumnsType<T>>(() => {
    const dataColumns: TableColumnsType<T> = columns.map(toTableColumn);

    if (!onEdit && !onDelete && !rowActions) return dataColumns;

    dataColumns.push({
      title: 'Actions',
      key: 'actions',
      fixed: 'right',
      width: actionsColumnWidth ?? 92,
      render: (_value, item) => {
        const actions: LariRowAction[] = [];
        if (onEdit && (canEdit ? canEdit(item) : true)) {
          actions.push({ key: 'edit', label: 'Edit', icon: <EditOutlined />, primary: true, onClick: () => onEdit(item) });
        }
        if (rowActions) actions.push(...rowActions(item));
        if (onDelete && (canDelete ? canDelete(item) : true)) {
          actions.push({ key: 'delete', label: 'Delete', icon: <DeleteOutlined />, danger: true, onClick: () => onDelete(item) });
        }
        return <LariRowActions actions={actions} rowLabel={getRowLabel?.(item)} max={maxRowActions} />;
      },
    });

    return dataColumns;
  }, [actionsColumnWidth, canDelete, canEdit, columns, getRowLabel, maxRowActions, onDelete, onEdit, rowActions]);

  const rowClick = onSelect || onEdit;
  // A row that only opens the editor is a pointer shortcut: its Edit button is the keyboard route, so the
  // row itself is not a tab stop (one stop per row). A row that selects keeps its own stop, because
  // selection has no other keyboard route.
  const rowIsTabStop = Boolean(onSelect);

  const content = (
    <Flex vertical gap="middle" className="lari-data-table">
      {(getSearchText || toolbarExtra || (canCreate && onNew && newLabel)) && (
        <Flex justify="space-between" align="center" gap="middle" wrap>
          {getSearchText ? (
            <Input.Search
              value={query}
              onChange={(event) => setQuery(event.target.value)}
              placeholder={searchPlaceholder}
              aria-label={searchPlaceholder}
              allowClear
              className="lari-u-width-100-percent lari-u-max-width-420px"
            />
          ) : <span />}
          {toolbarExtra || (canCreate && onNew && newLabel) ? (
            <Flex align="center" gap="small" wrap className="lari-data-table__toolbar-actions">
              {toolbarExtra}
              {canCreate && onNew && newLabel ? (
                <Button type="primary" icon={<PlusOutlined />} onClick={onNew}>{newLabel}</Button>
              ) : null}
            </Flex>
          ) : null}
        </Flex>
      )}

      <LariTable<any>
        size={density === 'compact' ? 'small' : 'middle'}
        {...LARI_TABLE_SCROLL_PROPS}
        cardLayout={narrowLayout === 'scroll' ? 'never' : 'auto'}
        dataSource={filtered}
        columns={tableColumns}
        rowKey={getKey}
        expandable={expandedRow ? {
          expandedRowRender: (item) => <div className="lari-data-table__expanded">{expandedRow(item)}</div>,
          rowExpandable: (item) => expandedRow(item) != null,
        } : undefined}
        rowClassName={rowClassName ? (item) => rowClassName(item) ?? '' : undefined}
        summary={summary ? (rows) => summary(rows) : undefined}
        loading={loading}
        locale={{ emptyText: emptyState ?? (query.trim() ? `No results for "${query}".` : undefined) }}
        pagination={{
          current: currentPage,
          defaultPageSize: pageSize,
          pageSize,
          showSizeChanger: false,
          hideOnSinglePage: true,
          showTotal: (total) => `${total} item${total === 1 ? '' : 's'}`,
          onChange: (page) => setCurrentPage(page),
        }}
        onRow={rowClick || isActive ? (item) => ({
          onClick: rowClick ? () => rowClick(item) : undefined,
          onKeyDown: rowIsTabStop && rowClick ? (event: KeyboardEvent<HTMLTableRowElement>) => {
            if (event.target !== event.currentTarget || (event.key !== 'Enter' && event.key !== ' ')) return;
            event.preventDefault();
            rowClick(item);
          } : undefined,
          tabIndex: rowIsTabStop ? 0 : undefined,
          className: [rowClick ? 'lari-data-table__row--selectable' : '', isActive?.(item) ? 'lari-data-table__row--active' : '']
            .filter(Boolean)
            .join(' ') || undefined,
          'aria-selected': isActive ? isActive(item) : undefined,
        }) : undefined}
      />
    </Flex>
  );

  return densityProp && densityProp !== ambientDensity
    ? <LariDensity density={densityProp}>{content}</LariDensity>
    : content;
}
