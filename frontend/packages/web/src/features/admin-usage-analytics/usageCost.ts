/**
 * How the usage screens print a cost. A cost from one call can be a fraction of a cent, so it cannot always have two decimals, but it
 * never needs eight: an amount of one cent or more has the two decimals of its currency, a smaller one keeps four significant digits
 * ($0.00001725, never $0.00001725000).
 */
const SMALL_COST_THRESHOLD = 0.01;
const SMALL_COST_SIGNIFICANT_DIGITS = 4;

export function formatUsageCost(amount: number, currency: string | null | undefined, locale = 'en-US'): string {
  const code = currency?.trim();
  const small = amount !== 0 && Math.abs(amount) < SMALL_COST_THRESHOLD;
  const plain: Intl.NumberFormatOptions = small
    ? { maximumSignificantDigits: SMALL_COST_SIGNIFICANT_DIGITS }
    : { minimumFractionDigits: 2, maximumFractionDigits: 2 };
  if (!code) return new Intl.NumberFormat(locale, plain).format(amount);
  if (code.toUpperCase() === 'TOKENS') return `${new Intl.NumberFormat(locale, { maximumFractionDigits: 0 }).format(amount)} tokens`;
  try {
    return new Intl.NumberFormat(locale, { style: 'currency', currency: code, ...plain }).format(amount);
  } catch {
    return `${code} ${new Intl.NumberFormat(locale, plain).format(amount)}`;
  }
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
export function formatAxisCost(amount: number, step: number, currency: string | null | undefined, locale = 'en-US'): string {
  const code = currency?.trim();
  const compact = Math.abs(amount) >= 10_000;
  const decimals = compact || step >= 1 || amount === 0 ? 0 : Math.min(8, Math.max(1, Math.ceil(-Math.log10(step) - 1e-9)));
  const plain: Intl.NumberFormatOptions = compact
    ? { notation: 'compact', maximumFractionDigits: 1 }
    : { minimumFractionDigits: decimals, maximumFractionDigits: decimals };
  if (!code || code.toUpperCase() === 'TOKENS') return new Intl.NumberFormat(locale, compact ? plain : { maximumFractionDigits: decimals }).format(amount);
  try {
    return new Intl.NumberFormat(locale, { style: 'currency', currency: code, ...plain }).format(amount);
  } catch {
    return `${code} ${new Intl.NumberFormat(locale, plain).format(amount)}`;
  }
}
