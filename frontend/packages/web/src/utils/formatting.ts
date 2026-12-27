import { getLanguage } from '../app/preferences/userPreferences';
import { t } from '../i18n';

export function mergeStreamingText(current: string, incoming: unknown): string {
  if (typeof incoming !== 'string' || incoming.length === 0) return current;

  if (current.length === 0) {
    return incoming.trimStart();
  }

  // Some compatible providers send the complete accumulated text even though
  // the field is named "delta". Prefer the newer complete snapshot.
  if (incoming.startsWith(current)) {
    return incoming;
  }

  const withoutLeadingWhitespace = incoming.trimStart();
  if (withoutLeadingWhitespace.startsWith(current)) {
    return withoutLeadingWhitespace;
  }

  // The event stream owns replay protection through event identity and
  // sequence. Do not guess that a suffix overlap is a duplicate here: a
  // legitimate delta can be one character long or repeat the previous
  // character, and heuristics would silently corrupt the answer.
  return current + incoming;
}

export function getInitials(displayName?: string | null): string {
  const parts = (displayName ?? '')
    .trim()
    .split(/\s+/)
    .filter(Boolean);

  if (parts.length === 0) return 'US';
  if (parts.length === 1) return parts[0].slice(0, 2).toUpperCase();
  return `${parts[0][0]}${parts[parts.length - 1][0]}`.toUpperCase();
}

const DEFAULT_LOCALE = 'en-US';

const numberFormatCache = new Map<string, Intl.NumberFormat>();
const dateFormatCache = new Map<string, Intl.DateTimeFormat>();

function numberFormat(locale: string, options?: Intl.NumberFormatOptions): Intl.NumberFormat {
  const key = `${locale}|${JSON.stringify(options ?? {})}`;
  let format = numberFormatCache.get(key);
  if (!format) {
    format = new Intl.NumberFormat(locale, options);
    numberFormatCache.set(key, format);
  }
  return format;
}

function dateFormat(locale: string, options: Intl.DateTimeFormatOptions): Intl.DateTimeFormat {
  const key = `${locale}|${JSON.stringify(options)}`;
  let format = dateFormatCache.get(key);
  if (!format) {
    format = new Intl.DateTimeFormat(locale, options);
    dateFormatCache.set(key, format);
  }
  return format;
}

function toDate(value: string | number | Date | null | undefined): Date | null {
  if (value === null || value === undefined || value === '') return null;
  const date = value instanceof Date ? value : new Date(value);
  return Number.isNaN(date.getTime()) ? null : date;
}

function formatInstant(
  date: Date,
  locale: string,
  options: Intl.DateTimeFormatOptions,
  timeZone?: string,
): string {
  try {
    return dateFormat(locale, timeZone ? { ...options, timeZone } : options).format(date);
  } catch {
    // An unknown time zone must not break a screen: read in the runtime zone. An unknown locale falls back to en-US.
    try {
      return dateFormat(locale, options).format(date);
    } catch {
      return dateFormat(DEFAULT_LOCALE, options).format(date);
    }
  }
}

/** Formats a timestamp as a 24-hour time of day. Returns an empty string for a missing or invalid value. */
export function formatMessageTime(timestamp?: string, locale: string = DEFAULT_LOCALE, timeZone?: string): string {
  const date = toDate(timestamp);
  if (!date) return '';
  return formatInstant(date, locale, { hour: '2-digit', minute: '2-digit', hourCycle: 'h23' }, timeZone);
}

export function toDateInputValue(iso: string): string {
  return iso.slice(0, 10);
}

/** Formats a number with the separators of `locale` (en-US by default). */
export function formatNumber(value: number, locale: string = DEFAULT_LOCALE): string {
  try {
    return numberFormat(locale).format(value);
  } catch {
    return numberFormat(DEFAULT_LOCALE).format(value);
  }
}

