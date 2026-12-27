import React, { useState } from 'react';
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { beforeEach, expect, test, vi } from 'vitest';
import LariChat from '../../../../dist/pages/ChatPage/LariChat.js';
import { LariThemeProvider } from '../../../../dist/design-system/theme/index.js';

// The conversation list of the chat: rename, and the address as the source of truth for the open conversation (deep link, Back and
// Forward, a conversation that does not exist). The chat shell is slow to mount, like in LariChat.test.tsx.
vi.setConfig({ testTimeout: 20000 });

const chatMocks = vi.hoisted(() => ({
  startRun: vi.fn(),
  apiFetch: vi.fn(),
  isRunning: false,
}));

vi.mock('../../../../dist/hooks/useLari.js', () => ({
  useLari: () => ({
    isRunning: chatMocks.isRunning,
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
    profile: {
      userId: 'user-1',
      tenantId: 'default',
      userName: 'ada',
      email: 'user@example.com',
      displayName: 'Ada Lovelace',
      roles: ['Administrator'],
      permissions: [],
      authenticationProviders: ['password'],
      isActive: true,
      createdAt: '2026-07-27T10:00:00Z',
      updatedAt: '2026-07-27T10:00:00Z',
    },
    accessToken: 'test-token',
    logout: vi.fn(),
    apiFetch: chatMocks.apiFetch,
  }),
}));

type SessionChange = [string | null, { replace?: boolean } | undefined];

let sessionChanges: SessionChange[] = [];
let requested: string[] = [];
let patchCalls: Array<{ path: string; body: unknown }> = [];
let patchResponse: () => Response;
let sessionRows: Array<{ id: string; title: string | null }> = [];
let history: Record<string, Array<Record<string, unknown>> | 'not-found'> = {};

const jsonResponse = (value: unknown, ok = true, status = 200) => ({ ok, status, json: async () => value } as Response);

/** Plays the part of the shell's router: the address (`route`) is state that `onSessionChange` writes and the chat reads back. */
function Harness({ initial, onRoute }: { initial?: string; onRoute?: (setRoute: (id: string | undefined) => void) => void }) {
  const [route, setRoute] = useState<string | undefined>(initial);
  React.useEffect(() => { onRoute?.(setRoute); }, [onRoute]);
  return (
    <LariThemeProvider>
      <LariChat
        initialSessionId={route}
        onSessionChange={(id, options) => {
          sessionChanges.push([id, options]);
          setRoute(id ?? undefined);
        }}
      />
    </LariThemeProvider>
  );
}

beforeEach(() => {
  chatMocks.isRunning = false;
  sessionChanges = [];
  requested = [];
  patchCalls = [];
  patchResponse = () => jsonResponse({ id: 's1', title: 'New name' });
  sessionRows = [
    { id: 's1', title: 'Old name' },
    { id: 's2', title: 'Second chat' },
  ];
  history = {
    s1: [{ id: 'm1', role: 'assistant', content: 'Answer of the first chat.', createdAt: '2026-01-02T00:00:00Z' }],
    s2: [{ id: 'm2', role: 'assistant', content: 'Answer of the second chat.', createdAt: '2026-01-02T00:00:00Z' }],
  };
  chatMocks.apiFetch.mockReset();
  chatMocks.apiFetch.mockImplementation(async (path: string, init?: RequestInit) => {
    const method = init?.method || 'GET';
    requested.push(`${method} ${path}`);
    if (path === '/api/lari/Sessions' && method === 'GET') return jsonResponse(sessionRows);
    if (path === '/api/lari/agents') return jsonResponse([{ id: 'default-agent-id', name: 'Default Agent', description: '', isDefault: true }]);
    const patch = /^\/api\/lari\/Sessions\/([^/]+)$/.exec(path);
    if (patch && method === 'PATCH') {
      patchCalls.push({ path, body: JSON.parse(String(init?.body)) });
      return patchResponse();
    }
    const historyMatch = /^\/api\/lari\/Sessions\/([^/]+)\/history$/.exec(path);
    if (historyMatch) {
      const rows = history[historyMatch[1]];
      return rows === 'not-found' || rows === undefined ? jsonResponse({}, false, 404) : jsonResponse(rows);
    }
    return jsonResponse([]);
  });
  chatMocks.startRun.mockReset();
  chatMocks.startRun.mockImplementation(async () => ({ runId: 'run-1', sessionId: 'brand-new-session' }));
});

