import React from 'react';
import { beforeEach, describe, expect, test, vi } from 'vitest';
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { clickRowAction } from '../../rowActionHelper';
import { ApprovalsPage } from '../../../../dist/features/approvals/ApprovalsPage.js';
import {
  BackgroundActionDrawer,
  BackgroundKindBadge,
  CopyActionId,
  timelineLabel,
} from '../../../../dist/features/approvals/BackgroundActionParts.js';
import {
  backgroundActionUrl,
  backgroundDecisionFailureMessage,
  backgroundListUrl,
  filterRows,
  historyRows,
  isActiveBackgroundStatus,
  pendingRows,
} from '../../../../dist/features/approvals/backgroundActionsApi.js';

vi.setConfig({ testTimeout: 60000 });

const mockApi = vi.hoisted(() => ({ apiFetch: vi.fn() }));

vi.mock('../../../../dist/app/AuthContext.js', () => ({
  useAuth: () => ({ apiFetch: mockApi.apiFetch }),
}));

const response = (payload: unknown, status = 200) => ({
  ok: status >= 200 && status < 300,
  status,
  headers: new Headers(),
  json: async () => payload,
}) as unknown as Response;

const ID = 'bga_AAAAAAAAAAAAAAAAAAAAAA';

const action = (overrides: Record<string, unknown> = {}) => ({
  id: ID,
  kind: 'background',
  status: 'PendingApproval',
  toolName: 'send_report',
  risk: 'Write',
  annotation: null,
  argumentsSummary: 'to=ana@example.com',
  agentId: 'agent-1',
  agentName: 'Reporter',
  runId: 'run-7',
  rootRunId: null,
  sessionId: 'session-1',
  requestedBy: 'user-1',
  requestedAt: '2026-11-25T10:00:00Z',
  expiresAt: '2026-12-02T10:00:00Z',
  requiresApproval: true,
  decidedBy: null,
  decidedAt: null,
  decisionReason: null,
  startedAt: null,
  finishedAt: null,
  attempts: 0,
  result: null,
  resultTruncated: false,
  resultReference: null,
  error: null,
  errorCode: null,
  requiresPrivilege: false,
  canApprove: true,
  canCancel: true,
  ...overrides,
});

const inlinePending = (overrides: Record<string, unknown> = {}) => ({
  runId: 'run-1', agentId: 'agent-2', agentName: 'Support agent', toolCallId: 'call-1', toolName: 'send_email', risk: 'Write',
  kind: 'tool', argumentsSummary: 'to=a@b.test', requestedBy: 'user-1', requestedAt: '2026-11-25T09:00:00Z', expiresAt: null,
  requiresPrivilege: false, canApprove: true, ...overrides,
});

interface Setup {
  pending?: unknown[];
  history?: unknown[];
  bgPending?: unknown[];
  bgHistory?: unknown[];
  detail?: unknown;
  decision?: (url: string, body: unknown) => Response;
  backgroundDown?: boolean;
}

function setup(options: Setup = {}) {
  const calls: { method: string; url: string; body?: any }[] = [];
  mockApi.apiFetch.mockImplementation(async (url: string, init?: RequestInit) => {
    const method = init?.method ?? 'GET';
    const body = typeof init?.body === 'string' ? JSON.parse(init.body) : undefined;
    calls.push({ method, url, body });
    if (url.startsWith('/api/lari/approvals/pending')) return response({ total: (options.pending ?? []).length, truncated: false, items: options.pending ?? [] });
    if (url.startsWith('/api/lari/approvals/history')) return response({ total: (options.history ?? []).length, truncated: false, items: options.history ?? [] });
    if (url.startsWith('/api/lari/approvals/background?view=pending')) {
      return options.backgroundDown ? response({ message: 'nope' }, 404) : response({ items: options.bgPending ?? [], hasMore: false, limit: 100, offset: 0 });
    }
    if (url.startsWith('/api/lari/approvals/background?view=history')) {
      return options.backgroundDown ? response({ message: 'nope' }, 404) : response({ items: options.bgHistory ?? [], hasMore: false, limit: 100, offset: 0 });
    }
    if (url.startsWith('/api/lari/approvals/background/') && method === 'POST') {
      return options.decision ? options.decision(url, body) : response({ message: 'ok' });
    }
    if (url.startsWith('/api/lari/approvals/background/')) return response(options.detail ?? { action: action(), timeline: [] });
    if (url.startsWith('/api/admin/users')) return response({ message: 'Forbidden' }, 403);
    return response({}, 404);
  });
  return calls;
}

