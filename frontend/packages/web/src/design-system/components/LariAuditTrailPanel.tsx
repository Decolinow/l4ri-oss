import { KeyboardEvent, ReactNode } from 'react';
import { Button, Card, Select, Space, Typography } from 'antd';
import { ReloadOutlined } from '@ant-design/icons';
import { LariFormField, LariFormGrid } from './LariForm';
import { LariUserFilterOption, LariUserFilterSelect } from './LariUserFilterSelect';
import { LariTable } from './LariTable';
import { LARI_TABLE_SCROLL_PROPS, LariDataTableColumn, toTableColumn } from './LariDataTable';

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
  loadedCount,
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
  /** How many events the request loaded before any local filter; defaults to the rows shown. Decides the "latest N" line. */
  loadedCount?: number;
}) {
  const tableColumns = columns.map(toTableColumn);
  const loaded = loadedCount ?? entries.length;
  // "Events shown" is a page size, not a total: say so, so a count of 50 is never read as "50 events exist".
  const capLine = loaded >= limit
    ? `Showing the latest ${limit} events.`
    : `Showing all ${loaded} ${loaded === 1 ? 'event' : 'events'} recorded.`;

  return (
    <Card
      className="lari-audit-trail"
      title={<Space>{icon}{title}</Space>}
      extra={<Button icon={<ReloadOutlined />} onClick={onRefresh} loading={isRefreshing}>Refresh</Button>}
    >
      <Typography.Paragraph type="secondary">{description}</Typography.Paragraph>

      <LariFormGrid columns={2}>
        <LariFormField label="Filter by user">
          <LariUserFilterSelect
            value={userIdFilter}
            users={users}
            onChange={onUserIdFilterChange}
            onCommit={(userId) => (onUserIdFilterCommit ? onUserIdFilterCommit(userId) : onFilterBlur())}
            onKeyDown={onFilterKeyDown}
          />
        </LariFormField>
        <LariFormField label="Events shown">
          <Select
            aria-label="Audit event limit"
            value={limit}
            options={LIMIT_OPTIONS.map((option) => ({ value: option, label: option }))}
            onChange={onLimitChange}
          />
        </LariFormField>
      </LariFormGrid>
      <Typography.Text type="secondary" role="status" data-testid="audit-trail-cap" className="audit-trail__filter-summary">{capLine}</Typography.Text>

      <LariTable
        dataSource={entries}
        rowKey={(entry) => entry.id}
        columns={tableColumns}
        {...LARI_TABLE_SCROLL_PROPS}
        pagination={{ pageSize: 25, showSizeChanger: false }}
        locale={{ emptyText: 'No audit events found.' }}
      />
    </Card>
  );
}
