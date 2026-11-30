import React from 'react';
import { beforeEach, expect, test, vi } from 'vitest';
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { RUN_COLUMN_WIDTHS, RUN_MESSAGE_MIN_WIDTH, RunHistoryPage, runTableMinWidth } from '../../../../dist/features/trace/RunHistoryPage.js';
import {
  buildRunFilterChips,
  buildRunsQuery,
  formatRunDuration,
  parseRunFilters,
  serializeRunFilters,
} from '../../../../dist/features/trace/runHistoryQuery.js';

const mockApi = vi.hoisted(() => ({ apiFetch: vi.fn() }));

vi.mock('../../../../dist/app/AuthContext.js', () => ({
  useAuth: () => ({ apiFetch: mockApi.apiFetch }),
}));

const response = (payload: unknown, ok = true, status = ok ? 200 : 400) => ({
  ok,
  status,
  json: async () => payload,
});

const AGENT_ID = '3f2a9c1d-0000-4000-8000-000000000001';
const GONE_ID = '9b8c7d6e-0000-4000-8000-000000000002';

function run(overrides: Record<string, unknown> = {}) {
  return {
    runId: 'run-1',
    sessionId: null,
    agent: { id: AGENT_ID, name: 'Billing agent', deleted: false, shortId: '3f2a9c1d' },
    agentName: 'Billing agent',
    owner: { id: 'u-1', name: 'Ana Souza', deleted: false },
    summary: 'Where is my order 4711?',
    state: 'Completed',
    createdAt: '2026-11-20T12:00:00Z',
    durationMs: 12000,
    childCount: 0,
    cost: null,
    hasApproval: false,
    isDelegated: false,
    ...overrides,
  };
}

/** Routes by URL: lists go to `runs`, the choices of the selects to their own answers. */
function serve(handlers: {
  runs: (url: URL) => unknown;
  adminFilters?: unknown;
  agents?: unknown;
}) {
  mockApi.apiFetch.mockImplementation(async (input: string) => {
    const url = new URL(input, 'http://localhost');
    if (url.pathname === '/api/admin/runs/filters') return response(handlers.adminFilters ?? { agents: [], users: [] });
    if (url.pathname === '/api/lari/agents') return response(handlers.agents ?? []);
    const payload = handlers.runs(url);
    return payload instanceof Error ? response({ message: payload.message }, false) : response(payload);
  });
}

const listCalls = () => mockApi.apiFetch.mock.calls
  .map(([input]) => new URL(input as string, 'http://localhost'))
  .filter((url) => url.pathname === '/api/lari/runs' || url.pathname === '/api/admin/runs');

function setUrl(query = '') {
  window.history.replaceState(null, '', `/runs${query}`);
}

function mockPhone() {
  (window.matchMedia as unknown as ReturnType<typeof vi.fn>).mockImplementation((media: string) => ({
    matches: media.includes('max-width: 575'),
    media,
    onchange: null,
    addListener: vi.fn(),
    removeListener: vi.fn(),
    addEventListener: vi.fn(),
    removeEventListener: vi.fn(),
    dispatchEvent: vi.fn(),
  }));
}

beforeEach(() => {
  vi.clearAllMocks();
  mockApi.apiFetch.mockReset();
  setUrl();
});

// The URL, the API query and the chips come from one pure module.

test('the URL query is the single source of the filters and round-trips', () => {
  const filters = parseRunFilters('?q=order&agent=a1&user=u1&state=Failed,Running,Bogus&period=7d&provider=openrouter&model=m&hideDelegated=1&sort=duration_desc&session=s1');
  expect(filters).toMatchObject({
    q: 'order', agentId: 'a1', userId: 'u1', states: ['Failed', 'Running'], period: '7d',
    provider: 'openrouter', model: 'm', hideDelegated: true, sort: 'duration_desc', sessionId: 's1',
  });
  expect(parseRunFilters(`?${serializeRunFilters(filters)}`)).toEqual(filters);
  expect(serializeRunFilters(parseRunFilters(''))).toBe('');
});

