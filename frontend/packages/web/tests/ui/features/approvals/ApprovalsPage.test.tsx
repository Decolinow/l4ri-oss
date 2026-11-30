import React from 'react';
import { beforeEach, describe, expect, test, vi } from 'vitest';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { clickRowAction } from '../../rowActionHelper';
import { ApprovalsPage } from '../../../../dist/features/approvals/ApprovalsPage.js';
import {
  decisionFailureMessage,
  followedRunOutcome,
  followedRunState,
  needsApprovalConfirmation,
} from '../../../../dist/features/approvals/approvalsApi.js';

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

describe('ApprovalsPage', () => {
  test('lists pending approvals with tool, risk, masked arguments, agent and requester', async () => {
    setup({ pending: [pendingItem()] });
    render(<ApprovalsPage onOpenRun={() => undefined} />);

    expect(await screen.findByText('send_email')).toBeInTheDocument();
    expect(screen.getByText('Risk: writes data')).toBeInTheDocument();
    expect(screen.getByText('to=a@b.test, apiKey=***')).toBeInTheDocument();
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
    await screen.findByText('delete_rows');
    expect(screen.getAllByText('Read only')).toHaveLength(1);
    expect(screen.queryByText('Risk: read only')).not.toBeInTheDocument();
  });

  test('the long explanation is a closed disclosure and the filters share one bar', async () => {
    setup({ pending: [pendingItem()] });
    const { container } = render(<ApprovalsPage onOpenRun={() => undefined} />);

    await screen.findByText('send_email');
    const details = container.querySelector('details.approvals-how-it-works') as HTMLDetailsElement;
    expect(details).not.toBeNull();
    expect(details.open).toBe(false);
    expect(within(details).getByText('How approvals work')).toBeInTheDocument();
    expect(container.querySelectorAll('.approvals-filters')).toHaveLength(1);
  });

  test('Approve and Deny carry visible labels, Approve first', async () => {
    setup({ pending: [pendingItem()] });
    render(<ApprovalsPage onOpenRun={() => undefined} />);

    const approve = await screen.findByRole('button', { name: 'Approve send_email' });
    const deny = screen.getByRole('button', { name: 'Deny send_email' });
    expect(approve).toHaveTextContent('Approve');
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
    expect(await screen.findByText('delete_rows')).toBeInTheDocument();
    expect(screen.getByText('Denied')).toBeInTheDocument();
    expect(screen.getByText('admin-1')).toBeInTheDocument();
    expect(screen.getByText('wrong table')).toBeInTheDocument();
  });

  test('approves a low-risk call with the run-level endpoint and follows the run to completion', async () => {
    const calls = setup({
      pending: [pendingItem()],
      events: [
        { type: 'ApprovalRequested', sequence: 3, data: { toolCallId: 'call-1' } },
        { type: 'ToolCallStarted', sequence: 4 },
        { type: 'RunCompleted', sequence: 5 },
      ],
    });
    render(<ApprovalsPage onOpenRun={() => undefined} />);

    fireEvent.click(await screen.findByRole('button', { name: 'Approve send_email' }));

    await waitFor(() => expect(calls).toContainEqual({ method: 'POST', url: '/api/lari/runs/run-1/approvals/call-1/approve' }));
    expect(await screen.findByText('Approved send_email. The run is continuing.')).toBeInTheDocument();
    expect(await screen.findByText('Run completed', undefined, { timeout: 8000 })).toBeInTheDocument();
  });

  test('opens the run trace from the continuing-run panel', async () => {
    setup({ pending: [pendingItem()] });
    const onOpenRun = vi.fn();
    render(<ApprovalsPage onOpenRun={onOpenRun} />);

    fireEvent.click(await screen.findByRole('button', { name: 'Approve send_email' }));
    expect(await screen.findByText('Continuing run…')).toBeInTheDocument();
    fireEvent.click(screen.getByRole('button', { name: /open trace of the send_email run/i }));
    expect(onOpenRun).toHaveBeenCalledWith('run-1');
  });

  test('shows the friendly name of an API tool and keeps the technical name out of the labels', async () => {
    setup({ pending: [pendingItem({ toolName: 'api_issue_refund_01a2144487f9' })] });
    render(<ApprovalsPage onOpenRun={() => undefined} />);

    expect(await screen.findByText('Issue refund')).toBeInTheDocument();
    expect(screen.queryByText('api_issue_refund_01a2144487f9')).toBeNull();
    expect(screen.getByRole('button', { name: 'Approve Issue refund' })).toBeInTheDocument();
  });

  test('asks for confirmation before approving a destructive call, and sends nothing when cancelled', async () => {
    const calls = setup({ pending: [pendingItem({ toolName: 'delete_rows', risk: 'Destructive', toolCallId: 'call-2' })] });
    render(<ApprovalsPage onOpenRun={() => undefined} />);

    fireEvent.click(await screen.findByRole('button', { name: 'Approve delete_rows' }));
    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).getAllByText('Approve this tool call?').length).toBeGreaterThan(0);
    fireEvent.click(within(dialog).getByRole('button', { name: 'Cancel' }));

    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
    expect(calls.some((call) => call.method === 'POST')).toBe(false);
  });

  test('sends the approval after the confirmation is accepted', async () => {
    const calls = setup({ pending: [pendingItem({ toolName: 'delete_rows', risk: 'Destructive', toolCallId: 'call-2' })] });
    render(<ApprovalsPage onOpenRun={() => undefined} />);

    fireEvent.click(await screen.findByRole('button', { name: 'Approve delete_rows' }));
    const dialog = await screen.findByRole('dialog');
    fireEvent.click(within(dialog).getByRole('button', { name: 'Approve' }));

    await waitFor(() => expect(calls).toContainEqual({ method: 'POST', url: '/api/lari/runs/run-1/approvals/call-2/approve' }));
  });

  test('requires a reason to deny and sends it with the rejection', async () => {
    const calls = setup({ pending: [pendingItem()] });
    render(<ApprovalsPage onOpenRun={() => undefined} />);

    fireEvent.click(await screen.findByRole('button', { name: 'Deny send_email' }));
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
    expect(await screen.findByText('Denied send_email. The agent is told why.')).toBeInTheDocument();
  });

  test('says clearly when the call was already decided, and refreshes the list', async () => {
    const calls = setup({ pending: [pendingItem()], decision: () => response({ message: 'Tool call call-1 is not awaiting a decision.' }, 409) });
    render(<ApprovalsPage onOpenRun={() => undefined} />);

    fireEvent.click(await screen.findByRole('button', { name: 'Approve send_email' }));

    expect(await screen.findByRole('alert')).toHaveTextContent('Someone already decided this call');
    await waitFor(() => expect(calls.filter((call) => call.url.startsWith('/api/lari/approvals/pending')).length).toBeGreaterThan(1));
  });

  test('says clearly when an approval expired, or is no longer available to the user', async () => {
    setup({ pending: [pendingItem()], decision: () => response({ message: 'The approval expired before it was decided, so the run was ended.' }, 409) });
    const { unmount } = render(<ApprovalsPage onOpenRun={() => undefined} />);
    fireEvent.click(await screen.findByRole('button', { name: 'Approve send_email' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('expired before it was decided');
    unmount();

    setup({ pending: [pendingItem()], decision: () => response({}, 404) });
    render(<ApprovalsPage onOpenRun={() => undefined} />);
    fireEvent.click(await screen.findByRole('button', { name: 'Approve send_email' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('no longer available to you');
  });

  test('disables approving a privileged call the user may not approve, but still allows denying it', async () => {
    setup({ pending: [pendingItem({ toolName: 'wipe_disk', risk: 'Privileged', requiresPrivilege: true, canApprove: false })] });
    render(<ApprovalsPage onOpenRun={() => undefined} />);

    expect(await screen.findByRole('button', { name: 'Approve wipe_disk' })).toHaveAttribute('aria-disabled', 'true');
    expect(screen.getByRole('button', { name: 'Deny wipe_disk' })).toBeEnabled();
  });

  test('filters pending approvals by tool name', async () => {
    setup({ pending: [pendingItem(), pendingItem({ runId: 'run-2', toolCallId: 'call-3', toolName: 'delete_rows', risk: 'Destructive' })] });
    render(<ApprovalsPage onOpenRun={() => undefined} />);

    expect(await screen.findByText('delete_rows')).toBeInTheDocument();
    fireEvent.change(screen.getByLabelText('Filter by tool'), { target: { value: 'email' } });
    await waitFor(() => expect(screen.queryByText('delete_rows')).not.toBeInTheDocument());
    expect(screen.getByText('send_email')).toBeInTheDocument();
  });

  test('shows the server message of a 409 that is a rule refusal, not the already-decided text', async () => {
    setup({
      pending: [pendingItem()],
      decision: () => response({ message: "Tool call 'call-1' is privileged and cannot be approved by the user who requested the run." }, 409),
    });
    render(<ApprovalsPage onOpenRun={() => undefined} />);
    fireEvent.click(await screen.findByRole('button', { name: 'Approve send_email' }));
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

    fireEvent.click(await screen.findByRole('button', { name: 'Deny send_email' }));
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

    fireEvent.click(await screen.findByRole('button', { name: 'Approve send_email' }));
    await waitFor(() => expect(screen.getByRole('button', { name: 'Approve send_email' })).toHaveAttribute('aria-disabled', 'true'));
    fireEvent.click(screen.getByRole('button', { name: 'Approve create_card' }));
    await waitFor(() => expect(releases).toHaveLength(2));
    releases[1](response({ message: 'ok' }));
    await screen.findByText('Approved create_card. The run is continuing.');
    expect(screen.getByRole('button', { name: 'Approve send_email' })).toHaveAttribute('aria-disabled', 'true');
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
    expect(await screen.findByText('send_email')).toBeInTheDocument();
    expect(screen.queryByText('Background actions could not be loaded')).not.toBeInTheDocument();
  });

  test('ends the continuing-run panel with the reason when the run stops on a budget limit', async () => {
    setup({
      pending: [pendingItem()],
      events: [
        { type: 'ApprovalRequested', sequence: 3, data: { toolCallId: 'call-1' } },
        { type: 'BudgetExceeded', sequence: 5, message: 'Budget exceeded for Tokens.' },
      ],
    });
    render(<ApprovalsPage onOpenRun={() => undefined} />);
    fireEvent.click(await screen.findByRole('button', { name: 'Approve send_email' }));
    expect(await screen.findByText(/stopped because a budget limit was reached/, undefined, { timeout: 8000 })).toBeInTheDocument();
    expect(screen.getByText('Run failed')).toBeInTheDocument();
    expect(screen.queryByText('Continuing run…')).not.toBeInTheDocument();
  });

  test('a finished followed run can be dismissed', async () => {
    setup({
      pending: [pendingItem()],
      events: [
        { type: 'ApprovalRequested', sequence: 3, data: { toolCallId: 'call-1' } },
        { type: 'RunCompleted', sequence: 5 },
      ],
    });
    render(<ApprovalsPage onOpenRun={() => undefined} />);
    fireEvent.click(await screen.findByRole('button', { name: 'Approve send_email' }));
    await screen.findByText('Run completed', undefined, { timeout: 8000 });

    const region = screen.getByRole('region', { name: 'Runs you decided' });
    fireEvent.click(within(region).getByRole('button', { name: /close/i }));
    await waitFor(() => expect(screen.queryByRole('region', { name: 'Runs you decided' })).not.toBeInTheDocument());
  });

  test('keeps the five most recent followed runs only', async () => {
    const items = [1, 2, 3, 4, 5, 6].map((n) => pendingItem({ runId: `run-${n}`, toolCallId: `call-${n}`, toolName: `tool_${n}` }));
    setup({ pending: items });
    render(<ApprovalsPage onOpenRun={() => undefined} />);

    await screen.findByRole('button', { name: 'Approve tool_6' });
    for (const n of [1, 2, 3, 4, 5, 6]) fireEvent.click(screen.getByRole('button', { name: `Approve tool_${n}` }));
    const region = await screen.findByRole('region', { name: 'Runs you decided' });
    await waitFor(() => expect(within(region).getAllByText(/^Approved tool_/).length).toBeGreaterThanOrEqual(5));
    await new Promise((resolve) => setTimeout(resolve, 300));
    expect(within(region).getAllByText(/^Approved tool_/)).toHaveLength(5);
  }, 240000); // six rows are decided in one render of the antd table: slow in jsdom on a busy machine

  test('does not start a new events request while the previous one is still waiting', async () => {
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
    fireEvent.click(await screen.findByRole('button', { name: 'Approve send_email' }));
    await waitFor(() => expect(eventReads).toBe(1), { timeout: 8000 });
    await new Promise((resolve) => setTimeout(resolve, 5000));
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

    await clickRowAction('Open chat', 'send_email');
    expect(onOpenChat).toHaveBeenCalledWith('session-1');

    fireEvent.click(await screen.findByRole('tab', { name: /History \(1\)/ }));
    await clickRowAction('Open chat', 'delete_rows');
    expect(onOpenChat).toHaveBeenLastCalledWith('session-9');
  });

  test('offers no chat link for a call whose session is unknown or when the host gives no chat link', async () => {
    setup({ pending: [pendingItem({ sessionId: null })] });
    const { unmount } = render(<ApprovalsPage onOpenRun={() => undefined} onOpenChat={() => undefined} />);
    await screen.findByText('send_email');
    expect(screen.queryByRole('button', { name: 'More actions for send_email' })).toBeNull();
    unmount();

    setup({ pending: [pendingItem()] });
    render(<ApprovalsPage onOpenRun={() => undefined} />);
    await screen.findByText('send_email');
    expect(screen.queryByRole('button', { name: 'More actions for send_email' })).toBeNull();
  });

  test('the continuing-run panel opens the chat on the session of the decided call', async () => {
    setup({ pending: [pendingItem()] });
    const onOpenChat = vi.fn();
    render(<ApprovalsPage onOpenRun={() => undefined} onOpenChat={onOpenChat} />);

    fireEvent.click(await screen.findByRole('button', { name: 'Approve send_email' }));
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
    expect(decisionFailureMessage(403, undefined, 'approve')).toMatch(/privileged-approval permission/);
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
