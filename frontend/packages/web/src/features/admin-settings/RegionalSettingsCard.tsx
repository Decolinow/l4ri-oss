import React, { useEffect, useMemo, useState } from 'react';
import {
  LariFormField as FormField,
  LariFormFooter as FormFooter,
  LariFormGrid as FormGrid,
  LariFormSection as FormSection,
} from '../../design-system/components/LariForm';
import { Alert, Button, Flex, Select, Typography } from 'antd';
import { LariLoader } from '../../design-system/components/LariLoader';
import { SaveOutlined } from '@ant-design/icons';
import { useAuth } from '../../app/AuthContext';
import { LARI_CURRENCY_CODES } from '../../design-system/components/LariCurrencySelect';
import { useApiRequest } from '../../hooks/useApiRequest';
import type { TenantPresentationSettings } from '../../types';
import { formatDate, formatMoney, formatNumber } from '../../utils/formatting';

const LOCALE_OPTIONS = [
  { value: 'en-US', label: 'English (United States)' },
  { value: 'en-GB', label: 'English (United Kingdom)' },
  { value: 'pt-BR', label: 'Portuguese (Brazil)' },
  { value: 'pt-PT', label: 'Portuguese (Portugal)' },
  { value: 'es-ES', label: 'Spanish (Spain)' },
  { value: 'fr-FR', label: 'French (France)' },
  { value: 'de-DE', label: 'German (Germany)' },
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
        setSettings(next);
        setStored(next);
      })
      .catch((error) => {
        if (active) setMessage(error instanceof Error ? error.message : 'Failed to load regional settings.');
      })
      .finally(() => {
        if (active) setIsLoading(false);
      });
    return () => { active = false; };
  }, [requestJson]);

  const localeOptions = useMemo(() => withCurrent(LOCALE_OPTIONS, settings.locale), [settings.locale]);
  const currencyOptions = useMemo(
    () => withCurrent(
      [{ value: NO_CURRENCY, label: 'None' }, ...LARI_CURRENCY_CODES.map((code) => ({ value: code, label: code }))],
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
      onNotice('Regional settings saved.');
    } catch (error) {
      setMessage(error instanceof Error ? error.message : 'Failed to save regional settings.');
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
      title="Display formats"
      description="How numbers, amounts and dates are shown to everyone in this tenant. Saved on its own and takes effect immediately."
    >
      {isLoading ? (
        <LariLoader variant="page" label="Loading regional settings…" />
      ) : (
        <Flex vertical gap="middle">
          {message && <Alert type="error" showIcon role="alert" message={message} />}
          <FormGrid columns={3}>
            <FormField label="Locale" hint="Language of dates and the way numbers are written.">
              <Select
                aria-label="Locale"
                className="lari-u-width-100-percent"
                options={localeOptions}
                value={settings.locale}
                onChange={(locale) => setSettings({ ...settings, locale })}
              />
            </FormField>
            <FormField label="Currency" hint="Used for amounts that do not name their own currency.">
              <Select
                aria-label="Currency"
                className="lari-u-width-100-percent"
                showSearch
                options={currencyOptions}
                value={settings.currency ?? NO_CURRENCY}
                onChange={(currency) => setSettings({ ...settings, currency: currency || null })}
              />
            </FormField>
            <FormField label="Time zone" hint="Used to show dates and times.">
              <Select
                aria-label="Time zone"
                className="lari-u-width-100-percent"
                showSearch
                options={timeZoneOptions}
                value={settings.timeZone}
                onChange={(timeZone) => setSettings({ ...settings, timeZone })}
              />
            </FormField>
          </FormGrid>
          <Typography.Text type="secondary">Preview: {preview}</Typography.Text>
          <FormFooter blockedReason={isDirty ? undefined : 'No changes to save.'}>
            <Button type="primary" icon={<SaveOutlined />} onClick={save} loading={isSaving} disabled={!isDirty}>
              Save regional settings
            </Button>
          </FormFooter>
        </Flex>
      )}
    </FormSection>
  );
}
