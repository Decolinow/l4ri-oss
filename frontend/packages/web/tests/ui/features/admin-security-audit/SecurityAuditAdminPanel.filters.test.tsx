import React from 'react';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import SecurityAuditAdminPanel from '../../../../dist/features/admin-security-audit/SecurityAuditAdminPanel.js';

function jsonResponse(body: unknown) {
  return { ok: true, json: async () => body } as Response;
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

const entry = (id: string, action: string, identifier: string, detail: string) => ({
  id,
  tenantId: 'default',
  userId: 'user-1',
  identifier,
  action,
  detail,
  timestamp: '2026-01-01T00:00:00Z',
});

const entries = [
  entry('1', 'LoginSucceeded', 'ok-user', 'Signed in.'),
  entry('2', 'LoginSucceeded', 'ok-user-2', 'Signed in again.'),
  entry('3', 'LoginFailed', 'bad-user', 'Invalid password.'),
  entry('4', 'MfaEnabled', 'mfa-user', 'MFA turned on.'),
];

describe('security audit filters', () => {
  const originalFetch = global.fetch;
  let calls: URLSearchParams[] = [];

  beforeEach(() => {
    window.history.replaceState({}, '', '/admin');
    calls = [];
    global.fetch = vi.fn(async (input: RequestInfo | URL) => {
      const url = typeof input === 'string' ? input : input.toString();
      if (url.includes('/api/auth/status')) return jsonResponse(authStatus);
      if (url.includes('/api/admin/security-audit')) {
        // The server does the filtering; this one honors the event type and the sign-in switch.
        const query = new URL(url, 'http://localhost').searchParams;
        calls.push(query);
        const action = query.get('action');
        return jsonResponse(entries.filter((row) => (action ? row.action === action
          : query.get('excludeSignIns') !== 'true' || row.action !== 'LoginSucceeded')));
      }
      throw new Error(`Unexpected fetch call: ${url}`);
    }) as unknown as typeof fetch;
  });

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    window.history.replaceState({}, '', '/');
    vi.restoreAllMocks();
  });

  function renderPanel() {
    render(
      <AuthProvider>
        <SecurityAuditAdminPanel onError={() => undefined} />
      </AuthProvider>
    );
  }

  it('hides successful sign-ins by default and keeps failed sign-ins visible', async () => {
    renderPanel();

    expect(await screen.findByText('bad-user')).toBeInTheDocument();
    expect(screen.getByText('mfa-user')).toBeInTheDocument();
    expect(screen.queryByText('ok-user')).toBeNull();
    expect(screen.getByRole('switch', { name: 'Hide sign-ins' })).toBeChecked();
    expect(calls.at(-1)?.get('excludeSignIns')).toBe('true');
  });

  it('asks the server for one address', async () => {
    renderPanel();
    await screen.findByText('bad-user');

    fireEvent.change(screen.getByRole('textbox', { name: 'IP address' }), { target: { value: '203.0.113.7' } });

    await waitFor(() => expect(calls.at(-1)?.get('sourceIp')).toBe('203.0.113.7'));
  });

  it('asks the server to search, so events that were not loaded are found too', async () => {
    renderPanel();
    await screen.findByText('bad-user');

    fireEvent.change(screen.getByRole('textbox', { name: 'Search the audit trail' }), { target: { value: 'two-step' } });

    await waitFor(() => expect(calls.at(-1)?.get('q')).toBe('two-step'));
    expect(calls.at(-1)?.getAll('textAction')).toContain('MfaEnabled');
  });

  it('shows sign-ins again when the toggle is switched off and keeps that in the URL', async () => {
    renderPanel();
    await screen.findByText('bad-user');

    await act(async () => {
      fireEvent.click(screen.getByRole('switch', { name: 'Hide sign-ins' }));
    });

    expect(await screen.findByText('ok-user')).toBeInTheDocument();
    expect(new URLSearchParams(window.location.search).get('showSignIns')).toBe('1');
  });

  it('starts from the URL query', async () => {
    window.history.replaceState({}, '', '/admin?tab=security-audit&showSignIns=1');
    renderPanel();

    expect(await screen.findByText('ok-user')).toBeInTheDocument();
    expect(screen.getByRole('switch', { name: 'Hide sign-ins' })).not.toBeChecked();
    expect(new URLSearchParams(window.location.search).get('tab')).toBe('security-audit');
  });

  it('offers every event type, asks the server for the picked one and records it in the URL', async () => {
    renderPanel();
    await screen.findByText('bad-user');

    const select = screen.getByLabelText('Audit event type');
    await act(async () => {
      fireEvent.mouseDown(select);
    });
    // Every type is offered: the one searched for may not be among the events loaded.
    expect(await screen.findByRole('option', { name: 'Organization created' })).toBeInTheDocument();
    await act(async () => {
      fireEvent.click(screen.getByRole('option', { name: 'Two-step verification turned on' }));
    });

    await waitFor(() => expect(screen.queryByText('bad-user')).toBeNull());
    expect(screen.getByText('mfa-user')).toBeInTheDocument();
    expect(calls.at(-1)?.get('action')).toBe('MfaEnabled');
    expect(new URLSearchParams(window.location.search).get('auditEvent')).toBe('MfaEnabled');
  });

  it('shows successful sign-ins when that event type is chosen explicitly', async () => {
    window.history.replaceState({}, '', '/admin?auditEvent=LoginSucceeded');
    renderPanel();

    expect(await screen.findByText('ok-user')).toBeInTheDocument();
    expect(screen.queryByText('bad-user')).toBeNull();
  });
});
