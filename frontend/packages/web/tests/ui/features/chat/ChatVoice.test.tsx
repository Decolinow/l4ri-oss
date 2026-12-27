import React from 'react';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, expect, test, vi } from 'vitest';
import LariChat from '../../../../dist/pages/ChatPage/LariChat.js';
import { reconstructHistory } from '../../../../src/features/chat/reconstructHistory';
import { describeRefusal, loadVoiceSetup } from '../../../../src/features/chat/voice/voiceClient';

vi.setConfig({ testTimeout: 20000 });

const chatMocks = vi.hoisted(() => ({ startRun: vi.fn(), apiFetch: vi.fn() }));

vi.mock('../../../../dist/hooks/useLari.js', () => ({
  useLari: () => ({
    isRunning: false,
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
    profile: { userId: 'user-1', tenantId: 'default', displayName: 'Ada Lovelace', roles: [], permissions: [] },
    accessToken: 'test-token',
    apiFetch: chatMocks.apiFetch,
  }),
}));

const json = (value: unknown, status = 200) => ({
  ok: status < 300, status, headers: new Headers(), json: async () => value, text: async () => JSON.stringify(value),
} as Response);

let limits = { maxMessageSeconds: 120, maxMessageBytes: 10 * 1024 * 1024 };
let transcription: () => Response;

class FakeRecorder {
  static isTypeSupported = () => true;
  state = 'inactive';
  mimeType = 'audio/webm';
  ondataavailable: ((event: { data: Blob }) => void) | null = null;
  onstop: (() => void) | null = null;
  start() { this.state = 'recording'; }
  stop() {
    this.state = 'inactive';
    this.ondataavailable?.({ data: new Blob(['audio']) });
    this.onstop?.();
  }
}

beforeEach(() => {
  window.localStorage.clear();
  limits = { maxMessageSeconds: 120, maxMessageBytes: 10 * 1024 * 1024 };
  transcription = () => json({ text: 'turn on the light', audioMediaId: 'media-1' });
  vi.stubGlobal('MediaRecorder', FakeRecorder);
  Object.defineProperty(navigator, 'mediaDevices', {
    configurable: true,
    value: { getUserMedia: vi.fn().mockResolvedValue({ getTracks: () => [{ stop: vi.fn() }] }) },
  });
  chatMocks.startRun.mockReset().mockResolvedValue({ runId: 'run-1', sessionId: 's1' });
  chatMocks.apiFetch.mockReset().mockImplementation(async (path: string) => {
    if (path === '/api/lari/voice/consent') return json({ version: '1', accepted: true });
    if (path === '/api/lari/voice/preferences') return json({});
    if (path === '/api/lari/voice/limits') return json(limits);
    if (path === '/api/lari/voice/transcriptions') return transcription();
    if (path.endsWith('/active-run')) return json(null, 204);
    return json([]);
  });
});

afterEach(() => vi.unstubAllGlobals());

const composer = () => screen.getByLabelText('Message') as HTMLTextAreaElement;

const record = async () => {
  render(<LariChat />);
  fireEvent.click(await screen.findByRole('button', { name: 'Dictate a voice message' }));
  await screen.findByText(/Recording 0:00 of/);
};

const dictate = async () => {
  await record();
  fireEvent.click(screen.getByRole('button', { name: 'Stop recording' }));
  await waitFor(() => expect(composer().value).toBe('turn on the light'));
};

test('the transcript can be corrected before it is sent, and is sent as spoken', async () => {
  await dictate();
  expect(chatMocks.startRun).not.toHaveBeenCalled();

  fireEvent.change(composer(), { target: { value: 'turn on the lamp' } });
  fireEvent.click(screen.getByRole('button', { name: 'Send message' }));

  await waitFor(() => expect(chatMocks.startRun).toHaveBeenCalledTimes(1));
  expect(chatMocks.startRun.mock.calls[0][0]).toMatchObject({ input: 'turn on the lamp', inputOrigin: 1, voiceAudioId: 'media-1' });
});

test('discarding the recording removes its text', async () => {
  await dictate();

  fireEvent.click(screen.getByRole('button', { name: 'Discard audio and text' }));

  expect(composer().value).toBe('');
});

test('the recording stops at the limit and says so', async () => {
  limits = { ...limits, maxMessageSeconds: 1 };
  await record();

  await screen.findByText(/stopped at the limit of 0:01/);
  await waitFor(() => expect(composer().value).toBe('turn on the light'));
});

test('a refused audio says the limit and can be tried again', async () => {
  transcription = () => json({ code: 'voice_audio_too_long', limit: 120 }, 413);
  await record();
  fireEvent.click(screen.getByRole('button', { name: 'Stop recording' }));

  await screen.findByText(/longer than the limit of 2:00/);
  expect(screen.getByRole('button', { name: 'Try again' })).toBeInTheDocument();
});

test('a server without voice offers nothing', async () => {
  await expect(loadVoiceSetup(async () => json([]))).resolves.toBeNull();
  await expect(loadVoiceSetup(async () => json({ code: 'voice_not_configured' }, 404))).resolves.toBeNull();
});

test('a refusal names the number', () => {
  expect(describeRefusal({ code: 'voice_audio_too_large', limit: 10 * 1024 * 1024 })).toContain('10 MB');
  expect(describeRefusal({ code: 'voice_daily_minutes_exhausted', limit: 60 })).toContain('60 voice minutes');
});

test('a spoken message read from the history stays spoken', () => {
  const [spoken, typed] = reconstructHistory([
    { id: '1', role: 'user', content: 'yes', createdAt: '', inputOrigin: 1, voiceAudioId: 'media-1' },
    { id: '2', role: 'user', content: 'yes', createdAt: '', inputOrigin: null },
  ], []);

  expect(spoken.voice).toEqual({ origin: 1, audioMediaId: 'media-1' });
  expect(typed.voice).toBeUndefined();
});
