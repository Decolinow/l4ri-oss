import React from 'react';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import { coreFrontendModules, LariApplication } from '../../../../dist/app/index.js';
import LoginPage from '../../../../dist/pages/LoginPage/LoginPage.js';

function response(status: number, body: unknown = {}) {
  return { ok: status < 300, status, headers: new Headers(), json: async () => body } as Response;
}

const status = {
  requiresBootstrap: false,
  tenantMode: 'SingleTenant',
  tenantId: 'acme',
  registrationEnabled: false,
  passwordRegistrationEnabled: false,
  googleAuthenticationEnabled: false,
  gitHubAuthenticationEnabled: false,
  googleConfigured: false,
  gitHubConfigured: false,
  passwordRecoveryEnabled: true,
};

type Call = { url: string; body: Record<string, unknown> | undefined };

function mockApi(overrides: Partial<typeof status> = {}, resetAnswers: Response[] = []) {
  const calls: Call[] = [];
  vi.spyOn(globalThis, 'fetch').mockImplementation(async (input, init) => {
    const url = String(input);
    calls.push({ url, body: init?.body ? JSON.parse(String(init.body)) : undefined });
    if (url.includes('/api/auth/status')) return response(200, { ...status, ...overrides });
    if (url.includes('/api/auth/password/forgot')) return response(202);
    if (url.includes('/api/auth/password/reset')) return resetAnswers.shift() ?? response(204);
    return response(401);
  });
  return calls;
}

afterEach(() => {
  vi.restoreAllMocks();
  sessionStorage.clear();
  window.history.replaceState({}, '', '/');
});

describe('forgot password', () => {
  it('is not offered when the host cannot send reset links', async () => {
    mockApi({ passwordRecoveryEnabled: false });
    render(<AuthProvider><LoginPage /></AuthProvider>);
    await screen.findByRole('button', { name: /sign in to lari/i });
    await new Promise((resolve) => setTimeout(resolve, 400));
    expect(screen.queryByRole('button', { name: /forgot your password/i })).toBeNull();
  });

  it('asks for the reset link and says the same whether the account exists or not', async () => {
    const calls = mockApi();
    render(<AuthProvider><LoginPage /></AuthProvider>);
    fireEvent.click(await screen.findByRole('button', { name: /forgot your password/i }));
    fireEvent.change(screen.getByLabelText('Username or email', { selector: 'input' }), { target: { value: ' ana@example.com ' } });
    fireEvent.click(screen.getByRole('button', { name: /send reset link/i }));

    expect(await screen.findByText(/if an account matches/i)).toBeInTheDocument();
    expect(calls.find((call) => call.url.includes('/password/forgot'))!.body).toEqual({ tenantId: 'acme', identifier: 'ana@example.com' });

    fireEvent.click(screen.getByRole('button', { name: /back to sign in/i }));
    expect(screen.getByRole('button', { name: /sign in to lari/i })).toBeInTheDocument();
  });
});

describe('new password page', () => {
  const open = () => window.history.replaceState({}, '', '/reset-password#tenant=acme&token=s3cret-token');
  const fill = (password: string, confirmation = password) => {
    fireEvent.change(screen.getByLabelText('New password', { selector: 'input' }), { target: { value: password } });
    fireEvent.change(screen.getByLabelText('Confirm the new password', { selector: 'input' }), { target: { value: confirmation } });
    fireEvent.click(screen.getByRole('button', { name: /set new password/i }));
  };

  it('takes the token from the fragment, removes it from the address and sends it only in the body', async () => {
    open();
    const calls = mockApi();
    render(<LariApplication modules={coreFrontendModules} />);
    await screen.findByRole('button', { name: /set new password/i });
    await waitFor(() => expect(window.location.hash).toBe(''));

    fill('Another!12345', 'Another!1234x');
    expect(await screen.findByText(/passwords do not match/i)).toBeInTheDocument();

    fill('Another!12345');
    expect(await screen.findByText(/your password was changed/i)).toBeInTheDocument();
    expect(calls.find((call) => call.url.includes('/password/reset'))!.body)
      .toEqual({ tenantId: 'acme', token: 's3cret-token', newPassword: 'Another!12345' });
    expect(calls.every((call) => !call.url.includes('s3cret-token'))).toBe(true);
    expect(document.body.innerHTML).not.toContain('s3cret-token');
  });

  it('shows why the API refused, and lets the person try again', async () => {
    open();
    mockApi({}, [response(400, { message: 'Use a longer password.', code: 'password_policy' })]);
    render(<LariApplication modules={coreFrontendModules} />);
    await screen.findByRole('button', { name: /set new password/i });
    fill('Another!12345');
    expect(await screen.findByText('Use a longer password.')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: /set new password/i })).toBeEnabled();
  });

  it('says how to get another link when this one was used or expired', async () => {
    open();
    mockApi({}, [response(400, { message: 'The reset token is not valid or has expired.', code: 'invalid_reset_token' })]);
    render(<LariApplication modules={coreFrontendModules} />);
    await screen.findByRole('button', { name: /set new password/i });
    fill('Another!12345');
    expect(await screen.findByText(/to get a new one/i)).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /set new password/i })).toBeNull();
  });

  it('explains a link without a token', async () => {
    window.history.replaceState({}, '', '/reset-password');
    mockApi();
    render(<LariApplication modules={coreFrontendModules} />);
    expect(await screen.findByText(/link is incomplete/i)).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /set new password/i })).toBeNull();
  });
});
