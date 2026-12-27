import React from 'react';
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import MemoryReindexPanel from '../../../../dist/features/admin-memory-policy/MemoryReindexPanel.js';

function jsonResponse(body: unknown, ok = true, status = ok ? 200 : 400) {
  return { ok, status, headers: new Headers(), json: async () => body } as unknown as Response;
}

const profile = { module: 'openai', model: 'text-embedding-3-large', dimensions: 3072, generation: 1 };
const active = { module: 'openai', model: 'text-embedding-3-small', dimensions: 1536, generation: 0, source: 'active' };

function statusBody(overrides: Record<string, unknown> = {}) {
  return {
    active, policy: { module: 'openai', model: 'text-embedding-3-large', dimensions: 3072 }, effective: active, pending: profile,
    hostDefault: { module: 'openai', dimensions: 1536 }, hostDefaultChanged: false, hasVectorData: true,
    run: null, progress: null,
    queue: { pending: 0, running: 0, failed: 0, dead: 0, oldestPendingAgeSeconds: null, deadRetentionDays: 7 },
    ...overrides,
  };
}

const runningRun = {
  id: 'run-1', mode: 'reindex', state: 'Running', target: profile, startedBy: 'admin', createdAt: '2026-01-01T00:00:00Z',
  enqueued: 120, enumerationDone: true, catchUpDone: false, cancelRequested: false,
};

type Call = { method: string; url: string; body?: unknown };

function setup(statuses: Array<Record<string, unknown>>, jobs: unknown[] = []) {
  const calls: Call[] = [];
  let index = 0;
  const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = typeof input === 'string' ? input : input.toString();
    const method = init?.method || 'GET';
    if (url.includes('/api/auth/status')) {
      return jsonResponse({ requiresBootstrap: false, registrationEnabled: false, passwordRegistrationEnabled: true, googleAuthenticationEnabled: false, gitHubAuthenticationEnabled: false, googleConfigured: false, gitHubConfigured: false });
    }
    if (method === 'GET' && url.endsWith('/api/admin/memory/embedding/status')) {
      calls.push({ method, url });
      const body = statuses[Math.min(index, statuses.length - 1)];
      index += 1;
      return jsonResponse(body);
    }
    if (method === 'GET' && url.includes('/api/admin/memory/embedding/jobs')) return jsonResponse({ limit: 25, offset: 0, items: jobs });
    if (method === 'POST') {
      calls.push({ method, url, body: init?.body ? JSON.parse(String(init.body)) : undefined });
      if (url.endsWith('/jobs/requeue')) return jsonResponse({ queued: 2, runResumed: false });
      if (url.endsWith('/reindex/cancel')) return jsonResponse({ ...runningRun, state: 'Cancelled' });
      return jsonResponse({ ...runningRun }, true, 202);
    }
    return jsonResponse({}, false, 404);
  });
  global.fetch = fetchMock as unknown as typeof fetch;
  return { calls, fetchMock };
}

const renderPanel = (props: Partial<React.ComponentProps<typeof MemoryReindexPanel>> = {}) => render(
  <AuthProvider>
    <MemoryReindexPanel onNotice={() => undefined} onError={() => undefined} {...props} />
  </AuthProvider>,
);

