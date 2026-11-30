import { renderHook, waitFor } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import { useApiRequest } from '../../../dist/hooks/useApiRequest.js';
import { RateLimitError } from '../../../dist/services/http/retryAfter.js';
import { ApiRequestError, errorCause } from '../../../dist/services/http/api.js';

const mockAuth = vi.hoisted(() => ({ useAuth: vi.fn() }));

vi.mock('../../../dist/app/AuthContext.js', () => ({
  useAuth: mockAuth.useAuth,
}));

const { useAuth } = mockAuth;

function jsonResponse(status: number, body: unknown): Response {
  return {
    ok: status >= 200 && status < 300,
    status,
    json: async () => body,
  } as Response;
}

describe('useApiRequest', () => {
  it('returns the parsed JSON body on success', async () => {
    const apiFetch = vi.fn().mockResolvedValue(jsonResponse(200, { value: 42 }));
    useAuth.mockReturnValue({ apiFetch });

    const { result } = renderHook(() => useApiRequest());
    const data = await result.current('/api/thing');

    expect(data).toEqual({ value: 42 });
    expect(apiFetch).toHaveBeenCalledWith('/api/thing', undefined);
  });

  it('forwards the init argument to apiFetch', async () => {
    const apiFetch = vi.fn().mockResolvedValue(jsonResponse(200, {}));
    useAuth.mockReturnValue({ apiFetch });

    const { result } = renderHook(() => useApiRequest());
    await result.current('/api/thing', { method: 'POST' });

    expect(apiFetch).toHaveBeenCalledWith('/api/thing', { method: 'POST' });
  });

  it('throws the server message when the response is not ok', async () => {
    const apiFetch = vi.fn().mockResolvedValue(jsonResponse(400, { message: 'Bad input' }));
    useAuth.mockReturnValue({ apiFetch });

    const { result } = renderHook(() => useApiRequest());
    await expect(result.current('/api/thing')).rejects.toThrow('Bad input');
  });

  it('falls back to a generic message when the response has no body', async () => {
    const apiFetch = vi.fn().mockResolvedValue({
      ok: false,
      status: 500,
      json: async () => { throw new Error('not json'); },
    } as unknown as Response);
    useAuth.mockReturnValue({ apiFetch });

    const { result } = renderHook(() => useApiRequest());
    await expect(result.current('/api/thing')).rejects.toThrow('Request failed (500).');
  });

  it('falls back to a generic message when the response body is JSON null', async () => {
    const apiFetch = vi.fn().mockResolvedValue(jsonResponse(500, null));
    useAuth.mockReturnValue({ apiFetch });

    const { result } = renderHook(() => useApiRequest());
    await expect(result.current('/api/thing')).rejects.toThrow('Request failed (500).');
  });

  it('throws a RateLimitError with the parsed retry time on 429', async () => {
    const apiFetch = vi.fn().mockResolvedValue({
      ok: false,
      status: 429,
      headers: new Headers({ 'Retry-After': '30' }),
      json: async () => ({}),
    } as unknown as Response);
    useAuth.mockReturnValue({ apiFetch });

    const before = Date.now();
    const { result } = renderHook(() => useApiRequest());
    let caught: unknown;
    try {
      await result.current('/api/thing');
    } catch (error) {
      caught = error;
    }

    expect(caught).toBeInstanceOf(RateLimitError);
    const rateLimitError = caught as RateLimitError;
    expect(rateLimitError.retryAt).not.toBeNull();
    expect(rateLimitError.retryAt!.getTime()).toBeGreaterThanOrEqual(before + 29_000);
  });

  it('throws a RateLimitError with a null retryAt when no Retry-After header is present', async () => {
    const apiFetch = vi.fn().mockResolvedValue({
      ok: false,
      status: 429,
      headers: new Headers(),
      json: async () => ({}),
    } as unknown as Response);
    useAuth.mockReturnValue({ apiFetch });

    const { result } = renderHook(() => useApiRequest());
    let caught: unknown;
    try {
      await result.current('/api/thing');
    } catch (error) {
      caught = error;
    }

    expect(caught).toBeInstanceOf(RateLimitError);
    expect((caught as RateLimitError).retryAt).toBeNull();
  });

  async function capture(call: Promise<unknown>): Promise<ApiRequestError> {
    try {
      await call;
    } catch (error) {
      return error as ApiRequestError;
    }
    throw new Error('expected the request to fail');
  }

  it('throws an ApiRequestError with the status and problem details', async () => {
    const apiFetch = vi.fn().mockResolvedValue({
      ok: false,
      status: 403,
      headers: new Headers(),
      json: async () => ({ title: 'Module Not Enabled', detail: "Module 'Rag' is not enabled.", moduleName: 'Rag', traceId: 't-1' }),
    } as unknown as Response);
    useAuth.mockReturnValue({ apiFetch });

    const { result } = renderHook(() => useApiRequest());
    const error = await capture(result.current('/api/thing'));

    expect(error).toBeInstanceOf(ApiRequestError);
    expect(error.message).toBe("Module 'Rag' is not enabled.");
    expect(error.status).toBe(403);
    expect(error.detail).toBe("Module 'Rag' is not enabled.");
    expect(error.traceId).toBe('t-1');
    expect(error.moduleName).toBe('Rag');
    expect(errorCause(error)).toBe('module-disabled');
  });

  it('reads the status and trace id from headers when the body has none', async () => {
    const apiFetch = vi.fn().mockResolvedValue({
      ok: false,
      status: 503,
      headers: new Headers({ 'Retry-After': '12', 'X-Trace-Id': 'hdr-1' }),
      json: async () => { throw new Error('not json'); },
    } as unknown as Response);
    useAuth.mockReturnValue({ apiFetch });

    const { result } = renderHook(() => useApiRequest());
    const error = await capture(result.current('/api/thing'));

    expect(error.message).toBe('Request failed (503).');
    expect(error.status).toBe(503);
    expect(error.traceId).toBe('hdr-1');
    expect(error.retryAfterSeconds).toBeGreaterThanOrEqual(11);
    expect(errorCause(error)).toBe('unavailable');
  });

  it('reads the correlation id header used by the API when the body has no trace id', async () => {
    const apiFetch = vi.fn().mockResolvedValue({
      ok: false,
      status: 500,
      headers: new Headers({ 'X-Correlation-Id': 'corr-42' }),
      json: async () => ({ title: 'Internal Server Error' }),
    } as unknown as Response);
    useAuth.mockReturnValue({ apiFetch });

    const { result } = renderHook(() => useApiRequest());
    const error = await capture(result.current('/api/thing'));

    expect(error.traceId).toBe('corr-42');
  });

  it('wraps a network failure as status 0 and keeps the original message', async () => {
    const apiFetch = vi.fn().mockRejectedValue(new TypeError('Failed to fetch'));
    useAuth.mockReturnValue({ apiFetch });

    const { result } = renderHook(() => useApiRequest());
    const error = await capture(result.current('/api/thing'));

    expect(error).toBeInstanceOf(ApiRequestError);
    expect(error.status).toBe(0);
    expect(error.message).toBe('Failed to fetch');
    expect(errorCause(error)).toBe('unavailable');
  });

  it('does not wrap an aborted request', async () => {
    const abort = new DOMException('Aborted', 'AbortError');
    const apiFetch = vi.fn().mockRejectedValue(abort);
    useAuth.mockReturnValue({ apiFetch });

    const { result } = renderHook(() => useApiRequest());
    await expect(result.current('/api/thing')).rejects.toBe(abort);
  });

  it('keeps RateLimitError an ApiRequestError with status 429', async () => {
    const apiFetch = vi.fn().mockResolvedValue({
      ok: false,
      status: 429,
      headers: new Headers({ 'Retry-After': '30' }),
      json: async () => ({}),
    } as unknown as Response);
    useAuth.mockReturnValue({ apiFetch });

    const { result } = renderHook(() => useApiRequest());
    const error = await capture(result.current('/api/thing'));

    expect(error).toBeInstanceOf(RateLimitError);
    expect(error).toBeInstanceOf(ApiRequestError);
    expect(error.status).toBe(429);
    expect(error.retryAfterSeconds).toBeGreaterThanOrEqual(29);
  });

  it('is memoized across renders while apiFetch is stable', async () => {
    const apiFetch = vi.fn().mockResolvedValue(jsonResponse(200, {}));
    useAuth.mockReturnValue({ apiFetch });

    const { result, rerender } = renderHook(() => useApiRequest());
    const first = result.current;
    rerender();
    await waitFor(() => expect(result.current).toBe(first));
  });
});
