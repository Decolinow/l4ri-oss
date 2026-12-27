import React, { useCallback, useEffect, useState } from 'react';
import { Alert, Button, Input, Popconfirm, Select, Typography } from 'antd';
import { useAuth } from '../../app/AuthContext';
import { LariAdminCard } from '../../design-system/components/LariAdminCard';
import { LariFormField, LariFormFooter, describeMissingFields } from '../../design-system/components/LariForm';
import { useApiRequest } from '../../hooks/useApiRequest';
import { useFormatters } from '../../hooks/useFormatters';
import { t } from '../../i18n';
import { ApiRequestError } from '../../services/http/apiError';
import { useAccessCatalog } from '../admin-access-profiles/useAccessCatalog';
import { PERMISSIONS, holdsPermission } from '../admin/adminPermissions';

/** A token of `GET api/me/tokens`: never its value. */
interface AccessToken {
  id: string;
  name: string;
  tokenPrefix: string;
  permissions: string[];
  expiresAt: string;
  lastUsedAt: string | null;
  revokedAt: string | null;
  active: boolean;
}

const PATH = '/api/me/tokens';
const NAME_MAX_LENGTH = 80;
const LIFETIMES = [30, 90, 365];

const statusOf = (error: unknown) => (error instanceof ApiRequestError ? error.status : 0);

/**
 * The personal access tokens of the signed-in person: create, list and revoke. Only permissions the person holds are offered (the
 * server refuses the others), and the value is kept on screen until dismissed and nowhere else. A server without the route shows nothing.
 */
export function AccessTokensCard() {
  const { profile } = useAuth();
  const request = useApiRequest();
  const { formatDate } = useFormatters();
  // The catalogue is an administrator's route; everyone else reads the labels the console derives from the ids.
  const { labelFor } = useAccessCatalog(holdsPermission(profile?.roles, profile?.permissions, PERMISSIONS.profilesManage));
  const [tokens, setTokens] = useState<AccessToken[] | null>(null);
  const [unavailable, setUnavailable] = useState(false);
  const [failure, setFailure] = useState<string | null>(null);
  const [name, setName] = useState('');
  const [permissions, setPermissions] = useState<string[]>([]);
  const [days, setDays] = useState(LIFETIMES[0]);
  const [saving, setSaving] = useState(false);
  const [created, setCreated] = useState<{ name: string; value: string } | null>(null);

  const held = [...(profile?.permissions ?? [])].sort((a, b) => labelFor(a).localeCompare(labelFor(b)));

  const load = useCallback(async () => {
    try {
      const body: unknown = await request(PATH);
      setTokens(Array.isArray(body) ? (body as AccessToken[]) : []);
    } catch (error) {
      if ([404, 405, 501].includes(statusOf(error))) setUnavailable(true);
      else setFailure(t('Could not load your access tokens. Try again.'));
    }
  }, [request]);

  useEffect(() => { void load(); }, [load]);

  const ready = name.trim().length > 0 && permissions.length > 0;

  const create = async (event: React.FormEvent) => {
    event.preventDefault();
    if (!ready || saving) return;
    setSaving(true);
    setFailure(null);
    setCreated(null);
    try {
      const body = await request(PATH, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ name: name.trim(), permissions, expiresInDays: days }),
      }) as { value: string };
      setCreated({ name: name.trim(), value: body.value });
      setName('');
      setPermissions([]);
      await load();
    } catch (error) {
      setFailure(error instanceof Error ? error.message : t('Could not create the token. Try again.'));
    } finally {
      setSaving(false);
    }
  };

  const revoke = async (id: string) => {
    setFailure(null);
    try {
      await request(`${PATH}/${encodeURIComponent(id)}`, { method: 'DELETE' });
    } catch (error) {
      // 404: already revoked, which is what was asked.
      if (statusOf(error) !== 404) {
        setFailure(t('Could not revoke the token. Try again.'));
        return;
      }
    }
    await load();
  };

  if (unavailable) return null;

  const state = (token: AccessToken) => (token.revokedAt ? t('Revoked') : token.active ? t('Active') : t('Expired'));

  return (
    <LariAdminCard title={t('Access tokens')} description={t('A token lets a script or another program act for you, only with the permissions you give it.')}>
      {created && (
        <Alert
          className="preferences-page__notice"
          type="warning"
          showIcon
          role="status"
          title={t('Copy the token "{name}" now. It is not shown again.', { name: created.name })}
          description={(
            <>
              <Input readOnly aria-label={t('Token value')} value={created.value} onFocus={(event) => event.target.select()} />
              <Typography.Text copyable={{ text: created.value }}>{t('Copy token')}</Typography.Text>{' '}
              <Button type="link" onClick={() => setCreated(null)}>{t('I have copied it')}</Button>
            </>
          )}
        />
      )}
      {tokens !== null && tokens.length === 0 && <p>{t('You have no access tokens.')}</p>}
      {tokens !== null && tokens.length > 0 && (
        <ul className="preferences-memories" aria-label={t('Your access tokens')}>
          {tokens.map((token) => (
            <li key={token.id}>
              <div>
                {token.name} <code>{token.tokenPrefix}…</code>
                <small>
                  {[
                    state(token),
                    token.active ? t('Expires {when}', { when: formatDate(token.expiresAt) }) : null,
                    token.lastUsedAt ? t('Last used {when}', { when: formatDate(token.lastUsedAt) }) : t('Never used'),
                  ].filter(Boolean).join(' · ')}
                </small>
                <small>{token.permissions.map(labelFor).join(', ')}</small>
              </div>
              {token.active && (
                <Popconfirm
                  title={t('Revoke the token "{name}"?', { name: token.name })}
                  description={t('Anything that signs in with it stops working at once. This cannot be undone.')}
                  okText={t('Revoke token')}
                  cancelText={t('Cancel')}
                  onConfirm={() => void revoke(token.id)}
                >
                  <Button danger aria-label={t('Revoke: {name}', { name: token.name })}>{t('Revoke')}</Button>
                </Popconfirm>
              )}
            </li>
          ))}
        </ul>
      )}
      {held.length === 0 ? <p>{t('Your account has no permissions to give to a token.')}</p> : (
        <form className="preferences-page__form" onSubmit={create} noValidate>
          <LariFormField label={t('Token name')} required hint={t('Say where it will be used.')}>
            <Input value={name} onChange={(event) => setName(event.target.value)} maxLength={NAME_MAX_LENGTH} autoComplete="off" />
          </LariFormField>
          <LariFormField label={t('Permissions')} required>
            <Select
              mode="multiple"
              aria-label={t('Permissions')}
              value={permissions}
              onChange={setPermissions}
              optionFilterProp="label"
              options={held.map((id) => ({ value: id, label: labelFor(id) }))}
            />
          </LariFormField>
          <LariFormField label={t('Valid for')}>
            <Select
              aria-label={t('Valid for')}
              value={days}
              onChange={setDays}
              options={LIFETIMES.map((value) => ({ value, label: t('{count} days', { count: value }) }))}
            />
          </LariFormField>
          <LariFormFooter blockedReason={describeMissingFields([name.trim().length === 0 && t('Token name'), permissions.length === 0 && t('Permissions')])}>
            <Button type="primary" htmlType="submit" loading={saving} disabled={!ready}>{t('Create token')}</Button>
          </LariFormFooter>
        </form>
      )}
      {failure && <Alert className="preferences-page__notice" type="error" showIcon title={failure} role="alert" />}
    </LariAdminCard>
  );
}
