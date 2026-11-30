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

  beforeEach(() => {
    window.history.replaceState({}, '', '/admin');
    global.fetch = vi.fn(async (input: RequestInfo | URL) => {
      const url = typeof input === 'string' ? input : input.toString();
      if (url.includes('/api/auth/status')) return jsonResponse(authStatus);
      if (url.includes('/api/admin/security-audit')) return jsonResponse(entries);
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
    expect(screen.getByText(/2 events hidden/)).toBeInTheDocument();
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

  it('filters by an event type present in the loaded events and records it in the URL', async () => {
    renderPanel();
    await screen.findByText('bad-user');

    const select = screen.getByLabelText('Audit event type');
    await act(async () => {
      fireEvent.mouseDown(select);
    });
    // Types present are offered; types absent are not.
    expect(await screen.findByRole('option', { name: 'Login failed' })).toBeInTheDocument();
    expect(screen.queryByRole('option', { name: 'Tenant created' })).toBeNull();
    await act(async () => {
      fireEvent.click(screen.getByRole('option', { name: 'MFA enabled' }));
    });

    await waitFor(() => expect(screen.queryByText('bad-user')).toBeNull());
    expect(screen.getByText('mfa-user')).toBeInTheDocument();
    expect(new URLSearchParams(window.location.search).get('auditEvent')).toBe('MfaEnabled');
  });

  it('shows successful sign-ins when that event type is chosen explicitly', async () => {
    window.history.replaceState({}, '', '/admin?auditEvent=LoginSucceeded');
    renderPanel();

    expect(await screen.findByText('ok-user')).toBeInTheDocument();
    expect(screen.queryByText('bad-user')).toBeNull();
  });
});
