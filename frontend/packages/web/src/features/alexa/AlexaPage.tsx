import React, { useState } from 'react';
import { Alert, Button, Popconfirm } from 'antd';
import { useNavigationTrail } from '../../app/frontend/useNavigationTrail';
import { useAuth } from '../../app/AuthContext';
import { LariAdminCard } from '../../design-system/components/LariAdminCard';
import { LariPageHeader } from '../../design-system/layouts/LariPageHeader';
import { t } from '../../i18n';
import { formatDisplayDate } from '../../utils/formatting';
import { holdsPermission, PERMISSIONS } from '../admin/adminPermissions';
import { AlexaAdminCards } from './AlexaAdminCards';
import { useAlexaResource } from './useAlexaResource';
import './alexa.css';

interface VoiceLink { id: string; linkedAt: string }
interface Device { id: string; userId: string; linkedAt: string; lastUsedAt: string | null }
interface VoiceCode { code: string; expiresAt: string }

const VOICES = '/api/me/alexa/voice-links';
const MY_DEVICES = '/api/me/linked-devices';
const ALL_DEVICES = '/api/admin/oauth/alexa/devices';

function RemoveButton({ path, label, question, onDone }: { path: string; label: string; question: string; onDone: () => Promise<void> }) {
  const { apiFetch } = useAuth();
  const [busy, setBusy] = useState(false);
  const [failed, setFailed] = useState(false);

  const remove = async () => {
    setBusy(true);
    setFailed(false);
    try {
      const response = await apiFetch(path, { method: 'DELETE' });
      // 404: already gone, which is what was asked.
      if (!response.ok && response.status !== 404) throw new Error(String(response.status));
      await onDone();
    } catch {
      setFailed(true);
    } finally {
      setBusy(false);
    }
  };

  return (
    <>
      <Popconfirm title={question} okText={label} cancelText={t('Cancel')} onConfirm={() => void remove()}>
        <Button danger loading={busy}>{label}</Button>
      </Popconfirm>
      {failed && <Alert type="error" showIcon role="alert" title={t('Could not remove it. Try again.')} />}
    </>
  );
}

function VoiceCard({ channelOff }: { channelOff: boolean }) {
  const { apiFetch } = useAuth();
  const { state, reload } = useAlexaResource<VoiceLink[]>(VOICES);
  const [code, setCode] = useState<VoiceCode | null>(null);
  const [busy, setBusy] = useState(false);
  const [failed, setFailed] = useState(false);

  const createCode = async () => {
    setBusy(true);
    setFailed(false);
    try {
      const response = await apiFetch(`${VOICES}/code`, { method: 'POST' });
      if (!response.ok) throw new Error(String(response.status));
      setCode((await response.json()) as VoiceCode);
    } catch {
      setFailed(true);
    } finally {
      setBusy(false);
    }
  };

  // The page already says Alexa is off; a card with nothing to do would only repeat it.
  if (channelOff && state.status === 'off') return null;

  return (
    <LariAdminCard title={t('My voice')} description={t('Link your voice so Alexa knows it is you. An unknown voice is treated as a visitor.')}>
      <div className="alexa-page__stack">
        {state.status === 'loading' && <p role="status">{t('Loading...')}</p>}
        {state.status === 'off' && <Alert type="info" showIcon title={t('Voice linking is not turned on in this installation.')} />}
        {state.status === 'failed' && (
          <>
            <Alert type="error" showIcon role="alert" title={t('Could not load your linked voices.')} />
            <Button onClick={() => void reload()}>{t('Try again')}</Button>
          </>
        )}
        {state.status === 'ready' && (
          <>
            {state.data.length === 0 && <p>{t('No voice is linked yet.')}</p>}
            <ul className="alexa-page__list">
              {state.data.map((voice) => (
                <li key={voice.id}>
                  <span>{t('Voice linked on {date}', { date: formatDisplayDate(voice.linkedAt) })}</span>
                  <RemoveButton path={`${VOICES}/${voice.id}`} label={t('Unlink voice')} question={t('Unlink this voice?')} onDone={reload} />
                </li>
              ))}
            </ul>
            {code && (
              <>
                <output className="alexa-page__code" aria-label={t('Voice code')}>{code.code}</output>
                <p>{t('Say: “Alexa, open Lari Casa”, then “say my code is {code}”. The code lasts 10 minutes.', { code: code.code })}</p>
              </>
            )}
            {failed && <Alert type="error" showIcon role="alert" title={t('Could not create the code. Try again.')} />}
            <Button type="primary" loading={busy} onClick={() => void createCode()}>{t('Get a voice code')}</Button>
            {code && <Button onClick={() => { setCode(null); void reload(); }}>{t('I have said the code')}</Button>}
          </>
        )}
      </div>
    </LariAdminCard>
  );
}

