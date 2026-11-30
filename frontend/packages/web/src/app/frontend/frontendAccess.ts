import type { FrontendContext } from './frontendContracts';

/**
 * The single permission check every frontend module must use, mirroring the backend's
 * LariModuleAccessPolicy: an Administrator operates every enabled module without being
 * assigned each module permission individually.
 *
 * Screens that compared `context.permissions` directly disagreed with both the backend and the
 * navigation registry: an administrator reached a screen the registry had shown them, and the API
 * would have accepted the call, but the screen hid its own actions because the explicit permission
 * string was absent from the token.
 */
const normalize = (value: string): string => value.trim().toLowerCase();

export function isAdministrator(roles: readonly string[] | undefined): boolean {
  return roles?.some((role) => normalize(role) === 'administrator') === true;
}

export function hasModulePermission(
  roles: readonly string[] | undefined,
  permissions: readonly string[] | undefined,
  required: string
): boolean {
  return isAdministrator(roles)
    || permissions?.some((permission) => normalize(permission) === normalize(required)) === true;
}

export function contextHasPermission(
  context: Pick<FrontendContext, 'roles' | 'permissions'>,
  required: string
): boolean {
  return hasModulePermission(context.roles, context.permissions, required);
}
