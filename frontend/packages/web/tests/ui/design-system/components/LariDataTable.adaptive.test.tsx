import { describe, expect, test, vi } from 'vitest';
import React from 'react';
import { fireEvent, render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { clickRowAction } from '../../rowActionHelper';
import { LariDataTable } from '../../../../dist/design-system/components/LariDataTable.js';

interface Campaign {
  id: string;
  name: string;
  status: string;
  budget: number;
  start: string;
  channels: string;
}

const campaigns: Campaign[] = [
  { id: 'c1', name: 'Spring launch', status: 'Active', budget: 12000, start: '2027-01-12', channels: 'Email, Search' },
  { id: 'c2', name: 'Autumn clearance', status: 'Draft', budget: 800, start: '2027-03-01', channels: 'Social' },
  { id: 'c3', name: 'Winter retargeting', status: 'Paused', budget: 4300, start: '2027-02-10', channels: 'Search' },
];

const textColumns = [
  { header: 'Campaign', render: (item: Campaign) => item.name, sortValue: (item: Campaign) => item.name },
  { header: 'Status', render: (item: Campaign) => item.status },
  { header: 'Channels', render: (item: Campaign) => item.channels },
];

const numericColumns = [
  { header: 'Period', render: (item: Campaign) => item.name },
  { header: 'Budget', kind: 'money' as const, render: (item: Campaign) => `$ ${item.budget}`, sortValue: (item: Campaign) => item.budget },
  { header: 'Start', kind: 'date' as const, render: (item: Campaign) => item.start, sortValue: (item: Campaign) => item.start },
  { header: 'Channels', kind: 'number' as const, render: (item: Campaign) => item.channels.split(',').length },
];

const base = { items: campaigns, getKey: (item: Campaign) => item.id, getRowLabel: (item: Campaign) => item.name };

describe('record rows (layout A)', () => {
  test('renders a list with one item per row and no table', () => {
    const { container } = render(<LariDataTable {...base} columns={textColumns} aria-label="Campaigns" />);
    const list = screen.getByRole('list', { name: 'Campaigns' });
    expect(within(list).getAllByRole('listitem')).toHaveLength(3);
    expect(container.querySelector('table')).toBeNull();
    expect(container.querySelector('.ant-table')).toBeNull();
    expect(container.querySelector('.lari-data-table')).toHaveAttribute('data-layout', 'rows');
  });

  test('shows labelled fields and leaves out empty ones', () => {
    render(
      <LariDataTable
        {...base}
        columns={[...textColumns, { header: 'Owner', render: () => null }]}
      />,
    );
    expect(screen.getAllByText('Channels')).toHaveLength(3);
    expect(screen.queryByText('Owner')).toBeNull();
  });

  test('only the title opens the entity, and a row click elsewhere does nothing', () => {
    const onSelect = vi.fn();
    render(<LariDataTable {...base} columns={textColumns} onSelect={onSelect} />);
    fireEvent.click(screen.getAllByRole('listitem')[0]);
    fireEvent.click(screen.getByText('Email, Search'));
    expect(onSelect).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole('button', { name: 'Spring launch' }));
    expect(onSelect).toHaveBeenCalledWith(campaigns[0]);
  });

  test('rowTitle gives a link, a subtitle and chips', () => {
    render(
      <LariDataTable
        {...base}
        columns={textColumns}
        rowTitle={(item) => ({ text: item.name, subtitle: `Goal for ${item.name}`, chips: ['EU'], href: `/campaigns/${item.id}` })}
      />,
    );
    expect(screen.getByRole('link', { name: 'Spring launch' })).toHaveAttribute('href', '/campaigns/c1');
    expect(screen.getByText('Goal for Spring launch')).toBeInTheDocument();
    expect(screen.getAllByText('EU')).toHaveLength(3);
  });

  test('keyboard order is title, primary action, then the menu', async () => {
    render(
      <LariDataTable
        {...base}
        columns={textColumns.map(({ header, render }) => ({ header, render }))}
        onSelect={() => undefined}
        onEdit={() => undefined}
        onDelete={() => undefined}
      />,
    );
    await userEvent.tab();
    expect(screen.getByRole('button', { name: 'Spring launch' })).toHaveFocus();
    await userEvent.tab();
    expect(screen.getByRole('button', { name: 'Edit Spring launch' })).toHaveFocus();
    await userEvent.tab();
    expect(screen.getByRole('button', { name: 'More actions for Spring launch' })).toHaveFocus();
  });

  test('actions keep their callbacks and the destructive one stays in the menu', async () => {
    const onEdit = vi.fn();
    const onDelete = vi.fn();
    render(<LariDataTable {...base} columns={textColumns} onEdit={onEdit} onDelete={onDelete} />);
    await clickRowAction('Edit', 'Spring launch');
    await clickRowAction('Delete', 'Autumn clearance');
    expect(onEdit).toHaveBeenCalledWith(campaigns[0]);
    expect(onDelete).toHaveBeenCalledWith(campaigns[1]);
  });

  test('detail toggle exposes aria-expanded and controls the extra content', async () => {
    render(<LariDataTable {...base} columns={textColumns} expandedRow={(item) => <p>More about {item.name}</p>} />);
    const toggle = screen.getByRole('button', { name: 'Show details of Spring launch' });
    expect(toggle).toHaveAttribute('aria-expanded', 'false');
    await userEvent.click(toggle);
    expect(toggle).toHaveAttribute('aria-expanded', 'true');
    expect(document.getElementById(toggle.getAttribute('aria-controls')!)).toHaveTextContent('More about Spring launch');
    await userEvent.click(toggle);
    expect(screen.queryByText('More about Spring launch')).toBeNull();
  });

  test('a detail-role column is only shown in the row detail', async () => {
    render(
      <LariDataTable
        {...base}
        columns={[...textColumns, { header: 'Fingerprint', role: 'detail', render: () => 'ab12cd' }]}
      />,
    );
    expect(screen.queryByText('ab12cd')).toBeNull();
    await userEvent.click(screen.getByRole('button', { name: 'Show details of Spring launch' }));
    expect(screen.getByText('ab12cd')).toBeInTheDocument();
  });

  test('marks the active row with aria-current', () => {
    render(<LariDataTable {...base} columns={textColumns} isActive={(item) => item.id === 'c2'} />);
    const items = screen.getAllByRole('listitem');
    expect(items[1]).toHaveAttribute('aria-current', 'true');
    expect(items[0]).not.toHaveAttribute('aria-current');
  });

  test('groups rows under presentation headers with counts', () => {
    const { container } = render(
      <LariDataTable
        {...base}
        columns={textColumns}
        groupBy={{ get: (item) => item.status, label: (key) => `Status ${key}` }}
      />,
    );
    const headers = container.querySelectorAll('li[role="presentation"]');
    expect(headers).toHaveLength(3);
    expect(headers[0]).toHaveTextContent('Status Active');
  });
});

