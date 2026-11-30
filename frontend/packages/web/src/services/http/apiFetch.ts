import { API_URL } from './api';

/**
 * True when a 401 carries an application message (for example "Invalid or inactive tenant." from
 * switch-tenant). The bearer middleware rejects an unknown or expired token with an empty body, so a
 * message means the request failed for its own reason and the session is still valid.
 */
async function hasApplicationMessage(response: Response): Promise<boolean> {
  try {
    if (typeof response.clone !== 'function') return false;
    return (await response.clone().text()).trim().length > 0;
  } catch {
    return false;
  }
}

/** True when a 403 body carries the code of a permission policy ("permission_required"). */
async function isPermissionRequired(response: Response): Promise<boolean> {
  try {
    if (typeof response.clone !== 'function') return false;
    const body = await response.clone().json() as { code?: unknown } | null;
    return body?.code === 'permission_required';
  } catch {
    return false;
  }
}

/**
 * Builds an authenticated fetch function for the given access token. Kept
 * outside AuthContext so the "attach bearer token + call API_URL" concern
 * lives in the HTTP service layer rather than the auth state module.
 *
 * `onUnauthorized` runs when the API rejects the token itself (HTTP 401 with no message): the
 * session is gone (expired, or the API lost its state), and the caller must end it instead of
 * leaving every screen failing one request at a time.
 *
 * `onPermissionRequired` runs when a request is refused with `403` and `code: "permission_required"`: the access of the
 * person changed since the profile was read, so the caller reloads the profile and the menus follow.
 */
export function createApiFetch(
  accessToken: string | null,
  onUnauthorized?: () => void,
  onPermissionRequired?: () => void,
) {
  return async (path: string, init: RequestInit = {}): Promise<Response> => {
    const headers = new Headers(init.headers);
    if (accessToken) {
      headers.set('Authorization', `Bearer ${accessToken}`);
    }
    const response = await fetch(`${API_URL}${path}`, { ...init, headers });
    if (response.status === 401 && accessToken && !(await hasApplicationMessage(response))) {
      onUnauthorized?.();
    }
    if (response.status === 403 && accessToken && onPermissionRequired && (await isPermissionRequired(response))) {
      onPermissionRequired();
    }
    return response;
  };
}