describe('MemoryReindexPanel', () => {
  const originalFetch = global.fetch;
  afterEach(() => { global.fetch = originalFetch; sessionStorage.clear(); vi.restoreAllMocks(); });

  it('shows the progress bar, the counts and the queue totals of a running run', async () => {
    setup([statusBody({
      run: runningRun,
      progress: { enqueued: 120, pending: 20, running: 5, failed: 1, dead: 2, done: 92, percent: 76.6 },
      queue: { pending: 20, running: 5, failed: 1, dead: 2, oldestPendingAgeSeconds: 125, deadRetentionDays: 7 },
    })]);
    renderPanel();
    expect(await screen.findByText('Re-embedding and backfill')).toBeInTheDocument();
    const bar = screen.getByRole('progressbar', { name: 'Re-embedding progress, 77% done' });
    expect(bar).toHaveAttribute('aria-valuenow', '77');
    expect(screen.getByLabelText('Run counts').textContent).toMatch(/Queued 120 · done 92 · waiting 20 · running 5 · failed 1 · dead 2/);
    const queue = screen.getByRole('region', { name: 'Vector queue' });
    expect(queue.textContent).toMatch(/Waiting 20 · running 5 · failed 1 · dead 2 · oldest waiting job 2 min \(whole server\)/);
    expect(queue.textContent).toMatch(/kept for 7 days/);
    expect(screen.queryByRole('button', { name: 'Start re-embedding' })).not.toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Cancel the run' })).toBeInTheDocument();
  });

  it('polls while a run is active and stops when it ends', async () => {
    const { calls } = setup([
      statusBody({ run: runningRun, progress: { enqueued: 10, pending: 5, running: 0, failed: 0, dead: 0, done: 5, percent: 50 } }),
      statusBody({ run: { ...runningRun, state: 'Completed', completedAt: '2026-01-01T01:00:00Z' }, progress: { enqueued: 10, pending: 0, running: 0, failed: 0, dead: 0, done: 10, percent: 100 }, pending: null }),
    ]);
    renderPanel({ pollMs: 20 });
    await waitFor(() => expect(screen.getByRole('progressbar', { name: 'Re-embedding progress, 100% done' })).toBeInTheDocument());
    const reads = calls.filter((call) => call.method === 'GET').length;
    expect(reads).toBe(2);
    // No run is active any more: nothing is read again.
    await act(async () => { await new Promise((resolve) => setTimeout(resolve, 120)); });
    expect(calls.filter((call) => call.method === 'GET')).toHaveLength(reads);
  });

  it('does not poll when no run is active', async () => {
    const { calls } = setup([statusBody()]);
    renderPanel({ pollMs: 20 });
    await screen.findByText('Re-embedding and backfill');
    await act(async () => { await new Promise((resolve) => setTimeout(resolve, 120)); });
    expect(calls.filter((call) => call.method === 'GET')).toHaveLength(1);
  });

  it('starts a re-embedding and a backfill', async () => {
    const { calls } = setup([statusBody()]);
    const onChanged = vi.fn();
    renderPanel({ onChanged });
    fireEvent.click(await screen.findByRole('button', { name: 'Start re-embedding' }));
    await waitFor(() => expect(calls.some((call) => call.method === 'POST')).toBe(true));
    expect(calls.find((call) => call.method === 'POST')?.body).toEqual({ mode: 'reindex' });
    await waitFor(() => expect(onChanged).toHaveBeenCalled());
    fireEvent.click(await screen.findByRole('button', { name: 'Start backfill' }));
    await waitFor(() => expect(calls.filter((call) => call.method === 'POST')).toHaveLength(2));
    expect(calls.filter((call) => call.method === 'POST')[1].body).toEqual({ mode: 'backfill' });
  });

  it('asks for a confirmation before it cancels a run', async () => {
    const { calls } = setup([statusBody({ run: runningRun, progress: { enqueued: 10, pending: 5, running: 0, failed: 0, dead: 0, done: 5, percent: 50 } })]);
    renderPanel();
    fireEvent.click(await screen.findByRole('button', { name: 'Cancel the run' }));
    let dialog = await screen.findByRole('dialog');
    expect(within(dialog).getByText(/The organization keeps the embedding it has now/)).toBeInTheDocument();
    fireEvent.click(within(dialog).getByRole('button', { name: 'Keep running' }));
    expect(calls.filter((call) => call.method === 'POST')).toHaveLength(0);
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());

    fireEvent.click(screen.getByRole('button', { name: 'Cancel the run' }));
    dialog = await screen.findByRole('dialog');
    await act(async () => { fireEvent.click(within(dialog).getByRole('button', { name: 'Cancel the run' })); });
    await waitFor(() => expect(calls.some((call) => call.url.endsWith('/reindex/cancel'))).toBe(true));
  });

  it('lists the failed and dead jobs with their error codes and requeues them', async () => {
    const { calls } = setup([
      statusBody({ queue: { pending: 0, running: 0, failed: 1, dead: 1, oldestPendingAgeSeconds: null, deadRetentionDays: 7 } }),
    ], [
      { id: 'job-1', memoryId: 'mem-1', state: 'Failed', attempts: 2, errorCode: 'provider_unavailable', generation: 1, kind: 'Reindex' },
      { id: 'job-2', memoryId: 'mem-2', state: 'Dead', attempts: 5, errorCode: 'embedding_dimension_mismatch', generation: 1, kind: 'Reindex' },
    ]);
    renderPanel();
    expect(await screen.findByText('provider_unavailable')).toBeInTheDocument();
    expect(screen.getByText('embedding_dimension_mismatch')).toBeInTheDocument();
    expect(screen.getByText('Jobs that need attention (2)')).toBeInTheDocument();

    fireEvent.click(screen.getAllByRole('button', { name: 'Requeue' })[0]);
    await waitFor(() => expect(calls.some((call) => call.url.endsWith('/jobs/requeue'))).toBe(true));
    expect(calls.find((call) => call.url.endsWith('/jobs/requeue'))?.body).toEqual({ jobIds: ['job-1'] });

    fireEvent.click(screen.getByRole('button', { name: 'Requeue all failed and dead jobs' }));
    await waitFor(() => expect(calls.filter((call) => call.url.endsWith('/jobs/requeue'))).toHaveLength(2));
    expect(calls.filter((call) => call.url.endsWith('/jobs/requeue'))[1].body).toEqual({});
  });

  it('shows the error code of a run that stopped', async () => {
    setup([statusBody({ run: { ...runningRun, state: 'Failed', errorCode: 'jobs_dead' }, progress: { enqueued: 10, pending: 0, running: 0, failed: 0, dead: 2, done: 8, percent: 80 } })]);
    renderPanel();
    expect(await screen.findByText('Run stopped: jobs_dead')).toBeInTheDocument();
    expect(screen.getByText(/requeue the failed jobs below/)).toBeInTheDocument();
  });

  it('offers to cancel a run that stopped on dead jobs, as its text says', async () => {
    const { calls } = setup([statusBody({ run: { ...runningRun, state: 'Failed', errorCode: 'jobs_dead' }, progress: { enqueued: 10, pending: 0, running: 0, failed: 0, dead: 2, done: 8, percent: 80 } })]);
    renderPanel();
    fireEvent.click(await screen.findByRole('button', { name: 'Cancel the run' }));
    const dialog = await screen.findByRole('dialog');
    await act(async () => { fireEvent.click(within(dialog).getByRole('button', { name: 'Cancel the run' })); });
    await waitFor(() => expect(calls.some((call) => call.url.endsWith('/reindex/cancel'))).toBe(true));
  });

  it('shows an error with a retry when the status cannot be read, and nothing when the API does not exist', async () => {
    global.fetch = vi.fn(async (input: RequestInfo | URL) => {
      const url = typeof input === 'string' ? input : input.toString();
      if (url.includes('/api/auth/status')) return jsonResponse({ requiresBootstrap: false, registrationEnabled: false, passwordRegistrationEnabled: true, googleAuthenticationEnabled: false, gitHubAuthenticationEnabled: false, googleConfigured: false, gitHubConfigured: false });
      return jsonResponse({ message: 'The store is down.' }, false, 500);
    }) as unknown as typeof fetch;
    const view = renderPanel();
    expect(await screen.findByText('The store is down.')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Retry' })).toBeInTheDocument();
    view.unmount();

    global.fetch = vi.fn(async (input: RequestInfo | URL) => {
      const url = typeof input === 'string' ? input : input.toString();
      if (url.includes('/api/auth/status')) return jsonResponse({ requiresBootstrap: false, registrationEnabled: false, passwordRegistrationEnabled: true, googleAuthenticationEnabled: false, gitHubAuthenticationEnabled: false, googleConfigured: false, gitHubConfigured: false });
      return jsonResponse({}, false, 404);
    }) as unknown as typeof fetch;
    const hidden = renderPanel();
    await waitFor(() => expect(hidden.container.textContent).not.toContain('Loading'));
    expect(screen.queryByText('Re-embedding and backfill')).not.toBeInTheDocument();
  });
});
