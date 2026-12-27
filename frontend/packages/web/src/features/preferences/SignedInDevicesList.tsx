import React, { useCallback, useEffect, useState } from 'react';
import { Alert, Button, Popconfirm } from 'antd';
import { useAuth } from '../../app/AuthContext';
import { useFormatters } from '../../hooks/useFormatters';
import { t } from '../../i18n';

/** An item of `GET api/auth/sessions`. */
interface SignedInSession {
  id: string;
  userAgent?: string | null;
  createdAt: string;
  lastSeenAt?: string | null;
  current: boolean;
}

const PATH = '/api/auth/sessions';

// Order matters: Edge and Opera also name Chrome, Chrome also names Safari, Android names Linux, iPhone names Mac OS.
const BROWSERS: [RegExp, string][] = [[/Edg/, 'Edge'], [/OPR\//, 'Opera'], [/Firefox|FxiOS/, 'Firefox'], [/Chrome|CriOS/, 'Chrome'], [/Safari/, 'Safari']];
const SYSTEMS: [RegExp, string][] = [[/iPhone/, 'iPhone'], [/iPad/, 'iPad'], [/Android/, 'Android'], [/Windows/, 'Windows'], [/Mac OS/, 'macOS'], [/Linux/, 'Linux']];

/** "Chrome · Windows" from what a browser says about itself; a client that is neither is an app or a script. */
export function deviceName(userAgent: string | null | undefined): string {
  if (!userAgent) return t('Unknown device');
  const match = (names: [RegExp, string][]) => names.find(([pattern]) => pattern.test(userAgent))?.[1];
  return [match(BROWSERS), match(SYSTEMS)].filter(Boolean).join(' · ') || t('App or script');
}

/** The browsers and devices signed in to the account, each with its own sign-out. A server without the route shows nothing. */
export function SignedInDevicesList() {
  const { apiFetch } = useAuth();
  const { formatDate } = useFormatters();
  const [sessions, setSessions] = useState<SignedInSession[] | null>(null);
  const [failure, setFailure] = useState<string | null>(null);
  const when = (value: string) => formatDate(value, 'datetime', undefined, { dateStyle: 'short', timeStyle: 'short' });

  const load = useCallback(async () => {
    try {
      const response = await apiFetch(PATH);
      if ([404, 405, 501].includes(response.status)) return;
      if (!response.ok) throw new Error(String(response.status));
      const body: unknown = await response.json();
      setSessions(Array.isArray(body) ? (body as SignedInSession[]) : []);
    } catch {
      setFailure(t('Could not load your devices. Try again.'));
    }
  }, [apiFetch]);

  useEffect(() => { void load(); }, [load]);

  const end = async (id: string) => {
    setFailure(null);
    try {
      const response = await apiFetch(`${PATH}/${encodeURIComponent(id)}`, { method: 'DELETE' });
      // 404: already signed out, which is what was asked.
      if (!response.ok && response.status !== 404) throw new Error(String(response.status));
      setSessions((current) => current?.filter((session) => session.id !== id) ?? null);
    } catch {
      setFailure(t('Could not sign that device out. Try again.'));
    }
  };

  return (
    <>
      {sessions !== null && sessions.length > 0 && (
        <ul className="preferences-memories">
          {sessions.map((session) => {
            const name = deviceName(session.userAgent);
            return (
              <li key={session.id}>
                <div>
                  {name}
                  <small>
                    {[
                      session.current ? t('This device') : null,
                      session.lastSeenAt ? t('Last used {when}', { when: when(session.lastSeenAt) }) : t('Signed in {when}', { when: when(session.createdAt) }),
                    ].filter(Boolean).join(' · ')}
                  </small>
                </div>
                {!session.current && (
                  <Popconfirm title={t('Sign this device out?')} okText={t('Sign out')} cancelText={t('Cancel')} onConfirm={() => void end(session.id)}>
                    <Button danger aria-label={t('Sign out: {device}', { device: name })}>{t('Sign out')}</Button>
                  </Popconfirm>
                )}
              </li>
            );
          })}
        </ul>
      )}
      {failure && <Alert className="preferences-page__notice" type="error" showIcon message={failure} role="alert" />}
    </>
  );
}
