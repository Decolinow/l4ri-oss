import React, { useEffect, useState } from 'react';
import { Button, Card, Flex, Input, Select, Typography } from 'antd';
import {
  LariFormField as FormField,
  LariFormGrid as FormGrid,
} from '../../design-system/components/LariForm';
import { LariAlert } from '../../design-system/components/LariAlert';
import { LariSaveBar } from '../../design-system/components/LariSaveBar';
import { LariCopyChip } from '../../design-system/components/LariCopyChip';
import { useLariConfirm } from '../../design-system/hooks';
import { useApiRequest } from '../../hooks/useApiRequest';
import { PERMISSIONS } from '../admin/adminPermissions';
import { useCanUse } from '../admin/useCanUse';
import { formatDisplayDate } from '../../utils/formatting';
import { t } from '../../i18n';
import type { UserAccessProfile } from '../../types';
import type {
  WhatsAppAudience, WhatsAppConnectionResult, WhatsAppMode, WhatsAppSecretView, WhatsAppSettings,
} from './types';

const GRAPH_VERSIONS = ['v27.0', 'v26.0', 'v25.0'];
const VERIFY_TOKEN_KEY = 'whatsapp.verify-token';

type SecretField = 'accessTokenSecretKey' | 'appSecretSecretKey' | 'verifyTokenSecretKey';

export function ConnectionResult({ result }: { result: WhatsAppConnectionResult }) {
  const details = [
    result.verifiedName && t('Display name: {name}', { name: result.verifiedName }),
    result.nameStatus && t('Name status: {status}', { status: result.nameStatus }),
    result.qualityRating && t('Quality: {rating}', { rating: result.qualityRating }),
  ].filter(Boolean);
  return (
    <LariAlert tone={result.ok ? 'success' : 'error'}>
      {[t(result.message), ...details].join(' · ')}
    </LariAlert>
  );
}

