import { getApiBaseUrl } from '../../../services/http/api';

export type MediaDisposition = 'inline' | 'attachment';

/** A short-lived way to read one media file with an element that cannot send an `Authorization` header. */
export interface MediaAccess {
  /** Absolute (a provider signed URL) or relative to the API base URL (a single-use token for the host route). */
  url: string;
  /** ISO 8601 instant at which the access stops working. */
  expiresAt?: string;
}

/** Why the access was refused: `expired` (HTTP 410), `deleted` (HTTP 410 deleted or 404 not found), or `error` (anything else). */
export type MediaAccessFailure = 'expired' | 'deleted' | 'error';

export class MediaAccessError extends Error {
  readonly reason: MediaAccessFailure;
  readonly status?: number;

  constructor(reason: MediaAccessFailure, status?: number) {
    super(`Media access failed: ${reason}${status ? ` (HTTP ${status})` : ''}`);
    this.name = 'MediaAccessError';
    this.reason = reason;
    this.status = status;
  }
}

/**
 * The client side of the user media routes. The viewer talks to this interface only, so a host can supply its own and a test can
 * mock it. The default is `createMediaAccessClient`.
 *
 * Assumed contract (see docs/frontend/index.md, "Media in messages"):
 * - `POST api/lari/media/{mediaId}/access` with `{ "disposition": "inline" | "attachment" }` answers 200 `{ "url", "expiresAt" }`;
 *   410 distinguishes expired and deleted by error code, 404 means deleted or not the caller's.
 * - `DELETE api/lari/media/{mediaId}` answers 204 (404 is also treated as done).
 */
export interface MediaAccessClient {
  requestAccess(mediaId: string, disposition: MediaDisposition, signal?: AbortSignal): Promise<MediaAccess>;
  deleteMedia(mediaId: string, signal?: AbortSignal): Promise<void>;
}

/** The URL an element may load: `http(s)` only, a relative one resolved against the API base URL. Null when it is anything else. */
export function resolveMediaUrl(url: string | null | undefined, apiBase: string = getApiBaseUrl()): string | null {
  if (!url) return null;
  const text = url.trim();
  if (!text || /[\u0000-\u001f\u007f\s]/.test(text)) return null;
  try {
    // Only a path that starts with a single slash is relative to the API; "//host" and "scheme:" forms go through URL parsing.
    const resolved = /^\/(?!\/)/.test(text)
      ? new URL(text, apiBase.endsWith('/') ? apiBase : `${apiBase}/`)
      : new URL(text);
    return resolved.protocol === 'http:' || resolved.protocol === 'https:' ? resolved.href : null;
  } catch {
    return null;
  }
}

function describeFailure(status: number): MediaAccessFailure {
  if (status === 410) return 'expired';
  if (status === 404) return 'deleted';
  return 'error';
}

/** The default client: the signed-in session's `apiFetch` (bearer token included) against the user media routes. */
export function createMediaAccessClient(
  apiFetch: (path: string, init?: RequestInit) => Promise<Response>,
): MediaAccessClient {
  const route = (mediaId: string) => `/api/lari/media/${encodeURIComponent(mediaId)}`;
  return {
    async requestAccess(mediaId, disposition, signal) {
      let response: Response;
      try {
        response = await apiFetch(`${route(mediaId)}/access`, {
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({ disposition }),
          signal,
        });
      } catch (error) {
        if (signal?.aborted) throw error;
        throw new MediaAccessError('error');
      }
      if (!response.ok) {
        const body = response.status === 410
          ? await response.json().catch(() => null) as { code?: unknown } | null
          : null;
        const reason = body?.code === 'user_media_deleted' ? 'deleted' : describeFailure(response.status);
        throw new MediaAccessError(reason, response.status);
      }
      const body = await response.json().catch(() => null) as { url?: unknown; expiresAt?: unknown } | null;
      const url = typeof body?.url === 'string' ? body.url : '';
      if (!resolveMediaUrl(url)) throw new MediaAccessError('error', response.status);
      return { url, expiresAt: typeof body?.expiresAt === 'string' ? body.expiresAt : undefined };
    },
    async deleteMedia(mediaId, signal) {
      const response = await apiFetch(route(mediaId), { method: 'DELETE', signal });
      if (!response.ok && response.status !== 404) throw new MediaAccessError(describeFailure(response.status), response.status);
    },
  };
}
