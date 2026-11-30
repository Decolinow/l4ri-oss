import React from 'react';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { expect, test, vi } from 'vitest';
import LariChat from '../../../../dist/pages/ChatPage/LariChat.js';

vi.setConfig({ testTimeout: 20000 });

const chatMocks = vi.hoisted(() => ({ apiFetch: vi.fn() }));

vi.mock('../../../../dist/hooks/useLari.js', () => ({
  useLari: () => ({
    isRunning: false,
    error: null,
    connectionStatus: 'connected',
    startRun: vi.fn(),
    approveTool: vi.fn(),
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

test('Escape closes the chat display settings and returns focus to its button', async () => {
  chatMocks.apiFetch.mockImplementation(async (path: string) => ({
    ok: true,
    json: async () => (path === '/api/lari/agents'
      ? [{ id: 'default-agent-id', name: 'Default Agent', description: '', isDefault: true }]
      : []),
  } as Response));
  render(<LariChat />);

  const button = await screen.findByRole('button', { name: 'Chat display settings' });
  fireEvent.click(button);
  expect(await screen.findByRole('dialog', { name: 'Chat display settings' })).toBeInTheDocument();

  fireEvent.keyDown(document, { key: 'Escape' });
  await waitFor(() => expect(button).toHaveFocus());
  await waitFor(() => expect(button).toHaveAttribute('aria-expanded', 'false'));
});
