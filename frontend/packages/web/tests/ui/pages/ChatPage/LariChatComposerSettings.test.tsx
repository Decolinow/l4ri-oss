import React from 'react';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, expect, test, vi } from 'vitest';
import LariChat from '../../../../dist/pages/ChatPage/LariChat.js';

// The conversation settings sit in the composer, next to the message box, and the narrow layout offers the new-conversation
// button in the header (the conversation list is off-canvas there).
vi.setConfig({ testTimeout: 20000 });

const chatMocks = vi.hoisted(() => ({ apiFetch: vi.fn(), isRunning: false }));

vi.mock('../../../../dist/hooks/useLari.js', () => ({
  useLari: () => ({
    isRunning: chatMocks.isRunning,
    error: null,
    connectionStatus: 'connected',
    startRun: vi.fn(),
    approveTool: vi.fn(),
    cancelRun: vi.fn(),
    resetRunState: vi.fn(),
    reconnect: vi.fn(),
  }),
}));

vi.mock('../../../../dist/app/AuthContext.js', () => ({
  useAuth: () => ({
    profile: {
      userId: 'user-1', tenantId: 'default', userName: 'ada', email: 'user@example.com', displayName: 'Ada Lovelace',
      roles: ['Administrator'], permissions: [], authenticationProviders: ['password'], isActive: true,
      createdAt: '2026-07-27T10:00:00Z', updatedAt: '2026-07-27T10:00:00Z',
    },
    accessToken: 'test-token',
    logout: vi.fn(),
    apiFetch: chatMocks.apiFetch,
  }),
}));

const originalMatchMedia = window.matchMedia;
const setNarrow = (narrow: boolean) => {
  Object.defineProperty(window, 'matchMedia', {
    writable: true,
    value: (query: string) => ({
      matches: narrow && query.includes('max-width: 920px'),
      media: query,
      onchange: null,
      addListener: vi.fn(),
      removeListener: vi.fn(),
      addEventListener: vi.fn(),
      removeEventListener: vi.fn(),
      dispatchEvent: vi.fn(),
    }),
  });
};

const answer = (path: string) => ({
  ok: true,
  status: 200,
  json: async () => {
    if (path === '/api/lari/agents') return [
      { id: 'default-agent-id', name: 'Default Agent', description: '', isDefault: true },
      { id: 'docs', name: 'Docs', description: '', isDefault: false },
    ];
    if (path.startsWith('/api/lari/Sessions') && path.endsWith('/history')) return [];
    if (path.startsWith('/api/lari/Sessions')) return [{ id: 's1', title: 'First chat' }, { id: 's2', title: 'Second chat' }];
    return [];
  },
} as Response);

afterEach(() => {
  chatMocks.isRunning = false;
  Object.defineProperty(window, 'matchMedia', { writable: true, value: originalMatchMedia });
  window.localStorage.clear();
});

test('the display settings button lives in the composer toolbar, not in the header', async () => {
  chatMocks.apiFetch.mockImplementation(async (path: string) => answer(path));
  render(<LariChat />);

  const button = await screen.findByRole('button', { name: 'Chat display settings' });
  const composer = button.closest('.composer') as HTMLElement;
  expect(composer).not.toBeNull();
  expect(within(composer).getByRole('textbox', { name: 'Message' })).toBeInTheDocument();
  expect(within(composer).getByRole('combobox', { name: 'Choose agent' })).toBeInTheDocument();
  expect(button.closest('header')).toBeNull();
  // Attach, agent and settings share one toolbar row, in that order.
  const toolbar = button.closest('.composer__actions') as HTMLElement;
  const order = Array.from(toolbar.querySelectorAll('button, [role="combobox"]')).map((element) => element.getAttribute('aria-label'));
  expect(order.slice(0, 3)).toEqual(['Attach files', 'Choose agent', 'Chat display settings']);
});

test('the popover keeps the display modes, saves the choice and no longer repeats the agent choice', async () => {
  chatMocks.apiFetch.mockImplementation(async (path: string) => answer(path));
  render(<LariChat />);

  const button = await screen.findByRole('button', { name: 'Chat display settings' });
  fireEvent.click(button);
  const dialog = await screen.findByRole('dialog', { name: 'Chat display settings' });
  expect(within(dialog).queryByRole('combobox')).toBeNull();
  const group = within(dialog).getByRole('radiogroup', { name: 'Chat display mode' });
  expect(within(group).getByRole('radio', { name: /Default/ })).toBeChecked();

  fireEvent.click(within(group).getByRole('radio', { name: /Debug/ }));
  await waitFor(() => expect(within(group).getByRole('radio', { name: /Debug/ })).toBeChecked());
  expect(button).toHaveAttribute('data-display-mode', 'debug');
  // The one agent selector stays usable beside it.
  expect(screen.getAllByRole('combobox', { name: 'Choose agent' })).toHaveLength(1);
});

test('the settings button stays available while a run is in progress', async () => {
  chatMocks.isRunning = true;
  chatMocks.apiFetch.mockImplementation(async (path: string) => answer(path));
  render(<LariChat />);

  const button = await screen.findByRole('button', { name: 'Chat display settings' });
  expect(button).toBeEnabled();
  expect(screen.getByRole('button', { name: 'Cancel run' })).toBeInTheDocument();
});

test('a wide layout has the new-conversation button in the sidebar only', async () => {
  setNarrow(false);
  chatMocks.apiFetch.mockImplementation(async (path: string) => answer(path));
  render(<LariChat />);

  await screen.findByRole('button', { name: 'Chat display settings' });
  const buttons = screen.getAllByRole('button', { name: 'New conversation' });
  expect(buttons).toHaveLength(1);
  expect(buttons[0].closest('aside')).not.toBeNull();
});

test('a narrow layout adds the icon-only new-conversation button to the header', async () => {
  setNarrow(true);
  chatMocks.apiFetch.mockImplementation(async (path: string) => answer(path));
  render(<LariChat />);

  await screen.findByRole('button', { name: 'Chat display settings' });
  const compact = screen.getAllByRole('button', { name: 'New conversation' }).find((button) => button.closest('header'));
  expect(compact).toBeDefined();
  expect(compact).toHaveClass('new-chat-button--compact');
  expect(screen.getByRole('button', { name: 'Open menu' })).toBeInTheDocument();
});

test('while a run is in progress the sidebar button is aria-disabled and says why', async () => {
  chatMocks.isRunning = true;
  chatMocks.apiFetch.mockImplementation(async (path: string) => answer(path));
  render(<LariChat />);

  await screen.findByRole('button', { name: 'Chat display settings' });
  const button = screen.getByRole('button', { name: /New conversation/ });
  expect(button).toHaveAttribute('aria-disabled', 'true');
  expect(button).toHaveAccessibleDescription('Finish or resolve the current run first');
});

test('the open conversation is marked as current in the list', async () => {
  chatMocks.apiFetch.mockImplementation(async (path: string) => answer(path));
  render(<LariChat initialSessionId="s2" />);

  const current = await screen.findByRole('button', { name: 'Second chat' });
  await waitFor(() => expect(current).toHaveAttribute('aria-current', 'true'));
  expect(screen.getByRole('button', { name: 'First chat' })).not.toHaveAttribute('aria-current');
});
