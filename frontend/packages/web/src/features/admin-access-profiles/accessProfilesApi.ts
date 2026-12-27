import { useMemo } from 'react';
import { useAuth } from '../../app/AuthContext';
import { ApiRequestError } from '../../services/http/apiError';
import type {
  AccessProfile,
  AccessProfileInput,
  AccessProfileList,
  AccessProfileUsage,
  ClonedAccessProfile,
  PermissionCatalogue,
} from '../../types';
import { t } from '../../i18n';

/**
 * A refused call of the access-profile routes. Unlike the shared request hook, it keeps the parsed answer: the screens need
 * `current` (a version conflict), `permission` (a refused grant) and the `users`, `agents` and `registrationDefault` counts of a
 * profile that is still in use. It extends `ApiRequestError`, so the shared error states (permission, not found, unavailable)
 * read it like any other failed request.
 */
export class AccessApiError extends ApiRequestError {
  /** The whole JSON answer, `{}` when there was none. */
  readonly body: Readonly<Record<string, unknown>>;

  constructor(message: string, status: number, code: string | undefined, body: Record<string, unknown>) {
    super(message, { status, code, detail: message });
    this.name = 'AccessApiError';
    this.body = body;
  }

  /** The profile the server holds now, on a `409 version_conflict`. */
  get current(): AccessProfile | null {
    const value = this.body.current;
    return value && typeof value === 'object' ? value as AccessProfile : null;
  }

  /** The permission a refused grant names (`grant_not_allowed`, `permission_required`). */
  get permission(): string | null {
    return typeof this.body.permission === 'string' ? this.body.permission : null;
  }
}

export function isAccessApiError(error: unknown, code?: string): error is AccessApiError {
  return error instanceof AccessApiError && (code === undefined || error.code === code);
}

type ApiFetch = (path: string, init?: RequestInit) => Promise<Response>;

async function send<T>(apiFetch: ApiFetch, path: string, init?: RequestInit): Promise<T> {
  let response: Response;
  try {
    response = await apiFetch(path, init);
  } catch (error) {
    throw new AccessApiError(
      error instanceof Error && error.message ? error.message : t('Could not reach the service. Check that it is running and try again.'),
      0,
      undefined,
      {},
    );
  }
  if (response.status === 204) return undefined as T;
  const parsed: unknown = await response.json().catch(() => ({}));
  const body = parsed && typeof parsed === 'object' ? parsed as Record<string, unknown> : {};
  if (!response.ok) {
    const message = typeof body.message === 'string' && body.message ? body.message : t('Request failed ({status}).', { status: response.status });
    throw new AccessApiError(message, response.status, typeof body.code === 'string' ? body.code : undefined, body);
  }
  return parsed as T;
}

const JSON_HEADERS = { 'Content-Type': 'application/json' } as const;

export interface AccessProfilesApi {
  list: (signal?: AbortSignal) => Promise<AccessProfileList>;
  catalogue: (signal?: AbortSignal) => Promise<PermissionCatalogue>;
  usage: (id: string, signal?: AbortSignal) => Promise<AccessProfileUsage>;
  create: (input: AccessProfileInput) => Promise<AccessProfile>;
  update: (id: string, input: AccessProfileInput, version: number) => Promise<AccessProfile>;
  remove: (id: string) => Promise<void>;
  clone: (id: string, name: string) => Promise<ClonedAccessProfile>;
}

/** The access-profile routes of `/api/admin`, through the signed-in session. The object is stable while the session is. */
export function useAccessProfilesApi(): AccessProfilesApi {
  const { apiFetch } = useAuth();
  return useMemo<AccessProfilesApi>(() => ({
    list: (signal) => send(apiFetch, '/api/admin/access-profiles', { signal }),
    // An answer without a list (an older host, a proxy page) reads as an empty catalogue, never as a crash.
    catalogue: (signal) => send<Partial<PermissionCatalogue>>(apiFetch, '/api/admin/permissions', { signal })
      .then((loaded) => ({ areas: loaded?.areas ?? [], hostLevel: loaded?.hostLevel ?? [] })),
    usage: (id, signal) => send(apiFetch, `/api/admin/access-profiles/${encodeURIComponent(id)}/usage`, { signal }),
    create: (input) => send(apiFetch, '/api/admin/access-profiles', {
      method: 'POST',
      headers: JSON_HEADERS,
      body: JSON.stringify({ name: input.name, description: input.description, permissions: input.permissions }),
    }),
    update: (id, input, version) => send(apiFetch, `/api/admin/access-profiles/${encodeURIComponent(id)}`, {
      method: 'PUT',
      headers: JSON_HEADERS,
      body: JSON.stringify({ name: input.name, description: input.description, permissions: input.permissions, version }),
    }),
    remove: (id) => send(apiFetch, `/api/admin/access-profiles/${encodeURIComponent(id)}`, { method: 'DELETE' }),
    clone: (id, name) => send(apiFetch, `/api/admin/access-profiles/${encodeURIComponent(id)}/clone`, {
      method: 'POST',
      headers: JSON_HEADERS,
      body: JSON.stringify({ name }),
    }),
  }), [apiFetch]);
}

/**
 * What a `409 last_restricted_holder` says in a person's words. A grant-restricted permission can be handed out only by someone who
 * holds it, so a change that takes it from its last active holder (removed from the profile that carries it, the user's profile
 * unassigned, the user deactivated) is refused.
 */
export function lastRestrictedHolderText(permissionLabel: string): string {
  return t('"{permission}" can be granted only by a person who holds it, and this change would leave nobody who does.', { permission: permissionLabel });
}

/**
 * The text of a refused call for a banner. Most codes already carry a sentence in the API's own words (`grant_not_allowed`,
 * `profile_more_powerful`, `name_taken`); the ones below are rewritten for what a person can do next.
 */
export function describeAccessError(error: unknown, permissionName?: (id: string) => string): string {
  if (!(error instanceof AccessApiError)) {
    return error instanceof Error && error.message ? error.message : t('Something went wrong. Try again.');
  }
  switch (error.code) {
    case 'permission_required': {
      const needed = error.permission;
      return needed
        ? t('You need the permission "{permission}" to do this.', { permission: permissionName ? permissionName(needed) : needed })
        : t('You do not have the permission to do this.');
    }
    case 'last_restricted_holder': {
      const held = error.permission;
      return held
        ? t('{reason} Assign it to another user first.', { reason: lastRestrictedHolderText(permissionName ? permissionName(held) : held) })
        : error.message;
    }
    case 'profile_not_found':
      return t('This access profile no longer exists. Reload the list.');
    case 'builtin_read_only':
      return t('Built-in profiles cannot be changed. Clone it to make a custom profile.');
    default:
      return error.message;
  }
}
