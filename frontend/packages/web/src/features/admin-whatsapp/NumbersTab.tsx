import React, { useState } from 'react';
import { Button, Card, Flex, Input, Select, Typography } from 'antd';
import {
  LariFormField as FormField,
  LariFormFooter as FormFooter,
  LariFormGrid as FormGrid,
  describeMissingFields,
} from '../../design-system/components/LariForm';
import { LariAlert } from '../../design-system/components/LariAlert';
import { LariEmptyState } from '../../design-system/components/LariEmptyState';
import { LariModal as Modal } from '../../design-system/components/LariModal';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { useLariConfirm } from '../../design-system/hooks';
import { useApiRequest } from '../../hooks/useApiRequest';
import { formatDisplayDate } from '../../utils/formatting';
import { msg, t, tn } from '../../i18n';
import type { UserAccessProfile } from '../../types';
import { formatPhoneInput, isValidPhone, maskPhone, phoneDigits } from './phone';
import { NumberActions, NumberPermissions } from './NumberPermissions';
import { accountIdOf, type SenderLink, type SenderLinkState, type WhatsAppSettings } from './types';

const LINKS_PATH = '/api/admin/channels/sender-links';

const STATE_TONES = { Active: 'success', AwaitingConfirmation: 'warning', Paused: 'neutral', Revoked: 'error' } as const;

const STATE_LABELS: Record<SenderLinkState, string> = {
  Active: msg('Active'),
  AwaitingConfirmation: msg('Awaiting confirmation'),
  Paused: msg('Paused'),
  Revoked: msg('Revoked'),
};

const stateOf = (link: SenderLink): SenderLinkState => (link.revoked ? 'Revoked' : link.state);

function StateTag({ link }: { link: SenderLink }) {
  const state = stateOf(link);
  return <LariStatusTag status={state} tone={STATE_TONES[state]} labels={{ [state]: t(STATE_LABELS[state]) }} />;
}

/** The person's name, never an id. */
const useNames = (users: UserAccessProfile[]) => (userId: string | null | undefined): string => {
  const user = users.find((candidate) => candidate.userId === userId);
  return user?.displayName || user?.email || t('Removed user');
};

