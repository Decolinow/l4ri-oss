import React from 'react';
import { render, screen } from '@testing-library/react';
import { expect, test, vi } from 'vitest';
import LariChat from '../../../../dist/pages/ChatPage/LariChat.js';
import { LariThemeProvider } from '../../../../dist/design-system/theme/index.js';

const mocks = vi.hoisted(() => ({
  apiFetch: vi.fn(async () => ({ ok: true, status: 200, json: async () => [] })),
}));

vi.mock('../../../../dist/hooks/useLari.js', () => ({
  useLari: () => ({
    isRunning: false, error: null, connectionStatus: 'connected', startRun: vi.fn(), respondToQuestion: vi.fn(),
    approveTool: vi.fn(), cancelRun: vi.fn(), resetRunState: vi.fn(), reconnect: vi.fn(),
  }),
}));

vi.mock('../../../../dist/hooks/useSessionChannel.js', () => ({
  useSessionChannel: () => ({ jobs: [], dismissJob: vi.fn(), advanceCursor: vi.fn() }),
}));

vi.mock('../../../../dist/app/AuthContext.js', () => ({
  useAuth: () => ({
    profile: {
      userId: 'user-1', tenantId: 'default', userName: 'ada', email: 'user@example.com', displayName: 'Ada Lovelace',
      roles: ['Viewer'], permissions: [], authenticationProviders: ['password'], isActive: true,
      createdAt: '2026-07-27T10:00:00Z', updatedAt: '2026-07-27T10:00:00Z',
    },
    accessToken: 'test-token',
    logout: vi.fn(),
    apiFetch: mocks.apiFetch,
  }),
}));

test('a person who may not run agents sees why instead of a message box', async () => {
  render(<LariThemeProvider><LariChat /></LariThemeProvider>);

  expect(await screen.findByText('You have read-only access')).toBeTruthy();
  expect(screen.getByText(/You can read conversations but not send messages/)).toBeTruthy();
  expect(screen.queryByLabelText('Message')).toBeNull();
  expect(screen.queryByRole('button', { name: 'New conversation' })).toBeNull();
});
