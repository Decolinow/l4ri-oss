import { afterEach, expect, test } from 'vitest';
import { formatBudgetMoney, setBudgetUsdToBrlRate } from '../../../../dist/features/admin-budgets/budgetMoney.js';
import { formatDisplayMoney } from '../../../../dist/utils/formatting.js';

afterEach(() => setBudgetUsdToBrlRate(null));

test('a dollar limit reads in reais once there is a rate', () => {
  expect(formatBudgetMoney(50, 'USD', formatDisplayMoney)).toBe('US$\u00a050.00');
  setBudgetUsdToBrlRate(5.5);
  expect(formatBudgetMoney(50, 'USD', formatDisplayMoney)).toBe('R$\u00a0275.00');
  expect(formatBudgetMoney(0.001, 'USD', formatDisplayMoney)).toBe('< R$\u00a00.01');
  expect(formatBudgetMoney(50, 'EUR', formatDisplayMoney)).not.toContain('R$');
});
