import React, { useCallback, useEffect, useState } from 'react';
import type { Dayjs } from 'dayjs';
import { Button, Space } from 'antd';
import { CloudUploadOutlined } from '@ant-design/icons';
import { useApiRequest } from '../../hooks/useApiRequest';
import { useFormatters } from '../../hooks/useFormatters';
import { LariAdminCard } from '../../design-system/components/LariAdminCard';
import { LariTechnicalDetails } from '../../design-system/components/LariTechnicalDetails';
import { LariAlert } from '../../design-system/components/LariAlert';
import { LariFilterBar, LariFormCheckbox as FormCheckbox, LariFormFooter } from '../../design-system/components';
import type { UsageExportRunResult, UsageExportStatus } from '../../types';

/** The longest interval one manual run may cover (the server answers 400 above it). */
export const MAX_EXPORT_DAYS = 400;

/**
 * The Parquet export of the usage data: whether it is on for the host and for the tenant's module, when it ran last and runs next,
 * the last error, and a "Run now" for an interval (with force, which writes closed days again even when nothing changed). The card
 * is not shown on a host that did not register the export (the status route answers 404).
 */
export function UsageExportCard({ onError }: { onError: (message: string | null) => void }) {
  const requestJson = useApiRequest();
  const { formatDate, formatNumber, pluralize } = useFormatters();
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

  const when = (value: string | null) => (value ? formatDate(value, 'datetime') : 'never');
  const tooLong = range !== null && range[1].startOf('day').diff(range[0].startOf('day'), 'day') + 1 > MAX_EXPORT_DAYS;
  const canRun = status.enabled && status.moduleEnabled && !running && !tooLong;
  // Why "Run now" is unavailable, in words: the button is disabled and this sits beside it.
  const blockedReason = !status.enabled
    ? 'The export is switched off on this host.'
    : !status.moduleEnabled
      ? 'The Usage export module is off for this tenant.'
      : tooLong ? `A manual run covers at most ${MAX_EXPORT_DAYS} days.` : undefined;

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
      onError(error instanceof Error ? error.message : 'The export failed.');
    } finally {
      setRunning(false);
    }
  };

  return (
    <LariAdminCard
      title={<Space><CloudUploadOutlined className="lari-u-font-size-18px" /> Parquet export</Space>}
      description="Copies the usage ledger, the generation rows and the daily rollups to the storage provider chosen for the usage export, one Parquet file set per closed UTC day, for a warehouse or a notebook and for keeping the history after the raw rows are deleted. User ids are written as keyed hashes."
    >
      <div data-testid="usage-export-status">
        {!status.enabled && (
          <LariAlert tone="note" heading="Export is off">
            The export is switched off on this host, so nothing is exported. Ask the host operator to switch it on.
            <LariTechnicalDetails>Setting: <code>Billing:Export:Enabled</code></LariTechnicalDetails>
          </LariAlert>
        )}
        {status.enabled && !status.moduleEnabled && (
          <LariAlert tone="note" heading="Module not enabled">
            The host export is on, but this tenant has not enabled the Usage export (Parquet) module, so nothing is exported for it. Enable it on the
            Modules screen.
          </LariAlert>
        )}
        <dl className="usage-export-facts">
          <div className="usage-export-facts__row"><dt>Last run</dt><dd>{when(status.lastRunAt)}</dd></div>
          <div className="usage-export-facts__row"><dt>Last success</dt><dd>{when(status.lastSuccessAt)}</dd></div>
          {status.enabled && status.moduleEnabled && (
            <div className="usage-export-facts__row"><dt>Next scheduled run</dt><dd>{when(status.nextRunAt)}</dd></div>
          )}
          <div className="usage-export-facts__row"><dt>Datasets</dt><dd>{status.datasets.length > 0 ? status.datasets.join(', ') : 'none'}</dd></div>
          <div className="usage-export-facts__row">
            <dt>Written so far</dt>
            <dd>
              {formatNumber(status.filesWritten)} {pluralize(status.filesWritten, 'file', 'files')}, {formatNumber(status.rowsWritten)}{' '}
              {pluralize(status.rowsWritten, 'row', 'rows')}
            </dd>
          </div>
        </dl>
        {status.lastError && (
          <LariAlert tone="error">
            <span data-testid="usage-export-error">The last run failed: {status.lastError}. The next run continues where it stopped.</span>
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
            ariaLabel: 'Export interval',
          }}
        />
        <FormCheckbox checked={force} onChange={(event) => setForce(event.target.checked)}>
          Force
        </FormCheckbox>
      </Space>
      <p className="admin-card__meta">
        {range ? '' : 'Without an interval, every closed day that needs it is exported. '}
        Force writes the days again even when nothing changed.
      </p>
      <LariFormFooter blockedReason={blockedReason}>
        <Button type="primary" disabled={!canRun} loading={running} onClick={() => void run()}>
          Run now
        </Button>
      </LariFormFooter>
      {result && (
        <LariAlert tone={result.errors.length > 0 ? 'warning' : 'success'}>
          <span data-testid="usage-export-result">
            {formatNumber(result.daysExported)} {pluralize(result.daysExported, 'day', 'days')} exported, {formatNumber(result.filesWritten)}{' '}
            {pluralize(result.filesWritten, 'file', 'files')} and {formatNumber(result.rowsWritten)} {pluralize(result.rowsWritten, 'row', 'rows')} written.
            {result.errors.length > 0 && <> {result.errors.join(' ')}</>}
          </span>
        </LariAlert>
      )}
    </LariAdminCard>
  );
}
