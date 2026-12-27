import { describe, expect, test } from 'vitest';
import React from 'react';
import { render, screen, within } from '@testing-library/react';
import axe from 'axe-core';
import { LariDataTable } from '../../../../dist/design-system/components/LariDataTable.js';
import { LariCardGrid, LariMetricGrid } from '../../../../dist/design-system/components/LariMetricGrid.js';
import { LariMetricCard } from '../../../../dist/design-system/components/LariMetricCard.js';
import { rowsTierFor } from '../../../../dist/design-system/components/dataTable/columnPlan.js';

interface Production {
  id: string;
  name: string;
  status: string;
  channel: string;
  kind: string | null;
  scenes: number;
}

const rows: Production[] = [
  { id: 'p1', name: 'First', status: 'Active', channel: 'Alpha', kind: 'Long video', scenes: 3 },
  { id: 'p2', name: 'Second', status: 'Failed', channel: 'Beta', kind: null, scenes: 1 },
  { id: 'p3', name: 'Third', status: 'Active', channel: 'Gamma', kind: 'Short video', scenes: 2 },
];

const columns = [
  { header: 'Production', key: 'name', render: (item: Production) => item.name },
  { header: 'Status', key: 'status', kind: 'status' as const, render: (item: Production) => item.status },
  { header: 'Channel', key: 'channel', render: (item: Production) => item.channel },
  { header: 'Kind', key: 'kind', render: (item: Production) => item.kind },
  { header: 'Scenes', key: 'scenes', render: (item: Production) => item.scenes },
];

const props = { items: rows, getKey: (item: Production) => item.id, layout: 'rows' as const, 'aria-label': 'Productions' };

describe('record row zones', () => {
  test('the list carries the field count and the status modifier the stylesheet lays its tracks out by', () => {
    render(<LariDataTable {...props} columns={columns} containerWidth={1280} />);
    const list = screen.getByRole('list', { name: 'Productions' });
    expect(list).toHaveClass('lari-dt-rows', 'lari-dt-rows--meta-3');
    expect(list).not.toHaveClass('lari-dt-rows--no-status');
  });

  test('a list without a status column drops the status track', () => {
    render(<LariDataTable {...props} columns={columns.filter((column) => column.key !== 'status')} containerWidth={1280} />);
    expect(screen.getByRole('list', { name: 'Productions' })).toHaveClass('lari-dt-rows--no-status');
  });

  test('a row with no value for a field keeps its empty cell so the next field does not move left', () => {
    render(<LariDataTable {...props} columns={columns} containerWidth={1280} />);
    const [first, second] = within(screen.getByRole('list', { name: 'Productions' })).getAllByRole('listitem');
    const firstCells = first.querySelectorAll('.lari-dt-row__meta > div');
    const secondCells = second.querySelectorAll('.lari-dt-row__meta > div');
    expect(firstCells).toHaveLength(3);
    expect(secondCells).toHaveLength(3);
    expect(secondCells[1]).toHaveClass('lari-dt-row__pair--empty');
    expect(within(second as HTMLElement).queryByText('Kind')).toBeNull();
    expect(within(second as HTMLElement).getByText('Scenes')).toBeInTheDocument();
  });

  test('a list with more fields than the width holds keeps the two-line row', () => {
    expect(rowsTierFor(1280, 4)).toBe('lg');
    expect(rowsTierFor(900, 4)).toBe('md');
    expect(rowsTierFor(900, 7)).toBe('sm');
    expect(rowsTierFor(1360, 8)).toBe('lg');
    expect(rowsTierFor(899, 1)).toBe('sm');
    expect(rowsTierFor(400, 1)).toBe('xs');
  });

  test('the toolbar holds the search, the filters slot, the sort and the actions in this order', () => {
    const { container } = render(
      <LariDataTable
        {...props}
        columns={[{ ...columns[0], sortValue: (item: Production) => item.name }, ...columns.slice(1)]}
        getSearchText={(item: Production) => item.name}
        searchMinItems={0}
        searchPlaceholder="Search productions"
        filters={<button type="button">Status filter</button>}
        toolbarExtra={<button type="button">Refresh</button>}
        containerWidth={1280}
      />,
    );
    const toolbar = container.querySelector('.lari-dt-toolbar') as HTMLElement;
    expect(toolbar).not.toBeNull();
    const filters = toolbar.querySelector('.lari-dt-toolbar__filters') as HTMLElement;
    expect(within(filters).getByRole('button', { name: 'Status filter' })).toBeInTheDocument();
    expect(filters.querySelector('.lari-dt-sort-control')).not.toBeNull();
    const actions = toolbar.querySelector('.lari-dt-toolbar__actions') as HTMLElement;
    expect(within(actions).getByRole('button', { name: 'Refresh' })).toBeInTheDocument();
    expect(toolbar.querySelector('.lari-dt-search')).not.toBeNull();
  });

  test('a list that only has filters still shows its toolbar', () => {
    render(<LariDataTable {...props} columns={columns} filters={<button type="button">Only filter</button>} containerWidth={1280} />);
    expect(screen.getByRole('button', { name: 'Only filter' })).toBeInTheDocument();
  });

  test('the zoned rows have no axe violations', async () => {
    const { container } = render(<LariDataTable {...props} columns={columns} containerWidth={1280} />);
    const results = await axe.run(container, { rules: { 'color-contrast': { enabled: false } } });
    expect(results.violations.map((violation) => violation.id)).toEqual([]);
  });
});