test('the API query carries the filters, the cursor and the count only where asked', () => {
  const filters = parseRunFilters('?q=order&state=Failed,Completed&hideDelegated=1&session=s1&agent=a1');
  const first = buildRunsQuery(filters, { limit: 50, count: 'estimate' });
  expect(first.get('q')).toBe('order');
  expect(first.getAll('state')).toEqual(['Failed', 'Completed']);
  expect(first.get('includeChildren')).toBe('false');
  expect(first.get('sessionId')).toBe('s1');
  expect(first.get('agentId')).toBe('a1');
  expect(first.get('count')).toBe('estimate');
  expect(first.has('offset')).toBe(false);
  const next = buildRunsQuery(filters, { limit: 50, cursor: 'v1.abc' });
  expect(next.get('cursor')).toBe('v1.abc');
  expect(next.has('count')).toBe(false);
  // One character is not a search: the API would answer 400.
  expect(buildRunsQuery(parseRunFilters('?q=a'), { limit: 50 }).has('q')).toBe(false);
});

test('a custom range includes its last day and a preset is relative to now', () => {
  const custom = buildRunsQuery(parseRunFilters('?period=custom&from=2026-11-01&to=2026-11-02'), { limit: 10 });
  const from = new Date(custom.get('from') as string).getTime();
  const to = new Date(custom.get('to') as string).getTime();
  expect(to - from).toBeGreaterThanOrEqual(47 * 3600 * 1000);
  const now = new Date('2026-11-26T12:00:00Z');
  const preset = buildRunsQuery(parseRunFilters('?period=24h'), { limit: 10, now });
  expect(preset.get('from')).toBe('2026-11-25T12:00:00.000Z');
  expect(preset.has('to')).toBe(false);
});

test('every active filter is a chip with a readable name, never an id', () => {
  const chips = buildRunFilterChips(
    parseRunFilters(`?agent=${AGENT_ID}&state=Failed,WaitingForApproval&period=30d&hideDelegated=1`),
    { agent: 'Billing agent' },
  );
  expect(chips.map((chip) => chip.label)).toEqual([
    'Agent: Billing agent', 'State: Failed', 'State: Awaiting approval', 'Period: Last 30 days', 'Delegated runs hidden',
  ]);
  expect(buildRunFilterChips(parseRunFilters(`?agent=${AGENT_ID}`)).map((chip) => chip.label)).toEqual(['Agent: unknown agent']);
});

test('durations read short', () => {
  expect([12, 3400, 125000, null].map((value) => formatRunDuration(value as number | null)))
    .toEqual(['12 ms', '3.4 s', '2 min 5 s', '']);
});

// The screen.

test('loads recent runs with the new row fields and opens their trace and chat', async () => {
  serve({
    runs: () => ({
      items: [run({
        state: 'WaitingForApproval',
        sessionId: 'sess-9',
        childCount: 2,
        hasApproval: true,
        cost: { amount: 0.00001725, currency: 'USD', estimated: false },
      })],
      hasMore: false,
      nextCursor: null,
    }),
  });
  const onOpenRun = vi.fn();
  const onOpenSession = vi.fn();

  render(<RunHistoryPage onOpenRun={onOpenRun} onOpenSession={onOpenSession} />);

  expect(await screen.findByText('Where is my order 4711?')).toBeInTheDocument();
  expect(screen.getByText('Billing agent')).toBeInTheDocument();
  expect(screen.getByText('Awaiting approval')).toBeInTheDocument();
  expect(screen.getByText('2 delegated runs')).toBeInTheDocument();
  expect(screen.getByText('Approval')).toBeInTheDocument();
  expect(screen.getByText('$0.00001725')).toBeInTheDocument();
  expect(screen.getByText('12 s')).toBeInTheDocument();
  // The exact time is in the machine-readable attribute that the tooltip repeats.
  expect(document.querySelector('time')).toHaveAttribute('dateTime', '2026-11-20T12:00:00Z');

  // "View trace" is the one inline action, icon-only (the name is the tooltip and the accessible name: a text button was 18 px wider than the actions column); "Open chat" is in the row menu.
  const viewTrace = screen.getByRole('button', { name: /view trace billing agent run/i });
  expect(viewTrace).toHaveAttribute('title', 'View trace Billing agent run');
  expect(viewTrace.textContent).toBe('');
  expect(viewTrace.querySelector('.anticon')).not.toBeNull();
  fireEvent.click(screen.getByRole('button', { name: /view trace billing agent run/i }));
  expect(onOpenRun).toHaveBeenCalledWith('run-1');
  fireEvent.click(screen.getByRole('button', { name: /more actions for billing agent run/i }));
  fireEvent.click(await screen.findByRole('menuitem', { name: /open chat/i }));
  expect(onOpenSession).toHaveBeenCalledWith('sess-9');
  const first = listCalls()[0];
  expect(first.searchParams.get('limit')).toBe('50');
  expect(first.searchParams.get('count')).toBe('estimate');
  expect(first.searchParams.has('offset')).toBe(false);
});

