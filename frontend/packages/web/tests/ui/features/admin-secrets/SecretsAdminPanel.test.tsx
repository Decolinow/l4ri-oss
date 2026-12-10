import React from 'react';
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import SecretsAdminPanel from '../../../../dist/features/admin-secrets/SecretsAdminPanel.js';
import { clickRowAction } from '../../rowActionHelper';

function jsonResponse(body: unknown, ok = true) {
  return {
    ok,
    json: async () => body,
  } as Response;
}

describe('SecretsAdminPanel', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
  });

  function mockFetch(keys: string[], record: (method: string, url: string, body?: unknown) => void) {
    return vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = typeof input === 'string' ? input : input.toString();
      const method = init?.method || 'GET';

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

      if (method === 'GET' && url.endsWith('/api/admin/secrets')) {
        return jsonResponse(keys);
      }

      if (method === 'POST' && url.endsWith('/api/admin/secrets')) {
        const body = JSON.parse(String(init?.body));
        record(method, url, body);
        return jsonResponse({});
      }

      if (method === 'DELETE' && url.includes('/api/admin/secrets/')) {
        record(method, url);
        return jsonResponse({});
      }

      throw new Error(`Unexpected fetch call: ${method} ${url}`);
    });
  }

  it('loads and lists the registered secret keys', async () => {
    global.fetch = mockFetch(['GOOGLE_API_KEY'], () => undefined) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <SecretsAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByText('GOOGLE_API_KEY')).toBeInTheDocument();
  });

  it('says once that values are encrypted instead of tagging every row, and uses the key icon', async () => {
    global.fetch = mockFetch(['GOOGLE_API_KEY', 'OPENAI_API_KEY'], () => undefined) as unknown as typeof fetch;

    const { container } = render(
      <AuthProvider>
        <SecretsAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    await screen.findByText('GOOGLE_API_KEY');
    expect(screen.getAllByText(/stored encrypted/)).toHaveLength(1);
    expect(screen.queryByText('Encrypted')).toBeNull();
    expect(screen.queryByRole('columnheader', { name: 'Status' })).toBeNull();
    const rows = Array.from(container.querySelectorAll('.lari-dt-row[data-row-key]'));
    expect(rows).toHaveLength(2);
    for (const row of rows) {
      expect(row.querySelector('.entity-card__icon .anticon-key')).not.toBeNull();
      expect(row.querySelector('.anticon-search')).toBeNull();
    }
  });

  it('shows the empty state when there are no secrets', async () => {
    global.fetch = mockFetch([], () => undefined) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <SecretsAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByText('No secrets registered.')).toBeInTheDocument();
  });

  it('creates a new secret and reloads the list', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    global.fetch = mockFetch([], (method, url, body) => calls.push({ method, url, body })) as unknown as typeof fetch;
    const onNotice = vi.fn();

    render(
      <AuthProvider>
        <SecretsAdminPanel onNotice={onNotice} onError={() => undefined} />
      </AuthProvider>
    );

    await waitFor(() => expect(screen.getByText('No secrets registered.')).toBeInTheDocument());

    fireEvent.click(screen.getByRole('button', { name: /New secret/i }));
    fireEvent.change(screen.getByPlaceholderText('E.g.: GOOGLE_API_KEY'), { target: { value: 'MY_KEY' } });
    fireEvent.change(screen.getByPlaceholderText('Paste the secret value here'), { target: { value: 'super-secret' } });

    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: /Save secret$/i }));
    });

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0]).toEqual({
      method: 'POST',
      url: expect.stringContaining('/api/admin/secrets'),
      body: { key: 'MY_KEY', value: 'super-secret' },
    });
    expect(onNotice).toHaveBeenCalledWith('Secret saved successfully.');
  });

  it('rejects creating a secret with a blank key or value', async () => {
    global.fetch = mockFetch([], () => undefined) as unknown as typeof fetch;
    const onError = vi.fn();

    render(
      <AuthProvider>
        <SecretsAdminPanel onNotice={() => undefined} onError={onError} />
      </AuthProvider>
    );

    await waitFor(() => expect(screen.getByText('No secrets registered.')).toBeInTheDocument());
    fireEvent.click(screen.getByRole('button', { name: /New secret/i }));

    const saveButton = screen.getByRole('button', { name: /Save secret$/i }) as HTMLButtonElement;
    expect(saveButton.disabled).toBe(true);
    expect(screen.getByText('Required: Key, Secret value')).toBeInTheDocument();

    fireEvent.change(screen.getByPlaceholderText('E.g.: GOOGLE_API_KEY'), { target: { value: 'MY_KEY' } });
    expect(screen.getByText('Required: Secret value')).toBeInTheDocument();
    fireEvent.change(screen.getByPlaceholderText('Paste the secret value here'), { target: { value: 'v' } });
    expect(screen.queryByText(/^Required:/)).toBeNull();
    expect(saveButton.disabled).toBe(false);
  });

  it('does not delete a secret when the confirmation is declined', async () => {
    const calls: Array<{ method: string; url: string }> = [];
    global.fetch = mockFetch(['GOOGLE_API_KEY'], (method, url) => calls.push({ method, url })) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <SecretsAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    await screen.findByText('GOOGLE_API_KEY');
    await clickRowAction('Delete', 'GOOGLE_API_KEY');

    expect(await screen.findByText('Permanently delete the secret "GOOGLE_API_KEY"?')).toBeInTheDocument();
    fireEvent.click(screen.getByRole('button', { name: 'Cancel' }));

    expect(calls).toHaveLength(0);
  });

  it('deletes a secret and reloads the list when confirmed', async () => {
    const calls: Array<{ method: string; url: string }> = [];
    global.fetch = mockFetch(['GOOGLE_API_KEY'], (method, url) => calls.push({ method, url })) as unknown as typeof fetch;
    const onNotice = vi.fn();

    render(
      <AuthProvider>
        <SecretsAdminPanel onNotice={onNotice} onError={() => undefined} />
      </AuthProvider>
    );

    await screen.findByText('GOOGLE_API_KEY');
    await clickRowAction('Delete', 'GOOGLE_API_KEY');

    const confirmDialog = (await screen.findByText('Permanently delete the secret "GOOGLE_API_KEY"?')).closest('[role="dialog"]') as HTMLElement;

    await act(async () => {
      fireEvent.click(within(confirmDialog).getByRole('button', { name: 'Delete' }));
    });

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].method).toBe('DELETE');
    expect(onNotice).toHaveBeenCalledWith('Secret removed.');
  });
});
