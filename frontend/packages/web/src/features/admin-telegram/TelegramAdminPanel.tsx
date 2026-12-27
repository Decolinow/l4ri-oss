import React, { useCallback, useEffect, useState } from 'react';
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
import { LariPageSkeleton } from '../../design-system/components/LariPageSkeleton';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { useLariConfirm } from '../../design-system/hooks';
import { useApiRequest } from '../../hooks/useApiRequest';
import { AdminLoadFailure, useLoadFailure } from '../admin/loadFailure';
import { formatDisplayDate } from '../../utils/formatting';
import { t, tn } from '../../i18n';
import type { ModuleStatus, UserAccessProfile } from '../../types';
import type { SenderLink } from '../admin-whatsapp/types';
// Same look as the WhatsApp screen: its grid, wrapping and 44 px touch targets.
import '../admin-whatsapp/admin-whatsapp.css';
import { TelegramBotTokenCard } from './TelegramBotTokenCard';

const LINKS_PATH = '/api/admin/channels/sender-links';

/** Enough to tell two links apart; the id is personal data. */
const maskId = (senderId: string) => `•••• ${senderId.slice(-4)}`;

function StateTag({ link }: { link: SenderLink }) {
  const state = link.revoked ? 'Revoked' : 'Active';
  return (
    <LariStatusTag
      status={state}
      tone={link.revoked ? 'error' : 'success'}
      labels={{ [state]: link.revoked ? t('Revoked') : t('Active') }}
    />
  );
}

