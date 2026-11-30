import { createContext, useContext } from 'react';

export const DEFAULT_LARI_LOCALE = 'en-US';
export const DEFAULT_LARI_TIME_ZONE = 'UTC';

/** The tenant presentation settings every formatter and built-in antd text follows. */
export interface LariLocaleSettings {
  /** BCP 47 language tag, for example `pt-BR`. */
  locale: string;
  /** Tenant default ISO 4217 currency code, when one is configured. */
  currency?: string;
  /** IANA time zone used to display timestamps. */
  timeZone: string;
}

export const defaultLariLocaleSettings: LariLocaleSettings = {
  locale: DEFAULT_LARI_LOCALE,
  timeZone: DEFAULT_LARI_TIME_ZONE,
};

export const LariLocaleContext = createContext<LariLocaleSettings>(defaultLariLocaleSettings);

/**
 * The current tenant presentation settings; safe to call outside a provider, where it returns
 * `en-US`, no currency and `UTC`. This module deliberately has no antd import so it can be
 * loaded from the SDK entry point in a plain Node ESM context.
 */
export function useLariLocale(): LariLocaleSettings {
  return useContext(LariLocaleContext);
}
