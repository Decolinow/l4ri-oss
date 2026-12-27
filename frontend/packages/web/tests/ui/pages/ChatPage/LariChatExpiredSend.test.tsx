import React from 'react';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { beforeEach, expect, test, vi } from 'vitest';
import LariChat from '../../../../dist/pages/ChatPage/LariChat.js';

// The session expires as a new conversation is sent: the person signs in again, which mounts the chat anew, and sends again.
vi.setConfig({ testTimeout: 20000 });

const chatMocks = vi.hoisted(() => ({ startRun: vi.fn(), apiFetch: vi.fn() }));

vi.mock('../../../../dist/hooks/useLari.js', () => ({
  useLari: () => ({
    isRunning: false,
    error: null,
    connectionStatus: 'connected',
    startRun: chatMocks.startRun,
    approveTool: vi.fn(),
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

const json = (value: unknown) => ({ ok: true, status: 200, json: async () => value } as Response);

beforeEach(() => {
  chatMocks.apiFetch.mockReset().mockImplementation(async (path: string) => {
    if (path.endsWith('/active-run')) return { ok: true, status: 204, json: async () => null } as Response;
    return json([]);
  });
  chatMocks.startRun.mockReset();
});

const send = (text: string) => {
  fireEvent.change(screen.getByLabelText('Message'), { target: { value: text } });
  fireEvent.click(screen.getByRole('button', { name: 'Send message' }));
};

test('a message refused for an expired session and sent again after signing in opens one conversation', async () => {
  // What the run request does on a 401: nothing is created on the server and the call fails.
  chatMocks.startRun
    .mockRejectedValueOnce(Object.assign(new Error('Your session has expired. Sign in again.'), { status: 401 }))
    .mockResolvedValue({ runId: 'run-1', sessionId: 's1' });

  render(<LariChat />);
  send('Plan my week');
  await waitFor(() => expect((screen.getByLabelText('Message') as HTMLTextAreaElement).value).toBe('Plan my week'));
  // The screen does not send it again by itself.
  expect(chatMocks.startRun).toHaveBeenCalledTimes(1);

  cleanup();
  render(<LariChat />);
  send('Plan my week');
  await waitFor(() => expect(chatMocks.startRun).toHaveBeenCalledTimes(2));
  await waitFor(() => expect(screen.getAllByText('Plan my week')).toHaveLength(1));

  // The next message goes to the conversation just created, not to another new one.
  send('And the next one');
  await waitFor(() => expect(chatMocks.startRun).toHaveBeenCalledTimes(3));
  expect(chatMocks.startRun.mock.calls.map(([request]) => request.sessionId ?? null)).toEqual([null, null, 's1']);
});
