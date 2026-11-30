import { ApiRequestError } from './apiError';

/**
 * Parses an HTTP `Retry-After` header value (RFC 7231 §7.1.3) into an
 * absolute point in time the caller may retry at. Both forms are normalized
 * to the same `Date` shape so callers never branch on which one the server
 * sent:
 * - delay-seconds, e.g. `"120"`
 * - HTTP-date, e.g. `"Wed, 21 Oct 2026 07:28:00 GMT"`
 *
 * Returns `null` when the header is missing or unparsable as either form.
 */
export function parseRetryAfter(header: string | null, now: Date = new Date()): Date | null {
  if (!header) {
    return null;
  }

  const trimmed = header.trim();
  if (/^\d+$/.test(trimmed)) {
    const seconds = Number(trimmed);
    return new Date(now.getTime() + seconds * 1000);
  }

  const parsed = new Date(trimmed);
  return Number.isNaN(parsed.getTime()) ? null : parsed;
}

/** Thrown by the API layer for a `429 Too Many Requests` response. */
export class RateLimitError extends ApiRequestError {
  /** Absolute time the caller may retry at, or `null` if the server sent no usable `Retry-After`. */
  readonly retryAt: Date | null;

  constructor(message: string, retryAt: Date | null) {
    super(message, {
      status: 429,
      retryAfterSeconds: retryAt ? Math.max(0, Math.ceil((retryAt.getTime() - Date.now()) / 1000)) : undefined,
    });
    this.name = 'RateLimitError';
    this.retryAt = retryAt;
  }
}
