import React, { useCallback, useEffect, useState } from 'react';
import { Button, Flex, Input, Typography } from 'antd';
import { LariFormField as FormField } from '../../design-system/components/LariForm';
import { LariAlert } from '../../design-system/components/LariAlert';
import { LariPageSkeleton } from '../../design-system/components/LariPageSkeleton';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { LariTechnicalDetails } from '../../design-system/components/LariTechnicalDetails';
import { useLariConfirm } from '../../design-system/hooks';
import { useApiRequest } from '../../hooks/useApiRequest';
import { AdminLoadFailure, useLoadFailure } from '../admin/loadFailure';
import { formatDisplayDate } from '../../utils/formatting';
import { t } from '../../i18n';
import type { HomeTabProps } from './HomeAdminPanel';
import { STATUS_LABELS, type HomeConnection, type HomeTestResult } from './types';

const PATH = '/api/home/connection';
const TONES = { notConfigured: 'neutral', connected: 'success', unreachable: 'warning', tokenRejected: 'error' } as const;
const PRIVATE_IPV4 = /^(10\.|192\.168\.|172\.(1[6-9]|2\d|3[01])\.|100\.(6[4-9]|[7-9]\d|1[01]\d|12[0-7])\.)\d/;

/** The IP and port to allow when the network rule would cut this address; null when it would not. Names are not judged. */
function blockedByNetwork(typed: string, allows: string | null | undefined) {
  if (!allows) return null;
  let url: URL;
  try {
    url = new URL(typed);
  } catch {
    return null;
  }
  const ip = url.hostname;
  if (!/^(\d+\.){3}\d+$/.test(ip) || !PRIVATE_IPV4.test(ip)) return null;
  const port = url.port || (url.protocol === 'https:' ? '443' : '80');
  const [allowedIp, allowedPort] = allows.split(':');
  return port === allowedPort && (allowedIp === '*' || allowedIp === ip) ? null : { ip, port };
}

