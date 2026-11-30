import { useEffect, useState } from 'react';
import { useApiRequest } from '../../hooks/useApiRequest';
import type { UserAccessProfile } from '../../types';
import { PERMISSIONS } from './adminPermissions';
import { useCanUse } from './useCanUse';

/**
 * The users of the active tenant (`GET /api/admin/users`), for a filter that chooses a user. Pass `enabled = false` for a caller that may not read it (the endpoint needs lari.profiles.manage, which the hook also checks). The list is a convenience:
 * while it loads, or when it cannot be read, the result is undefined and the filter keeps working as a text field for the id.
 */
export function useTenantUserOptions(enabled = true): UserAccessProfile[] | undefined {
  const requestJson = useApiRequest();
  const mayList = useCanUse()(PERMISSIONS.profilesManage);
  const allowed = enabled && mayList;
  const [users, setUsers] = useState<UserAccessProfile[] | undefined>(undefined);

  useEffect(() => {
    // The endpoint needs the permission to manage users: a caller without it does not request it.
    if (!allowed) return undefined;
    let cancelled = false;
    requestJson('/api/admin/users')
      .then((data) => {
        if (!cancelled && Array.isArray(data)) setUsers(data as UserAccessProfile[]);
      })
      .catch(() => {
        if (!cancelled) setUsers(undefined);
      });
    return () => {
      cancelled = true;
    };
  }, [allowed, requestJson]);

  return users;
}
