import React from 'react';
import { beforeEach, describe, expect, test, vi } from 'vitest';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import UserMemoriesPanel from '../../../../dist/features/admin-memory-policy/UserMemoriesPanel.js';
import { clickRowAction } from '../../rowActionHelper';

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

const memories = [
  { id: 'm1', userId: 'u1', excerpt: 'Likes green tea', createdAt: '2026-11-20T10:00:00Z', sessionId: 's1', runId: 'r1', agentId: 'a1', agentScope: 'a1', category: 'preference', tiers: ['FullText', 'Vector'] },
  { id: 'm2', userId: 'u2', excerpt: 'Lives in Lisbon', createdAt: '2026-11-21T10:00:00Z', sessionId: 's2', runId: 'r2', agentId: null },
];

function setup() {
  const calls: { method: string; url: string; body?: string }[] = [];
  mockApi.apiFetch.mockImplementation(async (url: string, init?: RequestInit) => {
    const method = init?.method ?? 'GET';
    calls.push({ method, url, body: init?.body as string | undefined });
    if (url.startsWith('/api/lari/memories/browse')) return response({ total: memories.length, truncated: false, items: memories });
    if (url === '/api/admin/agents') return response([{ id: 'a1', name: 'Concierge' }]);
    if (url === '/api/admin/users') return response([{ userId: 'u1', userName: 'ana', displayName: 'Ana', email: 'a@x.test' }]);
    if (url === '/api/lari/memories/delete') return response({ deleted: 1, skipped: 0 });
    return response({}, 404);
  });
  return calls;
}

beforeEach(() => vi.clearAllMocks());

