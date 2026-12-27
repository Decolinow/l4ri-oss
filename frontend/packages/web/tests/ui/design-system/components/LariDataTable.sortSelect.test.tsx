import { expect, test } from 'vitest';
import React from 'react';
import { render, screen } from '@testing-library/react';
import { LariDataTable } from '../../../../dist/design-system/components/LariDataTable.js';

interface Item {
  id: string;
  name: string;
  size: number;
}

const items: Item[] = [
  { id: 'one', name: 'Alpha', size: 2 },
  { id: 'two', name: 'Beta', size: 1 },
  { id: 'three', name: 'Gamma', size: 3 },
];

const twoSortable = [
  { header: 'Name', render: (item: Item) => item.name, sortValue: (item: Item) => item.name },
  { header: 'Size', kind: 'number' as const, render: (item: Item) => item.size, sortValue: (item: Item) => item.size },
];

test('a table list keeps the sort in its column headers by default', () => {
  render(<LariDataTable items={items} layout="table" getKey={(item) => item.id} columns={twoSortable} />);
  expect(screen.queryByRole('combobox', { name: 'Sort by' })).not.toBeInTheDocument();
});

test('sortSelect="multiple" gives a list with two sortable columns one Sort by select', () => {
  render(<LariDataTable items={items} layout="table" sortSelect="multiple" getKey={(item) => item.id} columns={twoSortable} />);
  expect(screen.getAllByRole('combobox', { name: 'Sort by' })).toHaveLength(1);
});

test('sortSelect="multiple" adds no select to a list with a single sortable column', () => {
  render(<LariDataTable items={items} layout="table" sortSelect="multiple" getKey={(item) => item.id} columns={[twoSortable[0]]} />);
  expect(screen.queryByRole('combobox', { name: 'Sort by' })).not.toBeInTheDocument();
});

test('a record-row list keeps its select without the option', () => {
  render(<LariDataTable items={items} layout="rows" getKey={(item) => item.id} columns={twoSortable} />);
  expect(screen.getAllByRole('combobox', { name: 'Sort by' })).toHaveLength(1);
});
