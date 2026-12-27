import { Button } from 'antd';
import { CaretDownOutlined, CaretUpOutlined, RightOutlined } from '@ant-design/icons';
import { Fragment, ReactNode } from 'react';
import type { ColumnPlan, ResolvedColumn } from './columnPlan';
import { DetailList, FieldValue, RowActionsZone, RowTitle, useRowToggle } from './DataTableRows';
import type { LariDataTableColumn, RowContext } from './types';
import { t } from '../../../i18n';

type Resolved<T> = ResolvedColumn<LariDataTableColumn<T>>;

export interface SortState {
  key: string;
  direction: 'ascend' | 'descend';
}

export const columnKeyOf = <T,>(column: LariDataTableColumn<T>) => column.key ?? column.header;

export interface TableProps<T> {
  rows: readonly T[];
  plan: ColumnPlan<LariDataTableColumn<T>>;
  /** Columns the caller rendered itself (legacy `kind: 'actions'`). */
  actionColumns: readonly Resolved<T>[];
  /** Fields shown only in the row detail (`role: 'detail'`). */
  detailColumns: readonly Resolved<T>[];
  hasBuiltInActions: boolean;
  ctx: RowContext<T>;
  ariaLabel?: string;
  sort: SortState | null;
  onSort: (key: string) => void;
  summary?: ReactNode;
}

/**
 * Layout B: a real table whose columns leave by priority. It never scrolls: when the container narrows, the lowest-priority
 * columns move to the row detail (a sibling row opened by a toggle in the first cell) instead of running off the edge.
 */
export function DataTableTable<T>({
  rows,
  plan,
  actionColumns,
  detailColumns,
  hasBuiltInActions,
  ctx,
  ariaLabel,
  sort,
  onSort,
  summary,
}: TableProps<T>) {
  const toggles = useRowToggle();
  const detailed = [...plan.demoted, ...detailColumns].sort((left, right) => left.index - right.index);
  const hasToggleColumn = detailed.length > 0 || Boolean(ctx.expandedRow);
  const columnCount = plan.visible.length + (hasBuiltInActions ? 1 : 0) + actionColumns.length + (hasToggleColumn ? 1 : 0);
  // The title is the column marked as such, wherever it stands.
  const titleEntry = plan.visible.find((entry) => entry.role === 'title');

  return (
    <table className="lari-dt-table" aria-label={ariaLabel}>
      <thead>
        <tr>
          {hasToggleColumn ? <th scope="col" className="lari-dt-table__toggle-cell"><span className="sr-only">{t('Details')}</span></th> : null}
          {plan.visible.map((entry) => {
            const { column } = entry;
            const key = columnKeyOf(column);
            const sorted = sort?.key === key ? sort.direction : null;
            return (
              <th
                key={key}
                scope="col"
                className={cellClass(column)}
                aria-sort={column.sortValue ? (sorted === 'ascend' ? 'ascending' : sorted === 'descend' ? 'descending' : 'none') : undefined}
              >
                {column.sortValue ? (
                  <button type="button" className="lari-dt-sort" onClick={() => onSort(key)}>
                    <span>{column.header}</span>
                    <span className="lari-dt-sort__icons" aria-hidden="true">
                      <CaretUpOutlined aria-hidden className={sorted === 'ascend' ? 'lari-dt-sort__icon lari-dt-sort__icon--on' : 'lari-dt-sort__icon'} />
                      <CaretDownOutlined aria-hidden className={sorted === 'descend' ? 'lari-dt-sort__icon lari-dt-sort__icon--on' : 'lari-dt-sort__icon'} />
                    </span>
                  </button>
                ) : column.header}
              </th>
            );
          })}
          {actionColumns.map((entry) => <th key={columnKeyOf(entry.column)} scope="col" className="lari-data-table__cell--actions">{entry.column.header}</th>)}
          {hasBuiltInActions ? <th scope="col" className="lari-data-table__cell--actions">{t('Actions')}</th> : null}
        </tr>
      </thead>
      <tbody>
        {rows.map((item) => {
          const key = ctx.keyOf(item);
          const extra = ctx.expandedRow?.(item);
          const rowHasMore = detailed.length > 0 || (extra !== null && extra !== undefined);
          const expanded = rowHasMore && toggles.open.has(key);
          const detailId = `${toggles.idFor(key)}-detail`;
          const active = ctx.isActive(item);
          const name = ctx.label(item);
          return (
            <Fragment key={key}>
              <tr
                className={['lari-dt-table__row', active ? 'lari-data-table__row--active' : '', ctx.open ? 'lari-data-table__row--selectable' : '', ctx.rowClassName?.(item) ?? ''].filter(Boolean).join(' ')}
                aria-current={active ? 'true' : undefined}
                data-row-key={key}
              >
                {hasToggleColumn ? (
                  <td className="lari-dt-table__toggle-cell">
                    {rowHasMore ? (
                      <Button
                        type="text"
                        size="small"
                        className="lari-dt-toggle"
                        icon={<RightOutlined aria-hidden className={expanded ? 'lari-dt-toggle__icon lari-dt-toggle__icon--open' : 'lari-dt-toggle__icon'} />}
                        aria-expanded={expanded}
                        aria-controls={expanded ? detailId : undefined}
                        aria-label={name
  ? (expanded ? t('Hide details of {name}', { name }) : t('Show details of {name}', { name }))
  : (expanded ? t('Hide details') : t('Show details'))}
                        title={expanded ? t('Hide details') : t('Show details')}
                        onClick={() => toggles.toggle(key)}
                      />
                    ) : null}
                  </td>
                ) : null}
                {plan.visible.map((entry) => {
                  const content = entry.column.render(item);
                  const isTitle = entry === titleEntry;
                  return (
                    <td key={columnKeyOf(entry.column)} className={cellClass(entry.column)}>
                      {isTitle && ctx.open ? <RowTitle item={item} ctx={ctx} fallback={content} /> : <FieldValue>{content}</FieldValue>}
                    </td>
                  );
                })}
                {actionColumns.map((entry) => <td key={columnKeyOf(entry.column)} className="lari-data-table__cell--actions">{entry.column.render(item)}</td>)}
                {hasBuiltInActions ? <td className="lari-data-table__cell--actions"><RowActionsZone item={item} ctx={ctx} /></td> : null}
              </tr>
              {expanded ? (
                <tr id={detailId} className="lari-dt-table__detail">
                  <td colSpan={columnCount}>
                    <DetailList item={item} columns={detailed} />
                    {extra ? <div className="lari-data-table__expanded">{extra}</div> : null}
                  </td>
                </tr>
              ) : null}
            </Fragment>
          );
        })}
      </tbody>
      {summary ? <tfoot><tr><td colSpan={columnCount} className="lari-dt-table__summary">{summary}</td></tr></tfoot> : null}
    </table>
  );
}

function cellClass<T>(column: LariDataTableColumn<T>) {
  return [
    column.kind ? `lari-data-table__cell--${column.kind}` : '',
    column.align ? `lari-dt-align-${column.align}` : '',
    column.className ?? '',
  ].filter(Boolean).join(' ') || undefined;
}
