import { useCallback } from 'react';
import { useAuth } from '../app/AuthContext';
import { ApiRequestError } from '../services/http/apiError';
import { parseRetryAfter, RateLimitError } from '../services/http/retryAfter';

function asNetworkError(error: unknown): unknown {
  const name = (error as { name?: string } | null)?.name;
  if (error instanceof TypeError || name === 'TimeoutError') {
    return new ApiRequestError((error as Error).message || 'Network request failed.', { status: 0 });
  }
  return error;
}

function retrySeconds(header: string | null | undefined): number | undefined {
  const at = parseRetryAfter(header ?? null);
  return at ? Math.max(0, Math.ceil((at.getTime() - Date.now()) / 1000)) : undefined;
}

export function useApiRequest() {
  const { apiFetch } = useAuth();

  return useCallback(async (path: string, init?: RequestInit) => {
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
      throw new RateLimitError('Too many requests. Please wait before trying again.', retryAt);
    }
    const acceptsText = new Headers(init?.headers).get('Accept')?.includes('text/csv');
    const data = acceptsText ? await response.text() : await response.json().catch(() => ({}));
    if (!response.ok) {
      const problem = typeof data === 'object' && data !== null ? data as Record<string, unknown> : {};
      const text = (value: unknown) => (typeof value === 'string' && value ? value : undefined);
      const message = typeof data === 'string'
        ? data
        : text(problem.message) ?? text(problem.detail) ?? text(problem.title) ?? `Request failed (${response.status}).`;
      const moduleName = text(problem.moduleName);
      throw new ApiRequestError(message, {
        status: response.status,
        code: text(problem.code) ?? text(problem.errorCode) ?? (moduleName ? 'module-not-enabled' : undefined),
        detail: text(problem.detail) ?? text(problem.message),
        traceId: text(problem.traceId)
          ?? text(response.headers?.get('X-Trace-Id'))
          ?? text(response.headers?.get('X-Correlation-Id')),
        retryAfterSeconds: retrySeconds(response.headers?.get('Retry-After')),
        moduleName,
      });
    }
    return data;
  }, [apiFetch]);
}