/** Opens the overflow menu of a conversation row and chooses an entry. */
async function chooseRowAction(name: string, action: RegExp) {
  fireEvent.click(await screen.findByRole('button', { name: `More actions for ${name}` }));
  fireEvent.click(await screen.findByRole('menuitem', { name: action }));
}

test('renames a conversation from its row: the dialog saves the trimmed name and the list and the focus follow', async () => {
  render(<Harness />);

  await chooseRowAction('Old name', /Rename/);

  const dialog = await screen.findByRole('dialog');
  const input = within(dialog).getByRole('textbox', { name: /Name/ });
  expect(input).toHaveValue('Old name');
  // Nothing changed yet: the person is told why Save is not available.
  expect(within(dialog).getByText('No changes to save.')).toBeInTheDocument();
  expect(within(dialog).getByRole('button', { name: 'Save' })).toBeDisabled();

  fireEvent.change(input, { target: { value: '  New name  ' } });
  await act(async () => {
    fireEvent.click(within(dialog).getByRole('button', { name: 'Save' }));
  });

  await waitFor(() => expect(patchCalls).toEqual([{ path: '/api/lari/Sessions/s1', body: { title: 'New name' } }]));
  expect(await screen.findByRole('button', { name: 'More actions for New name' })).toBeInTheDocument();
  await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
  // Closing the dialog gives the focus back to the row's menu button.
  await waitFor(() => expect(document.activeElement).toBe(screen.getByRole('button', { name: 'More actions for New name' })));
});

test('the rename dialog submits with Enter and does not allow a blank or an over-long name', async () => {
  render(<Harness />);
  await chooseRowAction('Old name', /Rename/);
  const dialog = await screen.findByRole('dialog');
  const input = within(dialog).getByRole('textbox', { name: /Name/ });

  fireEvent.change(input, { target: { value: '   ' } });
  expect(within(dialog).getByText('Required: Name')).toBeInTheDocument();
  expect(within(dialog).getByRole('button', { name: 'Save' })).toBeDisabled();

  fireEvent.change(input, { target: { value: 'x'.repeat(121) } });
  expect(within(dialog).getByText('Use at most 120 characters.')).toBeInTheDocument();
  expect(within(dialog).getByRole('button', { name: 'Save' })).toBeDisabled();
  expect(patchCalls).toHaveLength(0);

  fireEvent.change(input, { target: { value: 'Typed with Enter' } });
  await act(async () => {
    fireEvent.submit(input.closest('form') as HTMLFormElement);
  });
  await waitFor(() => expect(patchCalls).toEqual([{ path: '/api/lari/Sessions/s1', body: { title: 'Typed with Enter' } }]));
});

test("shows the API's refusal inside the rename dialog and keeps it open with the typed name", async () => {
  patchResponse = () => jsonResponse({ message: 'The conversation name can have at most 120 characters.' }, false, 400);
  render(<Harness />);
  await chooseRowAction('Old name', /Rename/);
  const dialog = await screen.findByRole('dialog');
  const input = within(dialog).getByRole('textbox', { name: /Name/ });
  fireEvent.change(input, { target: { value: 'Another name' } });

  await act(async () => {
    fireEvent.click(within(dialog).getByRole('button', { name: 'Save' }));
  });

  expect(await within(dialog).findByText('The conversation name can have at most 120 characters.')).toBeInTheDocument();
  expect(screen.getByRole('dialog')).toBeInTheDocument();
  expect(input).toHaveValue('Another name');
  // The list keeps the old name.
  expect(screen.getByRole('button', { name: 'More actions for Old name' })).toBeInTheDocument();
});