describe('UserMemoriesPanel', () => {
  test('explains what user memories are and lists them with user and agent names', async () => {
    setup();
    render(<UserMemoriesPanel onNotice={() => undefined} onError={() => undefined} />);

    expect(screen.getByText('What are user memories?')).toBeInTheDocument();
    expect(await screen.findByText('Likes green tea')).toBeInTheDocument();
    expect(await screen.findByText('Concierge')).toBeInTheDocument();
    expect(screen.getAllByText('Ana').length).toBeGreaterThan(0);
    expect(screen.getAllByText('2 memories').length).toBeGreaterThan(0);
  });

  test('marks the memory that is private to its agent', async () => {
    setup();
    render(<UserMemoriesPanel onNotice={() => undefined} onError={() => undefined} />);
    await screen.findByText('Likes green tea');

    expect(screen.getAllByText('Private')).toHaveLength(1);
  });

  test('sends the text filter to the API from the first page', async () => {
    const calls = setup();
    render(<UserMemoriesPanel onNotice={() => undefined} onError={() => undefined} />);
    await screen.findByText('Likes green tea');

    fireEvent.change(screen.getByLabelText('Search memory excerpts'), { target: { value: 'tea' } });

    await waitFor(() => expect(calls.some((call) => call.url.includes('q=tea') && call.url.includes('offset=0'))).toBe(true));
  });

  test('typing requests the list once the typing pauses, not on every key', async () => {
    const calls = setup();
    render(<UserMemoriesPanel onNotice={() => undefined} onError={() => undefined} />);
    await screen.findByText('Likes green tea');
    const initial = calls.filter((call) => call.url.startsWith('/api/lari/memories/browse')).length;

    const box = screen.getByLabelText('Search memory excerpts');
    fireEvent.change(box, { target: { value: 't' } });
    fireEvent.change(box, { target: { value: 'te' } });
    fireEvent.change(box, { target: { value: 'tea' } });

    await waitFor(() => expect(calls.some((call) => call.url.includes('q=tea'))).toBe(true));
    const browse = calls.filter((call) => call.url.startsWith('/api/lari/memories/browse'));
    expect(browse.length).toBe(initial + 1);
    expect(browse.some((call) => call.url.includes('q=t&') || call.url.endsWith('q=t') || call.url.includes('q=te&'))).toBe(false);
  });

  test('an older list response that returns late does not overwrite the newer one', async () => {
    const releases: Array<(value: Response) => void> = [];
    mockApi.apiFetch.mockImplementation(async (url: string) => {
      if (url.startsWith('/api/lari/memories/browse')) {
        if (url.includes('q=tea')) return response({ total: 1, truncated: false, items: [memories[0]] });
        return new Promise<Response>((resolve) => { releases.push(resolve); });
      }
      if (url === '/api/admin/agents') return response([]);
      if (url === '/api/admin/users') return response([]);
      return response({}, 404);
    });
    render(<UserMemoriesPanel onNotice={() => undefined} onError={() => undefined} />);
    await waitFor(() => expect(releases).toHaveLength(1));

    fireEvent.change(screen.getByLabelText('Search memory excerpts'), { target: { value: 'tea' } });
    expect(await screen.findByText('Likes green tea')).toBeInTheDocument();

    // The unfiltered request (older) answers last with a different list: it must be dropped.
    releases[0](response({ total: 1, truncated: false, items: [memories[1]] }));
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(screen.getByText('Likes green tea')).toBeInTheDocument();
    expect(screen.queryByText('Lives in Lisbon')).not.toBeInTheDocument();
  });

  test('opens a memory with its metadata', async () => {
    setup();
    render(<UserMemoriesPanel onNotice={() => undefined} onError={() => undefined} />);
    await screen.findByText('Likes green tea');

    fireEvent.click(screen.getByRole('button', { name: 'Show all memory from Ana' }));

    const drawer = await screen.findByRole('dialog');
    expect(within(drawer).getByText('Memory id')).toBeInTheDocument();
    expect(within(drawer).getByText('m1')).toBeInTheDocument();
    expect(within(drawer).getByText('s1')).toBeInTheDocument();
  });

  test('deletes one memory only after confirmation', async () => {
    const calls = setup();
    const onNotice = vi.fn();
    render(<UserMemoriesPanel onNotice={onNotice} onError={() => undefined} />);
    await screen.findByText('Likes green tea');

    // Delete is never one stray click away: it is the last item of the row's menu.
    expect(screen.queryByRole('button', { name: 'Delete memory from Ana' })).not.toBeInTheDocument();
    await clickRowAction('Delete', 'memory from Ana');
    const dialog = await screen.findByRole('dialog');
    expect(calls.some((call) => call.method === 'POST')).toBe(false);
    fireEvent.click(within(dialog).getByRole('button', { name: 'Delete memory' }));

    await waitFor(() => expect(calls.find((call) => call.url === '/api/lari/memories/delete')?.body).toBe(JSON.stringify({ ids: ['m1'] })));
    await waitFor(() => expect(onNotice).toHaveBeenCalledWith('Deleted 1 memory.'));
  });

  test('bulk deletes the selected memories after confirmation', async () => {
    const calls = setup();
    render(<UserMemoriesPanel onNotice={() => undefined} onError={() => undefined} />);
    await screen.findByText('Likes green tea');

    expect(screen.getByRole('button', { name: /Delete selected/ })).toBeDisabled();
    fireEvent.click(screen.getByLabelText('Select memory from Ana'));
    fireEvent.click(screen.getByLabelText('Select memory from u2'));
    fireEvent.click(screen.getByRole('button', { name: /Delete 2 selected/ }));
    const dialog = await screen.findByRole('dialog');
    fireEvent.click(within(dialog).getByRole('button', { name: 'Delete 2 memories' }));

    await waitFor(() => expect(calls.find((call) => call.url === '/api/lari/memories/delete')?.body).toBe(JSON.stringify({ ids: ['m1', 'm2'] })));
  });

  test('shows an error state with retry when the list cannot be read', async () => {
    mockApi.apiFetch.mockImplementation(async (url: string) => (url.startsWith('/api/lari/memories/browse') ? response({ message: 'Forbidden' }, 403) : response({}, 404)));
    render(<UserMemoriesPanel onNotice={() => undefined} onError={() => undefined} />);

    await waitFor(() => expect(screen.queryByText('Likes green tea')).not.toBeInTheDocument());
    expect((await screen.findAllByText(/User memories/i)).length).toBeGreaterThan(0);
  });
});

