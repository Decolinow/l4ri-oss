import React, { useEffect, useState } from 'react';
import { Button, DatePicker, Flex, Typography } from 'antd';
import dayjs from 'dayjs';
import { LariFormField as FormField } from '../../design-system/components/LariForm';
import { LariSaveBar } from '../../design-system/components/LariSaveBar';
import { LariSettingToggle } from '../../design-system/components/LariSettingToggle';
import { getLanguage } from '../../app/preferences/userPreferences';
import { antdLocaleFor } from '../../design-system/theme/antdLocale';
import { useApiRequest } from '../../hooks/useApiRequest';
import { t } from '../../i18n';
import type { SenderLink } from './types';

const LINKS_PATH = '/api/admin/channels/sender-links';

interface Props {
  link: SenderLink;
  onNotice: (message: string) => void;
  onError: (message: string | null) => void;
  reload: () => Promise<void>;
}

/** The day in the person's own time zone, as a date input writes it. */
const dayOf = (instant: string | null | undefined): string => {
  if (!instant) return '';
  const date = new Date(instant);
  const two = (value: number) => String(value).padStart(2, '0');
  return `${date.getFullYear()}-${two(date.getMonth() + 1)}-${two(date.getDate())}`;
};

/** A new code request for a number that awaits confirmation, or a test message for an active one. */
export function NumberActions({ link, onNotice, onError, reload }: Props) {
  const requestJson = useApiRequest();
  const [busy, setBusy] = useState(false);

  const run = async (action: () => Promise<void>) => {
    setBusy(true);
    onError(null);
    try {
      await action();
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to change the number.'));
    } finally {
      setBusy(false);
    }
  };

  const askAgain = () => run(async () => {
    await requestJson(`${LINKS_PATH}/${link.id}/code`, { method: 'POST' });
    await reload();
    onNotice(t('The earlier code stopped working. The person gets a new one under Preferences, WhatsApp.'));
  });

  const sendTest = () => run(async () => {
    const result = await requestJson('/api/admin/channels/whatsapp/test-message', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ linkId: link.id }),
    }) as { sent: boolean; message: string };
    if (result.sent) onNotice(t(result.message));
    else onError(t(result.message));
  });

  if (link.state === 'AwaitingConfirmation') {
    return <Button loading={busy} onClick={askAgain}>{t('Ask for a new code')}</Button>;
  }
  return link.state === 'Active' ? <Button loading={busy} onClick={sendTest}>{t('Send test message')}</Button> : null;
}

export function NumberPermissions({ link, onNotice, onError, reload }: Props) {
  const requestJson = useApiRequest();
  const [converse, setConverse] = useState(link.canConverse ?? true);
  const [notices, setNotices] = useState(link.canReceiveNotices ?? true);
  const [low, setLow] = useState(link.canApproveLow ?? true);
  const [medium, setMedium] = useState(link.canApproveMedium ?? true);
  const [day, setDay] = useState(dayOf(link.validUntil));
  const [hasAuthenticator, setHasAuthenticator] = useState<boolean | null>(null);
  const [saving, setSaving] = useState(false);

  useEffect(() => {
    requestJson(`${LINKS_PATH}/${link.id}/authenticator`)
      .then((data) => setHasAuthenticator((data as { hasAuthenticator?: boolean }).hasAuthenticator ?? null))
      .catch(() => setHasAuthenticator(null));
  }, [requestJson, link.id]);

  const dirty = converse !== (link.canConverse ?? true) || notices !== (link.canReceiveNotices ?? true)
    || low !== (link.canApproveLow ?? true) || medium !== (link.canApproveMedium ?? true) || day !== dayOf(link.validUntil);
  const discard = () => {
    setConverse(link.canConverse ?? true);
    setNotices(link.canReceiveNotices ?? true);
    setLow(link.canApproveLow ?? true);
    setMedium(link.canApproveMedium ?? true);
    setDay(dayOf(link.validUntil));
  };

  const save = async () => {
    setSaving(true);
    onError(null);
    try {
      await requestJson(`${LINKS_PATH}/${link.id}/permissions`, {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          canConverse: converse,
          canReceiveNotices: notices,
          canApproveLow: low,
          canApproveMedium: medium,
          // The number works through the whole of the chosen day.
          validUntil: day ? new Date(`${day}T23:59:59`).toISOString() : null,
        }),
      });
      await reload();
      onNotice(t('Saved.'));
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to change the number.'));
    } finally {
      setSaving(false);
    }
  };

  return (
    <Flex vertical gap="small" align="flex-start">
      <Typography.Text strong>{t('What this number may do')}</Typography.Text>
      <LariSettingToggle title={t('Talk to Lari')} description={t('Send messages and get answers.')} checked={converse} onChange={setConverse} />
      <LariSettingToggle title={t('Receive notices')} description={t('Be told about what is waiting.')} checked={notices} onChange={setNotices} />
      <LariSettingToggle title={t('Approve low-risk actions')} description={t('With a button.')} checked={low} onChange={setLow} />
      <LariSettingToggle
        title={t('Approve medium-risk actions')}
        description={hasAuthenticator === false
          ? t('This person has no authenticator, so these are approved in the console.')
          : t('Asks for the authenticator code.')}
        checked={medium && hasAuthenticator !== false}
        disabled={hasAuthenticator === false}
        onChange={setMedium}
      />
      <FormField label={t('Valid until')} hint={t('Empty: no end.')}>
        <DatePicker
          aria-label={t('Valid until')}
          locale={antdLocaleFor(getLanguage()).DatePicker}
          value={day ? dayjs(day) : null}
          onChange={(value) => setDay(value ? value.format('YYYY-MM-DD') : '')}
        />
      </FormField>
      <LariSaveBar dirty={dirty} saving={saving} onSave={() => void save()} onDiscard={discard} />
    </Flex>
  );
}
