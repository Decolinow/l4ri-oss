import React, { useEffect, useMemo, useState } from 'react';
import { Button } from 'antd';
import { CaretDownOutlined, CaretUpOutlined } from '@ant-design/icons';
import { useFormatters } from '../../hooks/useFormatters';
import { lariChartPalette } from '../../design-system/tokens/tokens';
import { sortRows, type SortDirection, type SortValue } from './usageBreakdown';

export interface UsageColumn<T> {
  id: string;
  header: string;
  /** Right-aligned with tabular numerals. */
  numeric?: boolean;
  /** When set, the header sorts by this value. Text columns first sort ascending, numbers descending. */
  sortValue?: (row: T) => SortValue;
  render: (row: T) => React.ReactNode;
  /** Extra class for the cells of the column. */
  className?: string;
}

export interface UsageBreakdownTableProps<T> {
  rows: readonly T[];
  getKey: (row: T) => string;
  columns: readonly UsageColumn<T>[];
  /** Accessible name of the table and of its scroll region. */
  label: string;
  defaultSort?: { id: string; direction: SortDirection };
  pageSize?: number;
  emptyText?: string;
  /** The full text of a row's name, as the title of the first cell: a long name is cut with an ellipsis, the title shows it whole. */
  rowTitle?: (row: T) => string;
  /** What the rows are called in "Showing 1 to 15 of 40 agents". */
  noun?: { one: string; other: string };
}

/** Rows per page: 40 agents are three short pages, not a wall. */
export const USAGE_TABLE_PAGE_SIZE = 15;

/**
 * A dense, sortable table for the usage screens. It is a real table at every width: on a phone it scrolls sideways inside its own
 * region (the first column stays in view) instead of turning each row into a card. The header sticks while the body scrolls, the
 * sort controls are real buttons with `aria-sort` on the header, and long lists are paged.
 */
export function UsageBreakdownTable<T>({
  rows,
  getKey,
  columns,
  label,
  defaultSort,
  pageSize = USAGE_TABLE_PAGE_SIZE,
  emptyText = 'No data in this range.',
  noun = { one: 'row', other: 'rows' },
  rowTitle,
}: UsageBreakdownTableProps<T>) {
  const { formatNumber } = useFormatters();
  const [sort, setSort] = useState<{ id: string; direction: SortDirection } | null>(defaultSort ?? null);
  const [page, setPage] = useState(1);

  const sorted = useMemo(() => {
    const column = sort ? columns.find((candidate) => candidate.id === sort.id) : undefined;
    return column?.sortValue ? sortRows(rows, column.sortValue, sort!.direction) : [...rows];
  }, [rows, columns, sort]);

  const pageCount = Math.max(1, Math.ceil(sorted.length / pageSize));
  const current = Math.min(page, pageCount);
  useEffect(() => { setPage(1); }, [rows]);
  const visible = sorted.slice((current - 1) * pageSize, current * pageSize);

  const toggleSort = (column: UsageColumn<T>) => {
    setPage(1);
    setSort((previous) => {
      if (previous?.id !== column.id) return { id: column.id, direction: column.numeric ? 'desc' : 'asc' };
      return { id: column.id, direction: previous.direction === 'asc' ? 'desc' : 'asc' };
    });
  };

  if (rows.length === 0) return <p className="empty-state">{emptyText}</p>;

  const first = (current - 1) * pageSize + 1;
  const last = Math.min(sorted.length, current * pageSize);

  return (
    <div className="usage-table" data-testid="usage-table">
      <div className="usage-table__scroll" role="region" aria-label={label} tabIndex={0}>
        <table className="usage-table__table">
          <thead>
            <tr>
              {columns.map((column, index) => {
                const active = sort?.id === column.id;
                const ariaSort = column.sortValue ? (active ? (sort!.direction === 'asc' ? 'ascending' : 'descending') : 'none') : undefined;
                const className = ['usage-table__th', column.numeric ? 'usage-table__cell--numeric' : '', index === 0 ? 'usage-table__cell--first' : ''].filter(Boolean).join(' ');
                return (
                  <th key={column.id} scope="col" className={className} aria-sort={ariaSort}>
                    {column.sortValue ? (
                      <button type="button" className="usage-table__sort" onClick={() => toggleSort(column)}>
                        <span>{column.header}</span>
                        <span className="usage-table__sort-icon" aria-hidden="true">
                          {active ? (sort!.direction === 'asc' ? <CaretUpOutlined /> : <CaretDownOutlined />) : <CaretDownOutlined className="usage-table__sort-idle" />}
                        </span>
                      </button>
                    ) : column.header}
                  </th>
                );
              })}
            </tr>
          </thead>
          <tbody>
            {visible.map((row) => (
              <tr key={getKey(row)} className="usage-table__row">
                {columns.map((column, index) => {
                  const className = ['usage-table__td', column.numeric ? 'usage-table__cell--numeric' : '', index === 0 ? 'usage-table__cell--first' : '', column.className ?? ''].filter(Boolean).join(' ');
                  return index === 0
                    ? <th key={column.id} scope="row" className={className} title={rowTitle?.(row)}>{column.render(row)}</th>
                    : <td key={column.id} className={className}>{column.render(row)}</td>;
                })}
              </tr>
            ))}
          </tbody>
        </table>
      </div>
      <div className="usage-table__footer">
        <span className="usage-table__count" aria-live="polite">
          {pageCount > 1
            ? `Showing ${formatNumber(first)} to ${formatNumber(last)} of ${formatNumber(sorted.length)} ${noun.other}`
            : `${formatNumber(sorted.length)} ${sorted.length === 1 ? noun.one : noun.other}`}
        </span>
        {pageCount > 1 && (
          <span className="usage-table__pager">
            <Button size="small" disabled={current <= 1} onClick={() => setPage(current - 1)}>Previous</Button>
            <span className="usage-table__page">Page {formatNumber(current)} of {formatNumber(pageCount)}</span>
            <Button size="small" disabled={current >= pageCount} onClick={() => setPage(current + 1)}>Next</Button>
          </span>
        )}
      </div>
    </div>
  );
}

/** A share of a total as a thin bar and a percentage; the bar is an SVG shape because the package forbids inline styles. */
export function UsageShareBar({ share }: { share: number }) {
  const { locale } = useFormatters();
  const clamped = Math.min(1, Math.max(0, Number.isFinite(share) ? share : 0));
  const text = new Intl.NumberFormat(locale, { style: 'percent', maximumFractionDigits: clamped > 0 && clamped < 0.001 ? 2 : 1 }).format(clamped);
  return (
    <span className="usage-share" data-share={clamped.toFixed(4)}>
      <svg className="usage-share__bar" viewBox="0 0 100 8" preserveAspectRatio="none" aria-hidden="true" focusable="false">
        <rect className="usage-share__track" x="0" y="0" width="100" height="8" rx="4" />
        {clamped > 0 && <rect className="usage-share__fill" fill={lariChartPalette[0]} x="0" y="0" width={Math.max(2, clamped * 100)} height="8" rx="4" />}
      </svg>
      <span className="usage-share__value">{text}</span>
    </span>
  );
}
