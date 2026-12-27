import React, { useMemo } from 'react';
import { useAdminFormatters } from '../../hooks/useFormatters';
import { lariChartPalette } from '../../design-system/tokens/tokens';
import { topWithOther, type RankedItem } from './usageBreakdown';
import { formatUsageCost } from './usageCost';
import { t } from '../../i18n';
import { formatDisplayCostExact } from '../../utils/formatting';
import { showsInReais, useUsdToBrlRate } from '../../utils/reais';

/** The longest list of bars: the largest entries and one "Other" row, so the card keeps a fixed, readable height. */
export const USAGE_RANKED_LIMIT = 6;

/**
 * Where the cost goes: the largest entries as horizontal bars, each with its name on the left and its cost and share on the right,
 * and one "Other" bar for the rest. Names are on their own column, so long ones truncate (the full name is the tooltip) instead of
 * rotating an axis, and the height depends on at most seven rows, never on how many agents or models exist.
 */
export function UsageRankedBars({
  items,
  total,
  currency,
  label,
  limit = USAGE_RANKED_LIMIT,
}: {
  items: readonly RankedItem[];
  /** The total the shares are of; defaults to the sum of the items. */
  total?: number;
  currency: string | null | undefined;
  label: string;
  limit?: number;
}) {
  const { locale } = useAdminFormatters();
  const usdToBrl = useUsdToBrlRate();
  const reais = showsInReais(currency, usdToBrl) ? usdToBrl : null;
  const rows = useMemo(() => topWithOther(items, limit), [items, limit]);
  const sum = total && total > 0 ? total : items.reduce((acc, item) => acc + Math.max(0, item.value), 0);
  const max = Math.max(0, ...rows.map((row) => row.value));
  const percent = new Intl.NumberFormat(locale, { style: 'percent', maximumFractionDigits: 1 });

  if (rows.length === 0) return <p className="empty-state">{t('No cost recorded in this range.')}</p>;

  return (
    <ul className="usage-ranked" aria-label={label}>
      {rows.map((row) => {
        const width = max > 0 ? Math.max(2, (row.value / max) * 100) : 0;
        return (
          <li key={row.key} className="usage-ranked__row" data-other={row.other ? 'true' : undefined}>
            <span className="usage-ranked__name" title={row.label}>{row.label}</span>
            <svg className="usage-ranked__bar" viewBox="0 0 100 10" preserveAspectRatio="none" aria-hidden="true" focusable="false">
              <rect className="usage-ranked__track" x="0" y="0" width="100" height="10" rx="3" />
              <rect className={row.other ? 'usage-ranked__fill usage-ranked__fill--other' : 'usage-ranked__fill'} fill={row.other ? undefined : lariChartPalette[0]} x="0" y="0" width={width} height="10" rx="3" />
            </svg>
            <span className="usage-ranked__value" title={reais === null ? undefined : formatDisplayCostExact(row.value, 'USD')}>
              {reais === null ? formatUsageCost(row.value, currency, locale) : formatUsageCost(row.value * reais, 'BRL', locale)}
              <span className="usage-ranked__share">{sum > 0 ? percent.format(Math.min(1, row.value / sum)) : ''}</span>
            </span>
          </li>
        );
      })}
    </ul>
  );
}
