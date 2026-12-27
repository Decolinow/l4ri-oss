import React from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import { WebhooksPanel, parseEventTypes } from '../../../../dist/features/admin-integrations/WebhooksPanel.js';
import { PersonalTokensPanel, personalTokenState } from '../../../../dist/features/admin-integrations/PersonalTokensPanel.js';
import { clickRowAction } from '../../rowActionHelper';

vi.setConfig({ testTimeout: 30_000 });

function jsonResponse(body: unknown, ok = true, status = ok ? 200 : 400) {
  return { ok, status, json: async () => body, headers: new Headers() } as Response;
}

const authStatus = {
  requiresBootstrap: false,
  registrationEnabled: false,
  passwordRegistrationEnabled: true,
  googleAuthenticationEnabled: false,
  gitHubAuthenticationEnabled: false,
  googleConfigured: false,
  gitHubConfigured: false,
};

const webhook = {
  id: '11111111-1111-1111-1111-111111111111',
  url: 'https://hooks.example.test/lari',
  eventTypes: ['run.completed', 'approval.requested'],
  enabled: true,
  description: 'Ops channel',
  secretHint: 'ab12',
  createdAt: '2026-12-16T09:00:00Z',
  createdBy: 'admin',
  updatedAt: '2026-12-16T09:00:00Z',
};

const delivery = {
  id: '22222222-2222-2222-2222-222222222222',
  subscriptionId: webhook.id,
  eventId: 'evt_1',
  eventType: 'run.completed',
  status: 'Failed',
  createdAt: '2026-12-16T09:01:00Z',
  attemptCount: 3,
  lastStatusCode: 500,
  lastError: null,
};

const token = {
  id: '33333333-3333-3333-3333-333333333333',
  userId: 'user-7',
  name: 'CI script',
  tokenPrefix: 'lpt_ab12',
  permissions: ['lari.runs.execute'],
  createdAt: '2026-12-01T00:00:00Z',
  expiresAt: '2027-01-01T00:00:00Z',
  lastUsedAt: null,
  revokedAt: null,
  revokedBy: null,
  active: true,
};

type Call = { method: string; url: string; body?: unknown };

function mockFetch(routes: (method: string, url: string, body: unknown) => unknown, calls: Call[]) {
  return vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = typeof input === 'string' ? input : input.toString();
    const method = init?.method || 'GET';
    if (url.includes('/api/auth/status')) return jsonResponse(authStatus);
    const body = init?.body ? JSON.parse(String(init.body)) : undefined;
    calls.push({ method, url, body });
    const answer = routes(method, url, body);
    if (answer === undefined) throw new Error(`Unexpected fetch call: ${method} ${url}`);
    return jsonResponse(answer);
  });
}