describe('metric grid', () => {
  test('lays the cards out as one group and names it when asked', () => {
    const { container } = render(
      <LariMetricGrid aria-label="Totals">
        <LariMetricCard title="Campaigns" value={12} trend={<small>Total</small>} />
        <LariMetricCard title="Active" value={0} />
      </LariMetricGrid>,
    );
    expect(screen.getByRole('group', { name: 'Totals' })).toBeInTheDocument();
    expect(container.querySelectorAll('.lari-metric-grid__cells > .lari-metric-card')).toHaveLength(2);
    expect(container.querySelectorAll('.lari-metric-card__detail')).toHaveLength(1);
  });

  test('has no axe violations', async () => {
    const { container } = render(
      <LariMetricGrid>
        <LariMetricCard title="Campaigns" value={12} trend={<small>Total campaigns</small>} />
        <LariMetricCard title="Active" value={0} />
      </LariMetricGrid>,
    );
    const results = await axe.run(container, { rules: { 'color-contrast': { enabled: false } } });
    expect(results.violations.map((violation) => violation.id)).toEqual([]);
  });

  test('the card grid keeps its panels in one grid', () => {
    const { container } = render(<LariCardGrid><div>One</div><div>Two</div></LariCardGrid>);
    expect(container.querySelector('.lari-card-grid')?.children).toHaveLength(2);
  });
});

describe('toolbar with only a sort control', () => {
  const sortable = columns.map((column) => (column.key === 'name' ? { ...column, sortValue: (item: Production) => item.name } : column));

  test('keeps the sort beside the search and the actions instead of on a line of its own', () => {
    const { container } = render(
      <LariDataTable {...props} columns={sortable} containerWidth={1000} getSearchText={(item: Production) => item.name} searchMinItems={0} toolbarExtra={<button type="button">Refresh</button>} />,
    );
    expect(container.querySelector('.lari-dt-toolbar__filters')).toHaveClass('lari-dt-toolbar__filters--sort-only');
    expect(container.querySelector('.lari-dt-toolbar__actions')).toHaveClass('lari-dt-toolbar__actions--last');
  });

  test('a toolbar with a real filter next to the sort keeps its two-line arrangement', () => {
    const { container } = render(
      <LariDataTable {...props} columns={sortable} containerWidth={1000} getSearchText={(item: Production) => item.name} searchMinItems={0} filters={<span>Filter</span>} toolbarExtra={<button type="button">Refresh</button>} />,
    );
    expect(container.querySelector('.lari-dt-toolbar__filters')).not.toHaveClass('lari-dt-toolbar__filters--sort-only');
    expect(container.querySelector('.lari-dt-toolbar__actions')).not.toHaveClass('lari-dt-toolbar__actions--last');
  });
});
