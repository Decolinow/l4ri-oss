import React from 'react';
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import { WhatsAppLinkCard } from '../../../../dist/features/preferences/WhatsAppLinkCard.js';

const mocks = vi.hoisted(() => ({ apiFetch: vi.fn(), profile: { mfaEnabled: false } as Record<string, unknown> }));

vi.mock('../../../../dist/app/AuthContext.js', () => ({
  useAuth: () => ({ profile: mocks.profile, apiFetch: mocks.apiFetch }),
}));

const reply = (status: number, body?: unknown) =>
  ({ ok: status >= 200 && status < 300, status, json: async () => body ?? {} }) as Response;

const link = (state: string) => ({ id: 'l1', channel: 'whatsapp', state, maskedNumber: '+55 11 •••• 4321' });
const chat = 'https://wa.me/5511900000000?text=VINCULAR%20483920';

const flush = (ms = 0) => act(async () => { await vi.advanceTimersByTimeAsync(ms); });

/** A link awaiting confirmation until `confirmed` is called. */
const server = () => {
  let state = 'AwaitingConfirmation';
  mocks.apiFetch.mockImplementation(async (url: string, init?: RequestInit) => (init?.method === 'POST'
    ? reply(200, { code: '483920', message: 'VINCULAR 483920', expiresAt: new Date(Date.now() + 600_000).toISOString(), consentText: 'Aceito.', openChatUrl: chat })
    : reply(200, [link(state)])));
  return { confirmed: () => { state = 'Active'; } };
};

beforeEach(() => {
  vi.useFakeTimers();
  mocks.apiFetch.mockReset();
});

afterEach(() => {
  cleanup();
  vi.useRealTimers();
});

describe('WhatsAppLinkCard', () => {
  test('without a link says the number is not authorized', async () => {
    mocks.apiFetch.mockResolvedValue(reply(200, []));
    render(<WhatsAppLinkCard />);
    await flush();

    expect(screen.getByText('Your number is not authorized. Ask an administrator.')).toBeInTheDocument();
  });

  test('shows nothing when the server has no such route', async () => {
    mocks.apiFetch.mockResolvedValue(reply(404));
    const { container } = render(<WhatsAppLinkCard />);
    await flush();

    expect(container).toBeEmptyDOMElement();
  });

  test('shows the code, the wa.me link and the countdown, then the connected number', async () => {
    const api = server();
    render(<WhatsAppLinkCard />);
    await flush();

    fireEvent.click(screen.getByRole('button', { name: 'Confirm my number' }));
    await flush();

    expect(screen.getByText('483920')).toBeInTheDocument();
    expect(screen.getByRole('link', { name: 'Open in WhatsApp' })).toHaveAttribute('href', chat);
    expect(screen.getByRole('timer')).toHaveTextContent('Valid for 10:00');
    await flush(61_000);
    expect(screen.getByRole('timer')).toHaveTextContent('Valid for 8:59');

    api.confirmed();
    await flush(3000);
    expect(screen.getByText('+55 11 •••• 4321 is connected.')).toBeInTheDocument();
    expect(screen.queryByText('483920')).toBeNull();
    expect(screen.getByRole('button', { name: 'Set up the authenticator' })).toBeInTheDocument();
  });

  test('an expired code is hidden and another one is offered', async () => {
    server();
    render(<WhatsAppLinkCard />);
    await flush();
    fireEvent.click(screen.getByRole('button', { name: 'Confirm my number' }));
    await flush();

    await flush(600_000);

    expect(screen.queryByText('483920')).toBeNull();
    expect(screen.getByRole('button', { name: 'Get another code' })).toBeInTheDocument();
  });
});
