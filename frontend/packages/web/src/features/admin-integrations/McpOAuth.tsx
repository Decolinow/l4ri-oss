import React from 'react';
import { Button, Tooltip } from 'antd';
import { LockOutlined } from '@ant-design/icons';
import { LariModal as Modal } from '../../design-system/components';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import type { LariRowAction } from '../../design-system/components/LariRowActions';
import type { McpOAuthPreview, McpOAuthStatus, McpServer } from '../../types';
import { formatDate } from '../../utils/formatting';
import { msg, t } from '../../i18n';

const STATE_TONES = {
  NotConnected: 'neutral',
  Connected: 'success',
  NeedsAuthorization: 'warning',
  Failed: 'error',
} as const;

/** A shared connection belongs to the tenant, not to the person who signed in. */
const SHARED_CONNECTION_NOTE = msg('Everyone in this organization uses the account you sign in with: their agents act with its access.');
const PERSONAL_CONNECTION_NOTE = msg('Only your own runs use the account you sign in with. Other people connect their own.');

/** The authorization address when this window may go there: https, or http on a loopback host. Otherwise null. */
export function safeAuthorizationUrl(value: unknown): string | null {
  if (typeof value !== 'string') return null;
  let url: URL;
  try {
    url = new URL(value);
  } catch {
    return null;
  }
  const loopback = ['localhost', '127.0.0.1', '[::1]'].includes(url.hostname);
  if (url.protocol === 'https:' || (url.protocol === 'http:' && loopback)) return url.href;
  return null;
}

/** The scopes a status names, as text. */
function scopeText(scopes: readonly string[] | undefined): string {
  return scopes && scopes.length > 0 ? scopes.join(' ') : t('as the server asks');
}

/** The visible text of the chip. It never relies on colour: every state has its own wording. */
export function oauthChipText(status: McpOAuthStatus): string {
  switch (status.status) {
    case 'Connected': {
      const until = formatDate(status.accessTokenExpiresAt);
      return until ? t('Connected until {date}', { date: until }) : t('Connected');
    }
    case 'NeedsAuthorization':
      return t('Needs authorization');
    case 'Failed':
      return t('Authorization failed');
    default:
      return t('Not connected');
  }
}

/** Why the connection is in its state: the reason and the scopes the server asked for, when there are any. */
function oauthChipDetail(status: McpOAuthStatus): string {
  const parts: string[] = [];
  if (status.status === 'Connected') parts.push(t('Scopes: {scopes}', { scopes: scopeText(status.scopes) }));
  if (status.lastError) parts.push(status.lastError);
  if (status.requiredScopes.length > 0) parts.push(t('Required scopes: {scopes}', { scopes: status.requiredScopes.join(' ') }));
  return parts.join('. ');
}

export function OAuthStatusChip({ status }: { status: McpOAuthStatus | null | undefined }) {
  const current: McpOAuthStatus = status ?? {
    serverId: '', serverName: '', status: 'NotConnected', scopes: [], hasRefreshToken: false, requiredScopes: [],
  };
  const detail = oauthChipDetail(current);
  const chip = (
    <LariStatusTag
      status={current.status}
      tone={STATE_TONES[current.status] ?? 'neutral'}
      labels={{ [current.status]: oauthChipText(current) }}
      icon={<LockOutlined aria-hidden />}
      className="mcp-oauth-chip"
    />
  );
  return detail ? <Tooltip title={detail}>{chip}</Tooltip> : chip;
}

