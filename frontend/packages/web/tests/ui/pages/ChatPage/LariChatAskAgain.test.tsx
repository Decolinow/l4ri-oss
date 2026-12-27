import React from 'react';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { beforeEach, expect, test, vi } from 'vitest';
import LariChat from '../../../../dist/pages/ChatPage/LariChat.js';

// Asking again replaces the last answer, and editing a message replaces it and what came after it.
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

const history = [
  { id: 'u1', role: 'user', content: 'Write a poem', createdAt: '2026-12-13T10:00:00Z', sequence: 1, runId: 'run-1' },
  { id: 'a1', role: 'assistant', content: 'Roses are red.', createdAt: '2026-12-13T10:00:09Z', sequence: 2, runId: 'run-1' },
  { id: 'u2', role: 'user', content: 'Now about the sea', createdAt: '2026-12-13T10:01:00Z', sequence: 3, runId: 'run-2' },
  { id: 'a2', role: 'assistant', content: 'Waves are blue.', createdAt: '2026-12-13T10:01:09Z', sequence: 4, runId: 'run-2' },
];

const json = (value: unknown) => ({ ok: true, status: 200, json: async () => value } as Response);

const discards = () => chatMocks.apiFetch.mock.calls
  .filter(([path]) => String(path).endsWith('/history/discard'))
  .map(([, init]) => JSON.parse(String((init as RequestInit).body)) as Record<string, string>);

let discardStatus = 200;

beforeEach(() => {
  discardStatus = 200;
  chatMocks.apiFetch.mockReset().mockImplementation(async (path: string) => {
    if (path === '/api/lari/Sessions') return json([{ id: 's1', title: 'Poems' }]);
    if (path.endsWith('/active-run')) return { ok: true, status: 204, json: async () => null } as Response;
    if (path.endsWith('/history/discard')) {
      return { ok: discardStatus === 200, status: discardStatus, json: async () => ({ messages: 2, runs: 1 }) } as Response;
    }
    if (path.endsWith('/history')) return json(history);
    return json([]);
  });
  chatMocks.startRun.mockReset().mockResolvedValue({ runId: 'run-3', sessionId: 's1' });
});

const open = async () => {
  render(<LariChat initialSessionId="s1" />);
  await screen.findByText('Waves are blue.');
};
const composer = () => screen.getByLabelText('Message') as HTMLTextAreaElement;
const send = () => fireEvent.click(screen.getByRole('button', { name: 'Send message' }));
const edit = (index: number) => fireEvent.click(
  within(screen.getAllByRole('article', { name: 'Your message' })[index]).getByRole('button', { name: 'Edit message' }));

test('asking again discards the last turn and sends its question again, and the draft stays', async () => {
  await open();
  fireEvent.change(composer(), { target: { value: 'half written' } });

  expect(screen.getAllByRole('button', { name: 'Ask again' })).toHaveLength(1);
  fireEvent.click(screen.getByRole('button', { name: 'Ask again' }));

  await waitFor(() => expect(chatMocks.startRun).toHaveBeenCalledTimes(1));
  expect(discards()).toEqual([{ runId: 'run-2' }]);
  expect(chatMocks.startRun.mock.calls[0][0]).toMatchObject({ input: 'Now about the sea', sessionId: 's1' });
  expect(screen.queryByText('Waves are blue.')).not.toBeInTheDocument();
  expect(screen.getAllByText('Now about the sea')).toHaveLength(1);
  expect(composer().value).toBe('half written');
});

test('when the discard is refused nothing is sent and the answer stays', async () => {
  await open();
  discardStatus = 409;

  fireEvent.click(screen.getByRole('button', { name: 'Ask again' }));

  await screen.findByText(/could not be replaced/);
  expect(chatMocks.startRun).not.toHaveBeenCalled();
  expect(screen.getByText('Waves are blue.')).toBeInTheDocument();
});

test('an edited message replaces itself and what came after it when it is sent', async () => {
  await open();

  edit(0);
  await waitFor(() => expect(composer().value).toBe('Write a poem'));
  expect(composer()).toHaveFocus();
  expect(discards()).toEqual([]);
  expect(screen.getByText(/replaces it and everything after it/)).toBeInTheDocument();

  fireEvent.change(composer(), { target: { value: 'Write a haiku' } });
  send();

  await waitFor(() => expect(chatMocks.startRun).toHaveBeenCalledTimes(1));
  expect(discards()).toEqual([{ runId: 'run-1' }]);
  expect(chatMocks.startRun.mock.calls[0][0]).toMatchObject({ input: 'Write a haiku', sessionId: 's1' });
  expect(screen.queryByText('Waves are blue.')).not.toBeInTheDocument();
  expect(screen.queryByText('Roses are red.')).not.toBeInTheDocument();
  expect(screen.queryByText(/replaces it and everything after it/)).not.toBeInTheDocument();
});

test('cancelling an edit empties the composer and keeps the conversation', async () => {
  await open();
  edit(1);
  await waitFor(() => expect(composer().value).toBe('Now about the sea'));

  fireEvent.click(screen.getByRole('button', { name: 'Cancel edit' }));

  expect(composer().value).toBe('');
  expect(discards()).toEqual([]);
  expect(screen.getByText('Waves are blue.')).toBeInTheDocument();
});

test('editing a message asks before it replaces a draft', async () => {
  await open();
  fireEvent.change(composer(), { target: { value: 'half written' } });

  edit(0);

  const dialog = await screen.findByRole('dialog');
  expect(composer().value).toBe('half written');
  fireEvent.click(within(dialog).getByRole('button', { name: 'Cancel' }));
  expect(composer().value).toBe('half written');
});