test('the columns have fixed widths so a state tag and an agent name never wrap', async () => {
  // The State column holds "Awaiting approval" (the longest label) on one line, with room for the tag padding.
  expect(RUN_COLUMN_WIDTHS.state).toBeGreaterThanOrEqual(140);
  for (const key of ['agent', 'state', 'created', 'duration', 'cost', 'actions']) {
    expect(RUN_COLUMN_WIDTHS[key], key).toBeGreaterThanOrEqual(100);
  }
  // Duration holds "59 min 59 s" (the longest short form below an hour) on one line next to the cell padding: it was clipped at 100.
  expect(RUN_COLUMN_WIDTHS.duration).toBeGreaterThanOrEqual(130);
  // Message is the one flexible column.
  expect(RUN_COLUMN_WIDTHS.summary).toBeUndefined();
  expect(runTableMinWidth(false)).toBe(RUN_MESSAGE_MIN_WIDTH + 180 + 140 + 112 + 132 + 116 + 112);
  expect(runTableMinWidth(true)).toBe(runTableMinWidth(false) + RUN_COLUMN_WIDTHS.owner!);
  // The content area of a 1440 px window with the sidebar open is 1128 px: the admin table (the wider one) fits, so Cost is not scrolled under the sticky actions column.
  expect(runTableMinWidth(true)).toBeLessThanOrEqual(1128);
  // The actions column holds two icon-only 24 px buttons, the 4 px gap and the 2 x 16 px cell padding.
  expect(RUN_COLUMN_WIDTHS.actions!).toBeGreaterThanOrEqual(24 * 2 + 4 + 32);

  serve({
    runs: () => ({
      items: [run({ state: 'Completed', agent: { id: AGENT_ID, name: 'A very long agent name that does not fit in its column at all', shortId: '3f2a9c1d' } })],
      hasMore: false,
      nextCursor: null,
    }),
  });
  render(<RunHistoryPage onOpenRun={() => undefined} />);
  await screen.findByText('Where is my order 4711?');
  const table = screen.getByTestId('run-history-table');

  // Every fixed column is declared to the table, in the order of the headers.
  const widths = Array.from(table.querySelectorAll('colgroup col')).map((col) => (col as HTMLElement).style.width);
  expect(widths).toContain(`${RUN_COLUMN_WIDTHS.cost}px`);
  expect(widths).toContain(`${RUN_COLUMN_WIDTHS.agent}px`);
  // The State cell never wraps.
  const stateCell = screen.getByText('Completed').closest('td') as HTMLElement;
  expect(stateCell).toHaveClass('run-history-nowrap');
  // The agent name is one line cut with an ellipsis; the full name is the tooltip.
  const name = screen.getByText('A very long agent name that does not fit in its column at all');
  expect(name.closest('.run-history-ellipsis')).not.toBeNull();
  expect(name.closest('td')).toHaveClass('ant-table-cell-ellipsis');
});

test('Load more pages with nextCursor, appends the rows and never repeats page one', async () => {
  serve({
    runs: (url) => url.searchParams.get('cursor') === 'v1.next'
      ? { items: [run({ runId: 'run-2', summary: 'Second page' })], hasMore: false, nextCursor: null }
      : { items: [run({ runId: 'run-1', summary: 'First page' })], hasMore: true, nextCursor: 'v1.next', count: { value: 2, capped: false, approximate: false } },
  });

  render(<RunHistoryPage onOpenRun={() => undefined} />);
  expect(await screen.findByText('First page')).toBeInTheDocument();
  expect(screen.getByTestId('run-history-count')).toHaveTextContent('1 run shown of 2 matching');
  expect(screen.queryByRole('button', { name: 'Next' })).not.toBeInTheDocument();

  fireEvent.click(screen.getByRole('button', { name: 'Load more' }));

  expect(await screen.findByText('Second page')).toBeInTheDocument();
  expect(screen.getByText('First page')).toBeInTheDocument();
  const calls = listCalls();
  expect(calls[calls.length - 1].searchParams.get('cursor')).toBe('v1.next');
  expect(calls[calls.length - 1].searchParams.has('count')).toBe(false);
  expect(screen.queryByRole('button', { name: 'Load more' })).not.toBeInTheDocument();
});

