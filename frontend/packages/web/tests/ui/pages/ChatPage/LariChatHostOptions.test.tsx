import React from 'react';
import { fireEvent, render, screen } from '@testing-library/react';
import { expect, test, vi } from 'vitest';
import LariChat from '../../../../dist/pages/ChatPage/LariChat.js';

const chatMocks = vi.hoisted(() => ({ apiFetch: vi.fn() }));

vi.mock('../../../../dist/hooks/useLari.js', () => ({
  useLari: () => ({
    isRunning: false, error: null, connectionStatus: 'connected',
    startRun: vi.fn(), approveTool: vi.fn(), resetRunState: vi.fn(), reconnect: vi.fn(),
  }),
}));
vi.mock('../../../../dist/app/AuthContext.js', () => ({
  useAuth: () => ({
    profile: { userId: 'u', tenantId: 't', displayName: 'Ada', userName: 'ada', email: 'a@b.test', roles: [], permissions: [], authenticationProviders: [], isActive: true },
    accessToken: 'token', logout: vi.fn(), apiFetch: chatMocks.apiFetch,
  }),
}));

const session = (id: string, title: string) => ({ id, title, createdAt: '2026-12-20T10:00:00Z', tenantId: 't' });

test('the host suggests its own tasks and keeps automatic tests out of the list until asked', async () => {
  chatMocks.apiFetch.mockImplementation(async (path: string) => ({
    ok: true,
    json: async () => (path.startsWith('/api/lari/Sessions') && !path.includes('history')
      ? [session('1', 'Spend this month'), session('2', 'EVAL pricing')]
      : []),
  } as Response));
  render(
    <LariChat
      suggestions={[{ title: 'Post ideas', prompt: 'Suggest post ideas for the brand.' }]}
      isAutomaticTest={(item) => item.title?.startsWith('EVAL') ?? false}
    />,
  );

  expect(await screen.findByText('Spend this month')).toBeInTheDocument();
  expect(screen.getByText('Post ideas')).toBeInTheDocument();
  expect(screen.queryByText('Explore the framework')).toBeNull();
  expect(screen.queryByText('EVAL pricing')).toBeNull();
  fireEvent.click(screen.getByRole('button', { name: 'Show automatic tests' }));
  expect(screen.getByText('EVAL pricing')).toBeInTheDocument();
});
