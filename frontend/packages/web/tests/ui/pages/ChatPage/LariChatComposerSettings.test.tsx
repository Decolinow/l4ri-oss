import React from 'react';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, expect, test, vi } from 'vitest';
import LariChat from '../../../../dist/pages/ChatPage/LariChat.js';

// The composer names what each of its buttons does; the display of the assistant's steps, the new conversation and (where the
// host keeps it there) who answers are in the header's menu.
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
  window.localStorage.clear();
});

const openMenu = async () => {
  const button = await screen.findByRole('button', { name: 'Conversation actions' });
  fireEvent.click(button);
  return button;
};

test('the header menu keeps the steps choice and the composer has no settings button', async () => {
  chatMocks.apiFetch.mockImplementation(async (path: string) => answer(path));
  render(<LariChat />);

  const button = await openMenu();
  expect(button.closest('header')).not.toBeNull();
  expect(await screen.findByRole('menuitem', { name: /^Summary\s*, selected$/ })).toBeInTheDocument();
  fireEvent.click(screen.getByRole('menuitem', { name: 'Everything' }));
  await waitFor(() => expect(button).toHaveAttribute('data-display-mode', 'debug'));
  expect(screen.queryByRole('button', { name: 'Chat display settings' })).toBeNull();
});

test('a host that keeps the agent choice out of the composer offers it in the header menu', async () => {
  chatMocks.apiFetch.mockImplementation(async (path: string) => answer(path));
  render(<LariChat agentChoice="settings" />);

  await openMenu();
  expect(await screen.findByRole('menuitem', { name: /Docs/ })).toBeInTheDocument();
  expect(screen.queryByRole('combobox', { name: 'Choose agent' })).toBeNull();
});

test('the header has no plus button: a new conversation is in the menu and the list', async () => {
  chatMocks.apiFetch.mockImplementation(async (path: string) => answer(path));
  render(<LariChat />);

  await openMenu();
  expect(await screen.findByRole('menuitem', { name: /New conversation/ })).toBeInTheDocument();
  const buttons = screen.getAllByRole('button', { name: 'New conversation' });
  expect(buttons).toHaveLength(1);
  expect(buttons[0].closest('aside')).not.toBeNull();
});

test('the composer names the attach button', async () => {
  chatMocks.apiFetch.mockImplementation(async (path: string) => answer(path));
  render(<LariChat />);

  expect(await screen.findByRole('button', { name: 'Attach files' })).toHaveTextContent('Attach');
});

test('while a run is in progress the sidebar button is aria-disabled and says why', async () => {
  chatMocks.isRunning = true;
  chatMocks.apiFetch.mockImplementation(async (path: string) => answer(path));
  render(<LariChat />);

  const button = await screen.findByRole('button', { name: /New conversation/ });
  expect(button).toHaveAttribute('aria-disabled', 'true');
  expect(button).toHaveAccessibleDescription('Finish or resolve the current run first');
});

test('the open conversation is marked as current in the list', async () => {
  chatMocks.apiFetch.mockImplementation(async (path: string) => answer(path));
  render(<LariChat initialSessionId="s2" />);

  const current = await screen.findByRole('link', { name: /^Second chat/ });
  await waitFor(() => expect(current).toHaveAttribute('aria-current', 'page'));
  expect(screen.getByRole('link', { name: /^First chat/ })).not.toHaveAttribute('aria-current');
});
