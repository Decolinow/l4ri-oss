import { marked } from 'marked';
import DOMPurify from 'dompurify';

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

export function markdownToHtml(markdown: string): string {
  if (!markdown) return '';
  
  // Configure marked to handle common options
  const rawHtml = marked.parse(markdown, {
    gfm: true,
    breaks: true,
  }) as string;

  // Sanitize HTML to prevent XSS
  return DOMPurify.sanitize(rawHtml);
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
    // An unknown locale or time zone must not break a screen: use the runtime zone and en-US.
    return dateFormat(DEFAULT_LOCALE, options).format(date);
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
    return `${formatNumber(value, locale)} tokens`;
  }
  try {
    return numberFormat(locale, { style: 'currency', currency }).format(value);
  } catch {
    return `${value.toFixed(2)} ${currency}`;
  }
}

const twoDecimals: Intl.NumberFormatOptions = { minimumFractionDigits: 2, maximumFractionDigits: 2 };

/**
 * Formats a monetary amount for `locale`. `TOKENS` reads `1,500 tokens`, a missing currency
 * reads as a plain two-decimal number, and a code Intl rejects falls back to `CODE 1,234.56`.
 */
export function formatMoney(
  amount: number,
  currency: string | null | undefined,
  locale: string = DEFAULT_LOCALE,
): string {
  const code = currency?.trim();
  if (!code) return numberFormat(locale, twoDecimals).format(amount);
  if (code.toUpperCase() === 'TOKENS') return `${formatNumber(amount, locale)} tokens`;
  try {
    return numberFormat(locale, { style: 'currency', currency: code }).format(amount);
  } catch {
    return `${code} ${numberFormat(locale, twoDecimals).format(amount)}`;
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
  const options: Intl.NumberFormatOptions = { minimumFractionDigits: 2, maximumFractionDigits: PRECISE_COST_FRACTION_DIGITS };
  if (!code) return numberFormat(locale, options).format(amount);
  if (code.toUpperCase() === 'TOKENS') return `${formatNumber(amount, locale)} tokens`;
  try {
    return numberFormat(locale, { style: 'currency', currency: code, ...options }).format(amount);
  } catch {
    return `${code} ${numberFormat(locale, options).format(amount)}`;
  }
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

/** Picks the singular for a count of one (or minus one) and the plural otherwise. */
export function pluralize(count: number, one: string, other: string): string {
  return Math.abs(count) === 1 ? one : other;
}
