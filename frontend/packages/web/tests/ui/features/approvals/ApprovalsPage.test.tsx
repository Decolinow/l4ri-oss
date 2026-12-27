import React from 'react';
import { beforeEach, describe, expect, test, vi } from 'vitest';
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { clickRowAction } from '../../rowActionHelper';
import { shortenInterval } from '../../shortIntervals';
import { ApprovalsPage } from '../../../../dist/features/approvals/ApprovalsPage.js';
import {
  decisionFailureMessage,
  followedRunOutcome,
  followedRunState,
  needsApprovalConfirmation,
} from '../../../../dist/features/approvals/approvalsApi.js';
import { testsVisibility } from '../../../../dist/utils/showTests.js';

vi.setConfig({ testTimeout: 60000 });

const mockApi = vi.hoisted(() => ({ apiFetch: vi.fn(), roles: [] as string[] }));

vi.mock('../../../../dist/app/AuthContext.js', () => ({
  useAuth: () => ({ apiFetch: mockApi.apiFetch, profile: { roles: mockApi.roles } }),
}));

const response = (payload: unknown, status = 200) => ({
  ok: status >= 200 && status < 300,
  status,
  headers: new Headers(),
  json: async () => payload,
}) as unknown as Response;

const pendingItem = (overrides: Record<string, unknown> = {}) => ({
  runId: 'run-1',
  sessionId: 'session-1',
  agentId: 'agent-1',
  agentName: 'Support agent',
  toolCallId: 'call-1',
  toolName: 'send_email',
  risk: 'Write',
  kind: 'tool',
  argumentsSummary: 'to=a@b.test, apiKey=***',
  requestedBy: 'user-1',
  requestedAt: '2026-11-25T10:00:00Z',
  expiresAt: null,
  requiresPrivilege: false,
  canApprove: true,
  ...overrides,
});

/** Calls of other tools, to take a list past the five that show no filters. */
const fillerCalls = (count: number) => Array.from({ length: count }, (_, index) => pendingItem({ runId: `run-f${index}`, toolCallId: `call-f${index}`, toolName: `ping_${index}` }));

const historyItem = {
  runId: 'run-9', agentId: 'agent-1', agentName: 'Support agent', toolCallId: 'call-9', toolName: 'delete_rows', risk: 'Destructive',
  decision: 'rejected', decidedBy: 'admin-1', decidedAt: '2026-11-24T09:00:00Z', reason: 'wrong table',
};

function setup(options: { pending?: unknown[]; history?: unknown[]; decision?: (url: string) => Response | Promise<Response>; events?: unknown[]; background?: (url: string) => Response } = {}) {
  const calls: { method: string; url: string }[] = [];
  mockApi.apiFetch.mockImplementation(async (url: string, init?: RequestInit) => {
    const method = init?.method ?? 'GET';
    calls.push({ method, url });
    if (url.startsWith('/api/lari/approvals/pending')) {
      return response({ total: (options.pending ?? []).length, truncated: false, items: options.pending ?? [] });
    }
    if (url.startsWith('/api/lari/approvals/history')) {
      return response({ total: (options.history ?? []).length, truncated: false, items: options.history ?? [] });
    }
    if (url.startsWith('/api/admin/users')) return response([{ userId: 'user-1', userName: 'ana', displayName: 'Ana Admin', roles: [] }]);
    if (url.startsWith('/api/lari/approvals/background')) return options.background ? options.background(url) : response({ message: 'not found' }, 404);
    if (method === 'POST') return options.decision ? options.decision(url) : response({ message: 'ok' });
    if (url.includes('/events')) return response(options.events ?? []);
    return response({}, 404);
  });
  return calls;
}

beforeEach(() => {
  vi.clearAllMocks();
  mockApi.roles = [];
});

/** How often the page reads the events of a run it follows. */
const FOLLOW_MS = 2_000;