test('the count line flags an approximate count', async () => {
  serve({
    runs: () => ({ items: [run()], hasMore: false, nextCursor: null, count: { value: 12300, capped: false, approximate: true } }),
  });
  render(<RunHistoryPage onOpenRun={() => undefined} />);
  const count = await screen.findByTestId('run-history-count');
  await waitFor(() => expect(count).toHaveTextContent(/about 12,300 matching/));
  expect(count).toHaveAttribute('aria-live', 'polite');
});

test('restores the filters from the URL, shows chips and removes one chip at a time', async () => {
  setUrl(`?state=Failed,Completed&agent=${AGENT_ID}&hideDelegated=1`);
  serve({
    runs: () => ({ items: [run()], hasMore: false, nextCursor: null }),
    agents: [{ id: AGENT_ID, name: 'Billing agent' }],
  });

  render(<RunHistoryPage onOpenRun={() => undefined} />);
  await screen.findByText('Where is my order 4711?');
  const first = listCalls()[0];
  expect(first.searchParams.getAll('state')).toEqual(['Failed', 'Completed']);
  expect(first.searchParams.get('agentId')).toBe(AGENT_ID);
  expect(first.searchParams.get('includeChildren')).toBe('false');

  // The agent and the state show their value in the filter row, so no chip repeats them; what the row cannot show keeps a chip.
  const chips = screen.getByRole('group', { name: 'Active filters' });
  expect(within(chips).queryByRole('button', { name: /Remove filter State/ })).not.toBeInTheDocument();
  expect(within(chips).queryByRole('button', { name: /Remove filter Agent/ })).not.toBeInTheDocument();

  fireEvent.click(within(chips).getByRole('button', { name: 'Remove filter Delegated runs hidden' }));
  await waitFor(() => expect(window.location.search).not.toContain('hideDelegated'));
  expect(window.location.search).toContain('state=Failed');
  await waitFor(() => expect(listCalls().at(-1)!.searchParams.has('includeChildren')).toBe(false));
});

test('Clear filters resets every filter and the address', async () => {
  setUrl('?state=Failed&q=order&period=7d');
  serve({ runs: () => ({ items: [run()], hasMore: false, nextCursor: null }) });

  render(<RunHistoryPage onOpenRun={() => undefined} />);
  await screen.findByText('Where is my order 4711?');
  expect(screen.getByRole('searchbox', { name: 'Search runs' })).toHaveValue('order');

  fireEvent.click(screen.getAllByRole('button', { name: 'Clear filters' })[0]);

  await waitFor(() => expect(window.location.search).toBe(''));
  expect(screen.getByRole('searchbox', { name: 'Search runs' })).toHaveValue('');
  expect(screen.queryByRole('group', { name: 'Active filters' })).not.toBeInTheDocument();
  await waitFor(() => {
    const last = listCalls().at(-1)!;
    expect(last.searchParams.has('state')).toBe(false);
    expect(last.searchParams.has('q')).toBe(false);
  });
});

test('the search box has the placeholder about the first words and sends the text after a pause', async () => {
  serve({ runs: () => ({ items: [run()], hasMore: false, nextCursor: null }) });
  render(<RunHistoryPage onOpenRun={() => undefined} />);
  await screen.findByText('Where is my order 4711?');

  const box = screen.getByRole('searchbox', { name: 'Search runs' });
  expect(box).toHaveAttribute('placeholder', 'Search the first words of the message');
  fireEvent.change(box, { target: { value: 'a' } });
  fireEvent.change(box, { target: { value: 'order' } });

  await waitFor(() => expect(listCalls().at(-1)!.searchParams.get('q')).toBe('order'));
  expect(window.location.search).toContain('q=order');
});

