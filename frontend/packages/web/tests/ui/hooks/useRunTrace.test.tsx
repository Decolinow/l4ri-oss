import React from 'react';
import { act, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, expect, test, vi, type Mock } from 'vitest';
import * as signalR from '@microsoft/signalr';
import { useRunTrace } from '../../../dist/hooks/useRunTrace.js';
import { AgentRunEventType } from '../../../dist/types/index.js';

vi.mock('@microsoft/signalr', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@microsoft/signalr')>();
  return {
    ...actual,
    HubConnectionBuilder: vi.fn(),
  };
});

const mockFetch = vi.fn();

beforeEach(() => {
  mockFetch.mockReset();
  mockFetch.mockResolvedValue({ ok: true, json: async () => [] });
  vi.stubGlobal('fetch', mockFetch);
});

afterEach(() => {
  vi.unstubAllGlobals();
});

function mockConnection() {
  let onEventHandler: ((event: unknown) => void) | null = null;
  const connection = {
    state: signalR.HubConnectionState.Disconnected,
    on: vi.fn((eventName: string, handler: (event: unknown) => void) => {
      if (eventName === 'OnEvent') onEventHandler = handler;
    }),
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
    emit: (event: unknown) => onEventHandler?.(event),
  };
  const builder = {
    withUrl: vi.fn().mockReturnThis(),
    withAutomaticReconnect: vi.fn().mockReturnThis(),
    configureLogging: vi.fn().mockReturnThis(),
    build: vi.fn().mockReturnValue(connection),
  };
  (signalR.HubConnectionBuilder as unknown as Mock).mockImplementation(function () { return builder; });
  return connection;
}

function Harness({ runId }: { runId: string }) {
  const { trace, status, error, isTerminal } = useRunTrace(runId, 'test-token', 'http://localhost:5273');
  return (
    <>
      <span data-testid="status">{status}</span>
      <span data-testid="error">{error ?? ''}</span>
      <span data-testid="trace-state">{trace.state}</span>
      <span data-testid="terminal">{String(isTerminal)}</span>
      <span data-testid="step-count">{trace.steps.length}</span>
      <ul>
        {trace.steps.map((step) => (
          <li key={step.id}>{step.title}</li>
        ))}
      </ul>
    </>
  );
}

test('subscribes with a null afterSequence to replay the full run history', async () => {
  const connection = mockConnection();
  render(<Harness runId="run-1" />);

  await waitFor(() => expect(connection.invoke).toHaveBeenCalledWith('SubscribeRun', 'run-1', null));
});

test('connects with WebSockets only and no negotiate request, so no session affinity is needed behind replicas', async () => {
  const connection = mockConnection();
  render(<Harness runId="run-1" />);

  await waitFor(() => expect(connection.start).toHaveBeenCalled());
  const builder = (signalR.HubConnectionBuilder as unknown as Mock).mock.results[0].value as { withUrl: Mock };
  const [url, options] = builder.withUrl.mock.calls[0];
  expect(url).toBe('http://localhost:5273/hubs/lari/runs');
  expect(options.skipNegotiation).toBe(true);
  expect(options.transport).toBe(signalR.HttpTransportType.WebSockets);
  // The token never goes to the hub: the factory asks for a one-use ticket (useRunTrace.ticket.test.ts).
  expect(typeof options.accessTokenFactory).toBe('function');
});

test('loads the durable event history and subscribes after its last sequence', async () => {
  const connection = mockConnection();
  mockFetch.mockResolvedValueOnce({
    ok: true,
    json: async () => [{
      type: AgentRunEventType.RunStarted,
      message: 'started',
      timestamp: '2026-01-01T00:00:00Z',
      sequence: 4,
      runId: 'run-1',
      tenantId: 'default',
    }],
  });
  render(<Harness runId="run-1" />);

  await waitFor(() => expect(connection.invoke).toHaveBeenCalledWith('SubscribeRun', 'run-1', 4));
  expect(mockFetch).toHaveBeenCalledWith(
    'http://localhost:5273/api/lari/runs/run-1/events?afterSequence=0',
    { headers: { Authorization: 'Bearer test-token' } },
  );
  expect(screen.getByTestId('step-count')).toHaveTextContent('1');
});

