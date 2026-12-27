import React from 'react';
import { useAdminFormatters } from '../../hooks/useFormatters';
import { LariAlert } from '../../design-system/components/LariAlert';
import { LariTechnicalDetails } from '../../design-system/components/LariTechnicalDetails';
import type { UsageAnalyticsReport, UsageRollupStatus } from '../../types';
import { t, tn } from '../../i18n';

/**
 * The state of the daily rollups under the filters: whether they are on, the newest rolled day, the last verification, how many
 * days of the shown range came from rollups against raw rows, the ledger rows parked by an outage and the retention watermark. The
 * maintenance actions (reprice, recompute) are in the Maintenance menu of the filter row.
 */
export function UsageRollupStatusLine({
  status,
  report,
}: {
  status: UsageRollupStatus;
  report: UsageAnalyticsReport;
}) {
  const { formatDate, formatNumber } = useAdminFormatters();
  const day = (value: string | null) => (value ? formatDate(`${value}T00:00:00Z`, 'date', 'UTC') : t('none yet'));
  const when = (value: string | null) => (value ? formatDate(value, 'datetime') : t('never'));

  return (
    <div className="usage-rollup-status" data-testid="usage-rollup-status">
      <p className="admin-card__meta">
        {!status.storeAvailable && `${t('This server has no rollup store (MongoDB or PostgreSQL), so every figure is read from the raw rows.')} `}
        {status.storeAvailable && !status.enabled && <>{t('Daily rollups are switched off on this server, so every figure is read from the raw rows.')} </>}
        {status.storeAvailable && status.enabled && (
          <>
            {t('Newest rolled day: {day}. Last verification: {when}.', { day: day(status.newestRolledDay), when: when(status.lastVerificationAt) })}{' '}
            {report.rolledDays !== undefined && report.rawDays !== undefined && (
              <>{tn(report.rolledDays, 'This range: {count} day from rollups, {raw} from raw rows.', 'This range: {count} days from rollups, {raw} from raw rows.', { count: formatNumber(report.rolledDays), raw: formatNumber(report.rawDays) })} </>
            )}
            {status.dirtyDays > 0 && <>{tn(status.dirtyDays, '{count} day waits for a rebuild.', '{count} days wait for a rebuild.', { count: formatNumber(status.dirtyDays) })} </>}
          </>
        )}
        {status.rawPurgedBefore && <>{t('Raw rows before {day} were deleted by the retention; their rollups are all that is left.', { day: day(status.rawPurgedBefore) })} </>}
        {status.retentionRawDays > 0 && !status.rawPurgedBefore && <>{t('Raw rows older than {count} days are deleted after they are exported.', { count: formatNumber(status.retentionRawDays) })} </>}
      </p>
      {status.storeAvailable && !status.enabled && (
        <LariTechnicalDetails>{t('Setting:')} <code>Billing:Analytics:Rollups:Enabled</code></LariTechnicalDetails>
      )}
      {status.outboxPending > 0 && (
        <LariAlert tone="warning">
          <span data-testid="usage-outbox-pending">
            {tn(status.outboxPending,
              '{count} usage row is parked on this instance because the ledger store did not answer; it is written when the store is back, and the figures here miss it until then.',
              '{count} usage rows are parked on this instance because the ledger store did not answer; they are written when the store is back, and the figures here miss them until then.',
              { count: formatNumber(status.outboxPending) })}
          </span>
        </LariAlert>
      )}
    </div>
  );
}
