import React, { useEffect, useState } from 'react';
import { Button, Card, Flex, Typography } from 'antd';
import { useApiRequest } from '../../hooks/useApiRequest';
import { LariAlert } from '../../design-system/components/LariAlert';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { formatDisplayDate } from '../../utils/formatting';
import { t, tn } from '../../i18n';
import { ConnectionResult } from './ConnectionTab';
import { money } from './RulesTabs';
import type { WhatsAppView } from './WhatsAppAdminPanel';
import type {
  SenderLink, WhatsAppConnectionResult, WhatsAppRulesView, WhatsAppSettings, WhatsAppUnknownSenders,
} from './types';

function ModeBadge({ mode }: { mode: WhatsAppSettings['mode'] }) {
  return (
    <LariStatusTag
      status={mode}
      tone={mode === 'meta' ? 'success' : mode === 'simulator' ? 'warning' : 'neutral'}
      labels={{ off: t('Off'), simulator: t('Simulated'), meta: t('Connected to Meta') }}
    />
  );
}

export function OverviewTab({
  settings,
  links,
  onOpen,
  onNavigate,
  onError,
  spend,
}: {
  spend: WhatsAppRulesView['spend'] | null;
  settings: WhatsAppSettings;
  /** Null when the person may not read the numbers. */
  links: SenderLink[] | null;
  onOpen: (view: WhatsAppView) => void;
  onNavigate?: (path: string) => void;
  onError: (message: string | null) => void;
}) {
  const requestJson = useApiRequest();
  const [testing, setTesting] = useState(false);
  const [result, setResult] = useState<WhatsAppConnectionResult | null>(null);
  const [unknown, setUnknown] = useState<WhatsAppUnknownSenders | null>(null);

  useEffect(() => {
    // Only a count: when nothing keeps it (404) or it cannot be read, the line is left out.
    requestJson('/api/admin/channels/whatsapp/unknown-senders')
      .then((data) => {
        const loaded = data as Partial<WhatsAppUnknownSenders> | null;
        setUnknown(typeof loaded?.messages === 'number' ? loaded as WhatsAppUnknownSenders : null);
      })
      .catch(() => setUnknown(null));
  }, [requestJson]);

  const missing = [
    !settings.accessToken.set && t('Access token'),
    !settings.appSecret.set && t('App secret'),
    !settings.verifyToken.set && t('Verify token'),
  ].filter(Boolean) as string[];
  const lastSeen = links?.map((link) => link.lastSeenAt).filter(Boolean).sort().at(-1);
  const active = links?.filter((link) => !link.revoked && link.state === 'Active').length ?? 0;
  const waiting = links?.filter((link) => !link.revoked && link.state === 'AwaitingConfirmation').length ?? 0;

  // With nobody linked the next step is a number, not a connection test.
  const nobody = links !== null && active + waiting === 0;

  const test = async () => {
    setTesting(true);
    setResult(null);
    onError(null);
    try {
      setResult(await requestJson('/api/admin/channels/whatsapp/test-connection', { method: 'POST' }) as WhatsAppConnectionResult);
    } catch (error) {
      onError(error instanceof Error ? error.message : t('The connection test failed.'));
    } finally {
      setTesting(false);
    }
  };

  return (
    <Flex vertical gap="middle">
      {settings.mode === 'off' && (
        <LariAlert tone="warning" action={{ label: t('Open Connection'), onClick: () => onOpen('connection') }}>
          {t('WhatsApp is off: no message is received or sent.')}
        </LariAlert>
      )}
      {settings.mode === 'meta' && missing.length > 0 && (
        <LariAlert tone="error" action={{ label: t('Open Connection'), onClick: () => onOpen('connection') }}>
          {t('Messages will fail. Missing: {items}.', { items: missing.join(', ') })}
        </LariAlert>
      )}
      <div className="admin-whatsapp__grid">
        <Card title="WhatsApp" extra={<ModeBadge mode={settings.mode} />}>
          <Flex vertical gap="small" align="flex-start">
            {links && (
              <Typography.Text>
                {lastSeen
                  ? t('Last message received: {when}', { when: formatDisplayDate(lastSeen) })
                  : t('No message received yet.')}
              </Typography.Text>
            )}
            {settings.mode === 'simulator' && <Typography.Text type="secondary">{t('Simulated: nothing is really sent.')}</Typography.Text>}
            <Button type={nobody ? 'default' : 'primary'} loading={testing} disabled={settings.mode === 'off'} onClick={test}>
              {t('Test connection')}
            </Button>
            {settings.mode === 'off' && <Typography.Text type="secondary">{t('Turn WhatsApp on to test it.')}</Typography.Text>}
            {result && <ConnectionResult result={result} />}
          </Flex>
        </Card>
        {spend && (
          <Card title={t('This month')}>
            <Flex vertical gap="small" align="flex-start">
              <Typography.Text>
                {t('Spent {spent} of {cap}', { spent: money(spend.committed, spend.currency), cap: money(spend.cap, spend.currency) })}
              </Typography.Text>
              <Button onClick={() => onOpen('limits')}>{t('See limits')}</Button>
            </Flex>
          </Card>
        )}
        <Card title={t('Who can talk')}>
          <Flex vertical gap="small" align="flex-start">
            {links ? (
              <>
                <Typography.Text>{tn(active, '{count} active number', '{count} active numbers')}</Typography.Text>
                <Typography.Text>{tn(waiting, '{count} number awaiting confirmation', '{count} numbers awaiting confirmation')}</Typography.Text>
                <Button type={nobody ? 'primary' : 'default'} onClick={() => onOpen('numbers')}>{t('See numbers')}</Button>
              </>
            ) : (
              <Typography.Text type="secondary">{t('Seeing the numbers needs the permission to manage users.')}</Typography.Text>
            )}
            {unknown && (
              <Typography.Text type="secondary">
                {tn(unknown.messages, '{count} message from unknown numbers ignored', '{count} messages from unknown numbers ignored')}
                {unknown.lastAt && ` · ${t('Last one on {date}', { date: formatDisplayDate(unknown.lastAt) })}`}
              </Typography.Text>
            )}
            {onNavigate && <Button onClick={() => onNavigate('/approvals')}>{t('Open approvals')}</Button>}
          </Flex>
        </Card>
      </div>
    </Flex>
  );
}
