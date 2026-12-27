import React from 'react';
import { fireEvent, render, screen, within } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { LariLocaleProvider } from '../../../../dist/design-system/theme/LariLocaleProvider.js';
import { UsageCostChart } from '../../../../dist/features/admin-usage-analytics/UsageCostChart.js';
import { UsageEntityTable } from '../../../../dist/features/admin-usage-analytics/UsageEntityTable.js';
import { UsageRankedBars } from '../../../../dist/features/admin-usage-analytics/UsageRankedBars.js';
import { setUsdToBrlRate } from '../../../../dist/utils/reais.js';

const originalMatchMedia = window.matchMedia;

/** Makes the list root report `width` (jsdom has no layout), like a window that leaves that much for the card. */
function stubListWidth(width: number): () => void {
  const original = Element.prototype.getBoundingClientRect;
  const spy = vi.spyOn(Element.prototype, 'getBoundingClientRect').mockImplementation(function (this: Element) {
    if (this.classList?.contains('lari-data-table')) return { x: 0, y: 0, top: 0, left: 0, right: width, bottom: 100, width, height: 100, toJSON: () => ({}) } as DOMRect;
    return original.call(this);
  });
  return () => spy.mockRestore();
}

/** A phone-width viewport: antd reports `xs`, which must not turn a list into stacked table cards. */
function phone() {
  window.matchMedia = vi.fn().mockImplementation((query: string) => {
    const max = /max-width:\s*(\d+)px/.exec(query);
    const min = /min-width:\s*(\d+)px/.exec(query);
    const matches = max ? 390 <= Number(max[1]) : min ? 390 >= Number(min[1]) : false;
    return { matches, media: query, onchange: null, addListener: vi.fn(), removeListener: vi.fn(), addEventListener: vi.fn(), removeEventListener: vi.fn(), dispatchEvent: vi.fn() };
  }) as unknown as typeof window.matchMedia;
}

afterEach(() => { window.matchMedia = originalMatchMedia; });

interface Agent { agentId: string; name: string; sessionCount: number; totalTokens: number; totalCost: number }

const agents = (count: number): Agent[] => Array.from({ length: count }, (_, i) => ({
  agentId: `agent-${i}`,
  name: `Agent ${String(i + 1).padStart(2, '0')}`,
  sessionCount: i + 1,
  totalTokens: (i + 1) * 1000,
  totalCost: (i + 1) * 2,
}));

function renderAgents(rows: Agent[], overrides: { totalCost?: number; locale?: string; currency?: string } = {}) {
  const totalCost = overrides.totalCost ?? rows.reduce((sum, row) => sum + row.totalCost, 0);
  return render(
    <LariLocaleProvider locale={overrides.locale ?? 'en-US'} currency={overrides.currency ?? 'USD'} timeZone="UTC">
      <UsageEntityTable
        rows={rows}
        getKey={(row) => row.agentId}
        getName={(row) => row.name}
        renderName={(row) => row.name}
        entityHeader="Agent"
        label="Usage by agent"
        noun={{ one: 'agent', other: 'agents' }}
        totalCost={totalCost}
        totalTokens={rows.reduce((sum, row) => sum + row.totalTokens, 0)}
        currency="USD"
      />
    </LariLocaleProvider>,
  );
}

const names = (container: HTMLElement) => Array.from(container.querySelectorAll('tr.lari-dt-table__row')).map((row) => row.querySelector('td:not(.lari-dt-table__toggle-cell)')?.textContent);
const bodyRows = (container: HTMLElement) => container.querySelectorAll('tr.lari-dt-table__row');

