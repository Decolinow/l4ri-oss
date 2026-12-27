import React from 'react';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, expect, test, vi } from 'vitest';
import * as signalR from '@microsoft/signalr';
import LariChat from '../../../../dist/pages/ChatPage/LariChat.js';
import { LariThemeProvider } from '../../../../dist/design-system/theme/index.js';
import { AgentRunEventType } from '../../../../dist/types/index.js';
import { runEvent } from '../../features/chat/userQuestionFixtures';
import { shortenInterval } from '../../shortIntervals';
import { BACKGROUND_JOB_POLL_INTERVAL_MS } from '../../../../dist/features/chat/useBackgroundJobPolling.js';

// The chat stays true to the server across a reload, a second tab, a busy conversation and work that outlives its run.
vi.setConfig({ testTimeout: 20000 });

vi.mock('@microsoft/signalr', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@microsoft/signalr')>();
  return { ...actual, HubConnectionBuilder: vi.fn() };
});

const chatMocks = vi.hoisted(() => ({ apiFetch: vi.fn() }));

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
const noContent = () => ({ ok: true, status: 204, json: async () => { throw new Error('no body'); } } as unknown as Response);

type Handlers = Record<string, (payload: unknown) => void>;
let handlers: Handlers = {};
let subscribedRuns: string[] = [];
let history: unknown[] = [];
let historyEvents: unknown[] = [];
let laterEvents: unknown[] = [];
let activeRun: unknown = null;

const completedAnswer = [
  { id: 'u1', role: 'user', content: 'Write a poem', createdAt: '2026-12-13T10:00:00Z', sequence: 1, runId: 'run-1' },
  { id: 'a1', role: 'assistant', content: 'Roses are red.', createdAt: '2026-12-13T10:00:09Z', sequence: 2, runId: 'run-1' },
];

beforeEach(() => {
  handlers = {};
  subscribedRuns = [];
  history = [];
  historyEvents = [];
  laterEvents = [];
  activeRun = null;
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
        invoke: vi.fn((method: string, ...args: unknown[]) => {
          if (method !== 'SubscribeRun') return Promise.resolve();
          subscribedRuns.push(args[0] as string);
          return new Promise(() => undefined);
        }),
      }),
    };
    return builder;
  });
  chatMocks.apiFetch.mockReset().mockImplementation(async (path: string) => {
    if (path === '/api/lari/Sessions') return json([{ id: 's1', title: 'Poems' }]);
    if (path.endsWith('/active-run')) return activeRun ? json(activeRun) : noContent();
    if (path.includes('/events?afterSequence=')) return json(laterEvents);
    if (path.endsWith('/history/events')) return json(historyEvents);
    if (path.endsWith('/history')) return json(history);
    return json([]);
  });
});

afterEach(() => { vi.unstubAllGlobals(); });

const open = () => render(<LariThemeProvider><LariChat initialSessionId="s1" /></LariThemeProvider>);
const composer = () => screen.getByLabelText('Message') as HTMLTextAreaElement;
const send = (text: string) => {
  fireEvent.change(composer(), { target: { value: text } });
  fireEvent.click(screen.getByRole('button', { name: 'Send message' }));
};
const emit = (sequence: number, type: AgentRunEventType, data?: unknown, message = '') =>
  act(() => handlers.OnEvent!(runEvent(sequence, type, data, { message })));

test('a reload while a run is going shows the question and follows the answer', async () => {
  history = [completedAnswer[0]];
  activeRun = { runId: 'run-1', state: 'Running', input: 'Write a poem', createdAt: '2026-12-13T10:00:00Z' };
  open();

  await waitFor(() => expect(subscribedRuns).toEqual(['run-1']));
  emit(1, AgentRunEventType.RunStarted);
  emit(2, AgentRunEventType.OutputDeltaProduced, 'Roses are red.', 'Roses are red.');

  expect(await screen.findByText('Roses are red.')).toBeInTheDocument();
  expect(screen.getAllByText('Write a poem')).toHaveLength(1);
  expect(screen.getByRole('button', { name: /Cancel run/ })).toBeInTheDocument();

  history = completedAnswer;
  activeRun = null;
  emit(3, AgentRunEventType.RunCompleted);

  await waitFor(() => expect(screen.queryByRole('button', { name: /Cancel run/ })).toBeNull());
  expect(screen.getAllByText('Roses are red.')).toHaveLength(1);
});

test('a failed run keeps its reason and Retry after a reload', async () => {
  history = [completedAnswer[0]];
  historyEvents = [
    runEvent(1, AgentRunEventType.RunStarted),
    runEvent(2, AgentRunEventType.RunFailed, undefined, { message: 'The model is not available.' }),
  ];
  open();

  expect((await screen.findAllByText(/The model is not available\./)).length).toBeGreaterThan(0);
  expect(screen.getByRole('button', { name: /Retry/ })).toBeInTheDocument();
});

test('a second tab shows a turn started elsewhere and follows it', async () => {
  history = completedAnswer;
  open();
  await screen.findByText('Roses are red.');
  await waitFor(() => expect(handlers.OnSessionEvent).toBeDefined());

  act(() => handlers.OnSessionEvent!({ type: 'RunStarted', sessionId: 's1', run: { runId: 'run-2', input: 'Another one' } }));

  expect(await screen.findByText('Another one')).toBeInTheDocument();
  await waitFor(() => expect(subscribedRuns).toEqual(['run-2']));
  act(() => handlers.OnEvent!(runEvent(1, AgentRunEventType.OutputDeltaProduced, 'Violets are blue.', { runId: 'run-2', message: 'Violets are blue.' })));
  expect(await screen.findByText('Violets are blue.')).toBeInTheDocument();
});

test('a send that is refused because the conversation is busy keeps the draft and follows the run in the way', async () => {
  history = completedAnswer;
  vi.stubGlobal('fetch', vi.fn(async () => json(
    { code: 'conversation_busy', message: 'This conversation is still answering a previous message. Wait for it to finish or stop it.', runId: 'run-2' },
    409,
  )));
  open();
  await screen.findByText('Roses are red.');
  activeRun = { runId: 'run-2', state: 'Running', input: 'Asked in the other tab', createdAt: '2026-12-13T10:01:00Z' };

  send('Mine');

  expect(await screen.findByText('Asked in the other tab')).toBeInTheDocument();
  expect(screen.getByText(/still answering a previous message/)).toBeInTheDocument();
  expect(composer().value).toBe('Mine');
  await waitFor(() => expect(subscribedRuns).toEqual(['run-2']));
});

test('the card of a background action follows it after the run has ended', async () => {
  history = completedAnswer;
  const job = { actionId: 'action-1', toolCallId: 'call-1', toolName: 'api_send_report_01a2144487f9', status: 'Queued' };
  historyEvents = [
    runEvent(1, AgentRunEventType.RunStarted),
    runEvent(2, AgentRunEventType.BackgroundActionRequested, job),
    runEvent(3, AgentRunEventType.RunCompleted),
  ];
  laterEvents = [runEvent(4, AgentRunEventType.BackgroundActionSucceeded, { ...job, status: 'succeeded' })];
  shortenInterval(BACKGROUND_JOB_POLL_INTERVAL_MS);
  open();

  expect(await screen.findByText('Finished')).toBeInTheDocument();
});
