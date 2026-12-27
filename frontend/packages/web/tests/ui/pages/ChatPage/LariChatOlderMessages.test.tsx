import React, { useState } from 'react';
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { beforeEach, expect, test, vi } from 'vitest';
import LariChat from '../../../../dist/pages/ChatPage/LariChat.js';
import { LariThemeProvider } from '../../../../dist/design-system/theme/index.js';

// A long conversation: the page on screen can be extended upwards with the older messages the host says exist.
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

let requested: string[] = [];

const page = (rows: unknown, headers: Record<string, string>) =>
  ({ ok: true, status: 200, headers: new Headers(headers), json: async () => rows } as Response);

beforeEach(() => {
  chatMocks.isRunning = false;
  requested = [];
  chatMocks.apiFetch.mockReset();
  chatMocks.apiFetch.mockImplementation(async (path: string) => {
    requested.push(path);
    if (path === '/api/lari/agents') return page([{ id: 'default-agent-id', name: 'Default Agent', description: '', isDefault: true }], {});
    if (path === '/api/lari/Sessions') return page([{ id: 's1', title: 'Long chat' }], {});
    if (path === '/api/lari/Sessions/s1/history') {
      return page(
        [{ id: 'm9', role: 'assistant', content: 'Newest answer.', createdAt: '2026-01-02T00:00:00Z', sequence: 9 }],
        { 'X-Lari-Has-More': 'true', 'X-Lari-Next-Before': '9' });
    }
    if (path === '/api/lari/Sessions/s1/history?limit=50&before=9') {
      return page(
        [{ id: 'm1', role: 'assistant', content: 'Oldest answer.', createdAt: '2026-01-01T00:00:00Z', sequence: 1 }],
        { 'X-Lari-Has-More': 'false' });
    }
    return page([], {});
  });
  chatMocks.startRun.mockReset();
});

test('older messages are loaded above the page on screen, and the button goes away when none are left', async () => {
  render(<LariThemeProvider><LariChat initialSessionId="s1" /></LariThemeProvider>);

  expect(await screen.findByText('Newest answer.')).toBeTruthy();
  fireEvent.click(await screen.findByRole('button', { name: /Load older messages/ }));

  expect(await screen.findByText('Oldest answer.')).toBeTruthy();
  expect(requested).toContain('/api/lari/Sessions/s1/history?limit=50&before=9');
  await waitFor(() => expect(screen.queryByRole('button', { name: /Load older messages/ })).toBeNull());
  expect(screen.getByText('Newest answer.')).toBeTruthy();
});

test('no button is shown when the host says the page is the whole conversation', async () => {
  chatMocks.apiFetch.mockImplementation(async (path: string) => {
    if (path === '/api/lari/Sessions/s1/history') {
      return page([{ id: 'm1', role: 'assistant', content: 'Only answer.', createdAt: '2026-01-02T00:00:00Z', sequence: 1 }], { 'X-Lari-Has-More': 'false' });
    }
    return page([], {});
  });
  render(<LariThemeProvider><LariChat initialSessionId="s1" /></LariThemeProvider>);

  expect(await screen.findByText('Only answer.')).toBeTruthy();
  expect(screen.queryByRole('button', { name: /Load older messages/ })).toBeNull();
});
test('the conversation list shows more conversations when the host says the list goes on', async () => {
  chatMocks.apiFetch.mockImplementation(async (path: string) => {
    if (path === '/api/lari/Sessions') return page([{ id: 's1', title: 'First chat' }], { 'X-Lari-Has-More': 'true', 'X-Lari-Next-Offset': '1' });
    if (path === '/api/lari/Sessions?offset=1') return page([{ id: 's2', title: 'Second chat' }], { 'X-Lari-Has-More': 'false' });
    return page([], {});
  });
  render(<LariThemeProvider><LariChat /></LariThemeProvider>);

  expect(await screen.findByText('First chat')).toBeTruthy();
  fireEvent.click(await screen.findByRole('button', { name: /Show more conversations/ }));

  expect(await screen.findByText('Second chat')).toBeTruthy();
  await waitFor(() => expect(screen.queryByRole('button', { name: /Show more conversations/ })).toBeNull());
});