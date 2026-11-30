import React from 'react';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { beforeEach, expect, test, vi, type Mock } from 'vitest';
import * as signalR from '@microsoft/signalr';
import { useLari } from '../../../dist/hooks/useLari.js';

// A message over the host's absolute limit answers 413 with a message that names the limit; the chat shows that message
// instead of a bare status code.
vi.mock('@microsoft/signalr', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@microsoft/signalr')>();
  return { ...actual, HubConnectionBuilder: vi.fn() };
});

function Harness() {
  const { startRun, error } = useLari('test-token', 'http://localhost:5273');
  return (
    <>
      <span data-testid="error">{error ?? ''}</span>
      <button onClick={() => void startRun({ input: 'x' }, () => {}).catch(() => {})}>Start</button>
    </>
  );
}

beforeEach(() => {
  const connection = {
    state: signalR.HubConnectionState.Disconnected,
    on: vi.fn(),
    onreconnecting: vi.fn(),
    onreconnected: vi.fn(),
    onclose: vi.fn(),
    send: vi.fn().mockResolvedValue(undefined),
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
});

test('startRun shows the host message when the text is over the absolute limit', async () => {
  vi.spyOn(global, 'fetch').mockImplementation(async () => ({
    ok: false,
    status: 413,
    json: async () => ({ code: 'input_too_large', message: 'The message is too large (5,000,001 characters). The limit is 5,000,000 characters.' }),
  } as Response));

  render(<Harness />);
  fireEvent.click(screen.getByRole('button', { name: 'Start' }));

  await waitFor(() => expect(screen.getByTestId('error')).toHaveTextContent('The limit is 5,000,000 characters.'));
});

test('startRun falls back to a plain sentence when a 413 has no body', async () => {
  vi.spyOn(global, 'fetch').mockImplementation(async () => ({
    ok: false,
    status: 413,
    json: async () => { throw new Error('empty'); },
  } as unknown as Response));

  render(<Harness />);
  fireEvent.click(screen.getByRole('button', { name: 'Start' }));

  await waitFor(() => expect(screen.getByTestId('error')).toHaveTextContent('too large to send'));
});
