import React from 'react';
import { Button, Space } from 'antd';
import { useFormatters } from '../../hooks/useFormatters';
import { LariAlert } from '../../design-system/components/LariAlert';
import { LariTechnicalDetails } from '../../design-system/components/LariTechnicalDetails';
import type { UsageAnalyticsReport, UsageRollupStatus } from '../../types';

/**
 * The state of the daily rollups under the filters: whether they are on, the newest rolled day, the last verification, how many
 * days of the shown range came from rollups against raw rows, the ledger rows parked by an outage and the retention watermark. The two
 * maintenance actions (reprice, recompute) open from here.
 */
export function UsageRollupStatusLine({
  status,
  report,
  onReprice,
  onRecompute,
}: {
  status: UsageRollupStatus;
  report: UsageAnalyticsReport;
  onReprice: () => void;
  onRecompute: () => void;
}) {
  const { formatDate, formatNumber, pluralize } = useFormatters();
  const day = (value: string | null) => (value ? formatDate(`${value}T00:00:00Z`, 'date', 'UTC') : 'none yet');
  const when = (value: string | null) => (value ? formatDate(value, 'datetime') : 'never');

  return (
    <div className="usage-rollup-status" data-testid="usage-rollup-status">
      <p className="admin-card__meta">
        {!status.storeAvailable && 'This host has no rollup store (MongoDB or PostgreSQL), so every figure is read from the raw rows. '}
        {status.storeAvailable && !status.enabled && <>Daily rollups are switched off on this host, so every figure is read from the raw rows. </>}
        {status.storeAvailable && status.enabled && (
          <>
            Newest rolled day: {day(status.newestRolledDay)}. Last verification: {when(status.lastVerificationAt)}.{' '}
            {report.rolledDays !== undefined && report.rawDays !== undefined && (
              <>This range: {formatNumber(report.rolledDays)} {pluralize(report.rolledDays, 'day', 'days')} from rollups, {formatNumber(report.rawDays)} from raw rows. </>
            )}
            {status.dirtyDays > 0 && <>{formatNumber(status.dirtyDays)} {pluralize(status.dirtyDays, 'day waits', 'days wait')} for a rebuild. </>}
          </>
        )}
        {status.rawPurgedBefore && <>Raw rows before {day(status.rawPurgedBefore)} were deleted by the retention; their rollups are all that is left. </>}
        {status.retentionRawDays > 0 && !status.rawPurgedBefore && <>Raw rows older than {formatNumber(status.retentionRawDays)} days are deleted after they are exported. </>}
      </p>
      {status.storeAvailable && !status.enabled && (
        <LariTechnicalDetails>Setting: <code>Billing:Analytics:Rollups:Enabled</code></LariTechnicalDetails>
      )}
      {status.outboxPending > 0 && (
        <LariAlert tone="warning">
          <span data-testid="usage-outbox-pending">
            {formatNumber(status.outboxPending)} {pluralize(status.outboxPending, 'usage row is', 'usage rows are')} parked on this instance because the
            ledger store did not answer; {pluralize(status.outboxPending, 'it is', 'they are')} written when the store is back, and the figures here miss{' '}
            {pluralize(status.outboxPending, 'it', 'them')} until then.
          </span>
        </LariAlert>
      )}
      <Space wrap className="lari-u-margin-bottom-16px">
        <Button onClick={onReprice}>Reprice interval</Button>
        {status.storeAvailable && <Button onClick={onRecompute}>Recompute rollups</Button>}
      </Space>
    </div>
  );
}
