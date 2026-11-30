import React from 'react';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { beforeEach, expect, test, vi, type Mock } from 'vitest';
import * as signalR from '@microsoft/signalr';
import { useLari } from '../../../dist/hooks/useLari.js';

// Isolated from useLari.test.tsx on purpose: that file's StrictMode test
// schedules a real `window.setTimeout(0)` hub-connection cleanup on unmount,
// which raced into this suite when both lived in one file/render cycle. All
// three scenarios below share a single mount, calling cancelRun directly
// multiple times, specifically to avoid repeated mount/unmount churn of
// useLari's own (unrelated) SignalR connection side effect.
vi.mock('@microsoft/signalr', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@microsoft/signalr')>();
  return {
    ...actual,
    HubConnectionBuilder: vi.fn(),
  };
});

function CancelHarness() {
  const [result, setResult] = React.useState('none');
  const { cancelRun } = useLari('test-token', 'http://localhost:5273');

  const attempt = async (runId: string) => {
    try {
      await cancelRun(runId);
      setResult('ok');
    } catch (cancelError) {
      setResult(cancelError instanceof Error ? cancelError.message : 'failed');
    }
  };

  return (
    <>
      <span data-testid="cancel-result">{result}</span>
      <button onClick={() => attempt('run-ok')}>Cancel ok</button>
      <button onClick={() => attempt('run-409')}>Cancel 409</button>
      <button onClick={() => attempt('run-404')}>Cancel 404</button>
    </>
  );
}

beforeEach(() => {
  // cancelRun itself is a plain fetch call, independent of the SignalR hub —
  // but useLari always tries to open a hub connection as soon as an
  // accessToken is present, regardless of which feature is under test. Give
  // it a harmless, working mock connection so that side effect doesn't throw.
  const connection = {
    state: signalR.HubConnectionState.Disconnected,
    on: vi.fn(),
    onreconnecting: vi.fn(),
    onreconnected: vi.fn(),
    onclose: vi.fn(),
    send: vi.fn().mockResolvedValue(undefined),
    start: vi.fn(async () => {
      connection.state = signalR.HubConnectionState.Connected;
    }),
    stop: vi.fn(async () => {
      connection.state = signalR.HubConnectionState.Disconnected;
    }),
  };
  const builder = {
    withUrl: vi.fn().mockReturnThis(),
    withAutomaticReconnect: vi.fn().mockReturnThis(),
    configureLogging: vi.fn().mockReturnThis(),
    build: vi.fn().mockReturnValue(connection),
  };
  (signalR.HubConnectionBuilder as unknown as Mock)
    .mockImplementation(function () { return builder; });
});

test('cancelRun posts to the cancel endpoint; treats 409 as a no-op; surfaces other failures', async () => {
  const fetchMock = vi.spyOn(global, 'fetch').mockImplementation(
    async (input: RequestInfo | URL) => {
      const url = typeof input === 'string' ? input : input.toString();
      if (url.includes('run-ok')) return { ok: true } as Response;
      if (url.includes('run-409')) return { ok: false, status: 409 } as Response;
      if (url.includes('run-404')) return { ok: false, status: 404 } as Response;
      throw new Error(`Unexpected fetch call: ${url}`);
    }
  );

  render(<CancelHarness />);

  fireEvent.click(screen.getByRole('button', { name: 'Cancel ok' }));
  await waitFor(() => expect(screen.getByTestId('cancel-result')).toHaveTextContent('ok'));
  expect(fetchMock).toHaveBeenCalledWith(
    'http://localhost:5273/api/lari/runs/run-ok/cancel',
    { method: 'POST', headers: { Authorization: 'Bearer test-token' } }
  );

  fireEvent.click(screen.getByRole('button', { name: 'Cancel 409' }));
  await waitFor(() => expect(fetchMock).toHaveBeenCalledWith(
    'http://localhost:5273/api/lari/runs/run-409/cancel',
    { method: 'POST', headers: { Authorization: 'Bearer test-token' } }
  ));
  // A 409 (already terminal) must not be surfaced as an error.
  expect(screen.getByTestId('cancel-result')).toHaveTextContent('ok');

  fireEvent.click(screen.getByRole('button', { name: 'Cancel 404' }));
  await waitFor(() => expect(screen.getByTestId('cancel-result'))
    .toHaveTextContent('Could not cancel the run.'));
});
