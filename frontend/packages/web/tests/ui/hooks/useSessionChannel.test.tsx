import React from 'react';
import { act, render, screen } from '@testing-library/react';
import { afterEach, beforeEach, expect, test, vi } from 'vitest';
import * as signalR from '@microsoft/signalr';
import { useSessionChannel } from '../../../dist/hooks/useSessionChannel.js';

vi.mock('@microsoft/signalr', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@microsoft/signalr')>();
  return { ...actual, HubConnectionBuilder: vi.fn() };
});

class FakeConnection {
  handlers = new Map<string, (payload: unknown) => void>();
  reconnecting: Array<() => void> = [];
  reconnected: Array<() => Promise<void> | void> = [];
  closed: Array<() => void> = [];
  invoked: Array<[string, unknown[]]> = [];
  failStart = false;
  failInvoke: string | null = null;
  /** Runs while a call is in flight, like the reports a subscription replays before it returns. */
  onInvoke: ((method: string) => void) | null = null;
  stop = vi.fn(async () => undefined);
  start = vi.fn(async () => {
    if (this.failStart) throw new Error('offline');
  });
  invoke = vi.fn(async (method: string, ...args: unknown[]) => {
    this.invoked.push([method, args]);
    this.onInvoke?.(method);
    if (this.failInvoke === method) throw new Error('refused');
  });
  on(name: string, handler: (payload: unknown) => void) {
    this.handlers.set(name, handler);
  }
  onreconnecting(handler: () => void) {
    this.reconnecting.push(handler);
  }
  onreconnected(handler: () => Promise<void> | void) {
    this.reconnected.push(handler);
  }
  onclose(handler: () => void) {
    this.closed.push(handler);
  }
  emit(payload: unknown) {
    this.handlers.get('OnSessionEvent')?.(payload);
  }
}

let connections: FakeConnection[] = [];
let configure: (connection: FakeConnection) => void = () => undefined;

beforeEach(() => {
  connections = [];
  configure = () => undefined;
  (signalR.HubConnectionBuilder as unknown as ReturnType<typeof vi.fn>).mockImplementation(function () {
    const builder = {
      withUrl: vi.fn(() => builder),
      withAutomaticReconnect: vi.fn(() => builder),
      configureLogging: vi.fn(() => builder),
      build: vi.fn(() => {
        const connection = new FakeConnection();
        configure(connection);
        connections.push(connection);
        return connection;
      }),
    };
    return builder;
  });
});

afterEach(() => {
  vi.useRealTimers();
  Object.defineProperty(document, 'visibilityState', { configurable: true, value: 'visible' });
});

const message = (overrides: Record<string, unknown> = {}) => ({
  id: 'm1', role: 'assistant', content: 'Your video is ready.', createdAt: '2026-12-12T10:00:00Z', runId: null, sequence: 5,
  correlationId: 'job-1', mediaParts: [], ...overrides,
});
const progress = (overrides: Record<string, unknown> = {}) => ({
  jobId: 'job-1', stage: 'voice', percent: 10, state: 'running', revision: 1, at: new Date().toISOString(), ...overrides,
});

type Harness = { api: ReturnType<typeof useSessionChannel> | null };

function Probe({ holder, sessionId = 's1', onMessage, apiFetch, pollUntil = null, token = 'token', jobStallAfterMs }: {
  jobStallAfterMs?: number;
  holder: Harness;
  sessionId?: string | null;
  onMessage: (message: unknown) => void;
  apiFetch?: (path: string) => Promise<Response>;
  pollUntil?: number | null;
  token?: string | null;
}) {
  const api = useSessionChannel({
    sessionId,
    accessToken: token,
    baseUrl: 'http://localhost:5273',
    apiFetch: apiFetch ?? (async () => ({ ok: true, json: async () => [] }) as Response),
    onMessage,
    pollUntil,
    pollIntervalMs: 5_000,
    jobStallAfterMs,
  });
  holder.api = api;
  return <span data-testid="status">{api.status}:{api.jobs.map((job) => `${job.jobId}/${job.stage}/${job.state}${job.stalled ? '/stalled' : ''}`).join(',')}</span>;
}

async function settle() {
  await act(async () => {
    for (let index = 0; index < 20; index += 1) await Promise.resolve();
  });
}

test('opens its own connection, subscribes with the cursor and goes live', async () => {
  const holder: Harness = { api: null };
  render(<Probe holder={holder} onMessage={vi.fn()} />);
  await settle();

  expect(connections).toHaveLength(1);
  expect(connections[0].invoked).toEqual([['SubscribeSession', ['s1', null]]]);
  expect(screen.getByTestId('status')).toHaveTextContent('live:');
});

