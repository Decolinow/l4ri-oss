import React from 'react';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import SecurityAuditAdminPanel from '../../../../dist/features/admin-security-audit/SecurityAuditAdminPanel.js';

const entry = (id: string, detail: string) => ({
  id,
  tenantId: 'default',
  userId: 'user-1',
  identifier: 'admin',
  action: 'LoginFailed',
  detail,
  timestamp: '2026-01-01T00:00:00Z',
});

const page = (body: unknown, cursor?: string) => ({
  ok: true,
  status: 200,
  headers: new Headers(cursor ? { 'X-Lari-Has-More': 'true', 'X-Lari-Next-Cursor': cursor } : { 'X-Lari-Has-More': 'false' }),
  json: async () => body,
}) as Response;

describe('SecurityAuditAdminPanel paging', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    window.history.replaceState(null, '', '/');
    vi.restoreAllMocks();
  });

  it('follows the next cursor with Load more and says how many events are shown', async () => {
    const calls: string[] = [];
    global.fetch = vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      if (!url.includes('/api/admin/security-audit')) return page({ passwordRegistrationEnabled: true });
      calls.push(url);
      return url.includes('cursor=next-1') ? page([entry('e2', 'Older attempt.')]) : page([entry('e1', 'Newest attempt.')], 'next-1');
    }) as unknown as typeof fetch;

    render(<AuthProvider><SecurityAuditAdminPanel /></AuthProvider>);

    expect(await screen.findByText('Newest attempt.')).toBeInTheDocument();
    expect(screen.getByTestId('audit-trail-cap')).toHaveTextContent('Showing the latest 1 event. Older events are available.');

    fireEvent.click(screen.getByRole('button', { name: 'Load more' }));

    expect(await screen.findByText('Older attempt.')).toBeInTheDocument();
    expect(screen.getByText('Newest attempt.')).toBeInTheDocument();
    expect(calls[1]).toContain('cursor=next-1');
    expect(calls[1]).toContain('limit=50');
    await waitFor(() => expect(screen.queryByRole('button', { name: 'Load more' })).toBeNull());
    expect(screen.getByTestId('audit-trail-cap')).toHaveTextContent('Showing all 2 events recorded.');
  });

  it('says how many events exist when the server counts them', async () => {
    global.fetch = vi.fn(async (input: RequestInfo | URL) => {
      if (!String(input).includes('/api/admin/security-audit')) return page({ passwordRegistrationEnabled: true });
      const first = page([entry('e1', 'Newest attempt.')], 'next-1');
      first.headers.set('X-Lari-Total-Count', '120');
      return first;
    }) as unknown as typeof fetch;

    render(<AuthProvider><SecurityAuditAdminPanel /></AuthProvider>);

    expect(await screen.findByText('Newest attempt.')).toBeInTheDocument();
    expect(screen.getByTestId('audit-trail-cap')).toHaveTextContent('Showing the latest 1 of 120 events.');
  });

  it('keeps the loaded events and says so when the next page fails', async () => {
    global.fetch = vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      if (!url.includes('/api/admin/security-audit')) return page({ passwordRegistrationEnabled: true });
      if (url.includes('cursor=')) return { ok: false, status: 500, headers: new Headers(), json: async () => ({}) } as Response;
      return page([entry('e1', 'Newest attempt.')], 'next-1');
    }) as unknown as typeof fetch;

    render(<AuthProvider><SecurityAuditAdminPanel /></AuthProvider>);
    fireEvent.click(await screen.findByRole('button', { name: 'Load more' }));

    expect(await screen.findByText('Could not load more events. Try again.')).toBeInTheDocument();
    expect(screen.getByText('Newest attempt.')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Load more' })).toBeInTheDocument();
  });
});
