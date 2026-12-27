import React from 'react';
import { act, render, screen, waitFor, within } from '@testing-library/react';
import { beforeEach, expect, test, vi } from 'vitest';
import * as signalR from '@microsoft/signalr';
import LariChat from '../../../../dist/pages/ChatPage/LariChat.js';
import { LariThemeProvider } from '../../../../dist/design-system/theme/index.js';
import { MediaViewerProvider } from '../../../../dist/features/chat/media/mediaLabels.js';

// A result a host module publishes into the open conversation appears in the timeline with its media, and its job shows a progress card.
vi.setConfig({ testTimeout: 20000 });

vi.mock('@microsoft/signalr', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@microsoft/signalr')>();
  return { ...actual, HubConnectionBuilder: vi.fn() };
});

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

const json = (value: unknown, status = 200) => ({ ok: status < 300, status, json: async () => value } as Response);
const future = new Date(Date.now() + 5 * 86_400_000).toISOString();

let handler: ((payload: unknown) => void) | null = null;
let invoked: Array<[string, unknown[]]> = [];

beforeEach(() => {
  handler = null;
  invoked = [];
  (signalR.HubConnectionBuilder as unknown as ReturnType<typeof vi.fn>).mockImplementation(function () {
    const builder = {
      withUrl: () => builder,
      withAutomaticReconnect: () => builder,
      configureLogging: () => builder,
      build: () => ({
        on: (_name: string, callback: (payload: unknown) => void) => { handler = callback; },
        onreconnecting: vi.fn(),
        onreconnected: vi.fn(),
        onclose: vi.fn(),
        start: vi.fn(async () => undefined),
        stop: vi.fn(async () => undefined),
        invoke: vi.fn(async (method: string, ...args: unknown[]) => { invoked.push([method, args]); }),
      }),
    };
    return builder;
  });
  chatMocks.apiFetch.mockReset();
  chatMocks.apiFetch.mockImplementation(async (path: string) => {
    if (path === '/api/lari/Sessions') return json([{ id: 's1', title: 'Videos' }]);
    if (path === '/api/lari/agents') return json([{ id: 'default-agent-id', name: 'Default Agent', description: '', isDefault: true }]);
    if (/\/history$/.test(path)) {
      return json([
        { id: 'u1', role: 'user', content: 'Make me a video', createdAt: '2026-12-12T10:00:00Z', sequence: 1 },
        { id: 'a1', role: 'assistant', content: 'Started. I will post it here.', createdAt: '2026-12-12T10:00:01Z', sequence: 3, runId: 'run-1' },
      ]);
    }
    const access = /^\/api\/lari\/media\/([^/]+)\/access$/.exec(path);
    if (access) return json({ url: `https://files.example/${access[1]}.mp4` });
    return json([]);
  });
});

const published = {
  id: 'pub-1', role: 'assistant', content: 'Your video is ready.', createdAt: '2026-12-12T10:05:00Z', runId: null, sequence: 9, correlationId: 'job-1',
  mediaParts: [{ mediaId: 'vid-1', kind: 'video', contentType: 'video/mp4', sizeBytes: 1000, fileName: 'clip.mp4', expiresAt: future, state: 'available' }],
};
const progress = (overrides: Record<string, unknown> = {}) => ({
  type: 'MediaJobProgress', sessionId: 's1', progress: { jobId: 'job-1', stage: 'lipsync', percent: 40, state: 'running', revision: 2, at: future, ...overrides },
});

test('subscribes to the open conversation after the history cursor and shows the progress card, then the published video', async () => {
  render(<LariThemeProvider><LariChat initialSessionId="s1" /></LariThemeProvider>);
  expect(await screen.findByText('Started. I will post it here.')).toBeInTheDocument();
  await waitFor(() => expect(handler).not.toBeNull());
  await waitFor(() => expect(invoked.some(([method]) => method === 'SubscribeSession')).toBe(true));
  expect(invoked.find(([method]) => method === 'SubscribeSession')![1][0]).toBe('s1');

  act(() => handler!(progress()));
  const card = await screen.findByLabelText('Job progress');
  expect(within(card).getByText('Working on it: Animating the video')).toBeInTheDocument();
  expect(within(card).getByLabelText('40 percent complete')).toBeInTheDocument();

  act(() => handler!({ type: 'MessageAppended', sessionId: 's1', message: published }));
  expect(await screen.findByText('Your video is ready.')).toBeInTheDocument();
  await waitFor(() => expect(document.querySelector('.lari-media video')).not.toBeNull());
  expect(screen.queryByLabelText('Job progress')).toBeNull();
});

test('shows a published message once even when the channel delivers it twice', async () => {
  render(<LariThemeProvider><LariChat initialSessionId="s1" /></LariThemeProvider>);
  await screen.findByText('Started. I will post it here.');
  await waitFor(() => expect(handler).not.toBeNull());

  act(() => handler!({ type: 'MessageAppended', sessionId: 's1', message: published }));
  act(() => handler!({ type: 'MessageAppended', sessionId: 's1', message: published }));

  expect(await screen.findAllByText('Your video is ready.')).toHaveLength(1);
});

test('keeps a failed job on screen until it is dismissed, in the language the host set', async () => {
  render(
    <LariThemeProvider>
      <MediaViewerProvider jobLabels={{ failed: 'O video nao ficou pronto.', dismiss: 'Fechar' }}>
        <LariChat initialSessionId="s1" />
      </MediaViewerProvider>
    </LariThemeProvider>,
  );
  await screen.findByText('Started. I will post it here.');
  await waitFor(() => expect(handler).not.toBeNull());

  act(() => handler!(progress({ state: 'failed', message: 'No GPU available', revision: 3 })));
  expect(await screen.findByText('O video nao ficou pronto.')).toBeInTheDocument();
  expect(screen.getByText('No GPU available')).toBeInTheDocument();

  act(() => screen.getByRole('button', { name: /Fechar/ }).click());
  await waitFor(() => expect(screen.queryByText('O video nao ficou pronto.')).toBeNull());
});

test('offers to cancel a running job only when the host can cancel it', async () => {
  const onCancel = vi.fn();
  render(<LariThemeProvider><LariChat initialSessionId="s1" onCancelMediaJob={onCancel} /></LariThemeProvider>);
  await screen.findByText('Started. I will post it here.');
  await waitFor(() => expect(handler).not.toBeNull());

  act(() => handler!(progress()));
  const card = await screen.findByLabelText('Job progress');
  act(() => within(card).getByRole('button', { name: 'Cancel' }).click());

  expect(onCancel).toHaveBeenCalledWith('job-1', 's1');
});

test('a conversation without published messages renders as before: no card, no extra message', async () => {
  const { container } = render(<LariThemeProvider><LariChat initialSessionId="s1" /></LariThemeProvider>);
  expect(await screen.findByText('Make me a video')).toBeInTheDocument();
  expect(container.querySelector('.lari-job')).toBeNull();
  expect(container.querySelector('.lari-media')).toBeNull();
});
