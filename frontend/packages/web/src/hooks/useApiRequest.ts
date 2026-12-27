import { useCallback } from 'react';
import { useAuth } from '../app/AuthContext';
import { ApiRequestError, translateErrorText } from '../services/http/apiError';
import { parseRetryAfter, RateLimitError } from '../services/http/retryAfter';
import { t } from '../i18n';

function asNetworkError(error: unknown): unknown {
  const name = (error as { name?: string } | null)?.name;
  if (error instanceof TypeError || name === 'TimeoutError') {
    return new ApiRequestError((error as Error).message || t('Network request failed.'), { status: 0 });
  }
  return error;
}

function retrySeconds(header: string | null | undefined): number | undefined {
  const at = parseRetryAfter(header ?? null);
  return at ? Math.max(0, Math.ceil((at.getTime() - Date.now()) / 1000)) : undefined;
}

/** A validation body's `errors` is either a list of messages or a map of field (`$.risk`) to messages. */
function fieldErrorLines(errors: unknown): string[] | undefined {
  if (!errors || typeof errors !== 'object') return undefined;
  if (Array.isArray(errors)) {
    const lines = errors.filter((entry): entry is string => typeof entry === 'string' && entry.length > 0);
    return lines.length ? lines : undefined;
  }
  const lines = Object.entries(errors as Record<string, unknown>).flatMap(([key, value]) => {
    const field = key.replace(/^\$\.?/, '');
    return (Array.isArray(value) ? value : [value])
      .filter((entry): entry is string => typeof entry === 'string' && entry.length > 0)
      .map((entry) => (field ? `${field}: ${entry}` : entry));
  });
  return lines.length ? lines : undefined;
}

export function useApiRequest() {
  const { apiFetch } = useAuth();

  // `onResponse` sees a successful answer, for a caller that also needs its headers (paged lists).
  return useCallback(async (path: string, init?: RequestInit, onResponse?: (response: Response) => void) => {
    let response: Response;
    try {
      response = await apiFetch(path, init);
    } catch (error) {
      throw asNetworkError(error);
    }
    if (response.status === 429) {
      // Surface a typed error carrying the parsed retry time instead
      // of a generic message, so callers (composer, login form, uploads) can
      // show a countdown instead of a dead-end error.
      const retryAt = parseRetryAfter(response.headers.get('Retry-After'));
      throw new RateLimitError(t('Too many requests. Please wait before trying again.'), retryAt);
    }
    const acceptsText = new Headers(init?.headers).get('Accept')?.includes('text/csv');
    const data = acceptsText ? await response.text() : await response.json().catch(() => ({}));
    if (!response.ok) {
      const problem = typeof data === 'object' && data !== null ? data as Record<string, unknown> : {};
      const text = (value: unknown) => (typeof value === 'string' && value ? value : undefined);
      const message = typeof data === 'string'
        ? data
        : text(problem.message) ?? text(problem.detail) ?? text(problem.title) ?? (response.status === 403
          ? t('You do not have access to do this. Ask an administrator for access.')
          : response.status === 409
            ? t('Someone changed this at the same time. Reload the page and try again.')
            : t('Request failed ({status}).', { status: response.status }));
      const moduleName = text(problem.moduleName);
      const shown = (value: string) => translateErrorText(value, response.status);
      // A localizing server keeps a reason it could not translate here, behind a general sentence. The host's translator may
      // know it; without a translation the general sentence stays.
      const original = text(problem.originalMessage);
      const translated = original === undefined ? undefined : shown(original);
      const reason = translated === original ? undefined : translated;
      const written = text(problem.detail) ?? text(problem.message);
      const detail = written === undefined ? undefined : shown(written);
      throw new ApiRequestError(reason ?? shown(message), {
        status: response.status,
        code: text(problem.code) ?? text(problem.errorCode) ?? (moduleName ? 'module-not-enabled' : undefined),
        detail: reason !== undefined && text(problem.detail) === undefined ? reason : detail,
        traceId: text(problem.traceId)
          ?? text(response.headers?.get('X-Trace-Id'))
          ?? text(response.headers?.get('X-Correlation-Id')),
        retryAfterSeconds: retrySeconds(response.headers?.get('Retry-After')),
        moduleName,
        fieldErrors: fieldErrorLines(problem.errors)?.map(shown),
      });
    }
    onResponse?.(response);
    return data;
  }, [apiFetch]);
}