function DevicesCard({ everyone }: { everyone: boolean }) {
  const { profile } = useAuth();
  const base = everyone ? ALL_DEVICES : MY_DEVICES;
  const { state, reload } = useAlexaResource<Device[]>(base);

  if (state.status === 'off') return null;

  return (
    <LariAdminCard title={t('Linked devices')} description={t('Accounts Alexa is connected to. Revoking takes effect immediately.')}>
      <div className="alexa-page__stack">
        {state.status === 'loading' && <p role="status">{t('Loading...')}</p>}
        {state.status === 'failed' && (
          <>
            <Alert type="error" showIcon role="alert" title={t('Could not load the linked devices.')} />
            <Button onClick={() => void reload()}>{t('Try again')}</Button>
          </>
        )}
        {state.status === 'ready' && state.data.length === 0 && <p>{t('No device is linked.')}</p>}
        {state.status === 'ready' && (
          <ul className="alexa-page__list">
            {state.data.map((device) => (
              <li key={device.id}>
                <span>
                  {t('Alexa linked on {date}', { date: formatDisplayDate(device.linkedAt) })}
                  {device.lastUsedAt ? ` · ${t('last used on {date}', { date: formatDisplayDate(device.lastUsedAt) })}` : ''}
                  {everyone ? ` · ${device.userId === profile?.userId ? t('yours') : t('from another person')}` : ''}
                </span>
                <RemoveButton path={`${base}/${device.id}`} label={t('Revoke')} question={t('Revoke this device?')} onDone={reload} />
              </li>
            ))}
          </ul>
        )}
      </div>
    </LariAdminCard>
  );
}

/** Alexa: each person links their voice and devices; who manages channels also sets the skill up. */
export function AlexaPage() {
  const { profile } = useAuth();
  const manages = holdsPermission(profile?.roles, profile?.permissions, PERMISSIONS.channelsManage);
  // A new secret unlinks every device: the list is read again.
  const [generation, setGeneration] = useState(0);
  const trail = useNavigationTrail();

  const skill = useAlexaResource<{ channelOn: boolean }>('/api/admin/alexa/skill', manages).state;
  const channelOff = manages && skill.status === 'ready' && !skill.data.channelOn;

  return (
    // The shell already pads the content: a second page container would start this page further right than the others.
    <div className="alexa-page">
      <LariPageHeader title="Alexa" breadcrumb={trail.length > 0 ? trail : undefined} subtitle={t('Talk to Lari through your Echo.')} />
      <div className="alexa-page__cards">
        {channelOff && <Alert type="warning" showIcon title={t('Alexa is not turned on in this installation. Ask whoever installed Lari.')} />}
        <Alert
          type="info"
          showIcon
          title={t('Privacy')}
          description={t('Amazon turns your speech into text; Lari receives only the text and never the audio. Lari keeps the request and the answer in the chat history, for as long as chat is kept, and what was done at home in the audit for 180 days.')}
        />
        <VoiceCard channelOff={channelOff} />
        <DevicesCard key={generation} everyone={manages} />
        {manages && <AlexaAdminCards channelOff={channelOff} onUnlinked={() => setGeneration((value) => value + 1)} />}
      </div>
    </div>
  );
}
