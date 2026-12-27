import { useMemo } from 'react';
import { useLariLocale } from '../design-system/theme/lariLocaleContext';
import {
  formatDate,
  formatDisplayDate,
  formatDisplayCost,
  formatDisplayCostExact,
  formatDisplayMoney,
  formatDisplayPreciseMoney,
  formatMessageTime,
  formatMoney,
  formatNumber,
  formatPreciseMoney,
  pluralize,
  type LariDateKind,
} from '../utils/formatting';
import { getLanguage } from '../app/preferences/userPreferences';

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
  /**
   * A cost in two decimals (the currency's own), `< US$ 0.01` under the smallest unit. Pair it with `formatCostExact` in a tooltip,
   * or use the `LariMoney` component that does both.
   */
  formatCost: (amount: number, currency?: string | null) => string;
  /** The exact cost, up to eight decimals, for the tooltip of a `formatCost` summary. */
  formatCostExact: (amount: number, currency?: string | null) => string;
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

/**
 * Formatting helpers for the Administration screens: money and numbers in one pattern per interface language whatever the regional format
 * (`US$ 5.87`, `4,293,268`), and dates in the same short shape (`Dec 9, 2026, 18:15`) written in the Regional setting's locale and
 * time zone, so a tenant set to Portuguese reads `9 de dez. de 2026`. The members are those of `useFormatters`; `locale` is the
 * interface language.
 */
export function useAdminFormatters(): LariFormatters {
  const { locale: regionalLocale, currency, timeZone } = useLariLocale();
  const language = getLanguage();
  return useMemo<LariFormatters>(() => ({
    locale: language,
    currency,
    timeZone,
    formatNumber: (value) => formatNumber(value, language),
    formatMoney: (amount, code) => formatDisplayMoney(amount, code ?? currency),
    formatPreciseMoney: (amount, code) => formatDisplayPreciseMoney(amount, code ?? currency),
    formatCost: (amount, code) => formatDisplayCost(amount, code ?? currency),
    formatCostExact: (amount, code) => formatDisplayCostExact(amount, code ?? currency),
    formatDate: (value, kind = 'datetime', zone, options) => formatDisplayDate(value, kind, zone ?? timeZone, options, regionalLocale),
    formatTime: (value) => formatMessageTime(value, regionalLocale, timeZone),
    pluralize,
  }), [language, regionalLocale, currency, timeZone]);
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
    formatCost: (amount, code) => formatDisplayCost(amount, code ?? currency),
    formatCostExact: (amount, code) => formatPreciseMoney(amount, code ?? currency, locale),
    formatDate: (value, kind = 'datetime', zone, options) => formatDate(value, locale, kind, zone ?? timeZone, options),
    formatTime: (value) => formatMessageTime(value, locale, timeZone),
    pluralize,
  }), [locale, currency, timeZone]);
}
