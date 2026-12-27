import { useAdminFormatters } from './useFormatters';
import { showsInReais, useUsdToBrlRate } from '../utils/reais';

const round = (value: number, places: number) => Math.round(value * 10 ** places) / 10 ** places;

/**
 * The conversions of a field that holds US dollars and is typed in reais when there is a rate. Cents of a real survive the round trip:
 * the dollars keep four decimals.
 */
export function useUsdMoney(currency: string = 'USD') {
  const { formatCost } = useAdminFormatters();
  const rate = useUsdToBrlRate();
  const reais = showsInReais(currency, rate) ? rate : null;
  return {
    symbol: reais !== null ? 'R$' : currency.toUpperCase() === 'USD' ? 'US$' : currency,
    shown: (dollars: number | null | undefined): number | null =>
      typeof dollars !== 'number' ? null : reais === null ? dollars : round(dollars * reais, 2),
    toDollars: (typed: number | null | undefined): number | null =>
      typeof typed !== 'number' ? null : reais === null ? typed : round(typed / reais, 4),
    /** What the tooltip says: the dollars behind the reais shown. */
    dollars: (amount: number | null | undefined): string | undefined =>
      reais !== null && typeof amount === 'number' ? formatCost(amount, 'USD') : undefined,
  };
}
