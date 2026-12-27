import React from 'react';
import { act, render, screen, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { AuthProvider, useAuth } from '../../../dist/app/AuthContext.js';

function json(body: unknown) {
  return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
}

function Probe() {
  const { profile } = useAuth();
  return <span>{profile ? 'signed in' : 'signed out'}</span>;
}

afterEach(() => {
  vi.restoreAllMocks();
  sessionStorage.clear();
});

describe('reading the profile', () => {
  it('reuses a profile read a moment ago when the window gets the focus, and reads it again once it is old', async () => {
    sessionStorage.setItem('lari.access_token', 'token');
    let meCalls = 0;
    vi.spyOn(global, 'fetch').mockImplementation(async (input) => {
      const url = String(input);
      if (url.includes('/api/auth/me')) { meCalls += 1; return json({ userId: 'u1', tenantId: 'default', roles: [], permissions: [] }); }
      if (url.includes('/api/auth/tenants')) return json([]);
      return json({ requiresBootstrap: false });
    });
    const start = Date.now();
    let now = start;
    vi.spyOn(Date, 'now').mockImplementation(() => now);

    render(<AuthProvider><Probe /></AuthProvider>);
    await screen.findByText('signed in');
    expect(meCalls).toBe(1);

    now = start + 10_000;
    await act(async () => { window.dispatchEvent(new Event('focus')); });
    expect(meCalls).toBe(1);

    now = start + 45_000;
    await act(async () => { window.dispatchEvent(new Event('focus')); });
    await waitFor(() => expect(meCalls).toBe(2));
  });
});
