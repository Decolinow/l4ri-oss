import { API_URL } from './http/api';
import { t } from '../i18n';

/** The console page that takes the new password. A host that emails reset links points them here. */
export const RESET_PASSWORD_PATH = '/reset-password';

/**
 * The tenant and token travel in the URL fragment: the browser never sends it to a server, so the token stays out of access
 * logs, proxies and referrers.
 */
export function buildResetLink(origin: string, tenantId: string, token: string): string {
  return `${origin}${RESET_PASSWORD_PATH}#${new URLSearchParams({ tenant: tenantId, token })}`;
}

export function readResetFragment(hash: string): { tenantId: string; token: string } | null {
  const values = new URLSearchParams(hash.replace(/^#/, ''));
  const tenantId = values.get('tenant')?.trim();
  const token = values.get('token')?.trim();
  return tenantId && token ? { tenantId, token } : null;
}

async function post(path: string, body: object): Promise<void> {
  const response = await fetch(`${API_URL}${path}`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(body),
  });
  if (response.ok) return;
  if (response.status === 429) throw new Error(t('Too many attempts. Please wait before trying again.'));
  const data = await response.json().catch(() => ({})) as { message?: string; code?: string };
  throw Object.assign(new Error(data.message || t('Could not complete the operation.')), { code: data.code });
}

/** Succeeds whether or not an account matches, so the answer says nothing about who exists. */
export const requestPasswordReset = (tenantId: string, identifier: string) =>
  post('/api/auth/password/forgot', { tenantId, identifier });

export const resetPassword = (tenantId: string, token: string, newPassword: string) =>
  post('/api/auth/password/reset', { tenantId, token, newPassword });
