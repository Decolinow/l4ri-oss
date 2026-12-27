import { describe, expect, it } from 'vitest';
import dayjs from 'dayjs';
import {
  buildUsageKpis,
  describeChange,
  matchUsagePreset,
  previousPeriod,
  USAGE_RANGE_PRESETS,
} from '../../../../dist/features/admin-usage-analytics/usageKpis.js';

const report = {
  since: '2026-12-01T00:00:00Z',
  until: '2026-12-07T23:59:59Z',
  sessionCount: 12,
  totalTokens: 5000,
  totalCost: 12.5,
  currency: 'USD',
  dailyBuckets: [],
  byAgent: [
    { agentId: 'a', agentName: 'Support Bot', sessionCount: 4, totalTokens: 100, totalCost: 2 },
    { agentId: 'b', agentName: 'Writer', sessionCount: 8, totalTokens: 400, totalCost: 10 },
    { agentId: null, sessionCount: 0, totalTokens: 0, totalCost: 0.5 },
  ],
  byUser: [],
  byModel: [],
  embeddingByPurpose: [],
};

describe('usage KPIs', () => {
  it('names the agent that cost the most with its share and compares with the previous period', () => {
    const kpis = buildUsageKpis(report, { totalCost: 10 });
    expect(kpis.spend).toBe(12.5);
    expect(kpis.sessions).toBe(12);
    expect(kpis.topAgent).toEqual({ name: 'Writer', cost: 10, share: 0.8 });
    expect(kpis.change).toBeCloseTo(0.25);
    expect(describeChange(kpis.change)).toBe('+25% vs previous period');
  });

  it('has no percentage when the previous period spent nothing or is unknown', () => {
    expect(buildUsageKpis(report, { totalCost: 0 }).change).toBeNull();
    expect(buildUsageKpis(report, null).change).toBeNull();
    expect(describeChange(null)).toBeNull();
    expect(describeChange(-0.081)).toBe('-8.1% vs previous period');
    expect(describeChange(0)).toBe('no change vs previous period');
  });

  it('has no top agent when nothing was priced', () => {
    expect(buildUsageKpis({ ...report, byAgent: [] }).topAgent).toBeNull();
  });

  it('puts the previous period right before the range with the same length', () => {
    const [start, end] = previousPeriod([dayjs('2026-12-08'), dayjs('2026-12-14')]);
    expect(start.format('YYYY-MM-DD')).toBe('2026-12-01');
    expect(end.format('YYYY-MM-DD')).toBe('2026-12-07');
  });

  it('recognises the preset a range came from, and a custom range as none', () => {
    for (const preset of USAGE_RANGE_PRESETS) expect(matchUsagePreset(preset.range())).toBe(preset.id);
    expect(matchUsagePreset([dayjs('2020-01-01'), dayjs('2020-01-09')])).toBeNull();
    expect(matchUsagePreset(null)).toBeNull();
  });
});
