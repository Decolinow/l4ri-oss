import React from 'react';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import SecurityAuditAdminPanel from '../../../../dist/features/admin-security-audit/SecurityAuditAdminPanel.js';

function jsonResponse(body: unknown, ok = true) {
  return {
    ok,
    json: async () => body,
  } as Response;
}

describe('SecurityAuditAdminPanel', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
  });

  it('loads the audit trail and re-fetches with a userId filter and a different limit', async () => {
    const calls: string[] = [];

    const fetchMock = vi.fn(async (input: RequestInfo | URL) => {
      const url = typeof input === 'string' ? input : input.toString();

      if (url.includes('/api/auth/status')) {
        return jsonResponse({
          requiresBootstrap: false,
          registrationEnabled: false,
          passwordRegistrationEnabled: true,
          googleAuthenticationEnabled: false,
          gitHubAuthenticationEnabled: false,
          googleConfigured: false,
          gitHubConfigured: false,
        });
      }

      if (url.includes('/api/admin/security-audit')) {
        calls.push(url);
        return jsonResponse([
          {
            id: 'entry-1',
            tenantId: 'default',
            userId: 'user-1',
            identifier: 'admin',
            action: 'LoginFailed',
            detail: 'Invalid password.',
            timestamp: '2026-01-01T00:00:00Z',
          },
        ]);
      }

      throw new Error(`Unexpected fetch call: ${url}`);
    });
    global.fetch = fetchMock as unknown as typeof fetch;

    render(
      <AuthProvider>
        <SecurityAuditAdminPanel onError={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByText('Security audit trail')).toBeInTheDocument();
    expect(await screen.findByText('admin')).toBeInTheDocument();
    expect(screen.getByText('Login failed')).toBeInTheDocument();
    expect(screen.getByText('Invalid password.')).toBeInTheDocument();

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0]).toMatch(/limit=50/);
    expect(calls[0]).not.toMatch(/userId=/);

    // Without a user list the filter offers the people the loaded events name.
    await act(async () => {
      fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Filter by user (optional)' }));
      fireEvent.click(await screen.findByRole('option', { name: /admin/ }));
    });

    await waitFor(() => expect(calls).toHaveLength(2));
    expect(calls[1]).toMatch(/userId=user-1/);

    const limitSelect = screen.getByLabelText('Audit event limit');
    await act(async () => {
      fireEvent.mouseDown(limitSelect);
      fireEvent.click(await screen.findByRole('option', { name: '200' }));
    });

    await waitFor(() => expect(calls).toHaveLength(3));
    expect(calls[2]).toMatch(/limit=200/);
  });
});
