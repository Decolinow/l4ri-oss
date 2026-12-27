/** Spend limits are kept in US dollars; with an exchange rate the budget screens show them in reais (see `utils/reais`). */
import { getUsdToBrlRate, setUsdToBrlRate, showsInReais } from '../../utils/reais';

export const setBudgetUsdToBrlRate = setUsdToBrlRate;

/** The amount in reais for a dollar amount, or null when there is no rate or the amount is in another currency. */
export function budgetReais(
  amount: number,
  currency: string | null | undefined,
  formatMoney: (amount: number, currency?: string | null) => string,
): string | null {
  const rate = getUsdToBrlRate();
  if (!showsInReais(currency, rate)) return null;
  const reais = amount * rate;
  return reais !== 0 && Math.abs(reais) < 0.01 ? `< ${formatMoney(0.01, 'BRL')}` : formatMoney(reais, 'BRL');
}

/** A budget amount: in reais with a rate, else in its own currency. */
export function formatBudgetMoney(
  amount: number,
  currency: string | null | undefined,
  formatMoney: (amount: number, currency?: string | null) => string,
): string {
  return budgetReais(amount, currency, formatMoney) ?? formatMoney(amount, currency);
}