describe('priority table (layout B)', () => {
  test('auto picks a real table with scoped headers and no scroll container', () => {
    const { container } = render(<LariDataTable {...base} columns={numericColumns} aria-label="Spend" />);
    expect(container.querySelector('.lari-data-table')).toHaveAttribute('data-layout', 'table');
    const table = screen.getByRole('table', { name: 'Spend' });
    expect(within(table).getAllByRole('columnheader').every((header) => header.getAttribute('scope') === 'col')).toBe(true);
    expect(container.querySelector('.ant-table, .ant-table-content, .ant-table-body')).toBeNull();
  });

  test('moves low-priority columns to the row detail as the container narrows', async () => {
    render(<LariDataTable {...base} columns={numericColumns} containerWidth={390} />);
    expect(screen.queryByRole('columnheader', { name: 'Budget' })).toBeNull();
    expect(screen.queryByRole('columnheader', { name: 'Start' })).toBeNull();
    expect(screen.getByRole('columnheader', { name: 'Channels' })).toBeInTheDocument();
    const toggle = screen.getByRole('button', { name: 'Show details of Spring launch' });
    await userEvent.click(toggle);
    const detail = document.getElementById(toggle.getAttribute('aria-controls')!)!;
    expect(within(detail).getByText('Start')).toBeInTheDocument();
    expect(within(detail).getByText('2027-01-12')).toBeInTheDocument();
  });

  test('shows every column and no toggle when the container is wide', () => {
    render(<LariDataTable {...base} columns={numericColumns} containerWidth={1280} />);
    expect(screen.getAllByRole('columnheader').map((header) => header.textContent)).toEqual(['Period', 'Budget', 'Start', 'Channels']);
    expect(screen.queryByRole('button', { name: /Show details/ })).toBeNull();
  });

  test('sorts from the header button and reports aria-sort', async () => {
    render(<LariDataTable {...base} columns={numericColumns} containerWidth={1280} />);
    const header = screen.getByRole('columnheader', { name: /Budget/ });
    expect(header).toHaveAttribute('aria-sort', 'none');
    await userEvent.click(within(header).getByRole('button'));
    expect(header).toHaveAttribute('aria-sort', 'ascending');
    expect(within(screen.getAllByRole('row')[1]).getByText('Autumn clearance')).toBeInTheDocument();
    await userEvent.click(within(header).getByRole('button'));
    expect(header).toHaveAttribute('aria-sort', 'descending');
    expect(within(screen.getAllByRole('row')[1]).getByText('Spring launch')).toBeInTheDocument();
  });

  test('the Sort by control appears only when a sortable column was demoted', () => {
    const { rerender } = render(<LariDataTable {...base} columns={numericColumns} containerWidth={1280} />);
    expect(screen.queryByRole('combobox', { name: 'Sort by' })).toBeNull();
    rerender(<LariDataTable {...base} columns={numericColumns} containerWidth={390} />);
    expect(screen.getByRole('combobox', { name: 'Sort by' })).toBeInTheDocument();
  });

  test('explicit layout="table" turns text columns into a table', () => {
    render(<LariDataTable {...base} columns={textColumns} layout="table" />);
    expect(screen.getByRole('table')).toBeInTheDocument();
  });

  test('actions column keeps its Actions header and the primary button', () => {
    render(<LariDataTable {...base} columns={numericColumns} containerWidth={1280} onEdit={() => undefined} />);
    expect(screen.getByRole('columnheader', { name: 'Actions' })).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Edit Spring launch' })).toBeInTheDocument();
  });

  test('renders the summary in the table footer', () => {
    const { container } = render(
      <LariDataTable {...base} columns={numericColumns} containerWidth={1280} summary={(rows) => <strong>{rows.length} rows</strong>} />,
    );
    expect(container.querySelector('tfoot')).toHaveTextContent('3 rows');
  });
});