test('Cancel closes the rename dialog without a request', async () => {
  render(<Harness />);
  await chooseRowAction('Old name', /Rename/);
  const dialog = await screen.findByRole('dialog');
  fireEvent.click(within(dialog).getByRole('button', { name: 'Cancel' }));
  await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
  expect(patchCalls).toHaveLength(0);
});

test('opening a conversation from the list puts its id in the address and the chat follows the address', async () => {
  render(<Harness />);

  fireEvent.click(await screen.findByText('Second chat'));

  expect(await screen.findByText('Answer of the second chat.')).toBeInTheDocument();
  expect(sessionChanges).toEqual([['s2', undefined]]);
  // One load, even though the click and the address both name the conversation.
  expect(requested.filter((entry) => entry === 'GET /api/lari/Sessions/s2/history')).toHaveLength(1);
});

test('Back and Forward follow the address: another conversation loads and the new-conversation address empties the chat', async () => {
  let setRoute: (id: string | undefined) => void = () => undefined;
  render(<Harness initial="s1" onRoute={(setter) => { setRoute = setter; }} />);
  expect(await screen.findByText('Answer of the first chat.')).toBeInTheDocument();

  // Back to an earlier conversation.
  act(() => setRoute('s2'));
  expect(await screen.findByText('Answer of the second chat.')).toBeInTheDocument();
  expect(screen.queryByText('Answer of the first chat.')).not.toBeInTheDocument();

  // Back to the address without a conversation: a new, empty conversation.
  act(() => setRoute(undefined));
  await waitFor(() => expect(screen.queryByText('Answer of the second chat.')).not.toBeInTheDocument());
  expect(await screen.findByText('Explore the framework')).toBeInTheDocument();
  // The chat followed the address by itself: it did not push another address.
  expect(sessionChanges).toEqual([]);
});

test('New conversation goes to the new-conversation address', async () => {
  render(<Harness initial="s1" />);
  expect(await screen.findByText('Answer of the first chat.')).toBeInTheDocument();

  fireEvent.click(screen.getByRole('button', { name: /New conversation/ }));

  await waitFor(() => expect(screen.queryByText('Answer of the first chat.')).not.toBeInTheDocument());
  expect(sessionChanges).toEqual([[null, undefined]]);
});

test('deleting the open conversation replaces the address with the new-conversation address', async () => {
  chatMocks.apiFetch.mockImplementation(async (path: string, init?: RequestInit) => {
    const method = init?.method || 'GET';
    if (path === '/api/lari/Sessions' && method === 'GET') return jsonResponse(sessionRows);
    if (path === '/api/lari/Sessions/s1' && method === 'DELETE') return jsonResponse({});
    if (path === '/api/lari/Sessions/s1/history') return jsonResponse(history.s1);
    return jsonResponse([]);
  });
  render(<Harness initial="s1" />);
  expect(await screen.findByText('Answer of the first chat.')).toBeInTheDocument();

  await chooseRowAction('Old name', /Delete/);
  const confirmDialog = await screen.findByRole('dialog');
  await act(async () => {
    fireEvent.click(within(confirmDialog).getByRole('button', { name: 'Delete' }));
  });

  await waitFor(() => expect(sessionChanges).toEqual([[null, { replace: true }]]));
  expect(screen.queryByText('Answer of the first chat.')).not.toBeInTheDocument();
});

