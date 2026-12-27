import { describe, expect, it } from 'vitest';
import { chartMoney } from './LariCharts';

const data = [{ day: '1', cost: 2 }];

describe('chartMoney', () => {
  it('draws dollars in reais when there is a rate', () => {
    const chart = chartMoney(data, 'cost', 'USD', 5);
    expect(chart.data[0].cost).toBe(10);
    expect((chart.options as { format: (value: number) => string }).format(10)).toContain('R$');
  });

  it('keeps the values of another currency and leaves plain numbers alone', () => {
    expect(chartMoney(data, 'cost', 'BRL', 5).data).toBe(data);
    expect(chartMoney(data, 'cost', undefined, 5).options).toEqual({});
  });
});
