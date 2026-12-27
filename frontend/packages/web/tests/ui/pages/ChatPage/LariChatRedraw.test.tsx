import React from 'react';
import { act, render, screen, waitFor } from '@testing-library/react';
import { beforeEach, expect, test, vi } from 'vitest';
import * as signalR from '@microsoft/signalr';
import LariChat from '../../../../dist/pages/ChatPage/LariChat.js';
import { LariThemeProvider } from '../../../../dist/design-system/theme/index.js';
import { AgentRunEventType } from '../../../../dist/types/index.js';
import { runEvent } from '../../features/chat/userQuestionFixtures';

// While an answer streams, only the message being written is drawn again.
vi.setConfig({ testTimeout: 30000 });

vi.mock('@microsoft/signalr', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@microsoft/signalr')>();
  return { ...actual, HubConnectionBuilder: vi.fn() };
});

// The frame of a message is drawn once per draw of its item.
const draws = vi.hoisted(() => ({ count: 0 }));
vi.mock('../../../../dist/features/chat/LariChatMessage.js', () => ({
  LariChatMessage: ({ children }: { children: React.ReactNode }) => {
    draws.count += 1;
    return <article>{children}</article>;
  },
}));

const chatMocks = vi.hoisted(() => ({ apiFetch: vi.fn() }));
vi.mock('../../../../dist/app/AuthContext.js', () => ({
  useAuth: () => ({
    profile: { userId: 'user-1', tenantId: 'default', displayName: 'Ada Lovelace', roles: ['Administrator'], permissions: [] },
    accessToken: 'test-token',
    apiFetch: chatMocks.apiFetch,
  }),
}));

const json = (value: unknown, status = 200) => ({ ok: status < 300, status, json: async () => value } as Response);

const history = Array.from({ length: 50 }, (_, index) => ({
  id: `m${index}`,
  role: index % 2 ? 'assistant' : 'user',
  content: `Message ${index}`,
  createdAt: '2026-12-13T10:00:00Z',
  sequence: index + 1,
  runId: `run-${Math.floor(index / 2)}`,
}));

let handlers: Record<string, (payload: unknown) => void> = {};

beforeEach(() => {
  handlers = {};
  (signalR.HubConnectionBuilder as unknown as ReturnType<typeof vi.fn>).mockImplementation(function () {
    const builder = {
      withUrl: () => builder,
      withAutomaticReconnect: () => builder,
      configureLogging: () => builder,
      build: () => ({
        state: signalR.HubConnectionState.Connected,
        on: (name: string, callback: (payload: unknown) => void) => { handlers[name] = callback; },
        onreconnecting: vi.fn(),
        onreconnected: vi.fn(),
        onclose: vi.fn(),
        start: vi.fn(async () => undefined),
        stop: vi.fn(async () => undefined),
        invoke: vi.fn((method: string) => (method === 'SubscribeRun' ? new Promise(() => undefined) : Promise.resolve())),
      }),
    };
    return builder;
  });
  chatMocks.apiFetch.mockReset().mockImplementation(async (path: string) => {
    if (path === '/api/lari/Sessions') return json([{ id: 's1', title: 'Long talk' }]);
    if (path.endsWith('/active-run')) return json({ runId: 'run-live', state: 'Running', createdAt: '2026-12-13T11:00:00Z' });
    if (path.endsWith('/history')) return json(history);
    return json([]);
  });
});

const emit = (sequence: number, type: AgentRunEventType, data?: unknown, message = '') =>
  act(() => handlers.OnEvent!({ ...runEvent(sequence, type, data, { message }), runId: 'run-live' }));

test('20 streamed pieces over 50 messages draw at most two messages each', async () => {
  render(<LariThemeProvider><LariChat initialSessionId="s1" /></LariThemeProvider>);
  await waitFor(() => expect(handlers.OnEvent).toBeDefined());
  await screen.findByText('Message 49');
  emit(1, AgentRunEventType.RunStarted);
  emit(2, AgentRunEventType.OutputDeltaProduced, 'start ', 'start ');
  await act(async () => { await new Promise((resolve) => setTimeout(resolve, 50)); });

  draws.count = 0;
  for (let piece = 0; piece < 20; piece += 1) {
    emit(3 + piece, AgentRunEventType.OutputDeltaProduced, `piece${piece} `, `piece${piece} `);
  }

  expect(screen.getByText(/piece19/)).toBeInTheDocument();
  expect(draws.count).toBeGreaterThanOrEqual(20);
  expect(draws.count).toBeLessThanOrEqual(40);
});
