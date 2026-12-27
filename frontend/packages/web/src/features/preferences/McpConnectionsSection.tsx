import React, { useCallback, useEffect, useState } from 'react';
import { Alert, Button, Popconfirm } from 'antd';
import { useAuth } from '../../app/AuthContext';
import { LariAdminCard } from '../../design-system/components/LariAdminCard';
import type { McpOAuthAuthorization, McpOAuthPreview, McpOAuthStatus } from '../../types';
import { OAuthConnectionInfo, OAuthReviewDialog, OAuthStatusChip, safeAuthorizationUrl } from '../admin-integrations/McpOAuth';
import { clearMcpOAuthResult, peekMcpOAuthResult, rememberPersonalSignIn } from '../admin-integrations/mcpOAuthResult';
import { t } from '../../i18n';

const ROUTE = '/api/me/mcp-connections';

/**
 * The person's own accounts on the MCP servers where each user signs in. It shows nothing when the host has no such server (or
 * does not offer the route). Everything here acts on the signed-in person's connection only.
 */
export function McpConnectionsSection() {
  const { apiFetch } = useAuth();
  const [connections, setConnections] = useState<McpOAuthStatus[]>([]);
  const [review, setReview] = useState<{ serverId: string; preview: McpOAuthPreview } | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [returned] = useState(peekMcpOAuthResult);

  const load = useCallback(async () => {
    try {
      const response = await apiFetch(ROUTE);
      const body: unknown = response?.ok ? await response.json() : [];
      setConnections(Array.isArray(body) ? (body as McpOAuthStatus[]) : []);
    } catch {
      // The rest of the preferences stays usable.
      setConnections([]);
    }
  }, [apiFetch]);

  useEffect(() => { void load(); }, [load]);
  useEffect(() => { if (returned) clearMcpOAuthResult(); }, [returned]);

  const post = async <T,>(path: string, failure: string): Promise<T> => {
    const response = await apiFetch(`${ROUTE}/${path}`, { method: 'POST' });
    const body = await response.json().catch(() => null) as ({ message?: string } & T) | null;
    if (!response.ok || !body) throw new Error(body?.message || failure);
    return body;
  };

  const run = async (action: () => Promise<void>) => {
    setBusy(true);
    setError(null);
    try {
      await action();
    } catch (problem) {
      setReview(null);
      setError(problem instanceof Error ? problem.message : t('Could not reach the server. Try again.'));
    } finally {
      setBusy(false);
    }
  };

  const connect = (serverId: string) => run(async () => {
    setReview({ serverId, preview: await post<McpOAuthPreview>(`${serverId}/preview`, t('Could not prepare the sign-in.')) });
  });

  const signIn = (serverId: string) => run(async () => {
    const authorization = await post<McpOAuthAuthorization>(`${serverId}/authorize`, t('Could not start the sign-in.'));
    const target = safeAuthorizationUrl(authorization.authorizationUrl);
    if (!target) throw new Error(t('The server returned a sign-in address that is not allowed, so the sign-in was not started.'));
    rememberPersonalSignIn(true);
    window.location.assign(target);
  });

  const disconnect = (serverId: string) => run(async () => {
    await post<McpOAuthStatus>(`${serverId}/disconnect`, t('Could not disconnect.'));
    await load();
  });

  if (connections.length === 0) return null;

  return (
    <LariAdminCard title={t('Connected accounts')} description={t('Tool servers where your agents use your own account. Only your runs use it.')}>
      {returned && <Alert className="preferences-page__notice" type="success" showIcon message={returned.message} role="status" />}
      {error && <Alert className="preferences-page__notice" type="error" showIcon message={error} role="alert" />}
      {connections.map((connection) => {
        const connected = connection.status !== 'NotConnected';
        return (
          <section key={connection.serverId} className="mcp-oauth-section" aria-label={connection.serverName}>
            <strong>{connection.serverName}</strong> <OAuthStatusChip status={connection} />
            <OAuthConnectionInfo status={connection} />
            <div className="mcp-oauth-section__actions">
              <Button
                type={connection.status === 'Connected' ? 'default' : 'primary'}
                disabled={busy}
                aria-label={connected ? t('Reconnect {name}', { name: connection.serverName }) : t('Connect {name}', { name: connection.serverName })}
                onClick={() => void connect(connection.serverId)}
              >
                {connected ? t('Reconnect') : t('Connect')}
              </Button>
              {connected && (
                <Popconfirm
                  title={t('Disconnect {name}?', { name: connection.serverName })}
                  description={t('Your stored token is deleted and the authorization server is asked to revoke it.')}
                  okText={t('Disconnect')}
                  onConfirm={() => void disconnect(connection.serverId)}
                >
                  <Button danger disabled={busy} aria-label={t('Disconnect {name}', { name: connection.serverName })}>{t('Disconnect')}</Button>
                </Popconfirm>
              )}
            </div>
          </section>
        );
      })}
      {review && (
        <OAuthReviewDialog
          personal
          preview={review.preview}
          busy={busy}
          onContinue={() => void signIn(review.serverId)}
          onCancel={() => setReview(null)}
        />
      )}
    </LariAdminCard>
  );
}
