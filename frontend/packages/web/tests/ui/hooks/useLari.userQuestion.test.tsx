import React from 'react';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { beforeEach, expect, test, vi, type Mock } from 'vitest';
import * as signalR from '@microsoft/signalr';
import { useLari } from '../../../dist/hooks/useLari.js';

vi.mock('@microsoft/signalr', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@microsoft/signalr')>();
  return { ...actual, HubConnectionBuilder: vi.fn() };
});

const invoked: unknown[][] = [];
let stopped = 0;

function Harness() {
  const [result, setResult] = React.useState('none');
  const { respondToQuestion, resetRunState, isRunning } = useLari('test-token', 'http://localhost:5273');
  const respond = async (skip: boolean) => {
    try {
      await respondToQuestion('child-1', 'ask-1', skip ? null : [{ selected: ['A'], other: null }],
        skip ? undefined : { runId: 'run-1', afterSequence: 7, onEvent: () => undefined });
      setResult('ok');
    } catch (responseError) {
      setResult((responseError as Error).message);
    }
  };
  return (
    <>
      <span data-testid="result">{result}</span>
      <span data-testid="running">{String(isRunning)}</span>
      <button onClick={() => respond(false)}>Answer</button>
      <button onClick={() => respond(true)}>Skip</button>
      <button onClick={resetRunState}>Leave</button>
    </>
  );
}

beforeEach(() => {
  invoked.length = 0;
  stopped = 0;
  const connection = {
    state: signalR.HubConnectionState.Disconnected,
    on: vi.fn(),
    onreconnecting: vi.fn(),
    onreconnected: vi.fn(),
    onclose: vi.fn(),
    invoke: (...args: unknown[]) => { invoked.push(args); return new Promise<void>(() => undefined); },
    start: async () => { connection.state = signalR.HubConnectionState.Connected; },
    stop: async () => { stopped += 1; connection.state = signalR.HubConnectionState.Disconnected; },
  };
  const builder = {
    withUrl: vi.fn().mockReturnThis(),
    withAutomaticReconnect: vi.fn().mockReturnThis(),
    configureLogging: vi.fn().mockReturnThis(),
    build: vi.fn().mockReturnValue(connection),
  };
  (signalR.HubConnectionBuilder as unknown as Mock).mockImplementation(function () { return builder; });
});

test('answers on the asking run and follows the root run from the question on', async () => {
  const fetchMock = vi.spyOn(global, 'fetch').mockResolvedValue({ ok: true } as Response);
  render(<Harness />);

  fireEvent.click(screen.getByRole('button', { name: 'Answer' }));

  await waitFor(() => expect(screen.getByTestId('result')).toHaveTextContent('ok'));
  expect(invoked).toContainEqual(['SubscribeRun', 'run-1', 7]);
  expect(screen.getByTestId('running')).toHaveTextContent('true');
  expect(fetchMock).toHaveBeenCalledWith('http://localhost:5273/api/lari/runs/child-1/questions/ask-1/answer', {
    method: 'POST',
    headers: { Authorization: 'Bearer test-token', 'Content-Type': 'application/json' },
    body: JSON.stringify({ answers: [{ selected: ['A'], other: null }] }),
  });
});

test('dismisses with no body and reports a question that is no longer waiting', async () => {
  const fetchMock = vi.spyOn(global, 'fetch').mockResolvedValue({ ok: false, status: 409 } as Response);
  render(<Harness />);

  fireEvent.click(screen.getByRole('button', { name: 'Skip' }));

  await waitFor(() => expect(screen.getByTestId('result')).toHaveTextContent('no longer waiting'));
  expect(fetchMock).toHaveBeenCalledWith('http://localhost:5273/api/lari/runs/child-1/questions/ask-1/dismiss', {
    method: 'POST',
    headers: { Authorization: 'Bearer test-token' },
  });
});

test('leaving a run that is still followed drops its connection, so the next run is not queued behind it', async () => {
  vi.spyOn(global, 'fetch').mockResolvedValue({ ok: true } as Response);
  render(<Harness />);
  fireEvent.click(screen.getByRole('button', { name: 'Answer' }));
  await waitFor(() => expect(screen.getByTestId('result')).toHaveTextContent('ok'));
  expect(stopped).toBe(0);

  fireEvent.click(screen.getByRole('button', { name: 'Leave' }));

  expect(stopped).toBe(1);
});