describe('master-detail (layout C)', () => {
  const detail = {
    render: (item: Campaign) => ({ title: item.name, fields: [['Budget', `$ ${item.budget}`], ['Channels', item.channels]] as [string, string][] }),
    emptyHint: 'Pick a campaign.',
  };

  test('docks a panel from 960 px of container width', async () => {
    render(<LariDataTable {...base} columns={textColumns} detail={detail} containerWidth={1232} onEdit={() => undefined} />);
    expect(screen.getByRole('complementary', { name: 'Details' })).toHaveTextContent('Pick a campaign.');
    await userEvent.click(screen.getByRole('button', { name: 'Spring launch' }));
    const panel = screen.getByRole('complementary', { name: 'Details' });
    expect(within(panel).getByRole('heading', { name: 'Spring launch' })).toBeInTheDocument();
    expect(within(panel).getByText('Email, Search')).toBeInTheDocument();
    expect(screen.getAllByRole('listitem')[0]).toHaveAttribute('aria-current', 'true');
    expect(screen.queryByRole('dialog')).toBeNull();
  });

  test('uses a drawer below 960 px, closes with Escape and gives the focus back to the title', async () => {
    render(<LariDataTable {...base} columns={textColumns} detail={detail} containerWidth={768} />);
    expect(screen.queryByRole('complementary')).toBeNull();
    const title = screen.getByRole('button', { name: 'Spring launch' });
    title.focus();
    await userEvent.click(title);
    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).getByText('Email, Search')).toBeInTheDocument();
    await userEvent.keyboard('{Escape}');
    await vi.waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    await vi.waitFor(() => expect(screen.getByRole('button', { name: 'Spring launch' })).toHaveFocus());
  });

  test('the panel offers every action of the row', async () => {
    const onEdit = vi.fn();
    render(
      <LariDataTable
        {...base}
        columns={textColumns}
        detail={detail}
        containerWidth={1232}
        onEdit={onEdit}
        rowActions={(item) => [{ key: 'drafts', label: 'Generate drafts', onClick: () => undefined, disabled: item.id === 'x' }]}
      />,
    );
    await userEvent.click(screen.getByRole('button', { name: 'Spring launch' }));
    const panel = screen.getByRole('complementary', { name: 'Details' });
    expect(within(panel).getByRole('button', { name: 'Edit Spring launch' })).toBeInTheDocument();
    expect(within(panel).getByRole('button', { name: 'Generate drafts Spring launch' })).toBeInTheDocument();
  });
});

