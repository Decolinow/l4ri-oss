import React from 'react';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import LoginPage from '../../../../dist/pages/LoginPage/LoginPage.js';

function jsonResponse(body: unknown, ok = true) {
  return {
    ok,
    json: async () => body,
  } as Response;
}

describe('LoginPage', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
  });

  it('falls back to login mode when registration becomes disabled for the tenant', async () => {
    let registrationEnabled = true;
    const fetchMock = vi.fn(async () => jsonResponse({
      requiresBootstrap: false,
      registrationEnabled,
      passwordRegistrationEnabled: true,
      googleAuthenticationEnabled: false,
      gitHubAuthenticationEnabled: false,
      googleConfigured: false,
      gitHubConfigured: false,
    }));
    global.fetch = fetchMock as unknown as typeof fetch;

    render(
      <AuthProvider>
        <LoginPage />
      </AuthProvider>
    );

    fireEvent.click(await screen.findByRole('button', { name: /create an account/i }));
    expect(await screen.findByText(/create your account/i)).toBeInTheDocument();

    registrationEnabled = false;
    await act(async () => {
      fireEvent.change(screen.getByPlaceholderText('tenant-id'), { target: { value: 'other-tenant' } });
      await new Promise((resolve) => setTimeout(resolve, 400));
    });

    await waitFor(() => expect(screen.getByText(/welcome back/i)).toBeInTheDocument());
    expect(screen.queryByText(/create your account/i)).not.toBeInTheDocument();
  });

  it('hides tenant selection in single-tenant mode and submits the resolved tenant', async () => {
    const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = typeof input === 'string' ? input : input.toString();
      if (url.includes('/api/auth/status')) {
        return jsonResponse({
          requiresBootstrap: false,
          tenantMode: 'SingleTenant',
          tenantId: 'first-tenant',
          registrationEnabled: false,
          passwordRegistrationEnabled: false,
          googleAuthenticationEnabled: false,
          gitHubAuthenticationEnabled: false,
          googleConfigured: false,
          gitHubConfigured: false,
        });
      }

      if (url.includes('/api/auth/login')) {
        const body = JSON.parse(String(init?.body));
        expect(body.tenantId).toBe('first-tenant');
        return jsonResponse({
          accessToken: 'token',
          expiresAt: '2026-01-01T00:00:00Z',
          profile: {
            userId: 'u1',
            tenantId: 'first-tenant',
            userName: 'admin',
            email: 'admin@example.com',
            displayName: 'Admin',
            roles: ['Administrator'],
            permissions: [],
            authenticationProviders: ['Password'],
            isActive: true,
            createdAt: '2026-01-01T00:00:00Z',
            updatedAt: '2026-01-01T00:00:00Z',
          },
        });
      }

      throw new Error(`Unexpected fetch call: ${url}`);
    });
    global.fetch = fetchMock as unknown as typeof fetch;

    render(
      <AuthProvider>
        <LoginPage />
      </AuthProvider>
    );

    await waitFor(() => expect(screen.queryByText('Tenant')).not.toBeInTheDocument());
    expect(fetchMock.mock.calls.some(([input]) =>
      String(input).includes('/api/auth/status?tenantId='))).toBe(false);
    fireEvent.change(screen.getByPlaceholderText('your.username'), { target: { value: 'admin' } });
    fireEvent.change(screen.getByLabelText('Password', { selector: 'input' }), { target: { value: 'StrongPass!123' } });
    fireEvent.click(screen.getByRole('button', { name: /sign in to lari/i }));

    await waitFor(() => expect(fetchMock).toHaveBeenCalledWith(
      expect.stringContaining('/api/auth/login'),
      expect.objectContaining({ method: 'POST' })
    ));
  });

  it('keeps tenant selection in multi-tenant mode and submits a non-default tenant', async () => {
    const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = typeof input === 'string' ? input : input.toString();
      if (url.includes('/api/auth/status')) {
        return jsonResponse({
          requiresBootstrap: false,
          tenantMode: 'MultiTenant',
          registrationEnabled: false,
          passwordRegistrationEnabled: false,
          googleAuthenticationEnabled: false,
          gitHubAuthenticationEnabled: false,
          googleConfigured: false,
          gitHubConfigured: false,
        });
      }
      if (url.includes('/api/auth/login')) {
        const body = JSON.parse(String(init?.body));
        expect(body.tenantId).toBe('acme-prod');
        return jsonResponse({
          accessToken: 'token',
          expiresAt: '2026-01-01T00:00:00Z',
          profile: {
            userId: 'u1', tenantId: 'acme-prod', userName: 'user', email: 'user@example.com',
            displayName: 'User', roles: ['Developer'], permissions: [],
            authenticationProviders: ['Password'], isActive: true,
            createdAt: '2026-01-01T00:00:00Z', updatedAt: '2026-01-01T00:00:00Z',
          },
        });
      }
      throw new Error(`Unexpected fetch call: ${url}`);
    });
    global.fetch = fetchMock as unknown as typeof fetch;

    render(
      <AuthProvider>
        <LoginPage />
      </AuthProvider>
    );

    const tenantInput = await screen.findByPlaceholderText('tenant-id');
    fireEvent.change(tenantInput, { target: { value: 'acme-prod' } });
    fireEvent.change(screen.getByPlaceholderText('your.username'), { target: { value: 'user' } });
    fireEvent.change(screen.getByLabelText('Password', { selector: 'input' }), { target: { value: 'StrongPass!123' } });
    fireEvent.click(screen.getByRole('button', { name: /sign in to lari/i }));

    await waitFor(() => expect(fetchMock).toHaveBeenCalledWith(
      expect.stringContaining('/api/auth/login'),
      expect.objectContaining({ method: 'POST' })
    ));
  });

  it('marks the required fields on first access, shows the password rule and names the real action', async () => {
    global.fetch = vi.fn(async () => jsonResponse({
      requiresBootstrap: true,
      registrationEnabled: false,
      passwordRegistrationEnabled: false,
      googleAuthenticationEnabled: false,
      gitHubAuthenticationEnabled: false,
      googleConfigured: false,
      gitHubConfigured: false,
    })) as unknown as typeof fetch;

    const { container } = render(
      <AuthProvider>
        <LoginPage />
      </AuthProvider>
    );

    const submit = await screen.findByRole('button', { name: /Create administrator account/ });
    expect(submit).toBeInTheDocument();
    expect(screen.queryByText(/create environment/i)).toBeNull();
    for (const field of ['Username', 'Display name', 'Email', 'Password']) {
      expect(screen.getByLabelText(field)).toBeRequired();
    }
    expect(container.querySelectorAll('.ant-form-item-required').length).toBeGreaterThanOrEqual(4);
    expect(await screen.findByText('Use at least 10 characters.')).toBeInTheDocument();
    // The card carries the class the dark theme gives a visible border.
    expect(container.querySelector('.ant-card.login-card')).not.toBeNull();
  });
});

