import { renderHook, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { useRunTrace } from './useRunTrace';

const hub = vi.hoisted(() => ({ factory: null as null | (() => Promise<string>) }));

vi.mock('../services/realtime/signalr', () => ({
  HUB_STATE: { Connected: 'Connected' },
  loadSignalR: async () => ({
    HttpTransportType: { WebSockets: 1 },
    LogLevel: { Warning: 3 },
    HubConnectionBuilder: class {
      withUrl(_url: string, options: { accessTokenFactory: () => Promise<string> }) {
        hub.factory = options.accessTokenFactory;
        return this;
      }
      withAutomaticReconnect() { return this; }
      configureLogging() { return this; }
      build() {
        return {
          state: 'Connected',
          on: () => undefined,
          onreconnecting: () => undefined,
          onreconnected: () => undefined,
          onclose: () => undefined,
          start: async () => undefined,
          stop: async () => undefined,
          invoke: () => new Promise(() => undefined),
        };
      }
    },
  }),
}));

describe('useRunTrace hub connection', () => {
  afterEach(() => vi.unstubAllGlobals());

  it('gives the connection a new ticket each time, not the session token', async () => {
    let issued = 0;
    vi.stubGlobal('fetch', vi.fn(async (url: string) => ({
      ok: true,
      status: 200,
      json: async () => (url.endsWith('/api/auth/hub-ticket') ? { ticket: `lhub_${++issued}` } : []),
    })));

    const { unmount } = renderHook(() => useRunTrace('run-1', 'session', 'https://api.test'));
    await waitFor(() => expect(hub.factory).not.toBeNull());

    await expect(hub.factory!()).resolves.toBe('lhub_1');
    await expect(hub.factory!()).resolves.toBe('lhub_2');
    unmount();
  });
});
