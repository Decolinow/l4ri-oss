import React from 'react';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, expect, test, vi, type Mock } from 'vitest';
import * as signalR from '@microsoft/signalr';
import { useLari } from '../../../dist/hooks/useLari.js';

// A host can add headers to the request that starts a run (for example the active brand and channel), and
// cannot replace the ones the package owns.

vi.mock('@microsoft/signalr', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@microsoft/signalr')>();
  return { ...actual, HubConnectionBuilder: vi.fn() };
});

afterEach(() => {
  vi.restoreAllMocks();
});

function mockConnectedSignalR() {
  const connection = {
    state: signalR.HubConnectionState.Connected,
    on: vi.fn(),
    onreconnecting: vi.fn(),
    onreconnected: vi.fn(),
    onclose: vi.fn(),
    invoke: vi.fn().mockResolvedValue(undefined),
    start: vi.fn(async () => { connection.state = signalR.HubConnectionState.Connected; }),
    stop: vi.fn(async () => { connection.state = signalR.HubConnectionState.Disconnected; }),
  };
  const builder = {
    withUrl: vi.fn().mockReturnThis(),
    withAutomaticReconnect: vi.fn().mockReturnThis(),
    configureLogging: vi.fn().mockReturnThis(),
    build: vi.fn().mockReturnValue(connection),
  };
  (signalR.HubConnectionBuilder as unknown as Mock).mockImplementation(function () { return builder; });
}

function Harness({ options }: { options?: Parameters<typeof useLari>[2] }) {
  const { startRun } = useLari('test-token', 'http://localhost:5273', options);
  return <button onClick={() => { startRun({ agentName: 'assistant', input: 'hello' }, () => undefined).catch(() => undefined); }}>Send</button>;
}

const created = { ok: true, json: async () => ({ runId: 'run-1', sessionId: 'session-1' }) } as Response;

const runRequest = (fetchMock: Mock) => fetchMock.mock.calls.find(([url]) => String(url).endsWith('/api/lari/Runs'));

async function send() {
  fireEvent.click(screen.getByRole('button', { name: 'Send' }));
  await waitFor(() => expect(true).toBe(true));
  await act(async () => { await new Promise((resolve) => { setTimeout(resolve, 20); }); });
}

test('sends the headers of getRunHeaders with the run request, read when the run starts', async () => {
  mockConnectedSignalR();
  const fetchMock = vi.spyOn(global, 'fetch').mockResolvedValue(created) as unknown as Mock;
  let brand = 'brand-1';
  const getRunHeaders = vi.fn(() => ({ 'X-Lari-Brand-Id': brand, 'X-Lari-Channel-Id': 'channel-9' }));
  render(<Harness options={{ getRunHeaders }} />);

  brand = 'brand-2';
  await send();

  const [, init] = runRequest(fetchMock)!;
  expect((init as RequestInit).headers).toMatchObject({ 'X-Lari-Brand-Id': 'brand-2', 'X-Lari-Channel-Id': 'channel-9' });
});

test('the package keeps its own Authorization and Content-Type; the host cannot replace them', async () => {
  mockConnectedSignalR();
  const fetchMock = vi.spyOn(global, 'fetch').mockResolvedValue(created) as unknown as Mock;
  render(<Harness options={{ getRunHeaders: () => ({ Authorization: 'Bearer stolen', 'Content-Type': 'text/plain', 'X-Extra': '1' }) }} />);

  await send();

  const headers = (runRequest(fetchMock)![1] as RequestInit).headers as Record<string, string>;
  expect(headers.Authorization).toBe('Bearer test-token');
  expect(headers['Content-Type']).toBe('application/json');
  expect(headers['X-Extra']).toBe('1');
});

test('accepts a promise, and a failing hook does not stop the run from starting', async () => {
  mockConnectedSignalR();
  const fetchMock = vi.spyOn(global, 'fetch').mockResolvedValue(created) as unknown as Mock;
  const { rerender } = render(<Harness options={{ getRunHeaders: async () => ({ 'X-Lari-Brand-Id': 'async-brand' }) }} />);
  await send();
  expect(((runRequest(fetchMock)![1] as RequestInit).headers as Record<string, string>)['X-Lari-Brand-Id']).toBe('async-brand');

  fetchMock.mockClear();
  rerender(<Harness options={{ getRunHeaders: () => { throw new Error('no brand'); } }} />);
  await send();
  const headers = (runRequest(fetchMock)![1] as RequestInit).headers as Record<string, string>;
  expect(headers.Authorization).toBe('Bearer test-token');
  expect(headers['X-Lari-Brand-Id']).toBeUndefined();
});

test('without the option the headers are exactly the two the package always sent', async () => {
  mockConnectedSignalR();
  const fetchMock = vi.spyOn(global, 'fetch').mockResolvedValue(created) as unknown as Mock;
  render(<Harness />);
  await send();
  expect((runRequest(fetchMock)![1] as RequestInit).headers).toEqual({ 'Content-Type': 'application/json', Authorization: 'Bearer test-token' });
});