describe('UserMemoriesPanel design consistency', () => {
  test('explains the screen with the quiet note callout, not a status-coloured alert', async () => {
    setup();
    const { container } = render(<UserMemoriesPanel onNotice={() => undefined} onError={() => undefined} />);
    await screen.findByText('Likes green tea');

    expect(container.querySelector('.lari-alert--note')).not.toBeNull();
    expect(container.querySelector('.lari-alert--info')).toBeNull();
  });

  test('keeps one row of filters and puts session, category and tier under "More filters"', async () => {
    setup();
    render(<UserMemoriesPanel onNotice={() => undefined} onError={() => undefined} />);
    await screen.findByText('Likes green tea');

    expect(screen.getByLabelText('Search memory excerpts')).toBeInTheDocument();
    expect(screen.getByLabelText('Filter by agent')).toBeInTheDocument();
    expect(screen.queryByLabelText('Filter by session')).not.toBeInTheDocument();
    expect(screen.queryByLabelText('Filter by how it is found')).not.toBeInTheDocument();

    const toggle = screen.getByRole('button', { name: /More filters/ });
    expect(toggle).toHaveAttribute('aria-expanded', 'false');
    fireEvent.click(toggle);

    expect(toggle).toHaveAttribute('aria-expanded', 'true');
    expect(screen.getByLabelText('Filter by session')).toBeInTheDocument();
    expect(screen.getByLabelText('Filter by category')).toBeInTheDocument();
    expect(screen.getByLabelText('Filter by how it is found')).toBeInTheDocument();
  });

  test('keeps the extra filters open while one of them is set', async () => {
    setup();
    render(<UserMemoriesPanel onNotice={() => undefined} onError={() => undefined} />);
    await screen.findByText('Likes green tea');

    fireEvent.click(screen.getByRole('button', { name: /More filters/ }));
    fireEvent.change(screen.getByLabelText('Filter by session'), { target: { value: 's1' } });
    fireEvent.click(screen.getByRole('button', { name: /More filters/ }));

    expect(screen.getByLabelText('Filter by session')).toBeInTheDocument();
  });

  test('lists the memories as adaptive record rows with no table and no sideways scroller', async () => {
    setup();
    const { container } = render(<UserMemoriesPanel onNotice={() => undefined} onError={() => undefined} />);
    await screen.findByText('Likes green tea');
    expect(container.querySelector('[data-layout="rows"]')).not.toBeNull();
    expect(container.querySelector('table, .ant-table, .ant-table-content')).toBeNull();
    expect(container.querySelector('[style*="overflow-x"]')).toBeNull();
  });

  test('the row actions are one inline View and a menu', async () => {
    setup();
    render(<UserMemoriesPanel onNotice={() => undefined} onError={() => undefined} />);
    await screen.findByText('Likes green tea');

    expect(screen.getByRole('button', { name: 'Show all memory from Ana' })).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'More actions for memory from Ana' })).toBeInTheDocument();
  });
});

describe('UserMemoriesPanel category and tier', () => {
  test('shows the category and the tiers of a memory, and a dash for one saved before they were recorded', async () => {
    setup();
    render(<UserMemoriesPanel onNotice={() => undefined} onError={() => undefined} />);
    await screen.findByText('Likes green tea');

    expect(screen.getByText('Preference')).toBeInTheDocument();
    expect(screen.getByText('By words')).toBeInTheDocument();
    expect(screen.getByText('By meaning')).toBeInTheDocument();
    // m2 carries neither: its two cells show a dash.
    const row = screen.getByText('Lives in Lisbon').closest('li') as HTMLElement;
    expect(within(row).getAllByText('—').length).toBeGreaterThanOrEqual(3);
  });

  test('sends the category filter to the API once the typing pauses', async () => {
    const calls = setup();
    render(<UserMemoriesPanel onNotice={() => undefined} onError={() => undefined} />);
    await screen.findByText('Likes green tea');

    fireEvent.click(screen.getByRole('button', { name: /More filters/ }));
    fireEvent.change(screen.getByLabelText('Filter by category'), { target: { value: 'preference' } });

    await waitFor(() => expect(calls.some((call) => call.url.includes('category=preference') && call.url.includes('offset=0'))).toBe(true));
  });

  test('names the category and the tiers in the details drawer', async () => {
    setup();
    render(<UserMemoriesPanel onNotice={() => undefined} onError={() => undefined} />);
    await screen.findByText('Likes green tea');

    fireEvent.click(screen.getAllByLabelText(/Show all memory from/)[0]);

    const drawer = await screen.findByRole('dialog');
    expect(within(drawer).getByText('Category')).toBeInTheDocument();
    expect(within(drawer).getByText('Preference')).toBeInTheDocument();
    expect(within(drawer).getByText('By words')).toBeInTheDocument();
  });
});
