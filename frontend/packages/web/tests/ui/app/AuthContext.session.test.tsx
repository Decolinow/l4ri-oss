import React from 'react';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, expect, test, vi } from 'vitest';
import { AuthProvider, useAuth } from '../../../dist/app/AuthContext.js';
import { coreFrontendModules, LariApplication } from '../../../dist/app/index.js';

// A stored session the API rejects (for example after the API restarted with empty
// in-memory state) must lead to the right screen: first access when the server says bootstrap is
// required, otherwise sign-in with a clear session-expired message.

afterEach(() => {
  vi.restoreAllMocks();
  sessionStorage.clear();
});

function Harness() {
  const { profile, accessToken, authStatus, error, isLoading, apiFetch } = useAuth();
  return (
    <div>
      <span data-testid="loading">{isLoading ? 'loading' : 'ready'}</span>
      <span data-testid="profile">{profile ? profile.userName : 'none'}</span>
      <span data-testid="token">{accessToken ?? 'none'}</span>
      <span data-testid="bootstrap">{authStatus.requiresBootstrap ? 'required' : 'not-required'}</span>
      <span data-testid="error">{error ?? 'none'}</span>
      <button onClick={() => void apiFetch('/api/lari/agents').catch(() => undefined)}>call</button>
    </div>
  );
}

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

// A real Response, shaped like the API's: the bearer middleware answers a rejected token with 401 and
// an empty body, while an application refusal carries a JSON message.
function json(body: unknown, status = 200) {
  return new Response(status === 401 && !(body as { message?: string })?.message ? null : JSON.stringify(body), {
    status,
    headers: { 'Content-Type': 'application/json' },
  });
}

function statusBody(requiresBootstrap: boolean) {
  return {
    requiresBootstrap,
    tenantMode: 'MultiTenant',
    registrationEnabled: false,
    passwordRegistrationEnabled: false,
    googleAuthenticationEnabled: false,
    gitHubAuthenticationEnabled: false,
    googleConfigured: false,
    gitHubConfigured: false,
  };
}

function seedStaleSession() {
  sessionStorage.setItem('lari.access_token', 'stale-token');
  sessionStorage.setItem('lari.tenant', 'default');
}

test('drops a rejected stored session and offers first access when bootstrap is required', async () => {
  seedStaleSession();
  vi.spyOn(global, 'fetch').mockImplementation(async (input) => {
    const url = String(input);
    if (url.includes('/api/auth/status')) return json(statusBody(true));
    if (url.includes('/api/auth/me')) return json({}, 401);
    if (url.includes('/api/auth/tenants')) return json([], 401);
    throw new Error(`Unexpected fetch call: ${url}`);
  });

  render(<AuthProvider><Harness /></AuthProvider>);

  await waitFor(() => expect(screen.getByTestId('loading')).toHaveTextContent('ready'));
  expect(screen.getByTestId('token')).toHaveTextContent('none');
  expect(sessionStorage.getItem('lari.access_token')).toBeNull();
  // The stored tenant belonged to the vanished environment: the first-access form must not inherit it.
  expect(sessionStorage.getItem('lari.tenant')).toBeNull();
  expect(screen.getByTestId('bootstrap')).toHaveTextContent('required');
  expect(screen.getByTestId('error')).toHaveTextContent('none');
});

test('says the session expired when a rejected stored session meets an environment that is set up', async () => {
  seedStaleSession();
  vi.spyOn(global, 'fetch').mockImplementation(async (input) => {
    const url = String(input);
    if (url.includes('/api/auth/status')) return json(statusBody(false));
    if (url.includes('/api/auth/me')) return json({}, 401);
    if (url.includes('/api/auth/tenants')) return json([], 401);
    throw new Error(`Unexpected fetch call: ${url}`);
  });

  render(<AuthProvider><Harness /></AuthProvider>);

  await waitFor(() => expect(screen.getByTestId('loading')).toHaveTextContent('ready'));
  expect(screen.getByTestId('profile')).toHaveTextContent('none');
  expect(sessionStorage.getItem('lari.access_token')).toBeNull();
  expect(screen.getByTestId('error')).toHaveTextContent(/session has expired/i);
});