test('a deleted agent is muted with (deleted) and an unknown agent never shows a raw id', async () => {
  serve({
    runs: () => ({
      items: [
        run({ runId: 'r-del', agent: { id: AGENT_ID, name: 'Old helper', deleted: true, shortId: '3f2a9c1d' } }),
        run({ runId: 'r-unknown', agent: { id: GONE_ID, name: null, deleted: true, shortId: '9b8c7d6e' } }),
      ],
      hasMore: false,
      nextCursor: null,
    }),
  });
  render(<RunHistoryPage onOpenRun={() => undefined} />);

  const deleted = await screen.findByText(/Old helper \(deleted\)/);
  expect(deleted).toHaveClass('run-history-muted');
  const unknown = screen.getByText('Unknown agent');
  expect(unknown).toHaveClass('run-history-muted');
  expect(document.body.textContent).not.toContain(GONE_ID);
  expect(document.body.textContent).not.toContain(AGENT_ID);
});

test('a delegated run carries a badge and a link to its parent', async () => {
  serve({
    runs: () => ({
      items: [run({ runId: 'child', isDelegated: true, parentRunId: 'parent-run', rootRunId: 'parent-run' })],
      hasMore: false,
      nextCursor: null,
    }),
  });
  const onOpenRun = vi.fn();
  render(<RunHistoryPage onOpenRun={onOpenRun} />);

  expect(await screen.findByText('Delegated')).toBeInTheDocument();
  fireEvent.click(screen.getByRole('button', { name: 'Open parent run' }));
  expect(onOpenRun).toHaveBeenCalledWith('parent-run');
  expect(onOpenRun).not.toHaveBeenCalledWith('child');
});

test('Hide delegated runs is off by default and asks the API for top-level runs when on', async () => {
  serve({ runs: () => ({ items: [run()], hasMore: false, nextCursor: null }) });
  render(<RunHistoryPage onOpenRun={() => undefined} />);
  await screen.findByText('Where is my order 4711?');
  expect(listCalls()[0].searchParams.has('includeChildren')).toBe(false);

  // The switch lives behind "More filters", and is named by its own text.
  fireEvent.click(screen.getByRole('button', { name: /more filters/i }));
  const toggle = screen.getByRole('switch', { name: 'Hide delegated runs' });
  expect(toggle).not.toBeChecked();
  fireEvent.click(toggle);

  await waitFor(() => expect(listCalls().at(-1)!.searchParams.get('includeChildren')).toBe('false'));
  expect(window.location.search).toContain('hideDelegated=1');
});

test('shows the empty state of a tenant without runs', async () => {
  serve({ runs: () => ({ items: [], hasMore: false, nextCursor: null }) });
  render(<RunHistoryPage onOpenRun={() => undefined} />);
  expect(await screen.findByText('No runs yet')).toBeInTheDocument();
  expect(screen.getByText('Runs you start will appear here.')).toBeInTheDocument();
  expect(screen.queryByRole('button', { name: 'Clear filters' })).not.toBeInTheDocument();
});

test('shows "no run matches" with a Clear filters button when filters match nothing', async () => {
  setUrl('?state=Failed');
  serve({
    runs: (url) => url.searchParams.has('state')
      ? { items: [], hasMore: false, nextCursor: null }
      : { items: [run()], hasMore: false, nextCursor: null },
  });
  render(<RunHistoryPage onOpenRun={() => undefined} />);
  expect(await screen.findByText('No run matches these filters')).toBeInTheDocument();

  const buttons = screen.getAllByRole('button', { name: 'Clear filters' });
  fireEvent.click(buttons[buttons.length - 1]);
  expect(await screen.findByText('Where is my order 4711?')).toBeInTheDocument();
});

test('says so when the chosen agent is no longer one of the choices', async () => {
  setUrl(`?agent=${GONE_ID}`);
  serve({
    runs: () => ({ items: [], hasMore: false, nextCursor: null }),
    adminFilters: { agents: [{ id: AGENT_ID, name: 'Billing agent', deleted: false, runs: 3 }], users: [], truncated: false },
  });
  render(<RunHistoryPage scope="all" onOpenRun={() => undefined} />);
  expect(await screen.findByText('This agent is no longer in the list')).toBeInTheDocument();
  expect(screen.getAllByRole('button', { name: 'Clear filters' }).length).toBeGreaterThan(0);
});