export default function TelegramAdminPanel({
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
  const { confirm } = useLariConfirm();
  const [links, setLinks] = useState<SenderLink[]>([]);
  const [users, setUsers] = useState<UserAccessProfile[]>([]);
  const [isLoading, setIsLoading] = useState(true);
  const [adding, setAdding] = useState(false);
  const [openId, setOpenId] = useState<string | null>(null);
  const [showRevoked, setShowRevoked] = useState(false);
  const [busy, setBusy] = useState(false);
  const [noBot, setNoBot] = useState(false);
  const onConfigured = useCallback((configured: boolean) => setNoBot(!configured), []);

  const load = useCallback(async () => {
    const [allLinks, allUsers] = await Promise.all([requestJson(LINKS_PATH), requestJson('/api/admin/users')]);
    setLinks((allLinks as SenderLink[]).filter((link) => link.channel === 'telegram'));
    setUsers(allUsers as UserAccessProfile[]);
  }, [requestJson]);

  useEffect(() => {
    setIsLoading(true);
    load()
      .catch((error: unknown) => loadFailure.fail(error))
      .finally(() => setIsLoading(false));
  }, [load, loadFailure.attempt]);

  if (isLoading) return <LariPageSkeleton label={t('Loading Telegram')} rows={6} card />;
  if (loadFailure.failure) {
    return <AdminLoadFailure error={loadFailure.failure.error} subject="Telegram" onRetry={loadFailure.retry} />;
  }

  /** The person's name, never an id. */
  const nameOf = (userId: string | null | undefined) => {
    const user = users.find((candidate) => candidate.userId === userId);
    return user?.displayName || user?.email || t('Removed user');
  };
  const live = links.filter((link) => !link.revoked);
  const revokedCount = links.length - live.length;
  const shown = showRevoked ? links : live;
  const open = links.find((link) => link.id === openId);
  const turnedOff = modules.some((module) => module.name === 'telegram' && !module.isEnabled);

  const revoke = async (link: SenderLink) => {
    const accepted = await confirm(
      t('{name} will stop talking to Lari on Telegram. To come back, a new link is needed.', { name: nameOf(link.userId) }),
      { confirmLabel: t('Revoke') },
    );
    if (!accepted) return;
    setBusy(true);
    onError(null);
    try {
      await requestJson(`${LINKS_PATH}/${link.id}`, { method: 'DELETE' });
      setOpenId(null);
      onNotice(t('Link revoked.'));
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to change the link.'));
    } finally {
      await load().catch(() => undefined);
      setBusy(false);
    }
  };

  const history = (link: SenderLink): string[] => [
    t('Linked by {name} on {date}', { name: nameOf(link.createdBy), date: formatDisplayDate(link.createdAt) }),
    ...(link.lastSeenAt ? [t('Last message on {date}', { date: formatDisplayDate(link.lastSeenAt) })] : []),
    ...(link.revoked && link.revokedAt
      ? [t('Revoked by {name} on {date}', { name: nameOf(link.revokedBy), date: formatDisplayDate(link.revokedAt) })]
      : []),
  ];

  return (
    <Flex vertical gap="middle" className="admin-whatsapp">
      {turnedOff && (
        <LariAlert tone="note">
          {t('Telegram is off in this installation: links are saved, but no message is received.')}
        </LariAlert>
      )}
      <TelegramBotTokenCard onNotice={onNotice} onError={onError} onConfigured={onConfigured} />
      <Flex vertical align="flex-start">
        <Button type="primary" disabled={noBot} onClick={() => setAdding(true)}>{t('Link person')}</Button>
        {noBot && <Typography.Text type="secondary">{t('Save the bot token above before linking a person.')}</Typography.Text>}
      </Flex>

      {shown.length === 0 ? (
        <LariEmptyState
          title={t('No one is linked')}
          description={t('Only linked people talk to the bot. Messages from anyone else are ignored.')}
        />
      ) : (
        <div className="admin-whatsapp__grid">
          {shown.map((link) => (
            <Card key={link.id} title={nameOf(link.userId)} extra={<StateTag link={link} />}>
              <Flex vertical gap="small" align="flex-start">
                <Typography.Text>{t('Telegram id {id}', { id: maskId(link.senderId) })}</Typography.Text>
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

      {revokedCount > 0 && (
        <Flex vertical align="flex-start">
          <Button type="link" onClick={() => setShowRevoked((value) => !value)}>
            {showRevoked ? t('Hide revoked') : tn(revokedCount, 'Show {count} revoked link', 'Show {count} revoked links')}
          </Button>
        </Flex>
      )}

      {adding && (
        <LinkPerson
          users={users}
          links={links}
          nameOf={nameOf}
          onClose={() => setAdding(false)}
          onLinked={async () => {
            setAdding(false);
            onNotice(t('Person linked.'));
            await load().catch((error: unknown) => loadFailure.fail(error));
          }}
        />
      )}

      {open && (
        <Modal
          title={nameOf(open.userId)}
          subtitle={t('Telegram id {id}', { id: maskId(open.senderId) })}
          className="admin-whatsapp-dialog"
          onClose={() => setOpenId(null)}
          footer={(
            <Flex gap="small" wrap justify="flex-end">
              {!open.revoked && <Button danger loading={busy} onClick={() => revoke(open)}>{t('Revoke')}</Button>}
              <Button onClick={() => setOpenId(null)}>{t('Close')}</Button>
            </Flex>
          )}
        >
          <Flex vertical gap="small" align="flex-start">
            <StateTag link={open} />
            {history(open).map((line) => <Typography.Text key={line}>{line}</Typography.Text>)}
          </Flex>
        </Modal>
      )}
    </Flex>
  );
}

const onlyDigits = (value: string) => value.replace(/\D/g, '').slice(0, 20);

function LinkPerson({
  users,
  links,
  nameOf,
  onClose,
  onLinked,
}: {
  users: UserAccessProfile[];
  /** Every Telegram link, revoked ones included: they tell the bot number already in use. */
  links: SenderLink[];
  nameOf: (userId: string) => string;
  onClose: () => void;
  onLinked: () => Promise<void>;
}) {
  const requestJson = useApiRequest();
  const newest = [...links].sort((a, b) => b.createdAt.localeCompare(a.createdAt))[0];
  const [userId, setUserId] = useState<string>();
  const [senderId, setSenderId] = useState('');
  const [botId, setBotId] = useState(newest?.channelAccountId ?? '');
  const [saving, setSaving] = useState(false);
  const [failure, setFailure] = useState<string | null>(null);

  const owner = links.find((link) => !link.revoked && link.senderId === senderId && link.channelAccountId === botId);
  const problem = owner
    ? t('This Telegram id is already linked to {name}. Revoke that link first.', { name: nameOf(owner.userId) })
    : null;

  const save = async () => {
    setSaving(true);
    setFailure(null);
    try {
      await requestJson(LINKS_PATH, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ channel: 'telegram', channelAccountId: botId, senderId, userId }),
      });
      await onLinked();
    } catch (error) {
      setFailure(error instanceof Error ? error.message : t('Failed to change the link.'));
      setSaving(false);
    }
  };

  return (
    <Modal
      title={t('Link person')}
      className="admin-whatsapp-dialog"
      error={failure}
      onClose={() => !saving && onClose()}
      footer={(
        <FormFooter
          onCancel={onClose}
          blockedReason={describeMissingFields([!userId && t('User'), !senderId && t('Telegram id'), !botId && t('Bot number')])}
        >
          <Button type="primary" loading={saving} disabled={!userId || !senderId || !botId || Boolean(problem)} onClick={save}>
            {t('Link')}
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
        <FormField
          label={t('Telegram id')}
          span={2}
          required
          hint={t('Only digits. Ask the person to tap Start on the bot: the server log then shows their id.')}
        >
          <Input
            aria-label={t('Telegram id')}
            inputMode="numeric"
            value={senderId}
            onChange={(event) => setSenderId(onlyDigits(event.target.value))}
          />
        </FormField>
        <FormField
          label={t('Bot number')}
          span={2}
          required
          hint={t('The digits before “:” in the bot token. Never paste the rest of the token.')}
        >
          <Input
            aria-label={t('Bot number')}
            inputMode="numeric"
            value={botId}
            // Cut at ":" so a pasted token never leaves the field.
            onChange={(event) => setBotId(onlyDigits(event.target.value.split(':')[0]))}
          />
        </FormField>
      </FormGrid>
      {problem && <LariAlert tone="error">{problem}</LariAlert>}
      <Typography.Paragraph type="secondary">
        {t('This person will be able to talk to Lari on Telegram, and approve what the approval rules allow.')}
      </Typography.Paragraph>
    </Modal>
  );
}
