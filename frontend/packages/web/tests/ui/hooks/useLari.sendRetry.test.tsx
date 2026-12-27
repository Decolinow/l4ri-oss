import React from 'react';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, expect, test, vi, type Mock } from 'vitest';
import * as signalR from '@microsoft/signalr';
import { useLari } from '../../../dist/hooks/useLari.js';

vi.mock('@microsoft/signalr', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@microsoft/signalr')>();
  return { ...actual, HubConnectionBuilder: vi.fn() };
});

afterEach(() => {
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
});

/** A hub whose first `failures` starts fail, as when the server is too busy to answer the WebSocket. */
function mockHub(failures: number) {
  let starts = 0;
  (signalR.HubConnectionBuilder as unknown as Mock).mockImplementation(function () {
    const connection = {
      state: signalR.HubConnectionState.Disconnected,
      on: vi.fn(),
      onreconnecting: vi.fn(),
      onreconnected: vi.fn(),
      onclose: vi.fn(),
      invoke: vi.fn(() => new Promise(() => undefined)),
      start: vi.fn(async () => {
        starts += 1;
        if (starts <= failures) throw new Error('Failed to start the connection: WebSocket failed to connect.');
        connection.state = signalR.HubConnectionState.Connected;
      }),
      stop: vi.fn(async () => undefined),
    };
    return { withUrl: vi.fn().mockReturnThis(), withAutomaticReconnect: vi.fn().mockReturnThis(), configureLogging: vi.fn().mockReturnThis(), build: () => connection };
  });
}

function Harness() {
  const { error, startRun } = useLari('test-token', 'http://localhost:5273');
  return (
    <>
      <span data-testid="error">{error ?? 'no-error'}</span>
      <button onClick={() => { startRun({ agentName: 'a', input: 'hello' }, () => undefined).catch(() => undefined); }}>Send</button>
    </>
  );
}

test('a send waits for the connection to come back and posts the message once', async () => {
  mockHub(2);
  const fetchMock = vi.fn(async () => new Response(JSON.stringify({ runId: 'run-1', sessionId: 's-1' }), { status: 202 }));
  vi.stubGlobal('fetch', fetchMock);
  render(<Harness />);

  fireEvent.click(screen.getByText('Send'));

  await waitFor(() => expect(fetchMock).toHaveBeenCalledTimes(1), { timeout: 8_000 });
  expect(screen.getByTestId('error').textContent).toBe('no-error');
}, 10_000);

test('when the connection never opens nothing is posted and the reason is plain words', async () => {
  mockHub(Number.MAX_SAFE_INTEGER);
  const fetchMock = vi.fn();
  vi.stubGlobal('fetch', fetchMock);
  render(<Harness />);

  fireEvent.click(screen.getByText('Send'));

  await waitFor(() => expect(screen.getByTestId('error').textContent).toContain('your message was not sent'), { timeout: 8_000 });
  expect(fetchMock).not.toHaveBeenCalled();
}, 10_000);