describe('WebhooksPanel', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
  });

  const routes = (method: string, url: string): unknown => {
    if (method === 'GET' && url.endsWith('/api/admin/webhooks')) return [webhook];
    if (method === 'GET' && url.includes('/api/admin/webhooks/deliveries')) return [delivery];
    return {};
  };

  it('lists the webhooks and the delivery log', async () => {
    global.fetch = mockFetch(routes, []) as unknown as typeof fetch;

    render(<AuthProvider><WebhooksPanel onNotice={() => undefined} onError={() => undefined} /></AuthProvider>);

    expect((await screen.findAllByText('https://hooks.example.test/lari')).length).toBeGreaterThan(0);
    expect(screen.getByText('Ops channel')).toBeInTheDocument();
    expect(screen.getByText('run.completed, approval.requested')).toBeInTheDocument();
    expect(screen.getByText('Recent deliveries')).toBeInTheDocument();
    expect(screen.getByText('500')).toBeInTheDocument();
  });

  it('creates a webhook with the typed events and shows the secret once', async () => {
    const calls: Call[] = [];
    global.fetch = mockFetch((method, url) => (
      method === 'POST' && url.endsWith('/api/admin/webhooks')
        ? { webhook, secret: 'whsec_shown_once' }
        : routes(method, url)
    ), calls) as unknown as typeof fetch;
    const onNotice = vi.fn();

    render(<AuthProvider><WebhooksPanel onNotice={onNotice} onError={() => undefined} /></AuthProvider>);
    await screen.findAllByText('https://hooks.example.test/lari');

    fireEvent.click(screen.getByRole('button', { name: /New webhook/i }));
    fireEvent.change(screen.getByPlaceholderText('https://hooks.example.com/lari'), { target: { value: ' https://new.example.test/in ' } });
    const events = screen.getByRole('textbox', { name: /Event types/i });
    fireEvent.change(events, { target: { value: 'run.*, run.*  approval.requested' } });

    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: /Save webhook$/i }));
    });

    await waitFor(() => expect(calls.some((call) => call.method === 'POST')).toBe(true));
    const created = calls.find((call) => call.method === 'POST')!;
    expect(created.body).toEqual({ url: 'https://new.example.test/in', eventTypes: ['run.*', 'approval.requested'], description: null });
    expect(await screen.findByText('Signing secret')).toBeInTheDocument();
    expect(screen.getByText(/shown only once/i)).toBeInTheDocument();
    expect(onNotice).toHaveBeenCalledWith('Webhook created.');
  });

  it('blocks saving without an address or events', async () => {
    global.fetch = mockFetch(routes, []) as unknown as typeof fetch;

    render(<AuthProvider><WebhooksPanel onNotice={() => undefined} onError={() => undefined} /></AuthProvider>);
    await screen.findAllByText('https://hooks.example.test/lari');

    fireEvent.click(screen.getByRole('button', { name: /New webhook/i }));
    expect((screen.getByRole('button', { name: /Save webhook$/i }) as HTMLButtonElement).disabled).toBe(true);
    expect(screen.getByText('Required: Address')).toBeInTheDocument();
  });

  it('sends a test event and queues a resend of a delivery', async () => {
    const calls: Call[] = [];
    global.fetch = mockFetch(routes, calls) as unknown as typeof fetch;
    const onNotice = vi.fn();

    render(<AuthProvider><WebhooksPanel onNotice={onNotice} onError={() => undefined} /></AuthProvider>);
    await screen.findAllByText('https://hooks.example.test/lari');

    await clickRowAction('Send test', 'https://hooks.example.test/lari');
    await waitFor(() => expect(calls.some((call) => call.url.endsWith(`/api/admin/webhooks/${webhook.id}/test`))).toBe(true));
    expect(onNotice).toHaveBeenCalledWith('A test event was queued.');

    await clickRowAction('Resend', 'run.completed evt_1');
    await waitFor(() => expect(calls.some((call) => call.url.endsWith(`/deliveries/${delivery.id}/resend`))).toBe(true));
  });

  it('parses the event field into a list without blanks or repeats', () => {
    expect(parseEventTypes('run.completed,  run.failed\nrun.completed ,')).toEqual(['run.completed', 'run.failed']);
    expect(parseEventTypes('  ')).toEqual([]);
  });
});

describe('PersonalTokensPanel', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
  });

  it('lists the tokens of the tenant without a value and revokes an active one after confirmation', async () => {
    const calls: Call[] = [];
    global.fetch = mockFetch((method, url) => (
      method === 'GET' && url.endsWith('/api/admin/personal-tokens') ? [token]
        : method === 'GET' && url.endsWith('/api/admin/users') ? [{ userId: 'user-7', displayName: 'Ana Souza' }]
        : method === 'DELETE' ? {} : undefined
    ), calls) as unknown as typeof fetch;
    const onNotice = vi.fn();

    render(<AuthProvider><PersonalTokensPanel onNotice={onNotice} onError={() => undefined} /></AuthProvider>);

    expect(await screen.findByText('CI script')).toBeInTheDocument();
    expect(await screen.findByText('Ana Souza')).toBeInTheDocument();
    expect(screen.getByText('Never')).toBeInTheDocument();

    await clickRowAction('Revoke', 'CI script');
    const dialog = (await screen.findAllByText('Revoke the token "CI script"?'))[0].closest('[role="dialog"]') as HTMLElement;
    await act(async () => {
      fireEvent.click(within(dialog).getByRole('button', { name: 'Revoke token' }));
    });

    await waitFor(() => expect(calls.some((call) => call.method === 'DELETE')).toBe(true));
    expect(calls.find((call) => call.method === 'DELETE')!.url).toContain(`/api/admin/personal-tokens/${token.id}`);
    expect(onNotice).toHaveBeenCalledWith('Token revoked.');
  });

  it('offers no revoke action for a token that is already revoked', async () => {
    global.fetch = mockFetch(() => [{ ...token, active: false, revokedAt: '2026-12-10T00:00:00Z', revokedBy: 'admin' }], []) as unknown as typeof fetch;

    render(<AuthProvider><PersonalTokensPanel onNotice={() => undefined} onError={() => undefined} /></AuthProvider>);

    await screen.findByText('CI script');
    expect(screen.queryByRole('button', { name: /Revoke CI script/ })).toBeNull();
    expect(screen.queryByRole('button', { name: /More actions for CI script/ })).toBeNull();
  });

  it('tells active, revoked and expired tokens apart', () => {
    expect(personalTokenState(token)).toBe('active');
    expect(personalTokenState({ ...token, active: false })).toBe('expired');
    expect(personalTokenState({ ...token, active: false, revokedAt: '2026-12-10T00:00:00Z' })).toBe('revoked');
  });
});
