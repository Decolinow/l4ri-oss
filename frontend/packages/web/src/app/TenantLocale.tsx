import React from 'react';
import { useAuth } from './AuthContext';
import { LariLocaleProvider } from '../design-system/theme';
import { useUserPreferences } from './preferences/userPreferences';

/** The tenant locale when it is written in the user's language, else the language's own. */
function matchingLocale(tenantLocale: string | null | undefined, language: string): string {
  return tenantLocale && tenantLocale.split('-')[0].toLowerCase() === language.split('-')[0] ? tenantLocale : language;
}

/**
 * Feeds the locale provider from the signed-in profile (or, before sign-in, from the
 * tenant-scoped authentication status). A host-supplied locale wins over the tenant's.
 */
export function TenantLocale({ locale, children }: { locale?: string; children: React.ReactNode }) {
  const { profile, authStatus } = useAuth();
  const [preferences] = useUserPreferences();
  // A user's own regional format (Preferences) wins over the tenant's; a host-supplied locale still wins over both.
  const personalLocale = preferences.locale === 'tenant' ? undefined : preferences.locale;
  const browserTimeZone = preferences.timeZone === 'browser' ? Intl.DateTimeFormat().resolvedOptions().timeZone : undefined;
  return (
    <LariLocaleProvider
      locale={locale ?? personalLocale ?? matchingLocale(profile?.locale ?? authStatus?.locale, preferences.language)}
      currency={profile?.currency ?? authStatus?.currency}
      timeZone={browserTimeZone ?? profile?.timeZone ?? authStatus?.timeZone}
    >
      {children}
    </LariLocaleProvider>
  );
}