beforeEach(() => {
  vi.clearAllMocks();
});

/** Opens the request from the row and approves it there. */
async function approveFromDrawer() {
  fireEvent.click(await screen.findByRole('button', { name: 'Review Send report' }));
  const drawer = await screen.findByRole('dialog');
  const approve = within(drawer).getByRole('button', { name: /Approve$/ });
  await waitFor(() => expect(approve).toBeEnabled());
  fireEvent.click(approve);
}

describe('background actions in the approvals inbox', () => {
  test('lists a background action next to an inline approval with a Background badge, status, id and arguments', async () => {
    setup({ pending: [inlinePending()], bgPending: [action()] });
    render(<ApprovalsPage onOpenRun={() => undefined} />);

    expect(await screen.findByText('Send report')).toBeInTheDocument();
    expect(screen.getByText('Send email')).toBeInTheDocument();
    expect(screen.getByText('Background')).toBeInTheDocument();
    expect(screen.getByText(ID)).toBeInTheDocument();
    expect(screen.getByText(/wants to use .* with to=ana@example\.com\./)).toBeInTheDocument();
    expect(screen.getByText('Reporter')).toBeInTheDocument();
    expect(screen.getByRole('tab', { name: /Pending \(2\)/ })).toBeInTheDocument();
  });

  test('orders the pending list oldest first, as the inline queue always did', async () => {
    setup({ pending: [inlinePending()], bgPending: [action()] });
    render(<ApprovalsPage onOpenRun={() => undefined} />);

    await screen.findByText('Send report');
    const names = Array.from(document.querySelectorAll('.lari-list-row')).map((row) => row.textContent ?? '');
    const bgIndex = names.findIndex((text) => text.includes('Send report'));
    const inlineIndex = names.findIndex((text) => text.includes('Send email'));
    expect(bgIndex).toBeGreaterThan(-1);
    expect(inlineIndex).toBeLessThan(bgIndex);
  });

  test('still shows the inline approvals when the background endpoint is not available', async () => {
    setup({ pending: [inlinePending()], backgroundDown: true });
    render(<ApprovalsPage onOpenRun={() => undefined} />);

    expect(await screen.findByText('Send email')).toBeInTheDocument();
    expect(screen.queryByText('Background')).not.toBeInTheDocument();
  });

  test('approves a background action through the background endpoint, without following any run', async () => {
    const calls = setup({ bgPending: [action()] });
    render(<ApprovalsPage onOpenRun={() => undefined} />);

    await approveFromDrawer();

    await waitFor(() => expect(calls).toContainEqual({ method: 'POST', url: `/api/lari/approvals/background/${ID}/approve`, body: undefined }));
    expect(await screen.findByText(/Approved Send report\. It will run in the background/)).toBeInTheDocument();
    expect(screen.queryByText('Continuing run…')).not.toBeInTheDocument();
    expect(calls.some((call) => call.url.includes('/events'))).toBe(false);
  });

  test('asks for confirmation before approving a privileged background action', async () => {
    const privileged = action({ risk: 'Privileged', requiresPrivilege: true });
    const calls = setup({ bgPending: [privileged], detail: { action: privileged, timeline: [] } });
    render(<ApprovalsPage onOpenRun={() => undefined} />);

    await approveFromDrawer();
    await waitFor(() => expect(screen.queryAllByText('Approve this background action?').length).toBeGreaterThan(0));
    expect(calls.some((call) => call.method === 'POST')).toBe(false);
    const dialog = screen.getAllByRole('dialog').at(-1)!;
    fireEvent.click(within(dialog).getByRole('button', { name: /Approve$/ }));
    await waitFor(() => expect(calls.some((call) => call.url.endsWith('/approve'))).toBe(true));
  });

  test('requires a reason to deny a background action and sends it as JSON', async () => {
    const calls = setup({ bgPending: [action()] });
    render(<ApprovalsPage onOpenRun={() => undefined} />);

    fireEvent.click(await screen.findByRole('button', { name: 'Deny Send report' }));
    const dialog = await screen.findByRole('dialog');
    const submit = within(dialog).getByRole('button', { name: 'Deny action' });
    expect(submit).toBeDisabled();
    expect(within(dialog).getByText(/Required: Reason/)).toBeInTheDocument();
    expect(within(dialog).getByText(/The tool will not run/)).toBeInTheDocument();

    fireEvent.change(within(dialog).getByLabelText('Reason for denying'), { target: { value: 'wrong recipient' } });
    await waitFor(() => expect(submit).toBeEnabled());
    fireEvent.click(submit);

    await waitFor(() => expect(calls).toContainEqual({ method: 'POST', url: `/api/lari/approvals/background/${ID}/deny`, body: { reason: 'wrong recipient' } }));
    expect(await screen.findByText('Denied Send report. It will not run.')).toBeInTheDocument();
  });

  test('offers Cancel only while the action can still be withdrawn, and confirms it', async () => {
    const calls = setup({ bgPending: [action()], bgHistory: [action({ id: 'bga_BBBBBBBBBBBBBBBBBBBBBB', status: 'Succeeded', canCancel: false, canApprove: false, finishedAt: '2026-11-25T11:00:00Z', decidedBy: 'admin-1' })] });
    render(<ApprovalsPage onOpenRun={() => undefined} />);

    expect(await screen.findByRole('button', { name: 'More actions for Send report' })).toBeInTheDocument();
    fireEvent.click(screen.getByRole('tab', { name: /History/ }));
    await screen.findByText('Succeeded');
    expect(screen.queryByRole('button', { name: 'Cancel Send report' })).not.toBeInTheDocument();

    fireEvent.click(screen.getByRole('tab', { name: /Pending/ }));
    await clickRowAction('Cancel', 'Send report');
    const dialog = await screen.findByRole('dialog');
    fireEvent.click(within(dialog).getByRole('button', { name: 'Cancel action' }));
    await waitFor(() => expect(calls.some((call) => call.url === `/api/lari/approvals/background/${ID}/cancel`)).toBe(true));
    expect(await screen.findByText('Cancelled Send report. It will not run.')).toBeInTheDocument();
  });

  test('disables approving a privileged background action the user may not approve', async () => {
    setup({ bgPending: [action({ risk: 'Privileged', requiresPrivilege: true, canApprove: false })] });
    render(<ApprovalsPage onOpenRun={() => undefined} />);

    expect(await screen.findByRole('button', { name: 'Review Send report' })).toHaveAttribute('aria-disabled', 'true');
    expect(screen.getByRole('button', { name: 'Deny Send report' })).toBeEnabled();
  });

  test.each([
    [403, /Administrator or Operator/],
    [404, /no longer available to you/],
    [409, /Someone already decided this action/],
  ])('says clearly what a %i answer means and refreshes the list', async (status, message) => {
    const calls = setup({ bgPending: [action()], decision: () => response({ message: 'Action is no longer pending.' }, status as number) });
    render(<ApprovalsPage onOpenRun={() => undefined} />);

    await approveFromDrawer();

    expect(await screen.findByRole('alert')).toHaveTextContent(message as RegExp);
    await waitFor(() => expect(calls.filter((call) => call.url.startsWith('/api/lari/approvals/background?view=pending')).length).toBeGreaterThan(1));
  });

  test('opens the detail drawer with the timeline, result and decision, and copies the id', async () => {
    const writeText = vi.fn().mockResolvedValue(undefined);
    Object.defineProperty(navigator, 'clipboard', { value: { writeText }, configurable: true });
    const done = action({
      status: 'Succeeded', canCancel: false, canApprove: false, decidedBy: 'admin-1', decidedAt: '2026-11-25T10:05:00Z',
      startedAt: '2026-11-25T10:06:00Z', finishedAt: '2026-11-25T10:07:00Z', attempts: 1, result: 'report sent to ana', decisionReason: 'ok',
      resultTruncated: true, resultReference: 'tool-output/x.txt',
    });
    setup({
      bgHistory: [done],
      detail: {
        action: done,
        timeline: [
          { event: 'requested', at: '2026-11-25T10:00:00Z', by: 'user-1' },
          { event: 'approved', at: '2026-11-25T10:05:00Z', by: 'admin-1', detail: 'ok' },
          { event: 'started', at: '2026-11-25T10:06:00Z' },
          { event: 'succeeded', at: '2026-11-25T10:07:00Z' },
        ],
      },
    });
    render(<ApprovalsPage onOpenRun={() => undefined} />);

    fireEvent.click(await screen.findByRole('tab', { name: /History/ }));
    fireEvent.click(await screen.findByRole('button', { name: 'Details Send report' }));

    const drawer = await screen.findByRole('dialog');
    expect(await within(drawer).findByText('report sent to ana')).toBeInTheDocument();
    expect(within(drawer).getByText('Timeline')).toBeInTheDocument();
    await waitFor(() => expect(within(drawer).getAllByText('Succeeded').length).toBeGreaterThan(0));
    expect(within(drawer).getByText(/shortened and masked/)).toHaveTextContent('tool-output/x.txt');

    await act(async () => {
      fireEvent.click(within(drawer).getByRole('button', { name: `Copy action id ${ID}` }));
    });
    expect(writeText).toHaveBeenCalledWith(ID);
    expect(await within(drawer).findByText('Action id copied')).toBeInTheDocument();
  });

  test('the detail drawer reads the arguments as rows, with the hidden value in words and the cut notice', async () => {
    const done = action({
      status: 'Succeeded', canCancel: false, canApprove: false, decidedBy: 'admin-1', decidedAt: '2026-11-25T10:05:00Z', result: 'ok',
      arguments: { recipient: 'ana@example.com', token: '***', body: 'start…[truncated]' },
      argumentsTruncated: true,
      argumentsTruncatedFields: ['body'],
    });
    setup({ bgHistory: [done], detail: { action: done, timeline: [] } });
    render(<ApprovalsPage onOpenRun={() => undefined} />);

    fireEvent.click(await screen.findByRole('tab', { name: /History/ }));
    fireEvent.click(await screen.findByRole('button', { name: 'Details Send report' }));

    const drawer = await screen.findByRole('dialog');
    expect(await within(drawer).findByText('ana@example.com')).toBeInTheDocument();
    expect(within(drawer).getByText('Hidden for safety')).toBeInTheDocument();
    expect(within(drawer).getByText('Part of this content was cut')).toBeInTheDocument();
  });

  test('filters by kind and by background status', async () => {
    const filler = Array.from({ length: 4 }, (_, index) => inlinePending({ toolCallId: `call-f${index}`, toolName: `ping_${index}` }));
    setup({ pending: [inlinePending(), ...filler], bgPending: [action()], bgHistory: [action({ id: 'bga_CCCCCCCCCCCCCCCCCCCCCC', status: 'Failed', toolName: 'sync_crm', error: 'boom', canCancel: false, finishedAt: '2026-11-25T11:00:00Z' })] });
    render(<ApprovalsPage onOpenRun={() => undefined} />);

    await screen.findByText('Send report');
    fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Filter by kind' }));
    fireEvent.click(await screen.findByTitle('Inline'));
    await waitFor(() => expect(screen.queryByText('Send report')).not.toBeInTheDocument());
    expect(screen.getByText('Send email')).toBeInTheDocument();
    expect(screen.queryByRole('combobox', { name: 'Filter by background status' })).not.toBeInTheDocument();

    fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Filter by kind' }));
    fireEvent.click(await screen.findByTitle('Background'));
    await waitFor(() => expect(screen.queryByText('Send email')).not.toBeInTheDocument());
    expect(screen.getByText('Send report')).toBeInTheDocument();
    expect(screen.getByRole('combobox', { name: 'Filter by background status' })).toBeInTheDocument();
  });
});

