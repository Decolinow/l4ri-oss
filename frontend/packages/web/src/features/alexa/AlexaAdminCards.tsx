import React, { useEffect, useState } from 'react';
import { Alert, Button, Input, Popconfirm, Typography } from 'antd';
import { useAuth } from '../../app/AuthContext';
import { LariSaveBar } from '../../design-system/components/LariSaveBar';
import { LariAdminCard } from '../../design-system/components/LariAdminCard';
import { LariTechnicalDetails } from '../../design-system/components/LariTechnicalDetails';
import { t } from '../../i18n';
import { useAlexaResource } from './useAlexaResource';
import { LariUsdInput } from '../../design-system/components/LariUsdInput';
import { LariNumberInput } from '../../design-system/components/LariNumberInput';

interface Skill { skillId: string; channelOn: boolean }
interface Client { clientId: string | null; redirectUris: string[] }
interface SpendLimit { monthlyUsd: number | null; hasAgents: boolean }
interface Secret { clientId: string; clientSecret: string }

const SKILL = '/api/admin/alexa/skill';
const CLIENT = '/api/admin/oauth/alexa';
const SPEND = '/api/admin/alexa/spend-limit';

/** What a card has pending, for the one bar of the page. */
interface Section { card: React.ReactNode; dirty: boolean; busy: boolean; save: () => Promise<unknown>; discard: () => void }

type Outcome = { tone: 'success' | 'error'; text: string } | null;

function useSave() {
  const { apiFetch } = useAuth();
  const [busy, setBusy] = useState(false);
  const [outcome, setOutcome] = useState<Outcome>(null);

  const save = async (path: string, init: RequestInit, done: (body: unknown) => unknown, saved?: string) => {
    setBusy(true);
    setOutcome(null);
    try {
      const response = await apiFetch(path, { ...init, headers: { 'Content-Type': 'application/json' } });
      const body = (await response.json().catch(() => null)) as { message?: string } | null;
      if (!response.ok) {
        setOutcome({ tone: 'error', text: body?.message ? t(body.message) : t('Could not save. Try again.') });
        return false;
      }
      await done(body);
      if (saved) setOutcome({ tone: 'success', text: saved });
      return true;
    } catch {
      setOutcome({ tone: 'error', text: t('Could not reach the server. Try again.') });
      return false;
    } finally {
      setBusy(false);
    }
  };

  const notice = outcome && (
    <Alert type={outcome.tone} showIcon role={outcome.tone === 'error' ? 'alert' : 'status'} title={outcome.text} />
  );
  return { busy, save, notice };
}

function useSkillSection(): Section {
  const { state } = useAlexaResource<Skill>(SKILL);
  const { busy, save, notice } = useSave();
  const [skillId, setSkillId] = useState('');
  const [stored, setStored] = useState('');

  useEffect(() => {
    if (state.status !== 'ready') return;
    setSkillId(state.data.skillId);
    setStored(state.data.skillId);
  }, [state]);

  const off = state.status === 'ready' && !state.data.channelOn;
  const section = {
    dirty: skillId !== stored,
    busy,
    save: () => save(SKILL, { method: 'PUT', body: JSON.stringify({ skillId }) }, () => setStored(skillId), t('Skill ID saved.')),
    discard: () => setSkillId(stored),
  };

  if (state.status === 'off' || state.status === 'loading') return { ...section, card: null };

  const card = (
    <LariAdminCard title={t('Skill')} description={t('Copy the skill ID from the Alexa developer console.')}>
      <div className="alexa-page__stack">
        {state.status === 'failed' && <Alert type="error" showIcon role="alert" title={t('Could not load the skill ID.')} />}
        <Typography.Text>{stored ? t('The skill is identified.') : t('The skill is not identified yet.')}</Typography.Text>
        {state.status === 'ready' && (
          <LariTechnicalDetails defaultOpen={!state.data.skillId}>
            <label htmlFor="alexa-skill-id">{t('Skill ID')}</label>
            <Input id="alexa-skill-id" value={skillId} disabled={off} placeholder="amzn1.ask.skill.…" onChange={(event) => setSkillId(event.target.value)} />
          </LariTechnicalDetails>
        )}
        {off && <Typography.Text type="secondary">{t('Alexa is off, so the skill ID cannot be changed.')}</Typography.Text>}
        {notice}
      </div>
    </LariAdminCard>
  );
  return { ...section, card };
}