test('subscribes after the cursor the screen reported', async () => {
  const holder: Harness = { api: null };
  const view = render(<Probe holder={holder} onMessage={vi.fn()} />);
  await settle();
  act(() => holder.api!.advanceCursor(42));
  act(() => connections[0].closed.forEach((handler) => handler()));
  expect(screen.getByTestId('status')).toHaveTextContent('offline');
  await act(async () => {
    await connections[0].reconnected[0]?.();
  });
  expect(connections[0].invoked.at(-1)).toEqual(['SubscribeSession', ['s1', 42]]);
  view.unmount();
});

test('hands a published message to the screen and retires the card of its job', async () => {
  const holder: Harness = { api: null };
  const onMessage = vi.fn();
  render(<Probe holder={holder} onMessage={onMessage} />);
  await settle();

  act(() => connections[0].emit({ type: 'MediaJobProgress', sessionId: 's1', progress: progress() }));
  expect(screen.getByTestId('status')).toHaveTextContent('live:job-1/voice/running');
  act(() => connections[0].emit({ type: 'MessageAppended', sessionId: 's1', message: message() }));

  expect(onMessage).toHaveBeenCalledTimes(1);
  expect(onMessage.mock.calls[0][0]).toMatchObject({ id: 'm1', sequence: 5, correlationId: 'job-1' });
  expect(screen.getByTestId('status')).toHaveTextContent('live:');
});

test('shows the progress in order: a late older report never replaces a newer one', async () => {
  const holder: Harness = { api: null };
  render(<Probe holder={holder} onMessage={vi.fn()} />);
  await settle();

  act(() => connections[0].emit({ type: 'MediaJobProgress', progress: progress({ stage: 'compose', revision: 9 }) }));
  act(() => connections[0].emit({ type: 'MediaJobProgress', progress: progress({ stage: 'voice', revision: 3 }) }));
  expect(screen.getByTestId('status')).toHaveTextContent('job-1/compose/running');
  act(() => connections[0].emit({ type: 'MediaJobProgress', progress: progress({ stage: 'compose', state: 'failed', revision: 10 }) }));
  expect(screen.getByTestId('status')).toHaveTextContent('job-1/compose/failed');
  act(() => holder.api!.dismissJob('job-1'));
  expect(screen.getByTestId('status')).toHaveTextContent('live:');
});

test('ignores events it cannot read', async () => {
  const holder: Harness = { api: null };
  const onMessage = vi.fn();
  render(<Probe holder={holder} onMessage={onMessage} />);
  await settle();

  act(() => {
    connections[0].emit({ type: 'MessageAppended', message: { id: 'x' } });
    connections[0].emit({ type: 'Unknown' });
    connections[0].emit(null);
    // A message that carries no correlation id is not a published one: the run stream owns it.
    connections[0].emit({ type: 'MessageAppended', message: message({ correlationId: undefined }) });
  });
  expect(onMessage).not.toHaveBeenCalled();
});

test('joins the group again after a reconnect, from the last cursor', async () => {
  const holder: Harness = { api: null };
  render(<Probe holder={holder} onMessage={vi.fn()} />);
  await settle();
  act(() => connections[0].emit({ type: 'MessageAppended', message: message({ sequence: 11 }) }));

  act(() => connections[0].reconnecting.forEach((handler) => handler()));
  expect(screen.getByTestId('status')).toHaveTextContent('reconnecting');
  await act(async () => {
    await connections[0].reconnected[0]();
  });

  expect(screen.getByTestId('status')).toHaveTextContent('live');
  expect(connections[0].invoked.at(-1)).toEqual(['SubscribeSession', ['s1', 11]]);
});

test('closes the connection when the conversation changes and opens one for the new conversation', async () => {
  const holder: Harness = { api: null };
  const view = render(<Probe holder={holder} onMessage={vi.fn()} />);
  await settle();
  view.rerender(<Probe holder={holder} sessionId="s2" onMessage={vi.fn()} />);
  await settle();

  expect(connections[0].invoked.map(([method]) => method)).toEqual(['SubscribeSession', 'UnsubscribeSession']);
  expect(connections[0].stop).toHaveBeenCalled();
  expect(connections[1].invoked[0]).toEqual(['SubscribeSession', ['s2', null]]);

  view.rerender(<Probe holder={holder} sessionId={null} onMessage={vi.fn()} />);
  await settle();
  expect(connections[1].stop).toHaveBeenCalled();
  expect(screen.getByTestId('status')).toHaveTextContent('idle');
});

