import React, { useEffect, useMemo, useState } from 'react';
import {
  LariFormField as FormField,
  LariFormGrid as FormGrid,
  LariFormSection as FormSection,
} from '../../design-system/components/LariForm';
import { Alert, Flex, Select, Typography } from 'antd';
import { LariLoader } from '../../design-system/components/LariLoader';
import { LariSaveBar } from '../../design-system/components/LariSaveBar';
import { useAuth } from '../../app/AuthContext';
import { LARI_CURRENCY_CODES } from '../../design-system/components/LariCurrencySelect';
import { useApiRequest } from '../../hooks/useApiRequest';
import type { TenantPresentationSettings } from '../../types';
import { formatDate, formatMoney, formatNumber } from '../../utils/formatting';
import { msg, t } from '../../i18n';

const LOCALE_OPTIONS = [
  { value: 'en-US', label: msg('English (United States)') },
  { value: 'en-GB', label: msg('English (United Kingdom)') },
  { value: 'pt-BR', label: msg('Portuguese (Brazil)') },
  { value: 'pt-PT', label: msg('Portuguese (Portugal)') },
  { value: 'es-ES', label: msg('Spanish (Spain)') },
  { value: 'fr-FR', label: msg('French (France)') },
  { value: 'de-DE', label: msg('German (Germany)') },
];

const NO_CURRENCY = '';

const FALLBACK_TIME_ZONES = [
  'UTC',
  'America/New_York',
  'America/Chicago',
  'America/Los_Angeles',
  'America/Sao_Paulo',
  'Europe/London',
  'Europe/Lisbon',
  'Europe/Madrid',
  'Europe/Paris',
  'Europe/Berlin',
  'Asia/Tokyo',
  'Australia/Sydney',
];

const defaultSettings: TenantPresentationSettings = { locale: 'en-US', currency: null, timeZone: 'UTC' };

function supportedTimeZones(): string[] {
  const supportedValuesOf = (Intl as unknown as { supportedValuesOf?: (key: string) => string[] }).supportedValuesOf;
  try {
    const zones = supportedValuesOf ? supportedValuesOf('timeZone') : FALLBACK_TIME_ZONES;
    return zones.includes('UTC') ? zones : ['UTC', ...zones];
  } catch {
    return FALLBACK_TIME_ZONES;
  }
}

/** Offers the known values plus the stored one, so a value set elsewhere is never silently dropped. */
function withCurrent(
  options: { value: string; label: string }[],
  current: string,
): { value: string; label: string }[] {
  return !current || options.some((option) => option.value === current)
    ? options
    : [{ value: current, label: current }, ...options];
}

