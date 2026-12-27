import React, { useEffect, useState } from 'react';
import { Alert, Button, Flex, Input, Typography } from 'antd';
import {
  LariFormField as FormField,
  LariFormFooter as FormFooter,
} from '../../design-system/components/LariForm';
import { LariModal } from '../../design-system/components/LariModal';
import { t } from '../../i18n';
import { useApiRequest } from '../../hooks/useApiRequest';
import type { AccessProfile, UserAccessProfile } from '../../types';
import { AccessProfileSelect } from '../admin-access-profiles/AccessProfileSelect';
import { accountIdOf, type WhatsAppSettings } from '../admin-whatsapp/types';
import { newPersonExtension } from './newPersonExtension';

/** A password nobody sees: the person replaces it through the single-use link that follows the creation. */
function unusablePassword(): string {
  const bytes = crypto.getRandomValues(new Uint8Array(32));
  return `${Array.from(bytes, (byte) => byte.toString(16).padStart(2, '0')).join('')}aA1!`;
}

export interface CreatedUser {
  user: UserAccessProfile;
  /** Null when the account was created but its link could not be; "Reset password" on the row gives one. */
  ticket: { token: string; expiresAt: string; emailAvailable?: boolean } | null;
  /** What was asked for beyond the account and could not be saved. */
  failed: string[];
}

export function NewUserDialog({ profiles, maxProfiles, onClose, onCreated }: {
  profiles: AccessProfile[];
  maxProfiles: number;
  onClose: () => void;
  onCreated: (created: CreatedUser) => void;
}) {
  const requestJson = useApiRequest();
  const [name, setName] = useState('');
  const [email, setEmail] = useState('');
  // The server takes the part before the @ when none is sent, which two people can share: it is offered and can be changed.
  const [chosenUserName, setUserName] = useState<string | null>(null);
  const userName = chosenUserName ?? email.split('@')[0].trim();
  const [profileIds, setProfileIds] = useState<string[]>(['viewer']);
  const [step, setStep] = useState<1 | 2>(1);
  const [phone, setPhone] = useState('');
  // Null while there is no WhatsApp account to register a number on: the field is then not offered.
  const [whatsAppAccount, setWhatsAppAccount] = useState<string | null>(null);
  const [extension] = useState(newPersonExtension);
  const [extra, setExtra] = useState<unknown>(() => extension?.initial);
  const [isSaving, setIsSaving] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const missing = (step === 1
    ? [!name.trim() && t('Name'), !email.trim() && t('Email'), !userName.trim() && t('User name')]
    : [profileIds.length === 0 && t('Access profiles')]
  ).filter(Boolean).join(', ');
  const incomplete = missing !== '';

  useEffect(() => {
    let current = true;
    Promise.resolve(requestJson('/api/admin/channels/whatsapp/settings'))
      .then((settings) => { if (current && settings) setWhatsAppAccount(accountIdOf(settings as WhatsAppSettings)); })
      .catch(() => undefined);
    return () => { current = false; };
  }, [requestJson]);

  /** The account already exists: each extra is tried on its own and a failure only says what is left to do. */
  const saveExtras = async (userId: string): Promise<string[]> => {
    const failed: string[] = [];
    const digits = phone.replace(/\D/g, '');
    if (whatsAppAccount && phone.trim()) {
      try {
        await requestJson('/api/admin/channels/sender-links', {
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({ channel: 'whatsapp', channelAccountId: whatsAppAccount, senderId: digits || phone.trim(), userId }),
        });
      } catch (failure) {
        failed.push(t('Phone: {reason}', { reason: failure instanceof Error ? failure.message : t('not saved') }));
      }
    }
    if (extension) {
      try {
        failed.push(...await extension.save(userId, extra, requestJson));
      } catch (failure) {
        failed.push(failure instanceof Error ? failure.message : t('not saved'));
      }
    }
    return failed;
  };

  const create = async () => {
    setIsSaving(true);
    setError(null);
    try {
      const user = await requestJson('/api/auth/profiles', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ displayName: name.trim(), email: email.trim(), userName: userName.trim(), password: unusablePassword(), profileIds }),
      }) as UserAccessProfile;
      // The account exists from here on: a failed link or extra must not offer to create it a second time.
      const failed = await saveExtras(user.userId);
      const ticket = await requestJson(`/api/admin/users/${user.userId}/password-reset`, { method: 'POST' })
        .then((value) => value as CreatedUser['ticket'])
        .catch(() => null);
      onCreated({ user, ticket, failed });
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : t('Could not create the user.'));
    } finally {
      setIsSaving(false);
    }
  };

  return (
    <LariModal
      title={t('New user')}
      onClose={onClose}
      footer={(
        <FormFooter onCancel={onClose}>
          {step === 2 && <Button onClick={() => setStep(1)} disabled={isSaving}>{t('Back')}</Button>}
          {step === 1
            ? <Button type="primary" onClick={() => setStep(2)} disabled={incomplete}>{t('Next')}</Button>
            : <Button type="primary" onClick={() => void create()} loading={isSaving} disabled={incomplete}>{t('Create user')}</Button>}
        </FormFooter>
      )}
    >
      <Flex vertical gap="middle">
        <Typography.Text strong>{step === 1 ? t('1 of 2: who the person is') : t('2 of 2: what the person does')}</Typography.Text>
        {step === 1 ? (
          <>
            <FormField label={t('Name')} required>
              <Input aria-label={t('Name')} value={name} maxLength={80} onChange={(event) => setName(event.target.value)} />
            </FormField>
            <FormField label={t('Email')} required hint={t('The person signs in with it and chooses a password from the link you get next.')}>
              <Input aria-label={t('Email')} type="email" value={email} onChange={(event) => setEmail(event.target.value)} />
            </FormField>
            <FormField label={t('User name')} required hint={t('It must be different from everyone else\'s.')}>
              <Input aria-label={t('User name')} value={userName} maxLength={64} onChange={(event) => setUserName(event.target.value)} />
            </FormField>
          </>
        ) : (
          <>
            <FormField label={t('Access profiles')}>
              <AccessProfileSelect aria-label={t('Access profiles')} profiles={profiles} value={profileIds} maxSelected={maxProfiles} onChange={setProfileIds} />
            </FormField>
            {whatsAppAccount && (
              <FormField label={t('WhatsApp number (optional)')} hint={t('With the country and area codes.')}>
                <Input aria-label={t('WhatsApp number (optional)')} type="tel" value={phone} maxLength={32} onChange={(event) => setPhone(event.target.value)} />
              </FormField>
            )}
            {whatsAppAccount && phone.trim() && (
              <Alert type="warning" showIcon title={t('Check the number. It works at once, without confirmation: a wrong number lets another person act as them.')} />
            )}
            {extension?.render(extra, setExtra)}
          </>
        )}
        {/* A disabled button says nothing by itself. */}
        {incomplete && <Typography.Text type="secondary">{t('To create the user, fill in: {fields}.', { fields: missing })}</Typography.Text>}
        {error && <Alert type="error" showIcon role="alert" title={t('Could not create the user')} description={error} />}
      </Flex>
    </LariModal>
  );
}