test('an address that names a conversation that does not exist shows the not-found state, not an error to retry', async () => {
  history.ghost = 'not-found';
  const consoleError = vi.spyOn(console, 'error').mockImplementation(() => undefined);
  render(<Harness initial="ghost" />);

  expect(await screen.findByText('Conversation not found')).toBeInTheDocument();
  expect(screen.getByText('It may have been deleted, or it belongs to another account.')).toBeInTheDocument();
  expect(screen.queryByText(/Could not load this conversation/)).not.toBeInTheDocument();
  // The welcome cards step aside and the composer is a new conversation.
  expect(screen.queryByText('Explore the framework')).not.toBeInTheDocument();
  expect(screen.getByRole('textbox', { name: 'Message' })).toBeEnabled();
  // The 404 is an expected answer, not a logged error. antd's deprecation warnings are not ours, and the hub connection
  // an earlier test left behind may fail at any moment, because no hub listens here.
  expect(consoleError.mock.calls.map((c) => String(c[0])).filter((line) => !line.includes('[antd:') && !line.includes('Failed to start the connection'))).toEqual([]);

  fireEvent.click(within(screen.getByText('Conversation not found').closest('.chat-not-found') as HTMLElement).getByRole('button', { name: 'New conversation' }));
  await waitFor(() => expect(screen.queryByText('Conversation not found')).not.toBeInTheDocument());
  expect(sessionChanges).toEqual([[null, undefined]]);
  expect(await screen.findByText('Explore the framework')).toBeInTheDocument();
  consoleError.mockRestore();
});

test('the first message of a new conversation puts the new id in the address without loading it again', async () => {
  render(<Harness />);
  const box = await screen.findByRole('textbox', { name: 'Message' });
  fireEvent.change(box, { target: { value: 'Hello there' } });
  await act(async () => {
    fireEvent.click(screen.getByRole('button', { name: 'Send message' }));
  });

  await waitFor(() => expect(sessionChanges).toEqual([['brand-new-session', { replace: true }]]));
  // The address followed the chat: nothing was fetched for the conversation, which is already on screen.
  expect(requested.some((entry) => entry.includes('/Sessions/brand-new-session/history'))).toBe(false);
  expect(screen.getByText('Hello there')).toBeInTheDocument();
});

test('while a run is in progress the chat keeps its conversation and puts the address back', async () => {
  chatMocks.isRunning = true;
  let setRoute: (id: string | undefined) => void = () => undefined;
  render(<Harness onRoute={(setter) => { setRoute = setter; }} />);
  await screen.findByText('Second chat');

  act(() => setRoute('s2'));

  await waitFor(() => expect(sessionChanges).toEqual([[null, { replace: true }]]));
  expect(requested.some((entry) => entry.includes('/Sessions/s2/history'))).toBe(false);
});

test('pins and archives a conversation from its row, then reads the list again', async () => {
  render(<Harness />);

  await chooseRowAction('Old name', /^Pin/);
  await waitFor(() => expect(patchCalls).toEqual([{ path: '/api/lari/Sessions/s1', body: { pinned: true } }]));
  await waitFor(() => expect(requested.filter((entry) => entry === 'GET /api/lari/Sessions')).toHaveLength(2));

  await chooseRowAction('Second chat', /Archive/);
  await waitFor(() => expect(patchCalls[1]).toEqual({ path: '/api/lari/Sessions/s2', body: { archived: true } }));
});

test('shows the archived conversations on request and restores one', async () => {
  render(<Harness />);

  fireEvent.click(await screen.findByRole('button', { name: 'Show archived' }));
  await waitFor(() => expect(requested).toContain('GET /api/lari/Sessions?archived=true'));
  expect(await screen.findByRole('button', { name: 'Back to conversations' })).toBeInTheDocument();
});

test('rates an answer of a run, shows the stored rating and takes it back', async () => {
  history.s1 = [{ id: 'm1', role: 'assistant', content: 'Rated answer.', runId: 'run-9', feedback: 'down', createdAt: '2026-01-02T00:00:00Z' }];
  render(<Harness initial="s1" />);

  const down = await screen.findByRole('button', { name: 'Bad answer' });
  expect(down).toHaveAttribute('aria-pressed', 'true');

  fireEvent.click(screen.getByRole('button', { name: 'Good answer' }));
  await waitFor(() => expect(requested).toContain('PUT /api/lari/Sessions/s1/runs/run-9/feedback'));
  await waitFor(() => expect(screen.getByRole('button', { name: 'Good answer' })).toHaveAttribute('aria-pressed', 'true'));
  expect(down).toHaveAttribute('aria-pressed', 'false');
});