test('renders a completed durable trace without opening a live SignalR connection', async () => {
  mockFetch.mockResolvedValueOnce({
    ok: true,
    json: async () => [
      {
        type: AgentRunEventType.RunStarted,
        message: 'started',
        timestamp: '2026-01-01T00:00:00Z',
        sequence: 1,
        runId: 'run-1',
        tenantId: 'default',
      },
      {
        type: AgentRunEventType.RunCompleted,
        message: 'completed',
        timestamp: '2026-01-01T00:00:01Z',
        sequence: 2,
        runId: 'run-1',
        tenantId: 'default',
      },
    ],
  });
  const connection = mockConnection();
  render(<Harness runId="run-1" />);

  await waitFor(() => expect(screen.getByTestId('status')).toHaveTextContent('done'));
  expect(screen.getByTestId('step-count')).toHaveTextContent('2');
  expect(connection.start).not.toHaveBeenCalled();
});

test('shows a useful error when durable history is unavailable', async () => {
  mockFetch.mockResolvedValueOnce({ ok: false, status: 503 });
  render(<Harness runId="run-1" />);

  await waitFor(() => expect(screen.getByTestId('status')).toHaveTextContent('error'));
  expect(screen.getByTestId('error')).toHaveTextContent('Could not load the run trace (503).');
});

test('projects incoming events into the trace timeline in order', async () => {
  const connection = mockConnection();
  render(<Harness runId="run-1" />);
  await waitFor(() => expect(connection.invoke).toHaveBeenCalled());

  act(() => {
    connection.emit({
      type: AgentRunEventType.RunCreated,
      message: '',
      timestamp: '2026-01-01T00:00:00Z',
      sequence: 1,
      runId: 'run-1',
      tenantId: 'default',
    });
    connection.emit({
      type: AgentRunEventType.RunCompleted,
      message: '',
      timestamp: '2026-01-01T00:00:01Z',
      sequence: 2,
      runId: 'run-1',
      tenantId: 'default',
    });
  });

  await waitFor(() => expect(screen.getByTestId('step-count')).toHaveTextContent('2'));
});

test('a reconnect that re-delivers the same events does not duplicate steps', async () => {
  const connection = mockConnection();
  render(<Harness runId="run-1" />);
  await waitFor(() => expect(connection.invoke).toHaveBeenCalled());

  const event = {
    type: AgentRunEventType.RunStarted,
    message: '',
    timestamp: '2026-01-01T00:00:00Z',
    sequence: 1,
    runId: 'run-1',
    tenantId: 'default',
  };

  act(() => {
    connection.emit(event);
    // Simulated replay redelivery of the same event (e.g. a reconnect that
    // resubscribes without an afterSequence).
    connection.emit(event);
  });

  await waitFor(() => expect(screen.getByTestId('step-count')).toHaveTextContent('1'));
});

test('does nothing when runId or accessToken is missing', () => {
  mockConnection();
  function EmptyHarness() {
    const { trace, status } = useRunTrace(null, 'test-token');
    return <span data-testid="status">{status}-{trace.steps.length}</span>;
  }
  render(<EmptyHarness />);
  expect(screen.getByTestId('status')).toHaveTextContent('idle-0');
});

test('a completed run is never downgraded to an error when SubscribeRun resolves right after the terminal event', async () => {
  const connection = mockConnection();
  let resolveInvoke: () => void = () => undefined;
  connection.invoke.mockImplementation(() => new Promise<void>((resolve) => { resolveInvoke = resolve; }));
  render(<Harness runId="run-1" />);
  await waitFor(() => expect(connection.invoke).toHaveBeenCalled());

  // Replay finishes and the hub call resolves in the same tick, before React
  // had a chance to flush any state update.
  await act(async () => {
    connection.emit({
      type: AgentRunEventType.RunCreated,
      message: '',
      timestamp: '2026-01-01T00:00:00Z',
      sequence: 1,
      runId: 'run-1',
      tenantId: 'default',
    });
    connection.emit({
      type: AgentRunEventType.RunCompleted,
      message: '',
      timestamp: '2026-01-01T00:00:01Z',
      sequence: 2,
      runId: 'run-1',
      tenantId: 'default',
    });
    resolveInvoke();
    await Promise.resolve();
  });

  await waitFor(() => expect(screen.getByTestId('step-count')).toHaveTextContent('2'));
  expect(screen.getByTestId('status')).toHaveTextContent('done');
  expect(screen.getByTestId('error')).toBeEmptyDOMElement();
});

