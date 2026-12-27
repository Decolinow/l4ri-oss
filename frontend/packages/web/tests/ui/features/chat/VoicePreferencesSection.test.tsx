import React from 'react';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import { VoicePreferencesSection } from '../../../../dist/features/chat/voice/VoicePreferencesSection.js';

const json = (body: unknown) => ({ ok: true, status: 200, headers: new Headers(), json: async () => body }) as Response;

describe('VoicePreferencesSection', () => {
  it('saves a choice as soon as it is made', async () => {
    const calls: { path: string; method: string }[] = [];
    const apiFetch = vi.fn(async (path: string, init?: RequestInit) => {
      calls.push({ path, method: init?.method ?? 'GET' });
      return json(path === '/api/lari/voice/consent' ? { version: '1', accepted: true } : {});
    });
    render(<VoicePreferencesSection apiFetch={apiFetch} />);

    fireEvent.click(await screen.findByRole('switch', { name: 'Read answers aloud' }));

    await waitFor(() => expect(calls.some((call) => call.method === 'PUT' && call.path === '/api/lari/voice/preferences')).toBe(true));
    expect(screen.queryByRole('button', { name: 'Save voice preferences' })).not.toBeInTheDocument();
  });
});
