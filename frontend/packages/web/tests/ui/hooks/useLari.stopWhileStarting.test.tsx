import React from 'react';
import { render, waitFor } from '@testing-library/react';
import { expect, test, vi, type Mock } from 'vitest';
import * as signalR from '@microsoft/signalr';
import { useLari } from '../../../dist/hooks/useLari.js';

vi.mock('@microsoft/signalr', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@microsoft/signalr')>();
  return { ...actual, HubConnectionBuilder: vi.fn() };
});

function Harness() {
  useLari('test-token', 'http://localhost:5273');
  return null;
}

test('leaving while the hub still starts stops it only after the start ends', async () => {
  let started = () => {};
  const start = vi.fn(() => new Promise<void>((resolve) => { started = resolve; }));
  const stop = vi.fn(async () => undefined);
  const connection = {
    state: signalR.HubConnectionState.Disconnected,
    on: vi.fn(),
    onreconnecting: vi.fn(),
    onreconnected: vi.fn(),
    onclose: vi.fn(),
    invoke: async () => undefined,
    start,
    stop,
  };
  const builder = {
    withUrl: vi.fn().mockReturnThis(),
    withAutomaticReconnect: vi.fn().mockReturnThis(),
    configureLogging: vi.fn().mockReturnThis(),
    build: vi.fn().mockReturnValue(connection),
  };
  (signalR.HubConnectionBuilder as unknown as Mock).mockImplementation(function () { return builder; });

  const view = render(<Harness />);
  await waitFor(() => expect(start).toHaveBeenCalled());
  view.unmount();
  await new Promise((resolve) => setTimeout(resolve, 10));
  expect(stop).not.toHaveBeenCalled();

  started();
  await waitFor(() => expect(stop).toHaveBeenCalled());
});