export function RegionalSettingsCard({
  onNotice,
  onError,
  onSaved,
}: {
  onNotice: (message: string) => void;
  onError: (message: string | null) => void;
  /** Called with the saved settings, so a parent that holds a copy can stay in step. */
  onSaved?: (settings: TenantPresentationSettings) => void;
}) {
  const requestJson = useApiRequest();
  const { refreshProfile } = useAuth();
  const [settings, setSettings] = useState<TenantPresentationSettings>(defaultSettings);
  // The values as stored, to tell an edited form from a saved one.
  const [stored, setStored] = useState<TenantPresentationSettings>(defaultSettings);
  const [isLoading, setIsLoading] = useState(true);
  const [isSaving, setIsSaving] = useState(false);
  const [message, setMessage] = useState<string | null>(null);

  useEffect(() => {
    let active = true;
    setIsLoading(true);
    requestJson('/api/admin/presentation-settings')
      .then((data) => {
        if (!active) return;
        const loaded = data as Partial<TenantPresentationSettings>;
        const next = {
          locale: loaded.locale || defaultSettings.locale,
          currency: loaded.currency || null,
          timeZone: loaded.timeZone || defaultSettings.timeZone,
        };
        // A tenant still on the server defaults never chose: offer the browser's zone instead of UTC, to be saved by the person.
        const untouched = next.locale === defaultSettings.locale && next.currency === null && next.timeZone === defaultSettings.timeZone;
        setSettings(untouched ? { ...next, timeZone: Intl.DateTimeFormat().resolvedOptions().timeZone || next.timeZone } : next);
        setStored(next);
      })
      .catch((error) => {
        if (active) setMessage(error instanceof Error ? error.message : t('Failed to load regional settings.'));
      })
      .finally(() => {
        if (active) setIsLoading(false);
      });
    return () => { active = false; };
  }, [requestJson]);

  const localeOptions = useMemo(() => withCurrent(LOCALE_OPTIONS.map((option) => ({ value: option.value, label: t(option.label) })), settings.locale), [settings.locale]);
  const currencyOptions = useMemo(
    () => withCurrent(
      [{ value: NO_CURRENCY, label: t('None') }, ...LARI_CURRENCY_CODES.map((code) => ({ value: code, label: code }))],
      settings.currency ?? NO_CURRENCY,
    ),
    [settings.currency],
  );
  const timeZoneOptions = useMemo(
    () => withCurrent(supportedTimeZones().map((zone) => ({ value: zone, label: zone })), settings.timeZone),
    [settings.timeZone],
  );

  const save = async () => {
    setIsSaving(true);
    setMessage(null);
    onError(null);
    try {
      const saved = (await requestJson('/api/admin/presentation-settings', {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(settings),
      })) as TenantPresentationSettings;
      const next = {
        locale: saved.locale || settings.locale,
        currency: saved.currency || null,
        timeZone: saved.timeZone || settings.timeZone,
      };
      setSettings(next);
      setStored(next);
      onSaved?.(saved);
      // The signed-in profile carries the effective values every screen formats with.
      await refreshProfile().catch(() => undefined);
      onNotice(t('Regional settings saved.'));
    } catch (error) {
      setMessage(error instanceof Error ? error.message : t('Failed to save regional settings.'));
    } finally {
      setIsSaving(false);
    }
  };

  const isDirty = settings.locale !== stored.locale
    || settings.currency !== stored.currency
    || settings.timeZone !== stored.timeZone;

  const preview = `${formatMoney(1234.56, settings.currency, settings.locale)} · `
    + `${formatNumber(1234567, settings.locale)} · `
    + formatDate(new Date(), settings.locale, 'datetime', settings.timeZone);

  return (
    <FormSection
      variant="card"
      title={t('Display formats')}
      description={t('How numbers, amounts and dates are shown to everyone in this organization. Saved on its own and takes effect immediately.')}
    >
      {isLoading ? (
        <LariLoader variant="page" label={t('Loading regional settings…')} />
      ) : (
        <Flex vertical gap="middle">
          {message && <Alert type="error" showIcon role="alert" message={message} />}
          <FormGrid columns={3}>
            <FormField label={t('Locale')} hint={t('Dates follow this language everywhere, in the time zone below. Numbers on the workspace screens are written this way too; on the Administration screens they follow the interface language.')}>
              <Select
                aria-label={t('Locale')}
                className="lari-u-width-100-percent"
                options={localeOptions}
                value={settings.locale}
                onChange={(locale) => setSettings({ ...settings, locale })}
              />
            </FormField>
            <FormField label={t('Currency')} hint={t('Used for amounts that do not name their own currency.')}>
              <Select
                aria-label={t('Currency')}
                className="lari-u-width-100-percent"
                showSearch
                options={currencyOptions}
                value={settings.currency ?? NO_CURRENCY}
                onChange={(currency) => setSettings({ ...settings, currency: currency || null })}
              />
            </FormField>
            <FormField label={t('Time zone')} hint={t('Used to show dates and times.')}>
              <Select
                aria-label={t('Time zone')}
                className="lari-u-width-100-percent"
                showSearch
                options={timeZoneOptions}
                value={settings.timeZone}
                onChange={(timeZone) => setSettings({ ...settings, timeZone })}
              />
            </FormField>
          </FormGrid>
          <Typography.Text type="secondary">{t('Preview: {preview}', { preview })}</Typography.Text>
          <LariSaveBar section={t('Regional')} dirty={isDirty} saving={isSaving} onSave={() => void save()} onDiscard={() => { setSettings(stored); setMessage(null); }} />
        </Flex>
      )}
    </FormSection>
  );
}
