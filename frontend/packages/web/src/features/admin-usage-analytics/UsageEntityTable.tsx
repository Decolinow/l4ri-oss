import React, { useMemo } from 'react';
import { useAdminFormatters } from '../../hooks/useFormatters';
import type { SupportingUsage } from '../../types';
import { UsageBreakdownTable, UsageShareBar, type UsageColumn } from './UsageBreakdownTable';
import { averagePerSession, shareOf } from './usageBreakdown';
import { LariMoney } from '../../design-system/components/LariMoney';
import { formatUsageCost } from './usageCost';
import { t } from '../../i18n';
import { showsInReais, useUsdToBrlRate } from '../../utils/reais';

/** The common shape of an agent row and a user row of the usage report. */
export interface UsageEntityRow {
  sessionCount: number;
  totalTokens: number;
  totalCost: number;
  /** Agent rows only: what the prompt cache served, and the whole prompt it is a share of. */
  cacheReadTokens?: number;
  promptTokens?: number;
  supporting?: SupportingUsage;
}

export interface UsageEntityTableProps<T extends UsageEntityRow> {
  rows: readonly T[];
  getKey: (row: T) => string;
  /** The text the first column sorts by. */
  getName: (row: T) => string;
  renderName: (row: T) => React.ReactNode;
  /** The first column header, "Agent" or "User". */
  entityHeader: string;
  /** Names the table for assistive technology, for example "Usage by agent". */
  label: string;
  noun: { one: string; other: string };
  totalCost: number;
  totalTokens: number;
  currency: string | null | undefined;
}

/**
 * The by-agent and by-user tables: sessions, tokens, cost, the average cost of a session, the share of the total as an inline bar
 * and the part caused by embeddings and supporting model calls. The share is of the cost, or of the tokens when nothing was priced.
 */
export function UsageEntityTable<T extends UsageEntityRow>({
  rows, getKey, getName, renderName, entityHeader, label, noun, totalCost, totalTokens, currency,
}: UsageEntityTableProps<T>) {
  const { formatNumber, locale, currency: tenantCurrency } = useAdminFormatters();
  const usdToBrl = useUsdToBrlRate();
  const byCost = totalCost > 0;
  const showsCache = rows.some((row) => row.promptTokens !== undefined);

  const columns = useMemo<UsageColumn<T>[]>(() => {
    // The same currency as the cost column: reais when there is a rate for the dollar.
    const money = (amount: number) => (showsInReais(currency ?? tenantCurrency, usdToBrl)
      ? formatUsageCost(amount * usdToBrl, 'BRL', locale)
      : formatUsageCost(amount, currency ?? tenantCurrency, locale));
    const shareOfRow = (row: T) => (byCost ? shareOf(row.totalCost, totalCost) : shareOf(row.totalTokens, totalTokens));
    const supportingTokens = (supporting?: SupportingUsage) => {
      if (!supporting || supporting.calls === 0) return '—';
      return supporting.estimatedCalls > 0
        ? t('{tokens} ({count} estimated)', { tokens: formatNumber(supporting.tokens), count: formatNumber(supporting.estimatedCalls) })
        : formatNumber(supporting.tokens);
    };
    const supportingCost = (supporting?: SupportingUsage) => {
      if (!supporting || supporting.calls === 0) return '—';
      const cost = money(supporting.cost);
      return supporting.unpricedCalls > 0 ? t('{cost} (+ {count} unpriced)', { cost, count: formatNumber(supporting.unpricedCalls) }) : cost;
    };
    const cacheShare = (row: T) => (row.promptTokens ? (row.cacheReadTokens ?? 0) / row.promptTokens : null);
    const cacheColumn: UsageColumn<T>[] = showsCache ? [{
      id: 'cache',
      header: t('Prompt from cache'),
      numeric: true,
      priority: 3,
      sortValue: (row) => cacheShare(row) ?? -1,
      render: (row) => {
        const share = cacheShare(row);
        return share === null ? '—' : `${formatNumber(Math.round(share * 1000) / 10)}%`;
      },
    }] : [];
    return [
      { id: 'name', header: entityHeader, priority: 1, sortValue: getName, render: renderName },
      { id: 'sessions', header: t('Sessions'), numeric: true, priority: 2, sortValue: (row) => row.sessionCount, render: (row) => formatNumber(row.sessionCount) },
      { id: 'tokens', header: t('Tokens'), numeric: true, priority: 2, sortValue: (row) => row.totalTokens, render: (row) => formatNumber(row.totalTokens) },
      { id: 'cost', header: t('Cost'), numeric: true, priority: 1, sortValue: (row) => row.totalCost, render: (row) => <LariMoney amount={row.totalCost} currency={currency ?? tenantCurrency} /> },
      {
        id: 'average',
        header: t('Cost per session'),
        numeric: true,
        priority: 3,
        sortValue: (row) => averagePerSession(row.totalCost, row.sessionCount),
        render: (row) => {
          const average = averagePerSession(row.totalCost, row.sessionCount);
          return average === null ? '—' : <LariMoney amount={average} currency={currency ?? tenantCurrency} />;
        },
      },
      { id: 'share', header: byCost ? t('Share of cost') : t('Share of tokens'), priority: 2, minWidth: 140, sortValue: shareOfRow, className: 'usage-table__cell--share', render: (row) => <UsageShareBar share={shareOfRow(row)} /> },
      ...cacheColumn,
      { id: 'supporting-tokens', header: t('Supporting tokens'), numeric: true, priority: 3, sortValue: (row) => row.supporting?.tokens ?? 0, render: (row) => supportingTokens(row.supporting) },
      { id: 'supporting-cost', header: t('Supporting cost'), numeric: true, priority: 3, sortValue: (row) => row.supporting?.cost ?? 0, render: (row) => supportingCost(row.supporting) },
    ];
  }, [entityHeader, formatNumber, locale, currency, tenantCurrency, byCost, totalCost, totalTokens, getName, renderName, showsCache, usdToBrl]);

  return (
    <UsageBreakdownTable
      rows={rows}
      getKey={getKey}
      columns={columns}
      label={label}
      noun={noun}
      rowTitle={getName}
      defaultSort={{ id: byCost ? 'cost' : 'tokens', direction: 'desc' }}
    />
  );
}
