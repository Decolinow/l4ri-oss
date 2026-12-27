import { afterEach, describe, expect, it, vi } from 'vitest';
import { fetchHubTicket } from './hubTicket';

const answer = (status: number, body?: unknown) =>
  ({ ok: status >= 200 && status < 300, status, json: async () => body }) as Response;

describe('fetchHubTicket', () => {
  afterEach(() => vi.unstubAllGlobals());

  it('asks for a new ticket on every call, with the session token in the header only', async () => {
    const fetchMock = vi.fn()
      .mockResolvedValueOnce(answer(200, { ticket: 'lhub_1' }))
      .mockResolvedValueOnce(answer(200, { ticket: 'lhub_2' }));
    vi.stubGlobal('fetch', fetchMock);

    await expect(fetchHubTicket('https://api.test', 'session')).resolves.toBe('lhub_1');
    await expect(fetchHubTicket('https://api.test', 'session')).resolves.toBe('lhub_2');
    expect(fetchMock).toHaveBeenCalledWith('https://api.test/api/auth/hub-ticket', {
      method: 'POST',
      headers: { Authorization: 'Bearer session' },
    });
  });

  it('keeps the session token only for a server without the route', async () => {
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(answer(404)));

    await expect(fetchHubTicket('https://api.test', 'session')).resolves.toBe('session');
  });

  it('does not fall back to the session token on any other failure', async () => {
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(answer(401)));

    await expect(fetchHubTicket('https://api.test', 'session')).rejects.toThrow('401');
  });
});
