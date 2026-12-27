import React, { useMemo } from 'react';
import { ConfigProvider } from 'antd';
import { antdLocaleFor } from './antdLocale';
import { useUserPreferences } from '../../app/preferences/userPreferences';
import {
  DEFAULT_LARI_LOCALE,
  DEFAULT_LARI_TIME_ZONE,
  LariLocaleContext,
  type LariLocaleSettings,
} from './lariLocaleContext';

export { useLariLocale } from './lariLocaleContext';
export type { LariLocaleSettings };

export interface LariLocaleProviderProps {
  /** Overrides the inherited locale. Blank or invalid values fall back to `en-US`. */
  locale?: string | null;
  /** Default currency for money without an explicit code. Invalid values are ignored. */
  currency?: string | null;
  /** IANA time zone. Blank or invalid values fall back to `UTC`. */
  timeZone?: string | null;
  children: React.ReactNode;
}

function normalizeLocale(value: string | null | undefined): string {
  const candidate = value?.trim();
  if (!candidate) return DEFAULT_LARI_LOCALE;
  try {
    return Intl.getCanonicalLocales(candidate)[0] ?? DEFAULT_LARI_LOCALE;
  } catch {
    return DEFAULT_LARI_LOCALE;
  }
}

function normalizeTimeZone(value: string | null | undefined): string {
  const candidate = value?.trim();
  if (!candidate) return DEFAULT_LARI_TIME_ZONE;
  try {
    new Intl.DateTimeFormat('en-US', { timeZone: candidate });
    return candidate;
  } catch {
    return DEFAULT_LARI_TIME_ZONE;
  }
}

function normalizeCurrency(value: string | null | undefined): string | undefined {
  const candidate = value?.trim().toUpperCase();
  return candidate && /^[A-Z]{3}$/.test(candidate) ? candidate : undefined;
}

/**
 * Supplies the tenant locale, default currency and time zone. The antd `ConfigProvider` locale follows
 * the interface language of the user (never the tenant locale), like every other text of the product.
 * Without a provider, `useLariLocale()` returns `en-US`, no currency and `UTC`.
 */
export function LariLocaleProvider({ locale, currency, timeZone, children }: LariLocaleProviderProps) {
  const resolvedLocale = normalizeLocale(locale);
  const resolvedTimeZone = normalizeTimeZone(timeZone);
  const resolvedCurrency = normalizeCurrency(currency);

  const [{ language }] = useUserPreferences();
  const value = useMemo<LariLocaleSettings>(
    () => ({ locale: resolvedLocale, currency: resolvedCurrency, timeZone: resolvedTimeZone }),
    [resolvedLocale, resolvedCurrency, resolvedTimeZone],
  );

  return (
    <LariLocaleContext.Provider value={value}>
      <ConfigProvider locale={antdLocaleFor(language)}>{children}</ConfigProvider>
    </LariLocaleContext.Provider>
  );
}

