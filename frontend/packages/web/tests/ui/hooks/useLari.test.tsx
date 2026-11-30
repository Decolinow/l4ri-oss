import React, { StrictMode } from 'react';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { expect, test, vi, type Mock } from 'vitest';
import * as signalR from '@microsoft/signalr';
import { AgentRunEventType } from '../../../dist/types/index.js';
import { useLari } from '../../../dist/hooks/useLari.js';

vi.mock('@microsoft/signalr', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@microsoft/signalr')>();
  return {
    ...actual,
    HubConnectionBuilder: vi.fn(),
  };
});

function deferred<T>() {
  let resolve!: (value: T | PromiseLike<T>) => void;
  let reject!: (reason?: unknown) => void;
  const promise = new Promise<T>((resolvePromise, rejectPromise) => {
    resolve = resolvePromise;
    reject = rejectPromise;
  });
  return { promise, resolve, reject };
}

function Harness() {
  const { connectionStatus, startRun } = useLari(
    'test-token',
    'http://localhost:5273'
  );

  return (
    <>
      <span>{connectionStatus}</span>
      <button
        onClick={() => {
          void startRun(
            { agentName: 'assistant', input: 'hello' },
            () => undefined
          );
        }}
      >
        Send
      </button>
    </>
  );
}

function ThrottleHarness() {
  const { runsThrottledUntil, startRun } = useLari(
    'test-token',
    'http://localhost:5273'
  );

  return (
    <>
      <span>{runsThrottledUntil ? runsThrottledUntil.toISOString() : 'not-throttled'}</span>
      <button
        onClick={() => {
          startRun({ agentName: 'assistant', input: 'hello' }, () => undefined)
            .catch(() => undefined);
        }}
      >
        Send
      </button>
    </>
  );
}

function RunStateHarness() {
  const { isRunning, startRun } = useLari(
    'test-token',
    'http://localhost:5273'
  );

  return (
    <>
      <span>{isRunning ? 'running' : 'idle'}</span>
      <button
        onClick={() => {
          void startRun(
            { agentName: 'assistant', input: 'hello' },
            () => undefined
          );
        }}
      >
        Send
      </button>
    </>
  );
}

function ApprovalHarness() {
  const { approveTool } = useLari(
    'test-token',
    'http://localhost:5273'
  );

  return (
    <>
      <button onClick={() => void approveTool('run-approval', 'call-1', true)}>
        Authorize
      </button>
      <button onClick={() => void approveTool('run-approval', 'call-1', false)}>
        Decline
      </button>
    </>
  );
}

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
  return connection;
}

