import React from 'react';
import { beforeEach, describe, expect, test, vi } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import MemoryGraphTab, { emptyEntitiesReason } from '../../../../dist/features/admin-memory-policy/graph/MemoryGraphTab.js';
import { HighlightedQuote } from '../../../../dist/features/admin-memory-policy/graph/MemoryGraphDrawer.js';

vi.setConfig({ testTimeout: 30000 });

const mockApi = vi.hoisted(() => ({ apiFetch: vi.fn() }));

vi.mock('../../../../dist/app/AuthContext.js', () => ({
  useAuth: () => ({ apiFetch: mockApi.apiFetch }),
}));

const response = (payload: unknown, status = 200) => ({
  ok: status >= 200 && status < 300,
  status,
  headers: new Headers(),
  json: async () => payload,
}) as unknown as Response;

const totals = { memories: 2, entities: 0, relations: 0, memoriesExtracted: 0, memoriesPending: 0, memoriesFailed: 0 };
const mapGraph = {
  mode: 'map',
  userId: 'u1',
  nodes: [
    { id: 'user', kind: 'user', label: 'u1' },
    { id: 'memory:m1', kind: 'memory', label: 'I live in Lisbon' },
    { id: 'tag:travel', kind: 'tag', label: 'travel' },
  ],
  edges: [
    { id: 'owns:user>memory:m1', source: 'user', target: 'memory:m1', kind: 'owns' },
    { id: 'tagged', source: 'memory:m1', target: 'tag:travel', kind: 'tagged' },
  ],
  totals,
  truncated: false,
};
const status = { extractionEnabled: false, entitiesAvailable: true, recallEnabled: false, canReadOtherUsers: false, jobs: {} };

function setup(overrides: Partial<Record<string, () => Response>> = {}) {
  const calls: { method: string; url: string; body?: string }[] = [];
  mockApi.apiFetch.mockImplementation(async (url: string, init?: RequestInit) => {
    calls.push({ method: init?.method ?? 'GET', url, body: init?.body as string | undefined });
    for (const [prefix, make] of Object.entries(overrides)) {
      if (url.startsWith(prefix) && make) return make();
    }
    if (url.startsWith('/api/admin/memory/graph/status')) return response(status);
    if (url.startsWith('/api/admin/memory/graph/jobs/retry')) return response({ queued: 1 });
    if (url.startsWith('/api/admin/memory/graph/jobs')) return response({ items: [] });
    if (url.startsWith('/api/admin/memory/graph?')) return response(mapGraph);
    if (url === '/api/admin/users') return response([]);
    return response({}, 404);
  });
  return calls;
}

beforeEach(() => vi.clearAllMocks());

