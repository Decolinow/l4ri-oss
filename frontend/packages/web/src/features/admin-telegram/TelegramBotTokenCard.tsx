import React, { useCallback, useEffect, useState } from 'react';
import { Button, Card, Flex, Input, Typography } from 'antd';
import { LariAlert } from '../../design-system/components/LariAlert';
import { useLariConfirm } from '../../design-system/hooks';
import { useApiRequest } from '../../hooks/useApiRequest';
import { t } from '../../i18n';

const BOT_PATH = '/api/admin/channels/telegram/bot';

interface BotStatus {
  configured: boolean;
  source: 'none' | 'screen' | 'server';
  botId: string | null;
  canSave: boolean;
}

/** The bot token: written and tested, never read back. Hidden when the server has no route for it (channel off). */
export function TelegramBotTokenCard({
  onNotice,
  onError,
  onConfigured,
}: {
  onNotice: (message: string) => void;
  onError: (message: string | null) => void;
  /** Whether a bot token exists, once known. */
  onConfigured?: (configured: boolean) => void;
}) {
  const requestJson = useApiRequest();
  const { confirm } = useLariConfirm();
  const [status, setStatus] = useState<BotStatus | null>(null);
  const [token, setToken] = useState('');
  const [busy, setBusy] = useState(false);
  const [result, setResult] = useState<{ ok: boolean; message: string } | null>(null);

  const load = useCallback(async () => {
    const answer = (await requestJson(BOT_PATH)) as BotStatus;
    const known = typeof answer?.source === 'string' ? answer : null;
    setStatus(known);
    if (known) onConfigured?.(known.configured);
  }, [onConfigured, requestJson]);

  useEffect(() => {
    load().catch(() => setStatus(null));
  }, [load]);

  if (!status) return null;

  const run = async (action: () => Promise<void>) => {
    setBusy(true);
    setResult(null);
    onError(null);
    try {
      await action();
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to save the bot token.'));
    } finally {
      setBusy(false);
    }
  };

  const save = () => run(async () => {
    await requestJson(BOT_PATH, {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ token: token.trim() }),
    });
    setToken('');
    onNotice(t('Bot token saved.'));
    await load();
  });

  const test = () => run(async () => {
    setResult((await requestJson(`${BOT_PATH}/test`, { method: 'POST' })) as { ok: boolean; message: string });
  });

  const remove = async () => {
    const accepted = await confirm(
      t('The bot will use the server configuration again, if it has a token.'),
      { confirmLabel: t('Remove saved token') },
    );
    if (!accepted) return;
    await run(async () => {
      await requestJson(BOT_PATH, { method: 'DELETE' });
      onNotice(t('Bot token removed.'));
      await load();
    });
  };

  return (
    <Card title={t('Bot token')}>
      <Flex vertical gap="small" align="flex-start">
        <Typography.Text type="secondary">
          {status.source === 'screen'
            ? t('Saved on this screen. It is never shown again.')
            : status.source === 'server'
              ? t('Set in the server configuration.')
              : t('No token yet: the bot neither receives nor sends.')}
        </Typography.Text>
        {status.botId && <Typography.Text>{t('Bot number {id}', { id: status.botId })}</Typography.Text>}
        {status.canSave && (
          <Input.Password
            aria-label={t('Bot token')}
            placeholder={t('Paste the token BotFather gave')}
            autoComplete="new-password"
            visibilityToggle={false}
            value={token}
            onChange={(event) => setToken(event.target.value)}
          />
        )}
        <Flex gap="small" wrap>
          {status.canSave && (
            <Button type="primary" loading={busy} disabled={!token.trim()} onClick={save}>{t('Save token')}</Button>
          )}
          {status.configured && <Button disabled={busy} onClick={test}>{t('Test token')}</Button>}
          {status.source === 'screen' && <Button danger disabled={busy} onClick={remove}>{t('Remove saved token')}</Button>}
        </Flex>
        {result && <LariAlert tone={result.ok ? 'note' : 'error'}>{result.message}</LariAlert>}
      </Flex>
    </Card>
  );
}
