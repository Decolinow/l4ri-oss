import React from 'react';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { beforeEach, expect, test, vi } from 'vitest';
import LariChat from '../../../../dist/pages/ChatPage/LariChat.js';
import { LariThemeProvider } from '../../../../dist/design-system/theme/index.js';
import { AgentRunEventType } from '../../../../dist/types/index.js';
import { answered, answerResult, asked, completedCall, runEvent, started } from '../../features/chat/userQuestionFixtures';

vi.setConfig({ testTimeout: 20000 });

const chatMocks = vi.hoisted(() => ({
  apiFetch: vi.fn(),
  startRun: vi.fn(),
  respondToQuestion: vi.fn(),
  isRunning: false,
}));

vi.mock('../../../../dist/hooks/useLari.js', () => ({
  useLari: () => ({
    isRunning: chatMocks.isRunning,
    error: null,
    connectionStatus: 'connected',
    startRun: chatMocks.startRun,
    respondToQuestion: chatMocks.respondToQuestion,
    approveTool: vi.fn(),
    cancelRun: vi.fn(),
    resetRunState: vi.fn(),
    reconnect: vi.fn(),
  }),
}));

vi.mock('../../../../dist/hooks/useSessionChannel.js', () => ({
  useSessionChannel: () => ({ jobs: [], dismissJob: vi.fn(), advanceCursor: vi.fn() }),
}));

vi.mock('../../../../dist/app/AuthContext.js', () => ({
  useAuth: () => ({
    profile: {
      userId: 'user-1', tenantId: 'default', userName: 'ada', email: 'user@example.com', displayName: 'Ada Lovelace',
      roles: [], permissions: [], authenticationProviders: ['password'], isActive: true,
      createdAt: '2026-07-27T10:00:00Z', updatedAt: '2026-07-27T10:00:00Z',
    },
    accessToken: 'test-token',
    logout: vi.fn(),
    apiFetch: chatMocks.apiFetch,
  }),
}));

const json = (value: unknown) => ({ ok: true, status: 200, json: async () => value } as Response);
let events: unknown[] = [];
let afterQuestion: unknown[] = [];

beforeEach(() => {
  events = [started(1), asked(2)];
  afterQuestion = [];
  chatMocks.isRunning = false;
  chatMocks.startRun.mockReset().mockResolvedValue({ runId: 'run-2', sessionId: 's1' });
  chatMocks.respondToQuestion.mockReset().mockResolvedValue(undefined);
  chatMocks.apiFetch.mockReset().mockImplementation(async (path: string) => {
    if (path === '/api/lari/Sessions') return json([{ id: 's1', title: 'Videos' }]);
    if (path.endsWith('/history/events')) return json(events);
    if (path.includes('/events?afterSequence=')) return json(afterQuestion);
    if (path.endsWith('/history')) {
      return json([
        { id: 'u1', role: 'user', content: 'Make me a video', createdAt: '2026-12-13T09:59:00Z' },
        { id: 'a1', role: 'assistant', content: '', createdAt: '2026-12-13T10:00:00Z', runId: 'run-1' },
      ]);
    }
    return json([]);
  });
});

const open = () => render(<LariThemeProvider><LariChat initialSessionId="s1" /></LariThemeProvider>);
const composer = () => screen.getByLabelText('Message') as HTMLTextAreaElement;
const sendMessage = (text: string) => {
  fireEvent.change(composer(), { target: { value: text } });
  fireEvent.click(screen.getByRole('button', { name: 'Send message' }));
};

test('a reloaded conversation shows the waiting question and answers it on the run that asked', async () => {
  open();

  fireEvent.click(await screen.findByRole('radio', { name: '16:9' }));
  expect(composer().disabled).toBe(false);
  fireEvent.click(screen.getByRole('checkbox', { name: 'Music' }));
  fireEvent.click(screen.getByRole('button', { name: 'Send answers' }));

  expect(await screen.findByText('Answered')).toBeInTheDocument();
  expect(screen.getByText('16:9')).toBeInTheDocument();
  expect(chatMocks.respondToQuestion).toHaveBeenCalledWith(
    'run-1', 'ask-1',
    [{ selected: ['16:9'], other: null }, { selected: ['Music'], other: null }],
    expect.objectContaining({ runId: 'run-1', afterSequence: 2 }),
  );
});

test('a reloaded answered question shows the choice without another request', async () => {
  events = [started(1), asked(2), answered(3), completedCall(4, answerResult)];
  open();

  expect(await screen.findByText('Other: <b>a logo</b>')).toBeInTheDocument();
  expect(screen.queryByRole('button', { name: 'Send answers' })).toBeNull();
  expect(chatMocks.respondToQuestion).not.toHaveBeenCalled();
  expect(chatMocks.apiFetch.mock.calls.filter(([path]) => String(path).includes('/questions/'))).toEqual([]);
});

test('a new message leaves the skipping to the server and reads what happened to the replaced run', async () => {
  const replaced = [answered(3, 'dismissed'), runEvent(4, AgentRunEventType.RunCancelled)];
  chatMocks.startRun.mockImplementation(async () => {
    afterQuestion = replaced;
    return { runId: 'run-2', sessionId: 's1' };
  });
  open();
  await screen.findByRole('button', { name: 'Skip' });

  sendMessage('Never mind');

  expect(await screen.findByText('No answer was sent.')).toBeInTheDocument();
  expect(chatMocks.respondToQuestion).not.toHaveBeenCalled();
  expect(chatMocks.startRun.mock.calls[0][0]).toMatchObject({ input: 'Never mind', allowsUserQuestions: true });
  expect(chatMocks.apiFetch).toHaveBeenCalledWith('/api/lari/runs/run-1/events?afterSequence=2');
  expect(screen.queryByRole('button', { name: 'Skip' })).toBeNull();
});

test('keeps the draft and the question when the new message cannot be sent', async () => {
  chatMocks.startRun.mockRejectedValue(new Error('offline'));
  vi.spyOn(console, 'error').mockImplementation(() => undefined);
  open();
  await screen.findByRole('button', { name: 'Skip' });

  sendMessage('Never mind');

  await waitFor(() => expect(composer().value).toBe('Never mind'));
  expect(screen.getByRole('button', { name: 'Skip' })).toBeInTheDocument();
});

test('offers both Stop and Send while the live run waits for an answer', async () => {
  events = [];
  chatMocks.startRun.mockImplementation(async (_request: unknown, onEvent: (event: unknown) => void) => {
    onEvent(asked(2, { runId: 'run-2' }));
    return { runId: 'run-2', sessionId: 's1' };
  });
  open();
  await screen.findByText('Make me a video');
  chatMocks.startRun.mockClear();

  sendMessage('Ask me');
  chatMocks.isRunning = true;
  await screen.findByRole('button', { name: 'Skip' });

  fireEvent.change(composer(), { target: { value: 'x' } });
  expect(composer().disabled).toBe(false);
  expect(screen.getByRole('button', { name: 'Cancel run' })).toBeInTheDocument();
  expect(screen.getByRole('button', { name: 'Send message' })).toBeInTheDocument();
  expect(screen.getByText('The agent asked a question and is waiting for your answer.')).toBeInTheDocument();
});
