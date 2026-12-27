import React, { useCallback, useEffect, useState } from 'react';
import { Typography } from 'antd';
import { LariDataTable as EntityTable } from '../../design-system/components/LariDataTable';
import { LariEmptyState } from '../../design-system/components/LariEmptyState';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import type { LariRowAction } from '../../design-system/components/LariRowActions';
import { useApiRequest } from '../../hooks/useApiRequest';
import { useAdminFormatters } from '../../hooks/useFormatters';
import { AdminLoadFailure, useLoadFailure } from '../admin/loadFailure';
import { useTenantUserOptions } from '../admin/useTenantUserOptions';
import { LariPageSkeleton } from '../../design-system/components/LariPageSkeleton';
import { t } from '../../i18n';

/** A personal access token as the API lists it: never its value or its hash. */
export interface PersonalToken {
  id: string;
  userId: string;
  name: string;
  tokenPrefix: string;
  permissions: string[];
  createdAt: string;
  expiresAt: string;
  lastUsedAt: string | null;
  revokedAt: string | null;
  revokedBy: string | null;
  active: boolean;
}

/** The state shown for a token: active, revoked, or expired when it simply ran out. */
export function personalTokenState(token: PersonalToken): 'active' | 'revoked' | 'expired' {
  if (token.revokedAt) return 'revoked';
  return token.active ? 'active' : 'expired';
}

/**
 * The personal access tokens of the tenant, for the administrator who has to see who holds a token and to revoke one (for example
 * when a person leaves). A token is created by its owner in a signed-in session; the value is never shown here.
 */
export function PersonalTokensPanel({
  onNotice,
  onError,
}: {
  onNotice: (message: string) => void;
  onError: (message: string | null) => void;
}) {
  const [tokens, setTokens] = useState<PersonalToken[]>([]);
  const [isLoading, setIsLoading] = useState(true);

  const requestJson = useApiRequest();
  const { formatDate } = useAdminFormatters();
  const loadFailure = useLoadFailure();
  const users = useTenantUserOptions();
  const ownerName = (userId: string) => {
    const user = users?.find((candidate) => candidate.userId === userId);
    return user?.displayName || user?.email || user?.userName || t('Unknown user');
  };

  const load = useCallback(async () => {
    const data = await requestJson('/api/admin/personal-tokens');
    setTokens(Array.isArray(data) ? data : []);
  }, [requestJson]);

  useEffect(() => {
    setIsLoading(true);
    load()
      .catch(loadFailure.fail)
      .finally(() => setIsLoading(false));
  }, [load, loadFailure.attempt]);

  const revoke = async (token: PersonalToken) => {
    onError(null);
    try {
      await requestJson(`/api/admin/personal-tokens/${token.id}`, { method: 'DELETE' });
      onNotice(t('Token revoked.'));
      await load();
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to revoke the token.'));
    }
  };

  const actions = (token: PersonalToken): LariRowAction[] => (personalTokenState(token) === 'active'
    ? [{
        key: 'revoke',
        label: t('Revoke'),
        danger: true,
        onClick: () => revoke(token),
        confirm: {
          title: t('Revoke the token "{name}"?', { name: token.name }),
          description: t('Anything that signs in with it stops working at once. This cannot be undone.'),
          okText: t('Revoke token'),
        },
      }]
    : []);

  if (isLoading) {
    return <LariPageSkeleton label={t('Loading personal tokens')} rows={6} card />;
  }

  if (loadFailure.failure) {
    return <AdminLoadFailure error={loadFailure.failure.error} subject={t('Personal tokens')} onRetry={loadFailure.retry} />;
  }

  return (
    <>
      <Typography.Paragraph type="secondary">
        {t('Personal access tokens let a person call the API from a script with a subset of their own permissions. Seeing the list needs the permission to manage profiles. Token values are never shown.')}
      </Typography.Paragraph>
      <EntityTable
        aria-label={t('Personal tokens')}
        canCreate={false}
        items={tokens}
        getKey={(token) => token.id}
        rowActions={actions}
        getRowLabel={(token) => token.name}
        searchPlaceholder={t('Search tokens…')}
        getSearchText={(token) => `${token.name} ${ownerName(token.userId)} ${token.userId} ${token.tokenPrefix} ${token.permissions.join(' ')}`}
        emptyState={<LariEmptyState>{t('No personal tokens have been created in this organization.')}</LariEmptyState>}
        columns={[
          {
            header: t('Token'),
            render: (token) => (
              <div className="entity-table__title">
                <div>
                  <strong>{token.name}</strong>
                  <small><code>{token.tokenPrefix}…</code></small>
                </div>
              </div>
            ),
          },
          { header: t('Owner'), render: (token) => <span title={token.userId}>{ownerName(token.userId)}</span> },
          { header: t('Permissions'), render: (token) => token.permissions.length },
          {
            header: t('Status'),
            render: (token) => (
              <LariStatusTag
                status={personalTokenState(token)}
                toneMap={{ active: 'success', revoked: 'neutral', expired: 'warning' }}
              />
            ),
          },
          { header: t('Expires'), render: (token) => formatDate(token.expiresAt) },
          { header: t('Last used'), render: (token) => (token.lastUsedAt ? formatDate(token.lastUsedAt) : t('Never')) },
        ]}
      />
    </>
  );
}
