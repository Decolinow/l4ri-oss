import React, { useState } from 'react';
import { Select, Typography } from 'antd';
import { ApartmentOutlined } from '@ant-design/icons';
import { useAuth } from '../AuthContext';
import type { AuthContextValue } from '../AuthContext';
import { t } from '../../i18n';

/** The auth context when a provider exists; standalone renders of the sidebar have none. */
function useAuthIfAvailable(): Partial<AuthContextValue> | null {
  try {
    return useAuth();
  } catch {
    return null;
  }
}

/**
 * The tenant block at the top of the navigation sidebar.
 *
 * - Single-tenant host: renders nothing. There is one tenant, so naming it adds no information.
 * - Multi-tenant host and the user can reach more than one tenant: a select that lists them and
 *   switches through the same `switchTenant` call the administration page used (new token, refreshed
 *   tenant list and presentation settings; screens reload because they depend on the tenant id).
 * - Multi-tenant host and a single reachable tenant: the tenant name as read-only text, because the
 *   user chose it at sign-in and the same account may exist on other tenants of the host.
 *
 * Outside an `AuthProvider` (standalone renders) it renders nothing.
 */
export function FrontendTenantSwitcher() {
  const auth = useAuthIfAvailable();
  const [failure, setFailure] = useState<string | null>(null);

  if (auth?.authStatus?.tenantMode !== 'MultiTenant' || !auth.profile || !auth.switchTenant) return null;

  const { availableTenants = [], profile, switchTenant } = auth;
  const currentId = profile.tenantId;
  const currentName = availableTenants.find((tenant) => tenant.tenantId === currentId)?.displayName || currentId;

  if (availableTenants.length < 2) {
    return (
      <div className="lari-tenant-switcher lari-tenant-switcher--readonly" role="group" aria-label={t('Current organization')}>
        <ApartmentOutlined aria-hidden />
        <Typography.Text className="lari-tenant-switcher__name" ellipsis={{ tooltip: currentName }}>
          {currentName}
        </Typography.Text>
      </div>
    );
  }

  return (
    <div className="lari-tenant-switcher">
      <Select
        className="lari-tenant-switcher__select"
        aria-label={t('Active organization')}
        value={currentId}
        prefix={<ApartmentOutlined aria-hidden />}
        status={failure ? 'error' : undefined}
        onChange={(value: string) => {
          setFailure(null);
          switchTenant(value).catch((error) => setFailure(error instanceof Error ? error.message : t('Could not switch organization.')));
        }}
        options={availableTenants.map((tenant) => ({ value: tenant.tenantId, label: tenant.displayName || tenant.tenantId }))}
      />
      {failure && (
        <Typography.Text type="danger" className="lari-tenant-switcher__error" role="alert">
          {failure}
        </Typography.Text>
      )}
    </div>
  );
}
