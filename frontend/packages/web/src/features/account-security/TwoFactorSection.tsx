import React, { useState } from 'react';
import { Alert, Button, Input, QRCode } from 'antd';
import { useAuth } from '../../app/AuthContext';
import { LariAdminCard } from '../../design-system/components/LariAdminCard';
import { LariFormField, LariFormFooter } from '../../design-system/components/LariForm';
import { t } from '../../i18n';

interface Enrollment {
  secret: string;
  otpAuthUri: string;
}

/** The secret in groups of four, as authenticator apps ask for it to be typed. */
const grouped = (secret: string) => secret.replace(/(.{4})/g, '$1 ').trim();

const messageOf = async (response: Response, fallback: string): Promise<string> => {
  if (response.status === 429) return t('Too many attempts. Wait a moment and try again.');
  try {
    const body = (await response.json()) as { message?: string };
    return body.message ? t(body.message) : fallback;
  } catch {
    return fallback;
  }
};

/**
 * Two-step verification of the signed-in account: status, enrollment with an authenticator app (the QR code is drawn in the
 * browser), the recovery codes the server returns once, and turning it off with a current code. The same section is the
 * forced step of an administrator who still has none.
 */
export function TwoFactorSection({ onDone, onEnabled }: { onDone?: () => void; onEnabled?: () => void }) {
  const { profile, apiFetch, refreshProfile } = useAuth();
  const [enrollment, setEnrollment] = useState<Enrollment | null>(null);
  const [recoveryCodes, setRecoveryCodes] = useState<string[] | null>(null);
  const [disabling, setDisabling] = useState(false);
  const [replacing, setReplacing] = useState(false);
  const [code, setCode] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const enabled = profile?.mfaEnabled === true;
  const required = profile?.mfaRequired === true;
  const providers = profile?.authenticationProviders;
  const externalOnly = Boolean(providers?.length) && !providers?.includes('Password');

  const call = async (path: string, body: object | undefined, fallback: string) => {
    setBusy(true);
    setError(null);
    try {
      const response = await apiFetch(path, {
        method: 'POST',
        ...(body ? { headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) } : {}),
      });
      if (response.ok) return response;
      setError(await messageOf(response, fallback));
    } catch {
      setError(t('Could not reach the server. Try again.'));
    } finally {
      setBusy(false);
    }
    return null;
  };

  const start = async () => {
    const response = await call('/api/auth/mfa/enroll', undefined, t('Could not start the setup. Try again.'));
    if (response) setEnrollment((await response.json()) as Enrollment);
  };

  const confirm = async (event: React.FormEvent) => {
    event.preventDefault();
    const response = await call('/api/auth/mfa/enroll/confirm', { code }, t('The code is not correct.'));
    if (!response) return;
    const body = (await response.json()) as { recoveryCodes?: string[] };
    setEnrollment(null);
    setCode('');
    setRecoveryCodes(body.recoveryCodes ?? []);
    onEnabled?.();
  };

  const replace = async (event: React.FormEvent) => {
    event.preventDefault();
    const response = await call('/api/auth/mfa/replace', { code }, t('The code is not correct.'));
    if (!response) return;
    setEnrollment((await response.json()) as Enrollment);
    setReplacing(false);
    setCode('');
  };

  const closeForm = () => {
    setDisabling(false);
    setReplacing(false);
    setCode('');
    setError(null);
  };

  const disable = async (event: React.FormEvent) => {
    event.preventDefault();
    const response = await call('/api/auth/mfa/disable', { code }, t('The code is not correct.'));
    if (!response) return;
    setDisabling(false);
    setCode('');
    await refreshProfile().catch(() => undefined);
  };

  const finish = async () => {
    await refreshProfile().catch(() => undefined);
    setRecoveryCodes(null);
    onDone?.();
  };

  // Only a code from the app is all digits; a recovery code has letters.
  const codeField = (label: string, hint?: string, digitsOnly = false) => (
    <LariFormField label={label} hint={hint} required error={error ?? undefined}>
      <Input
        value={code}
        onChange={(event) => setCode(event.target.value.trim())}
        inputMode={digitsOnly ? 'numeric' : 'text'}
        autoComplete="one-time-code"
        maxLength={32}
      />
    </LariFormField>
  );

  return (
    <LariAdminCard
      title={t('Two-step verification')}
      description={t('Besides your password, sign-in asks for a code from an authenticator app on your phone.')}
    >
      {recoveryCodes ? (
        <div className="two-factor">
          <Alert type="success" showIcon role="status" title={t('Two-step verification is on.')} />
          {recoveryCodes.length > 0 && (
            <>
              <p>{t('Keep these recovery codes somewhere safe. Each one works once if you lose your phone, and they are not shown again.')}</p>
              <ul className="two-factor__codes">
                {recoveryCodes.map((recovery) => <li key={recovery}><code>{recovery}</code></li>)}
              </ul>
              <Button onClick={() => void navigator.clipboard?.writeText(recoveryCodes.join('\n'))}>{t('Copy codes')}</Button>
            </>
          )}
          <Button type="primary" onClick={() => void finish()}>{t('I saved the codes')}</Button>
        </div>
      ) : enrollment ? (
        <form className="two-factor" onSubmit={confirm} noValidate>
          <p>{t('Scan this code with your authenticator app (Google Authenticator, Microsoft Authenticator or another).')}</p>
          <div className="two-factor__qr" role="img" aria-label={t('QR code for the authenticator app')}>
            <QRCode value={enrollment.otpAuthUri} size={200} type="svg" color="black" bgColor="white" />
          </div>
          <p>{t('Cannot scan? Type this key in the app:')}</p>
          <code className="two-factor__secret">{grouped(enrollment.secret)}</code>
          <a href={enrollment.otpAuthUri}>{t('Open in the authenticator app of this device')}</a>
          {codeField(t('Code from the app'), t('The 6 digits the app shows now.'), true)}
          <LariFormFooter>
            <Button onClick={() => { setEnrollment(null); setCode(''); setError(null); }}>{t('Cancel')}</Button>
            <Button type="primary" htmlType="submit" loading={busy} disabled={code.length < 6}>{t('Confirm')}</Button>
          </LariFormFooter>
        </form>
      ) : enabled ? (
        <div className="two-factor">
          <Alert type="success" showIcon role="status" title={t('Two-step verification is on.')} />
          {required && <p>{t('Administrator accounts cannot turn it off.')}</p>}
          {replacing ? (
            <form className="two-factor" onSubmit={replace} noValidate>
              {codeField(t('Current code'), t('A code from the app, or a recovery code.'))}
              <LariFormFooter>
                <Button onClick={closeForm}>{t('Cancel')}</Button>
                <Button type="primary" htmlType="submit" loading={busy} disabled={!code}>{t('Confirm')}</Button>
              </LariFormFooter>
            </form>
          ) : disabling ? (
            <form className="two-factor" onSubmit={disable} noValidate>
              {codeField(t('Current code'), t('A code from the app, or a recovery code.'))}
              <LariFormFooter>
                <Button onClick={closeForm}>{t('Cancel')}</Button>
                <Button danger htmlType="submit" loading={busy} disabled={!code}>{t('Turn off')}</Button>
              </LariFormFooter>
            </form>
          ) : (
            <>
              <Button onClick={() => setReplacing(true)}>{t('Set up on another phone')}</Button>
              {!required && <Button onClick={() => setDisabling(true)}>{t('Turn off two-step verification')}</Button>}
            </>
          )}
        </div>
      ) : (
        <div className="two-factor">
          <Alert type="info" showIcon role="status" title={t('Two-step verification is off.')} />
          {externalOnly
            ? <p>{t('This account signs in with an external provider, which asks for the second step itself.')}</p>
            : <Button type="primary" loading={busy} onClick={() => void start()}>{t('Set up two-step verification')}</Button>}
          {error && <Alert type="error" showIcon role="alert" title={error} />}
        </div>
      )}
    </LariAdminCard>
  );
}