test('a successful subscription with no terminal event marks the trace finished', async () => {
  const connection = mockConnection();
  let resolveInvoke: (result?: unknown) => void = () => undefined;
  connection.invoke.mockImplementation(() => new Promise<unknown>((resolve) => { resolveInvoke = resolve; }));
  render(<Harness runId="run-1" />);
  await waitFor(() => expect(connection.invoke).toHaveBeenCalled());

  await act(async () => {
    connection.emit({
      type: AgentRunEventType.RunStarted,
      message: '',
      timestamp: '2026-01-01T00:00:00Z',
      sequence: 1,
      runId: 'run-1',
      tenantId: 'default',
    });
    resolveInvoke();
  });

  await waitFor(() => expect(screen.getByTestId('status')).toHaveTextContent('done'));
  expect(screen.getByTestId('trace-state')).toHaveTextContent('finished');
  expect(screen.getByTestId('terminal')).toHaveTextContent('true');
  expect(screen.getByTestId('error')).toBeEmptyDOMElement();
});

test('uses a terminal state returned by the hub when its durable event is missing', async () => {
  const connection = mockConnection();
  let resolveInvoke: (result?: unknown) => void = () => undefined;
  connection.invoke.mockImplementation(() => new Promise<unknown>((resolve) => { resolveInvoke = resolve; }));
  render(<Harness runId="run-1" />);
  await waitFor(() => expect(connection.invoke).toHaveBeenCalled());

  await act(async () => {
    resolveInvoke('Failed');
    await Promise.resolve();
  });

  await waitFor(() => expect(screen.getByTestId('trace-state')).toHaveTextContent('failed'));
  expect(screen.getByTestId('status')).toHaveTextContent('done');
  expect(screen.getByTestId('error')).toBeEmptyDOMElement();
});

test('a rejected subscription still reports an error', async () => {
  const connection = mockConnection();
  connection.invoke.mockRejectedValue(new Error('hub failed'));
  render(<Harness runId="run-1" />);

  await waitFor(() => expect(screen.getByTestId('status')).toHaveTextContent('error'));
  expect(screen.getByTestId('error')).toHaveTextContent('Could not subscribe to the run trace.');
});

test('keeps the trace when the effect runs twice (React StrictMode in the Vite dev server)', async () => {
  // StrictMode mounts, cleans up and mounts again, so two history requests are in flight and
  // the first one is stale. The stale response must not mark its events as seen: that left
  // the live request with nothing to project and the page showed "No events recorded".
  mockConnection();
  const events = [
    {
      type: AgentRunEventType.RunStarted, message: 'started', timestamp: '2026-01-01T00:00:00Z',
      sequence: 1, runId: 'run-1', tenantId: 'default', eventId: 'e-1',
    },
    {
      type: AgentRunEventType.RunCompleted, message: 'completed', timestamp: '2026-01-01T00:00:01Z',
      sequence: 2, runId: 'run-1', tenantId: 'default', eventId: 'e-2',
    },
  ];
  mockFetch.mockImplementation(async () => ({ ok: true, json: async () => events }));

  render(<React.StrictMode><Harness runId="run-1" /></React.StrictMode>);

  await waitFor(() => expect(screen.getByTestId('status')).toHaveTextContent('done'));
  expect(mockFetch).toHaveBeenCalledTimes(2);
  expect(screen.getByTestId('step-count')).toHaveTextContent('2');
});