describe('background action drawer', () => {
  const renderDrawer = (overrides: Record<string, unknown> = {}) => render(
    <BackgroundActionDrawer
      action={action(overrides) as never}
      detail={null}
      userName={(id) => id ?? '—'}
      busy={false}
      onClose={() => undefined}
      onApprove={() => undefined}
      onDeny={() => undefined}
      onCancel={() => undefined}
      onOpenRun={() => undefined}
    />,
  );

  test('has one close control, at the right of the header', () => {
    renderDrawer();
    expect(screen.getAllByRole('button', { name: /^close$/i })).toHaveLength(1);
  });

  test('puts Deny on the left and the primary Approve on the right of the footer', () => {
    renderDrawer({ canCancel: false });
    const footer = document.querySelector('.approvals-drawer-footer') as HTMLElement;
    const buttons = within(footer).getAllByRole('button').map((button) => button.textContent?.trim());
    expect(buttons).toEqual(['Deny', 'Approve']);
    expect(within(footer).getByRole('button', { name: /Approve$/ })).toHaveClass('ant-btn-primary');
  });

  test('shows the risk as words and the exposed tool id as a copy chip', () => {
    renderDrawer({ risk: 'ReadOnly', toolName: 'api_issue_refund_01a2144487f9' });
    const drawer = screen.getByRole('dialog');
    expect(within(drawer).queryByText('ReadOnly')).not.toBeInTheDocument();
    expect(within(drawer).getByText('Read only')).toBeInTheDocument();
    expect(within(drawer).getByText('api_issue_refund_01a2144487f9')).toHaveClass('lari-copy-chip__value');
    expect(within(drawer).getByRole('button', { name: 'Copy tool id' })).toBeInTheDocument();
  });

  test('keeps View trace out of the footer', () => {
    renderDrawer();
    const footer = document.querySelector('.approvals-drawer-footer') as HTMLElement;
    expect(within(footer).queryByRole('button', { name: /View trace/ })).toBeNull();
    expect(within(screen.getByRole('dialog')).getByRole('button', { name: /View trace/ })).toBeInTheDocument();
  });
});