export function formatCost(value: number, currency: string, locale: string = DEFAULT_LOCALE): string {
  if (currency === 'TOKENS') {
    return t('{amount} tokens', { amount: formatNumber(value, locale) });
  }
  try {
    return numberFormat(locale, { style: 'currency', currency, ...belowMinorUnit(value, currency) }).format(value);
  } catch {
    const small = belowMinorUnit(value, currency);
    return `${small ? numberFormat(DEFAULT_LOCALE, small).format(value) : value.toFixed(2)} ${currency}`;
  }
}

const twoDecimals: Intl.NumberFormatOptions = { minimumFractionDigits: 2, maximumFractionDigits: 2 };

/**
 * The digit rule for an amount that is not zero but is under the smallest unit of its currency (a cent for USD): four
 * significant digits, so it never reads as zero. `undefined` for any other amount, which keeps the currency's decimals.
 */
function belowMinorUnit(amount: number, currency: string | null | undefined): Intl.NumberFormatOptions | undefined {
  return amount !== 0 && Math.abs(amount) < 10 ** -currencyMinorDigits(currency)
    ? { maximumSignificantDigits: 4 }
    : undefined;
}

/**
 * The digits after the point that the currency itself uses (its ISO 4217 minor unit): 2 for USD, 0 for JPY, 3 for KWD and BHD.
 * A missing currency, `TOKENS` and a code Intl rejects use 2.
 */
export function currencyMinorDigits(currency: string | null | undefined): number {
  const code = currency?.trim();
  if (!code || code.toUpperCase() === 'TOKENS') return 2;
  try {
    return numberFormat(getLanguage(), { style: 'currency', currency: code }).resolvedOptions().maximumFractionDigits ?? 2;
  } catch {
    return 2;
  }
}

/**
 * Formats a monetary amount for `locale`. `TOKENS` reads `1,500 tokens`, a missing currency
 * reads as a plain two-decimal number, and a code Intl rejects falls back to `CODE 1,234.56`.
 * An amount under the smallest unit of the currency keeps four significant digits instead of reading as zero.
 */
export function formatMoney(
  amount: number,
  currency: string | null | undefined,
  locale: string = DEFAULT_LOCALE,
): string {
  const code = currency?.trim();
  if (code?.toUpperCase() === 'TOKENS') return t('{amount} tokens', { amount: formatNumber(amount, locale) });
  const small = belowMinorUnit(amount, code);
  if (!code) return numberFormat(locale, small ?? twoDecimals).format(amount);
  try {
    return numberFormat(locale, { style: 'currency', currency: code, ...small }).format(amount);
  } catch {
    return `${code} ${numberFormat(locale, small ?? twoDecimals).format(amount)}`;
  }
}

/** Digits after the point that the usage and cost screens show: a call of a cheap model costs a fraction of a cent. */
export const PRECISE_COST_FRACTION_DIGITS = 8;

/**
 * Formats a cost with up to eight decimals (at least the two the currency uses), so an embedding or a small model call
 * does not read as zero: 0.00001725 USD reads `$0.00001725` and 1.5 reads `$1.50`. `TOKENS` and a missing currency
 * read as in `formatMoney`.
 */
export function formatPreciseMoney(
  amount: number,
  currency: string | null | undefined,
  locale: string = DEFAULT_LOCALE,
): string {
  const code = currency?.trim();
  const minor = currencyMinorDigits(code);
  const options: Intl.NumberFormatOptions = { minimumFractionDigits: minor, maximumFractionDigits: Math.max(minor, PRECISE_COST_FRACTION_DIGITS) };
  if (!code) return numberFormat(locale, options).format(amount);
  if (code.toUpperCase() === 'TOKENS') return t('{amount} tokens', { amount: formatNumber(amount, locale) });
  try {
    return numberFormat(locale, { style: 'currency', currency: code, ...options }).format(amount);
  } catch {
    return `${code} ${numberFormat(locale, options).format(amount)}`;
  }
}