describe('toolbar, filters and live region', () => {
  test('search narrows the list and the live region reports the count', async () => {
    render(
      <LariDataTable
        {...base}
        columns={textColumns}
        getSearchText={(item) => item.name}
        searchMinItems={0}
        itemNoun="campaigns"
      />,
    );
    expect(screen.getByRole('status')).toHaveTextContent('3 campaigns');
    await userEvent.type(screen.getByRole('searchbox', { name: /Search/ }), 'spring');
    expect(screen.getAllByRole('listitem')).toHaveLength(1);
    expect(screen.getByRole('status')).toHaveTextContent('1 of 3 campaigns shown');
  });

  test('chip filters are a labelled group of toggle buttons with counts', async () => {
    render(
      <LariDataTable
        {...base}
        columns={textColumns}
        chipFilter={{
          label: 'Status filter',
          get: (item) => item.status,
          options: [{ value: 'Active', label: 'Active' }, { value: 'Draft', label: 'Draft' }],
        }}
      />,
    );
    const group = screen.getByRole('group', { name: 'Status filter' });
    expect(within(group).getByRole('button', { name: /^All/ })).toHaveAttribute('aria-pressed', 'true');
    const active = within(group).getByRole('button', { name: /^Active/ });
    expect(active).toHaveTextContent('1');
    await userEvent.click(active);
    expect(active).toHaveAttribute('aria-pressed', 'true');
    expect(screen.getAllByRole('listitem')).toHaveLength(1);
    await userEvent.click(active);
    expect(screen.getAllByRole('listitem')).toHaveLength(3);
  });

  test('Sort by lists every sortable column and orders the rows', async () => {
    render(<LariDataTable {...base} columns={textColumns} />);
    const combo = screen.getByRole('combobox', { name: 'Sort by' });
    await userEvent.click(combo);
    await userEvent.click(await screen.findByTitle('Campaign'));
    const names = screen.getAllByRole('listitem').map((item) => item.textContent ?? '');
    expect(names[0]).toContain('Autumn clearance');
    await userEvent.click(screen.getByRole('button', { name: 'Sort direction' }));
    expect(screen.getAllByRole('listitem')[0].textContent).toContain('Winter retargeting');
  });

  test('paginates and keeps the Next Page button', () => {
    render(<LariDataTable {...base} columns={textColumns} pageSize={2} />);
    expect(document.querySelectorAll('.lari-dt-row')).toHaveLength(2);
    expect(screen.getByRole('button', { name: 'Next Page' })).toBeInTheDocument();
  });
});

describe('states', () => {
  test('loading shows busy skeleton rows instead of data', () => {
    const { container } = render(<LariDataTable {...base} columns={textColumns} state={{ status: 'loading' }} />);
    expect(container.querySelector('[aria-busy="true"]')).not.toBeNull();
    expect(screen.queryByText('Spring launch')).toBeNull();
  });

  test('the loading shorthand keeps working', () => {
    const { container } = render(<LariDataTable {...base} columns={textColumns} loading />);
    expect(container.querySelector('.lari-dt-skeleton')).not.toBeNull();
  });

  test('error is an alert with a Retry that calls back', () => {
    const onRetry = vi.fn();
    render(<LariDataTable {...base} columns={textColumns} state={{ status: 'error', error: 'Could not reach the server.', onRetry }} />);
    expect(screen.getByRole('alert')).toHaveTextContent('Could not reach the server.');
    fireEvent.click(screen.getByRole('button', { name: 'Retry' }));
    expect(onRetry).toHaveBeenCalledTimes(1);
  });

  test('partial shows the rows with a warning above them', () => {
    render(<LariDataTable {...base} columns={textColumns} state={{ status: 'partial', error: 'One source did not answer.' }} />);
    expect(screen.getByText('One source did not answer.')).toBeInTheDocument();
    expect(screen.getByText('Spring launch')).toBeInTheDocument();
  });

  test('empty shows the title, the description and one action', () => {
    const onClick = vi.fn();
    render(
      <LariDataTable
        {...base}
        items={[]}
        columns={textColumns}
        state={{ status: 'ready', empty: { title: 'No campaigns yet', description: 'A campaign groups content.', action: { label: 'New campaign', onClick } } }}
      />,
    );
    expect(screen.getByText('No campaigns yet')).toBeInTheDocument();
    fireEvent.click(screen.getByRole('button', { name: 'New campaign' }));
    expect(onClick).toHaveBeenCalled();
  });

  test('a search with no match says so and offers to clear it', async () => {
    render(<LariDataTable {...base} columns={textColumns} getSearchText={(item) => item.name} searchMinItems={0} />);
    await userEvent.type(screen.getByRole('searchbox', { name: /Search/ }), 'zzz');
    expect(screen.getByText('Nothing matches')).toBeInTheDocument();
    expect(screen.getByText('No results for "zzz".')).toBeInTheDocument();
    await userEvent.click(screen.getByRole('button', { name: 'Clear filters' }));
    expect(screen.getAllByRole('listitem')).toHaveLength(3);
  });

  test('the legacy emptyState node is still shown', () => {
    render(<LariDataTable {...base} items={[]} columns={textColumns} emptyState={<span>Nothing here</span>} />);
    expect(screen.getByText('Nothing here')).toBeInTheDocument();
  });
});