test('keeps one negotiation alive in StrictMode and waits before starting a run', async () => {
  const negotiation = deferred<void>();
  const connection = {
    state: signalR.HubConnectionState.Disconnected,
    on: vi.fn(),
    onreconnecting: vi.fn(),
    onreconnected: vi.fn(),
    onclose: vi.fn(),
    invoke: vi.fn().mockResolvedValue(undefined),
    start: vi.fn(async () => {
      connection.state = signalR.HubConnectionState.Connecting;
      await negotiation.promise;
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
  const fetchMock = vi.spyOn(global, 'fetch').mockResolvedValue({
    ok: true,
    json: async () => ({
      runId: '019fa153-33ce-7f3e-8990-ee92c4f17c1f',
      sessionId: '019fa153-33ce-7f3e-8990-ee92c4f17c20',
    }),
  } as Response);

  const { unmount } = render(
    <StrictMode>
      <Harness />
    </StrictMode>
  );

  await waitFor(() => expect(connection.start).toHaveBeenCalledTimes(1));
  expect(connection.stop).not.toHaveBeenCalled();

  fireEvent.click(screen.getByRole('button', { name: 'Send' }));
  expect(fetchMock).not.toHaveBeenCalled();

  await act(async () => {
    negotiation.resolve();
    await negotiation.promise;
  });

  await waitFor(() => expect(
    fetchMock.mock.calls.filter(([url]) => String(url).endsWith('/api/lari/Runs'))
  ).toHaveLength(1));
  expect(await screen.findByText('connected')).toBeInTheDocument();
  expect(connection.invoke).toHaveBeenCalledWith(
    'SubscribeRun',
    '019fa153-33ce-7f3e-8990-ee92c4f17c1f',
    null
  );

  // Unmount and flush the hook's delayed cleanup (setTimeout(...,0)) within
  // this test instead of leaking a pending connection.stop() call into
  // whichever test runs next.
  unmount();
  await act(async () => {
    await new Promise((resolve) => { setTimeout(resolve, 10); });
  });
});

test('FE-2.3: a 429 on run creation sets runsThrottledUntil from Retry-After', async () => {
  mockConnectedSignalR();
  vi.spyOn(global, 'fetch').mockResolvedValue({
    ok: false,
    status: 429,
    headers: new Headers({ 'Retry-After': '45' }),
    json: async () => ({}),
  } as Response);

  const { unmount } = render(<ThrottleHarness />);

  expect(screen.getByText('not-throttled')).toBeInTheDocument();

  const before = Date.now();
  fireEvent.click(screen.getByRole('button', { name: 'Send' }));

  await waitFor(() => expect(screen.queryByText('not-throttled')).not.toBeInTheDocument());
  const throttledUntil = new Date(screen.getByText(/\d{4}-\d{2}-\d{2}T/).textContent!);
  expect(throttledUntil.getTime()).toBeGreaterThanOrEqual(before + 44_000);

  unmount();
  await act(async () => {
    await new Promise((resolve) => { setTimeout(resolve, 10); });
  });
});

test('a successful run creation clears a prior runsThrottledUntil', async () => {
  mockConnectedSignalR();
  const fetchMock = vi.spyOn(global, 'fetch');
  fetchMock.mockResolvedValueOnce({
    ok: false,
    status: 429,
    headers: new Headers({ 'Retry-After': '45' }),
    json: async () => ({}),
  } as Response);
  fetchMock.mockResolvedValueOnce({
    ok: true,
    json: async () => ({ runId: 'run-1', sessionId: 'session-1' }),
  } as Response);

  const { unmount } = render(<ThrottleHarness />);

  fireEvent.click(screen.getByRole('button', { name: 'Send' }));
  await waitFor(() => expect(screen.queryByText('not-throttled')).not.toBeInTheDocument());

  fireEvent.click(screen.getByRole('button', { name: 'Send' }));
  await waitFor(() => expect(screen.getByText('not-throttled')).toBeInTheDocument());

  unmount();
  await act(async () => {
    await new Promise((resolve) => { setTimeout(resolve, 10); });
  });
});

test('ends the active run when ContextLimitExceeded arrives', async () => {
  const connection = mockConnectedSignalR();
  vi.spyOn(global, 'fetch').mockResolvedValue({
    ok: true,
    json: async () => ({ runId: 'run-1', sessionId: 'session-1' }),
  } as Response);

  const { unmount } = render(<RunStateHarness />);
  fireEvent.click(screen.getByRole('button', { name: 'Send' }));

  await waitFor(() => expect(screen.getByText('running')).toBeInTheDocument());
  await waitFor(() => expect(connection.invoke).toHaveBeenCalledWith(
    'SubscribeRun',
    'run-1',
    null
  ));

  const eventHandler = connection.on.mock.calls
    .find(([eventName]) => eventName === 'OnEvent')?.[1] as ((event: any) => void);
  act(() => {
    eventHandler({
      sequence: 1,
      runId: 'run-1',
      type: AgentRunEventType.ContextLimitExceeded,
      message: 'The model context limit was exceeded.',
    });
  });

  expect(screen.getByText('idle')).toBeInTheDocument();

  unmount();
  await act(async () => {
    await new Promise((resolve) => { setTimeout(resolve, 10); });
  });
});

test.each([
  [true, 'approve'],
  [false, 'reject'],
])('records an %s decision and relies on the backend continuation', async (approved, action) => {
  const connection = mockConnectedSignalR();
  const fetchMock = vi.spyOn(global, 'fetch').mockResolvedValue({
    ok: true,
    json: async () => ({}),
  } as Response);

  const { unmount } = render(<ApprovalHarness />);
  fireEvent.click(screen.getByRole('button', { name: approved ? 'Authorize' : 'Decline' }));

  await waitFor(() => expect(fetchMock).toHaveBeenCalledWith(
    `http://localhost:5273/api/lari/runs/run-approval/approvals/call-1/${action}`,
    expect.objectContaining({ method: 'POST' })
  ));
  // The hook may also read the run's event history once the (mocked, instantly ending) subscription
  // finishes; that is a read, not a second decision request.
  expect(fetchMock.mock.calls.filter(([url]) => !String(url).includes('/events'))).toHaveLength(1);
  expect(connection.invoke).toHaveBeenCalledWith('SubscribeRun', 'run-approval', null);

  unmount();
  await act(async () => {
    await new Promise((resolve) => { setTimeout(resolve, 10); });
  });
});

test('accepts legacy AgentRunId object payloads from the run hub', async () => {
  const connection = mockConnectedSignalR();
  vi.spyOn(global, 'fetch').mockResolvedValue({
    ok: true,
    json: async () => ({ runId: 'run-1', sessionId: 'session-1' }),
  } as Response);

  const { unmount } = render(<RunStateHarness />);
  fireEvent.click(screen.getByRole('button', { name: 'Send' }));

  await waitFor(() => expect(connection.invoke).toHaveBeenCalledWith(
    'SubscribeRun',
    'run-1',
    null
  ));

  const eventHandler = connection.on.mock.calls
    .find(([eventName]) => eventName === 'OnEvent')?.[1] as ((event: any) => void);
  act(() => {
    eventHandler({
      sequence: 1,
      runId: { value: 'run-1' },
      type: AgentRunEventType.RunCompleted,
      message: 'done',
    });
  });

  expect(screen.getByText('idle')).toBeInTheDocument();

  unmount();
  await act(async () => {
    await new Promise((resolve) => { setTimeout(resolve, 10); });
  });
});

test('resubscribes from the last received sequence when the window becomes visible again', async () => {
  const connection = mockConnectedSignalR();
  vi.spyOn(global, 'fetch').mockResolvedValue({
    ok: true,
    json: async () => ({ runId: 'run-1', sessionId: 'session-1' }),
  } as Response);

  Object.defineProperty(document, 'visibilityState', {
    configurable: true,
    value: 'visible',
  });

  const { unmount } = render(<Harness />);
  fireEvent.click(screen.getByRole('button', { name: 'Send' }));

  await waitFor(() => expect(connection.invoke).toHaveBeenCalledWith(
    'SubscribeRun',
    'run-1',
    null
  ));

  const eventHandler = connection.on.mock.calls
    .find(([eventName]) => eventName === 'OnEvent')?.[1] as ((event: any) => void);
  act(() => {
    for (let sequence = 1; sequence <= 7; sequence += 1) {
      eventHandler({ sequence, runId: 'run-1', type: 'ModelRequestStarted', message: String(sequence) });
    }
  });

  await act(async () => {
    document.dispatchEvent(new Event('visibilitychange'));
  });

  await waitFor(() => expect(connection.invoke).toHaveBeenLastCalledWith(
    'SubscribeRun',
    'run-1',
    7
  ));

  unmount();
  await act(async () => {
    await new Promise((resolve) => { setTimeout(resolve, 10); });
  });
});

test('does not advance the replay cursor across an out-of-order gap', async () => {
  const connection = mockConnectedSignalR();
  vi.spyOn(global, 'fetch').mockResolvedValue({
    ok: true,
    json: async () => ({ runId: 'run-1', sessionId: 'session-1' }),
  } as Response);

  Object.defineProperty(document, 'visibilityState', {
    configurable: true,
    value: 'visible',
  });

  const { unmount } = render(<Harness />);
  fireEvent.click(screen.getByRole('button', { name: 'Send' }));
  await waitFor(() => expect(connection.invoke).toHaveBeenCalledTimes(1));

  const eventHandler = connection.on.mock.calls
    .find(([eventName]) => eventName === 'OnEvent')?.[1] as ((event: any) => void);
  act(() => {
    eventHandler({ sequence: 2, runId: 'run-1', type: 'ModelRequestStarted', message: 'second' });
  });

  await act(async () => {
    document.dispatchEvent(new Event('visibilitychange'));
  });
  await waitFor(() => expect(connection.invoke).toHaveBeenCalledTimes(2));
  expect(connection.invoke).toHaveBeenLastCalledWith('SubscribeRun', 'run-1', null);

  act(() => {
    eventHandler({ sequence: 1, runId: 'run-1', type: 'RunStarted', message: 'first' });
  });
  const onReconnected = connection.onreconnected.mock.calls[0][0] as () => Promise<void>;
  await act(async () => {
    await onReconnected();
  });
  await waitFor(() => expect(connection.invoke).toHaveBeenCalledTimes(3));
  expect(connection.invoke).toHaveBeenLastCalledWith('SubscribeRun', 'run-1', 2);

  unmount();
  await act(async () => {
    await new Promise((resolve) => { setTimeout(resolve, 10); });
  });
});
