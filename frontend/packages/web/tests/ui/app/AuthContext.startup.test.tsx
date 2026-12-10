import React from 'react';
import { act, render, screen, waitFor } from '@testing-library/react';
import { afterEach, expect, test, vi } from 'vitest';
import { AuthProvider, useAuth, type AuthContextValue } from '../../../dist/app/AuthContext.js';

// The start of the console: what is requested and when, and how stable the authenticated fetch is while it happens.

afterEach(() => {
  vi.restoreAllMocks();
  sessionStorage.clear();
});

const profile = {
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
};

const statusBody = {
  requiresBootstrap: false,
  tenantMode: 'MultiTenant',
  registrationEnabled: false,
  passwordRegistrationEnabled: false,
  googleAuthenticationEnabled: false,
  gitHubAuthenticationEnabled: false,
  googleConfigured: false,
  gitHubConfigured: false,
};

function json(body: unknown, status = 200) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
}

function Probe({ onRender }: { onRender: (auth: AuthContextValue) => void }) {
  const auth = useAuth();
  onRender(auth);
  return <span data-testid="state">{auth.isLoading ? 'loading' : auth.profile ? 'signed-in' : 'signed-out'}</span>;
}

test('requests the sign-in options and the profile together instead of one after the other', async () => {
  sessionStorage.setItem('lari.access_token', 'token-1');
  sessionStorage.setItem('lari.tenant', 'default');
  const requested: string[] = [];
  let answerStatus: (response: Response) => void = () => undefined;
  const statusAnswer = new Promise<Response>((resolve) => { answerStatus = resolve; });
  vi.spyOn(global, 'fetch').mockImplementation(async (input) => {
    const url = String(input);
    requested.push(url);
    if (url.includes('/api/auth/status')) return statusAnswer;
    if (url.includes('/api/auth/me')) return json(profile);
    if (url.includes('/api/auth/tenants')) return json([]);
    throw new Error(`Unexpected fetch call: ${url}`);
  });

  render(<AuthProvider><Probe onRender={() => undefined} /></AuthProvider>);

  // The status answer is still pending, and the profile has been asked for already.
  await waitFor(() => expect(requested.some((url) => url.includes('/api/auth/me'))).toBe(true));
  expect(screen.getByTestId('state')).toHaveTextContent('loading');

  await act(async () => { answerStatus(json(statusBody)); });
  await waitFor(() => expect(screen.getByTestId('state')).toHaveTextContent('signed-in'));
});

test('without a stored session only the sign-in options are requested at start', async () => {
  const requested: string[] = [];
  vi.spyOn(global, 'fetch').mockImplementation(async (input) => {
    const url = String(input);
    requested.push(url);
    if (url.includes('/api/auth/status')) return json(statusBody);
    throw new Error(`Unexpected fetch call: ${url}`);
  });

  render(<AuthProvider><Probe onRender={() => undefined} /></AuthProvider>);

  await waitFor(() => expect(screen.getByTestId('state')).toHaveTextContent('signed-out'));
  expect(requested.filter((url) => url.includes('/api/auth/me'))).toHaveLength(0);
  expect(requested.filter((url) => url.includes('/api/auth/status'))).toHaveLength(1);
});

test('keeps one apiFetch identity from the first render to the loaded profile of a restored session', async () => {
  sessionStorage.setItem('lari.access_token', 'token-1');
  sessionStorage.setItem('lari.tenant', 'default');
  vi.spyOn(global, 'fetch').mockImplementation(async (input) => {
    const url = String(input);
    if (url.includes('/api/auth/status')) return json(statusBody);
    if (url.includes('/api/auth/me')) return json(profile);
    if (url.includes('/api/auth/tenants')) return json([]);
    throw new Error(`Unexpected fetch call: ${url}`);
  });
  const identities = new Set<unknown>();

  render(<AuthProvider><Probe onRender={(auth) => identities.add(auth.apiFetch)} /></AuthProvider>);

  await waitFor(() => expect(screen.getByTestId('state')).toHaveTextContent('signed-in'));
  expect(identities.size).toBe(1);
});

test('changes the apiFetch identity only when the access token changes', async () => {
  sessionStorage.setItem('lari.access_token', 'token-1');
  sessionStorage.setItem('lari.tenant', 'default');
  vi.spyOn(global, 'fetch').mockImplementation(async (input) => {
    const url = String(input);
    if (url.includes('/api/auth/status')) return json(statusBody);
    if (url.includes('/api/auth/me')) return json(profile);
    if (url.includes('/api/auth/tenants')) return json([]);
    throw new Error(`Unexpected fetch call: ${url}`);
  });
  let latest: AuthContextValue | null = null;
  const identities: unknown[] = [];

  render(<AuthProvider><Probe onRender={(auth) => { latest = auth; if (identities.at(-1) !== auth.apiFetch) identities.push(auth.apiFetch); }} /></AuthProvider>);
  await waitFor(() => expect(screen.getByTestId('state')).toHaveTextContent('signed-in'));
  expect(identities).toHaveLength(1);

  // Reloading the profile (new profile object, same token) does not touch it.
  await act(async () => { await latest!.refreshProfile(); });
  await act(async () => { await latest!.reloadAccess(); });
  expect(identities).toHaveLength(1);

  // A new session does.
  act(() => { latest!.adoptSession({ accessToken: 'token-2', profile } as never); });
  await waitFor(() => expect(identities).toHaveLength(2));
  expect(latest!.apiFetch).toBe(identities[1]);
});