test('a 401 on an authenticated call mid-session signs the user out with the expiry message', async () => {
  seedStaleSession();
  let sessionValid = true;
  vi.spyOn(global, 'fetch').mockImplementation(async (input) => {
    const url = String(input);
    if (url.includes('/api/auth/status')) return json(statusBody(false));
    if (url.includes('/api/auth/me')) return json(profile);
    if (url.includes('/api/auth/tenants')) return json([]);
    if (url.includes('/api/lari/agents')) return sessionValid ? json([]) : json({}, 401);
    throw new Error(`Unexpected fetch call: ${url}`);
  });

  render(<AuthProvider><Harness /></AuthProvider>);
  await waitFor(() => expect(screen.getByTestId('profile')).toHaveTextContent('admin'));

  sessionValid = false;
  await act(async () => {
    fireEvent.click(screen.getByText('call'));
  });

  await waitFor(() => expect(screen.getByTestId('profile')).toHaveTextContent('none'));
  expect(screen.getByTestId('token')).toHaveTextContent('none');
  expect(sessionStorage.getItem('lari.access_token')).toBeNull();
  expect(screen.getByTestId('error')).toHaveTextContent(/session has expired/i);
});

test('a 401 that carries an application message does not end the session', async () => {
  seedStaleSession();
  vi.spyOn(global, 'fetch').mockImplementation(async (input) => {
    const url = String(input);
    if (url.includes('/api/auth/status')) return json(statusBody(false));
    if (url.includes('/api/auth/me')) return json(profile);
    if (url.includes('/api/auth/tenants')) return json([]);
    // switch-tenant answers an inactive tenant with 401 and a message; the session is fine.
    if (url.includes('/api/lari/agents')) return json({ message: 'Invalid or inactive tenant.' }, 401);
    throw new Error(`Unexpected fetch call: ${url}`);
  });

  render(<AuthProvider><Harness /></AuthProvider>);
  await waitFor(() => expect(screen.getByTestId('profile')).toHaveTextContent('admin'));

  await act(async () => {
    fireEvent.click(screen.getByText('call'));
  });
  await act(async () => {
    await new Promise((resolve) => { setTimeout(resolve, 50); });
  });

  expect(screen.getByTestId('profile')).toHaveTextContent('admin');
  expect(sessionStorage.getItem('lari.access_token')).toBe('stale-token');
});

test('the expiry message survives StrictMode double initialization', async () => {
  seedStaleSession();
  vi.spyOn(global, 'fetch').mockImplementation(async (input) => {
    const url = String(input);
    if (url.includes('/api/auth/status')) return json(statusBody(false));
    if (url.includes('/api/auth/me')) return json({}, 401);
    if (url.includes('/api/auth/tenants')) return json([], 401);
    throw new Error(`Unexpected fetch call: ${url}`);
  });

  render(<React.StrictMode><AuthProvider><Harness /></AuthProvider></React.StrictMode>);

  await waitFor(() => expect(screen.getByTestId('loading')).toHaveTextContent('ready'));
  await waitFor(() => expect(screen.getByTestId('error')).toHaveTextContent(/session has expired/i));
  expect(screen.getByTestId('token')).toHaveTextContent('none');
});

