import React, { useCallback, useEffect, useState } from 'react';
import { Alert, Button, Popconfirm, QRCode } from 'antd';
import { useAuth } from '../../app/AuthContext';
import { LariAdminCard } from '../../design-system/components/LariAdminCard';
import { t } from '../../i18n';

/** `GET api/me/channels/links`: the signed-in user's own links, the number already masked. */
interface MyChannelLink {
  id: string;
  channel: string;
  state: 'Active' | 'AwaitingConfirmation' | 'Paused' | 'Revoked';
  maskedNumber: string;
}

/** `POST api/me/channels/links/{id}/code`. */
interface LinkCode {
  code: string;
  message: string;
  expiresAt: string;
  consentText: string;
  openChatUrl: string | null;
}

const BASE = '/api/me/channels/links';
/** How often a pending code is checked for its confirmation. */
export const LINK_POLL_MS = 3000;

const secondsUntil = (instant: string) => Math.max(0, Math.ceil((Date.parse(instant) - Date.now()) / 1000));
const clock = (seconds: number) => `${Math.floor(seconds / 60)}:${String(seconds % 60).padStart(2, '0')}`;

/** Scrolls to the authenticator section of the same page. */
const goToTwoFactor = () => {
  const target = document.getElementById('two-factor');
  target?.scrollIntoView({ behavior: 'smooth', block: 'start' });
  target?.focus({ preventScroll: true });
};

function PendingLink({ link, onChanged }: { link: MyChannelLink; onChanged: () => Promise<void> }) {
  const { apiFetch } = useAuth();
  const [code, setCode] = useState<LinkCode | null>(null);
  const [left, setLeft] = useState(0);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const live = code !== null && left > 0;

  useEffect(() => {
    if (!code) return undefined;
    const timer = window.setInterval(() => setLeft(secondsUntil(code.expiresAt)), 1000);
    return () => window.clearInterval(timer);
  }, [code]);

  useEffect(() => {
    if (!live) return undefined;
    const timer = window.setInterval(() => void onChanged(), LINK_POLL_MS);
    return () => window.clearInterval(timer);
  }, [live, onChanged]);

  const createCode = async () => {
    setBusy(true);
    setError(null);
    try {
      const response = await apiFetch(`${BASE}/${link.id}/code`, { method: 'POST' });
      if (response.ok) {
        const created = (await response.json()) as LinkCode;
        setLeft(secondsUntil(created.expiresAt));
        setCode(created);
      } else if (response.status === 503) {
        setError(t('Linking a number is not turned on in this installation. Ask an administrator.'));
      } else if (response.status === 404) {
        setCode(null);
        await onChanged();
      } else {
        setError(t('Could not create the code. Try again.'));
      }
    } catch {
      setError(t('Could not reach the server. Try again.'));
    } finally {
      setBusy(false);
    }
  };

  return (
    <>
      <p>{t('Confirm that {number} is yours: send the code from that phone.', { number: link.maskedNumber })}</p>
      {live && (
        <>
          <output className="whatsapp-link__code" aria-label={t('Confirmation code')}>{code.code}</output>
          <p role="timer">{t('Valid for {time}', { time: clock(left) })}</p>
          {/* The digits alone are not accepted: the exact text to send is always shown. */}
          <p>{t('Send this message to the Lari number on WhatsApp: {message}', { message: code.message })}</p>
          {code.openChatUrl && (
            <>
              <Button type="primary" href={code.openChatUrl} target="_blank" rel="noreferrer">{t('Open in WhatsApp')}</Button>
              <div className="whatsapp-link__qr">
                <p>{t('Or point the phone camera at this code:')}</p>
                <div role="img" aria-label={t('QR code that opens WhatsApp')}>
                  <QRCode value={code.openChatUrl} size={180} type="svg" color="black" bgColor="white" />
                </div>
              </div>
            </>
          )}
          <p className="whatsapp-link__consent">{t('By sending the code you accept: {consent}', { consent: code.consentText })}</p>
        </>
      )}
      {code && !live && <Alert type="warning" showIcon role="status" title={t('The code expired. Get another one.')} />}
      {error && <Alert type="error" showIcon role="alert" title={error} />}
      <Button type={live ? 'default' : 'primary'} loading={busy} onClick={() => void createCode()}>
        {code ? t('Get another code') : t('Confirm my number')}
      </Button>
    </>
  );
}

