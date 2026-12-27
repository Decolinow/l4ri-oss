import { describe, expect, it, vi } from 'vitest';
import {
  createMediaAccessClient,
  MediaAccessError,
  resolveMediaUrl,
} from '../../../../../dist/features/chat/media/mediaClient.js';

const response = (status: number, body?: unknown) => ({
  ok: status >= 200 && status < 300,
  status,
  json: async () => { if (body === undefined) throw new Error('no body'); return body; },
}) as Response;

describe('createMediaAccessClient', () => {
  it('posts the disposition to the access route of the media and returns the short access', async () => {
    const apiFetch = vi.fn(async () => response(200, { url: 'https://files.example/a', expiresAt: '2026-01-01T00:05:00Z' }));
    const client = createMediaAccessClient(apiFetch);
    const access = await client.requestAccess('abc/123', 'attachment');
    expect(access).toEqual({ url: 'https://files.example/a', expiresAt: '2026-01-01T00:05:00Z' });
    const [path, init] = apiFetch.mock.calls[0] as unknown as [string, RequestInit];
    expect(path).toBe('/api/lari/media/abc%2F123/access');
    expect(init.method).toBe('POST');
    expect(JSON.parse(String(init.body))).toEqual({ disposition: 'attachment' });
    expect(new Headers(init.headers).get('Content-Type')).toBe('application/json');
  });

  it('maps 410 to expired, 404 to deleted and anything else to error', async () => {
    const reasons: string[] = [];
    for (const status of [410, 404, 500, 403]) {
      const client = createMediaAccessClient(async () => response(status));
      await client.requestAccess('m', 'inline').catch((error: MediaAccessError) => reasons.push(error.reason));
    }
    expect(reasons).toEqual(['expired', 'deleted', 'error', 'error']);
  });

  it('distinguishes deleted from expired responses and tolerates invalid error bodies', async () => {
    const deleted = createMediaAccessClient(async () => response(410, { code: 'user_media_deleted' }));
    const expired = createMediaAccessClient(async () => response(410, { code: 'user_media_expired' }));
    const unknown = createMediaAccessClient(async () => new Response('not json', { status: 410 }));
    await expect(deleted.requestAccess('m', 'inline')).rejects.toMatchObject({ reason: 'deleted', status: 410 });
    await expect(expired.requestAccess('m', 'inline')).rejects.toMatchObject({ reason: 'expired', status: 410 });
    await expect(unknown.requestAccess('m', 'inline')).rejects.toMatchObject({ reason: 'expired', status: 410 });
  });
  it('refuses an answer without a usable http(s) URL and turns a network failure into an error', async () => {
    await expect(createMediaAccessClient(async () => response(200, { url: 'data:text/html,x' })).requestAccess('m', 'inline'))
      .rejects.toMatchObject({ reason: 'error' });
    await expect(createMediaAccessClient(async () => response(200, {})).requestAccess('m', 'inline'))
      .rejects.toMatchObject({ reason: 'error' });
    await expect(createMediaAccessClient(async () => { throw new TypeError('offline'); }).requestAccess('m', 'inline'))
      .rejects.toMatchObject({ reason: 'error' });
  });

  it('deletes through DELETE and treats 404 as already gone', async () => {
    const apiFetch = vi.fn(async () => response(204));
    await createMediaAccessClient(apiFetch).deleteMedia('m-1');
    expect(apiFetch).toHaveBeenCalledWith('/api/lari/media/m-1', expect.objectContaining({ method: 'DELETE' }));
    await expect(createMediaAccessClient(async () => response(404)).deleteMedia('m-1')).resolves.toBeUndefined();
    await expect(createMediaAccessClient(async () => response(500)).deleteMedia('m-1')).rejects.toBeInstanceOf(MediaAccessError);
  });
});

describe('resolveMediaUrl', () => {
  it('resolves a root-relative path against the API base and accepts absolute http(s)', () => {
    expect(resolveMediaUrl('/api/lari/media/1/content?token=t', 'http://localhost:8080')).toBe('http://localhost:8080/api/lari/media/1/content?token=t');
    expect(resolveMediaUrl('https://cdn.example/x.png', 'http://localhost:8080')).toBe('https://cdn.example/x.png');
  });

  it('rejects other schemes, protocol-relative URLs, relative words, spaces and empties', () => {
    for (const bad of ['javascript:alert(1)', 'data:image/png;base64,AA', 'file:///etc/passwd', '//evil.example/x', 'x.png', 'java\tscript:1', 'https://a b', '', null, undefined]) {
      expect(resolveMediaUrl(bad as never, 'http://localhost:8080')).toBeNull();
    }
  });
});
