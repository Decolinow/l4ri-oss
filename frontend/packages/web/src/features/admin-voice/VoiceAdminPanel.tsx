import React, { useCallback, useEffect, useState } from 'react';
import { Button, Card, Flex, Select, Switch, Typography } from 'antd';
import {
  LariFormField as FormField,
  LariFormGrid as FormGrid,
  LariFormNumber as FormNumber,
} from '../../design-system/components/LariForm';
import { LariAlert } from '../../design-system/components/LariAlert';
import { LariEmptyState } from '../../design-system/components/LariEmptyState';
import { LariPageSkeleton } from '../../design-system/components/LariPageSkeleton';
import { LariSaveBar } from '../../design-system/components/LariSaveBar';
import { useApiRequest } from '../../hooks/useApiRequest';
import { AdminLoadFailure, useLoadFailure } from '../admin/loadFailure';
import { useTenantUserOptions } from '../admin/useTenantUserOptions';
import { getLanguage, msg, t } from '../../i18n';
import type { ModuleStatus } from '../../types';
import {
  engineCompany,
  LOCAL_VOICE_MODULE,
  SPEECH_MODULES,
  TRANSCRIPTION_MODULES,
  VOICE_SETTINGS_PATH,
  type VoiceEngines,
  type VoiceLimitKey,
  type VoiceLimitRange,
  type VoiceSettings,
} from './voiceAdminApi';
import './admin-voice.css';

interface LimitField {
  key: VoiceLimitKey;
  label: string;
  /** How many stored units one unit on the screen is worth. */
  scale?: number;
}

const MEGABYTE = 1024 * 1024;

const RETENTION_FIELD: LimitField = { key: 'audioRetentionDays', label: msg('Keep recorded audio (days)') };

const LIMIT_GROUPS: readonly { title: string; fields: readonly LimitField[] }[] = [
  {
    title: msg('Voice messages'),
    fields: [
      { key: 'maxMessageSeconds', label: msg('Longest voice message (seconds)') },
      { key: 'maxMessageBytes', label: msg('Largest audio (MB)'), scale: MEGABYTE },
      { key: 'maxChannelNoteSeconds', label: msg('Longest WhatsApp or Telegram audio (seconds)') },
    ],
  },
  {
    title: msg('Conversation mode'),
    fields: [
      { key: 'maxUtteranceSeconds', label: msg('Longest single turn (seconds)') },
      { key: 'endOfSpeechSilenceMilliseconds', label: msg('Silence that ends a turn (milliseconds)') },
      { key: 'conversationIdleSeconds', label: msg('End after this long without speech (seconds)') },
      { key: 'conversationSessionMinutes', label: msg('Longest conversation (minutes)') },
    ],
  },
  {
    title: msg('Use per person'),
    fields: [
      { key: 'dailyMinutesPerUser', label: msg('Voice minutes per person per day') },
      { key: 'maxSpokenCharacters', label: msg('Most characters read aloud per reply') },
    ],
  },
];

/** The technical groups, folded under "Advanced". */
const ADVANCED_GROUPS: readonly string[] = ['Voice messages', 'Conversation mode'];

const ALL_FIELDS: readonly LimitField[] = [...LIMIT_GROUPS.flatMap((group) => group.fields), RETENTION_FIELD];

const shown = (value: number) => new Intl.NumberFormat(getLanguage(), { maximumFractionDigits: 2 }).format(value);

function problemOf(value: number | null, range: VoiceLimitRange, scale: number): string | null {
  const stored = value === null ? Number.NaN : Math.round(value * scale);
  if (stored >= range.min && stored <= range.max && (scale !== 1 || Number.isInteger(value))) return null;
  return t('Type a whole number from {min} to {max}.', { min: shown(range.min / scale), max: shown(range.max / scale) });
}

