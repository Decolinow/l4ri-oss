import React from 'react';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, expect, test, vi, type Mock } from 'vitest';
import * as signalR from '@microsoft/signalr';
import { AgentRunEventType } from '../../../dist/types/index.js';
import { useLari } from '../../../dist/hooks/useLari.js';

// A failed run must end the chat in a terminal state instead of "Working",
// and the run hub client must keep sending credentials the way the API accepts them.

vi.mock('@microsoft/signalr', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@microsoft/signalr')>();
  return {
    ...actual,
    HubConnectionBuilder: vi.fn(),
  };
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
  return { connection, builder };
}

function FailureHarness({
  onEvent,
  onUnauthorized,
}: {
  onEvent: (event: { type: string; message: string }) => void;
  onUnauthorized?: () => void;
}) {
  const { isRunning, error, startRun } = useLari(
    'test-token',
    'http://localhost:5273',
    onUnauthorized ? { onUnauthorized } : undefined
  );

  return (
    <>
      <span data-testid="state">{isRunning ? 'running' : 'idle'}</span>
      <span data-testid="error">{error ?? 'no-error'}</span>
      <button
        onClick={() => {
          startRun({ agentName: 'assistant', input: 'hello' }, onEvent).catch(() => undefined);
        }}
      >
        Send
      </button>
    </>
  );
}

async function flushHook(unmount: () => void) {
  unmount();
  await act(async () => {
    await new Promise((resolve) => { setTimeout(resolve, 10); });
  });
}

const runCreated = {
  ok: true,
  json: async () => ({ runId: 'run-1', sessionId: 'session-1' }),
} as Response;

test('a RunFailed event ends the run and reaches the chat', async () => {
  const { connection } = mockConnectedSignalR();
  vi.spyOn(global, 'fetch').mockResolvedValue(runCreated);
  const onEvent = vi.fn();

  const { unmount } = render(<FailureHarness onEvent={onEvent} />);
  fireEvent.click(screen.getByRole('button', { name: 'Send' }));
  await waitFor(() => expect(connection.invoke).toHaveBeenCalled());
  expect(screen.getByTestId('state')).toHaveTextContent('running');

  const eventHandler = connection.on.mock.calls
    .find(([eventName]) => eventName === 'OnEvent')?.[1] as ((event: any) => void);
  act(() => {
    eventHandler({ sequence: 1, runId: 'run-1', type: AgentRunEventType.RunStarted, message: 'Run started' });
    eventHandler({ sequence: 2, runId: 'run-1', type: AgentRunEventType.RunFailed, message: 'Module is not enabled.' });
  });

  expect(screen.getByTestId('state')).toHaveTextContent('idle');
  expect(onEvent).toHaveBeenLastCalledWith(
    expect.objectContaining({ type: AgentRunEventType.RunFailed, message: 'Module is not enabled.' })
  );

  await flushHook(unmount);
});

test('events shaped like the in-memory API sends them end the run (RunStarted then RunFailed)', async () => {
  // Payloads captured from the community API with in-memory stores when the OpenRouter module is not
  // enabled for the tenant: root run id equal to the run id, null parent and source ids, a session id.
  const runId = '209a9155-aa91-433d-b3c2-cb95b4760761';
  const wire = (sequence: number, type: string, message: string) => ({
    type,
    message,
    timestamp: '2026-11-24T11:02:06.8081839+00:00',
    eventId: `01a20d38-5ad8-7095-88cb-6ace01c01f${sequence}`,
    schemaVersion: 1,
    runId,
    rootRunId: runId,
    parentRunId: null,
    sourceRunId: null,
    agentName: 'DefaultAgent',
    tenantId: 'default',
    sessionId: '01a20d38-5a8f-7d52-8999-b5a171ef2549',
    sequence,
    data: null,
  });
  const { connection } = mockConnectedSignalR();
  vi.spyOn(global, 'fetch').mockResolvedValue({
    ok: true,
    json: async () => ({ runId, sessionId: '01a20d38-5a8f-7d52-8999-b5a171ef2549' }),
  } as Response);
  const onEvent = vi.fn();

  const { unmount } = render(<FailureHarness onEvent={onEvent} />);
  fireEvent.click(screen.getByRole('button', { name: 'Send' }));
  await waitFor(() => expect(connection.invoke).toHaveBeenCalledWith('SubscribeRun', runId, null));

  const eventHandler = connection.on.mock.calls
    .find(([eventName]) => eventName === 'OnEvent')?.[1] as ((event: any) => void);
  act(() => {
    eventHandler(wire(1, 'RunStarted', "Run started for agent 'DefaultAgent'."));
    eventHandler(wire(2, 'RunFailed', "Module 'openrouter' is not enabled for the current tenant."));
  });

  expect(screen.getByTestId('state')).toHaveTextContent('idle');
  expect(onEvent).toHaveBeenCalledTimes(2);

  await flushHook(unmount);
});

