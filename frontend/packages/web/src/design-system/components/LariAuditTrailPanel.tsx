import { KeyboardEvent, ReactNode } from 'react';
import { Button, Space, Typography } from 'antd';
import { LoadingOutlined as Loader2, ReloadOutlined as RefreshCcw } from '@ant-design/icons';
import { LariAdminCard } from './LariAdminCard';
import { LariDataTable, LariDataTableColumn } from './LariDataTable';
import { LariFormField as FormField, LariFormGrid as FormGrid, LariFormSelect as FormSelect } from './LariForm';
import { LariUserFilterOption, LariUserFilterSelect } from './LariUserFilterSelect';
import { t, tn } from '../../i18n';

const LIMIT_OPTIONS = [50, 100, 200, 500];

export function LariAuditTrailPanel<T extends { id: string }>({
  icon,
  title,
  description,
  isRefreshing,
  onRefresh,
  userIdFilter,
  onUserIdFilterChange,
  onFilterBlur,
  onFilterKeyDown,
  users,
  onUserIdFilterCommit,
  limit,
  onLimitChange,
  entries,
  columns,
  extraFilters,
  filterOptions,
  filterSummary,
  loadedCount,
  hasMore,
  totalCount,
  footer,
}: {
  icon: ReactNode;
  title: string;
  description: ReactNode;
  isRefreshing: boolean;
  onRefresh: () => void;
  userIdFilter: string;
  onUserIdFilterChange: (value: string) => void;
  onFilterBlur: () => void;
  onFilterKeyDown?: (event: KeyboardEvent<HTMLInputElement>) => void;
  /** The users offered by the filter. Without them the filter is a text field for the user id. */
  users?: LariUserFilterOption[];
  /** Called with the id when the user picks one (or clears the filter), so the panel can reload at once. Defaults to `onFilterBlur`. */
  onUserIdFilterCommit?: (userId: string) => void;
  limit: number;
  onLimitChange: (value: number) => void;
  entries: T[];
  columns: LariDataTableColumn<T>[];
  /** Additional filter fields (form fields) rendered after the limit, in the same row. */
  extraFilters?: ReactNode;
  /** Switches under the filter row (a setting row with its own title), for options that are not a field. */
  filterOptions?: ReactNode;
  /** A short note under the filters, for example how many events the filters hide. */
  filterSummary?: ReactNode;
  /** How many events the request loaded before any local filter; defaults to the rows shown. Decides the "latest N" line. */
  loadedCount?: number;
  /** For a list read page by page: whether the server holds older events than the ones loaded. */
  hasMore?: boolean;
  /** How many events the server holds for the request, when it counts them. */
  totalCount?: number;
  /** Rendered under the table, for example the control that loads the next page. */
  footer?: ReactNode;
}) {
  const loaded = loadedCount ?? entries.length;
  // "Events shown" is a page size, not a total: say so, so a count of 50 is never read as "50 events exist".
  const capLine = hasMore
    ? totalCount !== undefined
      ? t('Showing the latest {loaded} of {total} events.', { loaded, total: totalCount })
      : tn(loaded, 'Showing the latest {count} event. Older events are available.', 'Showing the latest {count} events. Older events are available.', { count: loaded })
    : hasMore === undefined && loaded >= limit
      ? t('Showing the latest {limit} events.', { limit })
      : tn(loaded, 'Showing all {count} event recorded.', 'Showing all {count} events recorded.', { count: loaded });
  return (
    <LariAdminCard
      title={<Space>{icon} {title}</Space>}
      description={description}
      actions={
        <Button
          size="small"
          icon={isRefreshing ? <Loader2 aria-hidden  className="spin lari-u-font-size-16px" /> : <RefreshCcw aria-hidden className="lari-u-font-size-16px" />}
          onClick={onRefresh}
          disabled={isRefreshing}
        >
          {t('Refresh')}
        </Button>
      }
    >
      <FormGrid columns={extraFilters ? 3 : 2}>
        <FormField label={t('Filter by user')}>
          <LariUserFilterSelect
            value={userIdFilter}
            users={users}
            onChange={onUserIdFilterChange}
            onCommit={(userId) => (onUserIdFilterCommit ? onUserIdFilterCommit(userId) : onFilterBlur())}
            onKeyDown={onFilterKeyDown}
          />
        </FormField>
        {/* A narrow screen has "Load more" only: a page size there is one more field before the list. */}
        <div className="audit-trail__limit">
          <FormField label={t('Events shown')}>
            <FormSelect
              aria-label={t('Audit event limit')}
              value={limit}
              onChange={(event) => onLimitChange(Number(event.target.value))}
            >
              {LIMIT_OPTIONS.map((option) => <option key={option} value={option}>{option}</option>)}
            </FormSelect>
          </FormField>
        </div>
        {extraFilters}
      </FormGrid>
      {filterOptions}
      <div className="audit-trail__filter-summary">
        <Typography.Text type="secondary" role="status" data-testid="audit-trail-cap">{capLine}</Typography.Text>
        {filterSummary ? <Typography.Text type="secondary"> {filterSummary}</Typography.Text> : null}
      </div>

      {/* Whatever cannot wrap scrolls here, never the page. */}
      <div className="audit-trail__table">
        <LariDataTable
          aria-label={title}
          items={entries}
          getKey={(entry) => entry.id}
          columns={columns}
          // A trail is read by time, so it stays a table whose low-priority columns move into the row detail.
          layout="table"
          emptyState={<span className="empty-state">{t('No audit events found.')}</span>}
          // With "Load more" below, the table has no pages of its own.
          pageSize={hasMore === undefined ? 25 : Math.max(25, entries.length)}
        />
      </div>
      {footer}
    </LariAdminCard>
  );
}
