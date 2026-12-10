import React, { useMemo } from 'react';
import { useFormatters } from '../../hooks/useFormatters';
import type { SupportingUsage } from '../../types';
import { UsageBreakdownTable, UsageShareBar, type UsageColumn } from './UsageBreakdownTable';
import { averagePerSession, shareOf } from './usageBreakdown';
import { formatUsageCost } from './usageCost';

/** The common shape of an agent row and a user row of the usage report. */
export interface UsageEntityRow {
  sessionCount: number;
  totalTokens: number;
  totalCost: number;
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
  const { formatNumber, locale, currency: tenantCurrency } = useFormatters();
  const byCost = totalCost > 0;

  const columns = useMemo<UsageColumn<T>[]>(() => {
    const money = (amount: number) => formatUsageCost(amount, currency ?? tenantCurrency, locale);
    const shareOfRow = (row: T) => (byCost ? shareOf(row.totalCost, totalCost) : shareOf(row.totalTokens, totalTokens));
    const supportingTokens = (supporting?: SupportingUsage) => {
      if (!supporting || supporting.calls === 0) return '—';
      return supporting.estimatedCalls > 0
        ? `${formatNumber(supporting.tokens)} (${formatNumber(supporting.estimatedCalls)} estimated)`
        : formatNumber(supporting.tokens);
    };
    const supportingCost = (supporting?: SupportingUsage) => {
      if (!supporting || supporting.calls === 0) return '—';
      const cost = money(supporting.cost);
      return supporting.unpricedCalls > 0 ? `${cost} (+ ${formatNumber(supporting.unpricedCalls)} unpriced)` : cost;
    };
    return [
      { id: 'name', header: entityHeader, priority: 1, sortValue: getName, render: renderName },
      { id: 'sessions', header: 'Sessions', numeric: true, priority: 2, sortValue: (row) => row.sessionCount, render: (row) => formatNumber(row.sessionCount) },
      { id: 'tokens', header: 'Tokens', numeric: true, priority: 2, sortValue: (row) => row.totalTokens, render: (row) => formatNumber(row.totalTokens) },
      { id: 'cost', header: 'Cost', numeric: true, priority: 1, sortValue: (row) => row.totalCost, render: (row) => money(row.totalCost) },
      {
        id: 'average',
        header: 'Cost per session',
        numeric: true,
        priority: 3,
        sortValue: (row) => averagePerSession(row.totalCost, row.sessionCount),
        render: (row) => {
          const average = averagePerSession(row.totalCost, row.sessionCount);
          return average === null ? '—' : money(average);
        },
      },
      { id: 'share', header: byCost ? 'Share of cost' : 'Share of tokens', priority: 2, minWidth: 140, sortValue: shareOfRow, className: 'usage-table__cell--share', render: (row) => <UsageShareBar share={shareOfRow(row)} /> },
      { id: 'supporting-tokens', header: 'Supporting tokens', numeric: true, priority: 3, sortValue: (row) => row.supporting?.tokens ?? 0, render: (row) => supportingTokens(row.supporting) },
      { id: 'supporting-cost', header: 'Supporting cost', numeric: true, priority: 3, sortValue: (row) => row.supporting?.cost ?? 0, render: (row) => supportingCost(row.supporting) },
    ];
  }, [entityHeader, formatNumber, locale, currency, tenantCurrency, byCost, totalCost, totalTokens, getName, renderName]);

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