/** The line under a server: issuer, scopes, expiry, last refresh and the last error. */
export function OAuthConnectionInfo({ status }: { status: McpOAuthStatus | null | undefined }) {
  if (!status || status.status === 'NotConnected') return null;
  const items: Array<[string, string]> = [];
  if (status.issuerHost) items.push([t('Issuer'), status.issuerHost]);
  items.push([t('Scopes'), scopeText(status.scopes)]);
  if (status.accessTokenExpiresAt) items.push([t('Access token until'), formatDate(status.accessTokenExpiresAt)]);
  if (status.lastRefreshAt) items.push([t('Last refresh'), formatDate(status.lastRefreshAt)]);
  if (status.connectedBy && status.connectedAt) items.push([t('Connected'), t('{date} by {name}', { date: formatDate(status.connectedAt), name: status.connectedBy })]);
  return (
    <div className="mcp-oauth-info">
      <dl className="mcp-oauth-info__list">
        {items.map(([label, value]) => (
          <div key={label} className="mcp-oauth-info__item">
            <dt>{label}</dt>
            <dd>{value}</dd>
          </div>
        ))}
      </dl>
      {status.requiredScopes.length > 0 && (
        <p className="mcp-oauth-info__note">{t('Authorize again to grant: {scopes}', { scopes: status.requiredScopes.join(' ') })}</p>
      )}
      {status.lastError && <p className="mcp-oauth-info__note mcp-oauth-info__note--error">{status.lastError}</p>}
    </div>
  );
}

/** Connect or Reconnect, and Disconnect, as row actions of the shared table. */
export function oauthRowActions(
  server: McpServer,
  actions: { connect: (server: McpServer) => void; disconnect: (server: McpServer) => void },
  disabled: boolean,
): LariRowAction[] {
  if (!server.oauth) return [];
  const connected = server.oauthStatus?.status === 'Connected';
  const hasConnection = (server.oauthStatus?.status ?? 'NotConnected') !== 'NotConnected';
  const result: LariRowAction[] = [{
    key: 'oauth-connect',
    label: hasConnection ? t('Reconnect') : t('Connect'),
    onClick: () => actions.connect(server),
    disabled,
    primary: !connected,
  }];
  if (hasConnection) {
    result.push({
      key: 'oauth-disconnect',
      label: t('Disconnect'),
      onClick: () => actions.disconnect(server),
      disabled,
      confirm: {
        title: t('Disconnect {name}?', { name: server.name }),
        description: t('The stored token is deleted and the authorization server is asked to revoke it.'),
        okText: t('Disconnect'),
      },
    });
  }
  return result;
}

/**
 * The review step before sign-in. The authorization server is named by the server being connected, so the person who
 * approves sees the hosts it names. Nothing leaves this host until Continue.
 */
export function OAuthReviewDialog({
  preview,
  busy,
  personal = false,
  onContinue,
  onCancel,
}: {
  preview: McpOAuthPreview;
  busy: boolean;
  /** The connection is the signed-in person's own, not the tenant's. */
  personal?: boolean;
  onContinue: () => void;
  onCancel: () => void;
}) {
  const rows: Array<[string, string]> = [
    [t('Server'), `${preview.serverName} (${preview.serverUrl})`],
    [t('Authorization server'), preview.issuerHost],
    [t('Sign-in page'), preview.authorizationHost],
    [t('Scopes'), scopeText(preview.scopes)],
    [t('Client registration'), preview.registration === 'dynamic'
      ? t('Registered automatically with the authorization server')
      : preview.registration === 'metadataDocument' ? t('Identified by the metadata document this server publishes') : t('Pre-registered client')],
    [t('Return address'), preview.redirectUri],
    [t('Refresh'), preview.refreshExpected ? t('A refresh token is expected, so the connection renews itself') : t('No refresh token is expected: sign in again when the token expires')],
  ];
  return (
    <Modal
      title={t('Review before signing in')}
      subtitle={t('Your browser is sent to the sign-in page of the authorization server below. The server being connected named these servers.')}
      icon={<LockOutlined aria-hidden />}
      onClose={onCancel}
      footer={(
        <div className="mcp-oauth-review__footer">
          <Button onClick={onCancel} disabled={busy}>{t('Cancel')}</Button>
          <Button type="primary" onClick={onContinue} loading={busy}>{t('Continue to sign in')}</Button>
        </div>
      )}
    >
      <dl className="mcp-oauth-review">
        {rows.map(([label, value]) => (
          <div key={label} className="mcp-oauth-review__row">
            <dt>{label}</dt>
            <dd>{value}</dd>
          </div>
        ))}
      </dl>
      <p className="mcp-oauth-info__note" role="note">{t(personal ? PERSONAL_CONNECTION_NOTE : SHARED_CONNECTION_NOTE)}</p>
    </Modal>
  );
}