describe('ApprovalsPage', () => {
  test('names a decider whose account is gone as no record of who it was', async () => {
    mockApi.roles = ['Administrator'];
    setup({ history: [{ ...historyItem, decidedBy: '0f9d2c4a-1111-4222-8333-444455556666' }] });
    render(<ApprovalsPage onOpenRun={() => undefined} />);

    fireEvent.click(await screen.findByRole('tab', { name: /History \(1\)/ }));
    expect((await screen.findAllByText(/No record of who it was/)).length).toBeGreaterThan(0);
  });

  test('shows the name the server kept for a requester whose account is gone', async () => {
    mockApi.roles = ['Administrator'];
    setup({ pending: [pendingItem({ requestedBy: '0f9d2c4a-1111-4222-8333-444455556666', requestedByName: 'Bia Souza' })] });
    render(<ApprovalsPage onOpenRun={() => undefined} />);

    expect(await screen.findByText('Bia Souza')).toBeInTheDocument();
    expect(screen.queryByText(/No record of who it was/)).not.toBeInTheDocument();
  });

  test('opens the whole request before a change can be approved', async () => {
    const calls = setup({ pending: [pendingItem({ arguments: { to: 'ana@example.com', body: 'Welcome aboard' } })] });
    render(<ApprovalsPage onOpenRun={() => undefined} />);

    fireEvent.click(await screen.findByRole('button', { name: 'Review Send email' }));
    const dialog = await screen.findByRole('dialog');
    expect(dialog).toHaveTextContent('Welcome aboard');
    expect(calls.filter((call) => call.method === 'POST')).toHaveLength(0);
    fireEvent.click(within(dialog).getByRole('button', { name: 'Approve this request' }));
    await waitFor(() => expect(calls.some((call) => call.url.endsWith('/approve'))).toBe(true));
  });

  test('lists pending approvals with tool, risk, masked arguments, agent and requester', async () => {
    setup({ pending: [pendingItem()] });
    render(<ApprovalsPage onOpenRun={() => undefined} />);

    expect(await screen.findByText('Send email')).toBeInTheDocument();
    expect(screen.getByText('Risk: changes data')).toBeInTheDocument();
    expect(screen.getByText('Support agent wants to use Send email with to=a@b.test, apiKey=***.')).toBeInTheDocument();
    expect(screen.getByText('Support agent')).toBeInTheDocument();
    expect(screen.getByText('user-1')).toBeInTheDocument();
    expect(screen.getByRole('tab', { name: /Pending \(1\)/ })).toBeInTheDocument();
  });

  test('the risk reads as a labelled tag, never as the stored enum', async () => {
    setup({ pending: [pendingItem({ risk: 'ReadOnly' })] });
    render(<ApprovalsPage onOpenRun={() => undefined} />);

    expect(await screen.findByText('Risk: read only')).toBeInTheDocument();
    expect(screen.queryByText('ReadOnly')).not.toBeInTheDocument();
    expect(screen.queryByText('Read only')).not.toBeInTheDocument();
  });

  test('the history says the risk once per row: in its own column, not again beside the tool', async () => {
    setup({ history: [{ ...historyItem, risk: 'ReadOnly', decision: 'approved' }] });
    render(<ApprovalsPage onOpenRun={() => undefined} />);

    fireEvent.click(await screen.findByRole('tab', { name: /History \(1\)/ }));
    await screen.findByText('Delete rows');
    expect(screen.getAllByText('Read only')).toHaveLength(1);
    expect(screen.queryByText('Risk: read only')).not.toBeInTheDocument();
  });

  test('the long explanation is a closed disclosure and the filters share one bar', async () => {
    setup({ pending: [pendingItem(), ...fillerCalls(5)] });
    const { container } = render(<ApprovalsPage onOpenRun={() => undefined} />);

    await screen.findByText('Send email');
    const details = container.querySelector('details.approvals-how-it-works') as HTMLDetailsElement;
    expect(details).not.toBeNull();
    expect(details.open).toBe(false);
    expect(within(details).getByText('How approvals work')).toBeInTheDocument();
    expect(container.querySelectorAll('.approvals-filters')).toHaveLength(1);
  });

  test('Review and Deny carry visible labels, Review first', async () => {
    setup({ pending: [pendingItem()] });
    render(<ApprovalsPage onOpenRun={() => undefined} />);

    const approve = await screen.findByRole('button', { name: 'Review Send email' });
    const deny = screen.getByRole('button', { name: 'Deny Send email' });
    expect(approve).toHaveTextContent('Review');
    expect(deny).toHaveTextContent('Deny');
  });

  test('a technical tool name shows its readable name, with the id one hover away', async () => {
    setup({ pending: [pendingItem({ toolName: 'api_issue_refund_01a2144487f9' })] });
    render(<ApprovalsPage onOpenRun={() => undefined} />);

    expect((await screen.findByText('Issue refund')).closest('.approvals-tool-name')).not.toBeNull();
    expect(screen.queryByText('api_issue_refund_01a2144487f9')).not.toBeInTheDocument();
  });

  test('explains an empty inbox', async () => {
    setup();
    render(<ApprovalsPage onOpenRun={() => undefined} />);
    expect(await screen.findByText('Nothing is waiting for you')).toBeInTheDocument();
  });

  test('shows the history of decisions with who decided and why', async () => {
    setup({ history: [historyItem] });
    render(<ApprovalsPage onOpenRun={() => undefined} />);

    fireEvent.click(await screen.findByRole('tab', { name: /History \(1\)/ }));
    expect(await screen.findByText('Delete rows')).toBeInTheDocument();
    expect(screen.getByText('Denied')).toBeInTheDocument();
    expect(screen.getByText('admin-1')).toBeInTheDocument();
    expect(screen.getByText('wrong table')).toBeInTheDocument();
  });

  test('approves a low-risk call with the run-level endpoint and follows the run to completion', async () => {
    shortenInterval(FOLLOW_MS);
    const calls = setup({
      pending: [pendingItem()],
      events: [
        { type: 'ApprovalRequested', sequence: 3, data: { toolCallId: 'call-1' } },
        { type: 'ToolCallStarted', sequence: 4 },
        { type: 'RunCompleted', sequence: 5 },
      ],
    });
    render(<ApprovalsPage onOpenRun={() => undefined} />);

    fireEvent.click(await screen.findByRole('button', { name: 'Review Send email' }));

    await waitFor(() => expect(calls).toContainEqual({ method: 'POST', url: '/api/lari/runs/run-1/approvals/call-1/approve' }));
    expect(await screen.findByText('Approved Send email. The run is continuing.')).toBeInTheDocument();
    expect(await screen.findByText('Run completed')).toBeInTheDocument();
  });

  test('opens the run trace from the continuing-run panel', async () => {
    setup({ pending: [pendingItem()] });
    const onOpenRun = vi.fn();
    render(<ApprovalsPage onOpenRun={onOpenRun} />);

    fireEvent.click(await screen.findByRole('button', { name: 'Review Send email' }));
    expect(await screen.findByText('Continuing run…')).toBeInTheDocument();
    fireEvent.click(screen.getByRole('button', { name: /open trace of the Send email run/i }));
    expect(onOpenRun).toHaveBeenCalledWith('run-1');
  });

  test('shows the friendly name of an API tool and keeps the technical name out of the labels', async () => {
    setup({ pending: [pendingItem({ toolName: 'api_issue_refund_01a2144487f9' })] });
    render(<ApprovalsPage onOpenRun={() => undefined} />);

    expect(await screen.findByText('Issue refund')).toBeInTheDocument();
    expect(screen.queryByText('api_issue_refund_01a2144487f9')).toBeNull();
    expect(screen.getByRole('button', { name: 'Review Issue refund' })).toBeInTheDocument();
  });

  test('asks for confirmation before approving a destructive call, and sends nothing when cancelled', async () => {
    const calls = setup({ pending: [pendingItem({ toolName: 'delete_rows', risk: 'Destructive', toolCallId: 'call-2' })] });
    render(<ApprovalsPage onOpenRun={() => undefined} />);

    fireEvent.click(await screen.findByRole('button', { name: 'Review Delete rows' }));
    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).getAllByText('Approve this tool call?').length).toBeGreaterThan(0);
    fireEvent.click(within(dialog).getByRole('button', { name: 'Cancel' }));

    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
    expect(calls.some((call) => call.method === 'POST')).toBe(false);
  });

  test('sends the approval after the confirmation is accepted', async () => {
    const calls = setup({ pending: [pendingItem({ toolName: 'delete_rows', risk: 'Destructive', toolCallId: 'call-2' })] });
    render(<ApprovalsPage onOpenRun={() => undefined} />);

    fireEvent.click(await screen.findByRole('button', { name: 'Review Delete rows' }));
    const dialog = await screen.findByRole('dialog');
    fireEvent.click(within(dialog).getByRole('button', { name: 'Approve' }));

    await waitFor(() => expect(calls).toContainEqual({ method: 'POST', url: '/api/lari/runs/run-1/approvals/call-2/approve' }));
  });

  test('requires a reason to deny and sends it with the rejection', async () => {
    const calls = setup({ pending: [pendingItem()] });
    render(<ApprovalsPage onOpenRun={() => undefined} />);

    fireEvent.click(await screen.findByRole('button', { name: 'Deny Send email' }));
    const dialog = await screen.findByRole('dialog');
    const submit = within(dialog).getByRole('button', { name: 'Deny tool call' });
    expect(submit).toBeDisabled();
    expect(within(dialog).getByText(/Required: Reason/)).toBeInTheDocument();

    fireEvent.change(within(dialog).getByLabelText('Reason for denying'), { target: { value: 'wrong recipient' } });
    await waitFor(() => expect(submit).toBeEnabled());
    fireEvent.click(submit);

    await waitFor(() => expect(calls).toContainEqual({
      method: 'POST',
      url: '/api/lari/runs/run-1/approvals/call-1/reject?reason=wrong%20recipient',
    }));
    expect(await screen.findByText('Denied Send email. The agent is told why.')).toBeInTheDocument();
  });

  test('says clearly when the call was already decided, and refreshes the list', async () => {
    const calls = setup({ pending: [pendingItem()], decision: () => response({ message: 'Tool call call-1 is not awaiting a decision.' }, 409) });
    render(<ApprovalsPage onOpenRun={() => undefined} />);

    fireEvent.click(await screen.findByRole('button', { name: 'Review Send email' }));

    expect(await screen.findByRole('alert')).toHaveTextContent('Someone already decided this call');
    await waitFor(() => expect(calls.filter((call) => call.url.startsWith('/api/lari/approvals/pending')).length).toBeGreaterThan(1));
  });

  test('says clearly when an approval expired, or is no longer available to the user', async () => {
    setup({ pending: [pendingItem()], decision: () => response({ message: 'The approval expired before it was decided, so the run was ended.' }, 409) });
    const { unmount } = render(<ApprovalsPage onOpenRun={() => undefined} />);
    fireEvent.click(await screen.findByRole('button', { name: 'Review Send email' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('expired before it was decided');
    unmount();

    setup({ pending: [pendingItem()], decision: () => response({}, 404) });
    render(<ApprovalsPage onOpenRun={() => undefined} />);
    fireEvent.click(await screen.findByRole('button', { name: 'Review Send email' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('no longer available to you');
  });

  test('disables approving a privileged call the user may not approve, but still allows denying it', async () => {
    setup({ pending: [pendingItem({ toolName: 'wipe_disk', risk: 'Privileged', requiresPrivilege: true, canApprove: false })] });
    render(<ApprovalsPage onOpenRun={() => undefined} />);

    expect(await screen.findByRole('button', { name: 'Review Wipe disk' })).toHaveAttribute('aria-disabled', 'true');
    expect(screen.getByRole('button', { name: 'Deny Wipe disk' })).toBeEnabled();
  });

  test('filters pending approvals by tool name', async () => {
    setup({ pending: [pendingItem(), pendingItem({ runId: 'run-2', toolCallId: 'call-3', toolName: 'delete_rows', risk: 'Destructive' }), ...fillerCalls(4)] });
    render(<ApprovalsPage onOpenRun={() => undefined} />);

    expect(await screen.findByText('Delete rows')).toBeInTheDocument();
    fireEvent.change(screen.getByLabelText('Filter by tool'), { target: { value: 'email' } });
    await waitFor(() => expect(screen.queryByText('Delete rows')).not.toBeInTheDocument());
    expect(screen.getByText('Send email')).toBeInTheDocument();
  });

  test('shows the server message of a 409 that is a rule refusal, not the already-decided text', async () => {
    setup({
      pending: [pendingItem()],
      decision: () => response({ message: "Tool call 'call-1' is privileged and cannot be approved by the user who requested the run." }, 409),
    });
    render(<ApprovalsPage onOpenRun={() => undefined} />);
    fireEvent.click(await screen.findByRole('button', { name: 'Review Send email' }));
    const alert = await screen.findByRole('alert');
    expect(alert).toHaveTextContent('cannot be approved by the user who requested the run');
    expect(alert).not.toHaveTextContent('Someone already decided');
  });

  test('reports a failed deny inside the dialog and keeps Cancel disabled while it is in flight', async () => {
    let release: (value: Response) => void = () => undefined;
    setup({
      pending: [pendingItem()],
      decision: () => new Promise<Response>((resolve) => { release = resolve; }) as unknown as Response,
    });
    render(<ApprovalsPage onOpenRun={() => undefined} />);

    fireEvent.click(await screen.findByRole('button', { name: 'Deny Send email' }));
    const dialog = await screen.findByRole('dialog');
    fireEvent.change(within(dialog).getByLabelText('Reason for denying'), { target: { value: 'wrong recipient' } });
    fireEvent.click(within(dialog).getByRole('button', { name: 'Deny tool call' }));

    await waitFor(() => expect(within(dialog).getByRole('button', { name: 'Cancel' })).toBeDisabled());
    release(response({ message: 'down' }, 500));
    await waitFor(() => expect(within(dialog).getByText('down')).toBeInTheDocument());
    expect(within(dialog).getByRole('button', { name: 'Cancel' })).toBeEnabled();
    expect(screen.getByRole('dialog')).toBeInTheDocument();
  });

  test('deciding one row does not re-enable the row that is still being decided', async () => {
    const releases: Array<(value: Response) => void> = [];
    setup({
      pending: [pendingItem(), pendingItem({ runId: 'run-2', toolCallId: 'call-2', toolName: 'create_card' })],
      decision: () => new Promise<Response>((resolve) => { releases.push(resolve); }) as unknown as Response,
    });
    render(<ApprovalsPage onOpenRun={() => undefined} />);

    fireEvent.click(await screen.findByRole('button', { name: 'Review Send email' }));
    await waitFor(() => expect(screen.getByRole('button', { name: 'Review Send email' })).toHaveAttribute('aria-disabled', 'true'));
    fireEvent.click(screen.getByRole('button', { name: 'Review Create card' }));
    await waitFor(() => expect(releases).toHaveLength(2));
    releases[1](response({ message: 'ok' }));
    await screen.findByText('Approved Create card. The run is continuing.');
    expect(screen.getByRole('button', { name: 'Review Send email' })).toHaveAttribute('aria-disabled', 'true');
    releases[0](response({ message: 'ok' }));
  });

  test('only administrators request the tenant user list', async () => {
    const calls = setup({ pending: [pendingItem()] });
    const { unmount } = render(<ApprovalsPage onOpenRun={() => undefined} />);
    expect(await screen.findByText('user-1')).toBeInTheDocument();
    expect(calls.some((call) => call.url.startsWith('/api/admin/users'))).toBe(false);
    unmount();

    mockApi.roles = ['Administrator'];
    const adminCalls = setup({ pending: [pendingItem()] });
    render(<ApprovalsPage onOpenRun={() => undefined} />);
    expect(await screen.findByText('Ana Admin')).toBeInTheDocument();
    expect(adminCalls.some((call) => call.url.startsWith('/api/admin/users'))).toBe(true);
  });

  test('warns when the background actions cannot be read, and marks the pending count as incomplete', async () => {
    setup({ pending: [pendingItem()], background: () => response({ message: 'down' }, 503) });
    render(<ApprovalsPage onOpenRun={() => undefined} />);
    expect(await screen.findByText('Background actions could not be loaded')).toBeInTheDocument();
    expect(screen.getByRole('tab', { name: /Pending \(1\+\)/ })).toBeInTheDocument();
  });

  test('does not warn on a host without background actions (404)', async () => {
    setup({ pending: [pendingItem()] });
    render(<ApprovalsPage onOpenRun={() => undefined} />);
    expect(await screen.findByText('Send email')).toBeInTheDocument();
    expect(screen.queryByText('Background actions could not be loaded')).not.toBeInTheDocument();
  });

  test('ends the continuing-run panel with the reason when the run stops on a budget limit', async () => {
    shortenInterval(FOLLOW_MS);
    setup({
      pending: [pendingItem()],
      events: [
        { type: 'ApprovalRequested', sequence: 3, data: { toolCallId: 'call-1' } },
        { type: 'BudgetExceeded', sequence: 5, message: 'Budget exceeded for Tokens.' },
      ],
    });
    render(<ApprovalsPage onOpenRun={() => undefined} />);
    fireEvent.click(await screen.findByRole('button', { name: 'Review Send email' }));
    expect(await screen.findByText(/stopped because a budget limit was reached/)).toBeInTheDocument();
    expect(screen.getByText('Run failed')).toBeInTheDocument();
    expect(screen.queryByText('Continuing run…')).not.toBeInTheDocument();
  });

  test('a finished followed run can be dismissed', async () => {
    shortenInterval(FOLLOW_MS);
    setup({
      pending: [pendingItem()],
      events: [
        { type: 'ApprovalRequested', sequence: 3, data: { toolCallId: 'call-1' } },
        { type: 'RunCompleted', sequence: 5 },
      ],
    });
    render(<ApprovalsPage onOpenRun={() => undefined} />);
    fireEvent.click(await screen.findByRole('button', { name: 'Review Send email' }));
    await screen.findByText('Run completed');

    const region = screen.getByRole('region', { name: 'Runs you decided' });
    fireEvent.click(within(region).getByRole('button', { name: /close/i }));
    await waitFor(() => expect(screen.queryByRole('region', { name: 'Runs you decided' })).not.toBeInTheDocument());
  });

  test('keeps the five most recent followed runs only', async () => {
    const items = [1, 2, 3, 4, 5, 6].map((n) => pendingItem({ runId: `run-${n}`, toolCallId: `call-${n}`, toolName: `tool_${n}` }));
    setup({ pending: items });
    render(<ApprovalsPage onOpenRun={() => undefined} />);

    await screen.findByRole('button', { name: 'Review Tool 6' });
    for (const n of [1, 2, 3, 4, 5, 6]) fireEvent.click(screen.getByRole('button', { name: `Review Tool ${n}` }));
    const region = await screen.findByRole('region', { name: 'Runs you decided' });
    await waitFor(() => expect(within(region).getAllByText(/^Approved Tool /).length).toBeGreaterThanOrEqual(5));
    await new Promise((resolve) => setTimeout(resolve, 300));
    expect(within(region).getAllByText(/^Approved Tool /)).toHaveLength(5);
  });

  test('does not start a new events request while the previous one is still waiting', async () => {
    // The poll interval is shortened, so several of them pass in a moment.
    shortenInterval(FOLLOW_MS);
    let eventReads = 0;
    mockApi.apiFetch.mockImplementation(async (url: string, init?: RequestInit) => {
      const method = init?.method ?? 'GET';
      if (url.startsWith('/api/lari/approvals/pending')) return response({ total: 1, truncated: false, items: [pendingItem()] });
      if (url.startsWith('/api/lari/approvals/history')) return response({ total: 0, truncated: false, items: [] });
      if (url.startsWith('/api/lari/approvals/background')) return response({}, 404);
      if (method === 'POST') return response({ message: 'ok' });
      if (url.includes('/events')) { eventReads += 1; return new Promise<Response>(() => undefined); }
      return response({}, 404);
    });
    render(<ApprovalsPage onOpenRun={() => undefined} />);
    fireEvent.click(await screen.findByRole('button', { name: 'Review Send email' }));
    await waitFor(() => expect(eventReads).toBe(1));
    await act(() => new Promise((resolve) => setTimeout(resolve, 200)));
    expect(eventReads).toBe(1);
  });

  test('offers a retry when the inbox cannot be loaded', async () => {
    mockApi.apiFetch.mockResolvedValue(response({ message: 'down' }, 503));
    render(<ApprovalsPage onOpenRun={() => undefined} />);
    expect(await screen.findByRole('button', { name: /retry/i })).toBeInTheDocument();
  });

  test('opens the chat on the session of a pending call and of a decided call', async () => {
    setup({ pending: [pendingItem()], history: [{ ...historyItem, sessionId: 'session-9' }] });
    const onOpenChat = vi.fn();
    render(<ApprovalsPage onOpenRun={() => undefined} onOpenChat={onOpenChat} />);

    await clickRowAction('Open chat', 'Send email');
    expect(onOpenChat).toHaveBeenCalledWith('session-1');

    fireEvent.click(await screen.findByRole('tab', { name: /History \(1\)/ }));
    await clickRowAction('Open chat', 'Delete rows');
    expect(onOpenChat).toHaveBeenLastCalledWith('session-9');
  });

  test('opens the full arguments of a pending call, with the hidden value in words and the cut notice', async () => {
    setup({
      pending: [pendingItem({
        arguments: { to: 'a@b.test', apiKey: '***', body: 'start…[truncated]' },
        argumentsTruncated: true,
        argumentsTruncatedFields: ['body'],
      })],
    });
    render(<ApprovalsPage onOpenRun={() => undefined} />);
    await screen.findByText('Send email');

    fireEvent.click(screen.getByRole('button', { name: 'View arguments (cut)' }));

    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).getByText('a@b.test')).toBeInTheDocument();
    expect(within(dialog).getByText('Hidden for safety')).toBeInTheDocument();
    expect(within(dialog).getByText('Part of this content was cut')).toBeInTheDocument();
    expect(within(dialog).getByText('The rest is not shown.')).toBeInTheDocument();
  });

  test('a pending call that shares no arguments has no arguments button and keeps its summary line', async () => {
    setup({ pending: [pendingItem({ arguments: null })] });
    render(<ApprovalsPage onOpenRun={() => undefined} />);
    await screen.findByText('Send email');

    expect(screen.queryByRole('button', { name: /View arguments/ })).toBeNull();
    expect(screen.getByText('Support agent wants to use Send email with to=a@b.test, apiKey=***.')).toBeInTheDocument();
  });

  test('offers no chat link for a call whose session is unknown or when the host gives no chat link', async () => {
    setup({ pending: [pendingItem({ sessionId: null })] });
    const { unmount } = render(<ApprovalsPage onOpenRun={() => undefined} onOpenChat={() => undefined} />);
    await screen.findByText('Send email');
    expect(screen.queryByRole('button', { name: 'More actions for Send email' })).toBeNull();
    unmount();

    setup({ pending: [pendingItem()] });
    render(<ApprovalsPage onOpenRun={() => undefined} />);
    await screen.findByText('Send email');
    expect(screen.queryByRole('button', { name: 'More actions for Send email' })).toBeNull();
  });

  test('the continuing-run panel opens the chat on the session of the decided call', async () => {
    setup({ pending: [pendingItem()] });
    const onOpenChat = vi.fn();
    render(<ApprovalsPage onOpenRun={() => undefined} onOpenChat={onOpenChat} />);

    fireEvent.click(await screen.findByRole('button', { name: 'Review Send email' }));
    expect(await screen.findByText('Continuing run…')).toBeInTheDocument();
    fireEvent.click(screen.getByRole('button', { name: 'Open chat' }));
    expect(onOpenChat).toHaveBeenCalledWith('session-1');
  });
});

describe('approvalsApi', () => {
  test('followedRunState stays continuing until the run ends or pauses again', () => {
    const requested = { type: 'ApprovalRequested', sequence: 3, data: { toolCallId: 'call-1' } };
    expect(followedRunState([requested], 'call-1')).toBe('continuing');
    expect(followedRunState([requested, { type: 'ToolCallStarted', sequence: 4 }], 'call-1')).toBe('continuing');
    expect(followedRunState([requested, { type: 'RunCompleted', sequence: 6 }], 'call-1')).toBe('completed');
    expect(followedRunState([requested, { type: 'RunFailed', sequence: 6 }], 'call-1')).toBe('failed');
    expect(followedRunState([requested, { type: 'RunCancelled', sequence: 6 }], 'call-1')).toBe('cancelled');
    expect(followedRunState([requested, { type: 'ApprovalRequested', sequence: 7, data: { toolCallId: 'call-2' } }], 'call-1')).toBe('waiting');
  });

  test('a lone BudgetExceeded or ContextLimitExceeded event ends the followed run as failed, with the reason', () => {
    const requested = { type: 'ApprovalRequested', sequence: 3, data: { toolCallId: 'call-1' } };
    expect(followedRunState([requested, { type: 'BudgetExceeded', sequence: 4 }], 'call-1')).toBe('failed');
    expect(followedRunState([requested, { type: 'ContextLimitExceeded', sequence: 4 }], 'call-1')).toBe('failed');
    expect(followedRunOutcome([requested, { type: 'BudgetExceeded', sequence: 4, message: 'Limit 10.' }], 'call-1').reason).toMatch(/budget limit.*Limit 10/);
    expect(followedRunOutcome([requested, { type: 'ContextLimitExceeded', sequence: 4 }], 'call-1').reason).toMatch(/context limit/);
  });

  test('a terminal event before the decided request does not end the run', () => {
    expect(followedRunState([
      { type: 'RunFailed', sequence: 1 },
      { type: 'ApprovalRequested', sequence: 3, data: { toolCallId: 'call-1' } },
    ], 'call-1')).toBe('continuing');
  });

  test('maps each failure status to a specific message', () => {
    expect(decisionFailureMessage(403, undefined, 'approve')).toMatch(/Administrator or Operator/);
    expect(decisionFailureMessage(404, undefined, 'approve')).toMatch(/no longer available/);
    expect(decisionFailureMessage(409, 'The approval expired', 'approve')).toMatch(/expired/);
    expect(decisionFailureMessage(409, 'Tool call is not awaiting a decision.', 'deny')).toMatch(/already decided/);
    expect(decisionFailureMessage(500, undefined, 'deny')).toBe('Could not deny the tool call (500).');
  });

  test('asks for confirmation on destructive and privileged calls only', () => {
    expect(needsApprovalConfirmation({ risk: 'Write', requiresPrivilege: false })).toBe(false);
    expect(needsApprovalConfirmation({ risk: 'Destructive', requiresPrivilege: false })).toBe(true);
    expect(needsApprovalConfirmation({ risk: 'Write', requiresPrivilege: true })).toBe(true);
  });
});

describe('ApprovalsPage plain sentences, batch approval and keyboard', () => {
  test('a short list shows no filters, a longer one does', async () => {
    setup({ pending: [pendingItem(), ...fillerCalls(4)] });
    const first = render(<ApprovalsPage onOpenRun={() => undefined} />);
    await screen.findByText('Send email');
    expect(screen.queryByLabelText('Filter by tool')).toBeNull();
    first.unmount();

    setup({ pending: [pendingItem(), ...fillerCalls(5)] });
    render(<ApprovalsPage onOpenRun={() => undefined} />);
    expect(await screen.findByLabelText('Filter by tool')).toBeInTheDocument();
  });

  test('each call reads as a sentence and the raw arguments are behind View arguments', async () => {
    setup({ pending: [pendingItem({ arguments: { subject: 'Welcome aboard', to: 'ana@example.com' }, argumentsSummary: 'raw summary' })] });
    render(<ApprovalsPage onOpenRun={() => undefined} />);

    expect(await screen.findByText('Support agent wants to use Send email with subject “Welcome aboard”, to “ana@example.com”.')).toBeInTheDocument();
    expect(screen.queryByText('raw summary')).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: 'View arguments' }));
    expect(await screen.findByRole('dialog')).toBeInTheDocument();
  });

  test('j moves to the next call and a approves it with the same request as the button', async () => {
    const calls = setup({ pending: [pendingItem(), pendingItem({ runId: 'run-2', toolCallId: 'call-2', toolName: 'create_ticket' })] });
    render(<ApprovalsPage onOpenRun={() => undefined} />);
    await screen.findByText('Send email');

    fireEvent.keyDown(document.body, { key: 'j' });
    fireEvent.keyDown(document.body, { key: 'j' });
    fireEvent.keyDown(document.body, { key: 'a' });

    await waitFor(() => expect(calls.some((call) => call.method === 'POST' && call.url.includes('/runs/run-2/approvals/call-2/approve'))).toBe(true));
    expect(calls.some((call) => call.url.includes('/runs/run-1/approvals/call-1/approve'))).toBe(false);
  });

  test('d opens the deny dialog for the call in focus, and keys typed in a field do nothing', async () => {
    const calls = setup({ pending: [pendingItem()] });
    render(<ApprovalsPage onOpenRun={() => undefined} />);
    await screen.findByText('Send email');

    fireEvent.keyDown(document.body, { key: 'k' });
    fireEvent.keyDown(document.body, { key: 'd' });
    expect(await screen.findByRole('dialog')).toHaveTextContent('Deny Send email'.replace('Send email', 'Send email'));
    const reason = screen.getByLabelText('Reason for denying');
    fireEvent.keyDown(reason, { key: 'a' });
    expect(calls.some((call) => call.url.endsWith('/approve'))).toBe(false);
  });

  test('approves the ticked low-risk calls together and never offers a tick for a destructive one', async () => {
    const calls = setup({ pending: [pendingItem(), pendingItem({ runId: 'run-2', toolCallId: 'call-2', toolName: 'create_ticket', risk: 'ReadOnly' }), pendingItem({ runId: 'run-3', toolCallId: 'call-3', toolName: 'delete_rows', risk: 'Destructive' })] });
    render(<ApprovalsPage onOpenRun={() => undefined} />);
    await screen.findByText('Delete rows');

    const ticks = screen.getAllByRole('checkbox');
    expect(ticks).toHaveLength(2);
    ticks.forEach((tick) => fireEvent.click(tick));
    fireEvent.click(await screen.findByRole('button', { name: /Approve selected/ }));

    await waitFor(() => expect(calls.filter((call) => call.method === 'POST' && call.url.endsWith('/approve'))).toHaveLength(2));
    expect(calls.some((call) => call.url.includes('/runs/run-3/'))).toBe(false);
  });
});

