import { useMemo } from 'react';
import { useLariLocale } from '../design-system/theme/lariLocaleContext';
import {
  formatDate,
  formatMessageTime,
  formatMoney,
  formatNumber,
  formatPreciseMoney,
  pluralize,
  type LariDateKind,
} from '../utils/formatting';

/** Formatters bound to the tenant locale, currency and time zone. */
export interface LariFormatters {
  locale: string;
  currency?: string;
  timeZone: string;
  formatNumber: (value: number) => string;
  /** Formats money in `currency`, or in the tenant currency when omitted (a plain number if neither is set). */
  formatMoney: (amount: number, currency?: string | null) => string;
  /** Like `formatMoney` with up to eight decimals, for costs that can be a fraction of a cent (usage and cost screens). */
  formatPreciseMoney: (amount: number, currency?: string | null) => string;
  /** Formats a date or timestamp in the tenant time zone unless another zone is given. */
  formatDate: (
    value: string | number | Date | null | undefined,
    kind?: LariDateKind,
    timeZone?: string,
    /** Replaces the preset of `kind` with explicit Intl options, for example a weekday. */
    options?: Intl.DateTimeFormatOptions,
  ) => string;
  /** Formats a timestamp as a 24-hour time of day in the tenant time zone. */
  formatTime: (value: string | undefined) => string;
  pluralize: (count: number, one: string, other: string) => string;
}

/** Formatting helpers that follow the tenant presentation settings. */
export function useFormatters(): LariFormatters {
  const { locale, currency, timeZone } = useLariLocale();
  return useMemo<LariFormatters>(() => ({
    locale,
    currency,
    timeZone,
    formatNumber: (value) => formatNumber(value, locale),
    formatMoney: (amount, code) => formatMoney(amount, code ?? currency, locale),
    formatPreciseMoney: (amount, code) => formatPreciseMoney(amount, code ?? currency, locale),
    formatDate: (value, kind = 'datetime', zone, options) => formatDate(value, locale, kind, zone ?? timeZone, options),
    formatTime: (value) => formatMessageTime(value, locale, timeZone),
    pluralize,
  }), [locale, currency, timeZone]);
}