describe('UsageEntityTable', () => {
  beforeEach(() => phone());

  it('writes the cost of a session in the same reais as the cost', () => {
    setUsdToBrlRate(5);
    try {
      const { container } = renderAgents(agents(1));
      expect(container.querySelector('tr.lari-dt-table__row')?.textContent).not.toContain('US$');
    } finally {
      setUsdToBrlRate(null);
    }
  });

  it('is the adaptive table: no scroll region, no stacked cards, every column at 1280 px', () => {
    const { container } = renderAgents(agents(3));
    expect(container.querySelector('.lari-table-cards')).toBeNull();
    expect(container.querySelector('.usage-table__scroll, .ant-table')).toBeNull();
    expect(container.querySelector('[style*="overflow-x"]')).toBeNull();
    expect(container.querySelector('[data-layout="table"] table.lari-dt-table')).not.toBeNull();
    expect(screen.getByRole('table', { name: 'Usage by agent' })).toBeInTheDocument();
    expect(container.querySelectorAll('thead th[scope="col"]:not(.lari-dt-table__toggle-cell)')).toHaveLength(8);
    expect(bodyRows(container)).toHaveLength(3);
  });

  it('moves the lower-priority columns into the row detail when the container narrows, instead of scrolling', () => {
    const restore = stubListWidth(672);
    try {
      const { container } = renderAgents(agents(3));
      const headers = Array.from(container.querySelectorAll('thead th[scope="col"]:not(.lari-dt-table__toggle-cell)')).map((th) => th.textContent?.trim());
      expect(headers.length).toBeLessThan(8);
      expect(headers).toContain('Cost');
      expect(container.querySelector('[style*="overflow-x"]')).toBeNull();
      const toggle = screen.getAllByRole('button', { name: /show details/i })[0];
      fireEvent.click(toggle);
      expect(container.querySelector('tr.lari-dt-table__detail')).toHaveTextContent('Supporting cost');
    } finally {
      restore();
    }
  });

  it('shows the share of the total as a bar and a locale percentage, and a cost per session', () => {
    const { container } = renderAgents([
      { agentId: 'a', name: 'Alpha', sessionCount: 4, totalTokens: 10, totalCost: 3 },
      { agentId: 'b', name: 'Beta', sessionCount: 0, totalTokens: 5, totalCost: 1 },
    ]);
    const alpha = within(bodyRows(container)[0] as HTMLElement);
    expect(alpha.getByText('75%')).toBeInTheDocument();
    expect(alpha.getByText('US$ 0.75')).toBeInTheDocument();
    expect((bodyRows(container)[0].querySelector('.usage-share') as HTMLElement).dataset.share).toBe('0.7500');
    // No sessions, no average.
    const beta = bodyRows(container)[1] as HTMLElement;
    expect(beta).toHaveTextContent('—');
    expect(beta.querySelector('.usage-share__fill')).not.toBeNull();
  });

  it('writes numbers, currency and percentages in the Administration pattern whatever the tenant locale', () => {
    const { container } = renderAgents([{ agentId: 'a', name: 'Alpha', sessionCount: 1234, totalTokens: 5_000_000, totalCost: 1234.5 }], { locale: 'pt-BR' });
    const row = bodyRows(container)[0] as HTMLElement;
    expect(row).toHaveTextContent('1,234');
    expect(row).toHaveTextContent('5,000,000');
    expect(row).toHaveTextContent('US$ 1,234.50');
    expect(row).toHaveTextContent('100%');
  });

  it('shares the tokens when nothing was priced', () => {
    const { container } = renderAgents([
      { agentId: 'a', name: 'Alpha', sessionCount: 1, totalTokens: 300, totalCost: 0 },
      { agentId: 'b', name: 'Beta', sessionCount: 1, totalTokens: 100, totalCost: 0 },
    ], { totalCost: 0 });
    expect(within(container.querySelector('thead') as HTMLElement).getByText('Share of tokens')).toBeInTheDocument();
    expect(names(container)).toEqual(['Alpha', 'Beta']);
    expect(bodyRows(container)[0].querySelector('.usage-share')).toHaveAttribute('data-share', '0.7500');
  });

  it('sorts by the clicked header, numbers descending first, then flips, and keeps ties in their order', () => {
    const { container } = renderAgents(agents(4));
    // Default: cost descending.
    expect(names(container)).toEqual(['Agent 04', 'Agent 03', 'Agent 02', 'Agent 01']);
    const sessions = screen.getByRole('columnheader', { name: /Sessions/ });
    expect(sessions).toHaveAttribute('aria-sort', 'none');
    fireEvent.click(within(sessions).getByRole('button'));
    expect(sessions).toHaveAttribute('aria-sort', 'descending');
    fireEvent.click(within(sessions).getByRole('button'));
    expect(sessions).toHaveAttribute('aria-sort', 'ascending');
    expect(names(container)).toEqual(['Agent 01', 'Agent 02', 'Agent 03', 'Agent 04']);
    // A text column starts ascending.
    fireEvent.click(screen.getByRole('button', { name: 'Agent' }));
    expect(screen.getByRole('columnheader', { name: 'Agent' })).toHaveAttribute('aria-sort', 'ascending');
  });

  it('pages 40 agents in 15 rows and keeps the sort across pages', () => {
    const { container } = renderAgents(agents(40));
    expect(bodyRows(container)).toHaveLength(15);
    expect(screen.getByRole('status')).toHaveTextContent('40 agents');
    fireEvent.click(screen.getByTitle('2').querySelector('a') as HTMLElement);
    expect(names(container)[0]).toBe('Agent 25');
    fireEvent.click(screen.getByTitle('3').querySelector('a') as HTMLElement);
    expect(bodyRows(container)).toHaveLength(10);
    // Sorting returns to the first page.
    fireEvent.click(screen.getByRole('button', { name: 'Agent' }));
    expect(bodyRows(container)).toHaveLength(15);
    expect(names(container)[0]).toBe('Agent 01');
  });

  it('shows no pager for a short list and an empty state without a table', () => {
    const { container, unmount } = renderAgents(agents(1));
    expect(screen.getByRole('status')).toHaveTextContent(/^1 agent$/);
    expect(screen.queryByTitle('2')).toBeNull();
    unmount();
    const empty = renderAgents([]);
    expect(empty.container.querySelector('table')).toBeNull();
    expect(screen.getByText('No data in this range.')).toBeInTheDocument();
    expect(container).toBeDefined();
  });

  it('keeps the supporting columns honest: estimated tokens and unpriced calls are named', () => {
    const rows = [{ agentId: 'a', name: 'Alpha', sessionCount: 1, totalTokens: 10, totalCost: 2, supporting: { tokens: 4000, cost: 1, calls: 3, estimatedCalls: 2, unpricedCalls: 1 } }];
    const { container } = render(
      <LariLocaleProvider locale="en-US" currency="USD" timeZone="UTC">
        <UsageEntityTable rows={rows} getKey={(row) => row.agentId} getName={(row) => row.name} renderName={(row) => row.name} entityHeader="Agent" label="Usage by agent" noun={{ one: 'agent', other: 'agents' }} totalCost={2} totalTokens={10} currency="USD" />
      </LariLocaleProvider>,
    );
    const row = bodyRows(container)[0] as HTMLElement;
    expect(row).toHaveTextContent('4,000 (2 estimated)');
    expect(row).toHaveTextContent('US$ 1.00 (+ 1 unpriced)');
  });
});

