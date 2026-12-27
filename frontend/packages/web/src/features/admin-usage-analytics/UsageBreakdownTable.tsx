import React, { useMemo } from 'react';
import { LariDataTable, type LariDataTableColumn } from '../../design-system/components/LariDataTable';
import { useAdminFormatters } from '../../hooks/useFormatters';
import { lariChartPalette } from '../../design-system/tokens/tokens';
import type { SortDirection, SortValue } from './usageBreakdown';
import { t } from '../../i18n';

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
  /** 1 never leaves the table; 2 and 3 move to the row detail first when the container narrows. Defaults by position. */
  priority?: 1 | 2 | 3;
  /** Pixels the column needs before it moves to the row detail. */
  minWidth?: number;
}

export interface UsageBreakdownTableProps<T> {
  rows: readonly T[];
  getKey: (row: T) => string;
  columns: readonly UsageColumn<T>[];
  /** Accessible name of the table. */
  label: string;
  defaultSort?: { id: string; direction: SortDirection };
  pageSize?: number;
  emptyText?: string;
  /** Kept for callers written before the adaptive table; the full text of a row's name is now always readable in the row. */
  rowTitle?: (row: T) => string;
  /** What the rows are called in "40 agents". */
  noun?: { one: string; other: string };
}

/** Rows per page: 40 agents are three short pages, not a wall. */
export const USAGE_TABLE_PAGE_SIZE = 15;

/**
 * A dense, sortable table for the usage screens. It is the adaptive table of the console: it never scrolls sideways, and when its
 * container narrows the columns of lower priority move into a detail row (a toggle in the first cell) instead of running off the
 * edge. The header sort controls are real buttons with `aria-sort` on the header, and long lists are paged.
 */
export function UsageBreakdownTable<T>({
  rows,
  getKey,
  columns,
  label,
  defaultSort,
  pageSize = USAGE_TABLE_PAGE_SIZE,
  emptyText = t('No data in this range.'),
  noun = { one: t('row'), other: t('rows') },
}: UsageBreakdownTableProps<T>) {
  const tableColumns = useMemo<LariDataTableColumn<T>[]>(() => columns.map((column, index) => ({
    header: column.header,
    key: column.id,
    kind: column.numeric ? 'number' as const : undefined,
    role: index === 0 ? 'title' as const : 'meta' as const,
    priority: column.priority ?? (index === 0 ? 1 : 2),
    minWidth: column.minWidth,
    className: column.className,
    sortValue: column.sortValue,
    firstSort: column.numeric ? 'descend' as const : 'ascend' as const,
    render: column.render,
  })), [columns]);

  const items = useMemo(() => [...rows], [rows]);

  if (rows.length === 0) return <p className="empty-state">{emptyText}</p>;

  return (
    <div className="usage-table" data-testid="usage-table">
      <LariDataTable<T>
        items={items}
        getKey={getKey}
        columns={tableColumns}
        layout="table"
        density="compact"
        aria-label={label}
        itemNoun={noun.other}
        itemNounSingular={noun.one}
        pageSize={pageSize}
        defaultSort={defaultSort ? { key: defaultSort.id, direction: defaultSort.direction === 'asc' ? 'ascend' : 'descend' } : undefined}
      />
    </div>
  );
}

/** A share of a total as a thin bar and a percentage; the bar is an SVG shape because the package forbids inline styles. */
export function UsageShareBar({ share }: { share: number }) {
  const { locale } = useAdminFormatters();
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