describe('background action parts', () => {
  test('the badge and the status labels', () => {
    render(<BackgroundKindBadge />);
    expect(screen.getByText('Background')).toBeInTheDocument();
  });

  test('CopyActionId copies the id and announces it politely', async () => {
    const writeText = vi.fn().mockResolvedValue(undefined);
    Object.defineProperty(navigator, 'clipboard', { value: { writeText }, configurable: true });
    render(<CopyActionId id={ID} />);

    expect(screen.getByRole('status')).toHaveAttribute('aria-live', 'polite');
    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: `Copy action id ${ID}` }));
    });
    expect(writeText).toHaveBeenCalledWith(ID);
    expect(screen.getByRole('status')).toHaveTextContent('Action id copied');
  });

  test('CopyActionId survives an unavailable clipboard', async () => {
    Object.defineProperty(navigator, 'clipboard', { value: { writeText: vi.fn().mockRejectedValue(new Error('denied')) }, configurable: true });
    render(<CopyActionId id={ID} />);
    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: `Copy action id ${ID}` }));
    });
    expect(screen.getByRole('status')).toHaveTextContent('');
  });

  test('the drawer offers approve, deny and cancel for a pending action, and nothing but the trace for a finished one', () => {
    const handlers = { onApprove: vi.fn(), onDeny: vi.fn(), onCancel: vi.fn(), onOpenRun: vi.fn(), onClose: vi.fn() };
    const { unmount } = render(
      <BackgroundActionDrawer action={action() as never} detail={null} userName={(id) => id ?? '—'} busy={false} {...handlers} />,
    );
    fireEvent.click(screen.getByRole('button', { name: /Approve$/ }));
    fireEvent.click(screen.getByRole('button', { name: /Deny$/ }));
    fireEvent.click(screen.getByRole('button', { name: 'Cancel action' }));
    fireEvent.click(screen.getByRole('button', { name: /View trace$/ }));
    expect(handlers.onApprove).toHaveBeenCalledTimes(1);
    expect(handlers.onDeny).toHaveBeenCalledTimes(1);
    expect(handlers.onCancel).toHaveBeenCalledTimes(1);
    expect(handlers.onOpenRun).toHaveBeenCalledWith('run-7');
    unmount();

    render(
      <BackgroundActionDrawer
        action={action({ status: 'Failed', canCancel: false, canApprove: false, error: 'boom', errorCode: 'tool_failed' }) as never}
        detail={null}
        userName={(id) => id ?? '—'}
        busy={false}
        {...handlers}
      />,
    );
    expect(screen.queryByRole('button', { name: /Approve$/ })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /Deny$/ })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Cancel action' })).not.toBeInTheDocument();
    expect(screen.getByText('Error (tool_failed)')).toBeInTheDocument();
    expect(screen.getByText('boom')).toBeInTheDocument();
  });

  test('timeline labels', () => {
    expect(timelineLabel('cleared')).toBe('Queued without approval');
    expect(timelineLabel('denied')).toBe('Denied');
    expect(timelineLabel('other')).toBe('other');
  });
});