export default function VoiceAdminPanel({
  modules,
  onNotice,
  onError,
}: {
  modules: ModuleStatus[];
  onNotice: (message: string) => void;
  onError: (message: string | null) => void;
}) {
  const requestJson = useApiRequest();
  const loadFailure = useLoadFailure();
  const users = useTenantUserOptions();
  const [settings, setSettings] = useState<VoiceSettings | null>(null);
  /** The typed values, in screen units. */
  const [values, setValues] = useState<Partial<Record<VoiceLimitKey, number | null>>>({});
  const [engines, setEngines] = useState<VoiceEngines>({ transcriptionModule: LOCAL_VOICE_MODULE, speechModule: LOCAL_VOICE_MODULE });
  const [keepConversation, setKeepConversation] = useState(false);
  const [notConfigured, setNotConfigured] = useState(false);
  const [saving, setSaving] = useState(false);

  const load = useCallback(async () => {
    const answer = (await requestJson(VOICE_SETTINGS_PATH)) as VoiceSettings;
    setSettings(answer);
    setValues(Object.fromEntries(ALL_FIELDS.map((field) => [field.key, answer.limits[field.key] / (field.scale ?? 1)])));
    setEngines(answer.engines);
    setKeepConversation(answer.limits.storeConversationAudio);
  }, [requestJson]);

  useEffect(() => {
    load().catch((error: unknown) => {
      if ((error as { code?: string }).code === 'voice_not_configured') setNotConfigured(true);
      else loadFailure.fail(error);
    });
  }, [load, loadFailure.attempt]);

  if (notConfigured) {
    return (
      <LariEmptyState
        title={t('Voice is not set up')}
        description={t('This installation has no voice service. Ask whoever runs the server to turn it on.')}
      />
    );
  }
  if (loadFailure.failure) {
    return <AdminLoadFailure error={loadFailure.failure.error} subject={t('Voice')} onRetry={loadFailure.retry} />;
  }
  if (!settings) return <LariPageSkeleton label={t('Loading voice settings')} rows={6} card />;

  // Without the list of users (no permission, or a caller that is not one of them) the id is what there is to show.
  const nameOf = (userId: string) => {
    const user = users?.find((entry) => entry.userId === userId);
    return user?.displayName || user?.userName || userId;
  };
  const scaleOf = (field: LimitField) => field.scale ?? 1;
  const errorOf = (field: LimitField) => problemOf(values[field.key] ?? null, settings.ranges[field.key], scaleOf(field));
  const invalid = ALL_FIELDS.some((field) => errorOf(field) !== null);

  const engineOptions = (paid: typeof SPEECH_MODULES, current: string) => [
    { value: LOCAL_VOICE_MODULE, label: t('This server (no cost)') },
    ...paid
      .filter((entry) => entry.module === current || modules.some((module) => module.name === entry.module && module.isEnabled))
      .map((entry) => ({ value: entry.module, label: t('{company} (paid)', { company: entry.company }) })),
    ...(current === LOCAL_VOICE_MODULE || paid.some((entry) => entry.module === current) ? [] : [{ value: current, label: current }]),
  ];

  const whereText = (module: string, local: string, sent: string) =>
    module === LOCAL_VOICE_MODULE ? t(local) : t(sent, { company: engineCompany(module) });

  const localOff =
    (engines.transcriptionModule === LOCAL_VOICE_MODULE || engines.speechModule === LOCAL_VOICE_MODULE)
    && modules.some((module) => module.name === LOCAL_VOICE_MODULE && !module.isEnabled);

  const field = (limit: LimitField) => (
    <FormField
      key={limit.key}
      label={t(limit.label)}
      hint={t('From {min} to {max}. Default: {value}.', {
        min: shown(settings.ranges[limit.key].min / scaleOf(limit)),
        max: shown(settings.ranges[limit.key].max / scaleOf(limit)),
        value: shown(settings.ranges[limit.key].default / scaleOf(limit)),
      })}
      error={errorOf(limit)}
    >
      <FormNumber
        inputMode="numeric"
        value={values[limit.key] ?? null}
        onChange={(value) => setValues((previous) => ({ ...previous, [limit.key]: value }))}
      />
    </FormField>
  );

  const dirty = keepConversation !== settings.limits.storeConversationAudio
    || engines.transcriptionModule !== settings.engines.transcriptionModule
    || engines.speechModule !== settings.engines.speechModule
    || ALL_FIELDS.some((limit) => values[limit.key] !== settings.limits[limit.key] / scaleOf(limit));
  const discard = () => {
    setValues(Object.fromEntries(ALL_FIELDS.map((limit) => [limit.key, settings.limits[limit.key] / scaleOf(limit)])));
    setEngines(settings.engines);
    setKeepConversation(settings.limits.storeConversationAudio);
  };

  // Only fills the form: nothing changes until the person saves.
  const restoreDefaults = () => setValues((current) => ({
    ...current,
    ...Object.fromEntries(LIMIT_GROUPS.filter((group) => ADVANCED_GROUPS.includes(group.title))
      .flatMap((group) => group.fields)
      .map((limit) => [limit.key, settings.ranges[limit.key].default / scaleOf(limit)])),
  }));

  const save = async () => {
    setSaving(true);
    onError(null);
    try {
      const limits = {
        ...settings.limits,
        ...Object.fromEntries(ALL_FIELDS.map((limit) => [limit.key, Math.round((values[limit.key] as number) * scaleOf(limit))])),
        storeConversationAudio: keepConversation,
      };
      await requestJson(VOICE_SETTINGS_PATH, {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ limits, engines }),
      });
      setSettings({ ...settings, limits, engines });
      onNotice(t('Voice settings saved.'));
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to save the voice settings.'));
    } finally {
      setSaving(false);
    }
  };

  const limitCard = (group: (typeof LIMIT_GROUPS)[number]) => (
    <Card key={group.title} title={t(group.title)}>
      <FormGrid columns={1}>{group.fields.map(field)}</FormGrid>
    </Card>
  );

  return (
    <Flex vertical gap="middle" className="admin-voice">
      <Card title={t('Where audio is processed')}>
        <Flex vertical gap="small">
          <Typography.Text>
            {whereText(
              engines.transcriptionModule,
              'Your recordings are turned into text on this server.',
              'Your recordings are sent to {company} to be turned into text.',
            )}
          </Typography.Text>
          <Typography.Text>
            {whereText(
              engines.speechModule,
              'Spoken replies are created on this server.',
              'The text of spoken replies is sent to {company}.',
            )}
          </Typography.Text>
          {localOff && (
            <LariAlert tone="note">
              {t('The local voice engine is off. Turn it on under System, Status, Modules.')}
            </LariAlert>
          )}
        </Flex>
      </Card>

      {settings.usageToday && (
        <Card title={t('Voice used today')}>
          <Typography.Text>
            {t('Minutes: {minutes}. People: {people}. The count restarts at midnight (Brasília time).', {
              minutes: shown(settings.usageToday.seconds / 60),
              people: shown(settings.usageToday.people),
            })}
          </Typography.Text>
          {!!settings.usageToday.byPerson?.length && (
            <ul className="admin-voice__people" aria-label={t('Minutes per person')}>
              {settings.usageToday.byPerson.map((person) => (
                <li key={person.userId}>
                  <Typography.Text>{nameOf(person.userId)}</Typography.Text>
                  <Typography.Text type="secondary">{t('{minutes} min', { minutes: shown(person.seconds / 60) })}</Typography.Text>
                </li>
              ))}
            </ul>
          )}
        </Card>
      )}

      <Card title={t('Speech engines')}>
        <FormGrid columns={1}>
          <FormField label={t('Turns speech into text')}>
            <Select
              value={engines.transcriptionModule}
              options={engineOptions(TRANSCRIPTION_MODULES, settings.engines.transcriptionModule)}
              onChange={(value) => setEngines((previous) => ({ ...previous, transcriptionModule: value }))}
            />
          </FormField>
          <FormField label={t('Reads replies aloud')}>
            <Select
              value={engines.speechModule}
              options={engineOptions(SPEECH_MODULES, settings.engines.speechModule)}
              onChange={(value) => setEngines((previous) => ({ ...previous, speechModule: value }))}
            />
          </FormField>
        </FormGrid>
        <Typography.Text type="secondary">
          {t('The default voice is Dora, a female Portuguese voice. Each person can choose another one.')}
        </Typography.Text>
      </Card>

      <Card title={t('Audio retention')}>
        <FormGrid columns={1}>
          {field(RETENTION_FIELD)}
          <FormField label={t('Keep the audio of conversation mode')} hint={t('When off, only the written text is kept.')}>
            <Switch checked={keepConversation} onChange={setKeepConversation} />
          </FormField>
        </FormGrid>
        <Typography.Text type="secondary">
          {t('With 0 days the audio is deleted as soon as it becomes text. The text stays in the conversation.')}
        </Typography.Text>
      </Card>

      {LIMIT_GROUPS.filter((group) => !ADVANCED_GROUPS.includes(group.title)).map(limitCard)}

      <details>
        <summary>{t('Advanced')}</summary>
        <Flex vertical gap="middle">
          <Typography.Text type="secondary">{t('The default values serve most people.')}</Typography.Text>
          {LIMIT_GROUPS.filter((group) => ADVANCED_GROUPS.includes(group.title)).map(limitCard)}
          <Button onClick={restoreDefaults}>{t('Restore defaults')}</Button>
        </Flex>
      </details>

      {!dirty && (
        <Flex gap="small" wrap align="center">
          <Button type="primary" disabled>{t('Save')}</Button>
          <Typography.Text type="secondary">{t('Nothing to save yet.')}</Typography.Text>
        </Flex>
      )}
      <LariSaveBar
        dirty={dirty}
        saving={saving}
        blockedReason={invalid ? t('Fix the marked fields to save.') : undefined}
        onSave={() => void save()}
        onDiscard={discard}
      />
    </Flex>
  );
}