/**
 * Preferences > WhatsApp: the signed-in user confirms a number an administrator authorized, or leaves it. A server without
 * the route shows nothing.
 */
export function WhatsAppLinkCard() {
  const { profile, apiFetch } = useAuth();
  const [links, setLinks] = useState<MyChannelLink[] | null>(null);
  const [unavailable, setUnavailable] = useState(false);
  const [failed, setFailed] = useState(false);
  const [leaving, setLeaving] = useState<string | null>(null);
  const [leaveError, setLeaveError] = useState(false);

  const load = useCallback(async () => {
    try {
      const response = await apiFetch(BASE);
      if ([404, 405, 501].includes(response.status)) {
        setUnavailable(true);
        return;
      }
      if (!response.ok) throw new Error(String(response.status));
      const body: unknown = await response.json();
      setLinks(Array.isArray(body) ? (body as MyChannelLink[]).filter((link) => link.channel === 'whatsapp') : []);
      setFailed(false);
    } catch {
      setFailed(true);
    }
  }, [apiFetch]);

  useEffect(() => { void load(); }, [load]);

  const leave = async (id: string) => {
    setLeaving(id);
    setLeaveError(false);
    try {
      const response = await apiFetch(`${BASE}/${id}`, { method: 'DELETE' });
      // 404: already gone, which is what was asked.
      if (!response.ok && response.status !== 404) throw new Error(String(response.status));
      await load();
    } catch {
      setLeaveError(true);
    } finally {
      setLeaving(null);
    }
  };

  if (unavailable) return null;

  const providers = profile?.authenticationProviders;
  const externalOnly = Boolean(providers?.length) && !providers?.includes('Password');

  return (
    <LariAdminCard title="WhatsApp" description={t('Talk to Lari from your phone.')}>
      <div className="whatsapp-link">
        {links === null && !failed && <p role="status">{t('Loading...')}</p>}
        {/* A failed poll keeps what is on screen; the message is only for a first load. */}
        {failed && links === null && (
          <>
            <Alert type="error" showIcon role="alert" title={t('Could not load your WhatsApp number.')} />
            <Button onClick={() => { setFailed(false); void load(); }}>{t('Try again')}</Button>
          </>
        )}
        {links?.length === 0 && <p>{t('Your number is not authorized. Ask an administrator.')}</p>}
        {links?.map((link) => (
          <div className="whatsapp-link" key={link.id}>
            {link.state === 'AwaitingConfirmation' ? <PendingLink link={link} onChanged={load} /> : (
              <Alert
                type={link.state === 'Active' ? 'success' : 'warning'}
                showIcon
                role="status"
                title={link.state === 'Active'
                  ? t('{number} is connected.', { number: link.maskedNumber })
                  : t('{number} is paused by an administrator.', { number: link.maskedNumber })}
              />
            )}
            <Popconfirm
              title={t('Leave WhatsApp?')}
              description={t('To come back, an administrator has to authorize the number again.')}
              okText={t('Leave')}
              cancelText={t('Cancel')}
              onConfirm={() => void leave(link.id)}
            >
              <Button danger loading={leaving === link.id}>{t('Leave WhatsApp')}</Button>
            </Popconfirm>
          </div>
        ))}
        {leaveError && <Alert type="error" showIcon role="alert" title={t('Could not leave. Try again.')} />}
        {links !== null && links.length > 0 && profile?.mfaEnabled !== true && !externalOnly && (
          <p>
            {t('To approve medium-risk actions on WhatsApp, set up the authenticator.')}{' '}
            <Button type="link" onClick={goToTwoFactor}>{t('Set up the authenticator')}</Button>
          </p>
        )}
      </div>
    </LariAdminCard>
  );
}