describe('backgroundActionsApi', () => {
  const inline = [
    { runId: 'r1', toolCallId: 'c1', toolName: 'a_tool', agentId: 'ag1', agentName: 'A', risk: 'Write', requestedBy: 'u', requestedAt: '2026-11-25T08:00:00Z', kind: 'tool', requiresPrivilege: false, canApprove: true },
  ] as never[];
  const decided = [
    { runId: 'r2', toolCallId: 'c2', toolName: 'b_tool', agentId: 'ag1', agentName: 'A', risk: 'Write', decision: 'approved', decidedAt: '2026-11-24T08:00:00Z' },
    { runId: 'r3', toolCallId: 'c3', toolName: 'c_tool', agentId: 'ag2', agentName: 'B', risk: 'Destructive', decision: 'rejected', decidedAt: '2026-11-23T08:00:00Z' },
  ] as never[];
  const background = [
    action({ id: 'bga_1', status: 'PendingApproval', requestedAt: '2026-11-25T09:00:00Z' }),
    action({ id: 'bga_2', status: 'Succeeded', toolName: 'done_tool', finishedAt: '2026-11-25T12:00:00Z', decidedBy: 'admin' }),
    action({ id: 'bga_3', status: 'Rejected', toolName: 'denied_tool', decidedAt: '2026-11-22T12:00:00Z', decidedBy: 'admin' }),
    action({ id: 'bga_4', status: 'Cancelled', toolName: 'cancelled_tool', decidedAt: '2026-11-21T12:00:00Z', decidedBy: 'admin' }),
  ] as never[];

  test('pending rows hold inline approvals and pending background actions only, oldest first', () => {
    const rows = pendingRows(inline, background);
    expect(rows.map((row) => row.key)).toEqual(['inline:r1:c1', 'background:bga_1']);
  });

  test('history rows hold decided inline approvals and non-pending background actions, newest first', () => {
    const rows = historyRows(decided, background);
    expect(rows.map((row) => row.key)).toEqual([
      'background:bga_2',
      expect.stringMatching(/^inline:r2:c2/),
      expect.stringMatching(/^inline:r3:c3/),
      'background:bga_3',
      'background:bga_4',
    ]);
  });

  test('filters by kind, status, risk, agent, tool and decision', () => {
    const rows = historyRows(decided, background);
    const keys = (filters: Parameters<typeof filterRows>[1]) => filterRows(rows, filters).map((row) => row.key);

    expect(keys({ kind: 'background' })).toHaveLength(3);
    expect(keys({ kind: 'inline' })).toHaveLength(2);
    expect(keys({ kind: 'all', status: 'Succeeded' })).toEqual(['background:bga_2']);
    expect(keys({ kind: 'all', risk: 'Destructive' })).toEqual([expect.stringMatching(/^inline:r3:c3/)]);
    expect(keys({ kind: 'all', agentId: 'ag2' })).toHaveLength(1);
    expect(keys({ kind: 'all', tool: 'DONE' })).toEqual(['background:bga_2']);
    expect(keys({ kind: 'all', decision: 'rejected' })).toEqual([expect.stringMatching(/^inline:r3:c3/), 'background:bga_3']);
    expect(keys({ kind: 'all', decision: 'approved' })).toEqual(['background:bga_2', expect.stringMatching(/^inline:r2:c2/)]);
    expect(keys({ kind: 'all', inRange: (at) => at.startsWith('2026-11-25') })).toEqual(['background:bga_2']);
  });

  test('builds the endpoint urls', () => {
    expect(backgroundListUrl('pending', 100)).toBe('/api/lari/approvals/background?view=pending&limit=100');
    expect(backgroundActionUrl(ID)).toBe(`/api/lari/approvals/background/${ID}`);
    expect(backgroundActionUrl(ID, 'deny')).toBe(`/api/lari/approvals/background/${ID}/deny`);
  });

  test('maps each failure status to a specific message', () => {
    expect(backgroundDecisionFailureMessage(400, undefined, 'deny')).toMatch(/reason is required/);
    expect(backgroundDecisionFailureMessage(403, undefined, 'approve')).toMatch(/Administrator or Operator/);
    expect(backgroundDecisionFailureMessage(404, undefined, 'approve')).toMatch(/no longer available/);
    expect(backgroundDecisionFailureMessage(409, 'The action expired before it was decided.', 'approve')).toMatch(/expired/);
    expect(backgroundDecisionFailureMessage(409, undefined, 'cancel')).toMatch(/already started or finished/);
    expect(backgroundDecisionFailureMessage(409, 'The action is privileged and cannot be approved by the user who requested it.', 'approve')).toBe('The action is privileged and cannot be approved by the user who requested it.');
    expect(backgroundDecisionFailureMessage(409, 'Action is no longer pending.', 'approve')).toMatch(/Someone already decided/);
    expect(backgroundDecisionFailureMessage(500, undefined, 'cancel')).toBe('Could not cancel the background action (500).');
  });

  test('knows which statuses are still in flight', () => {
    expect(['PendingApproval', 'Approved', 'Running'].every((s) => isActiveBackgroundStatus(s as never))).toBe(true);
    expect(['Succeeded', 'Failed', 'Rejected', 'Expired', 'Cancelled'].some((s) => isActiveBackgroundStatus(s as never))).toBe(false);
  });
});