describe('ApprovalsPage opened by address', () => {
  const open = (query: string) => {
    window.history.replaceState(null, '', `/approvals${query}`);
    return render(<ApprovalsPage onOpenRun={() => undefined} />);
  };

  test('shows only the decisions already taken, with no pending queue', async () => {
    setup({ pending: [pendingItem()], history: [historyItem] });
    open('?only=history');
    expect((await screen.findAllByText('wrong table')).length).toBeGreaterThan(0);
    expect(screen.queryByRole('tab')).toBeNull();
    expect(screen.queryByRole('button', { name: 'Approve' })).toBeNull();
    expect(screen.queryByRole('button', { name: /Refresh/ })).toBeNull();
    window.history.replaceState(null, '', '/');
  });

  test('reviews one request: its content opens and the others are left out', async () => {
    setup({ pending: [pendingItem(), pendingItem({ runId: 'run-2', toolCallId: 'call-2', toolName: 'other_tool' })] });
    open('?request=run-1:call-1');
    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).getByRole('button', { name: 'Approve this request' })).toBeInTheDocument();
    expect(screen.queryByText(/other tool/i)).toBeNull();
    window.history.replaceState(null, '', '/');
  });
});

test('requests of tests stay out of the queue, which says how many are hidden', async () => {
  testsVisibility.set(false);
  setup({ pending: [pendingItem(), pendingItem({ runId: 'run-qa', toolCallId: 'call-qa', toolName: 'qa_probe' })] });
  render(<ApprovalsPage onOpenRun={() => undefined} />);

  expect(await screen.findByText('1 test request is hidden.')).toBeInTheDocument();
  expect(screen.getByRole('tab', { name: /Pending \(1\)/ })).toBeInTheDocument();
  expect(screen.queryByRole('button', { name: /Qa probe|qa_probe/ })).toBeNull();
  fireEvent.click(screen.getByRole('switch', { name: /Show tests/ }));
  expect(screen.getByRole('tab', { name: /Pending \(2\)/ })).toBeInTheDocument();
  testsVisibility.set(false);
});