export default function ConnectionTab({ onNotice, onError }: HomeTabProps) {
  const requestJson = useApiRequest();
  const { confirm } = useLariConfirm();
  const failure = useLoadFailure();
  const [connection, setConnection] = useState<HomeConnection | null>(null);
  const [url, setUrl] = useState('');
  // Only what is typed now: the saved token is never sent to the browser.
  const [token, setToken] = useState('');
  const [busy, setBusy] = useState<'save' | 'test' | 'remove' | null>(null);
  const [result, setResult] = useState<HomeTestResult | null>(null);

  const load = useCallback(async () => {
    const saved = await requestJson(PATH) as HomeConnection;
    setConnection(saved);
    setUrl(saved.baseUrl ?? '');
  }, [requestJson]);

  useEffect(() => {
    load().catch((error: unknown) => failure.fail(error));
  }, [load, failure.attempt]);

  if (failure.failure) {
    return <AdminLoadFailure error={failure.failure.error} subject={t('Smart home')} onRetry={failure.retry} />;
  }
  if (!connection) return <LariPageSkeleton label={t('Loading the home connection')} rows={4} card />;

  const run = async (kind: 'save' | 'test' | 'remove', work: () => Promise<void>) => {
    setBusy(kind);
    onError(null);
    try {
      await work();
    } catch (error) {
      // The refusals of the server are sentences of the catalog.
      onError(error instanceof Error ? t(error.message) : t('The request failed.'));
    } finally {
      setBusy(null);
    }
  };

  const save = () => run('save', async () => {
    const saved = await requestJson(PATH, {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ baseUrl: url.trim(), ...(token.trim() ? { token: token.trim() } : {}) }),
    }) as HomeConnection;
    setConnection(saved);
    setUrl(saved.baseUrl ?? '');
    setToken('');
    setResult(null);
    onNotice(t('Connection saved.'));
  });

  const test = () => run('test', async () => {
    setResult(null);
    setResult(await requestJson(`${PATH}/test`, { method: 'POST' }) as HomeTestResult);
    await load();
  });

  const remove = async () => {
    const accepted = await confirm(t('The agents stop controlling the home and the saved token is deleted.'), {
      confirmLabel: t('Disconnect'),
    });
    if (!accepted) return;
    await run('remove', async () => {
      await requestJson(PATH, { method: 'DELETE' });
      setResult(null);
      setToken('');
      await load();
      onNotice(t('Home disconnected.'));
    });
  };

  const addressChanged = url.trim().replace(/\/+$/, '') !== (connection.baseUrl ?? '').replace(/\/+$/, '');
  const needsToken = !connection.configured || addressChanged;
  const unsaved = addressChanged || token.trim() !== '';
  const mdnsName = /^(https?:\/\/)?[^/:]+\.local\.?(:\d+)?\/?$/i.test(url.trim()) && !/\.cluster\.local/i.test(url);

  const blocked = blockedByNetwork(url.trim(), connection.networkAllows);
  // A name of the cluster itself means nothing to who lives in the house.
  const internalAddress = /\.cluster\.local\.?(:\d+)?\/?$/i.test(connection.baseUrl ?? '');
  const addressField = (
    <FormField label={t('Home Assistant address (IP or name, with the port)')} required hint={t('IP address or name, with the port, for example http://192.168.0.20:8123. Reserve the address on your router so it does not change.')}>
      <Input aria-label={t('Home Assistant address (IP or name, with the port)')} value={url} inputMode="url" onChange={(event) => setUrl(event.target.value)} />
    </FormField>
  );

  return (
    <Flex vertical gap="middle" className="casa__item">
      <Flex gap="small" wrap align="center">
        <LariStatusTag
          status={connection.status}
          labels={{ [connection.status]: t(STATUS_LABELS[connection.status] ?? connection.status) }}
          tone={TONES[connection.status as keyof typeof TONES]}
        />
        {connection.status === 'unreachable' && connection.lastSeenAt && (
          <Typography.Text type="secondary">
            {t('Last answer on {date}', { date: formatDisplayDate(connection.lastSeenAt) })}
          </Typography.Text>
        )}
      </Flex>

      <LariAlert tone="note">
        {t('Create a user only for Lari in Home Assistant and make the access key there. Home Assistant does not limit which devices that user controls: the list in the Devices tab does.')}
      </LariAlert>

      {internalAddress ? (
        <>
          <Typography.Text>{t('The home is reached through an internal address of this installation.')}</Typography.Text>
          <LariTechnicalDetails>{addressField}</LariTechnicalDetails>
        </>
      ) : addressField}
      <FormField
        label={t('Access key')}
        required={needsToken}
        hint={connection.configured
          ? t('Saved token ends in {hint}, saved on {date}. Leave empty to keep it.', {
            hint: connection.tokenHint ?? '', date: formatDisplayDate(connection.tokenSavedAt),
          })
          : t('To create it in Home Assistant, open your profile, then Security, long-lived access tokens. It is stored encrypted and never shown again.')}
      >
        <Input.Password
          aria-label={t('Access key')}
          value={token}
          autoComplete="new-password"
          onChange={(event) => setToken(event.target.value)}
        />
      </FormField>

      {mdnsName && (
        <LariAlert tone="warning">
          {t('Names ending in .local, such as homeassistant.local, do not work from inside the cluster Lari runs in. Use the IP address.')}
        </LariAlert>
      )}

      {blocked && (
        <LariAlert tone="error">
          {t('The network rule of this installation blocks this address. Set networkPolicy.homeAssistant.ip={ip} and networkPolicy.homeAssistant.port={port}, then update the installation.', blocked)}
        </LariAlert>
      )}

      {url.trim().toLowerCase().startsWith('http://') && (
        <LariAlert tone="warning">
          {t('With http the token travels unencrypted on the home network. Use it only for an address inside your home.')}
        </LariAlert>
      )}

      <Flex gap="small" wrap>
        <Button type="primary" loading={busy === 'save'} disabled={!url.trim() || (needsToken && !token.trim())} onClick={save}>
          {t('Save')}
        </Button>
        <Button loading={busy === 'test'} disabled={!connection.configured || unsaved} onClick={test}>
          {t('Test connection')}
        </Button>
      </Flex>

      {connection.configured && unsaved && (
        <Typography.Text type="secondary">{t('Save before testing the connection.')}</Typography.Text>
      )}

      {result && (result.status === 'connected' ? (
        <LariAlert tone="success">
          {t('It works. Version {version}, {count} devices, answered in {time} ms, time zone {zone}.', {
            version: result.version ?? '?',
            count: result.entityCount ?? 0,
            time: Math.round(result.responseMilliseconds ?? 0),
            zone: result.timeZone ?? '?',
          })}
        </LariAlert>
      ) : (
        <LariAlert tone="error">
          {result.status === 'tokenRejected'
            ? t('Home Assistant refused the token. Make a new one and save it.')
            : t(result.detail ?? 'Home Assistant did not answer. Check the address and that the home is on.')}
        </LariAlert>
      ))}
      {result?.updateRecommended && (
        <LariAlert tone="warning">{t('Update Home Assistant to 2026.12.2 or newer for security.')}</LariAlert>
      )}
      {/* Destructive actions sit apart, at the end, so they are never one slip away from saving. */}
      {connection.configured && (
        <div className="casa__danger">
          <Button danger loading={busy === 'remove'} onClick={remove}>{t('Disconnect')}</Button>
        </div>
      )}
    </Flex>
  );
}