test('stays offline when the hub refuses, and stops retrying after three tries', async () => {
  vi.useFakeTimers();
  configure = (connection) => { connection.failInvoke = 'SubscribeSession'; };
  const holder: Harness = { api: null };
  render(<Probe holder={holder} onMessage={vi.fn()} />);
  await act(async () => { await vi.advanceTimersByTimeAsync(0); });
  expect(screen.getByTestId('status')).toHaveTextContent('offline');
  await act(async () => { await vi.advanceTimersByTimeAsync(15_000); });
  await act(async () => { await vi.advanceTimersByTimeAsync(15_000); });
  await act(async () => { await vi.advanceTimersByTimeAsync(60_000); });

  expect(connections).toHaveLength(3);
  expect(screen.getByTestId('status')).toHaveTextContent('offline');
});

test('does not open a connection without a conversation or a token', async () => {
  const holder: Harness = { api: null };
  const view = render(<Probe holder={holder} sessionId={null} onMessage={vi.fn()} />);
  view.rerender(<Probe holder={holder} token={null} onMessage={vi.fn()} />);
  await settle();
  expect(connections).toHaveLength(0);
});

// ---------- the polling fallback ----------

function pollHarness(items: unknown[][]) {
  const calls: string[] = [];
  const apiFetch = vi.fn(async (path: string) => {
    calls.push(path);
    const body = items.shift() ?? [];
    return { ok: true, json: async () => body } as Response;
  });
  return { calls, apiFetch };
}

test('polls the history after the cursor every 5 s while a job runs and the channel is not live', async () => {
  vi.useFakeTimers();
  configure = (connection) => { connection.failStart = true; };
  const { calls, apiFetch } = pollHarness([[], [message({ id: 'm9', sequence: 8 })]]);
  const onMessage = vi.fn();
  const holder: Harness = { api: null };
  render(<Probe holder={holder} onMessage={onMessage} apiFetch={apiFetch} pollUntil={Date.now() + 60_000} />);
  await act(async () => { await vi.advanceTimersByTimeAsync(0); });
  act(() => holder.api!.advanceCursor(4));

  await act(async () => { await vi.advanceTimersByTimeAsync(5_000); });
  await act(async () => { await vi.advanceTimersByTimeAsync(5_000); });

  expect(calls).toEqual(['/api/lari/Sessions/s1/history?after=4', '/api/lari/Sessions/s1/history?after=4']);
  expect(onMessage).toHaveBeenCalledTimes(1);
  expect(onMessage.mock.calls[0][0]).toMatchObject({ id: 'm9' });
});

test('a polled run message advances the cursor but is not handed to the screen', async () => {
  vi.useFakeTimers();
  configure = (connection) => { connection.failStart = true; };
  const { calls, apiFetch } = pollHarness([[message({ id: 'run-reply', sequence: 20, correlationId: undefined, runId: 'r1' })]]);
  const onMessage = vi.fn();
  render(<Probe holder={{ api: null }} onMessage={onMessage} apiFetch={apiFetch} pollUntil={Date.now() + 60_000} />);
  await act(async () => { await vi.advanceTimersByTimeAsync(0); });

  await act(async () => { await vi.advanceTimersByTimeAsync(5_000); });
  await act(async () => { await vi.advanceTimersByTimeAsync(5_000); });

  expect(onMessage).not.toHaveBeenCalled();
  expect(calls[1]).toBe('/api/lari/Sessions/s1/history?after=20');
});

test('polls while live when a job may finish on another replica', async () => {
  vi.useFakeTimers();
  const { calls, apiFetch } = pollHarness([[message({ id: 'remote-result', sequence: 8 })]]);
  const onMessage = vi.fn();
  const holder: Harness = { api: null };
  render(<Probe holder={holder} onMessage={onMessage} apiFetch={apiFetch} pollUntil={Date.now() + 60_000} />);
  await act(async () => { await vi.advanceTimersByTimeAsync(0); });
  expect(screen.getByTestId('status')).toHaveTextContent('live');
  await act(async () => { await vi.advanceTimersByTimeAsync(5_000); });
  expect(calls).toHaveLength(1);
  expect(onMessage).toHaveBeenCalledTimes(1);
  act(() => connections[0].emit({ type: 'ConversationMessage', message: message({ id: 'remote-result', sequence: 8 }) }));
  expect(onMessage).toHaveBeenCalledTimes(1);
});

