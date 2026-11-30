import React, { useState } from 'react';
import type { Dayjs } from 'dayjs';
import { Button, Space, Typography } from 'antd';
import { useApiRequest } from '../../hooks/useApiRequest';
import { useFormatters } from '../../hooks/useFormatters';
import { LariAlert } from '../../design-system/components/LariAlert';
import { LariFilterBar, LariFormFooter as FormFooter, LariModal as Modal } from '../../design-system/components';
import type { UsageRecomputeResult, UsageRepriceResult } from '../../types';

export type UsageMaintenanceMode = 'reprice' | 'recompute';

/** The longest interval one repricing may cover (the server answers 400 above it). */
export const MAX_REPRICE_DAYS = 92;
/** The longest interval one recompute may cover. */
export const MAX_RECOMPUTE_DAYS = 400;

const dayParam = (value: Dayjs) => value.format('YYYY-MM-DD');
const dayCount = (range: [Dayjs, Dayjs]) => range[1].startOf('day').diff(range[0].startOf('day'), 'day') + 1;

/**
 * The two administrator actions on the usage ledger. "Reprice" prices the token rows of an interval again with the prices in force
 * now: it always starts with a dry run that counts what would change, and only then offers the real run. "Recompute" marks the
 * rolled days of an interval to be rebuilt from the raw rows (it never changes a figure, it refreshes the stored copy).
 */
export function UsageMaintenanceDialog({
  mode,
  initialRange,
  onClose,
  onDone,
}: {
  mode: UsageMaintenanceMode;
  initialRange: [Dayjs, Dayjs];
  onClose: () => void;
  /** Called after a real run, with the sentence to show as the notice. */
  onDone: (notice: string) => void;
}) {
  const requestJson = useApiRequest();
  const { formatNumber, pluralize } = useFormatters();
  const [range, setRange] = useState<[Dayjs, Dayjs]>(initialRange);
  const [preview, setPreview] = useState<UsageRepriceResult | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const limit = mode === 'reprice' ? MAX_REPRICE_DAYS : MAX_RECOMPUTE_DAYS;
  const days = dayCount(range);
  const tooLong = days > limit;
  const daysText = `${formatNumber(days)} ${pluralize(days, 'day', 'days')}`;

  const post = async <T,>(path: string, body: unknown): Promise<T> => {
    setBusy(true);
    setError(null);
    try {
      return await requestJson(path, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(body),
      }) as T;
    } finally {
      setBusy(false);
    }
  };

  const run = async (dryRun: boolean) => {
    try {
      if (mode === 'reprice') {
        const result = await post<UsageRepriceResult>('/api/admin/analytics/usage/reprice', {
          since: dayParam(range[0]),
          until: dayParam(range[1]),
          dryRun,
        });
        if (dryRun) {
          setPreview(result);
          return;
        }
        onDone(`Repriced ${formatNumber(result.changed)} ${pluralize(result.changed, 'row', 'rows')} in ${formatNumber(result.daysMarked)} ${pluralize(result.daysMarked, 'day', 'days')}; the rollups of those days are rebuilt at the next pass.`);
      } else {
        const result = await post<UsageRecomputeResult>('/api/admin/analytics/usage/rollups/recompute', {
          since: dayParam(range[0]),
          until: dayParam(range[1]),
        });
        onDone(`${formatNumber(result.markedDays)} ${pluralize(result.markedDays, 'day', 'days')} will be rebuilt from the raw rows at the next pass.`);
      }
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : 'The request failed.');
    }
  };

  const title = mode === 'reprice' ? 'Reprice interval' : 'Recompute rollups';
  // One sentence says what the action does; the rules that surprise people are a short list under the interval.
  const subtitle = mode === 'reprice'
    ? 'Prices the token rows of the interval again with the prices in force today and rewrites the cost of the rows that change.'
    : 'Marks the rolled days of the interval to be rebuilt from the raw rows at the next pass.';
  const notes = mode === 'reprice'
    ? ['Generation rows stay as charged.', 'A row with no price today keeps its recorded cost.', 'The action is audited.']
    : ['Figures do not change meanwhile: the report reads those days from the raw rows.'];
  // Why the primary action is unavailable, beside the buttons.
  const blockedReason = tooLong
    ? `The interval is ${daysText}; the limit is ${formatNumber(limit)} days.`
    : mode === 'reprice' && preview === null
      ? 'Run the preview first: it counts the rows that would change.'
      : mode === 'reprice' && preview !== null && preview.changed === 0
        ? 'Nothing would change in this interval, so there is nothing to reprice.'
        : undefined;

  return (
    <Modal
      title={title}
      subtitle={subtitle}
      onClose={onClose}
      error={error}
      footer={(
        <FormFooter
          onCancel={onClose}
          cancelDisabled={busy}
          blockedReason={blockedReason}
        >
          {mode === 'reprice' ? (
            <Space>
              <Button disabled={busy || tooLong} loading={busy && preview === null} onClick={() => void run(true)}>
                Preview (dry run)
              </Button>
              <Button
                type="primary"
                danger
                disabled={busy || tooLong || preview === null || preview.changed === 0}
                loading={busy && preview !== null}
                onClick={() => void run(false)}
              >
                Reprice {preview ? formatNumber(preview.changed) : ''} {preview ? pluralize(preview.changed, 'row', 'rows') : 'rows'}
              </Button>
            </Space>
          ) : (
            <Button type="primary" disabled={busy || tooLong} loading={busy} onClick={() => void run(false)}>
              Mark {daysText} for rebuild
            </Button>
          )}
        </FormFooter>
      )}
    >
      <Space orientation="vertical" size="middle" className="lari-u-margin-top-16px">
        <LariFilterBar
          dateRange={{
            value: range,
            onChange: (value) => {
              const [start, end] = value ?? [null, null];
              if (start && end) {
                setRange([start, end]);
                setPreview(null);
              }
            },
            presets: true,
            ariaLabel: 'Interval to apply to',
          }}
        />
        <ul className="usage-dialog-notes">
          {notes.map((note) => <li key={note}><Typography.Text type="secondary">{note}</Typography.Text></li>)}
        </ul>
        {mode === 'reprice' && preview && (
          <LariAlert tone={preview.changed > 0 ? 'info' : 'success'}>
            <span data-testid="reprice-preview">
              Dry run: {formatNumber(preview.rows)} {pluralize(preview.rows, 'row was', 'rows were')} looked at,{' '}
              {formatNumber(preview.changed)} would change, {formatNumber(preview.skipped)} keep their cost (no price today or not a priced
              call) and {formatNumber(preview.unavailable)} reported no usage.{' '}
              {preview.changed > 0
                ? `${formatNumber(preview.daysMarked)} ${pluralize(preview.daysMarked, 'day', 'days')} would be rebuilt.`
                : 'Nothing to reprice in this interval.'}
            </span>
          </LariAlert>
        )}
      </Space>
    </Modal>
  );
}
