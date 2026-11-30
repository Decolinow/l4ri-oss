import { useCallback } from 'react';
import { useAuth } from '../../app/AuthContext';
import { holdsPermission } from './adminPermissions';

/**
 * A check of the signed-in person's permissions for a screen that offers an action only to those who hold it. With no
 * profile (the console rendered on its own, outside the shell) the person is treated as an Administrator, like the
 * standalone context of the admin page.
 */
export function useCanUse(): (permission: string) => boolean {
  const { profile } = useAuth();
  return useCallback(
    (permission: string) => profile
      ? holdsPermission(profile.roles, profile.permissions, permission)
      : holdsPermission(['Administrator'], [], permission),
    [profile],
  );
}