/**
 * The pattern of the Administration screens. Whatever the tenant or user regional format, the money, numbers and dates of those
 * screens read one way, so a table, a card and a chart never disagree: en-US separators (`4,293,268`, `5.87`), the currency symbol
 * before the amount with a space (`US$ 5.87`, `R$ 1,234.50`), and a date as `Dec 9, 2026` with a 24-hour time.
 * The tenant time zone still decides the day and the hour.
 */
export const DISPLAY_LOCALE = 'en-US';

const NO_BREAK_SPACE = '\u00a0';

/**
 * A currency amount as `US$ 5.87`: the symbol, a no-break space, the digits. `US$` is the dollar of the United States (the plain
 * `$` of en-US would not say which dollar). `options` carry the digit rule (fraction or significant digits, compact notation).
 * Throws a `RangeError` for a code that is not an ISO 4217 code, like `Intl.NumberFormat`: callers catch it and fall back.
 * `locale` is the regional format of the person or tenant; the interface language when omitted.
 */
export function formatDisplayCurrency(amount: number, currency: string, options: Intl.NumberFormatOptions = {}, locale: string = getLanguage()): string {
  const code = currency.trim().toUpperCase();
  const parts = numberFormat(locale, { ...options, style: 'currency', currency: code }).formatToParts(amount);
  return parts
    .map((part, index) => {
      if (part.type !== 'currency') return part.value;
      const symbol = code === 'USD' ? 'US$' : part.value;
      const next = parts[index + 1];
      return next?.type === 'literal' && /^\s+$/.test(next.value) ? symbol : `${symbol}${NO_BREAK_SPACE}`;
    })
    .join('');
}

/**
 * Money in the Administration pattern with the digits `options` ask for (the currency's own by default: 2 for USD, 0 for JPY, 3 for KWD). `TOKENS` reads
 * `1,500 tokens`, a missing currency reads as a plain number, and a code Intl rejects reads `CODE 1,234.56`. Without
 * `options`, an amount under the smallest unit of the currency keeps four significant digits instead of reading as zero.
 */
export function formatDisplayMoney(
  amount: number,
  currency: string | null | undefined,
  options?: Intl.NumberFormatOptions,
  locale: string = getLanguage(),
): string {
  const code = currency?.trim();
  if (code?.toUpperCase() === 'TOKENS') return t('{amount} tokens', { amount: formatNumber(amount, locale) });
  const digits = options ?? belowMinorUnit(amount, code);
  const plain = digits ?? twoDecimals;
  if (!code) return numberFormat(locale, plain).format(amount);
  try {
    return formatDisplayCurrency(amount, code, digits, locale);
  } catch {
    return `${code} ${numberFormat(locale, plain).format(amount)}`;
  }
}

/**
 * Like `formatDisplayMoney` with up to eight decimals, for a cost that can be a fraction of a cent. The least digits are the
 * currency's own (two for USD, none for JPY, three for KWD).
 */
export function formatDisplayPreciseMoney(amount: number, currency: string | null | undefined): string {
  const minor = currencyMinorDigits(currency);
  return formatDisplayMoney(amount, currency, { minimumFractionDigits: minor, maximumFractionDigits: Math.max(minor, PRECISE_COST_FRACTION_DIGITS) });
}

/**
 * A cost as the screens summarise it: the digits of the currency (two for USD, none for JPY), and `< US$ 0.01` for an amount
 * that is not zero but under the smallest unit, so a row never claims a precision that is only noise. The exact amount is what
 * `formatDisplayCostExact` writes, for the tooltip of the summary. `TOKENS` reads `1,500 tokens`.
 */
export function formatDisplayCost(amount: number, currency: string | null | undefined): string {
  const code = currency?.trim();
  if (code?.toUpperCase() === 'TOKENS') return t('{amount} tokens', { amount: formatNumber(amount, getLanguage()) });
  const minor = currencyMinorDigits(code);
  const digits: Intl.NumberFormatOptions = { minimumFractionDigits: minor, maximumFractionDigits: minor };
  const smallest = 10 ** -minor;
  if (amount !== 0 && Math.abs(amount) < smallest) {
    return `${amount < 0 ? '> -' : '< '}${formatDisplayMoney(smallest, code, digits)}`;
  }
  return formatDisplayMoney(amount, code, digits);
}