test('a terminal event the live stream missed is recovered from the durable history', async () => {
  const { connection } = mockConnectedSignalR();
  const fetchMock = vi.spyOn(global, 'fetch').mockImplementation(async (input) => {
    if (String(input).includes('/events')) {
      return {
        ok: true,
        json: async () => [
          { sequence: 1, runId: 'run-1', type: AgentRunEventType.RunStarted, message: 'Run started' },
          { sequence: 2, runId: 'run-1', type: AgentRunEventType.RunFailed, message: 'Module is not enabled.' },
        ],
      } as Response;
    }
    return runCreated;
  });
  const onEvent = vi.fn();

  const { unmount } = render(<FailureHarness onEvent={onEvent} />);
  fireEvent.click(screen.getByRole('button', { name: 'Send' }));

  // Reproduced against the community API with in-memory stores: with the connection already open, a run
  // that fails at once sometimes delivers RunStarted only, and SubscribeRun still settles (about 1 in 25
  // runs). The chat then showed "Run started" and "Working" for good. The hub subscription resolves
  // here without delivering the terminal event.
  await waitFor(() => expect(screen.getByTestId('state')).toHaveTextContent('idle'));
  expect(fetchMock).toHaveBeenCalledWith(
    expect.stringContaining('/api/lari/runs/run-1/events'),
    expect.anything()
  );
  expect(onEvent).toHaveBeenCalledWith(
    expect.objectContaining({ type: AgentRunEventType.RunFailed })
  );
  expect(connection.invoke).toHaveBeenCalledWith('SubscribeRun', 'run-1', null);

  await flushHook(unmount);
});

test('a rejected subscription fails the run with a reason instead of staying busy', async () => {
  const { connection } = mockConnectedSignalR();
  connection.invoke.mockRejectedValue(new Error('HubException: Run not found.'));
  vi.spyOn(global, 'fetch').mockImplementation(async (input) => {
    if (String(input).includes('/events')) {
      return { ok: false, status: 404, json: async () => ({}) } as Response;
    }
    return runCreated;
  });
  const onEvent = vi.fn();

  const { unmount } = render(<FailureHarness onEvent={onEvent} />);
  fireEvent.click(screen.getByRole('button', { name: 'Send' }));

  await waitFor(() => expect(screen.getByTestId('state')).toHaveTextContent('idle'));
  expect(onEvent).toHaveBeenCalledWith(
    expect.objectContaining({ type: AgentRunEventType.RunFailed, runId: 'run-1' })
  );
  expect(screen.getByTestId('error')).not.toHaveTextContent('no-error');

  await flushHook(unmount);
});

test('a 401 on run creation reports the expired session', async () => {
  mockConnectedSignalR();
  const fetchSpy = vi.spyOn(global, 'fetch').mockResolvedValue({
    ok: false,
    status: 401,
    headers: new Headers(),
    json: async () => ({}),
  } as Response);
  const onUnauthorized = vi.fn();

  const { unmount } = render(<FailureHarness onEvent={vi.fn()} onUnauthorized={onUnauthorized} />);
  fireEvent.click(screen.getByRole('button', { name: 'Send' }));

  await waitFor(() => expect(onUnauthorized).toHaveBeenCalledTimes(1));
  expect(screen.getByTestId('state')).toHaveTextContent('idle');
  // The request is not repeated by itself, so an expired session cannot open a second conversation.
  expect(fetchSpy.mock.calls.filter(([url]) => String(url).endsWith('/api/lari/Runs'))).toHaveLength(1);

  await flushHook(unmount);
});

test('the run hub client sends the bearer token and no credentialed requests', async () => {
  const { builder } = mockConnectedSignalR();
  vi.spyOn(global, 'fetch').mockResolvedValue(runCreated);

  const { unmount } = render(<FailureHarness onEvent={vi.fn()} />);
  await waitFor(() => expect(builder.withUrl).toHaveBeenCalled());

  const [url, options] = builder.withUrl.mock.calls[0];
  expect(url).toBe('http://localhost:5273/hubs/lari/runs');
  // The API's hub CORS policy is not credentialed. A credentialed negotiate request makes the browser
  // reject the response, which a clean machine run saw as a permanent "Disconnected" chat.
  expect(options.withCredentials).toBe(false);
  // The token never goes to the hub: the factory asks for a one-use ticket (useRunTrace.ticket.test.ts).
  expect(typeof options.accessTokenFactory).toBe('function');
  // WebSockets only and no negotiate request, so the connection needs no session affinity behind several replicas.
  expect(options.skipNegotiation).toBe(true);
  expect(options.transport).toBe(signalR.HttpTransportType.WebSockets);

  await flushHook(unmount);
});
