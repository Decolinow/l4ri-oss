import React from 'react';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { beforeEach, expect, test, vi, type Mock } from 'vitest';
import * as signalR from '@microsoft/signalr';
import { useLari } from '../../../dist/hooks/useLari.js';

// Mirrors useLari.cancelRun.test.tsx: the hook always opens a hub connection when a token is present,
// so the SignalR builder is replaced with a harmless connection.
vi.mock('@microsoft/signalr', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@microsoft/signalr')>();
  return {
    ...actual,
    HubConnectionBuilder: vi.fn(),
  };
});

function ApprovalHarness() {
  const [result, setResult] = React.useState('none');
  const { approveTool } = useLari('test-token', 'http://localhost:5273');

  const attempt = async (approved: boolean) => {
    try {
      await approveTool('run-1', 'call-1', approved);
      setResult('ok');
    } catch (decisionError) {
      setResult(decisionError instanceof Error ? decisionError.message : 'failed');
    }
  };

  return (
    <>
      <span data-testid="decision-result">{result}</span>
      <button onClick={() => attempt(true)}>Approve</button>
      <button onClick={() => attempt(false)}>Reject</button>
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
    // SubscribeRun is started without being awaited; it must return a promise for the hook's .catch.
    // Plain functions, not vi.fn: the hook's deferred cleanup from one test can call invoke() or stop()
    // after the next test has reset mocks, and a reset vi.fn would then return undefined.
    invoke: async () => undefined,
    start: async () => {
      connection.state = signalR.HubConnectionState.Connected;
    },
    stop: async () => {
      connection.state = signalR.HubConnectionState.Disconnected;
    },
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

const RESUME_URL = 'http://localhost:5273/api/lari/runs/run-1/approvals/resume';

// When the run subscription ends the hook reads the durable event history. That is a
// read of the same run, not a second decision request, so these tests count the requests that act.
const actingRequests = (fetchMock: { mock: { calls: unknown[][] } }) =>
  fetchMock.mock.calls.filter(([url]) => !String(url).includes('/events'));

test('approving records the decision; the backend continues the run without a second request', async () => {
  const fetchMock = vi.spyOn(global, 'fetch').mockResolvedValue({ ok: true } as Response);

  render(<ApprovalHarness />);
  fireEvent.click(screen.getByRole('button', { name: 'Approve' }));

  await waitFor(() => expect(screen.getByTestId('decision-result')).toHaveTextContent('ok'));
  expect(actingRequests(fetchMock)).toHaveLength(1);
  expect(fetchMock).toHaveBeenCalledWith(
    'http://localhost:5273/api/lari/runs/run-1/approvals/call-1/approve',
    { method: 'POST', headers: { Authorization: 'Bearer test-token' } }
  );
});

test('rejecting records the decision and the run is not left waiting', async () => {
  // The backend resumes the run after both approve and reject (ApprovalsController and AgentRunHub),
  // so the client sends only the decision. A rejection must not depend on a separate resume request,
  // and must not send a second one that would race the backend's continuation.
  const fetchMock = vi.spyOn(global, 'fetch').mockResolvedValue({ ok: true } as Response);

  render(<ApprovalHarness />);
  fireEvent.click(screen.getByRole('button', { name: 'Reject' }));

  await waitFor(() => expect(screen.getByTestId('decision-result')).toHaveTextContent('ok'));
  expect(actingRequests(fetchMock)).toHaveLength(1);
  expect(fetchMock).toHaveBeenCalledWith(
    'http://localhost:5273/api/lari/runs/run-1/approvals/call-1/reject',
    { method: 'POST', headers: { Authorization: 'Bearer test-token' } }
  );
  expect(fetchMock).not.toHaveBeenCalledWith(
    RESUME_URL,
    expect.anything()
  );
});

test('a failed decision is surfaced and the run is not resumed', async () => {
  const fetchMock = vi.spyOn(global, 'fetch').mockResolvedValue({ ok: false, status: 409 } as Response);

  render(<ApprovalHarness />);
  fireEvent.click(screen.getByRole('button', { name: 'Approve' }));

  await waitFor(() => expect(screen.getByTestId('decision-result'))
    .toHaveTextContent('Could not record the decision (409).'));
  expect(actingRequests(fetchMock)).toHaveLength(1);
});

function ChildApprovalHarness() {
  const { approveTool } = useLari('test-token', 'http://localhost:5273');
  return <button onClick={() => approveTool('child-run', 'call-1', false, () => undefined, undefined, 'root-run')}>Reject</button>;
}

test('a decision on a delegated call is posted to the child run while the root run stays followed', async () => {
  const subscribed: unknown[][] = [];
  const connection = {
    state: signalR.HubConnectionState.Disconnected,
    on: vi.fn(),
    onreconnecting: vi.fn(),
    onreconnected: vi.fn(),
    onclose: vi.fn(),
    send: async () => undefined,
    invoke: (...args: unknown[]) => {
      subscribed.push(args);
      return new Promise<void>(() => undefined);
    },
    start: async () => {
      connection.state = signalR.HubConnectionState.Connected;
    },
    stop: async () => {
      connection.state = signalR.HubConnectionState.Disconnected;
    },
  };
  const builder = {
    withUrl: vi.fn().mockReturnThis(),
    withAutomaticReconnect: vi.fn().mockReturnThis(),
    configureLogging: vi.fn().mockReturnThis(),
    build: vi.fn().mockReturnValue(connection),
  };
  (signalR.HubConnectionBuilder as unknown as Mock).mockImplementation(function () { return builder; });
  const fetchMock = vi.spyOn(global, 'fetch').mockResolvedValue({ ok: true } as Response);

  render(<ChildApprovalHarness />);
  fireEvent.click(screen.getByRole('button', { name: 'Reject' }));

  await waitFor(() => expect(subscribed.some(([method]) => method === 'SubscribeRun')).toBe(true));
  expect(subscribed.filter(([method]) => method === 'SubscribeRun').map(([, runId]) => runId)).toEqual(['root-run']);
  await waitFor(() => expect(fetchMock).toHaveBeenCalledWith(
    'http://localhost:5273/api/lari/runs/child-run/approvals/call-1/reject',
    expect.anything(),
  ));
});