describe('compatibility', () => {
  test('narrowLayout="scroll" now means the priority table, never a scroller', () => {
    const { container } = render(<LariDataTable {...base} columns={textColumns} narrowLayout="scroll" />);
    expect(container.querySelector('.lari-data-table')).toHaveAttribute('data-layout', 'table');
  });

  test('density compact adds the compact class', () => {
    const { container } = render(<LariDataTable {...base} columns={textColumns} density="compact" />);
    expect(container.querySelector('.lari-dt--compact')).not.toBeNull();
  });

  test('a legacy actions column is rendered in the actions zone', () => {
    render(
      <LariDataTable
        {...base}
        columns={[...textColumns, { header: 'Row actions', kind: 'actions', render: (item: Campaign) => <button type="button">Open {item.id}</button> }]}
      />,
    );
    expect(screen.getByRole('button', { name: 'Open c1' })).toBeInTheDocument();
  });
});

describe('narrow lists keep the title readable', () => {
  const queueColumns = [
    { header: 'Case', render: (item: Campaign) => item.name },
    { header: 'Status', render: (item: Campaign) => item.status },
    { header: 'Amount', kind: 'money' as const, priority: 1 as const, render: (item: Campaign) => `$ ${item.budget}` },
    { header: 'Exposure', kind: 'money' as const, priority: 1 as const, render: (item: Campaign) => `$ ${item.budget * 7}` },
    { header: 'Opened', kind: 'date' as const, priority: 1 as const, render: (item: Campaign) => item.start },
  ];

  test('a table whose must-keep columns do not fit 375 px is shown as record rows, with every field under the title', () => {
    const { container } = render(<LariDataTable {...base} columns={queueColumns} layout="table" containerWidth={375} aria-label="Queue" />);
    expect(container.querySelector('table')).toBeNull();
    expect(container.querySelector('.lari-data-table')).toHaveAttribute('data-layout', 'rows');
    expect(container.querySelector('.lari-data-table')).toHaveAttribute('data-list-tier', 'xs');
    expect(screen.getAllByText('Exposure')).toHaveLength(3);
  });

  test('the same table stays a table at 1280 px', () => {
    const { container } = render(<LariDataTable {...base} columns={queueColumns} layout="table" containerWidth={1280} aria-label="Queue" />);
    expect(container.querySelector('table')).not.toBeNull();
    expect(container.querySelector('.lari-data-table')).toHaveAttribute('data-layout', 'table');
  });

  test('a table that fits a phone with its few priority 1 columns is unchanged', () => {
    const { container } = render(<LariDataTable {...base} columns={numericColumns} layout="table" containerWidth={390} aria-label="Flow" />);
    expect(container.querySelector('table')).not.toBeNull();
  });

  test('density="compact" marks the list so the phone stylesheet can shorten its rows', () => {
    const { container, rerender } = render(<LariDataTable {...base} columns={textColumns} density="compact" containerWidth={375} />);
    expect(container.querySelector('.lari-dt')).toHaveClass('lari-dt--compact');
    rerender(<LariDataTable {...base} columns={textColumns} containerWidth={375} />);
    expect(container.querySelector('.lari-dt')).not.toHaveClass('lari-dt--compact');
  });
});
