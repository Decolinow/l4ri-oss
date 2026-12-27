import { afterEach, describe, expect, it, vi } from 'vitest';
import React from 'react';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { AuthProvider, useAuth } from '../../../dist/app/AuthContext.js';

function Harness() {
  const {
    profile,
    mfaChallengeCode,
    login,
    verifyMfaChallenge,
    cancelMfaChallenge,
    error,
  } = useAuth();

  return (
    <div>
      <span data-testid="profile">{profile ? profile.userName : 'none'}</span>
      <span data-testid="mfa-challenge">{mfaChallengeCode || 'none'}</span>
      <span data-testid="error">{error || 'none'}</span>
      <button onClick={() => void login('default', 'admin', 'password')}>login</button>
      <button onClick={() => void verifyMfaChallenge('123456')}>verify</button>
      <button onClick={() => cancelMfaChallenge()}>cancel</button>
    </div>
  );
}

function jsonResponse(body: unknown, ok = true) {
  return {
    ok,
    json: async () => body,
  } as Response;
}

describe('AuthContext MFA login flow', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
  });

  // Regression test: AuthContext.login used to call
  // applyAuthentication(result) unconditionally, assuming every /api/auth/login
  // response has an accessToken/profile. When a tenant has MFA enabled, the
  // backend instead returns { mfaRequired: true, mfaChallengeCode }, which has
  // neither — accessing result.profile.tenantId threw, and no tenant with MFA
  // enabled could log in through the web client at all.
  it('does not crash on an MFA-required login response, and completes login after verifying the challenge', async () => {
    const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = typeof input === 'string' ? input : input.toString();

      if (url.includes('/api/auth/status')) {
        expect(url).not.toContain('tenantId=default');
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

      if (url.includes('/api/auth/login')) {
        return jsonResponse({ mfaRequired: true, mfaChallengeCode: 'challenge-123' });
      }

      if (url.includes('/api/auth/mfa/verify')) {
        const body = JSON.parse(String(init?.body));
        expect(body.mfaChallengeCode).toBe('challenge-123');
        expect(body.code).toBe('123456');
        return jsonResponse({
          accessToken: 'token-abc',
          expiresAt: '2026-01-01T00:00:00Z',
          profile: {
            userId: 'u1',
            tenantId: 'default',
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
        <Harness />
      </AuthProvider>
    );

    await waitFor(() => expect(screen.getByTestId('mfa-challenge')).toHaveTextContent('none'));

    await act(async () => {
      fireEvent.click(screen.getByText('login'));
    });

    // The login button click must not throw, and must surface the challenge
    // rather than silently logging in with an undefined token.
    await waitFor(() =>
      expect(screen.getByTestId('mfa-challenge')).toHaveTextContent('challenge-123')
    );
    expect(screen.getByTestId('profile')).toHaveTextContent('none');

    await act(async () => {
      fireEvent.click(screen.getByText('verify'));
    });

    await waitFor(() => expect(screen.getByTestId('profile')).toHaveTextContent('admin'));
    expect(screen.getByTestId('mfa-challenge')).toHaveTextContent('none');
  });
});

describe('AuthContext refreshProfile', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
  });

  function ProfileHarness() {
    const { profile, refreshProfile, isLoading } = useAuth();
    return (
      <div>
        <span data-testid="loading">{isLoading ? 'yes' : 'no'}</span>
        <span data-testid="locale">{profile?.locale ?? 'none'}</span>
        <button onClick={() => void refreshProfile()}>refresh</button>
      </div>
    );
  }

  it('reloads the signed-in profile so changed tenant presentation settings apply without a reload', async () => {
    sessionStorage.setItem('lari.access_token', 'token-1');
    let locale = 'en-US';
    const meCalls: Array<string | undefined> = [];
    global.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = typeof input === 'string' ? input : input.toString();
      if (url.includes('/api/auth/me')) {
        meCalls.push((init?.headers as Record<string, string> | undefined)?.Authorization);
        return jsonResponse({ userId: 'u1', tenantId: 'default', userName: 'admin', locale });
      }
      if (url.includes('/api/auth/tenants')) return jsonResponse([]);
      return jsonResponse({ requiresBootstrap: false });
    }) as unknown as typeof fetch;

    render(<AuthProvider><ProfileHarness /></AuthProvider>);
    await waitFor(() => expect(screen.getByTestId('locale')).toHaveTextContent('en-US'));

    locale = 'pt-BR';
    await act(async () => {
      fireEvent.click(screen.getByText('refresh'));
    });

    await waitFor(() => expect(screen.getByTestId('locale')).toHaveTextContent('pt-BR'));
    expect(meCalls).toEqual(['Bearer token-1', 'Bearer token-1']);
  });
});

describe('AuthContext registration without a session', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
  });

  function Register({ done }: { done: (value: boolean) => void }) {
    const { register, profile } = useAuth();
    return (
      <div>
        <span data-testid="profile">{profile ? profile.userName : 'none'}</span>
        <button onClick={() => void register('default', 'ana', 'ana@example.test', 'Ana', 'StrongPass!123').then(done)}>register</button>
      </div>
    );
  }

  it('reports that the person has to sign in', async () => {
    global.fetch = vi.fn(async (input: RequestInfo | URL) => (String(input).includes('/api/auth/status')
      ? jsonResponse({ requiresBootstrap: false, registrationEnabled: true, passwordRegistrationEnabled: true })
      : jsonResponse({ signInRequired: true }))) as unknown as typeof fetch;
    const done = vi.fn();
    render(<AuthProvider><Register done={done} /></AuthProvider>);

    fireEvent.click(await screen.findByText('register'));

    await waitFor(() => expect(done).toHaveBeenCalledWith(true));
    expect(screen.getByTestId('profile').textContent).toBe('none');
  });
});
