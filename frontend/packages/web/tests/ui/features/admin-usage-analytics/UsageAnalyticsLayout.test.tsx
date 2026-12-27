import React from 'react';
import { act, fireEvent, render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import UsageAnalyticsAdminPanel from '../../../../dist/features/admin-usage-analytics/UsageAnalyticsAdminPanel.js';
import { formatUsageCost, niceCeiling } from '../../../../dist/features/admin-usage-analytics/usageCost.js';

function jsonResponse(body: unknown, ok = true) {
  return { ok, json: async () => body } as Response;
}

const report = {
  since: '2026-06-01T00:00:00Z',
  until: '2026-06-02T00:00:00Z',
  sessionCount: 4,
  totalTokens: 1500,
  totalCost: 0.00001725,
  currency: 'USD',
  dailyBuckets: [
    { date: '2026-06-01', sessionCount: 2, totalTokens: 1000, totalCost: 0.00001 },
    { date: '2026-06-02', sessionCount: 2, totalTokens: 500, totalCost: 0.00000725 },
  ],
  byAgent: [
    { agentId: 'agent-1', agentName: 'Support Bot', deleted: false, sessionCount: 3, totalTokens: 1200, totalCost: 0.00001 },
    { agentId: 'agent-2', agentName: 'Billing Bot', deleted: false, sessionCount: 1, totalTokens: 300, totalCost: 1.5 },
  ],
  byUser: [{ userId: 'user-1', sessionCount: 4, totalTokens: 1500, totalCost: 1.50001 }],
  byModel: [],
  embeddingByPurpose: [],
};

function mockReport() {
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

describe('usage cost format', () => {
  it('has two decimals, and "< US$ 0.01" under a cent, with the exact value left to the tooltip', () => {
    expect(formatUsageCost(4.5, 'USD')).toBe('US$\u00a04.50');
    expect(formatUsageCost(0.01, 'USD')).toBe('US$\u00a00.01');
    expect(formatUsageCost(0, 'USD')).toBe('US$\u00a00.00');
    expect(formatUsageCost(0.00001725, 'USD')).toBe('< US$\u00a00.01');
    expect(formatUsageCost(0.123456789e-3, 'USD')).toBe('< US$\u00a00.01');
    expect(formatUsageCost(0.004, 'JPY')).toBe('< ¥\u00a01');
    expect(formatUsageCost(1234.5, 'USD')).toBe('US$\u00a01,234.50');
    expect(formatUsageCost(2.5, null)).toBe('2.50');
    expect(formatUsageCost(1500, 'tokens')).toBe('1,500 tokens');
    expect(formatUsageCost(0.5, 'NOT-A-CODE')).toBe('NOT-A-CODE 0.50');
  });

  it('rounds the top of a chart axis up to 1, 2 or 5 times a power of ten', () => {
    expect([0, 0.0004, 0.3, 1, 1.2, 3, 4.5, 7, 120].map(niceCeiling)).toEqual([1, 0.0005, 0.5, 1, 2, 5, 5, 10, 200]);
  });
});

describe('usage analytics layout', () => {
  const originalFetch = global.fetch;
  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
  });

  it('shows By agent and By user as real tables with right-aligned tabular numbers, a share bar and the cost per session', async () => {
    mockReport();
    render(<AuthProvider><UsageAnalyticsAdminPanel onError={() => undefined} /></AuthProvider>);
    const byAgent = (await screen.findByText('By agent')).closest('.ant-card') as HTMLElement;
    const byUser = screen.getByText('By user').closest('.ant-card') as HTMLElement;
    for (const card of [byAgent, byUser]) {
      expect(card.querySelector('table')).not.toBeNull();
      const headers = Array.from(card.querySelectorAll('thead th')).map((th) => th.textContent?.trim());
      expect(headers.slice(0, 5)).toEqual([headers[0], 'Sessions', 'Tokens', 'Cost', 'Cost per session']);
      expect(headers).toContain('Share of cost');
      // Sessions, Tokens, Cost, Cost per session and the two supporting columns are numbers.
      expect(card.querySelectorAll('thead th.lari-data-table__cell--number')).toHaveLength(6);
      expect(card.querySelectorAll('tr.lari-dt-table__row:first-child td.lari-data-table__cell--number')).toHaveLength(6);
      expect(card.querySelector('.usage-share__bar')).not.toBeNull();
      // Never the stacked cards of a narrow card.
      expect(card.querySelector('.lari-table-cards')).toBeNull();
    }
  });

  it('prints costs with two decimals, or "< US$ 0.01" when tiny, with the exact value in the tooltip', async () => {
    mockReport();
    render(<AuthProvider><UsageAnalyticsAdminPanel onError={() => undefined} /></AuthProvider>);
    await screen.findByText('By agent');

    const tile = screen.getByText('Spend').closest('.usage-kpis__tile') as HTMLElement;
    expect(tile).toHaveTextContent('< US$ 0.01');
    expect(tile.textContent).not.toMatch(/\d\.\d{4,}/);

    const byAgent = screen.getByText('By agent').closest('.ant-card') as HTMLElement;
    expect(within(byAgent).getAllByText('US$ 1.50').length).toBeGreaterThan(0);
    expect(within(byAgent).getAllByText('< US$ 0.01').length).toBeGreaterThan(0);
    await userEvent.hover(within(byAgent).getAllByText('< US$ 0.01')[0]);
    expect(await screen.findByText(/US\$ 0\.0000\d+ \(USD\)/)).toBeInTheDocument();
  });

  it('sorts the by-agent table by a column header and flips the direction on a second click', async () => {
    mockReport();
    render(<AuthProvider><UsageAnalyticsAdminPanel onError={() => undefined} /></AuthProvider>);
    const byAgent = (await screen.findByText('By agent')).closest('.ant-card') as HTMLElement;
    const names = () => Array.from(byAgent.querySelectorAll('tr.lari-dt-table__row')).map((row) => row.querySelector('td:not(.lari-dt-table__toggle-cell)')?.textContent);
    // Cost descending is the default: Billing Bot (1.5) before Support Bot (0.00001).
    expect(names()).toEqual(['Billing Bot', 'Support Bot']);
    const costHeader = within(byAgent).getByRole('columnheader', { name: /^Cost$/ });
    expect(costHeader).toHaveAttribute('aria-sort', 'descending');

    fireEvent.click(within(costHeader).getByRole('button'));
    expect(names()).toEqual(['Support Bot', 'Billing Bot']);
    expect(costHeader).toHaveAttribute('aria-sort', 'ascending');

    fireEvent.click(within(byAgent).getByRole('button', { name: 'Agent' }));
    expect(names()).toEqual(['Billing Bot', 'Support Bot']);
    expect(within(byAgent).getByRole('columnheader', { name: 'Agent' })).toHaveAttribute('aria-sort', 'ascending');
  });

  it('draws the cost per day in a fixed-size plot with a value axis, a day axis, an average line and the exact figures on hover', async () => {
    mockReport();
    render(<AuthProvider><UsageAnalyticsAdminPanel onError={() => undefined} /></AuthProvider>);
    await screen.findByText('By agent');
    const chart = screen.getByRole('figure', { name: 'Estimated cost per day' });
    const ticks = Array.from(chart.querySelectorAll('.usage-chart__tick')).map((tick) => tick.textContent);
    expect(ticks).toEqual(expect.arrayContaining(['US$\u00a00', 'US$\u00a00.000005', 'US$\u00a00.000010', 'Jun 1', 'Jun 2']));
    expect(chart.querySelectorAll('.usage-chart__bar')).toHaveLength(2);
    expect(chart.querySelector('.usage-chart__average')).not.toBeNull();
    expect(chart).toHaveTextContent('Cost per day');
    expect(chart).toHaveTextContent('< US$ 0.01 in 2 days');
    // The plot box has a fixed height from the stylesheet and nothing in the tree can scroll vertically.
    expect(chart.querySelector('.usage-chart__plot')).not.toBeNull();

    const plot = chart.querySelector('svg.usage-chart__svg') as SVGSVGElement;
    fireEvent.keyDown(plot, { key: 'ArrowRight' });
    const tooltip = within(chart).getByTestId('usage-chart-tooltip');
    expect(tooltip).toHaveTextContent('Jun 1, 2026');
    expect(tooltip).toHaveTextContent('US$ 0.00001');
    expect(tooltip).toHaveTextContent('1,000');
    fireEvent.keyDown(plot, { key: 'ArrowRight' });
    expect(within(chart).getByTestId('usage-chart-tooltip')).toHaveTextContent('Jun 2, 2026');
    fireEvent.keyDown(plot, { key: 'Escape' });
    expect(within(chart).queryByTestId('usage-chart-tooltip')).toBeNull();
  });
});
