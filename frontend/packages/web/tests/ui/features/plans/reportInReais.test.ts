import { describe, expect, test } from 'vitest';
import { reportInReais } from '../../../../dist/features/plans/reportInReais.js';

describe('the cost line of the final report', () => {
  test('reads in reais when the price of the dollar is known', () => {
    expect(reportInReais('## Feito\nCusto: 2,00 USD. Tempo: 1 min.', 5)).toMatch(/Custo: R\$\s10,00\. Tempo/);
    expect(reportInReais('Cost: 1.50 USD. ', 2)).toMatch(/Cost: R\$\s3,00\./);
  });

  test('stays as written without a price', () => {
    expect(reportInReais('Custo: 2,00 USD.', null)).toBe('Custo: 2,00 USD.');
  });

  test('converts the plan spend, not the figure rounded to cents of a dollar', () => {
    expect(reportInReais('Custo: 0,06 USD. ', 5.5, 0.056)).toMatch(/Custo: R\$\s0,31\./);
  });
});
