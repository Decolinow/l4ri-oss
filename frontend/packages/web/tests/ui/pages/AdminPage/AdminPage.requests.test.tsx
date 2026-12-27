import React, { useState } from 'react';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { AuthProvider, useAuth } from '../../../../dist/app/AuthContext.js';
import AdminPage from '../../../../dist/pages/AdminPage/AdminPage.js';

vi.setConfig({ testTimeout: 60000 });

function json(body: unknown) {
  return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
}

const profile = {
  userId: 'u1', tenantId: 'default', userName: 'admin', email: 'a@example.com', displayName: 'Admin',
  roles: ['Administrator'], permissions: [], authenticationProviders: ['Password'], isActive: true,
  createdAt: '2026-01-01T00:00:00Z', updatedAt: '2026-01-01T00:00:00Z',
};

function signIn() {
  sessionStorage.setItem('lari.access_token', 'token');
  sessionStorage.setItem('lari.tenant', 'default');
  const requested: string[] = [];
  vi.spyOn(global, 'fetch').mockImplementation(async (input) => {
    const url = String(input).replace(/^https?:\/\/[^/]+/, '');
    requested.push(url);
    if (url.includes('/api/auth/status')) return json({ requiresBootstrap: false, tenantMode: 'SingleTenant' });
    if (url.includes('/api/auth/me')) return json(profile);
    if (url.includes('/api/admin/settings')) return json({ tenantId: 'default', defaultProfileIds: [], defaultAgentId: null, updatedAt: '2026-01-01T00:00:00Z' });
    if (url.includes('/api/admin/access-profiles')) return json({ items: [], limits: { maxProfiles: 100, maxPerUser: 10 } });
    if (url.includes('/api/admin/permissions')) return json({ areas: [], hostLevel: [] });
    return json([]);
  });
  return requested;
}

/** The console mounts once the session is known; the button takes it away and brings it back, as leaving the area does. */
function Console() {
  const { profile: signedIn, isLoading } = useAuth();
  const [open, setOpen] = useState(true);
  if (isLoading || !signedIn) return null;
  return (
    <>
      <button type="button" onClick={() => setOpen((value) => !value)}>toggle console</button>
      {open && <AdminPage onBack={() => undefined} />}
    </>
  );
}

const count = (requested: string[], path: string) => requested.filter((url) => url === path).length;

afterEach(() => {
  vi.restoreAllMocks();
  sessionStorage.clear();
  window.history.pushState(null, '', '/admin');
});

describe('what the admin console asks the server', () => {
  it('asks for the settings and the agents only on the screens that show them', async () => {
    const requested = signIn();
    window.history.pushState(null, '', '/admin/security-audit');

    render(<AuthProvider><Console /></AuthProvider>);
    expect(await screen.findByRole('heading', { level: 1, name: 'Audit' })).toBeInTheDocument();
    await waitFor(() => expect(count(requested, '/api/admin/modules')).toBe(1));

    expect(count(requested, '/api/admin/settings')).toBe(0);
    expect(count(requested, '/api/admin/agents')).toBe(0);

    await act(async () => { fireEvent.click(screen.getByRole('menuitem', { name: /System/ })); });

    expect(await screen.findByRole('combobox', { name: 'Default agent' })).toBeInTheDocument();
    expect(count(requested, '/api/admin/settings')).toBe(1);
    expect(count(requested, '/api/admin/agents')).toBe(1);
  });

  it('does not ask for the module list again when the console is opened a second time', async () => {
    const requested = signIn();
    window.history.pushState(null, '', '/admin/security-audit');

    render(<AuthProvider><Console /></AuthProvider>);
    expect(await screen.findByRole('heading', { level: 1, name: 'Audit' })).toBeInTheDocument();
    fireEvent.click(screen.getByText('toggle console'));
    fireEvent.click(screen.getByText('toggle console'));
    expect(await screen.findByRole('heading', { level: 1, name: 'Audit' })).toBeInTheDocument();

    expect(count(requested, '/api/admin/modules')).toBe(1);
  });
});

describe('the lists that the console loads for a screen', () => {
  it.each([
    ['users', '/api/admin/users', /No users to show/],
    ['agents', '/api/admin/agents', /No agents/],
    ['budgets', '/api/admin/budgets', /No limit for agent runs/],
  ])('%s shows placeholder rows, not an empty list, while its data is on the way', async (tab, path, emptyText) => {
    signIn();
    const answered = vi.mocked(global.fetch).getMockImplementation() as typeof fetch;
    vi.mocked(global.fetch).mockImplementation((input, init) =>
      String(input).endsWith(path) ? new Promise<Response>(() => undefined) : answered(input, init));
    window.history.pushState(null, '', `/admin/${tab}`);

    render(<AuthProvider><Console /></AuthProvider>);

    await waitFor(() => expect(document.querySelector('.lari-dt-list[aria-busy="true"]')).not.toBeNull());
    expect(screen.queryByText(emptyText)).toBeNull();
  });
});