describe('LoginPage validation', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
  });

  it('sends the setup code with the first administrator', async () => {
    const bodies: Record<string, unknown>[] = [];
    global.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url.includes('/api/auth/status')) {
        return jsonResponse({ requiresBootstrap: true, tenantMode: 'SingleTenant', tenantId: 'default', registrationEnabled: false, bootstrapCodeRequired: true });
      }
      bodies.push(JSON.parse(String(init?.body)));
      return { ok: false, json: async () => ({ message: 'The setup code is missing or wrong.' }) } as Response;
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <LoginPage />
      </AuthProvider>
    );

    const code = await screen.findByLabelText('Setup code', { selector: 'input' });
    fireEvent.change(screen.getByLabelText('Username'), { target: { value: 'root' } });
    fireEvent.change(screen.getByLabelText('Display name'), { target: { value: 'Root' } });
    fireEvent.change(screen.getByLabelText('Email'), { target: { value: 'root@example.test' } });
    fireEvent.change(screen.getByLabelText('Password', { selector: 'input' }), { target: { value: 'StrongPass!123' } });
    fireEvent.change(code, { target: { value: 'TESTE-code' } });
    fireEvent.click(screen.getByRole('button', { name: /Create administrator account/ }));

    await waitFor(() => expect(bodies.at(-1)?.bootstrapCode).toBe('TESTE-code'));
  });

  it('shows the human challenge only after the server asks for it', async () => {
    global.fetch = vi.fn(async (input: RequestInfo | URL) => (String(input).includes('/api/auth/status')
      ? jsonResponse({ requiresBootstrap: false, tenantMode: 'SingleTenant', tenantId: 'default', registrationEnabled: false })
      : ({ ok: false, status: 401, json: async () => ({ message: 'Confirm that you are a person to continue.', code: 'human_challenge_required', siteKey: 'TESTE-site' }) }) as Response
    )) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <LoginPage />
      </AuthProvider>
    );

    fireEvent.change(await screen.findByPlaceholderText('your.username'), { target: { value: 'ana' } });
    expect(screen.queryByTestId('human-challenge')).toBeNull();
    fireEvent.change(screen.getByLabelText('Password', { selector: 'input' }), { target: { value: 'StrongPass!123' } });
    fireEvent.click(screen.getByRole('button', { name: /sign in to lari/i }));

    expect(await screen.findByTestId('human-challenge')).toBeInTheDocument();
  });

  it('shows its own message instead of the browser one', async () => {
    global.fetch = vi.fn(async () => jsonResponse({
      requiresBootstrap: false,
      tenantMode: 'SingleTenant',
      tenantId: 'first-tenant',
      registrationEnabled: false,
    })) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <LoginPage />
      </AuthProvider>
    );

    const button = await screen.findByRole('button', { name: /sign in to lari\.ai/i });
    expect(button.closest('form')).toHaveAttribute('novalidate');
    fireEvent.click(button);
    expect(await screen.findByText('Enter your password.')).toBeInTheDocument();
  });
});