test('does not poll when nothing says a job may be running, and stops when the window ends', async () => {
  vi.useFakeTimers();
  configure = (connection) => { connection.failStart = true; };
  const { calls, apiFetch } = pollHarness([]);
  const view = render(<Probe holder={{ api: null }} onMessage={vi.fn()} apiFetch={apiFetch} />);
  await act(async () => { await vi.advanceTimersByTimeAsync(20_000); });
  expect(calls).toEqual([]);

  view.rerender(<Probe holder={{ api: null }} onMessage={vi.fn()} apiFetch={apiFetch} pollUntil={Date.now() + 7_000} />);
  await act(async () => { await vi.advanceTimersByTimeAsync(5_000); });
  expect(calls).toHaveLength(1);
  await act(async () => { await vi.advanceTimersByTimeAsync(10_000); });
  expect(calls).toHaveLength(1);
});

test('does not poll while the tab is hidden and reads once when it becomes visible', async () => {
  vi.useFakeTimers();
  configure = (connection) => { connection.failStart = true; };
  const { calls, apiFetch } = pollHarness([]);
  render(<Probe holder={{ api: null }} onMessage={vi.fn()} apiFetch={apiFetch} pollUntil={Date.now() + 120_000} />);
  await act(async () => { await vi.advanceTimersByTimeAsync(0); });
  Object.defineProperty(document, 'visibilityState', { configurable: true, value: 'hidden' });

  await act(async () => { await vi.advanceTimersByTimeAsync(20_000); });
  expect(calls).toEqual([]);

  Object.defineProperty(document, 'visibilityState', { configurable: true, value: 'visible' });
  await act(async () => {
    document.dispatchEvent(new Event('visibilitychange'));
    await vi.advanceTimersByTimeAsync(0);
  });
  expect(calls).toHaveLength(1);
});

test('polls a running job while live and stops after terminal progress', async () => {
  vi.useFakeTimers();
  const { calls, apiFetch } = pollHarness([]);
  render(<Probe holder={{ api: null }} onMessage={vi.fn()} apiFetch={apiFetch} />);
  await act(async () => { await vi.advanceTimersByTimeAsync(0); });
  act(() => connections[0].emit({ type: 'MediaJobProgress', progress: progress() }));
  await act(async () => { await vi.advanceTimersByTimeAsync(5_000); });
  expect(calls).toHaveLength(1);
  act(() => connections[0].emit({ type: 'MediaJobProgress', progress: progress({ state: 'succeeded', revision: 2 }) }));
  await act(async () => { await vi.advanceTimersByTimeAsync(10_000); });
  expect(calls).toHaveLength(1);
});
test('keeps polling while a job card is running even without a poll window, and stops when it ends', async () => {
  vi.useFakeTimers();
  const { calls, apiFetch } = pollHarness([]);
  const holder: Harness = { api: null };
  render(<Probe holder={holder} onMessage={vi.fn()} apiFetch={apiFetch} />);
  await act(async () => { await vi.advanceTimersByTimeAsync(0); });
  act(() => connections[0].emit({ type: 'MediaJobProgress', progress: progress() }));
  // The connection drops while the job runs: the channel is no longer live, so the history is polled.
  act(() => connections[0].closed.forEach((handler) => handler()));
  expect(screen.getByTestId('status')).toHaveTextContent('offline:job-1/voice/running');

  await act(async () => { await vi.advanceTimersByTimeAsync(5_000); });
  expect(calls).toHaveLength(1);
});

const MINUTE = 60_000;

test('a running job with no report for 15 minutes shows as stalled, stops the polling, and a later report revives it', async () => {
  vi.useFakeTimers();
  const apiFetch = vi.fn(async () => ({ ok: true, json: async () => [] }) as Response);
  const holder: Harness = { api: null };
  render(<Probe holder={holder} onMessage={vi.fn()} apiFetch={apiFetch} />);
  await settle();
  act(() => connections[0].emit({ type: 'MediaJobProgress', progress: progress({ revision: 4 }) }));
  await act(async () => { await vi.advanceTimersByTimeAsync(14 * MINUTE); });
  expect(screen.getByTestId('status')).toHaveTextContent('live:job-1/voice/running');
  expect(screen.getByTestId('status')).not.toHaveTextContent('stalled');
  const readsWhileRunning = apiFetch.mock.calls.length;
  expect(readsWhileRunning).toBeGreaterThan(0);

  await act(async () => { await vi.advanceTimersByTimeAsync(MINUTE + 10); });
  expect(screen.getByTestId('status')).toHaveTextContent('live:job-1/voice/running/stalled');
  const readsAtStall = apiFetch.mock.calls.length;
  await act(async () => { await vi.advanceTimersByTimeAsync(60_000); });
  expect(apiFetch.mock.calls.length).toBe(readsAtStall);

  act(() => connections[0].emit({ type: 'MediaJobProgress', progress: progress({ revision: 5, stage: 'compose' }) }));
  expect(screen.getByTestId('status')).toHaveTextContent('live:job-1/compose/running');
  expect(screen.getByTestId('status')).not.toHaveTextContent('stalled');
  await act(async () => { await vi.advanceTimersByTimeAsync(6_000); });
  expect(apiFetch.mock.calls.length).toBeGreaterThan(readsAtStall);
});

