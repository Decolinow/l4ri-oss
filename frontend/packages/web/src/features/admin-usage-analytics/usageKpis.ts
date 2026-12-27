import dayjs from 'dayjs';
import type { Dayjs } from 'dayjs';
import type { UsageAnalyticsReport } from '../../types';
import { describeUsageAgent } from './usageAgentLabel';
import { msg, t } from '../../i18n';

export type UsageRangePresetId = '7d' | '30d' | 'month';

export interface UsageRangePreset {
  id: UsageRangePresetId;
  label: string;
  range: () => [Dayjs, Dayjs];
}

/** The three windows an operator asks for first. Each ends today and includes it. */
export const USAGE_RANGE_PRESETS: readonly UsageRangePreset[] = [
  { id: '7d', label: msg('Last 7 days'), range: () => [dayjs().subtract(6, 'day').startOf('day'), dayjs().startOf('day')] },
  { id: '30d', label: msg('Last 30 days'), range: () => [dayjs().subtract(29, 'day').startOf('day'), dayjs().startOf('day')] },
  { id: 'month', label: msg('This month'), range: () => [dayjs().startOf('month'), dayjs().startOf('day')] },
];

/** The preset whose window equals `range` (by day), or null for a custom range. */
export function matchUsagePreset(range: readonly [Dayjs, Dayjs] | null): UsageRangePresetId | null {
  if (!range) return null;
  for (const preset of USAGE_RANGE_PRESETS) {
    const [start, end] = preset.range();
    if (start.isSame(range[0], 'day') && end.isSame(range[1], 'day')) return preset.id;
  }
  return null;
}

/** The window of the same length that ends the day before `range` starts: what "vs previous period" compares with. */
export function previousPeriod(range: readonly [Dayjs, Dayjs]): [Dayjs, Dayjs] {
  const days = range[1].startOf('day').diff(range[0].startOf('day'), 'day') + 1;
  const end = range[0].startOf('day').subtract(1, 'day');
  return [end.subtract(days - 1, 'day'), end];
}

export interface UsageKpis {
  spend: number;
  sessions: number;
  tokens: number;
  currency: string;
  /** The agent that cost the most, null when nothing was priced. */
  topAgent: { name: string; cost: number; share: number } | null;
  /**
   * Change of the spend against the previous period as a fraction (0.25 is +25%). Null when there is no previous figure or it is
   * zero, because a change from nothing has no percentage.
   */
  change: number | null;
}

export function buildUsageKpis(report: UsageAnalyticsReport, previous?: Pick<UsageAnalyticsReport, 'totalCost'> | null): UsageKpis {
  const ranked = [...report.byAgent].filter((agent) => agent.totalCost > 0).sort((a, b) => b.totalCost - a.totalCost);
  const top = ranked[0];
  const change = previous && previous.totalCost > 0 ? (report.totalCost - previous.totalCost) / previous.totalCost : null;
  return {
    spend: report.totalCost,
    sessions: report.sessionCount,
    tokens: report.totalTokens,
    currency: report.currency,
    topAgent: top
      ? { name: describeUsageAgent(top).text, cost: top.totalCost, share: report.totalCost > 0 ? top.totalCost / report.totalCost : 0 }
      : null,
    change,
  };
}

/** "+25%", "-8%", "no change"; a change under a tenth of a percent reads as no change. */
export function describeChange(change: number | null): string | null {
  if (change === null) return null;
  const percent = Math.round(change * 1000) / 10;
  if (percent === 0) return t('no change vs previous period');
  return t('{change}% vs previous period', { change: `${percent > 0 ? '+' : ''}${Math.abs(percent) >= 10 ? Math.round(percent) : percent}` });
}