export function NumbersTab({
  settings,
  links,
  users,
  reload,
  onNotice,
  onError,
}: {
  settings: WhatsAppSettings;
  links: SenderLink[];
  users: UserAccessProfile[];
  reload: () => Promise<void>;
  onNotice: (message: string) => void;
  onError: (message: string | null) => void;
}) {
  const requestJson = useApiRequest();
  const { confirm } = useLariConfirm();
  const nameOf = useNames(users);
  const [adding, setAdding] = useState(false);
  const [openId, setOpenId] = useState<string | null>(null);
  const [showRevoked, setShowRevoked] = useState(false);
  const [disablingAll, setDisablingAll] = useState(false);
  const [typed, setTyped] = useState('');
  const [busy, setBusy] = useState(false);

  const live = links.filter((link) => !link.revoked);
  const revokedCount = links.length - live.length;
  const shown = showRevoked ? links : live;
  const open = links.find((link) => link.id === openId);
  const blocked = accountIdOf(settings) ? null : t('Fill the phone number id under Connection first.');
  const confirmationWord = t('REVOKE');

  const run = async (action: () => Promise<void>) => {
    setBusy(true);
    onError(null);
    try {
      await action();
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to change the number.'));
    } finally {
      // A partial failure still changed something, so the list is read again either way.
      await reload().catch(() => undefined);
      setBusy(false);
    }
  };

  const setPaused = (link: SenderLink, paused: boolean) => run(async () => {
    await requestJson(`${LINKS_PATH}/${link.id}/${paused ? 'pause' : 'resume'}`, { method: 'POST' });
    onNotice(paused ? t('Number paused.') : t('Number resumed.'));
  });

  const revoke = async (link: SenderLink) => {
    const accepted = await confirm(
      t('{name} will stop talking to Lari on this number. To come back, a new authorization is needed.', { name: nameOf(link.userId) }),
      { confirmLabel: t('Revoke') },
    );
    if (!accepted) return;
    await run(async () => {
      await requestJson(`${LINKS_PATH}/${link.id}`, { method: 'DELETE' });
      setOpenId(null);
      onNotice(t('Number revoked.'));
    });
  };

  const active = live.filter((link) => link.state === 'Active');
  const pauseAll = async () => {
    const accepted = await confirm(
      tn(active.length, '{count} number will stop being answered until you resume it.', '{count} numbers will stop being answered until you resume them.'),
      { confirmLabel: t('Disable all') },
    );
    if (!accepted) return;
    await run(async () => {
      for (const link of active) {
        await requestJson(`${LINKS_PATH}/${link.id}/pause`, { method: 'POST' });
      }
      onNotice(t('All numbers were paused.'));
    });
  };

  const revokeAll = () => run(async () => {
    for (const link of live) {
      await requestJson(`${LINKS_PATH}/${link.id}`, { method: 'DELETE' });
    }
    setDisablingAll(false);
    onNotice(t('All numbers were revoked.'));
  });

  const history = (link: SenderLink): string[] => [
    t('Authorized by {name} on {date}', { name: nameOf(link.createdBy), date: formatDisplayDate(link.createdAt) }),
    ...(link.confirmedAt
      ? [t('Confirmed by {name} on {date}', { name: nameOf(link.userId), date: formatDisplayDate(link.confirmedAt) })]
      : []),
    ...(link.lastSeenAt ? [t('Last message on {date}', { date: formatDisplayDate(link.lastSeenAt) })] : []),
    ...(link.revoked && link.revokedAt
      ? [t('Revoked by {name} on {date}', { name: nameOf(link.revokedBy), date: formatDisplayDate(link.revokedAt) })]
      : []),
  ];

  return (
    <Flex vertical gap="middle">
      <Flex vertical gap="small" align="flex-start">
        <Button type="primary" disabled={Boolean(blocked)} onClick={() => setAdding(true)}>{t('Authorize number')}</Button>
        {blocked && <Typography.Text type="secondary">{blocked}</Typography.Text>}
      </Flex>

      {shown.length === 0 ? (
        <LariEmptyState
          title={t('No number is authorized')}
          description={t('Only authorized numbers talk to Lari. Messages from any other number are ignored.')}
        />
      ) : (
        <div className="admin-whatsapp__grid">
          {shown.map((link) => (
            <Card key={link.id} title={nameOf(link.userId)} extra={<StateTag link={link} />}>
              <Flex vertical gap="small" align="flex-start">
                <Typography.Text>{maskPhone(link.senderId)}</Typography.Text>
                <Typography.Text type="secondary">
                  {link.lastSeenAt
                    ? t('Last message on {date}', { date: formatDisplayDate(link.lastSeenAt) })
                    : t('No message yet')}
                </Typography.Text>
                <Button onClick={() => setOpenId(link.id)} aria-label={t('Details of {name}', { name: nameOf(link.userId) })}>
                  {t('Details')}
                </Button>
              </Flex>
            </Card>
          ))}
        </div>
      )}

      <Flex gap="small" wrap justify="space-between">
        {revokedCount > 0 ? (
          <Button type="link" onClick={() => setShowRevoked((value) => !value)}>
            {showRevoked ? t('Hide revoked') : tn(revokedCount, 'Show {count} revoked', 'Show {count} revoked numbers')}
          </Button>
        ) : <span />}
        {live.length > 0 && (
          <Flex gap="small" wrap align="center">
            {active.length === 0 && <Typography.Text type="secondary">{t('Only an active number can be paused.')}</Typography.Text>}
            <Button loading={busy} disabled={active.length === 0} onClick={() => void pauseAll()}>{t('Disable all numbers')}</Button>
          </Flex>
        )}
      </Flex>

      {live.length > 0 && (
        <section className="admin-whatsapp__danger" aria-label={t('Remove access')}>
          <Typography.Text strong>{t('Remove access')}</Typography.Text>
          <Typography.Text type="secondary">{t('Revoking ends the link of every number and cannot be undone.')}</Typography.Text>
          <Button danger onClick={() => { setTyped(''); setDisablingAll(true); }}>{t('Revoke all numbers')}</Button>
        </section>
      )}

      {adding && (
        <AuthorizeNumber
          settings={settings}
          users={users}
          links={live}
          onClose={() => setAdding(false)}
          reload={reload}
        />
      )}

      {open && (
        <Modal
          title={nameOf(open.userId)}
          subtitle={maskPhone(open.senderId)}
          className="admin-whatsapp-dialog"
          onClose={() => setOpenId(null)}
          footer={(
            <Flex gap="small" wrap justify="flex-end">
              {!open.revoked && open.state === 'Active' && (
                <Button loading={busy} onClick={() => setPaused(open, true)}>{t('Pause')}</Button>
              )}
              {!open.revoked && open.state === 'Paused' && (
                <Button type="primary" loading={busy} onClick={() => setPaused(open, false)}>{t('Resume')}</Button>
              )}
              <Button onClick={() => setOpenId(null)}>{t('Close')}</Button>
            </Flex>
          )}
        >
          <Flex vertical gap="small" align="flex-start">
            <StateTag link={open} />
            {!open.revoked && open.validUntil && new Date(open.validUntil) <= new Date() && (
              <LariAlert tone="warning">{t('The validity ended: this number is not answered.')}</LariAlert>
            )}
            {!open.revoked && open.state === 'AwaitingConfirmation' && (
              <LariAlert tone="note">
                {t('The person confirms on their phone: they get a new code under Preferences, WhatsApp.')}
              </LariAlert>
            )}
            {history(open).map((line) => <Typography.Text key={line}>{line}</Typography.Text>)}
            {!open.revoked && (
              <>
                <NumberActions key={`actions-${open.id}`} link={open} onNotice={onNotice} onError={onError} reload={reload} />
                <NumberPermissions key={open.id} link={open} onNotice={onNotice} onError={onError} reload={reload} />
                <section className="admin-whatsapp__danger" aria-label={t('Remove access')}>
                  <Typography.Text strong>{t('Remove access')}</Typography.Text>
                  <Typography.Text type="secondary">{t('Revoking ends the link of this number and cannot be undone.')}</Typography.Text>
                  <Button danger disabled={busy} onClick={() => revoke(open)}>{t('Revoke')}</Button>
                </section>
              </>
            )}
          </Flex>
        </Modal>
      )}

      {disablingAll && (
        <Modal
          title={t('Revoke all numbers')}
          subtitle={tn(live.length, '{count} number will be revoked.', '{count} numbers will be revoked.')}
          className="admin-whatsapp-dialog"
          onClose={() => !busy && setDisablingAll(false)}
          footer={(
            <FormFooter onCancel={() => setDisablingAll(false)}>
              <Button type="primary" danger loading={busy} disabled={typed.trim() !== confirmationWord} onClick={revokeAll}>
                {t('Revoke all')}
              </Button>
            </FormFooter>
          )}
        >
          <FormField label={t('Type {word} to confirm', { word: confirmationWord })}>
            <Input aria-label={t('Confirmation word')} value={typed} onChange={(event) => setTyped(event.target.value)} />
          </FormField>
        </Modal>
      )}
    </Flex>
  );
}