test('mid-session expiry with a reset environment lands on the first-access page', async () => {
  seedStaleSession();
  let reset = false;
  vi.spyOn(global, 'fetch').mockImplementation(async (input) => {
    const url = String(input);
    if (url.includes('/api/auth/status')) return json(statusBody(reset));
    if (url.includes('/api/auth/me')) return json(profile);
    if (url.includes('/api/auth/tenants')) return json([]);
    if (url.includes('/api/lari/agents')) return json({}, 401);
    throw new Error(`Unexpected fetch call: ${url}`);
  });

  render(<AuthProvider><Harness /></AuthProvider>);
  await waitFor(() => expect(screen.getByTestId('profile')).toHaveTextContent('admin'));
  expect(screen.getByTestId('bootstrap')).toHaveTextContent('not-required');

  reset = true;
  await act(async () => {
    fireEvent.click(screen.getByText('call'));
  });

  await waitFor(() => expect(screen.getByTestId('profile')).toHaveTextContent('none'));
  expect(screen.getByTestId('bootstrap')).toHaveTextContent('required');
  expect(screen.getByTestId('error')).toHaveTextContent('none');
});

test('the application shows the first-access page for a stale session on a reset environment', async () => {
  seedStaleSession();
  vi.spyOn(global, 'fetch').mockImplementation(async (input) => {
    const url = String(input);
    if (url.includes('/api/auth/status')) return json(statusBody(true));
    if (url.includes('/api/auth/me')) return json({}, 401);
    if (url.includes('/api/auth/tenants')) return json([], 401);
    throw new Error(`Unexpected fetch call: ${url}`);
  });

  render(<LariApplication modules={coreFrontendModules} />);

  expect(await screen.findByText(/create the administrator/i)).toBeInTheDocument();
  expect(screen.getByRole('button', { name: /create administrator account/i })).toBeInTheDocument();
});

test('the application shows sign-in with the expiry message for a stale session', async () => {
  seedStaleSession();
  vi.spyOn(global, 'fetch').mockImplementation(async (input) => {
    const url = String(input);
    if (url.includes('/api/auth/status')) return json(statusBody(false));
    if (url.includes('/api/auth/me')) return json({}, 401);
    if (url.includes('/api/auth/tenants')) return json([], 401);
    throw new Error(`Unexpected fetch call: ${url}`);
  });

  render(<LariApplication modules={coreFrontendModules} />);

  expect(await screen.findByText(/session has expired/i)).toBeInTheDocument();
  expect(screen.queryByText(/create the administrator/i)).not.toBeInTheDocument();
});

test('a permission_required answer reloads the access once and keeps the profile object when nothing changed', async () => {
  seedStaleSession();
  let meCalls = 0;
  let current = { ...profile, roles: [], permissions: ['lari.audit.read'] };
  vi.spyOn(global, 'fetch').mockImplementation(async (input) => {
    const url = String(input);
    if (url.includes('/api/auth/status')) return json(statusBody(false));
    if (url.includes('/api/auth/me')) { meCalls += 1; return json(current); }
    if (url.includes('/api/auth/tenants')) return json([]);
    if (url.includes('/api/lari/agents')) return json({ message: 'no', code: 'permission_required', permission: 'lari.agents.manage' }, 403);
    throw new Error(`Unexpected fetch call: ${url}`);
  });

  let seen: unknown[] = [];
  function Probe() {
    const { profile: signedIn, apiFetch } = useAuth();
    if (signedIn && !seen.includes(signedIn)) seen = [...seen, signedIn];
    return <button onClick={() => void apiFetch('/api/lari/agents').catch(() => undefined)}>call</button>;
  }
  render(<AuthProvider><Probe /></AuthProvider>);
  await waitFor(() => expect(seen).toHaveLength(1));
  const initialCalls = meCalls;

  // Same access: the reload happens, the profile object does not change, so nothing rebuilds.
  await act(async () => { fireEvent.click(screen.getByText('call')); });
  await waitFor(() => expect(meCalls).toBe(initialCalls + 1));
  expect(seen).toHaveLength(1);

  // The throttle keeps a burst of refused calls from reading the profile over and over.
  await act(async () => { fireEvent.click(screen.getByText('call')); });
  expect(meCalls).toBe(initialCalls + 1);
  current = { ...current, permissions: ['lari.audit.read', 'lari.agents.manage'] };
});