export function ConnectionTab({
  settings,
  users,
  onSaved,
  onNotice,
  onError,
}: {
  settings: WhatsAppSettings;
  users: UserAccessProfile[];
  onSaved: (settings: WhatsAppSettings) => void;
  onNotice: (message: string) => void;
  onError: (message: string | null) => void;
}) {
  const requestJson = useApiRequest();
  const { confirm } = useLariConfirm();
  // Choosing which secret the channel uses also needs the secrets permission (the server refuses otherwise).
  const canChooseSecrets = useCanUse()(PERMISSIONS.secretsManage);
  const [mode, setMode] = useState<WhatsAppMode>(settings.mode);
  const [phoneNumberId, setPhoneNumberId] = useState(settings.phoneNumberId ?? '');
  const [wabaId, setWabaId] = useState(settings.wabaId ?? '');
  // Empty is "the server decides": the API removes the saved choice on an empty string.
  const [audience, setAudience] = useState<WhatsAppAudience | ''>(settings.audience ?? '');
  const [version, setVersion] = useState(settings.graphApiVersion || GRAPH_VERSIONS[0]);
  // Empty is "no agent chosen".
  const [routerAgentId, setRouterAgentId] = useState(settings.routerAgentId ?? '');
  // Null until read, or when this person may not list agents: then nothing is claimed about them.
  const [agents, setAgents] = useState<{ id: string; name: string; isDefault: boolean }[] | null>(null);
  const [references, setReferences] = useState<Partial<Record<SecretField, string>>>({});
  const [secretKeys, setSecretKeys] = useState<string[]>([]);
  const [generated, setGenerated] = useState<string | null>(null);
  const [busy, setBusy] = useState<'save' | 'test' | 'generate' | null>(null);
  const [result, setResult] = useState<WhatsAppConnectionResult | null>(null);

  useEffect(() => {
    if (!canChooseSecrets) return;
    requestJson('/api/admin/secrets')
      .then((keys) => setSecretKeys(keys as string[]))
      .catch((error: unknown) => onError(error instanceof Error ? error.message : t('Failed to load the secrets.')));
  }, [canChooseSecrets, requestJson]);

  useEffect(() => {
    requestJson('/api/lari/agents')
      .then((list) => setAgents(Array.isArray(list) ? list as { id: string; name: string; isDefault: boolean }[] : null))
      .catch(() => setAgents(null));
  }, [requestJson]);

  const webhookUrl = `${window.location.origin}/webhooks/whatsapp`;
  const author = users.find((user) => user.userId === settings.updatedBy)?.displayName;

  const run = async (kind: 'save' | 'test' | 'generate', action: () => Promise<void>) => {
    setBusy(kind);
    onError(null);
    try {
      await action();
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to save.'));
    } finally {
      setBusy(null);
    }
  };

  const audienceChanged = audience !== (settings.audience ?? '');

  const persist = () => run('save', async () => {
    const saved = await requestJson('/api/admin/channels/whatsapp/settings', {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      // An absent secret field keeps the saved one.
      body: JSON.stringify({
        mode,
        phoneNumberId: phoneNumberId.trim() || null,
        wabaId: wabaId.trim() || null,
        graphApiVersion: version,
        routerAgentId: routerAgentId || null,
        ...references,
        // Absent keeps the saved audience.
        ...(audienceChanged ? { audience } : {}),
      }),
    }) as WhatsAppSettings;
    setReferences({});
    onSaved(saved);
    onNotice(t('WhatsApp settings saved. They apply to the next message.'));
  });

  const save = async () => {
    if (audienceChanged && audience === 'public' && !(await confirm(
      t('Anyone who writes to this number will talk to Lari, not only linked numbers. Open to the public?'),
      { confirmLabel: t('Open to the public') },
    ))) return;
    await persist();
  };

  const test = () => run('test', async () => {
    setResult(null);
    setResult(await requestJson('/api/admin/channels/whatsapp/test-connection', { method: 'POST' }) as WhatsAppConnectionResult);
  });

  const generate = () => run('generate', async () => {
    const value = Array.from(crypto.getRandomValues(new Uint8Array(24)), (byte) => byte.toString(16).padStart(2, '0')).join('');
    await requestJson('/api/admin/secrets', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ key: VERIFY_TOKEN_KEY, value }),
    });
    setSecretKeys((keys) => (keys.includes(VERIFY_TOKEN_KEY) ? keys : [...keys, VERIFY_TOKEN_KEY]));
    setReferences((current) => ({ ...current, verifyTokenSecretKey: VERIFY_TOKEN_KEY }));
    setGenerated(value);
  });

  const secretField = (field: SecretField, label: string, saved: WhatsAppSecretView) => (
    <FormField label={label} span={2} hint={saved.set ? t('Defined. The value is never shown.') : t('Not defined yet.')}>
      <Select
        aria-label={label}
        disabled={!canChooseSecrets}
        value={references[field] ?? saved.key ?? undefined}
        placeholder={t('Choose a secret')}
        options={secretKeys.map((key) => ({ value: key, label: key }))}
        onChange={(value: string) => setReferences((current) => ({ ...current, [field]: value }))}
        className="lari-u-width-100-percent"
      />
    </FormField>
  );

  const dirty = mode !== settings.mode || phoneNumberId !== (settings.phoneNumberId ?? '') || wabaId !== (settings.wabaId ?? '')
    || audienceChanged || routerAgentId !== (settings.routerAgentId ?? '') || version !== (settings.graphApiVersion || GRAPH_VERSIONS[0]) || Object.keys(references).length > 0;

  const discard = () => {
    setMode(settings.mode);
    setPhoneNumberId(settings.phoneNumberId ?? '');
    setWabaId(settings.wabaId ?? '');
    setAudience(settings.audience ?? '');
    setVersion(settings.graphApiVersion || GRAPH_VERSIONS[0]);
    setRouterAgentId(settings.routerAgentId ?? '');
    setReferences({});
    setGenerated(null);
  };

  return (
    <Flex vertical gap="middle">
      {agents && !settings.routerAgentId && settings.mode !== 'off' && (
        <LariAlert tone="warning">
          {agents.some((agent) => agent.isDefault)
            ? t('No agent is chosen. Linked numbers are answered by the default assistant; anyone else gets no answer from an agent.')
            : t('No agent is configured: messages get no answer. Choose the agent that answers.')}
        </LariAlert>
      )}
      <div className="admin-whatsapp__grid">
        <Card title={t('Connection')}>
          <FormGrid columns={2}>
            <FormField label={t('Mode')} span={2} hint={t('Meta mode needs every field filled and a successful test.')}>
              <Select
                aria-label={t('Mode')}
                value={mode}
                onChange={setMode}
                className="lari-u-width-100-percent"
                options={[
                  { value: 'off', label: t('Off') },
                  { value: 'simulator', label: t('Simulator') },
                  { value: 'meta', label: 'Meta' },
                ]}
              />
            </FormField>
            {agents && (
              <FormField label={t('Agent that answers')} span={2}>
                <Select
                  aria-label={t('Agent that answers')}
                  value={routerAgentId}
                  onChange={setRouterAgentId}
                  className="lari-u-width-100-percent"
                  options={[
                    { value: '', label: t('No agent chosen (default assistant)') },
                    ...agents.map((agent) => ({ value: agent.id, label: agent.name })),
                  ]}
                />
              </FormField>
            )}
            <FormField label={t('Who this number answers')} span={2}>
              <Select
                aria-label={t('Who this number answers')}
                value={audience}
                onChange={setAudience}
                className="lari-u-width-100-percent"
                options={[
                  { value: '', label: t('Server default') },
                  { value: 'team', label: t('Only linked numbers (team)') },
                  { value: 'public', label: t('Anyone who writes (public)') },
                ]}
              />
            </FormField>
            <FormField label={t('Phone number id')} span={2} hint={t('The number Meta shows next to the phone, not the phone itself.')}>
              <Input aria-label={t('Phone number id')} inputMode="numeric" value={phoneNumberId} onChange={(event) => setPhoneNumberId(event.target.value)} />
            </FormField>
            <FormField label={t('WhatsApp account id (WABA)')} span={2}>
              <Input aria-label={t('WhatsApp account id (WABA)')} inputMode="numeric" value={wabaId} onChange={(event) => setWabaId(event.target.value)} />
            </FormField>
            <FormField label={t('Graph API version')} span={2}>
              <Select
                aria-label={t('Graph API version')}
                value={version}
                onChange={setVersion}
                className="lari-u-width-100-percent"
                options={[...new Set([version, ...GRAPH_VERSIONS])].map((value) => ({ value, label: value }))}
              />
            </FormField>
          </FormGrid>
        </Card>
        <Card title={t('Secrets and webhook')}>
          <FormGrid columns={2}>
            {secretField('accessTokenSecretKey', t('Access token'), settings.accessToken)}
            {secretField('appSecretSecretKey', t('App secret'), settings.appSecret)}
            {secretField('verifyTokenSecretKey', t('Verify token'), settings.verifyToken)}
          </FormGrid>
          <Flex vertical gap="small" align="flex-start">
            {canChooseSecrets ? (
              <Button loading={busy === 'generate'} onClick={generate}>{t('Generate verify token')}</Button>
            ) : (
              <Typography.Text type="secondary">{t('Changing secrets needs the permission to manage secrets.')}</Typography.Text>
            )}
            {generated && (
              <LariAlert tone="warning">
                {t('Copy it into Meta now and save: it is shown only this once.')} <LariCopyChip value={generated} label={t('Verify token')} />
              </LariAlert>
            )}
            <Typography.Text type="secondary">{t('Webhook address to paste into Meta (use the public address of the API):')}</Typography.Text>
            <span className="admin-whatsapp__text"><LariCopyChip value={webhookUrl} label={t('Webhook address')} /></span>
          </Flex>
        </Card>
      </div>
      {settings.updatedAt && (
        <Typography.Text type="secondary">
          {author
            ? t('Changed on {date} by {name}.', { date: formatDisplayDate(settings.updatedAt), name: author })
            : t('Changed on {date}.', { date: formatDisplayDate(settings.updatedAt) })}
        </Typography.Text>
      )}
      <Flex gap="small" wrap>
        <Button loading={busy === 'test'} disabled={dirty || settings.mode === 'off'} onClick={test}>{t('Test saved connection')}</Button>
      </Flex>
      {(dirty || settings.mode === 'off') && (
        <Typography.Text type="secondary">{t('The test reads what is saved, with WhatsApp on. No message is sent.')}</Typography.Text>
      )}
      {result && <ConnectionResult result={result} />}
      <LariSaveBar dirty={dirty} saving={busy === 'save'} onSave={() => void save()} onDiscard={discard} />
    </Flex>
  );
}