/** The exact cost, up to eight decimals: what the tooltip of a `formatDisplayCost` summary shows. */
export function formatDisplayCostExact(amount: number, currency: string | null | undefined): string {
  return formatDisplayPreciseMoney(amount, currency);
}

export type LariDateKind = 'date' | 'datetime' | 'time';

const dateKindOptions: Record<LariDateKind, Intl.DateTimeFormatOptions> = {
  date: { year: 'numeric', month: 'numeric', day: 'numeric' },
  time: { hour: 'numeric', minute: '2-digit', second: '2-digit' },
  datetime: {
    year: 'numeric',
    month: 'numeric',
    day: 'numeric',
    hour: 'numeric',
    minute: '2-digit',
    second: '2-digit',
  },
};

/**
 * Formats a date for `locale` in the given IANA time zone (the runtime zone when omitted or
 * invalid). Returns an empty string for a missing or invalid value.
 */
export function formatDate(
  value: string | number | Date | null | undefined,
  locale: string = DEFAULT_LOCALE,
  kind: LariDateKind = 'datetime',
  timeZone?: string,
  options?: Intl.DateTimeFormatOptions,
): string {
  const date = toDate(value);
  if (!date) return '';
  // Custom options replace the preset: pass `{ weekday: 'short', day: '2-digit' }` for a column header.
  return formatInstant(date, locale, options ?? dateKindOptions[kind], timeZone);
}

const displayDateKindOptions: Record<LariDateKind, Intl.DateTimeFormatOptions> = {
  date: { year: 'numeric', month: 'short', day: 'numeric' },
  time: { hour: '2-digit', minute: '2-digit', second: '2-digit', hourCycle: 'h23' },
  datetime: { year: 'numeric', month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit', hourCycle: 'h23' },
};

/**
 * A date in the Administration pattern: `Dec 9, 2026`, `Dec 9, 2026, 18:15` or `18:15:29` (month named, 24-hour time), written in the
 * regional `locale` when one is given, in the given IANA time zone (the
 * runtime zone when omitted or invalid). Returns an empty string for a missing or invalid value.
 */
export function formatDisplayDate(
  value: string | number | Date | null | undefined,
  kind: LariDateKind = 'datetime',
  timeZone?: string,
  options?: Intl.DateTimeFormatOptions,
  /** The regional format of the person or tenant; the Administration pattern (en-US) when omitted. */
  locale: string = getLanguage(),
): string {
  const date = toDate(value);
  if (!date) return '';
  return formatInstant(date, locale, options ?? displayDateKindOptions[kind], timeZone);
}

/** Picks the singular for a count of one (or minus one) and the plural otherwise. */
export function pluralize(count: number, one: string, other: string): string {
  return Math.abs(count) === 1 ? one : other;
}

/**
 * The base language of the interface texts. The words themselves follow the user's interface language, never the regional
 * format, so relative time ("8 minutes ago") reads in the same language as the labels around it.
 */
export const INTERFACE_LANGUAGE = 'en';

/** `Intl.RelativeTimeFormat` in the interface language. */
export function interfaceRelativeTimeFormat(options?: Intl.RelativeTimeFormatOptions): Intl.RelativeTimeFormat {
  return new Intl.RelativeTimeFormat(getLanguage(), options);
}

/**
 * The word for a count: `pluralWord(1, 'tool')` is "tool", `pluralWord(2, 'tool')` is "tools". Pass the plural when it is
 * not the singular plus "s" (`pluralWord(2, 'memory', 'memories')`). Zero takes the plural ("0 tools").
 */
export function pluralWord(count: number, singular: string, plural: string = `${singular}s`): string {
  return count === 1 ? singular : plural;
}
