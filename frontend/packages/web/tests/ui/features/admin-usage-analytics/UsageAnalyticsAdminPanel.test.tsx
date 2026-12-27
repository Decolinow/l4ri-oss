import React from 'react';
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import dayjs from 'dayjs';
import userEvent from '@testing-library/user-event';
import { describe, it, afterEach, expect, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import UsageAnalyticsAdminPanel from '../../../../dist/features/admin-usage-analytics/UsageAnalyticsAdminPanel.js';

function jsonResponse(body: unknown, ok = true) {
  return {
    ok,
    json: async () => body,
  } as Response;
}

const defaultReport = {
  since: '2026-06-01T00:00:00Z',
  until: '2026-07-01T00:00:00Z',
  sessionCount: 12,
  totalTokens: 34567,
  totalCost: 4.5,
  currency: 'USD',
  dailyBuckets: [
    { date: '2026-06-01', sessionCount: 2, totalTokens: 1000, totalCost: 0.5 },
    { date: '2026-06-02', sessionCount: 3, totalTokens: 2000, totalCost: 1.0 },
  ],
  byAgent: [
    { agentId: 'agent-1', agentName: 'Support Bot', deleted: false, sessionCount: 8, totalTokens: 20000, totalCost: 3.0 },
  ],
  byUser: [
    { userId: 'user-1', sessionCount: 8, totalTokens: 20000, totalCost: 3.0 },
  ],
  byModel: [
    { provider: 'openrouter', modelId: 'gpt-4o', totalTokens: 30000, totalCost: 4.0 },
  ],
  embeddingByPurpose: [
    { purpose: 'RagIngest', tokens: 1000, cost: 0.05 },
  ],
};

function mockReport(report: unknown) {
  global.fetch = vi.fn(async (input: RequestInfo | URL) => {
    const url = typeof input === 'string' ? input : input.toString();
    if (url.includes('/api/auth/status')) {
      return jsonResponse({
        requiresBootstrap: false,
        registrationEnabled: false,
        passwordRegistrationEnabled: true,
        googleAuthenticationEnabled: false,
        gitHubAuthenticationEnabled: false,
        googleConfigured: false,
        gitHubConfigured: false,
      });
    }
    if (url.includes('/api/admin/analytics/usage')) return jsonResponse(report);
    throw new Error(`Unexpected fetch call: ${url}`);
  }) as unknown as typeof fetch;
}

describe('UsageAnalyticsAdminPanel', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
  });

  it('shows the share of each agent prompt that was read from the cache', async () => {
    mockReport({
      ...defaultReport,
      byAgent: [
        { agentId: 'agent-1', agentName: 'Support Bot', deleted: false, sessionCount: 8, totalTokens: 20000, totalCost: 3.0, cacheReadTokens: 300, promptTokens: 500 },
      ],
    });
    render(
      <AuthProvider>
        <UsageAnalyticsAdminPanel onError={() => undefined} />
      </AuthProvider>
    );

    const byAgentCard = (await screen.findByText('By agent')).closest('.ant-card') as HTMLElement;
    expect(within(byAgentCard).getByText('Prompt from cache')).toBeTruthy();
    expect(within(byAgentCard).getByText('60%')).toBeTruthy();
  });

  it('names every agent: the current name, a deleted agent muted with its snapshot name, an unknown one by its short id, never a raw guid', async () => {
    const ghost = '3f2a9c1d-5b7e-4f10-8a2c-9d4e6b1a7c30';
    const gone = '8c4e1b7a-2d9f-4a63-b5e0-1f7a3c9d2e48';
    mockReport({
      ...defaultReport,
      byAgent: [
        { agentId: 'agent-1', agentName: 'Support Bot', deleted: false, sessionCount: 8, totalTokens: 20000, totalCost: 3.0 },
        { agentId: gone, agentName: 'lari-sample-hooks', deleted: true, sessionCount: 0, totalTokens: 500, totalCost: 0.1 },
        { agentId: ghost, agentName: null, deleted: true, sessionCount: 0, totalTokens: 90, totalCost: 0.01 },
        { agentId: null, agentName: null, deleted: false, sessionCount: 0, totalTokens: 10, totalCost: 0 },
      ],
    });
    render(
      <AuthProvider>
        <UsageAnalyticsAdminPanel onError={() => undefined} />
      </AuthProvider>
    );

    const byAgentCard = (await screen.findByText('By agent')).closest('.ant-card') as HTMLElement;
    const live = within(byAgentCard).getByText('Support Bot');
    expect(live.getAttribute('data-deleted')).toBeNull();
    expect(live.textContent).not.toContain('(deleted)');
    const deleted = within(byAgentCard).getByText(/lari-sample-hooks/);
    expect(deleted.textContent).toBe('lari-sample-hooks (deleted)');
    expect(deleted.getAttribute('data-deleted')).toBe('true');
    expect(deleted.className).toContain('usage-agent--deleted');
    expect(screen.getByText(/unknown agent 3f2a9c1d/).textContent).toBe('unknown agent 3f2a9c1d (deleted)');
    expect(screen.getByText('Work outside any agent')).toBeInTheDocument();
    // No raw guid is ever the visible label.
    expect(document.body.textContent).not.toContain(ghost);
    expect(document.body.textContent).not.toContain(gone);

    // The full id stays available in the tooltip.
    await userEvent.hover(deleted);
    expect(await screen.findByText(`Agent id ${gone}`)).toBeInTheDocument();
  });

  it('a fresh tenant (every agent exists, nothing was deleted) shows no "(deleted)" label anywhere, and an empty report shows none either', async () => {
    mockReport({
      ...defaultReport,
      byAgent: [
        { agentId: 'agent-1', agentName: 'Order Desk', deleted: false, sessionCount: 3, totalTokens: 9000, totalCost: 0.4 },
        { agentId: 'agent-2', agentName: 'Contract Extractor', deleted: false, sessionCount: 1, totalTokens: 2000, totalCost: 0.1 },
      ],
    });
    const first = render(
      <AuthProvider>
        <UsageAnalyticsAdminPanel onError={() => undefined} />
      </AuthProvider>
    );
    await screen.findByText('By agent');
    expect(screen.getAllByText('Order Desk').length).toBeGreaterThan(0);
    expect(screen.getByText('Contract Extractor')).toBeInTheDocument();
    expect(document.body.textContent).not.toContain('(deleted)');
    expect(document.querySelector('.usage-agent--deleted')).toBeNull();
    first.unmount();

    mockReport({ ...defaultReport, byAgent: [], byExecution: [] });
    render(
      <AuthProvider>
        <UsageAnalyticsAdminPanel onError={() => undefined} />
      </AuthProvider>
    );
    await screen.findAllByText(/Usage analytics|By agent|No usage/i);
    expect(document.body.textContent).not.toContain('(deleted)');
  });

  it('shows the agent name of an execution row from the report and mutes a deleted agent', async () => {
    mockReport({
      ...defaultReport,
      byExecution: [
        { executor: 'lari', provider: 'openrouter', model: 'gpt-4o', agentId: '8c4e1b7a-2d9f-4a63-b5e0-1f7a3c9d2e48', agentName: 'lari-sample-skills', deleted: true, records: 2, tokens: 90, cost: 0.2, unpricedRecords: 0 },
      ],
    });
    render(
      <AuthProvider>
        <UsageAnalyticsAdminPanel onError={() => undefined} />
      </AuthProvider>
    );

    const row = (await screen.findByText('Executions')).closest('.ant-card, section, div') as HTMLElement;
    // At a narrow container the Agent column sits in the row detail; at the 1280 px default it is a column. Open any detail either way.
    await screen.findByText('Executions');
    screen.queryAllByRole('button', { name: /show details/i }).forEach((button) => fireEvent.click(button));
    const cell = await screen.findByText('lari-sample-skills (deleted)');
    expect(cell.getAttribute('data-deleted')).toBe('true');
    expect(row).toBeTruthy();
  });

  it('warns only when the ledger scan was truncated', async () => {
    mockReport({ ...defaultReport, ledgerTruncated: true });
    const first = render(
      <AuthProvider>
        <UsageAnalyticsAdminPanel onError={() => undefined} />
      </AuthProvider>
    );
    expect(await screen.findByText(/ledger scan stopped at its row limit/i)).toBeInTheDocument();
    first.unmount();

    mockReport({ ...defaultReport, ledgerTruncated: false });
    render(
      <AuthProvider>
        <UsageAnalyticsAdminPanel onError={() => undefined} />
      </AuthProvider>
    );
    expect(await screen.findByText('Aggregated usage and cost')).toBeInTheDocument();
    expect(screen.queryByText(/ledger scan stopped at its row limit/i)).toBeNull();
  });

  it('shows generation usage by model with its billed units and counts unpriced calls instead of costing them', async () => {
    mockReport({
      ...defaultReport,
      byGeneration: [
        { kind: 'image', unit: 'per_image', provider: 'runway-media', modelId: 'bria_fibo_1_5', units: 4, cost: 0.2, records: 2, unpricedRecords: 0, currency: 'USD' },
        { kind: 'speech', unit: 'per_1k_characters', provider: 'elevenlabs-media', modelId: 'eleven_flash_v2_5', units: 2.5, cost: 0.1, records: 1, unpricedRecords: 0, currency: 'USD' },
        { kind: 'video', unit: null, provider: 'acme', modelId: 'clip-x', units: 0, cost: 0, records: 0, unpricedRecords: 3, currency: 'USD' },
      ],
    });
    render(
      <AuthProvider>
        <UsageAnalyticsAdminPanel onError={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByText('Generation by model')).toBeInTheDocument();
    expect(screen.getByText('bria_fibo_1_5')).toBeInTheDocument();
    expect(screen.getByText('4 images')).toBeInTheDocument();
    expect(screen.getByText(/2\.5 × 1K characters/)).toBeInTheDocument();
    const unpricedRow = screen.getByText('clip-x').closest('tr') as HTMLElement;
    expect(unpricedRow).toHaveTextContent('3');
    expect(unpricedRow).not.toHaveTextContent('$');
  });

  it('keeps small token-priced generation quantities visible and rows of two currencies apart', async () => {
    mockReport({
      ...defaultReport,
      byGeneration: [
        { kind: 'image', unit: 'per_1m_input_tokens', provider: 'p', modelId: 'tiny', units: 0.0005, cost: 0.001, records: 1, unpricedRecords: 0, currency: 'USD' },
        { kind: 'image', unit: 'per_1m_input_tokens', provider: 'p', modelId: 'big', units: 2.5, cost: 1, records: 1, unpricedRecords: 0, currency: 'USD' },
        { kind: 'image', unit: 'per_image', provider: 'q', modelId: 'same', units: 1, cost: 1, records: 1, unpricedRecords: 0, currency: 'USD' },
        { kind: 'image', unit: 'per_image', provider: 'q', modelId: 'same', units: 2, cost: 2, records: 1, unpricedRecords: 0, currency: 'EUR' },
      ],
    });
    render(
      <AuthProvider>
        <UsageAnalyticsAdminPanel onError={() => undefined} />
      </AuthProvider>
    );

    await screen.findByText('Generation by model');
    expect(screen.getByText('500 tokens')).toBeInTheDocument();
    expect(screen.getByText(/2\.5 × 1M tokens/)).toBeInTheDocument();
    expect(screen.getAllByText('same')).toHaveLength(2);
  });

  it('shows the embedding and supporting-call usage per user, per model and in the summary, marking estimated and unattributed usage', async () => {
    mockReport({
      ...defaultReport,
      totalTokens: 3_020_000,
      totalCost: 34,
      supporting: { tokens: 3_000_000, cost: 30, calls: 5, estimatedCalls: 2, unpricedCalls: 1 },
      byUser: [
        { userId: 'uploader-1', sessionCount: 0, totalTokens: 2_000_000, totalCost: 20, supporting: { tokens: 2_000_000, cost: 20, calls: 3, estimatedCalls: 2, unpricedCalls: 0 } },
        { userId: 'user-1', sessionCount: 8, totalTokens: 20_000, totalCost: 4, supporting: { tokens: 0, cost: 0, calls: 0, estimatedCalls: 0, unpricedCalls: 0 } },
        { userId: null, sessionCount: 0, totalTokens: 1_000_000, totalCost: 10, supporting: { tokens: 1_000_000, cost: 10, calls: 2, estimatedCalls: 0, unpricedCalls: 1 } },
      ],
      byModel: [
        { provider: 'openrouter', modelId: 'gpt-4o', totalTokens: 20_000, totalCost: 4 },
        { provider: 'openai', modelId: 'text-embedding-3-small', totalTokens: 3_000_000, totalCost: 30, supporting: { tokens: 3_000_000, cost: 30, calls: 5, estimatedCalls: 2, unpricedCalls: 0 } },
      ],
    });
    render(
      <AuthProvider>
        <UsageAnalyticsAdminPanel onError={() => undefined} />
      </AuthProvider>
    );

    // The totals tile and the summary line carry the supporting usage.
    expect(await screen.findByText('3,020,000')).toBeInTheDocument();
    const summary = await screen.findByTestId('supporting-summary');
    expect(summary).toHaveTextContent('3,000,000 tokens');
    expect(summary).toHaveTextContent('5 embedding and supporting calls');
    expect(summary).toHaveTextContent('2 with estimated tokens');
    expect(screen.getByText('1 model call in this period has no known cost, so the real total is a little higher.')).toBeInTheDocument();

    // Usage tab: the user that uploaded a document has tokens although they have no session; usage without a user stays visible.
    const uploaderRow = screen.getByText('uploader-1').closest('tr') as HTMLElement;
    expect(uploaderRow).toHaveTextContent('2,000,000 (2 estimated)');
    const unattributedRow = screen.getByText('Unattributed (no user)').closest('tr') as HTMLElement;
    expect(unattributedRow).toHaveTextContent('1,000,000');
    expect(screen.getByText('user-1').closest('tr')).toHaveTextContent('—');
    // The same table shows the supporting cost and flags the calls with no price.
    expect(unattributedRow).toHaveTextContent('US$ 10.00 (+ 1 unpriced)');

    // Costs tab: by model has the embedding model.
    const embeddingRow = screen.getByText('text-embedding-3-small').closest('tr') as HTMLElement;
    expect(embeddingRow).toHaveTextContent('openai');
    expect(embeddingRow).toHaveTextContent('3,000,000 (2 estimated)');
    expect(embeddingRow).toHaveTextContent('US$ 30.00');
    // A chat-only model row shows nothing for the supporting columns.
    expect(screen.getByText('gpt-4o').closest('tr')).toHaveTextContent('—');
  });

  it('shows the executions table with the executor and provider, and the share of days read from rollups', async () => {
    mockReport({
      ...defaultReport,
      unavailableCalls: 2,
      rolledDays: 28,
      rawDays: 3,
      byExecution: [
        { executor: 'claude-code', provider: 'anthropic', model: 'claude-x', agentId: 'agent-1', agentName: 'Support Bot', deleted: false, records: 7, tokens: 4200, cost: 1.25, unpricedRecords: 1, unavailableRecords: 1 },
        { executor: 'lari', provider: null, model: null, agentId: null, records: 3, tokens: 90, cost: 0, unpricedRecords: 3, unavailableRecords: 1 },
      ],
    });
    render(
      <AuthProvider>
        <UsageAnalyticsAdminPanel onError={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByText('Executions')).toBeInTheDocument();
    screen.queryAllByRole('button', { name: /show details/i }).forEach((button) => fireEvent.click(button));
    const cli = screen.getByText('claude-code').closest('tr') as HTMLElement;
    expect(cli).toHaveTextContent('anthropic');
    expect(cli).toHaveTextContent('claude-x');
    expect(cli).toHaveTextContent('7');
    expect(cli).toHaveTextContent('US$ 1.25');
    expect(screen.getByText('lari').closest('tr')).toBeInTheDocument();
    expect(screen.getByText('Work outside any agent')).toBeInTheDocument();
    expect(screen.getByTestId('usage-source')).toHaveTextContent('28 days from daily rollups, 3 from the raw rows');
    expect(screen.getByTestId('unavailable-summary')).toHaveTextContent('2 model calls in this period reported no usage');
  });

  it('hides the executions table and the source line for a server that sends neither', async () => {
    mockReport(defaultReport);
    render(
      <AuthProvider>
        <UsageAnalyticsAdminPanel onError={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByText('Aggregated usage and cost')).toBeInTheDocument();
    expect(screen.queryByText('Executions')).toBeNull();
    expect(screen.queryByTestId('usage-source')).toBeNull();
    expect(screen.queryByTestId('unavailable-summary')).toBeNull();
  });

  it('still renders a report from a server that sends no supporting usage', async () => {
    mockReport(defaultReport);
    render(
      <AuthProvider>
        <UsageAnalyticsAdminPanel onError={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByText('user-1')).toBeInTheDocument();
    expect(screen.queryByTestId('supporting-summary')).toBeNull();
  });

  it('hides the generation card when the report has no generation usage', async () => {
    mockReport(defaultReport);
    render(
      <AuthProvider>
        <UsageAnalyticsAdminPanel onError={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByText('Embeddings by purpose')).toBeInTheDocument();
    expect(screen.queryByText('Generation by model')).toBeNull();
  });

  it('loads the default report and re-fetches with an explicit date range', async () => {
    const calls: string[] = [];

    const fetchMock = vi.fn(async (input: RequestInfo | URL) => {
      const url = typeof input === 'string' ? input : input.toString();

      if (url.includes('/api/auth/status')) {
        return jsonResponse({
          requiresBootstrap: false,
          registrationEnabled: false,
          passwordRegistrationEnabled: true,
          googleAuthenticationEnabled: false,
          gitHubAuthenticationEnabled: false,
          googleConfigured: false,
          gitHubConfigured: false,
        });
      }

      if (url.includes('/api/admin/analytics/usage/rollups') || url.includes('/api/admin/analytics/usage/export')) {
        return jsonResponse({}, false);
      }

      if (url.includes('/api/admin/analytics/usage')) {
        calls.push(url);
        return jsonResponse(defaultReport);
      }

      throw new Error(`Unexpected fetch call: ${url}`);
    });
    global.fetch = fetchMock as unknown as typeof fetch;

    render(
      <AuthProvider>
        <UsageAnalyticsAdminPanel onError={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByText('Aggregated usage and cost')).toBeInTheDocument();
    expect(await screen.findByText('12')).toBeInTheDocument();
    expect(screen.getByText('34,567')).toBeInTheDocument();
    // The summary strip: spend, sessions, tokens and the top agent, each a metric card (antd Statistic).
    const tiles = Array.from(document.querySelectorAll('.usage-kpis .ant-statistic'));
    expect(tiles.map((tile) => tile.querySelector('.ant-statistic-title')?.textContent))
      .toEqual(['Spend', 'Sessions', 'Tokens', 'Top agent']);
    expect(tiles[0].querySelector('.ant-statistic-content')?.textContent).toContain('4.50');
    expect(tiles[1].querySelector('.ant-statistic-content')?.textContent).toBe('12');
    expect(tiles[2].querySelector('.ant-statistic-content')?.textContent).toBe('34,567');
    expect(screen.getAllByText('Support Bot').length).toBeGreaterThan(0);
    expect(screen.getByText('user-1')).toBeInTheDocument();

    const bars = document.querySelectorAll<SVGRectElement>('.usage-chart__bar');
    expect(bars).toHaveLength(2);
    // 0.5 and 1.0 on an axis that ends at 1.0: the second bar is twice as tall as the first.
    expect(Number(bars[1].getAttribute('height')) / Number(bars[0].getAttribute('height'))).toBeCloseTo(2, 5);

    expect(screen.getByText('By model')).toBeInTheDocument();
    expect(screen.getByText('openrouter')).toBeInTheDocument();
    expect(screen.getByText('gpt-4o')).toBeInTheDocument();
    expect(screen.getByText('30,000')).toBeInTheDocument();
    expect(screen.getByText('Embeddings by purpose')).toBeInTheDocument();
    expect(screen.getByText('RagIngest')).toBeInTheDocument();
    expect(screen.getByText('1,000')).toBeInTheDocument();

    // The screen opens on this month.
    expect(decodeURIComponent(calls[0])).toMatch(/[?&]since=\d{4}-\d{2}-01T00:00:00Z/);

    // The report's own window is shown in the range picker, not in native date inputs.
    expect(document.querySelector('input[type="date"]')).toBeNull();
    const startInput = document.querySelector('.ant-picker-range .ant-picker-input input') as HTMLInputElement;
    expect(startInput.value).toBe('2026-06-01');

    // Picking a preset applies the range immediately, with no separate apply button.
    expect(startInput).toBeInTheDocument();
    fireEvent.click(screen.getByRole('radio', { name: 'Last 7 days' }));

    const today = dayjs();
    const wanted = `since=${today.subtract(6, 'day').format('YYYY-MM-DD')}T00:00:00Z`;
    await waitFor(() => expect(calls.map((call) => decodeURIComponent(call))).toEqual(expect.arrayContaining([expect.stringContaining(wanted)])));
    const requested = calls.find((call) => decodeURIComponent(call).includes(wanted)) as string;
    expect(decodeURIComponent(requested)).toContain(`until=${today.format('YYYY-MM-DD')}T23:59:59Z`);
    expect(screen.queryByRole('button', { name: /Apply range/i })).toBeNull();
  });
});
