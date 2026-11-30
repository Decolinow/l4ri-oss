import React from 'react';
import { Button, Tooltip } from 'antd';
import { LockOutlined } from '@ant-design/icons';
import { LariModal as Modal } from '../../design-system/components';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import type { LariRowAction } from '../../design-system/components/LariRowActions';
import type { McpOAuthPreview, McpOAuthStatus, McpServer } from '../../types';
import { formatDate } from '../../utils/formatting';

const STATE_TONES = {
  NotConnected: 'neutral',
  Connected: 'success',
  NeedsAuthorization: 'warning',
  Failed: 'error',
} as const;

/** The scopes a status names, as text. */
function scopeText(scopes: readonly string[] | undefined): string {
  return scopes && scopes.length > 0 ? scopes.join(' ') : 'as the server asks';
}

/** The visible text of the chip. It never relies on colour: every state has its own wording. */
export function oauthChipText(status: McpOAuthStatus): string {
  switch (status.status) {
    case 'Connected': {
      const until = formatDate(status.accessTokenExpiresAt);
      return until ? `Connected until ${until}` : 'Connected';
    }
    case 'NeedsAuthorization':
      return 'Needs authorization';
    case 'Failed':
      return 'Authorization failed';
    default:
      return 'Not connected';
  }
}

/** Why the connection is in its state: the reason and the scopes the server asked for, when there are any. */
function oauthChipDetail(status: McpOAuthStatus): string {
  const parts: string[] = [];
  if (status.status === 'Connected') parts.push(`Scopes: ${scopeText(status.scopes)}`);
  if (status.lastError) parts.push(status.lastError);
  if (status.requiredScopes.length > 0) parts.push(`Required scopes: ${status.requiredScopes.join(' ')}`);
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
      icon={<LockOutlined />}
      className="mcp-oauth-chip"
    />
  );
  return detail ? <Tooltip title={detail}>{chip}</Tooltip> : chip;
}

/** The line under a server: issuer, scopes, expiry, last refresh and the last error. */
export function OAuthConnectionInfo({ status }: { status: McpOAuthStatus | null | undefined }) {
  if (!status || status.status === 'NotConnected') return null;
  const items: Array<[string, string]> = [];
  if (status.issuerHost) items.push(['Issuer', status.issuerHost]);
  items.push(['Scopes', scopeText(status.scopes)]);
  if (status.accessTokenExpiresAt) items.push(['Access token until', formatDate(status.accessTokenExpiresAt)]);
  if (status.lastRefreshAt) items.push(['Last refresh', formatDate(status.lastRefreshAt)]);
  if (status.connectedBy && status.connectedAt) items.push(['Connected', `${formatDate(status.connectedAt)} by ${status.connectedBy}`]);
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
        <p className="mcp-oauth-info__note">Authorize again to grant: {status.requiredScopes.join(' ')}</p>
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
    label: hasConnection ? 'Reconnect' : 'Connect',
    onClick: () => actions.connect(server),
    disabled,
    primary: !connected,
  }];
  if (hasConnection) {
    result.push({
      key: 'oauth-disconnect',
      label: 'Disconnect',
      onClick: () => actions.disconnect(server),
      disabled,
      confirm: {
        title: `Disconnect ${server.name}?`,
        description: 'The stored token is deleted and the authorization server is asked to revoke it.',
        okText: 'Disconnect',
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
  onContinue,
  onCancel,
}: {
  preview: McpOAuthPreview;
  busy: boolean;
  onContinue: () => void;
  onCancel: () => void;
}) {
  const rows: Array<[string, string]> = [
    ['Server', `${preview.serverName} (${preview.serverUrl})`],
    ['Authorization server', preview.issuerHost],
    ['Sign-in page', preview.authorizationHost],
    ['Scopes', scopeText(preview.scopes)],
    ['Client registration', preview.registration === 'dynamic' ? 'Registered automatically with the authorization server' : 'Pre-registered client'],
    ['Return address', preview.redirectUri],
    ['Refresh', preview.refreshExpected ? 'A refresh token is expected, so the connection renews itself' : 'No refresh token is expected: sign in again when the token expires'],
  ];
  return (
    <Modal
      title="Review before signing in"
      subtitle="Your browser is sent to the sign-in page of the authorization server below. The server being connected named these hosts."
      icon={<LockOutlined />}
      onClose={onCancel}
      footer={(
        <div className="mcp-oauth-review__footer">
          <Button onClick={onCancel} disabled={busy}>Cancel</Button>
          <Button type="primary" onClick={onContinue} loading={busy}>Continue to sign in</Button>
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
    </Modal>
  );
}