test('the stall window is configurable and can be turned off', async () => {
  vi.useFakeTimers();
  const holder: Harness = { api: null };
  const view = render(<Probe holder={holder} onMessage={vi.fn()} jobStallAfterMs={2 * MINUTE} />);
  await settle();
  act(() => connections[0].emit({ type: 'MediaJobProgress', progress: progress() }));
  await act(async () => { await vi.advanceTimersByTimeAsync(2 * MINUTE + 10); });
  expect(screen.getByTestId('status')).toHaveTextContent('job-1/voice/running/stalled');
  view.unmount();

  const other: Harness = { api: null };
  render(<Probe holder={other} onMessage={vi.fn()} jobStallAfterMs={0} />);
  await settle();
  act(() => connections[1].emit({ type: 'MediaJobProgress', progress: progress({ jobId: 'job-2' }) }));
  await act(async () => { await vi.advanceTimersByTimeAsync(3 * 60 * MINUTE); });
  expect(screen.getByTestId('status')).toHaveTextContent('job-2/voice/running');
  expect(screen.getByTestId('status')).not.toHaveTextContent('stalled');
});

test('a stalled card can be dismissed and a replayed older report does not bring it back', async () => {
  vi.useFakeTimers();
  const holder: Harness = { api: null };
  render(<Probe holder={holder} onMessage={vi.fn()} />);
  await settle();
  act(() => connections[0].emit({ type: 'MediaJobProgress', progress: progress({ revision: 4 }) }));
  await act(async () => { await vi.advanceTimersByTimeAsync(16 * MINUTE); });
  expect(screen.getByTestId('status')).toHaveTextContent('stalled');

  act(() => holder.api!.dismissJob('job-1'));
  expect(screen.getByTestId('status')).toHaveTextContent(/^live:$/);

  // The server still holds the idle report for 30 minutes and replays it on the next subscription.
  connections[0].onInvoke = () => connections[0].emit({ type: 'MediaJobProgress', progress: progress({ revision: 4, at: new Date(Date.now() - 16 * MINUTE).toISOString() }) });
  await act(async () => { await connections[0].reconnected[0](); });
  expect(screen.getByTestId('status')).toHaveTextContent(/^live:$/);

  act(() => connections[0].emit({ type: 'MediaJobProgress', progress: progress({ revision: 5 }) }));
  expect(screen.getByTestId('status')).toHaveTextContent('job-1/voice/running');
});

test('after a reconnect the jobs held are reconciled with the snapshot of the replica reached, with the age of each report', async () => {
  vi.useFakeTimers();
  const holder: Harness = { api: null };
  render(<Probe holder={holder} onMessage={vi.fn()} />);
  await settle();
  act(() => {
    connections[0].emit({ type: 'MediaJobProgress', progress: progress({ jobId: 'a', revision: 1, stage: 'voice' }) });
    connections[0].emit({ type: 'MediaJobProgress', progress: progress({ jobId: 'b', revision: 1, stage: 'voice' }) });
    connections[0].emit({ type: 'MediaJobProgress', progress: progress({ jobId: 'c', revision: 1, stage: 'voice' }) });
  });
  await act(async () => { await vi.advanceTimersByTimeAsync(3 * MINUTE); });

  connections[0].onInvoke = () => {
    // The other replica knows a (newer stage), has b as finished and c not at all; it also knows d, whose last report is 20 minutes old.
    connections[0].emit({ type: 'MediaJobProgress', progress: progress({ jobId: 'a', revision: 9, stage: 'compose' }) });
    connections[0].emit({ type: 'MediaJobProgress', progress: progress({ jobId: 'b', revision: 9, state: 'succeeded' }) });
    connections[0].emit({ type: 'MediaJobProgress', progress: progress({ jobId: 'd', revision: 2, at: new Date(Date.now() - 20 * MINUTE).toISOString() }) });
  };
  await act(async () => { await connections[0].reconnected[0](); });

  const text = screen.getByTestId('status').textContent ?? '';
  expect(text).toContain('a/compose/running');
  expect(text).not.toContain('b/');
  expect(text).toContain('c/voice/running');
  expect(text).toContain('d/voice/running/stalled');
});
