import React from 'react';
import { render, screen, within } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { LariTable } from '../../../../dist/design-system/components/LariTable.js';
import { LariDataTable } from '../../../../dist/design-system/components/LariDataTable.js';

interface Row {
  id: string;
  name: string;
  roles: string;
  status: string;
}

const rows: Row[] = [
  { id: '1', name: 'Ada', roles: 'Admin', status: 'Active' },
  { id: '2', name: 'Bob', roles: 'Reader', status: 'Inactive' },
];

const columns = [
  { title: 'User', key: 'user', render: (_: unknown, row: Row) => row.name },
  { title: 'Roles', key: 'roles', dataIndex: 'roles' },
  { title: 'Status', key: 'status', render: (_: unknown, row: Row) => <span>{row.status}</span> },
  { title: 'Actions', key: 'actions', fixed: 'right' as const, render: (_: unknown, row: Row) => <button type="button">Edit {row.name}</button> },
];

const originalMatchMedia = window.matchMedia;

function setViewport(width: number) {
  window.matchMedia = vi.fn().mockImplementation((query: string) => {
    const max = /max-width:\s*(\d+)px/.exec(query);
    const min = /min-width:\s*(\d+)px/.exec(query);
    const matches = max ? width <= Number(max[1]) : min ? width >= Number(min[1]) : false;
    return {
      matches,
      media: query,
      onchange: null,
      addListener: vi.fn(),
      removeListener: vi.fn(),
      addEventListener: vi.fn(),
      removeEventListener: vi.fn(),
      dispatchEvent: vi.fn(),
    };
  }) as unknown as typeof window.matchMedia;
}

describe('LariTable on a narrow screen', () => {
  beforeEach(() => setViewport(390));
  afterEach(() => {
    window.matchMedia = originalMatchMedia;
  });

  it('renders stacked cards with every column visible instead of a scrolling table', () => {
    const { container } = render(<LariTable<Row> rowKey="id" dataSource={rows} columns={columns} />);

    expect(container.querySelector('table')).toBeNull();
    const cards = container.querySelectorAll('.lari-table-cards__card');
    expect(cards).toHaveLength(2);
    const first = cards[0] as HTMLElement;
    expect(within(first).getByText('Ada')).toBeInTheDocument();
    expect(within(first).getByText('Roles')).toBeInTheDocument();
    expect(within(first).getByText('Admin')).toBeInTheDocument();
    expect(within(first).getByText('Status')).toBeInTheDocument();
    expect(within(first).getByText('Active')).toBeInTheDocument();
    expect(within(first).getByRole('button', { name: 'Edit Ada' })).toBeInTheDocument();
  });

  it('shows the empty text and paginates', () => {
    const many = Array.from({ length: 12 }, (_, index) => ({ id: String(index), name: `User ${index}`, roles: 'r', status: 's' }));
    const { container, rerender } = render(
      <LariTable<Row> rowKey="id" dataSource={many} columns={columns} pagination={{ pageSize: 5 }} />
    );
    expect(container.querySelectorAll('.lari-table-cards__card')).toHaveLength(5);
    expect(container.querySelector('.ant-pagination')).not.toBeNull();

    rerender(<LariTable<Row> rowKey="id" dataSource={[]} columns={columns} locale={{ emptyText: 'No users found.' }} />);
    expect(screen.getByText('No users found.')).toBeInTheDocument();
  });

  it('keeps the table when rows are selectable', () => {
    const { container } = render(
      <LariTable<Row> rowKey="id" dataSource={rows} columns={columns} rowSelection={{}} />
    );
    expect(container.querySelector('table')).not.toBeNull();
  });

  it('applies to LariDataTable, including row actions', () => {
    const { container } = render(
      <LariDataTable
        items={rows}
        getKey={(row) => row.id}
        columns={[
          { header: 'User', render: (row: Row) => row.name },
          { header: 'Status', render: (row: Row) => row.status },
        ]}
        onEdit={() => undefined}
        getRowLabel={(row) => row.name}
      />
    );
    expect(container.querySelector('table')).toBeNull();
    expect(container.querySelectorAll('.lari-table-cards__card')).toHaveLength(2);
    expect(screen.getByRole('button', { name: 'Edit Ada' })).toBeInTheDocument();
  });
});

describe('LariTable on a wide screen', () => {
  beforeEach(() => setViewport(1280));
  afterEach(() => {
    window.matchMedia = originalMatchMedia;
  });

  it('keeps the regular table', () => {
    const { container } = render(<LariTable<Row> rowKey="id" dataSource={rows} columns={columns} />);
    expect(container.querySelector('table')).not.toBeNull();
    expect(container.querySelector('.lari-table-cards')).toBeNull();
  });
});
