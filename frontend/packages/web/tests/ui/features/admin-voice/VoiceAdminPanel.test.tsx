import React from 'react';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import VoiceAdminPanel from '../../../../dist/features/admin-voice/VoiceAdminPanel.js';

const response = (body: unknown, status = 200) => ({
  ok: status < 400,
  status,
  headers: new Headers(),
  json: async () => body,
}) as Response;

const range = (min: number, max: number, value: number) => ({ min, max, default: value });
const ranges = {
  maxMessageSeconds: range(10, 600, 120),
  maxMessageBytes: range(1048576, 26214400, 10485760),
  maxUtteranceSeconds: range(10, 180, 60),
  endOfSpeechSilenceMilliseconds: range(300, 2000, 600),
  dailyMinutesPerUser: range(0, 600, 60),
  maxSpokenCharacters: range(200, 20000, 3000),
  audioRetentionDays: range(0, 30, 7),
  conversationSessionMinutes: range(5, 120, 30),
  conversationIdleSeconds: range(30, 600, 120),
  maxChannelNoteSeconds: range(10, 900, 300),
};
const limits = {
  ...Object.fromEntries(Object.entries(ranges).map(([key, value]) => [key, value.default])),
  storeConversationAudio: false,
};
const local = { transcriptionModule: 'local-speech', speechModule: 'local-speech' };

function mockApi(engines = local, status = 200) {
  const saved: unknown[] = [];
  global.fetch = vi.fn(async (_input: RequestInfo | URL, init?: RequestInit) => {
    if (init?.method === 'PUT') {
      saved.push(JSON.parse(String(init.body)));
      return response({}, 204);
    }
    return status < 400
      ? response({ limits, engines, ranges })
      : response({ code: 'voice_not_configured', message: 'Voice is not configured on this host.' }, status);
  }) as typeof fetch;
  return saved;
}

const open = () => render(
  <AuthProvider>
    <VoiceAdminPanel modules={[]} onNotice={() => undefined} onError={() => undefined} />
  </AuthProvider>,
);

describe('VoiceAdminPanel', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
  });

  it('shows the saved values and that audio stays on this server', async () => {
    mockApi();
    open();
    expect(await screen.findByLabelText('Keep recorded audio (days)')).toHaveValue('7');
    expect(screen.getByLabelText('Largest audio (MB)')).toHaveValue('10');
    expect(screen.getByText('Your recordings are turned into text on this server.')).toBeInTheDocument();
  });

  it('names the company that receives the audio of a paid engine', async () => {
    mockApi({ transcriptionModule: 'openai-transcription', speechModule: 'local-speech' });
    open();
    expect(await screen.findByText('Your recordings are sent to OpenAI to be turned into text.')).toBeInTheDocument();
  });

  it('saves the limits in stored units with the engines', async () => {
    const saved = mockApi();
    open();
    fireEvent.change(await screen.findByLabelText('Largest audio (MB)'), { target: { value: '5' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(saved).toHaveLength(1));
    expect(saved[0]).toEqual({ limits: { ...limits, maxMessageBytes: 5242880 }, engines: local });
  });

  it('does not save a value out of range', async () => {
    mockApi();
    open();
    fireEvent.change(await screen.findByLabelText('Keep recorded audio (days)'), { target: { value: '90' } });
    expect(screen.getByText('Type a whole number from 0 to 30.')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Save' })).toBeDisabled();
  });

  it('enables saving only after a change, says why it is blocked and discards', async () => {
    mockApi();
    open();
    const retention = await screen.findByLabelText('Keep recorded audio (days)');
    expect(screen.getByRole('button', { name: 'Save' })).toBeDisabled();

    fireEvent.change(retention, { target: { value: '90' } });
    expect(screen.getByText('Fix the marked fields to save.')).toBeInTheDocument();

    fireEvent.click(screen.getByRole('button', { name: 'Discard changes' }));
    expect(retention).toHaveValue('7');
    expect(screen.getByRole('button', { name: 'Save' })).toBeDisabled();
  });

  it('shows the minutes of each person by name, or by id when the name is not known', async () => {
    global.fetch = vi.fn(async (input: RequestInfo | URL) =>
      String(input).includes('/api/admin/users')
        ? response([{ userId: 'u1', displayName: 'Ana Souza', userName: 'ana' }])
        : response({
          limits,
          engines: local,
          ranges,
          usageToday: { seconds: 120, people: 2, byPerson: [{ userId: 'u1', seconds: 90 }, { userId: 'alexa-guest', seconds: 30 }] },
        })) as typeof fetch;
    open();
    const list = await screen.findByRole('list', { name: 'Minutes per person' });
    expect(list).toHaveTextContent('1.5 min');
    expect(list).toHaveTextContent('alexa-guest');
  });

  it('says that voice is not set up', async () => {
    mockApi(local, 404);
    open();
    expect(await screen.findByText('Voice is not set up')).toBeInTheDocument();
  });

  it('restores the advanced defaults in the form and saves nothing by itself', async () => {
    const saved = mockApi();
    open();
    const size = await screen.findByLabelText('Largest audio (MB)');
    const before = (size as HTMLInputElement).value;
    fireEvent.change(size, { target: { value: '5' } });
    fireEvent.click(screen.getByRole('button', { name: 'Restore defaults' }));
    expect(size).toHaveValue(String(ranges.maxMessageBytes.default / (1024 * 1024)));
    expect(before).toBeTruthy();
    expect(saved).toHaveLength(0);
  });
});
