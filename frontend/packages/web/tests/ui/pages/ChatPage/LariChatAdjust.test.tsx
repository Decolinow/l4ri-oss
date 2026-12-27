import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { beforeEach, expect, test, vi } from 'vitest';
import LariChat from '../../../../dist/pages/ChatPage/LariChat.js';
import { changedArgumentNames, findAdjustableApproval, isApprovalText } from '../../../../dist/features/chat/pendingAdjustment.js';

const chatMocks = vi.hoisted(() => ({ startRun: vi.fn(), approveTool: vi.fn(), apiFetch: vi.fn() }));

vi.mock('../../../../dist/hooks/useLari.js', () => ({
  useLari: () => ({
    isRunning: false,
    error: null,
    connectionStatus: 'connected',
    startRun: chatMocks.startRun,
    approveTool: chatMocks.approveTool,
    resetRunState: vi.fn(),
    reconnect: vi.fn(),
  }),
}));

vi.mock('../../../../dist/app/AuthContext.js', () => ({
  useAuth: () => ({
    profile: { userId: 'user-1', tenantId: 'default', displayName: 'Ada Lovelace', roles: [], permissions: [] },
    accessToken: 'test-token',
    apiFetch: chatMocks.apiFetch,
  }),
}));

const history = [
  { id: 'u1', role: 'user', content: 'Make the video', createdAt: '2026-12-26T10:00:00Z', sequence: 1, runId: 'run-1' },
  { id: 'a1', role: 'assistant', content: '', createdAt: '2026-12-26T10:00:09Z', sequence: 2, runId: 'run-1' },
];
const events = [{
  eventId: 'e1', type: 'ApprovalRequested', runId: 'run-1', sequence: 3, data: { toolCallId: 'call-1', toolName: 'video_story_start' },
}];

const json = (value: unknown) => ({ ok: true, status: 200, json: async () => value } as Response);

beforeEach(() => {
  chatMocks.apiFetch.mockReset().mockImplementation(async (path: string) => {
    if (path === '/api/lari/Sessions') return json([{ id: 's1', title: 'Video' }]);
    if (path.endsWith('/active-run')) return { ok: true, status: 204, json: async () => null } as Response;
    if (path.endsWith('/history/events')) return json(events);
    if (path.endsWith('/history')) return json(history);
    return json([]);
  });
  chatMocks.startRun.mockReset();
  chatMocks.approveTool.mockReset().mockResolvedValue(undefined);
});

test('typed text declines the waiting call with the text as the reason, even when it says yes', async () => {
  render(<LariChat initialSessionId="s1" />);
  const composer = await screen.findByPlaceholderText('Write what to change...');

  fireEvent.change(composer, { target: { value: 'yes, approve it' } });
  fireEvent.click(screen.getByRole('button', { name: 'Send message' }));

  await waitFor(() => expect(chatMocks.approveTool).toHaveBeenCalled());
  const [runId, toolCallId, approved, , values] = chatMocks.approveTool.mock.calls[0];
  expect([runId, toolCallId, approved, values]).toEqual(['run-1', 'call-1', false, { reason: 'yes, approve it' }]);
  expect(chatMocks.startRun).not.toHaveBeenCalled();
  // The words stay on the screen as the person's own, with why they approved nothing.
  expect(await screen.findByText(/A message never approves/)).toBeInTheDocument();
});

test('a change that brings no new proposal is sent saying which request it changes', async () => {
  chatMocks.startRun.mockResolvedValue({ runId: 'run-2' });
  // The refusal ends the run with no new proposal.
  chatMocks.approveTool.mockImplementation(async (runId: string, toolCallId: string, _approved: boolean, onEvent: (event: unknown) => void) => {
    onEvent({ eventId: 'e2', type: 'ToolCallFailed', runId, sequence: 4, data: { toolCallId, rejected: true } });
    onEvent({ eventId: 'e3', type: 'RunCompleted', runId, sequence: 5 });
  });
  render(<LariChat initialSessionId="s1" />);
  const composer = await screen.findByPlaceholderText('Write what to change...');

  fireEvent.change(composer, { target: { value: 'change the name to Spring' } });
  fireEvent.click(screen.getByRole('button', { name: 'Send message' }));

  await waitFor(() => expect(chatMocks.startRun).toHaveBeenCalled());
  const { input, adjusts } = chatMocks.startRun.mock.calls[0][0];
  expect(input).toBe('change the name to Spring');
  expect(adjusts).toEqual({ runId: 'run-1', toolCallId: 'call-1' });
});

test('a change that ends with no new request says it was not applied and offers to redo the request', async () => {
  chatMocks.startRun.mockResolvedValue({ runId: 'run-2' });
  chatMocks.approveTool.mockImplementation(async (runId: string, toolCallId: string, _approved: boolean, onEvent: (event: unknown) => void) => {
    onEvent({ eventId: 'e2', type: 'ToolCallFailed', runId, sequence: 4, data: { toolCallId, rejected: true } });
    onEvent({ eventId: 'e3', type: 'RunCompleted', runId, sequence: 5 });
  });
  render(<LariChat initialSessionId="s1" />);
  const composer = await screen.findByPlaceholderText('Write what to change...');

  fireEvent.change(composer, { target: { value: 'change the name to Spring' } });
  fireEvent.click(screen.getByRole('button', { name: 'Send message' }));

  expect(await screen.findByText(/I could not apply the change “change the name to Spring”/)).toBeInTheDocument();
  chatMocks.startRun.mockClear();
  fireEvent.click(screen.getByRole('button', { name: 'Redo the request' }));
  await waitFor(() => expect(chatMocks.startRun).toHaveBeenCalled());
  expect(chatMocks.startRun.mock.calls[0][0].input).toBe('Make the video');
});

test('only the arguments that differ are reported as changed', () => {
  expect(changedArgumentNames('{"name":"Summer","channel":"instagram"}', '{"name":"Spring","channel":"instagram"}')).toEqual(['name']);
});

test.each([['aprovo, sim, pode fazer', true], ['Faça!', true], ['pode fazer, mas troque o setor', false], ['', false]])(
  '%s is only a yes: %s', (text, yes) => {
    expect(isApprovalText(text)).toBe(yes);
  });

test('with two calls waiting typed text is tied to none', () => {
  const tool = (id: string) => ({ id, name: 'x', status: 'pending_approval' });
  const messages = [{ id: 'a1', role: 'assistant', content: '', toolCalls: [tool('1'), tool('2')] }];

  expect(findAdjustableApproval(messages as never)).toBeNull();
});