test('offers a retry when run history cannot be loaded', async () => {
  let calls = 0;
  serve({
    runs: () => (++calls === 1 ? new Error('Could not load the run history.') : { items: [], hasMore: false, nextCursor: null }),
  });
  render(<RunHistoryPage onOpenRun={() => undefined} />);
  expect(await screen.findByRole('alert')).toHaveTextContent('Could not load the run history.');
  fireEvent.click(screen.getByRole('button', { name: /retry/i }));
  expect(await screen.findByText('No runs yet')).toBeInTheDocument();
});

test('the administrator view reads /api/admin/runs, shows the owner and the User filter', async () => {
  serve({
    runs: () => ({ items: [run({ owner: { id: 'u-2', name: 'Bruno Lima', deleted: false } })], hasMore: false, nextCursor: null }),
    adminFilters: {
      agents: [{ id: AGENT_ID, name: 'Billing agent', deleted: false, runs: 3 }],
      users: [{ id: 'u-2', name: 'Bruno Lima', deleted: false, runs: 3 }],
    },
  });
  render(<RunHistoryPage scope="all" onOpenRun={() => undefined} />);

  expect(await screen.findByText('Bruno Lima')).toBeInTheDocument();
  expect(screen.getByRole('columnheader', { name: 'User' })).toBeInTheDocument();
  fireEvent.click(screen.getByRole('button', { name: /more filters/i }));
  expect(screen.getByRole('combobox', { name: 'User' })).toBeInTheDocument();
  expect(listCalls()[0].pathname).toBe('/api/admin/runs');
  expect(mockApi.apiFetch.mock.calls.some(([input]) => String(input).startsWith('/api/admin/runs/filters'))).toBe(true);
});

test('a member does not get the User filter or an owner column', async () => {
  serve({ runs: () => ({ items: [run()], hasMore: false, nextCursor: null }) });
  render(<RunHistoryPage onOpenRun={() => undefined} />);
  await screen.findByText('Where is my order 4711?');
  expect(screen.queryByRole('combobox', { name: 'User' })).not.toBeInTheDocument();
  expect(screen.queryByRole('columnheader', { name: 'User' })).not.toBeInTheDocument();
  expect(listCalls()[0].pathname).toBe('/api/lari/runs');
});

test('the filter controls are labelled', async () => {
  serve({ runs: () => ({ items: [run()], hasMore: false, nextCursor: null }) });
  render(<RunHistoryPage onOpenRun={() => undefined} />);
  await screen.findByText('Where is my order 4711?');
  for (const name of ['Agent', 'State', 'Period', 'Sort runs']) {
    expect(screen.getByRole('combobox', { name })).toBeInTheDocument();
  }
  // The model sits behind "More filters"; the row stays one line.
  expect(screen.queryByRole('combobox', { name: 'Provider and model' })).not.toBeInTheDocument();
  fireEvent.click(screen.getByRole('button', { name: /more filters/i }));
  expect(screen.getByRole('combobox', { name: 'Provider and model' })).toBeInTheDocument();
  expect(screen.getByRole('searchbox', { name: 'Search runs' })).toBeInTheDocument();
});

test('on a phone the rows are cards and the filters sit in a drawer', async () => {
  mockPhone();
  setUrl('?state=Failed');
  serve({ runs: () => ({ items: [run()], hasMore: false, nextCursor: null }) });
  const { container } = render(<RunHistoryPage onOpenRun={() => undefined} />);
  await screen.findByText('Where is my order 4711?');

  expect(container.querySelector('.lari-table-cards')).not.toBeNull();
  expect(container.querySelector('table')).toBeNull();
  // The filter controls are not on the page until the drawer opens.
  expect(screen.queryByRole('searchbox', { name: 'Search runs' })).not.toBeInTheDocument();
  fireEvent.click(screen.getByRole('button', { name: /Filters$/ }));
  expect(await screen.findByRole('searchbox', { name: 'Search runs' })).toBeInTheDocument();
  // The chips stay visible outside the drawer.
  expect(screen.getByRole('button', { name: 'Remove filter State: Failed' })).toBeInTheDocument();
  await act(async () => undefined);
});