describe('UsageCostChart', () => {
  const bucket = (date: string, totalCost: number) => ({ date, totalCost, totalTokens: 1000, sessionCount: 2 });
  const renderChart = (props: Partial<React.ComponentProps<typeof UsageCostChart>> & { buckets: React.ComponentProps<typeof UsageCostChart>['buckets'] }) => render(
    <LariLocaleProvider locale="en-US" currency="USD" timeZone="UTC">
      <UsageCostChart currency="USD" {...props} />
    </LariLocaleProvider>,
  );

  it('says so when there is no usage in the range', () => {
    renderChart({ buckets: [] });
    expect(screen.getByText('No usage data in this range.')).toBeInTheDocument();
    expect(screen.queryByRole('figure')).toBeNull();
  });

  it('shows a skeleton of the same fixed box while a range loads', () => {
    renderChart({ buckets: [bucket('2026-06-01', 1)], loading: true });
    expect(screen.getByTestId('usage-chart-skeleton')).toHaveClass('usage-chart__skeleton');
    expect(screen.queryByRole('figure')).toBeNull();
  });

  it('draws one normal-width bar for one day, with the day on the axis', () => {
    const { container } = renderChart({ buckets: [bucket('2026-06-01', 12.5)] });
    const bars = container.querySelectorAll('.usage-chart__bar');
    expect(bars).toHaveLength(1);
    expect(Number(bars[0].getAttribute('width'))).toBeLessThanOrEqual(40);
    expect(container.querySelector('.usage-chart__average')).toBeNull();
    expect(screen.getByRole('figure')).toHaveTextContent('US$ 12.50 in 1 day');
    expect(Array.from(container.querySelectorAll('.usage-chart__tick')).map((tick) => tick.textContent)).toContain('Jun 1');
  });

  it('draws a frame and says so when every day cost nothing, and still draws no bar', () => {
    const { container } = renderChart({ buckets: [bucket('2026-06-01', 0), bucket('2026-06-02', 0)] });
    expect(container.querySelectorAll('.usage-chart__bar')).toHaveLength(0);
    expect(container.querySelector('.usage-chart__empty')).toHaveTextContent('No cost recorded in this range');
    expect(screen.getByRole('figure')).toHaveTextContent('US$ 0.00 in 2 days');
  });

  it('sums 90 days into weekly bars, so the plot stays readable', () => {
    const buckets = Array.from({ length: 90 }, (_, i) => bucket(new Date(Date.UTC(2026, 5, 1) + i * 86_400_000).toISOString().slice(0, 10), 1 + (i % 5)));
    const { container } = renderChart({ buckets });
    expect(screen.getByRole('figure', { name: 'Estimated cost per week' })).toBeInTheDocument();
    expect(container.querySelectorAll('.usage-chart__bar')).toHaveLength(13);
    expect(screen.getByRole('figure')).toHaveTextContent('in 13 weeks');
    // The plot box is the only sized element: its height comes from the stylesheet class, not from the number of points.
    expect(container.querySelector('.usage-chart__plot')).not.toBeNull();
    const svg = container.querySelector('svg.usage-chart__svg') as SVGSVGElement;
    expect(svg.getAttribute('height')).toBe('300');
    // Axis labels are thinned out instead of overlapping: never more than the width allows.
    const xLabels = Array.from(container.querySelectorAll('.usage-chart__tick')).filter((tick) => /[A-Z][a-z]{2} \d/.test(tick.textContent ?? ''));
    expect(xLabels.length).toBeLessThanOrEqual(13);
  });

  it('keeps a long range of 200 daily rows at one bar per week and a bounded label count', () => {
    const buckets = Array.from({ length: 200 }, (_, i) => bucket(new Date(Date.UTC(2026, 0, 1) + i * 86_400_000).toISOString().slice(0, 10), 2));
    const { container } = renderChart({ buckets });
    expect(container.querySelectorAll('.usage-chart__bar').length).toBeLessThanOrEqual(30);
    expect(container.querySelectorAll('.usage-chart__tick').length).toBeLessThanOrEqual(30);
  });

  it('shows exact values on keyboard focus movement and clears them on Escape', () => {
    const { container } = renderChart({ buckets: [bucket('2026-06-01', 1.5), bucket('2026-06-02', 0.25)] });
    const svg = container.querySelector('svg.usage-chart__svg') as SVGSVGElement;
    expect(svg).toHaveAttribute('tabindex', '0');
    fireEvent.keyDown(svg, { key: 'End' });
    const tooltip = screen.getByTestId('usage-chart-tooltip');
    expect(tooltip).toHaveTextContent('Jun 2, 2026');
    expect(tooltip).toHaveTextContent('US$ 0.25');
    expect(tooltip).toHaveTextContent('1,000');
    expect(screen.getByRole('status')).toHaveTextContent('Jun 2, 2026: US$ 0.25');
    fireEvent.keyDown(svg, { key: 'Home' });
    expect(screen.getByTestId('usage-chart-tooltip')).toHaveTextContent('US$ 1.50');
    fireEvent.keyDown(svg, { key: 'Escape' });
    expect(screen.queryByTestId('usage-chart-tooltip')).toBeNull();
  });

  it('measures the plot again when it comes back after a skeleton or an empty range', () => {
    const originalObserver = globalThis.ResizeObserver;
    const originalRect = HTMLElement.prototype.getBoundingClientRect;
    const observed: Element[] = [];
    globalThis.ResizeObserver = class { constructor(public callback: () => void) {} observe(node: Element) { observed.push(node); } unobserve() {} disconnect() {} } as unknown as typeof ResizeObserver;
    HTMLElement.prototype.getBoundingClientRect = function rect() {
      return this.classList.contains('usage-chart__plot') ? ({ width: 480, height: 280, top: 0, left: 0, right: 480, bottom: 280, x: 0, y: 0, toJSON() {} } as DOMRect) : originalRect.call(this);
    };
    try {
      const view = (props: { loading: boolean; buckets: ReturnType<typeof bucket>[] }) => (
        <LariLocaleProvider locale="en-US" currency="USD" timeZone="UTC"><UsageCostChart currency="USD" {...props} /></LariLocaleProvider>
      );
      const { container, rerender } = render(view({ loading: true, buckets: [bucket('2026-06-01', 1)] }));
      expect(observed).toHaveLength(0);
      rerender(view({ loading: false, buckets: [bucket('2026-06-01', 1)] }));
      expect(observed).toHaveLength(1);
      expect(container.querySelector('svg.usage-chart__svg')).toHaveAttribute('width', '480');
      // An empty range removes the plot; the next range with data observes the new one.
      rerender(view({ loading: false, buckets: [] }));
      rerender(view({ loading: false, buckets: [bucket('2026-06-02', 2)] }));
      expect(observed).toHaveLength(2);
      expect(observed[1]).toBe(container.querySelector('.usage-chart__plot'));
    } finally {
      globalThis.ResizeObserver = originalObserver;
      HTMLElement.prototype.getBoundingClientRect = originalRect;
    }
  });

  it('names a week cut by the start of the range by its first day in the range', () => {
    // 2026-06-03 is a Wednesday: the first week covers Wednesday to Sunday.
    const buckets = Array.from({ length: 60 }, (_, i) => bucket(new Date(Date.UTC(2026, 5, 3) + i * 86_400_000).toISOString().slice(0, 10), 1));
    const { container } = renderChart({ buckets });
    expect(Array.from(container.querySelectorAll('.usage-chart__tick')).map((tick) => tick.textContent)).toContain('Jun 3');
    expect(Array.from(container.querySelectorAll('.usage-chart__tick')).map((tick) => tick.textContent)).not.toContain('Jun 1');
  });

  it('shows the full agent name in the first cell, however long', () => {
    const long = 'A contract reviewer agent with a very long display name';
    const { container } = renderAgents([{ agentId: 'a', name: long, sessionCount: 1, totalTokens: 1, totalCost: 1 }]);
    expect(names(container)[0]).toBe(long);
  });

  it('formats the axis and the total in the Administration pattern with the currency of the chart', () => {
    const { container } = render(
      <LariLocaleProvider locale="pt-BR" currency="BRL" timeZone="UTC">
        <UsageCostChart buckets={[bucket('2026-06-01', 1500), bucket('2026-06-02', 500)]} currency="BRL" />
      </LariLocaleProvider>,
    );
    expect(screen.getByRole('figure')).toHaveTextContent('R$ 2,000.00');
    expect(Array.from(container.querySelectorAll('.usage-chart__tick')).map((tick) => tick.textContent)).toContain('R$\u00a01,000');
  });
});

describe('UsageRankedBars', () => {
  const items = Array.from({ length: 12 }, (_, i) => ({ key: `k${i}`, label: `Model ${i + 1}`, value: 100 - i * 5 }));

  it('shows the six largest and one Other row, never more than seven rows for twelve entries', () => {
    render(
      <LariLocaleProvider locale="en-US" currency="USD" timeZone="UTC">
        <UsageRankedBars label="Cost by model" items={items} currency="USD" />
      </LariLocaleProvider>,
    );
    const list = screen.getByRole('list', { name: 'Cost by model' });
    const rows = within(list).getAllByRole('listitem');
    expect(rows).toHaveLength(7);
    expect(rows[0]).toHaveTextContent('Model 1');
    expect(rows[6]).toHaveTextContent('Other');
    expect(rows[6]).toHaveAttribute('data-other', 'true');
    expect(rows[0]).toHaveTextContent('US$ 100.00');
  });

  it('says so when no entry has a cost', () => {
    render(<UsageRankedBars label="Cost by agent" items={[{ key: 'a', label: 'A', value: 0 }]} currency="USD" />);
    expect(screen.getByText('No cost recorded in this range.')).toBeInTheDocument();
  });
});