function useClientSection({ onUnlinked, channelOff }: { onUnlinked: () => void; channelOff: boolean }): Section {
  const { state, reload } = useAlexaResource<Client>(CLIENT);
  const { busy, save, notice } = useSave();
  const [secret, setSecret] = useState<Secret | null>(null);
  const [uris, setUris] = useState('');
  const [stored, setStored] = useState('');

  useEffect(() => {
    if (state.status !== 'ready') return;
    const read = state.data.redirectUris.join('\n');
    // Reading the client again (after a new secret) keeps what is being typed.
    setUris((current) => (current === stored ? read : current));
    setStored(read);
  }, [state]);

  const section = {
    dirty: uris !== stored,
    busy,
    save: () => save(
      `${CLIENT}/redirect-uris`,
      { method: 'PUT', body: JSON.stringify({ redirectUris: uris.split('\n').map((uri) => uri.trim()).filter(Boolean) }) },
      async () => {
        setStored(uris);
        await reload();
      },
      t('Return addresses saved.'),
    ),
    discard: () => setUris(stored),
  };

  if (state.status === 'loading' || (channelOff && state.status === 'off')) return { ...section, card: null };
  if (state.status !== 'ready') {
    const card = (
      <LariAdminCard title={t('Account linking')}>
        <Alert
          type={state.status === 'off' ? 'info' : 'error'}
          showIcon
          title={state.status === 'off' ? t('Account linking is not turned on in this installation.') : t('Could not load account linking.')}
        />
      </LariAdminCard>
    );
    return { ...section, card };
  }

  const { clientId } = state.data;
  const generate = () => void save(`${CLIENT}/secret`, { method: 'POST' }, async (body) => {
    setSecret(body as Secret);
    await reload();
    onUnlinked();
  });
  const address = (label: string, path: string) => (
    <p>{label}: <Typography.Text code copyable>{`${window.location.origin}${path}`}</Typography.Text></p>
  );

  const card = (
    <LariAdminCard title={t('Account linking')} description={t('Fill the account linking page of the Alexa developer console with these values.')}>
      <div className="alexa-page__stack">
        {clientId && <p>{t('Client ID')}: <Typography.Text code copyable>{clientId}</Typography.Text></p>}
        {address(t('Authorization address'), '/oauth/alexa/authorize')}
        {address(t('Token address'), '/oauth/alexa/token')}
        {address(t('Skill address'), '/api/channels/alexa')}
        {secret && (
          <Alert
            type="warning"
            showIcon
            role="status"
            title={t('Copy the secret now. It will not be shown again.')}
            description={<Typography.Text code copyable>{secret.clientSecret}</Typography.Text>}
          />
        )}
        {!clientId && <Button type="primary" loading={busy} onClick={generate}>{t('Generate client ID and secret')}</Button>}
        {clientId && (
          <>
            <label htmlFor="alexa-redirects">{t('Return addresses shown by the Alexa console, one per line')}</label>
            <Input.TextArea id="alexa-redirects" autoSize={{ minRows: 3 }} value={uris} onChange={(event) => setUris(event.target.value)} />
          </>
        )}
        {notice}
        {clientId && (
          <section className="alexa-page__danger" aria-label={t('New secret')}>
            <Typography.Text strong>{t('New secret')}</Typography.Text>
            <Popconfirm
              title={t('Generate a new secret?')}
              description={t('Every linked device is unlinked and the console needs the new values.')}
              okText={t('Generate')}
              cancelText={t('Cancel')}
              onConfirm={generate}
            >
              <Button danger loading={busy}>{t('Generate a new secret')}</Button>
            </Popconfirm>
          </section>
        )}
      </div>
    </LariAdminCard>
  );
  return { ...section, card };
}

function useSpendSection(channelOff: boolean): Section {
  const { state } = useAlexaResource<SpendLimit>(SPEND);
  const { busy, save, notice } = useSave();
  const [limit, setLimit] = useState<number | null>(null);
  const [stored, setStored] = useState<number | null>(null);

  useEffect(() => {
    if (state.status !== 'ready') return;
    setLimit(state.data.monthlyUsd);
    setStored(state.data.monthlyUsd);
  }, [state]);

  const section = {
    dirty: limit !== stored,
    busy,
    save: () => save(SPEND, { method: 'PUT', body: JSON.stringify({ monthlyUsd: limit }) }, () => setStored(limit), t('Spending limit saved.')),
    discard: () => setLimit(stored),
  };

  if (state.status === 'off' || state.status === 'loading') return { ...section, card: null };
  if (channelOff && state.status === 'ready' && !state.data.hasAgents) return { ...section, card: null };

  const card = (
    <LariAdminCard
      title={t('Spending limit')}
      description={t('The most each Alexa agent may spend per month. Without a limit, or when it is reached, Alexa does not call the AI model.')}
    >
      <div className="alexa-page__stack">
        {state.status === 'failed' && <Alert type="error" showIcon role="alert" title={t('Could not load the spending limit.')} />}
        {state.status === 'ready' && !state.data.hasAgents && (
          <Alert type="warning" showIcon title={t('No Alexa agent is set in this installation. Ask whoever installed Lari.')} />
        )}
        {state.status === 'ready' && state.data.hasAgents && (
          <>
            {state.data.monthlyUsd === null && <Alert type="warning" showIcon title={t('No limit is set: Alexa answers nothing yet.')} />}
            <label htmlFor="alexa-spend-limit">{t('Monthly limit')}</label>
            <LariUsdInput id="alexa-spend-limit" min={0} max={1000000} step={1} value={limit} onChange={setLimit} />
          </>
        )}
        {notice}
      </div>
    </LariAdminCard>
  );
  return { ...section, card };
}

/** What an administrator sets up once: the skill id and account linking. */
export function AlexaAdminCards({ onUnlinked, channelOff = false }: { onUnlinked: () => void; channelOff?: boolean }) {
  const skill = useSkillSection();
  const spend = useSpendSection(channelOff);
  const client = useClientSection({ channelOff, onUnlinked });
  const pending = [skill, spend, client].filter((section) => section.dirty);

  return (
    <>
      {skill.card}
      {spend.card}
      {client.card}
      <LariSaveBar
        dirty={pending.length > 0}
        saving={pending.some((section) => section.busy)}
        onSave={() => pending.forEach((section) => void section.save())}
        onDiscard={() => pending.forEach((section) => section.discard())}
      />
    </>
  );
}
