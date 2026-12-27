import { DISPLAY_LOCALE, formatDisplayCost, formatDisplayCurrency } from '../../utils/formatting';

/**
 * How the usage screens print a cost: the digits of its currency (two for USD, none for JPY, three for KWD) and `< US$ 0.01` for an
 * amount under the smallest unit. The exact amount is the tooltip (`formatDisplayCostExact`), so nothing is lost and nothing is noisy.
 */
export function formatUsageCost(amount: number, currency: string | null | undefined, _locale = DISPLAY_LOCALE): string {
  const code = currency?.trim();
  if (code && code.toUpperCase() !== 'TOKENS') {
    try {
      return formatDisplayCost(amount, code);
    } catch {
      return `${code} ${new Intl.NumberFormat(DISPLAY_LOCALE, { minimumFractionDigits: 2, maximumFractionDigits: 2 }).format(amount)}`;
    }
  }
  return formatDisplayCost(amount, code);
}

/** The smallest "round" number at or above `value` (1, 2, 5 times a power of ten), the top of a chart axis. */
export function niceCeiling(value: number): number {
  if (!Number.isFinite(value) || value <= 0) return 1;
  const exponent = Math.floor(Math.log10(value));
  const base = 10 ** exponent;
  const fraction = value / base;
  const step = fraction <= 1 ? 1 : fraction <= 2 ? 2 : fraction <= 5 ? 5 : 10;
  return step * base;
}

/**
 * A cost on a chart axis: compact (1.2K, 3.4M) from ten thousand up, and only as many decimals as the tick step needs, so the ticks
 * of a 0 to 5 axis read $0, $1, $2 and those of a 0 to 0.0005 axis read $0.0001 ... instead of every tick repeating ".00".
 */
export function formatAxisCost(amount: number, step: number, currency: string | null | undefined, locale = DISPLAY_LOCALE): string {
  const code = currency?.trim();
  const compact = Math.abs(amount) >= 10_000;
  const decimals = compact || step >= 1 || amount === 0 ? 0 : Math.min(8, Math.max(1, Math.ceil(-Math.log10(step) - 1e-9)));
  const plain: Intl.NumberFormatOptions = compact
    ? { notation: 'compact', maximumFractionDigits: 1 }
    : { minimumFractionDigits: decimals, maximumFractionDigits: decimals };
  if (!code || code.toUpperCase() === 'TOKENS') return new Intl.NumberFormat(locale, compact ? plain : { maximumFractionDigits: decimals }).format(amount);
  try {
    return formatDisplayCurrency(amount, code, plain);
  } catch {
    return `${code} ${new Intl.NumberFormat(locale, plain).format(amount)}`;
  }
}
