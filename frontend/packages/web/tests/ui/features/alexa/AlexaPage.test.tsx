import React from 'react';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import { AlexaPage } from '../../../../dist/features/alexa/AlexaPage.js';

const mocks = vi.hoisted(() => ({ apiFetch: vi.fn(), profile: {} as Record<string, unknown> }));

vi.mock('../../../../dist/app/AuthContext.js', () => ({
  useAuth: () => ({ profile: mocks.profile, apiFetch: mocks.apiFetch }),
}));

const reply = (status: number, body?: unknown) =>
  ({ ok: status >= 200 && status < 300, status, json: async () => body ?? {} }) as Response;

const server = (routes: Record<string, unknown>) =>
  mocks.apiFetch.mockImplementation(async (url: string, init?: RequestInit) => {
    const key = `${init?.method ?? 'GET'} ${url}`;
    return key in routes ? reply(200, routes[key]) : reply(404);
  });

beforeEach(() => {
  mocks.apiFetch.mockReset();
  mocks.profile = { userId: 'u1', roles: [], permissions: [] };
});

afterEach(cleanup);

describe('AlexaPage', () => {
  test('shows the privacy notice and a voice code, without administration', async () => {
    server({
      'GET /api/me/alexa/voice-links': [],
      'POST /api/me/alexa/voice-links/code': { code: '123456', expiresAt: new Date(Date.now() + 600_000).toISOString() },
    });
    render(<AlexaPage />);

    expect(screen.getByText(/never the audio/)).toBeInTheDocument();
    fireEvent.click(await screen.findByRole('button', { name: 'Get a voice code' }));

    expect(await screen.findByLabelText('Voice code')).toHaveTextContent('123456');
    expect(screen.queryByText('Account linking')).not.toBeInTheDocument();
    expect(mocks.apiFetch).not.toHaveBeenCalledWith('/api/admin/alexa/skill');
  });

  test('a manager generates the client and sees the secret', async () => {
    mocks.profile = { userId: 'u1', roles: [], permissions: ['lari.channels.manage'] };
    server({
      'GET /api/me/alexa/voice-links': [],
      'GET /api/admin/oauth/alexa/devices': [],
      'GET /api/admin/alexa/skill': { skillId: '', channelOn: true },
      'GET /api/admin/oauth/alexa': { clientId: null, redirectUris: [] },
      'POST /api/admin/oauth/alexa/secret': { clientId: 'lari-alexa-1', clientSecret: 'shown-once' },
    });
    render(<AlexaPage />);

    fireEvent.click(await screen.findByRole('button', { name: 'Generate client ID and secret' }));

    expect(await screen.findByText('shown-once')).toBeInTheDocument();
    expect(screen.getByText('Copy the secret now. It will not be shown again.')).toBeInTheDocument();
  });

  test('has one save bar for the page, and discards what was typed', async () => {
    mocks.profile = { userId: 'u1', roles: [], permissions: ['lari.channels.manage'] };
    server({
      'GET /api/admin/alexa/skill': { skillId: 'old', channelOn: true },
      'GET /api/admin/oauth/alexa': { clientId: 'c1', redirectUris: ['https://a.example'] },
      'PUT /api/admin/alexa/skill': {},
    });
    render(<AlexaPage />);

    const skill = await screen.findByLabelText('Skill ID');
    const uris = await screen.findByLabelText('Return addresses shown by the Alexa console, one per line');
    expect(screen.queryByRole('button', { name: 'Save' })).toBeNull();

    fireEvent.change(skill, { target: { value: 'new' } });
    fireEvent.change(uris, { target: { value: 'https://b.example' } });
    expect(screen.getAllByRole('button', { name: 'Save' })).toHaveLength(1);

    fireEvent.click(screen.getByRole('button', { name: 'Discard changes' }));
    expect(skill).toHaveValue('old');
    expect(uris).toHaveValue('https://a.example');
    expect(screen.queryByRole('button', { name: 'Save' })).toBeNull();
  });

  test('with the channel off nothing is asked to be saved', async () => {
    mocks.profile = { userId: 'u1', roles: [], permissions: ['lari.channels.manage'] };
    server({ 'GET /api/admin/alexa/skill': { skillId: '', channelOn: false } });
    render(<AlexaPage />);

    expect(await screen.findByText('Alexa is off, so the skill ID cannot be changed.')).toBeInTheDocument();
    expect(screen.getByLabelText('Skill ID')).toBeDisabled();
    expect(screen.queryByRole('button', { name: 'Save' })).toBeNull();
  });
});