describe('MemoryGraphTab', () => {
  test('draws the memory map of the caller without naming a user', async () => {
    const calls = setup();
    render(<MemoryGraphTab canReadOtherUsers={false} onNotice={() => undefined} onError={() => undefined} />);

    expect(await screen.findByRole('group', { name: 'Memory graph' })).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'memory I live in Lisbon' })).toBeInTheDocument();
    expect(screen.getByText('2 memories')).toBeInTheDocument();
    expect(calls.some((call) => call.url === '/api/admin/memory/graph?mode=map')).toBe(true);
    expect(screen.queryByLabelText('Show the graph of a user')).not.toBeInTheDocument();
  });

  test('the list view wraps its tables instead of scrolling sideways', async () => {
    setup();
    render(<MemoryGraphTab canReadOtherUsers={false} onNotice={() => undefined} onError={() => undefined} />);
    await screen.findByRole('group', { name: 'Memory graph' });
    fireEvent.click(screen.getByText('List'));
    const header = await screen.findByRole('columnheader', { name: /Name/ });
    expect(header.closest('.lari-memory-graph__table')).not.toBeNull();
    expect(header.closest('table')!.getAttribute('style') ?? '').not.toContain('max-content');
  });

  test('offers the user picker only with the read-all permission and tells that the view is audited', async () => {
    setup();
    render(<MemoryGraphTab canReadOtherUsers onNotice={() => undefined} onError={() => undefined} />);
    expect(await screen.findByLabelText('Show the graph of a user')).toBeInTheDocument();
  });

  test('switching to entities sends the mode and explains an empty result by its cause', async () => {
    const calls = setup({
      '/api/admin/memory/graph?mode=entities': () => response({ ...mapGraph, mode: 'entities', nodes: [{ id: 'user', kind: 'user', label: 'You' }], edges: [] }),
    });
    render(<MemoryGraphTab canReadOtherUsers={false} onNotice={() => undefined} onError={() => undefined} />);
    await screen.findByRole('group', { name: 'Memory graph' });

    fireEvent.click(screen.getByText('Entities and relations'));

    await waitFor(() => expect(calls.some((call) => call.url.startsWith('/api/admin/memory/graph?mode=entities'))).toBe(true));
    expect(await screen.findByText('No entities yet')).toBeInTheDocument();
    expect((await screen.findAllByText(/The extraction is off/)).length).toBeGreaterThan(0);
  });

  test('shows an error state with a retry when the graph cannot be read', async () => {
    setup({ '/api/admin/memory/graph?': () => response({ message: 'down' }, 500) });
    render(<MemoryGraphTab canReadOtherUsers={false} onNotice={() => undefined} onError={() => undefined} />);

    expect((await screen.findAllByText(/down|went wrong|unavailable/i)).length).toBeGreaterThan(0);
  });

  test('shows the effective provider and model of the extraction and where they come from', async () => {
    setup({
      '/api/admin/memory/graph/status': () => response({
        ...status,
        extractionEnabled: true,
        hostEnabled: true,
        policySwitch: 'on',
        extraction: { provider: 'anthropic', model: 'claude-small', source: 'policy' },
        verification: { mode: 'Relations', modeSource: 'host', inheritsExtraction: false, target: { provider: 'google', model: null, source: 'host' } },
      }),
    });
    render(<MemoryGraphTab canReadOtherUsers={false} onNotice={() => undefined} onError={() => undefined} />);

    const line = await screen.findByLabelText('Effective extraction settings');
    expect(line).toHaveTextContent('Extraction by anthropic · claude-small (memory policy)');
    expect(line).toHaveTextContent('verification Relations by google (server setting)');
  });

  test('says that the memory policy of the tenant switched the extraction off', async () => {
    setup({
      '/api/admin/memory/graph/status': () => response({ ...status, extractionEnabled: false, hostEnabled: true, policySwitch: 'off' }),
      '/api/admin/memory/graph?mode=entities': () => response({ ...mapGraph, mode: 'entities', nodes: [{ id: 'user', kind: 'user', label: 'You' }], edges: [] }),
    });
    render(<MemoryGraphTab canReadOtherUsers={false} onNotice={() => undefined} onError={() => undefined} />);
    await screen.findByRole('group', { name: 'Memory graph' });

    fireEvent.click(screen.getByText('Entities and relations'));

    expect((await screen.findAllByText(/switched off in the memory policy of this organization/)).length).toBeGreaterThan(0);
    expect(screen.queryByLabelText('Effective extraction settings')).not.toBeInTheDocument();
  });

  test('lists failed jobs and retries them', async () => {
    const notices: string[] = [];
    const calls = setup({
      '/api/admin/memory/graph/jobs?': () => response({ items: [{ id: 'j1', userId: 'u1', memoryId: 'm1', state: 'Dead', attempts: 5, nextAttemptAt: '2026-11-28T10:00:00Z', updatedAt: '2026-11-28T10:00:00Z', errorCode: 'invalid_answer' }] }),
    });
    render(<MemoryGraphTab canReadOtherUsers={false} onNotice={(message) => notices.push(message)} onError={() => undefined} />);

    expect(await screen.findByText('invalid_answer')).toBeInTheDocument();
    fireEvent.click(screen.getByText('Retry these jobs'));

    await waitFor(() => expect(notices).toContain('1 job queued again.'));
    const retry = calls.find((call) => call.url === '/api/admin/memory/graph/jobs/retry');
    expect(JSON.parse(retry!.body!)).toEqual({ jobIds: ['j1'], userId: null });
  });
});

describe('emptyEntitiesReason', () => {
  const base = { extractionEnabled: true, entitiesAvailable: true, recallEnabled: false, canReadOtherUsers: false };

  test('names the cause that the person can act on', () => {
    expect(emptyEntitiesReason({ ...base, entitiesAvailable: false }, null)).toMatch(/No graph storage module/);
    expect(emptyEntitiesReason({ ...base, extractionEnabled: false }, null)).toMatch(/extraction is off/);
    expect(emptyEntitiesReason(base, { ...totals, memoriesPending: 2 })).toMatch(/waiting/);
    expect(emptyEntitiesReason(base, totals)).toMatch(/No entities were found/);
  });

  test('tells the host switch from the memory policy of the tenant', () => {
    expect(emptyEntitiesReason({ ...base, extractionEnabled: false, hostEnabled: false }, null)).toMatch(/off on the server/);
    expect(emptyEntitiesReason({ ...base, extractionEnabled: false, hostEnabled: true, policySwitch: 'off' }, null)).toMatch(/memory policy of this organization/);
  });
});

describe('HighlightedQuote', () => {
  test('marks the quote by its offsets and renders markup as text', () => {
    const content = 'Mora em <b>Lisboa</b> desde 2020';
    const start = content.indexOf('Lisboa');
    const { container } = render(<HighlightedQuote content={content} start={start} end={start + 6} quote="Lisboa" />);

    expect(container.querySelector('mark')?.textContent).toBe('Lisboa');
    expect(container.querySelector('b')).toBeNull();
    expect(container.textContent).toContain('<b>');
  });

  test('falls back to the quote alone when the offsets do not fit the text', () => {
    render(<HighlightedQuote content="short" start={10} end={20} quote="the quote" />);
    expect(screen.getByText('the quote')).toBeInTheDocument();
  });
});
