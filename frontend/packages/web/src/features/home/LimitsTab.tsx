import React, { useEffect, useState } from 'react';
import { Button, Flex, Typography } from 'antd';
import { LariFormField as FormField } from '../../design-system/components/LariForm';
import { LariPageSkeleton } from '../../design-system/components/LariPageSkeleton';
import { useApiRequest } from '../../hooks/useApiRequest';
import { AdminLoadFailure, useLoadFailure } from '../admin/loadFailure';
import { msg, t } from '../../i18n';
import type { HomeTabProps } from './HomeAdminPanel';
import type { HomeLimits } from './types';
import { LariNumberInput } from '../../design-system/components/LariNumberInput';
import { LariSaveBar } from '../../design-system/components/LariSaveBar';

const PATH = '/api/home/limits';

/** The ranges the server accepts. */
const FIELDS: readonly { key: keyof HomeLimits; label: string; min: number; max: number; step?: number; note?: string }[] = [
  { key: 'actionsPerUserPerMinute', label: msg('Actions per person per minute'), min: 1, max: 120 },
  { key: 'minEntityActionIntervalSeconds', label: msg('Seconds between actions on the same device'), min: 0.5, max: 30, step: 0.5 },
  { key: 'approvalRequestsPerUserPerHour', label: msg('High risk approval requests per person per hour'), min: 1, max: 30 },
  { key: 'loopThreshold', label: msg('Times a device is switched back and forth before stopping'), min: 2, max: 10 },
  { key: 'maxListedEntities', label: msg('Devices an agent lists at once'), min: 20, max: 1000 },
  { key: 'nameMaxLength', label: msg('Longest device or room name an agent sees'), min: 20, max: 200 },
  {
    key: 'auditRetentionDays', label: msg('Days the history is kept'), min: 7, max: 730,
    note: msg('Applies to what happens from now on; older records keep the period they were saved with.'),
  },
];

/** The defaults the server starts from. The two the installation can set (history days, name length) are left out. */
const DEFAULTS: Partial<HomeLimits> = { minEntityActionIntervalSeconds: 2, approvalRequestsPerUserPerHour: 5, loopThreshold: 4, maxListedEntities: 200 };

/** What most people decide; the rest is folded under "Advanced". */
const MAIN_FIELDS: readonly (keyof HomeLimits)[] = ['actionsPerUserPerMinute', 'auditRetentionDays'];

export default function LimitsTab({ onNotice, onError }: HomeTabProps) {
  const requestJson = useApiRequest();
  const failure = useLoadFailure();
  const [limits, setLimits] = useState<Partial<HomeLimits> | null>(null);
  const [saving, setSaving] = useState(false);
  const [stored, setStored] = useState<Partial<HomeLimits> | null>(null);

  useEffect(() => {
    requestJson(PATH)
      .then((body) => { setLimits(body as HomeLimits); setStored(body as HomeLimits); })
      .catch((error: unknown) => failure.fail(error));
  }, [requestJson, failure.attempt]);

  if (failure.failure) {
    return <AdminLoadFailure error={failure.failure.error} subject={t('Limits')} onRetry={failure.retry} />;
  }
  if (!limits) return <LariPageSkeleton label={t('Loading limits')} rows={5} card />;

  const save = async () => {
    setSaving(true);
    onError(null);
    try {
      const saved = await requestJson(PATH, {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(limits),
      }) as HomeLimits;
      setLimits(saved);
      setStored(saved);
      onNotice(t('Limits saved.'));
    } catch (error) {
      onError(error instanceof Error ? error.message : t('The request failed.'));
    } finally {
      setSaving(false);
    }
  };

  const renderField = (field: (typeof FIELDS)[number]) => (
    <FormField key={field.key} label={t(field.label)} hint={[t('From {min} to {max}', { min: field.min, max: field.max }), field.note && t(field.note)].filter(Boolean).join('. ')}>
      <LariNumberInput
        aria-label={t(field.label)}
        min={field.min}
        max={field.max}
        step={field.step ?? 1}
        precision={field.step ? 1 : 0}
        value={limits[field.key]}
        onChange={(value) => setLimits((current) => ({ ...current, [field.key]: value ?? undefined }))}
      />
    </FormField>
  );

  return (
    <Flex vertical gap="middle" align="flex-start" className="casa__item">
      <Typography.Text type="secondary">{t('A change takes effect only after you press Save.')}</Typography.Text>
      {FIELDS.filter((field) => MAIN_FIELDS.includes(field.key)).map(renderField)}
      <details>
        <summary>{t('Advanced')}</summary>
        <Flex vertical gap="middle" align="flex-start">
          <Typography.Text type="secondary">{t('The default values serve most people.')}</Typography.Text>
          {FIELDS.filter((field) => !MAIN_FIELDS.includes(field.key)).map(renderField)}
          <Button onClick={() => setLimits((current) => ({ ...current, ...DEFAULTS }))}>{t('Restore defaults')}</Button>
        </Flex>
      </details>
      <LariSaveBar
        dirty={FIELDS.some((field) => limits[field.key] !== stored?.[field.key])}
        saving={saving}
        blockedReason={FIELDS.some((field) => limits[field.key] === undefined) ? t('Fill every field.') : undefined}
        onSave={() => void save()}
        onDiscard={() => setLimits(stored)}
      />
    </Flex>
  );
}
