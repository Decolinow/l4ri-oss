import React, { useCallback, useEffect, useState } from 'react';
import type { Dayjs } from 'dayjs';
import { Button, Space } from 'antd';
import { CloudUploadOutlined } from '@ant-design/icons';
import { useApiRequest } from '../../hooks/useApiRequest';
import { useAdminFormatters } from '../../hooks/useFormatters';
import { LariAdminCard } from '../../design-system/components/LariAdminCard';
import { LariTechnicalDetails } from '../../design-system/components/LariTechnicalDetails';
import { LariAlert } from '../../design-system/components/LariAlert';
import { LariFilterBar, LariFormCheckbox as FormCheckbox, LariFormFooter } from '../../design-system/components';
import type { UsageExportRunResult, UsageExportStatus } from '../../types';
import { t, tn } from '../../i18n';

/** The longest interval one manual run may cover (the server answers 400 above it). */
export const MAX_EXPORT_DAYS = 400;

/**
 * The Parquet export of the usage data: whether it is on for the host and for the tenant's module, when it ran last and runs next,
 * the last error, and a "Run now" for an interval (with force, which writes closed days again even when nothing changed). The card
 * is not shown on a host that did not register the export (the status route answers 404).
 */
export function UsageExportCard({ onError }: { onError: (message: string | null) => void }) {
  const requestJson = useApiRequest();
  const { formatDate, formatNumber } = useAdminFormatters();
  const [status, setStatus] = useState<UsageExportStatus | null>(null);
  const [range, setRange] = useState<[Dayjs, Dayjs] | null>(null);
  const [force, setForce] = useState(false);
  const [running, setRunning] = useState(false);
  const [result, setResult] = useState<UsageExportRunResult | null>(null);

  const load = useCallback(async () => {
    try {
      setStatus(await requestJson('/api/admin/analytics/usage/export/status') as UsageExportStatus);
    } catch {
      // 404 (the host has no export) and any other failure hide the card; the report above is the main content of the screen.
      setStatus(null);
    }
  }, [requestJson]);

  useEffect(() => {
    void load();
  }, [load]);

  if (!status || typeof status.enabled !== 'boolean') {
    return null;
  }

  const when = (value: string | null) => (value ? formatDate(value, 'datetime') : t('never'));
  const tooLong = range !== null && range[1].startOf('day').diff(range[0].startOf('day'), 'day') + 1 > MAX_EXPORT_DAYS;
  const canRun = status.enabled && status.moduleEnabled && !running && !tooLong;
  // Why "Run now" is unavailable, in words: the button is disabled and this sits beside it.
  const blockedReason = !status.enabled
    ? t('The export is switched off on this server.')
    : !status.moduleEnabled
      ? t('The Usage export module is off for this organization.')
      : tooLong ? t('A manual run covers at most {count} days.', { count: MAX_EXPORT_DAYS }) : undefined;

  const run = async () => {
    setRunning(true);
    setResult(null);
    onError(null);
    try {
      const body: Record<string, unknown> = { force };
      if (range) {
        body.since = range[0].format('YYYY-MM-DD');
        body.until = range[1].format('YYYY-MM-DD');
      }
      setResult(await requestJson('/api/admin/analytics/usage/export', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(body),
      }) as UsageExportRunResult);
      await load();
    } catch (error) {
      onError(error instanceof Error ? error.message : t('The export failed.'));
    } finally {
      setRunning(false);
    }
  };

  return (
    <LariAdminCard
      title={<Space><CloudUploadOutlined aria-hidden className="lari-u-font-size-18px" /> {t('Parquet export')}</Space>}
      description={t('Copies the usage ledger, the generation rows and the daily rollups to the storage provider chosen for the usage export, one Parquet file set per closed UTC day, for a warehouse or a notebook and for keeping the history after the raw rows are deleted. User ids are written as keyed hashes.')}
    >
      <div data-testid="usage-export-status">
        {!status.enabled && (
          <LariAlert tone="note" heading={t('Export is off')}>
            {t('The export is switched off on this server, so nothing is exported. Ask the server operator to switch it on.')}
            <LariTechnicalDetails>{t('Setting:')} <code>Billing:Export:Enabled</code></LariTechnicalDetails>
          </LariAlert>
        )}
        {status.enabled && !status.moduleEnabled && (
          <LariAlert tone="note" heading={t('Module not enabled')}>
            {t('The server export is on, but this organization has not enabled the Usage export (Parquet) module, so nothing is exported for it. Enable it on the Modules screen.')}
          </LariAlert>
        )}
        <dl className="usage-export-facts">
          <div className="usage-export-facts__row"><dt>{t('Last run')}</dt><dd>{when(status.lastRunAt)}</dd></div>
          <div className="usage-export-facts__row"><dt>{t('Last success')}</dt><dd>{when(status.lastSuccessAt)}</dd></div>
          {status.enabled && status.moduleEnabled && (
            <div className="usage-export-facts__row"><dt>{t('Next scheduled run')}</dt><dd>{when(status.nextRunAt)}</dd></div>
          )}
          <div className="usage-export-facts__row"><dt>{t('Datasets')}</dt><dd>{status.datasets.length > 0 ? status.datasets.join(', ') : t('none')}</dd></div>
          <div className="usage-export-facts__row">
            <dt>{t('Written so far')}</dt>
            <dd>
              {tn(status.filesWritten, '{count} file', '{count} files', { count: formatNumber(status.filesWritten) })}, {tn(status.rowsWritten, '{count} row', '{count} rows', { count: formatNumber(status.rowsWritten) })}
            </dd>
          </div>
        </dl>
        {status.lastError && (
          <LariAlert tone="error">
            <span data-testid="usage-export-error">{t('The last run failed: {error}. The next run continues where it stopped.', { error: status.lastError })}</span>
          </LariAlert>
        )}
      </div>

      <Space wrap align="center" className="lari-u-margin-top-16px">
        <LariFilterBar
          dateRange={{
            value: range,
            onChange: (value) => {
              const [start, end] = value ?? [null, null];
              setRange(start && end ? [start, end] : null);
            },
            presets: true,
            ariaLabel: t('Export interval'),
          }}
        />
        <FormCheckbox checked={force} onChange={(event) => setForce(event.target.checked)}>
          {t('Force')}
        </FormCheckbox>
      </Space>
      <p className="admin-card__meta">
        {range ? '' : `${t('Without an interval, every closed day that needs it is exported.')} `}
        {t('Force writes the days again even when nothing changed.')}
      </p>
      <LariFormFooter blockedReason={blockedReason}>
        <Button type="primary" disabled={!canRun} loading={running} onClick={() => void run()}>
          {t('Run now')}
        </Button>
      </LariFormFooter>
      {result && (
        <LariAlert tone={result.errors.length > 0 ? 'warning' : 'success'}>
          <span data-testid="usage-export-result">
            {t('{days} exported, {files} and {rows} written.', {
              days: tn(result.daysExported, '{count} day', '{count} days', { count: formatNumber(result.daysExported) }),
              files: tn(result.filesWritten, '{count} file', '{count} files', { count: formatNumber(result.filesWritten) }),
              rows: tn(result.rowsWritten, '{count} row', '{count} rows', { count: formatNumber(result.rowsWritten) }),
            })}
            {result.errors.length > 0 && <> {result.errors.join(' ')}</>}
          </span>
        </LariAlert>
      )}
    </LariAdminCard>
  );
}
