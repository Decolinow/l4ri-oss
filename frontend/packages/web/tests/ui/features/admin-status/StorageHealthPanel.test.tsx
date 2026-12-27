import React from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import StorageHealthPanel from '../../../../dist/features/admin-status/StorageHealthPanel.js';
import { formatBytes } from '../../../../dist/features/admin-status/storageFormat.js';
import type { StorageStatusReport } from '../../../../dist/types/index.js';
import { statusReport } from './statusReportFixture.js';
import { storageReport, withheldStorageReport } from './storageReportFixture.js';

function jsonResponse(body: unknown, ok = true, status = ok ? 200 : 404, headers: Record<string, string> = {}) {
  return { ok, status, headers: new Headers(headers), json: async () => body } as Response;
}

describe('StorageHealthPanel', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
  });

  function mockFetch(options: {
    storage?: () => Response;
    refresh?: () => Response;
    status?: () => Response;
  } = {}) {
    const calls: Array<{ url: string; method: string }> = [];
    const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = typeof input === 'string' ? input : input.toString();
      calls.push({ url, method: init?.method ?? 'GET' });
      if (url.includes('/api/auth/status')) return jsonResponse({ requiresBootstrap: false, registrationEnabled: false });
      if (url.endsWith('/api/admin/system/storage/refresh')) return (options.refresh ?? (() => jsonResponse(storageReport)))();
      if (url.endsWith('/api/admin/system/storage')) return (options.storage ?? (() => jsonResponse(storageReport)))();
      if (url.endsWith('/api/admin/system/status')) return (options.status ?? (() => jsonResponse(statusReport)))();
      return jsonResponse([]);
    });
    global.fetch = fetchMock as unknown as typeof fetch;
    return calls;
  }

  function renderPanel() {
    return render(
      <AuthProvider>
        <StorageHealthPanel />
      </AuthProvider>
    );
  }

  it('renders one card per source with state, severity colour and totals', async () => {
    mockFetch();
    renderPanel();

    // The tenant's and the install-wide MongoDB figures are one card.
    const mongo = await screen.findByTestId('storage-card-mongodb');
    expect(within(mongo).getAllByText('Usage ledger rows').length).toBeGreaterThan(0);
    expect(within(mongo).getByText('18,234')).toBeInTheDocument();
    expect(within(mongo).getByText('1.5 MiB')).toBeInTheDocument();
    expect(within(mongo).getByText('Your organization', { selector: 'h2' })).toBeInTheDocument();
    expect(within(mongo).getByText('Install-wide', { selector: 'h2' })).toBeInTheDocument();

    const redis = screen.getByTestId('storage-card-redis');
    expect(redis).toHaveAttribute('data-severity', 'amber');
    expect(within(redis).getByText('Attention').closest('.lari-status-tag')).toHaveAttribute('data-tone', 'warning');
    expect(within(redis).getByText('Memory against maxmemory: 52 MiB of 64 MiB')).toBeInTheDocument();
  });

  it('puts the health row of the service on top of its card', async () => {
    mockFetch();
    renderPanel();

    const redis = await screen.findByTestId('storage-card-redis');
    const health = within(redis).getByTestId('storage-health-redis');
    expect(within(health).getByText('Not reachable').closest('.lari-status-tag')).toHaveAttribute('data-tone', 'error');
    const qdrant = screen.getByTestId('storage-card-qdrant');
    expect(within(within(qdrant).getByTestId('storage-health-qdrant')).getByText('Healthy')).toBeInTheDocument();
    expect(within(within(qdrant).getByTestId('storage-health-qdrant')).getByText(/12 ms/)).toBeInTheDocument();
  });

  it('renders a table with its columns and a truncated note', async () => {
    mockFetch();
    renderPanel();

    // One service is shown at a time: pick Object storage.
    fireEvent.click(await screen.findByRole('radio', { name: 'Object storage' }));
    const table = await screen.findByTestId('storage-table-providers');
    expect(within(table).getByRole('columnheader', { name: 'Provider' })).toBeInTheDocument();
    expect(within(table).getByRole('columnheader', { name: 'Size' })).toBeInTheDocument();
    expect(within(table).getByText('storage-s3')).toBeInTheDocument();
    expect(within(table).getByText('100,000')).toBeInTheDocument();
    expect(within(table).getByText('2 GiB')).toBeInTheDocument();
    expect(within(table).getByText(/Truncated/)).toBeInTheDocument();
    // A table that is not truncated carries no note.
    expect(within(screen.getByTestId('storage-table-growthPerDay')).queryByText(/Truncated/)).not.toBeInTheDocument();
  });

  it('shows the asOf time and disables Refresh until refreshAllowedAt', async () => {
    const future = new Date(Date.now() + 60_000).toISOString();
    mockFetch({ storage: () => jsonResponse({ ...storageReport, refreshAllowedAt: future }) });
    renderPanel();

    expect(await screen.findByTestId('storage-as-of')).toHaveTextContent(/As of .*2026/);
    expect(screen.getByTestId('storage-as-of')).toHaveTextContent('kept for 10 minutes');
    expect(screen.getByRole('button', { name: /Refresh/ })).toBeDisabled();
  });

  it('enables Refresh when it is allowed and shows the answer of the refresh', async () => {
    const refreshed: StorageStatusReport = {
      ...storageReport,
      asOf: '2026-11-26T11:00:00Z',
      refreshAllowedAt: new Date(Date.now() + 60_000).toISOString(),
    };
    const calls = mockFetch({ refresh: () => jsonResponse(refreshed) });
    renderPanel();

    const button = await screen.findByRole('button', { name: /Refresh/ });
    await waitFor(() => expect(button).toBeEnabled());
    fireEvent.click(button);

    await waitFor(() => expect(calls.some((call) => call.method === 'POST' && call.url.endsWith('/api/admin/system/storage/refresh'))).toBe(true));
    await waitFor(() => expect(screen.getByRole('button', { name: /Refresh/ })).toBeDisabled());
    expect(screen.getByTestId('storage-as-of')).toHaveTextContent(/11:00|2026/);
  });

  it('says so when a refresh is refused, and keeps the figures', async () => {
    mockFetch({ refresh: () => jsonResponse({ message: 'slow down' }, false, 429, { 'Retry-After': '30' }) });
    renderPanel();

    const button = await screen.findByRole('button', { name: /Refresh/ });
    await waitFor(() => expect(button).toBeEnabled());
    fireEvent.click(button);

    expect(await screen.findByText(/Too many requests/)).toBeInTheDocument();
    expect(screen.getAllByTestId('storage-card-mongodb').length).toBeGreaterThan(0);
  });

  it('a tenant administrator sees only the tenant block and the restricted note', async () => {
    mockFetch({ storage: () => jsonResponse(withheldStorageReport) });
    renderPanel();

    expect(await screen.findAllByTestId('storage-card-mongodb')).toHaveLength(1);
    expect(screen.getByTestId('storage-restricted')).toHaveTextContent('lari.platform.view');
    expect(screen.queryByTestId('storage-card-redis')).not.toBeInTheDocument();
    expect(screen.queryByRole('region', { name: 'Install-wide' })).not.toBeInTheDocument();
  });

  it('an unavailable source says so and the others stay', async () => {
    mockFetch();
    renderPanel();

    const qdrant = await screen.findByTestId('storage-card-qdrant');
    expect(qdrant).toHaveAttribute('data-state', 'unavailable');
    expect(within(qdrant).getByText('Unavailable').closest('.lari-status-tag')).toHaveAttribute('data-tone', 'error');
    expect(within(qdrant).getByText('The statistics did not answer in time.')).toBeInTheDocument();
    expect(screen.getByTestId('storage-card-redis')).toBeInTheDocument();
    expect(screen.getByTestId('storage-card-object-storage')).toBeInTheDocument();
  });

  it('a failed storage call shows the retry state', async () => {
    mockFetch({ storage: () => jsonResponse({ message: 'down' }, false, 503) });
    renderPanel();

    expect(await screen.findByText('Service unavailable')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Retry' })).toBeInTheDocument();
    expect(screen.queryByTestId('storage-health')).not.toBeInTheDocument();
  });

  it('does not poll', async () => {
    const setIntervalSpy = vi.spyOn(window, 'setInterval');
    const calls = mockFetch();
    renderPanel();

    await screen.findAllByTestId('storage-card-mongodb');
    await new Promise((resolve) => setTimeout(resolve, 150));

    // The waiting helpers of the test library use a short interval of their own; a poll of the screen would be seconds.
    expect(setIntervalSpy.mock.calls.filter(([, delay]) => (delay ?? 0) >= 1000)).toHaveLength(0);
    expect(calls.filter((call) => call.url.endsWith('/api/admin/system/storage'))).toHaveLength(1);
    expect(calls.filter((call) => call.url.endsWith('/api/admin/system/status'))).toHaveLength(1);
  });
});

describe('formatBytes', () => {
  it('uses binary units with one decimal from KiB up', () => {
    expect(formatBytes(0)).toBe('0 B');
    expect(formatBytes(1023)).toBe('1023 B');
    expect(formatBytes(1536)).toBe('1.5 KiB');
    expect(formatBytes(64 * 1024 * 1024)).toBe('64 MiB');
    expect(formatBytes(-1)).toBe('-');
  });
});