function AuthorizeNumber({
  settings,
  users,
  links,
  onClose,
  reload,
}: {
  settings: WhatsAppSettings;
  users: UserAccessProfile[];
  /** The links that are not revoked. */
  links: SenderLink[];
  onClose: () => void;
  reload: () => Promise<void>;
}) {
  const requestJson = useApiRequest();
  const nameOf = useNames(users);
  const [userId, setUserId] = useState<string>();
  const [phone, setPhone] = useState('+55');
  const [saving, setSaving] = useState(false);
  const [failure, setFailure] = useState<string | null>(null);
  const [done, setDone] = useState<string | null>(null);

  const digits = phoneDigits(phone);
  const owner = links.find((link) => link.senderId === digits);
  const problem = owner
    ? t('This number is already linked to {name}. Revoke that link first.', { name: nameOf(owner.userId) })
    : null;
  const valid = isValidPhone(phone);

  const save = async () => {
    setSaving(true);
    setFailure(null);
    try {
      await requestJson(LINKS_PATH, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ channel: 'whatsapp', channelAccountId: accountIdOf(settings), senderId: digits, userId }),
      });
      setDone(nameOf(userId));
      await reload();
    } catch (error) {
      setFailure(error instanceof Error ? error.message : t('Failed to change the number.'));
    } finally {
      setSaving(false);
    }
  };

  if (done) {
    return (
      <Modal
        title={t('Number authorized')}
        className="admin-whatsapp-dialog"
        onClose={onClose}
        footer={<Button type="primary" onClick={onClose}>{t('Close')}</Button>}
      >
        <Flex vertical gap="small" align="flex-start">
          <Typography.Text>{t('{name} can already talk to Lari on this number.', { name: done })}</Typography.Text>
          <Typography.Text type="secondary">{t('To remove it, open the number and choose Revoke.')}</Typography.Text>
        </Flex>
      </Modal>
    );
  }

  return (
    <Modal
      title={t('Authorize number')}
      className="admin-whatsapp-dialog"
      error={failure}
      onClose={() => !saving && onClose()}
      footer={(
        <FormFooter
          onCancel={onClose}
          blockedReason={describeMissingFields([!userId && t('User'), !valid && t('Number')])}
        >
          <Button type="primary" loading={saving} disabled={!userId || !valid || Boolean(problem)} onClick={save}>
            {t('Authorize')}
          </Button>
        </FormFooter>
      )}
    >
      <FormGrid columns={2}>
        <FormField label={t('User')} span={2} required>
          <Select
            aria-label={t('User')}
            showSearch={{ optionFilterProp: 'label' }}
            value={userId}
            onChange={setUserId}
            placeholder={t('Search by name')}
            className="lari-u-width-100-percent"
            options={users
              .filter((user) => user.isActive && !user.isServiceAccount)
              .map((user) => ({ value: user.userId, label: user.displayName || user.email }))}
          />
        </FormField>
        <FormField label={t('Number')} span={2} required hint={t('With country and area code.')}>
          <Input
            aria-label={t('Number')}
            inputMode="tel"
            value={phone}
            onChange={(event) => setPhone(formatPhoneInput(event.target.value))}
          />
        </FormField>
      </FormGrid>
      <LariAlert tone="warning">
        {t('Check the number. It works at once, without confirmation: a wrong number lets another person act as this user.')}
      </LariAlert>
      {problem && <LariAlert tone="error">{problem}</LariAlert>}
      <Typography.Paragraph type="secondary">
        {t('This person will be able to talk to Lari with their own permissions, and approve what the approval rules allow.')}
      </Typography.Paragraph>
    </Modal>
  );
}
