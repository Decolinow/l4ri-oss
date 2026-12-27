import { describe, expect, it } from 'vitest';
import {
  MAX_DAILY_POINTS,
  averagePerSession,
  buildCostSeries,
  niceTicks,
  shareOf,
  sortRows,
  topWithOther,
} from '../../../../dist/features/admin-usage-analytics/usageBreakdown.js';
import { formatAxisCost } from '../../../../dist/features/admin-usage-analytics/usageCost.js';

describe('sortRows', () => {
  const rows = [
    { name: 'b', n: 2 as number | null },
    { name: 'A', n: 10 },
    { name: 'c', n: null },
    { name: 'a2', n: 10 },
  ];

  it('sorts numbers in both directions and keeps missing values last either way', () => {
    expect(sortRows(rows, (row) => row.n, 'desc').map((row) => row.name)).toEqual(['A', 'a2', 'b', 'c']);
    expect(sortRows(rows, (row) => row.n, 'asc').map((row) => row.name)).toEqual(['b', 'A', 'a2', 'c']);
  });

  it('sorts text without regard to case and with numbers in their natural order, and does not mutate the input', () => {
    const items = [{ t: 'agent 10' }, { t: 'Agent 2' }, { t: 'agent 1' }];
    expect(sortRows(items, (row) => row.t, 'asc').map((row) => row.t)).toEqual(['agent 1', 'Agent 2', 'agent 10']);
    expect(items[0].t).toBe('agent 10');
  });
});

describe('shares and averages', () => {
  it('computes a share between 0 and 1 and never divides by zero', () => {
    expect(shareOf(25, 100)).toBe(0.25);
    expect(shareOf(5, 0)).toBe(0);
    expect(shareOf(Number.NaN, 10)).toBe(0);
    expect(shareOf(150, 100)).toBe(1);
  });

  it('has no average for a row without sessions', () => {
    expect(averagePerSession(3, 2)).toBe(1.5);
    expect(averagePerSession(3, 0)).toBeNull();
  });
});

describe('topWithOther', () => {
  const items = Array.from({ length: 10 }, (_, i) => ({ key: `k${i}`, label: `Item ${i}`, value: 10 - i }));

  it('keeps the largest entries and sums the rest into one Other row', () => {
    const top = topWithOther(items, 3);
    expect(top.map((item) => item.label)).toEqual(['Item 0', 'Item 1', 'Item 2', 'Other']);
    expect(top[3]).toMatchObject({ other: true, value: 7 + 6 + 5 + 4 + 3 + 2 + 1 });
  });

  it('has no Other row when everything fits, and drops entries without a value', () => {
    expect(topWithOther([...items.slice(0, 2), { key: 'z', label: 'Zero', value: 0 }], 3).map((item) => item.label)).toEqual(['Item 0', 'Item 1']);
    expect(topWithOther([], 3)).toEqual([]);
  });
});

describe('buildCostSeries', () => {
  const day = (date: string, cost: number) => ({ date, totalCost: cost, totalTokens: cost * 1000, sessionCount: 1 });

  it('has no points without buckets', () => {
    expect(buildCostSeries([])).toEqual({ points: [], granularity: 'day' });
  });

  it('keeps one point for one day', () => {
    const { points, granularity } = buildCostSeries([day('2026-06-01', 2)]);
    expect(granularity).toBe('day');
    expect(points).toEqual([{ date: '2026-06-01', endDate: '2026-06-01', cost: 2, tokens: 2000, sessions: 1 }]);
  });

  it('fills days with no usage with zeros so the time axis is continuous, and widens to the requested range', () => {
    const { points } = buildCostSeries([day('2026-06-02', 1), day('2026-06-04', 3)], { since: '2026-06-01T00:00:00Z', until: '2026-06-05T23:59:59Z' });
    expect(points.map((point) => [point.date, point.cost])).toEqual([
      ['2026-06-01', 0], ['2026-06-02', 1], ['2026-06-03', 0], ['2026-06-04', 3], ['2026-06-05', 0],
    ]);
  });

  it('sums a range of more than the daily limit into weeks that start on Monday', () => {
    const buckets = Array.from({ length: 90 }, (_, i) => day(new Date(Date.UTC(2026, 5, 1) + i * 86_400_000).toISOString().slice(0, 10), 1));
    expect(buckets.length).toBeGreaterThan(MAX_DAILY_POINTS);
    const { points, granularity } = buildCostSeries(buckets);
    expect(granularity).toBe('week');
    // 2026-06-01 is a Monday: 12 full weeks and a 6-day week.
    expect(points).toHaveLength(13);
    expect(points[0]).toMatchObject({ date: '2026-06-01', endDate: '2026-06-07', cost: 7 });
    expect(points.reduce((sum, point) => sum + point.cost, 0)).toBe(90);
    expect(points.every((point) => new Date(`${point.date}T00:00:00Z`).getUTCDay() === 1)).toBe(true);
  });

  it('adds up two buckets of the same day and ignores a bucket with an invalid date', () => {
    const { points } = buildCostSeries([day('2026-06-01', 1), day('2026-06-01', 2), day('garbage', 9)]);
    expect(points).toHaveLength(1);
    expect(points[0].cost).toBe(3);
  });
});

describe('niceTicks and axis labels', () => {
  it('has round ticks from zero to a value at or above the maximum', () => {
    expect(niceTicks(10)).toEqual([0, 5, 10]);
    expect(niceTicks(4.3)).toEqual([0, 2, 4, 6]);
    expect(niceTicks(0)).toEqual([0, 1]);
    const tiny = niceTicks(0.0000172);
    expect(tiny[0]).toBe(0);
    expect(tiny[tiny.length - 1]).toBeGreaterThanOrEqual(0.0000172);
  });

  it('prints only the decimals the tick step needs and goes compact from ten thousand', () => {
    expect(formatAxisCost(0, 50, 'USD')).toBe('US$\u00a00');
    expect(formatAxisCost(150, 50, 'USD')).toBe('US$\u00a0150');
    expect(formatAxisCost(0.5, 0.5, 'USD')).toBe('US$\u00a00.5');
    expect(formatAxisCost(0.25, 0.05, 'USD')).toBe('US$\u00a00.25');
    expect(formatAxisCost(12_500, 2_500, 'USD')).toBe('US$\u00a012.5K');
    expect(formatAxisCost(1_500_000, 500_000, 'USD')).toBe('US$\u00a01.5M');
    expect(formatAxisCost(150, 50, 'BRL', 'pt-BR')).toBe('R$ 150');
    expect(formatAxisCost(5000, 1000, null)).toBe('5,000');
  });
});
