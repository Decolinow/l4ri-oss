import React, { useEffect, useState } from 'react';
import { Result } from 'antd';
import { useApiRequest } from '../hooks/useApiRequest';
import { permissionLabel } from '../features/admin/accessControl';
import { t } from '../i18n';

/** Permissions of the installation operator: no access profile of a company can hold them. */
const HOST_LEVEL = ['lari.tenants.manage', 'lari.platform.view'];

export interface AccessHelp {
  /** Display names of the workspace administrators; empty while loading or when the server does not say. */
  administrators: string[];
  /** The asked permissions, worded for a person. */
  permissions: string[];
}

/** Who can give access, and how the missing permissions are called. A server without the route leaves the generic wording. */
export function useAccessHelp(missingPermissions: readonly string[] = []): AccessHelp {
  // Outside a session (a preview or a test) there is nobody to ask, and the generic wording stays.
  let request: ReturnType<typeof useApiRequest> | null = null;
  try {
    request = useApiRequest();
  } catch {
    request = null;
  }
  const query = missingPermissions.map((id) => `permission=${encodeURIComponent(id)}`).join('&');
  const [answer, setAnswer] = useState<{ administrators?: unknown; permissions?: Array<{ id?: string; label?: string }> }>();

  useEffect(() => {
    if (!request) return undefined;
    let current = true;
    Promise.resolve(request(`/api/auth/access-help${query ? `?${query}` : ''}`)).then(
      (reply) => { if (current) setAnswer(reply ?? undefined); },
      () => undefined,
    );
    return () => { current = false; };
  }, [query, request]);

  const names = answer?.administrators;
  return {
    administrators: Array.isArray(names) ? names.filter((name): name is string => typeof name === 'string') : [],
    permissions: missingPermissions.map((id) => {
      const label = answer?.permissions?.find((entry) => entry.id === id)?.label;
      return label && label !== id ? t(label) : permissionLabel(id);
    }),
  };
}

export interface NoAccessReasonProps {
  missingPermissions?: readonly string[];
  /** The page opens only with the Administrator access profile. */
  needsAdministrator?: boolean;
}

/** Why a page that exists is closed to this person, in the body of the page so that a narrow screen shows it too. */
export function NoAccessReason({ missingPermissions = [], needsAdministrator }: NoAccessReasonProps) {
  const { administrators, permissions } = useAccessHelp(missingPermissions);
  if (missingPermissions.some((id) => HOST_LEVEL.includes(id.toLowerCase()))) {
    return (
      <Result
        status="403"
        title={t('Only the operator of this installation opens this page.')}
        subTitle={t('No access profile of a company grants it, so a workspace administrator cannot give it to you.')}
      />
    );
  }
  return (
    <Result
      status="403"
      title={permissions.length > 0
        ? t('Your profile is missing the permission: {permissions}.', { permissions: permissions.join(', ') })
        : needsAdministrator
          ? t('This page needs the Administrator access profile.')
          : t('Your access profile does not open this page.')}
      subTitle={administrators.length > 0
        ? t('Ask one of the workspace administrators: {names}.', { names: administrators.join(', ') })
        : t('Ask an administrator of the workspace.')}
    />
  );
}
